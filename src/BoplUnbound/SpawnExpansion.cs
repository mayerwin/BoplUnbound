using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BoplFixedMath;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace BoplUnbound
{
    // ================================================================================================
    // SPAWN POINTS - extend the per-map spawn system from 4 to up to 8 so 8 INDEPENDENT players (8-way
    // FFA = 8 distinct teams) can actually spawn.
    //
    // Each level hardcodes `GameSessionHandler.teamSpawns = new Vec2[4]` (four team spawn points) and
    // `SpawnPlayers` uses `int[] array = new int[4]` (per-team occupancy) + `teamSpawns[team]`. With more
    // than 4 distinct teams (i.e. 5+ players in free-for-all) both index out of bounds and the match
    // crashes at level load - this is the real blocker for >4 independent players.
    //
    // Fix, entirely in the mod and gated behind the experimental flag:
    //   * grow `teamSpawns` with synthesised, on-map positions for the extra teams. Each extra team spawns
    //     next to an authored point using the game's OWN teammateSpawnSpacing offset - a position the game
    //     already uses for 2v2 team-mates, so it is guaranteed to be a valid on-map spot.
    //   * bump the `new int[4]` occupancy counter to `new int[8]` via a one-instruction transpile.
    //   * (safety net) ensure the shared TeamColors asset has >= target entries, since the same match code
    //     indexes teamColors[team] (SlimeController / PlayerCollision / the ability-ready indicators).
    //
    // DETERMINISM: the synthesised positions are derived only from per-map data (teamSpawns +
    // teammateSpawnSpacing) using the game's fixed-point Vec2/Fix math, so every client computes byte-
    // identical spawns. Runs once per level per client.
    // ================================================================================================
    [HarmonyPatch(typeof(GameSessionHandler), "SpawnPlayers")]
    internal static class SpawnExpansion
    {
        private static readonly FieldInfo F_teamSpawns = AccessTools.Field(typeof(GameSessionHandler), "teamSpawns");
        private static readonly FieldInfo F_spacing = AccessTools.Field(typeof(GameSessionHandler), "teammateSpawnSpacing");

        private static void Prefix(GameSessionHandler __instance)
        {
            if (!PlayerExpansion.ExperimentalNetworked) return;
            try
            {
                // Colours before positions: the shared TeamColors asset is indexed by team id during the
                // spawn (and by SlimeController/PlayerCollision), so guarantee it is grown even if we got
                // here without passing through the online lobby (e.g. a local >4 game).
                ColorTeamAudit.EnsureTeamColors();
                ExtendSpawns(__instance);
            }
            catch (Exception e) { Plugin.Log.LogError("[Unbound] SpawnExpansion.Prefix: " + e); }
        }

        private static void ExtendSpawns(GameSessionHandler h)
        {
            if (F_teamSpawns == null || F_spacing == null) return;
            var spawns = F_teamSpawns.GetValue(h) as Vec2[];
            if (spawns == null || spawns.Length == 0) return;

            int teams = PlayerHandler.Get()?.NumberOfTeams() ?? spawns.Length;
            int need = Mathf.Clamp(Mathf.Max(teams, spawns.Length), spawns.Length, PlayerExpansion.Target);
            if (spawns.Length >= need) return; // nothing to add (<= 4 teams, or already extended)

            int authored = spawns.Length; // normally 4
            Fix spacing = (Fix)F_spacing.GetValue(h);
            // The game's team-mate offset (guaranteed on-map: the game spawns 2v2 team-mates exactly here).
            Vec2 offset = new Vec2(spacing, -spacing * (Fix)0.5f);

            var grown = new Vec2[need];
            Array.Copy(spawns, grown, authored);
            for (int i = authored; i < need; i++)
            {
                // Team `i` spawns beside authored point `i % authored`; a second wrap (i >= 2*authored,
                // only if authored < 4) pushes further out so points never coincide.
                int wrap = i / authored;
                grown[i] = spawns[i % authored] + offset * (Fix)wrap;
            }
            F_teamSpawns.SetValue(h, grown);
            Plugin.Log.LogInfo($"[Unbound] extended team spawns {authored} -> {need} "
                + $"(synthesised {need - authored} on-map point(s) for the extra teams).");
        }

        // int[] array = new int[4]  ->  new int[8]   (per-team occupancy counter, indexed by team id 0..7)
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            bool done = false;
            for (int i = 0; i + 1 < code.Count; i++)
            {
                if (code[i].opcode == OpCodes.Ldc_I4_4
                    && code[i + 1].opcode == OpCodes.Newarr
                    && code[i + 1].operand is Type t && t == typeof(int))
                {
                    code[i].opcode = OpCodes.Ldc_I4_8; // mutate in place so any labels/exception blocks are kept
                    code[i].operand = null;
                    done = true;
                    Plugin.Log.LogInfo("[Unbound] bumped SpawnPlayers occupancy counter int[4] -> int[8].");
                    break;
                }
            }
            if (!done) Plugin.Log.LogWarning("[Unbound] SpawnPlayers int[4] counter not found; >4-team games may crash. (Game build changed?)");
            return code;
        }
    }

    // The end-of-round "draw" display fills winnersOfDraw[m] (a serialized Image[] of size 4) with one icon
    // per tied winner. A >4-way simultaneous cross-team draw (possible with 5-8 players) overruns it and
    // crashes the winner canvas. Grow the array by cloning its first icon, continuing the row, so all draw
    // winners show. Cosmetic + rare, but a real crash. Gated behind the experimental flag.
    [HarmonyPatch(typeof(CharacterStatsList), "OnEnable")]
    internal static class DrawWinnersExpansion
    {
        private static void Prefix(CharacterStatsList __instance)
        {
            if (!PlayerExpansion.ExperimentalNetworked) return;
            try
            {
                var arr = __instance.winnersOfDraw;
                int target = PlayerExpansion.Target;
                if (arr == null || arr.Length == 0 || arr.Length >= target || arr[0] == null) return;
                int old = arr.Length;
                var rt0 = arr[0].rectTransform;
                Vector2 step = (old >= 2 && arr[1] != null)
                    ? (arr[1].rectTransform.anchoredPosition - rt0.anchoredPosition)
                    : new Vector2(rt0.rect.width * 1.1f, 0f);
                var grown = new Image[target];
                Array.Copy(arr, grown, old);
                for (int i = old; i < target; i++)
                {
                    var clone = UnityEngine.Object.Instantiate(arr[0].gameObject, rt0.parent);
                    clone.name = $"WinnerOfDraw_Unbound_{i}";
                    var img = clone.GetComponent<Image>();
                    img.rectTransform.anchoredPosition = rt0.anchoredPosition + step * i;
                    img.gameObject.SetActive(false);
                    grown[i] = img;
                }
                __instance.winnersOfDraw = grown;
                Plugin.Log.LogInfo($"[Unbound] extended winnersOfDraw {old} -> {target}.");
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] DrawWinnersExpansion: " + e.Message); }
        }
    }
}
