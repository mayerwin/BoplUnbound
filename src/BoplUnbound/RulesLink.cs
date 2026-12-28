using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using HarmonyLib;
using Steamworks;
using Steamworks.Data;

namespace BoplUnbound
{
    /// <summary>
    /// The rules between players, over the game's own Steam connections. The lobby's owner ("host") decides:
    ///
    ///   Hello   everybody, once per player they are connected to: "I have Bopl Unbound"
    ///   Lobby   host: the values shown in the panel, whenever they change
    ///   Wish    another player: "set this rule to that"
    ///   Round   host, right before the message that starts a round: the values of that round
    ///
    /// Steam delivers these in order, so Round is always there when the round starts, and nobody can be playing
    /// by last round's values. If one player doesn't have this mod, the round is played by the normal rules: they
    /// couldn't follow any others, and the match would fall apart.
    ///
    /// The game tells messages apart by their size alone and ignores sizes it doesn't know, 40 being one.
    /// </summary>
    internal static class RulesLink
    {
        private const byte Protocol = 1;
        private const int MessageSize = 40;
        private enum Kind : byte { Hello = 1, Lobby = 2, Wish = 3, Round = 4 }

        internal static bool Available;

        private static readonly HashSet<ulong> HaveIt = new HashSet<ulong>();
        private static readonly HashSet<SteamConnection> Greeted = new HashSet<SteamConnection>();

        private static RuleSet? _round;         // for the round about to start
        private static bool _heardHost, _mayChange, _applies;
        private static RuleSet _hosts = RuleSet.Normal;
        private static RuleSet _told;           // what we, as host, last told the others
        private static bool _toldMayChange, _toldApplies, _tellAgain;

        private static List<SteamConnection> Others => SteamManager.instance?.connectedPlayers;

        // ---------------------------------------------------------------- what the panel shows

        internal static bool AmHost => SteamManager.LocalPlayerIsLobbyOwner;

        /// <summary>The values to show, whether this player may change them, and what else they should know.</summary>
        internal static RuleSet Shown(bool online, out bool mayChange, out string note)
        {
            note = "";
            mayChange = true;
            if (!online || Others == null || Others.Count == 0) return Rules.Own;
            string missing = Missing();
            if (missing != null) note = missing + " doesn't have Bopl Unbound: normal rules for all";
            if (AmHost) return Rules.Own;
            mayChange = _heardHost && _mayChange;
            if (missing == null && _heardHost && !_applies) note = "somebody doesn't have Bopl Unbound: normal rules for all";
            else if (missing == null && !mayChange) note = "the host sets the rules";
            return _heardHost ? _hosts : RuleSet.Normal;
        }

        private static string Missing()
        {
            foreach (var c in Others) if (c != null && !HaveIt.Contains(c.id)) return string.IsNullOrEmpty(c.steamName) ? "a player" : c.steamName;
            return null;
        }

        internal static void Change(bool online, int rule, int value)
        {
            if (!online || AmHost) { Rules.SetOwn(rule, value); return; }
            foreach (var c in Others)
                if (c != null && c.Connected && IsHost(c.id)) Send(c, Kind.Wish, w => { w.Write((byte)rule); w.Write((ushort)value); });
        }

        // ---------------------------------------------------------------- sending

        internal static void Tick()
        {
            var others = Others;
            if (others == null) return;
            if (others.Count == 0)
            {
                if (Greeted.Count > 0) { Greeted.Clear(); HaveIt.Clear(); _heardHost = false; }
                return;
            }
            for (int i = 0; i < others.Count; i++)
            {
                var c = others[i];
                if (c == null || !c.Connected || !Greeted.Add(c)) continue;
                Send(c, Kind.Hello, w => { });
            }
            if (Greeted.Count > others.Count)
            {
                Greeted.RemoveWhere(c => !others.Contains(c));
                HaveIt.RemoveWhere(id => !others.Exists(c => c != null && c.id == id));
                if (!AmHost && !others.Exists(c => c != null && IsHost(c.id))) _heardHost = false;
            }
            if (!AmHost) { _tellAgain = true; return; }   // if the lobby becomes ours, start by telling them

            bool applies = Missing() == null;
            if (!_tellAgain && _told.Equals(Rules.Own) && _toldMayChange == Rules.EveryoneMayChange && _toldApplies == applies) return;
            _tellAgain = false;
            _told = Rules.Own; _toldMayChange = Rules.EveryoneMayChange; _toldApplies = applies;
            foreach (var c in others)
                if (c != null && c.Connected && HaveIt.Contains(c.id))
                    Send(c, Kind.Lobby, w => { w.Write(_toldMayChange); w.Write(_toldApplies); _told.Write(w); });
        }

        private static void Send(SteamConnection to, Kind kind, Action<BinaryWriter> write)
        {
            var bytes = new byte[MessageSize];
            using (var w = new BinaryWriter(new MemoryStream(bytes)))
            {
                w.Write((byte)'B'); w.Write((byte)'U'); w.Write((byte)'R'); w.Write(Protocol); w.Write((byte)kind);
                write(w);
            }
            to.Connection.SendMessage(bytes, SendType.Reliable | SendType.NoNagle);
        }

        private static bool IsHost(ulong id) => SteamManager.instance.currentLobby.IsOwnedBy(id);

        /// <summary>Host, just before the game sends its own "start the round".</summary>
        private static void SendRoundRules()
        {
            try
            {
                var rules = Missing() == null ? Rules.Own : RuleSet.Normal;
                _round = rules;
                foreach (var c in Others)
                    if (c != null && HaveIt.Contains(c.id)) Send(c, Kind.Round, rules.Write);
            }
            catch (Exception e) { _round = RuleSet.Normal; Plugin.Log.LogError("Round rules: " + e); }
        }

        internal static RuleSet TakeRoundRules()
        {
            var rules = _round ?? RuleSet.Normal;
            _round = null;
            return rules;
        }

        // ---------------------------------------------------------------- receiving

        /// <returns>true if the message was one of ours</returns>
        private static bool Receive(ulong sender, IntPtr data, int size)
        {
            if (size != MessageSize) return false;
            var bytes = new byte[size];
            Marshal.Copy(data, bytes, 0, size);
            if (bytes[0] != 'B' || bytes[1] != 'U' || bytes[2] != 'R') return false;
            if (bytes[3] != Protocol) return true;   // another version of the mod: as good as not having it
            if (HaveIt.Add(sender)) _tellAgain = true;

            var r = new BinaryReader(new MemoryStream(bytes, 5, size - 5));
            switch ((Kind)bytes[4])
            {
                case Kind.Hello:
                    _tellAgain = true;
                    break;
                case Kind.Lobby:
                    if (!IsHost(sender)) break;
                    _heardHost = true;
                    _mayChange = r.ReadBoolean();
                    _applies = r.ReadBoolean();
                    _hosts = RuleSet.Read(r);
                    break;
                case Kind.Wish:
                    int rule = r.ReadByte(), value = r.ReadUInt16();
                    if (AmHost && Rules.EveryoneMayChange && rule < RuleSet.Count && Others.Exists(c => c != null && c.id == sender)) Rules.SetOwn(rule, value);
                    break;
                case Kind.Round:
                    if (IsHost(sender)) _round = RuleSet.Read(r);
                    break;
            }
            return true;
        }

        [HarmonyPatch(typeof(SteamSocket), nameof(SteamSocket.OnMessage))]
        internal static class OnMessage_Patch
        {
            private static bool Prefix(NetIdentity identity, IntPtr data, int size)
            {
                try { return !Receive(identity.SteamId, data, size); }
                catch (Exception e) { Plugin.Log.LogError("Rules message: " + e); return true; }
            }
        }

        [HarmonyPatch(typeof(SteamManager), nameof(SteamManager.HostGame))]
        internal static class HostGame_Patch { private static void Prefix() => SendRoundRules(); }

        [HarmonyPatch(typeof(SteamManager), nameof(SteamManager.HostNextLevel))]
        internal static class HostNextLevel_Patch { private static void Prefix() => SendRoundRules(); }
    }
}
