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

        /// <summary>
        /// One player's colony: its own purse, build queue and squads. The shipped game
        /// only ever had "player B", so this used to be six loose static fields. A room of
        /// N players needs one of these per seat; the default seat keeps the old behaviour
        /// byte for byte.
        /// </summary>
        private sealed class Colony
        {
            public readonly Dictionary<string, float> Ledger = new Dictionary<string, float>();
            public readonly List<BuildJob> Jobs = new List<BuildJob>();
            public readonly List<int> SquadHandles = new List<int>();
            public float LastGameNow = -1f;
            public bool Dirty;
            public int NextNativeHandle = 1;
        }

        /// <summary>Seat that keeps the pre-multiplayer semantics (the single guest).</summary>
        public const string DefaultOwner = "p1";

        private static readonly Dictionary<string, Colony> Colonies =
            new Dictionary<string, Colony>();
        private static string _current = DefaultOwner;
        private static bool _worldDirty;

        /// <summary>
        /// Squad handle -> the seat that owns it. Kept beside the colonies because the
        /// handle is a host-side number that outlives the colony record and is what every
        /// wire order carries. Without it a room of N cannot answer "whose squad is this",
        /// which is the question behind both order validation and player-vs-player
        /// targeting.
        /// </summary>
        private static readonly Dictionary<int, string> SquadOwner = new Dictionary<int, string>();
        private static readonly Dictionary<string, string> StructureOwners = new Dictionary<string, string>();
        public static int OwnershipRevision { get; private set; }

        public static bool BindStructure(object structure, string owner)
        {
            if (structure == null || string.IsNullOrEmpty(owner)) return false;
            string key;
            try { key = NetHeadquarters.Key(structure); }
            catch (Exception) { return false; }
            if (string.IsNullOrEmpty(key)) return false;
            string previous;
            if (StructureOwners.TryGetValue(key, out previous) && previous != owner) return false;
            if (!StructureOwners.TryGetValue(key, out previous) || previous != owner)
            {
                StructureOwners[key] = owner;
                OwnershipRevision++;
                MarkDirty();
            }
            return true;
        }

        public static string OwnerOfStructure(object structure)
        {
            if (structure == null) return null;
            string key;
            try { key = NetHeadquarters.Key(structure); }
            catch (Exception) { return null; }
            NetBases.Base headquarters = NetBases.Find(key);
            if (headquarters != null) return headquarters.Owner;
            string owner;
            return key != null && StructureOwners.TryGetValue(key, out owner) ? owner : null;
        }

        public static Dictionary<string, string> ExportStructureOwners()
        { return new Dictionary<string, string>(StructureOwners); }

        public static void ImportStructureOwners(Dictionary<string, string> owners)
        {
            StructureOwners.Clear();
            if (owners != null)
                foreach (var entry in owners)
                    if (!string.IsNullOrEmpty(entry.Key) && !string.IsNullOrEmpty(entry.Value))
                        StructureOwners[entry.Key] = entry.Value;
            OwnershipRevision++;
        }

        /// <summary>Owner whose colony the next call operates on. Host switches this per command.</summary>
        public static string CurrentOwner { get { return _current; } }

        /// <summary>All seats that have ever been active, for the self-check page.</summary>
        public static List<string> Owners
        {
            get
            {
                List<string> list = new List<string>();
                foreach (KeyValuePair<string, Colony> kv in Colonies) list.Add(kv.Key);
                return list;
            }
        }

        /// <summary>
        /// Run the following calls against one seat. Always pair with Exit in a finally:
        /// a leaked context would spend another player's supplies.
        /// </summary>
        public static void Enter(string owner)
        {
            _current = string.IsNullOrEmpty(owner) ? DefaultOwner : owner;
            // The purse is a separate static holder; both must move together or a command
            // would spend one seat's queue against another seat's supplies.
            NetTreasury.Enter(_current);
        }

        public static void Exit()
        {
            _current = DefaultOwner;
            NetTreasury.Exit();
        }

        private static Colony C
        {
            get
            {
                Colony c;
                if (!Colonies.TryGetValue(_current, out c))
                {
                    c = new Colony();
                    Colonies[_current] = c;
                }
                return c;
            }
        }

        public static bool Armed { get; private set; }

        // ------------------------------------------------------- lifecycle

        public static void Arm()
        {
            Armed = true;
            C.Dirty = true;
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
            C.Dirty = true;
            return true;
        }

        public static bool Gain(string resource, float amount)
        {
            if (!NetTreasury.Gain(resource, amount)) return false;
            C.Dirty = true;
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

        public static IReadOnlyList<BuildJob> Jobs { get { return C.Jobs; } }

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
                C.Jobs.Add(new BuildJob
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
                C.Dirty = true;
                return null;
            }

            if (costWood > 0f && !TrySpend("res_wood", costWood))
                return "not enough wood";
            if (costAmmo > 0f && !TrySpend("res_ammo", costAmmo))
            {
                if (costWood > 0f) Gain("res_wood", costWood);   // refund the first draw
                return "not enough ammo";
            }
            C.Jobs.Add(new BuildJob
            {
                DraftId = draftId,
                Kind = kind ?? "farmland",
                X = x,
                Z = z,
                HoursTotal = hours,
                HoursDone = 0f,
                Paid = true
            });
            C.Dirty = true;
            return null;   // accepted
        }

        /// <summary>
        /// Advance construction in game-hours. A completed job calls
        /// env.CreateBuilding once; a failure there refunds nothing but keeps
        /// the job queued with a log line (retry on the next tick).
        /// </summary>
        public static void TickJobs(float gameNow, CoopEnv env)
        {
            if (!Armed || C.Jobs.Count == 0) return;
            if (C.LastGameNow < 0f) { C.LastGameNow = gameNow; return; }
            float deltaSeconds = gameNow - C.LastGameNow;
            C.LastGameNow = gameNow;
            if (deltaSeconds <= 0f) return;                      // F-008: rewind guard
            float hoursDelta = deltaSeconds / Math.Max(1f, GameBridge.HourSeconds);
            for (int i = C.Jobs.Count - 1; i >= 0; i--)
            {
                BuildJob job = C.Jobs[i];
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
                C.Jobs.RemoveAt(i);
                C.Dirty = true;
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
            int handle = C.NextNativeHandle++;
            C.Jobs.Add(new BuildJob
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
            C.Dirty = true;
            return handle;
        }

        public static int NativeJobCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < C.Jobs.Count; i++) if (C.Jobs[i].Native) n++;
                return n;
            }
        }

        /// <summary>
        /// True when any seat still has a job in flight. The per-frame loop only pays the
        /// colony switch when this is set; an idle room costs one dictionary walk.
        /// </summary>
        public static bool HasPendingJobs
        {
            get
            {
                foreach (Colony c in Colonies.Values)
                    if (c != null && c.Jobs.Count > 0) return true;
                return false;
            }
        }

        /// <summary>
        /// Native sites that finished this frame (reported by NetBuild.Tick). Their
        /// completion already happened inside the game, so all that is left is to
        /// retire the job record.
        ///
        /// The build tick now runs once for every seat, so the handle no longer arrives
        /// inside a seat context: look through the colonies and retire it wherever it is.
        /// </summary>
        public static void CompleteNative(System.Collections.Generic.IList<int> handles)
        {
            if (handles == null || handles.Count == 0) return;
            foreach (Colony colony in Colonies.Values)
            {
                if (colony == null || colony.Jobs.Count == 0) continue;
                for (int i = colony.Jobs.Count - 1; i >= 0; i--)
                {
                    BuildJob job = colony.Jobs[i];
                    if (!job.Native) continue;
                    if (!handles.Contains(job.Handle)) continue;
                    ModPackLog.Info("coop building completed: " + job.DraftId);
                    colony.Jobs.RemoveAt(i);
                    colony.Dirty = true;
                }
            }
        }

        // ---------------------------------------------------------- squads

        public static IReadOnlyList<int> SquadHandles { get { return C.SquadHandles; } }

        public static void RegisterSquad(int handle)
        {
            if (!C.SquadHandles.Contains(handle)) C.SquadHandles.Add(handle);
            SquadOwner[handle] = _current;
            C.Dirty = true;
        }

        /// <summary>Attribute a squad to the seat that paid for it (barracks ownership).</summary>
        public static void BindSquad(int handle, string owner)
        {
            if (handle == 0) return;
            string seat = string.IsNullOrEmpty(owner) ? DefaultOwner : owner;
            SquadOwner[handle] = seat;
            string keep = _current;
            Enter(seat);
            if (!C.SquadHandles.Contains(handle)) C.SquadHandles.Add(handle);
            C.Dirty = true;
            _current = keep;
            NetTreasury.Enter(keep);
        }

        /// <summary>
        /// Record ownership without touching a colony. Used by the guest when it mirrors
        /// the host's groups: this machine never pays for those squads, so it must not
        /// create a colony record just to remember who they belong to.
        /// </summary>
        public static void NoteSquadOwner(int handle, string owner)
        {
            if (handle == 0 || string.IsNullOrEmpty(owner)) return;
            SquadOwner[handle] = owner;
        }

        /// <summary>The seat a squad belongs to, or null when this handle is unknown.</summary>
        public static string OwnerOfSquad(int handle)
        {
            string owner;
            return SquadOwner.TryGetValue(handle, out owner) ? owner : null;
        }

        /// <summary>True when the handle exists and belongs to <paramref name="seat"/>.</summary>
        public static bool OwnsSquad(string seat, int handle)
        {
            string owner = OwnerOfSquad(handle);
            return owner != null && string.Equals(owner, seat, StringComparison.Ordinal);
        }

        public static List<int> SquadsOf(string owner)
        {
            List<int> list = new List<int>();
            if (string.IsNullOrEmpty(owner)) return list;
            foreach (KeyValuePair<int, string> kv in SquadOwner)
                if (string.Equals(kv.Value, owner, StringComparison.Ordinal)) list.Add(kv.Key);
            return list;
        }

        /// <summary>Squads whose seat is gone: retained for the record, never targeted.</summary>
        public static int SquadCount { get { return SquadOwner.Count; } }

        /// <summary>
        /// Which seat a live group belongs to. Host side reads its own handle table;
        /// guest side reads the mirrored one. Unknown means "not a player squad", which is
        /// the correct answer for hordes and wildlife - they keep vanilla faction rules.
        /// </summary>
        public static string OwnerOfGroup(object group)
        {
            if (group == null) return null;
            int handle;
            if (!NetHost.TryHandleOf(group, out handle))
                handle = NetGroups.HandleOf(group);
            if (handle == 0) return null;
            return OwnerOfSquad(handle);
        }

        /// <summary>Exact amount a seat holds, read through the real purse.</summary>
        public static float Holdings(string owner, string resource)
        {
            if (string.IsNullOrEmpty(owner) || string.IsNullOrEmpty(resource)) return 0f;
            string keep = _current;
            try
            {
                NetTreasury.Enter(owner);
                return NetTreasury.Get(resource);
            }
            finally { NetTreasury.Enter(keep); }
        }

        /// <summary>
        /// Move an exact amount between two seats (or destroy it when
        /// <paramref name="to"/> is null). Trading uses this: a consignment is a precise
        /// number, not a share of whatever happens to be in the crate.
        /// </summary>
        public static bool MoveExact(string from, string to, string resource, float amount)
        {
            if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(resource) || amount <= 0f)
                return false;
            string keep = _current;
            try
            {
                NetTreasury.Enter(from);
                if (NetTreasury.Get(resource) + 0.001f < amount) return false;
                if (!NetTreasury.TrySpend(resource, amount)) return false;
                if (!string.IsNullOrEmpty(to))
                {
                    NetTreasury.Enter(to);
                    NetTreasury.Gain(resource, amount);
                }
                return true;
            }
            finally { NetTreasury.Enter(keep); }
        }

        /// <summary>Live ledger of one seat, or null. Raiding reads and writes this.</summary>
        public static Dictionary<string, float> LedgerOf(string owner)
        {
            Colony c;
            return owner != null && Colonies.TryGetValue(owner, out c) ? c.Ledger : null;
        }

        /// <summary>
        /// Move a share of every resource from one colony to another. Returns what moved,
        /// so the caller can tell both players in plain words. Per-resource rounding keeps
        /// a small stock from being wiped out by a percentage.
        /// </summary>
        public static Dictionary<string, float> Transfer(string from, string to,
                                                          float share, float maxTotal)
        {
            var moved = new Dictionary<string, float>();
            if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) || from == to) return moved;
            if (share <= 0f || maxTotal <= 0f) return moved;

            string keep = _current;
            float total = 0f;
            IReadOnlyList<string> ids = NetTreasury.Resources;
            try
            {
                for (int i = 0; i < ids.Count; i++)
                {
                    if (total >= maxTotal) break;
                    string id = ids[i];
                    // The purse is the treasury's, not the colony record's: reading the
                    // ledger here would have looted an accounting shadow while the player's
                    // real stockroom stayed untouched.
                    NetTreasury.Enter(from);
                    float have = NetTreasury.Get(id);
                    if (have <= 0f) continue;
                    float take = (float)Math.Floor(have * share);
                    if (take < 1f && have >= 4f) take = 1f;
                    if (take <= 0f) continue;
                    if (total + take > maxTotal) take = maxTotal - total;
                    if (take <= 0f) break;
                    if (!NetTreasury.TrySpend(id, take)) continue;
                    NetTreasury.Enter(to);
                    NetTreasury.Gain(id, take);
                    moved[id] = take;
                    total += take;
                }
            }
            finally
            {
                _current = keep;
                NetTreasury.Enter(keep);
            }

            if (moved.Count > 0)
            {
                Colony src, dst;
                if (Colonies.TryGetValue(from, out src)) src.Dirty = true;
                if (Colonies.TryGetValue(to, out dst)) dst.Dirty = true;
            }
            return moved;
        }

        // ------------------------------------------------------ persistence

        private const string CoopFile = "coop.json";

        /// <summary>Write beside the save: B's purse, construction sites, squads.</summary>
        /// <summary>Pack one colony into its serialisable shape (ledger included).</summary>
        private static CoopSave PackSeat(string owner, Colony c)
        {
            var paper = new CoopSave
            {
                Owner = owner,
                Ledger = new Dictionary<string, float>(c.Ledger),
                SquadHandles = new List<int>(c.SquadHandles),
                Jobs = new List<CoopJob>()
            };
            for (int i = 0; i < c.Jobs.Count; i++)
            {
                BuildJob j = c.Jobs[i];
                paper.Jobs.Add(new CoopJob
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
            }
            return paper;
        }

        /// <summary>Load one colony's shape into its seat.</summary>
        private static void UnpackSeat(string owner, CoopSave paper)
        {
            if (paper == null) return;
            string keep = _current;
            Enter(owner);
            Colony c = C;
            c.Ledger.Clear();
            if (paper.Ledger != null)
                foreach (KeyValuePair<string, float> kv in paper.Ledger) c.Ledger[kv.Key] = kv.Value;
            c.Jobs.Clear();
            if (paper.Jobs != null)
                for (int i = 0; i < paper.Jobs.Count; i++)
                {
                    CoopJob j = paper.Jobs[i];
                    c.Jobs.Add(new BuildJob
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
                }
            c.SquadHandles.Clear();
            if (paper.SquadHandles != null) c.SquadHandles.AddRange(paper.SquadHandles);
            _current = keep;
        }

        public static void Save(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return;
            try
            {
                NetTreasury.Save(directory);
                CoopSave paper;
                if (Colonies.Count <= 1)
                {
                    // Exactly the shipped shape. A 1v1 save therefore stays readable by the
                    // previous build, which is what "don't break existing saves" means here.
                    Colony only = null;
                    foreach (KeyValuePair<string, Colony> kv in Colonies) { only = kv.Value; break; }
                    paper = only == null ? new CoopSave { Ledger = new Dictionary<string, float>() }
                                         : PackSeat(DefaultOwner, only);
                    paper.Bases = NetBases.Export();
                    paper.Pacts = NetPact.ExportPairs();
                    paper.Convoys = NetTrade.Export();
                    paper.Ending = NetEnding.Export();
                    paper.Milestone = NetMilestone.Export();
                }
                else
                {
                    paper = new CoopSave
                    {
                        Seats = new Dictionary<string, CoopSave>(),
                        Bases = NetBases.Export(),
                        Pacts = NetPact.ExportPairs(),
                        Convoys = NetTrade.Export(),
                        Ending = NetEnding.Export(),
                        Milestone = NetMilestone.Export()
                    };
                    foreach (KeyValuePair<string, Colony> kv in Colonies)
                        paper.Seats[kv.Key] = PackSeat(kv.Key, kv.Value);
                }
                Directory.CreateDirectory(directory);
                paper.Structures = ExportStructureOwners();
                paper.Population = NetPopulation.Export();
                File.WriteAllText(Path.Combine(directory, CoopFile),
                    Newtonsoft.Json.JsonConvert.SerializeObject(paper,
                        Newtonsoft.Json.Formatting.Indented), System.Text.Encoding.UTF8);
                foreach (Colony colony in Colonies.Values) colony.Dirty = false;
                _worldDirty = false;
                ModPackLog.VerboseInfo("coop saved | seats=" + Colonies.Count
                                       + " bases=" + NetBases.Count);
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
                NetTreasury.Load(directory);
                Colonies.Clear();
                _current = DefaultOwner;
                if (paper.Seats != null && paper.Seats.Count > 0)
                {
                    foreach (KeyValuePair<string, CoopSave> kv in paper.Seats)
                        UnpackSeat(kv.Key, kv.Value);
                    ModPackLog.Info("coop loaded | seats=" + paper.Seats.Count);
                }
                else
                {
                    // Legacy single-colony save: it belonged to the one guest seat.
                    UnpackSeat(DefaultOwner, paper);
                }
                NetBases.Import(paper.Bases);
                ImportStructureOwners(paper.Structures);
                NetPopulation.Import(paper.Population);
                NetPact.ImportPairs(paper.Pacts);
                NetTrade.Import(paper.Convoys);
                NetEnding.Import(paper.Ending);
                NetMilestone.Import(paper.Milestone);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("coop load failed: " + e.Message);
            }
        }

        public static void MarkDirty() { _worldDirty = true; }

        public static bool Dirty
        {
            get
            {
                if (_worldDirty) return true;
                foreach (Colony colony in Colonies.Values) if (colony.Dirty) return true;
                return false;
            }
        }

        public static void Reset()
        {
            // Every seat, not just the one the context happens to point at: leaving a
            // stale colony behind would hand a reconnecting player someone else's queue.
            Colonies.Clear();
            SquadOwner.Clear();
            StructureOwners.Clear();
            OwnershipRevision++;
            _worldDirty = false;
            _current = DefaultOwner;
            NetPopulation.Reset();
            NetTreasury.Reset();
            NetBuild.Reset();
            NetAdopt.Reset();
            Armed = false;
        }

        private sealed class CoopSave
        {
            // Legacy single-colony shape. Written when exactly one seat exists, so an
            // existing save keeps loading in the shipped build.
            public Dictionary<string, float> Ledger;
            public List<CoopJob> Jobs;
            public List<int> SquadHandles;
            public List<NetBases.SaveData> Bases;
            // Multi-colony shape: seat -> its own ledger/jobs/squads. Bets on both shapes
            // existing at once (a 1v1 save read by a room build) are handled in Load.
            public Dictionary<string, CoopSave> Seats;
            public string Owner;
            public Dictionary<string, string> Structures;
            public NetPopulation.SaveData Population;
            // Peace table. Saved with the colony file because a truce is a property of the
            // room, not of the running process: a reload used to put everyone back to war.
            public List<string> Pacts;
            // Convoys in flight: cargo that is neither in a purse nor delivered yet.
            public List<NetTrade.Convoy> Convoys;
            public NetEnding.Paper Ending;
            // 已领到第几个全房里程碑。不存档就能靠读档反复领补给。
            public int Milestone;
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
