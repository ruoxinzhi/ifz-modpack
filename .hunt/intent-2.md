# Intent（finding 的 expected 来源）

每条给意图 + 代理（proxy）。无代理标 INTENT-UNGROUNDABLE，finding 的 expected 必须说明是猜测。

## F1 主菜单联机入口
- 意图：Steam 版隐藏的 bugReportBtn 被接管成「联机模式」，点开配置面板，选玩法后点开始 → 写配置 + 排队会话 → 玩家用原生方式进一局后自动连。
- 代理：`src/MenuInject.cs:ShowPanelPostfix` 注释；`src/NetMenuConfig.cs:Summary/Refusal` 的文案；状态行 `开房已就绪。现在关掉本窗口，点主菜单的「新游戏」…`；宿主测试 Stage 51/62 契约。
- UI 意图代理：面板文案「三步：选玩法 → 点开始 → 用游戏本来方式进一局，进图后自动连上」（`src/MenuInject.cs:Show()`）。

## F2 暂停菜单联机面板
- 意图：Esc 菜单里出现「联机」按钮，点开能做自检/态势/尸潮/停战/送物资/认领/离开，操作后状态行给出反馈。
- 代理：`src/NetMenus.cs` 的按钮文案与 `FlashEntry`（点击变 `✓ 已发送` 1.2s）；测试 Stage 51「pause-menu」契约；记忆「联机层零快捷键，原生入口替代」。

## F3 房间发现
- 意图：打开配置面板自动扫描局域网房间，找到后显示数量+IP，点「用找到的房间」填入 IP。
- 代理：`src/MenuInject.cs:TickRooms` 文案「找到 N 个房间」；`UseFoundRoom()` 的 SetInputText。

## F4 派系决策
- 意图：工人/士兵/老住户每 8 天提诉求，让步扣资源、拒绝降忠诚，忠诚 <0.30 罢工，>0.80 效率+5%；Alt+1~3 不暂停。
- 代理：`src/FactionSystem.cs` 日志「faction layer armed | demandEvery=8d strike<0.3」；记忆「派系政治」。

## F5 建造自由
- 意图：默认放开坡度/间距/枯竭/边界，重叠/水/建筑内/马路/墙按开关；`OutsideOfMap` 永不放行。
- 代理：`src/BuildFreedom.cs` 日志「build freedom armed | slope=True …」；记忆「OutsideOfMap 永不放行」。

## F6 远征
- 意图：离 HQ 越远格子越深，尸潮/伤病/感染/军衔复用主系统；HQ 解析失败整层静默退化为原版。
- 代理：`src/ExpeditionSystem.cs` 日志「expedition layer armed | hooks=6 depthStep=2」；记忆「HQ 解析失败返回 0」。

## F7 节气农业
- 意图：按节气缩放粮食/蔬菜产出，温室免疫，postfix 挂真实消费者。
- 代理：`src/SolarTerms.cs` 日志「solar terms armed | hooks=2 term=冬至 growth=0.20 yield=0.30」；记忆「F-006 必须 postfix」。

## F8 帧预算
- 意图：EMA 帧耗时超预算就拉长非关键控制器间隔，防抖动（滞回+冷却），不碰用 `Time.deltaTime` 累加的层。
- 代理：`src/FrameBudget.cs` 排除清单；记忆「跳帧只允许纯表现或 GameplayTime 绝对差值」。

## F9 加载提速
- 意图：只并行读盘，反序列化串行；任何失败 LogError + 完成 false，Task 永不 fault。
- 代理：`src/LoadSpeed.cs` 注释与 Stage 24 的 9 条宿主断言；记忆「失败语义逐行复刻原版」。

## F10 配置覆盖
- 意图：105 个资产里解析出配置规则，应用 48 条，unresolved=0。
- 代理：日志「config overrides applied: 48/57 | unresolved rules: 0」；`src/ConfigOverrideEngine.cs`。

## F11 HUD 状态行
- 意图：联机时时钟面板加一行状态；单机时行隐藏（`enabled=false`）保持干净。
- 代理：`src/NativePanelInject.cs:SetRow` 注释「Hide the row entirely when there is nothing to say, so single-player stays clean」。

## F12 安装/回滚
- 意图：--force 部署到游戏目录，--uninstall 按 manifest 回滚，--verify 校验。
- 代理：`modpack/install/install.py` 的 manifest 逻辑与自测；记忆「2026-11-11 授权实机安装过一次」。
