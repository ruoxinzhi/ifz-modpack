using System;
using System.Reflection;
using Controllers.Time;
using Gameplay.GameResources;
using Gameplay.Units;
using IFZ.ModPack;
using UnityEngine;

internal static class ModHotPathRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;

    public static void Run(Action<string, bool, string> check)
    {
        Damage(check);
        Vision(check);
        Chores(check);
    }

    private sealed class Victim
    {
        public object IGroup { get; set; }
        public bool ReceiveDamage(object weapon, float damage, object reason, object source, GroupDamageType type)
        { return true; }
    }

    private sealed class Weapon { public ResourceID ResourceType { get; set; } }

    private sealed class ArmedGroup
    {
        public bool CanReceiveDamage(GroupDamageType type, ResourceID weapon)
        { return type == GroupDamageType.ConventionalWeapon && weapon == ResourceID.res_ammo; }
    }

    private sealed class BlastGroup
    {
        public bool CanReceiveDamage(GroupDamageType type) { return type == GroupDamageType.Explosion; }
    }

    private static void Damage(Action<string, bool, string> check)
    {
        var victim = new Victim { IGroup = new ArmedGroup() };
        var weapon = new Weapon { ResourceType = ResourceID.res_ammo };
        object[] hit = { weapon, 5f, null, null, GroupDamageType.ConventionalWeapon };
        for (int i = 0; i < 64; i++) NativeCompatibility.DamageAllowed(victim, weapon, hit);
        long start = GC.GetAllocatedBytesForCurrentThread();
        int accepted = 0;
        for (int i = 0; i < 512; i++)
        {
            weapon.ResourceType = (i & 1) == 0 ? ResourceID.res_wood : ResourceID.res_ammo;
            if (NativeCompatibility.DamageAllowed(victim, weapon, hit)) accepted++;
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        check("Damage gates: a burst checks each live weapon without allocating reflection tables per hit",
            accepted == 256 && bytes < 512 * 256, "accepted=" + accepted + " bytes=" + bytes);
        bool fallback = NativeCompatibility.DamageAllowed(victim, weapon, null);
        bool unarmed = NativeCompatibility.DamageAllowed(victim, null, hit);
        hit[4] = GroupDamageType.Explosion;
        bool before = NativeCompatibility.DamageAllowed(victim, weapon, hit);
        victim.IGroup = new BlastGroup();
        bool after = NativeCompatibility.DamageAllowed(victim, weapon, hit);
        bool conventional = NativeCompatibility.DamageAllowed(victim, weapon, null);
        victim.IGroup = null;
        bool solo = NativeCompatibility.DamageAllowed(victim, weapon, null);
        check("Damage gates: changing group, weapon and argument shape takes effect on the same character",
            fallback && !unarmed && !before && after && !conventional && solo,
            "default=" + fallback + " unarmed=" + unarmed + " switched=" + before + "/" + after
            + " conventional=" + conventional + " solo=" + solo);
    }

    private sealed class Eye : UnityEngine.Object
    {
        public int Reads;
        public bool Enabled;
        public bool DetectionEnabled { get { Reads++; return Enabled; } }
    }

    private static void Vision(Action<string, bool, string> check)
    {
        NetVision.RemoveAll();
        var eye = new Eye { Enabled = true };
        var source = new UnityEngine.Object();
        try
        {
            Type vision = typeof(NetVision), type = vision.GetNestedType("Sensor", BindingFlags.NonPublic);
            vision.GetField("_active", Hidden).SetValue(null, (Func<bool>)(() => true));
            vision.GetField("_observer", Hidden).SetValue(null, (Func<string>)(() => "p1"));
            object sensor = Activator.CreateInstance(type);
            type.GetField("Eye").SetValue(sensor, new WeakReference(eye));
            type.GetField("Source").SetValue(sensor, new WeakReference(source));
            vision.GetMethod("IndexSensor", Hidden).Invoke(null,
                new object[] { sensor, "p1", new Vector3(-2, 0, 0), 50f });
            bool edge = NetVision.CanSee("p1", 28f, 40f);
            bool outside = NetVision.CanSee("p1", 64f, 0f);
            check("Scouting: the strict radius excludes edge and remote candidates before touching their native eyes",
                !edge && !outside && eye.Reads == 0, "edge=" + edge + " outside=" + outside + " reads=" + eye.Reads);
            bool inside = NetVision.CanSee("p1", 27.99f, 40f);
            for (int i = 0; i < 64; i++) NetVision.CanSee("p1", 0f, 0f);
            long start = GC.GetAllocatedBytesForCurrentThread();
            int visible = 0;
            for (int i = 0; i < 512; i++)
                if (NetVision.CanSee("p1", 0f, 0f)) visible++;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            check("Scouting: a near target needs at most one boxed detection reading per query",
                visible == 512 && bytes <= 512 * 32, "visible=" + visible + " bytes=" + bytes);
            eye.Enabled = false;
            bool disabled = NetVision.CanSee("p1", 27.99f, 40f);
            eye.Enabled = true;
            var index = vision.GetMethod("IndexSensor", Hidden);
            index.Invoke(null, new object[] { sensor, "p1", new Vector3(-256.01f, 0, 128.01f), 260f });
            bool moved = NetVision.CanSee("p1", 3f, 128f) && !NetVision.CanSee("p1", 28f, 40f);
            index.Invoke(null, new object[] { sensor, "p1", new Vector3(-256.01f, 0, 128.01f), 1f });
            bool shrank = !NetVision.CanSee("p1", 3f, 128f) && NetVision.CanSee("p1", -255.99f, 127.99f);
            index.Invoke(null, new object[] { sensor, "p1", new Vector3(-2f, 0, 0f), 50f });
            check("Scouting: crossing multiple cells and shrinking range updates both sides of a negative grid boundary",
                moved && shrank && !NetVision.CanSee("p1", -255.99f, 127.99f), "moved=" + moved + " shrank=" + shrank);
            UnityEngine.Object.Destroy(source);
            bool dead = NetVision.CanSee("p1", 27.99f, 40f);
            check("Scouting: live, disabled and destroyed observers differ even within one frame",
                inside && !disabled && !dead, "live=" + inside + " disabled=" + disabled + " dead=" + dead);
            GC.KeepAlive(eye); GC.KeepAlive(source);
        }
        finally { NetVision.RemoveAll(); }
    }

    private sealed class Store
    {
        public int Reads;
        public Store Container { get { return this; } }
        public float GetResourceQuantity(ResourceID id) { Reads++; return id == ResourceID.res_food_rations ? 37f : 0f; }
    }

    private static void Chores(Action<string, bool, string> check)
    {
        int day = TimeController.Day;
        float now = TimeController.GameplayTime;
        var store = new Store();
        try
        {
            GameBridge.Reset(); GameBridge.CaptureStockrooms(store);
            ContractPatches.RemoveAll();
            TimeController.Day = 15; TimeController.GameplayTime = 100f;
            ContractPatches.Apply(new ModPackConfig { Enabled = true, Contracts = new ContractSection { DaysBetween = 3 } });
            for (int i = 0; i < 100; i++) ContractPatches.Tick();
            int idleReads = store.Reads;
            // Day 16 selects StoreFood with either four or five eligible chore types.
            TimeController.Day = 16; TimeController.GameplayTime = 200f;
            ContractPatches.Tick();
            bool issued = ContractBoard.Active != null && ContractBoard.Active.Kind == ContractKind.StoreFood
                && ContractBoard.Active.Baseline == 37f;
            int issueReads = store.Reads - idleReads;
            TimeController.GameplayTime = 215f; ContractPatches.Tick();
            TimeController.GameplayTime = 210f; ContractPatches.Tick();
            check("Daily chores: idle frames skip inventory, a new day uses current stock and a same-day rewind still clears the chore",
                idleReads == 0 && issued && issueReads > 0 && store.Reads == issueReads
                    && ContractBoard.Active == null && ContractBoard.NextIssueDay == 19,
                "idle=" + idleReads + " issued=" + issued + " reads=" + store.Reads + " issueReads=" + issueReads);
        }
        finally
        {
            ContractPatches.RemoveAll(); GameBridge.Reset();
            TimeController.Day = day; TimeController.GameplayTime = now;
        }
    }
}
