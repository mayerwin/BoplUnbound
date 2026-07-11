# BoplUnbound - status

Goal: let Bopl Battle run more than 4 players (target 6-8), with a lobby that shows 4 slots
by default and, as extra players appear, first tightens the spacing then scales every slot down
so they always fit - and, behind an experimental flag, the netcode to actually run 6-8 players
over the network.

BoplUnbound is a separate mod from BoplFix. For now it is a full copy of BoplFix (LAN fix, powerup
+ keybind persistence, badge) plus the player-count work below. The BoplFix-specific fixes can be
stripped later so the two mods stay cleanly separated.

## What works today (verified solo)

**1. Dynamic lobby layout - LOCAL "Play" character-select.** Done and visually confirmed.
- Raises `Constants.MAX_PLAYERS` to the target (default 8) and grows the `occupiedRectangles` /
  `deviceIds` slot arrays to match.
- Clones the 4 authored character-select boxes up to the target count, then lays all shown slots out
  in one centred row. The math is self-calibrating (reads the real authored slot positions at runtime):
  - `<= 4` slots: authored positions, untouched (pixel-identical to vanilla).
  - `>= 5` slots: spacing is cut by `LobbySpacingCutPercent` (20%), then every slot is scaled with the
    spacing so N slots exactly fill the same width the 4 slots used (scale 0.8 at 5 slots -> 0.5 at 8).
- Verified with screenshots at 4, 6 and 8 slots. See `docs/screenshots/`.

**2. Joined-state scaling (`StatePanels`).** Done. The preview used to force every extra slot into the
empty "CLICK TO JOIN" state because a `CharacterSelectBox` parks its non-active state panels
(select / ready / ability-grid) off-screen and scaling pulls them into view. That is replaced with a
per-frame pass (`StatePanels.Apply`, driven from `Plugin.Tick`) that hides whichever state containers
are NOT the box's current `menuState`, so a *joined* player who is mid-select / ready / picking
abilities also renders cleanly when scaled. Applies to both the local and online scenes.

**3. Colours / teams.** Done, and it surfaced a real asset limit:
- Runtime audit logs the real counts: **`PlayerColors.Length = 12`** (>= 8, fine - 8 players get 8
  distinct slime colours, which is what the in-game slimes are tinted by) but **`TeamColors.Length = 4`**.
- The team auto-assign loops (`for b = 1; b < 4`) in `CharacterSelectHandler_online.Start` and
  `CSBox_online.Init` are raised to the target via IL transpilers (both confirmed patched in the log).
- Because only 4 team colours ship, the mod **injects the missing team colours at runtime** (grows the
  `TeamColors` asset to the target with generated, visually distinct entries; additive, cosmetic, gated
  behind the experimental flag) so 8 distinct teams are actually possible. Confirmed in the log:
  `injected 4 team colour(s) into a TeamColors asset (4 -> 8)`.

**4. Online lobby layout (`ChSelect_online`).** Implemented; **engine proven by geometry log**, full
visual needs a 2nd player.
- One local `CharacterSelectBox` (slot 0) + a `networkPlayerBoxes[]` array of `CSBox_online` remotes
  (+ parallel `loadingCircles[]`). The mod clones the remote box + circle arrays up to the target and
  runs the same layout engine; it grows with live membership (4 by default, expanding as remotes join).
- Scene-structure gotcha (diagnosed and handled): the remote boxes are authored **parked off-screen at
  y~3000** and the game animates them in on join, so the mod only repositions a remote box once it
  actually holds a player (`isVisible`); empty slots show their spinner in the row instead. All boxes
  share the `Rectangles` parent with centre anchors, so one coordinate space works.
- The dev preview (`DevAutoOnline = true`) solo-hosts the online scene and lays out the full 8-wide row;
  the geometry log shows all 8 slots evenly spaced (world x 823..2689, step ~311, one row). The empty
  slots' spinner Images render faintly solo (they want real matchmaking state), so the *visible* proof of
  boxes-in-the-row is the one thing that still wants a second player.

Build: `./build.ps1` (or `dotnet build src/BoplUnbound/BoplUnbound.csproj -c Release`). Loads clean,
no exceptions; with the flag off every Harmony patch that touches online/netcode is skipped, so default
play is byte-for-byte vanilla. With the flag on, all 10 netcode patches + both team transpilers + the
`Host.Update` IL injection apply cleanly (confirmed in the log).

### Try it yourself (dev previews)
In `BepInEx/config/com.boplunbound.cfg`:
- `[Multiplayer] DevLayoutPreview = true` -> open local **Play**, press **F6 / F5** to add / remove a
  slot (4-8) and watch the row re-fit. **F7** logs slot geometry.
- `DevAutoDumpCharSelect = true` + `DevAutoDumpSlots = N` -> headless: auto-open local Play, lay out N.
- `DevAutoOnline = true` -> headless: auto-open the ONLINE lobby (solo-host) and lay out the target row.

## THE NETCODE (experimental, behind `ExperimentalNetworked8`, default OFF)

The real reason Bopl is 4-player online is the protocol, not the lobby. Implemented in
`NetcodeExpansion.cs`, entirely behind the flag. Because this is a Harmony mod we cannot widen the
game's `StartRequestPacket` (fixed 105-byte, p1..p4) or `InputPacketQuad` (p1..p4) structs, so:

- **Roster:** a mod-owned **`RosterEx`** packet (up to 8 players, unique 119-byte wire size + magic
  header `"BU8!"`) carries the full line-up. The host sends it (`HostGame` / `HostNextLevel` postfix);
  modded clients receive it (`SteamSocket.OnMessage` prefix) and, in experimental mode, ignore the
  vanilla 105-byte start packet and start from the roster. `ForceStartGame` and `InitNetworkClient` are
  re-implemented to build an N-player roster + client list from it.
- **Live input:** `Host.ProcessNetworkPackets` is re-implemented (faithful to vanilla for p1..p4, so
  those players stay byte-identical) to also capture players 5..8's input into a parallel buffer in
  lockstep with the game's own `InputBuffer`; a one-line IL injection in `Host.Update` (anchored on the
  `previousInputQuad = item` store) applies that buffer to players 5..8 right before each sim tick.
  Only games that actually exceed 4 players take this path (`IsActive`); a 4-player game runs vanilla.
- **Lobby cap:** the Steam lobby member limit is raised from 4 to the target (`OnLobbyCreatedCallback`
  postfix; confirmed `raised lobby member limit to 8`).

Every patch is defensive (try/catch, disengages to vanilla on any error) so a failure can never desync
players 1..4. It is gated so with the flag off nothing here is even patched.

## What still needs the multi-machine test (cannot be done solo)

This is the honest list of what a real 6-8 machine/account session must verify:

1. **The roster handshake round-trips.** Host with 5-8 players; every client should start into an
   N-player game with the correct colours/teams/abilities per player (watch the log:
   `sent RosterEx (N players)`, `received RosterEx`, `started an N-player game`).
2. **Players 5-8 actually move and stay in sync** (the parallel-buffer + `Host.Update` injection). Watch
   for desyncs (the game logs "Desync occured"); the sim for players 1-4 should be unaffected either way.
3. **Determinism over a full match**, including level transitions (`HostNextLevel` re-sends the roster;
   abilities for 5-8 are re-applied in `ForceLoadNextLevel` postfix).
4. **The online lobby row with real joined players** - boxes (not just spinners) laid out + scaled in
   the row, joining/leaving mid-lobby, the exit animation.
5. **Known refinements to check under load:** players 5-8's `targetDelayBufferSize` is not yet folded
   into the adaptive-delay max (line ~981 of `Host.Update` only reads p1..p4), so a high-ping 5-8 player
   may stall/stutter rather than grow everyone's buffer - a smoothness issue, not (expected to be) a
   desync. Replays remain fixed-4 (`InputPacketQuad`); >4 replays are out of scope for now.

**All players must run this mod with `ExperimentalNetworked8 = true`** - it changes the wire format.

## Testing notes
- The display here is 175% DPI; screenshot tooling must be DPI-aware or it silently crops to the
  top-left. The game window can be captured with `PrintWindow(..., PW_RENDERFULLCONTENT)` even when the
  desktop is locked. Harness: `scripts/capture.ps1` (local dump) and the inline online-capture flow.
- During dev, `BoplFix.dll` was moved aside to `BoplFix.dll.bak` in the game's `BepInEx/plugins` and
  `BoplUnbound.dll` installed, so only one of the two patches the game at a time.
