# 原生样式与弹窗分支审查

## 结论

对两个分支的独有提交、当前主线对应实现、调用方和已有原生语料完成独立检查。本轮没有发现需要新增修改生产逻辑的确认缺陷。发现并修复三处正式回归测试缺陷；当前主线四组相邻 UI 专项 108/108，样式与弹窗专项在同进程各重复两轮 128/128。

- fix/ui-native-style-136-20261205 / 98aef03：首次及结束检查工作树均干净；NativeButtonState.cs、NativeSkin.cs 的内容已与主线一致。该分支新增的 adapter 在分支自身尚无完整调用接线，主线 MenuInject、MenuInject.Lobby、NetMenus 已接入 Attach / SetEnabled / SetSelected。收敛需保留主线接线，不能用旧分支的整套 UI 文件覆盖。
- fix/ui-popup-layout-136-20261205 / 36558fc：首次及结束检查工作树均干净；正文测量、原生分页、后续页保留上下文及旧殖民地单层分页已在主线。主线还增加了首次布局宽度推导、按钮标签实测缩短和输入遮挡保护。分支旧文件不是最终整合版本。
- 两分支提交历史尚未成为 main 的祖先，不等于它们的功能缺失。主会话可在收尾和整合验证后合入历史；本分线未合并、提交、推送、发布或修改分支正式源。

## 审查范围与机制核对

| 链路 | 实际核对 | 结论 |
|---|---|---|
| 原生样式采样 | MenuCanvas/EscMenu → settingsBtn → MenuButton.Awake 的 Active、_initColor、_initTextColor → NativeSkin；父级Image与九宫格边界、字体及fontSharedMaterial | 采用原生初始化颜色，悬停不会污染基础样式；替换菜单与销毁资源会重采样 |
| 按钮交互 | Attach → UITools.EventTriggerComponent四个pointer字段；EventTrigger Select/Deselect/Submit；None transition与绝对颜色；enabled/selected/primary互相影响 | 原生Button保留唯一点击路径；适配器只负责显示，重复Attach不重复监听，停用/销毁清理自己添加的回调 |
| 原生生命周期 | MonoBehaviour启用先于Initialize、隐藏后恢复、鼠标按下/移出、键盘确认超时、销毁时保留外部监听 | 已有生产守卫与正式行为测试覆盖，无新增确认缺陷 |
| 正文布局 | DecisionPopupWindow.messageContainer → TMP GetPreferredValues；固定矩形、ContentSizeFitter/布局组驱动、Canvas预算和Mask裁剪 | 不改原生prefab几何；已知空间不足拒绝展示，未布局时有界回退；主线首次布局推导优于分支旧实现 |
| 长文与分页 | 标题/页码共同测量；4096文本元素窗口二分；保留作者换行；详情页与动作页数量；后续动作页上下文 | 原分支23项专项通过，主线新增标签及布局契约也通过 |
| 按钮文字与身份 | 原生横排宽度、内边距、字体测量、短标签编号与正文完整身份；2/4/6控制项、选择原索引 | 主线实现保留全部信息与准确动作映射，不能回退到分支旧文字预算 |
| 弹窗权限与恢复 | 原生ResetPopup先于用户callback；CurrentContainerLabel归属；异步分页重试上限；原生窗口抢占；房间绘制/命中让位 | 相邻NativeDialogOverhaul与RoomPopupOcclusion均通过；未观察到新缺陷 |
| 旧殖民地回收 | 所有离线owner → 分页 → 精确总部 → 已认证在线接收会话 → 确认页 → 再校验该连接 | 新正式测试逐个核对八个owner/坐标和身份码；连接消失后确认被拒绝，不提前改归属 |

原生来源使用既有 decompiled/Ifz/UI/EscMenu/MenuButton.cs、UITools/EventTriggerComponent.cs、UI/MenuButtonSpriteChanger.cs、DecisionPopup/DecisionPopupController.cs、DecisionPopupWindow.cs、DecisionPopupLayoutSetter.cs、DecisionButton.cs。没有重新反编译。

## 已修复的测试问题

### TUI27-01 冷启动加载使类型替身中途失效

- NativeButtonStateRegressionTests.Run 在 ReflectionUtil.Resolved 注入假 Image/Trigger 类型并记录程序集数量。首次 NativeSkin.Capture 会记录日志，触发 .NET 的 System.Threading.Thread 懒加载。下一次 FindType 发现程序集数量变化，按生产规则清空缓存，测试注入的类型随之丢失。后续面板采样与pointer adapter创建失败并提前退出，造成只跑到7项且5项通过。
- style-loads.log 记录第一次运行中的 AssemblyLoad 以及同进程第二次运行24/24，证明不是按键逻辑被修好，而是测试依赖被前序运行偶然预加载。
- 仅在正式测试注入前读取 Thread.CurrentThread.ManagedThreadId，明确建立原生样式日志所需前置，保留生产缓存失效机制和全部原断言。原失败日志保留。

### TUI27-02 旧总部分页断言依赖已废弃的标签前缀

- 生产入口显示玩家名加总部坐标；旧断言仅统计以总部开头的按钮，所以界面正常列出八项时仍报0/8。main-run.log记录此失败。
- 改为准确核对八个owner的完整名称和坐标。进一步通过真实签名会话建立接收人，逐个点击八个旧殖民地及接收人，验证确认页的总部坐标和身份核对码完全匹配，且确认前归属不变。最后移除接收会话，再点确认，断言明确拒绝且原殖民地仍保留。没有以模糊前缀匹配放宽替代行为验证。

### TUI27-03 总部列表与新增索引未成对恢复

- 原测试只保存/清空/恢复 NetBases.Bases 的 readonly IList，未处理后来加入的 readonly ByKey 字典；直接清列表会保留幽灵索引，恢复列表也不会恢复对应的对象映射。
- 在同一测试隔离器中成对保存、清空、恢复 readonly IDictionary；LegacyPagination使用正式NetBases.Reset建立初始状态。新增接收会话只存在于测试作用域并在finally恢复原NetRoom快照。两轮同进程专项128/128通过，覆盖清理后再进入。

## 实际执行与证据

证据根：.hunt/branch-convergence-136-20261206/native-ui/。三个自有工程分别直接编译对应分支或主线源码和测试，输出仅在自有style/popup/main目录，均强制Rebuild并关闭共享编译。

| 记录 | 实际运行时间（UTC+08:00） | 结果 | 含义 |
|---|---|---|---|
| style-build.log / style-run.log | 2026-12-06 22:53:40 开始运行 | 5/7，exit1 | 冷启动前置缺陷红证据，提前退出后的其余按钮断言未运行 |
| popup-build.log / popup-run.log | 2026-12-06 22:54:22 开始运行 | 23/23，exit0 | 弹窗分支自身原专项 |
| main-build.log / main-run.log | 2026-12-06 22:54:37 开始运行 | 86/89，exit1 | 两项相同冷启动失败、一项旧标签断言失败 |
| style-loads-build.log / style-loads.log | 2026-12-06 22:57:37 开始运行 | 第1轮5/7，第2轮24/24，整体exit1 | 记录Thread装载导致别名清空的真实顺序；未把整轮失败写成通过 |
| main-fixed-build.log / main-fixed.log | 日志内含开始时刻 | 0错误/22警告；108/108，exit0 | 修后正式测试及相邻两组生产弹窗/遮挡检查 |
| main-repeat.log | 日志内含开始时刻 | 128/128，exit0 | 样式24项与弹窗40项各重复两轮，验证测试退出清理 |

重现命令以主仓为工作目录，运行 tools/dotnet-sdk/dotnet.exe build .hunt/branch-convergence-136-20261206/native-ui/main/Probe.csproj -c Release -t:Rebuild -p:UseSharedCompilation=false；随后 dotnet.exe 执行该目录 bin/Release/net8.0/Probe.dll，参数依次为 NativeButtonStateRegressionTests NativePopupLayoutRegressionTests NativeDialogOverhaulRegressionTests RoomPopupOcclusionRegressionTests。重复运行添加 --repeat 并仅传前两项。

本轮是生产代码驱动的离线专项和既有原生机制核对；统一候选的Unity截图、实际字体/鼠标表现和完整门禁仍由主会话验收。

## 冻结文件

2026-12-06 23:08:19 UTC+08:00核对SHA256：

| 文件 | SHA256 |
|---|---|
| NativeButtonState.cs | 7FFCF2751435277CA87B6F62535FB87FC2A30F8B49F43A5543131A73F676E653 |
| NativeSkin.cs | BD6E17B1A187D198D9903440E6C44502C37CD64F527720A8E7070FDBE43974D9 |
| DecisionPanel.cs | B6B65FF8734D42FA1091C77B7D1A7E7AAC8DF3FE7CEC877082A56B8C0DCAB888 |
| NativeButtonStateRegressionTests.cs | 9BB61D6CB8412DF02DEBA38A8B8AA6E4B3DA71EFA409AAEC602B88E3EFCA4EF1 |
| NativePopupLayoutRegressionTests.cs | F0EF6EF71C40168450AC269F3D5F3D138B1546FD01DF0A71CB23146EDCFDAD83 |

正式修改仅两份主仓测试（3行新增、另一份55行新增/2行替换），已通知主会话冻结。两分支工作树保持干净。
