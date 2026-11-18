# MAP-2 — 只读 surface map（mapper 产出；不含判断 / finding / 严重程度）

Repo root（下文相对路径均以此为准）：C:/Users/Administrator/WorkBuddy/2026-11-10-20-39-38/ifz-mod-dev
Survey command: `python surface_map.py <root> --budget 150`
结果：files=6188, code_lines=613020, code_files=5182, docs=29, data=600；语言 csharp 5157/605632、python 14/4060、c 9/1575、powershell 2/1753。
test surface：4 个测试文件 / 0 个被 surface_map 识别的 case（RuntimeHarness.cs、run_regression.py、test_net_setup.py、UnityStubs.cs），source 5178 → 0%。git churn 不可用（非 git repo）。

## ENTRY POINTS（真实入口与注册面）
自研入口：
- BepInEx/运行时引导：`modpack/src/ModPack.cs:16-32` `ModPackBootstrap.Init()`（`RuntimeInitializeOnLoadMethod(AfterSceneLoad)`）→ 建 `GameObject("IFZ.ModPack.Runner")` + `AddComponent<ModPackRunner>`；`:35-39` `ModPackBootstrap.Reload()`（调试控制台/菜单 WriteConfig 调用）；`ModPackRunner.Boot():478`（协程，等待 Configs 就绪后 `ApplyAll()`）。
- 每帧唯一泵：`modpack/src/ModPack.cs:359-394` `Update()` → `SafeTick` ×14（perf/combat/noise/infection/veterancy/rationing/security/weather/logistics/faction/disturbance/contracts/decoy/net/hud/solarterm）。
- 全层装配：`modpack/src/ModPack.cs:527-596` `ApplyAll()`（ConfigOverrideEngine + 24 个 xxxPatches.Apply + NativePanelInject + MenuInject + NetPatches + PerformanceEngine/Hooks + SolarTerm）；`:432-476` `Reload()` 的逐层 RemoveAll + DecisionPanel.Reset + GameBridge.Reset。
- 主菜单入口：`modpack/src/MenuInject.cs:138` `Apply()` patch `UI.EscMenu.MenuCanvas.ShowPanel` → postfix `ShowPanelPostfix():253` 接管隐藏的 bugReportBtn，改文本 "联机模式"(:266) 并绑 `OnCoopClick():304` → `Show():636` 面板；`:923` `StartMode()` → `:971` `WriteConfig()` + 反射调用 `NetPatches.RequestSession`。
- 暂停菜单入口：`modpack/src/NetMenus.cs:60` `Apply()` patch `UI.EscMenuCanvas.Awake` → `AwakePostfix():161` → `AddButton():249`（"联机" 标签 :292）→ `Open():514` 面板（自检/态势板/尸潮±/停战/离开/送物资/认领总部）。
- 网络层装配与 Harmony 挂点：`modpack/src/NetPatches.cs:82-269` `Apply()`（绑定 NetHost/NetWorld/NetTreasury/NetCatalogue/NetBuild/NetLabor/NetSync/NetAdopt/NetClock/NetUnits/NetGroups/NetHorde/NetNative/NetBasesPatches/NetRecruit/NetOrders/NetCoop/NetPick/NetMenus），并注入各菜单 Action 委托（:190-252）。
- 会话自动连接：`modpack/src/NetPatches.cs:66 RequestSession()` → `:427 TryPendingSession()` → `:588 HostRoom()` / `:605 JoinRoom()` → `:708 OnHostCityOffered()` → `:725 LoadCity()`（反射 `Commands.MenuConsoleCommandsHandler.LoadTileWithConfiguration`）。
- 配置向导入口：`NET-SETUP.bat`（双击）→ `modpack/tools/net_setup.py:205 main()` → `:161 interactive()` → `:99 apply()`（只改 Multiplayer.Enabled / HostIp）。
- 安装/回滚：`modpack/install/install.py:110 install()` / `:338 uninstall()` / `:401 verify()` / `:322 uninstall_bepinex()`；`modpack/install/selftest.py`。
- 构建/回归入口：`modpack/tools/compile.py`、`modpack/tools/build_presets.py`、`modpack/tests/run_regression.py`（宿主 `RuntimeHarness.cs`）。
- 各机制层 Harmony patch（自研消费方挂点）：
  - 远征 `modpack/src/ExpeditionSystem.cs:214-312`：`ExpeditionHordeSpawner.OnSquadEnterTile`、`ExpeditionConfig.SpawnHorde` / `GetRandomHordeMembersCount`、`ExpeditionTilerTile.GetScavengeWorkVolume` / `OnScavengeFinished` / `AddResourceWithIcon`。
  - 建造 `modpack/src/BuildFreedom.cs:126-228`：`ValidatableStructure.IsInValidPosition`、`MapObjectValidator.IsInValidPosition` / `IsInMapBound`、`CustomBuildingData.TestIsValid`、`WallConstructor.IsValid`。
  - 节气 `modpack/src/SolarTermPatches.cs:68-112`：`ProductionWork.GetCurrentTemperatureEfficiency`、`ProductionData.GetProfitPairs`。
  - 帧预算 `modpack/src/PerformanceHooks.cs:72-136`：`FrameSkips[]` 指定 Type.Method + `Movement.Repath` 去抖。
  - 配置覆盖 `modpack/src/ConfigOverrideEngine.cs:98-210`：`Configs.GetConfigs()` + ScriptableObject/生成器资源字段反射写入。
- 第三方只读语料（非审计对象，仅作消费核实）：`decompiled/`(5132 .cs)、`binaries/managed/`。surface_map 的 791 条 entry 几乎全是反编译 MonoBehaviour，对自研无意义。

## PERSISTENCE（持久化面）
- `modpack/config/modpack.json` + `config/profiles/*.json`（hardcore / performance-first / vanilla-plus）；`ModPackConfig.Load():279-299` 缺文件写默认、已存在键不覆盖（`EmbeddedResources.ExtractAll():284`）。
- `IFZ.ModPack/modpack.json`（游戏根配置，菜单 `WriteConfig` 用 JObject + `File.Replace(tmp, path, .bak)` 原子替换：`MenuInject.cs:975-988`）；`net_setup.py` 另走 backup + `os.replace`（`net_setup.py:77-96`）。
- `IFZ.ModPack/install-manifest.json` + `IFZ.ModPack/backup/*`（install/uninstall 依据；原始字节同时嵌进 manifest 作第二恢复源 `install.py:152-153`）。
- `IFZ.ModPack/log`：`Application.persistentDataPath/IFZ.ModPack.log`（`ModPackLog.LogPath:604-607`，`File.AppendAllText`：644）；`ready | ...` 行 `ModPack.cs:575-592`。
- `IFZ.ModPack/assets/*`（solar-term.png 等，随安装复制）；`Biomes/*.json`（data/Biomes-*）。
- `NetCoop.Save(AssetDir())` 联机存档（`NetPatches.cs:399-403`，每 45s 在 host 侧）；`IFZ.ModPack/Story/state.json`（旧版孤儿文件，历史台账标注本轮不测）。
- 进程内静态状态：`ExpeditionControl`/`NetBases`/`NetPact`/`NetClock`/`FrameBudget._scale`/`SolarTermPatches._lastDay`/各 Control 静态游标，Reload 时 Reset。
- `VersionGuard.Check(ConfigDirectory)` 写版本/挂点指纹到配置目录（`ModPack.cs:560`）。

## CONFIG（配置 / 开关面）
- 主开关 `ModPackConfig.Enabled`；`Profile`；`VerboseLog`；`ReapplyIntervalSeconds`（0=仅一次，>0 周期重放 ConfigOverride+Performance）。
- 57 条 `ConfigOverrides`（Group/Enabled/Type/Field/Mode=multiply|add|set/Factor/Delta/Value/Note）→ `ConfigOverrideEngine`；未知 mode 跳过不静默回退 multiply（F-005，`:150-154`）。
- `HarmonyPatches[]`（PatchRule: Type/Method/Kind/Multiplier/Add/MinIntervalMs）+ `Performance.FrameSkips[]`（FrameSkipRule: Interval/Priority/Note）。
- 24 个 Section 开关（每个含 Enabled）：Gameplay/Combat/Noise/Infection/Veterancy/Rationing/Events/Security/Specialization/Weather/Logistics/Performance/SolarTerms/Expedition/Faction/Build/Decoy/LoadSpeed/DownloadRetry/Overwatch/Trade/Multiplayer/Disturbance/Contracts + Hud。
- 与本轮链强相关：`Multiplayer`（Enabled/HostIp/Port/PlayerName/TideStep…）、`Expedition`（TilesPerDepthStep/MaxDepthSteps/DepthLootPerStep/MaxLootBonus/InjuryChanceBase/InjuryChancePerStep/InjuryHpFraction）、`Build`（IgnoreSlope/IgnoreMinDistance/IgnoreResourceDepleted/RaiseMapBound/IgnoreRoad/IgnoreWater/IgnoreInsideBuilding/IgnoreOverlap/IgnoreWallObstacles）、`SolarTerms`（FrostTemperatureC/MaxFrostPenalty/GreenhouseImmune/CropResourceIds）、`Performance`（AdaptiveFrameBudget/BudgetTargetMs=16.7/BudgetMaxScale=4/BudgetAdjustFrames=30/CharacterUpdateDivider/MinRepathIntervalGts/FrameSkips）、`Hud`（ShowSolarTerm/ShowModStatus/位置/字体/DecisionAnimations/IconPng）。
- 配置来源优先级：代码字段初始化器（缺省值）← `modpack.json`（用户手改，Load 不覆盖）← 预设生成（`build_presets.py`）← 菜单/向导原子改写（只动 Multiplayer 4 键）。
- 默认/白名单：`NetCmd.IsLocalSafe` 仅 `SquadMove`/`Recall`；本地 bridge 故意无钱包/潮汐/停战/战斗入口（REQUIREMENTS 附录 C.2）；`SolarTermSection.CropResourceIds` 默认 grain/vegetables。

## AREAS RANKED（size + churn + test gap + fan-in；无 git churn，用文件规模/最近文档活动/扇入代理）
- 说明：`decompiled/`（573269 行）与 `binaries/` 是第三方只读语料，排除排名；git churn 不可用。测试缺口 0% 覆盖全自研区（0 个被识别 case）。
1. 联机层 `modpack/src/Net*.cs`（约 40 文件 / 12716 行）：最大扇入（NetPatches.Apply 绑定 19 个子层），需求文档 2026-11-16 仍在更新（附录 F/G），两份 UI 注入文件为最大文件（MenuInject 1530、NetPatches 1427、NetMenus 1083），反射挂点多、静默失效风险写在需求附录 D。**最高优先级。**
2. `modpack/src/ModPack.cs`（649 行）：装配/热重载/每帧泵/日志，所有层的共同上级（fan-in 最高）；F-003/F-010 历史改动集中处。
3. `modpack/src/CombatPatches.cs`（894）+ CombatSection（命中部位/流血/压制/换弹/最后站立/尸潮升级）：规模大、与帧预算/感染共享 Update 泵。
4. 夜间事件/差事 `modpack/src/NightEvents.cs` + `Contracts.cs` + `DecisionPanel.cs`：跨模块契约（谁驱动 Expire），历史台账标注为新增高 churn 区。
5. 安装/回滚 `modpack/install/install.py`（457）+ `selftest.py`（165）：F-001 历史关键区，备份/预检/逐字节还原分支。
6. 配置链 `modpack/src/ConfigOverrideEngine.cs`（498）+ `modpack/tools/build_presets.py` + `EmbeddedResources.cs`：生成器配置与 C# 字段 parity、基线快照/两遍写入。
7. 远征 `modpack/src/ExpeditionSystem.cs`（519）+ Infection/Veterancy：6 个 Harmony 挂点，深度→尸潮/战利品/伤病/感染。
8. 性能 `modpack/src/FrameBudget.cs`(151)+`PerformanceHooks.cs`+`PerformanceEngine.cs`：自适应 scale/优先级/跳帧/重扫/A* 去抖。
9. 建造自由 `modpack/src/BuildFreedom.cs`（340）：5 个校验挂点，多开关组合。
10. 节气 `modpack/src/SolarTermPatches.cs`（250）+`SolarTerms.cs`：2 个生产 postfix + 日历回退重锚。
11. HUD/面板 `modpack/src/ModPackHud.cs`(555)+`NativePanelInject.cs`(242)：玩家可见文本，技术词禁令静态契约。
12. 工具 `tools/*.py`(4) + `modpack/tools/{compile,extract_fields,build_manifest}.py`：构建/反编译辅助，非玩家链。

## CHAINS（候选业务链清单；每条 hop 均在 flows-2.md 逐跳标注 file:line）
- C1 主菜单「联机模式」→ 配置面板 → 选模式 → 开始 → 进城自动连（host/join 分流 + 自动加载房主城市）
- C2 暂停菜单「联机」→ 自检页（15 行 / 1Hz / Alt+J）
- C3 暂停菜单「联机」→ 态势板（客机文字板，房主被提示不需要）
- C4 暂停菜单「联机」→ 送物资（口粮/弹药 ×10，房主扣账）
- C5 暂停菜单「联机」→ 停战/开战（关系切换 + 原生战斗）
- C6 暂停菜单「联机」→ 认领总部（双基地，尸潮分流，全灭才判负）
- C7 远征深度 → 尸潮概率/人数 + 搜刮时长 + 战利品
- C8 远征归队 → 伤病（Health.SubtractHp）+ 感染（InfectionControl.Infect）
- C9 建造自由校验（坡度/间距/矿耗竭/边界/道路/水/室内/重叠/墙）
- C10 节气 → 农业生长速度与真实收成数量 + HUD
- C11 帧预算 → 自适应 scale → 按 priority 跳帧 / A* 去抖
- C12 配置覆盖 → 游戏 Configs（两遍写 + 基线 + Restore）
- C13 安装 / 回滚（备份 + manifest + verify + 逐字节还原）
- C14 NET-SETUP.bat → net_setup.py → 游戏 Multiplayer 配置（原子替换 + 备份）
- C15 配置热重载 → 全层 teardown/reapply（无孤儿面板）
- C16 每帧泵 Update/SafeTick → 各层 Tick（失败计数不静默）

## SKIPPED CORPUS（wiring_sweep 原文）
1444 code files not examined
       638  decompiled/MapOperator/MapOperator
       261  decompiled/Zenject/Zenject
       165  .hunt
       110  decompiled/Rewired/Rewired
        58  decompiled/FMODUnity/FMODUnity
        32  decompiled/BurstTriangulator/andywiecko/BurstTriangulator

扫描器对 C# 结构检查覆盖有限（no_parity/dom_parity/dead_knob/i18n_parity 等 0 leads，不代表健康）——靠并行盲扫与宿主测试补齐。
