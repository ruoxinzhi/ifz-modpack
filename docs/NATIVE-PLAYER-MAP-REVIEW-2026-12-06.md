# 原生玩家地图检查记录

## 候选与范围

- 运行时间：2026-12-06 10:17 至 10:36，Asia/Shanghai，UTC+08:00；更早的红绿测试见同一任务日志。
- 分支：`fix/native-player-map`；工作树：`C:/Users/Administrator/Desktop/IFZ/.worktrees/ifz-native-player-map`。
- 基线：`aafdd23`，包含 `35db30d` 与创建分支时已确认的开发源码快照。主目录的并行修改没有被覆盖或合并。
- 开发版本维持 `1.3.6`。使用现有 `decompiled/Ifz` 与 `binaries/managed/Ifz.dll`，没有重复反编译。
- 检查真实地图上的小队颜色、姓名、详情、点击、框选、跟随/攻击、屏幕边缘方向、图标对象池与外交刷新；并追查总部归属显示及迷雾调用链。
- 本机安装 DLL 的版本常量仍为 `1.3.5`，没有 `NetPlayerView` 类型；SHA256 为 `7B744F4B794C2ADF7E9E7F9A13B9E9BEF7DB76BE1A3CAB6E8C8783B00A5B7F6E`。以下分支修复尚未安装。

## 剩余缺陷

### HIGH：玩家视野没有隔离

- 位置：`decompiled/Ifz/Gameplay/Units/Group.cs:1145`；`decompiled/Ifz/Gameplay/FogOfWar/FogOfWarObserver.cs:51`；`modpack/src/NetPatches.cs:3540`。
- 分类：已确认缺陷，对独立对抗玩法有直接影响。
- 触发：两个玩家分开探索或宣战，任一玩家小队移动到另一方原本看不到的区域。
- 证据：全部玩家小队仍是 `Fraction.Player`，创建时开启观察者；其更新直接向同一个 `FogOfWarObserversCountFinder` 和 `FogOfWarUnitsVoid` 添加位置与半径。玩家小队还跳过原生非玩家群体的可见性检测。同步按房间广播小队状态，没有按接收玩家侦察范围裁剪。
- 现有保护：命令归属、外交和此次颜色适配不处理观察者来源，不能隔离探图情报。
- 影响：敌方小队也会参与本机揭雾，宣战不撤销这种共享；不能把当前模式描述成独立战争迷雾或依靠视野隐蔽的对抗。
- 修复方向：先确立自己、同盟和其他玩家的视野共享规则，再分别处理本机渲染、房主战斗感知与按接收者分发。不能通过隐藏房主本机对象改变其他玩家的权威战斗判定。
- 置信度：高。此次不自行改动视野玩法规则。

### MEDIUM：真实地图缺少基地属主标识

- 位置：`modpack/src/NetPlayerView.cs` 的 `Identify`、`PresentName`；`modpack/src/NetBasesPatches.cs`。
- 分类：显示覆盖缺口。
- 触发：两个玩家在相邻区域建立总部或普通建筑。
- 证据：新适配器只识别玩家小队，所有权信息未接入原生总部或建筑标记。基地登记、库存与操作权限已有各自归属，但不产生地图属主标签。
- 现有保护：生产/维修入口会检查建筑属主；联机玩家资料能核对基地。它们不改变地图外观。
- 影响：小队能按名字与关系区分，基地和普通建筑仍不能直接在地图上区分是谁的；需要回到联机页核对。
- 修复方向：在原生总部/建筑名称或提示中追加属主和外交关系，保留建筑用途图标，不另画领地地图。
- 置信度：高。

另有两条原生行为仍未映射：`PlayerMouseEventsHandler.OnHovered` 继续显示其他玩家的己方小队射程提示；`Group.HandleGroupSpotted` 仍读取原生阵营表，不按联机外交表发布对应的中立/敌人发现通知。本次没有宣称整个原生 NPC 交互流程已被替换。

### MEDIUM：小队自定义名称尚未同步

- 位置：`modpack/src/NetGroups.cs` 的 `GroupState`、`Describe`、`Reconcile`；`modpack/src/NetCmd.cs:387`。
- 分类：已确认的同步缺口，新增玩家身份标签使该缺口直接可见。
- 触发：房主或客机在原生面板重命名自己的小队，再让另一玩家查看该队。
- 证据：名单同步玩家昵称，但小队状态消息仅包含 Id、Draft、位置、人数、句柄、属主与成员身份，不包含 `GroupName`，也没有小队改名意图。新标签取的是本机原生 `GroupName`。
- 影响：玩家归属名称正确，小队名仍可能在两端不同；客机的自定义小队名不会成为房主的权威名称。
- 修复方向：通过现有意图通道让房主验证改名权限，权威小队状态带回名称，再刷新原生标签。应与消息兼容及存档名称一起验收。
- 置信度：高。此次没有修改线协议或冒用本地名称作为全房间权威名称。

## 本次修复

| 原行为 | 分支行为 | 根因与位置 |
| --- | --- | --- |
| 能交战但地图仍显示己方颜色 | 按本机观察者显示自己、中立、同盟、敌对 | 所有小队共用原生 Player 阵营；`NetPlayerView.ColorPostfix` 只适配呈现 |
| 对方仍带己方成员圆点、弹药条、状态和车辆进度 | 复用原生 NPC 的简洁细节与堆叠规则 | `Pointer.UpdateState` 与完整信息开关按原生阵营开启；适配其原生入口 |
| 点对方没有可用详情；先高亮、播报后才拒绝控制 | 点击打开原生群体信息；在选中副作用前拒绝框选/编队控制 | `NetOrders.SelectGroupPrefix` 与 `NetPlayerView.SquadClickPrefix` |
| 原生信息面板沿用可拖拽、使用、丢弃物资的背包 | 对方群体面板只查看，不提供背包操作或改名 | `GroupPanelPostfix` 关闭库存订阅与模块；保留原生人数、健康、车辆信息 |
| 指向交战玩家仍发出跟随 | 转发现有权威攻击意图；和平仍跟随 | `NetOrders.IntentPrefix`；主机执行恢复实际小队属主上下文 |
| 改了箭头敌对值仍没有屏幕边缘提示 | 登记原生方向列表并初始化已可见状态 | 原版只登记原生 Hostile 群体，Player 还跳过其迷雾握手；`ArrowPostfix`、`RegisterArrow` |
| 一个回收中的图标异常阻断其余队伍刷新 | 每个对象隔离异常；间隔一秒，最多三次延后重试 | 原刷新循环外统一捕获且提前清掉 dirty；`NetPlayerView.Tick` |
| 池化图标换给 NPC 后残留玩家身份或己方样式 | 保留新 NPC 原生状态并清掉旧身份 | `PresentDetails` 不将先前玩家快照覆盖到 NPC |
| 原生信息面板同名继承重载令整个适配器安装失败 | 选择声明于实际类型的方法 | `GroupInfoPanel.PreparePanel` 与父类重载并存；`PatchOptional` 使用 `DeclaredOnly` |
| 字符态势页与真实地图重复 | 删除生成器、轮询、菜单和测试依赖；聊天迁到内部页号 5 | `NetView`、`NetMenus`、`NetPatches`；供货提示迁到完整贸易货单 |

未改变原生阵营、AI、存档小队名或属主，也没有新增贴图或自建世界地图。

## 两人看到的地图

| 状态 | A 看 A | A 看 B | B 看 A |
| --- | --- | --- | --- |
| 和平 | 原版自己的小队 | 黄色，`[中立] B · 小队名` | 黄色，`[中立] A · 小队名` |
| 结盟 | 原版自己的小队 | 原生友方色，`[同盟] B · 小队名` | 原生友方色，`[同盟] A · 小队名` |
| 交战 | 原版自己的小队 | 原生红色，`[敌对] B · 小队名` | 原生红色，`[敌对] A · 小队名` |

名称沿用原生完整信息显示开关；失活小队保留灰色。点对方是查看群体信息，选自己的小队后对交战目标下达指令才是攻击。屏幕边缘提示保留原生镜头、可见性和永久隐藏条件。总部、建筑和居民仍用原生外观，视野共享现状如上。

## 验证

最终生产 DLL：998400 字节，SHA256 `1FC92A13EC53E63C2F9A1B0B391E03EADDDDC8C9D262097C838150880B1BA1B0`。

游戏程序集 SHA256：`42CEFA0649388AAADE602399123D2D33D1FB12FC184C4F91EE3CA5EBFB276720`。

| 检查 | 实际结果 |
| --- | --- |
| `dotnet run --project modpack/tests/IFZ.ModPack.Tests.csproj -c Release --no-build --no-restore -- --native-player-map-only` | 42 通过，0 失败 |
| 完整 C# 宿主 | 2309 通过，5 失败；其中另有原生地图菜单导航断言通过 |
| UI 专项 | 374 通过，1 失败 |
| `python -u -X utf8 -B modpack/tests/run_regression.py` | 完整运行到底，552/574；22 个门禁条目失败 |
| 安装器自测 | 46/46 |
| 生产 net472 编译 | 119 个源文件，通过 |
| 游戏 API 兼容门禁 | `COMPAT: PASS` |
| 补充元数据核对 | 10 个方法、7 个字段和完整信息属性存在；只读取程序集，不反编译 |
| 源码顺序检查辅助函数 | 正向、反向、缺左项、缺右项、同一项，5/5 |
| `git diff --check` | 通过 |

红绿证据：`.hunt/native-player-map/arrow-refresh-red.log`、`native-details-red.log`、`arrow-registration-red.log`、`native-overload-red.log`、`pointer-lifecycle-red.log`、`box-selection-red.log`、`panel-readonly-red.log`。最终证据为同目录的 `map-verified.log`、`verification-complete.log` 与 `modpack/tests/regression-report.json`。中途一次无配置的 `--no-build` 读取了旧 Debug 测试产物；最终专项明确使用完整门禁编译的 Release 产物。

### 失败明细

完整宿主仍有基线中已复现的五条遥测限流失败，本分支未修改遥测：

- remote acknowledgement cannot reset the same error's 60-second allowance
- the same error can be recorded again after its history expires
- expired dynamic diagnostic names are released while fresh events are retained
- a suppressed error cannot start another disk persistence cycle
- many different warnings cannot clear another warning's 60-second suppression

UI 的旧殖民地分页断言按 `StartsWith("总部（")` 识别按钮，当前按钮前面已有玩家名，因此记录为 0/8；窗口实际翻到三页。该断言在地图改动前已失败，未用放宽断言的方式把它计为通过。

其余十五个门禁失败是静态源码匹配条目，不直接等于十五个游戏运行缺陷：

- Stage 15 supply chain moves real resources
- F-009 no heating settlement reads as no heat, not as full heat
- Stage 20 demands are real resource decisions, not mood text
- Stage 21 build freedom overrides the real placement validators
- Stage 21 physical limits stay opt-in so the map keeps working
- Stage 47 the share, the building and the style all travel
- Stage 47 a quick click stays a full claim
- Stage 63 the server accepts more than one socket
- Stage 66 a wrong password is refused before a seat is taken，重复条目两处
- Stage 76 the two cached throttle flags are flipped, not the global verdict
- Stage 82 open water is its own opt-in
- Stage 95 a seat is bound to an identity, not to a display name
- Stage 95 the roster carries seat identities to the guest
- Stage 110 telemetry uploads off the main thread

其中旧密码检查寻找 `seat = seatFor(`，当前身份签名握手已改成条件选择的身份验证入口；旧收养检查寻找已重构的直接控制器解析文本。本分支仅使缺少文本变为明确失败，避免 `index()` 异常截断整个门禁，没有把这些检查伪装成通过。

## 结论与交接

原生小队身份、敌我呈现、控制入口、方向提示和冗余态势页的分支修复已完成。整体候选仍有上述门禁失败，不作为全项目可发布结论。下一阶段优先决定并实现视野隔离，再补原生基地属主标识。主目录存在并行未提交修改，本分支不自动合并或部署。
