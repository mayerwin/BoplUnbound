using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using BoplFixedMath;
using HarmonyLib;

namespace BoplUnbound
{
    /// <summary>One set of values, in percent of the game's own. The same for every player of a match.</summary>
    internal struct RuleSet : IEquatable<RuleSet>
    {
        internal const int Count = 4;
        internal const int Size = 0, Speed = 1, Gravity = 2, Recharge = 3;

        private ushort _size, _speed, _gravity, _recharge;

        internal static readonly RuleSet Normal = new RuleSet { _size = 100, _speed = 100, _gravity = 100, _recharge = 100 };

        internal int this[int rule]
        {
            get => rule == Size ? _size : rule == Speed ? _speed : rule == Gravity ? _gravity : _recharge;
            set
            {
                ushort v = (ushort)Rules.All[rule].Clamp(value);
                if (rule == Size) _size = v; else if (rule == Speed) _speed = v; else if (rule == Gravity) _gravity = v; else _recharge = v;
            }
        }

        internal void Write(BinaryWriter w) { for (int i = 0; i < Count; i++) w.Write((ushort)this[i]); }

        internal static RuleSet Read(BinaryReader r)
        {
            var s = Normal;
            for (int i = 0; i < Count; i++) s[i] = r.ReadUInt16();
            return s;
        }

        public bool Equals(RuleSet o) => _size == o._size && _speed == o._speed && _gravity == o._gravity && _recharge == o._recharge;

        internal bool IsNormal => Equals(Normal);

        public override string ToString()
        {
            if (IsNormal) return "normal";
            var self = this;
            return string.Join(", ", Enumerable.Range(0, Count).Where(i => self[i] != 100).Select(i => Rules.All[i].Label + " " + Rules.Text(self[i])));
        }
    }

    internal class Rule
    {
        internal string Key, Label, Help;
        internal int[] Steps;
        internal ConfigEntry<int> Entry;

        internal int Clamp(int v) => Math.Max(Steps[0], Math.Min(Steps[Steps.Length - 1], v));

        /// <summary>The next step up or down from any value, also one typed into the config file.</summary>
        internal int Next(int from, int direction)
        {
            if (direction > 0) { foreach (int s in Steps) if (s > from) return s; }
            else for (int i = Steps.Length - 1; i >= 0; i--) if (Steps[i] < from) return Steps[i];
            return from;
        }
    }

    /// <summary>
    /// The rules of the match, and where they act on the game.
    ///
    /// Every PC simulates the whole match, so all of them must use the same values from the first tick of a round
    /// to its last. That is why there are two sets: <see cref="Own"/> is what this PC has chosen and can change at
    /// any time; <see cref="Active"/> is what the running round uses, set when it begins and never during it.
    ///
    /// The game's own numbers are not overwritten: the places that read them multiply what they read. All of it is
    /// the game's fixed point arithmetic, and at 100 % the value comes back unchanged.
    /// </summary>
    internal static class Rules
    {
        internal static readonly Rule[] All =
        {
            new Rule { Key = "SizePercent", Label = "size", Steps = new[] { 40, 60, 80, 100, 125, 150, 200, 250 },
                Help = "Size of every player at the start of a round." },
            new Rule { Key = "SpeedPercent", Label = "speed", Steps = new[] { 50, 75, 100, 125, 150, 200, 250, 300 },
                Help = "How fast every player runs, and steers in the air." },
            new Rule { Key = "GravityPercent", Label = "gravity", Steps = new[] { 25, 50, 75, 100, 125, 150, 200, 300 },
                Help = "Gravity for players and for everything that falls or is thrown." },
            new Rule { Key = "RechargePercent", Label = "recharge", Steps = new[] { 25, 50, 75, 100, 150, 200, 300, 500 },
                Help = "How fast abilities come back, in proportion to each one's own waiting time: 200 halves every wait, 50 doubles it." },
        };

        private static ConfigEntry<bool> _everyoneMayChange;
        internal static bool EveryoneMayChange => _everyoneMayChange.Value;

        internal static RuleSet Own { get; private set; } = RuleSet.Normal;
        internal static RuleSet Active { get; private set; } = RuleSet.Normal;

        private static Fix _size = Fix.One, _speed = Fix.One, _gravity = Fix.One, _recharge = Fix.One;

        internal static string Text(int percent) => "x" + (percent / 100f).ToString("0.##", CultureInfo.InvariantCulture);

        internal static void Bind(ConfigFile config)
        {
            var own = RuleSet.Normal;
            for (int i = 0; i < All.Length; i++)
            {
                var r = All[i];
                r.Entry = config.Bind("Rules", r.Key, 100, new ConfigDescription(
                    r.Help + " 100 is the normal game. Online, the lobby owner's values count for everybody.",
                    new AcceptableValueRange<int>(r.Steps[0], r.Steps[r.Steps.Length - 1])));
                own[i] = r.Entry.Value;
            }
            Own = own;
            _everyoneMayChange = config.Bind("Rules", "EveryoneCanChange", true,
                "In a lobby of yours, let the other players change the rules too. Off: only you can.");
        }

        internal static void SetOwn(int rule, int value)
        {
            var s = Own;
            s[rule] = value;
            if (s.Equals(Own)) return;
            Own = s;
            All[rule].Entry.Value = s[rule];
        }

        private static void Activate(RuleSet s)
        {
            Active = s;
            _size = Percent(s[RuleSet.Size]);
            _speed = Percent(s[RuleSet.Speed]);
            _gravity = Percent(s[RuleSet.Gravity]);
            _recharge = Percent(s[RuleSet.Recharge]);
        }

        private static Fix Percent(int p) => p == 100 ? Fix.One : (Fix)(long)p / (Fix)100L;

        /// <summary>The first thing a round does, on every PC, before anybody is on the map.</summary>
        private static void BeginRound()
        {
            Activate(GameLobby.isPlayingAReplay ? RuleSet.Normal : GameLobby.isOnlineGame ? RulesLink.TakeRoundRules() : Own);
            Plugin.Log.LogInfo("Round rules: " + Active);
        }

        internal static void BackInMenus() => Activate(RuleSet.Normal);

        // ---------------------------------------------------------------- where they act

        // Called right after the game reads a value.
        private static Fix TimesSpeed(Fix v) => v * _speed;
        private static Fix TimesGravity(Fix v) => v * _gravity;
        private static Fix TimesRecharge(Fix v) => v * _recharge;

        private static readonly Dictionary<MemberInfo, MethodInfo> Reads = new Dictionary<MemberInfo, MethodInfo>();
        private static readonly Dictionary<MethodBase, MethodInfo> Sites = new Dictionary<MethodBase, MethodInfo>();
        private static int _found;

        internal static bool Install(Harmony harmony)
        {
            try
            {
                MethodInfo speed = AccessTools.Method(typeof(Rules), nameof(TimesSpeed)), gravity = AccessTools.Method(typeof(Rules), nameof(TimesGravity)),
                    recharge = AccessTools.Method(typeof(Rules), nameof(TimesRecharge));
                void Read(MemberInfo member, MethodInfo times) => Reads.Add(member ?? throw new MissingMemberException("a value the rules act on"), times);

                Read(AccessTools.Field(typeof(PlayerPhysics), "maxSpeed"), speed);
                Read(AccessTools.Field(typeof(PlayerPhysics), "accel"), speed);
                Read(AccessTools.Field(typeof(PlayerPhysics), "airAccel"), speed);
                Read(AccessTools.PropertyGetter(typeof(PlayerPhysics), "Speed"), speed);
                Read(AccessTools.Field(typeof(PlayerPhysics), "gravity_accel"), gravity);
                Read(AccessTools.Field(typeof(DetPhysics), "gravityAccel"), gravity);
                Read(AccessTools.Field(typeof(DetPhysics), "ropeGravity"), gravity);
                Read(AccessTools.Field(typeof(DetPhysics), "playerGravity"), gravity);
                Read(AccessTools.Field(typeof(Drill), "gravityStr"), gravity);
                Read(AccessTools.Field(typeof(Drill), "strongGravity"), gravity);
                Read(AccessTools.Field(typeof(DynamicAbilityPickup), "gravity"), gravity);
                Read(AccessTools.Method(typeof(GameTime), "FixedDeltaTime", new[] { typeof(int), typeof(Fix) }), recharge);

                // How many reads each method has is checked, so a game update that moves one is noticed, not guessed at.
                foreach (var (type, method, times, reads) in new[]
                {
                    (typeof(PlayerPhysics), "Move", speed, 2),
                    (typeof(PlayerPhysics), "MachoMove", speed, 2),
                    (typeof(PlayerPhysics), "AirealMovement", speed, 4),
                    (typeof(BowTransform), "UpdateSim", speed, 2),
                    (typeof(GunTransform), "UpdateSim", speed, 2),
                    (typeof(PlayerPhysics), "AddGravityFactor", gravity, 2),
                    (typeof(PlayerBody), "LateUpdateSim", gravity, 1),
                    (typeof(PlayerBody), "AttachRope", gravity, 1),
                    (typeof(BounceBall), "AttachRope", gravity, 2),
                    (typeof(DetPhysics), "IntegrateBody", gravity, 1),
                    (typeof(DetPhysics), "Simulate", gravity, 1),
                    (typeof(DetPhysics), "SimulateRope", gravity, 1),
                    (typeof(Drill), "UpdateSim", gravity, 2),
                    (typeof(DynamicAbilityPickup), "UpdateSim", gravity, 1),
                    (typeof(SlimeController), "OldUpdate", recharge, 1),
                })
                {
                    var target = AccessTools.Method(type, method) ?? throw new MissingMethodException(type.Name, method);
                    Sites.Add(target, times);
                    harmony.Patch(target, transpiler: new HarmonyMethod(typeof(Rules), nameof(Multiply)));
                    if (_found != reads) throw new InvalidOperationException($"{type.Name}.{method} reads the values {_found} times, not {reads}");
                }
                harmony.Patch(AccessTools.Method(typeof(GameSessionHandler), "Init"), prefix: new HarmonyMethod(typeof(Rules), nameof(BeginRound)));
                harmony.Patch(AccessTools.Method(typeof(GameSessionHandler), "SpawnPlayers"), prefix: new HarmonyMethod(typeof(Rules), nameof(SetSizes)));
                return true;
            }
            catch (Exception e)
            {
                // Some rules without the others would only confuse; without the hooks above everything stays at 100 %.
                Plugin.Log.LogError("Rules: " + e);
                return false;
            }
        }

        // Runs again whenever another mod patches the same method later, so it may depend on nothing but its arguments.
        private static IEnumerable<CodeInstruction> Multiply(IEnumerable<CodeInstruction> code, MethodBase original)
        {
            _found = 0;
            foreach (var c in code)
            {
                yield return c;
                bool read = c.opcode == OpCodes.Ldfld || c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt;
                if (!read || !(c.operand is MemberInfo m) || !Reads.TryGetValue(m, out var times) || times != Sites[original]) continue;
                _found++;
                yield return new CodeInstruction(OpCodes.Call, times);
            }
        }

        /// <summary>The game resets everybody to size 1 between rounds; shrink and growth rays go on from ours.</summary>
        private static void SetSizes()
        {
            if (Active[RuleSet.Size] == 100) return;
            foreach (var p in PlayerHandler.Get().PlayerList()) p.Scale = _size;
        }
    }
}
