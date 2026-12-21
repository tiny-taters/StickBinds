# StickBinds (experimental)

Dalamud plugin for FFXIV: different L3 / R3 macros per job. Actions run through the action queue (UseAction, Queue mode), the same way a hotbar press does.

## Required game setting

In the game, open Character Configuration > Gamepad Settings > Button Assignments and set the sticks to individual macros:

- **L3** = Execute Macro #98
- **R3** = Execute Macro #99

![Gamepad settings](docs/gamepad-settings.png)

The plugin only reacts when the game runs macro 98 or 99. If L3 / R3 are left on anything else (Draw Weapon, Sit, Lock On...), it does nothing.

The plugin never edits your macros. With the plugin off, or for a job with no skill set, macros 98 / 99 run as written.

Install: Dalamud settings > Experimental > Custom Plugin Repositories, add

    https://raw.githubusercontent.com/tiny-taters/StickBinds/main/repo.json

then enable it and install StickBinds. Command: `/stickbinds`.
