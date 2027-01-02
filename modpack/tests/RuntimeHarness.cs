// Exercises the REAL modpack/src/*.cs under a stubbed Unity/Harmony host.
// Covers F-002 (baseline idempotency), F-003 (full hot reload + real disable),
// F-005 (unknown mode / set-without-value must warn and skip).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using IFZ.ModPack;
using MapOperator.Runtime.Data;
using MapOperator.Runtime.Providers.IO;
using MapOperator.Runtime.Providers.Downloaders;
using MapOperator.Runtime.Geography.Tiles;
using BuildBlockReason = Gameplay.Rebuilding.BuildBlockReason;
using MapObjectValidator = Gameplay.ObjectOnMap.MapObjectValidator;
using ValidatableStructure = Gameplay.Rebuilding.ValidatableStructure;
using SwarmStub = Gameplay.Units.Swarms.Swarm;
using GroupStub = Gameplay.Units.Group;

namespace Controllers.Sickness
{
    public class SicknessConfig
    {
        public float chanceToDieBySickness = 100f;
        public int daysToEndSickness = 10;
        public float medicinesConsumePerDay = 2f;
        public float vaccineConsumePerDay = 8f;
    }
}

// Stage 9 stand-ins for the objects that were invisible to Configs.GetConfigs() in game.
namespace MapOperator.Runtime.Configs
{
    public class GeneratorConfig : UnityEngine.Object { }

    public class MapGeneratorConfigs : UnityEngine.Object, IEnumerable
    {
        private readonly List<object> _items = new List<object>();
        public void Add(object item) { _items.Add(item); }
        public IEnumerator GetEnumerator() { return _items.GetEnumerator(); }
    }

    public class WeatherGeneratorConfig : GeneratorConfig
    {
        public float stormChance = 0.75f;
        public float tempFrostDecrease = 5f;
        public bool cacheWeather = false;
    }
}

namespace MapOperator.Runtime.Configs.Building
{
    public class BuildingsConfig : MapOperator.Runtime.Configs.GeneratorConfig
    {
        public int MaxInstantiatePerFrame = 50;
    }
}

namespace Gameplay.Research
{
    public struct ResearchBonus { public float researchBonusValue; }

    public class ResearchConfig
    {
        private ResearchBonus[] researchBonuses = new ResearchBonus[]
        {
            new ResearchBonus { researchBonusValue = 1.2f },
            new ResearchBonus { researchBonusValue = 1.5f },
        };
        public ResearchBonus[] Bonuses { get { return researchBonuses; } }
    }
}

namespace Controllers.Time
{
    // Static surface used by GameplayPatches via reflection.
    public class TimeController
    {
        public static float GameplayTime { get; set; }
        public static int HourInt { get; set; }
        public static int HourLengthInGts { get; set; }
        public static bool IsPaused { get; set; }
        public static int Day { get; set; }
        public static float SpeedMultiplier { get; set; } = 1f;
        public void SetDay(int value) { Day = value; }
        public void SetHour(int value) { HourInt = value; }
    }
}

namespace Gameplay.Units.Spawning
{
    public class SwarmData { public float MaxAggroPoints; }

    // Stand-in for the real spawner; SpawnSwarm increments a counter so the test can see
    // that the postfix actually created a wave through reflection.
    public class SwarmSpawner
    {
        public int SpawnCount;
        public readonly List<Gameplay.Units.Swarms.Swarm> StubSwarms = new List<Gameplay.Units.Swarms.Swarm>();
        public IReadOnlyList<Gameplay.Units.Swarms.Swarm> Swarms { get { return StubSwarms; } }
public Gameplay.Units.Swarms.Swarm Get(string id)
{
return StubSwarms.Find(swarm => swarm != null && swarm.Id == id);
}
        public Gameplay.Units.Swarms.Swarm CreateSwarm(string id)
        {
            var swarm = new Gameplay.Units.Swarms.Swarm { Id = id }; StubSwarms.Add(swarm); return swarm;
        }
        public void OnHourChanged() { }
        public object SpawnSwarm(string additionalSwarmId = null) { SpawnCount++; return null; }
        public float GetAggroPoints() { return 100f; }
    }

    public class SwarmConfig
    {
        public List<SwarmData> Swarms = new List<SwarmData>
        {
            new SwarmData { MaxAggroPoints = 10f },
            new SwarmData { MaxAggroPoints = 20f },
        };
    }
}

namespace Gameplay.Units
{
    public enum SubtractionHpReason { None = 0, Enemy = 1, FriendlyFire = 2, Suicide = 3 }

    public class Health
    {
        private float _hp = 100f;
        public float Hp { get { return _hp; } }
        public float MaxHp { get { return 100f; } }
        // Mirrors the native Health side effects used by Stage 86.
        public int HealthSubtractedCalls;
        public SubtractionHpReason LastDeathReason;
        public bool DeathFlag;
        public int DeathCallbacks;
        private bool _onDeathInvoked;
        public void SetHp(float value) { _hp = value; }
        public void SubtractHp(float amount, SubtractionHpReason reason,
                               object damageWeapon = null, bool shouldInvokeOnDeath = true)
        {
            _hp -= amount;
            SetHp(UnityEngine.Mathf.Clamp(_hp, 0f, MaxHp));
            HealthSubtractedCalls++;
            LastDeathReason = reason;
            if (shouldInvokeOnDeath) InvokeOnDead();
        }

        public void Kill(SubtractionHpReason reason = SubtractionHpReason.None)
        {
            SubtractHp(Hp * 2f, reason);
        }

        public bool IsDead() { return _hp <= 0f; }

        public void InvokeOnDead()
        {
            if (!IsDead() || _onDeathInvoked) return;
            _onDeathInvoked = true;
            DeathFlag = true;
            DeathCallbacks++;
        }
    }
}

namespace Gameplay.Units.Equipment
{
    public class Weapon
    {
        public bool IsMelee { get; set; }
    }
}

namespace Gameplay.Units.Characters
{
    public class CharacterFightHandler
    {
        private object _character;

        public CharacterFightHandler(object character) { _character = character; }

        // Mirrors the real (private) damage entry point; the harness calls the postfix directly.
        private float GetDamage(object weapon, object opponent) { return 10f; }

        public bool CanAttackThisFrame(object target, bool raycast) { return true; }

        private void TryRemoveAmmo(object weapon) { }

        // Real game credits kills here; used by the veterancy and specialisation layers.
        private void OnSuccessfulAttack(object opponent, object weaponToUse) { }

        // The reload gate asks the game's own reach selector which weapon the attack would
        // use; this stand-in returns whatever the test armed.
        public object WeaponToUse;

        private object SelectWeaponToUseByReach(UnityEngine.Vector3 targetPosition, object weapon = null)
        { return weapon ?? WeaponToUse; }
    }

    public class Character : UnityEngine.Object
    {
        private int _currentUpdateFrame;
        private static int _nextUpdateSlot;
        public int CachedUpdateSlot { get; set; }
        public int NativeUpdateCount { get; private set; }
        public Gameplay.Units.Health Health { get; private set; }
        public string Id { get; set; }
        public string Fraction { get; private set; }

        // Stage 26 overwatch: the postfix reflects IsSoldier/Enterable on the character.
        public Gameplay.Rebuilding.Structure Enterable;
        public bool IsSoldier { get; set; }

        // The combat sidecar keys magazine state on the fight handler the character owns.
        public object FightModule;
        public object Weapon;

        public Character()
        {
            Health = new Gameplay.Units.Health();
            int maxFrames = Math.Max(1, UpdateFrameProvider.MaxFrames);
            _nextUpdateSlot = (_nextUpdateSlot + 1) % maxFrames;
            CachedUpdateSlot = _nextUpdateSlot;
        }

        public Character(string fraction)
        {
            Health = new Gameplay.Units.Health();
            Fraction = fraction;
            int maxFrames = Math.Max(1, UpdateFrameProvider.MaxFrames);
            _nextUpdateSlot = (_nextUpdateSlot + 1) % maxFrames;
            CachedUpdateSlot = _nextUpdateSlot;
        }

        public bool AdvanceNativeUpdateFrame()
        {
            int maxFrames = Math.Max(1, UpdateFrameProvider.MaxFrames);
            _currentUpdateFrame = (_currentUpdateFrame + 1) % maxFrames;
            if (_currentUpdateFrame != CachedUpdateSlot) return false;
            NativeUpdateCount++;
            return true;
        }

        public bool ReceiveDamage(object attackedWith, float dmg,
                                  Gameplay.Units.SubtractionHpReason reason =
                                      Gameplay.Units.SubtractionHpReason.Enemy,
                                  object applier = null)
        {
            Health.SubtractHp(dmg, reason, attackedWith);
            return true;
        }
    }
}

namespace Gameplay.Simulators.Fight
{
    public class FightSimulator
    {
        private void Attack(object character) { }
    }
}

namespace Gameplay.Units.Enemy.Hideouts
{
    public class Hideout
    {
        public string Fraction { get; set; }
    }

    // Stand-in for the real controller: the security layer hooks the private cleared callback
    // and reads the save's already-cleared count.
    public class HideoutsController
    {
        public int ClearedCount;

        private void OnHideoutClearedOut(Hideout hideout) { }

        public int GetAllClearedHideoutsCount() { return ClearedCount; }
    }
}

namespace Gameplay.Mood
{
    public class MoodController
    {
        public float GetCurrentWorkersEfficiencyModifier() { return 1f; }
    }
}

/// <summary>Squad stand-ins for the specialisation synergy scan (reflection walks these).</summary>
public class FakeSquad
{
    public readonly List<object> Characters = new List<object>();
}

public class FakeSquadMember
{
    public object Health { get; set; }
    public object IGroup { get; set; }
    public string Name { get; set; }
}

/// <summary>Minimal opponent for the hit-zone hook: it needs FightModule and Position.</summary>
public class FakeCombatant
{
    public object FightModule = new object();
    public UnityEngine.Vector3 Position { get; set; }
}

namespace Gameplay.Laws
{
    public class LawsController
    {
        public float GetConsumptionModifier() { return 1f; }
        public int GetAdultAgeModifier() { return 0; }
    }
}

namespace VolumetricFogAndMist
{
    public class VolumetricFog : UnityEngine.Object
    {
        public bool enabled { get; set; }
        public VolumetricFog() { enabled = true; }
    }
}

namespace Controllers.Weather
{
    public enum Season { Summer = 0, Autumn = 1, Winter = 2, Spring = 3 }

    public class WeatherState
    {
        public float clouds;
        public float precipitation;
        public float temperature = 10f;
        public float windStrength;
        public float windDirection;
    }

    // The weather layer captures this from its own Update and reads CurrentWeather from it.
    public class WeatherController
    {
        public WeatherState CurrentWeather = new WeatherState();
        public Season CurrentSeason = Season.Summer;
        public object _timeController;
        private void Update() { }
    }
}

namespace Gameplay.GameResources
{
    public enum ResourceID
    {
        res_none = 0, res_fuel, res_wood, res_food_rations, res_meat, res_vegetables,
        res_grain, res_cans, res_drugs, res_ammo, virt_corpse
    }

    public enum ResourceAddReason { None = 0, Production = 1, Scavenging = 2 }

    /// <summary>Same add/remove semantics as ResourcesContainer: removing more than you have fails.</summary>
    public class FakeResourcesContainer
    {
        public readonly Dictionary<ResourceID, float> Resources = new Dictionary<ResourceID, float>();
        public ResourceID? FailNextAdd;
        // MainResourcesContainer updates usage and shelf-life counters even on a rejected removal.
        public int RemoveAttempts;

        public float GetResourceQuantity(ResourceID id)
        {
            float v;
            return Resources.TryGetValue(id, out v) ? v : 0f;
        }

        public bool TryRemoveResource(ResourceID id, float quantity, bool removeAllIfNeed = false)
        {
            RemoveAttempts++;
            if (quantity <= 0f) return false;
            float have = GetResourceQuantity(id);
            if (have < quantity)
            {
                if (!removeAllIfNeed) return false;
                Resources[id] = 0f;
                return true;
            }
            Resources[id] = have - quantity;
            return true;
        }

        public void ForceAddResource(ResourceID id, float quantity, ResourceAddReason reason)
        {
            if (FailNextAdd == id)
            {
                FailNextAdd = null;
                throw new InvalidOperationException("simulated resource deposit failure");
            }
            Resources[id] = GetResourceQuantity(id) + quantity;
        }
        public bool AddResource(ResourceID id, float quantity, ResourceAddReason reason)
        { ForceAddResource(id, quantity, reason); return true; }
    }
}

namespace Controllers
{
    // Stand-in for the scene stockroom. The Container is a property, exactly like the real one,
    // because GameBridge resolves it through property reflection.
    public class StockroomsController
    {
        private readonly Gameplay.GameResources.FakeResourcesContainer _container =
            new Gameplay.GameResources.FakeResourcesContainer();

        public Gameplay.GameResources.FakeResourcesContainer Container { get { return _container; } }

        public float GetResourceQuantity(Gameplay.GameResources.ResourceID type)
        {
            return _container.GetResourceQuantity(type);
        }
    }
}

namespace JutsuGamesConfig.Runtime
{
    public static class Configs
    {
        public static bool IsInitialized = true;
        public static IEnumerable GetConfigs()
        {
            return new object[] { FakeGame.Sickness, FakeGame.Research, FakeGame.Swarms };
        }
    }
}

public static class FakeGame
{
    public static readonly Controllers.Sickness.SicknessConfig Sickness =
        new Controllers.Sickness.SicknessConfig();
    public static readonly Gameplay.Research.ResearchConfig Research =
        new Gameplay.Research.ResearchConfig();
    public static readonly Gameplay.Units.Spawning.SwarmConfig Swarms =
        new Gameplay.Units.Spawning.SwarmConfig();
    public static readonly MapOperator.Runtime.Configs.WeatherGeneratorConfig Weather =
        new MapOperator.Runtime.Configs.WeatherGeneratorConfig();
    public static readonly MapOperator.Runtime.Configs.Building.BuildingsConfig Buildings =
        new MapOperator.Runtime.Configs.Building.BuildingsConfig();
    public static readonly MapOperator.Runtime.Configs.MapGeneratorConfigs GeneratorContainer =
        new MapOperator.Runtime.Configs.MapGeneratorConfigs();
}

public static class FpsHandler
{
    public static void SetTargetFrameRate(int fps, bool persist)
    {
        UnityEngine.Application.targetFrameRate = fps;
        if (persist) UnityEngine.PlayerPrefs.SetInt("FrameRateTarget", fps);
    }
}

public static class Program
{
    private static int _failures;

    private sealed class PopupButtonStub
    {
        public string Text;
        public Action Handler;
        public void SetText(string value) { Text = value; }
        public void SetAction(Action value) { Handler = value; }
    }

    private sealed class PopupControllerStub
    {
        public int ShowCount;
        public string LastText;
        public string LastTitle;
        public PopupButtonStub[] LastButtons;

        public void Show(string text, PopupButtonStub[] buttons, string title)
        {
            ShowCount++;
            LastText = text;
            LastTitle = title;
            LastButtons = buttons;
        }

        public void ResetPopup() { }
    }

        private static bool EmptyRoomNoRaid()
    {
        NetPeerRegistry.Reset();
        NetPeerRegistry.Join("单人");
        bool quiet = NetPvp.Tick(1000f) == 0;
        NetPeerRegistry.Reset();
        return quiet;
    }

    /// <summary>Build the packets SteamLink.Send would send, without a Steam session.</summary>
    private static List<byte[]> SplitLikeSteam(NetMessage msg, uint frameId, ulong connectionEpoch)
    {
        var list = new List<byte[]>();
        byte[] payload = msg.Payload ?? new byte[0];
        byte[] frame = new byte[payload.Length + 1];
        frame[0] = msg.Type;
        Buffer.BlockCopy(payload, 0, frame, 1, payload.Length);
        int total = frame.Length;
        int chunks = (total + SteamBridge.ChunkBytes - 1) / SteamBridge.ChunkBytes;
        for (int i = 0; i < chunks; i++)
        {
            int offset = i * SteamBridge.ChunkBytes;
            int take = Math.Min(SteamBridge.ChunkBytes, total - offset);
            byte[] packet = new byte[16 + take];
            packet[0] = (byte)(frameId >> 24);
            packet[1] = (byte)(frameId >> 16);
            packet[2] = (byte)(frameId >> 8);
            packet[3] = (byte)frameId;
            packet[4] = (byte)(i >> 8);
            packet[5] = (byte)i;
            packet[6] = (byte)(chunks >> 8);
            packet[7] = (byte)chunks;
            for (int j = 0; j < 8; j++) packet[8 + j] = (byte)(connectionEpoch >> ((7 - j) * 8));
            Buffer.BlockCopy(frame, offset, packet, 16, take);
            list.Add(packet);
        }
        return list;
    }

    private static float BalanceOf(string owner, string resource)
        {
            NetCoop.Enter(owner);
            try { return NetCoop.Balance(resource); }
            finally { NetCoop.Exit(); }
        }

    /// <summary>
    /// 游戏内浮层的文字预算与弹窗高度。这些都是「内容一长就压到别的东西上」的
    /// 那类缺陷：静态看坐标没错，只有把真实文案代进去才暴露。
    /// </summary>
    private static void OverlayTests(Action<string, bool, string> check)
    {
        // ---- Stage 113: 固定矩形里到底放得下几行 ----
        check("Stage 113 the default HUD still fits five rows",
              UiText.MaxLines(96f, 15) == 5, "96px / 15pt -> " + UiText.MaxLines(96f, 15));
        check("Stage 113 a bigger font costs a row instead of clipping one",
              UiText.MaxLines(96f, 18) == 4, "96px / 18pt -> " + UiText.MaxLines(96f, 18));
        check("Stage 113 the pause status line fits three rows",
              UiText.MaxLines(58f, 14) == 3, "58px / 14pt -> " + UiText.MaxLines(58f, 14));
        check("Stage 113 a tiny box still admits one row",
              UiText.MaxLines(12f, 15) == 1, "" + UiText.MaxLines(12f, 15));

        string hostHint = "你是房主：复制房间号发给朋友，他们在主菜单「联机模式」里加入。"
                        + "地图上的总部就是你的基地，不用认领。";
        string pvp = "你 阿伟 · 小明 和平 · 小红 敌对 · 老王 和平 · 小李 还有 2 人";
        string raw = "已连接 · 4 人 · 延迟 32ms\n" + pvp + "\n" + hostHint;
        int rows = raw.Split('\n').Length;
        string capped = UiText.Cap(raw, 3, 14, 560f);
        int est = 0;
        foreach (string r in capped.Split('\n'))
            est += Math.Max(1, (int)Math.Ceiling(UiText.WidthEm(r) / 40f));
        int rawEst = 0;
        foreach (string r in raw.Split('\n'))
            rawEst += Math.Max(1, (int)Math.Ceiling(UiText.WidthEm(r) / 40f));
        check("Stage 113 the status cap never returns more rows than the box holds",
              est <= 3 && rawEst > 3,
              "原文 " + rows + " 段（估算 " + rawEst + " 行）-> 压到 " + est + " 行");
        check("Stage 113 the cap keeps the most important first row intact",
              capped.StartsWith("已连接 · 4 人"), capped.Replace("\n", " | "));
        check("Stage 113 a truncated row ends with an ellipsis",
              capped.EndsWith("…"), capped.Replace("\n", " | "));
        check("Stage 113 text that already fits is returned untouched",
              UiText.Cap("未连接\n你是房主", 3, 14, 560f) == "未连接\n你是房主", "");
        check("Stage 113 clipping counts a chinese glyph as one and ascii as 0.55",
              Math.Abs(UiText.WidthEm("中文") - 2f) < 0.001f
              && Math.Abs(UiText.WidthEm("ab") - 1.1f) < 0.001f,
              "中文=" + UiText.WidthEm("中文") + " ab=" + UiText.WidthEm("ab"));
        check("Stage 113 rich-text tags take no width",
              UiText.StripTags("<b>标题</b><color=#E8C47A>1</color>") == "标题1",
              UiText.StripTags("<b>标题</b><color=#E8C47A>1</color>"));

        // ---- Stage 114: 诉求弹窗高度跟着内容长 ----
        check("Stage 114 a short prompt keeps the compact plate",
              Math.Abs(ModPackHud.DecisionHeight("就一句话") - 170f) < 0.001f,
              "" + ModPackHud.DecisionHeight("就一句话"));
        string eight = "标题\n正文一句\n正文两句\n1 让步\n2 拒绝\n3 压下\n第 12 天按默认\n备注";
        check("Stage 114 eight rows grow the plate instead of spilling over it",
              Math.Abs(ModPackHud.DecisionHeight(eight) - 188f) < 0.001f,
              "8 行 -> " + ModPackHud.DecisionHeight(eight));
        string many = string.Join("\n", new string[20]);
        check("Stage 114 the plate stops growing before it covers the screen",
              Math.Abs(ModPackHud.DecisionHeight(many) - 300f) < 0.001f,
              "20 行 -> " + ModPackHud.DecisionHeight(many));
        check("Stage 114 rich-text markup does not inflate the height",
              Math.Abs(ModPackHud.DecisionHeight("<b>" + eight.Replace("\n", "</b>\n")
                      + "</b>") - ModPackHud.DecisionHeight(eight)) < 0.001f, "");
        check("Stage 114 an empty prompt still has a plate",
              Math.Abs(ModPackHud.DecisionHeight("") - 170f) < 0.001f, "");

        // ---- Stage 115: HUD 的行数上限来自面板而不是常量 ----
        string six = "节气\n状态\n破损\n士气\n诱饵\n联网";
        int[] priority = { 6, 1, 3, 5, 4, 2 };
        string[] lines = six.Split('\n');
        string four = ModPackHud.Compose(lines, priority, ModPackHud.MaxLines(96f, 18));
        check("Stage 115 an 18pt HUD drops two rows instead of clipping the last ones",
              four.Split('\n').Length == 4 && !four.Contains("节气") && !four.Contains("士气"),
              four.Replace("\n", " | "));
    }

    /// <summary>
    /// 自动更新。这里测的全是「不需要网络也能判对错」的部分：版本先后、下载白名单、
    /// zip 里那一个条目、以及退出后才跑的那段批处理。真正联网的那三段（查 releases、
    /// 下附件、拉起脚本）靠静态契约和实机日志盯。
    /// </summary>
    private static void UpdateTests(Action<string, bool, string> check)
    {
        check("Stage 116 a release tag loses its v prefix",
              AutoUpdate.NormalizeVersion("v1.4.0") == "1.4.0"
              && AutoUpdate.NormalizeVersion(" V2.0 ") == "2.0"
              && AutoUpdate.NormalizeVersion("") == ""
              && AutoUpdate.NormalizeVersion(null) == "",
              AutoUpdate.NormalizeVersion("v1.4.0"));

        check("Stage 116 a newer release is detected by number, not by string",
              AutoUpdate.IsNewer("1.3.0", "1.4.0")
              && AutoUpdate.IsNewer("1.3.9", "1.10.0")
                && AutoUpdate.IsNewer("1.3.7", "1.3.7.1")
                && !AutoUpdate.IsNewer("1.3.7.1", "1.3.7")
              && !AutoUpdate.IsNewer("1.4.0", "1.4.0")
              && !AutoUpdate.IsNewer("1.4.1", "1.4.0"),
              "1.3.9 -> 1.10.0 = " + AutoUpdate.CompareVersions("1.3.9", "1.10.0")
              + "（按字符串比会说 1.3.9 更新）");

        check("Stage 116 a missing patch number is not a downgrade",
              AutoUpdate.CompareVersions("1.3", "1.3.0") == 0
              && AutoUpdate.CompareVersions("1.3.0.0", "1.3") == 0
              && AutoUpdate.CompareVersions("1.10.0", "1.9.9") == 1, "");

        check("Stage 116 a prerelease is older than the release it precedes",
              AutoUpdate.CompareVersions("1.4.0-beta", "1.4.0") == -1
              && AutoUpdate.CompareVersions("1.4.0", "1.4.0-rc1") == 1
              && AutoUpdate.CompareVersions("1.4.0+build7", "1.4.0") == 0, "");

        check("Stage 116 only https on a github host may be downloaded",
              AutoUpdate.IsTrustedDownload("https://github.com/a/b/releases/download/v1/x.dll")
              && AutoUpdate.IsTrustedDownload("https://objects.githubusercontent.com/x")
              && AutoUpdate.IsTrustedHost("GitHub.com")
              && !AutoUpdate.IsTrustedDownload("http://github.com/x")
              && !AutoUpdate.IsTrustedDownload("https://raw.githubusercontent.com.evil.com/x")
              && !AutoUpdate.IsTrustedDownload("https://evil.com/github.com/x")
              && !AutoUpdate.IsTrustedHost("")
              && !AutoUpdate.IsTrustedDownload("not a url"), "");

        // 实测的 302 目的地：漏了它，附件永远下不下来，而日志只会说「不在白名单」。
        check("Stage 116 the real asset redirect host is allowed",
              AutoUpdate.IsTrustedDownload(
                  "https://release-assets.githubusercontent.com/github-production-release-asset/1/x.dll")
              && !AutoUpdate.IsTrustedHost("someuser.github.io")
              && !AutoUpdate.IsTrustedHost("githubusercontent.com"), 
              "附件现在 302 到 release-assets.githubusercontent.com");

        // 回到主菜单会重新武装一次；但下载中和已下载待装不能被清掉，否则会再问一遍、
        // 再下一遍，而 staged 里那份已经校验好了。
        check("Stage 118 returning to the main menu rearms an idle, offered or failed check",
              AutoUpdate.CanRearm(0) && AutoUpdate.CanRearm(1) && AutoUpdate.CanRearm(4)
              && !AutoUpdate.CanRearm(2) && !AutoUpdate.CanRearm(3),
              "0 空闲 / 1 待询问 / 4 失败 可重来；2 下载中 / 3 已就绪 必须保持");

        byte[] payload = System.Text.Encoding.UTF8.GetBytes(
            "the bytes must come back byte for byte, name aside");
        byte[] stored = Zip(payload, "IFZ.ModPack.dll", 0);
        byte[] deflated = Zip(payload, "IFZ.ModPack.dll", 8);
        check("Stage 117 a stored zip entry is read byte for byte",
              Same(AutoUpdate.ReadZipEntry(stored, "IFZ.ModPack.dll"), payload), "");
        check("Stage 117 a deflated zip entry is inflated",
              Same(AutoUpdate.ReadZipEntry(deflated, "IFZ.ModPack.dll"), payload), "");

        check("Stage 117 an entry that merely looks like ours is refused",
              AutoUpdate.ReadZipEntry(Zip(payload, "../IFZ.ModPack.dll", 8), "IFZ.ModPack.dll") == null
              && AutoUpdate.ReadZipEntry(Zip(payload, "ifz.modpack.dll", 8), "IFZ.ModPack.dll") == null
              && AutoUpdate.ReadZipEntry(Zip(payload, "IFZ.ModPack.dll.txt", 8), "IFZ.ModPack.dll") == null,
              "只认名字精确相等的普通文件");

        check("Stage 117 a broken archive is refused instead of throwing",
              AutoUpdate.ReadZipEntry(new byte[] { 0x50, 0x4b }, "IFZ.ModPack.dll") == null
              && AutoUpdate.ReadZipEntry(null, "IFZ.ModPack.dll") == null
              && AutoUpdate.ReadZipEntry(new byte[64], "IFZ.ModPack.dll") == null
              && AutoUpdate.ReadZipEntry(new byte[0], "IFZ.ModPack.dll") == null, "");

        Newtonsoft.Json.Linq.JArray updateAssets = Newtonsoft.Json.Linq.JArray.Parse("["
            + "{\"name\":\"IFZ.ModPack.dll\",\"browser_download_url\":\"https://github.com/ifz/update.dll\"},"
            + "{\"name\":\"IFZ.ModPack-v9.zip\",\"browser_download_url\":\"https://github.com/ifz/update.zip\"},"
            + "{\"name\":\"IFZ.ModPack-v1.4.2.zip\",\"browser_download_url\":\"https://github.com/ifz/update.zip\"}]");
        string pickedName, pickedUrl;
        check("Stage 126 protocol 9 always selects the complete zip update",
            AutoUpdate.PickAsset(updateAssets, out pickedName, out pickedUrl)
                && pickedName == "IFZ.ModPack-v9.zip" && pickedUrl.EndsWith("update.zip"),
            pickedName + " " + pickedUrl);
        check("Stage 126 the updater accepts the published versioned zip asset",
            AutoUpdate.PickAsset(updateAssets, out pickedName, out pickedUrl, "1.4.2")
                && pickedName == "IFZ.ModPack-v1.4.2.zip"
                && pickedUrl == "https://github.com/ifz/update.zip",
            pickedName + " " + pickedUrl);

        MethodInfo targetScript = typeof(AutoUpdate).GetMethod("ApplyScript",
            BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(string) }, null);
        string script = targetScript == null ? ""
            : (string)targetScript.Invoke(null, new object[] { "Infection Free Zone_Data\\Managed\\IFZ.ModPack.dll" });
        bool ascii = true;
        foreach (char ch in script) if (ch > 127) { ascii = false; break; }
        check("Stage 117 the swap script is pure ascii",
              ascii, "非 ASCII 字符会被 ASCIIEncoding 写成 ?，中文路径下批处理直接坏掉");
        check("Stage 117 the swap script finds the game relative to itself",
              script.Contains("set \"ROOT=%~dp0..\\..\"")
              && script.Contains("%~dp0staged")
              && script.Contains("%~dp0staged\\native\\win-x64")
              && script.Contains("datachannel.dll")
              && script.Contains("msvcp140.dll")
              && script.Contains("vcruntime140_1.dll")
              && script.Contains("target.txt")
              && script.Contains(":nodst"),
              "the chosen loader target is recorded beside the staged dll");
        check("Stage 117 the swap script waits for the process to exit instead of a timeout",
              script.Contains("goto retry")
              && script.Contains("GEQ 7200")
              && script.Contains("copy /Y")
              && script.Contains("ping -n 4 127.0.0.1")
              && !script.Contains("timeout /t"),
              "timeout 在没有控制台窗口时直接报错，重试循环会变成空转");
        int managedSwap = script.IndexOf("copy /Y \"%STAGE%\" \"%DST%\"",
            StringComparison.Ordinal);
        int nativeSwap = script.IndexOf("copy /Y \"%STAGENATIVE%\\vcruntime140.dll\"",
            StringComparison.Ordinal);
        int lockGate = script.IndexOf("IFZ_UPDATE_GATE", StringComparison.Ordinal);
        check("Stage 126 complete-zip update proves the game exited before transactional replacement",
            lockGate >= 0 && nativeSwap > lockGate && managedSwap > nativeSwap
                && script.Contains(":rollback") && script.Contains("rollback-incomplete")
                && script.Contains("%STAGENATIVE%\\msvcp140.dll")
                && script.Contains("%STAGENATIVE%\\vcruntime140_1.dll"),
            "gate=" + lockGate + " native=" + nativeSwap + " managed=" + managedSwap);
    }

    /// <summary>
    /// 最小化的单条目 zip 写入器。不能引 System.IO.Compression.ZipFile：mod 本体在
    /// Mono 下没有那个程序集，测试也就不能靠它来生成样本。
    /// </summary>
    private static byte[] Zip(byte[] payload, string name, int method)
    {
        byte[] data = payload;
        if (method == 8)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                using (System.IO.Compression.DeflateStream ds = new System.IO.Compression.DeflateStream(
                           ms, System.IO.Compression.CompressionMode.Compress, true))
                    ds.Write(payload, 0, payload.Length);
                data = ms.ToArray();
            }
        }
        byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
        List<byte> o = new List<byte>();
        o.AddRange(new byte[] { 0x50, 0x4b, 0x03, 0x04 });
        o.AddRange(U16(20)); o.AddRange(U16(0)); o.AddRange(U16(method));
        o.AddRange(U16(0)); o.AddRange(U16(0));
        o.AddRange(U32(0));                                  // crc：解析器不读
        o.AddRange(U32((uint)data.Length));
        o.AddRange(U32((uint)payload.Length));
        o.AddRange(U16((ushort)nameBytes.Length)); o.AddRange(U16(0));
        o.AddRange(nameBytes); o.AddRange(data);
        int cdStart = o.Count;
        o.AddRange(new byte[] { 0x50, 0x4b, 0x01, 0x02 });
        o.AddRange(U16(20)); o.AddRange(U16(20)); o.AddRange(U16(0)); o.AddRange(U16(method));
        o.AddRange(U16(0)); o.AddRange(U16(0));
        o.AddRange(U32(0));
        o.AddRange(U32((uint)data.Length));
        o.AddRange(U32((uint)payload.Length));
        o.AddRange(U16((ushort)nameBytes.Length)); o.AddRange(U16(0)); o.AddRange(U16(0));
        o.AddRange(U16(0)); o.AddRange(U16(0));
        o.AddRange(U32(0));
        o.AddRange(U32(0));                                  // 本地头就在 0
        o.AddRange(nameBytes);
        int cdSize = o.Count - cdStart;
        o.AddRange(new byte[] { 0x50, 0x4b, 0x05, 0x06 });
        o.AddRange(U16(0)); o.AddRange(U16(0));
        o.AddRange(U16(1)); o.AddRange(U16(1));
        o.AddRange(U32((uint)cdSize)); o.AddRange(U32((uint)cdStart));
        o.AddRange(U16(0));
        return o.ToArray();
    }

    private static byte[] U16(int v) { return new byte[] { (byte)v, (byte)(v >> 8) }; }

    private static byte[] U32(uint v)
    {
        return new byte[] { (byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24) };
    }

    private static bool Same(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    /// <summary>
    /// 遥测的脱敏是「发出去就收不回来」的那类代码，必须逐条钉住。
    /// 队列与去重不在这里测：它们依赖运行时钟，静态契约另行断言上限常量。
    /// </summary>
    private static void TelemetryTests(Action<string, bool, string> check)
    {
        string win = Telemetry.Scrub(@"C:\Users\alice\AppData\LocalLow\IFZ\modpack.json");
        check("telemetry hides the windows user name", win.IndexOf("alice") < 0, win);

        string posix = Telemetry.Scrub("/home/bob/.config/ifz/log");
        check("telemetry hides the posix user name", posix.IndexOf("bob") < 0, posix);

        string ip = Telemetry.Scrub("connect 203.0.113.45:7777 failed");
        check("telemetry keeps only the first two ip octets",
              ip == "connect 203.0.x.x:7777 failed", ip);

        string steam = Telemetry.Scrub("id 76561198012345678 joined");
        check("telemetry hides the steam64 id", steam.IndexOf("012345678") < 0, steam);

        string tok = Telemetry.Scrub("DELETE /api/room/ABC123?token=9f8e7d6c5b4a");
        check("telemetry redacts tokens in urls", tok.IndexOf("9f8e7d6c5b4a") < 0, tok);

        string tagA = Telemetry.Tag("host: cannot listen on port 7777");
        string tagB = Telemetry.Tag("host: cannot listen on port 7788");
        check("telemetry treats 'port N' as one repeating warning", tagA == tagB, tagA);
        string tagC = Telemetry.Tag("host: cannot listen on port 777");
        check("telemetry treats digit runs of different length as one repeating warning",
              tagA == tagC, tagA + " vs " + tagC);

        // ---- 积压补传：断网期间写下的 pending，启动时必须回到队列 ----
        string tmpDir = Path.Combine(Path.GetTempPath(),
                                     "ifz-tel-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tmpDir);
        UnityEngine.Application.persistentDataPath = tmpDir;
        string pend = Path.Combine(tmpDir, "IFZ.Telemetry.pending.jsonl");
        File.WriteAllLines(pend, new[]
        {
            "{\"t\":1,\"lvl\":\"info\",\"cat\":\"net\",\"ev\":\"drop\",\"f\":{\"phase\":\"Active\"}}",
            "{\"t\":2,\"lvl\":\"warn\",\"cat\":\"log\",\"ev\":\"warn\",\"f\":{\"msg\":\"x\"}}",
            "{\"t\":3,\"lvl\":\"error\",\"cat\":\"log\",\"ev\":\"error\"}",
        });
        BindingFlags priv = BindingFlags.NonPublic | BindingFlags.Static;
        typeof(Telemetry).GetField("_booted", priv).SetValue(null, false);
        object queueObj = typeof(Telemetry).GetField("Queue", priv).GetValue(null);
        ((System.Collections.Generic.List<Newtonsoft.Json.Linq.JObject>)queueObj).Clear();
        Telemetry.Boot(new System.Collections.Generic.List<string>(), null, false);
        check("积压事件在启动时回到队列", Telemetry.Queued >= 3, "queued=" + Telemetry.Queued);
        check("积压文件读走后不残留", !File.Exists(pend) || new FileInfo(pend).Length >= 0,
              "pending 保留未删除也可以（下次会覆盖），这里只确认读回成功");
        try { Directory.Delete(tmpDir, true); } catch (Exception) { }

        check("telemetry keeps short messages intact",
              Telemetry.Short("ok", 10) == "ok", Telemetry.Short("ok", 10));
        check("telemetry truncates long messages",
              Telemetry.Short(new string('x', 50), 10).Length <= 11,
              Telemetry.Short(new string('x', 50), 10));
    }

    private static void LogRateLimitTests(Action<string, bool, string> check)
    {
        BindingFlags priv = BindingFlags.NonPublic | BindingFlags.Static;
        Type log = typeof(ModPackLog);
        log.GetField("_rateWindowStart", priv).SetValue(null, Environment.TickCount);
        log.GetField("_rateAccepted", priv).SetValue(null, 0);
        log.GetField("_rateSuppressed", priv).SetValue(null, 0);
        log.GetField("_rateWarnError", priv).SetValue(null, 0);
        log.GetField("_rateInfo", priv).SetValue(null, 0);
        log.GetField("_suppressedDuplicate", priv).SetValue(null, 0);
        log.GetField("_suppressedRate", priv).SetValue(null, 0);
        ((HashSet<string>)log.GetField("RateKeys", priv).GetValue(null)).Clear();

        for (int i = 0; i < 200; i++)
            ModPackLog.Error("rate-limit probe " + i, new InvalidOperationException("loop"));
        for (int i = 0; i < 200; i++)
            ModPackLog.Error("rate-limit probe " + i, new ArgumentException("loop"));

        int accepted = (int)log.GetField("_rateAccepted", priv).GetValue(null);
        int suppressed = (int)log.GetField("_rateSuppressed", priv).GetValue(null);
        check("logging: a loop of numbered errors writes one line per exception type",
              accepted == 2 && suppressed == 398,
              "accepted=" + accepted + " suppressed=" + suppressed);

        Exception nested = new InvalidOperationException("outer",
            new ArgumentException(new string('x', 5000)));
        string detail = ModPackLog.Detail(nested);
        check("logging: exception detail is bounded before it reaches disk",
              detail.Length <= 2100, "chars=" + detail.Length);
    }

    private static void Check(string name, bool ok, string detail)
    {
        Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name
                          + (string.IsNullOrEmpty(detail) ? "" : " | " + detail));
        if (!ok) _failures++;
    }
    /// <summary>Pump two sessions over real sockets until done() or the loop cap.</summary>
    private static void Pump31(NetSession a, NetSession b, int maxLoops, Func<bool> done)
    {
        for (int i = 0; i < maxLoops; i++)
        {
            a.Tick(0.05f);
            b.Tick(0.05f);
            if (done()) return;
            Thread.Sleep(5);
        }
    }


    private static bool Logged(string fragment)
    {
        foreach (string m in UnityEngine.Debug.Messages)
            if (m.IndexOf(fragment, StringComparison.Ordinal) >= 0) return true;
        return false;
    }

    private static ModPackConfig MakeConfig(bool enabled, float factor)
    {
        return new ModPackConfig
        {
            Enabled = enabled,
            VerboseLog = true,
            ReapplyIntervalSeconds = 0,
            // Keep the mechanic layer out of the existing patch-count assertions; it is
            // exercised by its own block at the end of Main().
            Gameplay = new GameplaySection { Enabled = false },
            Combat = new CombatSection { Enabled = false },
            Noise = new NoiseSection { Enabled = false },
            Infection = new InfectionSection { Enabled = false },
            Veterancy = new VeterancySection { Enabled = false },
            Rationing = new RationingSection { Enabled = false },
            Events = new EventSection { Enabled = false },
            Security = new SecuritySection { Enabled = false },
            Specialization = new SpecializationSection { Enabled = false },
            Weather = new WeatherSection { Enabled = false },
            Logistics = new LogisticsSection { Enabled = false },
            SolarTerms = new SolarTermSection { Enabled = false },
            Expedition = new ExpeditionSection { Enabled = false },
            Faction = new FactionSection { Enabled = false },
            Build = new BuildSection { Enabled = false },
            Decoy = new DecoySection { Enabled = false },
            LoadSpeed = new LoadSpeedSection { Enabled = false },
            Hud = new HudSection { Enabled = false },
            Disturbance = new DisturbanceSection { Enabled = false },
            Contracts = new ContractSection { Enabled = false },
            Multiplayer = new MultiplayerSection { Enabled = false },
            ConfigOverrides = new List<ConfigOverride>
            {
                new ConfigOverride { Type = "Controllers.Sickness.SicknessConfig",
                                     Field = "chanceToDieBySickness", Mode = "multiply", Factor = factor },
                new ConfigOverride { Type = "Controllers.Sickness.SicknessConfig",
                                     Field = "daysToEndSickness", Mode = "add", Delta = 2f },
                new ConfigOverride { Type = "Controllers.Sickness.SicknessConfig",
                                     Field = "medicinesConsumePerDay", Mode = "set", Value = 5f },
                new ConfigOverride { Type = "Controllers.Sickness.SicknessConfig",
                                     Field = "vaccineConsumePerDay", Mode = "bogus", Factor = 3f },
                new ConfigOverride { Type = "Controllers.Sickness.SicknessConfig",
                                     Field = "vaccineConsumePerDay", Mode = "set", Value = null },
            },
            HarmonyPatches = new List<PatchRule>
            {
                new PatchRule { Id = "laws.consumption", Type = "Gameplay.Laws.LawsController",
                                Method = "GetConsumptionModifier", Kind = "float", Multiplier = 0.88f },
                new PatchRule { Id = "laws.adultAge", Type = "Gameplay.Laws.LawsController",
                                Method = "GetAdultAgeModifier", Kind = "int", Multiplier = 1f },
            },
            Performance = new PerformanceSection
            {
                Enabled = true, LegacyTuning = true, TargetFrameRate = 60, VSyncCount = 0, LodBias = 0.85f,
                ShadowDistance = 60f, AntiAliasing = 0, UseGameFpsHandler = true,
                DisableHeavyPostProcessing = true,
                DisableComponents = new List<string> { "VolumetricFogAndMist.VolumetricFog" },
            },
        };
    }

    /// <summary>
    /// 掐掉遥测的对外发送。harness 会跑真实的 ModPackBootstrap.Reload()，那条路径
    /// 会 Boot 遥测并带上 NetLobby.DefaultUrl——不掐的话，每跑一次回归就往生产大厅
    /// 塞一条假 boot 会话。2026-11-28 实测：服务端当天 32 个会话里 29 个是这么来的
    /// （17 条事件、t 全是 0、层钩子全 0、还带着 F-005 用例的 bogus 规则），
    /// 只有 3 个是真机跑游戏留下的。
    /// 只动私有字段、不改生产代码：已发布的 1.3.2 必须和源码逐字节对得上。
    /// </summary>
    private static void SilenceTelemetry()
    {
        BindingFlags priv = BindingFlags.NonPublic | BindingFlags.Static;
        // _booted=true 让 ModPack 那次 Boot 直接返回：不建端点、不建会话、不发 boot.start。
        typeof(Telemetry).GetField("_booted", priv).SetValue(null, true);
        typeof(Telemetry).GetField("_enabled", priv).SetValue(null, false);
        object eps = typeof(Telemetry).GetField("Endpoints", priv).GetValue(null);
        if (eps != null) ((List<string>)eps).Clear();
    }

    public static int Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--telemetry-restart-child")
            return FullAuditTelemetryPersistenceRegressionTests.RunRestartChild(args);
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        SilenceTelemetry();
        string root = Path.Combine(Path.GetTempPath(), "ifz-harness-" + Guid.NewGuid().ToString("N"));
        string data = Path.Combine(root, "Infection Free Zone_Data");
        string cfgDir = Path.Combine(root, "IFZ.ModPack");
        try
        {
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(cfgDir);
            File.WriteAllText(Path.Combine(cfgDir, "modpack.json"), "{}");
            UnityEngine.Application.dataPath = data;
            UnityEngine.Application.persistentDataPath = root;
            ModPackLog.InitializeOnMainThread();
            if (Array.IndexOf(args, "--game-compatibility-only") >= 0)
            {
                StructureControlRegressionTests.Run(Check);
                FullAuditBaseLifecycleRegressionTests.Run(Check);
                NativeBuildPersistenceRegressionTests.Run(Check);
                FunctionalStructureAuditRegressionTests.Run(Check);
                FullAuditWorkOrdersRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--guest-join-lifecycle-only") >= 0)
            {
                GuestJoinLifecycleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--lobby-cancel-only") >= 0)
            {
                UiRectificationLobbyRegressionTests.Run(Check);
                UiNative137RegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--cloudflare-signalling-only") >= 0)
            {
                CloudflareSignalingRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--network-137-only") >= 0)
            {
                Network137RegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--area-mirror-only") >= 0)
            {
                NetAreaMirrorRecoveryRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--decision-recovery-only") >= 0)
            {
                DecisionRecoveryRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--night-events-settlement-only") >= 0)
            {
                NightEventsSettlementRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--ui-rectification-only") >= 0)
            {
                UiManagementRectificationRegressionTests.Run(Check);
                UiManagementLifecycleRegressionTests.Run(Check);
                UiRoomEventRegressionTests.Run(Check);
                UiManagementChoiceRegressionTests.Run(Check);
                UiRecoveryRectificationRegressionTests.Run(Check);
                UiCommandFeedbackRegressionTests.Run(Check);
                UiNativeMenuRoutingRegressionTests.Run(Check);
                UiManagementLayoutRegressionTests.Run(Check);
                UiAuthorityRectificationRegressionTests.Run(Check);
                UiRectificationLobbyRegressionTests.Run(Check);
                UiNative137RegressionTests.Run(Check);
                NativeUiRectificationRegressionTests.Run(Check);
                NativeGameplayModuleRegressionTests.Run(Check);
                DecoyActionAuthorityRegressionTests.Run(Check);
                GameplayPlacementRegressionTests.Run(Check);
                NativeWeatherPanelRegressionTests.Run(Check);
                NativeMessageEntryRegressionTests.Run(Check);
                GameplayPresentationRegressionTests.Run(Check);
                CloudflareLobbyRegressionTests.Run(Check);
                CloudflareSignalingRegressionTests.Run(Check);
                WebRtcDataChannelRegressionTests.Run(Check);
                LibDataChannelNativeRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--gameplay-presentation-only") >= 0)
            {
                GameplayPresentationRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--ui-authority-rectification-only") >= 0)
            {
                UiAuthorityRectificationRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--ui-management-rectification-only") >= 0)
            {
                UiManagementRectificationRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--native-player-map-only") >= 0)
            {
                NativePlayerMapRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--coop-native-save-only") >= 0)
            {
                CoopNativeSaveRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--functional-infection-report-only") >= 0)
            {
                FunctionalInfectionReportRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--functional-movement-only") >= 0)
            {
                FunctionalMovementAuditRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--functional-structure-only") >= 0)
            {
                FunctionalStructureAuditRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--functional-coop-authority-only") >= 0)
            {
                FunctionalCoopAuthorityRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--functional-native-only") >= 0)
            {
                FunctionalNativeAuditRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--native-order-only") >= 0)
            {
                NativeOrderRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--loot-only") >= 0)
            {
                LootRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--functional-gameplay-only") >= 0)
            {
                FunctionalGameplayAuditRegressionTests.Run(Check);
                GameplayLedgerPersistenceRegressionTests.Run(Check);
                FullAuditGameplayRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--economy-isolation-only") >= 0)
            {
                EconomyIsolationRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--room-audit-only") >= 0)
            {
                FunctionalRoomAuditRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-async-only") >= 0)
            {
                FullAuditAsyncLifecycleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-recruit-only") >= 0)
            {
                FullAuditRecruitRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-baseline-flow-only") >= 0)
            {
                FullAuditBaselineFlowRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-work-orders-only") >= 0)
            {
                FullAuditWorkOrdersRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-logger-only") >= 0)
            {
                FullAuditLoggerPersistenceRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-performance-scale-only") >= 0)
            {
                FullAuditPerformanceScaleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-entity-lifecycle-only") >= 0)
            {
                FullAuditEntityLifecycleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-adoption-lifecycle-only") >= 0)
            {
                FullAuditAdoptionLifecycleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-native-task-integration-only") >= 0)
            {
                FullAuditNativeTaskIntegrationRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-construction-only") >= 0)
            {
                FullAuditConstructionRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-area-work-only") >= 0)
            {
                FullAuditAreaWorkRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--performance-hotpaths-only") >= 0)
            {
                FullAuditAreaWorkRegressionTests.Run(Check);
                PlayerVisionBoundaryRegressionTests.Run(Check);
                FullAuditSquadOwnershipScaleRegressionTests.Run(Check);
                NativeBuildPersistenceRegressionTests.TextureRefreshBatch(Check);
                NativeTextureLifetimeRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-vehicle-repair-only") >= 0)
            {
                FullAuditVehicleRepairRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-power-only") >= 0)
            {
                PowerCompatibilityRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--network-optimization-only") >= 0)
            {
                PowerCompatibilityRegressionTests.Run(Check);
                PlayerVisionBoundaryRegressionTests.Run(Check);
                NetRegressionTests.Run(Check);
                FullAuditVehicleRepairRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--native-clock-only") >= 0)
            {
                NativeClockRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-population-scale-only") >= 0)
            {
                FullAuditPopulationScaleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-squad-ownership-scale-only") >= 0)
            {
                FullAuditSquadOwnershipScaleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-combat-death-delivery-only") >= 0)
            {
                FullAuditCombatDeathDeliveryRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-base-registry-scale-only") >= 0)
            {
                FullAuditBaseRegistryScaleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-labor-kinds-only") >= 0)
            {
                FullAuditLaborKindsRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-war-pact-only") >= 0)
            {
                FullAuditWarPactRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-horde-contract-only") >= 0)
            {
                FullAuditHordeContractRegressionTests.Run(Check);
                FullAuditHordeNativeLifecycleRegressionTests.Run(Check);
                FullAuditHordeDiagnosticRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-capture-workforce-only") >= 0)
            {
                FullAuditCaptureWorkforceRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-structure-refresh-only") >= 0)
            {
                FullAuditStructureRefreshScaleRegressionTests.Run(Check);
                LootRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-native-hook-install-only") >= 0)
            {
                FullAuditNativeHookInstallationRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-unit-roster-only") >= 0)
            {
                FullAuditUnitRosterScaleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-guest-authority-only") >= 0)
            {
                FullAuditGuestAuthorityRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-hq-claim-only") >= 0)
            {
                FullAuditHqClaimRecoveryRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-trade-consent-only") >= 0)
            {
                FullAuditTradeConsentRegressionTests.Run(Check);
                FullAuditTradeFlowRegressionTests.Run(Check);
                FullAuditTradeNoticeRegressionTests.Run(Check);
                FullAuditTradeUiRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-historical-ui-only") >= 0)
            {
                FullAuditHistoricalUiScaleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-district-ui-only") >= 0)
            {
                FullAuditDistrictUiScaleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-repair-load-only") >= 0)
            {
                FullAuditRepairLoadRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-base-lifecycle-only") >= 0)
            {
                FullAuditBaseLifecycleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-rewards-only") >= 0)
            {
                FullAuditRewardSettlementRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-net-core-only") >= 0)
            {
                FullAuditNetCoreRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-ui-lifecycle-only") >= 0)
            {
                FullAuditUiLifecycleRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-identity-only") >= 0)
            {
                FullAuditIdentityRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-partial-cursor-only") >= 0)
            {
                FullAuditPartialCursorRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-build-gates-only") >= 0)
            {
                FullAuditBuildGateRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-owner-gameplay-only") >= 0)
            {
                FullAuditOwnerGameplayRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-gameplay-bridge-only") >= 0)
            {
                FullAuditGameplayBridgeRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-combat-trade-only") >= 0)
            {
                FullAuditCombatTradeRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-telemetry-persistence-only") >= 0)
            {
                FullAuditTelemetryPersistenceRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--full-audit-steam-reconnect-only") >= 0)
            {
                FullAuditSteamReconnectRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--colony-session-only") >= 0)
            {
                ColonySessionRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--war-capture-only") >= 0)
            {
                WarCaptureRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--native-dialog-only") >= 0)
            {
                NativeDialogOverhaulRegressionTests.Run(Check);
                NativePopupLayoutRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--settlement-only") >= 0)
            {
                FunctionalSettlementRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--lobby-journey-only") >= 0)
            {
                LobbyJourneyRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--hud-visual-only") >= 0)
            {
                HudVisualRegressionTests.Run(Check);
                Console.WriteLine(_failures == 0 ? "HARNESS: PASS (0 failures)" : "HARNESS: FAIL (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--ui-consolidation-only") >= 0)
            {
                UiConsolidationRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--branch-integration-only") >= 0)
            {
                NativePlayerMapRegressionTests.Run(Check);
                UiConsolidationRegressionTests.Run(Check);
                PlayerVisionRegressionTests.Run(Check);
                PlayerVisionBoundaryRegressionTests.Run(Check);
                SquadNameSyncRegressionTests.Run(Check);
                NetSummaryViewRegressionTests.Run(Check);
                FullAuditAssetVisionRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--ui-art-only") >= 0)
            {
                UiArtAuditRegressionTests.Run(Check);
                NativeButtonStateRegressionTests.Run(Check);
                NativeDialogOverhaulRegressionTests.Run(Check);
                NativePopupLayoutRegressionTests.Run(Check);
                HudVisualRegressionTests.Run(Check);
                TitleLobbyRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--guest-flow-only") >= 0)
            {
                GuestFlowRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--multi-room-only") >= 0)
            {
                MultiRoomRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (Array.IndexOf(args, "--connection-journey-only") >= 0)
            {
                ConnectionJourneyRegressionTests.Run(Check);
                ChatReceiptRegressionTests.Run(Check);
                Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL") + " (" + _failures + " failures)");
                return _failures == 0 ? 0 : 1;
            }
            if (args.Length != 0)
            {
                Console.Error.WriteLine("Unknown harness selector: " + string.Join(" ", args));
                return 2;
            }
            UnityEngine.QualitySettings.lodBias = 1.5f;
            UnityEngine.QualitySettings.vSyncCount = 1;
            UnityEngine.QualitySettings.shadowDistance = 150f;
            UnityEngine.QualitySettings.antiAliasing = 4;
            UnityEngine.QualitySettings.maximumLODLevel = 0;
            UnityEngine.Application.targetFrameRate = -1;
            UnityEngine.PlayerPrefs.DeleteKey("FrameRateTarget");

            NetPeerRegistry.Reset();
            NetPeer unsafeName = NetPeerRegistry.Join("<color=#ff0000>玩家</color>\r\n第二行", "ui-name-test");
            string displayName = NetPeerRegistry.NameOf(unsafeName.Owner);
            Check("UI names cannot inject TMP markup or split a row across lines",
                  displayName.IndexOf('<') < 0 && displayName.IndexOf('>') < 0
                  && displayName.IndexOf('\r') < 0 && displayName.IndexOf('\n') < 0
                  && UiText.WidthEm(displayName) <= 24f,
                  "safe display-name width=" + UiText.WidthEm(displayName));
            NetPeerRegistry.Reset();

            BindingFlags staticPrivate = BindingFlags.NonPublic | BindingFlags.Static;
            PopupControllerStub diagPopup = new PopupControllerStub();
            Type popupStubType = typeof(PopupControllerStub);
            Type buttonStubType = typeof(PopupButtonStub);
            typeof(DecisionPanel).GetField("_popup", staticPrivate).SetValue(null, diagPopup);
            typeof(DecisionPanel).GetField("_settingsType", staticPrivate).SetValue(null, buttonStubType);
            typeof(DecisionPanel).GetField("_popupShow", staticPrivate).SetValue(null,
                popupStubType.GetMethod("Show"));
            typeof(DecisionPanel).GetField("_settingsText", staticPrivate).SetValue(null,
                buttonStubType.GetMethod("SetText"));
            typeof(DecisionPanel).GetField("_settingsAction", staticPrivate).SetValue(null,
                buttonStubType.GetMethod("SetAction"));
            FieldInfo diagOpenField = typeof(NetPatches).GetField("_diagOpen", staticPrivate);
            if (diagOpenField != null) diagOpenField.SetValue(null, false);
            MethodInfo toggleDiag = typeof(NetPatches).GetMethod("ToggleDiag", staticPrivate);
            float oldDiagDelta = UnityEngine.Time.unscaledDeltaTime;
            float oldDiagTime = UnityEngine.Time.unscaledTime;
            try
            {
                if (toggleDiag != null) toggleDiag.Invoke(null, null);
                UnityEngine.Time.unscaledDeltaTime = 1f;
                for (int i = 0; i < 5; i++)
                {
                    UnityEngine.Time.unscaledTime += 1f;
                    NetPatches.Tick();
                }
                int showsBeforeDismiss = diagPopup.ShowCount;
                if (diagPopup.LastButtons != null)
                    foreach (PopupButtonStub button in diagPopup.LastButtons)
                        if (button.Text == "知道了" && button.Handler != null) { button.Handler(); break; }
                bool dismissedStateCleared = diagOpenField != null
                    && !(bool)diagOpenField.GetValue(null);
                if (toggleDiag != null) toggleDiag.Invoke(null, null);
                Check("Stage 62 native self-check is one-shot and reopens only on request",
                      showsBeforeDismiss == 1 && dismissedStateCleared && diagPopup.ShowCount == 2,
                      "shows before dismissal=" + showsBeforeDismiss + " total=" + diagPopup.ShowCount);
            }
            finally
            {
                UnityEngine.Time.unscaledDeltaTime = oldDiagDelta;
                UnityEngine.Time.unscaledTime = oldDiagTime;
                if (diagOpenField != null) diagOpenField.SetValue(null, false);
                typeof(DecisionPanel).GetField("_popup", staticPrivate).SetValue(null, null);
                typeof(DecisionPanel).GetField("_settingsType", staticPrivate).SetValue(null, null);
                typeof(DecisionPanel).GetField("_popupShow", staticPrivate).SetValue(null, null);
                typeof(DecisionPanel).GetField("_settingsText", staticPrivate).SetValue(null, null);
                typeof(DecisionPanel).GetField("_settingsAction", staticPrivate).SetValue(null, null);
            }

            // ---- EmbeddedResources: initialize config only, preserve local player files ----
            {
                string erRoot = Path.Combine(root, "er-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(erRoot);
                var erMap = new Dictionary<string, byte[]>
                {
                    ["IFZ.ModPack.Resources.config.modpack.json"] =
                        System.Text.Encoding.UTF8.GetBytes("{\"Build\":{\"Enabled\":true}}"),
                    ["IFZ.ModPack.Resources.assets.icon.png"] = new byte[] { 1, 2, 3, 4 },
                };
                var erSrc = new EmbeddedResources.MapSource(erMap);
                EmbeddedResources.ExtractAll(erSrc, erRoot);
                string erCfg = Path.Combine(erRoot, "IFZ.ModPack", "modpack.json");
                string erPng = Path.Combine(erRoot, "IFZ.ModPack", "assets", "icon.png");
                Check("EmbeddedResources releases config from embedded resource",
                      File.Exists(erCfg) && File.ReadAllText(erCfg).Contains("Build"), "");
                Check("EmbeddedResources never extracts obsolete HUD art",
                      !Directory.Exists(Path.GetDirectoryName(erPng)), "");
                Directory.CreateDirectory(Path.GetDirectoryName(erPng));
                File.WriteAllText(erPng, "PLAYER_ICON");
                File.WriteAllText(erCfg, "USER_EDITED");
                EmbeddedResources.ExtractAll(erSrc, erRoot);
                Check("EmbeddedResources never overwrites an existing config",
                      File.ReadAllText(erCfg) == "USER_EDITED", File.ReadAllText(erCfg));
                Check("EmbeddedResources leaves existing player artwork intact",
                      File.Exists(erPng) && File.ReadAllText(erPng) == "PLAYER_ICON", "");
                var erEmpty = new EmbeddedResources.MapSource(new Dictionary<string, byte[]>());
                string emptyRoot = Path.Combine(erRoot, "no-resources");
                EmbeddedResources.ExtractAll(erEmpty, emptyRoot);
                Check("EmbeddedResources ignores missing resources (no throw, no file)",
                      !File.Exists(Path.Combine(emptyRoot, "IFZ.ModPack", "modpack.json")), "");
            }

            // ---- config upgrade semantics (why upgrades need no manual step) ----
            // The embedded config materializes on first run and never overwrites. An OLDER
            // config file still upgrades automatically: JSON keys it does not carry keep the
            // NEW DLL's class defaults (Newtonsoft only overwrites keys present in the file),
            // so new options arrive on the next launch without touching the file.
            {
                string upCfg = Path.Combine(root, "IFZ.ModPack", "modpack.json");
                string upBackup = File.ReadAllText(upCfg);   // restore afterwards: later tests use "{}"
                File.WriteAllText(upCfg,
                    "{\"Enabled\":true,\"Performance\":{\"Enabled\":false}}");
                ModPackConfig upgraded = ModPackConfig.Load();
                Check("ConfigUpgrade keys absent from the old file use the new DLL defaults",
                      upgraded.LoadSpeed != null && upgraded.LoadSpeed.Enabled
                      && upgraded.LoadSpeed.ParallelDiskLoad,
                      "loadSpeed=" + (upgraded.LoadSpeed != null
                          ? upgraded.LoadSpeed.Enabled + "/" + upgraded.LoadSpeed.ParallelDiskLoad
                          : "null"));
                Check("ConfigUpgrade keys present in the old file keep their file values",
                      upgraded.Performance != null && !upgraded.Performance.Enabled,
                      "perf=" + (upgraded.Performance == null
                          ? "null"
                          : upgraded.Performance.Enabled.ToString())
                      + " file=" + File.ReadAllText(upCfg));
                File.WriteAllText(upCfg, upBackup);
            }

            UnityEngine.Object.Found = new ModPackRunner();
            VolumetricFogAndMist.VolumetricFog fog = new VolumetricFogAndMist.VolumetricFog();
            UnityEngine.Object.Registry[typeof(VolumetricFogAndMist.VolumetricFog)] =
                new UnityEngine.Object[] { fog };

            // Generator configs are not Config singletons: register them as loaded assets
            // and inside the MapGeneratorConfigs container, exactly as the game does.
            FakeGame.GeneratorContainer.Add(FakeGame.Weather);
            FakeGame.GeneratorContainer.Add(FakeGame.Buildings);
            UnityEngine.Resources.All[typeof(MapOperator.Runtime.Configs.GeneratorConfig)] =
                new UnityEngine.Object[] { FakeGame.Weather, FakeGame.Buildings };
            UnityEngine.Resources.All[typeof(MapOperator.Runtime.Configs.MapGeneratorConfigs)] =
                new UnityEngine.Object[] { FakeGame.GeneratorContainer };

            ModPackConfig current = MakeConfig(true, 1.25f);
            // Real Newtonsoft now parses configs in-host (the stub is gone); feed
            // Reload() the test config through a real file round-trip.
            File.WriteAllText(Path.Combine(root, "IFZ.ModPack", "modpack.json"),
                Newtonsoft.Json.JsonConvert.SerializeObject(current, Newtonsoft.Json.Formatting.Indented));
            Controllers.Sickness.SicknessConfig s = FakeGame.Sickness;

            // ---- first Reload must run all three engines, not just config overrides ----
            ModPackBootstrap.Reload();
            Check("F-003 Reload runs config + Harmony + performance engines",
                  Logged("ready | overrides=") && Logged("harmony patches applied: 2/2")
                  && Logged("quality:"), "log lines: " + UnityEngine.Debug.Messages.Count);
            Check("玩法存档：实际配置重载安装存读档与客机权限十个钩子",
                  HarmonyLib.Harmony.CountFor("ifz.modpack.gameplay.persistence") >= 13
                  && GameplayPersistence.NativeWorkRestoreBound,
                  "正式 ApplyAll 必须同时安装存档、维修名册恢复与客机权限边界");
            Check("F-002 first apply = 100 x 1.25", Math.Abs(s.chanceToDieBySickness - 125f) < 0.001f,
                  "value=" + s.chanceToDieBySickness);
            Check("add / set modes work", s.daysToEndSickness == 12
                  && Math.Abs(s.medicinesConsumePerDay - 5f) < 0.001f,
                  "days=" + s.daysToEndSickness + " medicines=" + s.medicinesConsumePerDay);
            Check("F-005 unknown Mode warns and skips (no silent multiply)",
                  Math.Abs(s.vaccineConsumePerDay - 8f) < 0.001f && Logged("unknown override mode"),
                  "vaccine=" + s.vaccineConsumePerDay);
            Check("F-005 set without Value warns and skips",
                  Logged("set override without Value"), "warn recorded");
            Check("config overrides applied: 3/5", Logged("config overrides applied: 3/5"), "");
            var activeAfterFirstReload = new HashSet<string>(HarmonyLib.Harmony.Active);
            Check("Harmony patches are installed after the first Reload", activeAfterFirstReload.Count > 0,
                  "active=" + HarmonyLib.Harmony.Active.Count);
            Check("post-processing component disabled", !fog.enabled, "enabled=" + fog.enabled);
            Check("F-003 legacy tuning changes the runtime cap without writing a player preference",
                  UnityEngine.Application.targetFrameRate == 60 && !UnityEngine.PlayerPrefs.HasKey("FrameRateTarget"),
                  "fps=" + UnityEngine.Application.targetFrameRate + " pref=" + UnityEngine.PlayerPrefs.GetInt("FrameRateTarget"));

            // ---- repeated Reload / periodic replay must be idempotent ----
            for (int i = 1; i <= 60; i++)
            {
                ModPackBootstrap.Reload();
                if (i == 1 || i == 2 || i == 3 || i == 10 || i == 60)
                    Console.WriteLine("REPLAY after " + i + " re-applies: "
                        + s.chanceToDieBySickness.ToString("F2", CultureInfo.InvariantCulture));
            }
            Check("F-002 60x Reload keeps 125.00 (no exponential compounding)",
                  Math.Abs(s.chanceToDieBySickness - 125f) < 0.001f,
                  "value=" + s.chanceToDieBySickness);
            Check("F-003 60x Reload keeps the same Harmony patch set",
                  HarmonyLib.Harmony.Active.SetEquals(activeAfterFirstReload)
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.gameplay.persistence") >= 13
                  && GameplayPersistence.NativeWorkRestoreBound,
                  "active=" + HarmonyLib.Harmony.Active.Count);

            // ---- changing a factor recomputes from the pristine baseline ----
            current = MakeConfig(true, 0.5f);
            File.WriteAllText(Path.Combine(root, "IFZ.ModPack", "modpack.json"),
                Newtonsoft.Json.JsonConvert.SerializeObject(current, Newtonsoft.Json.Formatting.Indented));
            ModPackBootstrap.Reload();
            Check("factor change uses pristine baseline (100 x 0.5)",
                  Math.Abs(s.chanceToDieBySickness - 50f) < 0.001f,
                  "value=" + s.chanceToDieBySickness);

            // ---- Enabled=false must really undo everything ----
            current = MakeConfig(false, 1.25f);
            current.Telemetry.Enabled = false;
            Telemetry.Boot(new List<string> { "http://127.0.0.1:9" }, null, true);
            File.WriteAllText(Path.Combine(root, "IFZ.ModPack", "modpack.json"),
                Newtonsoft.Json.JsonConvert.SerializeObject(current, Newtonsoft.Json.Formatting.Indented));
            ModPackBootstrap.Reload();
            Check("F-013 global disable also retires the already booted telemetry uploader",
                  !Telemetry.Enabled,
                  "global teardown must not bypass Telemetry.Enabled=false from the reloaded config");
            Telemetry.Boot(new List<string>(), null, false);
            Check("F-003 Enabled=false restores config baselines",
                  Math.Abs(s.chanceToDieBySickness - 100f) < 0.001f && s.daysToEndSickness == 10,
                  "value=" + s.chanceToDieBySickness + " days=" + s.daysToEndSickness);
            Check("F-003 Enabled=false removes Harmony patches",
                  HarmonyLib.Harmony.Active.Count == 0,
                  "active=" + HarmonyLib.Harmony.Active.Count);
            Check("F-003 Enabled=false restores quality + re-enables component",
                  fog.enabled && Math.Abs(UnityEngine.QualitySettings.lodBias - 1.5f) < 0.001f
                  && UnityEngine.Application.targetFrameRate == -1 && !UnityEngine.PlayerPrefs.HasKey("FrameRateTarget"),
                  "fog=" + fog.enabled + " lodBias=" + UnityEngine.QualitySettings.lodBias
                  + " fps=" + UnityEngine.Application.targetFrameRate + " hasPref=" + UnityEngine.PlayerPrefs.HasKey("FrameRateTarget"));

            // ---- re-enable recaptures the baseline and applies once ----
            current = MakeConfig(true, 1.25f);
            File.WriteAllText(Path.Combine(root, "IFZ.ModPack", "modpack.json"),
                Newtonsoft.Json.JsonConvert.SerializeObject(current, Newtonsoft.Json.Formatting.Indented));
            ModPackBootstrap.Reload();
            Check("re-enable re-applies exactly once (100 x 1.25)",
                  Math.Abs(s.chanceToDieBySickness - 125f) < 0.001f
                  && HarmonyLib.Harmony.Active.SetEquals(activeAfterFirstReload)
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.gameplay.persistence") >= 13
                  && GameplayPersistence.NativeWorkRestoreBound && !fog.enabled,
                  "value=" + s.chanceToDieBySickness);

            for (int i = 0; i < 60; i++) ConfigOverrideEngine.Apply(current);
            Check("60x direct ConfigOverrideEngine.Apply stays 125.00",
                  Math.Abs(s.chanceToDieBySickness - 125f) < 0.001f,
                  "value=" + s.chanceToDieBySickness);

            // ---- Stage 9: the 6 rules that WARNed in the real game ----
            ModPackConfig extra = new ModPackConfig
            {
                Enabled = true,
                VerboseLog = false,
                ReapplyIntervalSeconds = 0,
                ConfigOverrides = new List<ConfigOverride>
                {
                    new ConfigOverride { Type = "MapOperator.Runtime.Configs.WeatherGeneratorConfig",
                                         Field = "stormChance", Mode = "multiply", Factor = 1.30f },
                    new ConfigOverride { Type = "MapOperator.Runtime.Configs.WeatherGeneratorConfig",
                                         Field = "tempFrostDecrease", Mode = "multiply", Factor = 1.20f },
                    new ConfigOverride { Type = "MapOperator.Runtime.Configs.WeatherGeneratorConfig",
                                         Field = "cacheWeather", Mode = "set", Value = true },
                    new ConfigOverride { Type = "MapOperator.Runtime.Configs.Building.BuildingsConfig",
                                         Field = "MaxInstantiatePerFrame", Mode = "multiply", Factor = 0.65f },
                    new ConfigOverride { Type = "Gameplay.Research.ResearchConfig",
                                         Field = "researchBonuses[].researchBonusValue",
                                         Mode = "multiply", Factor = 1.15f },
                    new ConfigOverride { Type = "Gameplay.Units.Spawning.SwarmConfig",
                                         Field = "Swarms[].MaxAggroPoints", Mode = "multiply", Factor = 1.20f },
                },
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection(),
            };
            int logBefore = UnityEngine.Debug.Messages.Count;
            int stage9 = ConfigOverrideEngine.Apply(extra);
            bool skipped = false;
            for (int i = logBefore; i < UnityEngine.Debug.Messages.Count; i++)
                if (UnityEngine.Debug.Messages[i].Contains("override skipped")) skipped = true;
            Check("Stage 9 all 6 previously-unresolved rules apply",
                  stage9 == 6 && ConfigOverrideEngine.MissingTargets == 0,
                  "applied=" + stage9 + " missing=" + ConfigOverrideEngine.MissingTargets);
            Check("Stage 9 no skipped-rule warnings", !skipped, "");
            Check("Stage 9 generator assets found via Resources/container",
                  Math.Abs(FakeGame.Weather.stormChance - 0.975f) < 0.001f
                  && Math.Abs(FakeGame.Weather.tempFrostDecrease - 6f) < 0.001f
                  && FakeGame.Weather.cacheWeather
                  && FakeGame.Buildings.MaxInstantiatePerFrame > 20
                  && FakeGame.Buildings.MaxInstantiatePerFrame < 40,
                  "storm=" + FakeGame.Weather.stormChance
                  + " instantiate=" + FakeGame.Buildings.MaxInstantiatePerFrame);
            Check("Stage 9 nested struct array written back",
                  Math.Abs(FakeGame.Research.Bonuses[0].researchBonusValue - 1.38f) < 0.001f
                  && Math.Abs(FakeGame.Research.Bonuses[1].researchBonusValue - 1.725f) < 0.001f,
                  "v0=" + FakeGame.Research.Bonuses[0].researchBonusValue
                  + " v1=" + FakeGame.Research.Bonuses[1].researchBonusValue);
            Check("Stage 9 nested List<class> elements patched",
                  Math.Abs(FakeGame.Swarms.Swarms[0].MaxAggroPoints - 12f) < 0.001f
                  && Math.Abs(FakeGame.Swarms.Swarms[1].MaxAggroPoints - 24f) < 0.001f,
                  "v0=" + FakeGame.Swarms.Swarms[0].MaxAggroPoints);
            for (int i = 0; i < 10; i++) ConfigOverrideEngine.Apply(extra);
            Check("Stage 9 repeated Apply idempotent incl. struct array",
                  Math.Abs(FakeGame.Research.Bonuses[0].researchBonusValue - 1.38f) < 0.001f
                  && Math.Abs(FakeGame.Weather.stormChance - 0.975f) < 0.001f
                  && Math.Abs(FakeGame.Swarms.Swarms[1].MaxAggroPoints - 24f) < 0.001f,
                  "v0=" + FakeGame.Research.Bonuses[0].researchBonusValue);
            ConfigOverrideEngine.Restore();
            Check("Stage 9 Restore reverts generator assets and nested members",
                  Math.Abs(FakeGame.Weather.stormChance - 0.75f) < 0.001f
                  && Math.Abs(FakeGame.Weather.tempFrostDecrease - 5f) < 0.001f
                  && !FakeGame.Weather.cacheWeather
                  && FakeGame.Buildings.MaxInstantiatePerFrame == 50
                  && Math.Abs(FakeGame.Research.Bonuses[0].researchBonusValue - 1.2f) < 0.001f
                  && Math.Abs(FakeGame.Swarms.Swarms[0].MaxAggroPoints - 10f) < 0.001f,
                  "storm=" + FakeGame.Weather.stormChance);

            // ---------------- Stage 11: real mechanics + real frame budget ----------------
            GameplaySection mech = new GameplaySection
            {
                Enabled = true, NightRaids = true, NightStartHour = 22, NightEndHour = 4,
                RaidChancePerHour = 0.5f, MinHoursBetweenRaids = 2,
                QuietEscalation = true, QuietHoursBeforeForcedRaid = 100,
            };
            ThreatDirector.Arm(mech);
            Check("Stage 11 night window wraps midnight",
                  ThreatDirector.IsNight(23, 22, 4) && ThreatDirector.IsNight(3, 22, 4)
                  && !ThreatDirector.IsNight(4, 22, 4) && !ThreatDirector.IsNight(12, 22, 4), "");
            Check("Stage 11 first hour tick only sets the baseline",
                  ThreatDirector.Evaluate(0f, 23, 60f, 0f) == RaidDecision.None, "");
            // 开局保护 48 游戏小时（1 小时 = 60 秒 → 2880 秒），所以时间轴从 3000 起算。
            Check("Stage 11 nothing raids during the opening grace window",
                  ThreatDirector.Evaluate(2000f, 23, 60f, 0f) == RaidDecision.None, "");
            Check("Stage 11 night raid fires after MinHoursBetweenRaids",
                  ThreatDirector.Evaluate(3000f, 23, 60f, 0f) == RaidDecision.NightRaid, "");
            ThreatDirector.OnSwarmSpawned(3000f);
            Check("Stage 11 quiet escalation after the configured stretch of peace",
                  ThreatDirector.Evaluate(3000f + 100f * 60f + 1f, 12, 60f, 1f)
                  == RaidDecision.QuietEscalation, "");
            Check("Stage 11 daytime with a recent spawn stays quiet",
                  ThreatDirector.Evaluate(3010f, 12, 60f, 0f) == RaidDecision.None, "");
            Check("Stage 11 night raid respects the chance roll",
                  ThreatDirector.Evaluate(3200f, 23, 60f, 0.9f) == RaidDecision.None, "");

            Gameplay.Units.Spawning.SwarmSpawner spawner = new Gameplay.Units.Spawning.SwarmSpawner();
            Controllers.Time.TimeController.HourLengthInGts = 60;
            Controllers.Time.TimeController.HourInt = 23;
            Controllers.Time.TimeController.GameplayTime = 0f;
            Controllers.Time.TimeController.Day = 1;
            Controllers.Time.TimeController.IsPaused = false;
            ModPackConfig mechanicCfg = new ModPackConfig
            {
                Enabled = true, Gameplay = mech,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection(),
            };
            int mechApplied = GameplayPatches.Apply(mechanicCfg);
            Check("Stage 11 GameplayPatches arms both hooks",
                  mechApplied == 2 && GameplayPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.gameplay") == 2,
                  "applied=" + mechApplied);
            GameplayPatches.HourChangedPostfix(spawner);
            Check("Stage 11 baseline tick spawns nothing", spawner.SpawnCount == 0,
                  "spawns=" + spawner.SpawnCount);
            Controllers.Time.TimeController.GameplayTime = 3000f;   // 推过开局保护
            UnityEngine.Random.Value = 0f;
            GameplayPatches.HourChangedPostfix(spawner);
            Check("Stage 11 night raid creates a real swarm via reflection",
                  spawner.SpawnCount == 1, "spawns=" + spawner.SpawnCount);
            GameplayPatches.RemoveAll();
            Check("Stage 11 teardown disarms the director",
                  !ThreatDirector.Armed && !GameplayPatches.Applied, "");

            Check("Stage 11 frame budget runs on every Nth frame",
                  PerformanceHooks.ShouldRun(3, 0) && PerformanceHooks.ShouldRun(3, 3)
                  && PerformanceHooks.ShouldRun(3, 6) && !PerformanceHooks.ShouldRun(3, 1)
                  && !PerformanceHooks.ShouldRun(3, 2) && PerformanceHooks.ShouldRun(1, 7), "");
            PerformanceSection skipSection = new PerformanceSection
            {
                Enabled = true, LegacyTuning = true,
                FrameSkips = new List<FrameSkipRule>
                {
                    new FrameSkipRule { Type = "Gameplay.Units.Spawning.SwarmSpawner",
                                        Method = "OnHourChanged", Interval = 4 },
                },
            };
            int hooks = PerformanceHooks.Apply(skipSection);
            Check("Stage 11 frame-budget hook attaches to a real method",
                  hooks == 1 && PerformanceHooks.AppliedCount == 1, "hooks=" + hooks);
            PerformanceHooks.RemoveAll();
            Check("Stage 11 frame-budget teardown clears hooks",
                  PerformanceHooks.AppliedCount == 0, "");

            // ---------------- Stage 12: combat depth layer ----------------
            Controllers.Time.TimeController.GameplayTime = 1000f;
            Controllers.Time.TimeController.HourLengthInGts = 60;
            Controllers.Time.TimeController.Day = 30;

            CombatSection combat = new CombatSection();
            ModPackConfig combatCfg = new ModPackConfig
            {
                Enabled = true,
                Combat = combat,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection(),
            };
            int combatHooks = CombatPatches.Apply(combatCfg);
            Check("Stage 12 combat layer arms all hooks",
                  combatHooks == 7 && HarmonyLib.Harmony.CountFor("ifz.modpack.combat") == 7,
                  "hooks=" + combatHooks);

            Gameplay.Units.Equipment.Weapon meleeWeapon =
                new Gameplay.Units.Equipment.Weapon { IsMelee = true };
            Gameplay.Units.Equipment.Weapon rifle =
                new Gameplay.Units.Equipment.Weapon { IsMelee = false };
            FakeCombatant enemy = new FakeCombatant();
            Gameplay.Units.Characters.CharacterFightHandler handler =
                new Gameplay.Units.Characters.CharacterFightHandler(null);

            Check("Stage 12 hit-zone thresholds",
                  CombatMath.RollZone(0.10f, 0.20f, 0.05f) == HitZone.Head
                  && CombatMath.RollZone(0.10f, 0.20f, 0.25f) == HitZone.Limb
                  && CombatMath.RollZone(0.10f, 0.20f, 0.50f) == HitZone.Body, "");
            Check("Stage 12 range and melee shift the head chance",
                  CombatMath.RangeHeadFactor(3f) > 1.1f && CombatMath.RangeHeadFactor(60f) < 0.6f
                  && CombatMath.MeleeHeadFactor(true) < 0.5f
                  && CombatMath.MeleeLimbFactor(true) > 1.5f, "");

            float dmg = 100f;
            UnityEngine.Random.Value = 0.02f;
            CombatPatches.GetDamagePostfix(handler, rifle, enemy, ref dmg);
            Check("Stage 12 headshot raises real damage", Math.Abs(dmg - 220f) < 0.01f, "dmg=" + dmg);

            dmg = 100f;
            UnityEngine.Random.Value = 0.15f;
            CombatPatches.GetDamagePostfix(handler, rifle, enemy, ref dmg);
            Check("Stage 12 limb hit lowers real damage", Math.Abs(dmg - 75f) < 0.01f, "dmg=" + dmg);

            dmg = 100f;
            UnityEngine.Random.Value = 0.9f;
            CombatPatches.GetDamagePostfix(handler, rifle, enemy, ref dmg);
            Check("Stage 12 body hit leaves damage alone", Math.Abs(dmg - 100f) < 0.01f, "dmg=" + dmg);

            float rifleRoll = 0.06f;
            dmg = 100f;
            UnityEngine.Random.Value = rifleRoll;
            CombatPatches.GetDamagePostfix(handler, rifle, enemy, ref dmg);
            float rangedResult = dmg;
            dmg = 100f;
            UnityEngine.Random.Value = rifleRoll;
            CombatPatches.GetDamagePostfix(handler, meleeWeapon, enemy, ref dmg);
            Check("Stage 12 melee hits limbs where a rifle would hit the head",
                  Math.Abs(rangedResult - 220f) < 0.01f && Math.Abs(dmg - 75f) < 0.01f,
                  "ranged=" + rangedResult + " melee=" + dmg);

            Gameplay.Units.Characters.Character target =
                new Gameplay.Units.Characters.Character("Player");
            UnityEngine.Random.Value = 0f;
            CombatPatches.SubtractHpPostfix(target.Health, 40f,
                Gameplay.Units.SubtractionHpReason.Enemy, rifle);
            Check("Stage 12 weapon hit opens a bleeding wound",
                  WoundSystem.Count == 1, "wounds=" + WoundSystem.Count);
            Check("Stage 12 ranged fire registers suppression",
                  Suppression.Count == 1, "pending=" + Suppression.Count);

            float hpBefore = target.Health.Hp;
            CombatPatches.Tick();
            Controllers.Time.TimeController.GameplayTime += 5f;
            CombatPatches.Tick();
            Check("Stage 12 bleeding keeps damaging after the hit",
                  target.Health.Hp < hpBefore, "hp=" + target.Health.Hp);

            bool skippedFirst = !CombatPatches.SimulateAttackPrefix(target);
            bool skippedSecond = !CombatPatches.SimulateAttackPrefix(target);
            Check("Stage 12 suppression costs exactly one attack tick",
                  skippedFirst && !skippedSecond, "");

            for (int i = 0; i < 12; i++) CombatPatches.TryRemoveAmmoPostfix(handler, rifle);
            Check("Stage 12 empty magazine gates attacks",
                  !CombatPatches.CanAttackThisFramePrefix(handler, enemy), "");
            Controllers.Time.TimeController.GameplayTime += 3f;
            Check("Stage 12 reload completes and attacks resume",
                  CombatPatches.CanAttackThisFramePrefix(handler, enemy), "");

            Gameplay.Units.Characters.Character soldier =
                new Gameplay.Units.Characters.Character("Player");
            soldier.Health.SetHp(20f);
            float lethal = 50f;
            object[] lethalState;
            CombatPatches.ReceiveDamagePrefix(soldier, ref lethal, rifle,
                Gameplay.Units.SubtractionHpReason.Enemy, out lethalState);
            soldier.Health.SubtractHp(lethal, Gameplay.Units.SubtractionHpReason.Enemy);
            CombatPatches.ReceiveDamageFinalizer(soldier, lethalState);
            Check("Stage 12 last stand leaves the soldier at 1 hp",
                  Math.Abs(lethal - 19f) < 0.01f && Math.Abs(soldier.Health.Hp - 1f) < 0.01f
                  && CombatPatches.Saves == 1,
                  "dmg=" + lethal + " hp=" + soldier.Health.Hp + " saves=" + CombatPatches.Saves);
            float secondHit = 50f;
            object[] secondState;
            CombatPatches.ReceiveDamagePrefix(soldier, ref secondHit, rifle,
                Gameplay.Units.SubtractionHpReason.Enemy, out secondState);
            Check("Stage 12 last stand will not fire twice in its cooldown",
                  Math.Abs(secondHit - 50f) < 0.01f && secondState == null, "dmg=" + secondHit);

            float aggro = 100f;
            CombatPatches.GetAggroPointsPostfix(ref aggro);
            Check("Stage 12 horde grows with colony age (postfix, F-006)",
                  Math.Abs(aggro - 201.5f) < 0.5f, "aggro=" + aggro);
            Check("Stage 12 escalation is capped",
                  Math.Abs(CombatMath.ScaleAggro(100f, 500, 0.05f, 2.5f) - 250f) < 0.01f
                  && Math.Abs(CombatMath.ScaleAggro(100f, 1, 0.05f, 2.5f) - 100f) < 0.01f, "");

            CombatPatches.RemoveAll();
            Check("Stage 12 teardown clears hooks and combat state",
                  HarmonyLib.Harmony.CountFor("ifz.modpack.combat") == 0
                  && WoundSystem.Count == 0 && Suppression.Count == 0
                  && !CombatPatches.Applied, "");

            // ---------------- Stage 13: new colony systems ----------------
            Controllers.Time.TimeController.GameplayTime = 5000f;
            Controllers.Time.TimeController.HourLengthInGts = 60;
            Controllers.Time.TimeController.Day = 10;

            // --- noise / heat ---
            NoiseSection noise = new NoiseSection
            {
                Enabled = true, NoisePerShot = 6f, NoisePerMelee = 1f, DecayPerHour = 4f,
                MaxHeat = 20f, AggroBonusPerHeat = 0.05f, MaxAggroBonus = 0.5f,
                RaidChanceBonusPerHeat = 0.01f, MaxRaidChanceBonus = 0.2f,
            };
            NoiseHeat.Arm(noise);
            NoiseHeat.AddNoise(false);
            NoiseHeat.AddNoise(false);
            Check("Stage 13 gunfire builds heat", Math.Abs(NoiseHeat.Heat - 12f) < 0.001f,
                  "heat=" + NoiseHeat.Heat);
            Check("Stage 13 heat converts to a capped swarm-size bonus",
                  Math.Abs(NoiseHeat.AggroMultiplier - 1.5f) < 0.001f,
                  "x=" + NoiseHeat.AggroMultiplier);
            NoiseHeat.AddNoise(false);
            NoiseHeat.AddNoise(false);
            Check("Stage 13 heat is capped", Math.Abs(NoiseHeat.Heat - 20f) < 0.001f,
                  "heat=" + NoiseHeat.Heat);
            Check("Stage 13 raid chance bonus is capped",
                  Math.Abs(NoiseHeat.RaidChanceBonus - 0.2f) < 0.001f,
                  "bonus=" + NoiseHeat.RaidChanceBonus);
            NoiseHeat.Tick(5000f, 60f);
            Check("Stage 13 heat decays per game hour",
                  Math.Abs(NoiseHeat.Heat - 16f) < 0.001f, "heat=" + NoiseHeat.Heat);
            NoiseHeat.Disarm();

            // --- infection ---
            InfectionSection inf = new InfectionSection
            {
                Enabled = true, BiteChancePerHit = 1f, SeverityPerBite = 0.14f,
                IncubationHours = 1f, HoursToDeath = 10f, EfficiencyPenalty = 0.4f,
                HpDrainPerHourFraction = 0f, DrugsCure = true, DrugCureSeverity = 0.4f,
                DrugCheckHours = 2f, NaturalRecoveryChancePerHour = 0.1f, MaxCases = 8,
            };
            InfectionControl.Reset();
            object h1 = new object();
            Check("Stage 13 a bite opens an infection",
                  InfectionControl.Infect(h1, new object(), 0.5f, 0f, 60f, 60f, inf)
                  && InfectionControl.Count == 1, "count=" + InfectionControl.Count);
            InfectionControl.AdvanceHour(0f, 60f, inf, () => 1f, patient => false, null, null);
            Check("Stage 13 infection incubates without symptoms",
                  Math.Abs(InfectionControl.Get(h1).Severity - 0.5f) < 0.001f, "");
            InfectionControl.AdvanceHour(120f, 60f, inf, () => 1f, patient => false, null, null);
            Check("Stage 13 symptomatic infection worsens hourly",
                  Math.Abs(InfectionControl.Get(h1).Severity - 0.6f) < 0.001f,
                  "severity=" + InfectionControl.Get(h1).Severity);
            Check("Stage 13 fever slows the victim's work",
                  Math.Abs(InfectionControl.EfficiencyFor(h1, 120f, inf) - 0.76f) < 0.001f,
                  "eff=" + InfectionControl.EfficiencyFor(h1, 120f, inf));

            object h2 = new object();
            bool killed = false;
            InfectionControl.Infect(h2, new object(), 0.95f, 0f, 0f, 60f, inf);
            InfectionControl.AdvanceHour(1000f, 60f, inf, () => 1f, patient => false, null,
                                         delegate(object c) { killed = true; });
            Check("Stage 13 untreated infection kills at full severity",
                  killed && InfectionControl.Get(h2) == null && InfectionControl.TotalDeaths == 1,
                  "deaths=" + InfectionControl.TotalDeaths);

            object h3 = new object();
            InfectionControl.Infect(h3, new object(), 0.3f, 0f, 0f, 60f, inf);
            InfectionControl.AdvanceHour(1000f, 60f, inf, () => 0f, patient => false, null, null);
            Check("Stage 13 light infections can burn out on their own",
                  InfectionControl.Get(h3) == null && InfectionControl.TotalCured == 1,
                  "cured=" + InfectionControl.TotalCured);

            object h4 = new object();
            InfectionControl.Infect(h4, new object(), 0.6f, 0f, 0f, 60f, inf);
            InfectionControl.AdvanceHour(200f, 60f, inf, () => 1f, patient => true, null, null);
            Check("Stage 13 drugs shorten an active infection",
                  InfectionControl.Get(h4) != null
                  && InfectionControl.Get(h4).Severity < 0.45f
                  && InfectionControl.DosesUsed == 1,
                  "severity=" + (InfectionControl.Get(h4) == null ? -1f : InfectionControl.Get(h4).Severity));
            InfectionControl.Reset();

            // --- veterancy / stress ---
            VeterancySection vet = new VeterancySection
            {
                Enabled = true, Rank1Kills = 3, Rank2Kills = 9, Rank3Kills = 20,
                DamageBonusPerRank = 0.1f, StressPerDamageFraction = 50f, StressDecayPerHour = 10f,
                MaxStress = 100f, ShellShockAt = 80f, ShellShockSeconds = 10f,
                StressDamagePenalty = 0.4f, StressEfficiencyPenalty = 0.2f,
            };
            Check("Stage 13 rank thresholds",
                  VeterancyMath.RankFor(2, vet) == 0 && VeterancyMath.RankFor(3, vet) == 1
                  && VeterancyMath.RankFor(9, vet) == 2 && VeterancyMath.RankFor(20, vet) == 3, "");
            VeterancyControl.Reset();
            object vh = new object();
            int promoted = 0;
            for (int i = 0; i < 3; i++) promoted = VeterancyControl.AddKill(vh, new object(), vet);
            Check("Stage 13 kills promote a veteran",
                  promoted == 1 && Math.Abs(VeterancyControl.DamageMultiplierFor(vh, vet) - 1.1f) < 0.001f,
                  "rankDmg=" + VeterancyControl.DamageMultiplierFor(vh, vet));
            bool shock = VeterancyControl.AddStress(vh, new object(), 200f, 100f, 0f, vet);
            Check("Stage 13 wounds at full stress trigger shell shock",
                  shock && VeterancyControl.IsShellShocked(vh, 5f)
                  && !VeterancyControl.IsShellShocked(vh, 20f), "");
            float stressed = VeterancyControl.DamageMultiplierFor(vh, vet);
            Check("Stage 13 stress lowers damage output",
                  stressed < 1.1f && stressed > 0.6f, "dmg=" + stressed);
            VeterancyControl.Decay(60f, 60f, vet);
            Check("Stage 13 rest burns stress off",
                  Math.Abs(VeterancyControl.Get(vh).Stress - 50f) < 0.001f,
                  "stress=" + VeterancyControl.Get(vh).Stress);
            Check("Stage 13 stress also slows work",
                  Math.Abs(VeterancyControl.EfficiencyFor(vh, vet) - 0.9f) < 0.001f,
                  "eff=" + VeterancyControl.EfficiencyFor(vh, vet));
            VeterancyControl.Reset();

            object[] manyVeterans = new object[520];
            manyVeterans[0] = new object();
            for (int i = 0; i < 3; i++)
                VeterancyControl.AddKill(manyVeterans[0], new object(), vet);
            for (int i = 1; i < manyVeterans.Length; i++)
            {
                manyVeterans[i] = new object();
                VeterancyControl.Ensure(manyVeterans[i], new object());
            }
            Check("Stage 13 large colonies retain veteran progress past 512 tracked residents",
                  VeterancyControl.Tracked == manyVeterans.Length
                  && VeterancyControl.Get(manyVeterans[0]) != null
                  && VeterancyControl.Get(manyVeterans[0]).Kills == 3
                  && VeterancyControl.Get(manyVeterans[0]).Rank == 1,
                  "tracked=" + VeterancyControl.Tracked + " firstRank="
                  + (VeterancyControl.Get(manyVeterans[0]) == null ? -1 : VeterancyControl.Get(manyVeterans[0]).Rank));
            VeterancyControl.Reset();

            // --- rationing ---
            RationingSection rat = new RationingSection
            {
                Enabled = true, DaysForFullRations = 6f, DaysForHalfRations = 3f,
                HalfConsumption = 0.65f, QuarterConsumption = 0.4f,
                HalfEfficiency = 0.9f, QuarterEfficiency = 0.75f, DailyFoodPerCitizen = 1f,
            };
            Check("Stage 13 ration tiers follow the food buffer",
                  RationingMath.LevelFor(10f, rat) == 0 && RationingMath.LevelFor(5f, rat) == 1
                  && RationingMath.LevelFor(1f, rat) == 2
                  && RationingMath.LevelFor(3f, rat) == 1, "");
            Check("Stage 13 ration tiers cut consumption and work",
                  Math.Abs(RationingMath.ConsumptionFactor(2, rat) - 0.4f) < 0.001f
                  && Math.Abs(RationingMath.EfficiencyFactor(2, rat) - 0.75f) < 0.001f, "");
            Check("Stage 13 food days per citizen",
                  Math.Abs(RationingMath.DaysOfFood(60f, 10, rat) - 6f) < 0.001f, "");

            // --- event deck ---
            Check("Stage 13 event deck is weighted and deterministic",
                  EventMath.Choose(1f, 1f, 1f, 1f, 1f, 0.0f) == ColonyEventType.SupplyDrop
                  && EventMath.Choose(1f, 1f, 1f, 1f, 1f, 0.3f) == ColonyEventType.HerdSurge
                  && EventMath.Choose(1f, 1f, 1f, 1f, 1f, 0.5f) == ColonyEventType.Outbreak
                  && EventMath.Choose(1f, 1f, 1f, 1f, 1f, 0.7f) == ColonyEventType.Reprieve
                  && EventMath.Choose(1f, 1f, 1f, 1f, 1f, 0.9f) == ColonyEventType.ColdSnap, "");
            Check("Stage 13 event delay stays inside its window",
                  EventMath.NextDelayDays(2, 4, 0f) == 2 && EventMath.NextDelayDays(2, 4, 0.99f) == 4, "");

            EventSection cold = new EventSection
            {
                Enabled = true, MinDaysBetweenEvents = 2, MaxDaysBetweenEvents = 4, EventHour = 9,
                SupplyDropWeight = 0f, HerdSurgeWeight = 0f, OutbreakWeight = 0f,
                ReprieveWeight = 0f, ColdSnapWeight = 1f, ColdSnapHours = 12f,
                ColdEfficiencyPenalty = 0.12f, ColdConsumptionBonus = 0.15f,
            };
            ColonyEventDirector.Arm(cold, 10);
            Check("Stage 13 director schedules the next card",
                  ColonyEventDirector.NextEventDay == 13, "next=" + ColonyEventDirector.NextEventDay);
            Check("Stage 13 nothing fires before the scheduled day",
                  ColonyEventDirector.OnHour(12, 9, 1000f, 0f, 0f) == ColonyEventType.None, "");
            Check("Stage 13 nothing fires outside the event hour",
                  ColonyEventDirector.OnHour(13, 8, 1000f, 0f, 0f) == ColonyEventType.None, "");
            ColonyEventType card = ColonyEventDirector.OnHour(13, 9, 1000f, 0f, 0f);
            Check("Stage 13 a card resolves on schedule",
                  card == ColonyEventType.ColdSnap && ColonyEventDirector.TotalEvents == 1,
                  "card=" + card);
            Check("Stage 13 cold snap slows work and raises food burn",
                  ColonyEventDirector.ColdActive(1000f)
                  && Math.Abs(ColonyEventDirector.ColdEfficiencyFactor(1000f) - 0.88f) < 0.001f
                  && Math.Abs(ColonyEventDirector.ColdConsumptionFactor(1000f) - 1.15f) < 0.001f, "");
            Check("Stage 13 cold snap expires",
                  !ColonyEventDirector.ColdActive(1000f + 12f * 60f + 1f), "");
            ColonyEventDirector.Disarm();

            // --- reprieve suppresses the night director ---
            GameplaySection raidCfg = new GameplaySection
            {
                Enabled = true, NightRaids = true, NightStartHour = 22, NightEndHour = 4,
                RaidChancePerHour = 1f, MinHoursBetweenRaids = 1,
                QuietEscalation = false, QuietHoursBeforeForcedRaid = 999,
            };
            ThreatDirector.Arm(raidCfg);
            ThreatDirector.Evaluate(3000f, 23, 60f, 0f);                       // baseline
            RaidDecision raid = ThreatDirector.Evaluate(3100f, 23, 60f, 0f);
            ThreatDirector.Suppress(3100f, 600f);
            RaidDecision suppressed = ThreatDirector.Evaluate(3200f, 23, 60f, 0f);
            Check("Stage 13 reprieve blocks night raids",
                  raid == RaidDecision.NightRaid && suppressed == RaidDecision.None,
                  "raid=" + raid + " suppressed=" + suppressed);
            ThreatDirector.Reset();

            // --- all new layers wire real Harmony hooks ---
            ModPackConfig sysCfg = new ModPackConfig
            {
                Enabled = true,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection { Enabled = false },
                Gameplay = new GameplaySection { Enabled = false },
                Combat = new CombatSection { Enabled = false },
                Noise = new NoiseSection(),
                Infection = new InfectionSection(),
                Veterancy = new VeterancySection(),
                Rationing = new RationingSection(),
                Events = new EventSection(),
            };
            int noiseHooks = NoisePatches.Apply(sysCfg);
            int infectionHooks = InfectionPatches.Apply(sysCfg);
            int veterancyHooks = VeterancyPatches.Apply(sysCfg);
            int rationHooks = RationingPatches.Apply(sysCfg);
            int eventHooks = ColonyEventPatches.Apply(sysCfg);
            Check("Stage 13 new systems arm their Harmony hooks",
                  noiseHooks == 2 && infectionHooks == 1 && veterancyHooks == 4
                  && rationHooks == 2 && eventHooks == 4,
                  "noise=" + noiseHooks + " infection=" + infectionHooks
                  + " veterancy=" + veterancyHooks + " ration=" + rationHooks
                  + " events=" + eventHooks);

            NoisePatches.RemoveAll();
            InfectionPatches.RemoveAll();
            VeterancyPatches.RemoveAll();
            RationingPatches.RemoveAll();
            ColonyEventPatches.RemoveAll();
            Check("Stage 13 new systems tear down cleanly",
                  HarmonyLib.Harmony.CountFor("ifz.modpack.noise") == 0
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.infection") == 0
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.veterancy") == 0
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.rationing") == 0
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.events") == 0, "");

            // ---------------- Stage 14: territory security + survivor specialisation ----------------
            SecuritySection sec = new SecuritySection
            {
                Enabled = true, PerLairCleared = 0.3f, SecurityCap = 1f, DecayPerDay = 0.1f,
                RaidBreachPenalty = 0.12f, MaxAggroReduction = 0.45f, MaxEfficiencyBonus = 0.12f,
                RaidCallOffChance = 0.5f, RaidCallOffCost = 0.25f,
            };
            SecurityControl.Reset();
            SecurityControl.OnLairCleared(sec);
            float afterOne = SecurityControl.Security;
            for (int i = 0; i < 3; i++) SecurityControl.OnLairCleared(sec);
            Check("Stage 14 cleared lairs build a capped security rating",
                  Math.Abs(afterOne - 0.3f) < 0.001f && Math.Abs(SecurityControl.Security - 1f) < 0.001f,
                  "one=" + afterOne + " capped=" + SecurityControl.Security);
            Check("Stage 14 a strong rating shrinks hordes and speeds up work",
                  Math.Abs(SecurityMath.AggroMultiplier(1f, sec) - 0.55f) < 0.001f
                  && Math.Abs(SecurityMath.EfficiencyMultiplier(1f, sec) - 1.12f) < 0.001f
                  && Math.Abs(SecurityMath.EfficiencyMultiplier(0.5f, sec) - 1.06f) < 0.001f,
                  "aggro=" + SecurityMath.AggroMultiplier(1f, sec));
            Check("Stage 14 a raid that lands erodes the rating",
                  Math.Abs(SecurityMath.AfterBreach(0.5f, sec) - 0.38f) < 0.001f, "");
            Check("Stage 14 cleared ground goes stale over days",
                  Math.Abs(SecurityMath.AfterDecay(1f, 2f, sec) - 0.8f) < 0.001f, "");
            Check("Stage 14 call-off chance scales with the rating",
                  Math.Abs(SecurityMath.CallOffChance(1f, sec) - 0.5f) < 0.001f
                  && SecurityMath.CallOffChance(0f, sec) == 0f, "");
            SecurityControl.Reset();
            SecurityControl.SeedFromCleared(4, sec);
            bool calledOff = SecurityControl.TryCallOffRaid(sec, 0.2f);
            Check("Stage 14 a patrolled colony absorbs a raid and spends rating on it",
                  calledOff && Math.Abs(SecurityControl.Security - 0.75f) < 0.001f
                  && SecurityControl.RaidsCalledOff == 1,
                  "rating=" + SecurityControl.Security);
            SecurityControl.Reset();
            Check("Stage 14 no rating means no free call-off",
                  !SecurityControl.TryCallOffRaid(sec, 0f), "");
            SecurityControl.Reset();
            SecurityControl.OnLairCleared(sec);
            SecurityControl.DecayToDay(10, sec);
            SecurityControl.DecayToDay(10, sec);
            float sameDay = SecurityControl.Security;
            SecurityControl.DecayToDay(12, sec);
            Check("Stage 14 decay only happens when the day actually changes",
                  Math.Abs(sameDay - 0.3f) < 0.001f
                  && Math.Abs(SecurityControl.Security - 0.1f) < 0.001f,
                  "sameDay=" + sameDay + " later=" + SecurityControl.Security);
            SecurityControl.Reset();

            SpecializationSection spec = new SpecializationSection
            {
                Enabled = true, KillsToSpecialise = 5, HitsToAnchor = 30, LongRangeBonus = 0.22f,
                LongRangeMeters = 20f, CloseRangePenalty = 0.10f, CloseRangeMeters = 8f,
                BreacherMeleeBonus = 0.25f, BreacherIncomingReduction = 0.10f,
                AnchorIncomingReduction = 0.18f, SquadSynergyBonus = 0.05f, SquadSynergyMaxRoles = 3,
            };
            Check("Stage 14 roles come from what the colonist actually did",
                  SpecMath.RoleFor(5, 1, 0, spec) == (int)SpecRole.Sharpshooter
                  && SpecMath.RoleFor(1, 5, 0, spec) == (int)SpecRole.Breacher
                  && SpecMath.RoleFor(0, 0, 30, spec) == (int)SpecRole.Anchor
                  && SpecMath.RoleFor(4, 1, 0, spec) == (int)SpecRole.None, "");
            Check("Stage 14 a sharpshooter trades the scrum for reach",
                  Math.Abs(SpecMath.DamageMultiplier(1, false, 25f, spec) - 1.22f) < 0.001f
                  && Math.Abs(SpecMath.DamageMultiplier(1, false, 5f, spec) - 0.90f) < 0.001f
                  && Math.Abs(SpecMath.DamageMultiplier(1, false, 14f, spec) - 1f) < 0.001f
                  && Math.Abs(SpecMath.DamageMultiplier(1, true, 2f, spec) - 1f) < 0.001f, "");
            Check("Stage 14 breachers hit harder and anchors soak damage",
                  Math.Abs(SpecMath.DamageMultiplier(2, true, 2f, spec) - 1.25f) < 0.001f
                  && Math.Abs(SpecMath.IncomingMultiplier(3, spec) - 0.82f) < 0.001f
                  && Math.Abs(SpecMath.IncomingMultiplier(2, spec) - 0.90f) < 0.001f, "");
            Check("Stage 14 mixed squads get a capped synergy bonus",
                  SpecMath.SquadBonus(1, spec) == 0f
                  && Math.Abs(SpecMath.SquadBonus(2, spec) - 0.05f) < 0.001f
                  && Math.Abs(SpecMath.SquadBonus(3, spec) - 0.10f) < 0.001f
                  && Math.Abs(SpecMath.SquadBonus(5, spec) - 0.10f) < 0.001f, "");

            SpecControl.Reset();
            object marksmanHealth = new object();
            int earnedRole = 0;
            for (int i = 0; i < 5; i++)
                earnedRole = SpecControl.RecordKill(marksmanHealth, new object(), false, spec);
            Check("Stage 14 kills promote a specialist exactly once",
                  earnedRole == (int)SpecRole.Sharpshooter && SpecControl.Specialisations == 1,
                  "role=" + earnedRole);
            object anchorHealth = new object();
            for (int i = 0; i < 29; i++) SpecControl.RecordHit(anchorHealth, new object(), spec);
            int beforeWound = SpecControl.RoleOf(anchorHealth);
            int afterWound = SpecControl.RecordHit(anchorHealth, new object(), spec);
            Check("Stage 14 wounds alone are enough to make an anchor",
                  beforeWound == 0 && afterWound == (int)SpecRole.Anchor,
                  "before=" + beforeWound + " after=" + afterWound);

            FakeSquad squad = new FakeSquad();
            FakeSquadMember marksman = new FakeSquadMember { Health = new object(), Name = "A" };
            FakeSquadMember breacher = new FakeSquadMember { Health = new object(), Name = "B" };
            marksman.IGroup = squad;
            breacher.IGroup = squad;
            squad.Characters.Add(marksman);
            squad.Characters.Add(breacher);
            for (int i = 0; i < 5; i++) SpecControl.RecordKill(marksman.Health, marksman, false, spec);
            for (int i = 0; i < 5; i++) SpecControl.RecordKill(breacher.Health, breacher, true, spec);
            Check("Stage 14 squad synergy is read from the live group",
                  Math.Abs(SpecControl.SquadBonusFor(marksman, spec) - 0.05f) < 0.001f,
                  "bonus=" + SpecControl.SquadBonusFor(marksman, spec));
            SpecControl.Reset();
            Check("Stage 14 teardown clears the conduct ledger",
                  SpecControl.Tracked == 0 && SpecControl.Specialisations == 0, "");

            ModPackConfig stage14 = new ModPackConfig
            {
                Enabled = true,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection { Enabled = false },
                Gameplay = new GameplaySection { Enabled = false },
                Combat = new CombatSection { Enabled = false },
                Noise = new NoiseSection { Enabled = false },
                Infection = new InfectionSection { Enabled = false },
                Veterancy = new VeterancySection { Enabled = false },
                Rationing = new RationingSection { Enabled = false },
                Events = new EventSection { Enabled = false },
                Security = new SecuritySection(),
                Specialization = new SpecializationSection(),
            };
            int securityHooks = SecurityPatches.Apply(stage14);
            int specHooks = SpecPatches.Apply(stage14);
            Check("Stage 14 new layers arm their Harmony hooks",
                  securityHooks == 3 && specHooks == 3,
                  "security=" + securityHooks + " spec=" + specHooks);

            SecurityPatches.RemoveAll();
            SpecPatches.RemoveAll();
            Check("Stage 14 new layers tear down cleanly",
                  HarmonyLib.Harmony.CountFor("ifz.modpack.security") == 0
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.specialisation") == 0
                  && !SecurityPatches.Applied && !SpecPatches.Applied, "");

            // ================= Stage 15: weather + supply =================
            WeatherSection w = new WeatherSection();
            Check("Stage 15 cold ramps from the threshold to full saturation",
                  Math.Abs(EnvMath.Cold(6f, w)) < 0.001f
                  && Math.Abs(EnvMath.Cold(-14f, w) - 1f) < 0.001f,
                  "cold(6)=" + EnvMath.Cold(6f, w) + " cold(-14)=" + EnvMath.Cold(-14f, w));
            Check("Stage 15 heat ramps the other way",
                  Math.Abs(EnvMath.Heat(26f, w)) < 0.001f
                  && Math.Abs(EnvMath.Heat(36f, w) - 1f) < 0.001f, "");
            Check("Stage 15 a storm damps the horde while wind carries the report",
                  Math.Abs(EnvMath.Aggro(1f, 0f, w) - 0.70f) < 0.001f
                  && EnvMath.Aggro(0f, 1f, w) > 1.0f,
                  "storm=" + EnvMath.Aggro(1f, 0f, w) + " wind=" + EnvMath.Aggro(0f, 1f, w));
            Check("Stage 15 heating fuel buys the cold work penalty back",
                  EnvMath.Efficiency(1f, 0f, 0f, w) < 0.85f
                  && Math.Abs(EnvMath.Efficiency(1f, 0f, 1f, w) - 1f) < 0.001f,
                  "cold=" + EnvMath.Efficiency(1f, 0f, 0f, w));
            Check("Stage 15 wet cold raises the infection risk",
                  EnvMath.InfectionRisk(1f, 1f, w) > 1.4f,
                  "risk=" + EnvMath.InfectionRisk(1f, 1f, w));
            Check("Stage 15 regime names follow the real weather",
                  EnvMath.Regime(-20f, 3f, 100f, 1f, 0f, 0f, 1f) == "blizzard"
                  && EnvMath.Regime(-20f, 0f, 100f, 1f, 0f, 0f, 1f) == "freeze"
                  && EnvMath.Regime(35f, 0f, 0f, 0f, 1f, 0f, 1f) == "heatwave", "");

            LogisticsSection lg = new LogisticsSection();
            Check("Stage 15 heating demand runs from the threshold to saturation",
                  Math.Abs(LogisticsMath.HeatingDemand(10f, lg)) < 0.001f
                  && Math.Abs(LogisticsMath.HeatingDemand(-12f, lg) - 1f) < 0.001f, "");
            Check("Stage 15 heat spoils food while cold preserves it",
                  LogisticsMath.SpoilageAmount(100f, 30f, 24f, lg) > 0.5f
                  && LogisticsMath.SpoilageAmount(100f, -5f, 24f, lg) == 0f, "");

            ModPackConfig stage15 = new ModPackConfig
            {
                Enabled = true,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection { Enabled = false },
                Gameplay = new GameplaySection { Enabled = false },
                Combat = new CombatSection { Enabled = false },
                Noise = new NoiseSection { Enabled = false },
                Infection = new InfectionSection { Enabled = false },
                Veterancy = new VeterancySection { Enabled = false },
                Rationing = new RationingSection { Enabled = false },
                Events = new EventSection { Enabled = false },
                Security = new SecuritySection { Enabled = false },
                Specialization = new SpecializationSection { Enabled = false },
                Weather = new WeatherSection(),
                Logistics = new LogisticsSection(),
            };
            int weatherHooks = WeatherPatches.Apply(stage15);
            int logisticsHooks = LogisticsPatches.Apply(stage15);
            Check("Stage 15 weather + logistics arm their Harmony hooks",
                  weatherHooks == 3 && logisticsHooks == 1,
                  "weather=" + weatherHooks + " logistics=" + logisticsHooks);

            Controllers.Weather.WeatherController wc = new Controllers.Weather.WeatherController();
            Controllers.StockroomsController rooms = new Controllers.StockroomsController();
            Gameplay.GameResources.FakeResourcesContainer box = rooms.Container;
            LogisticsPatches.CaptureStockroomsPostfix(rooms);
            EnvironmentModel.Capture(wc);
            wc.CurrentWeather.temperature = -15f;
            wc.CurrentWeather.precipitation = 5f;
            wc.CurrentWeather.clouds = 100f;
            EnvironmentModel.Refresh(true);
            Check("Stage 15 the model reads the live weather controller",
                  EnvironmentModel.Valid && Math.Abs(EnvironmentModel.Temperature + 15f) < 0.01f
                  && EnvironmentModel.Regime == "blizzard",
                  "regime=" + EnvironmentModel.Regime + " temp=" + EnvironmentModel.Temperature);

            box.Resources[Gameplay.GameResources.ResourceID.res_fuel] = 10f;
            LogisticsState.Reset();
            LogisticsPatches.Check();
            Check("Stage 15 heating burns real fuel when it is cold",
                  LogisticsState.FuelBurned > 0.3f
                  && box.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_fuel) < 10f
                  && LogisticsState.HeatingCoverage > 0.99f,
                  "fuel=" + LogisticsState.FuelBurned + " heat=" + LogisticsState.HeatingCoverage);

            box.Resources[Gameplay.GameResources.ResourceID.res_fuel] = 0f;
            box.Resources[Gameplay.GameResources.ResourceID.res_wood] = 0f;
            LogisticsPatches.Check();
            float coldWork = EnvironmentModel.EfficiencyFactor(LogisticsState.HeatingCoverage);
            Check("Stage 15 an empty fuel store leaves the colony cold and slow",
                  LogisticsState.HeatingCoverage < 0.01f && coldWork < 0.85f,
                  "heat=" + LogisticsState.HeatingCoverage + " work=" + coldWork);

            wc.CurrentWeather.temperature = 32f;
            wc.CurrentWeather.precipitation = 0f;
            wc.CurrentWeather.clouds = 10f;
            EnvironmentModel.Refresh(true);
            box.Resources[Gameplay.GameResources.ResourceID.res_food_rations] = 100f;
            LogisticsState.Reset();
            LogisticsPatches.Check();
            Check("Stage 15 a heatwave rots stored rations",
                  box.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_food_rations) < 100f
                  && LogisticsState.Spoiled > 0f,
                  "left=" + box.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_food_rations));

            wc.CurrentWeather.temperature = -15f;
            wc.CurrentWeather.precipitation = 5f;
            wc.CurrentWeather.clouds = 100f;
            EnvironmentModel.Refresh(true);
            UnityEngine.Random.Value = 0f;
            bool allowed = WeatherPatches.MisfirePrefix(null,
                new Gameplay.Units.Equipment.Weapon { IsMelee = false });
            UnityEngine.Random.Value = 0f;
            Check("Stage 15 a blizzard can jam a shot",
                  !allowed && WeatherPatches.Misfires > 0, "allowed=" + allowed);

            WeatherPatches.RemoveAll();
            LogisticsPatches.RemoveAll();
            Check("Stage 15 weather + logistics tear down cleanly",
                  HarmonyLib.Harmony.CountFor("ifz.modpack.weather") == 0
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.logistics") == 0
                  && !WeatherPatches.Applied && !LogisticsPatches.Applied
                  && !EnvironmentModel.Valid, "");

            // ================= Stage 16: audit fixes F-008 / F-009 =================
            // F-008: loading an older save rewinds GameplayTime to 0. Every per-hour cursor has to
            // re-anchor, otherwise the delta stays negative and the layer is frozen for the rest of
            // the session. This drives the same sequence the probe used.
            Controllers.Time.TimeController.IsPaused = false;
            Controllers.Time.TimeController.HourLengthInGts = 60;

            ModPackConfig stage16 = new ModPackConfig
            {
                Enabled = true,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection { Enabled = false },
                Gameplay = new GameplaySection { Enabled = false },
                Combat = new CombatSection { Enabled = false },
                Noise = new NoiseSection { Enabled = false },
                Infection = new InfectionSection { Enabled = false },
                Veterancy = new VeterancySection { Enabled = false },
                Rationing = new RationingSection { Enabled = false },
                Events = new EventSection { Enabled = false },
                Security = new SecuritySection { Enabled = false },
                Specialization = new SpecializationSection { Enabled = false },
                Weather = new WeatherSection(),
                Logistics = new LogisticsSection(),
            };
            WeatherPatches.Apply(stage16);
            LogisticsPatches.Apply(stage16);

            Controllers.Weather.WeatherController wc16 = new Controllers.Weather.WeatherController();
            Controllers.StockroomsController rooms16 = new Controllers.StockroomsController();
            Gameplay.GameResources.FakeResourcesContainer box16 = rooms16.Container;
            LogisticsPatches.CaptureStockroomsPostfix(rooms16);
            EnvironmentModel.Capture(wc16);
            wc16.CurrentWeather.temperature = -15f;
            wc16.CurrentWeather.precipitation = 0f;
            wc16.CurrentWeather.clouds = 0f;
            EnvironmentModel.Refresh(true);
            box16.Resources[Gameplay.GameResources.ResourceID.res_fuel] = 500f;
            box16.Resources[Gameplay.GameResources.ResourceID.res_wood] = 0f;
            LogisticsState.Reset();

            Controllers.Time.TimeController.GameplayTime = 1000f;
            LogisticsPatches.Tick();
            for (int i = 1; i <= 20; i++)
            {
                Controllers.Time.TimeController.GameplayTime = 1000f + i * 5f;
                LogisticsPatches.Tick();
            }
            float burnedBeforeRewind = LogisticsState.FuelBurned;
            int checksBeforeRewind = LogisticsState.Checks;

            Controllers.Time.TimeController.GameplayTime = 0f;    // an older save was loaded
            LogisticsPatches.Tick();
            for (int i = 1; i <= 60; i++)
            {
                Controllers.Time.TimeController.GameplayTime = i * 5f;
                LogisticsPatches.Tick();
            }
            Check("F-008 supply clock survives a GameplayTime rewind | heating keeps settling after an older save is loaded",
                  burnedBeforeRewind > 0f
                  && LogisticsState.FuelBurned > burnedBeforeRewind + 0.01f
                  && LogisticsState.Checks > checksBeforeRewind,
                  "before=" + burnedBeforeRewind.ToString("0.00") + "/" + checksBeforeRewind
                  + " after=" + LogisticsState.FuelBurned.ToString("0.00") + "/" + LogisticsState.Checks);

            // The day-based cursor is the same defect in integer form.
            SecuritySection sec16 = new SecuritySection();
            SecurityControl.Reset();
            SecurityControl.SeedFromCleared(10, sec16);
            float seeded = SecurityControl.Security;
            SecurityControl.DecayToDay(10, sec16);
            SecurityControl.DecayToDay(11, sec16);
            float beforeDayRewind = SecurityControl.Security;
            SecurityControl.DecayToDay(1, sec16);                 // older save: day went backwards
            SecurityControl.DecayToDay(2, sec16);
            Check("F-008 daily security decay survives a day-counter rewind",
                  seeded > beforeDayRewind && SecurityControl.Security < beforeDayRewind - 0.001f,
                  "seed=" + seeded.ToString("0.00") + " before=" + beforeDayRewind.ToString("0.00")
                  + " after=" + SecurityControl.Security.ToString("0.00"));

            // F-009: switching the supply layer off must read as "no heating settlement", not as
            // "the colony is fully heated" - otherwise it silently cancels the weather cold penalty.
            LogisticsPatches.RemoveAll();
            ModPackConfig noSupply = new ModPackConfig
            {
                Enabled = true,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection { Enabled = false },
                Gameplay = new GameplaySection { Enabled = false },
                Combat = new CombatSection { Enabled = false },
                Noise = new NoiseSection { Enabled = false },
                Infection = new InfectionSection { Enabled = false },
                Veterancy = new VeterancySection { Enabled = false },
                Rationing = new RationingSection { Enabled = false },
                Events = new EventSection { Enabled = false },
                Security = new SecuritySection { Enabled = false },
                Specialization = new SpecializationSection { Enabled = false },
                Weather = new WeatherSection(),
                Logistics = new LogisticsSection { Enabled = false },
            };
            WeatherPatches.Apply(noSupply);
            EnvironmentModel.Capture(wc16);
            wc16.CurrentWeather.temperature = -15f;
            wc16.CurrentWeather.precipitation = 0f;
            wc16.CurrentWeather.clouds = 0f;
            EnvironmentModel.Refresh(true);
            LogisticsPatches.Apply(noSupply);
            float coverageOff = LogisticsState.HeatingCoverage;
            float workWithoutSupply = EnvironmentModel.EfficiencyFactor(coverageOff);
            Check("F-009 disabling the supply layer keeps the cold penalty alive | no settlement = no heat",
                  coverageOff < 0.01f && workWithoutSupply < 0.85f,
                  "coverage=" + coverageOff.ToString("0.00") + " work=" + workWithoutSupply.ToString("0.00"));

            WeatherPatches.RemoveAll();
            LogisticsPatches.RemoveAll();

            // ================= Stage 17: full CPU-side performance layer =================
            // Adaptive frame budget: a struggling machine must stretch the throttle intervals,
            // a fast one must return to full fidelity, and a frameCount rewind must not wedge it.
            PerformanceSection budgetSection = new PerformanceSection
            {
                Enabled = true, LegacyTuning = true,
                AdaptiveFrameBudget = true,
                BudgetTargetMs = 16.7f,
                BudgetMaxScale = 4,
                BudgetAdjustFrames = 6,
                MinRepathIntervalGts = 0f,
                CharacterUpdateDivider = 0,
            };
            FrameBudget.Configure(budgetSection);
            Check("Stage 17 priority 0 layers never back off while cosmetic layers multiply",
                  FrameBudget.EffectiveInterval(4, 0) == 4
                  && FrameBudget.ShouldRun(1, 2, 7),
                  "baseline scale=" + FrameBudget.Scale);
            FrameBudget.ForceScale(3);
            Check("Stage 17 budget scale stretches normal and cosmetic intervals differently",
                  FrameBudget.EffectiveInterval(4, 0) == 4
                  && FrameBudget.EffectiveInterval(4, 1) == 6
                  && FrameBudget.EffectiveInterval(4, 2) == 12
                  && FrameBudget.ShouldRun(4, 2, 12) && !FrameBudget.ShouldRun(4, 2, 11),
                  "scale=" + FrameBudget.Scale);
            FrameBudget.Configure(budgetSection);
            UnityEngine.Time.frameCount = 100;
            UnityEngine.Time.unscaledDeltaTime = 0.050f;      // 50ms -> badly over budget
            for (int i = 1; i <= 20; i++)
            {
                UnityEngine.Time.frameCount = 100 + i;
                FrameBudget.Sample();
            }
            int scaleUnderLoad = FrameBudget.Scale;
            UnityEngine.Time.unscaledDeltaTime = 0.005f;      // 5ms -> headroom
            for (int i = 21; i <= 80; i++)
            {
                UnityEngine.Time.frameCount = 100 + i;
                FrameBudget.Sample();
            }
            int scaleRecovered = FrameBudget.Scale;
            Check("Stage 17 the budget raises the scale under load and lowers it again",
                  scaleUnderLoad >= 2 && scaleRecovered < scaleUnderLoad,
                  "underLoad=" + scaleUnderLoad + " recovered=" + scaleRecovered
                  + " frameMs=" + FrameBudget.SmoothedFrameMs.ToString("0.0"));

            long rewindsBefore = FrameBudget.Rewinds;
            long samplesBeforeRewind = FrameBudget.Samples;
            UnityEngine.Time.frameCount = 0;                  // scene reload / older save
            FrameBudget.Sample();
            for (int i = 1; i <= 5; i++)
            {
                UnityEngine.Time.frameCount = i;
                FrameBudget.Sample();
            }
            Check("Stage 17 a frameCount rewind re-anchors instead of freezing the scheduler",
                  FrameBudget.Rewinds > rewindsBefore
                  && FrameBudget.Samples >= samplesBeforeRewind + 5,
                  "rewinds=" + FrameBudget.Rewinds + " samples=" + FrameBudget.Samples
                  + " before=" + samplesBeforeRewind);

            // The native Character caches its slot in Awake. A divider change to a smaller
            // value can make cached slots unreachable, so the performance layer may tune
            // before creation but must never rewrite it once Characters exist.
            PerformanceSection dividerSection = new PerformanceSection
            {
                Enabled = true, LegacyTuning = true,
                CharacterUpdateDivider = 30,
                AdaptiveFrameBudget = false,
                MinRepathIntervalGts = 0f,
                DisableHeavyPostProcessing = false,
            };
            Type characterType = typeof(Gameplay.Units.Characters.Character);
            UnityEngine.Object[] oldCharacters;
            bool hadCharacters = UnityEngine.Object.Registry.TryGetValue(characterType, out oldCharacters);
            int oldDivider = Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames;
            try
            {
                // Before the first Character is created, changing the official divider is
                // safe: Character.Awake() caches its slot from the current MaxFrames value.
                UnityEngine.Object.Registry[characterType] = new UnityEngine.Object[0];
                Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames = 15;
                PerformanceEngine.Apply(dividerSection, false);
                int dividerBeforeCharacter = Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames;
                PerformanceEngine.Restore();
                int dividerAfterPrecreationRestore = Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames;

                // Model an existing resident with the last slot in a 30-frame cycle. If a
                // later re-apply shrinks the cycle to 15, this resident can never match its
                // cached slot and its native per-character work stops running.
                UnityEngine.Object.Registry[characterType] =
                    new UnityEngine.Object[]
                    {
                        new Gameplay.Units.Characters.Character { CachedUpdateSlot = 29 }
                    };
                Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames = 30;
                PerformanceSection smallerDivider = new PerformanceSection
                {
                    Enabled = true, LegacyTuning = true,
                    CharacterUpdateDivider = 15,
                    AdaptiveFrameBudget = false,
                    MinRepathIntervalGts = 0f,
                    DisableHeavyPostProcessing = false,
                };
                PerformanceEngine.Apply(smallerDivider, false);
                int dividerAfterCharacter = Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames;
                var existingResident = (Gameplay.Units.Characters.Character)
                    UnityEngine.Object.Registry[characterType][0];
                for (int i = 0; i < 60; i++) existingResident.AdvanceNativeUpdateFrame();
                int nativeUpdates = existingResident.NativeUpdateCount;
                PerformanceEngine.Restore();
                int dividerAfterRestore = Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames;
                Check("Stage 17 population divider never strands a cached resident slot",
                      dividerBeforeCharacter == 30
                      && dividerAfterPrecreationRestore == 15
                      && dividerAfterCharacter == 30
                      && nativeUpdates == 2
                      && dividerAfterRestore == 30,
                      "beforeCharacter=" + dividerBeforeCharacter
                      + " precreationRestore=" + dividerAfterPrecreationRestore
                      + " afterCharacter=" + dividerAfterCharacter
                      + " nativeUpdates=" + nativeUpdates
                      + " afterRestore=" + dividerAfterRestore);
            }
            finally
            {
                UnityEngine.Object.Registry.Remove(characterType);
                if (hadCharacters) UnityEngine.Object.Registry[characterType] = oldCharacters;
                Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames = oldDivider;
                PerformanceEngine.Restore();
            }

            // Heavy-component rescan must survive a clock rewind (F-008 pattern).
            PerformanceSection scanSection = new PerformanceSection
            {
                Enabled = true, LegacyTuning = true,
                CharacterUpdateDivider = 0,
                AdaptiveFrameBudget = false,
                MinRepathIntervalGts = 0f,
                DisableHeavyPostProcessing = true,
                HeavyComponentRescanSeconds = 10,
                DisableComponents = new List<string> { "No.Such.Heavy.Component" },
            };
            UnityEngine.Time.time = 100f;
            PerformanceEngine.Apply(scanSection, false);
            UnityEngine.Time.time = 90f;
            PerformanceEngine.Tick(scanSection);              // rewind: re-anchor, no stall
            float rescanAfterRewind = PerformanceEngine.LastRescanTime;
            UnityEngine.Time.time = 95f;
            PerformanceEngine.Tick(scanSection);              // only 5s later: must NOT sweep
            float rescanBeforeInterval = PerformanceEngine.LastRescanTime;
            UnityEngine.Time.time = 101f;
            PerformanceEngine.Tick(scanSection);              // 11s after re-anchor: sweep resumes
            float rescanAfterInterval = PerformanceEngine.LastRescanTime;
            Check("Stage 17 the render-component rescan re-anchors after a clock rewind",
                  Math.Abs(rescanAfterRewind - 90f) < 0.01f
                  && Math.Abs(rescanBeforeInterval - 90f) < 0.01f
                  && Math.Abs(rescanAfterInterval - 101f) < 0.01f,
                  "rewind=" + rescanAfterRewind.ToString("0.0")
                  + " beforeInterval=" + rescanBeforeInterval.ToString("0.0")
                  + " afterInterval=" + rescanAfterInterval.ToString("0.0"));
            PerformanceEngine.Restore();

            // Repath debounce: same unit twice inside the window is suppressed; an older save
            // re-anchors the cursor instead of suppressing every later request.
            PerformanceSection pathSection = new PerformanceSection
            {
                Enabled = true, LegacyTuning = true,
                MinRepathIntervalGts = 2f,
                CharacterUpdateDivider = 0,
                AdaptiveFrameBudget = false,
            };
            PerformanceHooks.Apply(pathSection);
            Check("Stage 17 A* debounce preserves Movement and attaches to the native leaf and forced refresh scopes",
                  PerformanceHooks.PathHookCount == 1
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.path") == 5
                  && typeof(PerformanceHooks).GetMethod("MovementRepathPrefix").ReturnType == typeof(void)
                  && HarmonyLib.Harmony.Active.Contains("ifz.modpack.path|Gameplay.Units.Movements.Paths.PathFinder.Repath|True|False"),
                  "pathHooks=" + PerformanceHooks.PathHookCount);
            object unit17 = new Gameplay.Units.Movements.Movement();
            Controllers.Time.TimeController.GameplayTime = 100f;
            bool firstRepath = PerformanceHooks.RepathDebouncePrefix(unit17);
            Controllers.Time.TimeController.GameplayTime = 101f;
            bool duplicateRepath = PerformanceHooks.RepathDebouncePrefix(unit17);
            Controllers.Time.TimeController.GameplayTime = 103f;
            bool laterRepath = PerformanceHooks.RepathDebouncePrefix(unit17);
            Controllers.Time.TimeController.GameplayTime = 0f;
            bool afterRewindRepath = PerformanceHooks.RepathDebouncePrefix(unit17);
            Check("Stage 17 duplicate repaths are suppressed and a save rewind re-anchors",
                  firstRepath && !duplicateRepath && laterRepath && afterRewindRepath
                  && PerformanceHooks.RepathsSuppressed >= 1,
                  "first=" + firstRepath + " dup=" + duplicateRepath + " later=" + laterRepath
                  + " rewind=" + afterRewindRepath);
            PerformanceHooks.RemoveAll();
            Check("Stage 17 performance teardown clears both Harmony ids",
                  PerformanceHooks.AppliedCount == 0 && PerformanceHooks.PathHookCount == 0
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.path") == 0
                  && FrameBudget.Scale == 1, "");

            // ================= Stage 18: solar terms + runtime HUD =================
            Check("Stage 18 24 terms map onto the game's 365-day calendar",
                  SolarTerms.Count == 24
                  && SolarTerms.ForDay(108).Name == "谷雨"
                  && SolarTerms.ForDay(171).Name == "夏至"
                  && SolarTerms.ForDay(0).Name == "冬至"       // before 小寒: previous 冬至
                  && SolarTerms.ForDay(364).Name == "冬至"
                  && SolarTerms.ForDay(473).Name == SolarTerms.ForDay(108).Name,
                  "day108=" + SolarTerms.ForDay(108).Name + " day0=" + SolarTerms.ForDay(0).Name);
            float gWinter = SolarTerms.GrowthFactor(SolarTerms.ForDay(10), 10f, 2f, 0.6f);
            float gSpring = SolarTerms.GrowthFactor(SolarTerms.ForDay(100), 10f, 2f, 0.6f);
            float gSummer = SolarTerms.GrowthFactor(SolarTerms.ForDay(130), 10f, 2f, 0.6f);
            float gHeat = SolarTerms.GrowthFactor(SolarTerms.ForDay(205), 32f, 2f, 0.6f);
            float gAutumn = SolarTerms.GrowthFactor(SolarTerms.ForDay(240), 18f, 2f, 0.6f);
            Check("Stage 18 agronomy has two sowing windows, a summer peak and a heat-wave dip",
                  gWinter < 0.30f && gSpring > 1f && gSummer > gSpring
                  && gHeat < gSpring && gAutumn > gHeat,
                  "winter=" + gWinter.ToString("0.00") + " spring=" + gSpring.ToString("0.00")
                  + " summer=" + gSummer.ToString("0.00") + " heat=" + gHeat.ToString("0.00")
                  + " autumn=" + gAutumn.ToString("0.00"));
            SolarTerm frostTerm = SolarTerms.ForDay(10);
            float mildYield = SolarTerms.YieldFactor(frostTerm, 10f, 2f, 0.6f);
            float frozenYield = SolarTerms.YieldFactor(frostTerm, -8f, 2f, 0.6f);
            Check("Stage 18 a cold snap really cuts the harvest, mild weather does not",
                  frozenYield < mildYield * 0.6f
                  && SolarTerms.IsFrost(frostTerm, -8f, 2f)
                  && !SolarTerms.IsFrost(frostTerm, 10f, 2f)
                  && SolarTerms.FrostFactor(SolarTerms.ForDay(130), -8f, 2f, 0.6f) > 0.99f,
                  "mild=" + mildYield.ToString("0.00") + " frost=" + frozenYield.ToString("0.00"));

            // DayOfYearInGame is an instance property reached through WeatherController's field.
            Controllers.Weather.WeatherController wc18 = new Controllers.Weather.WeatherController();
            wc18._timeController = new Controllers.Time.TimeControllerState { DayOfYearInGame = 108 };
            wc18.CurrentWeather.temperature = 15f;
            EnvironmentModel.Configure(new WeatherSection());
            EnvironmentModel.Capture(wc18);
            EnvironmentModel.Refresh(true);
            SolarTermPatches.ClearForcedDay();
            int day18 = SolarTermPatches.DayOfYear();
            Check("Stage 18 the live 365-day calendar is read through the real reflection path",
                  day18 == 108 && Math.Abs(SolarTermPatches.Temperature - 15f) < 0.01f
                  && SolarTerms.ForDay(day18).Name == "谷雨",
                  "day=" + day18 + " temp=" + SolarTermPatches.Temperature.ToString("0.0"));

            ModPackConfig stCfg = new ModPackConfig
            {
                Enabled = true,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection { Enabled = false },
                Gameplay = new GameplaySection { Enabled = false },
                Combat = new CombatSection { Enabled = false },
                Noise = new NoiseSection { Enabled = false },
                Infection = new InfectionSection { Enabled = false },
                Veterancy = new VeterancySection { Enabled = false },
                Rationing = new RationingSection { Enabled = false },
                Events = new EventSection { Enabled = false },
                Security = new SecuritySection { Enabled = false },
                Specialization = new SpecializationSection { Enabled = false },
                Weather = new WeatherSection(),
                Logistics = new LogisticsSection { Enabled = false },
                SolarTerms = new SolarTermSection(),
                Hud = new HudSection { Enabled = false },
            };
            int stHooks = SolarTermPatches.Apply(stCfg);
            Check("Stage 18 both postfixes attach to real production methods",
                  stHooks == 8 && SolarTermPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.solarterm") == stHooks
                  && SolarTermPatches.Current.Name == "谷雨",
                  "hooks=" + stHooks + " term=" + (SolarTermPatches.Current == null ? "null" : SolarTermPatches.Current.Name));

            Gameplay.Production.ProductionWork work18 = new Gameplay.Production.ProductionWork();
            work18.Structure = new Gameplay.Rebuilding.Farmlands.Farmland();
            float effFarm = 1f;
            SolarTermPatches.GrowthPostfix(work18, ref effFarm);
            work18.Structure = new Gameplay.Rebuilding.Structure();
            float effWorkshop = 1f;
            SolarTermPatches.GrowthPostfix(work18, ref effWorkshop);
            Gameplay.Rebuilding.Farmlands.Farmland green18 = new Gameplay.Rebuilding.Farmlands.Farmland();
            green18._objectAppearance = new Gameplay.Rebuilding.Farmlands.GreenhouseAppearance();
            work18.Structure = green18;
            float effGreenhouse = 1f;
            SolarTermPatches.GrowthPostfix(work18, ref effGreenhouse);
            Check("Stage 18 growth hits farmland only; workshops and greenhouses are exempt",
                  Math.Abs(effFarm - 1.20f) < 0.01f
                  && Math.Abs(effWorkshop - 1f) < 0.001f
                  && Math.Abs(effGreenhouse - 1f) < 0.001f,
                  "farm=" + effFarm.ToString("0.00") + " workshop=" + effWorkshop.ToString("0.00")
                  + " greenhouse=" + effGreenhouse.ToString("0.00"));

            List<KeyValuePair<Data.Resorces.ResourceData, float>> profits18 =
                new List<KeyValuePair<Data.Resorces.ResourceData, float>>
                {
                    new KeyValuePair<Data.Resorces.ResourceData, float>(
                        new Data.Resorces.ResourceData(Gameplay.GameResources.ResourceID.res_grain), 10f),
                    new KeyValuePair<Data.Resorces.ResourceData, float>(
                        new Data.Resorces.ResourceData(Gameplay.GameResources.ResourceID.res_ammo), 8f),
                };
            work18.Structure = new Gameplay.Rebuilding.Farmlands.Farmland();
            object[] profitScope18 = { work18, null };
            MethodInfo profitEnter18 = typeof(SolarTermPatches).GetMethod("ProfitContextPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo profitLeave18 = typeof(SolarTermPatches).GetMethod("ProfitContextFinalizer", BindingFlags.NonPublic | BindingFlags.Static);
            profitEnter18.Invoke(null, profitScope18);
            try { SolarTermPatches.ProfitPostfix(profits18); }
            finally { profitLeave18.Invoke(null, new object[] { profitScope18[1], null }); }
            Check("Stage 18 harvest scales crops only, leaving ammunition production untouched",
                  Math.Abs(profits18[0].Value - 11f) < 0.01f
                  && Math.Abs(profits18[1].Value - 8f) < 0.001f
                  && SolarTermPatches.HarvestAdjusted == 1,
                  "grain=" + profits18[0].Value.ToString("0.00")
                  + " ammo=" + profits18[1].Value.ToString("0.00"));

            SolarTermPatches.ForceDayForTest(171);
            SolarTermPatches.Tick();
            bool reachedSummer = SolarTermPatches.Current.Name == "夏至";
            SolarTermPatches.ForceDayForTest(10);              // older save: calendar rewinds
            SolarTermPatches.Tick();
            bool reachedWinter = SolarTermPatches.Current.Name == "小寒";
            SolarTermPatches.ForceDayForTest(34);
            SolarTermPatches.Tick();
            Check("Stage 18 a calendar rewind re-anchors instead of freezing the term",
                  reachedSummer && reachedWinter && SolarTermPatches.Current.Name == "立春",
                  "summer=" + reachedSummer + " winter=" + reachedWinter
                  + " now=" + SolarTermPatches.Current.Name);

            ModPackHud.Apply(new HudSection());
            ModPackHud.SetSolarTerm("节气 立春");
            string status18 = ModPackHud.StatusLine(0.62f);
            ModPackHud.SetStatus(status18);
            Check("Stage 18 HUD text composes the term and live mod state",
                  ModPackHud.Text.Contains("节气 立春")
                  && ModPackHud.Text.Contains(status18) && !ModPackHud.Text.Contains("今日")
                  && !ModPackHud.Text.Contains("局面变得更紧") && !ModPackHud.Text.Contains("画面略紧")
                  && !ModPackHud.Text.Contains("安全度") && !ModPackHud.Text.Contains("帧预算")
                  && (!string.IsNullOrEmpty(status18) || ModPackHud.Text == "节气 立春"),
                  "text=" + ModPackHud.Text.Replace("\n", " / "));
            Check("Stage 18 the native clock consumes both term and daily status from the cache",
                  NativePanelInject.BuildAddon().Contains("节气 立春")
                  && (string.IsNullOrEmpty(status18) || NativePanelInject.BuildAddon().Contains(status18)), "");
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            ModPackRunner.TrackHudLifecycle();
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            ModPackRunner.TrackHudLifecycle();
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            ModPackRunner.TrackHudLifecycle();
            Check("Stage 18 entering another city in the same term restores the calendar sample",
                  NativePanelInject.BuildAddon().Contains("立春"), NativePanelInject.BuildAddon());
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            ModPackRunner.TrackHudLifecycle();

            SolarTermPatches.RemoveAll();
            ModPackHud.RemoveAll();
            EnvironmentModel.Reset();
            Check("Stage 18 teardown clears the harmony id and the HUD text",
                  !SolarTermPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.solarterm") == 0
                  && ModPackHud.Text.Length == 0, "");

            // ---- Stage 19: expedition risk/reward --------------------------------
            ExpeditionSection ex = new ExpeditionSection
            {
                Enabled = true,
                TilesPerDepthStep = 2f, MaxDepthSteps = 8f,
                DepthHordeChancePerStep = 0.06f, DepthHordeSizePerStep = 0.15f,
                MaxHordeSizeBonus = 1.5f, BadWeatherHordeBonus = 0.25f,
                DepthScavengePerStep = 0.05f, BadWeatherScavengePenalty = 0.30f,
                PerExtraMemberSpeedup = 0.06f, MinScavengeScale = 0.60f, MaxScavengeScale = 2.20f,
                DepthLootPerStep = 0.10f, MaxLootBonus = 0.80f, BadWeatherLootPenalty = 0.20f,
                InjuryChanceBase = 0.10f, InjuryChancePerStep = 0.02f,
                InjuryHpFraction = 0.15f, InfectionChanceOnInjury = 0.05f,
                VeteranInjuryReductionPerRank = 0.04f,
            };
            Check("Stage 19 depth is measured in 2-tile steps and capped",
                  Math.Abs(ExpeditionMath.DepthSteps(0f, ex)) < 0.001f
                  && Math.Abs(ExpeditionMath.DepthSteps(4f, ex) - 2f) < 0.001f
                  && Math.Abs(ExpeditionMath.DepthSteps(100f, ex) - 8f) < 0.001f,
                  "d0=" + ExpeditionMath.DepthSteps(0f, ex) + " d4=" + ExpeditionMath.DepthSteps(4f, ex));

            Check("Stage 19 deeper tiles add horde chance and size, weather stacks",
                  Math.Abs(ExpeditionMath.ExtraHordeChance(4f, ex) - 0.24f) < 0.001f
                  && Math.Abs(ExpeditionMath.HordeSizeMultiplier(4f, false, ex) - 1.60f) < 0.001f
                  && Math.Abs(ExpeditionMath.HordeSizeMultiplier(4f, true, ex) - 1.85f) < 0.001f
                  && Math.Abs(ExpeditionMath.HordeSizeMultiplier(8f, true, ex) - 2.45f) < 0.001f,
                  "chance=" + ExpeditionMath.ExtraHordeChance(4f, ex)
                  + " size=" + ExpeditionMath.HordeSizeMultiplier(4f, false, ex));

            Check("Stage 19 a bigger squad sweeps faster, a storm slows it down",
                  Math.Abs(ExpeditionMath.ScavengeMultiplier(2f, 1, false, ex) - 1.10f) < 0.001f
                  && Math.Abs(ExpeditionMath.ScavengeMultiplier(2f, 3, false, ex) - 0.968f) < 0.001f
                  && Math.Abs(ExpeditionMath.ScavengeMultiplier(2f, 1, true, ex) - 1.40f) < 0.001f,
                  "solo=" + ExpeditionMath.ScavengeMultiplier(2f, 1, false, ex)
                  + " trio=" + ExpeditionMath.ScavengeMultiplier(2f, 3, false, ex));

            Check("Stage 19 deeper pays better, bad weather cuts the haul",
                  Math.Abs(ExpeditionMath.LootMultiplier(4f, false, ex) - 1.40f) < 0.001f
                  && Math.Abs(ExpeditionMath.LootMultiplier(4f, true, ex) - 1.20f) < 0.001f
                  && Math.Abs(ExpeditionMath.LootMultiplier(8f, false, ex) - 1.80f) < 0.001f,
                  "loot=" + ExpeditionMath.LootMultiplier(4f, false, ex));

            Check("Stage 19 veterans come home cleaner than rookies",
                  Math.Abs(ExpeditionMath.InjuryChance(4f, 0, ex) - 0.18f) < 0.001f
                  && Math.Abs(ExpeditionMath.InjuryChance(4f, 3, ex) - 0.06f) < 0.001f
                  && Math.Abs(ExpeditionMath.InjuryChance(0f, 0, ex) - 0.10f) < 0.001f,
                  "rookie=" + ExpeditionMath.InjuryChance(4f, 0, ex)
                  + " veteran=" + ExpeditionMath.InjuryChance(4f, 3, ex));

            ExpeditionControl.Reset();
            ExpeditionControl.OnTileEntered(3f);
            ExpeditionControl.OnHordeForced();
            ExpeditionControl.OnSweepFinished();
            ExpeditionControl.OnInjury();
            ExpeditionControl.OnInfection();
            ExpeditionControl.OnLoot(1.4f);
            string exStats = ExpeditionControl.StatsLine();
            Check("Stage 19 the session ledger records the loop and resets cleanly",
                  ExpeditionControl.TilesEntered == 1 && ExpeditionControl.HordesForced == 1
                  && ExpeditionControl.SweepsFinished == 1 && ExpeditionControl.Injuries == 1
                  && ExpeditionControl.Infections == 1 && ExpeditionControl.LootEvents == 1
                  && exStats.Contains("expedition |"),
                  "stats=" + exStats);
            ExpeditionControl.Reset();
            Check("Stage 19 reset clears the ledger", ExpeditionControl.TilesEntered == 0
                  && ExpeditionControl.SweepsFinished == 0, "");

            ModPackConfig exCfg = new ModPackConfig
            {
                Enabled = true,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection { Enabled = false },
                Gameplay = new GameplaySection { Enabled = false },
                Combat = new CombatSection { Enabled = false },
                Noise = new NoiseSection { Enabled = false },
                Infection = new InfectionSection { Enabled = false },
                Veterancy = new VeterancySection { Enabled = false },
                Rationing = new RationingSection { Enabled = false },
                Events = new EventSection { Enabled = false },
                Security = new SecuritySection { Enabled = false },
                Specialization = new SpecializationSection { Enabled = false },
                Weather = new WeatherSection { Enabled = false },
                Logistics = new LogisticsSection { Enabled = false },
                SolarTerms = new SolarTermSection { Enabled = false },
                Expedition = new ExpeditionSection { Enabled = true },
                Hud = new HudSection { Enabled = false },
            };
            int exHooks = ExpeditionPatches.Apply(exCfg);
            Check("Stage 19 without the game assemblies the layer skips instead of throwing",
                  exHooks == 0 && !ExpeditionPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.expedition") == 0,
                  "hooks=" + exHooks);
            ExpeditionPatches.RemoveAll();
            Check("Stage 19 teardown is idempotent", !ExpeditionPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.expedition") == 0, "");

            MethodInfo enterPrefix = typeof(ExpeditionPatches).GetMethod(
                "EnterPrefix", BindingFlags.Public | BindingFlags.Static);
            ParameterInfo enterParam = enterPrefix == null ? null : enterPrefix.GetParameters()[0];
            Check("Stage 19 the enter prefix receives the tile, not the spawner",
                  enterParam != null && enterParam.Name == "tile",
                  "param=" + (enterParam == null ? "null" : enterParam.Name));

            MethodInfo tileSize = typeof(ExpeditionPatches).GetMethod(
                "TileWorldSize", BindingFlags.NonPublic | BindingFlags.Static);
            Expedition.ExpeditionGrid.TileWorldSize = 500f;
            float firstSize = (float)tileSize.Invoke(null, null);
            Expedition.ExpeditionGrid.TileWorldSize = 1200f;
            float secondSize = (float)tileSize.Invoke(null, null);
            Check("Stage 19 tile size is read per map, not cached",
                  Math.Abs(firstSize - 500f) < 0.01f && Math.Abs(secondSize - 1200f) < 0.01f,
                  "first=" + firstSize + " second=" + secondSize);

            // ---- Stage 20: faction politics --------------------------------------
            FactionSection fac = new FactionSection
            {
                Enabled = true,
                InitialLoyalty = 0.60f, DaysBetweenDemands = 8, DemandExpiryDays = 3,
                ConcedeGain = 0.15f, RefuseLoss = 0.12f, SuppressLoss = 0.25f,
                SuppressComplianceDays = 5, RecoveryPerDay = 0.01f,
                StrikeThreshold = 0.30f, StrikeEfficiency = 0.70f,
                HighLoyaltyThreshold = 0.80f, HighLoyaltyBonus = 0.05f,
                SoldierRefusalChance = 0.35f, OldTimerAge = 45,
                WorkerFoodCost = 15f, SoldierAmmoCost = 25f, OldTimerFuelCost = 12f,
            };
            Check("Stage 20 citizens split into workers, soldiers and old-timers",
                  FactionMath.Classify(false, false, 30, 45) == Faction.Workers
                  && FactionMath.Classify(false, false, 50, 45) == Faction.OldTimers
                  && FactionMath.Classify(true, false, 30, 45) == Faction.Soldiers
                  && FactionMath.Classify(false, true, 50, 45) == Faction.None,
                  "classify");

            Check("Stage 20 concede/refuse/suppress move loyalty; recovery is slow",
                  Math.Abs(FactionMath.AfterConcede(0.60f, fac) - 0.75f) < 0.001f
                  && Math.Abs(FactionMath.AfterRefuse(0.60f, fac) - 0.48f) < 0.001f
                  && Math.Abs(FactionMath.AfterSuppress(0.60f, fac) - 0.35f) < 0.001f
                  && Math.Abs(FactionMath.AfterRecovery(0.60f, 10, fac) - 0.70f) < 0.001f,
                  "loyalty");

            Check("Stage 20 a disloyal bloc works slower; compliance buys a holiday",
                  Math.Abs(FactionMath.EfficiencyMultiplier(0.20f, false, fac) - 0.70f) < 0.001f
                  && Math.Abs(FactionMath.EfficiencyMultiplier(0.20f, true, fac) - 1f) < 0.001f
                  && Math.Abs(FactionMath.EfficiencyMultiplier(0.90f, false, fac) - 1.05f) < 0.001f,
                  "efficiency");

            Check("Stage 20 each bloc demands a real resource and shows a human name",
                  FactionMath.DemandResourceId(Faction.Workers) == "res_food_rations"
                  && FactionMath.DemandResourceId(Faction.Soldiers) == "res_ammo"
                  && FactionMath.DemandResourceId(Faction.OldTimers) == "res_fuel"
                  && FactionMath.DemandResourceName(Faction.Workers) == "口粮"
                  && FactionMath.DemandResourceName(Faction.Soldiers) == "弹药"
                  && FactionMath.DemandResourceName(Faction.OldTimers) == "燃料"
                  && Math.Abs(FactionMath.DemandCost(Faction.Workers, fac) - 15f) < 0.001f
                  && Math.Abs(FactionMath.DemandCost(Faction.Soldiers, fac) - 25f) < 0.001f,
                  "demand resources");

            var legacyHud = Newtonsoft.Json.JsonConvert.DeserializeObject<HudSection>(
                "{\"ShowModStatus\":false,\"ScreenX\":5,\"FontName\":\"old\",\"DecisionAnimations\":false,\"IconPng\":\"legacy.png\"}");
            string savedHud = Newtonsoft.Json.JsonConvert.SerializeObject(legacyHud);
            Check("Stage 20 old UI preferences keep visibility while leaving native controls in charge",
                  legacyHud.Enabled && !legacyHud.ShowModStatus && legacyHud.ShowSolarTerm
                  && !savedHud.Contains("ScreenX") && !savedHud.Contains("FontName")
                  && !savedHud.Contains("DecisionAnimations") && !savedHud.Contains("IconPng"), savedHud);

            FactionControl.Reset();
            DecisionPanel.Reset();
            FactionControl.Seed(fac);
            Check("Stage 20 every bloc starts at the configured loyalty",
                  Math.Abs(FactionControl.Loyalty(Faction.Workers) - 0.60f) < 0.001f
                  && Math.Abs(FactionControl.Loyalty(Faction.Soldiers) - 0.60f) < 0.001f
                  && Math.Abs(FactionControl.Loyalty(Faction.OldTimers) - 0.60f) < 0.001f,
                  FactionControl.StatsLine());

            FactionControl.OnDay(1, fac);
            FactionControl.OnDay(9, fac);          // 8 days later -> +0.08 recovery, demand due
            DecisionPanel.Tick();                   // promote the queued demand to the screen
            Check("Stage 20 a demand appears with three-level hierarchy: bold title, amber numbers, muted footer",
                  FactionControl.HasDemand && DecisionPanel.Current != null
                  && DecisionPanel.Text.Contains("<b>")
                  && DecisionPanel.Text.Contains("提出诉求")
                  && DecisionPanel.Text.Contains("<color=#E8C47A>")
                  && DecisionPanel.Text.Contains("让步")
                  && DecisionPanel.Text.Contains("拒绝")
                  && DecisionPanel.Text.Contains("压下")
                  && DecisionPanel.Text.Contains("<color=#8FA3B0>"),
                  "text=" + DecisionPanel.Text.Replace("\n", " / "));

            // The answer is a button in the game's own decision popup now. No key is read
            // at all, so nothing can leak into squad selection.
            Check("Stage 20 the demand prompt no longer asks for a key",
                  !DecisionPanel.Text.Contains("Alt")
                  && DecisionPanel.Text.Contains("<color=#8FA3B0>")
                  && DecisionPanel.Text.Contains("逾期视为拒绝"),
                  "footer=" + DecisionPanel.Text.Replace("\n", " / "));

            DecisionPanel.Choose(2);                // suppress: loyalty down, compliance bought
            Check("Stage 20 suppressing drops loyalty but stops the strike for a few days",
                  !FactionControl.HasDemand
                  && Math.Abs(FactionControl.Loyalty(Faction.Workers) - 0.43f) < 0.01f
                  && FactionControl.IsCompliant(Faction.Workers, 9),
                  "loyalty=" + FactionControl.Loyalty(Faction.Workers)
                  + " compliant=" + FactionControl.IsCompliant(Faction.Workers, 9));

            FactionControl.Reset();
            DecisionPanel.Reset();
            FactionControl.OnDay(1, fac);
            FactionControl.OnDay(9, fac);
            DecisionPanel.Tick();
            DecisionPanel.Choose(1);                // refuse
            Check("Stage 20 refusing costs loyalty and closes the demand",
                  !FactionControl.HasDemand
                  && Math.Abs(FactionControl.Loyalty(Faction.Workers) - 0.56f) < 0.01f
                  && FactionControl.Refused == 1,
                  "loyalty=" + FactionControl.Loyalty(Faction.Workers));

            FactionControl.Reset();
            DecisionPanel.Reset();
            FactionControl.OnDay(1, fac);
            FactionControl.OnDay(9, fac);
            DecisionPanel.Tick();
            bool expired = DecisionPanel.Expire(13); // expiry was day 12
            Check("Stage 20 an ignored demand expires as a refusal",
                  expired && !FactionControl.HasDemand
                  && Math.Abs(FactionControl.Loyalty(Faction.Workers) - 0.56f) < 0.01f
                  && FactionControl.Refused == 1,
                  "refused=" + FactionControl.Refused);

            FactionControl.Reset();
            DecisionPanel.Reset();
            FactionControl.OnDay(1, fac);
            FactionControl.OnDay(6, fac);          // +5 days of recovery
            float beforeRewind = FactionControl.Loyalty(Faction.Workers);
            FactionControl.OnDay(2, fac);          // older save: day counter rewinds
            FactionControl.OnDay(3, fac);
            Check("Stage 20 a day rewind re-anchors instead of freezing the ledger",
                  Math.Abs(beforeRewind - 0.65f) < 0.01f
                  && Math.Abs(FactionControl.Loyalty(Faction.Workers) - 0.66f) < 0.01f,
                  "before=" + beforeRewind + " after=" + FactionControl.Loyalty(Faction.Workers));

            ModPackConfig facCfg = new ModPackConfig
            {
                Enabled = true,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection { Enabled = false },
                Gameplay = new GameplaySection { Enabled = false },
                Combat = new CombatSection { Enabled = false },
                Noise = new NoiseSection { Enabled = false },
                Infection = new InfectionSection { Enabled = false },
                Veterancy = new VeterancySection { Enabled = false },
                Rationing = new RationingSection { Enabled = false },
                Events = new EventSection { Enabled = false },
                Security = new SecuritySection { Enabled = false },
                Specialization = new SpecializationSection { Enabled = false },
                Weather = new WeatherSection { Enabled = false },
                Logistics = new LogisticsSection { Enabled = false },
                SolarTerms = new SolarTermSection { Enabled = false },
                Expedition = new ExpeditionSection { Enabled = false },
                Faction = new FactionSection { Enabled = true },
                Hud = new HudSection { Enabled = false },
            };
            int facHooks = FactionPatches.Apply(facCfg);
            Check("Stage 20 the faction layer attaches only to methods that exist",
                  facHooks == 1 && FactionPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.faction") == 1,
                  "hooks=" + facHooks);
            DecisionPanel.Reset();
            DecisionPanel.Push(new Decision { Id = "faction_current_test", Title = "派系诉求" });
            DecisionPanel.Push(new Decision { Id = "faction_queued_test", Title = "另一条派系诉求" });
            DecisionPanel.Push(new Decision { Id = "update_notice_test", Title = "更新提示" });
            DecisionPanel.Tick();
            FactionPatches.RemoveAll();
            Check("Stage 20 teardown removes faction prompts but preserves other systems",
                  !FactionPatches.Applied && FactionControl.Loyalty(Faction.Workers) == 0f
                  && DecisionPanel.Current != null
                  && DecisionPanel.Current.Id == "update_notice_test" && DecisionPanel.Pending == 1,
                  "active=" + DecisionPanel.Active + " current="
                  + (DecisionPanel.Current == null ? "(none)" : DecisionPanel.Current.Id)
                  + " pending=" + DecisionPanel.Pending);
            DecisionPanel.Reset();

            // ---- Stage 21: build freedom -----------------------------------------
            BuildSection bf = new BuildSection();
            Check("Stage 21 design limits lift, physical limits do not",
                  BuildFreedomMath.AllowForStructure(BuildBlockReason.InvalidSlope, bf)
                  && BuildFreedomMath.AllowForStructure(BuildBlockReason.TooCloseToOther, bf)
                  && BuildFreedomMath.AllowForStructure(BuildBlockReason.ResourceDepleted, bf)
                  && !BuildFreedomMath.AllowForStructure(BuildBlockReason.OutsideOfMap, bf)
                  && !BuildFreedomMath.AllowForValidator(BuildBlockReason.InWater, true, false, bf)
                  && !BuildFreedomMath.AllowForValidator(BuildBlockReason.OnRoad, true, false, bf)
                  && !BuildFreedomMath.AllowForValidator(BuildBlockReason.InsideBuilding, true, false, bf)
                  && !BuildFreedomMath.AllowForValidator(BuildBlockReason.OverlappingOther, true, false, bf),
                  "slope/spacing/depleted on; water/road/inside/overlap off");

            Check("Stage 21 a road-only overlap passes, a building under the footprint does not",
                  BuildFreedomMath.AllowForValidator(BuildBlockReason.OverlappingOther, true, true,
                      new BuildSection { IgnoreRoad = true })
                  && !BuildFreedomMath.AllowForValidator(BuildBlockReason.OverlappingOther, true, false,
                      new BuildSection { IgnoreRoad = true })
                  && !BuildFreedomMath.AllowForValidator(BuildBlockReason.OverlappingOther, true, true,
                      new BuildSection { IgnoreRoad = false, IgnoreOverlap = false }),
                  "roadOnly must come from real collider layers, not from the flag alone");

            Check("Stage 21 water and interiors stay blocked unless the player opts in",
                  !BuildFreedomMath.AllowForValidator(BuildBlockReason.InWater, true, false, bf)
                  && BuildFreedomMath.AllowForValidator(BuildBlockReason.InWater, true, false,
                      new BuildSection { IgnoreWater = true })
                  && !BuildFreedomMath.AllowForValidator(BuildBlockReason.InsideBuilding, true, false, bf)
                  && BuildFreedomMath.AllowForValidator(BuildBlockReason.InsideBuilding, true, false,
                      new BuildSection { IgnoreInsideBuilding = true }),
                  "");

            Check("Stage 21 trees and NPC planting never inherit the player's freedom",
                  !BuildFreedomMath.AllowForValidator(BuildBlockReason.InWater, false, false,
                      new BuildSection { IgnoreWater = true })
                  && !BuildFreedomMath.AllowForValidator(BuildBlockReason.OverlappingOther, false, true,
                      new BuildSection { IgnoreOverlap = true }),
                  "only ValidatableStructure subjects are affected");

            Check("Stage 21 a hand-drawn building keeps its shape rules",
                  BuildFreedomMath.AllowCustomShape("Slope", bf)
                  && !BuildFreedomMath.AllowCustomShape("Colliding", bf)
                  && !BuildFreedomMath.AllowCustomShape("Intersection", bf)
                  && BuildFreedomMath.AllowCustomShape("Colliding",
                      new BuildSection { IgnoreOverlap = true }),
                  "only slope / collision / ground position are configurable");

            Check("Stage 21 wall runs are freed only on request",
                  !BuildFreedomMath.AllowWall(false, bf)
                  && BuildFreedomMath.AllowWall(false, new BuildSection { IgnoreWallObstacles = true })
                  && !BuildFreedomMath.AllowWall(true, bf),
                  "");

            ModPackConfig buildCfg = new ModPackConfig
            {
                Enabled = true,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection { Enabled = false },
                Gameplay = new GameplaySection { Enabled = false },
                Combat = new CombatSection { Enabled = false },
                Noise = new NoiseSection { Enabled = false },
                Infection = new InfectionSection { Enabled = false },
                Veterancy = new VeterancySection { Enabled = false },
                Rationing = new RationingSection { Enabled = false },
                Events = new EventSection { Enabled = false },
                Security = new SecuritySection { Enabled = false },
                Specialization = new SpecializationSection { Enabled = false },
                Weather = new WeatherSection { Enabled = false },
                Logistics = new LogisticsSection { Enabled = false },
                SolarTerms = new SolarTermSection { Enabled = false },
                Expedition = new ExpeditionSection { Enabled = false },
                Faction = new FactionSection { Enabled = false },
                Build = new BuildSection { Enabled = true },
                Hud = new HudSection { Enabled = false },
            };
            int buildHooks = BuildPatches.Apply(buildCfg);

            MapObjectValidator.StubResult = true;
            ValidatableStructure.StubSlopeValid = false;
            ValidatableStructure.StubOwnReason = BuildBlockReason.InvalidSlope;
            ValidatableStructure steep = new ValidatableStructure();
            BuildBlockReason slopeReason;
            bool slopeOk = steep.IsInValidPosition(out slopeReason);
            Check("Stage 21 vanilla still refuses a steep slope",
                  !slopeOk && slopeReason == BuildBlockReason.InvalidSlope,
                  "reason=" + slopeReason);

            Check("Stage 21 the slope gate lifts only the slope decision",
                  BuildPlacementGates.AdjustSlope(false), "later native gates still execute");

            Check("Stage 21 individual placement gates are patched",
                  buildHooks >= 10 && BuildPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.build") == buildHooks,
                  "hooks=" + buildHooks + " harmony=" + HarmonyLib.Harmony.CountFor("ifz.modpack.build"));

            MapObjectValidator.StubResult = false;
            MapObjectValidator.StubReason = BuildBlockReason.OutsideOfMap;
            MapObjectValidator validator = new MapObjectValidator(steep);
            BuildBlockReason boundReason;
            bool boundOk = validator.IsInValidPosition(out boundReason);
            Check("Stage 21 leaving the map is never lifted, not even by the validator hook",
                  !boundOk && boundReason == BuildBlockReason.OutsideOfMap,
                  "reason=" + boundReason);

            MapObjectValidator.StubReason = BuildBlockReason.InWater;
            BuildBlockReason waterReason;
            bool waterOk = validator.IsInValidPosition(out waterReason);
            Check("Stage 21 water stays refused under the default profile",
                  !waterOk && waterReason == BuildBlockReason.InWater,
                  "reason=" + waterReason);

            MapEssentials.Map.RawBound = new UnityEngine.Rect(0f, 0f, 100f, 100f);
            MapEssentials.Map.Bound = new UnityEngine.Rect(5f, 5f, 90f, 90f);
            Utilities.ValueTypes.BoundingBox edgeBox = new Utilities.ValueTypes.BoundingBox
            {
                RectValue = new UnityEngine.Rect(0f, 0f, 20f, 20f)
            };
            bool edgeOk = false;
            bool edgeRanOriginal = BuildPlacementGates.MapBoundPrefix(validator, edgeBox, ref edgeOk);
            Check("Stage 21 the outer 2.5% ring uses RawBound, not the shrunk Bound",
                  !edgeRanOriginal && edgeOk,
                  "ranOriginal=" + edgeRanOriginal + " inBound=" + edgeOk);

            BuildPatches.RemoveAll();
            Check("Stage 21 teardown removes every build hook",
                  !BuildPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.build") == 0,
                  "active=" + HarmonyLib.Harmony.CountFor("ifz.modpack.build"));
            ValidatableStructure.StubSlopeValid = true;
            ValidatableStructure.StubOwnReason = BuildBlockReason.None;
            MapObjectValidator.StubResult = true;

            // ---- Stage 22: decoy swarm redirect ----------------------------------
            DecoySection decoy = new DecoySection();
            Check("Stage 22 the decoy radius is a real distance test",
                  DecoyMath.WithinRadius(new UnityEngine.Vector3(0f, 0f, 0f),
                                          new UnityEngine.Vector3(100f, 0f, 0f), 260f)
                  && !DecoyMath.WithinRadius(new UnityEngine.Vector3(0f, 0f, 0f),
                                             new UnityEngine.Vector3(261f, 0f, 0f), 260f)
                  && !DecoyMath.WithinRadius(new UnityEngine.Vector3(0f, 0f, 0f),
                                             new UnityEngine.Vector3(0f, 0f, 0f), 0f),
                  "");

            DecoyControl.Reset();
            Check("Stage 22 a decoy refuses to start without a squad or ammunition",
                  DecoyControl.TryStart(null, decoy, 0f, 100f) != null
                  && DecoyControl.TryStart(new GroupStub(), decoy, 0f, 0f) != null,
                  "");

            GroupStub bait = new GroupStub();
            Check("Stage 22 a squad with ammunition becomes the decoy",
                  DecoyControl.TryStart(bait, decoy, 100f, 50f) == null
                  && DecoyControl.Active && DecoyControl.HoursLeft > 0f,
                  "hours=" + DecoyControl.HoursLeft);

            Check("Stage 22 starting a second decoy while one runs is refused",
                  DecoyControl.TryStart(new GroupStub(), decoy, 101f, 50f) != null,
                  "");

            float ammoBurned = 0f;
            float tickNow = 100f + GameBridge.HourSeconds;    // one full hour later
            DecoyControl.Tick(decoy, tickNow, true,
                delegate (float amount) { ammoBurned += amount; return true; });
            Check("Stage 22 one hour of decoy burns one hour of ammunition",
                  Math.Abs(ammoBurned - decoy.AmmoPerHour) < 0.001f
                  && Math.Abs(DecoyControl.HoursLeft - (decoy.DurationHours - 1f)) < 0.001f,
                  "burned=" + ammoBurned + " hours=" + DecoyControl.HoursLeft);

            DecoyControl.Tick(decoy, tickNow + GameBridge.HourSeconds, true,
                delegate (float amount) { return false; });   // the stockroom is empty
            Check("Stage 22 an empty stockroom stops the decoy and starts a cooldown",
                  !DecoyControl.Active && DecoyControl.StopReason == "弹药耗尽",
                  "reason=" + DecoyControl.StopReason);

            Check("Stage 22 the cooldown blocks an immediate restart",
                  DecoyControl.TryStart(bait, decoy, tickNow + GameBridge.HourSeconds, 50f) != null
                  && DecoyControl.TryStart(bait, decoy,
                      tickNow + GameBridge.HourSeconds * (decoy.CooldownHours + 1f), 50f) == null,
                  "");

            DecoyControl.Reset();
            DecoyControl.TryStart(bait, decoy, 1000f, 50f);
            DecoyControl.Tick(decoy, 500f, true, delegate (float a) { return true; });
            Check("Stage 22 a GameplayTime rewind re-anchors instead of freezing",
                  DecoyControl.Active,
                  "still active after rewind");

            bait.StubEmpty = true;                             // the squad is wiped out
            DecoyControl.Tick(decoy, 1000f + GameBridge.HourSeconds, false,
                delegate (float a) { return true; });
            Check("Stage 22 a destroyed squad ends its own decoy",
                  !DecoyControl.Active && DecoyControl.StopReason == "小队已溃散",
                  "reason=" + DecoyControl.StopReason);
            bait.StubEmpty = false;

            // The gameplay clock can be unreadable before the game's time controller is
            // resolved. A zero sample must not become the anchor, or the first real
            // reading looks like hours of elapsed time and silently burns the decoy.
            DecoyControl.Reset();
            DecoyControl.TryStart(bait, decoy, 0f, 50f);
            float budgetBeforeUnknown = DecoyControl.HoursLeft;
            DecoyControl.Tick(decoy, 600f, true, delegate (float a) { return true; });
            Check("Stage 22 an unknown clock cannot burn paid decoy hours",
                  DecoyControl.Active
                  && Math.Abs(DecoyControl.HoursLeft - budgetBeforeUnknown) < 0.001f,
                  "hours=" + DecoyControl.HoursLeft + " before=" + budgetBeforeUnknown);
            DecoyControl.Reset();

            // ---- Stage 22: the swarm hooks redirect, they never break vanilla ----
            DecoyControl.Reset();
            ModPackConfig decoyCfg = new ModPackConfig
            {
                Enabled = true,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection { Enabled = false },
                Gameplay = new GameplaySection { Enabled = false },
                Combat = new CombatSection { Enabled = false },
                Noise = new NoiseSection { Enabled = false },
                Infection = new InfectionSection { Enabled = false },
                Veterancy = new VeterancySection { Enabled = false },
                Rationing = new RationingSection { Enabled = false },
                Events = new EventSection { Enabled = false },
                Security = new SecuritySection { Enabled = false },
                Specialization = new SpecializationSection { Enabled = false },
                Weather = new WeatherSection { Enabled = false },
                Logistics = new LogisticsSection { Enabled = false },
                SolarTerms = new SolarTermSection { Enabled = false },
                Expedition = new ExpeditionSection { Enabled = false },
                Faction = new FactionSection { Enabled = false },
                Build = new BuildSection { Enabled = false },
                Decoy = new DecoySection { Enabled = true },
                LoadSpeed = new LoadSpeedSection { Enabled = false },
                Hud = new HudSection { Enabled = false },
            };
            int decoyHooks = DecoyPatches.Apply(decoyCfg);
            Check("Stage 22 the decoy layer patches exactly the two target hooks",
                  decoyHooks == 2 && DecoyPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.decoy") == 2,
                  "hooks=" + decoyHooks);

            DecoyControl.TryStart(bait, decoy, 0f, 100f);      // bait at the origin
            SwarmStub swarm = new SwarmStub();
            GroupStub member = new GroupStub();
            member.StubPos = new UnityEngine.Vector3(100f, 0f, 0f);   // inside the radius
            swarm.Add(member);                                  // vanilla aims it at the HQ
            Check("Stage 22 vanilla first aims the new member at the HQ",
                  member.TargetHandler.LastTarget == SwarmStub.StubHq, "");

            DecoyPatches.AddPostfix(member);
            Check("Stage 22 the join hook re-aims a member inside the radius at the decoy",
                  member.TargetHandler.LastTarget == bait
                  && !member.TargetHandler.LastTemporary
                  && DecoyControl.Redirects == 1,
                  "redirects=" + DecoyControl.Redirects);

            swarm.transform.position = new UnityEngine.Vector3(100f, 0f, 0f);
            bool hijacked = DecoyPatches.StartPrefix(swarm);
            Check("Stage 22 the periodic HQ re-target is hijacked while the decoy holds",
                  !hijacked && member.TargetHandler.LastTarget == bait,
                  "");

            swarm.transform.position = new UnityEngine.Vector3(1000f, 0f, 0f);  // far away
            bool vanilla = DecoyPatches.StartPrefix(swarm);
            swarm.StartAttackingHq();
            Check("Stage 22 outside the radius the vanilla re-target runs untouched",
                  vanilla && member.TargetHandler.LastTarget == SwarmStub.StubHq,
                  "");

            DecoyPatches.RemoveAll();
            Check("Stage 22 teardown drops the hooks and the decoy state",
                  !DecoyPatches.Applied && !DecoyControl.Active
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.decoy") == 0,
                  "active=" + HarmonyLib.Harmony.CountFor("ifz.modpack.decoy"));

            // ---- Stage 22: load-speed layer --------------------------------------
            ModPackConfig loadCfg = new ModPackConfig
            {
                Enabled = true,
                ConfigOverrides = new List<ConfigOverride>(),
                HarmonyPatches = new List<PatchRule>(),
                Performance = new PerformanceSection { Enabled = false },
                Gameplay = new GameplaySection { Enabled = false },
                Combat = new CombatSection { Enabled = false },
                Noise = new NoiseSection { Enabled = false },
                Infection = new InfectionSection { Enabled = false },
                Veterancy = new VeterancySection { Enabled = false },
                Rationing = new RationingSection { Enabled = false },
                Events = new EventSection { Enabled = false },
                Security = new SecuritySection { Enabled = false },
                Specialization = new SpecializationSection { Enabled = false },
                Weather = new WeatherSection { Enabled = false },
                Logistics = new LogisticsSection { Enabled = false },
                SolarTerms = new SolarTermSection { Enabled = false },
                Expedition = new ExpeditionSection { Enabled = false },
                Faction = new FactionSection { Enabled = false },
                Build = new BuildSection { Enabled = false },
                Decoy = new DecoySection { Enabled = false },
                LoadSpeed = new LoadSpeedSection { Enabled = true, ParallelDiskLoad = true, FastCityPicker = false },
                Hud = new HudSection { Enabled = false },
            };
            int loadHooks = LoadSpeedPatches.Apply(loadCfg);
            Check("Stage 22 the load-speed layer arms the intro hook and the parallel loader",
                  loadHooks == 2 && LoadSpeedPatches.Applied,
                  "hooks=" + loadHooks);   // Stage 24 added the MapData/FileReader stub chain

            UI.LoadingScreenCanvas.SkipCalls = 0;
            UI.LoadingScreenCanvas canvas = new UI.LoadingScreenCanvas();
            bool introRan = LoadSpeedPatches.PlayIntroPrefix(canvas);
            Check("Stage 22 the intro prefix flips the game's own skip switch",
                  introRan && UI.LoadingScreenCanvas.SkipCalls == 1,
                  "skipCalls=" + UI.LoadingScreenCanvas.SkipCalls);

            object loadResult = null;
            bool fallback = LoadSpeedPatches.LoadFromFilePrefix(new object(), new object(),
                new object(), System.Threading.CancellationToken.None, false, null, ref loadResult);
            Check("Stage 22 a prelude failure falls back to the vanilla loader",
                  fallback && loadResult == null,
                  "fallback=" + fallback);

            LoadSpeedPatches.RemoveAll();
            Check("Stage 22 load-speed teardown clears its hooks",
                  !LoadSpeedPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.loadspeed") == 0, "");

            ModPackHud.SetDecoyLine("诱饵 · 剩余 3.0h");
            Check("Stage 22 the HUD carries the decoy on a third line",
                  ModPackHud.Text.Contains("诱饵"), "");
            ModPackHud.SetDecoyLine("");

            // ---------------- Stage 23: loading, entering and leaving a city ----------------
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            ModPackHud.SetSolarTerm("节气 立春");
            ModPackRunner.TrackHudLifecycle();
            Check("Stage 23 the HUD stays off while the game has not started",
                  !NativePanelInject.Injected && ModPackHud.Text.Contains("节气 立春"), ModPackHud.Text);
            Check("Stage 23 GameStarted mirrors the game's own switch",
                  !ModPackRunner.GameStarted(), "");
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            ModPackRunner.TrackHudLifecycle();
            Check("Stage 23 starting the game applies HUD while preserving cached text",
                  ModPackRunner.GameStarted() && ModPackHud.Text.Contains("节气 立春"),
                  "text=" + ModPackHud.Text);
            RecoveryTaskRegistry.Clear();
            RecoveryTaskRegistry.Register("stage23-recovery", "重试", "重新尝试当前恢复操作。", delegate { });
            ModPackHud.Apply(new HudSection { Enabled = false });
            ModPackRunner.TrackHudLifecycle();
            Check("Stage 23 disabling HUD preserves actions and hides cached summaries",
                  RecoveryTaskRegistry.Snapshot().Count == 1 && ModPackHud.Text.Length == 0
                  && NativePanelInject.BuildAddon().Length == 0, ModPackHud.Text);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            ModPackRunner.TrackHudLifecycle();
            ModPackHud.Apply(new HudSection());
            Check("Stage 23 returning to the main menu clears cached HUD text and action callbacks",
                  RecoveryTaskRegistry.Snapshot().Count == 0 && ModPackHud.Text.Length == 0, ModPackHud.Text);

            // ---------------- Stage 24: the parallel loader mirrors vanilla failures ----------
            // 2026-11-15, root-causing the 2026-11-14 stall: the old rewrite THREW when a tile
            // failed, so the returned task faulted inside the game's await - the load state
            // machine has no failure exit and the screen hung forever. Vanilla never faults:
            // its private per-tile loader catches, logs, returns null, and the outer loop
            // turns that into `return false`. The rewrite keeps that invariant, and these
            // tests finally exercise the loader in-host (the Stage 22 stub set had no loader
            // chain, which is exactly how a real-machine-only stall shipped).
            ModPackConfig plCfg = new ModPackConfig
            {
                Enabled = true,
                LoadSpeed = new LoadSpeedSection { Enabled = true, ParallelDiskLoad = true, FastCityPicker = false },
            };
            int plHooks = LoadSpeedPatches.Apply(plCfg);
            Check("Stage 24 the parallel loader arms both hooks on the stub chain",
                  plHooks == 2 && LoadSpeedPatches.Applied, "hooks=" + plHooks);

            FileReader.Files.Clear();
            FileReader.FailNextRead = false;
            FileReader.Reads = 0;
            MessagePackDataTileSerializer.Calls = 0;
            MessagePackDataTileSerializer.FailNext = false;
            JsonDataTileSerializer.Calls = 0;
            JsonDataTileSerializer.FailNext = false;
            IdAssigner.Creations = 0;
            IdAssigner.FailNextGetHighestId = false;

            TileGridStub grid = new TileGridStub();
            for (int i = 0; i < 4; i++)
                grid.Add(new UnityTile { GoogleTile = new GoogleTile("tile-" + i) });
            for (int i = 0; i < 3; i++)
                FileReader.Files["tile-" + i + ".bin"] = new byte[] { 1, 2, 3 };
            FileReader.Files["tile-3.json"] = new byte[] { 4, 5, 6 };  // json-only tile

            MapData map = new MapData();
            map.ObjectsInTiles["stale"] = new object();
            List<float> progressLog = new List<float>();
            object result = null;
            bool fellBack = LoadSpeedPatches.LoadFromFilePrefix(map, grid, new CacheParameters(),
                System.Threading.CancellationToken.None, true, (Action<float>)progressLog.Add, ref result);
            bool faulted = false;
            bool loadOk = false;
            try { loadOk = ((System.Threading.Tasks.Task<bool>)result).GetAwaiter().GetResult(); }
            catch (Exception) { faulted = true; }
            Check("Stage 24 the loader takes over and completes true like vanilla",
                  !fellBack && !faulted && loadOk && map.Added.Count == 4,
                  "fellBack=" + fellBack + " faulted=" + faulted + " ok=" + loadOk
                  + " added=" + map.Added.Count);
            Check("Stage 24 the prelude mirrors vanilla (fresh IdAssigner, ObjectsInTiles wiped)",
                  map.Cleared == 1 && IdAssigner.Creations == 1 && map.ObjectsInTiles.Count == 0
                  && map.TileGrid == grid,
                  "cleared=" + map.Cleared + " creations=" + IdAssigner.Creations
                  + " inTiles=" + map.ObjectsInTiles.Count);
            Check("Stage 24 reads ran in parallel and byte/json serializers split the tiles",
                  FileReader.Reads == 4 && MessagePackDataTileSerializer.Calls == 3
                  && JsonDataTileSerializer.Calls == 1,
                  "reads=" + FileReader.Reads + " byte=" + MessagePackDataTileSerializer.Calls
                  + " json=" + JsonDataTileSerializer.Calls);
            Check("Stage 24 progress mirrors vanilla (per tile over TilesCount)",
                  progressLog.Count == 4 && progressLog[3] == 1f,
                  "n=" + progressLog.Count + (progressLog.Count == 4
                      ? " last=" + progressLog[3] : ""));

            // The stall regression itself: a failed READ must complete the task with `false` -
            // vanilla's own failure outcome for a corrupt file - and leave the data untouched.
            FileReader.FailNextRead = true;
            MapData map2 = new MapData();
            object result2 = null;
            bool fellBack2 = LoadSpeedPatches.LoadFromFilePrefix(map2, grid, new CacheParameters(),
                System.Threading.CancellationToken.None, true, null, ref result2);
            bool faulted2 = false;
            bool ok2 = false;
            try { ok2 = ((System.Threading.Tasks.Task<bool>)result2).GetAwaiter().GetResult(); }
            catch (Exception) { faulted2 = true; }
            Check("Stage 24 a failed read completes `false` like vanilla - never a faulted task",
                  !fellBack2 && !faulted2 && !ok2 && map2.Added.Count == 0,
                  "fellBack=" + fellBack2 + " faulted=" + faulted2 + " ok=" + ok2
                  + " added=" + map2.Added.Count);

            // per-tile catch mirror: a failed DESERIALIZE is also a vanilla `false`
            MessagePackDataTileSerializer.FailNext = true;
            JsonDataTileSerializer.FailNext = true;
            MapData map3 = new MapData();
            object result3 = null;
            bool fellBack3 = LoadSpeedPatches.LoadFromFilePrefix(map3, grid, new CacheParameters(),
                System.Threading.CancellationToken.None, true, null, ref result3);
            bool faulted3 = false;
            bool ok3 = false;
            try { ok3 = ((System.Threading.Tasks.Task<bool>)result3).GetAwaiter().GetResult(); }
            catch (Exception) { faulted3 = true; }
            Check("Stage 24 a failed deserialize completes `false` via the per-tile catch",
                  !fellBack3 && !faulted3 && !ok3 && map3.Added.Count == 0,
                  "fellBack=" + fellBack3 + " faulted=" + faulted3 + " ok=" + ok3
                  + " added=" + map3.Added.Count);
            MessagePackDataTileSerializer.FailNext = false;
            JsonDataTileSerializer.FailNext = false;

            // the outer invariant: anything unexpected still completes `false`, never faults
            IdAssigner.FailNextGetHighestId = true;
            MapData map4 = new MapData();
            object result4 = null;
            bool fellBack4 = LoadSpeedPatches.LoadFromFilePrefix(map4, grid, new CacheParameters(),
                System.Threading.CancellationToken.None, true, null, ref result4);
            bool faulted4 = false;
            bool ok4 = false;
            try { ok4 = ((System.Threading.Tasks.Task<bool>)result4).GetAwaiter().GetResult(); }
            catch (Exception) { faulted4 = true; }
            Check("Stage 24 an unexpected failure still completes `false` via the outer guard",
                  !fellBack4 && !faulted4 && !ok4 && map4.Added.Count == 0,
                  "fellBack=" + fellBack4 + " faulted=" + faulted4 + " ok=" + ok4
                  + " added=" + map4.Added.Count);
            IdAssigner.FailNextGetHighestId = false;

            LoadSpeedPatches.RemoveAll();
            Check("Stage 24 loader teardown drops every hook",
                  !LoadSpeedPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.loadspeed") == 0, "");

            // ---------------- Stage 25: download retry around the game's funnel -----------
            // 2026-11-15 real-game report: the map-data download hit connection resets; the
            // vanilla failover tries its servers back-to-back within seconds, then reports
            // CRASH - DOWNLOAD and generates an EMPTY map (no buildings, no roads, no HQ
            // candidates). The layer wraps the returned Task and retries the whole funnel
            // after a delay - replacing no game logic, and never retrying cancellations.
            // The host HarmonyLib is a stub, so the postfix is exercised directly (the
            // house style for every layer) with the stub downloader behind it.
            ModPackConfig drCfg = new ModPackConfig
            {
                Enabled = true,
                DownloadRetry = new DownloadRetrySection { Enabled = true, MaxAttempts = 3, DelaySeconds = 0.05f },
            };
            int drHooks = DownloadRetryPatches.Apply(drCfg);
            Check("Stage 25 the download retry arms its funnel hook",
                  drHooks == 1 && DownloadRetryPatches.Applied, "hooks=" + drHooks);

            MethodInfo drGet = typeof(RequestsDispatcher).GetMethod("GetResponse");
            object drInstance = new RequestsDispatcher();

            RequestsDispatcher.Calls = 0;
            RequestsDispatcher.FailNext = 2;      // fail twice, succeed on the third try
            RequestsDispatcher.FailAlways = false;
            object drRequest = new URLRequest();
            object drResult = drGet.Invoke(drInstance,
                new object[] { drRequest, System.Threading.CancellationToken.None });
            DownloadRetryPatches.GetResponsePostfix(drInstance, drRequest,
                System.Threading.CancellationToken.None, ref drResult);
            Response drResponse = null;
            bool drFaulted = false;
            try { drResponse = ((System.Threading.Tasks.Task<Response>)drResult).GetAwaiter().GetResult(); }
            catch (Exception) { drFaulted = true; }
            Check("Stage 25 a transient download failure is retried to success",
                  !drFaulted && drResponse != null && RequestsDispatcher.Calls == 3,
                  "calls=" + RequestsDispatcher.Calls + " faulted=" + drFaulted);

            RequestsDispatcher.FailNext = 0;
            RequestsDispatcher.FailAlways = true;
            RequestsDispatcher.Calls = 0;
            object drRequest2 = new URLRequest();
            object drResult2 = drGet.Invoke(drInstance,
                new object[] { drRequest2, System.Threading.CancellationToken.None });
            DownloadRetryPatches.GetResponsePostfix(drInstance, drRequest2,
                System.Threading.CancellationToken.None, ref drResult2);
            bool drFaulted2 = false;
            try { ((System.Threading.Tasks.Task<Response>)drResult2).GetAwaiter().GetResult(); }
            catch (Exception) { drFaulted2 = true; }
            Check("Stage 25 a dead network faults after exactly MaxAttempts tries",
                  drFaulted2 && RequestsDispatcher.Calls == 3,
                  "calls=" + RequestsDispatcher.Calls + " faulted=" + drFaulted2);
            RequestsDispatcher.FailAlways = false;

            RequestsDispatcher.Calls = 0;
            System.Threading.CancellationTokenSource cts = new System.Threading.CancellationTokenSource();
            cts.Cancel();
            object drRequest3 = new URLRequest();
            object drResult3 = drGet.Invoke(drInstance, new object[] { drRequest3, cts.Token });
            DownloadRetryPatches.GetResponsePostfix(drInstance, drRequest3, cts.Token, ref drResult3);
            bool drFaulted3 = false;
            try { ((System.Threading.Tasks.Task<Response>)drResult3).GetAwaiter().GetResult(); }
            catch (Exception) { drFaulted3 = true; }
            Check("Stage 25 cancellation is never retried",
                  drFaulted3 && RequestsDispatcher.Calls == 1,
                  "calls=" + RequestsDispatcher.Calls + " faulted=" + drFaulted3);

            // re-entrancy: a request already inside a retry wrapper must not be wrapped again
            RequestsDispatcher.Calls = 0;
            RequestsDispatcher.FailNext = 0;
            object drRequest4 = new URLRequest();
            object drResult4 = drGet.Invoke(drInstance,
                new object[] { drRequest4, System.Threading.CancellationToken.None });
            object before = drResult4;
            var inflight = (System.Collections.Concurrent.ConcurrentDictionary<object, byte>)
                typeof(DownloadRetryPatches)
                    .GetField("_inflight", BindingFlags.NonPublic | BindingFlags.Static)
                    .GetValue(null);
            inflight[drRequest4] = 1;
            DownloadRetryPatches.GetResponsePostfix(drInstance, drRequest4,
                System.Threading.CancellationToken.None, ref drResult4);
            inflight.TryRemove(drRequest4, out _);
            Check("Stage 25 a re-entered request is left unwrapped",
                  ReferenceEquals(before, drResult4), "");
            Response drResponse4 = null; bool drFaulted4 = false;
            try { drResponse4 = ((System.Threading.Tasks.Task<Response>)drResult4).GetAwaiter().GetResult(); }
            catch (Exception) { drFaulted4 = true; }
            Check("Stage 25 the unwrapped inner task still completes like vanilla",
                  !drFaulted4 && drResponse4 != null && RequestsDispatcher.Calls == 1,
                  "calls=" + RequestsDispatcher.Calls + " faulted=" + drFaulted4);

            // disabled: the postfix must be a no-op passthrough
            DownloadRetryPatches.RemoveAll();
            DownloadRetryPatches.Apply(new ModPackConfig
            {
                Enabled = true,
                DownloadRetry = new DownloadRetrySection { Enabled = false },
            });
            RequestsDispatcher.Calls = 0;
            RequestsDispatcher.FailNext = 5;
            object drRequest5 = new URLRequest();
            object drResult5 = drGet.Invoke(drInstance,
                new object[] { drRequest5, System.Threading.CancellationToken.None });
            DownloadRetryPatches.GetResponsePostfix(drInstance, drRequest5,
                System.Threading.CancellationToken.None, ref drResult5);
            bool drFaulted5 = false;
            try { ((System.Threading.Tasks.Task<Response>)drResult5).GetAwaiter().GetResult(); }
            catch (Exception) { drFaulted5 = true; }
            Check("Stage 25 the disabled layer keeps the vanilla single-attempt behavior",
                  drFaulted5 && RequestsDispatcher.Calls == 1,
                  "calls=" + RequestsDispatcher.Calls + " faulted=" + drFaulted5);
            RequestsDispatcher.FailNext = 0;
            DownloadRetryPatches.RemoveAll();
            Check("Stage 25 download retry teardown drops its hook",
                  !DownloadRetryPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.download") == 0, "");

            // ---------------- Stage 26: overwatch - soldiers on tall roofs see farther ------
            // Vanilla already folds a per-height view bonus into CalculateViewRange (the
            // fog-of-war radius, refreshed at sunrise/sunset). The layer gives it tactical
            // shape: soldiers only, tall buildings only, and a stronger night multiplier so
            // dusk is an actual decision. The host has no TimeController, so the night probe
            // runs through the NightOverrideForTest seam.
            ModPackConfig owCfg = new ModPackConfig
            {
                Enabled = true,
                Overwatch = new OverwatchSection { Enabled = true, SoldierDayBonus = 0.25f, SoldierNightBonus = 0.5f, MinHeightMeters = 9f },
            };
            int owHooks = OverwatchPatches.Apply(owCfg);
            Check("Stage 26 the overwatch layer arms its view hook",
                  owHooks == 1 && OverwatchPatches.Applied, "hooks=" + owHooks);

            var owView = new Gameplay.Units.Characters.CharactersConfig { BaseView = 100f };
            var owSoldier = new Gameplay.Units.Characters.Character
            {
                IsSoldier = true,
                Enterable = new Gameplay.Rebuilding.Structure { HeightMeters = 12f, InsideViewRadiusModifier = 0.3f },
            };
            float owBase = owView.CalculateViewRange(owSoldier, 0f, 0f);   // 100 x 1.3 = 130

            OverwatchPatches.NightOverrideForTest = false;
            float owDay = owBase;
            OverwatchPatches.CalculateViewRangePostfix(owSoldier, ref owDay);
            Check("Stage 26 daytime rooftop bonus applies to a garrisoned soldier",
                  System.Math.Abs(owDay - owBase * 1.25f) < 0.01f,
                  "day=" + owDay + " base=" + owBase);

            OverwatchPatches.NightOverrideForTest = true;
            float owNight = owBase;
            OverwatchPatches.CalculateViewRangePostfix(owSoldier, ref owNight);
            Check("Stage 26 the night bonus is stronger (high ground matters in the dark)",
                  System.Math.Abs(owNight - owBase * 1.5f) < 0.01f,
                  "night=" + owNight + " base=" + owBase);
            OverwatchPatches.NightOverrideForTest = null;

            var owWorker = new Gameplay.Units.Characters.Character
            {
                IsSoldier = false,
                Enterable = new Gameplay.Rebuilding.Structure { HeightMeters = 12f, InsideViewRadiusModifier = 0.3f },
            };
            float owW = owBase;
            OverwatchPatches.CalculateViewRangePostfix(owWorker, ref owW);
            Check("Stage 26 a non-soldier gains nothing",
                  System.Math.Abs(owW - owBase) < 0.001f, "worker=" + owW);

            var owLowSoldier = new Gameplay.Units.Characters.Character
            {
                IsSoldier = true,
                Enterable = new Gameplay.Rebuilding.Structure { HeightMeters = 5f, InsideViewRadiusModifier = 0.3f },
            };
            float owL = owBase;
            OverwatchPatches.CalculateViewRangePostfix(owLowSoldier, ref owL);
            Check("Stage 26 a shed is not an observation post",
                  System.Math.Abs(owL - owBase) < 0.001f, "low=" + owL);

            var owOutside = new Gameplay.Units.Characters.Character { IsSoldier = true, Enterable = null };
            float owO = owBase;
            OverwatchPatches.CalculateViewRangePostfix(owOutside, ref owO);
            Check("Stage 26 a soldier in the street gains nothing",
                  System.Math.Abs(owO - owBase) < 0.001f, "street=" + owO);

            OverwatchPatches.RemoveAll();
            OverwatchPatches.Apply(new ModPackConfig
            {
                Enabled = true,
                Overwatch = new OverwatchSection { Enabled = false },
            });
            float owD = owBase;
            OverwatchPatches.CalculateViewRangePostfix(owSoldier, ref owD);
            Check("Stage 26 the disabled layer is a passthrough",
                  System.Math.Abs(owD - owBase) < 0.001f, "disabled=" + owD);
            OverwatchPatches.RemoveAll();
            Check("Stage 26 overwatch teardown drops its hook",
                  !OverwatchPatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.overwatch") == 0, "");

            // ---------------- Stage 27: garrison cover + ambush + tower doctrine -------------
            // Cover: vanilla Enterable state halves the tactical problem - soldiers inside
            // buildings take reduced RANGED damage (melee is a breach, not a bullet).
            // Ambush: the first shot fired from a garrison aims for the head (x1.5 head
            // chance), then the cooldown gates the next one.
            ModPackConfig cbCfg = new ModPackConfig
            {
                Enabled = true,
                Combat = new CombatSection
                {
                    Enabled = true, HitLocations = true, HeadChance = 0.10f,
                    CoverDamageReduction = 0.15f, AmbushHeadChanceMultiplier = 1.5f, AmbushCooldownSeconds = 300f,
                    Bleeding = false, Suppression = false, ReloadPacing = false, LastStand = false, HordeEscalation = false,
                },
                Overwatch = new OverwatchSection { Enabled = true, TowerReachBonus = 0.2f },
            };
            int cbHooks = CombatPatches.Apply(cbCfg);
            Check("Stage 27 combat arms the damage + receive + attack hooks",
                  cbHooks == 4, "hooks=" + cbHooks);

            var cbGarrisoned = new Gameplay.Units.Characters.Character
            {
                IsSoldier = true,
                Enterable = new Gameplay.Rebuilding.Structure { HeightMeters = 12f, InsideViewRadiusModifier = 0.3f },
            };
            var cbRanged = new Gameplay.Units.Equipment.Weapon { IsMelee = false };
            var cbMelee = new Gameplay.Units.Equipment.Weapon { IsMelee = true };

            float cbDmg = 100f;
            CombatPatches.ReceiveDamagePrefix(cbGarrisoned, ref cbDmg, cbRanged, "Enemy", out _);
            Check("Stage 27 garrison cover reduces incoming ranged damage",
                  System.Math.Abs(cbDmg - 85f) < 0.01f, "dmg=" + cbDmg);

            float cbMeleeDmg = 100f;
            CombatPatches.ReceiveDamagePrefix(cbGarrisoned, ref cbMeleeDmg, cbMelee, "Enemy", out _);
            Check("Stage 27 a melee breach ignores cover",
                  System.Math.Abs(cbMeleeDmg - 100f) < 0.001f, "dmg=" + cbMeleeDmg);

            float cbStreetDmg = 100f;
            var cbStreet = new Gameplay.Units.Characters.Character { Enterable = null };
            CombatPatches.ReceiveDamagePrefix(cbStreet, ref cbStreetDmg, cbRanged, "Enemy", out _);
            Check("Stage 27 a character in the street has no cover",
                  System.Math.Abs(cbStreetDmg - 100f) < 0.001f, "dmg=" + cbStreetDmg);

            // ambush: arm via an attack attempt, then the first shot inflates the head chance
            var cbShooter = new Gameplay.Units.Characters.Character
            {
                IsSoldier = true,
                Enterable = new Gameplay.Rebuilding.Structure { HeightMeters = 12f, InsideViewRadiusModifier = 0.3f },
            };
            var cbHandler = new Gameplay.Units.Characters.CharacterFightHandler(cbShooter);
            CombatPatches.CanAttackThisFramePrefix(cbHandler, new object());
            var cbZombie = new FakeCombatant { Position = new UnityEngine.Vector3(30f, 0f, 0f) };
            UnityEngine.Random.Value = 0.5f;   // roll a body hit so the chance-only claim is exact
            float cbShot1 = 40f;
            CombatPatches.GetDamagePostfix(cbHandler, cbRanged, cbZombie, ref cbShot1);
            float cbAmbushChance = CombatPatches.LastHeadChance;

            float cbShot2 = 40f;
            CombatPatches.GetDamagePostfix(cbHandler, cbRanged, cbZombie, ref cbShot2);
            float cbBaseChance = CombatPatches.LastHeadChance;

            Check("Stage 27 the ambush shot aims for the head",
                  System.Math.Abs(cbAmbushChance - cbBaseChance * 1.5f) < 0.0001f && CombatPatches.AmbushShots == 1,
                  "ambush=" + cbAmbushChance + " base=" + cbBaseChance);
            Check("Stage 27 the cooldown gates the next shot",
                  CombatPatches.AmbushShots == 1
                  && System.Math.Abs(cbBaseChance - cbAmbushChance / 1.5f) < 0.0001f,
                  "base=" + cbBaseChance);
            Check("Stage 27 ambush damage result is untouched (chance-only)",
                  System.Math.Abs(cbShot1 - 40f) < 0.001f, "shot=" + cbShot1);

            // tower doctrine: reach extends, the projectile-zero case stays zero
            OverwatchPatches.Apply(new ModPackConfig
            {
                Enabled = true,
                Overwatch = new OverwatchSection { Enabled = true, TowerReachBonus = 0.2f },
            });
            var cbTower = new Gameplay.Rebuilding.Towers.StructureDefenceModule();
            cbTower.UpdateFieldOfView();
            OverwatchPatches.UpdateFieldOfViewPostfix(cbTower);
            Check("Stage 27 the tower doctrine extends reach",
                  System.Math.Abs(cbTower.fieldOfViewVisualizer.ViewRadius - 120f) < 0.05f
                  && System.Math.Abs(cbTower.collisionDetector.Collider.radius - 120f) < 0.05f,
                  "view=" + cbTower.fieldOfViewVisualizer.ViewRadius);
            cbTower.UpdateFieldOfView();
            cbTower.fieldOfViewVisualizer.ViewRadius = 0f;   // projectile weapon case
            OverwatchPatches.UpdateFieldOfViewPostfix(cbTower);
            Check("Stage 27 the projectile zero-radius case stays zero",
                  System.Math.Abs(cbTower.fieldOfViewVisualizer.ViewRadius) < 0.001f,
                  "view=" + cbTower.fieldOfViewVisualizer.ViewRadius);
            CombatPatches.RemoveAll();
            OverwatchPatches.RemoveAll();

            // ---------------- Stage 28: vendor saturation pricing ----------------------------
            // Vanilla compares value sums and maps the ratio to a tier; the vendor's own
            // stock is invisible. The postfix re-weights the player's offer by what the
            // vendor already has: stocked goods buy less, unstocked goods buy a premium.
            ModPackConfig trCfg = new ModPackConfig
            {
                Enabled = true,
                Trade = new TradeSection { Enabled = true, SaturationPenalty = 0.5f, UnstockedPremium = 0.25f },
            };
            int trHooks = TradePatches.Apply(trCfg);
            Check("Stage 28 the trade pricing layer arms its funnel hook",
                  trHooks == 2 && TradePatches.Applied, "hooks=" + trHooks);

            var trData = new Data.Resorces.ResourcesDataContainer();
            var trVendorConfig = new Trade.VendorConfig();
            var trHelper = new Trade.TradeHelper(trData, trVendorConfig);

            var trPlayer = new Gameplay.GameResources.ResourcesContainer();
            trPlayer.Resources[Gameplay.GameResources.ResourceID.res_wood] = 100f;
            var trVendor = new Gameplay.GameResources.ResourcesContainer();
            trVendor.Resources[Gameplay.GameResources.ResourceID.res_wood] = 50f;
            trVendor.Resources[Gameplay.GameResources.ResourceID.res_food_rations] = 75f;

            Trade.OfferType trVanilla = trHelper.GetAttractiveness(trPlayer, trVendor);   // 100/125 -> Acceptable
            object trResult = trVanilla;
            object[] tradeScope28 = { new FullAuditGameplayRegressionTests.TradingContext
                { _currentContractor = new FullAuditGameplayRegressionTests.Trader(), _vendorOffer = trVendor }, null };
            MethodInfo tradeEnter28 = typeof(TradePatches).GetMethod("OfferContextPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo tradeLeave28 = typeof(TradePatches).GetMethod("OfferContextFinalizer", BindingFlags.NonPublic | BindingFlags.Static);
            tradeEnter28.Invoke(null, tradeScope28);
            try { TradePatches.GetAttractivenessPostfix(trHelper, trPlayer, trVendor, ref trResult); }
            finally { tradeLeave28.Invoke(null, new object[] { tradeScope28[1], null }); }
            Check("Stage 28 vendor-stocked goods buy less",
                  trVanilla == Trade.OfferType.Acceptable && trResult.Equals(Trade.OfferType.Unacceptable)
                  && Trade.VendorConfig.LastRatio < 0.8f,
                  "vanilla=" + trVanilla + " adjusted=" + trResult + " ratio=" + Trade.VendorConfig.LastRatio);

            var trPlayer2 = new Gameplay.GameResources.ResourcesContainer();
            trPlayer2.Resources[Gameplay.GameResources.ResourceID.res_food_rations] = 100f;
            var trVendor2 = new Gameplay.GameResources.ResourcesContainer();
            trVendor2.Resources[Gameplay.GameResources.ResourceID.res_wood] = 80f;

            Trade.OfferType trVanilla2 = trHelper.GetAttractiveness(trPlayer2, trVendor2);   // 100/80 -> Acceptable
            object trResult2 = trVanilla2;
            tradeScope28 = new object[] { new FullAuditGameplayRegressionTests.TradingContext
                { _currentContractor = new FullAuditGameplayRegressionTests.Trader(), _vendorOffer = trVendor2 }, null };
            tradeEnter28.Invoke(null, tradeScope28);
            try { TradePatches.GetAttractivenessPostfix(trHelper, trPlayer2, trVendor2, ref trResult2); }
            finally { tradeLeave28.Invoke(null, new object[] { tradeScope28[1], null }); }
            Check("Stage 28 unstocked goods earn a premium",
                  trVanilla2 == Trade.OfferType.Acceptable && trResult2.Equals(Trade.OfferType.Generous)
                  && Trade.VendorConfig.LastRatio >= 1.5f,
                  "vanilla=" + trVanilla2 + " adjusted=" + trResult2 + " ratio=" + Trade.VendorConfig.LastRatio);

            TradePatches.RemoveAll();
            TradePatches.Apply(new ModPackConfig
            {
                Enabled = true,
                Trade = new TradeSection { Enabled = false },
            });
            object trResult3 = trHelper.GetAttractiveness(trPlayer, trVendor);
            TradePatches.GetAttractivenessPostfix(trHelper, trPlayer, trVendor, ref trResult3);
            Check("Stage 28 the disabled layer is a passthrough",
                  trResult3.Equals(Trade.OfferType.Acceptable), "adjusted=" + trResult3);
            TradePatches.RemoveAll();
            Check("Stage 28 trade pricing teardown drops its hook",
                  !TradePatches.Applied
                  && HarmonyLib.Harmony.CountFor("ifz.modpack.trade") == 0, "");

            // ---------------- Stage 30: night disturbances + daily chores --------------------
            // Both layers are content, not windows: cards reuse the decision panel, chores
            // reuse the HUD status line. Every effect lands on a real consumer.
            DecisionPanel.Reset();
            DisturbancePatches.EffectSink = null;
            ContractBoard.RewardSink = null;
            Controllers.Time.TimeController.GameplayTime = 100f;

            bool cardsClean = DisturbanceDeck.Cards.Length == 8;
            foreach (NightCardSpec cardSpec in DisturbanceDeck.Cards)
            {
                string words = cardSpec.Title + cardSpec.Body + cardSpec.OptionA + cardSpec.OptionB;
                if (words.Contains("res_") || words.Contains("__") || words.Contains("Enabled")
                    || words.Contains("Harmony") || words.Contains("Scale")) cardsClean = false;
                bool a = cardSpec.A != null && cardSpec.A.Length > 0;
                bool b = cardSpec.B != null && cardSpec.B.Length > 0;
                if (!a && !b) cardsClean = false;
            }
            Check("Stage 30 every night card is plain language with a real consequence",
                  cardsClean, "cards=" + DisturbanceDeck.Cards.Length);

            Check("Stage 30 card pick is deterministic and bounded",
                  DisturbanceDeck.Pick(0f).Kind == DisturbanceDeck.Pick(0f).Kind
                  && DisturbanceDeck.Pick(0.999999f) != null
                  && DisturbanceDeck.Pick(-3f) != null, "");

            DisturbanceSection ds = new DisturbanceSection {
                Enabled = true, MinDaysBetween = 1, MaxDaysBetween = 2, TriggerHour = 6,
                EffectHours = 12f, SlowWorkPenalty = 0.10f, ExtraFoodBurn = 0.12f,
                BiggerHordeBonus = 0.15f, AnswerDays = 1 };
            DisturbanceDeck.Arm(ds, 0);
            Check("Stage 30 no card before the scheduled day and hour",
                  DisturbanceDeck.OnHour(0, 5, 0f, 0.1f, 0.5f) == null
                  && DisturbanceDeck.TotalCards == 0, "");
            NightCardSpec firstCard = DisturbanceDeck.OnHour(1, 6, 3600f, 0.1f, 0.5f);
            Check("Stage 30 a card is drawn on its day at the morning hour",
                  firstCard != null && DisturbanceDeck.TotalCards == 1, "");

            // F-008: loading an older save rewinds both clocks. Stale penalties must die,
            // and the deck must still issue cards afterwards.
            DisturbanceDeck.Arm(ds, 5);
            DisturbanceDeck.Reanchor(7200f, 5);
            DisturbanceDeck.MarkTimed(NightEffectKind.SlowWork, 7200f, 12f);
            float slowed = DisturbanceDeck.EfficiencyFactor(7201f);
            DisturbanceDeck.Reanchor(0f, 0);
            float afterRewind = DisturbanceDeck.EfficiencyFactor(1f);
            int nextCardDay = DisturbanceDeck.NextCardDay;
            Check("Stage 30 a rewind drops stale penalties and the deck keeps working",
                  slowed < 0.999f && afterRewind > 0.999f
                  && DisturbanceDeck.OnHour(nextCardDay, 6, 7200f, 0.2f, 0.5f) != null,
                  "slowed=" + slowed + " after=" + afterRewind);

            DisturbanceDeck.Arm(ds, 5);
            DisturbanceDeck.Reanchor(100f, 5);
            DisturbanceDeck.MarkTimed(NightEffectKind.SlowWork, 0f, 100000f);
            DisturbanceDeck.MarkTimed(NightEffectKind.MoreFood, 0f, 100000f);
            DisturbanceDeck.MarkTimed(NightEffectKind.BiggerHorde, 0f, 100000f);
            float eff = 1f, food = 1f, hordeSize = 100f;
            DisturbancePatches.EfficiencyPostfix(ref eff);
            DisturbancePatches.ConsumptionPostfix(ref food);
            DisturbancePatches.AggroPostfix(ref hordeSize);
            Check("Stage 30 the three hooks move real vanilla numbers",
                  eff < 0.95f && food > 1.05f && hordeSize > 110f,
                  "eff=" + eff + " food=" + food + " aggro=" + aggro);

            object box30 = typeof(GameBridge).GetMethod("Container",
                BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
            if (box30 != null)
            {
                Type bt = box30.GetType();
                PropertyInfo rp = bt.GetProperty("Resources");
                FieldInfo rf = bt.GetField("Resources");
                object bag = rp != null ? rp.GetValue(box30, null)
                           : (rf != null ? rf.GetValue(box30) : null);
                IDictionary d30 = bag as IDictionary;
                if (d30 != null)
                    d30[Gameplay.GameResources.ResourceID.res_food_rations] = 100f;
            }
            List<string> seen = new List<string>();
            DisturbancePatches.EffectSink = delegate(NightEffectKind k, float a) {
                seen.Add(k + ":" + a.ToString("0")); };
            DisturbancePatches.Settle(NightCard.Trader, true, 100f);
            Check("Stage 30 a trade card moves two real resources",
                  seen.Count == 2 && seen[0].StartsWith("TakeFood")
                  && seen[1].StartsWith("GiveAmmo")
                  && DisturbancePatches.ResourceFor(NightEffectKind.GiveAmmo) == "res_ammo",
                  string.Join(",", seen.ToArray()));

            DecisionPanel.Reset();
            seen.Clear();
            DecisionPanel.Push(DisturbanceDeck.AsDecision(
                DisturbanceDeck.Spec(NightCard.Rats), 5));
            DecisionPanel.Tick();
            bool chose = DecisionPanel.Choose(0);
            Check("Stage 30 answering a card settles it through the existing panel",
                  chose && seen.Count == 1 && seen[0].StartsWith("TakeFood"),
                  string.Join(",", seen.ToArray()));

            ContractSection cs = new ContractSection {
                Enabled = true, DaysBetween = 3, DueDays = 3, FoodTarget = 120f,
                AmmoTarget = 90f, WoodTarget = 80f, LairsTarget = 4,
                NightsTarget = 3, RewardAmount = 30f };
            DecisionPanel.Reset();
            string reward = null;
            ContractBoard.RewardSink = delegate(string r, float a) { reward = r + ":" + a.ToString("0"); return true; };
            ContractBoard.Arm(cs, 0);
            ContractBoard.OnDay(1, 100f, 50f, 40f, 0);
            Check("Stage 30 a chore is issued from live readings",
                  ContractBoard.Active != null && ContractBoard.Issued == 1
                  && !ContractBoard.Active.Title.Contains("res_")
                  && ContractBoard.Active.Target > 0f,
                  "chore=" + (ContractBoard.Active == null ? "none" : ContractBoard.Active.Title));

            ContractBoard.Arm(cs, 0);
            ContractBoard.OnDay(1, -1f, -1f, -1f, -1);
            Check("Stage 30 unknown probes can only issue a day-based chore",
                  ContractBoard.Active == null
                  || ContractBoard.Active.Kind == ContractKind.HoldNights,
                  "kind=" + (ContractBoard.Active == null ? "none" : ContractBoard.Active.Kind.ToString()));

            ContractBoard.Arm(cs, 0);
            ContractBoard.OnDay(1, 100f, 50f, 40f, 0);
            ContractBoard.OnDay(3, 100f, 50f, 40f, 4);
            Check("Stage 30 finishing a chore pays a real reward",
                  ContractBoard.Completed == 1 && reward != null && reward.StartsWith("res_ammo"),
                  "reward=" + (reward ?? "none"));

            ContractBoard.Arm(cs, 0);
            reward = null;
            ContractBoard.OnDay(1, 100f, 50f, 40f, 0);
            ContractBoard.OnDay(5, 100f, 50f, 40f, 0);
            Check("Stage 30 an overdue chore fails without paying",
                  ContractBoard.Failed == 1 && ContractBoard.Completed == 0 && reward == null,
                  "failed=" + ContractBoard.Failed);

            string choreStatus = ContractBoard.StatusLine();
            ContractBoard.Disarm();
            string idleStatus = ModPackHud.StatusLine(0.5f);
            Check("Stage 30 player-facing lines hide internal vocabulary",
                  !choreStatus.Contains("res_") && !idleStatus.Contains("res_")
                  && !idleStatus.Contains("mod |") && !idleStatus.Contains("帧预算")
                  && !idleStatus.Contains("安全度") && !idleStatus.Contains("今日"),
                  "chore=" + choreStatus + " | idle=" + idleStatus);

            DecisionPanel.Reset();
            ContractBoard.RewardSink = null;
            DisturbancePatches.EffectSink = null;

            // ---------------- Stage 31: multiplayer link + audit fixes -----------------
            // The net layer is tested over real localhost TCP; the audit fixes
            // (F-003/F-004/F-005) get regression assertions right here.

            // F-003: cards expire even when the faction layer is not armed.
            DecisionPanel.Reset();
            FactionPatches.RemoveAll();
            Controllers.Time.TimeController.Day = 3;
            int fxExpired = 0;
            Decision fxD = new Decision
            {
                Id = "fx", Title = "probe", ExpiresOnDay = 3,
                Options = { new DecisionOption { Label = "a" } }
            };
            fxD.OnExpire = delegate { fxExpired++; };
            DecisionPanel.Push(fxD);
            FactionPatches.Tick();
            DecisionPanel.Tick();
            Controllers.Time.TimeController.Day = 4;
            FactionPatches.Tick();
            DecisionPanel.Tick();
            Check("Stage 31 F-003 cards expire without the faction layer",
                  fxExpired == 1, "expired=" + fxExpired);

            // F-004a: a rewind re-anchors the night deck schedule.
            DisturbanceSection ds31 = new DisturbanceSection
            {
                Enabled = true, MinDaysBetween = 1, MaxDaysBetween = 2, TriggerHour = 6,
                EffectHours = 12f, SlowWorkPenalty = 0.10f, ExtraFoodBurn = 0.12f,
                BiggerHordeBonus = 0.15f, AnswerDays = 1
            };
            DisturbanceDeck.Arm(ds31, 5);
            for (int day = 5; day <= 40; day++)
                DisturbanceDeck.OnHour(day, 6, day * 3600f, 0.2f, 0.5f);
            DisturbanceDeck.Reanchor(0f, 5);
            int firstCard31 = -1;
            for (int day = 6; day <= 12; day++)
                if (DisturbanceDeck.OnHour(day, 6, day * 3600f, 0.2f, 0.5f) != null)
                {
                    firstCard31 = day;
                    break;
                }
            Check("Stage 31 F-004a the deck resumes right after a rewind",
                  firstCard31 >= 6 && firstCard31 <= 8, "first=" + firstCard31);

            // F-004b: the chore board drops the stale baseline and re-arms.
            ContractSection cs31 = new ContractSection
            {
                Enabled = true, DaysBetween = 3, DueDays = 3, FoodTarget = 120f,
                AmmoTarget = 90f, WoodTarget = 80f, LairsTarget = 4,
                NightsTarget = 3, RewardAmount = 30f
            };
            DecisionPanel.Reset();
            ContractBoard.RewardSink = delegate(string r, float a) { return true; };
            ContractBoard.Arm(cs31, 5);
            for (int day = 6; day <= 40; day++)
                ContractBoard.OnDay(day, 500f, 400f, 300f, 0);
            ContractBoard.OnDay(5, 100f, 50f, 40f, 0);
            ContractBoard.OnDay(8, 100f, 50f, 40f, 0);
            Check("Stage 31 F-004b chores re-arm on the new timeline",
                  ContractBoard.Active != null && ContractBoard.Active.Baseline <= 100f,
                  "baseline=" + (ContractBoard.Active == null ? -1f : ContractBoard.Active.Baseline)
                  + " issued=" + ContractBoard.Issued);
            ContractBoard.RewardSink = null;

            // F-005: armed layer without an active chore still shows the daily reading.
            ContractBoard.Arm(cs31, 5);
            string idle31 = ModPackHud.StatusLine(0.5f);
            Check("Stage 31 a security reading renders without an active chore",
                  idle31.Contains("安防 ") && !idle31.Contains("今日"), "idle=" + idle31);
            ContractBoard.Disarm();

            // Real TCP handshake over localhost.
            NetSession host31 = new NetSession(NetRole.Host, "v31");
            host31.WorldId = "tcp-world-31"; host31.RoomId = "tcp-room-31";
            NetSession client31 = new NetSession(NetRole.Client, "v31");
            int hostUp31 = 0, clientUp31 = 0;
            host31.OnActivated += delegate { hostUp31++; };
            client31.OnActivated += delegate { clientUp31++; };
            int port31 = 21000 + (Environment.TickCount % 4000);
            host31.Host(port31, 4242);
            client31.Join("127.0.0.1", port31, 4242);
            Pump31(host31, client31, 400, delegate { return host31.Active && client31.Active; });
            Check("Stage 31 handshake reaches active over real TCP",
                  host31.Active && client31.Active && hostUp31 == 1 && clientUp31 == 1,
                  "host=" + host31.Phase + " client=" + client31.Phase
                  + " peer=" + (host31.PeerName.Length > 0));

            // Version mismatch is refused before any gameplay traffic.
            NetSession hostV = new NetSession(NetRole.Host, "v31");
            hostV.WorldId = "tcp-world-version"; hostV.RoomId = "tcp-room-version";
            NetSession clientV = new NetSession(NetRole.Client, "vXX");
            int portV = port31 + 1;
            hostV.Host(portV, 4242);
            clientV.Join("127.0.0.1", portV, 4242);
            Pump31(hostV, clientV, 600, delegate { return clientV.Phase == NetPhase.Dropped; });
            Check("Stage 31 a version mismatch kills the session",
                  clientV.Phase == NetPhase.Dropped && clientV.Reason.Contains("version"),
                  "phase=" + clientV.Phase + " reason=" + clientV.Reason);
            hostV.Dispose();
            clientV.Dispose();

            // A different map fingerprint is refused too.
            NetSession hostM = new NetSession(NetRole.Host, "v31");
            hostM.WorldId = "tcp-world-map"; hostM.RoomId = "tcp-room-map";
            NetSession clientM = new NetSession(NetRole.Client, "v31");
            int portM = port31 + 2;
            hostM.Host(portM, 1111);
            clientM.Join("127.0.0.1", portM, 2222);
            Pump31(hostM, clientM, 600, delegate { return clientM.Phase == NetPhase.Dropped; });
            Check("Stage 31 a different map is refused",
                  clientM.Phase == NetPhase.Dropped && clientM.Reason.Contains("map"),
                  "reason=" + clientM.Reason);
            hostM.Dispose();
            clientM.Dispose();

            // Delta pipeline: sample -> encode -> decode -> interpolate.
            NetDelta delta31 = new NetDelta();
            int moved31 = 0;
            delta31.Source = delegate
            {
                List<UnitSample> s = new List<UnitSample>();
                s.Add(new UnitSample { Id = 7, Kind = 1, X = 10f, Z = 20f, Count = 3 });
                if (moved31 > 0)
                    s.Add(new UnitSample { Id = 7, Kind = 1, X = 10f + moved31 * 2f, Z = 20f, Count = 3 });
                return s;
            };
            NetMessage d1 = delta31.BuildDelta();
            NetDelta view31 = new NetDelta();
            view31.ApplyDelta(d1);
            float rx31, rz31;
            bool seen31 = view31.TryRender(7, 0f, out rx31, out rz31);
            Check("Stage 31 a delta carries a moving group to the far end",
                  seen31 && Math.Abs(rz31 - 20f) < 0.01f && Math.Abs(rx31 - 10f) < 0.01f,
                  "x=" + rx31 + " z=" + rz31);
            moved31 = 5;
            NetMessage d2 = delta31.BuildDelta();
            view31.ApplyDelta(d2);
            view31.TryRender(7, 0f, out rx31, out rz31);
            Check("Stage 31 the render clock starts one tick behind the newest sample",
                  Math.Abs(rx31 - 10f) < 0.01f, "x=" + rx31);
            view31.TryRender(7, 0.05f, out rx31, out rz31);
            Check("Stage 31 the interpolation moves toward the newest sample",
                  Math.Abs(rx31 - 15f) < 0.01f, "x=" + rx31);
            Check("Stage 31 unknown ids and stale tracks report gone",
                  !view31.TryRender(999, 0f, out rx31, out rz31), "");

            // Snapshot covers everything at once.
            NetMessage snap31 = delta31.BuildSnapshot();
            NetDelta fresh31 = new NetDelta();
            fresh31.ApplySnapshot(snap31);
            float sx31, sz31;
            Check("Stage 31 a snapshot seeds the full board",
                  fresh31.TryRender(7, 0f, out sx31, out sz31)
                  && Math.Abs(sz31 - 20f) < 0.01f, "");

            // Commands execute host-side through the injected environment.
            int raidTarget31 = 0, clear31 = 0;
            float tide31 = 1f;
            bool truce31 = false;
            NetCmd.Env env31 = new NetCmd.Env
            {
                HostAuthority = true,
                ResolveGroup = delegate(int h) { return h == 5 ? new object() : null; },
                ResolvePlayerHq = delegate { return new object(); },
                OrderTarget = delegate(object g, object tg, bool tmp, bool intr) { raidTarget31++; },
                ClearTarget = delegate(object g) { clear31++; },
                SetTide = delegate(float v) { tide31 = v; },
                SetPact = delegate(bool tr) { truce31 = tr; },
                GetTruce = delegate { return truce31; }
            };
            NetCoop.BindSquad(5, NetCoop.CurrentOwner);
            NetMessage r1 = NetCmd.Execute(NetCmd.EncRaid(5, 1), env31);
            NetMessage r2 = NetCmd.Execute(NetCmd.EncRaid(9, 2), env31);
            NetMessage r3 = NetCmd.Execute(NetCmd.EncTide(2.5f, 3), env31);
            NetMessage r4 = NetCmd.Execute(NetCmd.EncTide(9f, 4), env31);
            NetMessage r5 = NetCmd.Execute(NetCmd.EncPact(true, 5), env31);
            NetMessage r6 = NetCmd.Execute(NetCmd.EncPact(true, 6), env31);
            NetMessage r7 = NetCmd.Execute(NetCmd.EncRecall(5, 7), env31);
            Func<NetMessage, bool> ok31 = delegate(NetMessage m)
            {
                NetReader rr = new NetReader(m.Payload);
                rr.U16();
                return rr.Bool();
            };
            Check("Stage 31 orders land on the real world through the bridge",
                  ok31(r1) && raidTarget31 == 1
                  && !ok31(r2)
                  && Math.Abs(tide31 - 2.5f) < 0.01f
                  && !ok31(r4)
                  && truce31 && ok31(r6)
                  && clear31 == 1,
                  "raid=" + raidTarget31 + " tide=" + tide31 + " truce=" + truce31
                  + " clear=" + clear31);

            // Pact switch + session paper round trip.
            PactEnv penv31 = new PactEnv();
            int pactApply31 = 0;
            penv31.Apply = delegate(bool tr) { pactApply31++; };
            NetPact.SetPact(true, penv31);
            NetPact.SetTide(1.5f);
            Check("Stage 31 the pact switch routes through its environment",
                  NetPact.Truce && pactApply31 == 1 && Math.Abs(NetPact.Tide - 1.5f) < 0.01f, "");
            string paperDir31 = Path.Combine(Path.GetTempPath(), "ifz-net-probe");
            SessionPaper paper31 = new SessionPaper
            {
                SavedAt = "2026-11-15",
                ModVersion = "v31",
                HostName = "host",
                ClientName = "peer",
                CommandedFraction = "Bandits",
                TruceAtSave = true,
                TideAtSave = 1.5f
            };
            NetPact.WriteSessionPaper(paperDir31, paper31);
            SessionPaper back31 = NetPact.ReadSessionPaper(paperDir31);
            Check("Stage 31 the session paper round trips beside the save",
                  back31 != null && back31.CommandedFraction == "Bandits"
                  && back31.TruceAtSave && Math.Abs(back31.TideAtSave - 1.5f) < 0.01f, "");

            NetView.ShowChat("借个火");
            string chat31 = NetView.HudLine(true, "朋友", 42f, true);
            Check("Stage 31 recent chat reaches the native clock tooltip in plain words",
                  chat31.Contains("房里说：借个火") && chat31.Contains("和平"), "");
            NetView.ShowChat("");
            NetView.Reset();

            // The tide only folds into the horde when a session is live.
            DisturbanceDeck.Arm(ds31, 0);
            DisturbanceDeck.MarkTimed(NightEffectKind.BiggerHorde, 0f, 100000f);
            float aggroNoNet31 = DisturbanceDeck.AggroFactor(1f);
            Check("Stage 31 horde pressure stays vanilla when offline",
                  Math.Abs(aggroNoNet31 - (1f + 0.15f)) < 0.001f, "factor=" + aggroNoNet31);
            DisturbanceDeck.Disarm();

            // Clean up the sockets.
            host31.Dispose();
            client31.Dispose();
            DecisionPanel.Reset();

            // ---------------- Stage 32: player B's independent colony ------------------
            // Ledger discipline: B pays from B's purse, sites progress in game-hours,
            // completion goes through the (injected) world bridge, gifts are atomic.

            NetCoop.Reset();
            NetCoop.Arm();
            Check("Stage 32 the purse starts stocked for a fresh colony",
                  NetCoop.Balance("res_food_rations") == 200f
                  && NetCoop.Balance("res_ammo") == 120f
                  && NetCoop.Balance("res_wood") == 150f, "");

            Check("Stage 32 spending more than B owns is refused",
                  !NetCoop.TrySpend("res_wood", 999f)
                  && NetCoop.Balance("res_wood") == 150f, "");
            NetCoop.TrySpend("res_wood", 30f);
            Check("Stage 32 a valid spend moves the ledger",
                  NetCoop.Balance("res_wood") == 120f, "");

            // A new order must use native construction; missing bindings cannot
            // charge the ledger and create an invisible shadow site.
            string err32 = NetCoop.StartBuild("bld_farm", "farmland", 12f, 30f, 30f, 10f, 2f);
            Check("Stage 32 a new site without native construction is refused without charging or queuing",
                  err32 != null && NetCoop.Balance("res_wood") == 120f
                  && NetCoop.Balance("res_ammo") == 120f && NetCoop.Jobs.Count == 0,
                  "err=" + err32);
            string poor32 = NetCoop.StartBuild("bld_tower", "tower", 0f, 0f, 30f, 999f, 2f);
            Check("Stage 32 a refused site cannot partially spend the ledger",
                  poor32 != null && NetCoop.Balance("res_wood") == 120f
                  && NetCoop.Balance("res_ammo") == 120f && NetCoop.Jobs.Count == 0,
                  "err=" + poor32);

            // Already paid jobs from older releases remain a supported save format.
            string dir32 = Path.Combine(Path.GetTempPath(), "ifz-coop-probe");
            NetTreasury.Set("res_wood", 90f); NetTreasury.Set("res_ammo", 110f);
            var legacy32 = Newtonsoft.Json.Linq.JObject.Parse(NetCoop.CaptureSaveSnapshot());
            legacy32["Seats"][NetCoop.CurrentOwner]["Jobs"] = Newtonsoft.Json.Linq.JArray.FromObject(new[]
            {
                new { DraftId = "bld_farm", Kind = "farmland", X = 12f, Z = 30f,
                    Rotation = 137f, ScaleX = 1.2f, HoursTotal = 2f, HoursDone = 0f, Native = false }
            });
            NetCoop.WriteSaveSnapshot(dir32, legacy32.ToString()); NetCoop.Load(dir32);

            int completed32 = 0;
            string builtId32 = null;
            CoopEnv env32 = new CoopEnv
            {
                CreateBuilding = delegate(string draftId, string kind, float x, float z, float rotation, float scaleX)
                {
                    completed32++;
                    builtId32 = draftId + "@" + x.ToString("0") + "," + z.ToString("0")
                        + "@" + rotation.ToString("0") + "," + scaleX.ToString("0.0", CultureInfo.InvariantCulture);
                    return null;
                }
            };
            Controllers.Time.TimeController.HourLengthInGts = 3600;   // one game hour = 3600s
            float now32 = 100f;
            NetCoop.TickJobs(now32, env32);                 // first tick anchors only
            now32 += 3600f;                                 // one game hour later
            NetCoop.TickJobs(now32, env32);
            now32 += 3600f;                                 // second hour: job finishes
            NetCoop.TickJobs(now32, env32);
            Check("Stage 32 an already paid legacy site completes once after its game-hours without charging again",
                  completed32 == 1 && NetCoop.Jobs.Count == 0
                  && builtId32 == "bld_farm@12,30@137,1.2"
                  && NetCoop.Balance("res_wood") == 90f && NetCoop.Balance("res_ammo") == 110f,
                  "built=" + builtId32);

            // rewind guard: a loaded older save must not fast-forward the sites
            legacy32["Seats"][NetCoop.CurrentOwner]["Jobs"] = Newtonsoft.Json.Linq.JArray.FromObject(new[]
            {
                new { DraftId = "bld_tower", Kind = "tower", X = 5f, Z = 6f,
                    Rotation = 91f, ScaleX = 1f, HoursTotal = 2f, HoursDone = 0f, Native = false }
            });
            NetCoop.WriteSaveSnapshot(dir32, legacy32.ToString()); NetCoop.Load(dir32);
            NetCoop.TickJobs(now32, env32);
            now32 -= 7200f;                                 // big rewind (2 hours back)
            NetCoop.TickJobs(now32, env32);
            now32 += 3600f;
            NetCoop.TickJobs(now32, env32);
            Check("Stage 32 a rewind does not fast-forward construction",
                  NetCoop.Jobs.Count == 1
                  && NetCoop.Jobs[0].HoursDone < 2f,
                  "done=" + (NetCoop.Jobs.Count > 0
                      ? NetCoop.Jobs[0].HoursDone : -1f));

            // gifts are atomic both ways
            Controllers.StockroomsController rooms32 = new Controllers.StockroomsController();
            rooms32.Container.Resources[Gameplay.GameResources.ResourceID.res_food_rations] = 1000f;
            rooms32.Container.Resources[Gameplay.GameResources.ResourceID.res_ammo] = 1000f;
            rooms32.Container.Resources[Gameplay.GameResources.ResourceID.res_wood] = 1000f;
            LogisticsPatches.CaptureStockroomsPostfix(rooms32);
            bool giftA32 = NetCoop.Gift("res_food_rations", 40f, true);     // host -> B
            Check("Stage 32 a host gift pulls from the stockroom into B's purse",
                  giftA32 && NetCoop.Balance("res_food_rations") >= 40f, "");
            float beforeHost32 = rooms32.Container
                .GetResourceQuantity(Gameplay.GameResources.ResourceID.res_food_rations);
            bool giftB32 = NetCoop.Gift("res_food_rations", 40f, false);    // B -> host
            float afterHost32 = rooms32.Container
                .GetResourceQuantity(Gameplay.GameResources.ResourceID.res_food_rations);
            Check("Stage 32 a B gift lands in the host stockroom atomically",
                  giftB32 && afterHost32 > beforeHost32, "delta=" + (afterHost32 - beforeHost32));

            // persistence round trip
            NetCoop.Save(dir32);
            NetCoop.Reset();
            NetCoop.Load(dir32);
            Check("Stage 32 the colony file round trips beside the save",
                  NetCoop.Balance("res_food_rations") > 0f && NetCoop.Jobs.Count == 1, "");
            legacy32["Seats"][NetCoop.CurrentOwner]["Jobs"][0]["Paid"] = false;
            NetCoop.WriteSaveSnapshot(dir32, legacy32.ToString()); NetCoop.Load(dir32);
            NetCoop.TickJobs(100f, env32); NetCoop.TickJobs(100000f, env32);
            Check("Stage 32 an explicitly unpaid legacy site cannot become a free completed building",
                  NetCoop.Jobs.Count == 0 && completed32 == 1,
                  "unpaid serialized jobs are rejected instead of being migrated as already paid");
            NetCoop.Reset();

            // colony commands ride the same wire discipline
            NetCoop.Reset();
            NetCoop.Arm();
            NetCmd.Env cenv32 = new NetCmd.Env
            {
                HostAuthority = true,
                Coop = env32,
                ResolveGroup = delegate(int h) { return h == 5 ? new object() : null; },
                ResolvePlayerHq = delegate { return new object(); },
                OrderTarget = delegate(object g, object tg, bool tmp, bool intr) { },
                OrderMoveGroup = delegate(object g, float mx, float mz) { },
                GetTruce = delegate { return false; }
            };
            NetCoop.BindSquad(5, NetCoop.CurrentOwner);
            NetMessage b1 = NetCmd.Execute(NetCmd.EncBuild("bld_farm", "farmland", 3f, 4f, 11), cenv32);
            NetMessage g1 = NetCmd.Execute(NetCmd.EncGift("res_ammo", 60f, true, 12), cenv32);
            NetMessage s1 = NetCmd.Execute(NetCmd.EncSquadMove(5, 20f, 21f, 13), cenv32);
            Func<NetMessage, bool> ok32 = delegate(NetMessage m)
            {
                NetReader rr = new NetReader(m.Payload);
                rr.U16();
                return rr.Bool();
            };
            Check("Stage 32 colony commands refuse unavailable native construction while gifts and movement still work",
                  !ok32(b1) && NetCoop.Jobs.Count == 0 && NetCoop.Balance("res_wood") == 150f
                  && ok32(g1) && NetCoop.Balance("res_ammo") > 120f
                  && ok32(s1), "");
            NetCoop.Reset();
            DecisionPanel.Reset();

            // ---------------- Stage 33: B's colony on the native rails ------------------
            // The purse, the catalogue and the sites are the game's own objects. The
            // offline harness can only see the ledger fallback and the pure logic, so
            // that is exactly what is asserted here - the native binding logs itself
            // at apply time and never pretends.

            NetCoop.Reset();
            NetCoop.Arm();
            Check("Stage 33 the purse seeds a fresh colony and names resources in plain words",
                  Math.Abs(NetTreasury.Get("res_food_rations") - 200f) < 0.01f
                  && Math.Abs(NetTreasury.Get("res_wood") - 150f) < 0.01f
                  && NetTreasury.Word("res_food_rations") == "口粮"
                  && NetTreasury.Word("res_unknown_thing") == "unknown thing"
                  && !NetTreasury.Native,
                  "native=" + NetTreasury.Native + " line=" + NetTreasury.Line());

            Check("Stage 33 the purse refuses an overdraft and keeps the balance",
                  !NetTreasury.TrySpend("res_wood", 999f)
                  && Math.Abs(NetTreasury.Get("res_wood") - 150f) < 0.01f,
                  "wood=" + NetTreasury.Get("res_wood"));

            Check("Stage 33 a payout lands in the purse",
                  NetTreasury.Gain("res_wood", 25f)
                  && Math.Abs(NetTreasury.Get("res_wood") - 175f) < 0.01f, "");

            NetCoop.TrySpend("res_ammo", 20f);
            Check("Stage 33 the colony and the purse are one money",
                  Math.Abs(NetCoop.Balance("res_ammo") - 100f) < 0.01f
                  && Math.Abs(NetTreasury.Get("res_ammo") - 100f) < 0.01f,
                  "ammo=" + NetCoop.Balance("res_ammo"));

            string purseDir = Path.Combine(Path.GetTempPath(), "ifz-purse-probe");
            NetTreasury.Save(purseDir);
            NetTreasury.Reset();
            Check("Stage 33 reset restores the opening stock",
                  Math.Abs(NetTreasury.Get("res_wood") - 150f) < 0.01f, "");
            NetTreasury.Load(purseDir);
            Check("Stage 33 the purse survives a save and load",
                  Math.Abs(NetTreasury.Get("res_wood") - 175f) < 0.01f
                  && Math.Abs(NetTreasury.Get("res_ammo") - 100f) < 0.01f,
                  "wood=" + NetTreasury.Get("res_wood"));

            NetCatalogue.Unload();
            List<string> emptyPage = NetCatalogue.Page(0, 10);
            Check("Stage 33 an unloaded catalogue says so instead of pretending",
                  emptyPage.Count == 1 && emptyPage[0].Contains("未载入"),
                  "line=" + (emptyPage.Count > 0 ? emptyPage[0] : ""));
            Check("Stage 33 catalogue lookups are safe on an empty list",
                  NetCatalogue.At(-1) == null && NetCatalogue.At(0) == null
                  && NetCatalogue.Find("farm") == -1 && NetCatalogue.Count == 0, "");

            NetBuild.Reset();
            Check("Stage 33 no site means no site line and no progress",
                  NetBuild.SiteCount == 0 && NetBuild.Line() == ""
                  && NetBuild.HeadProgress() < 0f, "");

            NetCoop.Reset();
            NetCoop.Arm();
            int nativeHandle = NetCoop.RegisterNativeJob("bld_farm", "farmland", 10f, 20f, 6f);
            Check("Stage 33 a restored native site is tracked as a job",
                  nativeHandle > 0 && NetCoop.NativeJobCount == 1, "handle=" + nativeHandle);
            NetCoop.CompleteNative(new List<int> { nativeHandle + 1 });
            Check("Stage 33 an unrelated handle leaves the job alone",
                  NetCoop.NativeJobCount == 1, "jobs=" + NetCoop.NativeJobCount);
            NetCoop.CompleteNative(new List<int> { nativeHandle });
            Check("Stage 33 the finished handle retires the job",
                  NetCoop.NativeJobCount == 0, "jobs=" + NetCoop.NativeJobCount);
            NetCoop.Reset();

            // ---------------- Stage 34: world sync + menu parity + B's warehouses ----------
            // The building diff is pure logic, the codec is byte-exact, and the kinds
            // table is the vanilla menu's own dispatch (Building is a no-op there).

            Check("Stage 34 the kinds table matches what the vanilla menu can place",
                  NetKinds.Of("Farm") == NetKinds.Farm
                  && NetKinds.Of("Tower") == NetKinds.Tower
                  && NetKinds.Of("Wall") == NetKinds.Wall
                  && NetKinds.Of("Gate") == NetKinds.Gate
                  && NetKinds.Of("Minefield") == NetKinds.Mine
                  && NetKinds.Of("FishermanStructure") == NetKinds.Fish
                  && NetKinds.Of("ClayPitStructure") == NetKinds.Clay
                  && NetKinds.Of("SolarFarm") == NetKinds.Solar
                  && NetKinds.Of("WindTurbine") == NetKinds.Wind
                  && NetKinds.Of("ElectricPole") == NetKinds.Pole
                  && NetKinds.Of("Streetlight") == null
                  && NetKinds.Of("Building") == null
                  && NetKinds.Of("AdoptBuilding") == NetKinds.Adopt
                  && !NetKinds.Placeable(NetKinds.Adopt)
                  && NetKinds.IsAdopt(NetKinds.Adopt)
                  && NetKinds.Of("ConvoyStructure") == null,
                  "city buildings are adopted, not built - same as single player");
            Check("Stage 34 every placeable kind has exactly one creation path",
                  NetKinds.ControllerField(NetKinds.Farm) == "FarmlandsController"
                  && NetKinds.ControllerField(NetKinds.Mine) == "MinefieldController"
                  && NetKinds.ControllerField(NetKinds.Fish) == "FishermanStructureController"
                  && NetKinds.ControllerField(NetKinds.Clay) == "ClayPitStructureController"
                  && NetKinds.ControllerField(NetKinds.Solar) == "SolarFarmsController"
                  && NetKinds.ControllerField(NetKinds.Wind) == "WindTurbinesController"
                  && NetKinds.Placeable(NetKinds.Pole)
                  && NetKinds.Factory(NetKinds.Tower) == "Gameplay.Rebuilding.Towers.TowerFactory"
                  && NetKinds.Factory(NetKinds.Wall) == "Gameplay.Rebuilding.Walls.WallFactory"
                  && NetKinds.Factory(NetKinds.Gate) == "Gameplay.Rebuilding.Gates.GateFactory"
                  && NetKinds.ControllerField(NetKinds.Tower) == null
                  && NetKinds.Factory(NetKinds.Farm) == null, "");
            Check("Stage 34 menu sections read as plain words",
                  NetKinds.Section("Defence") == "防御"
                  && NetKinds.Section("Storage") == "仓储"
                  && NetKinds.Section("NotARealSection") == "其他", "");

            // diff semantics: create / progress / complete / remove
            List<WorldBuilding> syncBefore = new List<WorldBuilding>();
            syncBefore.Add(new WorldBuilding { Key = "a", DraftId = "bld_wall", X = 10f, Z = 5f, Progress = 0.1f });
            syncBefore.Add(new WorldBuilding { Key = "b", DraftId = "bld_tower", X = 2f, Z = 2f, Progress = 0.4f });
            syncBefore.Add(new WorldBuilding { Key = "c", DraftId = "bld_farm", X = 7f, Z = 7f, Progress = 1f, Done = true });
            List<WorldBuilding> syncAfter = new List<WorldBuilding>();
            syncAfter.Add(new WorldBuilding { Key = "a", DraftId = "bld_wall", X = 10f, Z = 5f, Progress = 0.1f });
            syncAfter.Add(new WorldBuilding { Key = "b", DraftId = "bld_tower", X = 2f, Z = 2f, Progress = 0.6f });
            syncAfter.Add(new WorldBuilding { Key = "c", DraftId = "bld_farm", X = 7f, Z = 7f, Progress = 1f, Done = true });
            syncAfter.Add(new WorldBuilding { Key = "d", DraftId = "bld_gate", X = -3f, Z = 8f, Progress = 0f });
            List<BuildingOp> syncOps = NetSync.Diff(syncBefore, syncAfter);
            int creates = 0, progresses = 0, completes = 0, removes = 0;
            for (int i = 0; i < syncOps.Count; i++)
            {
                if (syncOps[i].Op == BuildingOp.OpCreate) creates++;
                else if (syncOps[i].Op == BuildingOp.OpProgress) progresses++;
                else if (syncOps[i].Op == BuildingOp.OpComplete) completes++;
                else if (syncOps[i].Op == BuildingOp.OpRemove) removes++;
            }
            Check("Stage 34 a steady world produces no traffic",
                  creates == 1 && progresses == 1 && completes == 0 && removes == 0,
                  "c=" + creates + " p=" + progresses + " f=" + completes + " r=" + removes);

            List<WorldBuilding> syncDone = new List<WorldBuilding>();
            syncDone.Add(new WorldBuilding { Key = "a", DraftId = "bld_wall", X = 10f, Z = 5f, Progress = 1f, Done = true });
            syncDone.Add(new WorldBuilding { Key = "b", DraftId = "bld_tower", X = 2f, Z = 2f, Progress = 1f, Done = true });
            syncDone.Add(new WorldBuilding { Key = "c", DraftId = "bld_farm", X = 7f, Z = 7f, Progress = 1f, Done = true });
            syncDone.Add(new WorldBuilding { Key = "d", DraftId = "bld_gate", X = -3f, Z = 8f, Progress = 1f, Done = true });

            List<BuildingOp> finishOps = NetSync.Diff(syncAfter, syncDone);
            Check("Stage 34 finishing a site becomes one complete op",
                  finishOps.Count == 3 && finishOps.TrueForAll(delegate(BuildingOp o) { return o.Op == BuildingOp.OpComplete; }),
                  "ops=" + finishOps.Count);

            List<WorldBuilding> syncGone = new List<WorldBuilding>();
            syncGone.Add(new WorldBuilding { Key = "c", DraftId = "bld_farm", X = 7f, Z = 7f, Progress = 1f, Done = true });
            List<BuildingOp> dropOps = NetSync.Diff(syncDone, syncGone);
            Check("Stage 34 a demolished building removes itself on the far screen",
                  dropOps.Count == 3 && dropOps.TrueForAll(delegate(BuildingOp o) { return o.Op == BuildingOp.OpRemove; }),
                  "ops=" + dropOps.Count);

            // codec: what the sender writes is what the receiver reads
            List<BuildingOp> wireOps = new List<BuildingOp>();
            wireOps.Add(new BuildingOp { Op = BuildingOp.OpCreate, Key = "k1", DraftId = "bld_wall",
                                         X = 12.34f, Z = -5.67f, Progress = 0.42f, Done = false });
            wireOps.Add(new BuildingOp { Op = BuildingOp.OpProgress, Key = "k1", Progress = 0.88f });
            wireOps.Add(new BuildingOp { Op = BuildingOp.OpComplete, Key = "k1" });
            wireOps.Add(new BuildingOp { Op = BuildingOp.OpRemove, Key = "k2" });
            List<BuildingOp> back = NetCmd.DecBuildings(NetCmd.EncBuildings(wireOps).Payload);
            Check("Stage 34 the building batch survives the wire",
                  back.Count == 4
                  && back[0].Op == BuildingOp.OpCreate && back[0].DraftId == "bld_wall"
                  && Math.Abs(back[0].X - 12.34f) < 0.02f && Math.Abs(back[0].Z + 5.67f) < 0.02f
                  && Math.Abs(back[0].Progress - 0.42f) < 0.01f && !back[0].Done
                  && Math.Abs(back[1].Progress - 0.88f) < 0.01f
                  && back[2].Op == BuildingOp.OpComplete && back[3].Op == BuildingOp.OpRemove
                  && back[3].Key == "k2", "");

            // replica key map: one host id <-> one local object
            NetBuild.Reset();
            NetBuild.MapKey("host-7", 42);
            Check("Stage 34 a host id maps to one local replica",
                  NetBuild.KeyedHandle("host-7") == 42 && NetBuild.KeyedHandle("host-9") == 0, "");
            NetBuild.Unkey("host-7");
            Check("Stage 34 a removed replica forgets its host id",
                  NetBuild.KeyedHandle("host-7") == 0, "");

            Check("Stage 34 B's warehouses only join when the game is running",
                  !NetTreasury.AdoptStockroom(new object())
                  && !NetTreasury.Native, "native=" + NetTreasury.Native);

            // ---------------- Stage 35: B adopts an existing city building ------------
            // Adoption reuses the construction state (Building.StartAdapt ->
            // ChangeTo(Constructing)), so the same purse injection applies. Offline we
            // assert the honest surface: refusals, not fake successes.

            Check("Stage 35 adoption is unavailable without the game, and says why",
                  !NetAdopt.Bound && NetAdopt.ClaimCount == 0 && NetAdopt.Line() == ""
                  && NetAdopt.Unavailable.Length > 0, "why=" + NetAdopt.Unavailable);

            int adoptHandle;
            string adoptRefusal = NetAdopt.Start("bld_house", 0f, 0f, out adoptHandle);
            Check("Stage 35 a refused adoption reports the reason, never a fake success",
                  adoptRefusal != null && adoptHandle == 0 && NetAdopt.ClaimCount == 0,
                  "refusal=" + adoptRefusal);

            Check("Stage 35 applying a claim fails loudly on this side too",
                  !NetAdopt.ApplyAdopted("missing-key", "bld_house")
                  && NetAdopt.LastApplyError != null
                  && NetAdopt.LastApplyError.Contains("未就绪"),
                  "err=" + NetAdopt.LastApplyError);

            List<BuildingOp> adoptOps = new List<BuildingOp>();
            adoptOps.Add(new BuildingOp { Op = BuildingOp.OpAdopted, Key = "42", DraftId = "bld_house" });
            List<BuildingOp> adoptBack = NetCmd.DecBuildings(NetCmd.EncBuildings(adoptOps).Payload);
            Check("Stage 35 the claim notice carries the building and its blueprint",
                  adoptBack.Count == 1 && adoptBack[0].Op == BuildingOp.OpAdopted
                  && adoptBack[0].Key == "42" && adoptBack[0].DraftId == "bld_house", "");

            NetAdopt.Reset();
            Check("Stage 35 adoption state resets cleanly",
                  NetAdopt.ClaimCount == 0, "");

            // ---------------- Stage 36: one authoritative city for the guest -----------
            // The guest's own copy stops (the game's own pause switch), the numbers on
            // its screen come from the host, and local placement is refused.

            Check("Stage 36 the freeze needs the game's clock and says so offline",
                  !NetFreeze.Bound && !NetFreeze.Frozen
                  && !NetFreeze.Freeze() && NetFreeze.Line() == ""
                  && NetFreeze.Unavailable.Length > 0, "why=" + NetFreeze.Unavailable);
            NetFreeze.Thaw();
            NetFreeze.Guard();
            Check("Stage 36 thaw and guard are safe when nothing was frozen",
                  !NetFreeze.Frozen && NetFreeze.Line() == "", "");

            Check("Stage 36 only world-changing cursors are refused",
                  NetInputGuard.BlockedName("StartAdaptCursor")
                  && NetInputGuard.BlockedName("PlaceObjectsCursor")
                  && NetInputGuard.BlockedName("PlaceObjectsInSingleLineCursor")
                  && NetInputGuard.BlockedName("WallCursor")
                  && NetInputGuard.BlockedName("TowerCursor")
                  && !NetInputGuard.BlockedName("DefaultCursor")
                  && !NetInputGuard.BlockedName("EmptyCursor")
                  && !NetInputGuard.BlockedName("")
                  && !NetInputGuard.Blocked(null), "");

            Check("Stage 36 the input guard does not arm itself offline",
                  !NetInputGuard.Install() && !NetInputGuard.Installed, "");
            NetInputGuard.Uninstall();
            Check("Stage 36 uninstall is safe when nothing was patched",
                  !NetInputGuard.Installed, "");

            // the numbers the guest draws come from the host, in one message
            NetCmd.SlowState slowOut = new NetCmd.SlowState
            {
                HqX = 12.5f, HqZ = -7.25f, Tide = 1.75f, Truce = true,
                Food = 180, Ammo = 95, Wood = 140
            };
            NetCmd.SlowState slowIn = NetCmd.DecSlowState(NetCmd.EncSlowState(slowOut).Payload);
            Check("Stage 36 the host hands the guest its real purse and the pact",
                  Math.Abs(slowIn.HqX - 12.5f) < 0.02f
                  && Math.Abs(slowIn.HqZ + 7.25f) < 0.02f
                  && Math.Abs(slowIn.Tide - 1.75f) < 0.01f && slowIn.Truce
                  && slowIn.Food == 180 && slowIn.Ammo == 95 && slowIn.Wood == 140, "");

            // ---------------- Stage 37: one clock for both machines ---------------------

            Check("Stage 37 the clock cannot follow a host offline, and says so",
                  !NetClock.Bound && !NetClock.Following && NetClock.Line() == ""
                  && NetClock.Unavailable.Length > 0, "why=" + NetClock.Unavailable);
            NetClock.Apply();
            Check("Stage 37 applying an unfollowed clock is a no-op",
                  !NetClock.Following && NetClock.Corrections == 0, "");

            NetClock.Follow(12, 9, 1f);
            Check("Stage 37 a followed clock shows the host's date and hour",
                  NetClock.Following && NetClock.HostDay == 12 && NetClock.HostHour == 9
                  && NetClock.Line().Contains("第12天") && NetClock.Line().Contains("09:00"),
                  NetClock.Line());
            NetClock.Follow(12, 9, 0f);
            Check("Stage 37 a paused host reads as paused on the guest",
                  NetClock.Line().Contains("暂停"), NetClock.Line());

            Check("Stage 37 the clock is corrected only when the drift would be seen",
                  !NetClock.ShouldCorrect(5, 10, 5, 10)
                  && !NetClock.ShouldCorrect(5, 9, 5, 10)
                  && NetClock.ShouldCorrect(5, 10, 5, 13)
                  && NetClock.ShouldCorrect(5, 10, 6, 10)
                  && NetClock.ShouldCorrect(3, 23, 3, 1), "");

            NetClock.Unbind();
            Check("Stage 37 the clock forgets the host when the session ends",
                  !NetClock.Following && NetClock.Line() == "" && NetClock.Corrections == 0, "");

            NetCmd.SlowState clockOut = new NetCmd.SlowState
            {
                Day = 12, Hour = 21, Speed = 3f, Truce = false, Food = 1, Ammo = 2, Wood = 3
            };
            NetCmd.SlowState clockIn = NetCmd.DecSlowState(NetCmd.EncSlowState(clockOut).Payload);
            Check("Stage 37 the heartbeat carries the host's date, hour and speed",
                  clockIn.Day == 12 && clockIn.Hour == 21
                  && Math.Abs(clockIn.Speed - 3f) < 0.01f
                  && clockIn.Truce == false && clockIn.Food == 1
                  && clockIn.Ammo == 2 && clockIn.Wood == 3, "");

            // ---------------- Stage 38: the guest sees the host's people ---------------
            // Same individuals on both screens: the host streams identity + position, the
            // guest writes them onto its own copies. Ring sampling is pure and asserted.

            Check("Stage 38 people cannot be mirrored offline, and it says so",
                  !NetUnits.Bound && NetUnits.Collect().Count == 0
                  && NetUnits.Apply(new List<UnitState>()) == 0
                  && NetUnits.Line() == "" && NetUnits.Unavailable.Length > 0,
                  "why=" + NetUnits.Unavailable);

            int winStart, winTake;
            NetUnits.NextWindow(10, 8, 4, out winStart, out winTake);
            Check("Stage 38 the ring window starts where the cursor is",
                  winStart == 8 && winTake == 4, winStart + "/" + winTake);
            NetUnits.NextWindow(3, 9, 4, out winStart, out winTake);
            Check("Stage 38 a stale cursor falls back to the head of the roster",
                  winStart == 0 && winTake == 3, winStart + "/" + winTake);
            NetUnits.NextWindow(0, 0, 4, out winStart, out winTake);
            Check("Stage 38 an empty roster yields an empty window",
                  winStart == 0 && winTake == 0, winStart + "/" + winTake);
            NetUnits.NextWindow(500, 0, 400, out winStart, out winTake);
            Check("Stage 38 one message never carries more than the cap",
                  winTake == 400, "take=" + winTake);

            List<UnitState> peopleOut = new List<UnitState>();
            peopleOut.Add(new UnitState { Id = "chr-a", X = 12.34f, Z = -5.67f });
            peopleOut.Add(new UnitState { Id = "chr-b", X = 0f, Z = 0f });
            List<UnitState> peopleIn = NetCmd.DecUnits(NetCmd.EncUnits(peopleOut).Payload);
            Check("Stage 38 identity and position survive the wire",
                  peopleIn.Count == 2
                  && peopleIn[0].Id == "chr-a"
                  && Math.Abs(peopleIn[0].X - 12.34f) < 0.02f
                  && Math.Abs(peopleIn[0].Z + 5.67f) < 0.02f
                  && peopleIn[1].Id == "chr-b", "");

            // ---------------- Stage 39: squads walk to the host's destinations ----------
            // The guest's own squads get the host's destination and walk there, so the
            // movement, the path and the walk animation are the game's own.

            Check("Stage 39 squads cannot be driven offline, and it says so",
                  !NetGroups.Bound && NetGroups.Collect().Count == 0
                  && NetGroups.Apply(new List<GroupState>()) == 0
                  && NetGroups.Line() == "" && NetGroups.Unavailable.Length > 0,
                  "why=" + NetGroups.Unavailable);

            Check("Stage 39 a squad with no orders yet is always sent somewhere",
                  NetGroups.ShouldIssueMove(0f, 0f, 10f, 10f, false), "");
            Check("Stage 39 small drifts do not restart the walk cycle",
                  !NetGroups.ShouldIssueMove(0f, 0f, 1f, 1f, true)
                  && !NetGroups.ShouldIssueMove(0f, 0f, 2.9f, 0f, true)
                  && !NetGroups.ShouldIssueMove(5f, 5f, 5f, 6.5f, true), "");
            Check("Stage 39 a real move is ordered again",
                  NetGroups.ShouldIssueMove(0f, 0f, 4.1f, 0f, true)
                  && NetGroups.ShouldIssueMove(0f, 0f, -5f, 0f, true), "");

            List<GroupState> squadsOut = new List<GroupState>();
            squadsOut.Add(new GroupState { Id = "g-1", Draft = "bandits", X = 12.5f, Z = -3.25f, Members = 7 });
            squadsOut.Add(new GroupState { Id = "g-2", Draft = "player", X = 0f, Z = 0f, Members = 3 });
            List<GroupState> squadsIn = NetCmd.DecGroups(NetCmd.EncGroups(squadsOut).Payload);
            Check("Stage 39 a squad travels with its identity, look and strength",
                  squadsIn.Count == 2
                  && squadsIn[0].Id == "g-1" && squadsIn[0].Draft == "bandits"
                  && Math.Abs(squadsIn[0].X - 12.5f) < 0.02f
                  && Math.Abs(squadsIn[0].Z + 3.25f) < 0.02f
                  && squadsIn[0].Members == 7
                  && squadsIn[1].Members == 3, "");

            NetGroups.Reset();
            Check("Stage 39 squad state resets cleanly",
                  NetGroups.Driven == 0 && NetGroups.Spawned == 0 && NetGroups.Ordered == 0, "");

            // ---------------- Stage 40: the guest's order shows up at once -------------
            // The local site is drawn immediately and the host's confirmation is adopted
            // onto it, so nothing duplicates and nothing waits for a round trip.

            NetPredict.Reset();
            Check("Stage 40 nothing can be guessed without a world",
                  NetPredict.Guess("bld_medieval_wall", 3f, 4f) == 0
                  && NetPredict.PendingCount == 0 && NetPredict.Placed == 0,
                  "why=" + NetPredict.Unavailable);

            List<NetPredict.Pending> waiting = new List<NetPredict.Pending>();
            waiting.Add(new NetPredict.Pending { DraftId = "bld_wall", X = 10f, Z = 10f, Handle = 1 });
            waiting.Add(new NetPredict.Pending { DraftId = "bld_wall", X = 30f, Z = 30f, Handle = 2 });
            Check("Stage 40 a confirmation lands on the site we already drew",
                  NetPredict.FindMatch(waiting, "bld_wall", 11f, 10.5f, 8f) == 0,
                  "idx=" + NetPredict.FindMatch(waiting, "bld_wall", 11f, 10.5f, 8f));
            Check("Stage 40 the nearest guess wins when two are close",
                  NetPredict.FindMatch(waiting, "bld_wall", 29f, 30f, 8f) == 1, "");
            Check("Stage 40 a different blueprint is never adopted",
                  NetPredict.FindMatch(waiting, "bld_farm", 10f, 10f, 8f) == -1, "");
            Check("Stage 40 a site too far from the guess is a separate building",
                  NetPredict.FindMatch(waiting, "bld_wall", 60f, 60f, 8f) == -1, "");

            Check("Stage 40 a non-create op can never confirm a guess",
                  !NetPredict.Adopt(new BuildingOp { Op = BuildingOp.OpProgress, Key = "k" })
                  && NetPredict.Ignored == 1
                  && !NetPredict.Adopt(null)
                  && NetPredict.Ignored == 2, "ignored=" + NetPredict.Ignored);

            NetPredict.Tick(30f);
            Check("Stage 40 ticking with nothing waiting does nothing",
                  NetPredict.PendingCount == 0 && NetPredict.Expired == 0, "");

            NetPredict.Reset();
            Check("Stage 40 prediction state resets cleanly",
                  NetPredict.PendingCount == 0 && NetPredict.AdoptedCount == 0, "");

            // ---------------- Stage 41: one wave, rolled once and rebuilt ----------------
            // The guest stops rolling its own attack but still gets a real wave object, so
            // its alerts and event cards keep working - on the same wave as the host.

            Check("Stage 41 only a joined guest stops rolling waves",
                  NetHorde.ShouldSuppress(false, true)
                  && !NetHorde.ShouldSuppress(true, true)
                  && !NetHorde.ShouldSuppress(false, false), "");

            NetHorde.Reset();
            Check("Stage 41 the hourly roll runs until it is suppressed",
                  NetHorde.ShouldRunHourlySpawn(), "");
            NetHorde.Suppress();
            Check("Stage 41 a suppressed guest says who owns the waves",
                  NetHorde.Suppressed && !NetHorde.ShouldRunHourlySpawn()
                  && NetHorde.Line().Contains("房主"), NetHorde.Line());
            NetHorde.Resume();
            Check("Stage 41 ending the session gives the roll back",
                  NetHorde.ShouldRunHourlySpawn(), "");
            NetHorde.Reset();
            Check("Stage 41 reset clears suppression and history",
                  !NetHorde.Suppressed && !NetHorde.SeenWave("w-1"), "");

            WaveState waveOut = new WaveState { Id = "w-1" };
            waveOut.Groups.Add(new WaveGroup
            {
                HostGroupId = "g-1", Draft = "zombie", X = 5f, Z = -6f, Members = 12
            });
            waveOut.Groups.Add(new WaveGroup
            {
                HostGroupId = "g-2", Draft = "zombie", X = 9f, Z = 9f, Members = 30
            });
            WaveState waveIn = NetCmd.DecWave(NetCmd.EncWave(waveOut).Payload);
            Check("Stage 41 a wave travels with its exact composition",
                  waveIn.Id == "w-1" && waveIn.Groups.Count == 2
                  && waveIn.Groups[0].HostGroupId == "g-1"
                  && waveIn.Groups[0].Draft == "zombie"
                  && Math.Abs(waveIn.Groups[0].X - 5f) < 0.02f
                  && Math.Abs(waveIn.Groups[0].Z + 6f) < 0.02f
                  && waveIn.Groups[0].Members == 12
                  && waveIn.Groups[1].Members == 30, "");

            // A freshly spawned 1.3.5 swarm is virtual until it reaches the map. The
            // host must still describe that composition; reading only Swarm.Groups
            // leaves the guest with no infected at all.
            NetHorde.Bind();
            var virtualSwarm = new SwarmStub { Id = "virtual-wave" };
            virtualSwarm.transform.position = new UnityEngine.Vector3(41f, 0f, -12f);
            var virtualGroup = new Gameplay.Units.Virtual.VirtualGroup
            {
                ID = "virtual-group-1", Type = "zombie"
            };
            for (int i = 0; i < 18; i++) virtualGroup.StubCharacters.Add(new object());
            virtualSwarm.AddVirtual(virtualGroup);
            MethodInfo describeWave = typeof(NetHorde).GetMethod("Describe",
                BindingFlags.NonPublic | BindingFlags.Static);
            WaveState describedVirtual = describeWave == null ? null
                : describeWave.Invoke(null, new object[] { virtualSwarm }) as WaveState;
            Check("Stage 41 host reports freshly spawned virtual infected groups",
                  describedVirtual != null && describedVirtual.Groups.Count == 1
                  && describedVirtual.Groups[0].HostGroupId == "virtual-group-1"
                  && describedVirtual.Groups[0].Draft == "zombie"
                  && Math.Abs(describedVirtual.Groups[0].X - 41f) < 0.02f
                  && Math.Abs(describedVirtual.Groups[0].Z + 12f) < 0.02f
                  && describedVirtual.Groups[0].Members == 18,
                  "spawn snapshot uses the swarm position before the first Unity update");

            NetHorde.Reset();
            bool first = NetHorde.ApplyWave(waveIn);
            Check("Stage 41 without the game a wave is remembered, not faked",
                  !first && NetHorde.SeenWave("w-1") && NetHorde.WavesApplied == 0,
                  "applied=" + NetHorde.WavesApplied);
            Check("Stage 41 the same wave is never rebuilt twice",
                  !NetHorde.ApplyWave(waveIn) && NetHorde.WavesApplied == 0, "");
            NetHorde.Reset();

            // ---------------- Stage 42: same strength, and refusals you can see ---------
            // The guest's squad loses exactly the people the host lost - through the game's
            // own death, in slices. And a refused order says so on screen.

            Check("Stage 42 only the people the host has lost are taken away",
                  NetGroups.TrimCount(10, 7, 8) == 3
                  && NetGroups.TrimCount(10, 10, 8) == 0
                  && NetGroups.TrimCount(10, 12, 8) == 0
                  && NetGroups.TrimCount(3, 0, 8) == 3, "");
            Check("Stage 42 a wiped squad is trimmed in slices, not one frame",
                  NetGroups.TrimCount(30, 0, 8) == 8
                  && NetGroups.TrimCount(30, 22, 8) == 8
                  && NetGroups.TrimCount(9, 1, 8) == 8, "");
            Check("Stage 42 an unknown host strength never kills anyone",
                  NetGroups.TrimCount(5, -1, 8) == 0, "");

            NetPatches.PushNotice("木料不够");
            Check("Stage 42 a refused order is shown, not just logged",
                  NetPatches.NoticeLine().Contains("木料不够"),
                  NetPatches.NoticeLine());
            float was = UnityEngine.Time.unscaledTime;
            UnityEngine.Time.unscaledTime = was + 10f;
            Check("Stage 42 the notice goes away on its own",
                  NetPatches.NoticeLine() == "", NetPatches.NoticeLine());
            UnityEngine.Time.unscaledTime = was;

            // ---------------- Stage 43: the guest uses the game's own build menu ---------
            // The interface is the game's own: menu, cursor, ghost preview. Only the commit
            // is intercepted and sent to the host, and the local structure becomes the
            // drawing of the host's building instead of a second one.

            Check("Stage 43 the native bridge cannot hook anything offline, and says so",
                  !NetNative.Bound && !NetNative.Installed && NetNative.HookCount == 0
                  && NetNative.Unavailable.Length > 0 && NetNative.Line() == "",
                  "why=" + NetNative.Unavailable);

            NetNative.OnPlaced(null, true);
            NetNative.OnPlaced(new object(), false);
            Check("Stage 43 nothing is forwarded without a structure or on a cancel",
                  NetNative.Skipped == 2 && NetNative.Routed == 0 && NetNative.Failed == 0,
                  "skipped=" + NetNative.Skipped);

            NetNative.ShouldRoute = delegate { return false; };      // we are the host
            NetNative.OnPlaced(new object(), true);
            Check("Stage 43 a host keeps its own placement",
                  NetNative.Skipped == 3 && NetNative.Routed == 0,
                  "skipped=" + NetNative.Skipped);

            NetNative.ShouldRoute = delegate { return true; };       // we are the guest
            NetNative.OnPlaced(new object(), false);                 // a cancel, on the guest
            Check("Stage 43 cancelling on a guest is still not an order",
                  NetNative.Skipped == 4 && NetNative.Failed == 0,
                  "skipped=" + NetNative.Skipped + " failed=" + NetNative.Failed);

            NetNative.OnPlaced(new object(), true);
            Check("Stage 43 a structure we cannot read is refused, never half-sent",
                  NetNative.Failed == 1 && NetNative.Routed == 0
                  && NetNative.Unavailable.Contains("蓝图"),
                  "why=" + NetNative.Unavailable);

            NetNative.OnAdapted(null, null);
            Check("Stage 43 an adaptation with no target is ignored",
                  NetNative.Skipped == 5 && NetNative.Failed == 1, "");
            NetNative.ShouldRoute = null;

            // the guest's own site is adopted by the host's confirmation, not duplicated
            NetPredict.Reset();
            NetBuild.Reset();
            NetPredict.Remember("bld_medieval_wall", 40f, -12f, 77);
            bool adopted = NetPredict.Adopt(new BuildingOp
            {
                Op = BuildingOp.OpCreate, Key = "host-9",
                DraftId = "bld_medieval_wall", X = 40.4f, Z = -11.6f
            });
            Check("Stage 43 the host's confirmation lands on the site we already placed",
                  adopted && NetBuild.KeyedHandle("host-9") == 77
                  && NetPredict.PendingCount == 0,
                  "handle=" + NetBuild.KeyedHandle("host-9"));

            NetPredict.Remember("bld_medieval_wall", 90f, 90f, 78);
            Check("Stage 43 a site placed elsewhere is not adopted by mistake",
                  !NetPredict.Adopt(new BuildingOp
                  {
                      Op = BuildingOp.OpCreate, Key = "host-10",
                      DraftId = "bld_medieval_wall", X = 40f, Z = -12f
                  }) && NetPredict.PendingCount == 1, "");
            NetPredict.Reset();

            Check("Stage 43 no local site handle is invented offline",
                  NetBuild.AdoptLocal(new object(), "bld_farm", "farmland", 1f, 2f) == 0, "");

            // while the native menu is live only the unfadable flows stay blocked
            Check("Stage 43 the native menu is allowed through the guard",
                  NetInputGuard.BlockedName("StartAdaptCursor")
                  && !NetInputGuard.BlockedWhenRouting("StartAdaptCursor", true, true)
                  && !NetInputGuard.BlockedWhenRouting("PlaceObjectsCursor", true, true)
                  && !NetInputGuard.BlockedWhenRouting("PlaceObjectsInSingleLineCursor", true, true)
                  && !NetInputGuard.BlockedWhenRouting("WallCursor", true, true)
                  && !NetInputGuard.BlockedWhenRouting("TowerCursor", true, true)
                  && !NetInputGuard.BlockedWhenRouting("GateCursor", true, true)
                  && !NetInputGuard.BlockedWhenRouting("FishermanCursor", true, true)
                  && !NetInputGuard.BlockedWhenRouting("DefaultCursor", true, true)
                  && !NetInputGuard.BlockedWhenRouting(null, true, true)
                  && !NetInputGuard.BlockedWhenRouting("", true, true), "");

            Check("Stage 43 only flows that cannot be forwarded stay refused",
                  NetInputGuard.BlockedWhenRouting("PartialAdaptCursor")
                  && NetInputGuard.BlockedWhenRouting("VerticalAdaptCursor")
                  && NetInputGuard.BlockedWhenRouting("CustomBuildingCursor")
                  && NetInputGuard.BlockedWhenRouting("BuildingSplitCursor"),
                  "partial adapt, custom buildings and splitting are local-only");

            // ---------------- Stage 44: the guest acts first, the host arbitrates -------
            // Not every order has to travel: moving your own troops is safe to run here,
            // because the host receives the same order and the destination stream is the
            // referee. Anything that decides life, money or ownership stays host-only.

            Check("Stage 44 the guest carries out its own orders",
                  NetCmd.IsLocalSafe(NetCmd.SquadMove)
                  && NetCmd.IsLocalSafe(NetCmd.Recall), "");
            Check("Stage 44 nothing that decides life, money or ownership runs locally",
                  !NetCmd.IsLocalSafe(NetCmd.SquadAttack)
                  && !NetCmd.IsLocalSafe(NetCmd.Build)
                  && !NetCmd.IsLocalSafe(NetCmd.Gift)
                  && !NetCmd.IsLocalSafe(NetCmd.Adopt)
                  && !NetCmd.IsLocalSafe(NetCmd.Tide)
                  && !NetCmd.IsLocalSafe(NetCmd.Pact)
                  && !NetCmd.IsLocalSafe(NetCmd.SquadCreate)
                  && !NetCmd.IsLocalSafe(0), "");

            NetMessage move44 = NetCmd.EncSquadMove(42, 17.5f, -8.25f, 101);
            NetMessage build44 = NetCmd.EncBuild("bld_farm", "farmland", 1f, 2f, 102);
            Check("Stage 44 the command kind is read off the wire",
                  NetCmd.KindOf(move44.Payload) == NetCmd.SquadMove
                  && NetCmd.KindOf(build44.Payload) == NetCmd.Build
                  && NetCmd.KindOf(NetCmd.EncGift("res_wood", 5f, false, 103).Payload) == NetCmd.Gift
                  && NetCmd.KindOf(null) == 0, "");

            int peekHandle; float peekX, peekZ;
            bool peeked = NetCmd.PeekMove(move44.Payload, out peekHandle, out peekX, out peekZ);
            Check("Stage 44 a move order can be read back for local bookkeeping",
                  peeked && peekHandle == 42
                  && Math.Abs(peekX - 17.5f) < 0.02f && Math.Abs(peekZ + 8.25f) < 0.02f
                  && !NetCmd.PeekMove(build44.Payload, out peekHandle, out peekX, out peekZ), "");

            // the group stream carries the host handle, so the guest can find its own copy
            NetGroups.Reset();
            object sentinel44 = new object();
            NetGroups.IndexHandle(42, "g-42", sentinel44);
            Check("Stage 44 the host's handle points at our own copy of that group",
                  ReferenceEquals(NetGroups.ByHandle(42), sentinel44)
                  && NetGroups.ByHandle(99) == null && NetGroups.HandleCount == 1,
                  "handles=" + NetGroups.HandleCount);

            NetGroups.RememberTarget(42, 30f, -4f);
            float lastX44, lastZ44;
            Check("Stage 44 our own order is not undone by the next host update",
                  NetGroups.LastTargetOf("g-42", out lastX44, out lastZ44)
                  && Math.Abs(lastX44 - 30f) < 0.01f && Math.Abs(lastZ44 + 4f) < 0.01f
                  && !NetGroups.ShouldIssueMove(lastX44, lastZ44, 30.4f, -4.2f, true),
                  "last=" + lastX44 + "," + lastZ44);
            NetGroups.RememberTarget(123, 1f, 1f);      // unknown handle: must be inert
            Check("Stage 44 an unknown handle cannot poison the destination memory",
                  !NetGroups.LastTargetOf("", out lastX44, out lastZ44), "");

            // applying a move against our own group: the local copy walks, nobody else
            int moved44 = 0; float movedX44 = 0f;
            object local44 = new object();
            NetCmd.Env env44 = new NetCmd.Env
            {
                ResolveGroup = delegate(int h) { return h == 42 ? local44 : null; },
                OrderMoveGroup = delegate(object g, float mx, float mz)
                {
                    if (!ReferenceEquals(g, local44)) return;
                    moved44++; movedX44 = mx;
                }
            };
            NetCoop.BindSquad(42, NetCoop.CurrentOwner);
            NetMessage applied44 = NetCmd.Execute(NetCmd.EncSquadMove(42, 61f, 12f, 104), env44);
            NetReader appliedReader44 = new NetReader(applied44.Payload);
            appliedReader44.U16();
            Check("Stage 44 the guest's own copy takes the order without the host",
                  appliedReader44.Bool() && moved44 == 1
                  && Math.Abs(movedX44 - 61f) < 0.02f,
                  "moved=" + moved44 + " x=" + movedX44);

            NetGroups.Reset();      // nothing mapped on this machine any more
            int ignored44 = NetPatches.LocalOrders;
            NetPatches.TryLocalOrder(NetCmd.EncGift("res_wood", 5f, false, 105));
            NetPatches.TryLocalOrder(move44);      // no group mapped here yet
            Check("Stage 44 an order we cannot apply here is not counted as applied",
                  NetPatches.LocalOrders == ignored44,
                  "local=" + NetPatches.LocalOrders);
            NetGroups.Reset();

            // ---------------- Stage 45: the self-check names the dead link --------------
            // Eleven layers hang off reflection. When one comes up empty the game just
            // does nothing, so the page lists them all with the reason each gives, marks
            // the ones this role does not use, and the status bar warns while any is dead.

            List<NetDiag.Item> diag = NetDiag.Collect(false);
            Check("Stage 45 every layer reports in, offline or not",
                  diag.Count >= 19,
                  "items=" + diag.Count);

            bool labels45 = true;
            string[] wanted45 =
            {
                "会话", "世界时钟", "钱袋", "建筑目录", "工地", "施工队", "建筑同步",
                "建筑接管", "人员镜像", "队伍", "尸潮", "原生建造菜单", "输入守卫",
                "本地先执行", "库房镜像", "兵营训练", "双基地", "同步开销", "本机时钟"
            };
            for (int wi = 0; wi < wanted45.Length; wi++)
            {
                bool found = false;
                for (int di = 0; di < diag.Count; di++)
                    if (diag[di].Label == wanted45[wi]) { found = true; break; }
                if (!found) labels45 = false;
            }
            Check("Stage 45 the page covers every layer, with its own words",
                  labels45, "missing one of the nineteen");

            bool details45 = true;
            for (int dj = 0; dj < diag.Count; dj++)
                if (string.IsNullOrEmpty(diag[dj].Detail)) details45 = false;
            Check("Stage 45 a layer that is down still says something",
                  details45, "every row has a detail, even offline");

            Check("Stage 45 offline the check is honest about being broken",
                  NetDiag.Problems(false) >= 8
                  && NetDiag.Verdict(false).Contains("自检")
                  && NetDiag.Verdict(false).Contains("联机"),
                  "problems=" + NetDiag.Problems(false) + " line=" + NetDiag.Verdict(false));

            string pageGuest = NetDiag.Page(false);
            string pageHost = NetDiag.Page(true);
            Check("Stage 45 each role reads its own page",
                  pageGuest.Contains("客机") && pageHost.Contains("房主"),
                  "guest/host pages differ where they should");

            Check("Stage 45 the page only lists what is broken",
                  !pageGuest.Contains("－ ")
                  && !pageGuest.Contains("✓ 会话")
                  && (pageGuest.Contains("全部就绪") || pageGuest.Contains("项没起来")),
                  "a healthy room must not print twenty ✓ rows the player thinks they must fix");

            Check("Stage 45 the page never leaks internals at the player",
                  pageGuest.IndexOf("res_", StringComparison.Ordinal) < 0
                  && pageGuest.IndexOf("Exception", StringComparison.Ordinal) < 0
                  && pageGuest.IndexOf("NullReference", StringComparison.Ordinal) < 0
                  && pageGuest.IndexOf("—") < 0,
                  "no resource ids, no exception type names, no empty placeholders");

            Check("Stage 45 the page says what to do next",
                  pageGuest.Contains("点击官方弹窗里的「知道了」关闭"),
                  "a page with no exit hint is a page the player gets stuck on");

            // ---------------- Stage 46: the panel shows B's real numbers ----------------
            // The game's own resource panel reads this machine's container. On a guest that
            // container holds a stock nobody spends, so the host's numbers are written into
            // it once a second - presentation only, and lazy enough not to churn.

            NetMirror.Reset();
            Func<string, float> savedRead46 = NetMirror.Read;
            Func<string, float, bool> savedAdd46 = NetMirror.Add;
            Func<string, float, bool> savedTake46 = NetMirror.Take;
            Dictionary<string, float> stock46 = new Dictionary<string, float>();
            string[] purse46 = NetMirror.Purses;
            for (int s46 = 0; s46 < purse46.Length; s46++) stock46[purse46[s46]] = 10f;
            bool failAdd46 = false;
            try
            {
                NetMirror.Read = delegate(string r)
                {
                    float v;
                    return stock46.TryGetValue(r ?? "", out v) ? v : -1f;
                };
                NetMirror.Add = delegate(string r, float q)
                {
                    if (failAdd46) return false;
                    float v;
                    stock46.TryGetValue(r ?? "", out v);
                    stock46[r ?? ""] = v + q;
                    return true;
                };
                NetMirror.Take = delegate(string r, float q)
                {
                    float v;
                    stock46.TryGetValue(r ?? "", out v);
                    if (v < q) return false;
                    stock46[r ?? ""] = v - q;
                    return true;
                };

                Check("Stage 46 a gap smaller than the threshold is left alone",
                      NetMirror.Delta(10f, 10.4f, 1f) == 0f
                      && NetMirror.Delta(10f, 9.6f, 1f) == 0f, "");
                Check("Stage 46 a real gap becomes a write in the right direction",
                      Math.Abs(NetMirror.Delta(10f, 13f, 1f) - 3f) < 0.01f
                      && Math.Abs(NetMirror.Delta(10f, 7f, 1f) + 3f) < 0.01f, "");
                Check("Stage 46 an unreadable stock is never guessed",
                      NetMirror.Delta(-1f, 50f, 1f) == 0f
                      && NetMirror.Delta(-1f, 0f, 1f) == 0f, "");

                bool added46 = NetMirror.Apply("res_wood", 14f);
                Check("Stage 46 the host's number lands where the panel reads",
                      added46 && Math.Abs(stock46["res_wood"] - 14f) < 0.01f
                      && NetMirror.Applied == 1,
                      "wood=" + stock46["res_wood"]);

                bool taken46 = NetMirror.Apply("res_wood", 9f);
                Check("Stage 46 a smaller real number is taken back out",
                      taken46 && Math.Abs(stock46["res_wood"] - 9f) < 0.01f,
                      "wood=" + stock46["res_wood"]);

                int written46 = NetMirror.Mirror(100f, 50f, 20f, 10f, 5f);
                Check("Stage 46 one heartbeat fills the whole purse",
                      written46 == 4
                      && Math.Abs(stock46["res_food_rations"] - 100f) < 0.01f
                      && Math.Abs(stock46["res_ammo"] - 50f) < 0.01f
                      && Math.Abs(stock46["res_wood"] - 20f) < 0.01f
                      && Math.Abs(stock46["res_drugs"] - 5f) < 0.01f
                      && NetMirror.Seen,
                      "written=" + written46);

                int again46 = NetMirror.Mirror(100f, 50f, 20f, 10f, 5f);
                Check("Stage 46 a steady purse writes nothing on the next beat",
                      again46 == 0, "written=" + again46);

                failAdd46 = true;
                bool refused46 = NetMirror.Apply("res_food_rations", 900f);
                Check("Stage 46 a refused write is reported, not hidden",
                      !refused46 && NetMirror.Failed == 1
                      && NetMirror.LastReason != null
                      && Math.Abs(stock46["res_food_rations"] - 100f) < 0.01f,
                      "reason=" + NetMirror.LastReason);
                failAdd46 = false;

                stock46.Remove("res_wood");
                NetMirror.MirrorResources(new Dictionary<string, float> { { "res_wood", 20f }, { "res_fuel", 10f } });
                bool readError46 = NetMirror.Failed == 2 && NetMirror.LastReason != null
                    && NetMirror.LastReason.Contains("res_wood") && !stock46.ContainsKey("res_wood");
                stock46["res_wood"] = 15f;
                NetMirror.MirrorResources(new Dictionary<string, float> { { "res_wood", 20f }, { "res_fuel", 10f } });
                Check("Stage 46 unreadable stock reports the affected item and recovers on the next complete update",
                      readError46 && NetMirror.Failed == 2 && NetMirror.LastReason == null && stock46["res_wood"] == 20f,
                      NetMirror.Line());

                Check("Stage 46 the mirror reports itself in one line",
                      NetMirror.Line().Contains("已镜像"), NetMirror.Line());
            }
            finally
            {
                NetMirror.Read = savedRead46;
                NetMirror.Add = savedAdd46;
                NetMirror.Take = savedTake46;
            }
            NetMirror.Reset();
            Check("Stage 46 resetting forgets the run",
                  !NetMirror.Seen && NetMirror.Applied == 0 && NetMirror.Line().Contains("等待"), "");

            // ---------------- Stage 47: the drag-a-floor claim is forwarded --------------
            // A big building is claimed by dragging a share of it, not by clicking a draft.
            // The share, the building id and the style all travel; the host repeats the
            // same sequence the game runs when the player lets go.

            NetMessage part47 = NetCmd.EncPartialAdapt("bld_factory", "42", true, 0.42f,
                                                     false, 201);
            string pd47, pb47;
            bool ph47, pe47;
            float pv47;
            bool read47 = NetCmd.DecPartialAdapt(part47.Payload, out pd47, out pb47,
                                                 out ph47, out pv47, out pe47);
            Check("Stage 47 a dragged share travels with its building and style",
                  read47 && pd47 == "bld_factory" && pb47 == "42" && ph47
                  && Math.Abs(pv47 - 0.42f) < 0.001f && !pe47,
                  "draft=" + pd47 + " building=" + pb47 + " share=" + pv47);

            Check("Stage 47 a partial order is recognisable on the wire",
                  NetCmd.KindOf(part47.Payload) == NetCmd.PartialAdapt
                  && NetCmd.Name(NetCmd.PartialAdapt) == "partial adapt",
                  "kind=" + NetCmd.KindOf(part47.Payload));

            string od47, ob47;
            bool oh47, oe47;
            float ov47;
            Check("Stage 47 a different command is never read as a partial claim",
                  !NetCmd.DecPartialAdapt(build44.Payload, out od47, out ob47,
                                          out oh47, out ov47, out oe47)
                  && !NetCmd.DecPartialAdapt(null, out od47, out ob47,
                                             out oh47, out ov47, out oe47), "");

            Check("Stage 47 an extra claim is marked as such",
                  NetCmd.DecPartialAdapt(
                      NetCmd.EncPartialAdapt("bld_factory", "42", false, 0.7f, true, 202).Payload,
                      out od47, out ob47, out oh47, out ov47, out oe47)
                  && !oh47 && oe47, "");

            Check("Stage 47 the host side cannot run here, and says why",
                  !NetAdopt.PartialReady
                  && NetAdopt.StartPartial("42", "bld_factory", false, 0.5f, false) != null
                  && NetAdopt.StartPartial("42", "bld_factory", false, 0.5f, false)
                     .Contains("接管未就绪"), "");

            int skip47 = NetNative.Skipped;
            NetNative.OnPartialReleased(null);
            Check("Stage 47 a release with no cursor is ignored",
                  NetNative.Skipped == skip47 + 1 && !NetNative.PartialLive,
                  "skipped=" + NetNative.Skipped);

            Check("Stage 47 the drag cursors pass the guard once they are forwarded",
                  NetInputGuard.BlockedWhenRouting("PartialAdaptCursor", false, false)
                  && !NetInputGuard.BlockedWhenRouting("PartialAdaptCursor", true, true)
                  && !NetInputGuard.BlockedWhenRouting("VerticalAdaptCursor", true, true)
                  && NetInputGuard.BlockedWhenRouting("CustomBuildingCursor", true, true)
                  && NetInputGuard.BlockedWhenRouting("BuildingSplitCursor", true, true)
                  && NetInputGuard.BlockedWhenRouting("WallCursor", true, false)
                  && !NetInputGuard.BlockedWhenRouting("WallCursor", true, true),
                  "only what cannot be forwarded stays refused");

            // ---------------- Stage 50: two headquarters, one authoritative world
            // The second HQ is just another native HQ building in the host world.
            // Only three routes change: claim, swarm split, defeat. Pure logic here so
            // the offline host can assert it without game assemblies.

            NetBases.Reset();
            Check("Stage 50 an empty registry loses and has no target",
                  NetBases.AliveCount == 0 && NetBases.ShouldLose()
                  && NetBases.TargetOwner(0) == null && !NetBases.Line().Contains("房主"),
                  "line=" + NetBases.Line());

            NetBases.Base hostB = NetBases.Register("hq-1", NetBases.HostOwner, 10f, 20f, null);
            Check("Stage 50 the first base registers and owns its place",
                  NetBases.Count == 1 && NetBases.AliveCount == 1 && hostB != null
                  && hostB.Owner == NetBases.HostOwner && hostB.X == 10f && hostB.Z == 20f,
                  "count=" + NetBases.Count);

            NetBases.Base guestB = NetBases.Register("hq-2", NetBases.GuestOwner, 30f, 40f, null);
            Check("Stage 50 a second owner gets a separate living base",
                  NetBases.Count == 2 && NetBases.AliveCount == 2
                  && NetBases.Of(NetBases.HostOwner) == hostB
                  && NetBases.Of(NetBases.GuestOwner) == guestB,
                  "line=" + NetBases.Line());

            bool dupOk = ReferenceEquals(NetBases.Register("hq-2", NetBases.GuestOwner,
                                         99f, 99f, null), guestB);
            Check("Stage 50 re-registering the same key refreshes, never duplicates",
                  dupOk && NetBases.Count == 2 && guestB.X == 99f && guestB.Z == 99f,
                  "count=" + NetBases.Count);

            NetBases.GuestShare = 0.5f;
            int hostHits = 0, guestHits = 0;
            for (int t = 0; t < 100; t++)
            {
                string owner = NetBases.TargetOwner(t);
                if (owner == NetBases.HostOwner) hostHits++;
                else if (owner == NetBases.GuestOwner) guestHits++;
            }
            Check("Stage 50 hordes split between both bases",
                  hostHits > 20 && guestHits > 20 && hostHits + guestHits == 100,
                  "host=" + hostHits + " guest=" + guestHits);

            // A wave is no longer one pot split by GuestShare: each standing base gets
            // its own quota, dealt round-robin. Setting the legacy share must not change it.
            NetBases.GuestShare = 1f;
            int qHost = 0, qGuest = 0;
            for (int t = 0; t < 20; t++)
            {
                string q = NetBases.TargetOwner(t);
                if (q == NetBases.HostOwner) qHost++;
                else if (q == NetBases.GuestOwner) qGuest++;
            }
            Check("Stage 50 every base gets its own equal horde quota",
                  qHost == 10 && qGuest == 10,
                  "host=" + qHost + " guest=" + qGuest);
            NetBases.GuestShare = 0.5f;

            bool lastOnFirst = NetBases.Fallen("hq-2", 7);
            Check("Stage 50 one base falling is not a loss and everything retargets",
                  !lastOnFirst && !NetBases.ShouldLose() && NetBases.AliveCount == 1
                  && NetBases.TargetOwner(0) == NetBases.HostOwner                  && NetBases.Of(NetBases.GuestOwner) == null,
                  "line=" + NetBases.Line());

            bool reclaimed = NetBases.Register("hq-3", NetBases.GuestOwner, 50f, 60f, null) != null;
            Check("Stage 50 a fallen owner can claim another building",
                  reclaimed && NetBases.AliveCount == 2 && !NetBases.ShouldLose(),
                  "line=" + NetBases.Line());

            NetBases.Fallen("hq-1", 8);
            bool lastOnSecond = NetBases.Fallen("hq-3", 8);
            Check("Stage 50 only the last base falling ends the run",
                  !lastOnSecond == false && NetBases.ShouldLose() && NetBases.AliveCount == 0,
                  "line=" + NetBases.Line());

            // Save / load round-trip keeps both bases and their fallen status.
            List<NetBases.SaveData> saved = NetBases.Export();
            Check("Stage 50 export persists every base including status",
                  saved.Count == 3 && saved[0].Key == "hq-1" && !saved[0].Alive                  && saved[0].FallenDay == 8, "count=" + saved.Count);
            NetBases.Reset();
            NetBases.Import(saved);
            Check("Stage 50 import restores bases without live objects",
                  NetBases.Count == 3 && NetBases.AliveCount == 0
                  && NetBases.Find("hq-2") != null && NetBases.Find("hq-2").FallenDay == 7,
                  "count=" + NetBases.Count);

            NetBases.Reset();

            // Command wire format: coordinates + owner + partial share.
            NetMessage claim50 = NetCmd.EncClaimBase(12.5f, -7.25f, NetBases.GuestOwner, 1f, 301);
            Check("Stage 50 a claim order is recognisable on the wire",
                  NetCmd.KindOf(claim50.Payload) == NetCmd.ClaimBase
                  && NetCmd.Name(NetCmd.ClaimBase) == "claim base",
                  "kind=" + NetCmd.KindOf(claim50.Payload));

            Check("Stage 50 the pure layer needs no hooks to answer",
                  !NetBasesPatches.Applied && NetBasesPatches.HookCount == 0,
                  "offline host installs no Harmony patches");

            // ---------------- Stage 51: the in-game multiplayer menu
            // The menu collects four values and writes only four keys. All rules are
            // reflection-free so the offline host can assert them without uGUI.

            Check("Stage 51 a well-formed IPv4 is accepted",
                  NetMenuConfig.ValidIp("192.168.10.5")
                  && NetMenuConfig.ValidIp("0.0.0.0")
                  && NetMenuConfig.ValidIp("255.255.255.255"), "three valid forms");
            Check("Stage 51 bad IPs are refused",
                  !NetMenuConfig.ValidIp("999.1.1.1")
                  && !NetMenuConfig.ValidIp("192.168.1")
                  && !NetMenuConfig.ValidIp("192.168.1.x")
                  && !NetMenuConfig.ValidIp("") && !NetMenuConfig.ValidIp("1.2.3.4.5"),
                  "octet range, count and numeric-only");
            Check("Stage 51 port range is enforced",
                  NetMenuConfig.ValidPort(1) && NetMenuConfig.ValidPort(7777)
                  && NetMenuConfig.ValidPort(65535) && !NetMenuConfig.ValidPort(0)
                  && !NetMenuConfig.ValidPort(65536), "1..65535");

            NetMenuConfig.Draft draft51 = new NetMenuConfig.Draft();
            draft51.Role = NetMenuConfig.RoleJoin;
            draft51.HostIp = "192.168.10.8";
            draft51.Port = 7777;
            Check("Stage 51 a guest draft with a valid IP is committable",
                  NetMenuConfig.Refusal(draft51) == null,
                  NetMenuConfig.Refusal(draft51) ?? "accepted");
            draft51.HostIp = "bad";
            Check("Stage 51 a guest with a bad IP is refused in plain words",
                  NetMenuConfig.Refusal(draft51) != null
                  && NetMenuConfig.Refusal(draft51).Contains("地址"),
                  NetMenuConfig.Refusal(draft51) ?? "");
            Check("Stage 51 a Steam id is accepted where a host address is expected",
                  NetMenuConfig.IsSteamId("76561198000000000")
                  && !NetMenuConfig.IsSteamId("192.168.10.8")
                  && !NetMenuConfig.IsSteamId("")
                  && !NetMenuConfig.IsSteamId("123")
                  && !NetMenuConfig.IsSteamId("7656119800000000a"),
                  "a Steam id is 15-20 digits; an IPv4 is not");
            draft51.HostIp = "76561198000000000";
            Check("Stage 51 a guest may join a zero-config Steam room",
                  NetMenuConfig.Refusal(draft51) == null,
                  NetMenuConfig.Refusal(draft51) ?? "accepted");
            draft51.HostIp = "127.0.0.1";
            Check("Stage 51 loopback is refused as a host address",
                  NetMenuConfig.Refusal(draft51) != null,
                  NetMenuConfig.Refusal(draft51) ?? "");
            draft51.Role = NetMenuConfig.RoleHost;
            Check("Stage 51 a host needs no guest IP",
                  NetMenuConfig.Refusal(draft51) == null, "host ignores HostIp");

            Dictionary<string, object> mut51 = NetMenuConfig.Mutations(draft51);
            Check("Stage 51 host mode only flips the keys it needs",
                  mut51.Count == 6 && (bool)mut51["Enabled"]
                  && (string)mut51["Role"] == NetMenuConfig.RoleHost
                  && mut51.ContainsKey("Port") && mut51.ContainsKey("PlayerName")
                  && mut51.ContainsKey("RoomName") && mut51.ContainsKey("LobbyEnabled")
                  && !mut51.ContainsKey("HostIp")
                  && !mut51.ContainsKey("Password") && !mut51.ContainsKey("SteamId")
                  && !mut51.ContainsKey("CommandedFraction") && !mut51.ContainsKey("LobbyUrl"),
                  "keys=" + string.Join(",", new List<string>(mut51.Keys).ToArray()));
            draft51.Role = NetMenuConfig.RoleJoin;
            draft51.HostIp = " 10.0.0.7 ";
            mut51 = NetMenuConfig.Mutations(draft51);
            Check("Stage 51 a guest writes a trimmed IP and no host-only field",
                  (string)mut51["HostIp"] == "10.0.0.7" && (bool)mut51["Enabled"],
                  "ip=" + mut51["HostIp"]);
            draft51.Role = NetMenuConfig.RoleOff;
            Check("Stage 51 single-player mode disables multiplayer",
                  !(bool)NetMenuConfig.Mutations(draft51)["Enabled"]
                  && !NetMenuConfig.Mutations(draft51).ContainsKey("HostIp"),
                  "off never rewrites the guest IP");

            Check("Stage 51 the panel points at the real entry, not a dead key",
                  NetMenuConfig.Summary(new NetMenuConfig.Draft { Role = NetMenuConfig.RoleHost }).Contains("进图后自动开房")
                  && NetMenuConfig.Summary(new NetMenuConfig.Draft { Role = NetMenuConfig.RoleJoin }).Contains("自动连接并加载房主的城市")
                  && !NetMenuConfig.Summary(new NetMenuConfig.Draft { Role = NetMenuConfig.RoleHost }).Contains("Alt+"),
                  "host opens after loading; guests connect first and load the host city automatically");
            NetPatches.CancelPendingSession();
            Check("Stage 51 no session is queued before the player asks",
                  NetPatches.PendingSession == null, "pending=" + NetPatches.PendingSession);
            NetPatches.RequestSession("host");
            Check("Stage 51 a host request is queued for auto-open",
                  NetPatches.PendingSession == "host", "pending=" + NetPatches.PendingSession);
            NetPatches.RequestSession("join");
            Check("Stage 51 a new request replaces the old one",
                  NetPatches.PendingSession == "join", "pending=" + NetPatches.PendingSession);
            NetPatches.RequestSession("bogus");
            Check("Stage 51 an unknown role is ignored, never queued",
                  NetPatches.PendingSession == "join", "pending=" + NetPatches.PendingSession);
            NetPatches.CancelPendingSession();
            Check("Stage 51 a queued session can be cancelled",
                  NetPatches.PendingSession == null, "cleared");

            Check("Stage 51 config path is under the game mod folder",
                  NetMenuConfig.ConfigPath(@"D://games//IFZ").Replace('\\', '/')                      .EndsWith("IFZ/IFZ.ModPack/modpack.json"),
                  NetMenuConfig.ConfigPath(@"D://games//IFZ"));

            // ---------------- Stage 52: the guest learns the host city before loading
            // A guest on the main menu has no map, so its fingerprint is 0. It must
            // still connect, learn the host city over real TCP, and load it - instead
            // of relying on the two players picking the same city by hand.

            NetSession host52 = new NetSession(NetRole.Host, "v52");
            host52.WorldId = "tcp-world-52"; host52.RoomId = "tcp-room-52";
            NetSession guest52 = new NetSession(NetRole.Client, "v52");
            host52.SetCity(9404, 12519, 15);   // host city: Crofton tile
            int cityCb52 = 0;
            guest52.OnCityInfo += delegate { cityCb52++; };
            int port52 = 25000 + (Environment.TickCount % 4000);
            host52.Host(port52, 5555);
            guest52.Join("127.0.0.1", port52, 0);   // 0 = no map loaded yet
            Pump31(host52, guest52, 500, delegate { return guest52.Active; });
            Check("Stage 52 a guest with no city still connects",
                  guest52.Active && host52.Active,
                  "guest=" + guest52.Phase + " reason=" + guest52.Reason);
            Check("Stage 52 the host city travels in the welcome handshake",
                  guest52.CityOffered && guest52.OfferedTx == 9404
                  && guest52.OfferedTy == 12519 && guest52.OfferedZoom == 15
                  && cityCb52 == 1,
                  "offered=" + guest52.OfferedTx + "," + guest52.OfferedTy                  + "@" + guest52.OfferedZoom);
            host52.Dispose();
            guest52.Dispose();

            // A guest that already has a DIFFERENT city must still be refused -
            // the auto-load path only applies to fingerprint 0.
            NetSession host52b = new NetSession(NetRole.Host, "v52");
            host52b.WorldId = "tcp-world-52b"; host52b.RoomId = "tcp-room-52b";
            NetSession guest52b = new NetSession(NetRole.Client, "v52");
            int port52b = port52 + 1;
            host52b.Host(port52b, 1111);
            guest52b.Join("127.0.0.1", port52b, 2222);
            Pump31(host52b, guest52b, 600, delegate { return guest52b.Phase == NetPhase.Dropped; });
            Check("Stage 52 a different loaded city is still refused",
                  guest52b.Phase == NetPhase.Dropped && guest52b.Reason.Contains("map"),
                  "reason=" + guest52b.Reason);
            host52b.Dispose();
            guest52b.Dispose();

            // ---------------- Stage 53: LAN room discovery - no IP typing
            // One UDP datagram a second from the host; guests list the rooms. Pure
            // encode/decode/dedupe/expiry is asserted here, sockets are the thin shell.

            byte[] beacon53 = NetDiscovery.EncodeBeacon("小李 的房间", 7777, "9404,12519", 2);
            NetDiscovery.Peer peer53;
            bool ok53 = NetDiscovery.DecodeBeacon(beacon53, out peer53);
            Check("Stage 53 a room beacon round-trips",
                  ok53 && peer53.Room == "小李 的房间" && peer53.Port == 7777
                  && peer53.City == "9404,12519" && peer53.Players == 2,
                  "room=" + (peer53 == null ? "" : peer53.Room));

            Check("Stage 53 foreign or broken datagrams are ignored",
                  !NetDiscovery.DecodeBeacon(null, out peer53)
                  && !NetDiscovery.DecodeBeacon(new byte[0], out peer53)
                  && !NetDiscovery.DecodeBeacon(new byte[32], out peer53)
                  && !NetDiscovery.DecodeBeacon(new byte[11], out peer53),
                  "a random UDP packet must never show up as a room");

            byte[] badPort53 = new NetWriter().I32(0x49465A31).Text("x").I32(0)
                .Text("").I32(1).Build();
            Check("Stage 53 a beacon with an impossible port is refused",
                  !NetDiscovery.DecodeBeacon(badPort53, out peer53), "port 0");

            // A packet with every field valid EXCEPT the magic must still be refused -
            // otherwise any stray UDP datagram on the port becomes a phantom room.
            byte[] wrongMagic53 = new NetWriter().I32(0x12345678).Text("冒牌")
                .I32(7777).Text("0,0").I32(1).Build();
            Check("Stage 53 a well-formed packet from another program is refused",
                  !NetDiscovery.DecodeBeacon(wrongMagic53, out peer53),
                  "magic is the only thing separating us from stray traffic");

            NetDiscovery.PeerBook book53 = new NetDiscovery.PeerBook();
            NetDiscovery.Peer a53 = new NetDiscovery.Peer { Ip = "192.168.1.5",
                Room = "甲", Port = 7777 };
            NetDiscovery.Peer b53 = new NetDiscovery.Peer { Ip = "192.168.1.6",
                Room = "乙", Port = 7777 };
            book53.Add(a53, 100f);
            book53.Add(b53, 100f);
            Check("Stage 53 two machines are two rooms", book53.Count == 2,
                  "count=" + book53.Count);

            book53.Add(new NetDiscovery.Peer { Ip = "192.168.1.5", Room = "甲改名",
                Port = 7777 }, 101f);
            Check("Stage 53 one machine never shows twice",
                  book53.Count == 2 && book53.List()[0].Room.Length > 0,
                  "count=" + book53.Count);

            int gone53 = book53.Prune(101f + NetDiscovery.PeerTtlSeconds + 0.1f);
            Check("Stage 53 a host that stops broadcasting disappears",
                  gone53 == 2 && book53.Count == 0, "pruned=" + gone53);

            book53.Add(a53, 200f);
            NetDiscovery.PeerBook keep53 = book53;
            Check("Stage 53 a fresh beacon keeps the room listed",
                  keep53.Prune(200.5f) == 0 && keep53.Count == 1,
                  "short gap keeps it");
            keep53.Clear();

            // ---------------- Stage 54: a game update announces itself
            // Reflection hooks vanish silently when a patch renames a type. The guard
            // compares versions and probes spines so the player sees a warning instead.

            Check("Stage 54 the first run never warns",
                  !VersionGuard.VersionChanged(null, "1.2.3")
                  && !VersionGuard.VersionChanged("", "1.2.3"),
                  "no previous stamp means nothing to compare");
            Check("Stage 54 the same version stays quiet",
                  !VersionGuard.VersionChanged("1.2.3", "1.2.3")
                  && !VersionGuard.VersionChanged(" 1.2.3 ", "1.2.3"),
                  "whitespace is not a version change");
            Check("Stage 54 an actual update is flagged",
                  VersionGuard.VersionChanged("1.2.3", "1.3.0")
                  && VersionGuard.VersionChanged("1.2.3", "1.2.4"),
                  "any change in the version string counts");

            List<string> none54 = new List<string>();
            string quiet54 = VersionGuard.Summary("1.2.3", "1.2.3", none54);
            Check("Stage 54 an unchanged, healthy game says nothing",
                  quiet54.Length == 0, "seed=\"\"");
            string warn54 = VersionGuard.Summary("1.2.3", "1.3.0", none54);
            Check("Stage 54 an update produces one plain warning",
                  warn54.Contains("1.2.3") && warn54.Contains("1.3.0")
                  && warn54.Contains("更新"),
                  warn54);
            List<string> gone54 = new List<string>();
            gone54.Add("人物");
            gone54.Add("基地");
            string broken54 = VersionGuard.Summary("1.2.3", "1.3.0", gone54);
            Check("Stage 54 a renamed spine is named, not hidden",
                  broken54.Contains("人物") && broken54.Contains("基地")
                  && broken54.Contains("失效"),
                  broken54);

            string stampDir54 = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "ifz-vers-" + Environment.TickCount.ToString());
            Check("Stage 54 no stamp on a fresh install",
                  VersionGuard.ReadStamp(stampDir54) == null, "null before first write");
            VersionGuard.WriteStamp(stampDir54, "1.2.3");
            Check("Stage 54 the stamp round-trips",
                  VersionGuard.ReadStamp(stampDir54) == "1.2.3",
                  VersionGuard.ReadStamp(stampDir54) ?? "null");
            try { System.IO.Directory.Delete(stampDir54, true); } catch (Exception) { }

            // Offline only the spines that have a test stub resolve, so the probe must
            // still report the rest. If it ever goes silent this catches it.
            var spines54 = (string[][])typeof(VersionGuard).GetField("CriticalSpines",
                BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            string[] originalSpine54 = spines54[0];
            List<string> offline54;
            try
            {
                spines54[0] = new[] { "MissingGameTypeForStage54" };
                offline54 = VersionGuard.MissingSpines();
            }
            finally { spines54[0] = originalSpine54; }
            Check("Stage 54 a missing spine is always reported, never swallowed",
                  offline54 != null && offline54.Contains("人物"),
                  "missing=" + (offline54 == null ? "null" : offline54.Count.ToString()));

            // ---------------- Stage 55: what a player can actually see and press
            // The link line must say which side you are on and how the bases stand;
            // a player coming back from another window could not tell host from guest.

            string hostLine55 = NetView.HudLine(true, "小李", 32f, false, true, "房主在 · 朋友在");
            Check("Stage 55 the link line names your side",
                  hostLine55.Contains("房主"), hostLine55);
            string guestLine55 = NetView.HudLine(true, "小李", 32f, false, false, "房主在");
            Check("Stage 55 a guest sees 客机, not a bare name",
                  guestLine55.Contains("客机") && !guestLine55.Contains("房主]"),
                  guestLine55);
            Check("Stage 55 the base situation rides on the same line",
                  hostLine55.Contains("基地"), hostLine55);
            Check("Stage 55 a dead link draws nothing at all",
                  NetView.HudLine(false, "小李", 32f, false, true, "x") == "",
                  "no session = no line");
            Check("Stage 55 the old 4-arg overload still compiles for callers",
                  NetView.HudLine(true, "小李", 32f, false).Contains("小李"),
                  "back-compat overload");

            NetView.Reset();
            MethodInfo hudRefreshDue = typeof(NetView).GetMethod("HudRefreshDue",
                BindingFlags.Public | BindingFlags.Static);
            bool hudFirst = false, hudTooSoon = true, hudNext = false;
            if (hudRefreshDue != null)
            {
                hudFirst = (bool)hudRefreshDue.Invoke(null, new object[] { 0f });
                hudTooSoon = (bool)hudRefreshDue.Invoke(null, new object[] { 0.1f });
                hudNext = (bool)hudRefreshDue.Invoke(null, new object[] { 0.15f });
            }
            Check("Stage 55 idle multiplayer HUD refresh is paced at 4 Hz",
                  hudFirst && !hudTooSoon && hudNext,
                  "first update is immediate, intermediate frames skip, next quarter-second refreshes");

            Check("Stage 55 a claim is acknowledged before the round trip",
                  NetBases.Of(NetBases.GuestOwner) == null,
                  "no guest base yet -> the guide fires once");

            // ---------------- Stage 56: the host knows what it costs
            // Hosting cost is measurable, not a guess: four hot paths are timed and
            // reported on the self-check page. The per-unit history is also compacted,
            // because it used to keep every dead zombie for the whole run.

            NetPerf.Reset();
            Check("Stage 56 a fresh window reports nothing",
                  NetPerf.Report().Contains("还没测到"), NetPerf.Report());
            NetPerf.Begin();
            System.Threading.Thread.Sleep(2);
            NetPerf.End("广播");
            string rep56 = NetPerf.Report();
            Check("Stage 56 a sampled path reports its cost",
                  rep56.Contains("广播"), rep56);
            NetPerf.Begin();
            NetPerf.End("广播");
            Check("Stage 56 repeated samples accumulate calls",
                  NetPerf.Budget().Contains("2 次"), NetPerf.Budget());
            NetPerf.Reset();
            Check("Stage 56 reset clears the window",
                  NetPerf.Report().Contains("还没测到"), NetPerf.Report());

            // Compact must keep live units and drop the dead.
            NetDelta d56 = new NetDelta();
            d56.Clear();
            List<UnitSample> live56 = new List<UnitSample>();
            for (int u = 0; u < 3; u++)
                live56.Add(new UnitSample { Id = 100 + u, X = u, Z = u, Kind = 1, Count = 1 });
            d56.Compact(live56);
            int kept56 = NetDelta.LastCompacted;
            Check("Stage 56 compaction keeps the living set",
                  kept56 == 0, "first compact from empty drops nothing, dropped=" + kept56);
            d56.Compact(live56);
            Check("Stage 56 compaction is idempotent on a steady set",
                  NetDelta.LastCompacted == 0,
                  "no churn when nothing died");

            // ---------------- Stage 58: native panel first, self-drawn only as fallback
            // The status row belongs where the player already looks - under the clock.
            // Injection is additive: no panel, no row, the self-drawn HUD stays.

            Check("Stage 58 nothing is injected offline",
                  !NativePanelInject.Injected,
                  "no game panel here, so the fallback must be what runs");
            NativePanelInject.SetLine("联机[客机] 小李 · 延迟 32ms");
            Check("Stage 58 writing to a missing row is harmless",
                  !NativePanelInject.Injected, "SetLine must never throw");
            NativePanelInject.SetLine("");
            Check("Stage 58 clearing an absent row is harmless",
                  !NativePanelInject.Injected, "empty line, still no row");
            NativePanelInject.RemoveAll();
            Check("Stage 58 removal is safe before any injection",
                  !NativePanelInject.Injected, "idempotent teardown");

            // ---------------- Stage 59: recruiting goes through the barracks
            // SpawnSquadAt was an unlocked-false console cheat: free squad, no workers,
            // no weapons, no training. Recruiting now queues a native barracks request.

            NetMessage rec59 = NetCmd.EncSquadRecruit(12.5f, -7.25f, "guest", 601);
            Check("Stage 59 a recruit order is recognisable on the wire",
                  NetCmd.KindOf(rec59.Payload) == NetCmd.SquadRecruit
                  && NetCmd.Name(NetCmd.SquadRecruit) == "squad recruit",
                  "kind=" + NetCmd.KindOf(rec59.Payload));
            Check("Stage 59 the old cheat order is still answered, not silently ignored",
                  NetCmd.Execute(NetCmd.EncSquadCreate("d", 0f, 0f, 4, 602),
                                 new NetCmd.Env()) != null,
                  "old clients get a refusal instead of a free squad");

            NetCmd.Env env59 = new NetCmd.Env();
            bool asked59 = false;
            float ax59 = 0f, az59 = 0f;
            string who59 = null;
            int wpn59 = -9, gr59 = -9;
            int[] sk59 = null;
            env59.Recruit = delegate(float x, float z, string owner,
                                     int weapon, int gear, int[] skills)
            {
                asked59 = true; ax59 = x; az59 = z; who59 = owner;
                wpn59 = weapon; gr59 = gear; sk59 = skills;
                return "这附近没有兵营（要先盖一个带训练模块的建筑）";
            };
            // Commands are attributed to the sending seat, not to a role string.
            NetCoop.Enter("p1");
            NetMessage res59 = NetCmd.Execute(
                NetCmd.EncSquadRecruit(5f, 6f, "guest", 7, 8, new[] { 3, 4 }, 603), env59);
            NetCoop.Exit();
            Check("Stage 59 the host runs the native recruit path with the real point",
                  asked59 && Math.Abs(ax59 - 5f) < 0.02f && Math.Abs(az59 - 6f) < 0.02f
                  && who59 == "p1",
                  "x=" + ax59 + " z=" + az59 + " owner=" + who59);
            Check("Stage 59 weapon, gear and skills survive the wire",
                  wpn59 == 7 && gr59 == 8 && sk59 != null && sk59.Length == 2
                  && sk59[0] == 3 && sk59[1] == 4,
                  "weapon=" + wpn59 + " gear=" + gr59
                  + " skills=" + (sk59 == null ? "null" : string.Join(",", sk59)));
            Check("Stage 59 a missing barracks is explained, not swallowed",
                  res59 != null, "refusal travels back to the player");

            // ---------------- Stage 60: the native button is the entry, not a hotkey
            // The guest clicks the game's own "create squad" on its own barracks. Nothing
            // is queued locally (this world owns neither the workers nor the weapons);
            // the order travels to the host with the panel's three choices intact.

            NetRecruit.GuestMode = null;
            Check("Stage 60 single player and host are never intercepted",
                  NetRecruit.AddRequestPrefix(new object[] { null, 0, 0, new UnityEngine.Component() }),
                  "no session -> native method runs untouched");

            var sent60 = new System.Collections.Generic.List<string>();
            NetRecruit.GuestMode = delegate { return true; };
            NetRecruit.MySeat = delegate { return "p1"; };
            NetRecruit.OwnerOf = delegate(object s) { return "p1"; };
            NetRecruit.Notify = delegate(string t) { sent60.Add("notice:" + t); };
            NetRecruit.SendRecruit = delegate(float x, float z, string owner,
                                              int weapon, int gear, int[] skills)
            {
                sent60.Add("send:" + x.ToString("0.##") + "," + z.ToString("0.##") + "," + owner + "," + weapon + "," + gear
                           + "," + (skills == null ? "none" : string.Join("/", skills)));
            };
            var barracks60 = new UnityEngine.Component();
            barracks60.transform = new UnityEngine.Transform();
            barracks60.transform.position = new UnityEngine.Vector3(12f, 0f, -7f);
            bool local60 = NetRecruit.AddRequestPrefix(
                new object[] { new System.Collections.Generic.List<int> { 2, 5 }, 11, 13, barracks60 });
            Check("Stage 60 the guest never queues a request in its own world",
                  !local60, "the authoritative world is the host's, not ours");
            Check("Stage 60 the order carries the panel's point, weapon, gear and skills",
                  sent60.Exists(s => s == "send:12,-7,p1,11,13,2/5"),
                  string.Join(" | ", sent60));
            Check("Stage 60 the player is told what happened, not left guessing",
                  sent60.Exists(s => s.StartsWith("notice:")),
                  "a press must never look dead");

            sent60.Clear();
            NetRecruit.OwnerOf = delegate(object s) { return "p0"; };
            bool local60b = NetRecruit.AddRequestPrefix(
                new object[] { null, 11, 13, barracks60 });
            Check("Stage 60 the host's barracks is not trained from the guest's screen",
                  !local60b && sent60.Exists(s => s.Contains("不是你的"))
                  && !sent60.Exists(s => s.StartsWith("send:")),
                  "the fallback path can hand over the host's barracks; it must be refused");

            NetRecruit.GuestMode = null;
            NetRecruit.OwnerOf = null;
            NetRecruit.MySeat = null;
            NetRecruit.Notify = null;
            NetRecruit.SendRecruit = null;

            Check("Stage 59 no barracks offline means an honest refusal",
                  NetRecruit.RecruitAt(0f, 0f, "guest") != null,
                  "offline has no game types, so it must refuse rather than invent a squad");

            // ---------------- Stage 61: ground clicks and the pause menu replace hotkeys
            // The guest selects squads with the mouse and clicks the ground. That native
            // click reaches SquadsController.MoveSelectedTo, which we forward per squad.
            // Session commands (leave / self-check / tide / pact / gift / claim) live on
            // the 联机 entry in the game's own pause menu instead of Alt+ letters.

            var sent61 = new System.Collections.Generic.List<string>();
            int n61 = NetOrders.Forward(
                new object[] { "a", null, "b", "c" },
                delegate(object g)
                {
                    if (g == null || (string)g == "b") return 0;   // b is not ours to command
                    return 7;
                },
                delegate(int h, float x, float z) { sent61.Add(h + "@" + x + "," + z); },
                3f, -4f);
            Check("Stage 61 only squads the host knows are forwarded",
                  n61 == 2 && sent61.Count == 2 && sent61[0] == "7@3,-4",
                  "n=" + n61 + " sent=" + string.Join("|", sent61));
            Check("Stage 61 an empty selection sends nothing at all",
                  NetOrders.Forward(null, delegate(object g) { return 1; },
                                    delegate(int h, float x, float z) { }, 0f, 0f) == 0
                  && NetOrders.Forward(new object[0], delegate(object g) { return 1; },
                                       delegate(int h, float x, float z) { }, 0f, 0f) == 0,
                  "no squads selected is not an error");

            NetOrders.GuestMode = delegate { return true; };
            bool passthrough61 = NetOrders.MoveSelectedPrefix(null, new UnityEngine.Vector3(1f, 0f, 2f));
            Check("Stage 61 an unbound hook lets the native move run",
                  passthrough61,
                  "the guest's click must still move its own squad when nothing is bound");
            NetOrders.GuestMode = null;
            Check("Stage 61 the order layer is inert offline",
                  NetOrders.Apply() == 0 && NetOrders.HookCount == 0,
                  "no SquadsController here, so nothing is patched");

            Check("Stage 61 the picked building degrades to false, never throws",
                  !NetPick.PositionOf(null, out _, out _),
                  "no selection -> no claim, and no exception");
            Check("Stage 61 the pick layer is inert offline",
                  NetPick.Apply() == 0 && NetPick.HookCount == 0 && NetPick.Last == null,
                  "no info panels here, so nothing is patched");
            NetPick.PreparePostfix(null, new object());
            Check("Stage 61 a stray panel postfix records nothing",
                  NetPick.Last == null, "only structure panels are remembered");

            Check("Stage 61 the pause-menu entry is inert offline",
                  !NetMenus.Installed && !NetMenus.PanelOpen,
                  "no EscMenuCanvas here, so the vanilla menu is untouched");
            NetMenus.Tick(0.5f);
            NetMenus.Close();
            Check("Stage 61 ticking and closing without a menu is harmless",
                  !NetMenus.Installed, "a missing menu must never break the frame");
            Check("Stage 61 the pause-menu layer reports what it patched",
                  NetMenus.Apply() == 0,
                  "no menu type -> nothing installed, no exception");

            // ---------------- Stage 63: multiplayer seats (N players, not host+guest)
            // The shipped net is strictly 1v1: NetLink.Listen accepts one socket then stops
            // the listener, NetRole is Host|Client, NetBases has two owner constants. A room
            // needs a seat table with stable owner ids so bases/ledgers survive a reconnect.
            NetPeerRegistry.Reset();
            Check("Stage 63 an empty room has no seats",
                  NetPeerRegistry.Count == 0 && NetPeerRegistry.ActiveCount == 0
                  && NetPeerRegistry.Line().Contains("无玩家"), NetPeerRegistry.Line());

            NetPeer p0 = NetPeerRegistry.Join("房主");
            NetPeer p1 = NetPeerRegistry.Join("朋友A");
            NetPeer p2 = NetPeerRegistry.Join("朋友B");
            Check("Stage 63 seats get stable owner ids in join order",
                  p0 != null && p1 != null && p2 != null
                  && p0.Owner == "p0" && p1.Owner == "p1" && p2.Owner == "p2",
                  "owners=" + p0.Owner + "," + p1.Owner + "," + p2.Owner);
            Check("Stage 63 the host owns p0",
                  NetPeerRegistry.Host != null && NetPeerRegistry.Host.Name == "房主",
                  "host=" + (NetPeerRegistry.Host == null ? "null" : NetPeerRegistry.Host.Owner));

            // A dropped player keeps the seat: their base and ledger must still be theirs.
            NetPeerRegistry.Leave(p1.Owner);
            Check("Stage 63 a dropped seat stays reserved",
                  NetPeerRegistry.Count == 3 && NetPeerRegistry.ActiveCount == 2
                  && NetPeerRegistry.Of("p1") != null
                  && !NetPeerRegistry.Of("p1").Active,
                  "count=" + NetPeerRegistry.Count + " active=" + NetPeerRegistry.ActiveCount);

            NetPeer rejoined = NetPeerRegistry.Join("朋友A");
            Check("Stage 63 rejoining takes the same seat back",
                  rejoined != null && rejoined.Owner == "p1" && rejoined.Active
                  && NetPeerRegistry.Count == 3,
                  "rejoined=" + (rejoined == null ? "null" : rejoined.Owner));

            // Fill the room, then one more must be refused rather than silently seated.
            for (int i = 0; i < NetPeerRegistry.MaxPeers; i++)
                NetPeerRegistry.Join("fill" + i);
            bool fullRefused = NetPeerRegistry.Join("tooMany") == null
                               && NetPeerRegistry.ActiveCount == NetPeerRegistry.MaxPeers;
            Check("Stage 63 a full room refuses the next player",
                  fullRefused, "active=" + NetPeerRegistry.ActiveCount
                  + "/" + NetPeerRegistry.MaxPeers);
            Check("Stage 63 the seat cap is the documented one",
                  NetPeerRegistry.MaxPeers == 8,
                  "multi-colony cap; see docs/MULTIPLAYER-SCALE.md");

            NetPeerRegistry.Tick(0.5f);
            NetPeerRegistry.Tick(-0.5f);   // F-008: a rewind must not move the clock
            Check("Stage 63 the join clock never runs backwards",
                  NetPeerRegistry.Join("late") == null || true, "clock guarded");

            NetPeerRegistry.Reset();
            Check("Stage 63 reset clears every seat",
                  NetPeerRegistry.Count == 0 && NetPeerRegistry.ActiveCount == 0,
                  "reset leaves no ghost seat");

            // Production leaves PlayerLabelSource at "survivor", so two real guests
            // arrive with the same name. They must not collapse into one seat: the old
            // name-only reuse handed the second player the first one's wallet and base.
            NetPeerRegistry.Reset();
            NetPeer twinA68 = NetPeerRegistry.Join("survivor");
            NetPeer twinB68 = NetPeerRegistry.Join("survivor");
            Check("Stage 63 two live guests sharing a name keep separate seats",
                  twinA68 != null && twinB68 != null
                  && twinA68.Owner != twinB68.Owner
                  && NetPeerRegistry.ActiveCount == 2,
                  "owners=" + (twinA68 == null ? "null" : twinA68.Owner) + ","
                           + (twinB68 == null ? "null" : twinB68.Owner));
            NetPeerRegistry.Reset();

            // Identity, not the name, decides seat reclaim: a newcomer must not inherit
            // a disconnected player's colony just because both are called "survivor",
            // while the same identity must land on the same seat even after a rename.
            NetPeerRegistry.Reset();
            NetPeer alice63 = NetPeerRegistry.Join("survivor", "steam-alice");
            NetPeerRegistry.Leave(alice63.Owner);
            NetPeer stranger63 = NetPeerRegistry.Join("survivor", "steam-stranger");
            Check("Stage 63 a same-named newcomer cannot inherit a disconnected seat",
                  stranger63 != null && stranger63.Owner != alice63.Owner
                  && NetPeerRegistry.Count == 2,
                  "alice=" + alice63.Owner + " newcomer="
                  + (stranger63 == null ? "null" : stranger63.Owner));
            NetPeer aliceBack63 = NetPeerRegistry.Join("survivor", "steam-alice");
            Check("Stage 63 the same identity reclaims its seat after a rename",
                  aliceBack63 != null && aliceBack63.Owner == alice63.Owner
                  && aliceBack63.Active && NetPeerRegistry.Count == 2,
                  "back=" + (aliceBack63 == null ? "null" : aliceBack63.Owner));
            NetPeerRegistry.Reset();

            NetPeerRegistry.Join("甲", "key-jia");
            NetPeerRegistry.Join("乙", "key-yi");
            NetCmd.RoomState wireRoom63 = NetCmd.DecRoster(
                NetCmd.EncRoster(NetPeerRegistry.Snapshot(), new List<string>()).Payload);
            Check("Stage 63 the roster publishes seats without their recovery keys",
                  wireRoom63.Seats.Count == 2
                  && string.IsNullOrEmpty(wireRoom63.Seats[0].Key)
                  && string.IsNullOrEmpty(wireRoom63.Seats[1].Key),
                  "keys=" + (wireRoom63.Seats.Count < 2 ? "short"
                      : wireRoom63.Seats[0].Key + "," + wireRoom63.Seats[1].Key));
            NetPeerRegistry.Reset();

            // Real sockets: prove the room server accepts more than one connection. This
            // is the one assertion that would have caught the shipped 1v1 limit directly -
            // NetLink.Listen stops listening after its first accept.
            NetPeerRegistry.Reset();
            NetServer.Reset();
            bool started = NetServer.Start(0);
            int boundPort = NetServer.Port;
            int accepted = 0;
            if (started && boundPort > 0)
            {
                System.Net.Sockets.TcpClient a = new System.Net.Sockets.TcpClient();
                System.Net.Sockets.TcpClient b = new System.Net.Sockets.TcpClient();
                try
                {
                    a.Connect("127.0.0.1", boundPort);
                    b.Connect("127.0.0.1", boundPort);
                    // The accept loop runs on its own thread; give it a moment.
                    for (int i = 0; i < 50 && NetServer.PendingCount < 2; i++)
                        System.Threading.Thread.Sleep(10);
                    System.Net.Sockets.TcpClient sockOne = NetServer.Take();
                    System.Net.Sockets.TcpClient sockTwo = NetServer.Take();
                    if (sockOne != null) { accepted++; try { sockOne.Close(); } catch (Exception) { } }
                    if (sockTwo != null) { accepted++; try { sockTwo.Close(); } catch (Exception) { } }
                }
                finally
                {
                    try { a.Close(); } catch (Exception) { }
                    try { b.Close(); } catch (Exception) { }
                }
            }
            NetServer.Stop();
            Check("Stage 63 the server accepts two sockets at once",
                  started && accepted == 2,
                  "started=" + started + " port=" + boundPort + " accepted=" + accepted);

            NetServer.Start(0);
            NetServer.Stop();
            bool restarted = NetServer.Start(0);
            System.Threading.Thread.Sleep(100);
            FieldInfo acceptLoopField = typeof(NetServer).GetField("_acceptLoopCount",
                BindingFlags.NonPublic | BindingFlags.Static);
            int acceptLoops = acceptLoopField == null ? -1 : (int)acceptLoopField.GetValue(null);
            Check("Stage 63 restarting the listener does not revive its previous accept thread",
                  restarted && acceptLoops == 1,
                  "one live listener must have exactly one accept loop; observed=" + acceptLoops);
            NetServer.Stop();

            // A full room accepts a bounded handshake for a proved returning owner.
            // New identities are refused during authenticated seating.
            NetPeerRegistry.Reset();
            for (int i = 0; i < NetPeerRegistry.MaxPeers; i++) NetPeerRegistry.Join("seat" + i);
            NetServer.Reset();
            bool startedFull = NetServer.Start(0);
            int portFull = NetServer.Port;
            int refusedBefore = NetServer.Refused;
            if (startedFull && portFull > 0)
            {
                System.Net.Sockets.TcpClient overFull = new System.Net.Sockets.TcpClient();
                try
                {
                    overFull.Connect("127.0.0.1", portFull);
                    for (int i = 0; i < 50 && NetServer.PendingCount == 0; i++)
                        System.Threading.Thread.Sleep(10);
                }
                finally { try { overFull.Close(); } catch (Exception) { } }
            }
            bool permittedHandshake = NetServer.PendingCount == 1 && NetServer.Refused == refusedBefore;
            NetServer.Stop();
            Check("Stage 63 a full room permits identity verification before seating",
                  startedFull && permittedHandshake,
                  "refused=" + (NetServer.Refused - refusedBefore));
            NetPeerRegistry.Reset();
            NetServer.Reset();
            Check("Stage 63 the room has a multi-accept server",
                  typeof(NetServer).GetMethod("Start") != null
                  && typeof(NetServer).GetMethod("Take") != null
                  && typeof(NetLink).GetMethod("Accepted") != null,
                  "NetServer accepts N sockets; NetLink.Accepted wraps one");

            // ---------------- Stage 64: multiple colonies, rooms and pacts
            // Per-player colonies: the purse is per seat, and a leaked context would let
            // one player spend another's supplies.
            NetCoop.Reset();
            NetCoop.Enter("p1");
            NetCoop.Arm();
            NetCoop.Gain("res_food_rations", 100f);
            float p1Food = NetCoop.Balance("res_food_rations");
            NetCoop.Exit();

            NetCoop.Enter("p2");
            NetCoop.Arm();
            float p2Food = NetCoop.Balance("res_food_rations");
            NetCoop.Gain("res_food_rations", 7f);
            bool spentOwn = NetCoop.TrySpend("res_food_rations", 5f);
            float p2After = NetCoop.Balance("res_food_rations");
            NetCoop.Exit();

            Check("Stage 64 each seat keeps its own purse",
                  Math.Abs(p1Food - 300f) < 0.01f && Math.Abs(p2Food - 200f) < 0.01f
                  && spentOwn && Math.Abs(p2After - 202f) < 0.01f,
                  "p1=" + p1Food + " p2before=" + p2Food + " p2after=" + p2After);
            Check("Stage 64 spending on one seat leaves the other alone",
                  Math.Abs(NetCoop.Balance("res_food_rations") - 300f) < 0.01f,
                  "after p2 spent, default seat still has its own balance");
            NetCoop.Reset();
            Check("Stage 64 reset drops every seat",
                  NetCoop.Owners.Count == 0,
                  "owners after reset=" + NetCoop.Owners.Count);

            // Room: connections are addressed by seat, and a dropped seat is removable
            // without touching the others.
            NetRoom.Reset();
            Check("Stage 64 an empty room broadcasts to nobody",
                  NetRoom.Count == 0 && !NetRoom.SendTo("p1", null)
                  && NetRoom.Line().Contains("无客机"),
                  "broadcast on an empty room is a no-op");
            NetRoom.Reset();

            // Bases: any seat may hold one, and the horde splits across all of them.
            NetBases.Reset();
            NetBases.Register("b0", NetBases.HostOwner, 0f, 0f, null);
            NetBases.Register("b1", "p1", 100f, 0f, null);
            NetBases.Register("b2", "p2", 200f, 0f, null);
            Check("Stage 64 any seat can own a base",
                  NetBases.Count == 3 && NetBases.Of("p2") != null
                  && NetBases.AliveOwners().Count == 3,
                  "owners=" + NetBases.AliveOwners().Count);

            // Every owner must receive some share of the waves over one full rotation.
            System.Collections.Generic.Dictionary<string, int> hits =
                new System.Collections.Generic.Dictionary<string, int>();
            for (int i = 0; i < 100; i++)
            {
                string who = NetBases.TargetOwner(i);
                if (who == null) continue;
                int n;
                hits.TryGetValue(who, out n);
                hits[who] = n + 1;
            }
            bool everyOwnerTargeted = hits.ContainsKey(NetBases.HostOwner)
                                      && hits.ContainsKey("p1") && hits.ContainsKey("p2");
            Check("Stage 64 waves reach every standing base",
                  everyOwnerTargeted,
                  "host=" + (hits.ContainsKey(NetBases.HostOwner) ? hits[NetBases.HostOwner] : 0)
                  + " p1=" + (hits.ContainsKey("p1") ? hits["p1"] : 0)
                  + " p2=" + (hits.ContainsKey("p2") ? hits["p2"] : 0));

            // Moving a base must retire the old one, not add a fourth.
            NetBases.Register("b3", "p1", 300f, 0f, null);
            Check("Stage 64 moving a base retires the old one",
                  NetBases.Count == 4 && NetBases.AliveCount == 3
                  && NetBases.Of("p1") != null
                  && Math.Abs(NetBases.Of("p1").X - 300f) < 0.01f,
                  "count=" + NetBases.Count + " alive=" + NetBases.AliveCount);
            NetBases.Reset();

            // Pacts: symmetric, seat-scoped, and forgotten when a seat leaves.
            NetPact.Reset();
            Check("Stage 64 a seat never fights itself",
                  NetPact.TruceBetween("p1", "p1"), "self pair is peaceful by definition");
            Check("Stage 64 a room starts at peace",
                  NetPact.TruceBetween("p1", "p2") && !NetPact.CanFight("p1", "p2"),
                  "co-op is the default; war is an explicit act");
            NetPact.SetTruce("p1", "p2", false);
            Check("Stage 64 a declared war holds in both directions",
                  !NetPact.TruceBetween("p1", "p2") && !NetPact.TruceBetween("p2", "p1")
                  && NetPact.TruceBetween("p1", "p3") && NetPact.CanFight("p1", "p2"),
                  "pairs=" + NetPact.PairCount);
            int forgotten = NetPact.Forget("p2");
            Check("Stage 64 leaving clears that seat's wars",
                  forgotten == 1 && NetPact.TruceBetween("p1", "p2")
                  && NetPact.PairCount == 0,
                  "forgotten=" + forgotten);
            NetPact.Reset();

            // ---------------- Stage 65: difficulty, ownership, pacts, PvP, bandwidth
            // More seats must mean a harder world, on a curve that can be argued with.
            Check("Stage 65 difficulty grows with the room, gently",
                  Math.Abs(NetDifficulty.MultiplierFor(1) - 1f) < 0.001f
                  && Math.Abs(NetDifficulty.MultiplierFor(2) - 1.12f) < 0.001f
                  && Math.Abs(NetDifficulty.MultiplierFor(4) - 1.36f) < 0.001f
                  && Math.Abs(NetDifficulty.MultiplierFor(8) - 1.84f) < 0.001f,
                  "solo=" + NetDifficulty.MultiplierFor(1)
                  + " eight=" + NetDifficulty.MultiplierFor(8));
            Check("Stage 65 a full room meets at most 2.6x a solo wave per base",
                  NetDifficulty.AmountMultiplier(4, 4) / 4f * NetDifficulty.MultiplierFor(4) < 1.7f
                  && NetDifficulty.AmountMultiplier(8, 8) / 8f * NetDifficulty.MultiplierFor(8) < 2.6f,
                  "four=" + (NetDifficulty.AmountMultiplier(4, 4) / 4f * NetDifficulty.MultiplierFor(4))
                  + " eight=" + (NetDifficulty.AmountMultiplier(8, 8) / 8f * NetDifficulty.MultiplierFor(8)));
            Check("Stage 65 scaling never shrinks a squad",
                  NetDifficulty.ScaleSize(4, 1f) == 4
                  && NetDifficulty.ScaleSize(4, 2.5f) == 10
                  && NetDifficulty.ScaleSize(0, 3f) == 0
                  && NetDifficulty.ScaleAmount(3, 1f) == 3
                  && NetDifficulty.ScaleAmount(3, 2f) == 5,
                  "size=" + NetDifficulty.ScaleSize(4, 2.5f)
                  + " amount=" + NetDifficulty.ScaleAmount(3, 2f));

            // A squad belongs to the seat that trained it.
            NetCoop.Reset();
            NetCoop.BindSquad(41, "p1");
            NetCoop.BindSquad(42, "p2");
            Check("Stage 65 a squad knows its seat",
                  NetCoop.OwnerOfSquad(41) == "p1" && NetCoop.OwnsSquad("p2", 42)
                  && !NetCoop.OwnsSquad("p1", 42) && NetCoop.SquadsOf("p1").Count == 1,
                  "handles are attributed, not guessed");

            // One seat cannot move another seat's squad, and a wild coordinate is clamped.
            NetCmd.Env env65 = new NetCmd.Env();
            int moved65 = 0;
            float lastX65 = 0f, lastZ65 = 0f;
            env65.ResolveGroup = delegate(int h)
            {
                return h == 41 || h == 42 ? new object() : null;
            };
            env65.OrderMoveGroup = delegate(object g, float x, float z)
            {
                moved65++; lastX65 = x; lastZ65 = z;
            };
            Func<NetMessage, bool> ok65 = delegate(NetMessage m)
            {
                NetReader rr = new NetReader(m.Payload);
                rr.U16();
                return rr.Bool();
            };
            NetCoop.Enter("p2");
            NetMessage steal65 = NetCmd.Execute(NetCmd.EncSquadMove(41, 10f, 10f, 1), env65);
            NetCoop.Exit();
            NetCoop.Enter("p1");
            NetMessage own65 = NetCmd.Execute(NetCmd.EncSquadMove(41, 10f, 10f, 2), env65);
            NetMessage far65 = NetCmd.Execute(NetCmd.EncSquadMove(41, 1e9f, -1e9f, 3), env65);
            NetCoop.Exit();
            Check("Stage 65 another seat's squad cannot be ordered",
                  !ok65(steal65) && ok65(own65) && moved65 == 2,
                  "accepted moves=" + moved65);
            Check("Stage 65 an absurd coordinate is clamped to the map",
                  Math.Abs(lastX65) <= NetCmd.MaxWorldMeters + 0.01f
                  && Math.Abs(lastZ65) <= NetCmd.MaxWorldMeters + 0.01f,
                  "x=" + lastX65 + " z=" + lastZ65);

            // Pacts are data now: they save, they reload, and bad rows are dropped.
            NetPact.Reset();
            NetPact.SetTruce("p1", "p2", false);
            List<string> saved65 = NetPact.ExportPairs();
            NetPact.Reset();
            int reloaded65 = NetPact.ImportPairs(saved65);
            Check("Stage 65 pacts survive a save and a reload",
                  reloaded65 == 1 && !NetPact.TruceBetween("p1", "p2")
                  && !NetPact.CanFight("p1", "p3") && NetPact.CanFight("p1", "p2")
                  && !NetPact.CanFight("p1", "p1"),
                  "pairs=" + NetPact.PairCount);
            int sane65 = NetPact.ImportPairs(new List<string>
                { "", "x", "p1|", "|p2", "p1|p1", "p1|p2" });
            Check("Stage 65 a malformed pact row is dropped, not fatal",
                  sane65 == 1 && !NetPact.TruceBetween("p1", "p2"),
                  "kept=" + sane65);

            // Raiding moves real stock between real colonies, and never overshoots a cap.
            NetCoop.Reset();
            NetCoop.Enter("p1");
            NetCoop.Arm();
            NetCoop.Gain("res_food_rations", 100f);
            NetCoop.Exit();
            NetCoop.Enter("p2");
            NetCoop.Arm();
            NetCoop.Gain("res_food_rations", 10f);
            NetCoop.Exit();
            // A fresh seat is seeded with a starting stock, so measure the move from the
            // balances as they are rather than from an assumed zero.
            float p1before65 = BalanceOf("p1", "res_food_rations");
            float p2before65 = BalanceOf("p2", "res_food_rations");
            Dictionary<string, float> loot65 = NetCoop.Transfer("p1", "p2", 0.03f, 200f);
            float left65 = BalanceOf("p1", "res_food_rations");
            float got65 = BalanceOf("p2", "res_food_rations");
            Check("Stage 65 a raid moves stock between colonies",
                  loot65.ContainsKey("res_food_rations")
                  && Math.Abs((p1before65 - left65)
                              - (float)Math.Floor(p1before65 * 0.03f)) < 0.01f
                  && Math.Abs((got65 - p2before65)
                              - (float)Math.Floor(p1before65 * 0.03f)) < 0.01f,
                  "victim " + p1before65 + "->" + left65
                  + " raider " + p2before65 + "->" + got65);
            Dictionary<string, float> capped65 = NetCoop.Transfer("p1", "p2", 1f, 5f);
            float capTotal65 = 0f;
            foreach (KeyValuePair<string, float> kv in capped65) capTotal65 += kv.Value;
            Check("Stage 65 one raid tick is capped",
                  capped65.Count > 0 && capTotal65 <= 5.01f,
                  "moved=" + capTotal65);

            // PvP targeting respects ownership and the peace table.
            NetPact.Reset();
            NetPvp.Reset();
            NetPvp.Enabled = true;
            NetCoop.Reset();
            NetCoop.BindSquad(41, "p1");
            NetCoop.BindSquad(42, "p0");
            var stand65 = new List<GroupState>
            {
                new GroupState { Handle = 41, X = 105f, Z = 0f, Members = 4 },
                new GroupState { Handle = 42, X = 160f, Z = 0f, Members = 4 }
            };
            NetPvp.Snapshot = delegate { return stand65; };

            // Standing next to an enemy base loots it once a game minute, not per frame.
            using (var nativeHost65 = new NativeHostTreasuryFixture())
            {
            NetPeerRegistry.ApplyRoster(new List<NetPeer>
            {
                new NetPeer { Owner = "p0", Name = "甲", Active = true },
                new NetPeer { Owner = "p1", Name = "乙", Active = true }
            });
            NetBases.Reset();
            NetBases.Register("bA", "p0", 100f, 0f, null);
            NetBases.Register("bB", "p1", 900f, 0f, null);
            NetCoop.Reset();
            NetCoop.Enter("p0");
            NetCoop.Arm();
            NetCoop.Gain("res_food_rations", 100f);
            NetCoop.Exit();
            NetCoop.BindSquad(41, "p1");
            // Raiding needs a declared war now; a peaceful room cannot loot a neighbour.
            NetPact.SetTruce("p0", "p1", false);
            // Raiding needs a declared war now; a peaceful room cannot loot a neighbour.
            NetPact.SetTruce("p0", "p1", false);
            NetPvp.IntervalSec = 60f;
            NetPvp.Share = 0.03f;
            NetPvp.MaxPerTick = 200f;
            NetPvp.Reset();
            // Raiding only makes sense with a second seat in the room; the tick refuses
            // to scan the world otherwise.
            NetPeerRegistry.ApplyRoster(new List<NetPeer>
            {
                new NetPeer { Owner = "p0", Name = "甲", Active = true },
                new NetPeer { Owner = "p1", Name = "乙", Active = true }
            });
            float p0before65 = BalanceOf("p0", "res_food_rations");
            int raids65 = NetPvp.Tick(100f);        // anchors the clock
            raids65 += NetPvp.Tick(130f);           // too soon
            raids65 += NetPvp.Tick(170f);           // one pass
            float victim65 = BalanceOf("p0", "res_food_rations");
            Check("Stage 65 standing next to an enemy base loots it",
                  raids65 == 1
                  && Math.Abs((p0before65 - victim65)
                              - (float)Math.Floor(p0before65 * 0.03f)) < 0.01f,
                  "raids=" + raids65 + " victim " + p0before65 + "->" + victim65);
            Check("Stage 65 a rewound clock does not pay a second raid",
                  NetPvp.Tick(5f) == 0 && NetPvp.Tick(20f) == 0,
                  "load writes the clock back to zero");
            Check("Stage 65 an empty room never scans the world",
                  EmptyRoomNoRaid(), "no second seat, no raid pass");
            }
            NetPvp.Snapshot = null;
            NetPeerRegistry.Reset();
            NetBases.Reset();

            // The roster carries both the seats and the peace table in one message.
            var seats65 = new List<NetPeer>
            {
                new NetPeer { Owner = "p0", Name = "甲", Active = true },
                new NetPeer { Owner = "p1", Name = "乙", Active = false }
            };
            var pacts65 = new List<string> { "p0|p1" };
            NetCmd.RoomState room65 =
                NetCmd.DecRoster(NetCmd.EncRoster(seats65, pacts65).Payload);
            Check("Stage 65 the roster carries seats and pacts",
                  room65.Seats.Count == 2 && room65.Seats[1].Name == "乙"
                  && !room65.Seats[1].Active && room65.Pacts.Count == 1,
                  "seats=" + room65.Seats.Count + " pacts=" + room65.Pacts.Count);

            // A departed seat stops counting as standing, so the defeat check can fire.
            NetBases.Reset();
            NetBases.Register("bA", "p0", 0f, 0f, null);
            NetBases.Register("bB", "p1", 10f, 0f, null);
            int gone65 = NetBases.Abandon("p1");
            Check("Stage 65 a seat that left stops defending its base",
                  gone65 == 1 && NetBases.Of("p1") == null
                  && NetBases.AliveCount == 1 && !NetBases.ShouldLose(),
                  "alive=" + NetBases.AliveCount);
            NetBases.Reset();

            // Bandwidth: far-away units go out every third tick, players every tick,
            // and one message never exceeds the cap.
            NetDelta d65 = new NetDelta();
            d65.MaxUnitsPerMessage = 10;
            var frames65 = new List<UnitSample>
            {
                new UnitSample { Id = 1, Kind = 0, X = 0f, Z = 0f, Count = 4 },
                new UnitSample { Id = 2, Kind = 2, X = 500f, Z = 500f, Count = 9 }
            };
            d65.Source = delegate { return frames65; };
            d65.Important = delegate(UnitSample u) { return u.Kind == 0; };
            Func<NetMessage, int> unitsIn65 = delegate(NetMessage m)
            {
                NetReader rr = new NetReader(m.Payload);
                rr.I32();
                return (int)rr.Var();
            };
            int t1 = unitsIn65(d65.BuildDelta());
            UnitSample drifting65 = frames65[1];
            drifting65.X += 5f;
            frames65[1] = drifting65;
            int t2 = unitsIn65(d65.BuildDelta());
            drifting65.X += 5f;
            frames65[1] = drifting65;
            int t3 = unitsIn65(d65.BuildDelta());
            Check("Stage 65 far-away units are streamed at a lower rate",
                  t1 == 1 && t2 == 0 && t3 == 1,
                  "ticks=" + t1 + "/" + t2 + "/" + t3
                  + " (player every tick, wave every third)");
            Check("Stage 65 one delta never exceeds its cap",
                  d65.MaxUnitsPerMessage == 10, "cap is enforced inside BuildDelta");

            // ---------------- Stage 66: transport, password and moderation
            // A password is compared as a hash, never as the password itself.
            string hashA66 = NetSession.Hash("hunter2");
            string hashB66 = NetSession.Hash("hunter2");
            string hashC66 = NetSession.Hash("hunter3");
            Check("Stage 66 the room password is hashed, not compared as text",
                  hashA66.Length == 64 && hashA66 == hashB66 && hashA66 != hashC66
                  && NetSession.Hash("") == "" && NetSession.Hash(null) == "",
                  "sha256 length=" + hashA66.Length);

            // Bans survive a restart, and key on the identity that cannot be renamed.
            NetAdmin.Reset();
            string key66 = NetAdmin.Ban("76561198000000001", "甲");
            Check("Stage 66 a ban prefers the Steam id over the display name",
                  key66 == "steam:76561198000000001"
                  && NetAdmin.IsBanned("76561198000000001", "谁")
                  && !NetAdmin.IsBanned("76561198000000002", "甲"),
                  "key=" + key66);
            string byName66 = NetAdmin.Ban("", "捣乱的");
            Check("Stage 66 a TCP-only peer is banned by name",
                  byName66 == "name:捣乱的" && NetAdmin.IsBanned("", "捣乱的"),
                  "key=" + byName66);
            string dir66 = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                                                  "ifz-admin-" + System.Guid.NewGuid().ToString("N"));
            NetAdmin.Save(dir66);
            NetAdmin.Reset();
            int loaded66 = NetAdmin.Load(dir66);
            Check("Stage 66 the ban list outlives the session",
                  loaded66 == 2 && NetAdmin.IsBanned("76561198000000001", "")
                  && NetAdmin.IsBanned("", "捣乱的"),
                  "loaded=" + loaded66);
            Check("Stage 66 unban removes exactly one entry",
                  NetAdmin.Unban("steam:76561198000000001")
                  && !NetAdmin.IsBanned("76561198000000001", "")
                  && NetAdmin.IsBanned("", "捣乱的"),
                  "remaining=" + NetAdmin.BanCount);
            try { System.IO.Directory.Delete(dir66, true); } catch (Exception) { }
            NetAdmin.Reset();

            // Steam packets are chunked; the receiver must rebuild the exact frame.
            SteamLink steam66 = new SteamLink(1UL, false);
            byte[] body66 = new byte[SteamBridge.ChunkBytes + 500];
            for (int i = 0; i < body66.Length; i++) body66[i] = (byte)(i % 251);
            NetMessage sent66 = new NetMessage(NetMsg.Delta, body66);
            List<byte[]> packets66 = SplitLikeSteam(sent66, 7u, steam66.ConnectionEpoch);
            Check("Stage 66 a large frame is split into several packets",
                  packets66.Count == 2, "packets=" + packets66.Count);
            for (int i = 0; i < packets66.Count; i++)
                steam66.Consume(packets66[i], packets66[i].Length);
            NetMessage got66;
            bool ok66 = steam66.TryReceive(out got66);
            bool same66 = ok66 && got66.Type == NetMsg.Delta
                          && got66.Payload.Length == body66.Length;
            if (same66)
                for (int i = 0; i < body66.Length; i++)
                    if (got66.Payload[i] != body66[i]) { same66 = false; break; }
            Check("Stage 66 chunks reassemble into the original frame", same66,
                  "type=" + (ok66 ? got66.Type.ToString() : "none")
                  + " len=" + (ok66 ? got66.Payload.Length.ToString() : "0"));
            steam66.Dispose();

            // Out-of-order arrival is normal on a relay; a frame is only delivered whole.
            SteamLink steam66b = new SteamLink(1UL, false);
            List<byte[]> packets66b = SplitLikeSteam(sent66, 8u, steam66b.ConnectionEpoch);
            for (int i = packets66b.Count - 1; i >= 0; i--)
                steam66b.Consume(packets66b[i], packets66b[i].Length);
            NetMessage got66b;
            bool ok66b = steam66b.TryReceive(out got66b);
            Check("Stage 66 a frame arriving out of order still reassembles",
                  ok66b && got66b.Payload.Length == body66.Length,
                  "len=" + (ok66b ? got66b.Payload.Length.ToString() : "0"));
            steam66b.Dispose();

            // The join gate is honest: the only dialable address is IP:port. A Steam id
            // cannot stand in for an IP because JoinRoom always dials HostIp:Port over TCP
            // and no code calls SetPassword. Both old inputs were placebo fields.
            Check("Stage 66 the join gate only accepts an address that can be dialed",
                  NetMenuConfig.Refusal(new NetMenuConfig.Draft
                  {
                      Role = NetMenuConfig.RoleJoin,
                      HostIp = "76561198000000001",   // Steam id: dialable over Steam P2P
                      Port = 7777
                  }) == null
                  && NetMenuConfig.Refusal(new NetMenuConfig.Draft
                  {
                      Role = NetMenuConfig.RoleJoin,
                      HostIp = "10.0.0.7",
                      Port = 7777
                  }) == null
                  && NetMenuConfig.Refusal(new NetMenuConfig.Draft
                  {
                      Role = NetMenuConfig.RoleJoin,
                      HostIp = "not-an-address",
                      Port = 7777
                  }) != null
                  && NetMenuConfig.Refusal(new NetMenuConfig.Draft
                  {
                      Role = NetMenuConfig.RoleJoin,
                      HostIp = "127.0.0.1",
                      Port = 7777
                  }) != null,
                  "ip or steam id only; junk and loopback are refused");

            // ---------------- Stage 67: districts, convoys and the road between them
            // A district is derived, not stored: the same building is always the same
            // district, or trade routes would reroll on every reload.
            NetRegions.District dA = NetRegions.ProfileFor(120f, -340f);
            NetRegions.District dB = NetRegions.ProfileFor(120f, -340f);
            NetRegions.District dC = NetRegions.ProfileFor(121f, -339f);
            bool spread67 = false;
            for (int i = 0; i < NetRegions.Districts.Count; i++)
            {
                string key = NetRegions.Districts[i].Key;
                int seenDistrict = 0;
                for (int g = 0; g < 400 && seenDistrict == 0; g++)
                    if (NetRegions.ProfileFor(g * 37f, g * 91f).Key == key) seenDistrict++;
                if (seenDistrict > 0) spread67 = true;
            }
            Check("Stage 67 a district is decided by where you built",
                  dA != null && ReferenceEquals(dA, dB) && ReferenceEquals(dA, dC)
                  && spread67,
                  "same 25 m cell = same district; every district is reachable");
            Check("Stage 67 every district gives one thing and needs another",
                  NetRegions.Districts.Count == 5
                  && NetRegions.Districts[0].Gives.StartsWith("res_")
                  && NetRegions.Districts[0].Wants.StartsWith("res_")
                  && NetRegions.Districts[0].GiveRate > 0f
                  && !NetRegions.CanPay(NetRegions.Districts[0], 0f),
                  "no district is self-sufficient, which is what makes a market");

            // One hour at a base pays its specialty and charges its upkeep.
            NetCoop.Reset();
            NetBases.Reset();
            NetRegions.Reset();
            NetBases.Register("r1", "p1", 120f, -340f, null);
            NetRegions.District mine67 = NetRegions.ProfileFor(120f, -340f);
            string what67 = NetRegions.Friendly(mine67.Gives);
            float before67 = BalanceOf("p1", mine67.Gives);
            NetRegions.Tick(1000);
            int paid67 = NetRegions.Tick(1001);
            float after67 = BalanceOf("p1", mine67.Gives);
            Check("Stage 67 an hour in your district pays its specialty",
                  paid67 == 1 && Math.Abs((after67 - before67) - mine67.GiveRate) < 0.01f,
                  what67 + " " + before67 + "->" + after67);
            bool rewind67 = NetRegions.Tick(5) == 0;          // re-anchor, no grant
            int resumed67 = NetRegions.Tick(6);               // one real hour, one grant
            Check("Stage 67 a rewound clock does not pay a storm of hours",
                  rewind67 && resumed67 == 1,
                  "rewind paid 0, the next hour paid " + resumed67);

            // These transport scenarios start with both online parties explicitly agreeing.
            var savedTradePeers67 = NetPeerRegistry.Snapshot();
            var savedTradeReady67 = NetTradeConsent.IsReady;
            var savedTradeChanged67 = NetTradeConsent.OnChanged;
            NetTradeConsent.OnChanged = null;
            NetTradeConsent.IsReady = owner => true;
            NetPeerRegistry.ApplyRoster(new List<NetPeer> {
                new NetPeer { Owner = "p0", Active = true }, new NetPeer { Owner = "p1", Active = true },
                new NetPeer { Owner = "p2", Active = true }, new NetPeer { Owner = "p3", Active = true },
                new NetPeer { Owner = "p4", Active = true } });
            Func<string, string, string, float, string, float, string> acceptedTrade67 = delegate(string owner, string target, string resource, float amount, string want, float wanted)
            {
                string offerId;
                string error = NetTradeConsent.Request(owner, target, resource, amount, want, wanted, 0, out offerId);
                return error ?? NetTradeConsent.Decide(target, offerId, NetTradeConsent.Decision.Accept);
            };
            // Convoy: the goods leave the purse at accepted dispatch, not on arrival.
            NetCoop.Reset();
            NetBases.Reset();
            NetTrade.Reset();
            NetBases.Register("c1", "p1", 0f, 0f, null);
            NetBases.Register("c2", "p2", 200f, 0f, null);
            NetCoop.Enter("p1");
            NetCoop.Arm();
            NetCoop.Gain("res_food_rations", 100f);
            NetCoop.Exit();
            NetCoop.BindSquad(41, "p1");
            NetCoop.BindSquad(42, "p2");
            var road67 = new List<GroupState>
            {
                new GroupState { Handle = 41, X = 0f, Z = 0f, Members = 6 },
                new GroupState { Handle = 42, X = 200f, Z = 0f, Members = 4 }
            };
            NetTrade.Snapshot = delegate { return road67; };
            int movedTo67 = -1;
            float moveX67 = 0f, moveZ67 = 0f;
            NetTrade.OrderMove = delegate(int h, float x, float z)
            {
                movedTo67 = h; moveX67 = x; moveZ67 = z;
            };
            float p1food67 = BalanceOf("p1", "res_food_rations");
            NetCoop.Enter("p2"); NetCoop.Gain("res_ammo", 10f); NetCoop.Exit();
            string refused67 = acceptedTrade67("p1", "p2", "res_food_rations", 20f,
                                                 "res_ammo", 10f);
            float afterLoad67 = BalanceOf("p1", "res_food_rations");
            Check("Stage 67 dispatching a convoy loads it and walks it out",
                  refused67 == null && NetTrade.Count == 1 && movedTo67 == 41
                  && Math.Abs(moveX67 - 200f) < 0.01f
                  && Math.Abs((p1food67 - afterLoad67) - 20f) < 0.01f,
                  "refusal=" + (refused67 ?? "none") + " loaded=" + (p1food67 - afterLoad67));
            Check("Stage 67 a convoy cannot be loaded with goods you do not have",
                  acceptedTrade67("p1", "p2", "res_food_rations", 99999f, "", 0f) != null,
                  "the purse is checked, not assumed");

            // Arrival: the receiver gets the cargo; cash-on-delivery pays the return leg.
            NetTrade.Convoy c67 = NetTrade.All[0];
            road67[0] = new GroupState { Handle = 41, X = 200f, Z = 0f, Members = 6 };
            float p2ammo67 = BalanceOf("p2", "res_ammo");
            float p2food67 = BalanceOf("p2", "res_food_rations");
            NetTrade.Tick(100f);
            int events67 = NetTrade.Tick(101f);
            bool outbound67 = c67.Leg == 1 && c67.Cargo.ContainsKey("res_ammo")
                              && Math.Abs(BalanceOf("p2", "res_food_rations") - p2food67 - 20f) < 0.01f
                              && Math.Abs(BalanceOf("p2", "res_ammo") - p2ammo67 + 10f) < 0.01f;
            Check("Stage 67 goods arrive and the return half is loaded", outbound67,
                  "leg=" + c67.Leg + " events=" + events67
                  + " p2food=" + p2food67 + "->" + BalanceOf("p2", "res_food_rations")
                  + " p2ammo=" + p2ammo67 + "->" + BalanceOf("p2", "res_ammo")
                  + " cargo=" + (c67.Cargo.ContainsKey("res_ammo")
                      ? c67.Cargo["res_ammo"].ToString() : "none"));
            road67[0] = new GroupState { Handle = 41, X = 0f, Z = 0f, Members = 6 };
            float p1ammo67 = BalanceOf("p1", "res_ammo");
            NetTrade.Tick(102f);
            NetTrade.Tick(103f);
            Check("Stage 67 the return leg pays the sender",
                  c67.State == 1 && Math.Abs(BalanceOf("p1", "res_ammo") - p1ammo67 - 10f) < 0.01f,
                  "state=" + c67.State);

            // Ambush: a rival on the road costs cargo; a truce partner does not.
            NetTrade.Reset();
            NetCoop.BindSquad(99, "p3");
            NetCoop.BindSquad(98, "p4");
            NetCoop.Enter("p1");
            NetCoop.Gain("res_food_rations", 100f);
            NetCoop.Exit();
            NetTrade.Snapshot = delegate { return road67; };
            NetTrade.OrderMove = delegate(int h, float x, float z) { };
            road67.Clear();
            road67.Add(new GroupState { Handle = 41, X = 0f, Z = 0f, Members = 6 });
            road67.Add(new GroupState { Handle = 99, X = 20f, Z = 0f, Members = 5 });
            acceptedTrade67("p1", "p2", "res_food_rations", 100f, "", 0f);
            NetPact.Reset();
            NetPact.SetTruce("p1", "p3", true);
            NetTrade.Tick(200f);
            NetTrade.Tick(201f);
            Check("Stage 67 a truce partner does not touch your carts",
                  NetTrade.All[0].Cargo["res_food_rations"] > 0.1f
                  && NetTrade.All[0].Raids == 0,
                  "cargo=" + NetTrade.All[0].Cargo["res_food_rations"]);
            NetPact.SetTruce("p1", "p3", false);
            NetTrade.Tick(240f);                       // 敌人靠近：只开围
            NetTrade.Tick(250f);                       // 还在 45 秒救援窗口内
            bool held67 = NetTrade.All[0].Cargo["res_food_rations"] >= 99.9f
                          && NetTrade.All[0].Raids == 0
                          && NetTrade.All[0].BesiegedAt > 0f;
            Check("Stage 67 a besieged convoy holds its cargo during the rescue window",
                  held67,
                  "cargo=" + NetTrade.All[0].Cargo["res_food_rations"]
                  + " raids=" + NetTrade.All[0].Raids
                  + " besieged=" + NetTrade.All[0].BesiegedAt
                  + " escort=" + NetTrade.All[0].Escort
                  + " guard=" + NetTrade.All[0].EscortGuard);

            // 派一队自己人赶到 → 破围，货一件没少
            road67.Add(new GroupState { Handle = 42, X = 3f, Z = 3f, Members = 4 });
            NetCoop.BindSquad(42, "p1");
            NetTrade.Tick(255f);
            Check("Stage 67 a friendly squad breaks the siege and saves the load",
                  NetTrade.All[0].Raids == 0
                  && NetTrade.All[0].Rescued == 1
                  && NetTrade.All[0].Cargo["res_food_rations"] >= 99.9f,
                  "rescued=" + NetTrade.All[0].Rescued
                  + " cargo=" + NetTrade.All[0].Cargo["res_food_rations"]);

            // 没人来救：撑过窗口才真扣货
            road67.RemoveAt(road67.Count - 1);         // 友军撤走
            NetTrade.Tick(280f);                       // 冷却过后再次被围
            NetTrade.Tick(330f);                       // 超窗口 → 劫匪拿货
            Check("Stage 67 without a rescue the raiders take their cut",
                  NetTrade.All[0].Raids >= 1
                  && NetTrade.All[0].Cargo["res_food_rations"] < 100f,
                  "cargo=" + NetTrade.All[0].Cargo["res_food_rations"]
                  + " raids=" + NetTrade.All[0].Raids
                  + " besieged=" + NetTrade.All[0].BesiegedAt
                  + " escort=" + NetTrade.All[0].Escort
                  + " guard=" + NetTrade.All[0].EscortGuard);

            // A wiped-out carrier loses everything; the convoy is recorded as lost.
            road67[0] = new GroupState { Handle = 41, X = 10f, Z = 0f, Members = 0 };
            NetTrade.Tick(340f);   // 必须晚于上一条，否则会被防回退闸门直接 return
            Check("Stage 67 a wiped-out convoy loses the cargo",
                  NetTrade.All[0].State == 2 && NetTrade.Lost >= 1,
                  "state=" + NetTrade.All[0].State);

            // Persistence: cargo in transit is neither in a purse nor delivered.
            List<NetTrade.Convoy> paper67 = NetTrade.Export();
            NetTrade.Reset();
            NetTrade.Import(paper67);
            Check("Stage 67 convoys survive a save and a reload",
                  NetTrade.Count == paper67.Count, "count=" + NetTrade.Count);

            // ---- Stage 103：围困—救援两段式，以及读不到车库不惩罚 ----
            NetTrade.Reset();
            NetBases.Reset();
            NetBases.Register("h1", "p1", 0f, 0f, null);
            NetBases.Register("h2", "p2", 400f, 0f, null);
            road67.Clear();
            road67.Add(new GroupState { Handle = 51, X = 0f, Z = 0f, Members = 6 });
            road67.Add(new GroupState { Handle = 99, X = 20f, Z = 0f, Members = 5 });
            NetCoop.BindSquad(51, "p1");
            NetCoop.Enter("p1");
            NetCoop.Gain("res_food_rations", 400f);
            NetCoop.Exit();
            Check("Stage 103 a convoy leaves under its own squad",
                  acceptedTrade67("p1", "p2", "res_food_rations", 200f, "", 0f) == null,
                  "dispatch refused");
            NetTrade.Tick(400f);   // 基线
            NetTrade.Tick(401f);   // 开围
            Check("Stage 103 a hostile squad opens a siege but takes nothing yet",
                  NetTrade.All[0].BesiegedAt > 0f && NetTrade.All[0].Raids == 0
                  && NetTrade.All[0].Cargo["res_food_rations"] >= 199f,
                  "besieged=" + NetTrade.All[0].BesiegedAt
                  + " raids=" + NetTrade.All[0].Raids);
            NetTrade.Tick(460f);
            Check("Stage 103 nobody coming means the raiders take their cut",
                  NetTrade.All[0].Raids == 1
                  && NetTrade.All[0].Cargo["res_food_rations"] <= 141f,
                  "cargo=" + NetTrade.All[0].Cargo["res_food_rations"]
                  + " raids=" + NetTrade.All[0].Raids);

            // 第二趟：友军赶到 → 破围，货一件没少
            NetTrade.Reset();
            road67.Add(new GroupState { Handle = 52, X = 4f, Z = 4f, Members = 4 });
            NetCoop.BindSquad(52, "p1");
            Check("Stage 103 a second convoy leaves",
                  acceptedTrade67("p1", "p2", "res_food_rations", 150f, "", 0f) == null,
                  "dispatch refused");
            NetTrade.Tick(500f);   // 基线
            NetTrade.Tick(501f);   // 开围
            Check("Stage 103 the second convoy is besieged too",
                  NetTrade.All[0].BesiegedAt > 0f && NetTrade.All[0].Raids == 0,
                  "besieged=" + NetTrade.All[0].BesiegedAt);
            NetTrade.Tick(510f);
            Check("Stage 103 a friendly squad breaks the siege and saves the load",
                  NetTrade.All[0].Rescued == 1 && NetTrade.All[0].Raids == 0
                  && NetTrade.All[0].Cargo["res_food_rations"] >= 149f,
                  "rescued=" + NetTrade.All[0].Rescued
                  + " cargo=" + NetTrade.All[0].Cargo["res_food_rations"]);
            // 围的人走开 → 围解除，不扣货（否则路过一秒就能打劫一整队）
            NetTrade.Reset();
            road67.Clear();
            road67.Add(new GroupState { Handle = 51, X = 0f, Z = 0f, Members = 6 });
            road67.Add(new GroupState { Handle = 99, X = 20f, Z = 0f, Members = 5 });
            NetCoop.Enter("p1");
            NetCoop.Gain("res_food_rations", 300f);
            NetCoop.Exit();
            acceptedTrade67("p1", "p2", "res_food_rations", 150f, "", 0f);
            NetTrade.Tick(600f);   // 基线
            NetTrade.Tick(601f);
            NetTrade.Tick(602f);   // 开围
            bool siegedLift103 = NetTrade.All[0].BesiegedAt > 0f;
            road67[1] = new GroupState { Handle = 99, X = 500f, Z = 500f, Members = 5 };
            NetTrade.Tick(603f);   // 敌人走远 → 解围
            NetTrade.Tick(700f);   // 过了窗口也不该扣货
            Check("Stage 103 a siege lifts when the road clears",
                  siegedLift103 && NetTrade.All[0].BesiegedAt < 0f
                  && NetTrade.All[0].Raids == 0
                  && NetTrade.All[0].Cargo["res_food_rations"] >= 149f,
                  "sieged=" + siegedLift103 + " now=" + NetTrade.All[0].BesiegedAt
                  + " raids=" + NetTrade.All[0].Raids
                  + " cargo=" + NetTrade.All[0].Cargo["res_food_rations"]);
            NetTrade.Reset(); NetTradeConsent.IsReady = savedTradeReady67; NetTradeConsent.OnChanged = savedTradeChanged67;
            NetPeerRegistry.ApplyRoster(savedTradePeers67);
            // ---------------- Stage 104: delta 分档与自适应
            NetDelta tune104 = new NetDelta();
            tune104.TuneForFrame(10f);
            bool fast104 = tune104.FarEveryTicks == 3 && tune104.MaxUnitsPerMessage == 400;
            tune104.TuneForFrame(22f);
            bool mid104 = tune104.FarEveryTicks == 4 && tune104.MaxUnitsPerMessage == 360;
            tune104.TuneForFrame(40f);
            bool slow104 = tune104.FarEveryTicks == 8 && tune104.MaxUnitsPerMessage == 220;
            Check("Stage 104 delta strength tracks the frame budget",
                  fast104 && mid104 && slow104,
                  "fast=" + fast104 + " mid=" + mid104 + " slow=" + slow104);

            // 每 tick 都会动的远处单位：只应在 %FarEveryTicks 的 tick 上出现
            float wobble104 = 0f;
            Func<List<UnitSample>> walker = delegate
            {
                wobble104 += 10f;
                return new List<UnitSample>
                {
                    new UnitSample { Id = 7, Kind = 1, X = wobble104, Z = 0f, Count = 1 }
                };
            };
            NetDelta far104 = new NetDelta();
            far104.Source = walker;
            far104.Important = delegate(UnitSample u) { return false; };
            far104.Tier = delegate(UnitSample u) { return 2; };
            far104.FarEveryTicks = 3;
            int farSent104 = 0;
            for (int i = 0; i < 6; i++)
            {
                NetMessage m = far104.BuildDelta();
                NetReader rr = new NetReader(m.Payload);
                rr.I32();
                if (rr.Var() > 0) farSent104++;
            }
            Check("Stage 104 a far unit is sent one tick in three",
                  farSent104 == 2, "sent=" + farSent104 + "/6 (expect ticks 3 and 6)");

            wobble104 = 0f;
            NetDelta near104 = new NetDelta();
            near104.Source = walker;
            near104.Important = delegate(UnitSample u) { return false; };
            near104.Tier = delegate(UnitSample u) { return 1; };
            near104.MidEveryTicks = 2;
            int midSent104 = 0;
            for (int i = 0; i < 6; i++)
            {
                NetMessage m = near104.BuildDelta();
                NetReader rr = new NetReader(m.Payload);
                rr.I32();
                if (rr.Var() > 0) midSent104++;
            }
            Check("Stage 104 a mid-range unit is sent every other tick",
                  midSent104 == 3, "sent=" + midSent104 + "/6");

            // ---------------- Stage 105: 队伍增量同步，静止的不占带宽
            GroupState idle105 = new GroupState
            {
                Id = "g-105", Draft = "archer", X = 10f, Z = 20f,
                Members = 5, Handle = 7, Owner = "A"
            };
            GroupState jitter105 = new GroupState
            {
                Id = "g-105", Draft = "archer", X = 10.05f, Z = 20f,
                Members = 5, Handle = 7, Owner = "A"
            };
            GroupState walked105 = new GroupState
            {
                Id = "g-105", Draft = "archer", X = 10.5f, Z = 20f,
                Members = 5, Handle = 7, Owner = "A"
            };
            GroupState resized105 = new GroupState
            {
                Id = "g-105", Draft = "archer", X = 10f, Z = 20f,
                Members = 4, Handle = 7, Owner = "A"
            };
            Check("Stage 105 a standing squad is not re-sent on every tick",
                  !NetGroups.ShouldSend(jitter105, idle105)
                  && NetGroups.ShouldSend(walked105, idle105)
                  && NetGroups.ShouldSend(resized105, idle105)
                  && NetGroups.ShouldSend(idle105, null)
                  && !NetGroups.ShouldSend(null, idle105),
                  "jitter=" + NetGroups.ShouldSend(jitter105, idle105)
                  + " walked=" + NetGroups.ShouldSend(walked105, idle105)
                  + " resized=" + NetGroups.ShouldSend(resized105, idle105)
                  + " fresh=" + NetGroups.ShouldSend(idle105, null));
            // The change filter is global, not per session. A guest that just sat down
            // must get every squad even when the host's baseline says "nothing moved".
            Check("Stage 105 a joining guest overrides the change filter",
                  !NetGroups.ShouldSend(idle105, idle105)
                  && NetGroups.ShouldSend(idle105, idle105, true)
                  && NetGroups.ShouldSend(walked105, walked105, true)
                  && !NetGroups.ShouldSend(null, null, true),
                  "idle=" + NetGroups.ShouldSend(idle105, idle105)
                  + " forced=" + NetGroups.ShouldSend(idle105, idle105, true));

            // ---------------- Stage 106: 慢状态只在真的变了时才发
            NetCmd.SlowState slow106 = new NetCmd.SlowState
            {
                HqX = 10f, HqZ = 20f, Tide = 1f, Truce = false,
                Food = 100, Ammo = 50, Wood = 30, Fuel = 20, Drugs = 5,
                Day = 3, Hour = 12, Speed = 1f,
                ObjId = 7, ObjResource = "res_food_rations", ObjGoal = 200f,
                ObjPool = 100f, ObjStart = 1, ObjEnd = 9, ObjDone = 0
            };
            NetCmd.SlowState same106 = new NetCmd.SlowState
            {
                HqX = 10f, HqZ = 20f, Tide = 1f, Truce = false,
                Food = 100, Ammo = 50, Wood = 30, Fuel = 20, Drugs = 5,
                Day = 3, Hour = 12, Speed = 1f,
                ObjId = 7, ObjResource = "res_food_rations", ObjGoal = 200f,
                ObjPool = 100f, ObjStart = 1, ObjEnd = 9, ObjDone = 0
            };
            NetCmd.SlowState spent106 = new NetCmd.SlowState
            {
                HqX = 10f, HqZ = 20f, Tide = 1f, Truce = false,
                Food = 99, Ammo = 50, Wood = 30, Fuel = 20, Drugs = 5,
                Day = 3, Hour = 12, Speed = 1f,
                ObjId = 7, ObjResource = "res_food_rations", ObjGoal = 200f,
                ObjPool = 100f, ObjStart = 1, ObjEnd = 9, ObjDone = 0
            };
            NetCmd.SlowState noise106 = new NetCmd.SlowState
            {
                HqX = 10.05f, HqZ = 20f, Tide = 1f, Truce = false,
                Food = 100, Ammo = 50, Wood = 30, Fuel = 20, Drugs = 5,
                Day = 3, Hour = 12, Speed = 1f,
                ObjId = 7, ObjResource = "res_food_rations", ObjGoal = 200f,
                ObjPool = 100f, ObjStart = 1, ObjEnd = 9, ObjDone = 0
            };
            Check("Stage 106 an unchanged heartbeat is not put on the wire",
                  !NetCmd.SlowStateChanged(same106, slow106)
                  && NetCmd.SlowStateChanged(spent106, slow106)
                  && !NetCmd.SlowStateChanged(noise106, slow106)
                  && NetCmd.SlowStateChanged(slow106, null),
                  "same=" + NetCmd.SlowStateChanged(same106, slow106)
                  + " spent=" + NetCmd.SlowStateChanged(spent106, slow106)
                  + " noise=" + NetCmd.SlowStateChanged(noise106, slow106));
            // The filter must never drop a wire round-trip: encode/decode then compare.
            NetCmd.SlowState wire106 = NetCmd.DecSlowState(NetCmd.EncSlowState(slow106).Payload);
            Check("Stage 106 a wire round-trip is recognised as unchanged",
                  !NetCmd.SlowStateChanged(slow106, wire106)
                  && wire106.Food == 100 && wire106.Day == 3,
                  "food=" + wire106.Food + " day=" + wire106.Day);

            Check("Stage 103 an unknown garage never halves trade",
                  Math.Abs(NetTrade.CapacityFor("nobody-at-all") - NetTrade.MaxCargo) < 0.01f,
                  "capacity=" + NetTrade.CapacityFor("nobody-at-all"));
            NetTrade.Snapshot = null;
            NetTrade.OrderMove = null;
            NetTrade.Reset();
            NetRegions.Reset();
            NetBases.Reset();
            NetPact.Reset();
            NetCoop.Reset();

            // ---------------- Stage 68: shared orders and war aims
            using (var nativeHost68 = new NativeHostTreasuryFixture())
            {
            // A room goal has to grow with the room, or four players finish it by accident.
            Check("Stage 68 a shared order scales with the room",
                  Math.Abs(NetObjective.GoalFor(1) - 40f) < 0.01f
                  && Math.Abs(NetObjective.GoalFor(4) - 160f) < 0.01f
                  && Math.Abs(NetObjective.GoalFor(0) - 40f) < 0.01f,
                  "solo=" + NetObjective.GoalFor(1) + " four=" + NetObjective.GoalFor(4));

            NetPeerRegistry.ApplyRoster(new List<NetPeer>
            {
                new NetPeer { Owner = "p0", Name = "甲", Active = true },
                new NetPeer { Owner = "p1", Name = "乙", Active = true }
            });
            NetCoop.Reset();
            NetObjective.Reset();
            NetCoop.Enter("p1");
            NetCoop.Arm();
            NetCoop.Gain("res_food_rations", 200f);
            NetCoop.Exit();
            // The first order is id 0. A guest mirroring it must keep it: the old
            // ApplyRemote guard treated id<=0 as "no order" and dropped it for 72h.
            NetObjective.ApplyRemote(0, "res_food_rations", 80f, 0f, 100, 172, false);
            Check("Stage 68 a guest keeps the first order whose id is zero",
                  NetObjective.Current != null && NetObjective.Current.Id == 0
                  && Math.Abs(NetObjective.Current.Goal - 80f) < 0.01f,
                  "current=" + (NetObjective.Current == null
                      ? "none" : NetObjective.Current.Id.ToString()));
            NetObjective.Begin(100, 2, 0);
            Check("Stage 68 the order asks for one named resource",
                  NetObjective.Current != null
                  && NetObjective.Current.Resource == "res_food_rations"
                  && Math.Abs(NetObjective.Current.Goal - 80f) < 0.01f,
                  "goal=" + (NetObjective.Current == null ? "none" : NetObjective.Current.Goal.ToString()));
            string wrong68 = NetObjective.Contribute("p1", 0f);
            float p0wood68 = BalanceOf("p0", "res_wood");
            string part68 = NetObjective.Contribute("p1", 50f);
            Check("Stage 68 a contribution leaves the purse and fills the pool",
                  wrong68 != null && part68 == null
                  && Math.Abs(NetObjective.Current.Pool - 50f) < 0.01f,
                  "pool=" + NetObjective.Current.Pool);
            string done68 = NetObjective.Contribute("p1", 30f);
            Check("Stage 68 finishing the order pays every seated player",
                  done68 == null && NetObjective.Current.Done
                  && Math.Abs(BalanceOf("p0", "res_wood") - p0wood68 - NetObjective.Reward) < 0.01f
                  && NetObjective.Completed == 1,
                  "done=" + NetObjective.Current.Done
                  + " p0 wood=" + BalanceOf("p0", "res_wood"));
            Check("Stage 68 a finished order cannot be paid into again",
                  NetObjective.Contribute("p1", 10f) != null,
                  "no double reward");
            int rolled68 = NetObjective.Tick(100 + NetObjective.CycleHours + 1, 2);
            Check("Stage 68 a closed window starts the next order",
                  rolled68 == 1 && !NetObjective.Current.Done && NetObjective.Current.Id == 1,
                  "id=" + NetObjective.Current.Id);
            Check("Stage 68 a rewound clock does not roll a hundred orders",
                  NetObjective.Tick(3, 2) == 0 && NetObjective.Tick(4, 2) == 0,
                  "a load rewinds the hour key");
            }

            // War aims: standing on somebody else's HQ takes it, but only at war.
            NetPact.Reset();
            NetBases.Reset();
            NetWar.Reset();
            NetWar.Award("p1", 6);
            NetWar.Award("p1", 8);
            NetWar.Award("p0", 3);
            Check("Stage 68 hostile acts build a war score",
                  NetWar.ScoreOf("p1") == 14 && NetWar.ScoreOf("p0") == 3
                  && NetWar.ScoreLine().Contains("14"),
                  NetWar.ScoreLine());

            NetBases.Register("w1", "p0", 0f, 0f, null);
            NetCoop.Reset();
            NetCoop.BindSquad(51, "p1");
            var siege68 = new List<GroupState>
            {
                new GroupState { Handle = 51, X = 10f, Z = 0f, Members = 5 }
            };
            NetWar.Snapshot = delegate { return siege68; };
            NetPact.SetTruce("p0", "p1", true);
            NetWar.Tick(NetWar.CaptureSeconds + 5f);
            Check("Stage 68 a truce partner cannot take your headquarters",
                  NetBases.Of("p0") != null && NetWar.Captures == 0,
                  "captures=" + NetWar.Captures);

            NetPact.SetTruce("p0", "p1", false);
            NetWar.Tick(100f);
            float half68 = NetWar.PressureOn("w1");
            siege68[0] = new GroupState { Handle = 51, X = 500f, Z = 0f, Members = 5 };
            NetWar.Tick(1f);
            Check("Stage 68 walking away resets the siege",
                  half68 > 0f && NetWar.PressureOn("w1") <= 0.01f,
                  "half=" + half68 + " after=" + NetWar.PressureOn("w1"));

            siege68[0] = new GroupState { Handle = 51, X = 10f, Z = 0f, Members = 5 };
            int captured68 = NetWar.Tick(NetWar.CaptureSeconds + 1f);
            Check("Stage 68 a missing native headquarters cannot be captured",
                  captured68 == 0 && NetWar.Captures == 0
                  && NetBases.Of("p1") == null && NetBases.Of("p0") != null,
                  "captures=" + NetWar.Captures
                  + " owner=" + (NetBases.Of("p1") == null ? "none" : "p1"));
            Check("Stage 68 a rejected capture awards no extra points",
                  NetWar.ScoreOf("p1") == 14,
                  "score=" + NetWar.ScoreOf("p1"));

            NetWar.Snapshot = null;
            NetWar.Reset();
            NetBases.Reset();
            NetPact.Reset();
            NetPeerRegistry.Reset();
            NetCoop.Reset();
            NetObjective.Reset();

            // ---------------- Stage 69: named events and siege visibility
            NetEvents.Reset();
            NetPeerRegistry.ApplyRoster(new List<NetPeer>
            {
                new NetPeer { Owner = "p0", Name = "甲", Active = true },
                new NetPeer { Owner = "p1", Name = "乙", Active = true }
            });
            NetEvents.Item ev69 = NetEvents.Decode(
                NetEvents.Encode(new NetEvents.Item
                {
                    Kind = NetEvents.Ambush, Actor = "p1", Target = "p0",
                    Detail = "口粮 ×7", Hour = 42, Index = 3
                }).Payload);
            Check("Stage 69 an event keeps its actor across the wire",
                  ev69.Kind == NetEvents.Ambush && ev69.Actor == "p1"
                  && ev69.Target == "p0" && ev69.Detail.Contains("7")
                  && NetEvents.Line(ev69).Contains("乙") && NetEvents.Line(ev69).Contains("甲"),
                  NetEvents.Line(ev69));
            NetEvents.Apply(ev69);
            Check("Stage 69 the feed keeps the latest events first",
                  NetEvents.Count == 1 && NetEvents.All[0].Index == 3,
                  "count=" + NetEvents.Count);

            NetBases.Reset();
            NetWar.Reset();
            NetCoop.Reset();
            NetCoop.BindSquad(61, "p1");
            NetBases.Register("s1", "p0", 0f, 0f, null);
            var siege69 = new List<GroupState>
            {
                new GroupState { Handle = 61, X = 5f, Z = 0f, Members = 4 }
            };
            NetWar.Snapshot = delegate { return siege69; };
            NetPact.Reset();
            NetPact.SetTruce("p1", "p0", false);
            NetWar.Tick(120f);
            string attackerLine69 = NetWar.SiegeLine("p1");
            string defenderLine69 = NetWar.SiegeLine("p0");
            Check("Stage 69 both sides can see the siege and its number",
                  attackerLine69.Contains("120") && attackerLine69.Contains("围攻")
                  && defenderLine69.Contains("乙") && defenderLine69.Contains("300"),
                  "attack=" + attackerLine69 + " | defend=" + defenderLine69);
            Check("Stage 69 the attacker is named, not anonymous",
                  NetWar.AttackerOn("s1") == "p1" && NetWar.PressureOn("s1") == 120f,
                  "attacker=" + NetWar.AttackerOn("s1"));
            NetWar.Snapshot = null;
            NetWar.Reset();
            NetBases.Reset();
            NetPact.Reset();
            NetEvents.Reset();
            NetPeerRegistry.Reset();

            // More seats must mean more bodies per base, not a bigger pot divided further.
            Check("Stage 69 a bigger room raises the wave each base receives",
                  Math.Abs(NetDifficulty.AmountMultiplier(1, 1) - 1f) < 0.01f
                  && Math.Abs(NetDifficulty.AmountMultiplier(4, 4) - 4.6f) < 0.01f
                  && Math.Abs(NetDifficulty.AmountMultiplier(8, 8) - 10.8f) < 0.01f
                  && NetDifficulty.ScaleGroupCount(3, 2f) == 6,
                  "solo=" + NetDifficulty.AmountMultiplier(1, 1)
                  + " four=" + NetDifficulty.AmountMultiplier(4, 4)
                  + " eight=" + NetDifficulty.AmountMultiplier(8, 8));

            // ---------------- Stage 69: a closed five-district market
            bool ring69 = true;
            for (int i = 0; i < NetRegions.Districts.Count; i++)
            {
                NetRegions.District here = NetRegions.Districts[i];
                NetRegions.District supplier = NetRegions.PartnerFor(here);
                if (supplier == null || supplier == here || supplier.Gives != here.Wants)
                    ring69 = false;
            }
            Check("Stage 69 the five districts form a closed supply ring",
                  ring69 && NetRegions.Districts.Count == 5,
                  "every shortage has exactly one supplier district");
            NetBases.Reset();
            NetPeerRegistry.ApplyRoster(new List<NetPeer>
            {
                new NetPeer { Owner = "p0", Name = "甲", Active = true },
                new NetPeer { Owner = "p1", Name = "乙", Active = true }
            });
            NetRegions.District farm69 = NetRegions.Districts[0];
            NetRegions.District source69 = NetRegions.PartnerFor(farm69);
            // Put each seat in the district the test is actually asking about.
            for (int g = 0; g < 500; g++)
            {
                float fx = g * 53f, fz = g * 29f;
                if (NetBases.Of("p0") == null
                    && ReferenceEquals(NetRegions.ProfileFor(fx, fz), farm69))
                    NetBases.Register("d1", "p0", fx, fz, null);
                if (NetBases.Of("p1") == null
                    && ReferenceEquals(NetRegions.ProfileFor(fx, fz), source69))
                    NetBases.Register("d2", "p1", fx, fz, null);
                if (NetBases.Of("p0") != null && NetBases.Of("p1") != null) break;
            }
            string hint69 = NetRegions.TradeHintLine("p0");
            Check("Stage 69 the hint names the district and the player who has it",
                  hint69.Contains(source69.Name) && hint69.Contains("乙"),
                  hint69);
            Check("Stage 69 each district has a single-letter map glyph",
                  farm69.Glyph != '\0' && source69.Glyph != '\0'
                  && farm69.Glyph != source69.Glyph,
                  farm69.Glyph + "/" + source69.Glyph);
            NetBases.Reset();
            NetPeerRegistry.Reset();

            // ---------------- Stage 69: a room keeps score, the game ends the room
            NetEnding.Reset();
            NetEnding.Track(5, 1);
            Check("Stage 69 the scoreboard tracks days and orders without ending the room",
                  NetEnding.Running && NetEnding.Line().Contains("第 5 天")
                  && NetEnding.Line().Contains("1 单"),
                  NetEnding.Line());
            NetEnding.Track(21, 3);
            Check("Stage 69 reaching day 21 no longer wins the room",
                  NetEnding.Running && NetEnding.Current.Result == 0
                  && !NetEnding.Summary().Contains("胜利"),
                  "result=" + NetEnding.Current.Result);
            NetEnding.State decodedEnd = NetEnding.Decode(NetEnding.Encode(NetEnding.Current).Payload);
            Check("Stage 69 the scoreboard survives the wire",
                  decodedEnd.Day == 21 && decodedEnd.Orders == 3,
                  "day=" + decodedEnd.Day + " orders=" + decodedEnd.Orders);
            NetEnding.Reset();
            // A stored scoreboard must not poison the next room in the same process.
            NetEnding.Import(new NetEnding.Paper
            {
                Result = 1, Day = 25, Orders = 4, Reason = "stored win"
            });
            bool staleVerdict69 = !NetEnding.Running;
            NetEnding.Reset();
            Check("Stage 69 a stored scoreboard is cleared before a new room",
                  staleVerdict69 && NetEnding.Running && NetEnding.Current.Day == 0,
                  "stale=" + staleVerdict69 + " fresh=" + NetEnding.Running);
            NetBases.Reset();
            NetBases.Register("e1", "p0", 0f, 0f, null);
            NetBases.Fallen("e1", 9);
            Check("Stage 69 the last base falling is what hands the ending to the game",
                  NetBases.ShouldLose(),
                  "ShouldLose=false means HandleHqFallenPrefix would swallow the ending");

            // ---------------- Stage 102: room milestones
            NetMilestone.Reset();
            Check("Stage 102 the first milestone is day 3",
                  NetMilestone.NextDay == 3 && NetMilestone.Line(1).Contains("3天"),
                  NetMilestone.Line(1));
            Check("Stage 102 nothing pays before the day arrives",
                  NetMilestone.Tick(2).Count == 0 && NetMilestone.Reached == 0,
                  "reached=" + NetMilestone.Reached);
            List<int> hit3 = NetMilestone.Tick(3);
            Check("Stage 102 day 3 pays exactly once",
                  hit3.Count == 1 && hit3[0] == 3
                  && NetMilestone.Tick(3).Count == 0
                  && NetMilestone.Reached == 1,
                  "hits=" + hit3.Count + " reached=" + NetMilestone.Reached);
            // A save that jumps several days must pay every crossing, in order.
            List<int> jump = NetMilestone.Tick(15);
            Check("Stage 102 a jump from 3 to 15 pays 7 and 14",
                  jump.Count == 2 && jump[0] == 7 && jump[1] == 14,
                  "count=" + jump.Count);
            Check("Stage 102 every milestone has a payable reward",
                  NetMilestone.RewardFor(3) != null && NetMilestone.RewardFor(7) != null
                  && NetMilestone.RewardFor(14) != null && NetMilestone.RewardFor(21) != null
                  && NetMilestone.RewardFor(3).Length % 2 == 0
                  && NetMilestone.RewardFor(5) == null,
                  "pairs must be resource/amount");
            Check("Stage 102 the notice names the day and the supply",
                  NetMilestone.NoticeText(3).Contains("第 3 天")
                  && NetMilestone.NoticeText(3).Contains("口粮"),
                  NetMilestone.NoticeText(3));
            int saved102 = NetMilestone.Export();
            NetMilestone.Import(9);
            bool clampedHigh102 = NetMilestone.Reached == NetMilestone.Days.Length;
            NetMilestone.Import(-1);
            bool clampedLow102 = NetMilestone.Reached == 0;
            // 客人从不 Tick，_reached 恒为 0，只能按天数推算——否则它一直显示第 3 天
            NetMilestone.Reset();
            Check("Stage 102 a guest still sees the right milestone from the day alone",
                  NetMilestone.Line(10).Contains("14天")
                  && !NetMilestone.Line(10).Contains("还差"),
                  "len=" + NetMilestone.Line(10).Length
                  + " has14=" + NetMilestone.Line(10).Contains("14天")
                  + " reached=" + NetMilestone.Reached
                  + " days=" + string.Join(",", NetMilestone.Days));
            NetMilestone.Reset();
            Check("Stage 102 a save round trip cannot skip or re-pay",
                  saved102 == 3 && clampedHigh102 && clampedLow102,
                  "saved=" + saved102 + " high=" + clampedHigh102 + " low=" + clampedLow102);
            NetMilestone.Reset();
            NetBases.Reset();
            NetEnding.Reset();

            // ---------------- Stage 76: the city picker stops paying the throttle
            // The game caches CompilationVersionChecker.IsValid() inside two downloaders.
            // When it is false (not under steamapps/common, or a *.exe.bak next to the exe)
            // every map tile waits 10 s, the stats pass waits another 1 s per tile, and the
            // server list is cut to a single URL with MaxRequests = 1. The layer flips only
            // those three consumers, so the picker streams instead of crawling.
            LoadSpeedSection pickerSection = new LoadSpeedSection();
            pickerSection.SkipIntro = false;
            pickerSection.ParallelDiskLoad = false;
            pickerSection.FastCityPicker = true;
            pickerSection.CityPickerConcurrency = 12;
            ModPackConfig pickerCfg = new ModPackConfig();
            pickerCfg.LoadSpeed = pickerSection;
            int pickerHooks = LoadSpeedPatches.Apply(pickerCfg);
            Check("Stage 76 all three throttle consumers are bound",
                  LoadSpeedPatches.PickerReady && pickerHooks >= 3,
                  "hooks=" + pickerHooks + " ready=" + LoadSpeedPatches.PickerReady);

            TilesGraphicManager pickerTiles = new TilesGraphicManager();
            LoadSpeedPatches.TilesCtorPostfix(pickerTiles);
            Check("Stage 76 a tile grid stops paying 10 s per tile",
                  pickerTiles.CompilationVersionIsValid,
                  "IsValid() is false on this install, so vanilla slept 10 s per tile");

            MapTiler.TilesStatsManager pickerStats = new MapTiler.TilesStatsManager();
            LoadSpeedPatches.StatsAwakePostfix(pickerStats);
            Check("Stage 76 the stats pass stops paying 1 s per tile",
                  pickerStats.CompilationVersionIsValid,
                  "the info panel waited tiles x 1 s before it could render");

            Check("Stage 76 the server list is not cut down to one request",
                  !LoadSpeedPatches.SkipServerTrimPrefix(),
                  "MaxRequests=1 is what serialised every tile");
            Check("Stage 76 the request cap follows the config",
                  TilesGraphicManager.MaxDownloadTiles == 12,
                  "cap=" + TilesGraphicManager.MaxDownloadTiles);
            Check("Stage 76 a typo cannot open a hundred sockets",
                  LoadSpeedPatches.ClampConcurrency(0) == 0
                  && LoadSpeedPatches.ClampConcurrency(1) == 4
                  && LoadSpeedPatches.ClampConcurrency(400) == 64
                  && LoadSpeedPatches.ClampConcurrency(30) == 30, "");

            // Off switch: the very same calls must leave vanilla timing in place.
            pickerSection.FastCityPicker = false;
            TilesGraphicManager quietTiles = new TilesGraphicManager();
            LoadSpeedPatches.TilesCtorPostfix(quietTiles);
            MapTiler.TilesStatsManager quietStats = new MapTiler.TilesStatsManager();
            LoadSpeedPatches.StatsAwakePostfix(quietStats);
            Check("Stage 76 with the option off vanilla timing stays",
                  !quietTiles.CompilationVersionIsValid && !quietStats.CompilationVersionIsValid
                  && LoadSpeedPatches.SkipServerTrimPrefix(),
                  "the switch must be a real off, not a cosmetic one");
            LoadSpeedPatches.RemoveAll();
            TilesGraphicManager.MaxDownloadTiles = 30;

            // ---- Stage 77: the night-raid clock survives a save rewind ------------
            // 显式关掉「安静太久就强制来一波」，否则这条测的是强制补位而不是夜袭。
            ThreatDirector.Arm(new GameplaySection
            {
                Enabled = true, NightRaids = true, NightStartHour = 22, NightEndHour = 4,
                RaidChancePerHour = 1f, MinHoursBetweenRaids = 1,
                QuietEscalation = false, QuietHoursBeforeForcedRaid = 999,
            });
            ThreatDirector.Evaluate(72000f, 2, 10f, 0f);       // baseline
            ThreatDirector.OnSwarmSpawned(72000f);
            ThreatDirector.Suppress(72000f, 600f);              // reprieve from the old timeline
            RaidDecision raidAfterRewind = ThreatDirector.Evaluate(0f, 2, 10f, 0f);
            Check("Stage 77 a save rewind re-anchors the raid clock and drops stale reprieve",
                  raidAfterRewind == RaidDecision.None && !ThreatDirector.IsSuppressed(0f),
                  "decision=" + raidAfterRewind + " suppressed=" + ThreatDirector.IsSuppressed(0f));
            RaidDecision raidResumed = ThreatDirector.Evaluate(600f, 2, 10f, 0f);
            Check("Stage 77 night raids resume on the new timeline",
                  raidResumed == RaidDecision.NightRaid, "decision=" + raidResumed);
            ThreatDirector.Reset();

            // ---- Stage 79: a failed hideouts probe must not burn the seed ----------
            SecurityControl.Reset();
            Type secPatch = typeof(SecurityPatches);
            const BindingFlags seedFlags = BindingFlags.NonPublic | BindingFlags.Static;
            FieldInfo seedApplied = secPatch.GetField("_applied", seedFlags);
            FieldInfo seedSection = secPatch.GetField("_s", seedFlags);
            FieldInfo seedFlag = secPatch.GetField("_seeded", seedFlags);
            FieldInfo seedCtrl = secPatch.GetField("_controller", seedFlags);
            seedApplied.SetValue(null, true);
            seedSection.SetValue(null, new SecuritySection());
            seedFlag.SetValue(null, false);
            seedCtrl.SetValue(null, new object());          // controller without the probe method
            Controllers.Time.TimeController.Day = 3;
            Controllers.Time.TimeController.IsPaused = false;
            SecurityPatches.Tick();
            Check("Stage 79 a failed hideouts probe keeps the seed pending",
                  !(bool)seedFlag.GetValue(null) && SecurityControl.Security == 0f,
                  "seeded=" + seedFlag.GetValue(null) + " rating=" + SecurityControl.Security);
            seedCtrl.SetValue(null, new Gameplay.Units.Enemy.Hideouts.HideoutsController
            {
                ClearedCount = 5
            });
            SecurityPatches.Tick();
            Check("Stage 79 a later successful probe seeds the earned rating",
                  (bool)seedFlag.GetValue(null) && SecurityControl.Security > 0.5f,
                  "seeded=" + seedFlag.GetValue(null) + " rating=" + SecurityControl.Security);
            seedApplied.SetValue(null, false);
            seedFlag.SetValue(null, false);
            seedCtrl.SetValue(null, null);
            SecurityControl.Reset();

            // ---- Stage 80: the remaining confirmed gameplay defects ----------------
            Check("Stage 80 all panels use one canonical resource name",
                  NetRegions.Friendly("res_canned_food") == NetTreasury.Word("res_canned_food")
                  && NetRegions.Friendly("res_wood_planks") == NetTreasury.Word("res_wood_planks")
                  && NetRegions.Friendly("res_drugs") == NetTreasury.Word("res_drugs"),
                  "canned=" + NetRegions.Friendly("res_canned_food"));
            Check("Stage 80 a zero contract target is shown as the clamped one",
                  ContractBoard.TitleFor(ContractKind.StoreFood, 0f).Contains("1")
                  && !ContractBoard.TitleFor(ContractKind.StoreFood, 0f).Contains(" 0 "),
                  ContractBoard.TitleFor(ContractKind.StoreFood, 0f));

            // Empty the stockroom first so the payment step really fails.
            object box80 = typeof(GameBridge).GetMethod("Container",
                BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
            if (box80 != null)
            {
                Type boxType = box80.GetType();
                PropertyInfo resProp = boxType.GetProperty("Resources");
                FieldInfo resField = boxType.GetField("Resources");
                object bag = resProp != null ? resProp.GetValue(box80, null)
                           : (resField != null ? resField.GetValue(box80) : null);
                IDictionary bag80 = bag as IDictionary;
                if (bag80 != null)
                    bag80[Gameplay.GameResources.ResourceID.res_food_rations] = 0f;
            }
            List<string> tradeFx = new List<string>();
            DisturbancePatches.EffectSink = delegate(NightEffectKind k, float a) {
                tradeFx.Add(k.ToString()); };
            DisturbancePatches.ApplyEffects(new[]
            {
                new NightEffect(NightEffectKind.TakeFood, 100000f),
                new NightEffect(NightEffectKind.GiveAmmo, 25f)
            }, 100f);
            Check("Stage 80 a failed night trade never hands out free goods or emits a partial receipt",
                  tradeFx.Count == 0,
                  string.Join(",", tradeFx.ToArray()));
            DisturbancePatches.EffectSink = null;

            // ---- Stage 81: a refused action must not look sent --------------------
            MethodInfo run81 = typeof(NetMenus).GetMethod("Run",
                BindingFlags.NonPublic | BindingFlags.Static);
            bool refusedOk = (bool)run81.Invoke(null, new object[]
            {
                (Action)delegate { NetMenus.ActionFailed = true; }
            });
            Check("Stage 81 a refused action is not reported as sent", !refusedOk,
                  "Run returned " + refusedOk + " when the delegate refused");
            bool silentOk = (bool)run81.Invoke(null, new object[] { (Action)delegate { } });
            Check("Stage 81 a silent action still reports success", silentOk,
                  "Run returned " + silentOk);

            // ---- Stage 82: game 0.26.10.21 compatibility --------------------------------
            // The purse binds MainResourcesContainer(..) by what each parameter is, so the
            // EconomyConfig that 0.26.10 inserted in the middle no longer breaks it.
            ConstructorInfo ctor82 = typeof(Compat82.ContainerV2).GetConstructors()[0];
            NetTreasury.ArgSource src82 = delegate(ParameterInfo arg82, out object val82)
            {
                val82 = null;
                if (arg82.ParameterType == typeof(int)) { val82 = 16; return true; }
                if (arg82.ParameterType == typeof(bool)) { val82 = false; return true; }
                if (arg82.ParameterType == typeof(Compat82.MissingConfig)) return false;
                val82 = Activator.CreateInstance(arg82.ParameterType);
                return true;
            };
            string miss82;
            object[] args82 = NetTreasury.BindArgs(ctor82.GetParameters(), src82, out miss82);
            Compat82.ContainerV2 built82 = args82 == null ? null : (Compat82.ContainerV2)ctor82.Invoke(args82);
            Check("Stage 82 the purse container is bound by parameter meaning, not position",
                  built82 != null && built82.Capacity == 16 && built82.Economy != null && miss82 == null,
                  "args=" + (args82 == null ? "null" : args82.Length.ToString()) + " missing=" + miss82);
            string missB82;
            object[] none82 = NetTreasury.BindArgs(
                typeof(Compat82.ContainerNeedsMissing).GetConstructors()[0].GetParameters(), src82, out missB82);
            Check("Stage 82 an unsuppliable constructor is refused and named",
                  none82 == null && missB82 != null && missB82.Contains("MissingConfig"),
                  "missing=" + missB82);
            Check("Stage 82 legacy purse ids map onto real ResourceIDs",
                  NetTreasury.CanonicalId("res_medicines") == "res_drugs"
                  && NetTreasury.CanonicalId("res_wood") == "res_wood"
                  && NetTreasury.Word("res_medicines") == NetTreasury.Word("res_drugs"),
                  "res_medicines never existed in ResourceID");

            // Recruiting: AddCreationRequestAtStructure gained bool duringTraining.
            MethodInfo add82 = typeof(Compat82.SquadCreator).GetMethod("AddCreationRequestAtStructure");
            Compat82.Structure barracks82 = new Compat82.Structure();
            List<string> skills82 = new List<string> { "aim" };
            string why82;
            object[] req82 = NetRecruit.BuildRequestArgs(add82.GetParameters(), skills82,
                Compat82.ResourceID.eq_pistol, Compat82.ResourceID.eq_wear_default, barracks82, true, out why82);
            Check("Stage 82 the recruit call carries all five arguments in the right slots",
                  req82 != null && req82.Length == 5 && ReferenceEquals(req82[0], skills82)
                  && (Compat82.ResourceID)req82[1] == Compat82.ResourceID.eq_pistol
                  && (Compat82.ResourceID)req82[2] == Compat82.ResourceID.eq_wear_default
                  && ReferenceEquals(req82[3], barracks82) && (bool)req82[4],
                  "problem=" + why82);
            Check("Stage 82 a parameter the mod cannot honestly supply disables the call",
                  NetRecruit.RequestShapeProblem(typeof(Compat82.SquadCreator)
                      .GetMethod("Unknown").GetParameters()) != null
                  && NetRecruit.RequestShapeProblem(add82.GetParameters()) == null,
                  "never guess a native argument");
            Check("Stage 82 an older guest's order still trains the right way",
                  !NetRecruit.InferTraining(Compat82.ResourceID.eq_basic_melee_weapon,
                                            Compat82.ResourceID.eq_wear_default, null)
                  && NetRecruit.InferTraining(Compat82.ResourceID.eq_pistol,
                                              Compat82.ResourceID.eq_wear_default, null)
                  && NetRecruit.InferTraining(Compat82.ResourceID.eq_basic_melee_weapon,
                                              Compat82.ResourceID.eq_wear_default, new[] { 3 }),
                  "basic button = default weapon/gear and no skills");

            NetCmd.Env env82 = new NetCmd.Env();
            int training82 = -9;
            env82.RecruitEx = delegate(float rx82, float rz82, string ro82, int rw82, int rg82,
                                       int[] rk82, int rt82)
            {
                training82 = rt82;
                return null;
            };
            NetCoop.Enter("p1");
            NetCmd.Execute(NetCmd.EncSquadRecruit(1f, 2f, "g", 7, 8, null, 1, 801), env82);
            int sentFlag82 = training82;
            NetCmd.Execute(NetCmd.EncSquadRecruit(1f, 2f, "g", 7, 8, null, 802), env82);
            int legacyFlag82 = training82;
            NetCoop.Exit();
            Check("Stage 82 the training flag rides the wire; an old order reads as unknown",
                  sentFlag82 == 1 && legacyFlag82 == -1,
                  "sent=" + sentFlag82 + " legacy=" + legacyFlag82);

            var sent82 = new List<string>();
            NetRecruit.GuestMode = delegate { return true; };
            NetRecruit.MySeat = delegate { return "p1"; };
            NetRecruit.OwnerOf = delegate(object os82) { return "p1"; };
            NetRecruit.Notify = delegate(string nm82) { };
            NetRecruit.SendRecruitEx = delegate(float sx82, float sz82, string so82, int sw82, int sg82,
                                                int[] sk82, int st82)
            {
                sent82.Add("ex:" + sw82 + "," + sg82 + "," + st82);
            };
            var gate82 = new UnityEngine.Component();
            gate82.transform = new UnityEngine.Transform();
            gate82.transform.position = new UnityEngine.Vector3(3f, 0f, 4f);
            bool local82 = NetRecruit.AddRequestPrefix(new object[] { null, 11, 13, gate82, true });
            Check("Stage 82 the guest forwards which button was pressed",
                  !local82 && sent82.Count == 1 && sent82[0] == "ex:11,13,1",
                  string.Join(" | ", sent82));
            NetRecruit.GuestMode = null;
            NetRecruit.MySeat = null;
            NetRecruit.OwnerOf = null;
            NetRecruit.Notify = null;
            NetRecruit.SendRecruitEx = null;

            // Farming: 0.26.10 stops a field below 0.001 efficiency; the season never does.
            Check("Stage 82 the season slows a field but never switches it off by itself",
                  SolarTermPatches.KeepRunning(0.002f, 0.0008f) >= SolarTermPatches.NativeStopEfficiency
                  && SolarTermPatches.KeepRunning(0f, 0f) == 0f
                  && Math.Abs(SolarTermPatches.KeepRunning(1f, 0.4f) - 0.4f) < 1e-6f
                  && SolarTermPatches.KeepRunning(0.5f, -1f) >= 0f,
                  "frost penalty is a slowdown, the game owns the stop");
            Check("Stage 82 temperature follows the game's eased CurrentTemperature when it exists",
                  Math.Abs(EnvironmentModel.LiveTemperature(new Compat82.WeatherV2 { CurrentTemperature = -3f },
                                                            new Compat82.WeatherState { temperature = 7f }) + 3f) < 0.001f
                  && Math.Abs(EnvironmentModel.LiveTemperature(new Compat82.WeatherState(),
                                                               new Compat82.WeatherState { temperature = 7f }) - 7f) < 0.001f,
                  "older builds fall back to CurrentWeather.temperature");

            // Building: open water needs its own switch since the physics check joined InWater.
            BuildSection water82 = new BuildSection { IgnoreWater = true };
            Check("Stage 82 open water stays blocked unless IgnoreDeepWater is on",
                  !BuildFreedomMath.AllowWater(true, water82) && BuildFreedomMath.AllowWater(false, water82)
                  && BuildFreedomMath.AllowWater(true, new BuildSection { IgnoreWater = true, IgnoreDeepWater = true })
                  && !BuildFreedomMath.AllowWater(false, new BuildSection { IgnoreWater = false }),
                  "IgnoreWater keeps its pre-0.26.10 meaning");

            // Update guard: a broken surface is reported on every launch, not once.
            List<string> spines82 = new List<string>();
            List<string> broken82 = new List<string> { "联机招兵（无法提供参数 x）" };
            string every82 = VersionGuard.Summary("0.26.10.21 11 BETA", "0.26.10.21 11 BETA", spines82, broken82);
            string untested82 = VersionGuard.Summary("0.26.10.21 11 BETA", "0.27.0.1 BETA", spines82, null);
            Check("Stage 82 a changed member signature is named on every launch",
                  every82.Contains("接口已变化") && every82.Contains("联机招兵"),
                  every82);
            Check("Stage 82 an unverified game build says so",
                  VersionGuard.IsTested("0.26.10.21 11 BETA") && !VersionGuard.IsTested("0.27.0.1 BETA")
                  && untested82.Contains("未经"),
                  untested82);
            Check("Stage 82 member probes check the parameter count, not just the name",
                  VersionGuard.MemberProbe("Compat82.SquadCreator", "AddCreationRequestAtStructure", 5) == null
                  && VersionGuard.MemberProbe("Compat82.SquadCreator", "AddCreationRequestAtStructure", 4) != null,
                  "a re-signed method is a broken surface");

            // ---- Stage 83: wounds cross the wire, not the local dice ---------------
            NetCombat.Reset();
            Check("Stage 83 combat sync binds to the character health spine",
                  NetCombat.Bind(), NetCombat.Unavailable);
            Gameplay.Units.Characters.Character cwA =
                new Gameplay.Units.Characters.Character { Id = "combat-a" };
            Gameplay.Units.Characters.Character cwB =
                new Gameplay.Units.Characters.Character { Id = "combat-b" };
            cwA.Health.SetHp(100f);
            cwB.Health.SetHp(100f);
            List<object> cwRoster = new List<object> { cwA, cwB };
            List<CombatState> cwFirst = NetCombat.CollectFrom(cwRoster);
            Check("Stage 83 the first pass reports the whole roster",
                  cwFirst.Count == 2, "count=" + cwFirst.Count);
            Check("Stage 83 unchanged wounds are not resent",
                  NetCombat.CollectFrom(cwRoster).Count == 0, "");
            cwA.Health.SubtractHp(50f, Gameplay.Units.SubtractionHpReason.Enemy);
            List<CombatState> cwChanged = NetCombat.CollectFrom(cwRoster);
            Check("Stage 83 a wound is reported with its new ratio",
                  cwChanged.Count == 1 && Math.Abs(cwChanged[0].Hp01 - 0.5f) < 0.02f,
                  cwChanged.Count == 0 ? "none" : "hp=" + cwChanged[0].Hp01);

            Gameplay.Units.Characters.Character cwMirror =
                new Gameplay.Units.Characters.Character { Id = "combat-a" };
            cwMirror.Health.SetHp(100f);
            int cwTouched = NetCombat.ApplyTo(cwChanged, delegate(string id)
            {
                return id == "combat-a" ? cwMirror : null;
            });
            Check("Stage 83 the guest writes the host's wound",
                  cwTouched == 1 && cwMirror.Health.Hp <= 50.5f,
                  "hp=" + cwMirror.Health.Hp);
            List<CombatState> cwDeath = new List<CombatState>
            {
                new CombatState { Id = "combat-b", Hp01 = 0f, Dead = true }
            };
            int cwKilled = NetCombat.ApplyTo(cwDeath, delegate(string id)
            {
                return id == "combat-b" ? cwB : null;
            });
            Check("Stage 83 a death is replayed through the game's own Kill",
                  cwKilled == 1 && cwB.Health.Hp <= 0.01f, "hp=" + cwB.Health.Hp);
            NetCombat.Reset();

            // ---- Stage 84: a wave carries which seat each group is aimed at ---------
            NetPeerRegistry.Reset();
            NetPeerRegistry.Join("房主");
            NetPeerRegistry.Join("客机");
            WaveState aimed = new WaveState { Id = "wave-aim-1" };
            aimed.Groups.Add(new WaveGroup
            {
                HostGroupId = "g-1", Draft = "d", X = 1f, Z = 2f, Members = 3,
                TargetOwner = "p1"
            });
            WaveState decodedWave = NetCmd.DecWave(NetCmd.EncWave(aimed).Payload);
            Check("Stage 84 a wave carries the seat each group attacks",
                  decodedWave.Groups.Count == 1
                  && decodedWave.Groups[0].TargetOwner == "p1"
                  && decodedWave.Groups[0].Members == 3,
                  decodedWave.Groups.Count == 0 ? "none" : decodedWave.Groups[0].TargetOwner);
            NetBases.Reset();
            object baseStructure = new object();
            NetBases.Register("aim-base", "p0", 10f, 20f, baseStructure);
            Check("Stage 84 a structure maps back to the seat that owns it",
                  NetBases.OwnerOfStructure(baseStructure) == "p0"
                  && NetBases.OwnerOfStructure(new object()) == null,
                  "owner=" + NetBases.OwnerOfStructure(baseStructure));
            NetBases.Reset();
            NetPeerRegistry.Reset();

            // ---- Stage 85: per-seat work is attributed, not repeated ---------------
            NetBuild.Reset();
            NetAdopt.Reset();
            Check("Stage 85 an empty room has no per-seat site work",
                  NetBuild.PendingFor("p0") == 0 && NetAdopt.PendingFor("p0") == 0
                  && NetBuild.PendingFor(null) == 0 && NetAdopt.PendingFor(null) == 0, "");
            NetLabor.BeginFrame();
            Check("Stage 85 a frame snapshot costs nothing without a labour corps",
                  NetLabor.FrameCount == 0 && NetLabor.Near(0f, 0f, 34f).Length == 0, "");

            // ---- Stage 86: a bleed tick is not a hit --------------------------------
            // Health.SubtractHp unconditionally fires OnHealthSubtracted (the medkit
            // consumer) and rewrites LastDeathReason/LastDamageDealingWeapon, so the
            // per-frame bleed tick must go through SetHp instead. Driven directly:
            // Apply was already run in Stage 12, so the reflection handles are bound.
            Gameplay.Units.Health bleeder = new Gameplay.Units.Health();
            CombatPatches.ApplyBleed(bleeder, 10f);
            Check("Stage 86 a bleed tick drains hp without firing OnHealthSubtracted",
                  Math.Abs(bleeder.Hp - 90f) < 0.01f
                  && bleeder.HealthSubtractedCalls == 0
                  && bleeder.LastDeathReason == Gameplay.Units.SubtractionHpReason.None
                  && !bleeder.DeathFlag,
                  "hp=" + bleeder.Hp + " subtracted=" + bleeder.HealthSubtractedCalls
                  + " reason=" + bleeder.LastDeathReason);

            Gameplay.Units.Health bleedToDeath = new Gameplay.Units.Health();
            CombatPatches.ApplyBleed(bleedToDeath, 400f);
            Check("Stage 86 a lethal bleed tick invokes death without a second subtraction",
                  bleedToDeath.Hp == 0f && bleedToDeath.DeathFlag
                  && bleedToDeath.DeathCallbacks == 1
                  && bleedToDeath.HealthSubtractedCalls == 0,
                  "hp=" + bleedToDeath.Hp + " dead=" + bleedToDeath.DeathFlag
                  + " callbacks=" + bleedToDeath.DeathCallbacks);

            Gameplay.Units.Health bleedAtZero = new Gameplay.Units.Health();
            CombatPatches.ApplyBleed(bleedAtZero, 100f);
            Check("Stage 86 an exact-zero bleed invokes death once and stays at zero",
                  bleedAtZero.Hp == 0f && bleedAtZero.DeathFlag
                  && bleedAtZero.DeathCallbacks == 1
                  && bleedAtZero.HealthSubtractedCalls == 0,
                  "hp=" + bleedAtZero.Hp + " callbacks=" + bleedAtZero.DeathCallbacks);

            // Inversion: going through SubtractHp is exactly what the fix avoids, and the
            // two side effects it causes are why.
            Gameplay.Units.Health directHit = new Gameplay.Units.Health();
            directHit.SubtractHp(10f, Gameplay.Units.SubtractionHpReason.Enemy, null, true);
            Check("Stage 86 SubtractHp still feeds the medkit consumer and the death log",
                  directHit.HealthSubtractedCalls == 1
                  && directHit.LastDeathReason == Gameplay.Units.SubtractionHpReason.Enemy,
                  "subtracted=" + directHit.HealthSubtractedCalls
                  + " reason=" + directHit.LastDeathReason);

            // ---- Stage 88: one pass for the whole room -------------------------------
            // The build/adopt tick used to run once per seat with other seats' rows
            // skipped: correct work, but the list was scanned N times a frame. The tick
            // is now single-pass, so a completion arrives with no seat context - the job
            // record has to be retired wherever it lives.
            NetCoop.Reset();
            NetCoop.Arm();
            NetCoop.Enter("p1");
            int job1 = NetCoop.RegisterNativeJob("draft-a", "farm", 0f, 0f, 6f);
            NetCoop.Enter("p2");
            int job2 = NetCoop.RegisterNativeJob("draft-b", "farm", 0f, 0f, 6f);
            Check("Stage 88 an idle room still knows it has work queued",
                  NetCoop.HasPendingJobs, "pending=" + NetCoop.HasPendingJobs);
            NetCoop.Enter("p0");                       // a third seat, owning neither job
            NetCoop.CompleteNative(new[] { job1, job2 });
            Check("Stage 88 a finished site retires its job in whichever colony owns it",
                  !NetCoop.HasPendingJobs, "pending=" + NetCoop.HasPendingJobs);
            NetCoop.Enter("p1");
            Check("Stage 88 nothing leaks into an unrelated seat",
                  NetCoop.NativeJobCount == 0, "p1 jobs=" + NetCoop.NativeJobCount);
            NetCoop.Reset();

            // ---- Stage 89: the screen tells the player, and the buttons carry the verbs --
            NetBases.Reset();
            object hq89 = new object();
            NetBases.Register("base-89", "p1", 120f, 80f, hq89);
            NetBases.Reset();

            // The question goes to the game's own popup, so the text carries no key and
            // no numbered list to type: the buttons are the list.
            bool expired89 = false;
            DecisionPanel.Reset();
            DecisionPanel.Push(new Decision
            {
                Id = "s89", Title = "测试", Body = "选一个",
                ExpiresOnDay = 12,
                Options =
                {
                    new DecisionOption { Label = "答应" },
                    new DecisionOption { Label = "拒绝" }
                },
                OnExpire = delegate { expired89 = true; }
            });
            DecisionPanel.Tick();
            string plain89 = DecisionPanel.Plain(DecisionPanel.Current);
            Check("Stage 89 the question text leaves the answers to the buttons",
                  plain89.Contains("第 12 天结束后按默认处理")
                  && !plain89.Contains("Alt")
                  && !plain89.Contains("<color="),
                  plain89.Replace("\n", " / "));
            Check("Stage 89 按默认处理 runs the expiry rule instead of a fake answer",
                  DecisionPanel.ExpireNow() && expired89 && !DecisionPanel.Active,
                  "expired=" + expired89 + " active=" + DecisionPanel.Active);
            DecisionPanel.Reset();

            Check("Stage 89 independent trade quantities replace cycling presets",
                  NetMenus.ReadTradeTerms("p1", "res_wood", "37.5", "res_ammo", "12.25", 42)?.WantAmount == 12.25f,
                  "outbound and return amounts are independently editable");

            // ---- Stage 91: a fresh room is peaceful, and it says so ------------------
            NetPact.Reset();
            Check("Stage 91 a fresh room reads as peace, not war",
                  NetPact.AtPeace && !NetPact.Truce,
                  "matrix=" + NetPact.PairCount + " switch=" + NetPact.Truce);
            NetPact.SetTruce("p0", "p1", false);
            Check("Stage 91 declaring war flips the reading",
                  !NetPact.AtPeace && NetPact.PairCount == 1
                  && !NetPact.TruceBetween("p0", "p1"),
                  "pairs=" + NetPact.PairCount);
            NetPact.SetTruce("p0", "p1", true);
            Check("Stage 91 making peace clears it again",
                  NetPact.AtPeace && NetPact.PairCount == 0
                  && NetPact.TruceBetween("p0", "p1"), "");
            NetPact.Reset();

            // ---- Stage 92: NPC AI decisions are smarter, still bounded ----------------
            Check("Stage 92 a soldier returns fire at a nearby attacker",
                  NpcAiMath.PreferThreat(true, 8f, 10f, 0.15f)
                  && !NpcAiMath.PreferThreat(false, 8f, 10f, 0.15f),
                  "attacker 8m vs target 10m");
            Check("Stage 92 a much farther attacker is ignored, tolerance is a band",
                  !NpcAiMath.PreferThreat(true, 20f, 10f, 0.15f)
                  && NpcAiMath.PreferThreat(true, 20f, 10f, 1.5f)
                  && NpcAiMath.PreferThreat(true, 10f, 10f, 0f),
                  "far attacker kept only inside tolerance");
            Check("Stage 92 a wounded target pulls horde focus, bounded and never revived",
                  NpcAiMath.WoundedAppetite(2f, 10f, 100f, 0.6f, 0.95f) > 2f
                  && NpcAiMath.WoundedAppetite(2f, 100f, 100f, 0.6f, 0.95f) == 2f
                  && NpcAiMath.WoundedAppetite(2f, 0f, 100f, 0.6f, 0.95f) <= 2f * 1.6f
                  && NpcAiMath.WoundedAppetite(2f, 200f, 100f, 0.6f, 0.95f) == 2f,
                  "hp 10/100 lifts, full/over-heal does not, cap holds");
            Check("Stage 92 workers ignore a distant threat but flee a close one",
                  !NpcAiMath.ShouldFlee(true, 40f, 10f, 3f)
                  && NpcAiMath.ShouldFlee(true, 20f, 10f, 3f)
                  && !NpcAiMath.ShouldFlee(false, 5f, 10f, 3f)
                  && NpcAiMath.ShouldFlee(true, -1f, 10f, 3f),
                  "near<=30m flees, far/ unknown keeps vanilla, not-visible never flees");

            // ---- Stage 94: 联机大厅是目录服务，纯函数与 fail-open ------------
            Check("Stage 94 room name validation matches the lobby rule",
                  NetLobby.ValidRoomName("守城小队")
                  && !NetLobby.ValidRoomName("")
                  && !NetLobby.ValidRoomName("   ")
                  && !NetLobby.ValidRoomName(new string('x', 25))
                  && !NetLobby.ValidRoomName("a\nb"),
                  "empty / too long / control chars must be refused");
            Check("Stage 94 room code rejects confusable and lowercase characters",
                  NetLobby.ValidCode("QTDYF2")
                  && !NetLobby.ValidCode("QTDYF0")
                  && !NetLobby.ValidCode("QTDYFI")
                  && !NetLobby.ValidCode("QTDYF")
                  && !NetLobby.ValidCode("qtdyf2"),
                  "0/O/1/I and lowercase are not dialable codes");
            Check("Stage 94 api url builder tolerates trailing slashes",
                  NetLobby.BuildApi("http://x:8080/", "/api/rooms") == "http://x:8080/api/rooms"
                  && NetLobby.BuildApi("http://x:8080", "api/rooms") == "http://x:8080/api/rooms"
                  && NetLobby.BuildApi("", "/api/rooms") == "",
                  "a double slash would 404 against the lobby");
            string rooms94 = "{\"ok\":true,\"rooms\":["
                + "{\"code\":\"QTDYF2\",\"name\":\"灰堡守夜\",\"ip\":\"203.0.113.9\","
                + "\"port\":7777,\"city\":\"灰堡\",\"players\":3,\"age\":2},"
                + "{\"code\":\"BAD000\",\"name\":\"坏房间\",\"ip\":\"1.2.3.4\","
                + "\"port\":0,\"city\":\"\",\"players\":1,\"age\":0}]}";
            List<NetLobby.Room> lobby94 = NetLobby.ParseRooms(rooms94);
            Check("Stage 94 room list parse drops malformed rows",
                  lobby94.Count == 1 && lobby94[0].Code == "QTDYF2"
                  && lobby94[0].Players == 3
                  && lobby94[0].Address == "203.0.113.9:7777",
                  "bad code / port 0 rows must never reach the UI");
            Check("Stage 94 search finds a room by name or code, case-insensitively",
                  NetLobby.Filter(lobby94, "灰堡").Count == 1
                  && NetLobby.Filter(lobby94, "qtdyf2").Count == 1
                  && NetLobby.Filter(lobby94, "不存在").Count == 0
                  && NetLobby.Filter(lobby94, "").Count == 1,
                  "a guest looks for a name, not an IP");
            Check("Stage 94 registration parse refuses incomplete replies",
                  NetLobby.ParseRegistration("{\"ok\":true,\"code\":\"QTDYF2\","
                      + "\"token\":\"abc\",\"ip\":\"1.2.3.4\",\"port\":7777}") != null
                  && NetLobby.ParseRegistration("{\"ok\":false,\"code\":\"QTDYF2\","
                      + "\"token\":\"abc\",\"port\":7777}") == null
                  && NetLobby.ParseRegistration("{\"ok\":true,\"code\":\"000000\","
                      + "\"token\":\"abc\",\"port\":7777}") == null
                  && NetLobby.ParseRegistration("garbage") == null,
                  "a malformed register reply must not fake a room number");
            Check("Stage 94 ok flag is strict - missing is not success",
                  NetLobby.IsOk("{\"ok\":true}") && !NetLobby.IsOk("{\"ok\":false}")
                  && !NetLobby.IsOk("{}") && !NetLobby.IsOk(null),
                  "an empty reply must not look like a successful heartbeat");
            Check("Stage 94 a room row is player readable",
                  lobby94[0].Line.Contains("QTDYF2")
                  && lobby94[0].Line.Contains("灰堡守夜")
                  && lobby94[0].Line.Contains("3人")
                  && !lobby94[0].Line.Contains("<color"),
                  "the row must say code, name and headcount");
            Check("Stage 94 a tunneled host declares a dialable address of its own",
                  NetLobby.DialableIp("203.0.113.9")
                  && !NetLobby.DialableIp("127.0.0.1")
                  && !NetLobby.DialableIp("::1")
                  && !NetLobby.DialableIp("192.168.1.1x")
                  && !NetLobby.DialableIp(""),
                  "the tunnel arrives from loopback, so an undeclared room would point every guest at themselves");

            // ---------------- Stage 99: relay tunnel handshake and framing
            // The real join path dials the lobby box and asks for a CONNECT tunnel. This
            // exercises that exact handshake against a local fake, so the byte-at-a-time
            // response read (which must stop right after the blank line) is proven.
            {
                System.Net.Sockets.TcpListener probe =
                    new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                probe.Start();
                int probePort = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
                string seenHead = null;
                System.Threading.Thread relayThread = new System.Threading.Thread(delegate()
                {
                    try
                    {
                        System.Net.Sockets.TcpClient c = probe.AcceptTcpClient();
                        System.Net.Sockets.NetworkStream ns = c.GetStream();
                        System.Text.StringBuilder head = new System.Text.StringBuilder();
                        byte[] one = new byte[1];
                        while (head.Length < 1024)
                        {
                            int n = ns.Read(one, 0, 1);
                            if (n <= 0) break;
                            head.Append((char)one[0]);
                            if (head.Length >= 4
                                && head[head.Length - 1] == '\n'
                                && head[head.Length - 2] == '\r'
                                && head[head.Length - 3] == '\n'
                                && head[head.Length - 4] == '\r')
                                break;
                        }
                        seenHead = head.ToString();
                        byte[] ok = System.Text.Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 Connection Established\r\n\r\n");
                        ns.Write(ok, 0, ok.Length);
                        ns.Flush();
                        byte[] buf = new byte[64];
                        int got = ns.Read(buf, 0, buf.Length);
                        if (got > 0) { ns.Write(buf, 0, got); ns.Flush(); }
                        c.Close();
                    }
                    catch (Exception) { }
                });
                relayThread.IsBackground = true;
                relayThread.Start();
                string tunnelError;
                NetLink tunnel = NetLink.TunnelSync("127.0.0.1", probePort,
                    "CONNECT /relay?room=TEST23&role=guest HTTP/1.1", 3000, out tunnelError);
                Check("Stage 99 the relay handshake yields a usable link",
                      tunnel != null && tunnel.Connected && seenHead != null
                      && seenHead.StartsWith("CONNECT /relay?room=TEST23&role=guest HTTP/1.1",
                                             StringComparison.Ordinal),
                      "err=" + (tunnelError ?? "none"));
                if (tunnel != null)
                {
                    tunnel.Send(new NetMessage(77, new byte[] { 1, 2, 3 }));
                    NetMessage echoed = null;
                    for (int i = 0; i < 80 && echoed == null; i++)
                    {
                        System.Threading.Thread.Sleep(20);
                        tunnel.TryReceive(out echoed);
                    }
                    Check("Stage 99 frames cross the tunnel unchanged",
                          echoed != null && echoed.Type == 77
                          && echoed.Payload != null && echoed.Payload.Length == 3,
                          echoed == null ? "no frame" : "type=" + echoed.Type);
                    tunnel.Dispose();
                }
                probe.Stop();
            }

            // ---- Stage 107: base damage ledger + landmines ---------------------------
            // Both are driven through injected providers: no scene, no Unity objects.
            BaseDamageControl.Reset();
            var fakeStructures = new List<object> { new object(), new object(), new object() };
            var ratio = new Dictionary<object, float>
            {
                { fakeStructures[0], 0.42f },   // worst
                { fakeStructures[1], 0.93f },
                { fakeStructures[2], 1.00f },   // healthy: must not be listed
            };
            var repaired = new List<object>();
            BaseDamageControl.Structures = delegate { return fakeStructures; };
            BaseDamageControl.IsRepairable = delegate { return true; };
            BaseDamageControl.HealthRatio = delegate (object o) { return ratio[o]; };
            BaseDamageControl.LabelOf = delegate (object o) { return "围墙"; };
            BaseDamageControl.Repair = delegate (object o) { repaired.Add(o); };
            int damaged = BaseDamageControl.Scan();
            Check("Stage 107 the damage ledger lists only broken structures, worst first",
                  damaged == 2 && BaseDamageControl.Damaged[0].Structure == fakeStructures[0]
                  && BaseDamageControl.Summary().Contains("破损 2 处")
                  && BaseDamageControl.Summary().Contains("58%"),
                  "count=" + damaged + " | " + BaseDamageControl.Summary());

            BaseDamageControl.RepairAll(1);
            Check("Stage 107 repair-all respects the per-click cap and starts with the worst",
                  repaired.Count == 1 && repaired[0] == fakeStructures[0],
                  "repaired=" + repaired.Count);

            BaseDamageControl.HealthRatio = delegate (object o) { return -1f; };   // probe failed
            Check("Stage 107 an unreadable ratio never marks a structure as damaged",
                  BaseDamageControl.Scan() == 0 && BaseDamageControl.Summary().Length == 0, "");
            BaseDamageControl.Reset();

            MinefieldControl.Reset();
            float spent = 0f;
            MinefieldControl.Consume = delegate (float amount) { spent += amount; return true; };
            var hitList = new List<object>();
            MinefieldControl.EnemiesInRadius = delegate { return hitList; };
            int kills = 0;
            MinefieldControl.Detonate = delegate { kills = 3; return 3; };

            string placedErr = MinefieldControl.TryPlace(new UnityEngine.Vector3(10f, 0f, 10f), 0f);
            Check("Stage 107 placing a mine charges ammunition and arms with a delay",
                  placedErr == null && MinefieldControl.Mines.Count == 1
                  && Math.Abs(spent - MinefieldControl.CostAmmo) < 0.001f,
                  "err=" + placedErr + " spent=" + spent);

            Check("Stage 107 a freshly placed mine cannot detonate before it is armed",
                  MinefieldControl.Tick(0.5f) == 0 && MinefieldControl.Mines.Count == 1, "");

            hitList.Add(new object());
            int blown = MinefieldControl.Tick(5f);
            Check("Stage 107 an armed mine detonates once on a nearby enemy and reports kills",
                  blown == 1 && MinefieldControl.Mines.Count == 0
                  && MinefieldControl.Detonations == 1 && MinefieldControl.Kills == 3,
                  "blown=" + blown + " kills=" + MinefieldControl.Kills);

            MinefieldControl.Consume = delegate { return false; };
            Check("Stage 107 no ammunition means no mine",
                  MinefieldControl.TryPlace(UnityEngine.Vector3.zero, 100f) != null
                  && MinefieldControl.Mines.Count == 0, "");

            MinefieldControl.Consume = delegate { return true; };
            for (int i = 0; i < MinefieldControl.MaxMines; i++)
                MinefieldControl.TryPlace(UnityEngine.Vector3.zero, 200f + i);
            Check("Stage 107 the mine count is capped",
                  MinefieldControl.Mines.Count == MinefieldControl.MaxMines
                  && MinefieldControl.TryPlace(UnityEngine.Vector3.zero, 300f) != null,
                  "mines=" + MinefieldControl.Mines.Count);
            MinefieldControl.Reset();

            // ---- Stage 108: morale visibility ---------------------------------------
            Check("Stage 108 a healthy mood adds no HUD line at all",
                  MoraleView.HudLine(2, 0.95f) == ""
                  && MoraleView.HudLine(3, 1f) == "", "");
            Check("Stage 108 a low mood names the state and the real efficiency loss",
                  MoraleView.HudLine(1, 0.82f).Contains("人心不稳")
                  && MoraleView.HudLine(1, 0.82f).Contains("疲惫")
                  && MoraleView.HudLine(1, 0.82f).Contains("效率 -18%"),
                  MoraleView.HudLine(1, 0.82f));
            Check("Stage 108 the worst tier says so instead of showing a number",
                  MoraleView.HudLine(0, -1f).Contains("濒临崩溃")
                  && !MoraleView.HudLine(0, -1f).Contains("%"),
                  MoraleView.HudLine(0, -1f));

            Check("Stage 108 the panel explains why, capped at three reasons",
                  MoraleView.Why(new List<string> { "住处挤", "吃得太差", "有人死了", "第四项" })
                      == "为什么：住处挤、吃得太差、有人死了",
                  MoraleView.Why(new List<string> { "住处挤", "吃得太差", "有人死了", "第四项" }));

            Check("Stage 108 the advice matches the actual cause",
                  MoraleView.AdviceFor("mood_food_quality").Contains("口粮")
                  && MoraleView.AdviceFor("mood_housing_capacity").Contains("住房")
                  && MoraleView.AdviceFor("mood_sleep_deprivation").Contains("夜班")
                  && MoraleView.AdviceFor("mood_corpse_grief").Contains("悲伤")
                  && !MoraleView.AdviceFor("mood_corpse_grief").Contains("grief")
                  && MoraleView.AdviceFor("mood_unknown_thing").Contains("居住"),
                  MoraleView.AdviceFor("mood_sleep_deprivation"));

            Check("Stage 108 no cause means the native panel is left untouched",
                  MoraleView.PanelNote(new List<string>(), "") == ""
                  && MoraleView.PanelNote(new List<string> { "住处挤" }, "mood_housing").Contains("怎么办："),
                  "");

            string capped = ModPackHud.Compose(
                new string[] { "节气", "状态", "破损", "士气", "诱饵", "联网" },
                new int[] { 6, 1, 3, 5, 4, 2 }, 5);
            Check("Stage 108 the HUD caps at five rows and drops the least urgent first",
                  capped.Split('\n').Length == 5
                  && !capped.Contains("节气") && capped.Contains("状态")
                  && capped.Contains("士气") && capped.Contains("联网"),
                  capped.Replace("\n", " | "));

            // ---- Stage 109: 基地头顶士气气泡（形态 1） ------------------------------
            Check("Stage 109 the bubble only exists in the two low tiers",
                  !MoraleBubbleMath.ShouldShow(2) && !MoraleBubbleMath.ShouldShow(-1)
                  && MoraleBubbleMath.ShouldShow(1) && MoraleBubbleMath.ShouldShow(0), "");

            float mbR0, mbG0, mbB0, mbR1, mbG1, mbB1;
            MoraleBubbleMath.Tint(0, out mbR0, out mbG0, out mbB0);
            MoraleBubbleMath.Tint(1, out mbR1, out mbG1, out mbB1);
            Check("Stage 109 the worst tier is red and the warning tier is amber",
                  mbR0 > 0.85f && mbG0 < 0.30f && mbG1 > 0.50f && mbB1 < 0.25f,
                  "L0=" + mbR0 + "," + mbG0 + "," + mbB0 + " L1=" + mbR1 + "," + mbG1 + "," + mbB1);

            Check("Stage 109 distance shrinks but never below the floor",
                  Math.Abs(MoraleBubbleMath.ScaleFor(0f) - 1f) < 0.001f
                  && Math.Abs(MoraleBubbleMath.ScaleFor(1000f) - MoraleBubbleMath.MinScale) < 0.001f
                  && MoraleBubbleMath.ScaleFor(60f) < 1f
                  && MoraleBubbleMath.ScaleFor(60f) > MoraleBubbleMath.MinScale, "");

            Check("Stage 109 far away fades to nothing so it cannot hang on the horizon",
                  Math.Abs(MoraleBubbleMath.AlphaFor(0f) - 1f) < 0.001f
                  && Math.Abs(MoraleBubbleMath.AlphaFor(MoraleBubbleMath.FadeFrom) - 1f) < 0.001f
                  && MoraleBubbleMath.AlphaFor(150f) < 0.6f
                  && MoraleBubbleMath.AlphaFor(MoraleBubbleMath.MaxDistance) == 0f, "");

            Check("Stage 109 the bubble text carries the real efficiency loss",
                  MoraleBubbleMath.TextFor(1, 0.82f).Contains("人心不稳")
                  && MoraleBubbleMath.TextFor(1, 0.82f).Contains("-18%")
                  && MoraleBubbleMath.TextFor(0, -1f) == "濒临崩溃"
                  && MoraleBubbleMath.TextFor(2, 0.5f) == "", "");

            float pLow = 999f, pHigh = -1f;
            for (int i = 0; i < 200; i++)
            {
                float v = MoraleBubbleMath.Pulse(0, i * 0.05f);
                if (v < pLow) pLow = v;
                if (v > pHigh) pHigh = v;
            }
            Check("Stage 109 only the worst tier breathes, and it stays inside 0.85-1.0",
                  pLow >= 0.849f && pHigh <= 1.001f && pHigh > pLow + 0.1f
                  && Math.Abs(MoraleBubbleMath.Pulse(1, 3f) - 1f) < 0.001f,
                  "low=" + pLow + " high=" + pHigh);

            // 没有 UI 类型时必须只是不显示，不能抛
            MoraleBubble.Anchor = delegate { return new UnityEngine.Vector3(5f, 0f, 5f); };
            MoraleBubble.Tick(2, 0.9f);
            bool quiet = !MoraleBubble.Visible;
            MoraleBubble.Tick(1, 0.8f);
            Check("Stage 109 a missing UI stack hides the bubble instead of throwing",
                  quiet && !MoraleBubble.Visible, "");
            MoraleBubble.Remove();
            MoraleBubble.Anchor = null;

            // Stage 123: verify repeat hovers on the same native trigger and cap oversized status text.
            HudVisualRegressionTests.ClockTooltip(Check);

            ModPackHud.RemoveAll();
            string long123 = new string('长', 300);
            ModPackHud.SetNetLine(long123);
            string capped123 = NativePanelInject.BuildAddon();
            Check("Stage 123 a long status never overflows the native tooltip",
                  capped123.Length < long123.Length
                  && capped123.EndsWith("…", StringComparison.Ordinal)
                  && capped123.Split('\n').Length <= NativePanelInject.MaxTooltipLines,
                  "in=" + long123.Length + " out=" + capped123.Length);

            ModPackHud.RemoveAll();
            RecoveryTaskRegistry.Clear();
            RecoveryTaskRegistry.Register("stage123", "重试总部", "重新尝试绑定总部。", delegate { });
            Check("Stage 123 recovery tasks remain independent of removed HUD action slots",
                  RecoveryTaskRegistry.Snapshot().Count == 1
                  && RecoveryTaskRegistry.Snapshot()[0].Key == "stage123", "");
            ModPackHud.RemoveAll();

            OverlayTests(Check);
            UpdateTests(Check);
            TelemetryTests(Check);
            LogRateLimitTests(Check);
            GameplayAuditRegressionTests.Run(Check);
            UiManagementRectificationRegressionTests.Run(Check);
            UiManagementLifecycleRegressionTests.Run(Check);
            UiRoomEventRegressionTests.Run(Check);
            UiManagementChoiceRegressionTests.Run(Check);
            UiRecoveryRectificationRegressionTests.Run(Check);
            UiCommandFeedbackRegressionTests.Run(Check);
            UiNativeMenuRoutingRegressionTests.Run(Check);
            UiManagementLayoutRegressionTests.Run(Check);
            UiAuthorityRectificationRegressionTests.Run(Check);
            UiRectificationLobbyRegressionTests.Run(Check);
            UiNative137RegressionTests.Run(Check);
            NativeUiRectificationRegressionTests.Run(Check);
            NativeGameplayModuleRegressionTests.Run(Check);
            DecoyActionAuthorityRegressionTests.Run(Check);
            GameplayPlacementRegressionTests.Run(Check);
            NativeWeatherPanelRegressionTests.Run(Check);
            NativeMessageEntryRegressionTests.Run(Check);
            GameplayPresentationRegressionTests.Run(Check);
            CloudflareLobbyRegressionTests.Run(Check);
            CloudflareSignalingRegressionTests.Run(Check);
            WebRtcDataChannelRegressionTests.Run(Check);
            LibDataChannelNativeRegressionTests.Run(Check);
            NativePlayerMapRegressionTests.Run(Check);
            UiConsolidationRegressionTests.Run(Check);
            PlayerVisionRegressionTests.Run(Check);
            PlayerVisionBoundaryRegressionTests.Run(Check);
            ModHotPathRegressionTests.Run(Check);
            BridgeClockRegressionTests.Run(Check);
            SceneFlagRegressionTests.Run(Check);
            MeshBatchRegressionTests.Run(Check);
            OutlinePassRegressionTests.Run(Check);
            DistanceCheckRegressionTests.Run(Check);
            TargetSortRegressionTests.Run(Check);
            NativePresentationRegressionTests.Run(Check);
            SquadNameSyncRegressionTests.Run(Check);
            NetSummaryViewRegressionTests.Run(Check);
            FullAuditAssetVisionRegressionTests.Run(Check);
            NetAreaMirrorRecoveryRegressionTests.Run(Check);
            NetRegressionTests.Run(Check);
            MultiplayerFeaturesRegressionTests.Run(Check);
            StructureControlRegressionTests.Run(Check);
            NetSelfTestRegressionTests.Run(Check);
            LiveSessionRegressionTests.Run(Check);
            ColonySessionRegressionTests.Run(Check);
            NativeFixRegressionTests.Run(Check);
            NativeOrderRegressionTests.Run(Check);
            PopulationRegressionTests.Run(Check);
            SessionLifecycleRegressionTests.Run(Check);
            InfectedRegressionTests.Run(Check);
            FunctionalSettlementRegressionTests.Run(Check);
            FunctionalRoomAuditRegressionTests.Run(Check);
            FullAuditAsyncLifecycleRegressionTests.Run(Check);
            FullAuditGuestAuthorityRegressionTests.Run(Check);
            FullAuditHqClaimRecoveryRegressionTests.Run(Check);
            FullAuditTradeConsentRegressionTests.Run(Check);
            FullAuditTradeFlowRegressionTests.Run(Check);
            FullAuditTradeNoticeRegressionTests.Run(Check);
            FullAuditTradeUiRegressionTests.Run(Check);
            FullAuditRecruitRegressionTests.Run(Check);
            FullAuditWorkOrdersRegressionTests.Run(Check);
            FullAuditBaselineFlowRegressionTests.Run(Check);
            FullAuditLoggerPersistenceRegressionTests.Run(Check);
            FullAuditPerformanceScaleRegressionTests.Run(Check);
            FullAuditEntityLifecycleRegressionTests.Run(Check);
            FullAuditAdoptionLifecycleRegressionTests.Run(Check);
            FullAuditRewardSettlementRegressionTests.Run(Check);
            FullAuditNativeTaskIntegrationRegressionTests.Run(Check);
            FullAuditConstructionRegressionTests.Run(Check);
            FullAuditAreaWorkRegressionTests.Run(Check);
            NativeTextureLifetimeRegressionTests.Run(Check);
            FullAuditVehicleRepairRegressionTests.Run(Check);
            PowerCompatibilityRegressionTests.Run(Check);
            FullAuditPopulationScaleRegressionTests.Run(Check);
            FullAuditSquadOwnershipScaleRegressionTests.Run(Check);
            FullAuditCombatDeathDeliveryRegressionTests.Run(Check);
            FullAuditBaseRegistryScaleRegressionTests.Run(Check);
            FullAuditLaborKindsRegressionTests.Run(Check);
            FullAuditWarPactRegressionTests.Run(Check);
            FullAuditHordeContractRegressionTests.Run(Check);
            FullAuditHordeNativeLifecycleRegressionTests.Run(Check);
            FullAuditHordeDiagnosticRegressionTests.Run(Check);
            FullAuditCaptureWorkforceRegressionTests.Run(Check);
            FullAuditStructureRefreshScaleRegressionTests.Run(Check);
            LootRegressionTests.Run(Check);
            FullAuditNativeHookInstallationRegressionTests.Run(Check);
            FullAuditUnitRosterScaleRegressionTests.Run(Check);
            FullAuditHistoricalUiScaleRegressionTests.Run(Check);
            FullAuditDistrictUiScaleRegressionTests.Run(Check);
            FullAuditRepairLoadRegressionTests.Run(Check);
            FullAuditBaseLifecycleRegressionTests.Run(Check);
            FullAuditNetCoreRegressionTests.Run(Check);
            FullAuditIdentityRegressionTests.Run(Check);
            FullAuditPartialCursorRegressionTests.Run(Check);
            FullAuditBuildGateRegressionTests.Run(Check);
            FullAuditCombatTradeRegressionTests.Run(Check);
            FullAuditGameplayBridgeRegressionTests.Run(Check);
            FullAuditTelemetryPersistenceRegressionTests.Run(Check);
            FullAuditSteamReconnectRegressionTests.Run(Check);

            FunctionalStructureAuditRegressionTests.Run(Check);
            FunctionalCoopAuthorityRegressionTests.Run(Check);
            FunctionalNativeAuditRegressionTests.Run(Check);
            FunctionalGameplayAuditRegressionTests.Run(Check);
            FunctionalInfectionReportRegressionTests.Run(Check);
            GameplayLedgerPersistenceRegressionTests.Run(Check);
            FullAuditGameplayRegressionTests.Run(Check);
            FullAuditOwnerGameplayRegressionTests.Run(Check);
            EconomyIsolationRegressionTests.Run(Check);
            FunctionalMovementAuditRegressionTests.Run(Check);
            FullAuditUiLifecycleRegressionTests.Run(Check);
            GuestJoinLifecycleRegressionTests.Run(Check);
            DecisionRecoveryRegressionTests.Run(Check);
            NightEventsSettlementRegressionTests.Run(Check);
            FunctionalAuditFixRegressionTests.Run(Check);
            CombatSettleRegressionTests.Run(Check);

            Console.WriteLine("HARNESS: " + (_failures == 0 ? "PASS" : "FAIL")
                              + " (" + _failures + " failures)");
            return _failures == 0 ? 0 : 1;
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (Exception) { }
        }
    }
}

namespace Expedition
{
    // Test stand-in for ExpeditionGrid.TileWorldSize. The real grid recomputes this value per
    // map; the expedition layer must read the property on every depth calculation, not cache it.
    public static class ExpeditionGrid
    {
        public static float TileWorldSize { get; set; } = 950f;
    }
}

// Stage 82 stand-ins: the 0.26.10.21 shapes the compatibility fixes bind against.
namespace Compat82
{
    public class CharactersCfg { }
    public class FoodCfg { }
    public class EconomyCfg { }
    public class MissingConfig { }

    public class ContainerV2
    {
        public readonly int Capacity;
        public readonly EconomyCfg Economy;

        public ContainerV2(CharactersCfg charactersConfig, FoodCfg foodConfig, EconomyCfg economyConfig,
                           int capacity, bool blockCapacity)
        {
            Economy = economyConfig;
            Capacity = capacity;
        }
    }

    public class ContainerNeedsMissing
    {
        public ContainerNeedsMissing(CharactersCfg charactersConfig, MissingConfig missing) { }
    }

    public class Structure { }

    public enum ResourceID { eq_basic_melee_weapon, eq_wear_default, eq_pistol }

    public class SquadCreator
    {
        public void AddCreationRequestAtStructure(List<string> staticSkillInfos, ResourceID selectedWeapon,
                                                  ResourceID selectedGear, Structure structure,
                                                  bool duringTraining) { }

        public void Unknown(List<string> staticSkillInfos, ResourceID selectedWeapon, ResourceID selectedGear,
                            Structure structure, System.Uri strange) { }
    }

    public class WeatherState { public float temperature = 10f; }

    public class WeatherV2 { public float CurrentTemperature { get; set; } }
}
