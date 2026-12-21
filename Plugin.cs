using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Game.Command;
using Dalamud.Hooking;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Client.UI.Shell;
using Lumina.Excel.Sheets;

namespace StickBinds;

public sealed class Bind
{
    public uint Action98;         // skill used instead of macro 98 (L3), 0 = let the macro run
    public string Target98 = "";  // "" = no target tag, otherwise e.g. <t>, <me>, <2>
    public uint Action99;         // skill used instead of macro 99 (R3)
    public string Target99 = "";
    public uint ActionBoth;       // skill used when L3 and R3 are pressed together, 0 = no combo
    public string TargetBoth = "";
}

public sealed class Config : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool Enabled { get; set; } = true;
    public int ComboWindowMs { get; set; } = 70;   // how long a lone L3 / R3 waits to see if the other joins
    public Dictionary<uint, Bind> Jobs { get; set; } = new();
}

// Never edits macros. When the game is about to run individual macro 98 or 99 (L3 / R3) and the current job has
// a skill set here, that skill is used instead and the macro is skipped. Plugin off, or no entry: the macro runs as usual.
public sealed unsafe class Plugin : IDalamudPlugin
{
    [PluginService] private static IDalamudPluginInterface Pi { get; set; } = null!;
    [PluginService] private static ICommandManager Commands { get; set; } = null!;
    [PluginService] private static IDataManager Data { get; set; } = null!;
    [PluginService] private static IObjectTable Objects { get; set; } = null!;
    [PluginService] private static ITargetManager Targets_ { get; set; } = null!;
    [PluginService] private static IPartyList Party { get; set; } = null!;
    [PluginService] private static IChatGui Chat { get; set; } = null!;
    [PluginService] private static IGameInteropProvider Interop { get; set; } = null!;
    [PluginService] private static IPluginLog Log { get; set; } = null!;
    [PluginService] private static IGamepadState Pad { get; set; } = null!;
    [PluginService] private static IFramework Framework { get; set; } = null!;

    private const string Cmd = "/stickbinds";
    internal const uint AllKey = 9999;   // pseudo job id for "All jobs"
    private delegate void ExecuteMacroDelegate(RaptureShellModule* self, RaptureMacroModule.Macro* macro);
    private readonly Hook<ExecuteMacroDelegate> hook;
    private readonly Config config;
    private readonly WindowSystem windows = new("StickBinds");
    private readonly Win win;

    public Plugin()
    {
        config = Pi.GetPluginConfig() as Config ?? new Config();
        win = new Win(this);
        windows.AddWindow(win);
        Pi.UiBuilder.Draw += windows.Draw;
        Pi.UiBuilder.OpenMainUi += OpenWin;
        Pi.UiBuilder.OpenConfigUi += OpenWin;
        Commands.AddHandler(Cmd, new CommandInfo((_, _) => win.IsOpen = !win.IsOpen) { HelpMessage = "Open the StickBinds settings." });
        hook = Interop.HookFromAddress<ExecuteMacroDelegate>((nint)RaptureShellModule.MemberFunctionPointers.ExecuteMacro, Detour);
        hook.Enable();
        Framework.Update += Flush;
    }

    private void OpenWin() => win.IsOpen = true;
    internal Config Config => config;
    internal void Save() => Pi.SavePluginConfig(config);
    internal uint CurrentJob => Objects.LocalPlayer?.ClassJob.RowId ?? 0;
    internal string JobName(uint id) => id == AllKey ? "All jobs" : Data.GetExcelSheet<ClassJob>().TryGetRow(id, out var r) ? r.Abbreviation.ToString() : id.ToString();
    internal string ActionName(uint id) => id != 0 && Data.GetExcelSheet<Lumina.Excel.Sheets.Action>().TryGetRow(id, out var r) ? r.Name.ToString() : "(macro runs as usual)";

    // A lone stick press is held back for a moment when this job has an L3+R3 skill, to see if the other stick joins.
    private RaptureShellModule* pendingShell;
    private RaptureMacroModule.Macro* pendingMacro;
    private DateTime pendingSince;
    private DateTime comboAt = DateTime.MinValue;

    private void Detour(RaptureShellModule* self, RaptureMacroModule.Macro* macro)
    {
        try
        {
            if (config.Enabled)
            {
                if (TryCombo(self, macro)) return;
                if (TryReplace(macro)) return;
            }
        }
        catch (Exception e) { Log.Error(e, "StickBinds replace failed, running the macro instead"); }
        hook.Original(self, macro);
    }

    internal Bind? Effective()
    {
        var job = CurrentJob;
        config.Jobs.TryGetValue(job, out var own);
        config.Jobs.TryGetValue(AllKey, out var all);
        if (own == null && all == null) return null;
        var usable = all == null ? null : ActionsFor(job).Select(a => a.Id).ToHashSet();
        uint Pick(uint mine, uint fallback) => mine != 0 ? mine : (fallback != 0 && usable!.Contains(fallback) ? fallback : 0);
        var m = new Bind();
        m.Action98 = Pick(own?.Action98 ?? 0, all?.Action98 ?? 0);
        m.Target98 = own != null && own.Action98 != 0 ? own.Target98 : all?.Target98 ?? "";
        m.Action99 = Pick(own?.Action99 ?? 0, all?.Action99 ?? 0);
        m.Target99 = own != null && own.Action99 != 0 ? own.Target99 : all?.Target99 ?? "";
        m.ActionBoth = Pick(own?.ActionBoth ?? 0, all?.ActionBoth ?? 0);
        m.TargetBoth = own != null && own.ActionBoth != 0 ? own.TargetBoth : all?.TargetBoth ?? "";
        return m;
    }

    private bool IsStick(RaptureMacroModule.Macro* macro)
    {
        var module = RaptureMacroModule.Instance();
        return module != null && (macro == module->GetMacro(0, 98) || macro == module->GetMacro(0, 99));
    }

    private bool TryCombo(RaptureShellModule* shell, RaptureMacroModule.Macro* macro)
    {
        if (config.ComboWindowMs <= 0 || !IsStick(macro)) return false;
        var bind = Effective();
        if (bind == null || bind.ActionBoth == 0) return false;
        var now = DateTime.UtcNow;
        if (now - comboAt < TimeSpan.FromMilliseconds(300)) return true;          // second half of a combo already handled
        var bothHeld = Pad.Raw(GamepadButtons.L3) > 0 && Pad.Raw(GamepadButtons.R3) > 0;
        var otherArrived = pendingMacro != null && pendingMacro != macro;
        if (bothHeld || otherArrived)
        {
            pendingMacro = null;
            comboAt = now;
            Run(bind.ActionBoth, bind.TargetBoth);
            return true;
        }
        if (pendingMacro == null) { pendingShell = shell; pendingMacro = macro; pendingSince = now; }
        return true;   // held back; Flush decides later
    }

    private void Flush(IFramework _)
    {
        if (pendingMacro == null || DateTime.UtcNow - pendingSince < TimeSpan.FromMilliseconds(config.ComboWindowMs)) return;
        var macro = pendingMacro; var shell = pendingShell;
        pendingMacro = null;
        try { if (config.Enabled && TryReplace(macro)) return; }
        catch (Exception e) { Log.Error(e, "StickBinds replace failed, running the macro instead"); }
        hook.Original(shell, macro);
    }

    private string Line(uint action, string target)
    {
        var line = $"/ac \"{ActionName(action)}\"";
        return string.IsNullOrEmpty(target) ? line : line + " " + target;
    }

    private bool TryReplace(RaptureMacroModule.Macro* macro)
    {
        var module = RaptureMacroModule.Instance();
        var bind = Effective();
        if (module == null || bind == null) return false;
        uint action; string target;
        if (macro == module->GetMacro(0, 98)) { action = bind.Action98; target = bind.Target98; }
        else if (macro == module->GetMacro(0, 99)) { action = bind.Action99; target = bind.Target99; }
        else return false;
        if (action == 0) return false;
        Run(action, target);
        return true;
    }

    // Goes through ActionManager.UseAction in Queue mode (like a hotbar press) so it enters the action queue;
    // /ac via the chat box never queues. Unresolvable targets fall back to chat.
    private void Run(uint action, string target)
    {
        var am = ActionManager.Instance();
        if (am != null && TryResolveTarget(target, out var targetId))
        {
            am->UseAction(ActionType.Action, am->GetAdjustedActionId(action), targetId, 0, ActionManager.UseActionMode.Queue, 0, null);
            return;
        }
        RunLine(Line(action, target));
    }

    private static bool TryResolveTarget(string tag, out ulong id)
    {
        id = 0xE0000000;
        var me = Objects.LocalPlayer;
        if (me == null) return false;
        switch (tag)
        {
            // Game default: soft target first, then hard target; with nothing, leave it to the game instead of forcing self.
            case "": id = (Targets_.SoftTarget ?? Targets_.Target)?.GameObjectId ?? 0xE0000000; return true;
            case "<t>": if (Targets_.Target == null) return false; id = Targets_.Target.GameObjectId; return true;
            case "<me>": id = me.GameObjectId; return true;
            case "<mo>": if (Targets_.MouseOverTarget == null) return false; id = Targets_.MouseOverTarget.GameObjectId; return true;
            case "<f>": if (Targets_.FocusTarget == null) return false; id = Targets_.FocusTarget.GameObjectId; return true;
            case "<tt>": if (Targets_.Target?.TargetObject == null) return false; id = Targets_.Target.TargetObject.GameObjectId; return true;
        }
        if (tag.Length == 3 && tag[0] == '<' && tag[2] == '>' && char.IsDigit(tag[1]))
        {
            var n = tag[1] - '0';
            if (n < 2 || n - 1 >= Party.Length) return false;
            var m = Party[n - 1]?.GameObject;
            if (m == null) return false;
            id = m.GameObjectId; return true;
        }
        return false;
    }

    private static void RunLine(string text)
    {
        var s = Utf8String.FromString(text);
        UIModule.Instance()->ProcessChatBoxEntry(s);
        s->Dtor(true);
    }

    internal static readonly (string Tag, string Label)[] Targets =
    {
        ("", "(none, game default)"), ("<t>", "<t> current target"), ("<me>", "<me> self"), ("<mo>", "<mo> mouseover"),
        ("<f>", "<f> focus target"), ("<tt>", "<tt> target of target"), ("<2>", "<2> party member 2"), ("<3>", "<3> party member 3"),
        ("<4>", "<4> party member 4"), ("<5>", "<5> party member 5"), ("<6>", "<6> party member 6"), ("<7>", "<7> party member 7"),
        ("<8>", "<8> party member 8"), ("<lastenemy>", "<lastenemy> last enemy"), ("<attack1>", "<attack1> attack marker 1"),
    };

    private readonly Dictionary<uint, List<(uint Id, string Name)>> actionCache = new();

    // Every player action the job (or its role) can use, found through the ClassJobCategory flag named after the job.
    internal List<(uint Id, string Name)> ActionsFor(uint job)
    {
        if (actionCache.TryGetValue(job, out var cached)) return cached;
        if (job == AllKey)
            return actionCache[job] = AllJobs().SelectMany(j => ActionsFor(j.Id)).GroupBy(a => a.Name).Select(g => g.First()).OrderBy(a => a.Name).ToList();
        var prop = typeof(ClassJobCategory).GetProperty(JobName(job));
        var cats = Data.GetExcelSheet<ClassJobCategory>();
        var list = new List<(uint, string)>();
        if (prop != null)
            foreach (var a in Data.GetExcelSheet<Lumina.Excel.Sheets.Action>())
            {
                if (!a.IsPlayerAction || a.IsPvP || a.ClassJobLevel == 0) continue;
                var name = a.Name.ToString();
                if (name.Length == 0) continue;
                if (!cats.TryGetRow(a.ClassJobCategory.RowId, out var cat)) continue;
                if (prop.GetValue(cat) is true) list.Add((a.RowId, name));
            }
        return actionCache[job] = list.OrderBy(x => x.Item2).ToList();
    }

    internal IEnumerable<(uint Id, string Abbr)> AllJobs() =>
        Data.GetExcelSheet<ClassJob>().Where(j => j.RowId > 0 && j.Abbreviation.ToString().Length > 0 && j.JobIndex > 0)
            .Select(j => (j.RowId, j.Abbreviation.ToString())).OrderBy(x => x.Item2);

    // One-time rescue: put Tataters' original macro text back (an earlier build overwrote it).
    private const string Original98 = "/pac \"Place\"\n/ac \"Magick Barrier\"\n/ac \"Hide\"\n/ac \"Interject\"\n/ac \"Soteria\"\n/ac \"Elusive Jump\"\n/ac \"Hell's Egress\"\n/ac \"Creature Motif\"\n/statusoff \"Hidden\"";
    private const string Original99 = "/ac \"Shirk\" <t>\n/ac \"Shirk\" <2>\n/ac \"Resurrection\"\n/ac \"Verraise\"\n/ac \"Egeiro\"\n/ac \"Bloodbath\"\n/ac \"Raise\"\n/ac \"Ascend\"\n/ac \"Synastry\"\n/ac \"Peloton\"\n/ac \"Weapon Motif\"\n/levelsync";

    internal void RestoreOriginals()
    {
        var module = RaptureMacroModule.Instance();
        if (module == null) return;
        foreach (var (index, text) in new[] { (98u, Original98), (99u, Original99) })
        {
            var macro = module->GetMacro(0, index);
            if (macro == null) continue;
            var lines = text.Split('\n');
            for (var i = 0; i < 15; i++) macro->Lines[i].SetString(i < lines.Length ? lines[i] : "");
        }
        module->SetSavePendingFlag(true, 0);
        Chat.Print("[StickBinds] macros 98 / 99 restored.");
    }

    public void Dispose()
    {
        Framework.Update -= Flush;
        hook.Disable();
        hook.Dispose();
        Commands.RemoveHandler(Cmd);
        Pi.UiBuilder.Draw -= windows.Draw;
        Pi.UiBuilder.OpenMainUi -= OpenWin;
        Pi.UiBuilder.OpenConfigUi -= OpenWin;
        windows.RemoveAllWindows();
    }

    private sealed class Win : Window
    {
        private readonly Plugin p;
        private uint editing;
        private string filter98 = "", filter99 = "", filterBoth = "";
        public Win(Plugin plugin) : base("StickBinds") { p = plugin; Size = new(560, 480); SizeCondition = ImGuiCond.FirstUseEver; }

        // Searchable skill picker plus a target picker; returns true when something changed.
        private bool Picker(string label, uint job, ref uint action, ref string filter, ref string target)
        {
            var changed = false;
            var current = target;
            var targetLabel = Targets.FirstOrDefault(t => t.Tag == current).Label ?? current;
            ImGui.SetNextItemWidth(240);
            if (ImGui.BeginCombo(label, p.ActionName(action)))
            {
                ImGui.InputTextWithHint("##f" + label, "search", ref filter, 64);
                if (ImGui.Selectable("(macro runs as usual)", action == 0)) { action = 0; changed = true; }
                foreach (var (id, name) in p.ActionsFor(job))
                {
                    if (filter.Length > 0 && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                    if (ImGui.Selectable($"{name}##{id}", id == action)) { action = id; changed = true; }
                }
                ImGui.EndCombo();
            }
            ImGui.SetNextItemWidth(240);
            if (ImGui.BeginCombo("Target##" + label, targetLabel))
            {
                foreach (var (tag, text) in Targets)
                    if (ImGui.Selectable(text, tag == target)) { target = tag; changed = true; }
                ImGui.EndCombo();
            }
            return changed;
        }

        public override void Draw()
        {
            var on = p.Config.Enabled;
            if (ImGui.Checkbox("Enabled (off = macros 98 / 99 run exactly as before)", ref on)) { p.Config.Enabled = on; p.Save(); }
            ImGui.TextWrapped("For a job with a skill set below, L3 (macro 98) and R3 (macro 99) use that skill instead of the macro. Anything left on \"macro runs as usual\" is untouched. Macros are never edited.");

            var win = p.Config.ComboWindowMs;
            ImGui.SetNextItemWidth(200);
            if (ImGui.SliderInt("L3+R3 window (ms, 0 = combo off)", ref win, 0, 150)) { p.Config.ComboWindowMs = win; p.Save(); }
            var cur = p.CurrentJob;
            if (editing == 0) editing = cur;
            ImGui.TextWrapped("\"All jobs\" is the fallback: a job's own skill for a button wins, otherwise the All-jobs skill is used if this job can use it.");
            ImGui.Text($"Current job: {p.JobName(cur)}");
            ImGui.SameLine();
            if (ImGui.Button("Edit current job")) editing = cur;
            if (ImGui.BeginCombo("Job", editing == 0 ? "(choose)" : p.JobName(editing) + (p.Config.Jobs.ContainsKey(editing) ? "  *" : "")))
            {
                if (ImGui.Selectable("All jobs (fallback)" + (p.Config.Jobs.ContainsKey(AllKey) ? "  *" : ""), editing == AllKey)) editing = AllKey;
                foreach (var (id, abbr) in p.AllJobs())
                    if (ImGui.Selectable(abbr + (p.Config.Jobs.ContainsKey(id) ? "  *" : ""), id == editing)) editing = id;
                ImGui.EndCombo();
            }
            if (editing != 0)
            {
                ImGui.Separator();
                var has = p.Config.Jobs.TryGetValue(editing, out var b);
                b ??= new Bind();
                var changed = false;
                ImGui.Text("L3 (macro 98)");
                changed |= Picker("Skill 98", editing, ref b.Action98, ref filter98, ref b.Target98);
                ImGui.Text("R3 (macro 99)");
                changed |= Picker("Skill 99", editing, ref b.Action99, ref filter99, ref b.Target99);
                ImGui.Text("L3 + R3 together");
                changed |= Picker("Skill both", editing, ref b.ActionBoth, ref filterBoth, ref b.TargetBoth);
                if (changed) { p.Config.Jobs[editing] = b; p.Save(); }
                if (has && ImGui.Button("Remove this job")) { p.Config.Jobs.Remove(editing); p.Save(); }
            }

            ImGui.Separator();
            ImGui.Text("Jobs set up:");
            foreach (var (id, bind) in p.Config.Jobs.OrderBy(k => p.JobName(k.Key)))
                ImGui.BulletText($"{p.JobName(id)}:  L3 = {p.ActionName(bind.Action98)} {bind.Target98},  R3 = {p.ActionName(bind.Action99)} {bind.Target99},  both = {p.ActionName(bind.ActionBoth)} {bind.TargetBoth}");

            ImGui.Separator();
            if (ImGui.CollapsingHeader("Rescue"))
            {
                ImGui.TextWrapped("An earlier build of this plugin overwrote macros 98 and 99. This writes the original text back (as I read it from your screenshots). Use once, then check the macros.");
                if (ImGui.Button("Restore original macros 98 / 99")) p.RestoreOriginals();
            }
        }
    }
}
