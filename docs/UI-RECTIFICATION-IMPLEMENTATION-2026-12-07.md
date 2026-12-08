# 1.3.6 UI 整改执行

基线：`a766994`。工作树：`C:/Users/Administrator/Desktop/IFZ/.worktrees/ifz-ui-rectification-136`。主仓的能力说明、分析报告及文档索引原样保留。

## 目标

完成分析报告20项整改，沿用官方字体、材质、按钮、提示和适合的原生面板。页面风格紧凑、直接，动作与目标在同一处呈现；复杂管理使用稳定页面，短确认继续使用原生弹窗。最高层信息是当前对象/阶段与待办，其次为当前事实、修正和操作结果，导航与诊断为辅助。

## 分工与依赖

- 主会话：局内管理页、贸易表单、提案动态详情、消息/未读、历史检索、命令回执、加入阶段、联机数据和玩法动作权威接线、集成与最终验证。
- 大厅：15-19；昵称、渐进搜索、身份固定的后台刷新、错误字段和存储失败处理。
- 原生对象：01、02、20及07的对象模块；面板恢复、按钮标题、文字容器、原生上下文入口。
- 玩法呈现：03、05、06、08、09、10；实际账本与人物视图、事件通知、节气开关、动作结果及短摘要。

独立源码范围共享，公共文件由主会话独占；子域使用独立构建输出，统一回归只在冻结候选上运行。

## 执行状态

- [x] 核对代码基线、保留并行文档、建立隔离工作树。
- [x] 01-06：明确缺陷行为红测与根因修复。
- [x] 07-10：原生对象动作、人物状态、殖民地状态页与可见告警。
- [x] 11-14：消息待办、贸易、回执、历史查询。
- [x] 15-20：大厅及原生标签适配。
- [x] 接收者权限、同步准备、换房/重连、原生弹窗/键盘/主次面板专项实现与行为回归。
- [x] 生产编译、完整回归、安装器/清单、布局/编码/候选哈希一致性。

## 20项实现核对

| 编号 | 已落地的行为 | 主要实现与行为验证 |
| --- | --- | --- |
| 01 | 主次详情按实例保存循环/编辑状态；原生仓库关闭订阅，离房/卸载经原生ClosePanel释放。临时图层隐藏保留绑定，隐藏期间身份更新不丢失。 | NetPlayerView；NativePlayerMapRegressionTests、NativeUiRectificationRegressionTests |
| 02 | 动作原文保留至最终页按钮数确定，再按真实原生槽宽与TMP测量；只给确实放不下的标题编号映射。 | DecisionPanel；2/3/4/6按钮、长同名前缀、命令映射与分页行为 |
| 03 | 最终时钟呈现和风险页持续遵循节气开关，不停掉节气模拟；重新启用恢复当前值。 | ModPackHud、GameplayPresentation；UI gameplay solar |
| 04 | 贸易货单半秒刷新倒计时，过期/撤回/处理后移除动作，等待回执及未同步时说明原因并保留返回。 | DecisionPanel.ShowLiveActions、NetMenus.ShowTradeProposal；实时刷新/过期点击/等待守卫 |
| 05 | 派系诉求使用实际忠诚、成本、答复修正和拒射规则，不再宣称未经检查的物资短缺或不存在的搬迁后果。 | FactionControl.DemandBody、NetGameplay；UI gameplay faction |
| 06 | 诱饵、布雷、维修统一产生可见结果与历史；维修区分无目标、原生启动失败、实际启动数量。客机由命令回执通知，历史不重复弹报。 | GameplayPresentation、BaseDamagePatches、NetPatches；UI gameplay mine/repair/receipt |
| 07 | 小队诱饵/布雷和建筑殖民地/维修加入Header后的原生内容布局，显示目标、消耗、余量和布防时间；官方操作继续保留。 | NativeGameplayModule、UiGameplayBridge；主次目标、归属、准备状态、旧回调、弹窗、隐藏/关闭 |
| 08 | 原生人物Tooltip增加感染、治疗、等级、压力、休克及专精。客机查询房主本人殖民地资料，响应到达立即刷新当前有效提示，关闭/换人/卸载退役。 | GameplayPresentation、NetGameplay、NetCmd、NetSession；私有权限、限流、坏包与8项Tooltip生命周期 |
| 09 | 殖民地五部分显示食品、供暖、派系、风险/有效时段及最近40条结果；有效事件可见通知。天气停用时腐坏率与实际结算一致。 | GameplayPresentation、NetMenus.Management；私有快照/尾部原子验证/事件/天气开关 |
| 10 | 时钟保留短摘要及优先告警，完整状态迁至殖民地页；结果和消息可回查。 | ModPackHud、GameplayPresentation、NativeMessageEntry；UI gameplay clock |
| 11 | radio邻侧原生消息/聊天入口、未读与待办，可直达同盟和贸易。活跃待办和历史共用记录，读取、失效不重复计数。历史聊天的新消息保留未读。 | NativeMessageEntry、NetView、NetMenus.Management；待办端到端、历史锚点和未读行为 |
| 12 | 独立双向数量、资源/收件人/承运小队列表、库存与运力预览、完整分页货单和在途状态；选择器来源列表不被改写。 | NetMenus.Management、NetPatches；有效数量/上限/非法输入/名单变化/失效旧按钮 |
| 13 | 业务按钮按命令编号显示准备/等待，点击再次检查并拒绝重复；加入页显示真实连接、身份、城市、基线及总部阶段，可取消。 | NetPatches、NetMenus；命令等待守卫、回执/超时与原生菜单路由 |
| 14 | 玩家与交还名册支持姓名/稳定身份查询，玩家含在线/历史筛选；保留每页八行和稳定选中。5000身份不展开成5000控件；同数量身份替换也刷新。 | NetMenus.Management、NetMenus.ListedPeers；5000身份查询、输入草稿/选区、旧身份与换房 |
| 15 | 大厅创建/加入共用昵称并接原有配置及握手；身份码权限不变。 | MenuInject、NetMenuConfig；UiRectificationLobbyRegressionTests |
| 16 | 总量最多3个节点worker，快节点结果经主线程渐进合并、去重；新旧代际共用上限，取消结果不回灌。 | MenuInject；并发、主线程、取消/代际行为 |
| 17 | 页面后台刷新保留浏览锚点，房间有独立观测时间；过期加入固定点击时WorldId/RoomId，仅续接同一房间。弹窗期间延后续接。 | MenuInject.Lobby；过期结果/重开/取消/分页/原生弹窗 |
| 18 | 校验附带字段身份，端口非法自动展开并聚焦，保留草稿。 | NetMenuConfig、MenuInject.Lobby；字段定位行为 |
| 19 | 配置失败给短中文原因与恢复动作，完整异常写日志，不将系统路径塞入页脚。 | MenuInject；保存失败与可恢复输入 |
| 20 | 地图完整拼接标签按最终TMP矩形、margin和字体测量并随尺寸变化更新；详情对象名保留，关系/属主用副行，完整身份可读取。 | NetPlayerView；长中文/后缀区别/窄矩形/动态尺寸/主次详情 |

## 集成复核追加修复

- 管理页返回原先已选贸易页被同页短路拦住：区分管理视图与普通页签，恢复相应导航与表单。
- 贸易网络观察和消息待办各提醒一次：统一由任务记录产生一次通知与未读。
- 消息标题/摘要矩形重叠，低分辨率恢复名册及八人名单点击面压住相邻项：按最终字号与点击高度重新分配行槽。
- 未同步或已有答复等待时，贸易详情仍显示接受：provider与点击边界共同检查，返回表单显示等待。
- 动态选择页只比较条数，旧行仍能选择离线玩家或消失小队：签名覆盖实际选项，回调核对代际、当前键和有效性；交还名册比较具体身份。
- 聊天旧页收到新消息直接清未读：接收只登记未读，成功呈现最新内容后再清除，保留历史锚点。
- 从消息页查看新聊天仍回到旧历史，并在连接中无法呈现时提前清读：该入口明确切回最新聊天，统一由成功呈现后的路径清读；普通重新打开聊天仍保留原阅读位置。
- 图层临时隐藏误走关闭、客机Tooltip响应不重绘、关闭天气仍显示腐坏率：各自修正在真实生命周期或最终呈现路径。
- 最终缩放仍把40单位名单行的点击面扩到40，导致相邻身份无间隙：玩家与交还名册为固定行槽明确保留1单位间隙，覆盖640×480下全部八行。
- 房间命名事件缺少可见消费者：通过统一界面桥幂等订阅`NetEvents.OnItem`，房主事件和客机网络事件都进入消息历史与未读；卸载只退订自身，不额外重复弹报。
- 区域提示只展示前三名，却收集完整历史总部名单；完整查询又反复扩容List/HashSet。提示改为收集前三个不同身份后停止，完整查询按规模预留容量，不缓存名字或归属。
- 全量测试会建立真实ModPackRunner，大厅保存配置因此执行热重载并隐藏页面；旧测试未重新打开页面，后续原生操作测试也未建立已就绪会话。夹具补齐实际用户路径及会话前置，保留原焦点、草稿、权限与原生动作断言，结束后恢复继承状态。

## 证据与复现

- 原生专项：`.hunt/native-ui-rectification/current/hidden-layer-final.log`，173/173；原生布局元数据为同目录 `native-panel-layout.json`、`native-message-layout.json`。
- 玩法呈现专项：`.hunt/gameplay-presentation-probe/green-tooltip-lifecycle.log`，42/42；邻近玩法 `gameplay-neighbors-tooltip-final.log`，99/99。
- 管理页红测：`.hunt/ui-rectification-resume-red.log`、`ui-rectification-resume-trade-red.log`、`ui-rectification-resume-chat-red.log`；选择器独立红测 `.hunt/ui-choice-final/red.log`、`red2.log`。
- 固定行槽红测：`.hunt/ui-row-gap-art-red.log`、`ui-row-gap-management-red.log`；事件接线红绿：`.hunt/ui-room-events/red.log`（缺失的三条路径失败）、`green.log`（8/8）。
- 热重载夹具红绿：`.hunt/ui-choice-final/lobby-red.log`、`lobby-green.log`（17/17）；原生操作串联红绿：`.hunt/native-order-pollution/runner-lobby-red.log`、`runner-lobby-green.log`（29/29，含11项原生操作和状态恢复）。
- 区域查询优化前串行证据：`.hunt/district-ui-final/baseline20-serial.log`、`baseline-long-serial.log`。并行探索日志不作为性能结论依据。
- 聊天消息导航红绿：`.hunt/ui-chat-navigation/red.log`（15通过、2失败）、`green.log`（17/17）；邻近整改套件 `ui-suite.log` 为194项通过、零失败。
- 区域性能夹具按实际调用者收敛：保留贸易提示原25倍耗时门槛，新增三人提示的1.5倍恒定分配约束；完整名单继续检查5000总部结果、顺序、新鲜度、独立快照及15倍/32MiB线性分配约束。公开全量`SeatsIn`已不在生产UI刷新链路，未为其墙钟比率新增缓存。充分预热和无GC区间探索仍出现大幅墙钟波动，不能仅据这些时间认定平方算法，记录在`stable20-serial.log`，不计为绿色证据；探索用无GC测量已撤除。独立复核确认原审计针对交易提示的生产调用链，没有额外的公开查询延迟承诺。
- 最终候选检查命令：`python -u -X utf8 -B modpack/tests/run_regression.py`。2026-12-07 23:30:29 +08:00启动，最终568/568通过，记录于`.hunt/ui-rectification-final-gate3.log`；受测输入与产物在整轮运行中保持一致。
- 2026-12-07 22:35:30 +08:00记录：首轮完整门禁暴露名单底部点击重叠、两个旧测试夹具缺少新表单/收件人前置，以及隔离工作树缺少 `index/config-fields.json`。这些失败单独保留在 `ui-rectification-final-gate.log`，不计为通过；索引仅从主仓复制185457字节输入，预设输出在隔离工作树重新生成。

现有证据来自真实生产源码的.NET行为执行、游戏API/资产元数据及安装器合成目录。当前未启动游戏或替换安装中的DLL，不将离线布局断言描述为实机截图验收。

## 最终候选验收

| 检查 | 实际结果 |
| --- | --- |
| 完整门禁 | 568/568检查通过 |
| C#运行时回归 | 3472条通过断言，零失败 |
| 独立原生UI回归 | 409条通过断言，零失败 |
| UI整改邻近套件 | 194条通过断言，零失败，见`ui-chat-navigation/ui-suite.log` |
| 开发安装器 / 干净机器发布安装器 | 47/47、24/24 |
| 工具回归 | 60个测试通过 |
| 游戏API兼容性 | `COMPAT: PASS` |
| 生产编译 | net472、C# 7.3，133个源码文件，DLL 1,340,928字节 |
| 区域重复验证 | 最终测试程序集串行20轮，260条断言通过，零失败 |

最终区域证据为`.hunt/district-ui-final/accepted20-serial.log`，执行的是`modpack/tests/bin/Release/net8.0/IFZ.ModPack.Tests.dll --full-audit-district-ui-only`。5000历史总部、四次贸易提示刷新分配量从1,823,304字节降至8,424字节；完整名单四次查询从1,816,072字节降至627,976字节。这里只报告该工作负载的线程分配量，不据此换算游戏帧率。

反向验证仅临时将提示收集上限从3改为0，独立编译后恢复正式源码；`.hunt/district-ui-final/unbounded-mutant.log`准确拒绝了增长至635,208字节的四次提示分配。故障变体只保留在该目录的探针输出中，不作为正常候选产物。旧耗时断言在这次反向验证中仍通过，新增分配约束补上了这条实际漏检路径。

- 版本：1.3.6。
- DLL SHA256：`6724EBA5CB0A8219C67917950E63A02778670B818D877DAB2FB10037970C90D0`。
- 测试程序集 SHA256：`E0091455D91266FD57EE983BD02B507ECAB5887D75035B8FAAA2624B6D4CE8D8`。
- 942个验证输入的集合 SHA256：`578CAF369461B74139878E7685DB43A565DDEEE634D6B2D6E453A6C4CA607D62`。

最终报告中的候选哈希已与现存源码、引用、DLL、测试程序集及预设报告重新比对一致。源码与证据在`fix/ui-rectification-136`独立收尾；主仓仍有另一组未提交的加入流程和弹窗修复，涉及`DecisionPanel`、`NetPatches`、`NetSession`及相应测试，不自动合并或覆盖这些并行改动。

## 交付验收

新增页面检查加载、空、等待、拒绝、失败、过期、离线及目标消失；目标切换和关闭清理同测。数据取房主权威，客机未知值显示待同步，不能用零伪装。搜索与大名单按稳定身份保留上下文；金额和资源选择可直接编辑，仍交房主重验。原生UI接入保持其布局拥有者、Esc关闭层级、镜头/键盘占用、主次面板语义及事件解绑。

专项保存真实红绿证据，最终集中运行 `python -u -X utf8 -B modpack/tests/run_regression.py`。版本仍为1.3.6。本轮不发布、推送或替换正式安装。
