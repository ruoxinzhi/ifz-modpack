using System;
using System.Collections.Generic;
using System.IO;

namespace IFZ.ModPack
{
    /// <summary>
    /// Player B's independent colony: ledger, construction sites, squads.
    ///
    /// Verified model (corpus): NPC factions build through
    /// StructuresController.CreateStructure(draft) -> position/AdjustToTerrain ->
    /// Structure.BuildImmediately() (NpcZoneController:418-426) - no player UI,
    /// no vanilla resource draw, no Work-system workers. Player B's buildings
    /// therefore never touch A's stockroom or A's workers by construction, and
    /// B's ledger is the only purse that pays for them.
    /// Squads spawn through the official builder behind SpawnSquadAt
    /// (GameConsoleCommandHandler:857 -> _groupBuilder...Build(draft)) and move
    /// with Group.MoveTo(Vector3) (:2887).
    ///
    /// Everything world-touching goes through CoopEnv (reflection-backed in
    /// game, faked in tests). The ledger, job queue, gifts and persistence are
    /// pure logic and fully testable offline.
    /// </summary>
    public static class NetCoop
    {
        public sealed class BuildJob
        {
            public string DraftId;
            public string Kind;          // "farmland" | "tower"
            public float X, Z;
            public float HoursTotal;     // game-hours to complete
            public float HoursDone;
            public bool Paid;
            /// <summary>True when a real native site drives this job.</summary>
            public bool Native;
            /// <summary>NetBuild site handle for native jobs.</summary>
            public int Handle;
        }

        private static readonly Dictionary<string, float> _ledger =
            new Dictionary<string, float>();
        private static readonly List<BuildJob> _jobs = new List<BuildJob>();
        private static readonly List<int> _squadHandles = new List<int>();
        private static float _lastGameNow = -1f;
        private static bool _dirty;
        private static int _nextNativeHandle = 1;

        public static bool Armed { get; private set; }

        // ------------------------------------------------------- lifecycle

        public static void Arm()
        {
            Armed = true;
            _dirty = true;
        }

        public static void Disarm()
        {
            Armed = false;
        }

        // ---------------------------------------------------------- ledger

        /// <summary>
        /// B's money lives in NetTreasury: a real native MainResourcesContainer when
        /// the game is running, a plain ledger otherwise. NetCoop never keeps a
        /// second copy, so costs, gifts and production all hit the same purse.
        /// </summary>
        public static float Balance(string resource)
        {
            return NetTreasury.Get(resource);
        }

        public static bool TrySpend(string resource, float amount)
        {
            if (!NetTreasury.TrySpend(resource, amount)) return false;
            _dirty = true;
            return true;
        }

        public static bool Gain(string resource, float amount)
        {
            if (!NetTreasury.Gain(resource, amount)) return false;
            _dirty = true;
            return true;
        }

        /// <summary>
        /// A gift between the two colonies. Host -> client pulls from the
        /// vanilla stockroom; client -> host pushes into it. The transfer is
        /// atomic: either both sides move, or neither does.
        /// </summary>
        public static bool Gift(string resource, float amount, bool hostToClient)
        {
            if (string.IsNullOrEmpty(resource) || amount <= 0f) return false;
            if (hostToClient)
            {
                if (!GameBridge.ConsumeResource(resource, amount)) return false;
                if (!Gain(resource, amount))
                {
                    GameBridge.AddResource(resource, amount);   // purse full: put it back
                    return false;
                }
                return true;
            }
            if (!TrySpend(resource, amount)) return false;
            if (!GameBridge.AddResource(resource, amount))
            {
                // world refused (container gone): undo the ledger side
                Gain(resource, amount);
                return false;
            }
            return true;
        }

        // ------------------------------------------------------ building

        public static IReadOnlyList<BuildJob> Jobs { get { return _jobs; } }

        public static string StartBuild(string draftId, string kind, float x, float z,
                                        float costWood, float costAmmo, float hours)
        {
            if (!Armed) return "colony offline";
            if (string.IsNullOrEmpty(draftId)) return "no blueprint";
            if (hours <= 0f) hours = 6f;

            // native rails: a real construction site on B's own purse. The native
            // work consumes the native cost itself, so the mod never touches the
            // money here - it only records the job for persistence and the HUD.
            if (NetBuild.Bound && NetTreasury.Native)
            {
                int handle;
                string refusal = NetBuild.StartSite(draftId, kind, x, z, out handle);
                if (refusal != null)
                {
                    ModPackLog.Warn("native site refused: " + refusal);
                    return refusal;
                }
                _jobs.Add(new BuildJob
                {
                    DraftId = draftId,
                    Kind = kind ?? "farmland",
                    X = x,
                    Z = z,
                    HoursTotal = hours,
                    HoursDone = 0f,
                    Paid = true,
                    Native = true,
                    Handle = handle
                });
                _dirty = true;
                return null;
            }

            if (costWood > 0f && !TrySpend("res_wood", costWood))
                return "not enough wood";
            if (costAmmo > 0f && !TrySpend("res_ammo", costAmmo))
            {
                if (costWood > 0f) Gain("res_wood", costWood);   // refund the first draw
                return "not enough ammo";
            }
            _jobs.Add(new BuildJob
            {
                DraftId = draftId,
                Kind = kind ?? "farmland",
                X = x,
                Z = z,
                HoursTotal = hours,
                HoursDone = 0f,
                Paid = true
            });
            _dirty = true;
            return null;   // accepted
        }

        /// <summary>
        /// Advance construction in game-hours. A completed job calls
        /// env.CreateBuilding once; a failure there refunds nothing but keeps
        /// the job queued with a log line (retry on the next tick).
        /// </summary>
        public static void TickJobs(float gameNow, CoopEnv env)
        {
            if (!Armed || _jobs.Count == 0) return;
            if (_lastGameNow < 0f) { _lastGameNow = gameNow; return; }
            float deltaSeconds = gameNow - _lastGameNow;
            _lastGameNow = gameNow;
            if (deltaSeconds <= 0f) return;                      // F-008: rewind guard
            float hoursDelta = deltaSeconds / Math.Max(1f, GameBridge.HourSeconds);
            for (int i = _jobs.Count - 1; i >= 0; i--)
            {
                BuildJob job = _jobs[i];
                if (job.Native) continue;          // finished by NetBuild.Tick
                job.HoursDone += hoursDelta;
                if (job.HoursDone < job.HoursTotal) continue;
                string error = env != null && env.CreateBuilding != null
                    ? env.CreateBuilding(job.DraftId, job.Kind, job.X, job.Z)
                    : "no world";
                if (error != null)
                {
                    ModPackLog.Warn("coop build retry: " + error);
                    continue;                                    // retried next tick
                }
                _jobs.RemoveAt(i);
                _dirty = true;
                ModPackLog.Info("coop building completed: " + job.DraftId);
            }
        }

        /// <summary>
        /// Re-attach to a site the world itself restored (the game owns the
        /// structure and its work; the job record only feeds the HUD and the
        /// completion notice). Returns the handle used for completion reporting.
        /// </summary>
        public static int RegisterNativeJob(string draftId, string kind,
                                            float x, float z, float hours)
        {
            int handle = _nextNativeHandle++;
            _jobs.Add(new BuildJob
            {
                DraftId = draftId,
                Kind = kind,
                X = x,
                Z = z,
                HoursTotal = hours <= 0f ? 6f : hours,
                Paid = true,
                Native = true,
                Handle = handle
            });
            _dirty = true;
            return handle;
        }

        public static int NativeJobCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < _jobs.Count; i++) if (_jobs[i].Native) n++;
                return n;
            }
        }

        /// <summary>
        /// Native sites that finished this frame (reported by NetBuild.Tick). Their
        /// completion already happened inside the game, so all that is left is to
        /// retire the job record.
        /// </summary>
        public static void CompleteNative(System.Collections.Generic.IList<int> handles)
        {
            if (handles == null || handles.Count == 0) return;
            for (int i = _jobs.Count - 1; i >= 0; i--)
            {
                BuildJob job = _jobs[i];
                if (!job.Native) continue;
                if (!handles.Contains(job.Handle)) continue;
                ModPackLog.Info("coop building completed: " + job.DraftId);
                _jobs.RemoveAt(i);
                _dirty = true;
            }
        }

        // ---------------------------------------------------------- squads

        public static IReadOnlyList<int> SquadHandles { get { return _squadHandles; } }

        public static void RegisterSquad(int handle)
        {
            if (!_squadHandles.Contains(handle)) _squadHandles.Add(handle);
            _dirty = true;
        }

        public static void ForgetSquad(int handle)
        {
            _squadHandles.Remove(handle);
        }

        // ------------------------------------------------------ persistence

        private const string CoopFile = "coop.json";

        /// <summary>Write beside the save: B's purse, construction sites, squads.</summary>
        public static void Save(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return;
            try
            {
                NetTreasury.Save(directory);
                var paper = new CoopSave
                {
                    Ledger = new Dictionary<string, float>(),
                    Jobs = _jobs.ConvertAll(delegate(BuildJob j)
                    {
                        return new CoopJob
                        {
                            DraftId = j.DraftId,
                            Kind = j.Kind,
                            X = j.X,
                            Z = j.Z,
                            HoursDone = j.HoursDone,
                            HoursTotal = j.HoursTotal,
                            Native = j.Native,
                            Handle = j.Handle
                        };
                    }),
                    SquadHandles = new List<int>(_squadHandles),
                    Bases = NetBases.Export()
                };
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, CoopFile),
                    Newtonsoft.Json.JsonConvert.SerializeObject(paper,
                        Newtonsoft.Json.Formatting.Indented), System.Text.Encoding.UTF8);
                _dirty = false;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("coop save failed: " + e.Message);
            }
        }

        public static void Load(string directory)
        {
            try
            {
                string path = Path.Combine(directory ?? "", CoopFile);
                if (!File.Exists(path)) return;
                CoopSave paper = Newtonsoft.Json.JsonConvert.DeserializeObject<CoopSave>(
                    File.ReadAllText(path, System.Text.Encoding.UTF8));
                if (paper == null) return;
                _ledger.Clear();
                NetTreasury.Load(directory);
                _jobs.Clear();
                if (paper.Jobs != null)
                    foreach (CoopJob j in paper.Jobs)
                        _jobs.Add(new BuildJob
                        {
                            DraftId = j.DraftId,
                            Kind = j.Kind,
                            X = j.X,
                            Z = j.Z,
                            HoursDone = j.HoursDone,
                            HoursTotal = j.HoursTotal,
                            Native = j.Native,
                            Handle = j.Handle
                        });
                _squadHandles.Clear();
                if (paper.SquadHandles != null) _squadHandles.AddRange(paper.SquadHandles);
                NetBases.Import(paper.Bases);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("coop load failed: " + e.Message);
            }
        }

        public static bool Dirty { get { return _dirty; } }

        public static void Reset()
        {
            _ledger.Clear();
            NetTreasury.Reset();
            NetBuild.Reset();
            NetAdopt.Reset();
            _jobs.Clear();
            _squadHandles.Clear();
            _lastGameNow = -1f;
            _nextNativeHandle = 1;
            Armed = false;
        }

        private sealed class CoopSave
        {
            public Dictionary<string, float> Ledger;
            public List<CoopJob> Jobs;
            public List<int> SquadHandles;
            public List<NetBases.SaveData> Bases;
        }

        private sealed class CoopJob
        {
            public string DraftId;
            public string Kind;
            public float X, Z;
            public float HoursDone, HoursTotal;
            public bool Native;
            public int Handle;
        }
    }

    /// <summary>World bridge for NetCoop; reflection-backed in game, faked in tests.</summary>
    public sealed class CoopEnv
    {
        /// <summary>Create the finished building in the world. Null = success.</summary>
        public Func<string, string, float, float, string> CreateBuilding;
        /// <summary>Spawn one of B's squads; returns the wire handle (0 on failure).</summary>
        public Func<string, float, float, int, int> SpawnSquad;
    }
}
