using System;
using System.Collections.Generic;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>One person's authoritative wound state, as the host sees it.</summary>
    public sealed class CombatState
    {
        public string Id;
        public float Hp01;   // 0..1 of MaxHp
        public bool Dead;
        public bool NativeDeath;
    }

    /// <summary>
    /// Makes the guest show the host's wounds instead of its own guess.
    ///
    /// Positions and group destinations already cross the wire, but health did not: a
    /// guest's local fight simulation rolls its own hits, so the same person could be
    /// bleeding on one screen and untouched on the other, and a corpse could keep
    /// standing until the next group count arrived. This layer sends only what changed
    /// (hp delta >= 1% or a death), so the cost follows the fighting, not the roster.
    ///
    /// The host remains authoritative. The guest applies the absolute value: a drop uses
    /// the game's own SubtractHp so the hit reaction plays, a rise uses SetHp, and a death
    /// uses Health.Kill so the death animation and drop are the game's.
    /// </summary>
    public static class NetCombat
    {
        /// <summary>Entries per message. A big fight is spread over a few ticks.</summary>
        public static int MaxPerTick = 96;
        /// <summary>Maximum characters inspected per poll when no wound is changing.</summary>
        public static int MaxExaminedPerTick = 256;
        /// <summary>Ignore rounding noise; 1% of max hp is one visible pixel on the bar.</summary>
        public static float ChangeEpsilon = 0.01f;
        /// <summary>Correct any drift with a full pass this often (real seconds).</summary>
        public static float FullResyncSeconds = 8f;
        private static readonly int MaxPendingDeaths = 32768;

        private static readonly string HarmonyId = "ifz.modpack.net.combat";
        private static HarmonyLib.Harmony _harmony;
        private static MethodInfo _deathHook;
        private static Type _deathControllerType;
        private static readonly Queue<string> PendingDeaths = new Queue<string>();
        private static readonly HashSet<string> PendingDeathIds = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> DeathTombstones = new List<string>();
        private static readonly HashSet<string> DeathTombstoneIds = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> ReceivedResidentDeaths = new HashSet<string>(StringComparer.Ordinal);
        private static bool _terminalHistoryOverflow;

        private static Type _characterType;
        private static PropertyInfo _health;
        private static PropertyInfo _id;
        private static PropertyInfo _hp;
        private static PropertyInfo _maxHp;
        private static MethodInfo _setHp;
        private static MethodInfo _subtractHp;
        private static MethodInfo _kill;
        private static object _reasonEnemy;
        private static object _reasonNone;

        private static readonly Dictionary<string, float> LastHp = new Dictionary<string, float>();
        private static readonly HashSet<string> LastDead = new HashSet<string>();

        private static bool _bound;
        private static string _why = "not bound";
        private static int _cursor;
        private static int _sent;
        private static int _applied;
        private static int _deaths;
        private static float _lastFull = -999f;
        private static bool _fullPassPending;
        private static int _fullPassRemaining;

        public static bool Bound { get { return _bound; } }
        public static bool DeathCaptureReady { get { return _bound && _harmony != null; } }
        public static string HostAdmissionRefusal
        {
            get
            {
                if (_terminalHistoryOverflow) return "combat death history exceeded; reopen the room";
                return DeathCaptureReady ? null : "native resident death capture unavailable: " + _why;
            }
        }
        public static string Unavailable { get { return _why; } }
        public static int Sent { get { return _sent; } }
        public static int Applied { get { return _applied; } }
        public static int Deaths { get { return _deaths; } }
        public static bool Bind()
        {
            _bound = false;
            _why = "";
            try
            {
                _characterType = NetUnits.CharacterType
                                 ?? ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
                if (_characterType == null) { _why = "no Character type"; return false; }
                _health = _characterType.GetProperty("Health",
                    BindingFlags.Public | BindingFlags.Instance);
                _id = _characterType.GetProperty("Id",
                    BindingFlags.Public | BindingFlags.Instance);
                Type health = _health == null ? null : _health.PropertyType;
                if (health == null) { _why = "character has no Health"; return false; }

                _hp = health.GetProperty("Hp", BindingFlags.Public | BindingFlags.Instance);
                _maxHp = health.GetProperty("MaxHp", BindingFlags.Public | BindingFlags.Instance);
                _setHp = health.GetMethod("SetHp", BindingFlags.Public | BindingFlags.Instance,
                    null, new[] { typeof(float) }, null);
                _subtractHp = FindSubtractHp(health);
                _kill = health.GetMethod("Kill", BindingFlags.Public | BindingFlags.Instance,
                    null, new[] { ReflectionUtil.FindType("Gameplay.Units.SubtractionHpReason") }, null)
                        ?? health.GetMethod("Kill", BindingFlags.Public | BindingFlags.Instance,
                            null, Type.EmptyTypes, null);

                Type reason = ReflectionUtil.FindType("Gameplay.Units.SubtractionHpReason");
                _reasonEnemy = reason == null ? null : Enum.ToObject(reason, 1);
                _reasonNone = reason == null ? null : Enum.ToObject(reason, 0);

                _bound = _id != null && _hp != null && _maxHp != null
                         && _setHp != null && _kill != null;
                if (!_bound) _why = "health spine incomplete";
                else InstallDeathCapture();
                return _bound;
            }
            catch (Exception e)
            {
                _why = e.Message;
                return false;
            }
        }

        private static MethodInfo FindSubtractHp(Type health)
        {
            foreach (MethodInfo m in health.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "SubtractHp") continue;
                int n = m.GetParameters().Length;
                if (n == 4 || n == 2) return m;
            }
            return null;
        }

        private static void InstallDeathCapture()
        {
            _deathControllerType = ReflectionUtil.FindType("Controllers.CharacterLogic.CitizensController");
            MethodInfo target = null;
            if (_deathControllerType != null)
                foreach (MethodInfo method in _deathControllerType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    ParameterInfo[] parameters = method.GetParameters();
                    if (method.Name == "RemoveCitizen" && parameters.Length == 1
                        && parameters[0].ParameterType.IsAssignableFrom(_characterType))
                    { target = method; break; }
                }
            if (_harmony != null && target == _deathHook) return;
            RemoveDeathCapture();
            if (target == null) { _why = "native resident removal boundary unavailable"; return; }
            var harmony = new HarmonyLib.Harmony(HarmonyId);
            try
            {
                harmony.Patch(target, new HarmonyLib.HarmonyMethod(typeof(NetCombat).GetMethod(
                    "ResidentRemovalPrefix", BindingFlags.NonPublic | BindingFlags.Static)), null);
                _deathHook = target; _harmony = harmony;
            }
            catch (Exception e)
            {
                harmony.UnpatchAll(HarmonyId);
                _why = "character death capture: " + e.Message; ModPackLog.Warn(_why);
            }
        }

        private static void RemoveDeathCapture()
        {
            if (_harmony != null) _harmony.UnpatchAll(HarmonyId);
            _harmony = null; _deathHook = null;
        }

        // Native death removes every roster entry and destroys the wrapper before the
        // next poll. Capture the identity here; roster disappearance is never a death.
        private static void ResidentRemovalPrefix(object __0)
        {
            if (!_bound || !NetPatches.Hosting || !NetPatches.WorldAuthority) return;
            CombatState state = Describe(__0);
            if (state == null || !state.Dead || state.Hp01 > 0f || DeathTombstoneIds.Contains(state.Id)) return;
            if (DeathTombstones.Count >= MaxPendingDeaths)
            {
                _terminalHistoryOverflow = true;
                ModPackLog.Warn("combat death backlog exceeded; ending guest synchronization");
                foreach (NetRoom.Entry peer in NetRoom.Snapshot)
                    peer.Session.Disconnect("combat death backlog exceeded");
                return;
            }
            PendingDeaths.Enqueue(state.Id); PendingDeathIds.Add(state.Id);
            DeathTombstones.Add(state.Id); DeathTombstoneIds.Add(state.Id);
        }

        private static CombatState DeathState(string id)
        { return new CombatState { Id = id, Hp01 = 0f, Dead = true, NativeDeath = true }; }

        public static void Unbind()
        {
            _bound = false;
            RemoveDeathCapture();
            Reset();
            _why = "unbound";
        }

        public static void Reset()
        {
            LastHp.Clear();
            LastDead.Clear();
            PendingDeaths.Clear(); PendingDeathIds.Clear();
            DeathTombstones.Clear(); DeathTombstoneIds.Clear();
            ReceivedResidentDeaths.Clear(); _terminalHistoryOverflow = false;
            _cursor = 0;
            _sent = _applied = _deaths = 0;
            _lastFull = -999f;
            _fullPassPending = false;
            _fullPassRemaining = 0;
        }

        public static int ExaminationBudget(int rosterCount, int maxExamined)
        {
            if (rosterCount <= 0) return 0;
            return Math.Min(rosterCount, Math.Max(1, maxExamined));
        }

        // ------------------------------------------------------------- host side

        /// <summary>
        /// Changed wounds only. A full pass every <see cref="FullResyncSeconds"/> repairs a
        /// dropped packet; the ring cursor keeps one enormous fight from stalling a frame.
        /// </summary>
        public static List<CombatState> Collect()
        {
            return CollectFrom(NetUnits.CombatRoster());
        }

        /// <summary>
        /// One-shot full roster for a guest that just took its seat. The wound baseline is
        /// global, not per session: a hit already shown to an older guest is treated as
        /// "unchanged" for the newcomer, who would otherwise wait out FullResyncSeconds
        /// before its bars agree with the host's. This private read never acknowledges
        /// a wound on behalf of the room's other guests.
        /// </summary>
        public static List<CombatState> CollectFull()
        {
            var result = new List<CombatState>();
            if (!_bound) return result;
            var tombstones = new HashSet<string>(DeathTombstoneIds, StringComparer.Ordinal);
            foreach (string id in DeathTombstones) result.Add(DeathState(id));
            IList<object> all = NetUnits.CombatRoster();
            if (all == null) return result;
            for (int i = 0; i < all.Count; i++)
            {
                CombatState state = Describe(all[i]);
                if (state == null || tombstones.Contains(state.Id)) continue;
                result.Add(state);
            }
            _sent += result.Count;
            return result;
        }

        public static List<CombatState> CollectFull(IList<object> characters)
        {
            var result = new List<CombatState>();
            if (!_bound || characters == null) return result;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < characters.Count; i++)
            {
                CombatState state = Describe(characters[i]);
                if (state == null || !seen.Add(state.Id)) continue;
                result.Add(DeathTombstoneIds.Contains(state.Id) ? DeathState(state.Id) : state);
            }
            _sent += result.Count;
            return result;
        }

        /// <summary>Private newcomer state, without acknowledging room broadcast wounds.</summary>
        public static IEnumerable<NetMessage> BaselineStream()
        {
            if (!_bound) yield break;
            var deaths = new List<string>(DeathTombstones);
            var deathIds = new HashSet<string>(deaths, StringComparer.Ordinal);
            var roster = new List<object>(NetUnits.CombatRoster());
            var batch = new List<CombatState>(); int examined = 0;
            int cap = Math.Min(ushort.MaxValue, Math.Max(1, MaxPerTick));
            foreach (string id in deaths)
            {
                batch.Add(DeathState(id));
                if (batch.Count == cap)
                { _sent += batch.Count; yield return NetCmd.EncCombat(batch); batch.Clear(); }
                if (++examined == 128) { examined = 0; yield return null; }
            }
            foreach (object character in roster)
            {
                CombatState state = Describe(character);
                if (state != null && !deathIds.Contains(state.Id)) batch.Add(state);
                if (batch.Count == cap)
                { _sent += batch.Count; yield return NetCmd.EncCombat(batch); batch.Clear(); }
                if (++examined == 128) { examined = 0; yield return null; }
            }
            if (batch.Count > 0) { _sent += batch.Count; yield return NetCmd.EncCombat(batch); }
        }

        /// <summary>Same walk over an explicit roster; the host passes the live one.</summary>
        public static List<CombatState> CollectFrom(IList<object> all)
        {
            var result = new List<CombatState>();
            if (!_bound) return result;
            int cap = Math.Min(ushort.MaxValue, Math.Max(1, MaxPerTick));
            var terminal = new HashSet<string>(StringComparer.Ordinal);
            while (PendingDeaths.Count > 0 && result.Count < cap)
            {
                string id = PendingDeaths.Dequeue(); PendingDeathIds.Remove(id); terminal.Add(id);
                LastHp[id] = 0f; LastDead.Add(id); result.Add(DeathState(id));
            }
            if (all == null || all.Count == 0)
            {
                _cursor = 0; _fullPassPending = false; _fullPassRemaining = 0;
                _sent += result.Count;
                return result;
            }

            float now = UnityEngine.Time.unscaledTime;
            bool fullRequested = now - _lastFull >= FullResyncSeconds || now < _lastFull;
            if (fullRequested && !_fullPassPending)
            {
                _lastFull = now;
                _fullPassPending = true;
                _fullPassRemaining = all.Count;
            }
            bool full = _fullPassPending;

            int start = _cursor >= 0 && _cursor < all.Count ? _cursor : 0;
            int examined = 0;
            int budget = ExaminationBudget(all.Count, MaxExaminedPerTick);
            if (full) budget = Math.Min(budget, _fullPassRemaining);
            for (; examined < budget && result.Count < cap; examined++)
            {
                CombatState state = Describe(all[(start + examined) % all.Count]);
                if (state == null || DeathTombstoneIds.Contains(state.Id) || PendingDeathIds.Contains(state.Id)
                    || terminal.Contains(state.Id)) continue;

                float last;
                bool had = LastHp.TryGetValue(state.Id, out last);
                bool wasDead = LastDead.Contains(state.Id);
                bool changed = full || !had
                               || Math.Abs(last - state.Hp01) >= ChangeEpsilon
                               || wasDead != state.Dead;
                if (!changed) continue;

                LastHp[state.Id] = state.Hp01;
                if (state.Dead) LastDead.Add(state.Id); else LastDead.Remove(state.Id);
                result.Add(state);
            }
            _cursor = (start + examined) % all.Count;
            if (_fullPassPending)
            {
                _fullPassRemaining -= examined;
                if (_fullPassRemaining <= 0) _fullPassPending = false;
            }
            _sent += result.Count;
            return result;
        }

        private static CombatState Describe(object character)
        {
            if (!GameBridge.Alive(character)) return null;
            try
            {
                string id = _id.GetValue(character, null) as string;
                if (string.IsNullOrEmpty(id)) return null;
                object health = _health.GetValue(character, null);
                if (health == null) return null;
                float max = Convert.ToSingle(_maxHp.GetValue(health, null));
                float hp = Convert.ToSingle(_hp.GetValue(health, null));
                if (max <= 0f) return null;
                float ratio = hp / max;
                if (ratio < 0f) ratio = 0f;
                if (ratio > 1f) ratio = 1f;
                return new CombatState
                {
                    Id = id,
                    Hp01 = ratio,
                    Dead = hp <= 0.01f
                };
            }
            catch (Exception) { return null; }
        }

        // ------------------------------------------------------------ guest side

        /// <summary>
        /// Write the host's wounds onto our copy of the same people. Returns how many
        /// characters were touched.
        /// </summary>
        public static int Apply(List<CombatState> states)
        {
            return ApplyTo(states, NetUnits.Find);
        }

        /// <summary>Same write with an explicit lookup; the guest passes the live roster.</summary>
        public static int ApplyTo(List<CombatState> states, Func<string, object> lookup)
        {
            if (!_bound || states == null || lookup == null) return 0;
            int touched = 0;
            for (int i = 0; i < states.Count; i++)
            {
                CombatState state = states[i];
                if (state == null || string.IsNullOrEmpty(state.Id)) continue;
                if (state.Dead && state.NativeDeath)
                {
                    if (ReceivedResidentDeaths.Count >= MaxPendingDeaths && !ReceivedResidentDeaths.Contains(state.Id))
                        throw new InvalidOperationException("resident death history exceeded");
                    ReceivedResidentDeaths.Add(state.Id);
                }
                object character = lookup(state.Id);
                if (character == null) continue;
                object health;
                float local, max;
                try
                {
                    health = _health.GetValue(character, null);
                    if (health == null) continue;
                    max = Convert.ToSingle(_maxHp.GetValue(health, null));
                    local = Convert.ToSingle(_hp.GetValue(health, null));
                }
                catch (Exception) { continue; }
                if (max <= 0f) continue;
                if (!state.Dead && ReceivedResidentDeaths.Contains(state.Id)) continue;

                if (state.Dead)
                {
                    if (state.NativeDeath)
                    {
                        try
                        {
                            string actualId = _id.GetValue(character, null) as string;
                            if (!string.Equals(actualId, state.Id, StringComparison.Ordinal)) continue;
                        }
                        catch (Exception) { continue; }
                    }
                    if (local > 0.01f && Kill(health)) _deaths++;
                    touched++;
                    continue;
                }

                float want = state.Hp01 * max;
                if (local > want + 0.5f)
                    Damage(health, local - want, want);
                else if (want > local + 0.5f)
                    Set(health, want);
                else
                {
                    _applied++;
                    continue;
                }
                _applied++;
                touched++;
            }
            return touched;
        }

        internal static bool ResidentDeathReceived(string id)
        { return id != null && ReceivedResidentDeaths.Contains(id); }

        internal static void ApplyResidentDeath(string id, object character)
        {
            if (!_bound || !ResidentDeathReceived(id) || !GameBridge.Alive(character)) return;
            ApplyTo(new List<CombatState> { DeathState(id) }, ignored => character);
        }

        private static bool Kill(object health)
        {
            try
            {
                if (_kill.GetParameters().Length == 0) _kill.Invoke(health, null);
                else _kill.Invoke(health, new[] { _reasonNone });
                return true;
            }
            catch (Exception) { return false; }
        }

        private static void Damage(object health, float amount, float targetHp)
        {
            try
            {
                if (_subtractHp == null)
                {
                    _setHp.Invoke(health, new object[] { targetHp });
                    return;
                }
                if (_subtractHp.GetParameters().Length == 2)
                    _subtractHp.Invoke(health, new object[] { amount, _reasonEnemy });
                else
                    _subtractHp.Invoke(health, new object[] { amount, _reasonEnemy, null, true });
            }
            catch (Exception) { }
        }

        private static void Set(object health, float hp)
        {
            try { _setHp.Invoke(health, new object[] { hp }); }
            catch (Exception) { }
        }

        public static string Line()
        {
            if (!_bound) return "";
            return "战斗同步 " + _applied + " 人"
                   + (_deaths > 0 ? "（" + _deaths + " 死）" : "");
        }
    }
}
