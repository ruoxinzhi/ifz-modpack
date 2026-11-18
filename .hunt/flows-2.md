# Business Flows — IFZ ModPack

每条：`触发 → hop(file:line) → … → 用户看到什么`

## F1 主菜单联机入口与配置
点「联机模式」→ `src/MenuInject.cs:ShowPanelPostfix` 接管隐藏的 bugReportBtn → `MenuInject.Show()` 建卡片面板 → 选开房/加入卡片 `CardButton` → `Refresh()` 高亮 → 填 IP（`TMP_InputField` + textComponent）→ 点「开始联机」→ `StartMode()` 写 modpack.json + `RequestSession` → 状态行显示下一步 → 玩家关面板点新游戏 → 进城自动连

## F2 暂停菜单联机面板
Esc → `NetMenus.AwakePostfix` 克隆按钮 → `NetMenus.Open()` 建面板 → 自检 `ShowDiag` / 态势板 `ShowBoard` / 尸潮± / 停战 / 送物资 / 认领 / 离开 → `Run(动作)` → 各 Net 模块发包 → `_statusLabel` 显示结果

## F3 房间发现
`MenuInject.Show()` 启动 `NetDiscovery.StartScan()` → `TickRooms` 每秒刷新 `_roomLabel` → 玩家点「用找到的房间」→ `UseFoundRoom()` 把 peer.Ip 填进输入框

## F4 派系决策
每 8 模拟日到期 → `DecisionPanel.Show()` → Alt+1~3 → 让步/拒绝 → 扣口粮/弹药/燃料 或 忠诚下降 → `WorkerEfficiencyModifier` / 士兵拒战 → HUD 状态行

## F5 建造自由
玩家放建筑 → `ValidatableStructure.IsInValidPosition` postfix（坡度/间距/枯竭默认放开）→ `MapObjectValidator.IsInValidPosition`（重叠/水/楼里/马路按开关）→ `IsInMapBound` 用 RawBound → `CustomBuildingData.TestIsValid` → `WallConstructor.IsValid` → 放置成功或 BuildBlockReason

## F6 远征
选中小队进入远征格 → `ExpeditionHordeSpawner.OnSquadEnterTile`(prefix 参数名 tile) → 深度折档 → `ExpeditionConfig.SpawnHorde` / `GetRandomHordeMembersCount` → 搜刮 `GetScavengeWorkVolume` / `OnScavengeFinished` → 伤病/感染/军衔复用主系统

## F7 节气农业
`TimeController.DayOfYearInGame` → `SolarTerms` 当前节气 → `ProductionWork.GetCurrentTemperatureEfficiency` postfix → `ProductionData.GetProfitPairs` postfix → 只缩放 grain/vegetables，温室免疫

## F8 帧预算
`FrameBudget` EMA 帧耗时 → 全局 Scale → priority 拉长间隔 ±25% 滞回 + 冷却帧 → bool prefix 跳帧（只允许纯表现或 `GameplayTime` 绝对差值）

## F9 加载提速
`LoadingScreenCanvas.PlayIntro` prefix 跳过 → `MapData.LoadFromFile` 整体替换：并行读盘（IO）、串行反序列化 → 进度分母 tileGrid.TilesCount → 失败 Task 不 fault（原版不变量）

## F10 配置覆盖
启动发现 105 个 config 资产 → `ConfigOverrideEngine.Apply` 48 条 → 修改游戏 Configs → HUD/性能/玩法各层读取

## F11 HUD 状态行
`NativePanelInject.Apply` patch `TimePanelCanvas.Init` → 创建 TMP 行 → `NetPatches.Tick` 每帧拼 `_pending` → `SetText` → 玩家在时钟面板看到联机状态

## F12 安装/回滚
`install.py --force` → 复制 DLL/清单/资源/配置 → `RuntimeInitializeOnLoads.json` 注入 bootstrap → 游戏加载 mod；`--uninstall` 按 manifest 回滚
