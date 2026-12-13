using System;

namespace IFZ.ModPack
{
    /// <summary>
    /// One-way mirror of B's purse onto the guest's own stockroom, so the game's native
    /// resource panel tells the truth.
    ///
    /// The guest runs a full copy of the world, so its stockroom holds *its own* numbers -
    /// which drift from what B actually owns the moment the two simulations part ways.
    /// The native panel reads that container, so it would happily show a number nobody
    /// spends. Since the host already sends B's real purse, the honest fix
    /// is to write those numbers into the container the panel reads.
    ///
    /// This is presentation only: nothing here is ever sent back, and the host remains
    /// the only place where money is actually spent (R3). The mirror is also lazy - it
    /// only touches a resource when the gap is at least <see cref="Threshold"/>, so a
    /// second of local eating does not turn into a write every tick.
    /// </summary>
    public static class NetMirror
    {
        /// <summary>The five things B's purse starts with and the ones gifts move.</summary>
        public static readonly string[] Purses =
        {
            "res_food_rations", "res_ammo", "res_wood", "res_fuel", "res_drugs"
        };

        /// <summary>Smallest visible gap worth a write, in units.</summary>
        public static float Threshold = 1f;

        /// <summary>Read/write seams: the game by default, fakes in the offline harness.</summary>
        public static Func<string, float> Read =
            delegate(string resource) { return GameBridge.ResourceQuantity(resource); };

        public static Func<string, float, bool> Add =
            delegate(string resource, float quantity) { return GameBridge.AddResource(resource, quantity); };

        public static Func<string, float, bool> Take =
            delegate(string resource, float quantity) { return GameBridge.ConsumeResource(resource, quantity); };

        public static int Applied { get; private set; }
        public static int Skipped { get; private set; }
        public static int Failed { get; private set; }
        public static bool Seen { get; private set; }
        public static string LastReason { get; private set; }

        public static void Reset()
        {
            Applied = Skipped = Failed = 0;
            Seen = false;
            LastReason = null;
        }

        /// <summary>
        /// How much to move to reach the target: positive = add, negative = take away,
        /// zero = leave it alone. A negative local reading means "cannot read", and a
        /// guess there would corrupt the panel, so it never returns a delta for it.
        /// </summary>
        public static float Delta(float local, float target, float threshold)
        {
            if (local < 0f) return 0f;
            if (threshold < 0f) threshold = 0f;
            float diff = target - local;
            if (diff < 0f) diff = -diff;
            return diff < threshold ? 0f : target - local;
        }

        /// <summary>Push one resource to the mirror. False = nothing written.</summary>
        public static bool Apply(string resource, float target)
        { return Apply(resource, target, Threshold); }

        private static bool Apply(string resource, float target, float threshold)
        {
            if (string.IsNullOrEmpty(resource)) return false;
            float local;
            try { local = Read(resource); }
            catch (Exception e) { Fail(e.Message); return false; }
            if (local < 0f || float.IsNaN(local) || float.IsInfinity(local))
            {
                Fail("无法读取本机库存：" + resource);
                return false;
            }

            float delta = Delta(local, target, threshold);
            if (delta == 0f)
            {
                Skipped++;
                return false;
            }
            try
            {
                bool ok = delta > 0f ? Add(resource, delta) : Take(resource, -delta);
                if (!ok)
                {
                    Fail("写入被拒：" + resource);
                    return false;
                }
                Applied++;
                return true;
            }
            catch (Exception e)
            {
                Fail(e.Message);
                return false;
            }
        }

        /// <summary>
        /// Mirror the whole purse from a heartbeat. Order matches <see cref="Purses"/>.
        /// Returns how many resources were actually written.
        /// </summary>
        public static int Mirror(float food, float ammo, float wood, float fuel, float drugs)
        {
            float[] values = { food, ammo, wood, fuel, drugs };
            Seen = true;
            LastReason = null;
            int written = 0;
            for (int i = 0; i < Purses.Length && i < values.Length; i++)
                if (Apply(Purses[i], values[i])) written++;
            return written;
        }

        public static int MirrorResources(System.Collections.Generic.Dictionary<string, float> resources)
        {
            Seen = true;
            LastReason = null;
            int written = 0;
            foreach (var resource in resources)
                if (Apply(resource.Key, resource.Value, 0.0001f)) written++;
            return written;
        }

        /// <summary>One short token for the self-check page.</summary>
        public static string Line()
        {
            if (!Seen) return "等待房主数据";
            return "已镜像 " + Applied + " 次"
                   + (Failed > 0 ? " · 累计失败 " + Failed : "");
        }

        private static void Fail(string reason)
        {
            Failed++;
            LastReason = reason;
        }
    }
}
