# BoplUnbound - status

Goal: let Bopl Battle run more than 4 players (target 6-8), with a lobby that shows 4 slots
by default and, as extra players appear, first tightens the spacing then scales every slot down
so they always fit.

BoplUnbound is a separate mod from BoplFix. For now it is a full copy of BoplFix (LAN fix, powerup
+ keybind persistence, badge) plus the player-count work below. The BoplFix-specific fixes can be
stripped later so the two mods stay cleanly separated.

## What works today (verified)

**Dynamic lobby layout - LOCAL "Play" character-select.** Done and visually confirmed.
- Raises `Constants.MAX_PLAYERS` to the target (default 8) and grows the `occupiedRectangles` /
  `deviceIds` slot arrays to match.
- Clones the 4 authored character-select boxes up to the target count, then lays all shown slots out
  in one centred row. The math is self-calibrating (it reads the real authored slot positions at
  runtime, so it does not hard-code any scene coordinates):
  - `<= 4` slots: authored positions, untouched (pixel-identical to vanilla).
  - `>= 5` slots: spacing is cut by `LobbySpacingCutPercent` (20%), then every slot is scaled with the
    spacing so N slots exactly fill the same width the 4 slots used. Result: scale 0.8 at 5 slots down
    to 0.5 at 8 slots, always fitting.
- Verified with screenshots at 4, 6 and 8 slots (evenly spaced, correctly sized, correct vertical
  position). See the dev preview below to reproduce.

Build: `./build.ps1` (or `dotnet build src/BoplUnbound/BoplUnbound.csproj -c Release`). Loads clean,
no exceptions, all Harmony patches apply.

### Try it yourself (dev preview)
In `BepInEx/config/com.boplunbound.cfg`, set `[Multiplayer] DevLayoutPreview = true`. Launch, open
local **Play**, then press **F6 / F5** to add / remove a slot (4-8) and watch the row re-fit. F7 logs
slot geometry. (`DevAutoDumpCharSelect = true` + `DevAutoDumpSlots = N` makes it auto-open the scene
and lay out N slots - used for headless screenshotting.)

## What is NOT done yet

1. **Online lobby layout (`ChSelect_online`).** The user's real target is *networked* games. The online
   lobby is structured differently from local: one local `CharacterSelectBox` plus a
   `networkPlayerBoxes[]` array (+ parallel `loadingCircles[]`) for remote players, all serialised in
   the scene. The same layout engine applies, but it needs those arrays extended/cloned and driven by
   lobby membership. Not yet implemented (and hard to preview solo - needs a second player to make a
   remote box appear).

2. **Scaled slots in the *joined* state.** The preview forces every extra slot into the empty
   "CLICK TO JOIN" state, because a `CharacterSelectBox` parks its non-active state panels
   (select / ready / ability-grid) off-screen at local y~=3000, and scaling a box down pulls them into
   view. For real joined players (who show a character + abilities) the layout needs a
   "hide whichever state panels are not the current `menuState`" pass applied continuously, not the
   one-shot force-join used by the preview.

3. **8 distinct player colours.** Empty slots are all the generic blue join prompt, so colour was not
   needed for the preview. Real 8-player games need 8 distinct colours/team-colours - verify the
   `PlayerColors` / `TeamColors` assets actually define >= 8 (log their `.Length` at runtime), and the
   team auto-assign loops (`for b = 1; b < 4`) in `CharacterSelectHandler_online.Start` and
   `CSBox_online.Init` need to go to the target count.

4. **THE BIG ONE - the networked start protocol is hard-capped at 4.** This is the real reason Bopl is
   4-player online, and it cannot be fixed by the lobby/layout work above:
   - `StartRequestPacket` is a fixed 105-byte wire packet with exactly `p1_`..`p4_` fields
     (`NetworkTools.startRequestPacketSize = 105`, `EncodeStartRequest` / `ReadStartRequest`).
   - `SteamManager.StartHostedGame` / `HostGame` fill `p1..p4`; `CharacterSelectHandler_online.ForceStartGame`
     calls `InitPlayer(1..4)` in four hard-coded blocks; the replay encoder does the same.
   - The Steam lobby is created with `CreateLobbyAsync(4)` (in `SteamManager.CreateFriendLobby`).
   - Good news: the per-frame input sync is already per-player (`Host` iterates `List<Client>` by
     `PlayerId`), so the hot path is mostly dynamic - but watch the `switch(playerId){case 1..4}` blocks
     in `Host.cs`, and note replays are fixed-4.

   Extending this to 8 means changing the start-handshake wire format (carry `p5..p8`, e.g. a replacement
   packet) consistently on **every** client, updating all the `p1..p4` fill/read/init sites, and raising
   the lobby cap. It is a real netcode change, byte-compatible across clients, and **cannot be tested
   without 6-8 machines/accounts**. It should be built behind an experimental flag and tested live.

## Rough effort estimate for full networked 6-8

Days, not hours: online lobby layout (~0.5d), colours/teams (~0.5d), the start-protocol extension +
all the `p1..p4` sites + lobby cap (~2-4d and the riskiest), plus multi-machine test cycles. The lobby
layout - the visible "wow" part - is the piece that is already working.

## Testing notes
- The display here is 175% DPI; screenshot tooling must be DPI-aware or it silently crops to the
  top-left. The game window can be captured with `PrintWindow(..., PW_RENDERFULLCONTENT)` even when the
  desktop is locked.
- During dev, `BoplFix.dll` was moved aside to `BoplFix.dll.bak` in the game's `BepInEx/plugins` and
  `BoplUnbound.dll` installed, so only one of the two patches the game at a time.
