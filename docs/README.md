# BoplUnbound - screenshots

Dynamic lobby layout in the local Play character-select, captured live from the running game.
The layout reads the authored 4-slot geometry at runtime and re-fits N slots into the same width:
`<=4` slots are pixel-identical to vanilla; `5+` tighten spacing 20% then scale with the spacing.

| | |
|---|---|
| Main menu (mod loaded, badge bottom-right) | ![menu](screenshots/menu-badge.png) |
| 4 slots - default, identical to vanilla | ![4](screenshots/lobby-4-default.png) |
| 6 slots - scale 0.667 | ![6](screenshots/lobby-6-slots.png) |
| 8 slots - scale 0.5 | ![8](screenshots/lobby-8-slots.png) |

Reproduce: set `[Multiplayer] DevLayoutPreview = true` in `BepInEx/config/com.boplunbound.cfg`,
open local **Play**, press **F6 / F5** to add / remove a slot. Or use `scripts/capture.ps1` to
launch + screenshot headlessly (it drives the `DevAutoDumpCharSelect` config).
