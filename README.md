# Bopl Unbound (BoplUnbound)

An unofficial [BepInEx](https://github.com/BepInEx/BepInEx) mod for **Bopl Battle** that lets you change the
rules of the match: how big the slimes are, how fast they run, how strong gravity is, and how quickly
abilities recharge. For everybody in the match, and changeable between two rounds. It can also open online
games to **up to 8 players** (experimental).

| size x0.4 | x1, as in the game | x2.5 |
| --- | --- | --- |
| ![Tiny slimes](docs/screenshots/size-small.jpg) | ![Normal slimes](docs/screenshots/size-normal.jpg) | ![Giant slimes](docs/screenshots/size-large.jpg) |

*The same match at the same moment, with three sizes.*

It works on its own, and goes well with [BoplFix](https://github.com/mayerwin/BoplFix) (direct LAN play, rooms
with a code, desync correction, a screen to switch mods on and off), which the installer brings along.

---

## The rules

The **rules** panel sits in the top right corner of the character select screens (local and online) and of the
screen between two rounds, where people change their abilities. Click **-** and **+**; **reset** puts everything
back to normal.

![The rules panel between two rounds](docs/screenshots/rules-between-rounds.png)

| Rule | Steps | What it does |
| --- | --- | --- |
| **size** | x0.4 to x2.5 | Size of every slime at the start of a round. Abilities that make you grow or shrink work from there. |
| **speed** | x0.5 to x3 | Running speed, and how well you steer in the air. |
| **gravity** | x0.25 to x3 | For slimes and for everything that falls or is thrown: arrows, grenades, rocks... The highest falling speed stays the game's own. |
| **recharge** | x0.25 to x5 | How fast abilities come back, in proportion to each one's own waiting time: at x2, one that takes 8 seconds takes 4, and one that takes 3 takes 1.5. |

Good to know:

- Online, **every player needs the mod**. If somebody doesn't have it, the panel names them, and the round is
  played with the normal rules by everybody, so that the match stays the same on every PC.
- **Everyone in the match can change the rules**, and everybody sees the change. To keep it to the host, set
  `EveryoneCanChange = false` on the host's PC.
- A change made during a round counts from the next one.
- Your rules are remembered for next time.
- A replay always uses the normal rules, so a match played with others doesn't replay correctly (the game's
  replays hold button presses only).

---

## More than 4 players online (experimental)

Set `ExperimentalNetworked8 = true` in the config of **every** player. The lobby then takes up to 8 players: from
the 5th on, the player boxes move closer together and shrink to fit.

![Eight slimes in one round](docs/screenshots/match-8-players.jpg)

![Eight players in the lobby](docs/screenshots/lobby-8-players.png)

Tested with 5 and 8 copies of the game playing each other on one PC, several rounds in a row, all in sync. Not
yet played over the internet by 5 or more people. See [STATUS.md](STATUS.md).

---

## Requirements

Bopl Battle (Steam) on Windows (64-bit), version 2.5.1.

## Install

Download from the [latest release](https://github.com/mayerwin/BoplUnbound/releases/latest). Close the game first.

- **Installer (easiest):** run **`BoplUnbound-Installer.exe`**. It finds Bopl Battle (and the free Demo, if you
  have it), asks before doing anything, and installs BepInEx, BoplFix and BoplUnbound. Windows SmartScreen may warn
  because it isn't signed: **More info -> Run anyway**.
- **Zip:** extract **`BoplUnbound-v0.3.1.zip`** into the game folder (Steam: right-click **Bopl Battle -> Manage ->
  Browse local files**), so that `winhttp.dll` and the `BepInEx` folder sit next to `BoplBattle.exe`.
- **Already have BepInEx 5 x64?** Drop **`BoplUnbound.dll`** into `BepInEx\plugins\`.

The list of mods in the bottom right corner of the main menu shows that it is there (without BoplFix: a `+ BoplUnbound`
line above the version number).

## Uninstall

Run the installer again and choose **No** (= uninstall), or delete `BepInEx\plugins\BoplUnbound.dll`. Other mods,
BoplFix included, stay.

---

## Configuration

`BepInEx\config\com.boplunbound.cfg`, written the first time the game starts:

```ini
[Rules]
SizePercent = 100             # what the panel shows, in percent; the panel writes these
SpeedPercent = 100
GravityPercent = 100
RechargePercent = 100
EveryoneCanChange = true      # as host: let the other players change the rules too
ShowPanel = true              # without the panel, the values above still apply

[Multiplayer]
ExperimentalNetworked8 = false  # more than 4 players online; every player needs it on
TargetPlayers = 8             # how many players that mode allows
LobbySpacingCutPercent = 20   # from the 5th player on: this much closer first, then smaller
DevLayoutPreview = false      # for developers: F6/F5 in the local character select add/remove a box

[Badge]
ShowBadge = true              # the line in the main menu, when BoplFix isn't installed
```

---

## How it works

Every PC in a Bopl Battle match simulates the whole match from everybody's button presses, with fixed-point
numbers, so the rules must be exactly the same everywhere from the first tick of a round to the last.

- **Applying them** (`Rules.cs`): the values are multiplied in the places where the game reads them, by one small
  patch that goes over a table of (method, value, how many times it is read). If a game update changes one of those
  methods, the count no longer fits, and the mod switches the rules off and says so, rather than half apply them.
  At x1 nothing is multiplied.
- **Agreeing on them** (`RulesLink.cs`): the host sends the rules of the round right before the game's own start
  message, over the same ordered connection, so they are always there first. Players who have the mod say so when
  they join; as long as one hasn't, the host sends normal rules. The messages are 40 bytes long, a size the game
  doesn't know and ignores.
- **More than 4 players** (`NetcodeExpansion.cs` and others): see [STATUS.md](STATUS.md). Off, none of it is installed.

## Build from source

Needs the .NET SDK and the game.

```powershell
dotnet build src/BoplUnbound/BoplUnbound.csproj -c Release -p:GameDir="C:\Program Files (x86)\Steam\steamapps\common\Bopl Battle"
```

`build.ps1` makes the DLL, the zip and the installer in `dist/`. It takes `BoplFix.dll` from a BoplFix checkout next
to this one (build that first). How to test: [TESTING.md](TESTING.md).

---

## Disclaimer

Unofficial and not affiliated with or endorsed by the developer of Bopl Battle. Provided as-is under the MIT
License (see [LICENSE](LICENSE)). It only contains original mod code, no game files. The pictures show the game with the
mod; the player names in them are made up.
