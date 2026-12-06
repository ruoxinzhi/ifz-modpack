using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Player B's labour corps.
    ///
    /// B's workers are real characters: they come out of the official runtime
    /// group builder behind SpawnSquadAt (GameConsoleCommandHandler:857), so they
    /// walk, fight and get hurt like anyone else. They are deliberately kept out
    /// of the host's WorkersController roster, which is what keeps A's workforce
    /// and B's workforce from stealing each other's jobs - the isolation is
    /// structural, not a filter.
    ///
    /// The site tick asks for the characters standing near a site and hands them
    /// to the native ConstructableWork.Execute(worker) step.
    /// </summary>
    public static class NetLabor
    {
        private static readonly List<object> Corps = new List<object>();
        private static readonly Dictionary<object, object> WorkerGroups = new Dictionary<object, object>();
        private static PropertyInfo _characters;      // Group.Characters
        private static PropertyInfo _position;        // Character.Position
        private static readonly List<NearEntry> Frame = new List<NearEntry>();
        private static bool _frameReady;
        private static bool _bound;
        private static string _why = "not bound";

        /// <summary>How many builders may work one site at a time.</summary>
        public static int MaxPerSite = 6;

        /// <summary>How close a builder has to be to the site to work it (metres).</summary>
        public static float Reach = 34f;

        private struct NearEntry
        {
            public object Character;
            public float X, Z;
            public object Group;
        }

        public static bool Bound { get { return _bound; } }
        public static string Unavailable { get { return _why; } }

        public static bool Bind()
        {
            _why = "";
            try
            {
                Type group = ReflectionUtil.FindType("Gameplay.Units.Group");
                // 0.26.10 moved Character into Gameplay.Units.Characters. The old singular
                // name still exists here only as a fallback for older builds; using it as
                // the sole lookup left the whole worker scan unbound on the new game.
                Type character = ReflectionUtil.FindType("Gameplay.Units.Characters.Character")
                                 ?? ReflectionUtil.FindType("Gameplay.Units.Character");
                if (group == null || character == null) { _why = "no group/character types"; return false; }
                _characters = group.GetProperty("Characters",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_characters == null)
                {
                    _why = "group has no Characters";
                    return false;
                }
                _position = character.GetProperty("Position",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_position == null) { _why = "character has no Position"; return false; }
                _bound = true;
                return true;
            }
            catch (Exception e)
            {
                _why = e.Message;
                return false;
            }
        }

        public static void Unbind()
        {
            _bound = false;
            Reset();
            _why = "unbound";
        }

        /// <summary>A freshly spawned group becomes B's workforce.</summary>
        public static void Enlist(object group)
        {
            if (!AvailableGroup(group)) return;
            for (int i = 0; i < Corps.Count; i++)
                if (ReferenceEquals(Corps[i], group)) return;
            Corps.Add(group);
            BeginFrame();
        }

        public static void Discharge(object group)
        {
            bool removed = false;
            for (int i = Corps.Count - 1; i >= 0; i--)
                if (ReferenceEquals(Corps[i], group)) { Corps.RemoveAt(i); removed = true; }
            if (removed) BeginFrame();
        }

        public static void Reset()
        {
            Corps.Clear();
            WorkerGroups.Clear();
            Frame.Clear();
            _frameReady = false;
        }

        /// <summary>Living characters in B's corps.</summary>
        public static int Count()
        {
            if (!_bound) return 0;
            int n = 0;
            foreach (object c in All()) n++;
            return n;
        }

        /// <summary>
        /// Invalidate the snapshot. Idle frames need no worker scan; the first site
        /// requesting Near() builds it once for all sites and seats in this frame.
        /// </summary>
        public static void BeginFrame()
        {
            Frame.Clear();
            WorkerGroups.Clear();
            _frameReady = false;
        }

        private static void EnsureFrame()
        {
            if (_frameReady) return;
            foreach (object character in All())
            {
                if (character == null) continue;
                float cx, cz;
                if (!PositionOf(character, out cx, out cz)) continue;
                object group;
                WorkerGroups.TryGetValue(character, out group);
                Frame.Add(new NearEntry { Character = character, X = cx, Z = cz, Group = group });
            }
            _frameReady = true;
        }

        public static int FrameCount { get { return Frame.Count; } }

        /// <summary>Builders within reach of a site, capped per site.</summary>
        public static object[] Near(float x, float z, float radius)
        {
            if (!_bound) return new object[0];
            EnsureFrame();
            var found = new List<object>();
            float limit = radius * radius;
            for (int i = 0; i < Frame.Count; i++)
            {
                NearEntry e = Frame[i];
                if (!AvailableWorker(e.Character, e.Group)
                    || NetCoop.OwnerOfGroup(e.Group) != NetCoop.CurrentOwner) continue;
                float dx = e.X - x;
                float dz = e.Z - z;
                if (dx * dx + dz * dz > limit) continue;
                found.Add(e.Character);
                if (found.Count >= MaxPerSite) break;
            }
            return found.ToArray();
        }

        private static IEnumerable All()
        {
            var seen = new HashSet<object>();
            for (int i = Corps.Count - 1; i >= 0; i--)
            {
                object group = Corps[i];
                if (!AvailableGroup(group)) { Corps.RemoveAt(i); continue; }
                IEnumerable list = null;
                try { list = _characters.GetValue(group, null) as IEnumerable; }
                catch (Exception) { list = null; }
                if (list == null) { Corps.RemoveAt(i); continue; }
                foreach (object c in list)
                    if (AvailableWorker(c, group) && seen.Add(c))
                    {
                        WorkerGroups[c] = group;
                        yield return c;
                    }
            }
        }

        private static bool AvailableGroup(object group)
        { return GameBridge.Alive(group) && !Equals(GameBridge.Member(group, "IsDestroying"), true); }

        private static bool AvailableWorker(object character, object group)
        {
            if (!AvailableGroup(group) || !GameBridge.Alive(character)) return false;
            // Native AssignGroup removes deaths, disbands and transfers immediately;
            // a position sampled earlier in the frame must not retain that membership.
            if (GameBridge.HasMember(character, "IGroup")
                && !ReferenceEquals(GameBridge.Member(character, "IGroup"), group)) return false;
            MethodInfo isDead = GameBridge.Method(character.GetType(), "IsDead");
            if (isDead != null)
            {
                try { return !Convert.ToBoolean(isDead.Invoke(character, null)); }
                catch (Exception) { return false; }
            }
            object health = GameBridge.HealthOf(character);
            return health == null || !GameBridge.HasMember(health, "Hp") || GameBridge.HpOf(health) > 0f;
        }

        private static bool PositionOf(object character, out float x, out float z)
        {
            x = z = 0f;
            try
            {
                object v = _position.GetValue(character, null);
                if (v == null) return false;
                UnityEngine.Vector3 p = (UnityEngine.Vector3)v;
                x = p.x;
                z = p.z;
                return true;
            }
            catch (Exception) { return false; }
        }
    }
}
