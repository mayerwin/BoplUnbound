using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace BoplUnbound
{
    /// <summary>
    /// Bopl Unbound: rules the game doesn't let you change (size, speed, gravity, ability recharge), and an
    /// experimental mode for more than 4 players. The network fixes, rooms and saved settings are BoplFix's;
    /// the two mods work side by side and neither needs the other.
    /// </summary>
    [BepInPlugin(Guid, Name, Version)]
    [BepInDependency("com.boplfix", BepInDependency.DependencyFlags.SoftDependency)]   // loaded first, so our badge can sit next to its badge
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.boplunbound";
        public const string Name = "Bopl Unbound";
        public const string Version = "0.3.0";

        internal static ManualLogSource Log;
        internal static ConfigEntry<bool> ShowBadge, ShowPanel;

        private void Awake()
        {
            Log = Logger;

            Rules.Bind(Config);
            ShowPanel = Config.Bind("Rules", "ShowPanel", true,
                "Show the rules panel in the character select screens and between rounds. Without it, the values above still apply.");
            ShowBadge = Config.Bind("Badge", "ShowBadge", true, "Show '+ BoplUnbound' by the version number of the main menu.");

            PlayerExpansion.TargetPlayers = Config.Bind("Multiplayer", "TargetPlayers", 8,
                new ConfigDescription("How many players the mode below allows.", new AcceptableValueRange<int>(4, 8))).Value;
            PlayerExpansion.SpacingCutPercent = Config.Bind("Multiplayer", "LobbySpacingCutPercent", 20f,
                new ConfigDescription("From the 5th player on, the lobby first moves the player boxes closer together by this much, then shrinks them to fit.",
                    new AcceptableValueRange<float>(0f, 50f))).Value;
            PlayerExpansion.Enabled = Config.Bind("Multiplayer", "ExperimentalNetworked8", false,
                "EXPERIMENTAL: more than 4 players online. Every player needs this mod with this setting on. "
                + "Off, nothing of it is installed, and the game's own 4 player mode is untouched either way.").Value;
            PlayerExpansion.DevPreviewEnabled = Config.Bind("Multiplayer", "DevLayoutPreview", false,
                "For developers: in the local character select, F6 and F5 show one box more or less (4 to 8).").Value;

            var harmony = new Harmony(Guid);

            // Each part stands alone: one that fails to install is reported and leaves the others working.
            RulesLink.Available = Rules.Install(harmony)
                && TryPatch(harmony, typeof(RulesLink.OnMessage_Patch))
                && TryPatch(harmony, typeof(RulesLink.HostGame_Patch))
                && TryPatch(harmony, typeof(RulesLink.HostNextLevel_Patch));
            if (!RulesLink.Available) Log.LogError("The rules (size, speed, gravity, recharge) can't be changed in this version of the game.");
            TryPatch(harmony, typeof(SteamManager_Update_Patch));
            TryPatch(harmony, typeof(Badge));

            if (PlayerExpansion.Enabled || PlayerExpansion.DevPreviewEnabled)
            {
                PlayerExpansion.ApplyCaps();
                TryPatch(harmony, typeof(LocalCharSelect_Start_Patch));
            }
            if (PlayerExpansion.Enabled) NetcodeExpansion.Install(harmony);

            Log.LogInfo($"{Name} v{Version} loaded. Rules: {Rules.Own}. More than 4 players: {(PlayerExpansion.Enabled ? "ON (experimental)" : "off")}.");
        }

        internal static bool TryPatch(Harmony harmony, Type patchClass)
        {
            try { harmony.CreateClassProcessor(patchClass).Patch(); return true; }
            catch (Exception e) { Log.LogError($"Could not install {patchClass.Name}: {e}"); return false; }
        }
    }

    /// <summary>
    /// This game never calls a plugin's own Update, so per-frame work hangs on the game's SteamManager.Update,
    /// which always runs.
    /// </summary>
    [HarmonyPatch(typeof(SteamManager), "Update")]
    internal static class SteamManager_Update_Patch
    {
        private static int _errors;

        private static void Postfix()
        {
            if (_errors > 5) return;   // something is broken for good: don't fill the log
            try
            {
                if (RulesLink.Available) { RulesLink.Tick(); RulesPanel.Tick(); }
                if (PlayerExpansion.DevPreviewEnabled || PlayerExpansion.Enabled) LocalCharSelectLayout.Tick();
            }
            catch (Exception e) { _errors++; Plugin.Log.LogError("Update: " + e); }
        }
    }
}
