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
    // MORE THAN 4 PLAYERS ONLINE.  EXPERIMENTAL: [Multiplayer] ExperimentalNetworked8, off by default, and
    // then none of this is installed.  Every player in the lobby needs it on.
    //
    // Bopl's start handshake is a fixed 105-byte StartRequestPacket with p1..p4 fields, and the live
    // per-frame input is aggregated into a fixed-4 InputPacketQuad (p1..p4).  Because this is a Harmony
    // mod we cannot widen those structs, so instead:
    //
    //   * ROSTER: a mod-owned RosterEx packet (up to 8 players, unique 120-byte wire size with a magic
    //     header) carries the full roster.  The host sends it right after the vanilla 105-byte packet,
    //     which modded clients then skip.  ForceStartGame / InitNetworkClient are re-implemented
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
        internal const int WireSize = 120;                               // 4 magic + 12 header + 8*13
        internal static readonly byte[] Magic = { 0x42, 0x55, 0x38, 0x22 };

        internal ushort seqNum;
        internal uint seed;
        internal byte nrOfPlayers;   // player numbers given out when the game began; they never move
        internal byte connected;     // players still there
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
            d[o++] = nrOfPlayers; d[o++] = connected; d[o++] = nrOfAbilities; d[o++] = currentLevel; d[o++] = frameBufferSize; d[o++] = isDemoMask;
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
            x.nrOfPlayers = Math.Min(data[o++], (byte)MaxPlayers); x.connected = data[o++]; x.nrOfAbilities = data[o++]; x.currentLevel = data[o++];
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
        private static AccessTools.FieldRef<Host, List<Client>> _clients;
        private static AccessTools.FieldRef<Host, TimedInputPacket[]> _inputHistory;
        private static AccessTools.FieldRef<Host, int> _localPlayerId;
        private static AccessTools.FieldRef<Host, bool> _allClientsSynced;
        private static AccessTools.FieldRef<Host, Queue<InputPacketQuad>> _inputBuffer;
        private static AccessTools.FieldRef<Host, int> _updatesPlaced;
        private static AccessTools.FieldRef<Host, Queue<InputPacket>> _sentPacketHistory;
        private static readonly MethodInfo M_InitPlayer = AccessTools.Method(typeof(CharacterSelectHandler_online), "InitPlayer");
        private static readonly MethodInfo M_ChangeAbilities = AccessTools.Method(typeof(SteamManager), "ChangePlayerAbilites");
        private static readonly FieldInfo F_selfRef = AccessTools.Field(typeof(CharacterSelectHandler_online), "selfRef");
        private static readonly FieldInfo F_networkClient = AccessTools.Field(typeof(SteamManager), "networkClient");
        private static readonly FieldInfo F_networkClientHandle = AccessTools.Field(typeof(SteamManager), "networkClientHandle"); // static
        private static readonly FieldInfo F_startFrameBuffer = AccessTools.Field(typeof(SteamManager), "startFrameBuffer");
        private static readonly FieldInfo F_checkForDesyncs = AccessTools.Field(typeof(SteamManager), "checkForDesyncs");

        internal static void Install(Harmony harmony)
        {
            try
            {
                _clients = AccessTools.FieldRefAccess<Host, List<Client>>("clients");
                _inputHistory = AccessTools.FieldRefAccess<Host, TimedInputPacket[]>("inputHistory");
                _localPlayerId = AccessTools.FieldRefAccess<Host, int>("localPlayerId");
                _allClientsSynced = AccessTools.FieldRefAccess<Host, bool>("allClientsSynced");
                _inputBuffer = AccessTools.FieldRefAccess<Host, Queue<InputPacketQuad>>("InputBuffer");
                _updatesPlaced = AccessTools.FieldRefAccess<Host, int>("UpdatesPlacedInDelayBuffer");
                _sentPacketHistory = AccessTools.FieldRefAccess<Host, Queue<InputPacket>>("sentPacketHistory");
                foreach (var m in new MemberInfo[] { M_InitPlayer, M_ChangeAbilities, F_selfRef, F_networkClient, F_networkClientHandle, F_startFrameBuffer, F_checkForDesyncs })
                    if (m == null) throw new MissingMemberException("a member the mode needs");
                // Half a protocol is worse than none: if one of these can't be installed, take back the others.
                foreach (var t in new[]
                {
                    typeof(OnlineCharSelect_Start_Patch), typeof(OnlineCharSelect_Update_Patch), typeof(OnlineTeamLoop_Handler_Patch),
                    typeof(OnlineTeamLoop_Csbox_Patch), typeof(SpawnExpansion), typeof(DrawWinnersExpansion),
                    typeof(Netcode_HostGame_Patch), typeof(Netcode_HostNextLevel_Patch), typeof(Netcode_OnMessage_Patch),
                    typeof(Netcode_ForceStartGame_Patch), typeof(Netcode_InitNetworkClient_Patch), typeof(Netcode_ProcessNetworkPackets_Patch),
                    typeof(Netcode_HostUpdate_Patch), typeof(Netcode_HostInit_Patch), typeof(Netcode_ForceLoadNextLevel_Patch),
                    typeof(Netcode_LobbyCap_Patch), typeof(Netcode_AckOut_Patch), typeof(Netcode_AckIn_Patch), typeof(Sounds_Patch),
                }) new Harmony(HarmonyId).CreateClassProcessor(t).Patch();
                Plugin.Log.LogWarning("More than 4 players: ON (experimental). Every player needs it on.");
            }
            catch (Exception e)
            {
                Harmony.UnpatchID(HarmonyId);
                PlayerExpansion.Enabled = false;
                Plugin.Log.LogError("More than 4 players: not available in this version of the game. " + e);
            }
        }

        private const string HarmonyId = Plugin.Guid + ".players";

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
                connected = (byte)(1 + connected.Count),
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
            sp.seqNum = r.seqNum; sp.seed = r.seed; sp.nrOfPlayers = r.connected;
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
            catch (Exception e) { Plugin.Log.LogDebug("[Unbound] start parameters for the replay: " + e.Message); }
            if (GameSession.inMenus) CharacterSelectHandler_online.ForceStartGame();
            else SteamManager.ForceLoadNextLevel();
        }

        /// <summary>Host, between two rounds: the seed, level and abilities the game just chose for players 1 to 4,
        /// and the abilities players 5 to 8 have picked meanwhile.</summary>
        internal static void RefreshRoster(RosterEx r, Player host, NamedSpriteList icons)
        {
            var sp = SteamManager.startParameters;
            r.seqNum = sp.seqNum; r.seed = sp.seed; r.currentLevel = sp.currentLevel; r.frameBufferSize = sp.frameBufferSize;
            r.connected = sp.nrOfPlayers;
            void Set(int i, byte a, byte b, byte c) { r.ab1[i] = a; r.ab2[i] = b; r.ab3[i] = c; }
            Set(0, sp.p1_ability1, sp.p1_ability2, sp.p1_ability3);
            Set(1, sp.p2_ability1, sp.p2_ability2, sp.p2_ability3);
            Set(2, sp.p3_ability1, sp.p3_ability2, sp.p3_ability3);
            Set(3, sp.p4_ability1, sp.p4_ability2, sp.p4_ability3);
            byte Mine(int k, byte old) => host.Abilities.Count > k ? (byte)icons.IndexOf(host.Abilities[k].name) : old;
            for (int i = 4; i < r.nrOfPlayers; i++)
            {
                if (host.Id == i + 1) { Set(i, Mine(0, r.ab1[i]), Mine(1, r.ab2[i]), Mine(2, r.ab3[i])); continue; }
                foreach (var c in SteamManager.instance.connectedPlayers)
                    if (c.id == r.id[i]) Set(i, c.lobby_ability1, c.lobby_ability2, c.lobby_ability3);
            }
        }

        /// <summary>What the game does for players 1 to 4 when a level loads. Before it does, because it may load at once.</summary>
        internal static void ApplyExtraAbilities()
        {
            var r = RosterEx.Current;
            if (r == null || !IsActive) return;
            foreach (var p in PlayerHandler.Get().PlayerList())
            {
                int i = p.Id - 1;
                if (i < 4 || i >= r.nrOfPlayers) continue;
                M_ChangeAbilities.Invoke(null, new object[] { p, r.ab1[i], r.ab2[i], r.ab3[i], (int)r.nrOfAbilities, SteamManager.instance.abilityIcons });
            }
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
                var clients = _clients(host);
                var inputHistory = _inputHistory(host);
                int localPlayerId = _localPlayerId(host);
                bool allClientsSynced = _allClientsSynced(host);
                var inputBuffer = _inputBuffer(host);
                int updatesPlaced = _updatesPlaced(host);
                var sentPacketHistory = _sentPacketHistory(host);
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
                    _allClientsSynced(host) = true;
                    for (int k = 0; k < Host.CurrentDelayBufferSize; k++)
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
                    _updatesPlaced(host) = updatesPlaced;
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
                // The game's own method can't take over: button presses are already taken out of the queues here.
                Plugin.Log.LogError("[Unbound] netcode ProcessNetworkPacketsEx, ending the round: " + e);
                GameSessionHandler.EndGameImmediately();
                return false;
            }
        }

        private static void RouteInput(int playerId, InputPacket ip, ref InputPacketQuad item, InputPacket[] extra)
        {
            switch (playerId)
            {
                case 1:
                    byte delay = item.p1.targetDelayBufferSize;
                    item.p1 = ip;
                    if (delay > ip.targetDelayBufferSize) item.p1.targetDelayBufferSize = delay;
                    break;
                case 2: item.p2 = ip; break;
                case 3: item.p3 = ip; break;
                case 4: item.p4 = ip; break;
                default:
                    int idx = playerId - 5;
                    if (idx >= 0 && idx < extra.Length) extra[idx] = ip;
                    // The game reads how much delay each player's connection needs from players 1 to 4 only. Every
                    // PC does this to the same presses, so they still agree.
                    if (ip.targetDelayBufferSize > item.p1.targetDelayBufferSize) item.p1.targetDelayBufferSize = ip.targetDelayBufferSize;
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
        private static void Postfix(Player hostPlayer, NamedSpriteList abilityIcons)
        {
            try
            {
                var r = RosterEx.Current;
                if (r == null || !NetcodeExpansion.IsActive) return;
                NetcodeExpansion.RefreshRoster(r, hostPlayer, abilityIcons);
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
                // The game's own start packet knows 4 players. It comes right before the roster, so skip it for a
                // game that starts with more, and for every later round of such a game, however many are left.
                if (size == NetworkTools.startRequestPacketSize && SteamManager.instance.currentLobby.IsOwnedBy(identity.SteamId))
                {
                    if (!GameSession.inMenus) return !NetcodeExpansion.IsActive;
                    if (System.Runtime.InteropServices.Marshal.ReadByte(data, 6) > 4) return false;   // number of players
                    RosterEx.Current = null;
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
            throw new InvalidOperationException("'previousInputQuad' was not found in Host.Update");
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

    // I. "I received this" messages start with the sender's player number, and the game takes 5 and 6 there for
    //    lobby pings and their answers: from players 5 and 6 they never arrived and the round never began.
    //    Players above 4 send their number + 64, which the receiver takes off again.
    [HarmonyPatch]
    internal static class Netcode_AckOut_Patch
    {
        internal const byte Mark = 64;

        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Client), "SendAck");
            yield return AccessTools.Method(typeof(Host), "ReadPacket");
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var vanilla = AccessTools.Method(typeof(NetworkTools), "EncodeAckForNetwork");
            int found = 0;
            foreach (var c in instructions)
            {
                if (c.Calls(vanilla)) { c.operand = AccessTools.Method(typeof(Netcode_AckOut_Patch), nameof(Encode)); found++; }
                yield return c;
            }
            if (found != 1) throw new InvalidOperationException(original.Name + " encodes " + found + " acks, not 1");
        }

        private static void Encode(ref byte[] data, Ack ack)
        {
            if (ack.playerId > 4) ack.playerId += Mark;
            NetworkTools.EncodeAckForNetwork(ref data, ack);
        }
    }

    [HarmonyPatch(typeof(Host), "ReadPacket")]
    internal static class Netcode_AckIn_Patch
    {
        private static void Prefix(byte[] bytes, int size)
        {
            if (size == 6 && bytes[0] > Netcode_AckOut_Patch.Mark) bytes[0] -= Netcode_AckOut_Patch.Mark;
        }
    }

    // K. Some sounds exist once per player, for 4 players ("beamCharge3"). A missing one is silence, except the Beam's:
    //    there the game goes on with sound number -1 and the round breaks off. Players 5..8 use those of 1..4.
    [HarmonyPatch]
    internal static class Sounds_Patch
    {
        private static readonly string[] PerPlayer = { "beamCharge", "slimeJump", "slimeLand", "slimeWalk" };

        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(AudioManager), "PlayInterruptable", new[] { typeof(string) });
            yield return AccessTools.Method(typeof(AudioManager), "Play", new[] { typeof(string), typeof(float) });
        }

        private static void Prefix(ref string name)
        {
            int last = name.Length - 1;
            if (last < 1 || name[last] < '5' || name[last] > '8') return;
            foreach (string s in PerPlayer)
                if (last == s.Length && name.StartsWith(s, StringComparison.Ordinal)) { name = s + (char)(name[last] - 4); return; }
        }
    }

    // J. Players 5..8's abilities at a level change.
    [HarmonyPatch(typeof(SteamManager), "ForceLoadNextLevel")]
    internal static class Netcode_ForceLoadNextLevel_Patch
    {
        private static void Prefix()
        {
            try { NetcodeExpansion.ApplyExtraAbilities(); }
            catch (Exception e) { Plugin.Log.LogError("[Unbound] netcode ForceLoadNextLevel: " + e); }
        }
    }
}
