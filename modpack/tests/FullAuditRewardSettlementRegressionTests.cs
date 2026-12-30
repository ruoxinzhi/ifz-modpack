using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using IFZ.ModPack;
using Gameplay.GameResources;

internal static class FullAuditRewardSettlementRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Run(Action<string, bool, string> check)
    {
        Case(check, "Contribution snapshot: saving during a debit and saving again after load keeps the paid progress", f =>
        {
            f.First.Stock[ResourceID.res_food_rations] = 100f;
            NetObjective.Begin(10, 2, 0);
            string snapshot = null;
            f.First.OnResourcesUpdated += delegate { if (snapshot == null) snapshot = NetCoop.CaptureSaveSnapshot(); };
            if (NetObjective.Contribute("p1", 25f) != null || snapshot == null) return false;
            f.Restore(snapshot);
            f.Restore(NetCoop.CaptureSaveSnapshot());
            return f.Balance("p1", "res_food_rations") == 75f && NetObjective.Current.Pool == 25f
                && !NetObjective.Current.Done && NetObjective.Completed == 0;
        });
        Case(check, "Contribution snapshot: the final debit cannot leave a paid but incomplete task on reload", f =>
        {
            string snapshot = null;
            f.First.OnResourcesUpdated += delegate { if (snapshot == null) snapshot = NetCoop.CaptureSaveSnapshot(); };
            if (f.CompleteObjective() != null || snapshot == null) return false;
            f.Restore(snapshot); f.Retry(); f.Retry();
            return NetObjective.Current.Done && NetObjective.Completed == 1 && NetObjective.Current.Pool == 80f
                && f.Balance("p1", "res_food_rations") == 20f && f.Balance("p1", "res_wood") == 30f
                && f.Balance("p2", "res_wood") == 30f;
        });
        Case(check, "Transfer snapshot: a sender notification cannot save between debit and recipient credit", f =>
        {
            f.First.Stock[ResourceID.res_wood] = 100f;
            string snapshot = null;
            f.First.OnResourcesUpdated += delegate { if (snapshot == null) snapshot = NetCoop.CaptureSaveSnapshot(); };
            if (!NetCoop.MoveExact("p1", "p2", "res_wood", 20f) || snapshot == null) return false;
            f.Restore(snapshot);
            return f.Balance("p1", "res_wood") == 80f && f.Balance("p2", "res_wood") == 20f;
        });
        Case(check, "Transfer snapshot: a refused deposit restores both balances before the first notification", f =>
        {
            f.First.Stock[ResourceID.res_wood] = 100f; f.Second.FailDeposits = true;
            string snapshot = null;
            f.First.OnResourcesUpdated += delegate { if (snapshot == null) snapshot = NetCoop.CaptureSaveSnapshot(); };
            if (NetCoop.MoveExact("p1", "p2", "res_wood", 20f) || snapshot == null) return false;
            f.Second.FailDeposits = false;
            f.Restore(snapshot);
            return f.Balance("p1", "res_wood") == 100f && f.Balance("p2", "res_wood") == 0f;
        });
        Case(check, "Reward commit: a throwing resource notification cannot report an already-credited reward as unpaid", f =>
        {
            f.First.OnResourceAdded += delegate { throw new InvalidOperationException("native notification failed"); };
            bool granted = NetCoop.GrantReward("p1", "res_wood", 30f);
            return granted && f.First.GetResourceQuantity(ResourceID.res_wood) == 30f && f.First.FinishedDeposits == 1;
        });
        Case(check, "Reward notifications: one failing listener cannot suppress later listeners or corrupt the original subscriptions", f =>
        {
            int heard = 0, updated = 0;
            f.First.OnResourceAdded += delegate { throw new InvalidOperationException("first listener failed"); };
            f.First.OnResourceAdded += delegate { heard++; };
            f.First.OnResourcesUpdated += delegate { updated++; };
            bool one = NetCoop.GrantReward("p1", "res_wood", 30f);
            bool two = NetCoop.GrantReward("p1", "res_wood", 30f);
            return one && two && heard == 2 && updated == 2 && f.First.FinishedDeposits == 2
                && f.First.GetResourceQuantity(ResourceID.res_wood) == 60f;
        });
        Case(check, "Reward notification order: resource-added callbacks can replace the subsequent updated listener just as the native container does", f =>
        {
            int previous = 0, replacement = 0;
            Action before = () => previous++; Action after = () => replacement++;
            f.First.OnResourcesUpdated += before;
            f.First.OnResourceAdded += delegate
            {
                f.First.OnResourcesUpdated -= before;
                f.First.OnResourcesUpdated -= after;
                f.First.OnResourcesUpdated += after;
            };
            bool first = NetCoop.GrantReward("p1", "res_wood", 30f);
            bool second = NetCoop.GrantReward("p1", "res_wood", 30f);
            return first && second && previous == 0 && replacement == 2
                && f.First.GetResourceQuantity(ResourceID.res_wood) == 60f;
        });
        Case(check, "Objective debt: retry pays the failed recipient once and never pays the successful recipient twice", f =>
        {
            f.First.FailDeposits = true;
            string refusal = f.CompleteObjective();
            bool pending = refusal == null && NetObjective.Current.Done
                && f.First.GetResourceQuantity(ResourceID.res_wood) == 0f
                && f.Second.GetResourceQuantity(ResourceID.res_wood) == 30f;
            f.First.FailDeposits = false; f.Retry(); f.Retry();
            return pending && f.First.GetResourceQuantity(ResourceID.res_wood) == 30f
                && f.Second.GetResourceQuantity(ResourceID.res_wood) == 30f
                && NetObjective.Completed == 1 && NetCoop.CurrentOwner == "p3" && NetTreasury.CurrentOwner == "p3";
        });
        Case(check, "Reward snapshot: saved objective debt survives reload while successful payments remain settled", f =>
        {
            f.First.FailDeposits = true; f.CompleteObjective();
            string snapshot = NetCoop.CaptureSaveSnapshot();
            f.First.FailDeposits = false; f.Restore(snapshot); f.Retry(); f.Retry();
            return f.Balance("p1", "res_wood") == 30f && f.Balance("p2", "res_wood") == 30f
                && NetObjective.Completed == 1 && NetObjective.Current.Done;
        });
        Case(check, "Milestone debt: one resource failure survives the reached milestone and retries without duplicating other recipients", f =>
        {
            f.First.FailDeposits = true; NetMilestone.Tick(3); f.PayMilestone();
            bool pending = NetMilestone.Reached == 1 && f.Second.GetResourceQuantity(ResourceID.res_ammo) == 7f;
            string snapshot = NetCoop.CaptureSaveSnapshot();
            f.First.FailDeposits = false; f.Restore(snapshot); f.Retry(); f.Retry();
            return pending && NetMilestone.Reached == 1 && f.Balance("p1", "res_ammo") == 7f
                && f.Balance("p2", "res_ammo") == 7f;
        });
        Case(check, "Reward snapshot: a save requested by the native notification cannot capture a credited reward as debt", f =>
        {
            string snapshot = null;
            f.Second.OnResourceAdded += delegate(RewardContainer container, ResourceID resource, float amount, ResourceAddReason reason)
            {
                if (resource == ResourceID.res_wood) snapshot = NetCoop.CaptureSaveSnapshot();
            };
            f.CompleteObjective();
            if (snapshot == null) return false;
            f.Restore(snapshot); f.Retry(); f.Retry();
            return f.Balance("p1", "res_wood") == 30f && f.Balance("p2", "res_wood") == 30f;
        });
        Case(check, "Reward retry bounds: five failed attempts stop automatically and a visible retry resumes only unpaid rewards", f =>
        {
            f.First.FailDeposits = true; f.CompleteObjective();
            for (int i = 0; i < 20; i++) f.Retry();
            int failedCalls = f.First.DepositCalls;
            Action retry = null;
            foreach (var action in RecoveryTaskRegistry.Snapshot())
                if (action.Label == "重试补给发放") retry = action.Handler;
            bool bounded = failedCalls == 5 && retry != null;
            f.First.FailDeposits = false; if (retry != null) retry(); f.Retry(); f.Retry();
            return bounded && f.First.GetResourceQuantity(ResourceID.res_wood) == 30f
                && f.Second.GetResourceQuantity(ResourceID.res_wood) == 30f;
        });
        Case(check, "Reward world boundary: leaving a world discards its unsaved debt and manual retry action", f =>
        {
            f.First.FailDeposits = true; f.CompleteObjective();
            NetCoop.ResetSaveState(); f.First.FailDeposits = false; f.InstallPurses(); f.Retry();
            bool actionRemoved = true;
            foreach (var action in RecoveryTaskRegistry.Snapshot())
                if (action.Label == "重试补给发放") actionRemoved = false;
            return actionRemoved && f.First.GetResourceQuantity(ResourceID.res_wood) == 0f
                && NetObjective.Completed == 0;
        });
        Case(check, "Reward retry persistence: exhausted automatic attempts remain stopped after save and load", f =>
        {
            f.First.FailDeposits = true; f.CompleteObjective();
            for (int i = 0; i < 10; i++) f.Retry();
            string snapshot = NetCoop.CaptureSaveSnapshot(); f.Restore(snapshot); f.Retry();
            bool stopped = f.Balance("p1", "res_wood") == 0f;
            Action retry = null; foreach (var action in RecoveryTaskRegistry.Snapshot())
                if (action.Label == "重试补给发放") retry = action.Handler;
            if (retry != null) retry(); f.Retry();
            return stopped && retry != null && f.Balance("p1", "res_wood") == 30f
                && f.Balance("p2", "res_wood") == 30f;
        });
        Case(check, "Reward frozen snapshot: later live settlement cannot alter the captured debt and wallet pair", f =>
        {
            f.First.FailDeposits = true; f.CompleteObjective();
            string snapshot = NetCoop.CaptureSaveSnapshot();
            f.First.FailDeposits = false; f.Retry();
            bool livePaid = f.First.GetResourceQuantity(ResourceID.res_wood) == 30f;
            f.Restore(snapshot); f.Retry(); f.Retry();
            return livePaid && f.Balance("p1", "res_wood") == 30f && f.Balance("p2", "res_wood") == 30f;
        });
        Case(check, "Reward reconnect: a failed recipient keeps its original entitlement after leaving and returning", f =>
        {
            f.First.FailDeposits = true; f.CompleteObjective(); NetPeerRegistry.Leave("p1");
            NetPeer returned = NetPeerRegistry.Join("first");
            f.First.FailDeposits = false; f.Retry();
            return returned.Owner == "p1" && f.First.GetResourceQuantity(ResourceID.res_wood) == 30f
                && f.Second.GetResourceQuantity(ResourceID.res_wood) == 30f;
        });
        Case(check, "Reward action boundary: a retained button from the previous world cannot retry the next world's debts", f =>
        {
            f.First.FailDeposits = true; f.CompleteObjective(); for (int i = 0; i < 10; i++) f.Retry();
            Action old = null; foreach (var action in RecoveryTaskRegistry.Snapshot())
                if (action.Label == "重试补给发放") old = action.Handler;
            NetCoop.ResetSaveState(); NetCoop.Arm();
            NetPeerRegistry.Join("host"); NetPeerRegistry.Join("first"); NetPeerRegistry.Join("second"); NetPeerRegistry.Leave("p0");
            f.InstallPurses(); f.CompleteObjective(); int calls = f.First.DepositCalls;
            if (old != null) old();
            return old != null && f.First.DepositCalls == calls && f.First.GetResourceQuantity(ResourceID.res_wood) == 0f;
        });
    }

    private static void Case(Action<string, bool, string> check, string name, Func<Fixture, bool> test)
    {
        bool passed = false; string detail = "";
        try { using (var f = new Fixture()) passed = test(f); }
        catch (Exception e) { detail = e.GetBaseException().Message; }
        check(name, passed, detail);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Dictionary<FieldInfo, object> _fields = new Dictionary<FieldInfo, object>();
        private readonly Action<NetObjective.State> _complete = NetObjective.OnComplete;
        private readonly Action<string, float> _contribute = NetObjective.OnContribute;
        private readonly float _time = UnityEngine.Time.unscaledTime;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "ifz-reward-settlement-" + Guid.NewGuid().ToString("N"));
        internal readonly RewardNativeContainer First = new RewardNativeContainer();
        internal readonly RewardNativeContainer Second = new RewardNativeContainer();
        internal Fixture()
        {
            NetCoop.ResetSaveState(); NetCoop.Arm(); NetPeerRegistry.Reset();
            NetPeerRegistry.Join("host"); NetPeerRegistry.Join("first"); NetPeerRegistry.Join("second");
            NetPeerRegistry.Leave("p0"); NetObjective.OnComplete = null; NetObjective.OnContribute = null;
            Set("_resourceIdType", typeof(ResourceID)); Set("_typesResolved", false);
            Set("_getQuantity", typeof(RewardContainer).GetMethod("GetResourceQuantity"));
            Set("_tryRemove", typeof(RewardContainer).GetMethod("TryRemoveResource"));
            Set("_add", typeof(RewardContainer).GetMethod("AddResource"));
            Set("_forceAdd", typeof(RewardNativeContainer).GetMethod("ForceAddResource"));
            InstallPurses(); NetCoop.Enter("p3");
        }
        private void Set(string name, object value)
        {
            FieldInfo field = typeof(NetTreasury).GetField(name, Hidden); _fields[field] = field.GetValue(null); field.SetValue(null, value);
        }
        internal void InstallPurses()
        {
            IDictionary purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Hidden).GetValue(null);
            Type type = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            foreach (var entry in new[] { new { Owner = "p1", Container = First }, new { Owner = "p2", Container = Second } })
            {
                object seat = Activator.CreateInstance(type, true); type.GetField("Native").SetValue(seat, true);
                type.GetField("Container").SetValue(seat, entry.Container); purses[entry.Owner] = seat;
            }
        }
        internal string CompleteObjective()
        {
            First.Stock[ResourceID.res_food_rations] = 100f;
            NetObjective.Begin(10, 2, 0); return NetObjective.Contribute("p1", 80f);
        }
        internal void PayMilestone()
        { typeof(NetPatches).GetMethod("PayMilestone", Hidden).Invoke(null, new object[] { new[] { "res_ammo", "7" } }); }
        internal void Retry()
        { UnityEngine.Time.unscaledTime += 6f; NetObjective.Tick(11, 2); }
        internal float Balance(string owner, string resource)
        { string keep = NetCoop.CurrentOwner; try { NetCoop.Enter(owner); return NetCoop.Balance(resource); } finally { NetCoop.Enter(keep); } }
        internal void Restore(string snapshot)
        { NetCoop.WriteSaveSnapshot(_directory, snapshot); NetCoop.Load(_directory); NetCoop.Enter("p3"); }
        public void Dispose()
        {
            NetCoop.ResetSaveState(); NetPeerRegistry.Reset();
            NetObjective.OnComplete = _complete; NetObjective.OnContribute = _contribute;
            foreach (var pair in _fields) pair.Key.SetValue(null, pair.Value);
            UnityEngine.Time.unscaledTime = _time;
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }
    }

    internal class RewardContainer
    {
        public readonly Dictionary<ResourceID, float> Stock = new Dictionary<ResourceID, float>();
        public bool FailDeposits;
        public int DepositCalls;
        public event Action<RewardContainer, ResourceID, float, ResourceAddReason> OnResourceAdded;
        public event Action OnResourcesUpdated;
        public float GetResourceQuantity(ResourceID resource) { float value; return Stock.TryGetValue(resource, out value) ? value : 0f; }
        public bool TryRemoveResource(ResourceID resource, float amount, bool removeAllIfNeed)
        {
            float have = GetResourceQuantity(resource); if (have < amount) return false;
            Stock[resource] = have - amount;
            if (OnResourcesUpdated != null) OnResourcesUpdated();
            return true;
        }
        public bool AddResource(ResourceID resource, float amount, ResourceAddReason reason)
        { ForceAddResource(resource, amount, reason); return true; }
        public virtual void ForceAddResource(ResourceID resource, float amount, ResourceAddReason reason)
        {
            DepositCalls++; if (FailDeposits) throw new InvalidOperationException("native deposit temporarily unavailable");
            Stock[resource] = GetResourceQuantity(resource) + amount;
            if (OnResourceAdded != null) OnResourceAdded(this, resource, amount, reason);
            if (OnResourcesUpdated != null) OnResourcesUpdated();
        }
    }
    internal sealed class RewardNativeContainer : RewardContainer
    {
        public int FinishedDeposits;
        public override void ForceAddResource(ResourceID resource, float amount, ResourceAddReason reason)
        { base.ForceAddResource(resource, amount, reason); FinishedDeposits++; }
    }
}
