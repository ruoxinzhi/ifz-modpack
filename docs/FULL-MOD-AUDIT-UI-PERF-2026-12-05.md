# UI 与性能全链路审查记录

## 基线与实际工作

- 基线：main / 35db30dcc8a71aba4338266bd0992e9704d3cb90，候选版本 1.3.6。首次工作树仅有本轮范围文档未跟踪。
- 下表21个生产文件逐文件通读，并追到 ModPackRunner、NetPatches、GameplayPersistence、出厂预设、相关夹具及现有原生语料；未重新反编译。
- 按 code-review、systematic-debugging、ui-craft 检查玩家任务、失败/取消、输入所有权、原生约束、卸载恢复及规模。
- 建立本报告时未修改生产、未构建、未运行测试/游戏、未提交。下面确认项由可达生产调用链和原生实现支持，并非实机复现或截图验收。
- 主会话随后授权两项生命周期修复：先新增独立回归文件，由主会话串行执行红灯后修改生产。本分线不写公共 RuntimeHarness、manifest，不构建。

## 确认缺陷

### UI-PERF-01 / MEDIUM：全局停用遗漏标题大厅清理

- 位置：modpack/src/ModPack.cs:555-594；遗漏既有入口 MenuInject.RemoveAll（MenuInject.cs:196-213）。
- 触发：mod 已在标题菜单启用并接管原生 bugReportBtn，总 Enabled 改为 false 后调用受支持的 ModPackRunner.Reload。大厅打开或关闭均可残留。
- 玩家表现：总开关停用且日志宣称 all changes reverted，但标题菜单仍保留“联机模式”；打开的大厅画布仍可显示/截获输入，MainMenuKeyboardController.KeyboardUpdate 前缀仍阻止原生菜单键盘处理，继续点击仍能打开 mod 配置。
- 调用链：Reload 读 false → NetPatches.RemoveAll → RemoveNetworkHooks 拆 NetMenus/NativePanelInject，不拆 MenuInject → false 分支返回。MenuInject.Apply 的独立 Harmony ID 为 ifz.modpack.menu，拥有标题 ShowPanel postfix、键盘及读档前缀。
- 根因：装配层建立独立标题模块，却未把它加入总停用列表。只有下次 enabled Apply 开头会间接调用 RemoveAll。NetPatches.Tick:1244-1247 又在 _applied 检查前继续驱动菜单，不能靠网络停用停止UI。
- 原生机制：decompiled/Ifz/UI/EscMenu/MenuCanvas.cs:171-178 隐藏 bugReportBtn；MenuButton.cs:82-87,139-144 通过 _onClickListener 分发实际点击。既有 RestoreNativeButton 按 delegate 引用比较恢复原监听/文字并隐藏按钮。
- 现有保护不足：NetMenus.RemoveAll 只拥有 pausemenu Harmony 和房间根；NativeSkin.Reset/NativeMount.Reset 只清材料/父引用，不能卸载标题 hook、停 LAN 扫描或隐藏标题根。
- 修复边界：总停用调用既有 MenuInject.RemoveAll。恢复其仍拥有的监听；外部改过的监听保留。无需重设计/重新布局原生列表。
- 回归建议：真实 Reload 读取临时 false 配置，在接管/打开大厅状态断言入口监听/文字恢复、画布不再命中、标题 Harmony 为零、LAN停止；再 Apply 确认单一入口可用。比较原生按钮几何未被改动。
- 置信度：高。

### UI-PERF-02 / MEDIUM：加载加速停用不还原写入的原生状态

- 位置：LoadSpeed.cs:151-161；写入为204-213的 TilesGraphicManager.MaxDownloadTiles 与298-309的实例 _compilationVersionIsValid。
- 触发：FastCityPicker 开启、并发改为例如12，live下载器字段改true后，关 FastCityPicker、关 LoadSpeed、关总mod，或重新Apply并发0。
- 玩家表现：已关闭加速，当前下载器仍绕过原生等待；静态并发继续旧值，后续新实例也沿用。配置0称保留原生30，但12→0后仍为12；原先其它模块设置的cap也不会回来。
- 调用链：Apply → RemoveAll → ApplyCityPicker 写静态cap、构造/Awake postfix及live stats发现 → DisableThrottle 直接写实例；再次RemoveAll只卸Harmony/清反射缓存，无snapshot/恢复。
- 根因：卸拦截没有撤回持续字段状态。原生 decompiled/Ifz/TilesGraphicManager.cs:18,36-46,72-96 使用静态cap并在构造缓存verdict；MapTiler/TilesStatsManager.cs:39-50,127-130同样缓存，不会后续重读原生检查器。
- 现有保护不足：_s=null只防未来postfix写入。RuntimeHarness.cs:7017-7028 Stage76只新建false实例检查off，最后测试代码手动把cap写30，遮蔽生产缺少还原。
- 修复边界：捕获每次真实写入前原值，停用仅在当前值仍等于本模块最后写入值时恢复；外部已改值保留。记录不强保留场景/下载器；重复Apply先结束上一代所有权。不能硬编码恢复30/false。
- 回归建议：原cap7→Apply12→Remove回7；外部再写23后Remove保留23；12→Apply0回7；live false→true→Remove回false，原true不成为本模块所有；外部false保持；重Apply重新建基线；对象可被GC。
- 置信度：高。

## 条件风险和运行环境证据缺口

| 编号 | 已确认机制 | 还需什么证据 | 结论 |
|---|---|---|---|
| R01 | LoadSpeed.cs:591-594一次启动全部tile读任务，全部byte[]保留至反序列化；原生FileReader.cs:85-89每个读开FileStream并分配整个文件buffer。额外峰值是所有输入长度之和。 | 支持的最大地图/存档tile数、总字节、同时打开文件数和峰值内存，尤其8GB机器。 | 规模风险；未测量，不声称已有OOM/变慢。 |
| R02 | PerformanceEngine.Disabled强引用被禁用的Unity wrapper；定期Sweep不清destroyed项，仅Restore/Apply清表。 | 多次换图后Count和managed/native资源实际存活字节。不能直接称整场景保活。 | 累积暴露，未确认可感知内存问题。 |
| R03 | NetMenus.cs:2475-2487扫描全部历史seats并循环拼接signature；8在线准入不限制历史殖民地总数。 | 数百/千历史身份下刷新分配与UI延迟，结合注册表持久化上限。 | 前台分页已有；后台规模待测。 |
| R04 | EcoAchievementTrigger原生135-148轮询瞬态IsMoving，出厂每4帧检查；Repath前缀同时跳过原生WorkModule.OnRepath和图更新强刷。 | 短距移动、连续图更新、工作点变化的真实调用/后继补偿是否造成漏成就重置或旧工作点。 | 未证明可达失败；不把“纯UI/浪费”注释当语义证明。 |
| V01 | native mount、TMP测量、popup布局、按钮状态/Unicode均有源码保护和离线夹具。 | 游戏1080p/低分辨率/UI缩放/长中英名、CJK组合字符、模态遮挡、鼠标键盘的截图和输入验证。 | 本轮无截图；stub几何不能作为实机验收。 |

## 全部文件覆盖矩阵

已查表示完整源码和相关边界核对，不代表实机/性能测量或全产品验收。

| 文件 | 已核对链路、边界、保护 | 结论 |
|---|---|---|
| NetMenus.cs | Apply/Remove/ResetRoom、原生/克隆/fallback、120帧布局、live/connecting/offline重建、7页签、历史seats分页/外交锚/贸易详情、命令失败反馈、chat ack/10秒超时/草稿/阅读快照/selection、popup输入门禁、FitPanel、关闭/return-world | 已查；无新增确认局部缺陷；R03/V01。 |
| NetMenuConfig.cs | host/join/off、端口/room名、IPv4/Steam/relay、room/world选择隔离、fallback清理、仅允许字段mutation、持久化role | 已查；网络准入深层由网络分线复核；无确认新缺陷。 |
| MenuInject.cs | 原生监听ownership/文字还原、ShowPanel/已有实例、clone/fallback幂等/卸载、title root/scaler/raycaster/font/viewport、search generation取消/主线程Post、原子写配置/Reload失败 | 已查；UI-PERF-01为调用方漏清理，可复用RemoveAll。 |
| MenuInject.Lobby.cs | 3tab、4房分页、30秒重查、LAN身份匹配/stale拒绝、满房/无route禁用、无richtext/控制及双向字符净化、popup让出绘制/命中、ESC焦点、host新局/读档捕获/验证/取消、resize | 已查；无新增确认缺陷；V01。 |
| NativeTypography.cs | 弱所有权、screen floor与固定行高、按钮min/max、TMP preferred实际测量/fallback、组合字符二分裁切 | 已查；无确认新缺陷；V01。 |
| NativeSkin.cs | scene fake-null/partial capture重试、normal/hover/pressed/disabled sprite与color、九宫格横竖边界、Reset、只写mod控件/反射失败退化 | 已查；无确认新缺陷。 |
| NativePanelInject.cs | Clock init/update标识weak trigger、ShowWithDelay临时正文/finalizer恢复、Hide按invoker非正文、6行上限/净化/clip、unpatch；对照Clock/TooltipTrigger/Manager | 已查；无确认新缺陷。 |
| NativeMount.cs | remember/live查找、继承parent、setParent(false)/sibling、fallback、fake-null/Reset | 已查；canvas实机排序见V01。 |
| NativeButtonState.cs | pointer/keyboard select/deselect/submit、interactable/selected/primary、disable/reset、destroy移除精确delegate和EventTrigger条目 | 已查；无确认新缺陷；V01。 |
| DecisionPanel.cs | queue/expiry/partial-failure重试/OnCancel recovery、native ownership/label/external dismiss、notice completion/discard、deferred16+1/3次、body测量/组合字符/6按钮分页、长按钮上下文、原生reset先于callback | 已查；对照原生Controller/Window/Button/Settings；V01。 |
| ModPackHud.cs | 纯状态/action registry/keyed slot/副本、hold、clock行优先级、RemoveAll/RemoveView、旧图像入口明确无操作；Created恒false由runner闸避免逐帧Apply | 已查；未把已撤画布误报为创建循环。 |
| ModActionHub.cs | Esc消费者、decision忙拒绝、未保存警告、空操作提示、popup失败反馈、callback快照 | 已查；无确认新缺陷。 |
| MoraleView.cs | 等级/效率1秒读/5秒resolve、native RebuildLayout前追加、modifier按id净值聚合/排序/去重、weak label/精确后缀删除、停用/退局恢复；对照MoodCanvas | 已查；无确认新缺陷。 |
| MoraleBubble.cs | 已撤世界canvas，纯数学/状态、未知/正常隐藏、Remove清Anchor | 已查；不把已移除画布当资源泄漏。 |
| UiText.cs | grapheme、宽估计/tag stripping、行预算/截断去tag、Pages内容保全、middle身份区分 | 已查；无确认新缺陷；估算非实机字体测量。 |
| TelemetryNotice.cs | Booted门禁、menu awake计时、遥测关跳过、native notice排队/discard释放_showing、进程一次、不可用日志 | 已查；首次提示真实性交遥测分线复核。 |
| PerformanceEngine.cs | quality/prefs snapshot、heavy enabled精确禁用/恢复、clock rewind、Character存在禁改divider、每秒延后restore、原生FpsHandler契约 | 已查；R02；无额外确认新缺陷。 |
| PerformanceHooks.cs | 8出厂target全部逐个对照原生、禁止delta/per-frame结果目标、weak per-instance/首次/slot公平/reset、repath绝对game time/rewind、unpatch | 已查；R04；未以计数推算FPS。 |
| FrameBudget.cs | unscaled EMA/hysteresis/30帧调整/scale1..8/priority/interval<=64、duplicate frame/rewind | 已查；无确认新缺陷；不把测试rewind当真实save重置帧数。 |
| LoadSpeed.cs | native intro skip、city3消费者/concurrency clamp、tile prelude、IO并行/serializer串行、false失败、按序Add/token/反射前置降级/RemoveAll | 已查；UI-PERF-02、R01。 |
| RefCache.cs | key Type/name/signature、miss log一次、assembly invalidation/Reset、现有调用线程/per-tile首await前绑定、显式签名/歧义拒绝 | 已查；现有路径不足以确认并发写；无lock本身不报竞态。 |

## 验证状态

- 已读 RuntimeHarness Stage76、PerformanceCadenceRegressionTests、UiArtAuditRegressionTests、UiPresentationPolishRegressionTests、NativeEntryPlacementRegressionTests、RoomPopupOcclusionRegressionTests、PatchStateReloadRegressionTests 等。未在本轮运行，不能称通过。
- 独立回归入口计划为 FullAuditUiLifecycleRegressionTests.Run(check)。主会话负责注册公共harness、串行红/绿与最终完整门禁。
- FPS/CPU/内存改善、游戏显示、8人联机和千人基地仍需相应运行环境证据。

## 第二轮：原生交互和诊断深链

主会话追加9文件，只读审查完成后协调修复，不把前轮21文件作为全部mod覆盖。本轮进一步对照 SquadsController、OrdersHandlers、PartialAdaptCursor/Horizontal/Vertical、CursorsManager、AdaptController、ProductionPanel、StructureInRepairPanelInfo、MapObjectValidator/ValidatableStructure 和已有原生交互测试。

### UI-PERF-03 / HIGH：局部改造在原生清理后才读目标，真实拖拽不发送

- 位置：NetNative.cs:292-301 注册 PartialAdaptCursor.OnReleasedPrimary 的纯postfix；369-371调用OnPartialReleased，468再读Building；463-466还直接跳过最终value=1。
- 触发：已同步客机通过原生建造菜单对大型建筑拖出局部改造，水平/垂直均受影响；追加改造同样。大建筑短点选择整栋时也丢命令。单机/房主ShouldRoute=false不受影响。
- 玩家表现：本地原生外观/改造状态可能先出现，房主收不到改造订单，权威进度不启动/后续纠正；普通拖拽日志为“没有目标建筑”，整栋短点击则静默Skipped。
- 原生完整调用链：PartialAdaptCursor.OnReleasedPrimary:79-94设置确认/最终AdaptValue → Reset:121-130 → CursorsManager.SelectDefaultCursor:101-104 → SelectCursor:165-168同步调用旧cursor.OnDeselected → PartialAdaptCursor.OnDeselected:113-118先通知AdaptController.HandleOnDeselect后把Building=null → 方法返回 → mod postfix读null。
- 整栋分支根因：原生大型建筑短点击设置AdaptValue=1，但提交在AdaptController.HandleOnDeselect:145-149直接调用Building.StartAdapt(CurrentDraft)，并不走mod另一个StartFullAdapt postfix。因此“value>=.995由FullAdapt接管”的假设错误。
- 现有保护不足：PartialLive只检查反射method存在，NetInputGuard据此放行原生局部cursor；既有直接测试仅调用OnPartialReleased(null)或从NetAdopt.StartPartial权威入口开始，没有模拟原生Reset清Building。NetHeadquarters使用独立HorizontalAdaptHqCursor release override/确认链，不能混成普通改造订单。
- 修复边界：prefix只捕获稍后会销毁的目标/draft身份，postfix在原生正常commit/cleanup后读取最终share并发命令；不能取消合法OnDeselected清理。普通局部/extra保持share与geometry，整栋短点击进入受支持full权威路径；非guest不产生网络操作。
- 回归：新增 FullAuditPartialCursorRegressionTests.Run，原生形状release→reset→deselect清目标，测试生产prefix/postfix和实际Harmony登记。先由主会话跑旧逻辑红灯，再改生产。
- 置信度：高；没有声称游戏画面已复现。

| 文件 | 第二轮完整检查范围 | 结论 |
|---|---|---|
| NetOrders.cs | 原生移动最终GroundOrder捕获/formation/shift/鼠标点、前缀finalizer深度、selection所有权、enter/attack/follow/disband/home权威intent、每个host owner context finally、反射order构造、guest readiness、return-all与离线隔离 | 已查；无新增确认缺陷；UI命令host校验由网络分线共同覆盖。 |
| NetStructureOrders.cs | production/repair/cancel原生入口、unlock/owner、all同family/同draft、镜像mutation/simulation门禁、32批/64应用/256扫描/16384上限、pending身份、repair cost/work ledger一致性、状态机/完工callback、副本不退款/不消耗、原生panel刷新 | 已查；无新增确认缺陷；大基地吞吐与queue清理需规模验证。 |
| NetNative.cs | 所有OnCursorReleased具体override收集、wall提交/生成区分、full/partial/extra、local预测注册/request handle、失败日志、卸载反射状态 | 已查；确认UI-PERF-03。partial捕获修复另行红绿。 |
| NetCatalogue.cs | native BuildingsDatas目录生成、局部构建后发布、id/kind/本地化/cost/time、Unload、查找/分页；目前Page/At/Find无生产UI消费，不能将兼容文案误当现行快捷键 | 已查；无确认新缺陷；Loaded不代表所有native hook可用。 |
| NetView.cs | finite边界/无HQ定位/1200米网格/重叠计数、local HQ去重、27x13地图/legend/footer、单行净化、RTT未知、chat10秒、board/HUD4Hz和Reset | 已查；无确认新缺陷；实机等宽map与原生测量见V01。 |
| NetDiag.cs | 主客角色NotNeeded、8在线人数、每个Ok数据源、基地全active owner、Problems/Verdict/Page可见错误、host独处免误报 | 已查；反射Installed只证明安装，不证明所有hook成功/真实工作；具体局部改造会被误报可用由UI-PERF-03说明。未把空泛“诊断应更全面”列缺陷。 |
| NetSelfTest.cs | 独立loopback ephemeral listener/Diagnostic session、真实TCP/handshake/WorldReady host回调/baseline/heartbeat、12秒超时阶段、cancel/dispose/OnCompleted异常、不碰live world registry | 已查；仅本机协议链，源码文案明确不替代Steam/中转/画面；无确认新缺陷。 |
| GameBridge.cs | 静态时钟未知sentinel、controller capture/private purse隔离、citizen扫描/256fallback、场景container resolve/1秒TTL/fake-null、ClearResolveCache在native world边界、resource错误返回、metadata缓存 | 已查；无确认新缺陷；Props等string key未见当前同FullName多程序集支持路径，不报推测碰撞。 |
| VersionGuard.cs | 版本stamp/trim/allowlist、critical spine别名、4实际surface probes、每次broken提醒、异常作为broken、I/O失败退化、未验证版本日志 | 已查；无确认新缺陷；日志verified仅指已验证版本名单，不能代替当前候选实机验收。 |

## 生命周期修复进展

- 主会话运行旧代码新增生命周期用例：6项预期失败，涉及cap原值/并发0/关闭/重新Apply基线、总停用标题监听和键盘/画布残留；ownership、弱存活、几何/重启用例原先通过。
- 已改ModPack.cs总停用接入MenuInject.RemoveAll；LoadSpeed.cs用weak target记录真实字段写入前原值/最后写值，仅当前值仍由本模块持有时恢复，外部后改值保留。
- 主会话报告强制Rebuild后新增生命周期11/11通过；该结果由主会话执行，本分线未构建。早先增量build半成品证据已由主会话识别废弃，最终候选需使用其强制build及DLL哈希记录。

## 第三轮：加载规模、渲染引用和寻路原生副作用

执行日期：2026-12-06，运行环境时区 `+08:00`。以下补齐上文 R01、R02、R04，不覆盖或删去历史未验证记录。

- 地图加载原本一次发起全部 tile 读，所有原始 byte[] 在串行反序列化前同时存活。240 tile 控制读测试实际观察初始读数 240；改为四个一组窗口，按原序反序列化，释放已消费的原始 buffer，全部完成后才提交 Add。当前初始读数 4、最终 240/240；取消在调度前完成为 false/0 reads，首 tile 损坏在 4 reads 内失败且 0 Add。
- 渲染组件定期 Sweep 原本保留已 Destroy 的 Unity wrapper。旧行为 retainedDestroyed=1；现在扫描先移除已销毁引用，同时活组件仍按原始值正确恢复。此证据证明引用清理，不将计数换算成内存或 FPS 提升。
- 原生 `Movement.Repath` 先调用 `WorkModule.OnRepath → WorkPositionHandler.RestartWorkPositions`，再调用 `PathFinder.Repath`；原来的整方法 bool prefix 把 `_noPath` 清除一并跳过。失败用例实际为 blocked=True、refreshes=1、calculations=1。
- 修复将限流放在 `Movement.Repath` 作用域内的 `PathFinder.Repath(Vector3)`，原生外层永远运行。普通组命令直接到达 PathFinder 时保留原生行为；两个图更新 callback 及 `Group.HandleShowGroupCharacters` 使用强刷作用域。prefix/finalizer 在异常时还原深度并原样返回原生异常。重复请求当前 refreshes=2、calculations=1，强刷与作用域退出通过。必要绑定不全则不安装整组限流补丁。
- `EcoAchievementTrigger.CustomUpdate` 读取瞬态 `Movement.IsMoving()`，不是可无损降频的空表轮询。连续八帧只在第 1 帧移动的用例旧 achievedDays=5，新 achievedDays=0；删除三份出厂预设规则，并在解析后的 native cadence gate 拒绝老配置重挂该 target。
- 完整专项：`performance-leaf-repath-red.log` 12 项中 6 失败；`performance-leaf-repath-green.log` **12/12 通过**。之前四项规模红/绿日志仍保留。
- 使用当前真实 Ifz.dll 和重编译插件的 IL/签名探针验证：WorkModule 调用先于叶层寻路；3 个强刷消费者确实调用对应原生 Repath；void prefix/out bool 及保留异常 finalizer 签名正确；环保成就确实使用原生 IsMoving，老配置保护返回明确原因。证据 `native-build-performance-integration-03.log`，不是 stub 的安装计数。
- 当前中间插件编译 `plugin-integration-03.log`：119 个生产源文件，1,038,336 bytes，编译成功。之后仍有并行修复，最终候选必须再次生成和绑定证据。

### 移动更新的导航及远征消费者复验

- 原生 `OnMoveValueUpdate` 的位置更新同时刷新导航节点、远征状态及地面状态。它并非纯动画/显示方法；整方法降频会让已经移动的单位继续使用旧地图区域。按原生边界建立的用例旧结果 outsideMap=False、refreshes=1，修改后 outsideMap=True、refreshes=2。
- 从三份出厂性能配置移除该降频 target，同时 native cadence gate 拒绝旧配置重新安装它，保留原生位置刷新。实际专项 `performance-movement-callbacks-red.log` 为 12 通过/1 失败，`performance-movement-callbacks-green.log` 为 **13/13**。
- 主会话重新编译插件：`plugin-integration-04.log`，119 源、1,048,064 bytes、0 编译错误。随后执行真实 Ifz DLL 的扩展探针，`native-build-performance-integration-04.log` exit 0，新增导航、远征与地面状态消费者及旧配置保护检查通过；此前建筑、NPC、渔场、配给、Repath和环保消费者检查也通过。该证据对应中间集成候选，后续修改后仍需最终整合门禁。
