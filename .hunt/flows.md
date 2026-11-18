# FLOWS — 业务链（trigger → hop(file:line) → … → 玩家看到什么）

F1 启动装配
  BepInEx 加载 DLL → ModPack.Boot() → ModPackConfig.Load():278
  → EmbeddedResources.ExtractAll():283 → 逐层 Apply() → Harmony.Patch
  → ready 日志行 → 玩家在 LogOutput.log / HUD 第一行看到状态

F2 每帧驱动（唯一的泵）
  Update():359 → SafeTick x14(:361-:390) → 每层 xxxPatches.Tick()
  → 各层读 GameBridge.Now/Day/Hour(:69/:95/:84) → 更新本层静态状态
  → SolarTermPatches.Tick() 每 30 帧调 ModPackHud.StatusLine(:79) → HUD 第二行

F3 夜间事件卡（Stage 30 新）
  DisturbancePatches.Tick():332 → DisturbanceDeck.OnHour():180
  → AsDecision():239 → DecisionPanel.Push():58
  → FactionPatches.Tick():503 调 DecisionPanel.Tick():65 取出队列头 → Show():123
  → 玩家看到卡片；Alt+1/2 → DecisionPanel.Choose():100 → option.Resolve
  → DisturbancePatches.Settle():354 → ApplyEffects():363
  → GameBridge.ConsumeResource/AddResource(:343/:361) 或 MarkTimed():201
  → postfix 改 Mood/Laws/SwarmSpawner 返回值 → 干活速度/口粮消耗/今夜尸潮

F4 夜间事件卡过期（Stage 30 新，跨层）
  玩家不作答 → 天数越过 ExpiresOnDay → DecisionPanel.Expire():87
  → expired.OnExpire → Settle(kind, false, now) → 按较麻烦一侧结算
  **Expire 的唯一调用点在 FactionSystem.cs:507，且被 `if (_applied && _s != null)` 包住**

F5 日常差事（Stage 30 新）
  ContractPatches.Tick():266 → 读 ResourceQuantity("res_*"):328 / SecurityControl.LairsCleared
  → ContractBoard.OnDay():71 → ProgressOf():141 → 达标 Settle(true):155
  → RewardSink 或 ContractPatches.Pay():277 → GameBridge.AddResource
  → Settle 同时 Push 一张结算卡(:167) → 同 F3 的面板链
  → HUD：ModPackHud.StatusLine():79 在 ContractBoard.Armed 时改调 ContractBoard.StatusLine():181

F6 读档 / 换档（F-008 家族）
  TimeController.Init 写 GameplayTime=0 / Day 回退
  → 各层 `_lastNow` / `_lastDay` 游标判定回退
  → DisturbanceDeck.Reanchor():170 / ContractBoard.OnDay():76
  → 旧惩罚清理、新一局继续结算

F7 配置热重载
  玩家改 modpack.json → ModPack.Reload():435 → 逐层 RemoveAll() → DecisionPanel.Reset()
  → 重新 Load + Apply → ready 行
  任一 RemoveAll 缺 Reset 会留下孤儿面板（历史 F-003 / Stage 9 主菜单 HUD）

F8 预设生成 → 配置 → 运行时
  tools/build_presets.py → config/modpack.json + profiles/*.json
  → ModPackConfig.Load() Newtonsoft 反序列化（缺键落 C# 字段初始化器）
  → 各 Section.Enabled → Apply 决定挂不挂

F9 安装 / 回滚
  install.py install → 备份原文件 → 复制 DLL/config/assets → 写 manifest
  → VERIFY；uninstall → 按 manifest 逐字节还原
  备份缺失/损坏是历史 F-001 的触发条件

F10 回归与变异（工程链，不是玩家链，但决定假绿）
  run_regression.py → 宿主编译 src/*.cs + UnityStubs.cs（net8）
  → RuntimeHarness 71 条断言 → 安装器 selftest → compile.py → 预设 → 静态契约
  断言只测它写到的形态；真实 nodes.json 未进测试曾造成 Stage 29 假绿

F11 建造/战斗/性能等既有层（本轮未改动，但共享 F2 泵与 F7 teardown）
  GameplayPatches / CombatPatches / FrameBudget / BuildFreedom / DecoySystem …
