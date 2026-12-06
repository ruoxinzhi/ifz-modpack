using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// Trade pricing layer: vanilla compares the VALUE of what you offer against what the
    /// vendor gives (TradeHelper.GetAttractiveness -> VendorConfig.GetOfferType), but the
    /// vendor's own stock is invisible to that math - offer them 500 wood and their stored
    /// 400 wood makes your offer worth nothing to them, yet vanilla pays full price.
    ///
    /// The postfix re-weights the player's offer by VENDOR SATURATION (what the contractor
    /// already has) before the game maps the ratio to an offer tier: goods the vendor is
    /// stocked with buy less, goods the vendor completely lacks buy a premium. The tier
    /// mapping itself stays the game's own (GetOfferType) - we only move the ratio.
    /// </summary>
    [Serializable]
    public class TradeSection
    {
        /// <summary>OFF by default so a new section never changes existing test contracts.</summary>
        public bool Enabled = false;
        /// <summary>How hard vendor-stocked goods are devalued: saturation 1.0 -> value x(1-this).</summary>
        public float SaturationPenalty = 0.5f;
        /// <summary>Bonus for offering something the vendor has none of.</summary>
        public float UnstockedPremium = 0.25f;
    }

    public static class TradePatches
    {
        private const string HarmonyId = "ifz.modpack.trade";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static TradeSection _s;
        [ThreadStatic] private static object _offerStock;
        [ThreadStatic] private static object _scopedOffer;

        private sealed class OfferContext
        {
            internal object Stock, Offer;
        }

        private static MethodInfo _getOfferType;       // VendorConfig.GetOfferType(float)
        private static MemberInfo _resourcesMember;    // ResourcesContainer.Resources (property or field)
        private static PropertyInfo _baseTradeValue;   // ResourceData.BaseTradeValue
        private static MethodInfo _getResourceData;    // ResourcesDataContainer.GetResourceDataByType

        public static bool Applied { get { return _applied; } }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            TradeSection section = cfg.Trade;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("trade pricing disabled by config");
                return 0;
            }
            _s = section;

            Type helper = ReflectionUtil.FindType("Trade.TradeHelper");
            Type container = ReflectionUtil.FindType("Gameplay.GameResources.ResourcesContainer");
            if (helper == null || container == null || !PrepareMembers(container))
            {
                ModPackLog.Warn("trade pricing unavailable: trade helpers not found, vanilla stays");
                return 0;
            }
            MethodInfo getAttr = helper.GetMethod("GetAttractiveness",
                BindingFlags.Public | BindingFlags.Instance);
            Type controller = ReflectionUtil.FindType("Trade.TradingController");
            MethodInfo updateOffer = controller == null ? null : controller.GetMethod("UpdateOffer",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
                new[] { typeof(bool) }, null);
            if (getAttr == null || updateOffer == null)
            {
                ModPackLog.Warn("trade pricing unavailable: quote or contractor context not found");
                return 0;
            }

            Harmony.Patch(getAttr, null, new HarmonyMethod(typeof(TradePatches)
                .GetMethod("GetAttractivenessPostfix", BindingFlags.Public | BindingFlags.Static)));
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            Harmony.Patch(updateOffer, new HarmonyMethod(typeof(TradePatches).GetMethod("OfferContextPrefix", hidden)),
                null, null, new HarmonyMethod(typeof(TradePatches).GetMethod("OfferContextFinalizer", hidden)));
            _applied = true;
            ModPackLog.Info("trade pricing armed | saturationPenalty=" + section.SaturationPenalty
                            + " unstockedPremium=" + section.UnstockedPremium);
            return 2;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("trade pricing unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            _getOfferType = _getResourceData = null;
            _baseTradeValue = null;
            _resourcesMember = null;
            _offerStock = _scopedOffer = null;
        }

        private static void OfferContextPrefix(object __instance, out object __state)
        {
            __state = new OfferContext { Stock = _offerStock, Offer = _scopedOffer };
            _offerStock = Member(Member(__instance, "_currentContractor"), "ResourcesToTrade");
            _scopedOffer = Member(__instance, "_vendorOffer");
        }

        private static Exception OfferContextFinalizer(object __state, Exception __exception)
        {
            OfferContext previous = __state as OfferContext;
            _offerStock = previous == null ? null : previous.Stock;
            _scopedOffer = previous == null ? null : previous.Offer;
            return __exception;
        }

        private static bool PrepareMembers(Type container)
        {
            try
            {
                // Resources is a property on some builds and a field on others - probe both
                _resourcesMember = (MemberInfo)container.GetProperty("Resources",
                    BindingFlags.Public | BindingFlags.Instance)
                    ?? (MemberInfo)container.GetField("Resources",
                        BindingFlags.Public | BindingFlags.Instance);
                if (_resourcesMember == null) return false;

                // Real home: Gameplay.Trading.VendorConfig. "Trade.VendorConfig" never existed,
                // so trade pricing silently stayed vanilla on every build before this fix.
                Type vendorConfig = (ReflectionUtil.FindType("Gameplay.Trading.VendorConfig")
                                     ?? ReflectionUtil.FindType("Trade.VendorConfig"));
                if (vendorConfig == null) return false;
                _getOfferType = vendorConfig.GetMethod("GetOfferType",
                    BindingFlags.Public | BindingFlags.Instance);
                if (_getOfferType == null) return false;

                Type dataContainer = ReflectionUtil.FindType(
                    "Data.Resorces.ResourcesDataContainer");
                Type resourceData = ReflectionUtil.FindType("Data.Resorces.ResourceData");
                if (dataContainer == null || resourceData == null) return false;
                _getResourceData = dataContainer.GetMethod("GetResourceDataByType",
                    BindingFlags.Public | BindingFlags.Instance);
                _baseTradeValue = resourceData.GetProperty("BaseTradeValue",
                    BindingFlags.Public | BindingFlags.Instance);
                return _getResourceData != null && _baseTradeValue != null;
            }
            catch (Exception) { return false; }
        }

        public static void GetAttractivenessPostfix(object __instance, object player,
            object contractor, ref object __result)
        {
            TradeSection s = _s;
            if (!_applied || s == null || player == null || contractor == null || __result == null
                || _offerStock == null || !ReferenceEquals(_scopedOffer, contractor))
                return;
            try
            {
                // only nudge the three value tiers; Empty/NoSpace/Canceled stay vanilla
                string tier = __result.ToString();
                if (tier != "Unacceptable" && tier != "Acceptable" && tier != "Generous") return;

                IDictionary playerRes = ReadDict(player, _resourcesMember);
                IDictionary contractorRes = ReadDict(contractor, _resourcesMember);
                IDictionary stock = ReadDict(_offerStock, _resourcesMember);
                if (playerRes == null || contractorRes == null || stock == null) return;

                object dataContainer = Member(__instance, "_resourcesDataContainer");
                object vendorConfig = Member(__instance, "_vendorConfig");
                if (dataContainer == null || vendorConfig == null || _getResourceData == null) return;

                float playerSum = 0f, playerSumAdj = 0f, vendorSum = 0f;
                foreach (DictionaryEntry entry in playerRes)   // Dictionary<K,V> boxes here
                {
                    float amount = ToFloat(entry.Value);
                    if (amount <= 0f) continue;
                    float value = BaseValue(dataContainer, entry.Key);
                    if (value <= 0f) continue;

                    playerSum += value * amount;
                    // Dragging reserves goods in the offer by removing them from storage.
                    // Both containers still belong to the merchant until the trade commits.
                    float vendorAmount = VendorAmount(stock, entry.Key) + VendorAmount(contractorRes, entry.Key);
                    float factor;
                    if (vendorAmount > 0f)
                    {
                        // saturation: the more the vendor already has, the less your goods buy
                        float sat = vendorAmount / (vendorAmount + amount);
                        factor = 1f - s.SaturationPenalty * sat;
                    }
                    else
                    {
                        // the vendor has none of this - it is worth a premium to them
                        factor = 1f + s.UnstockedPremium;
                    }
                    playerSumAdj += value * amount * factor;
                }
                foreach (DictionaryEntry entry in contractorRes)
                {
                    float amount = ToFloat(entry.Value);
                    if (amount <= 0f) continue;
                    vendorSum += BaseValue(dataContainer, entry.Key) * amount;
                }
                if (vendorSum <= 0f || playerSum <= 0f) return;

                float adjustedRatio = (playerSumAdj / playerSum) * (playerSum / vendorSum);
                __result = _getOfferType.Invoke(vendorConfig,
                    new object[] { adjustedRatio });
                ModPackLog.VerboseInfo("trade: ratio adjusted x"
                    + (playerSumAdj / playerSum).ToString("0.00") + " -> tier " + __result);
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("trade pricing hook: " + e.Message);
            }
        }

        private static IDictionary ReadDict(object container, MemberInfo member)
        {
            if (container == null || member == null) return null;
            object resources = null;
            PropertyInfo pi = member as PropertyInfo;
            if (pi != null) resources = pi.GetValue(container, null);
            else
            {
                FieldInfo fi = member as FieldInfo;
                if (fi != null) resources = fi.GetValue(container);
            }
            return resources as IDictionary;   // Dictionary<K,V> implements IDictionary
        }

        private static float VendorAmount(IDictionary vendorRes, object key)
        {
            if (vendorRes.Contains(key))
            {
                float v = ToFloat(vendorRes[key]);
                if (v > 0f) return v;
            }
            return 0f;
        }

        private static float BaseValue(object dataContainer, object key)
        {
            object data = _getResourceData.Invoke(dataContainer, new object[] { key });
            if (data == null) return 0f;
            object v = _baseTradeValue.GetValue(data, null);
            return v is float ? (float)v : 0f;
        }

        private static float ToFloat(object boxed)
        {
            return boxed is float ? (float)boxed : 0f;
        }

        private static object Member(object obj, string name)
        {
            if (obj == null) return null;
            try
            {
                Type t = obj.GetType();
                PropertyInfo p = t.GetProperty(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null) return p.GetValue(obj, null);
                FieldInfo f = t.GetField(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f != null ? f.GetValue(obj) : null;
            }
            catch (Exception) { return null; }
        }
    }
}
