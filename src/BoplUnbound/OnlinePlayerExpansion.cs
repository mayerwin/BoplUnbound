using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.UI;

namespace BoplUnbound
{
    // ================================================================================================
    // ONLINE lobby (ChSelect_online) expansion.
    //
    // The online lobby is structured differently from the local one: there is a single local
    // CharacterSelectBox (the local player's full box) plus a networkPlayerBoxes[] array of
    // display-only CSBox_online remotes and a parallel loadingCircles[] array. Vanilla ships 1 local
    // + 3 remote = 4 slots.
    //
    // This file:
    //   1. Clones the remote box + loading-circle arrays up to the target count and lays ALL slots
    //      (local + remotes) out in one centred row with the same self-calibrating layout engine used
    //      for the local scene (LobbyLayoutMath).
    //   2. Provides StatePanels: a per-frame "hide whichever state containers are NOT the box's current
    //      menuState" pass so a scaled-down box never reveals a panel parked off-screen for an inactive
    //      state (used by BOTH the local and online scenes).
    //   3. Raises the team auto-assign loops (for b = 1; b < 4) to the target, and logs the real
    //      PlayerColors / TeamColors counts at runtime.
    //
    // ALL of the geometry/cloning work here is gated behind the experimental flag, because going past
    // 4 players online only makes sense together with the netcode extension (NetcodeExpansion), and for
    // <= 4 players the layout is a no-op (authored positions returned unchanged). With the flag off the
    // online lobby is byte-for-byte vanilla.
    // ================================================================================================

    // ------------------------------------------------------------------------------------------------
    // Shared: hide the state containers that are not part of a CharacterSelectBox's current menuState.
    // ------------------------------------------------------------------------------------------------
    internal static class StatePanels
    {
        /// <summary>
        /// Show only the containers that belong to <paramref name="box"/>'s current menuState and hide
        /// the rest. A CharacterSelectBox parks every non-active state container off-screen (local
        /// y~=startHeight); once the box is scaled down those parked panels can drift back into view, so
        /// for scaled slots we hide them outright. This is the live-menuState generalisation of the
        /// preview-only "force join" pass, so a scaled JOINED player (showing select / ready / abilities)
        /// renders correctly too.
        ///
        /// Selectables are only ever HIDDEN here (never force-shown), so we don't fight the game's own
        /// enable/disable of unused ability slots (AdaptToNrOfAbilites).
        /// </summary>
        internal static void Apply(CharacterSelectBox box)
        {
            if (box == null) return;
            try
            {
                var s = box.menuState;
                bool join = s == CharSelectMenu.join;
                bool select = s == CharSelectMenu.select || s == CharSelectMenu.abilityGrid;
                bool ready = s == CharSelectMenu.ready || s == CharSelectMenu.trueReady;
                bool grid = s == CharSelectMenu.abilityGrid;

                SetGO(box.joinColor, join);
                SetGO(box.joinBorder, join);
                SetGO(box.selectColor, select);
                SetGO(box.selectBorder, select);
                SetGO(box.readyColor, ready);
                SetGO(box.readyBorder, ready);
                SetGO(box.readyPlayerNameText, ready);
                SetGO(box.abilityGrid, grid);
                SetGO(box.arrows, select);

                // Hide-only: when not in a select-ish state the ability selectables are parked, so pull
                // them out of view. When select-ish, leave them exactly as the game configured them.
                if (!select)
                {
                    var sel = box.selectables;
                    if (sel != null)
                        for (int i = 1; i < sel.Count; i++)
                            if (sel[i] != null && sel[i].gameObject.activeSelf) sel[i].gameObject.SetActive(false);
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] StatePanels.Apply: " + e.Message); }
        }

        private static void SetGO(Component c, bool active)
        {
            if (c != null && c.gameObject.activeSelf != active) c.gameObject.SetActive(active);
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Setup + per-frame layout for the online character-select.
    // ------------------------------------------------------------------------------------------------
    [HarmonyPatch(typeof(CharacterSelectHandler_online), "Start")]
    internal static class OnlineCharSelect_Start_Patch
    {
        // Runs before the handler's own team auto-assign loop, so the injected team colours (and the
        // raised loop bound that depends on their count) are in place first.
        private static void Prefix()
        {
            if (!PlayerExpansion.ExperimentalNetworked) return;
            ColorTeamAudit.EnsureTeamColors();
        }

        private static void Postfix(CharacterSelectHandler_online __instance)
        {
            if (!PlayerExpansion.ExperimentalNetworked) return;
            OnlineCharSelectLayout.Setup(__instance);
        }
    }

    [HarmonyPatch(typeof(CharacterSelectHandler_online), "Update")]
    internal static class OnlineCharSelect_Update_Patch
    {
        private static void Postfix(CharacterSelectHandler_online __instance)
        {
            if (!PlayerExpansion.ExperimentalNetworked) return;
            OnlineCharSelectLayout.TickPerFrame(__instance);
        }
    }

    internal static class OnlineCharSelectLayout
    {
        private static CharacterSelectHandler_online _handler;
        private static readonly List<CSBox_online> _netBoxes = new List<CSBox_online>();
        private static readonly List<Image> _circles = new List<Image>();

        private static float[] _baseCentersX;   // authored slot centres: [local, remote0, remote1, ...]
        private static float _boxWidth;
        private static float _rowY;
        private static Vector3 _baseScale = Vector3.one;
        private static int _baseCount = 4;
        private static bool _ready;
        private static bool _dumpPending;
        private static int _dumpFrames;

        private static readonly FieldInfo OriginalHeightsField =
            AccessTools.Field(typeof(AnimateInOutUI), "originalHeights");
        private static readonly FieldInfo CsboxAnimateInOutField =
            AccessTools.Field(typeof(CSBox_online), "animateInOut");

        internal static void Setup(CharacterSelectHandler_online handler)
        {
            try
            {
                _ready = false;
                _handler = handler;
                _netBoxes.Clear();
                _circles.Clear();

                var localBox = handler.characterSelectBox;
                var netBoxes = handler.networkPlayerBoxes;
                var circles = handler.loadingCircles;
                if (localBox == null || netBoxes == null || netBoxes.Length == 0)
                {
                    Plugin.Log.LogWarning("[Unbound] online lobby: missing local box or network boxes; skipping layout.");
                    return;
                }

                ColorTeamAudit.LogFromCsbox(netBoxes[0]);

                int target = PlayerExpansion.Target;
                _baseCount = 1 + netBoxes.Length; // vanilla: 1 local + 3 remote = 4
                var localRt = RT(localBox.transform);
                var netParent = netBoxes[0].transform.parent;

                // Authored geometry. Slot 0 = local box, slots 1.. = remote boxes. We read the real
                // authored anchoredPositions at runtime (self-calibrating) rather than hard-coding.
                _boxWidth = localRt.rect.width * Mathf.Abs(localRt.localScale.x);
                _baseScale = localRt.localScale;
                _rowY = localRt.anchoredPosition.y;
                _baseCentersX = new float[_baseCount];
                _baseCentersX[0] = localRt.anchoredPosition.x;
                for (int i = 0; i < netBoxes.Length; i++) _baseCentersX[i + 1] = RT(netBoxes[i].transform).anchoredPosition.x;

                if (localRt.parent != netParent)
                    Plugin.Log.LogWarning("[Unbound] online lobby: local box and network boxes have different parents; "
                        + "row layout assumes a shared coordinate space and may need per-parent mapping.");

                // One-time authored geometry (before we move anything) to understand the real scene layout.
                // Diagnostic only - useful when debugging the real 2-player case; off outside the dev preview.
                if (PlayerExpansion.DevAutoOnline)
                {
                    Plugin.Log.LogInfo("[Unbound] --- authored online geometry (untouched) ---");
                    DumpBox("authored local", localRt, localBox.gameObject.activeSelf, null);
                    for (int i = 0; i < netBoxes.Length; i++)
                        DumpBox($"authored remote {i}", RT(netBoxes[i].transform), netBoxes[i].gameObject.activeSelf, null);
                }

                Plugin.Log.LogInfo($"[Unbound] ChSelect_online: {_baseCount} authored slots (1 local + {netBoxes.Length} remote), "
                    + $"width={_boxWidth:F1}, rowY={_rowY:F1}, target={target}, "
                    + $"centersX=[{string.Join(", ", Array.ConvertAll(_baseCentersX, x => x.ToString("F0")))}]");

                // Collect existing, then clone remote boxes + loading circles up to target-1 each.
                for (int i = 0; i < netBoxes.Length; i++) _netBoxes.Add(netBoxes[i]);
                for (int i = 0; circles != null && i < circles.Length; i++) _circles.Add(circles[i]);

                int wantRemotes = target - 1;
                var circleParent = (circles != null && circles.Length > 0) ? circles[0].transform.parent : null;
                for (int i = netBoxes.Length; i < wantRemotes; i++)
                {
                    var clone = UnityEngine.Object.Instantiate(netBoxes[0].gameObject, netParent);
                    clone.name = $"NetworkPlayerBox_Unbound_{i}";
                    var csb = clone.GetComponent<CSBox_online>();
                    FixCloneAnimators(csb, netBoxes[0]);
                    _netBoxes.Add(csb);

                    if (circleParent != null && _circles.Count > 0)
                    {
                        var cclone = UnityEngine.Object.Instantiate(_circles[0].gameObject, circleParent);
                        cclone.name = $"LoadingCircle_Unbound_{i}";
                        var img = cclone.GetComponent<Image>();
                        img.enabled = false;
                        _circles.Add(img);
                    }
                }

                // Publish the grown arrays so the handler's own loops (which iterate .Length) drive them.
                handler.networkPlayerBoxes = _netBoxes.ToArray();
                if (_circles.Count >= _netBoxes.Count) handler.loadingCircles = _circles.ToArray();
                GrowAnimateOutDelays(handler, 1 + _netBoxes.Count);

                _ready = true;
                Plugin.Log.LogInfo($"[Unbound] ChSelect_online ready: {_netBoxes.Count} remote boxes, {_circles.Count} loading circles.");

                // Solo preview: pretend we're looking for players so the empty slots show their spinners and
                // TickPerFrame lays out the full target-wide row (otherwise a 1-player lobby is just 4 slots).
                if (PlayerExpansion.DevAutoOnline)
                {
                    SteamManager.currentlyLookingForPlayers = true;
                    _dumpPending = true;
                }
                TickPerFrame(handler); // place everything for the initial membership
            }
            catch (Exception e) { Plugin.Log.LogError("[Unbound] OnlineCharSelectLayout.Setup: " + e); _ready = false; }
        }

        /// <summary>
        /// Re-fit the row every frame to live lobby membership: 4 slots by default, expanding (spacing
        /// cut first, then uniform scale) as remotes appear, up to the target. Also runs the state-panel
        /// hide pass on the (scaled) local box so a joined+scaled local player renders cleanly.
        /// </summary>
        internal static void TickPerFrame(CharacterSelectHandler_online handler)
        {
            if (!_ready || _baseCentersX == null || handler == null) return;
            try
            {
                int connected = 0;
                var mgr = SteamManager.instance;
                if (mgr != null && mgr.connectedPlayers != null) connected = mgr.connectedPlayers.Count;
                bool looking = SteamManager.currentlyLookingForPlayers;

                // Don't fight the exit animation: the handler disables the local box while animating back
                // to the main menu (and slides its root off-centre), so leave positions alone then.
                var localBox = handler.characterSelectBox;
                if (localBox == null || !localBox.enabled) return;

                // 4 slots by default, growing with live membership up to the target (spacing cut first, then
                // uniform scale). For n <= baseCount ComputeRow returns the authored positions unchanged, so a
                // normal <=4 lobby is pixel-identical to vanilla. The dev preview forces the full target row so
                // the whole path can be exercised solo. (`looking` kept for readability of the intent.)
                _ = looking;
                int n = PlayerExpansion.DevAutoOnline ? PlayerExpansion.Target : Mathf.Max(_baseCount, 1 + connected);
                n = Mathf.Clamp(n, _baseCount, PlayerExpansion.Target);

                var layout = LobbyLayoutMath.ComputeRow(_baseCentersX, _boxWidth, n, PlayerExpansion.SpacingCut);
                var scale = _baseScale * layout.Scale;

                // Slot 0 = local box.
                var localRt = RT(localBox.transform);
                localRt.anchoredPosition = new Vector2(layout.CentersX[0], _rowY);
                localRt.localScale = scale;
                if (n > _baseCount) StatePanels.Apply(localBox);

                // Slots 1.. = remote boxes. IMPORTANT: the empty remote boxes are authored parked off-screen
                // (root y~3000) and the game animates them into view on join, so we only move a remote box
                // once it actually holds a player (isVisible). Empty slots show a spinner in the row instead;
                // touching the parked box would drag its placeholder content on-screen.
                for (int i = 0; i < _netBoxes.Count; i++)
                {
                    var box = _netBoxes[i];
                    if (box == null) continue;
                    int slot = i + 1;
                    bool inRow = slot < n;

                    if (box.isVisible && inRow)
                    {
                        var rt = RT(box.transform);
                        rt.anchoredPosition = new Vector2(layout.CentersX[slot], _rowY);
                        rt.localScale = scale;
                    }

                    // Spinner (the handler enables it for open slots while looking for players). Place it in
                    // the row for shown slots; hide the extra cloned circles that fall outside the row.
                    if (i < _circles.Count && _circles[i] != null)
                    {
                        if (inRow)
                        {
                            var crt = _circles[i].rectTransform;
                            crt.anchoredPosition = new Vector2(layout.CentersX[slot], _rowY);
                            crt.localScale = scale;
                        }
                        else
                        {
                            _circles[i].enabled = false;
                        }
                    }
                }

                // Headless preview: after a few frames (so the scene has settled) log the online row geometry.
                if (_dumpPending && ++_dumpFrames > 20)
                {
                    _dumpPending = false;
                    DumpGeometry(n, scale.x);
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] OnlineCharSelectLayout.TickPerFrame: " + e.Message); }
        }

        private static void DumpGeometry(int n, float scale)
        {
            try
            {
                Plugin.Log.LogInfo($"[Unbound] --- online slot geometry dump (showing {n} of {1 + _netBoxes.Count}, scale={scale:F3}) ---");
                DumpBox("slot 0 (local)", RT(_handler.characterSelectBox.transform), _handler.characterSelectBox.gameObject.activeSelf, null);
                for (int i = 0; i < _netBoxes.Count; i++)
                {
                    if (_netBoxes[i] == null) continue;
                    bool spin = i < _circles.Count && _circles[i] != null && _circles[i].enabled;
                    DumpBox($"slot {i + 1} (remote,vis={_netBoxes[i].isVisible})", RT(_netBoxes[i].transform), _netBoxes[i].gameObject.activeSelf, spin);
                    if (i < _circles.Count && _circles[i] != null)
                        DumpBox($"  circle {i}", _circles[i].rectTransform, _circles[i].enabled, null);
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] online DumpGeometry: " + e.Message); }
        }

        private static void DumpBox(string label, RectTransform rt, bool active, bool? spinner)
        {
            var w = rt.position; // world
            Plugin.Log.LogInfo($"[Unbound]   {label}: active={active}{(spinner.HasValue ? " spin=" + spinner.Value : "")} "
                + $"anchoredPos=({rt.anchoredPosition.x:F0},{rt.anchoredPosition.y:F0}) world=({w.x:F1},{w.y:F1}) "
                + $"scale={rt.localScale.x:F3} anchorMin=({rt.anchorMin.x:F2},{rt.anchorMin.y:F2}) anchorMax=({rt.anchorMax.x:F2},{rt.anchorMax.y:F2}) "
                + $"pivot=({rt.pivot.x:F2},{rt.pivot.y:F2}) parent={rt.parent?.name}");
        }

        /// <summary>A clone is instantiated while the template's panels are parked off-screen, so its
        /// AnimateInOutUI components captured the wrong "on-screen" heights in Awake. Copy the template's
        /// real originalHeights onto every matching animator on the clone so AnimateIn/Out target the
        /// authored positions.</summary>
        private static void FixCloneAnimators(CSBox_online clone, CSBox_online template)
        {
            try
            {
                var tAnims = template.GetComponentsInChildren<AnimateInOutUI>(true);
                var cAnims = clone.GetComponentsInChildren<AnimateInOutUI>(true);
                int count = Mathf.Min(tAnims.Length, cAnims.Length);
                for (int i = 0; i < count; i++)
                {
                    var oh = OriginalHeightsField?.GetValue(tAnims[i]) as float[];
                    if (oh != null) OriginalHeightsField.SetValue(cAnims[i], (float[])oh.Clone());
                }
                // CSBox_online caches its own AnimateInOutUI in Awake; the clone's Awake already ran and
                // cached the clone's component, so nothing else to rewire.
                _ = CsboxAnimateInOutField;
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] FixCloneAnimators: " + e.Message); }
        }

        private static void GrowAnimateOutDelays(CharacterSelectHandler_online handler, int count)
        {
            try
            {
                var f = AccessTools.Field(typeof(CharacterSelectHandler_online), "animateOutDelays");
                if (f == null) return;
                var cur = f.GetValue(handler) as float[];
                if (cur != null && cur.Length >= count) return;
                var grown = new float[count];
                float last = 0f;
                for (int i = 0; i < count; i++)
                {
                    if (cur != null && i < cur.Length) last = cur[i];
                    grown[i] = last;
                }
                f.SetValue(handler, grown);
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] online GrowAnimateOutDelays: " + e.Message); }
        }

        private static RectTransform RT(Transform t) => t as RectTransform ?? t.GetComponent<RectTransform>();
    }

    // ------------------------------------------------------------------------------------------------
    // Task 3: verify the colour/team assets define enough entries, and raise the team auto-assign loops.
    // ------------------------------------------------------------------------------------------------
    internal static class ColorTeamAudit
    {
        internal static int PlayerColorCount = -1;
        internal static int TeamColorCount = -1;
        private static bool _logged;

        /// <summary>Scene-independent audit: find the loaded PlayerColors / TeamColors assets and log
        /// their lengths, so the colour/team count can be verified from the local character-select (which
        /// the headless capture harness reaches) without needing a live online lobby.</summary>
        internal static void LogFromResources()
        {
            if (_logged) return;
            try
            {
                var pcs = Resources.FindObjectsOfTypeAll<PlayerColors>();
                var tcs = Resources.FindObjectsOfTypeAll<TeamColors>();
                if (pcs == null || pcs.Length == 0 || tcs == null || tcs.Length == 0) return; // assets not loaded yet
                foreach (var p in pcs) PlayerColorCount = Mathf.Max(PlayerColorCount, p.Length);
                foreach (var t in tcs) TeamColorCount = Mathf.Max(TeamColorCount, t.Length);
                LogResult(pcs.Length + " PlayerColors asset(s), " + tcs.Length + " TeamColors asset(s)");
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] ColorTeamAudit.LogFromResources: " + e.Message); }
        }

        /// <summary>Read the real PlayerColors / TeamColors lengths off a CSBox_online (they are
        /// serialized on it) and log them once, so we know whether 8 distinct colours/teams exist.</summary>
        internal static void LogFromCsbox(CSBox_online box)
        {
            if (_logged || box == null) return;
            try
            {
                var pc = AccessTools.Field(typeof(CSBox_online), "playerColors")?.GetValue(box) as PlayerColors;
                var tc = AccessTools.Field(typeof(CSBox_online), "teamColors")?.GetValue(box) as TeamColors;
                if (pc != null) PlayerColorCount = Mathf.Max(PlayerColorCount, pc.Length);
                if (tc != null) TeamColorCount = Mathf.Max(TeamColorCount, tc.Length);
                LogResult("from CSBox_online");
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] ColorTeamAudit: " + e.Message); }
        }

        private static void LogResult(string source)
        {
            _logged = true;
            int target = PlayerExpansion.Target;
            // For up to `target` INDEPENDENT players (FFA) we need `target` distinct player colours (slimes are
            // tinted by player colour) AND `target` distinct teams. The maps ship 4 team colours + 4 team spawn
            // points; we inject the missing team colours here and synthesise the missing spawn points at level
            // load (SpawnExpansion), so 8-way FFA works. Team NUMBERS (not colours/positions) drive the sim.
            Plugin.Log.LogInfo($"[Unbound] colour/team audit ({source}): PlayerColors.Length={PlayerColorCount} "
                + $"(need >= {target}: {(PlayerColorCount >= target ? "OK" : "NOT ENOUGH")}), "
                + $"TeamColors.Length={TeamColorCount} (need >= {target}; {(TeamColorCount >= target ? "OK" : "injecting the rest")}).");
            if (PlayerColorCount >= 0 && PlayerColorCount < target)
                Plugin.Log.LogWarning($"[Unbound] only {PlayerColorCount} player colours defined; players beyond that "
                    + "would not have a distinct slime colour.");
        }

        /// <summary>Upper bound (exclusive) for the team auto-assign loops. Vanilla is the literal 4 (assign a
        /// distinct team among 1..3); we raise it to the target so up to 8 players each get their own team
        /// (FFA). Clamped to the number of team colours actually available (which EnsureTeamColors grows to
        /// the target) so downstream teamColors[team] lookups stay in range.</summary>
        internal static int TeamLoopBound()
        {
            int target = PlayerExpansion.Target;
            if (TeamColorCount > 0) target = Mathf.Min(target, TeamColorCount);
            return Mathf.Max(4, target);
        }

        private static bool _teamColorsEnsured;

        /// <summary>The game ships only 4 team colours; for up to 8 independent teams we grow the TeamColors
        /// asset(s) to the target with generated, visually distinct entries. Additive (indices 0..3 untouched)
        /// and cosmetic - team NUMBERS, not colours, drive the simulation - and only runs in experimental mode.
        /// Must run before the team auto-assign loops (called from a Start prefix).</summary>
        internal static void EnsureTeamColors()
        {
            if (_teamColorsEnsured) return;
            try
            {
                int target = PlayerExpansion.Target;
                var assets = Resources.FindObjectsOfTypeAll<TeamColors>();
                if (assets == null || assets.Length == 0) return; // not loaded yet; try again next scene
                foreach (var tca in assets)
                {
                    var arr = tca.teamColors;
                    if (arr == null || arr.Length >= target) continue;
                    int old = arr.Length;
                    var grown = new TeamColor[target];
                    Array.Copy(arr, grown, old);
                    for (int t = old; t < target; t++)
                    {
                        float hue = (0.13f + t * 0.61803399f) % 1f; // golden-ratio spacing -> distinct hues
                        grown[t] = new TeamColor
                        {
                            team = t,
                            border = Color.HSVToRGB(hue, 0.78f, 0.95f),
                            fill = Color.HSVToRGB(hue, 0.45f, 1.00f),
                            saturated = Color.HSVToRGB(hue, 0.90f, 0.85f),
                        };
                    }
                    tca.teamColors = grown;
                    Plugin.Log.LogInfo($"[Unbound] injected {target - old} team colour(s) into a TeamColors asset ({old} -> {target}).");
                }
                _teamColorsEnsured = true;
                TeamColorCount = target;
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] EnsureTeamColors: " + e.Message); }
        }
    }

    // Raise "for (byte b = 1; b < 4; b++)" -> "b < TeamLoopBound()" in the two team auto-assign sites, so up
    // to 8 players each auto-assign to their own team. Each method contains exactly one ldc.i4.4 (the loop
    // bound), so we replace the first occurrence.
    [HarmonyPatch(typeof(CharacterSelectHandler_online), "Start")]
    internal static class OnlineTeamLoop_Handler_Patch
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            => TeamLoopTranspiler.Raise(instructions, "CharacterSelectHandler_online.Start");
    }

    [HarmonyPatch(typeof(CSBox_online), "Init")]
    internal static class OnlineTeamLoop_Csbox_Patch
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            => TeamLoopTranspiler.Raise(instructions, "CSBox_online.Init");
    }

    internal static class TeamLoopTranspiler
    {
        internal static IEnumerable<CodeInstruction> Raise(IEnumerable<CodeInstruction> instructions, string where)
        {
            bool done = false;
            foreach (var ins in instructions)
            {
                if (!done && ins.opcode == OpCodes.Ldc_I4_4)
                {
                    done = true;
                    Plugin.Log.LogInfo($"[Unbound] raised team auto-assign bound in {where}.");
                    yield return new CodeInstruction(OpCodes.Call,
                        AccessTools.Method(typeof(ColorTeamAudit), nameof(ColorTeamAudit.TeamLoopBound)));
                }
                else
                {
                    yield return ins;
                }
            }
            if (!done) Plugin.Log.LogWarning($"[Unbound] team-loop bound (ldc.i4.4) not found in {where}; left unchanged.");
        }
    }
}
