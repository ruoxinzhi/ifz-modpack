"""Generate the modpack presets, profiles and StreamingAssets data overlay.

Every ConfigOverride is validated against index/config-fields.json (extracted from the
decompiled sources), so no field name can be invented. Every Harmony target is validated
against the decompiled .cs files.

Outputs:
  modpack/config/modpack.json
  modpack/config/profiles/*.json
  modpack/data/Biomes/*.json
  modpack/data/manifest.json
  index/preset-validation.json
"""
import copy
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
MOD = ROOT / "modpack"
DEC = ROOT / "decompiled"
IDX = ROOT / "index"
# Pristine biome sources live in the workspace, NOT in the game directory: the installer
# writes the scaled overlays back into StreamingAssets/Biomes, so reading from there would
# re-scale already-scaled values on every regeneration (and hide the 29 trailing-comma files).
BIOMES_SRC = MOD / "data" / "_source" / "Biomes"

# group, type, field, mode, factor/delta/value, note
OVERRIDES = [
    # ---------- REALISM ----------
    ("realism", "Controllers.Sickness.SicknessConfig", "chanceToDieBySickness", "multiply", 1.25, "疾病致死率提高"),
    ("realism", "Controllers.Sickness.SicknessConfig", "daysToEndSickness", "multiply", 1.40, "病程延长"),
    ("realism", "Controllers.Sickness.SicknessConfig", "medicinesConsumePerDay", "multiply", 1.30, "药品日消耗提高"),
    ("realism", "Controllers.Sickness.SicknessConfig", "vaccineConsumePerDay", "multiply", 1.20, "疫苗日消耗提高"),
    ("realism", "Controllers.Sickness.SicknessConfig", "maxChanceToGetSickCorpsesModifier", "multiply", 1.30, "尸体传播加权"),
    ("realism", "Controllers.Sickness.SicknessConfig", "maxChanceToGetSickFromSickCitizensModifier", "multiply", 1.25, "病患接触传播加权"),
    ("realism", "Controllers.Sickness.SicknessConfig", "maxChanceToGetSickAutopsysModifier", "multiply", 1.20, "尸检传播加权"),
    ("realism", "Controllers.Sickness.SicknessConfig", "rangeFromHouseToCorpseToIncreaseChanceOfSickness", "multiply", 1.20, "尸体影响半径扩大"),
    ("realism", "Game.FoodConsumingConfig", "workerConsumePerDay", "multiply", 1.15, "工人日均口粮"),
    ("realism", "Game.FoodConsumingConfig", "soldierConsumePerDay", "multiply", 1.15, "士兵日均口粮"),
    ("realism", "Game.FoodConsumingConfig", "childConsumePerDay", "multiply", 1.10, "儿童日均口粮"),
    ("realism", "Game.FoodConsumingConfig", "foodShelfLife", "multiply", 0.85, "食物保质期缩短"),
    ("realism", "Game.FoodConsumingConfig", "meatShelfLife", "multiply", 0.80, "肉类保质期缩短"),
    ("realism", "Game.FoodConsumingConfig", "starvingRatio", "multiply", 1.10, "饥饿阈值更严"),
    ("realism", "Game.FoodConsumingConfig", "subtractHp", "multiply", 1.20, "饥饿掉血加重"),
    ("realism", "Game.FoodConsumingConfig", "healHp", "multiply", 0.90, "饱食回血减弱"),
    ("realism", "Gameplay.Units.Workers.WorkersConfig", "_fatigueIncreasePerHour", "multiply", 1.25, "疲劳累积加快"),
    ("realism", "Gameplay.Units.Workers.WorkersConfig", "_fatigueDecreasePerHour", "multiply", 0.85, "疲劳恢复变慢"),
    ("realism", "Gameplay.Units.Workers.WorkersConfig", "_workStartHourAfterSunrise", "multiply", 1.10, "开工更贴近日出"),
    ("realism", "Gameplay.Units.Workers.WorkersConfig", "_workEndHourBeforeSunset", "multiply", 1.10, "收工更贴近日落"),
    ("realism", "Controllers.Weather.WeatherConfig", "minStormsPerYear", "multiply", 1.30, "年度最低风暴数"),
    ("realism", "Controllers.Weather.WeatherConfig", "maxStormsPerYear", "multiply", 1.30, "年度最高风暴数"),
    # NOTE: WeatherConfig.maxTemperatureAffectingEfficiency / minTemperatureAffectingEfficiency
    # are removed on purpose. Their only consumer is WeatherPanel's tooltip text, so changing them
    # moved no gameplay number - the panel promised an efficiency effect the code never applied.
    # The real cold/heat penalty now lives in WeatherSystem.cs (EnvironmentModel -> work speed).
    ("realism", "MapOperator.Runtime.Configs.WeatherGeneratorConfig", "stormChance", "multiply", 1.30, "风暴生成概率"),
    ("realism", "MapOperator.Runtime.Configs.WeatherGeneratorConfig", "tempFrostDecrease", "multiply", 1.20, "霜冻降温幅度"),
    ("realism", "Gameplay.BuildingDestructionConfig", "chanceToBuildingRuinOnStartGame", "multiply", 1.30, "开局废墟比例"),
    ("realism", "Gameplay.BuildingDestructionConfig", "demolishResourceRecoveryMultiplier", "multiply", 0.85, "拆除资源回收率"),
    ("realism", "Game.GameConfig", "StockroomCapacityDropOnDestroy", "multiply", 1.15, "仓库被毁容量损失"),

    # ---------- GAMEPLAY ----------
    ("gameplay", "Game.GameConfig", "maxAreaWorkDiameter", "multiply", 1.20, "作业区域直径"),
    ("gameplay", "Game.GameConfig", "maxAreaTreePlantingDiameter", "multiply", 1.20, "植树区域直径"),
    ("gameplay", "Expedition.ExpeditionConfig", "tileMaxVolume", "multiply", 1.25, "远征携带容量"),
    ("gameplay", "Expedition.ExpeditionConfig", "baseExpeditionScavengeTime", "multiply", 0.90, "基础搜索耗时"),
    ("gameplay", "Expedition.ExpeditionConfig", "startingAntennaRangeInTiles", "multiply", 1.20, "初始天线范围"),
    ("gameplay", "Fractions.FractionsConfig", "vendorResourcesCapacity", "multiply", 1.30, "商队资源容量"),
    ("gameplay", "Gameplay.Trading.VendorConfig", "vendorSupplyResourcesRatio", "multiply", 1.20, "商队供货量"),
    ("gameplay", "Gameplay.Trading.VendorConfig", "vendorContainerFillRatioMax", "multiply", 1.10, "商队库存上限"),
    # Nested member: private ResearchBonus[] researchBonuses (array of structs).
    ("gameplay", "Gameplay.Research.ResearchConfig", "researchBonuses[].researchBonusValue", "multiply", 1.15, "研究加成"),
    ("gameplay", "Gameplay.Research.ResearchConfig", "scientificMaterialsTotalProductionTime", "multiply", 0.85, "科研材料产出耗时"),
    ("gameplay", "Gameplay.Simulators.Fight.FightSimulatorConfig", "MaxFightTime", "multiply", 1.20, "战斗结算时长"),
    ("gameplay", "Gameplay.Simulators.Fight.FightSimulatorConfig", "MaxWorkersFighting", "multiply", 1.20, "参战人数上限"),
    # Nested member: public List<SwarmData> Swarms.
    ("gameplay", "Gameplay.Units.Spawning.SwarmConfig", "Swarms[].MaxAggroPoints", "multiply", 1.20, "尸潮仇恨上限"),
    ("gameplay", "Gameplay.Units.Spawning.SwarmConfig", "startAgroPoints", "multiply", 1.10, "开局仇恨值"),
    ("gameplay", "EventsSystem.EventSystemConfig", "MaxExpeditionScavengeToTriggerEvent", "multiply", 1.20, "远征触发事件阈值"),
    ("gameplay", "Gameplay.Rebuilding.CustomBuildings.CustomBuildingConfig", "ConstructionCostMultiplier", "multiply", 0.90, "自定义建筑造价"),
    ("gameplay", "Core.Configs.BuildingCustomizationConfig", "maxCustomizationWorkers", "multiply", 1.20, "建筑改造工人数"),

    # ---------- LOAD SPEED ----------
    # MapOperator.MapConfig carries the game's own per-frame instantiation budget
    # (defaults 30..100). MapEssentials.MapConfig switches whole generators off.
    ("loadspeed", "MapOperator.Runtime.Configs.MapConfig", "MinObjectsInstantiatePerFrame", "set", 12, "每帧实例化下限"),
    ("loadspeed", "MapOperator.Runtime.Configs.MapConfig", "MaxObjectsInstantiatePerFrame", "set", 40, "每帧实例化上限"),
    ("loadspeed", "MapEssentials.MapConfig", "trees", "set", False, "树木生成"),
    ("loadspeed", "MapEssentials.MapConfig", "grass", "set", False, "草地"),
    ("loadspeed", "MapEssentials.MapConfig", "decorations", "set", False, "装饰物"),
    ("loadspeed", "MapEssentials.MapConfig", "vehicles", "set", False, "废弃车辆"),
    ("loadspeed", "MapEssentials.MapConfig", "banners", "set", False, "横幅"),
    ("loadspeed", "MapEssentials.MapConfig", "graveyards", "set", False, "墓地装饰"),
    ("loadspeed", "MapEssentials.MapConfig", "streetlights", "set", False, "路灯"),
    ("loadspeed", "MapEssentials.MapConfig", "roofElements", "set", False, "屋顶构件"),

    # ---------- PERFORMANCE ----------
    # NOTE: Gameplay.PerformanceConfig.howOffenCheckBuildingDetect / howOffenSetTargetGrapResorces
    # were removed on purpose. They exist in the config class but have NO consumer anywhere in
    # the decompiled game, so scaling them was a placebo. The real frame-cost work now lives in
    # Framework-level throttling (PerformanceSection.FrameSkips) below.
    ("performance", "MapOperator.Runtime.Configs.Building.BuildingsConfig", "MaxInstantiatePerFrame", "multiply", 0.65, "每帧建筑实例化数降低"),
    ("performance", "MapOperator.Runtime.Configs.WeatherGeneratorConfig", "cacheWeather", "set", True, "启用天气缓存"),
    ("performance", "Gameplay.Units.Spawning.SwarmConfig", "RefreshRateGts", "multiply", 1.25, "尸潮刷新间隔加大（默认关闭）"),
]

# group, enabled, id, type, method, kind, multiplier, add, resultField, minIntervalMs, note
PATCHES = [
    ("gameplay", True, "laws.consumption", "Gameplay.Laws.LawsController", "GetConsumptionModifier", "float", 0.88, 0, "", 0, "法律消耗修正，抵消部分口粮压力"),
    ("gameplay", True, "laws.birth", "Gameplay.Laws.LawsController", "GetBirtRateModifier", "float", 1.15, 0, "", 0, "人口增长修正"),
    ("gameplay", False, "laws.workStart", "Gameplay.Laws.LawsController", "GetWorkStartingHourModifier", "float", 1.0, 0, "", 0, "开工时间修正（可选）"),
    ("gameplay", False, "laws.workEnd", "Gameplay.Laws.LawsController", "GetWorkEndingHourModifier", "float", 1.0, 0, "", 0, "收工时间修正（可选）"),
    ("gameplay", False, "laws.adultAge", "Gameplay.Laws.LawsController", "GetAdultAgeModifier", "int", 1.0, 0, "", 0, "成年年龄修正（可选）"),
    ("gameplay", False, "food.data", "Game.FoodConsumingConfig", "GetFoodConsumingData", "object", 1.10, 0, "WorkerConsumePerDay", 0, "对返回数据二次调整（可选）"),
    ("performance", False, "astar.flush", "AstarPath", "FlushGraphUpdates", "throttle", 1.0, 0, "", 250, "寻路刷新节流（可选，可能影响响应）"),
]

# Real frame-budget work: skip non-simulation controllers on most frames.
# type, method, interval(frames), priority, note
# priority: 0 = never back off under load, 1 = add budget deficit, 2 = multiply (cosmetic).
#
# HARD RULE (verified against the decompiled corpus): a target must be presentation-only, or
# gate its work on an ABSOLUTE (GameplayTime - lastTime) difference. Anything that ACCUMULATES
# Time.deltaTime / GameplayDeltaTime is excluded - skipping those frames would slow down game
# time instead of saving CPU. Explicitly rejected: EventsLimiter, ImmigrantsSpawner,
# LawsController, MoodController, TimeController, CitizensController, VehiclesController,
# SimulatorsController, WorkController, Character, Group, WorkersController, SquadsController,
# GroupsController, VirtualGroupsController, HideoutsController, Movement, GroupMovement,
# WallOnPathFinder, RepathOverTimeHandler, LairFinder, SquadCreatorModule, GroupSpawnPoint.
FRAME_SKIPS = [
    ("Achievements.AchievementsManager", "CustomUpdate", 4, 1, "成就触发轮询每 4 帧一次"),
    ("Achievements.EcoAchievementTrigger", "CustomUpdate", 4, 1, "环保成就轮询（空表即早退）"),
    ("Gameplay.Notifications.Notificator", "CustomUpdate", 3, 1, "通知条件刷新每 3 帧一次"),
    ("Controllers.InputTips.InputTipsConditionsHandler", "CustomUpdate", 10, 2, "输入提示条件检查每 10 帧一次"),
    ("Controllers.Birds.BirdsController", "Update", 3, 2, "鸟群纯表现每 3 帧一次"),
    ("Gameplay.Units.Spawning.SwarmGroupsToLairConverter", "CustomUpdate", 3, 0,
     "尸群转巢穴队列，用 GameplayTime 差值判定；跳帧只延迟不改语义"),
    ("Gameplay.Units.Movements.Paths.WorkerInfoPath", "CustomUpdate", 4, 2, "工人路径线绘制，纯 UI"),
    ("Gameplay.Units.Movements.Paths.WorkerInfoPathController", "CustomUpdate", 4, 2, "光标路径预览，纯 UI"),
    ("Gameplay.Units.Movements.OnMoveValueUpdate", "CustomUpdate", 3, 2, "移动动画值，内部已有 3 秒节流"),
    ("Gameplay.Units.Player.PlayerGroupStatusHandler", "CustomUpdate", 4, 2, "小队状态显示，纯 UI"),
    ("Gameplay.FogOfWar.FogOfWarDetectable", "CustomUpdate", 3, 1, "迷雾观察者计数，纯表现"),
    ("Analytics.AnalyticsSender", "Update", 6, 2, "FPS/遥测采样，不影响玩法"),
    ("Gameplay.Vehicles.MachineGunHandler", "CustomUpdate", 3, 2, "车载机枪炮塔动画，纯表现"),
    ("UI.Effects.BlipCanvas", "Update", 3, 2, "UI 闪烁效果，纯表现"),
]

# Stage 18: every solar-term hook must hit a verified consumer in the decompiled corpus.
# GetCurrentTemperatureEfficiency advances CurrentProductionTime (ProductionWork.cs:489) and is
# read by NeedsPanel/ProductionBar; GetProfitPairs is the real harvest (ProductionWork.cs:609).
SOLAR_TERM_TARGETS = [
    ("ProductionWork.cs", "GetCurrentTemperatureEfficiency", "farmland production speed"),
    ("ProductionData.cs", "GetProfitPairs", "actual harvest quantity"),
    ("TimeController.cs", "DayOfYearInGame", "365-day calendar"),
    ("Farmland.cs", "OnProductionUpdated", "farmland structure"),
]

# Per-profile CPU depth. CharacterUpdateDivider writes the game's own official
# UpdateFrameProvider.MaxFrames (vanilla 15, console command SetCharactersUpdateDivider).
PERFORMANCE_TUNING = {
    "complete": dict(Divider=20, MinRepath=2.0, Adaptive=True, MaxScale=4, Rescan=45),
    "hardcore": dict(Divider=20, MinRepath=2.0, Adaptive=True, MaxScale=4, Rescan=45),
    "performance-first": dict(Divider=30, MinRepath=3.0, Adaptive=True, MaxScale=6, Rescan=30),
    "vanilla-plus": dict(Divider=0, MinRepath=0.0, Adaptive=False, MaxScale=1, Rescan=0),
}

# New mechanics injected into the game's own hour tick. Not number tuning:
# vanilla never spawns swarms on a schedule, so these change how the map plays.
GAMEPLAY_MECHANICS = {
    "complete": dict(Enabled=True, NightRaids=True, NightStartHour=22, NightEndHour=4,
                     RaidChancePerHour=0.12, MinHoursBetweenRaids=3,
                     QuietEscalation=True, QuietHoursBeforeForcedRaid=48),
    "hardcore": dict(Enabled=True, NightRaids=True, NightStartHour=21, NightEndHour=5,
                     RaidChancePerHour=0.22, MinHoursBetweenRaids=2,
                     QuietEscalation=True, QuietHoursBeforeForcedRaid=24),
    "performance-first": dict(Enabled=True, NightRaids=True, NightStartHour=22, NightEndHour=4,
                              RaidChancePerHour=0.08, MinHoursBetweenRaids=4,
                              QuietEscalation=True, QuietHoursBeforeForcedRaid=48),
    "vanilla-plus": dict(Enabled=False, NightRaids=False, NightStartHour=22, NightEndHour=4,
                         RaidChancePerHour=0.0, MinHoursBetweenRaids=2,
                         QuietEscalation=False, QuietHoursBeforeForcedRaid=999),
}


# Combat depth layer (CombatPatches). Not number tuning: hit zones change real damage,
# bleeding keeps damaging after the fight, suppression costs the target attack ticks,
# reload pacing inserts real pauses, last stand saves one fatal hit, hordes grow with age.
COMBAT = {
    "complete": dict(Enabled=True, HitLocations=True,
                     CoverDamageReduction=0.15, AmbushHeadChanceMultiplier=1.5, AmbushCooldownSeconds=300.0, HeadChance=0.10, HeadMultiplier=2.20,
                     LimbChance=0.22, LimbMultiplier=0.75,
                     Bleeding=True, BleedChancePerHit=0.35, BleedDpsFraction=0.05,
                     BleedSeconds=45.0, BleedMaxStacks=3,
                     Suppression=True, StaggerChancePerRangedHit=0.25, StaggerAttacks=1,
                     ReloadPacing=True, MagazineShots=12, ReloadSeconds=2.5,
                     LastStand=True, LastStandCooldownHours=8.0,
                     HordeEscalation=True, AggroGrowthPerDay=0.035, MaxAggroMultiplier=2.50),
    "hardcore": dict(Enabled=True, HitLocations=True,
                     CoverDamageReduction=0.2, AmbushHeadChanceMultiplier=1.75, AmbushCooldownSeconds=240.0, HeadChance=0.12, HeadMultiplier=2.60,
                     LimbChance=0.25, LimbMultiplier=0.80,
                     Bleeding=True, BleedChancePerHit=0.45, BleedDpsFraction=0.06,
                     BleedSeconds=60.0, BleedMaxStacks=4,
                     Suppression=True, StaggerChancePerRangedHit=0.30, StaggerAttacks=2,
                     ReloadPacing=True, MagazineShots=10, ReloadSeconds=3.0,
                     LastStand=True, LastStandCooldownHours=12.0,
                     HordeEscalation=True, AggroGrowthPerDay=0.050, MaxAggroMultiplier=3.00),
    "performance-first": dict(Enabled=True, HitLocations=True,
                     CoverDamageReduction=0.15, AmbushHeadChanceMultiplier=1.5, AmbushCooldownSeconds=300.0, HeadChance=0.10, HeadMultiplier=2.20,
                              LimbChance=0.22, LimbMultiplier=0.75,
                              Bleeding=True, BleedChancePerHit=0.30, BleedDpsFraction=0.05,
                              BleedSeconds=45.0, BleedMaxStacks=3,
                              Suppression=True, StaggerChancePerRangedHit=0.20, StaggerAttacks=1,
                              ReloadPacing=True, MagazineShots=12, ReloadSeconds=2.0,
                              LastStand=True, LastStandCooldownHours=8.0,
                              HordeEscalation=True, AggroGrowthPerDay=0.030, MaxAggroMultiplier=2.00),
    "vanilla-plus": dict(Enabled=False, HitLocations=False, HeadChance=0.0, HeadMultiplier=1.0,
                         CoverDamageReduction=0.0, AmbushHeadChanceMultiplier=0.0, AmbushCooldownSeconds=300.0,
                         LimbChance=0.0, LimbMultiplier=1.0,
                         Bleeding=False, BleedChancePerHit=0.0, BleedDpsFraction=0.0,
                         BleedSeconds=0.0, BleedMaxStacks=0,
                         Suppression=False, StaggerChancePerRangedHit=0.0, StaggerAttacks=0,
                         ReloadPacing=False, MagazineShots=0, ReloadSeconds=0.0,
                         LastStand=False, LastStandCooldownHours=0.0,
                         HordeEscalation=False, AggroGrowthPerDay=0.0, MaxAggroMultiplier=1.0),
}

# Colony systems (Stage 13). These are new simulated systems, not multipliers:
# noise -> heat -> bigger waves; bites -> incubation -> fever -> death;
# kills -> ranks; wounds -> stress -> shell shock; food buffer -> ration tiers;
# a scheduled event deck (airdrop / surge / outbreak / reprieve / cold snap).
NOISE = {
    "complete": dict(Enabled=True, NoisePerShot=6.0, NoisePerMelee=1.2, DecayPerHour=4.0,
                     MaxHeat=120.0, AggroBonusPerHeat=0.012, MaxAggroBonus=1.20,
                     RaidChanceBonusPerHeat=0.003, MaxRaidChanceBonus=0.20),
    "hardcore": dict(Enabled=True, NoisePerShot=8.0, NoisePerMelee=1.6, DecayPerHour=3.0,
                     MaxHeat=160.0, AggroBonusPerHeat=0.016, MaxAggroBonus=1.60,
                     RaidChanceBonusPerHeat=0.004, MaxRaidChanceBonus=0.30),
    "performance-first": dict(Enabled=True, NoisePerShot=6.0, NoisePerMelee=1.2, DecayPerHour=5.0,
                              MaxHeat=80.0, AggroBonusPerHeat=0.010, MaxAggroBonus=0.90,
                              RaidChanceBonusPerHeat=0.002, MaxRaidChanceBonus=0.15),
    "vanilla-plus": dict(Enabled=False, NoisePerShot=0.0, NoisePerMelee=0.0, DecayPerHour=0.0,
                         MaxHeat=0.0, AggroBonusPerHeat=0.0, MaxAggroBonus=0.0,
                         RaidChanceBonusPerHeat=0.0, MaxRaidChanceBonus=0.0),
}

INFECTION = {
    "complete": dict(Enabled=True, BiteChancePerHit=0.16, SeverityPerBite=0.14,
                     IncubationHours=4.0, HoursToDeath=36.0, EfficiencyPenalty=0.40,
                     HpDrainPerHourFraction=0.02, DrugsCure=True, DrugCureSeverity=0.35,
                     DrugCheckHours=2.0, NaturalRecoveryChancePerHour=0.03, MaxCases=96),
    "hardcore": dict(Enabled=True, BiteChancePerHit=0.22, SeverityPerBite=0.18,
                     IncubationHours=3.0, HoursToDeath=30.0, EfficiencyPenalty=0.45,
                     HpDrainPerHourFraction=0.03, DrugsCure=True, DrugCureSeverity=0.30,
                     DrugCheckHours=3.0, NaturalRecoveryChancePerHour=0.02, MaxCases=96),
    "performance-first": dict(Enabled=True, BiteChancePerHit=0.16, SeverityPerBite=0.14,
                              IncubationHours=4.0, HoursToDeath=36.0, EfficiencyPenalty=0.40,
                              HpDrainPerHourFraction=0.02, DrugsCure=True, DrugCureSeverity=0.35,
                              DrugCheckHours=2.0, NaturalRecoveryChancePerHour=0.03, MaxCases=64),
    "vanilla-plus": dict(Enabled=False, BiteChancePerHit=0.0, SeverityPerBite=0.0,
                         IncubationHours=0.0, HoursToDeath=0.0, EfficiencyPenalty=0.0,
                         HpDrainPerHourFraction=0.0, DrugsCure=False, DrugCureSeverity=0.0,
                         DrugCheckHours=0.0, NaturalRecoveryChancePerHour=0.0, MaxCases=0),
}

VETERANCY = {
    "complete": dict(Enabled=True, Rank1Kills=3, Rank2Kills=9, Rank3Kills=20,
                     DamageBonusPerRank=0.07, StressPerDamageFraction=45.0,
                     StressDecayPerHour=9.0, MaxStress=100.0, ShellShockAt=80.0,
                     ShellShockSeconds=10.0, StressDamagePenalty=0.35,
                     StressEfficiencyPenalty=0.20),
    "hardcore": dict(Enabled=True, Rank1Kills=4, Rank2Kills=12, Rank3Kills=26,
                     DamageBonusPerRank=0.08, StressPerDamageFraction=55.0,
                     StressDecayPerHour=7.0, MaxStress=100.0, ShellShockAt=70.0,
                     ShellShockSeconds=14.0, StressDamagePenalty=0.45,
                     StressEfficiencyPenalty=0.30),
    "performance-first": dict(Enabled=True, Rank1Kills=3, Rank2Kills=9, Rank3Kills=20,
                              DamageBonusPerRank=0.07, StressPerDamageFraction=45.0,
                              StressDecayPerHour=10.0, MaxStress=100.0, ShellShockAt=85.0,
                              ShellShockSeconds=8.0, StressDamagePenalty=0.30,
                              StressEfficiencyPenalty=0.15),
    "vanilla-plus": dict(Enabled=False, Rank1Kills=0, Rank2Kills=0, Rank3Kills=0,
                         DamageBonusPerRank=0.0, StressPerDamageFraction=0.0,
                         StressDecayPerHour=0.0, MaxStress=100.0, ShellShockAt=0.0,
                         ShellShockSeconds=0.0, StressDamagePenalty=0.0,
                         StressEfficiencyPenalty=0.0),
}

RATIONING = {
    "complete": dict(Enabled=True, CheckHours=2.0, DaysForFullRations=6.0,
                     DaysForHalfRations=3.0, HalfConsumption=0.65, QuarterConsumption=0.40,
                     HalfEfficiency=0.90, QuarterEfficiency=0.75, DailyFoodPerCitizen=1.0),
    "hardcore": dict(Enabled=True, CheckHours=2.0, DaysForFullRations=8.0,
                     DaysForHalfRations=4.0, HalfConsumption=0.60, QuarterConsumption=0.35,
                     HalfEfficiency=0.85, QuarterEfficiency=0.70, DailyFoodPerCitizen=1.0),
    "performance-first": dict(Enabled=True, CheckHours=3.0, DaysForFullRations=5.0,
                              DaysForHalfRations=2.5, HalfConsumption=0.70,
                              QuarterConsumption=0.50, HalfEfficiency=0.90,
                              QuarterEfficiency=0.80, DailyFoodPerCitizen=1.0),
    "vanilla-plus": dict(Enabled=False, CheckHours=0.0, DaysForFullRations=0.0,
                         DaysForHalfRations=0.0, HalfConsumption=1.0, QuarterConsumption=1.0,
                         HalfEfficiency=1.0, QuarterEfficiency=1.0, DailyFoodPerCitizen=1.0),
}

EVENTS = {
    "complete": dict(Enabled=True, MinDaysBetweenEvents=2, MaxDaysBetweenEvents=4, EventHour=9,
                     SupplyDropWeight=1.0, HerdSurgeWeight=1.2, OutbreakWeight=0.7,
                     ReprieveWeight=0.9, ColdSnapWeight=0.7,
                     SupplyFoodAmount=60.0, SupplyDrugsAmount=4.0, OutbreakVictims=2,
                     OutbreakSeverity=0.35, ColdSnapHours=12.0, ColdEfficiencyPenalty=0.12,
                     ColdConsumptionBonus=0.15, ReprieveHours=10, ReprieveAfterDefenceHours=2),
    "hardcore": dict(Enabled=True, MinDaysBetweenEvents=1, MaxDaysBetweenEvents=3, EventHour=8,
                     SupplyDropWeight=0.8, HerdSurgeWeight=1.6, OutbreakWeight=1.0,
                     ReprieveWeight=0.6, ColdSnapWeight=0.9,
                     SupplyFoodAmount=40.0, SupplyDrugsAmount=3.0, OutbreakVictims=3,
                     OutbreakSeverity=0.45, ColdSnapHours=18.0, ColdEfficiencyPenalty=0.18,
                     ColdConsumptionBonus=0.20, ReprieveHours=6, ReprieveAfterDefenceHours=1),
    "performance-first": dict(Enabled=True, MinDaysBetweenEvents=3, MaxDaysBetweenEvents=5,
                              EventHour=10, SupplyDropWeight=1.0, HerdSurgeWeight=1.0,
                              OutbreakWeight=0.6, ReprieveWeight=1.0, ColdSnapWeight=0.6,
                              SupplyFoodAmount=60.0, SupplyDrugsAmount=4.0, OutbreakVictims=2,
                              OutbreakSeverity=0.35, ColdSnapHours=12.0,
                              ColdEfficiencyPenalty=0.12, ColdConsumptionBonus=0.15,
                              ReprieveHours=10, ReprieveAfterDefenceHours=2),
    "vanilla-plus": dict(Enabled=False, MinDaysBetweenEvents=0, MaxDaysBetweenEvents=0,
                         EventHour=9, SupplyDropWeight=0.0, HerdSurgeWeight=0.0,
                         OutbreakWeight=0.0, ReprieveWeight=0.0, ColdSnapWeight=0.0,
                         SupplyFoodAmount=0.0, SupplyDrugsAmount=0.0, OutbreakVictims=0,
                         OutbreakSeverity=0.0, ColdSnapHours=0.0, ColdEfficiencyPenalty=0.0,
                         ColdConsumptionBonus=0.0, ReprieveHours=0, ReprieveAfterDefenceHours=0),
}

# Stage 14: territory pacification (cleared lairs -> security rating) and survivor
# specialisation (conduct -> role -> role bonus + squad synergy).
SECURITY = {
    "complete": dict(Enabled=True, PerLairCleared=0.18, SecurityCap=1.0, DecayPerDay=0.05,
                     RaidBreachPenalty=0.12, MaxAggroReduction=0.45, MaxEfficiencyBonus=0.12,
                     RaidCallOffChance=0.35, RaidCallOffCost=0.25),
    "hardcore": dict(Enabled=True, PerLairCleared=0.14, SecurityCap=1.0, DecayPerDay=0.09,
                     RaidBreachPenalty=0.18, MaxAggroReduction=0.35, MaxEfficiencyBonus=0.15,
                     RaidCallOffChance=0.25, RaidCallOffCost=0.35),
    "performance-first": dict(Enabled=True, PerLairCleared=0.18, SecurityCap=1.0, DecayPerDay=0.04,
                              RaidBreachPenalty=0.10, MaxAggroReduction=0.45,
                              MaxEfficiencyBonus=0.10, RaidCallOffChance=0.40,
                              RaidCallOffCost=0.20),
    "vanilla-plus": dict(Enabled=False, PerLairCleared=0.0, SecurityCap=1.0, DecayPerDay=0.0,
                         RaidBreachPenalty=0.0, MaxAggroReduction=0.0, MaxEfficiencyBonus=0.0,
                         RaidCallOffChance=0.0, RaidCallOffCost=0.0),
}

SPECIALIZATION = {
    "complete": dict(Enabled=True, KillsToSpecialise=5, HitsToAnchor=30, LongRangeBonus=0.22,
                     LongRangeMeters=20.0, CloseRangePenalty=0.10, CloseRangeMeters=8.0,
                     BreacherMeleeBonus=0.25, BreacherIncomingReduction=0.10,
                     AnchorIncomingReduction=0.18, SquadSynergyBonus=0.05,
                     SquadSynergyMaxRoles=3),
    "hardcore": dict(Enabled=True, KillsToSpecialise=7, HitsToAnchor=25, LongRangeBonus=0.28,
                     LongRangeMeters=22.0, CloseRangePenalty=0.15, CloseRangeMeters=8.0,
                     BreacherMeleeBonus=0.30, BreacherIncomingReduction=0.08,
                     AnchorIncomingReduction=0.22, SquadSynergyBonus=0.07,
                     SquadSynergyMaxRoles=3),
    "performance-first": dict(Enabled=True, KillsToSpecialise=5, HitsToAnchor=30,
                              LongRangeBonus=0.20, LongRangeMeters=20.0, CloseRangePenalty=0.10,
                              CloseRangeMeters=8.0, BreacherMeleeBonus=0.22,
                              BreacherIncomingReduction=0.10, AnchorIncomingReduction=0.16,
                              SquadSynergyBonus=0.04, SquadSynergyMaxRoles=3),
    "vanilla-plus": dict(Enabled=False, KillsToSpecialise=0, HitsToAnchor=0, LongRangeBonus=0.0,
                         LongRangeMeters=20.0, CloseRangePenalty=0.0, CloseRangeMeters=8.0,
                         BreacherMeleeBonus=0.0, BreacherIncomingReduction=0.0,
                         AnchorIncomingReduction=0.0, SquadSynergyBonus=0.0,
                         SquadSynergyMaxRoles=3),
}

# Stage 15: weather and supply. The vanilla weather model (temperature / clouds / rain / wind /
# seasons) is fully simulated but never reaches gameplay - even the weather panel prints
# "temperature affects production efficiency" with nothing applying it. These two sections turn
# the weather into work penalties, horde behaviour and a real fuel + spoilage sink.
WEATHER = {
    "complete": dict(Enabled=True, SampleSeconds=5.0, ColdTemperature=6.0, ColdSpan=20.0,
                     HeatTemperature=26.0, HeatSpan=10.0, ColdEfficiencyPenalty=0.20,
                     HeatEfficiencyPenalty=0.12, HeatingRelief=1.0, MinEfficiencyFactor=0.70,
                     ColdInfectionBonus=0.35, WetInfectionBonus=0.20, StormAggroReduction=0.30,
                     WindAggroBonus=0.18, MaxAggroBonus=0.20, MinAggroFactor=0.55,
                     BlizzardMisfire=True, MisfireChance=0.10, MinPrecipitation=1.0,
                     LightningPrecipitation=8.0, HeavyCloudsPercent=90.0, LogIntervalSeconds=600.0),
    "hardcore": dict(Enabled=True, SampleSeconds=5.0, ColdTemperature=8.0, ColdSpan=18.0,
                     HeatTemperature=24.0, HeatSpan=8.0, ColdEfficiencyPenalty=0.30,
                     HeatEfficiencyPenalty=0.18, HeatingRelief=0.85, MinEfficiencyFactor=0.60,
                     ColdInfectionBonus=0.50, WetInfectionBonus=0.30, StormAggroReduction=0.22,
                     WindAggroBonus=0.24, MaxAggroBonus=0.30, MinAggroFactor=0.65,
                     BlizzardMisfire=True, MisfireChance=0.18, MinPrecipitation=1.0,
                     LightningPrecipitation=8.0, HeavyCloudsPercent=90.0, LogIntervalSeconds=600.0),
    "performance-first": dict(Enabled=True, SampleSeconds=10.0, ColdTemperature=6.0,
                              ColdSpan=20.0, HeatTemperature=26.0, HeatSpan=10.0,
                              ColdEfficiencyPenalty=0.14, HeatEfficiencyPenalty=0.08,
                              HeatingRelief=1.0, MinEfficiencyFactor=0.78,
                              ColdInfectionBonus=0.28, WetInfectionBonus=0.15,
                              StormAggroReduction=0.30, WindAggroBonus=0.18,
                              MaxAggroBonus=0.20, MinAggroFactor=0.55,
                              BlizzardMisfire=False, MisfireChance=0.06, MinPrecipitation=1.0,
                              LightningPrecipitation=8.0, HeavyCloudsPercent=90.0,
                              LogIntervalSeconds=1800.0),
    "vanilla-plus": dict(Enabled=False, SampleSeconds=30.0, ColdTemperature=0.0, ColdSpan=1.0,
                         HeatTemperature=99.0, HeatSpan=1.0, ColdEfficiencyPenalty=0.0,
                         HeatEfficiencyPenalty=0.0, HeatingRelief=0.0, MinEfficiencyFactor=1.0,
                         ColdInfectionBonus=0.0, WetInfectionBonus=0.0, StormAggroReduction=0.0,
                         WindAggroBonus=0.0, MaxAggroBonus=0.0, MinAggroFactor=1.0,
                         BlizzardMisfire=False, MisfireChance=0.0, MinPrecipitation=1.0,
                         LightningPrecipitation=8.0, HeavyCloudsPercent=90.0,
                         LogIntervalSeconds=1800.0),
}

LOGISTICS = {
    "complete": dict(Enabled=True, CheckHours=1.0, HeatingStartTemperature=10.0,
                     HeatingFullColdTemperature=-12.0, FuelPerHour=0.45, WoodPerHour=1.10,
                     LowCoverageWarning=0.5, SpoilageStartTemperature=20.0,
                     SpoilagePerDegreePerDay=0.006, MaxSpoilagePerDay=0.06,
                     MinSpoilageAmount=0.05, LogIntervalSeconds=1800.0),
    "hardcore": dict(Enabled=True, CheckHours=1.0, HeatingStartTemperature=12.0,
                     HeatingFullColdTemperature=-14.0, FuelPerHour=0.70, WoodPerHour=1.70,
                     LowCoverageWarning=0.5, SpoilageStartTemperature=18.0,
                     SpoilagePerDegreePerDay=0.009, MaxSpoilagePerDay=0.09,
                     MinSpoilageAmount=0.05, LogIntervalSeconds=1800.0),
    "performance-first": dict(Enabled=True, CheckHours=2.0, HeatingStartTemperature=9.0,
                              HeatingFullColdTemperature=-10.0, FuelPerHour=0.40,
                              WoodPerHour=1.00, LowCoverageWarning=0.4,
                              SpoilageStartTemperature=21.0, SpoilagePerDegreePerDay=0.005,
                              MaxSpoilagePerDay=0.05, MinSpoilageAmount=0.05,
                              LogIntervalSeconds=3600.0),
    "vanilla-plus": dict(Enabled=False, CheckHours=1.0, HeatingStartTemperature=0.0,
                         HeatingFullColdTemperature=-1.0, FuelPerHour=0.0, WoodPerHour=0.0,
                         LowCoverageWarning=0.0, SpoilageStartTemperature=99.0,
                         SpoilagePerDegreePerDay=0.0, MaxSpoilagePerDay=0.0,
                         MinSpoilageAmount=1.0, LogIntervalSeconds=3600.0),
}

# Stage 19: world-map expedition risk/reward. Depth is measured from the real HQ in grid tiles;
# it raises horde chance/size and loot, bad weather slows the sweep and cuts the haul, and a
# completed sweep can wound or infect the squad. vanilla-plus disables the whole layer.
EXPEDITION = {
    "complete": dict(Enabled=True, TilesPerDepthStep=2.0, MaxDepthSteps=8.0,
                     DepthHordeChancePerStep=0.06, DepthHordeSizePerStep=0.15,
                     MaxHordeSizeBonus=1.5, BadWeatherHordeBonus=0.25,
                     DepthScavengePerStep=0.05, BadWeatherScavengePenalty=0.30,
                     PerExtraMemberSpeedup=0.06, MinScavengeScale=0.60, MaxScavengeScale=2.20,
                     DepthLootPerStep=0.10, MaxLootBonus=0.80, BadWeatherLootPenalty=0.20,
                     InjuryChanceBase=0.10, InjuryChancePerStep=0.02, InjuryHpFraction=0.15,
                     InfectionChanceOnInjury=0.05, VeteranInjuryReductionPerRank=0.04),
    "hardcore": dict(Enabled=True, TilesPerDepthStep=1.5, MaxDepthSteps=10.0,
                     DepthHordeChancePerStep=0.09, DepthHordeSizePerStep=0.20,
                     MaxHordeSizeBonus=2.0, BadWeatherHordeBonus=0.35,
                     DepthScavengePerStep=0.07, BadWeatherScavengePenalty=0.40,
                     PerExtraMemberSpeedup=0.05, MinScavengeScale=0.55, MaxScavengeScale=2.60,
                     DepthLootPerStep=0.12, MaxLootBonus=1.0, BadWeatherLootPenalty=0.30,
                     InjuryChanceBase=0.16, InjuryChancePerStep=0.03, InjuryHpFraction=0.20,
                     InfectionChanceOnInjury=0.08, VeteranInjuryReductionPerRank=0.04),
    "performance-first": dict(Enabled=True, TilesPerDepthStep=2.0, MaxDepthSteps=8.0,
                              DepthHordeChancePerStep=0.06, DepthHordeSizePerStep=0.15,
                              MaxHordeSizeBonus=1.5, BadWeatherHordeBonus=0.25,
                              DepthScavengePerStep=0.05, BadWeatherScavengePenalty=0.30,
                              PerExtraMemberSpeedup=0.06, MinScavengeScale=0.60,
                              MaxScavengeScale=2.20, DepthLootPerStep=0.10,
                              MaxLootBonus=0.80, BadWeatherLootPenalty=0.20,
                              InjuryChanceBase=0.08, InjuryChancePerStep=0.02,
                              InjuryHpFraction=0.12, InfectionChanceOnInjury=0.04,
                              VeteranInjuryReductionPerRank=0.04),
    "vanilla-plus": dict(Enabled=False, TilesPerDepthStep=2.0, MaxDepthSteps=8.0,
                         DepthHordeChancePerStep=0.0, DepthHordeSizePerStep=0.0,
                         MaxHordeSizeBonus=0.0, BadWeatherHordeBonus=0.0,
                         DepthScavengePerStep=0.0, BadWeatherScavengePenalty=0.0,
                         PerExtraMemberSpeedup=0.0, MinScavengeScale=1.0, MaxScavengeScale=1.0,
                         DepthLootPerStep=0.0, MaxLootBonus=0.0, BadWeatherLootPenalty=0.0,
                         InjuryChanceBase=0.0, InjuryChancePerStep=0.0, InjuryHpFraction=0.0,
                         InfectionChanceOnInjury=0.0, VeteranInjuryReductionPerRank=0.0),
}

# Stage 20: faction politics. Named citizens split into blocs; a demand trades real resources
# for loyalty; low loyalty strikes and soldiers may refuse to fire. vanilla-plus disables it.
# Stage 21: build freedom. Design limits (slope / spacing / depleted pit / the 95% bound) are
# safe to lift on every profile. Physical limits stay off: water has no walkable nodes, roads
# carry the road graph, overlapping colliders break enter/exit, and every one of those is a
# player-visible breakage rather than a difficulty knob.
BUILD = {
    "complete": dict(Enabled=True, IgnoreSlope=True, IgnoreMinDistance=True,
                     IgnoreResourceDepleted=True, RaiseMapBound=True,
                     IgnoreRoad=False, IgnoreWater=False, IgnoreDeepWater=False,
                     IgnoreInsideBuilding=False, IgnoreOverlap=False,
                     IgnoreWallObstacles=False),
    "hardcore": dict(Enabled=True, IgnoreSlope=True, IgnoreMinDistance=True,
                     IgnoreResourceDepleted=True, RaiseMapBound=True,
                     IgnoreRoad=False, IgnoreWater=False, IgnoreDeepWater=False,
                     IgnoreInsideBuilding=False, IgnoreOverlap=False,
                     IgnoreWallObstacles=False),
    "performance-first": dict(Enabled=True, IgnoreSlope=True, IgnoreMinDistance=True,
                              IgnoreResourceDepleted=True, RaiseMapBound=True,
                              IgnoreRoad=False, IgnoreWater=False, IgnoreDeepWater=False,
                              IgnoreInsideBuilding=False, IgnoreOverlap=False,
                              IgnoreWallObstacles=False),
    "vanilla-plus": dict(Enabled=False, IgnoreSlope=False, IgnoreMinDistance=False,
                         IgnoreResourceDepleted=False, RaiseMapBound=False,
                         IgnoreRoad=False, IgnoreWater=False, IgnoreDeepWater=False,
                         IgnoreInsideBuilding=False, IgnoreOverlap=False,
                         IgnoreWallObstacles=False),
}

# Stage 22: the decoy layer. A squad trades ammunition (and its own safety) for the ability
# to re-aim a swarm. vanilla-plus keeps vanilla's static-only defence.
DECOY = {
    "complete": dict(Enabled=True, RadiusMeters=260.0, DurationHours=6.0,
                     AmmoPerHour=8.0, CooldownHours=2.0),
    "hardcore": dict(Enabled=True, RadiusMeters=220.0, DurationHours=5.0,
                     AmmoPerHour=10.0, CooldownHours=3.0),
    "performance-first": dict(Enabled=True, RadiusMeters=260.0, DurationHours=6.0,
                              AmmoPerHour=8.0, CooldownHours=2.0),
    "vanilla-plus": dict(Enabled=False, RadiusMeters=0.0, DurationHours=0.0,
                         AmmoPerHour=0.0, CooldownHours=0.0),
}

# Stage 22: the load-speed layer. Structural cuts only - no bigger caches, no skipped
# downloads. The generator switches that change what the map looks like ride along in the
# loadspeed override group and only switch on in the performance profile.
LOADSPEED = {
    "complete": dict(Enabled=True, SkipIntro=True, ParallelDiskLoad=True,
                     FastCityPicker=True, CityPickerConcurrency=30),
    "hardcore": dict(Enabled=True, SkipIntro=True, ParallelDiskLoad=True,
                     FastCityPicker=True, CityPickerConcurrency=30),
    "performance-first": dict(Enabled=True, SkipIntro=True, ParallelDiskLoad=True,
                              FastCityPicker=True, CityPickerConcurrency=40),
    "vanilla-plus": dict(Enabled=False, SkipIntro=False, ParallelDiskLoad=False,
                         FastCityPicker=False, CityPickerConcurrency=0),
}

# Stage 25: time-spaced retries around the game's download funnel. The vanilla failover
# tries its servers back-to-back; a connection-reset burst defeats all of them at once
# (2026-11-15: CRASH - DOWNLOAD -> empty map). Wait a few seconds and try again.
DOWNLOADRETRY = {
    "complete": dict(Enabled=True, MaxAttempts=3, DelaySeconds=3.0),
    "hardcore": dict(Enabled=True, MaxAttempts=3, DelaySeconds=3.0),
    "performance-first": dict(Enabled=True, MaxAttempts=4, DelaySeconds=5.0),
    "vanilla-plus": dict(Enabled=False, MaxAttempts=1, DelaySeconds=3.0),
}

# Stage 26: soldiers garrisoned in tall buildings see farther (view radius), with a
# stronger night bonus - high ground is a tactical decision, not a free stat.
OVERWATCH = {
    "complete": dict(Enabled=True, SoldierDayBonus=0.25, SoldierNightBonus=0.5, MinHeightMeters=9.0, TowerReachBonus=0.2),
    "hardcore": dict(Enabled=True, SoldierDayBonus=0.25, SoldierNightBonus=0.6, MinHeightMeters=12.0, TowerReachBonus=0.3),
    "performance-first": dict(Enabled=True, SoldierDayBonus=0.25, SoldierNightBonus=0.5, MinHeightMeters=9.0, TowerReachBonus=0.2),
    "vanilla-plus": dict(Enabled=False, SoldierDayBonus=0.0, SoldierNightBonus=0.0, MinHeightMeters=9.0, TowerReachBonus=0.0),
}

# Stage 28: vendor saturation pricing - goods the trader is stocked with buy less,
# goods they lack buy a premium. Tier mapping stays the game's own.
TRADE = {
    "complete": dict(Enabled=True, SaturationPenalty=0.5, UnstockedPremium=0.25),
    "hardcore": dict(Enabled=True, SaturationPenalty=0.7, UnstockedPremium=0.35),
    "performance-first": dict(Enabled=True, SaturationPenalty=0.5, UnstockedPremium=0.25),
    "vanilla-plus": dict(Enabled=False, SaturationPenalty=0.0, UnstockedPremium=0.0),
}

# Stage 30: night disturbances + daily chores. Both layers are plain-language content:
# no new window, no story graph, no technical vocabulary on screen.
DISTURBANCE = {
    "complete": dict(Enabled=True, MinDaysBetween=1, MaxDaysBetween=2, TriggerHour=6,
                     EffectHours=12.0, SlowWorkPenalty=0.10, ExtraFoodBurn=0.12,
                     BiggerHordeBonus=0.15, AnswerDays=1),
    "hardcore": dict(Enabled=True, MinDaysBetween=1, MaxDaysBetween=1, TriggerHour=6,
                     EffectHours=16.0, SlowWorkPenalty=0.15, ExtraFoodBurn=0.18,
                     BiggerHordeBonus=0.22, AnswerDays=1),
    "performance-first": dict(Enabled=True, MinDaysBetween=2, MaxDaysBetween=3, TriggerHour=6,
                     EffectHours=10.0, SlowWorkPenalty=0.08, ExtraFoodBurn=0.10,
                     BiggerHordeBonus=0.12, AnswerDays=2),
    "vanilla-plus": dict(Enabled=False, MinDaysBetween=2, MaxDaysBetween=3, TriggerHour=6,
                     EffectHours=12.0, SlowWorkPenalty=0.10, ExtraFoodBurn=0.12,
                     BiggerHordeBonus=0.15, AnswerDays=1),
}

# Stage 31: peer-to-peer multiplayer (same map, two colonies). Ships disabled
# everywhere - hosting or joining is an explicit player act at runtime.
# The runtime default is Enabled = true (MultiplayerSection), so the playable profiles
# must ship true as well - a generated config that says false would hide the menu entry
# on a fresh install and the feature would be unreachable. vanilla-plus is the opt-out
# profile and keeps it off.
LOBBY_URL = "http://host.noblehost.cc:30811,http://de3.nodaroo.fun:28068"
MULTIPLAYER = {
    "complete": dict(Enabled=True, Port=7777, HostIp="127.0.0.1",
                     PlayerName="", RoomName="", LobbyEnabled=True, LobbyUrl=LOBBY_URL,
                     CommandedFraction="Bandits", TideStep=0.25),
    "hardcore": dict(Enabled=True, Port=7777, HostIp="127.0.0.1",
                     PlayerName="", RoomName="", LobbyEnabled=True, LobbyUrl=LOBBY_URL,
                     CommandedFraction="Bandits", TideStep=0.25),
    "performance-first": dict(Enabled=True, Port=7777, HostIp="127.0.0.1",
                     PlayerName="", RoomName="", LobbyEnabled=True, LobbyUrl=LOBBY_URL,
                     CommandedFraction="Bandits", TideStep=0.25),
    "vanilla-plus": dict(Enabled=False, Port=7777, HostIp="127.0.0.1",
                     PlayerName="", RoomName="", LobbyEnabled=True, LobbyUrl=LOBBY_URL,
                     CommandedFraction="Bandits", TideStep=0.25),
}

CONTRACTS = {
    "complete": dict(Enabled=True, DaysBetween=3, DueDays=3, FoodTarget=120.0,
                     AmmoTarget=90.0, WoodTarget=80.0, LairsTarget=4,
                     NightsTarget=3, RewardAmount=30.0),
    "hardcore": dict(Enabled=True, DaysBetween=2, DueDays=2, FoodTarget=160.0,
                     AmmoTarget=120.0, WoodTarget=110.0, LairsTarget=6,
                     NightsTarget=4, RewardAmount=40.0),
    "performance-first": dict(Enabled=True, DaysBetween=4, DueDays=4, FoodTarget=90.0,
                     AmmoTarget=70.0, WoodTarget=60.0, LairsTarget=3,
                     NightsTarget=2, RewardAmount=25.0),
    "vanilla-plus": dict(Enabled=False, DaysBetween=3, DueDays=3, FoodTarget=120.0,
                     AmmoTarget=90.0, WoodTarget=80.0, LairsTarget=4,
                     NightsTarget=3, RewardAmount=30.0),
}

FACTION = {
    "complete": dict(Enabled=True, InitialLoyalty=0.60, DaysBetweenDemands=8, DemandExpiryDays=3,
                     ConcedeGain=0.15, RefuseLoss=0.12, SuppressLoss=0.25,
                     SuppressComplianceDays=5, RecoveryPerDay=0.01,
                     StrikeThreshold=0.30, StrikeEfficiency=0.70,
                     HighLoyaltyThreshold=0.80, HighLoyaltyBonus=0.05,
                     SoldierRefusalChance=0.35, OldTimerAge=45,
                     WorkerFoodCost=15.0, SoldierAmmoCost=25.0, OldTimerFuelCost=12.0),
    "hardcore": dict(Enabled=True, InitialLoyalty=0.55, DaysBetweenDemands=6, DemandExpiryDays=2,
                     ConcedeGain=0.12, RefuseLoss=0.16, SuppressLoss=0.30,
                     SuppressComplianceDays=4, RecoveryPerDay=0.008,
                     StrikeThreshold=0.35, StrikeEfficiency=0.60,
                     HighLoyaltyThreshold=0.85, HighLoyaltyBonus=0.04,
                     SoldierRefusalChance=0.45, OldTimerAge=45,
                     WorkerFoodCost=20.0, SoldierAmmoCost=30.0, OldTimerFuelCost=16.0),
    "performance-first": dict(Enabled=True, InitialLoyalty=0.60, DaysBetweenDemands=10,
                              DemandExpiryDays=4, ConcedeGain=0.15, RefuseLoss=0.10,
                              SuppressLoss=0.22, SuppressComplianceDays=6, RecoveryPerDay=0.012,
                              StrikeThreshold=0.28, StrikeEfficiency=0.75,
                              HighLoyaltyThreshold=0.80, HighLoyaltyBonus=0.05,
                              SoldierRefusalChance=0.30, OldTimerAge=45,
                              WorkerFoodCost=15.0, SoldierAmmoCost=25.0, OldTimerFuelCost=12.0),
    "vanilla-plus": dict(Enabled=False, InitialLoyalty=0.60, DaysBetweenDemands=8,
                         DemandExpiryDays=3, ConcedeGain=0.0, RefuseLoss=0.0, SuppressLoss=0.0,
                         SuppressComplianceDays=0, RecoveryPerDay=0.0,
                         StrikeThreshold=0.0, StrikeEfficiency=1.0,
                         HighLoyaltyThreshold=1.0, HighLoyaltyBonus=0.0,
                         SoldierRefusalChance=0.0, OldTimerAge=45,
                         WorkerFoodCost=0.0, SoldierAmmoCost=0.0, OldTimerFuelCost=0.0),
}

# Every combat hook must exist in the decompiled corpus, otherwise the patch silently no-ops.
COMBAT_TARGETS = [
    ("CharacterFightHandler.cs", "GetDamage", "aimed shots"),
    ("Health.cs", "SubtractHp", "bleeding / suppression"),
    ("FightSimulator.cs", "Attack", "suppression skips the tick"),
    ("CharacterFightHandler.cs", "CanAttackThisFrame", "reload gate"),
    ("CharacterFightHandler.cs", "TryRemoveAmmo", "shot counting"),
    ("Character.cs", "ReceiveDamage", "last stand"),
    ("SwarmSpawner.cs", "GetAggroPoints", "horde escalation"),
]

# Colony systems (Stage 13). Same rule: every hook must exist in the decompiled corpus.
SYSTEM_TARGETS = [
    ("CharacterFightHandler.cs", "TryRemoveAmmo", "noise: every attack is heard"),
    ("SwarmSpawner.cs", "GetAggroPoints", "noise: heat scales the next wave"),
    ("CharacterFightHandler.cs", "GetDamage", "bite roll + veteran damage"),
    ("Character.cs", "WorkerEfficiencyModifier", "fever / stress / rations slow work"),
    ("CharacterFightHandler.cs", "OnSuccessfulAttack", "kill credit"),
    ("Character.cs", "ReceiveDamage", "wound stress"),
    ("CharacterFightHandler.cs", "CanAttackThisFrame", "shell shock"),
    ("LawsController.cs", "GetConsumptionModifier", "rationing + cold snap"),
    ("SwarmSpawner.cs", "OnHourChanged", "event director clock"),
    ("SwarmSpawner.cs", "OnSwarmDestroyed", "reprieve after a repelled horde"),
    ("MoodController.cs", "GetCurrentWorkersEfficiencyModifier", "cold snap / security rating"),
    ("HideoutsController.cs", "OnHideoutClearedOut", "territory: cleared lairs raise security"),
    ("HideoutsController.cs", "GetAllClearedHideoutsCount", "security seeded from a loaded save"),
    ("WeatherController.cs", "Update", "weather: sample the live weather model for gameplay"),
    ("StockroomsController.cs", "GetResourceQuantity", "logistics: stockroom capture + fuel burn"),
]

# Stage 19: the expedition layer must hook the real world-map loop, not a parallel copy.
EXPEDITION_TARGETS = [
    ("ExpeditionHordeSpawner.cs", "OnSquadEnterTile", "entering a tile is the risk hook"),
    ("ExpeditionConfig.cs", "SpawnHorde", "depth adds an extra horde roll"),
    ("ExpeditionConfig.cs", "GetRandomHordeMembersCount", "depth/weather scale horde size"),
    ("ExpeditionTilerTile.cs", "GetScavengeWorkVolume", "depth/weather/squad size scale sweep time"),
    ("ExpeditionTilerTile.cs", "OnScavengeFinished", "a completed sweep can wound or infect"),
    ("ExpeditionTilerTile.cs", "AddResourceWithIcon", "depth scales the haul"),
]

# Stage 21: build freedom must override the real placement validators, not add a second one.
BUILD_TARGETS = [
    ("ValidatableStructure.cs", "IsInValidPosition", "slope / spacing / depleted resource"),
    ("MapObjectValidator.cs", "IsInValidPosition", "overlap / water / inside building"),
    ("MapObjectValidator.cs", "IsInMapBound", "Bound is RawBound * 0.95 - the outer ring"),
    ("CustomBuildingData.cs", "TestIsValid", "hand-drawn building shape"),
    ("WallConstructor.cs", "IsValid", "a wall run clipping a building"),
]

# Stage 22: the decoy must steer the real target machinery, not spawn a parallel horde.
DECOY_TARGETS = [
    ("Swarm.cs", "Add", "a horde member joins and vanilla aims it at the HQ"),
    ("Swarm.cs", "StartAttackingHq", "the periodic re-target that would overwrite a decoy"),
    ("TargetHandler.cs", "SetTarget", "the real aim switch, three-argument signature"),
]

# Stage 22: load speed must cut real waits, not add a cache.
LOADSPEED_TARGETS = [
    ("LoadingScreenCanvas.cs", "PlayIntro", "the intro video's fixed play time"),
    ("MapData.cs", "LoadFromFile", "per-tile sequential disk reads in the foreach"),
    ("TilesGraphicManager.cs", "Download", "the fixed 10 s wait each map tile pays"),
    ("TilesStatsManager.cs", "Download", "1 s x tile-count before the info panel renders"),
    ("MaxServerRequestsValidator.cs", "Validate", "cuts every server to MaxRequests = 1"),
]

DOWNLOADRETRY_TARGETS = [
    ("RequestsDispatcher.cs", "GetResponse", "the single funnel every server download goes through"),
]

OVERWATCH_TARGETS = [
    ("CharactersConfig.cs", "CalculateViewRange", "the fog-of-war radius formula with the per-height structure bonus"),
]

TRADE_TARGETS = [
    ("TradeHelper.cs", "GetAttractiveness", "the offer-value funnel feeding VendorConfig.GetOfferType"),
]

# Stage 20: faction politics must read real colony state, not a parallel citizen model.
FACTION_TARGETS = [
    ("Character.cs", "WorkerEfficiencyModifier", "a striking bloc works slower"),
    ("CharacterFightHandler.cs", "CanAttackThisFrame", "a disloyal soldier refuses to fire"),
    ("CharacterInfo.cs", "Name", "named citizens"),
    ("CharacterInfo.cs", "Age", "old-timer bloc"),
]


def load_fields():
    return json.loads((IDX / "config-fields.json").read_text(encoding="utf-8"))


def validate(fields):
    errors = []
    for group, typ, fld, mode, val, note in OVERRIDES:
        cls = fields.get(typ)
        if cls is None:
            errors.append("missing config type: " + typ)
            continue
        # "collection[].member" addresses a nested field; both halves must be real members
        # of the config class in the decompiled corpus. The runtime engine walks the
        # collection and writes back value-type elements. See ConfigOverrideEngine.
        names = fld.split("[].") if "[]." in fld else [fld]
        if len(names) != 1 and len(names) != 2:
            errors.append("malformed field path: " + typ + "." + fld)
            continue
        known = {f["name"] for f in cls["fields"]}
        for name in names:
            if name not in known:
                errors.append("missing field: " + typ + "." + fld + " (part: " + name + ")")
    for group, enabled, pid, typ, method, kind, mult, add, rf, interval, note in PATCHES:
        short = typ.split(".")[-1]
        candidates = list(DEC.rglob(short + ".cs"))
        if not any(re.search(r"\b" + re.escape(method) + r"\s*\(", p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in candidates):
            errors.append("missing patch target: " + typ + "." + method)
    for typ, method, interval, priority, note in FRAME_SKIPS:
        short = typ.split(".")[-1]
        candidates = list(DEC.rglob(short + ".cs"))
        if not any(re.search(r"\b" + re.escape(method) + r"\s*\(", p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in candidates):
            errors.append("missing frame-skip target: " + typ + "." + method)
        if interval < 2 or not (0 <= priority <= 2):
            errors.append("invalid frame-skip rule: " + typ + "." + method)

    # The two non-throttle CPU knobs must point at real code, otherwise they are placebo.
    ufp = list(DEC.rglob("UpdateFrameProvider.cs"))
    if not any("MaxFrames" in p.read_text(encoding="utf-8-sig", errors="replace") for p in ufp):
        errors.append("missing official unit-divider field: UpdateFrameProvider.MaxFrames")
    movement = list(DEC.rglob("Movement.cs"))
    if not any(re.search(r"\bvoid Repath\s*\(", p.read_text(encoding="utf-8-sig", errors="replace"))
               for p in movement):
        errors.append("missing repath debounce target: Movement.Repath")
    for filename, method, purpose in SOLAR_TERM_TARGETS:
        files = list(DEC.rglob(filename))
        if not any(re.search(r"\b" + re.escape(method) + r"\s*[(\{]",
                             p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in files):
            errors.append("missing solar-term target: " + filename + "." + method)
    spawner = list(DEC.rglob("SwarmSpawner.cs"))
    for method in ("OnHourChanged", "SpawnSwarm"):
        if not any(re.search(r"\b" + re.escape(method) + r"\s*\(", p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in spawner):
            errors.append("missing gameplay hook: Gameplay.Units.Spawning.SwarmSpawner." + method)
    for filename, method, purpose in COMBAT_TARGETS:
        files = list(DEC.rglob(filename))
        if not files:
            errors.append("missing combat target file: " + filename + " (" + purpose + ")")
            continue
        if not any(re.search(r"\b" + re.escape(method) + r"\s*\(",
                             p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in files):
            errors.append("missing combat hook: " + filename + "." + method + " (" + purpose + ")")
    for filename, method, purpose in SYSTEM_TARGETS:
        files = list(DEC.rglob(filename))
        if not files:
            errors.append("missing system target file: " + filename + " (" + purpose + ")")
            continue
        # Some targets are properties (WorkerEfficiencyModifier), so accept name + word boundary.
        if not any(re.search(r"\b" + re.escape(method) + r"\b",
                             p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in files):
            errors.append("missing system hook: " + filename + "." + method + " (" + purpose + ")")
    for filename, method, purpose in EXPEDITION_TARGETS:
        files = list(DEC.rglob(filename))
        if not files:
            errors.append("missing expedition target file: " + filename + " (" + purpose + ")")
            continue
        if not any(re.search(r"\b" + re.escape(method) + r"\s*\(",
                             p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in files):
            errors.append("missing expedition hook: " + filename + "." + method + " (" + purpose + ")")
    for filename, method, purpose in FACTION_TARGETS:
        files = list(DEC.rglob(filename))
        if not files:
            errors.append("missing faction target file: " + filename + " (" + purpose + ")")
            continue
        if not any(re.search(r"\b" + re.escape(method) + r"\b",
                             p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in files):
            errors.append("missing faction hook: " + filename + "." + method + " (" + purpose + ")")
    for filename, method, purpose in BUILD_TARGETS:
        files = list(DEC.rglob(filename))
        if not files:
            errors.append("missing build target file: " + filename + " (" + purpose + ")")
            continue
        if not any(re.search(r"\b" + re.escape(method) + r"\s*\(",
                             p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in files):
            errors.append("missing build hook: " + filename + "." + method + " (" + purpose + ")")
    for filename, method, purpose in DECOY_TARGETS:
        files = list(DEC.rglob(filename))
        if not files:
            errors.append("missing decoy target file: " + filename + " (" + purpose + ")")
            continue
        if not any(re.search(r"\b" + re.escape(method) + r"\s*\(",
                             p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in files):
            errors.append("missing decoy hook: " + filename + "." + method + " (" + purpose + ")")
    for filename, method, purpose in LOADSPEED_TARGETS:
        files = list(DEC.rglob(filename))
        if not files:
            errors.append("missing load-speed target file: " + filename + " (" + purpose + ")")
            continue
        if not any(re.search(r"\b" + re.escape(method) + r"\s*\(",
                             p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in files):
            errors.append("missing load-speed hook: " + filename + "." + method + " (" + purpose + ")")
    for filename, method, purpose in DOWNLOADRETRY_TARGETS:
        files = list(DEC.rglob(filename))
        if not files:
            errors.append("missing download-retry target file: " + filename + " (" + purpose + ")")
            continue
        if not any(re.search(r"\b" + re.escape(method) + r"\s*\(",
                             p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in files):
            errors.append("missing download-retry hook: " + filename + "." + method + " (" + purpose + ")")
    for filename, method, purpose in OVERWATCH_TARGETS:
        files = list(DEC.rglob(filename))
        if not files:
            errors.append("missing overwatch target file: " + filename + " (" + purpose + ")")
            continue
        if not any(re.search(r"\b" + re.escape(method) + r"\s*\(",
                             p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in files):
            errors.append("missing overwatch hook: " + filename + "." + method + " (" + purpose + ")")

    for filename, method, purpose in TRADE_TARGETS:
        files = list(DEC.rglob(filename))
        if not files:
            errors.append("missing trade target file: " + filename + " (" + purpose + ")")
            continue
        if not any(re.search(r"\b" + re.escape(method) + r"\s*\(",
                             p.read_text(encoding="utf-8-sig", errors="replace"))
                   for p in files):
            errors.append("missing trade hook: " + filename + "." + method + " (" + purpose + ")")
    return errors


def overrides_for(profile):
    result = []
    for group, typ, fld, mode, val, note in OVERRIDES:
        enabled = True
        factor = val
        if profile == "performance-first":
            enabled = group == "performance"
        elif profile == "vanilla-plus":
            enabled = group == "gameplay" and fld in (
                "maxAreaWorkDiameter", "tileMaxVolume", "researchBonuses[].researchBonusValue")
        elif profile == "hardcore" and group == "realism" and mode == "multiply":
            factor = 1 + (val - 1) * 1.8
        if typ.endswith("SwarmConfig") and fld == "RefreshRateGts":
            enabled = False  # risky, opt-in only
        if group == "loadspeed":
            # Only the per-frame budget knobs apply outside the performance profile;
            # generator switches change what the map looks like, that stays opt-in.
            if profile == "performance-first":
                enabled = True
            elif profile == "vanilla-plus":
                enabled = False   # vanilla-plus keeps the vanilla look and flow
            else:
                enabled = "MapEssentials" not in typ
        ov = {
            "Group": group,
            "Enabled": enabled,
            "Type": typ,
            "Field": fld,
            "Mode": mode,
            "Factor": round(factor, 4) if isinstance(factor, float) else 1.0,
            "Delta": 0.0,
            "Value": None,
            "Note": note,
        }
        if mode == "set":
            ov["Value"] = val
            ov["Factor"] = 1.0
        result.append(ov)
    return result


def patches_for(profile):
    result = []
    for group, enabled, pid, typ, method, kind, mult, add, rf, interval, note in PATCHES:
        if profile == "performance-first":
            enabled = group == "performance" and enabled
        elif profile == "vanilla-plus":
            enabled = False
        result.append({
            "Group": group, "Enabled": enabled, "Id": pid, "Type": typ, "Method": method,
            "Kind": kind, "Multiplier": mult, "Add": add, "ResultField": rf,
            "MinIntervalMs": interval,
        })
    return result


def make_config(profile):
    # NPC behaviour is an explicit opt-in layer. vanilla-plus must not change
    # the game's targeting, horde appetite, or worker flee rules by omission.
    npc_ai = {
        "Enabled": profile != "vanilla-plus",
        "ReturnFire": profile != "performance-first",
        "ReturnFireDistanceTolerance": 0.15,
        "FinishWounded": profile != "vanilla-plus",
        "WoundedAppetiteBonus": 0.60,
        "WoundedFullHealthThreshold": 0.95,
        "ThreatGradedFlee": profile != "vanilla-plus",
        "CloseThreatRadiusFactor": 3.0,
    }
    return {
        "Enabled": True,
        "Profile": profile,
        "VerboseLog": False,
        "ReapplyIntervalSeconds": 0,
        "ConfigOverrides": overrides_for(profile),
        "HarmonyPatches": patches_for(profile),
        "Gameplay": GAMEPLAY_MECHANICS[profile],
        "Combat": COMBAT[profile],
        "Noise": NOISE[profile],
        "Infection": INFECTION[profile],
        "Veterancy": VETERANCY[profile],
        "Rationing": RATIONING[profile],
        "Events": EVENTS[profile],
        "Security": SECURITY[profile],
        "Specialization": SPECIALIZATION[profile],
        "Weather": WEATHER[profile],
        "Logistics": LOGISTICS[profile],
        "Expedition": EXPEDITION[profile],
        "Faction": FACTION[profile],
        "Build": BUILD[profile],
        "Decoy": DECOY[profile],
        "NpcAi": npc_ai,
        "LoadSpeed": LOADSPEED[profile],
        "DownloadRetry": DOWNLOADRETRY[profile],
        "Overwatch": OVERWATCH[profile],
        "Trade": TRADE[profile],
        "Disturbance": DISTURBANCE[profile],
        "Contracts": CONTRACTS[profile],
        "Multiplayer": MULTIPLAYER[profile],
        # 运行时遥测：只收脱敏后的诊断事件。玩家可在这里关掉，
        # 关掉后仍写本地 IFZ.Telemetry.jsonl，方便现场取证。
        "Telemetry": {
            "Enabled": True,
            "Endpoint": "",
        },
        "Performance": {
            "Enabled": True,
            "TargetFrameRate": 60,
            "VSyncCount": 0,
            "LodBias": 0.85,
            "MaximumLODLevel": 0,
            "ShadowDistance": 60.0,
            "AntiAliasing": 0,
            "UseGameFpsHandler": True,
            "DisableHeavyPostProcessing": profile == "performance-first",
            "HeavyComponentRescanSeconds": PERFORMANCE_TUNING[profile]["Rescan"],
            "CharacterUpdateDivider": PERFORMANCE_TUNING[profile]["Divider"],
            "MinRepathIntervalGts": PERFORMANCE_TUNING[profile]["MinRepath"],
            "AdaptiveFrameBudget": PERFORMANCE_TUNING[profile]["Adaptive"],
            "BudgetTargetMs": 16.7,
            "BudgetMaxScale": PERFORMANCE_TUNING[profile]["MaxScale"],
            "BudgetAdjustFrames": 30,
            "DisableComponents": [
                "VolumetricFogAndMist.VolumetricFog",
                "BeautifyEffect.Beautify",
                "DynamicFogAndMist.DynamicFogOfWar",
            ],
            "FrameSkips": [] if profile == "vanilla-plus" else [
                {"Type": t, "Method": m, "Interval": i, "Priority": p, "Note": n}
                for t, m, i, p, n in FRAME_SKIPS
            ],
        },
        "SolarTerms": {
            "Enabled": profile != "vanilla-plus",
            "FrostTemperatureC": 2.0,
            # hardcore makes a cold snap genuinely dangerous; performance-first is gentler.
            "MaxFrostPenalty": 0.80 if profile == "hardcore" else 0.60,
            "GreenhouseImmune": True,
            "CropResourceIds": ["res_grain", "res_vegetables"],
            # 0.26.10 winter/drought notifications read the same efficiency; keep them vanilla.
            "AffectNativeFarmAlerts": False,
        },
        "Hud": {
            "Enabled": profile != "vanilla-plus",
            "ShowSolarTerm": True,
            "ShowModStatus": True,
            "ScreenX": 12.0,
            "ScreenY": 12.0,
            "Width": 430.0,
            "Height": 56.0,
            "FontName": "Microsoft YaHei",
            "FontSize": 15,
            # Copied by install.py into <game>/IFZ.ModPack/assets; loaded as a runtime Sprite.
            "IconPng": "" if profile == "vanilla-plus" else "solar-term.png",
        },
        # 自动更新。只在主菜单问一次 GitHub Releases；下载与替换都在后台，
        # 玩家退出游戏时才换 DLL。关掉它就是完全不联网查版本。
        "Update": {
            "Enabled": True,
            "Repo": "ruoxinzhi/ifz-modpack",
            "DelaySeconds": 6.0,
        },
    }


def strip_trailing_commas(text):
    """Remove JSON trailing commas without touching commas inside string literals.

    29 of the shipped biome files end arrays/objects with a comma; a blind regex would
    corrupt any string containing ',}' so this walks the text with quote awareness. F-004.
    """
    out = []
    in_string = False
    escaped = False
    i = 0
    n = len(text)
    while i < n:
        ch = text[i]
        if in_string:
            out.append(ch)
            if escaped:
                escaped = False
            elif ch == "\\":
                escaped = True
            elif ch == '"':
                in_string = False
            i += 1
            continue
        if ch == '"':
            in_string = True
            out.append(ch)
            i += 1
            continue
        if ch == ",":
            j = i + 1
            while j < n and text[j].isspace():
                j += 1
            if j < n and text[j] in "}]":
                i += 1  # drop this comma
                continue
        out.append(ch)
        i += 1
    return "".join(out)


def build_biome_overlay(factor, out_rel):
    """Reduce vegetation density in every shipped biome (real, immediately effective)."""
    out_dir = MOD / "data" / out_rel
    out_dir.mkdir(parents=True, exist_ok=True)
    sources = sorted(BIOMES_SRC.glob("*.json"))
    rows = []
    repaired = []
    skipped = []
    unchanged = []
    for src in sources:
        try:
            text = src.read_text(encoding="utf-8-sig")
            try:
                data = json.loads(text)
            except ValueError as first:
                try:
                    data = json.loads(strip_trailing_commas(text))
                except ValueError:
                    skipped.append({"file": src.name, "error": str(first)})
                    continue
                repaired.append(src.name)
        except OSError as e:
            skipped.append({"file": src.name, "error": str(e)})
            continue
        changed = []
        for key in ("treesDensity", "grassDensityModifier"):
            if isinstance(data.get(key), (int, float)) and not isinstance(data.get(key), bool):
                data[key] = round(data[key] * factor, 6)
                changed.append(key)
        if not changed:
            unchanged.append(src.name)
            continue
        (out_dir / src.name).write_text(
            json.dumps(data, indent=2, ensure_ascii=False), encoding="utf-8")
        rows.append({"file": out_rel + "/" + src.name, "changed": changed})

    # Drop stale outputs from earlier generator runs (e.g. a biome renamed by a game update).
    wanted = {src.name for src in sources if any(r["file"].endswith("/" + src.name) for r in rows)}
    for old in out_dir.glob("*.json"):
        if old.name not in wanted:
            old.unlink()
    return rows, {
        "source_files": len(sources),
        "repaired": repaired,
        "skipped": skipped,
        "unchanged": unchanged,
    }


def main():
    fields = load_fields()
    errors = validate(fields)
    report = {
        "config_classes": len(fields),
        "config_fields": sum(len(v["fields"]) for v in fields.values()),
        "override_rules": len(OVERRIDES),
        "patch_rules": len(PATCHES),
        "frame_skip_rules": len(FRAME_SKIPS),
        "gameplay_mechanic_profiles": sorted(GAMEPLAY_MECHANICS),
        "combat_hook_targets": [t[1] for t in COMBAT_TARGETS],
        "combat_profiles": sorted(COMBAT),
        "system_hook_targets": [t[1] for t in SYSTEM_TARGETS],
        "system_profiles": sorted(NOISE),
        "expedition_hook_targets": [t[1] for t in EXPEDITION_TARGETS],
        "expedition_profiles": sorted(EXPEDITION),
        "faction_hook_targets": [t[1] for t in FACTION_TARGETS],
        "faction_profiles": sorted(FACTION),
        "security_profiles": sorted(SECURITY),
        "specialisation_profiles": sorted(SPECIALIZATION),
        "validation_errors": errors,
    }
    (IDX / "preset-validation.json").write_text(
        json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    if errors:
        print("VALIDATION FAILED:")
        for e in errors:
            print("  -", e)
        raise SystemExit(1)
    print("validation OK:", report["override_rules"], "overrides,",
          report["patch_rules"], "patches against", report["config_fields"], "real fields")

    cfg_dir = MOD / "config"
    cfg_dir.mkdir(parents=True, exist_ok=True)
    (cfg_dir / "profiles").mkdir(parents=True, exist_ok=True)
    (cfg_dir / "modpack.json").write_text(
        json.dumps(make_config("complete"), indent=2, ensure_ascii=False), encoding="utf-8")
    for name in ("hardcore", "performance-first", "vanilla-plus"):
        (cfg_dir / "profiles" / (name + ".json")).write_text(
            json.dumps(make_config(name), indent=2, ensure_ascii=False), encoding="utf-8")

    balanced, bal_stats = build_biome_overlay(0.85, "Biomes")
    aggressive, agg_stats = build_biome_overlay(0.70, "Biomes-aggressive")
    skipped = len(bal_stats["skipped"]) + len(agg_stats["skipped"])
    (MOD / "data" / "manifest.json").write_text(json.dumps({
        "purpose": "StreamingAssets overlay - plain JSON, applied by the installer",
        "source_files": bal_stats["source_files"],
        "skipped": skipped,
        "balanced": {"dir": "Biomes", "rule": "treesDensity/grassDensityModifier * 0.85", "files": len(balanced)},
        "aggressive": {"dir": "Biomes-aggressive", "rule": "treesDensity/grassDensityModifier * 0.70", "files": len(aggressive)},
        "parse_repairs": {"balanced": bal_stats["repaired"], "aggressive": agg_stats["repaired"]},
        "parse_failures": {"balanced": bal_stats["skipped"], "aggressive": agg_stats["skipped"]},
        "no_density_fields": {"balanced": bal_stats["unchanged"]},
        "versions": {"balanced": balanced, "aggressive": aggressive},
    }, indent=2, ensure_ascii=False), encoding="utf-8")
    print("profiles: complete + 3; biome overlays:", len(balanced), "balanced /", len(aggressive),
          "aggressive; parse repairs:", len(bal_stats["repaired"]), "; skipped:", skipped)
    if skipped:
        print("WARNING: unparseable biome files were skipped:", skipped)


if __name__ == "__main__":
    main()
