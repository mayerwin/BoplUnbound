# Bopl Unbound (BoplUnbound)

An unofficial [BepInEx](https://github.com/BepInEx/BepInEx) mod for **Bopl Battle** that lifts the
built-in **4-player limit toward 6-8 players**, with a lobby that grows to fit. It also bundles the
**direct LAN / P2P** fix and a couple of quality-of-life fixes (inherited from its sibling mod BoplFix).

> **TL;DR:** Bopl Battle caps matches at 4 players. BoplUnbound adds a dynamic lobby that shows 4 slots by
> default and scales to fit up to 8 as more players join, plus the netcode to actually run 6-8 players
> online (experimental, behind a flag). It also restores fast direct LAN play (~1 ms instead of a
> relayed ~250 ms) and remembers your keybindings and default powerups between launches.

---

## Features

| Feature | What it does |
| --- | --- |
| **Dynamic lobby layout** | Shows 4 slots by default; as a 5th-8th player appears it first tightens the row spacing, then scales every slot down just enough that they all still fit. Works in local **Play** and in the online lobby. |
| **6-8 player games (experimental)** | Behind `ExperimentalNetworked8` (default off): extends the start-of-match wire protocol to carry players 5-8, raises the Steam lobby cap, and synthesises the extra per-map spawn points + team colours so up to 8 independent players (free-for-all) can play. Needs every player to run the mod with the flag on, and multi-machine testing. |
| **Direct LAN / P2P** | Restores direct (ICE) connections instead of relay-only, so peers on the same network connect directly (~1 ms instead of ~250 ms). The Steam relay stays as a fallback for normal internet play. |
| **Keybinding memory** | Remembers your custom **keyboard/mouse** keybindings across launches (the game normally forgets them every time). |
| **Default powerup memory** | Remembers your last chosen abilities/powerups and pre-selects them next launch. |
| **In-game net overlay** | Press **F8** in an online match to show each peer's live ping and whether the connection is **DIRECT (LAN)** or via **RELAY**. |
| **"Mod loaded" badge** | A small `+ BoplUnbound` badge above the main-menu version number, so it's obvious the mod is active. |

Everything is toggleable in the config file, and all logging is **off by default**.

---

## Player expansion (how it works)

Bopl Battle is 4-player because of two separate hard limits, and BoplUnbound addresses both:

- **The lobby / layout.** The character-select ships 4 authored slots. BoplUnbound clones them up to the
  target count and lays every shown slot out in one centred row, reading the real authored positions at
  runtime so the math is self-calibrating (`<= 4` slots are pixel-identical to vanilla; `>= 5` scale down
  together to fit). This part is always on and needs no other player to preview it.

- **The netcode (experimental, `ExperimentalNetworked8 = false` by default).** The real reason Bopl is
  4-player online is the protocol: the start handshake is a fixed packet with slots `p1..p4`, and the
  per-frame input is aggregated into a fixed 4-wide structure. BoplUnbound layers a mod-owned roster
  packet (up to 8 players) over the wire, syncs players 5-8's input alongside the game's own path, raises
  the Steam lobby cap, injects the missing team colours, and synthesises the extra per-map **spawn points**
  (each level hardcodes 4; the extras reuse the game's own team-mate offset so they land on valid ground)
  so up to 8 independent players can spawn in a free-for-all. It is off by default because it changes the
  wire format: **every player must run the mod with the flag on**, and it needs a real 6-8 machine test.

See [STATUS.md](STATUS.md) for exactly what is verified and what still needs the multi-machine test.

---

## Why LAN was broken (root cause)

Bopl Battle uses Steam's modern `SteamNetworkingSockets` P2P API (`CreateRelaySocket` / `ConnectRelay`).
For two peers to connect **directly**, Steam uses **ICE** (the same NAT-traversal tech as WebRTC), and ICE
is implemented in a separate native library, **`steamwebrtc64.dll`**. Three things were wrong:

1. **The ICE engine couldn't even load.** Bopl never shipped `steamwebrtc64.dll` next to its own
   `steam_api64.dll`, and Steam doesn't add its own install folder to the game's DLL search path. So
   Steam's networking failed to load the engine (`ICE failed: Failed to load steamwebrtc64.dll` /
   `No ICE session factory`) and **every** connection - including same-room LAN - silently fell back to a
   Steam Datagram Relay server (`Remote host is in data center 'lax'`, ~228 ms). **No amount of config can
   fix this**, which is why it looks unfixable: there is no engine to do direct connections with.
2. **ICE wasn't enabled.** Even with the engine present, the game never sets `P2P_Transport_ICE_Enable`,
   and on Steam the default is relay-only (IP addresses aren't shared between peers - an anti-DoS measure).
3. **No STUN server list.** Valve's docs note *"if you set this to an empty string, NAT piercing will not
   be attempted"*, and it's empty by default, so ICE never gathers candidate addresses.

The mod fixes all three: it **copies `steamwebrtc64.dll` from your Steam client into the game folder** (so
the engine loads), then sets `P2P_Transport_ICE_Enable = All` and a `P2P_STUN_ServerList`. The game's last
build is from mid-2025, so the regression was triggered by a Steam-side change, not a game patch.

This is purely a *transport* change - packet contents are identical, so it **cannot** cause desyncs in the
game's lockstep netcode. The STUN servers are only used to *discover* addresses; actual LAN traffic stays
on the LAN.

---

## Requirements

- Bopl Battle (Steam) on Windows (64-bit), launched through Steam at least once (so `steamwebrtc64.dll`
  exists in your Steam client folder - the mod copies it from there).
- For anything **networked** (the LAN fix, and the experimental 6-8 mode), *all* players must install the
  mod. Direct (ICE) connections require both peers to have a working ICE engine; the 6-8 mode additionally
  requires every player to enable the experimental flag. (The keybinding/powerup fixes are local and don't
  require the other player to have the mod.)
- Different Steam accounts (you can't run one account on two PCs at once).

---

## Install

Do this on **every PC** for anything networked. Pick whichever option you like - all three install the same thing.

### Option 1 - installer (easiest)
Download and run **`BoplUnbound-Installer.exe`** (~0.8 MB). It finds your Bopl Battle install automatically,
plus the free **Bopl Battle Demo** if you have it, and installs into each, asks you to confirm first. If a
copy sits in a protected folder (e.g. *Program Files*, where the Demo usually lives) it automatically
requests administrator rights (UAC). Close the game first if it's open.

> It uses Windows' built-in PowerShell, so there's nothing else to install. Being unsigned, Windows
> SmartScreen may show *"Windows protected your PC"* - click **More info -> Run anyway**. If your
> antivirus is strict about self-extracting installers, just use Option 2 instead (same mod).

### Option 2 - one-click bundle (no installer)
1. Close Bopl Battle.
2. Open the game folder: in Steam, right-click **Bopl Battle -> Manage -> Browse local files**
   (the folder containing `BoplBattle.exe`).
3. Extract everything from **`BoplUnbound-v0.2.0.zip`** into that folder. When done, `winhttp.dll` and a
   `BepInEx` folder sit next to `BoplBattle.exe`.
4. Launch the game once. Done.

### Option 3 - just the plugin (if you already have BepInEx 5 x64)
Drop **`BoplUnbound.dll`** into `BepInEx\plugins\`.

> The three downloads are the same mod in different wrappers: the **installer** does it for you, the
> **zip** is the mod plus the BepInEx loader to extract manually, and the **dll** is only the mod (for
> people who already run BepInEx).

The mod copies `steamwebrtc64.dll` into the game folder automatically on first launch - you don't need to
find or copy any DLL yourself.

---

## Uninstall

**Easiest:** run **`BoplUnbound-Installer.exe`** again. When it detects the mod is already installed it asks
*Reinstall / **Uninstall** / Cancel* - choose **Uninstall**. It removes the mod, and if BoplUnbound was your
only BepInEx mod it removes the BepInEx loader too, returning the game to vanilla. If you have **other
BepInEx mods** (even ones tucked in their own subfolder), it leaves BepInEx and those mods alone, and only
does a full vanilla reset if you explicitly confirm. (It auto-elevates if the folder needs admin rights.)

**Manually:** delete `BepInEx\plugins\BoplUnbound.dll` (and `BepInEx\config\com.boplunbound.cfg`). To
remove the loader entirely as well, also delete the `BepInEx` folder, `winhttp.dll`, `doorstop_config.ini`
and `.doorstop_version` from the game folder - but only if you have no other BepInEx mods. (Leaving the
copied `steamwebrtc64.dll` behind is harmless - it just lets Steam do direct connections.)

---

## Configuration

After the first launch, settings are at `BepInEx\config\com.boplunbound.cfg`:

```ini
[Multiplayer]
TargetPlayers = 8             # max players the lobby lays out (clamped 4-8)
LobbySpacingCutPercent = 20   # on the 5th+ slot, tighten spacing this % first, then scale to fit
ExperimentalNetworked8 = false  # EXPERIMENTAL 6-8 player ONLINE mode (extended wire protocol + lobby
                                #   cap + extra spawn points/team colours). OFF by default. Needs EVERY
                                #   player to run this mod with it on, and multi-machine testing. With it
                                #   off, online play and the netcode are unchanged from vanilla.
# Dev/preview: DevLayoutPreview (F6/F5/F7 in local Play), DevAutoDumpCharSelect + DevAutoDumpSlots,
# DevAutoOnline (headless online-lobby preview). All false by default.

[Netcode]
EnableDirectP2P = true        # the LAN fix (copy ICE engine + enable ICE)
PreferDirectOverRelay = true  # bias toward the fast direct route
StunServerList = stun.l.google.com:19302,stun1.l.google.com:19302  # activates ICE candidate gathering

[QualityOfLife]
SaveKeybindings = true        # remember keyboard/mouse binds
SaveDefaultPowerups = true    # remember chosen abilities

[Badge]
ShowBadge = true              # "+ BoplUnbound" badge above the main-menu version number
BadgeSizePercent = 24         # badge size as a % of the version number
BadgeColorHex = 1B5E20        # badge colour (hex RGB, no '#'); e.g. 0A4DA0 blue, B5530A orange

[Diagnostics]
ShowNetOverlay = false        # in-game ping + DIRECT/RELAY overlay; press F8 in a match to toggle
VerboseLogging = false        # troubleshooting only - see below
```

### Enabling verbose logging (troubleshooting)

Logging is **off by default** for clean, quiet play. If a direct connection isn't forming and you want to
see why, set:

```ini
[Diagnostics]
VerboseLogging = true
```

Relaunch, reproduce the match, then read `BepInEx\LogOutput.log`. With it on, the mod writes the full
Steam ICE/relay negotiation plus a per-peer `[Route]` block (ping + route) every few seconds, which shows
exactly whether the connection went DIRECT or via RELAY and why. Set it back to `false` for normal play -
**the LAN fix itself is always on regardless of this setting.**

---

## Verifying

See [TESTING.md](TESTING.md) for the full 2-PC LAN procedure and which log lines confirm a direct
connection. The quickest LAN check: press **F8** during an online match and look for **DIRECT (LAN)** with a
low ping. For the lobby layout, set `[Multiplayer] DevLayoutPreview = true`, open local **Play**, and press
**F6 / F5** to add / remove a slot and watch the row re-fit.

---

## Build from source

Requires the .NET SDK. References resolve against your local game install.

```powershell
# default game path is D:\SteamLibrary\steamapps\common\Bopl Battle
dotnet build src/BoplUnbound/BoplUnbound.csproj -c Release

# different install location:
dotnet build src/BoplUnbound/BoplUnbound.csproj -c Release -p:GameDir="C:\Program Files (x86)\Steam\steamapps\common\Bopl Battle"
```

The output `BoplUnbound.dll` lands in `src/BoplUnbound/bin/Release/`. On Windows, **`build.ps1`** produces
all three release artifacts in `dist/`: the plugin DLL, the one-click bundle zip, and the installer `.exe`
(built with the built-in IExpress, wrapping `installer/install.ps1` + the bundle - ~0.8 MB). It derives the
version from the csproj, so bumping `<Version>` there updates the artifact names too.

The mod targets `netstandard2.1` and references BepInEx, 0Harmony, and the game's
`Assembly-CSharp` / `Facepunch.Steamworks.Win64` / `UnityEngine` / `Unity.InputSystem` assemblies.

---

## How it works (technical)

- **Lobby layout** - a Harmony postfix on the local and online character-select `Start` clones the authored
  slot boxes up to the target and lays them out with a self-calibrating spacing/scale computed from the
  real authored positions. A per-frame pass hides whichever state panels are not a box's current menu
  state, so scaled joined players render cleanly.
- **6-8 netcode (experimental)** - a mod-owned `RosterEx` packet carries the full line-up; the host sends
  it and modded clients start from it. `Host.ProcessNetworkPackets` is re-implemented (byte-identical for
  players 1-4) to capture players 5-8's input into a parallel buffer, applied via a one-instruction IL
  injection in `Host.Update`. The Steam lobby cap, team colours, and per-map spawn points are extended to
  fit. Everything is gated behind `ExperimentalNetworked8` and disengages to vanilla on any error.
- **LAN fix** - In `Awake`, `EnsureWebRtcDll()` copies `steamwebrtc64.dll` from the Steam client
  (located via `HKCU\Software\Valve\Steam\SteamPath`, with `%ProgramFiles%` fallbacks) into the game
  folder if it isn't already there, so Steam's networking can load the ICE engine. Then a Harmony postfix
  on `Steamworks.SteamClient.Init` sets the global config values `P2P_Transport_ICE_Enable = 0x7fffffff`,
  `P2P_Transport_ICE_Penalty = 0`, and `P2P_STUN_ServerList` via the Facepunch wrapper.
- **Keybindings** - Saved as `InputControl.path` strings (PlayerPrefs) when a rebind completes
  (`KeyBindButton.UpdateKeybind`), and re-applied for keyboard players in `InputUpdater.Init` if they
  haven't rebound this session.
- **Powerups** - The chosen ability index is saved (`SelectAbility.UpdatePlayerInit`) and pre-selected
  when a player freshly joins character-select (`CharacterSelectBox.OnEnterSelect`).
- **Overlay / badge** - The overlay reads each peer's `Connection.DetailedStatus()` to classify the route
  (a "data center" line = RELAY; a private IP = DIRECT/LAN). The badge is a standalone text element placed
  relative to the rendered version number in a postfix on `printText.Awake` (it never modifies the version
  label, and runs *after* `Constants.version` is captured, so lobby version-matching is untouched).

Per-frame work (overlay, F8, route logging) is driven from a Harmony hook on `SteamManager.Update`,
because this game never ticks a BepInEx plugin's own `Update()`/`OnGUI()`. The LAN-fix patch is applied
first and in isolation, so a failure in any other patch can never disable it.

---

## Compatibility & safety

- Does not modify any game files; it's a standard BepInEx plugin. (It does copy Valve's own
  `steamwebrtc64.dll` into the game folder to enable direct connections.)
- With `ExperimentalNetworked8` off, online play and the netcode are byte-for-byte vanilla - all the
  6-8-player patches are gated behind the flag.
- The LAN fix only changes how packets are *routed*, not their contents - safe for the deterministic
  lockstep netcode (no desyncs).
- Keybindings and powerup defaults are local UI state and are never sent over the network.

---

## Disclaimer

Unofficial and not affiliated with or endorsed by the developer of Bopl Battle. Provided as-is under
the MIT License (see [LICENSE](LICENSE)). It only contains original mod code - no game assets.
