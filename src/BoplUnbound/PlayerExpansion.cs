using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;

namespace BoplUnbound
{
    // ============================================================================================
    // BoplUnbound: expand Bopl Battle beyond its built-in 4-player limit.
    //
    // This file contains the parts that are safe to develop and verify WITHOUT a live multiplayer
    // session: raising the player-count caps, and the dynamic lobby layout (show 4 slots by
    // default; when a 5th+ slot appears, first tighten the spacing, then scale every element down
    // just enough that they all still fit the original row). The layout math is a pure function so
    // it can be self-tested from a log at boot; the Unity application clones the extra slot objects
    // and positions/scales them.
    //
    // NOTE: the networked *simulation* still starts from a fixed 4-player wire packet
    // (StartRequestPacket, p1..p4). Actually running 6-8 players over the network needs that packet
    // protocol extended on every client and cannot be tested here. That work is deliberately NOT in
    // this file; see STATUS.md.
    // ============================================================================================
    internal static class PlayerExpansion
    {
        // Config (bound in Plugin.Awake).
        internal static int TargetPlayers = 8;      // desired maximum (clamped 4..8)
        internal static float SpacingCutPercent = 20f; // "first reduce the spacing between players by 20%"
        internal static bool DevPreviewEnabled = false; // F5/F6 to cycle visible slot count; F7 dumps geometry
        internal static bool DevAutoDump = false;   // headless: after boot, load CharacterSelect + dump + lay out
        internal static int DevAutoDumpSlots = 8;   // how many slots the headless dump should display
        internal static bool DevAutoOnline = false; // headless: after boot, open ChSelect_online (solo-host) + lay out

        // Master switch for the EXPERIMENTAL networked 6-8 mode: online lobby layout + the p5..p8 wire
        // protocol extension + the raised Steam lobby cap. Default OFF, so with it off the online lobby
        // and netcode are byte-for-byte vanilla. Needs EVERY player to run this mod with it on, and
        // real multi-machine testing. Gated so solo/normal play is never affected.
        internal static bool ExperimentalNetworked = false;

        internal static int Target => Mathf.Clamp(TargetPlayers, 4, 8);
        internal static float SpacingCut => Mathf.Clamp01(SpacingCutPercent / 100f);

        /// <summary>
        /// Raise the mutable caps as early as possible. These are all rendering/lookup sized arrays and
        /// a plain int; setting them does not by itself change the deterministic simulation.
        /// </summary>
        internal static void ApplyCaps()
        {
            try
            {
                int n = Target;
                Constants.MAX_PLAYERS = Mathf.Max(Constants.MAX_PLAYERS, n);

                if (CharacterSelectBox.occupiedRectangles == null || CharacterSelectBox.occupiedRectangles.Length < n)
                    CharacterSelectBox.occupiedRectangles = new bool[n];
                if (CharacterSelectBox.deviceIds == null || CharacterSelectBox.deviceIds.Length < n)
                    CharacterSelectBox.deviceIds = new int[n];

                Plugin.Log.LogInfo($"[Unbound] caps raised: MAX_PLAYERS={Constants.MAX_PLAYERS}, "
                    + $"occupiedRectangles[{CharacterSelectBox.occupiedRectangles.Length}], deviceIds[{CharacterSelectBox.deviceIds.Length}]");
            }
            catch (Exception e) { Plugin.Log.LogError("[Unbound] ApplyCaps failed: " + e); }
        }
    }

    // ----------------------------------------------------------------------------------------------
    // Pure layout math (no Unity state) so it can be reasoned about and self-tested from a log.
    // ----------------------------------------------------------------------------------------------
    internal struct RowLayout
    {
        public float[] CentersX; // new center X per slot, length == n
        public float Scale;      // uniform scale for every element (1.0 for n <= base count)
        public float Spacing;    // final center-to-center spacing
    }

    internal static class LobbyLayoutMath
    {
        /// <summary>
        /// Lay out n slots in a horizontal row centred where the original base row was, sized so the
        /// n slots occupy the same footprint the base row did.
        ///
        /// The slots visually butt up against each other, so a slot's on-screen width is essentially
        /// the authored center-to-center spacing s0 (its 100px RectTransform is tiny compared to the
        /// coloured panel + ability grid it contains). We therefore drive the layout off spacing, not
        /// the RectTransform width: the base row occupies baseCount*s0, and we scale every slot (size
        /// and spacing together) so n of them fill that same width. The 20% spacing cut is applied
        /// first, which is exactly enough to fit the 5th slot at ~0.8 scale; 6/7/8 scale down further.
        ///
        /// For n &lt;= baseCount the authored centers are returned unchanged (pixel-identical default).
        /// </summary>
        internal static RowLayout ComputeRow(float[] baseCentersX, float boxWidth, int n, float spacingCut)
        {
            int baseCount = baseCentersX.Length;
            float leftMost = baseCentersX[0], rightMost = baseCentersX[0];
            for (int i = 1; i < baseCount; i++)
            {
                if (baseCentersX[i] < leftMost) leftMost = baseCentersX[i];
                if (baseCentersX[i] > rightMost) rightMost = baseCentersX[i];
            }
            float rowCenter = (leftMost + rightMost) * 0.5f;
            float s0 = baseCount > 1 ? (rightMost - leftMost) / (baseCount - 1) : Mathf.Max(boxWidth, 1f);

            var centers = new float[n];

            if (n <= baseCount)
            {
                // Default look: authored centers, unchanged.
                for (int i = 0; i < n; i++) centers[i] = baseCentersX[i];
                return new RowLayout { CentersX = centers, Scale = 1f, Spacing = s0 };
            }

            // Step 1: tighten spacing by spacingCut. Step 2: if still too wide for the base footprint,
            // shrink spacing (and slots with it) so n slots exactly fill baseCount*s0.
            float cutSpacing = s0 * (1f - spacingCut);
            float fitSpacing = (float)baseCount / n * s0;   // n slots of this spacing fill baseCount*s0
            float spacing = Mathf.Min(cutSpacing, fitSpacing);
            float scale = spacing / s0;                     // slots scale with the spacing (constant gap ratio)

            for (int i = 0; i < n; i++)
                centers[i] = rowCenter + (i - (n - 1) / 2f) * spacing;

            return new RowLayout { CentersX = centers, Scale = scale, Spacing = spacing };
        }

        /// <summary>Log the computed layout for n = baseCount..8 against synthetic geometry, so the
        /// algorithm can be verified from the BepInEx log without a live scene.</summary>
        internal static void SelfTest()
        {
            try
            {
                // Synthetic 4-slot row: centers at -600,-200,200,600 (spacing 400). Slots butt up, so a
                // slot's footprint ~= spacing; the base row occupies baseCount*s0 = 4*400 = 1600.
                float[] baseCenters = { -600f, -200f, 200f, 600f };
                float s0 = 400f, footprint = 1600f;
                float cut = PlayerExpansion.SpacingCut;
                Plugin.Log.LogInfo($"[Unbound] layout self-test (base spacing={s0}, footprint={footprint}, spacingCut={cut:P0}):");
                for (int n = 4; n <= 8; n++)
                {
                    var r = LobbyLayoutMath.ComputeRow(baseCenters, 100f, n, cut);
                    float occupied = n * r.Spacing;                         // n slots each ~spacing wide
                    float left = r.CentersX[0] - r.Spacing * 0.5f;
                    float right = r.CentersX[n - 1] + r.Spacing * 0.5f;
                    Plugin.Log.LogInfo($"[Unbound]   n={n}: scale={r.Scale:F3} spacing={r.Spacing:F1} "
                        + $"footprint={occupied:F0} edges=[{left:F0}..{right:F0}] "
                        + $"fits={(occupied <= footprint + 0.5f)}");
                }
            }
            catch (Exception e) { Plugin.Log.LogError("[Unbound] SelfTest failed: " + e); }
        }
    }

    // ----------------------------------------------------------------------------------------------
    // Local "CharacterSelect" scene: clone the 4 authored slot boxes up to Target, and lay them out.
    // Verifiable headlessly (clean clone + logged geometry); the visual polish is a dev-preview the
    // user drives with F5/F6 when a screen is available.
    // ----------------------------------------------------------------------------------------------
    [HarmonyPatch(typeof(CharacterSelectHandler), "Start")]
    internal static class LocalCharSelect_Start_Patch
    {
        private static void Postfix(CharacterSelectHandler __instance)
        {
            LocalCharSelectLayout.Setup(__instance);
        }
    }

    internal static class LocalCharSelectLayout
    {
        internal static CharacterSelectHandler Handler;
        internal static readonly List<CharacterSelectBox> Boxes = new List<CharacterSelectBox>();
        private static float[] _baseCentersX;   // authored centers of the original boxes
        private static float _boxWidth;
        private static float _rowY;
        private static Vector3 _baseScale = Vector3.one;
        internal static int VisibleCount = 4;
        private static int _baseCount = 4;

        private static readonly FieldInfo AnimateOutDelaysField =
            AccessTools.Field(typeof(CharacterSelectHandler), "animateOutDelays");
        // AnimateInOutUI stores each transform's authored on-screen Y here (captured in its Awake).
        private static readonly FieldInfo OriginalHeightsField =
            AccessTools.Field(typeof(AnimateInOutUI), "originalHeights");

        internal static void Setup(CharacterSelectHandler handler)
        {
            try
            {
                Handler = handler;
                Boxes.Clear();
                ColorTeamAudit.LogFromResources(); // task 3: log real PlayerColors/TeamColors counts from the local scene
                var orig = handler.characterSelectBoxes;
                if (orig == null || orig.Length == 0) { Plugin.Log.LogWarning("[Unbound] no character select boxes to lay out."); return; }
                _baseCount = orig.Length;
                foreach (var b in orig) Boxes.Add(b);

                // Capture the authored geometry BEFORE we touch anything.
                var rt0 = RT(orig[0]);
                _boxWidth = rt0.rect.width * Mathf.Abs(rt0.localScale.x);
                _baseScale = rt0.localScale;
                _rowY = rt0.anchoredPosition.y;
                _baseCentersX = new float[_baseCount];
                for (int i = 0; i < _baseCount; i++) _baseCentersX[i] = RT(orig[i]).anchoredPosition.x;

                Plugin.Log.LogInfo($"[Unbound] CharacterSelect: {_baseCount} authored boxes, width={_boxWidth:F1}, rowY={_rowY:F1}, "
                    + $"centersX=[{string.Join(", ", Array.ConvertAll(_baseCentersX, x => x.ToString("F0")))}], target={PlayerExpansion.Target}");

                // Clone up to Target so the extra slots exist (hidden until shown).
                int target = PlayerExpansion.Target;
                var parent = rt0.parent;
                for (int i = _baseCount; i < target; i++)
                {
                    var clone = UnityEngine.Object.Instantiate(orig[0].gameObject, parent);
                    clone.name = $"CharacterSelectBox_Unbound_{i}";
                    var csb = clone.GetComponent<CharacterSelectBox>();
                    csb.RectangleIndex = i;
                    SettleCloneJoin(csb, orig[0]);
                    Boxes.Add(csb);
                    clone.SetActive(false);
                }

                // Grow the handler's box array + the parallel animateOutDelays so the game's own loops
                // stay in-bounds when they iterate characterSelectBoxes.Length.
                handler.characterSelectBoxes = Boxes.ToArray();
                GrowAnimateOutDelays(handler, Boxes.Count);

                VisibleCount = _baseCount; // show 4 by default
                ApplyLayout(VisibleCount);
                Plugin.Log.LogInfo($"[Unbound] CharacterSelect ready with {Boxes.Count} slot objects (showing {VisibleCount}).");

                // Headless diagnostics: also compute+apply the full target layout against the REAL scene
                // geometry so a log run (no visible screen) proves cloning + layout work end to end.
                if (PlayerExpansion.DevAutoDump)
                {
                    ApplyLayout(Mathf.Clamp(PlayerExpansion.DevAutoDumpSlots, 1, Boxes.Count));
                    DumpGeometry();
                }
            }
            catch (Exception e) { Plugin.Log.LogError("[Unbound] LocalCharSelectLayout.Setup: " + e); }
        }

        /// <summary>Recursively log a box's child tree (name, active, Y, graphic) to identify what renders
        /// the ability panel, so it can be hidden precisely rather than by guesswork.</summary>
        internal static void DumpHierarchy(Transform t, int depth)
        {
            try
            {
                string indent = new string(' ', depth * 2);
                var rt = t as RectTransform;
                string pos = rt != null ? $"y={rt.anchoredPosition.y:F0}" : "";
                var img = t.GetComponent<UnityEngine.UI.Graphic>();
                string gfx = img != null ? ("[" + img.GetType().Name + (img.enabled ? "" : ":off") + "]") : "";
                Plugin.Log.LogInfo($"[Unbound] tree {indent}{t.name} active={t.gameObject.activeSelf} {pos} {gfx}");
                if (depth >= 2) return; // two levels deep is enough to spot the panel container
                for (int i = 0; i < t.childCount; i++) DumpHierarchy(t.GetChild(i), depth + 1);
            }
            catch { }
        }

        /// <summary>Log every slot's live position/scale (for headless verification of the layout).</summary>
        internal static void DumpGeometry()
        {
            try
            {
                Plugin.Log.LogInfo($"[Unbound] --- slot geometry dump (showing {VisibleCount} of {Boxes.Count}) ---");
                for (int i = 0; i < Boxes.Count; i++)
                {
                    var box = Boxes[i];
                    if (box == null) { Plugin.Log.LogInfo($"[Unbound]   slot {i}: <null>"); continue; }
                    var rt = RT(box);
                    Plugin.Log.LogInfo($"[Unbound]   slot {i}: active={box.gameObject.activeSelf} "
                        + $"pos=({rt.anchoredPosition.x:F0},{rt.anchoredPosition.y:F0}) scale={rt.localScale.x:F3} "
                        + $"rectW={rt.rect.width:F0} rectIndex={box.RectangleIndex}");
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] DumpGeometry: " + e.Message); }
        }

        /// <summary>Show the first k boxes laid out per the spec; hide the rest.</summary>
        internal static void ApplyLayout(int k)
        {
            if (_baseCentersX == null || Boxes.Count == 0) return;
            k = Mathf.Clamp(k, 1, Boxes.Count);
            VisibleCount = k;
            var layout = LobbyLayoutMath.ComputeRow(_baseCentersX, _boxWidth, k, PlayerExpansion.SpacingCut);
            for (int i = 0; i < Boxes.Count; i++)
            {
                var box = Boxes[i];
                if (box == null) continue;
                bool show = i < k;
                if (box.gameObject.activeSelf != show) box.gameObject.SetActive(show);
                if (!show) continue;
                // When expanded past the authored count, every slot is scaled down, which pulls each box's
                // (normally off-screen, above) inactive state panels into view. Hide whichever panels are
                // not the box's current menuState (empty slots are in "join", joined players in
                // select/ready/abilities) so a scaled slot reads cleanly. Re-applied per frame by TickPanels.
                if (k > _baseCount) StatePanels.Apply(box);
                var rt = RT(box);
                rt.anchoredPosition = new Vector2(layout.CentersX[i], _rowY);
                rt.localScale = _baseScale * layout.Scale;
            }
            Plugin.Log.LogInfo($"[Unbound] layout applied: showing {k}, scale={layout.Scale:F3}, spacing={layout.Spacing:F1}");
        }

        /// <summary>Per-frame pass (driven from Plugin.Tick): while the row is scaled down (more than the
        /// authored slot count shown), hide each shown box's non-active state panels based on its live
        /// menuState, so a joined+scaled player's parked panels never drift into view. No-op for the
        /// unscaled default row and outside the local character-select.</summary>
        internal static void TickPanels()
        {
            if (Handler == null || Boxes.Count == 0 || VisibleCount <= _baseCount) return;
            try
            {
                for (int i = 0; i < VisibleCount && i < Boxes.Count; i++)
                {
                    var box = Boxes[i];
                    if (box != null && box.gameObject.activeSelf) StatePanels.Apply(box);
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] TickPanels: " + e.Message); }
        }

        /// <summary>A clone is instantiated while the authored slots are still parked off-screen, so its join
        /// animator captured the wrong "on-screen" position. Copy the template's real authored positions onto
        /// the clone's join transforms and freeze its join animator so the "CLICK TO JOIN" prompt sits correctly.</summary>
        private static void SettleCloneJoin(CharacterSelectBox clone, CharacterSelectBox template)
        {
            try
            {
                var tAnim = template.animateJoin;
                var cAnim = clone.animateJoin;
                if (tAnim == null || cAnim == null || OriginalHeightsField == null) return;
                var oh = OriginalHeightsField.GetValue(tAnim) as float[];
                var ct = cAnim.animatedTransforms;
                if (oh != null && ct != null)
                    for (int i = 0; i < ct.Length && i < oh.Length; i++)
                        if (ct[i] != null) ct[i].anchoredPosition = new Vector2(ct[i].anchoredPosition.x, oh[i]);
                cAnim.enabled = false; // stop its Update from parking the prompt off-screen again
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] SettleCloneJoin: " + e.Message); }
        }

        private static void GrowAnimateOutDelays(CharacterSelectHandler handler, int count)
        {
            try
            {
                if (AnimateOutDelaysField == null) return;
                var cur = AnimateOutDelaysField.GetValue(handler) as float[];
                if (cur != null && cur.Length >= count) return;
                var grown = new float[count];
                float last = 0f;
                for (int i = 0; i < count; i++)
                {
                    if (cur != null && i < cur.Length) last = cur[i];
                    grown[i] = last; // reuse the last authored delay for the new slots
                }
                AnimateOutDelaysField.SetValue(handler, grown);
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] GrowAnimateOutDelays: " + e.Message); }
        }

        internal static RectTransform RT(CharacterSelectBox b) => b.GetComponent<RectTransform>();
    }

    // ----------------------------------------------------------------------------------------------
    // Developer harness, ticked every frame from Plugin.Tick (via the SteamManager.Update hook).
    //   F5 / F6  : in the local character-select, show one fewer / one more slot (preview the layout)
    //   F7       : dump slot geometry to the log
    // DevAutoDump: with no visible screen, auto-open the character-select shortly after boot and log
    //              the computed 4-8 layout, so the algorithm can be verified headlessly.
    // ----------------------------------------------------------------------------------------------
    internal static class PlayerExpansionDev
    {
        private static float _bootTimer;
        private static bool _autoDumpDone;

        internal static void Tick()
        {
            if ((PlayerExpansion.DevAutoDump || PlayerExpansion.DevAutoOnline) && !_autoDumpDone)
            {
                _bootTimer += Time.unscaledDeltaTime;
                if (_bootTimer > 4f && SceneManager.GetActiveScene().name == "MainMenu")
                {
                    _autoDumpDone = true;
                    // Online preview takes priority: the lobby is auto-created at SteamManager.Awake, so the
                    // online scene can be opened directly (solo-host) to preview the networked row layout.
                    string scene = PlayerExpansion.DevAutoOnline ? "ChSelect_online" : "CharacterSelect";
                    Plugin.Log.LogInfo($"[Unbound] DevAutoDump: opening {scene} for a headless geometry dump...");
                    try { SceneManager.LoadScene(scene); }
                    catch (Exception e) { Plugin.Log.LogError("[Unbound] DevAutoDump LoadScene failed: " + e); }
                }
            }

            // Ungated: keep scaled joined players' panels hidden every frame (real >4 local games too).
            LocalCharSelectLayout.TickPanels();

            if (!PlayerExpansion.DevPreviewEnabled) return;
            var kb = Keyboard.current;
            if (kb == null || LocalCharSelectLayout.Handler == null) return;
            if (kb.f6Key.wasPressedThisFrame) LocalCharSelectLayout.ApplyLayout(LocalCharSelectLayout.VisibleCount + 1);
            if (kb.f5Key.wasPressedThisFrame) LocalCharSelectLayout.ApplyLayout(LocalCharSelectLayout.VisibleCount - 1);
            if (kb.f7Key.wasPressedThisFrame) LocalCharSelectLayout.DumpGeometry();
        }
    }
}
