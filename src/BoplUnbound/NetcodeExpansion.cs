using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Steamworks;
using Steamworks.Data;
using UnityEngine;

namespace BoplUnbound
{
    // ================================================================================================
    // THE NETCODE EXTENSION (the real 4-player cap).  EXPERIMENTAL - gated behind
    // [Multiplayer] ExperimentalNetworked8, default OFF.  With the flag off, none of this is patched
    // and online play is byte-for-byte vanilla.  With it on, EVERY player in the lobby must run this
    // mod with the flag on, and it needs real multi-machine testing (it changes the wire format).
    //
    // Bopl's start handshake is a fixed 105-byte StartRequestPacket with p1..p4 fields, and the live
    // per-frame input is aggregated into a fixed-4 InputPacketQuad (p1..p4).  Because this is a Harmony
    // mod we cannot widen those structs, so instead:
    //
    //   * ROSTER: a mod-owned RosterEx packet (up to 8 players, unique 119-byte wire size with a magic
    //     header) carries the full roster.  The host sends it alongside/instead of the vanilla 105-byte
    //     packet; modded clients start from it.  ForceStartGame / InitNetworkClient are re-implemented
    //     to build an N-player roster + client list from it.
    //
    //   * LIVE INPUT: Host.ProcessNetworkPackets (which builds the InputPacketQuad) is re-implemented so
    //     that players 5..8's input is captured into a parallel buffer in lockstep with the game's own
    //     InputBuffer; a one-line injection in Host.Update applies that buffer to players 5..8 right
    //     before each simulation tick.  Players 1..4 stay on the exact vanilla path (byte-identical).
    //
    //   * LOBBY CAP: the Steam lobby member limit is raised from 4 to the target.
    //
    // Only games that actually exceed 4 players take the new live-input path (IsActive); a normal
    // 4-player online game, even with the flag on, runs the vanilla ProcessNetworkPackets untouched.
    // ================================================================================================

    /// <summary>The extended start roster - the source of truth for a >4-player game's line-up.</summary>
    internal sealed class RosterEx
    {
        internal const int MaxPlayers = 8;
        internal const int WireSize = 119;                               // 4 magic + 11 header + 8*13
        internal static readonly byte[] Magic = { 0x42, 0x55, 0x38, 0x21 }; // "BU8!"

        internal ushort seqNum;
        internal uint seed;
        internal byte nrOfPlayers;
        internal byte nrOfAbilities;
        internal byte currentLevel;
        internal byte frameBufferSize;
        internal byte isDemoMask;
        internal readonly ulong[] id = new ulong[MaxPlayers];
        internal readonly byte[] color = new byte[MaxPlayers];
        internal readonly byte[] team = new byte[MaxPlayers];
        internal readonly byte[] ab1 = new byte[MaxPlayers];
        internal readonly byte[] ab2 = new byte[MaxPlayers];
        internal readonly byte[] ab3 = new byte[MaxPlayers];

        /// <summary>Last roster built (host) or received (client) for the current game.</summary>
        internal static RosterEx Current;

        internal byte[] Encode()
        {
            var d = new byte[WireSize];
            int o = 0;
            Array.Copy(Magic, 0, d, o, 4); o += 4;
            PutU16(d, ref o, seqNum);
            PutU32(d, ref o, seed);
            d[o++] = nrOfPlayers; d[o++] = nrOfAbilities; d[o++] = currentLevel; d[o++] = frameBufferSize; d[o++] = isDemoMask;
            for (int i = 0; i < MaxPlayers; i++)
            {
                PutU64(d, ref o, id[i]);
                d[o++] = color[i]; d[o++] = team[i]; d[o++] = ab1[i]; d[o++] = ab2[i]; d[o++] = ab3[i];
            }
            return d;
        }

        /// <summary>True if <paramref name="data"/> (first <paramref name="size"/> bytes) is a RosterEx.</summary>
        internal static bool TryDecode(byte[] data, int size, out RosterEx r)
        {
            r = null;
            if (size != WireSize) return false;
            for (int i = 0; i < 4; i++) if (data[i] != Magic[i]) return false;
            var x = new RosterEx();
            int o = 4;
            x.seqNum = GetU16(data, ref o);
            x.seed = GetU32(data, ref o);
            x.nrOfPlayers = data[o++]; x.nrOfAbilities = data[o++]; x.currentLevel = data[o++];
            x.frameBufferSize = data[o++]; x.isDemoMask = data[o++];
            for (int i = 0; i < MaxPlayers; i++)
            {
                x.id[i] = GetU64(data, ref o);
                x.color[i] = data[o++]; x.team[i] = data[o++]; x.ab1[i] = data[o++]; x.ab2[i] = data[o++]; x.ab3[i] = data[o++];
            }
            r = x;
            return true;
        }

        // All peers run identical x64 (little-endian) code, so a fixed LE convention is self-consistent.
        private static void PutU16(byte[] d, ref int o, ushort v) { d[o++] = (byte)v; d[o++] = (byte)(v >> 8); }
        private static void PutU32(byte[] d, ref int o, uint v) { for (int i = 0; i < 4; i++) d[o++] = (byte)(v >> (8 * i)); }
        private static void PutU64(byte[] d, ref int o, ulong v) { for (int i = 0; i < 8; i++) d[o++] = (byte)(v >> (8 * i)); }
        private static ushort GetU16(byte[] d, ref int o) { ushort v = (ushort)(d[o] | (d[o + 1] << 8)); o += 2; return v; }
        private static uint GetU32(byte[] d, ref int o) { uint v = 0; for (int i = 0; i < 4; i++) v |= (uint)d[o++] << (8 * i); return v; }
        private static ulong GetU64(byte[] d, ref int o) { ulong v = 0; for (int i = 0; i < 8; i++) v |= (ulong)d[o++] << (8 * i); return v; }
    }

    internal static class NetcodeExpansion
    {
        // The active >4-player game's player count (0 when not in a >4 game). Only when IsActive do the
        // re-implemented live-input paths engage; everything else stays on the vanilla 4-player path.
        internal static int NPlayers;
        internal static bool IsActive => NPlayers > 4;

        // Players 5..8's per-tick input, enqueued in lockstep with the game's InputBuffer and dequeued
        // one entry per simulation tick. Index i -> player id (5 + i).
        private static readonly Queue<InputPacket[]> _extra = new Queue<InputPacket[]>();

        // ---- reflection into private game state --------------------------------------------------
        private static readonly FieldInfo F_clients = AccessTools.Field(typeof(Host), "clients");
        private static readonly FieldInfo F_inputHistory = AccessTools.Field(typeof(Host), "inputHistory");
        private static readonly FieldInfo F_localPlayerId = AccessTools.Field(typeof(Host), "localPlayerId");
        private static readonly FieldInfo F_allClientsSynced = AccessTools.Field(typeof(Host), "allClientsSynced");
        private static readonly FieldInfo F_InputBuffer = AccessTools.Field(typeof(Host), "InputBuffer");
        private static readonly FieldInfo F_UpdatesPlaced = AccessTools.Field(typeof(Host), "UpdatesPlacedInDelayBuffer");
        private static readonly FieldInfo F_sentPacketHistory = AccessTools.Field(typeof(Host), "sentPacketHistory");
        private static readonly FieldInfo F_delayBufferSize = AccessTools.Field(typeof(Host), "delayBufferSize"); // static
        private static readonly MethodInfo M_InitPlayer = AccessTools.Method(typeof(CharacterSelectHandler_online), "InitPlayer");
        private static readonly FieldInfo F_selfRef = AccessTools.Field(typeof(CharacterSelectHandler_online), "selfRef");
        private static readonly FieldInfo F_networkClient = AccessTools.Field(typeof(SteamManager), "networkClient");
        private static readonly FieldInfo F_networkClientHandle = AccessTools.Field(typeof(SteamManager), "networkClientHandle"); // static
        private static readonly FieldInfo F_startFrameBuffer = AccessTools.Field(typeof(SteamManager), "startFrameBuffer");
        private static readonly FieldInfo F_checkForDesyncs = AccessTools.Field(typeof(SteamManager), "checkForDesyncs");

        internal static void Install(Harmony harmony, bool enabled)
        {
            if (!enabled)
            {
                Plugin.Log.LogInfo("[Unbound] netcode extension disabled (ExperimentalNetworked8=false); online play is vanilla.");
                return;
            }
            // Sanity-check the reflection wiring; if the game build changed, bail loudly and leave vanilla.
            foreach (var pair in new (string, object)[] {
                ("clients", F_clients), ("inputHistory", F_inputHistory), ("localPlayerId", F_localPlayerId),
                ("allClientsSynced", F_allClientsSynced), ("InputBuffer", F_InputBuffer),
                ("UpdatesPlacedInDelayBuffer", F_UpdatesPlaced), ("sentPacketHistory", F_sentPacketHistory),
                ("delayBufferSize", F_delayBufferSize), ("InitPlayer", M_InitPlayer),
                ("networkClient", F_networkClient), ("networkClientHandle", F_networkClientHandle) })
            {
                if (pair.Item2 == null)
                {
                    Plugin.Log.LogError($"[Unbound] netcode: could not resolve '{pair.Item1}' - the game build may have changed. "
                        + "Aborting the netcode extension to stay safe; online play stays vanilla.");
                    return;
                }
            }

            var patches = new[]
            {
                typeof(Netcode_LobbyCap_Patch),
                typeof(Netcode_HostGame_Patch),
                typeof(Netcode_HostNextLevel_Patch),
                typeof(Netcode_OnMessage_Patch),
                typeof(Netcode_ForceStartGame_Patch),
                typeof(Netcode_InitNetworkClient_Patch),
                typeof(Netcode_ProcessNetworkPackets_Patch),
                typeof(Netcode_HostUpdate_Patch),
                typeof(Netcode_HostInit_Patch),
                typeof(Netcode_ForceLoadNextLevel_Patch),
            };
            int ok = 0;
            foreach (var t in patches)
            {
                try { harmony.CreateClassProcessor(t).Patch(); ok++; }
                catch (Exception e) { Plugin.Log.LogError($"[Unbound] netcode: failed to apply {t.Name}: {e}"); }
            }
            Plugin.Log.LogWarning($"[Unbound] EXPERIMENTAL netcode extension ACTIVE ({ok}/{patches.Length} patches). "
                + "All players must run this mod with ExperimentalNetworked8=true. Needs multi-machine testing.");
        }

        internal static void ResetGame() { NPlayers = 0; _extra.Clear(); }

        /// <summary>Clear the parallel input buffer (called when the host (re)initialises, in lockstep with
        /// the game clearing its own InputBuffer) without disturbing the already-set player count.</summary>
        internal static void ClearExtraBuffer() { _extra.Clear(); }

        // ================================ ROSTER (host build + send) ================================

        /// <summary>Build the full roster from the host player + all connected players (not just 3).</summary>
        internal static RosterEx BuildRosterFromLobby(PlayerInit hostPlayer)
        {
            var mgr = SteamManager.instance;
            var connected = mgr.connectedPlayers;
            var sp = SteamManager.startParameters; // vanilla HostGame just populated seed/level/etc.
            var r = new RosterEx
            {
                seqNum = sp.seqNum,
                seed = sp.seed,
                nrOfPlayers = (byte)Mathf.Min(1 + connected.Count, RosterEx.MaxPlayers),
                nrOfAbilities = sp.nrOfAbilites,
                currentLevel = sp.currentLevel,
                frameBufferSize = sp.frameBufferSize,
                isDemoMask = sp.isDemoMask,
            };
            // Slot 0 = host (player 1), matching vanilla's p1 = host convention.
            r.id[0] = SteamClient.SteamId;
            r.color[0] = (byte)hostPlayer.color;
            r.team[0] = (byte)hostPlayer.team;
            r.ab1[0] = (byte)hostPlayer.ability0; r.ab2[0] = (byte)hostPlayer.ability1; r.ab3[0] = (byte)hostPlayer.ability2;
            for (int i = 0; i < connected.Count && (i + 1) < RosterEx.MaxPlayers; i++)
            {
                var c = connected[i];
                r.id[i + 1] = c.id;
                r.color[i + 1] = (byte)c.lobby_color;
                r.team[i + 1] = c.lobby_team;
                r.ab1[i + 1] = c.lobby_ability1; r.ab2[i + 1] = c.lobby_ability2; r.ab3[i + 1] = c.lobby_ability3;
            }
            return r;
        }

        internal static void SendRoster(RosterEx r)
        {
            try
            {
                var bytes = r.Encode();
                var connected = SteamManager.instance.connectedPlayers;
                for (int i = 0; i < connected.Count; i++) connected[i].Connection.SendMessage(bytes);
                Plugin.Log.LogInfo($"[Unbound] netcode: sent RosterEx ({r.nrOfPlayers} players) to {connected.Count} peer(s).");
            }
            catch (Exception e) { Plugin.Log.LogError("[Unbound] netcode SendRoster: " + e); }
        }

        /// <summary>Copy a received/built roster's first four players into the vanilla startParameters so the
        /// existing p1..p4 machinery (replay encode, next-level, etc.) keeps working; players 5..8 live in
        /// RosterEx.Current.</summary>
        internal static void ApplyRosterToStartParameters(RosterEx r)
        {
            var sp = SteamManager.startParameters;
            sp.seqNum = r.seqNum; sp.seed = r.seed; sp.nrOfPlayers = r.nrOfPlayers;
            sp.nrOfAbilites = r.nrOfAbilities; sp.currentLevel = r.currentLevel;
            sp.frameBufferSize = r.frameBufferSize; sp.isDemoMask = r.isDemoMask;
            sp.p1_id = r.id[0]; sp.p1_color = r.color[0]; sp.p1_team = r.team[0]; sp.p1_ability1 = r.ab1[0]; sp.p1_ability2 = r.ab2[0]; sp.p1_ability3 = r.ab3[0];
            sp.p2_id = r.id[1]; sp.p2_color = r.color[1]; sp.p2_team = r.team[1]; sp.p2_ability1 = r.ab1[1]; sp.p2_ability2 = r.ab2[1]; sp.p2_ability3 = r.ab3[1];
            sp.p3_id = r.id[2]; sp.p3_color = r.color[2]; sp.p3_team = r.team[2]; sp.p3_ability1 = r.ab1[2]; sp.p3_ability2 = r.ab2[2]; sp.p3_ability3 = r.ab3[2];
            sp.p4_id = r.id[3]; sp.p4_color = r.color[3]; sp.p4_team = r.team[3]; sp.p4_ability1 = r.ab1[3]; sp.p4_ability2 = r.ab2[3]; sp.p4_ability3 = r.ab3[3];
            SteamManager.startParameters = sp;
        }

        // ============================== ROSTER (client receive) =====================================

        /// <summary>Handle a received RosterEx: adopt it, seed startParameters, and start (or advance level)
        /// the same way the vanilla case-105 path does.</summary>
        internal static void OnRosterReceived(RosterEx r)
        {
            RosterEx.Current = r;
            ApplyRosterToStartParameters(r);
            try
            {
                SteamManager.instance.EncodeCurrentStartParameters_forReplay(
                    ref SteamManager.instance.networkClient.EncodedStartRequest, SteamManager.startParameters);
            }
            catch { }
            if (GameSession.inMenus) CharacterSelectHandler_online.ForceStartGame();
            else SteamManager.ForceLoadNextLevel();
        }

        // =========================== N-AWARE START (ForceStartGame) =================================

        /// <summary>Full N-player re-implementation of CharacterSelectHandler_online.ForceStartGame, driven
        /// by RosterEx.Current instead of the fixed p1..p4 startParameters.</summary>
        internal static bool ForceStartGameEx()
        {
            var r = RosterEx.Current;
            if (r == null || r.nrOfPlayers <= 4) { NPlayers = 0; return false; } // let vanilla handle <=4
            try
            {
                var selfRef = F_selfRef.GetValue(null) as CharacterSelectHandler_online;
                PlayerColors pcs = selfRef != null ? selfRef.playerColors : null;
                if (pcs == null) { Plugin.Log.LogError("[Unbound] netcode ForceStartGameEx: no PlayerColors; falling back to vanilla."); return false; }

                Updater.ReInit();
                Updater.InitSeed(r.seed);

                var list = new List<Player>();
                for (int i = 0; i < r.nrOfPlayers; i++)
                {
                    if (r.ab1[i] == 0) continue; // same "has a first ability" guard vanilla uses per slot
                    var p = (Player)M_InitPlayer.Invoke(null, new object[]
                    {
                        i + 1, r.color[i], r.team[i], r.ab1[i], r.ab2[i], r.ab3[i], (int)r.nrOfAbilities, pcs
                    });
                    p.steamId = r.id[i];
                    list.Add(p);
                }

                // Identify the local player by SteamId and wire its input device from localPlayerInit.
                ulong me = SteamClient.SteamId;
                Player localPlayer = null;
                for (int i = 0; i < list.Count; i++)
                    if ((ulong)list[i].steamId == me) { localPlayer = list[i]; break; }
                if (GameLobby.isPlayingAReplay && list.Count > 0) localPlayer = list[0];
                if (localPlayer == null)
                {
                    Plugin.Log.LogError("[Unbound] netcode ForceStartGameEx: local SteamId not in roster; aborting to vanilla.");
                    return false;
                }
                var lpi = CharacterSelectHandler_online.localPlayerInit;
                localPlayer.IsLocalPlayer = true;
                localPlayer.inputDevice = lpi.inputDevice;
                localPlayer.UsesKeyboardAndMouse = lpi.usesKeyboardMouse;
                localPlayer.CustomKeyBinding = lpi.keybindOverride;

                CharacterSelectHandler_online.startButtonAvailable = false;
                PlayerHandler.Get().SetPlayerList(list);
                NPlayers = list.Count;
                SteamManager.instance.StartHostedGame();
                AudioManager.Get()?.Play("startGame");
                GameSession.Init();
                if (GameLobby.isPlayingAReplay) UnityEngine.SceneManagement.SceneManager.LoadScene(r.currentLevel + 6);
                else UnityEngine.SceneManagement.SceneManager.LoadScene("Level1");
                if (!WinnerTriangleCanvas.HasBeenSpawned)
                    UnityEngine.SceneManagement.SceneManager.LoadScene("winnerTriangle", UnityEngine.SceneManagement.LoadSceneMode.Additive);

                Plugin.Log.LogInfo($"[Unbound] netcode: started an {list.Count}-player game (local id "
                    + $"{list.FindIndex(p => p.IsLocalPlayer) + 1}).");
                return true;
            }
            catch (Exception e) { Plugin.Log.LogError("[Unbound] netcode ForceStartGameEx: " + e); NPlayers = 0; return false; }
        }

        // ========================= N-AWARE CLIENT LIST (InitNetworkClient) ==========================

        internal static bool InitNetworkClientEx()
        {
            var r = RosterEx.Current;
            if (r == null || r.nrOfPlayers <= 4) { NPlayers = 0; return false; }
            try
            {
                var mgr = SteamManager.instance;
                ulong me = SteamClient.SteamId;
                int localPlayerId = 0;
                for (int i = 0; i < r.nrOfPlayers; i++) if (r.id[i] == me) { localPlayerId = i + 1; break; }

                var list = new List<Client>();
                var connected = mgr.connectedPlayers;
                for (int i = 0; i < connected.Count; i++)
                {
                    ulong cid = connected[i].id;
                    for (int pid = 1; pid <= r.nrOfPlayers; pid++)
                    {
                        if (r.id[pid - 1] == cid) { list.Add(new Client(pid, connected[i])); break; }
                    }
                }

                var networkClient = F_networkClient.GetValue(mgr) as Host;
                int startFrameBuffer = F_startFrameBuffer != null ? (int)F_startFrameBuffer.GetValue(mgr) : r.frameBufferSize;
                bool checkForDesyncs = F_checkForDesyncs != null && (bool)F_checkForDesyncs.GetValue(mgr);
                NPlayers = r.nrOfPlayers;
                networkClient.Init(list, localPlayerId, r.currentLevel, startFrameBuffer, checkForDesyncs);
                F_networkClientHandle.SetValue(null, networkClient);
                Plugin.Log.LogInfo($"[Unbound] netcode: InitNetworkClient built {list.Count} client(s), localId={localPlayerId}, N={r.nrOfPlayers}.");
                return true;
            }
            catch (Exception e) { Plugin.Log.LogError("[Unbound] netcode InitNetworkClientEx: " + e); NPlayers = 0; return false; }
        }

        // ===================== LIVE INPUT: fill (ProcessNetworkPackets re-impl) ======================

        /// <summary>N-aware re-implementation of Host.ProcessNetworkPackets. Faithfully mirrors the vanilla
        /// method for players 1..4 (the exact same InputBuffer quads, so their simulation is byte-identical)
        /// while additionally capturing players 5..8's input into the parallel _extra buffer in lockstep.</summary>
        internal static bool ProcessNetworkPacketsEx(Host host)
        {
            if (!IsActive) return true; // <=4 players: run vanilla untouched
            try
            {
                var clients = (List<Client>)F_clients.GetValue(host);
                var inputHistory = (TimedInputPacket[])F_inputHistory.GetValue(host);
                int localPlayerId = (int)F_localPlayerId.GetValue(host);
                bool allClientsSynced = (bool)F_allClientsSynced.GetValue(host);
                var inputBuffer = (Queue<InputPacketQuad>)F_InputBuffer.GetValue(host);
                int updatesPlaced = (int)F_UpdatesPlaced.GetValue(host);
                var sentPacketHistory = (Queue<InputPacket>)F_sentPacketHistory.GetValue(host);
                int delayBufferSize = (int)F_delayBufferSize.GetValue(null);
                uint inputPacketsSent = host.inputPacketsSent;
                bool adaptive = host.AdaptiveInputDelayBuffer;
                int extraSlots = Mathf.Max(0, NPlayers - 4);

                bool flag = true;
                for (int j = 0; j < clients.Count; j++)
                {
                    clients[j].ProcessNetworkPackets(Time.unscaledTime, inputHistory, adaptive, (byte)localPlayerId);
                    flag &= clients[j].HasReceivedSyncAck;
                    flag &= clients[j].HasSentSyncAck;
                }
                if (flag && !allClientsSynced)
                {
                    allClientsSynced = true;
                    F_allClientsSynced.SetValue(host, true);
                    for (int k = 0; k < delayBufferSize; k++)
                    {
                        inputBuffer.Enqueue(default(InputPacketQuad));
                        _extra.Enqueue(new InputPacket[extraSlots]);
                    }
                }
                if (!allClientsSynced) return false;

                uint num = uint.MaxValue;
                for (int l = 0; l < clients.Count; l++)
                    if (clients[l].InputPacketsReceived < num) num = clients[l].InputPacketsReceived;
                if (inputPacketsSent < num) num = inputPacketsSent;

                int num2 = (int)num - updatesPlaced;
                for (int m = 0; m < num2; m++)
                {
                    InputPacketQuad item = default(InputPacketQuad);
                    var extra = new InputPacket[extraSlots];
                    for (int n = 0; n < clients.Count; n++)
                    {
                        InputPacket ip = clients[n].inputHistory.Dequeue();
                        RouteInput(clients[n].PlayerId, ip, ref item, extra);
                    }
                    InputPacket ip2 = sentPacketHistory.Dequeue();
                    RouteInput(localPlayerId, ip2, ref item, extra);
                    inputBuffer.Enqueue(item);
                    _extra.Enqueue(extra);
                    updatesPlaced++;
                    F_UpdatesPlaced.SetValue(host, updatesPlaced);
                }

                try
                {
                    if (localPlayerId == 1)
                        for (int i = 0; i < clients.Count; i++) clients[i].CheckForDesyncs();
                }
                catch (Exception ex)
                {
                    Debug.LogError("Desync occured, ending game " + ex);
                    GameSessionHandler.EndGameImmediately();
                }
                return false; // we replaced the vanilla method
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("[Unbound] netcode ProcessNetworkPacketsEx (falling back to vanilla): " + e);
                NPlayers = 0;      // disengage so we don't fight the vanilla method mid-game
                _extra.Clear();
                return true;
            }
        }

        private static void RouteInput(int playerId, InputPacket ip, ref InputPacketQuad item, InputPacket[] extra)
        {
            switch (playerId)
            {
                case 1: item.p1 = ip; break;
                case 2: item.p2 = ip; break;
                case 3: item.p3 = ip; break;
                case 4: item.p4 = ip; break;
                default:
                    int idx = playerId - 5;
                    if (idx >= 0 && idx < extra.Length) extra[idx] = ip;
                    break;
            }
        }

        // ===================== LIVE INPUT: apply (injected into Host.Update) =========================

        /// <summary>Injected right after the vanilla p1..p4 override (before TickSimulation). Applies the
        /// matching parallel-buffer entry to players 5..8 so they move in step with the simulation.</summary>
        internal static void ApplyExtraInputForTick()
        {
            if (!IsActive || _extra.Count == 0) return;
            try
            {
                InputPacket[] extra = _extra.Dequeue();
                var ph = PlayerHandler.Get();
                if (ph == null) return;
                for (int i = 0; i < extra.Length; i++)
                    ph.GetPlayer(5 + i)?.OverrideInputWithNetworkInput(extra[i]);
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] netcode ApplyExtraInputForTick: " + e.Message); }
        }
    }

    // ==================================== the individual patches =====================================

    // A. Raise the Steam lobby member limit from 4 to the target (member limit was set by CreateLobbyAsync(4)).
    [HarmonyPatch(typeof(SteamManager), "OnLobbyCreatedCallback")]
    internal static class Netcode_LobbyCap_Patch
    {
        private static void Postfix(Result arg1, Lobby arg2)
        {
            if (arg1 != Result.OK) return;
            try
            {
                arg2.MaxMembers = PlayerExpansion.Target;
                Plugin.Log.LogInfo($"[Unbound] netcode: raised lobby member limit to {PlayerExpansion.Target}.");
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] netcode lobby-cap: " + e.Message); }
        }
    }

    // B. Host: after the vanilla HostGame builds startParameters + sends the 105-byte packet, build and
    //    send the full RosterEx, and adopt it locally so the host's own ForceStartGame uses it.
    [HarmonyPatch(typeof(SteamManager), "HostGame")]
    internal static class Netcode_HostGame_Patch
    {
        private static void Postfix(PlayerInit hostPlayer)
        {
            try
            {
                // Only engage the roster path for genuine >4 games; a <=4 lobby stays fully vanilla even
                // with the flag on (RosterEx.Current cleared so ForceStartGame/InitNetworkClient run vanilla).
                if (1 + SteamManager.instance.connectedPlayers.Count <= 4) { RosterEx.Current = null; return; }
                var r = NetcodeExpansion.BuildRosterFromLobby(hostPlayer);
                RosterEx.Current = r;
                NetcodeExpansion.ApplyRosterToStartParameters(r);
                NetcodeExpansion.SendRoster(r);
            }
            catch (Exception e) { Plugin.Log.LogError("[Unbound] netcode HostGame postfix: " + e); }
        }
    }

    // B (next level): re-send the roster so late/continuing levels also carry players 5..8.
    [HarmonyPatch(typeof(SteamManager), "HostNextLevel")]
    internal static class Netcode_HostNextLevel_Patch
    {
        private static void Postfix()
        {
            try
            {
                var r = RosterEx.Current;
                if (r == null || r.nrOfPlayers <= 4) return;
                var sp = SteamManager.startParameters; // vanilla HostNextLevel refreshed seed/level.
                r.seqNum = sp.seqNum; r.seed = sp.seed; r.currentLevel = sp.currentLevel; r.frameBufferSize = sp.frameBufferSize;
                NetcodeExpansion.SendRoster(r);
            }
            catch (Exception e) { Plugin.Log.LogError("[Unbound] netcode HostNextLevel postfix: " + e); }
        }
    }

    // C. Client receive: intercept our RosterEx packet, and (in experimental mode) suppress the vanilla
    //    105-byte start packet so the game starts from the roster instead of the fixed-4 packet.
    [HarmonyPatch(typeof(SteamSocket), "OnMessage")]
    internal static class Netcode_OnMessage_Patch
    {
        private static bool Prefix(NetIdentity identity, IntPtr data, int size)
        {
            try
            {
                if (size == RosterEx.WireSize)
                {
                    if (!SteamManager.instance.currentLobby.IsOwnedBy(identity.SteamId)) return true; // only the host's roster
                    var buf = new byte[size];
                    System.Runtime.InteropServices.Marshal.Copy(data, buf, 0, size);
                    if (RosterEx.TryDecode(buf, size, out var r))
                    {
                        Plugin.Log.LogInfo($"[Unbound] netcode: received RosterEx ({r.nrOfPlayers} players).");
                        NetcodeExpansion.OnRosterReceived(r);
                        return false; // swallow
                    }
                }
                // Suppress the host's vanilla 105-byte start packet ONLY for >4-player games (we drive those
                // from RosterEx); the packet carries nrOfPlayers at offset 6, so a <=4 game is left fully
                // vanilla even with the flag on.
                if (size == NetworkTools.startRequestPacketSize
                    && SteamManager.instance.currentLobby.IsOwnedBy(identity.SteamId)
                    && System.Runtime.InteropServices.Marshal.ReadByte(data, 6) > 4)
                {
                    return false;
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] netcode OnMessage prefix: " + e.Message); }
            return true;
        }
    }

    // D. N-aware ForceStartGame.
    [HarmonyPatch(typeof(CharacterSelectHandler_online), "ForceStartGame")]
    internal static class Netcode_ForceStartGame_Patch
    {
        private static bool Prefix() => !NetcodeExpansion.ForceStartGameEx();
    }

    // E. N-aware InitNetworkClient (builds a Client for every roster member).
    [HarmonyPatch(typeof(SteamManager), "InitNetworkClient")]
    internal static class Netcode_InitNetworkClient_Patch
    {
        private static bool Prefix() => !NetcodeExpansion.InitNetworkClientEx();
    }

    // F. N-aware live-input fill.
    [HarmonyPatch(typeof(Host), "ProcessNetworkPackets")]
    internal static class Netcode_ProcessNetworkPackets_Patch
    {
        private static bool Prefix(Host __instance) => NetcodeExpansion.ProcessNetworkPacketsEx(__instance);
    }

    // G. Inject the players-5..8 apply into Host.Update, right after "previousInputQuad = item" (i.e. after
    //    the vanilla p1..p4 override) and before the simulation tick.
    [HarmonyPatch(typeof(Host), "Update")]
    internal static class Netcode_HostUpdate_Patch
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var apply = AccessTools.Method(typeof(NetcodeExpansion), nameof(NetcodeExpansion.ApplyExtraInputForTick));
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i].opcode == OpCodes.Stfld && code[i].operand is FieldInfo fi && fi.Name == "previousInputQuad")
                {
                    code.Insert(i + 1, new CodeInstruction(OpCodes.Call, apply));
                    Plugin.Log.LogInfo("[Unbound] netcode: injected extra-player input apply into Host.Update.");
                    return code;
                }
            }
            Plugin.Log.LogWarning("[Unbound] netcode: anchor 'previousInputQuad' not found in Host.Update; "
                + "players 5-8 will not receive live input. (Game build changed?)");
            return code;
        }
    }

    // H. Reset the parallel buffer whenever the host (re)initialises for a game/level.
    [HarmonyPatch(typeof(Host), "Init")]
    internal static class Netcode_HostInit_Patch
    {
        private static void Postfix()
        {
            // NPlayers is set by InitNetworkClientEx just before Init; only clear the parallel buffer here.
            NetcodeExpansion.ClearExtraBuffer();
        }
    }

    // I. Keep players 5..8's abilities across level transitions (parity with the p1..p4 re-apply).
    [HarmonyPatch(typeof(SteamManager), "ForceLoadNextLevel")]
    internal static class Netcode_ForceLoadNextLevel_Patch
    {
        private static void Postfix()
        {
            var r = RosterEx.Current;
            if (r == null || r.nrOfPlayers <= 4) return;
            try
            {
                var mgr = SteamManager.instance;
                var changeAbilities = AccessTools.Method(typeof(SteamManager), "ChangePlayerAbilites");
                var list = PlayerHandler.Get().PlayerList();
                foreach (var p in list)
                {
                    if (p.Id < 5 || p.Id > r.nrOfPlayers) continue;
                    int i = p.Id - 1;
                    changeAbilities?.Invoke(null, new object[] { p, r.ab1[i], r.ab2[i], r.ab3[i], (int)r.nrOfAbilities, mgr.abilityIcons });
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("[Unbound] netcode ForceLoadNextLevel postfix: " + e.Message); }
        }
    }
}
