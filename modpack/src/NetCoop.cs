using System;
using System.Collections.Generic;
using System.IO;

namespace IFZ.ModPack
{
    /// <summary>
    /// Player B's independent colony: ledger, construction sites, squads.
    ///
    /// New construction uses registered native sites and the owner's native
    /// purse. Already paid jobs from older releases finish through that same
    /// placement path without charging their cost a second time.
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
        public static string WorldId { get; private set; } = "";

        public static string EnsureWorldId()
        {
            if (WorldId.Length == 0) { WorldId = Guid.NewGuid().ToString("N"); MarkDirty(); }
            return WorldId;
        }

        public sealed class BuildJob
        {
            public string DraftId;
            public string Kind;          // "farmland" | "tower"
            public float X, Z;
            public float Rotation;
            public float ScaleX = 1f;
            public float HoursTotal;     // game-hours to complete
            public float HoursDone;
            public bool Paid;
            /// <summary>True when a real native site drives this job.</summary>
            public bool Native;
            /// <summary>NetBuild site handle for native jobs.</summary>
            public int Handle;
            public string StructureKey;
            /// <summary>A legacy job the world can never build: kept on record, no longer retried.</summary>
            internal bool Abandoned;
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
        private sealed class ControlledStructure
        {
            public string Key;
            public string Owner;
            public float X;
            public float Z;
            public object Native;
        }
        private static readonly Dictionary<string, ControlledStructure> Controlled =
            new Dictionary<string, ControlledStructure>(System.StringComparer.Ordinal);
        public static int OwnershipRevision { get; private set; }
        public static int SquadOwnershipRevision { get; private set; }

        /// <summary>Register a player-controlled ordinary building for PvP occupation.</summary>
        public static bool RegisterControlledStructure(string key, string owner,
                                                        float x, float z, object structure)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(owner)
                || float.IsNaN(x) || float.IsNaN(z)
                || float.IsInfinity(x) || float.IsInfinity(z)) return false;
            string indexed;
            if (StructureOwners.TryGetValue(key, out indexed) && indexed != owner) return false;
            // HQs have their own capture/defeat lifecycle and must never share the
            // ordinary-building pressure index, even when the owner is the same.
            if (NetBases.Find(key) != null) return false;
            ControlledStructure current;
            if (Controlled.TryGetValue(key, out current) && current.Owner != owner) return false;
            if (current != null && current.X == x && current.Z == z)
            {
                current.Native = structure;
                return true;
            }
            Controlled[key] = new ControlledStructure
            {
                Key = key, Owner = owner, X = x, Z = z, Native = structure
            };
            StructureOwners[key] = owner;
            OwnershipRevision++;
            MarkDirty();
            return true;
        }

        /// <summary>
        /// Register a completed ordinary player building for the authoritative
        /// territory/occupation loop. Early construction and HQ objects are kept in
        /// their native lifecycle and never enter the ordinary-building index.
        /// </summary>
        public static bool TryRegisterCompletedStructure(object structure, string owner,
                                                          bool authority = true)
        {
            if (!authority || structure == null || string.IsNullOrEmpty(owner)) return false;
            if (!GameBridge.Alive(structure)) return false;
            if (!ReadBool(structure, "IsClaimedByPlayer")
                || !ReadBool(structure, "IsDone")
                || ReadBool(structure, "IsRuined")
                || ReadBool(structure, "IsDeconstructing")
                || GameBridge.IsDemolishedOrRubble(structure)
                || ReadBool(structure, "IsHq")) return false;
            string key;
            try { key = NetHeadquarters.Key(structure); }
            catch (Exception) { return false; }
            if (string.IsNullOrEmpty(key) || NetBases.Find(key) != null) return false;
            float x, z;
            if (!NetPick.PositionOf(structure, out x, out z)) return false;
            return RegisterControlledStructure(key, owner, x, z, structure);
        }

        private static bool ReadBool(object target, string name)
        {
            object value = GameBridge.Member(target, name);
            return value is bool && (bool)value;
        }

        private static bool IsInvalidControlledNative(object structure)
        {
            return structure != null && (!GameBridge.Alive(structure)
                || ReadBool(structure, "IsRuined")
                || ReadBool(structure, "IsDeconstructing")
                || GameBridge.IsDemolishedOrRubble(structure));
        }

        internal static void PruneControlled()
        {
            List<string> removed = new List<string>();
            foreach (KeyValuePair<string, ControlledStructure> pair in Controlled)
            {
                if (IsInvalidControlledNative(pair.Value.Native)) removed.Add(pair.Key);
            }
            for (int i = 0; i < removed.Count; i++)
            {
                Controlled.Remove(removed[i]);
                StructureOwners.Remove(removed[i]);
            }
            if (removed.Count > 0)
            {
                OwnershipRevision++;
                MarkDirty();
            }
        }

        public static string StructureOwner(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            PruneControlled();
            return IndexedStructureOwner(key);
        }

        internal static string IndexedStructureOwner(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            ControlledStructure c;
            if (Controlled.TryGetValue(key, out c)) return c.Owner;
            string owner;
            return StructureOwners.TryGetValue(key, out owner) ? owner : null;
        }

        public static IReadOnlyList<ControlledStructureView> ControlledStructures
        {
            get
            {
                PruneControlled();
                List<ControlledStructureView> result = new List<ControlledStructureView>();
                foreach (ControlledStructure c in Controlled.Values)
                    result.Add(new ControlledStructureView(c.Key, c.Owner, c.X, c.Z, c.Native));
                return result;
            }
        }

        public sealed class ControlledStructureView
        {
            public readonly string Key;
            public readonly string Owner;
            public readonly float X;
            public readonly float Z;
            public readonly object Native;
            public ControlledStructureView(string key, string owner, float x, float z, object native)
            { Key = key; Owner = owner; X = x; Z = z; Native = native; }
        }

        public static bool TransferControlledStructure(string key, string newOwner)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(newOwner)) return false;
            ControlledStructure c;
            if (!Controlled.TryGetValue(key, out c) || c.Owner == newOwner) return false;
            string oldOwner = c.Owner;
            if (c.Native != null)
            {
                string keep = _current;
                bool transferred = false;
                bool ownershipCommitted = false;
                try
                {
                    Enter(newOwner);
                    transferred = NetTreasury.TransferStructure(c.Native, oldOwner, newOwner, delegate {
                        c.Owner = newOwner;
                        StructureOwners[key] = newOwner;
                        OwnershipRevision++;
                        MarkDirty();
                        ownershipCommitted = true;
                    });
                }
                catch (Exception e)
                {
                    if (ownershipCommitted)
                        throw new InvalidOperationException("Structure ownership transferred; native workforce handover failed", e);
                    ModPackLog.Warn("structure transfer: " + e.Message);
                }
                finally { Enter(keep); }
                if (!transferred)
                {
                    ModPackLog.Warn("structure transfer refused; keeping owner " + oldOwner);
                    return false;
                }
            }
            if (c.Native == null)
            {
                c.Owner = newOwner;
                StructureOwners[key] = newOwner;
                OwnershipRevision++;
                MarkDirty();
            }
            return true;
        }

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

        internal static bool BindStructureKey(string key, string owner)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(owner)) return false;
            string previous;
            if (StructureOwners.TryGetValue(key, out previous))
            {
                if (previous != owner) return false;
                return true;
            }
            StructureOwners[key] = owner;
            OwnershipRevision++;
            MarkDirty();
            return true;
        }

        internal static void ForgetStructure(string key, string owner)
        {
            string indexed;
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(owner) || NetBases.Find(key) != null
                || !StructureOwners.TryGetValue(key, out indexed) || indexed != owner) return;
            StructureOwners.Remove(key);
            Controlled.Remove(key);
            OwnershipRevision++;
            MarkDirty();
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

        internal static HashSet<string> RecoveryAssetOwners()
        {
            var owners = new HashSet<string>(StringComparer.Ordinal);
            foreach (NetBases.Base home in NetBases.All) owners.Add(home.Owner);
            foreach (string owner in SquadOwner.Values) owners.Add(owner);
            foreach (string owner in StructureOwners.Values) owners.Add(owner);
            foreach (KeyValuePair<string, Colony> entry in Colonies)
            {
                Colony colony = entry.Value;
                if (colony.Jobs.Count > 0 || colony.SquadHandles.Count > 0) owners.Add(entry.Key);
                foreach (float balance in colony.Ledger.Values)
                    if (balance != 0f) { owners.Add(entry.Key); break; }
            }
            foreach (NetTrade.Convoy convoy in NetTrade.All)
                if (convoy.State == 0 && convoy.Cargo != null && convoy.Cargo.Count > 0) owners.Add(convoy.Owner);
            NetPopulation.CollectRecoveryAssetOwners(owners);
            NetTreasury.CollectRecoveryAssetOwners(owners);
            NetAdopt.CollectRecoveryAssetOwners(owners);
            NetAreaWorks.CollectRecoveryAssetOwners(owners);
            NetVehicleRepairs.CollectRecoveryAssetOwners(owners);
            foreach (RewardPayment payment in PendingRewards) owners.Add(payment.Owner);
            return owners;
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

        internal static bool GrantReward(string owner, string resource, float amount)
        { return GrantReward(owner, resource, amount, null); }

        private static bool GrantReward(string owner, string resource, float amount, Action committed)
        {
            if (string.IsNullOrEmpty(owner) || GameplayPersistence.NativeSaveInProgress) return false;
            string keep = _current;
            try
            {
                Enter(owner);
                if (!NetTreasury.ForceGain(resource, amount, delegate
                {
                    C.Dirty = true;
                    if (committed != null) committed();
                })) return false;
                C.Dirty = true;
                return true;
            }
            finally { Enter(keep); }
        }

        public sealed class RewardPayment
        {
            public string Owner, Resource;
            public float Amount;
            public int Attempts;
            public bool Paid;
            [Newtonsoft.Json.JsonIgnore] internal float RetryAt;
        }
        public sealed class RewardBatch
        {
            public string Key, Label;
            public List<RewardPayment> Payments = new List<RewardPayment>();
        }
        private static readonly Dictionary<string, RewardBatch> RewardBatches = new Dictionary<string, RewardBatch>(StringComparer.Ordinal);
        private static readonly List<RewardPayment> PendingRewards = new List<RewardPayment>();
        private static int _rewardCursor, _rewardGeneration;
        private static bool _payingRewards, _rewardActionShown;
        private const int RewardAttempts = 5;
        private const string RewardAction = "coop_reward_retry";

        internal static void QueueRewards(string key, string label, List<string> owners, string[] pairs)
        {
            if (RewardBatches.ContainsKey(key)) return;
            var batch = new RewardBatch { Key = key, Label = label };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string owner in owners)
            {
                if (string.IsNullOrWhiteSpace(owner) || !seen.Add(owner)) continue;
                for (int i = 0; i + 1 < pairs.Length; i += 2)
                {
                    float amount;
                    if (string.IsNullOrWhiteSpace(pairs[i]) || !float.TryParse(pairs[i + 1],
                        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out amount)
                        || float.IsNaN(amount) || float.IsInfinity(amount) || amount <= 0f)
                        throw new ArgumentException("Invalid room reward");
                    batch.Payments.Add(new RewardPayment { Owner = owner, Resource = NetTreasury.CanonicalId(pairs[i]), Amount = amount });
                }
            }
            RewardBatches.Add(key, batch); PendingRewards.AddRange(batch.Payments); MarkDirty();
        }

        internal static string RewardSummary(string key)
        {
            RewardBatch batch; if (!RewardBatches.TryGetValue(key, out batch)) return "";
            int paid = 0; foreach (RewardPayment payment in batch.Payments) if (payment.Paid) paid++;
            return paid == batch.Payments.Count ? "补给已全部到账"
                : "补给已到账 " + paid + "/" + batch.Payments.Count + " 笔，未到账部分已保留";
        }

        internal static void TrimCompletedRewards(string prefix)
        {
            var remove = new List<string>();
            foreach (var pair in RewardBatches)
            {
                if (!pair.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                bool complete = true; foreach (RewardPayment payment in pair.Value.Payments) if (!payment.Paid) complete = false;
                if (complete) remove.Add(pair.Key);
            }
            foreach (string key in remove) RewardBatches.Remove(key);
            if (remove.Count > 0) MarkDirty();
        }

        public static void RetryRewards()
        {
            if (GameplayPersistence.NativeSaveInProgress || _payingRewards || PendingRewards.Count == 0) return;
            _payingRewards = true; int generation = _rewardGeneration;
            try
            {
                int budget = Math.Min(16, PendingRewards.Count);
                for (int i = 0; i < budget && PendingRewards.Count > 0; i++)
                {
                    if (_rewardCursor >= PendingRewards.Count) _rewardCursor = 0;
                    RewardPayment payment = PendingRewards[_rewardCursor];
                    if (payment.Attempts >= RewardAttempts || UnityEngine.Time.unscaledTime < payment.RetryAt)
                    { _rewardCursor++; continue; }
                    payment.Attempts++; payment.RetryAt = UnityEngine.Time.unscaledTime + 5f; MarkDirty();
                    bool paid = GrantReward(payment.Owner, payment.Resource, payment.Amount, delegate
                    {
                        payment.Paid = true; PendingRewards.Remove(payment); MarkDirty();
                    });
                    if (generation != _rewardGeneration) return;
                    if (!paid)
                    {
                        _rewardCursor++;
                        ModPackLog.Warn("room reward retained | owner=" + payment.Owner + " resource=" + payment.Resource
                            + " amount=" + payment.Amount + " attempt=" + payment.Attempts);
                    }
                }
                UpdateRewardAction();
            }
            finally { _payingRewards = false; }
        }

        private static void UpdateRewardAction()
        {
            bool stopped = false;
            foreach (RewardPayment payment in PendingRewards) if (payment.Attempts >= RewardAttempts) { stopped = true; break; }
            if (!stopped)
            {
                if (_rewardActionShown) RecoveryTaskRegistry.Remove(RewardAction);
                _rewardActionShown = false; return;
            }
            if (_rewardActionShown) return;
            _rewardActionShown = true;
            int generation = _rewardGeneration;
            ModPackHud.SetStatus("补给暂未到账，记录已保留，可点击重试补给发放。", 20f);
            RecoveryTaskRegistry.Register(RewardAction, "重试补给发放",
                "重试向仍未到账的玩家发放已记录的补给。", delegate
            {
                if (generation != _rewardGeneration) return;
                foreach (RewardPayment payment in PendingRewards) { payment.Attempts = 0; payment.RetryAt = 0f; }
                _rewardActionShown = false; RecoveryTaskRegistry.Remove(RewardAction); MarkDirty(); RetryRewards();
            });
        }

        private static List<RewardBatch> ExportRewards()
        {
            var result = new List<RewardBatch>();
            foreach (RewardBatch batch in RewardBatches.Values)
            {
                var copy = new RewardBatch { Key = batch.Key, Label = batch.Label };
                foreach (RewardPayment payment in batch.Payments)
                    copy.Payments.Add(new RewardPayment { Owner = payment.Owner, Resource = payment.Resource, Amount = payment.Amount,
                        Attempts = payment.Attempts, Paid = payment.Paid });
                result.Add(copy);
            }
            return result;
        }

        private static void ImportRewards(List<RewardBatch> saved)
        {
            ResetRewards(); if (saved == null) return;
            foreach (RewardBatch batch in saved)
            {
                if (batch == null || string.IsNullOrWhiteSpace(batch.Key) || batch.Payments == null || RewardBatches.ContainsKey(batch.Key))
                    throw new InvalidDataException("Invalid room reward batch");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (RewardPayment payment in batch.Payments)
                {
                    if (payment == null || string.IsNullOrWhiteSpace(payment.Owner) || string.IsNullOrWhiteSpace(payment.Resource)
                        || payment.Amount <= 0f || float.IsNaN(payment.Amount) || float.IsInfinity(payment.Amount)
                        || payment.Attempts < 0 || payment.Attempts > RewardAttempts
                        || !seen.Add(payment.Owner + "|" + payment.Resource))
                        throw new InvalidDataException("Invalid room reward payment");
                    if (!payment.Paid) PendingRewards.Add(payment);
                }
                RewardBatches.Add(batch.Key, batch);
            }
            UpdateRewardAction();
        }

        private static void ResetRewards()
        {
            RewardBatches.Clear(); PendingRewards.Clear(); _rewardCursor = 0; _rewardGeneration++;
            _rewardActionShown = false;
            RecoveryTaskRegistry.Remove(RewardAction);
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
                                        float costWood, float costAmmo, float hours,
                                        float rotation = 0f, float scaleX = 1f)
        {
            if (!Armed) return "colony offline";
            if (string.IsNullOrEmpty(draftId)) return "no blueprint";
            if (!NetSync.ValidPlacement(rotation, scaleX)) return "invalid building placement";
            if (hours <= 0f) hours = 6f;

            // native rails: a real construction site on B's own purse. The native
            // work consumes the native cost itself, so the mod never touches the
            // money here - it only records the job for persistence and the HUD.
            if (!NetBuild.Bound) return "原生工地未就绪：" + NetBuild.Unavailable;
            if (!NetTreasury.Native) return "当前玩家的钱包未就绪：" + NetTreasury.Unavailable;
            {
                int handle;
                string refusal = NetBuild.StartSite(draftId, kind, x, z, out handle, rotation, scaleX);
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
                    Rotation = rotation,
                    ScaleX = scaleX,
                    HoursTotal = hours,
                    HoursDone = 0f,
                    Paid = true,
                    Native = true,
                    Handle = handle,
                    StructureKey = NetBuild.KeyForHandle(handle)
                });
                C.Dirty = true;
                return null;
            }

        }

        /// <summary>
        /// Advance construction in game-hours. A completed job calls
        /// env.CreateBuilding once; a failure there refunds nothing but keeps
        /// the job queued with a log line (retry on the next tick).
        /// </summary>
        public static void TickJobs(float gameNow, CoopEnv env)
        {
            if (!Armed || C.Jobs.Count == 0) return;
            for (int i = C.Jobs.Count - 1; i >= 0; i--)
            {
                BuildJob job = C.Jobs[i];
                if (!job.Native || job.Handle != 0) continue;
                int handle; bool completed;
                if (!NetBuild.TryRestoreSite(job.StructureKey, _current, job.DraftId, job.Kind,
                    job.X, job.Z, out handle, out completed)) continue;
                if (completed) C.Jobs.RemoveAt(i);
                else
                {
                    job.Handle = handle;
                    job.StructureKey = NetBuild.KeyForHandle(handle);
                }
                C.Dirty = true;
            }
            if (C.LastGameNow < 0f) { C.LastGameNow = gameNow; return; }
            float deltaSeconds = gameNow - C.LastGameNow;
            C.LastGameNow = gameNow;
            if (deltaSeconds <= 0f) return;                      // F-008: rewind guard
            float hoursDelta = deltaSeconds / Math.Max(1f, GameBridge.HourSeconds);
            for (int i = C.Jobs.Count - 1; i >= 0; i--)
            {
                BuildJob job = C.Jobs[i];
                if (job.Native || !job.Paid || job.Abandoned) continue;   // finished by NetBuild.Tick
                job.HoursDone += hoursDelta;
                if (job.HoursDone < job.HoursTotal) continue;
                string error = env != null && env.CreateBuilding != null
                    ? env.CreateBuilding(job.DraftId, job.Kind, job.X, job.Z, job.Rotation, job.ScaleX)
                    : "no world";
                if (error != null)
                {
                    // A job whose saved parameters or blueprint can never work must not
                    // retry every frame; keep the record, stop the attempts, say it once.
                    if (!NetBuild.LegacyJobViable(job.DraftId, job.Kind, job.X, job.Z,
                                                  job.Rotation, job.ScaleX))
                    {
                        job.Abandoned = true;
                        ModPackLog.Warn("coop build job can never be built, no longer retried: "
                                        + (job.DraftId ?? "<none>") + " (" + error + ")");
                        continue;
                    }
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

        public static void RetireNative(IList<int> handles)
        {
            if (handles == null || handles.Count == 0) return;
            foreach (KeyValuePair<string, Colony> entry in Colonies)
            {
                Colony colony = entry.Value;
                for (int i = colony.Jobs.Count - 1; i >= 0; i--)
                {
                    BuildJob job = colony.Jobs[i];
                    if (!job.Native || job.Handle == 0 || !handles.Contains(job.Handle)) continue;
                    ForgetStructure(job.StructureKey, entry.Key);
                    colony.Jobs.RemoveAt(i);
                    colony.Dirty = true;
                }
            }
        }

        // ---------------------------------------------------------- squads

        public static IReadOnlyList<int> SquadHandles { get { return C.SquadHandles; } }

        public static void RegisterSquad(int handle)
        {
            BindSquad(handle, _current);
        }

        /// <summary>Attribute a squad to the seat that paid for it (barracks ownership).</summary>
        public static void BindSquad(int handle, string owner)
        {
            if (handle == 0) return;
            string seat = string.IsNullOrEmpty(owner) ? DefaultOwner : owner;
            string previous;
            bool sameOwner = SquadOwner.TryGetValue(handle, out previous) && previous == seat;
            foreach (KeyValuePair<string, Colony> entry in Colonies)
                if (entry.Key != seat && entry.Value.SquadHandles.Remove(handle)) entry.Value.Dirty = true;
            Colony destination;
            if (sameOwner && Colonies.TryGetValue(seat, out destination)
                && destination.SquadHandles.Contains(handle)) return;
            SquadOwner[handle] = seat;
            if (!sameOwner) SquadOwnershipRevision++;
            string keep = _current;
            try
            {
                Enter(seat);
                if (!C.SquadHandles.Contains(handle)) C.SquadHandles.Add(handle);
                C.Dirty = true;
            }
            finally { Enter(keep); }
        }

        /// <summary>
        /// Record ownership without touching a colony. Used by the guest when it mirrors
        /// the host's groups: this machine never pays for those squads, so it must not
        /// create a colony record just to remember who they belong to.
        /// </summary>
        public static void NoteSquadOwner(int handle, string owner)
        {
            if (handle == 0 || string.IsNullOrEmpty(owner)) return;
            string previous;
            if (SquadOwner.TryGetValue(handle, out previous) && previous == owner) return;
            SquadOwner[handle] = owner;
            SquadOwnershipRevision++;
        }

        public static void ForgetSquad(int handle)
        {
            if (handle == 0) return;
            bool changed = SquadOwner.Remove(handle);
            foreach (Colony colony in Colonies.Values)
                if (colony.SquadHandles.Remove(handle))
                { colony.Dirty = true; changed = true; }
            if (changed) SquadOwnershipRevision++;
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
        { return MoveExact(from, to, resource, amount, null); }

        /// <summary>Finish settlement or compensation before native inventory listeners can save the world.</summary>
        internal static bool MoveExact(string from, string to, string resource, float amount, Action committed)
        {
            if (string.IsNullOrEmpty(from) || (!string.IsNullOrEmpty(to) && committed != null)
                || string.IsNullOrEmpty(resource) || amount <= 0f || float.IsNaN(amount) || float.IsInfinity(amount)) return false;
            string keep = NetTreasury.CurrentOwner;
            try
            {
                if (!string.IsNullOrEmpty(to))
                {
                    NetTreasury.Enter(to);
                    if (!NetTreasury.CanReceiveTransfer(resource, amount)) return false;
                }
                NetTreasury.Enter(from);
                bool settled = false;
                return NetTreasury.TrySpend(resource, amount, delegate
                {
                    if (!string.IsNullOrEmpty(to))
                    {
                        NetTreasury.Enter(to);
                        try { settled = NetTreasury.Gain(resource, amount, MarkDirty); }
                        finally { NetTreasury.Enter(from); }
                        if (!settled && !NetTreasury.ForceGain(resource, amount))
                            throw new InvalidOperationException("Resource transfer refund failed: " + resource);
                    }
                    else
                    {
                        MarkDirty();
                        if (committed != null) committed();
                        settled = true;
                    }
                }) && settled;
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
            if (share <= 0f || share > 1f || maxTotal <= 0f || float.IsNaN(share)
                || float.IsInfinity(share) || float.IsNaN(maxTotal) || float.IsInfinity(maxTotal)) return moved;

            string keep = _current;
            float total = 0f;
            try
            {
                NetTreasury.Enter(from);
                Dictionary<string, float> resources = NetTreasury.SnapshotResources();
                foreach (KeyValuePair<string, float> resource in resources)
                {
                    if (total >= maxTotal) break;
                    string id = resource.Key;
                    if (!id.StartsWith("res_", StringComparison.Ordinal)
                        && !id.StartsWith("eq_", StringComparison.Ordinal)) continue;
                    // The purse is the treasury's, not the colony record's: reading the
                    // ledger here would have looted an accounting shadow while the player's
                    // real stockroom stayed untouched.
                    float have = resource.Value;
                    if (have <= 0f) continue;
                    float take = (float)Math.Floor(have * share);
                    if (take < 1f && have >= 4f) take = 1f;
                    if (take <= 0f) continue;
                    if (total + take > maxTotal) take = maxTotal - total;
                    if (take <= 0f) break;
                    if (!MoveExact(from, to, id, take)) continue;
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

        /// <summary>Resolve the mod-owned directory for one vanilla save identity.</summary>
        public static string ResolveSaveDirectory(string savesRoot, string saveId,
                                                   bool newGameNoSave, string initialSaveId,
                                                   bool startedNewGame)
        {
            if (newGameNoSave || string.IsNullOrWhiteSpace(savesRoot)
                || string.IsNullOrWhiteSpace(saveId)) return null;
            if (startedNewGame && string.Equals(saveId, initialSaveId,
                                                  StringComparison.OrdinalIgnoreCase))
                return null;
            if (saveId == "." || saveId == ".."
                || saveId.IndexOf('/') >= 0 || saveId.IndexOf('\\') >= 0
                || saveId.IndexOf(':') >= 0) return null;
            try
            {
                string root = Path.GetFullPath(savesRoot);
                string directory = Path.GetFullPath(Path.Combine(root, saveId));
                string parent = Path.GetDirectoryName(directory);
                return string.Equals(parent, root, StringComparison.OrdinalIgnoreCase)
                    ? directory : null;
            }
            catch (Exception) { return null; }
        }

        /// <summary>Write beside the save: B's purse, construction sites, squads.</summary>
        /// <summary>Pack one colony into its serialisable shape (ledger included).</summary>
        private static CoopSave PackSeat(string owner, Colony c)
        {
            var paper = new CoopSave
            {
                Owner = owner,
                Ledger = new Dictionary<string, float>(c.Ledger),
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
                    Rotation = j.Rotation,
                    ScaleX = j.ScaleX,
                    HoursDone = j.HoursDone,
                    HoursTotal = j.HoursTotal,
                    Paid = j.Paid,
                    Native = j.Native,
                    StructureKey = j.StructureKey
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
                    if (!NetSync.ValidPlacement(j.Rotation, j.ScaleX))
                        throw new System.IO.InvalidDataException("Invalid saved building placement");
                    if (!j.Native && !j.Paid)
                        throw new System.IO.InvalidDataException("Unpaid legacy building job");
                    c.Jobs.Add(new BuildJob
                    {
                        DraftId = j.DraftId,
                        Kind = j.Kind,
                        X = j.X,
                        Z = j.Z,
                        Rotation = j.Rotation,
                        ScaleX = j.ScaleX,
                        HoursDone = j.HoursDone,
                        HoursTotal = j.HoursTotal,
                        Paid = j.Paid,
                        Native = j.Native,
                        Handle = 0,
                        StructureKey = j.StructureKey
                    });
                }
            c.SquadHandles.Clear();
            // Wire handles identify this host process only. Stable resident identities
            // rebuild squad ownership after the native game has recreated the squads.
            _current = keep;
            NetTreasury.Enter(keep);
        }

        public static void Save(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return;
            try
            {
                WriteSaveSnapshot(directory, CaptureSaveSnapshot());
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

        public static bool HasSaveState
        {
            get
            {
                if (WorldId.Length > 0 || NetPeerRegistry.Count > 1 || NetBases.Count > 0 || StructureOwners.Count > 0 || Colonies.Count > 1
                    || NetObjective.Current != null || NetObjective.Completed > 0 || RewardBatches.Count > 0 || NetWar.HasSaveState
                    || NetAreaWorks.HasSaveState || NetVehicleRepairs.HasSaveState) return true;
                foreach (KeyValuePair<string, Colony> entry in Colonies)
                    if (entry.Key != DefaultOwner || entry.Value.Jobs.Count > 0
                        || entry.Value.SquadHandles.Count > 0 || entry.Value.Ledger.Count > 0) return true;
                NetPopulation.SaveData population = NetPopulation.Export();
                return (population.People != null && population.People.Count > 0)
                    || (population.Seeds != null && population.Seeds.Count > 0);
            }
        }

        public static string CaptureSaveSnapshot()
        {
            var paper = new CoopSave
            {
                Seats = new Dictionary<string, CoopSave>(),
                WorldId = WorldId,
                Players = NetPeerRegistry.Snapshot(),
                Bases = NetBases.Export(),
                Pacts = NetPact.ExportPairs(),
                Alliances = NetPact.ExportAlliances(),
                AllianceOffers = NetPact.ExportAllianceOffers(),
                Tide = NetPact.Tide,
                Convoys = NetTrade.Export(),
                Ending = NetEnding.Export(),
                Milestone = NetMilestone.Export(),
                Structures = ExportStructureOwners(),
                Population = NetPopulation.Export(),
                Adoptions = NetAdopt.ExportClaims(),
                AreaWorks = NetAreaWorks.Export(),
                AreaWorld = NetAreaWorks.ExportWorld(),
                VehicleOwners = NetVehicleRepairs.ExportOwners(),
                Objective = NetObjective.Export(),
                Rewards = ExportRewards(),
                War = NetWar.Export(),
                Purses = new Dictionary<string, Dictionary<string, float>>(StringComparer.Ordinal),
                PurseStates = NetTreasury.CapturePurseStates()
            };
            // The legacy map and the detailed inventory must describe the same instant.
            foreach (var purse in paper.PurseStates)
                paper.Purses[purse.Key] = purse.Value.Resources;
            foreach (KeyValuePair<string, Colony> entry in Colonies)
                paper.Seats[entry.Key] = PackSeat(entry.Key, entry.Value);
            return Newtonsoft.Json.JsonConvert.SerializeObject(paper, Newtonsoft.Json.Formatting.Indented);
        }

        public static void WriteSaveSnapshot(string directory, string snapshot)
        {
            WriteSaveSnapshot(directory, snapshot, GameplayPersistence.ReadNativeSnapshotId(directory));
        }

        public static void WriteSaveSnapshot(string directory, string snapshot, string nativeSnapshotId)
        {
            if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrEmpty(snapshot))
                throw new ArgumentException("A co-op snapshot and target directory are required");
            if (nativeSnapshotId != null)
            {
                Guid parsed;
                if (!Guid.TryParseExact(nativeSnapshotId, "N", out parsed))
                    throw new InvalidDataException("Invalid native co-op checkpoint");
                var paper = Newtonsoft.Json.Linq.JObject.Parse(snapshot);
                paper["NativeSnapshotId"] = parsed.ToString("N");
                snapshot = paper.ToString(Newtonsoft.Json.Formatting.Indented);
            }
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, CoopFile);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, snapshot, new System.Text.UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        public static void DeleteSaveSnapshot(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("A target directory is required");
            File.Delete(Path.Combine(directory, CoopFile));
        }

        public static void Load(string directory)
        {
            CoopSave paper = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    string path = Path.Combine(directory, CoopFile);
                    if (File.Exists(path))
                    {
                        paper = Newtonsoft.Json.JsonConvert.DeserializeObject<CoopSave>(
                            File.ReadAllText(path, System.Text.Encoding.UTF8));
                        string nativeSnapshotId = GameplayPersistence.ReadNativeSnapshotId(directory);
                        if (paper != null && !string.Equals(paper.NativeSnapshotId, nativeSnapshotId, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Co-op progress does not match the native save checkpoint");
                    }
                }
            }
            catch (Exception e)
            {
                paper = null;
                ModPackLog.Warn("coop read failed: " + e.Message);
            }

            // An absent/unreadable sidecar means a fresh room, never the last save's
            // static state. Native game-owned stores are restored by the game itself.
            ClearSidecarState();
            if (paper == null) return;
            try
            {
                WorldId = paper.WorldId ?? "";
                if (paper.PurseStates != null) NetTreasury.RestorePurseStates(paper.PurseStates);
                else if (paper.Purses != null) NetTreasury.RestorePurses(paper.Purses);
                else NetTreasury.Load(directory);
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
                NetAreaWorks.Import(paper.AreaWorks);
                NetAreaWorks.ImportWorld(paper.AreaWorld);
                NetVehicleRepairs.ImportOwners(paper.VehicleOwners);
                var reservedOwners = new HashSet<string>(Colonies.Keys, StringComparer.Ordinal);
                foreach (NetBases.SaveData b in NetBases.Export()) reservedOwners.Add(b.Owner);
                foreach (string owner in StructureOwners.Values) reservedOwners.Add(owner);
                if (paper.AreaWorks != null)
                    foreach (NetAreaWorks.SaveData work in paper.AreaWorks) reservedOwners.Add(work.Owner);
                if (paper.VehicleOwners != null)
                    foreach (string owner in paper.VehicleOwners.Values) reservedOwners.Add(owner);
                if (paper.Population?.People != null)
                    foreach (string owner in paper.Population.People.Values) reservedOwners.Add(owner);
                ImportRewards(paper.Rewards);
                foreach (RewardPayment payment in PendingRewards) reservedOwners.Add(payment.Owner);
                NetPeerRegistry.RestoreHistory(paper.Players, reservedOwners);
                NetAdopt.ImportClaims(paper.Adoptions);
                NetObjective.Import(paper.Objective);
                NetPact.ImportPairs(paper.Pacts);
                NetPact.ImportAlliances(paper.Alliances, paper.AllianceOffers);
                NetPact.RestoreTide(paper.Tide);
                NetTrade.Import(paper.Convoys);
                NetEnding.Import(paper.Ending);
                NetWar.SaveData war = paper.War;
                if (war == null && paper.Ending != null && paper.Ending.Score > 0)
                    war = new NetWar.SaveData
                    {
                        Scores = new Dictionary<string, int>
                        { { NetBases.HostSeat ?? "p0", paper.Ending.Score } }
                    };
                NetWar.Import(war);
                NetMilestone.Import(paper.Milestone);
            }
            catch (Exception e)
            {
                ClearSidecarState();
                ModPackLog.Warn("coop load failed: " + e.Message);
            }
        }

        private static void ClearSidecarState()
        {
            WorldId = "";
            Colonies.Clear();
            SquadOwner.Clear();
            SquadOwnershipRevision++;
            StructureOwners.Clear();
            Controlled.Clear();
            OwnershipRevision++;
            _worldDirty = false;
            _current = DefaultOwner;
            ResetRewards();
            NetTreasury.ClearSidecarSeats();
            NetBases.Reset();
            NetPeerRegistry.Reset();
            NetPopulation.Reset();
            NetBuild.Reset();
            NetAdopt.Reset();
            NetAreaWorks.Reset();
            NetVehicleRepairs.Reset();
            NetConstructionOrders.Reset();
            NetPact.ImportPairs(null);
            NetPact.RestoreTide(1f);
            NetTrade.Reset();
            NetEnding.Reset();
            NetMilestone.Reset();
            NetObjective.Reset();
            NetWar.Reset();
            NetRegions.Reset();
            Action<NetMessage> broadcast = NetEvents.Broadcast;
            NetEvents.Reset();
            NetEvents.Broadcast = broadcast;
        }

        public static void ResetSaveState()
        {
            ClearSidecarState();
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
            ResetRewards();
            WorldId = "";
            // Every seat, not just the one the context happens to point at: leaving a
            // stale colony behind would hand a reconnecting player someone else's queue.
            Colonies.Clear();
            SquadOwner.Clear();
            SquadOwnershipRevision++;
            StructureOwners.Clear();
            Controlled.Clear();
            OwnershipRevision++;
            _worldDirty = false;
            _current = DefaultOwner;
            NetPopulation.Reset();
            NetTreasury.Reset();
            NetBuild.Reset();
            NetAdopt.Reset();
            NetAreaWorks.Reset();
            NetVehicleRepairs.Reset();
            NetConstructionOrders.Reset();
            Armed = false;
        }

        private sealed class CoopSave
        {
            public string NativeSnapshotId;
            public string WorldId;
            // Read-only compatibility with the shipped single-colony save shape.
            public Dictionary<string, float> Ledger;
            public List<CoopJob> Jobs;
            public List<int> SquadHandles;
            public List<NetBases.SaveData> Bases;
            // Current shape: each seat retains its original owner, ledger and jobs.
            public Dictionary<string, CoopSave> Seats;
            public List<NetPeer> Players;
            public Dictionary<string, Dictionary<string, float>> Purses;
            public Dictionary<string, NetTreasury.PurseSnapshot> PurseStates;
            public string Owner;
            public Dictionary<string, string> Structures;
            public NetPopulation.SaveData Population;
            public List<NetAdopt.SaveData> Adoptions;
            public List<NetAreaWorks.SaveData> AreaWorks;
            public List<NetAreaWorks.WorldData> AreaWorld;
            public Dictionary<string, string> VehicleOwners;
            public NetObjective.SaveData Objective;
            public List<RewardBatch> Rewards;
            public NetWar.SaveData War;
            // Peace table. Saved with the colony file because a truce is a property of the
            // room, not of the running process: a reload used to put everyone back to war.
            public List<string> Pacts;
            public List<string> Alliances;
            public List<string> AllianceOffers;
            public float Tide = 1f;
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
            public float Rotation;
            public float ScaleX = 1f;
            public float HoursDone, HoursTotal;
            // Shipped legacy jobs omitted this field but were charged before queueing.
            public bool Paid = true;
            public bool Native;
            public int Handle;
            public string StructureKey;
        }
    }

    /// <summary>World bridge for NetCoop; reflection-backed in game, faked in tests.</summary>
    public sealed class CoopEnv
    {
        /// <summary>Create the finished building in the world. Null = success.</summary>
        public Func<string, string, float, float, float, float, string> CreateBuilding;
        /// <summary>Spawn one of B's squads; returns the wire handle (0 on failure).</summary>
        public Func<string, float, float, int, int> SpawnSquad;
    }
}
