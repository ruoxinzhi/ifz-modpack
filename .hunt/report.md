# Hidden-defect report -- modpack  2026-11-18

## data_flow -- 2
### F-012 差事奖励资源映射与差事语义相反，测试抽签恰好绕过该分支
- severity/confidence: **minor / traced**  (confirmed)
- trigger: 玩家完成「把弹药补上 N 发」差事
- expected: 补弹药差事应补充弹药（TitleFor:213 的语义），或玩家可见文本能反映奖励内容
- actual: RewardResourceFor(:229) 对 StoreAmmo 返回 res_food_rations、其余四种一律 res_ammo，映射与标题语义相反；RewardTextFor 只说「多了 N 份补给」不暴露资源，玩家无法察觉；测试断言 reward.StartsWith("res_ammo") 因 DeterministicRoll(1)*5=4 恰好抽到 ClearLairs 走 else 分支而通过，StoreAmmo 分支零覆盖（python 实算 pick=4）
- where: `src/Contracts.cs:229` return kind == ContractKind.StoreAmmo ? "res_food_rations" : "res_ammo";
- probe: compare python 计算 DeterministicRoll(1)*5 与 slot 表
- blast radius: 所有 StoreAmmo 差事的奖励；玩家看到的差事目标与实际入库资源不符且不可验证
- fix: 改为 StoreAmmo -> res_ammo、其余按差事类型给对应资源，并补一条覆盖 StoreAmmo 分支的断言
- how to verify the fix: 宿主用可指定的差事种类断言 reward 与 Kind 一致

### F-017 mod 资源数值直接用箱数 crates，与游戏 UI 的 trueQuantity 换算之间可能差 K 倍
- severity/confidence: **minor / static-only**  (needs-review)
- trigger: 玩家按 HUD 文案「补 90 发弹药 / 再攒 120 份口粮」去攒资源
- expected: mod 标注的玩家单位必须等于游戏 UI 显示的 true quantity
- actual: GameBridge.ResourceQuantity 原样返回 ResourcesContainer.GetResourceQuantity（crates）；游戏 UI（AmmoPanel.cs:40）与玩法侧（HigherNeedMoodModifier.cs:115）都先乘 ResourceData.TrueQuantity 才显示/判定；mod 的差事目标、卡片扣除与奖励全程直接用 crates。若草稿 trueQuantity 全为 1（C# 默认值）则无缺陷，若 ≠1 则系统性偏差
- where: `src/GameBridge.cs:328` public static float ResourceQuantity(string resource)
- probe: compare 读换算链 + 全仓 grep trueQuantity 实值
- blast radius: F3/F5 全部资源数字（8 卡 18 个效果 + 5 类差事目标与奖励）；四个 profile 的预设值全部按 crates 书写
- fix: 在结算前用 GetTrueQuantity(1f) 换算，或实机读一次草稿值确认为 1 后在代码注释中固定该假设
- how to verify the fix: 实机打印 ResourcesDataContainer.Instance.GetResourceDataByType(res_ammo).TrueQuantity；=1 则关闭本条，≠1 则升级并全部换算

## state_lifecycle -- 1
### F-004 读档回退不重锚 NextCardDay/NextIssueDay 与在途差事基线，回退后几十天不发卡不发差事
- severity/confidence: **major / confirmed**  (confirmed)
- trigger: 玩家读取更早存档（TimeController.Init 把 GameplayTime 归零、天数回退），随后继续推进
- expected: 项目硬规则 F-008「带游标的系统必须在时间/天数回退后仍能继续结算」；sibling FactionControl.OnDay:260-265 回退时连 _lastDemandDay 一起重锚
- actual: DisturbanceDeck.Reanchor(:170-178) 只清三个 _until 游标，不碰 NextCardDay；OnHour(:185) 的 NextCardDay<=0 兜底因 Arm 后恒正永不触发；ContractBoard.OnDay(:76) 回退分支只 _lastDay=day 后 return，NextIssueDay 与 Active/Baseline/DueDay 原样保留，旧基线让 ProgressOf 恒算不出进度。宿主探针：day50 回退到 day5 后 day6..20 发 0 张卡（NextCardDay=52）、0 条差事（NextIssueDay=53），在途差事对象与旧基线 400 原样保留
- where: `src/NightEvents.cs:186` if (day < NextCardDay || hour != s.TriggerHour) return null;
- probe: run dotnet .hunt/evidence/probe/bin/Release/net8.0/IFZ.HuntProbe.dll (P2/P3/P4)
- blast radius: F3/F5 两条新内容层在读档后进入长空窗（示例 47/49 个游戏日），在途差事既不完成也不判失败、HUD 长期挂死；违反 F-008 全家族约定
- fix: 回退分支里把 NextCardDay/NextIssueDay 重锚为 day + 间隔、丢弃进行中差事（或按新库存重置基线），与 FactionControl.OnDay 的 sibling 保持一致
- how to verify the fix: 宿主补「回退后从 day=1 逐日推进，day+1 即应出现首张卡/首条差事」断言；当前断言直接用旧 NextCardDay 跳到那一天取卡，恰好绕过空窗

## chain_contract -- 3
### F-003 决策卡到期结算只挂在 Faction 层：_applied 为假时卡片永不过期、队列卡死
- severity/confidence: **major / confirmed**  (confirmed)
- trigger: 把 modpack.json 的 Faction.Enabled 改为 false（install.py 明确保留用户手改），或 FactionPatches.Apply 的两个反射挂点解析失败使 _applied=false；此时 Disturbance/Contracts 仍按自身开关照常推卡，玩家对一张卡放着不作答并越过到期日
- expected: 卡片页脚「放着不管，到日子就按最麻烦的那种算」（DecisionPanel.cs:146）与类注释承诺：到期自动 OnExpire 结算并移出队列，队列继续推进
- actual: DecisionPanel.Expire(day) 全仓唯一生产调用点在 FactionSystem.cs:507，被 :503 if (_applied && _s != null) 包住；DecisionPanel.Tick()(:509) 在守卫外仍每帧把队列头取成 _current，但因 Expire 不跑，_current 永不结算、Advance() 永不调用，夜间卡与差事结算卡永久驻留、Queue 单调增长。宿主 P1 探针：faction 关闭后 21 次 tick，pending=1、onExpire=0；控制组显式 Expire 后 onExpire=1
- where: `src/FactionSystem.cs:507` DecisionPanel.Expire(day);
- probe: run dotnet .hunt/evidence/probe/bin/Release/net8.0/IFZ.HuntProbe.dll (P1)
- blast radius: Faction 关闭或挂接失败的所有配置：8 张夜间卡的到期结算与全部差事结算卡永不过期，面板被首张卡占死，后续所有卡与派系诉求排队堆积；玩家只能逐张按 Alt+数字手动清屏
- fix: 把 DecisionPanel.Expire(day) 与 Tick() 一起移到守卫外（或在 ModPack.Update 增加 src 无关的面板泵），到期驱动不应依赖任何单一业务层的 armed 状态
- how to verify the fix: 宿主断言：faction 层 RemoveAll 后逐帧推进至过期日，期望 DecisionPanel.Pending 归零且夜间卡 OnExpire 至少触发一次

### F-009 资源扣除失败仍继续发放奖励，且失败只写日志、玩家没有任何可见反馈
- severity/confidence: **major / traced**  (confirmed)
- trigger: 库房口粮不足时抽到「门口来了辆车」选「拿 20 份口粮换 25 发子弹」（或多效果卡的任一扣货步）
- expected: 支付与获得应同成同败，或失败时给玩家可见反馈（intent F3 承诺「每张卡都有真数值后果」；Choose 的 Resolve 是唯一交互通道）
- actual: ApplyEffects 对每个效果独立执行，ConsumeResource 返回 false 只 Warn 后继续下一个效果，AddResource("res_ammo",25) 照常执行，玩家没付口粮却白得 25 发子弹；applied 计数与 Settle 返回值被 Resolve/OnExpire 委托丢弃，全仓无消费者；DecisionPanel.Choose 先清 _current 再 try Resolve，失败后卡片已被消费不可重试，HUD 无失败文案
- where: `src/NightEvents.cs:376` bool ok = take ? GameBridge.ConsumeResource(resource, e.Amount)
- probe: trace 沿 Trader.OptionA 逐效果强制 ok=false 静态追踪 + grep applied 消费者
- blast radius: 所有多效果卡、差事奖励与派系让步的失败路径：库存不足时产生无成本收益，或承诺的代价静默不发生且无法重试
- fix: 结算前先检查全部扣货可行性（或失败时整卡回滚已执行步），并在面板以一行人话反馈「没能拿出这些口粮」
- how to verify the fix: 宿主断言：注入 ConsumeResource=false 后期望 applied==0 且无任何 AddResource 调用

### F-028 暂停菜单「自检」打开的提示板无法关闭：_diagOpen 永真，1Hz 重绘永久粘屏
- severity/confidence: **major / traced**  (fixed)
- trigger: 联机中按 Esc →「联机」→ 点「自检（哪一环断了）」，再点「态势板」或关闭面板
- expected: 自检提示板应能再次关闭；兄弟路径「态势板」是 toggle，有开有关
- actual: ShowDiag 只把 _diagOpen=true 并 BoardPanel.Show，从不清零；唯一置 false + Hide 的 ToggleDiag() 零调用点（热键全删）；RefreshDiag 每秒重新 Show，自检浮层永久遮挡游戏画面
- where: `src/NetPatches.cs:192` _diagOpen = true;
- probe: trace grep _diagOpen|ToggleDiag|BoardPanel.Hide modpack/src
- blast radius: 所有联机局任一用户点一次自检即触发，直到离开联机或重载；与态势板共用 BoardPanel 逐帧互相覆盖
- fix: applied 2026-11-18: see .hunt/report-2.md
- how to verify the fix: (state the probe that must now pass)

## error_path -- 6
### F-001 manifest 丢失后 --force 重装生成残缺清单，卸载报成功但 Unity 启动清单永久残留 mod 条目
- severity/confidence: **critical / reproduced**  (confirmed)
- trigger: 安装中途失败或用户删掉 install-manifest.json 后运行 --force 重装，之后 --uninstall（文档给出的标准恢复路径）
- expected: 重装后的清单应完整记录 ScriptingAssemblies.json / RuntimeInitializeOnLoads.json 两个启动清单（install.py:158-159 注释明示这是为回滚而记录；F-001 的 original_b64 就是为此设计），卸载后两文件逐字节还原
- actual: 重装时 sa_changed=False、bootstrap 已存在，:160/:174 的 json action 被 :151/:168 的 if 门控跳过，新清单 25 条 actions 不含任何启动清单条目；uninstall 的 pre-flight 只校验已列出条目的备份，restore 循环因此永不触碰启动清单，却照常打印 ROLLED BACK 25/25 changes.；ScriptingAssemblies.json 仍含 IFZ.ModPack.dll，字节未还原（探针实测 sa_recorded=False rio_recorded=False restored=False）
- where: `install/install.py:151` original = base64.b64encode(p["scripting"].read_bytes()).decode("ascii")
- probe: inject python .hunt/evidence/probe/install_force_probe.py
- blast radius: 所有「清单丢失 → --force 重装 → --uninstall」链路；半安装探针证明中途失败即可制造清单缺失这一前提；操作员看到 25/25 成功以为游戏树已干净，实际游戏启动仍加载 mod 或启动失败
- fix: install() 无论 sa/rio 是否已含条目都无条件记录 json action（记录现状而非记录变更），或 uninstall 前置校验启动清单是否被还原
- how to verify the fix: 重跑 install_force_probe.py，期望 second_manifest.sa_recorded=True 且 sa.byte_restored=True

### F-002 install() 无事务包裹且清单最后才写，中途失败留下无法卸载的半安装状态
- severity/confidence: **major / reproduced**  (confirmed)
- trigger: 安装过程任一 shutil.copy2 / write_json 抛异常（磁盘满、文件占用、权限）
- expected: 失败应回滚已写入文件，或至少留下可让 --uninstall 识别并清理的清单（intent F9：备份缺失必须报错而非假成功）
- actual: install() 全文无 try/except/finally，清单在 :241 才写；第 4 次写入注入 OSError 后 2 个 DLL 已复制、ScriptingAssemblies.json 已注入、清单不存在，--uninstall 直接 SystemExit: no installation manifest found，拒绝清理
- where: `install/install.py:241` write_json(p["manifest"], manifest, compact=False)
- probe: inject python .hunt/evidence/probe/install_abort_probe.py
- blast radius: 真实游戏目录半安装：Unity 启动清单引用了已复制的 DLL，游戏可能启动失败，只能手工清理或按 F-001 的 --force 路径重装（又落入上一条的残缺清单）
- fix: install() 用 try/finally 包裹全部写入步，失败时逆序回滚本次 actions 并输出明确错误
- how to verify the fix: 在合成树上注入第 4 次写入失败后期望：DLL 与清单注入被回滚、无残留

### F-011 ConfigOverrideEngine.Restore 部分写回失败仍清空全部基线并报「all changes reverted」
- severity/confidence: **major / traced**  (confirmed)
- trigger: 热重载关闭 mod（Reload disabled 分支 :438 ConfigOverrideEngine.Restore），某个 Baseline.Write 因目标对象被销毁/成员只读而抛异常
- expected: F-001 纪律「备份缺失必须报错而非假成功」：失败的基线应保留，日志明确报出未回滚成员，Reload 不得宣称全部还原
- actual: Restore 的 foreach 用 catch 记 Warn(:224-226)，但循环结束后无条件 Baselines.Clear()(:229)——失败成员的原值（唯一备份）被永久丢弃，该覆盖值再也回不去；:230 只报成功数，ModPack.cs:467 打印 all changes reverted。宿主只测 happy path（value=100），无任何 Write 失败注入
- where: `src/ConfigOverrideEngine.cs:229` Baselines.Clear();
- probe: trace 读 Apply/Restore/Baselines 全链 + grep harness 失败注入用例
- blast radius: 配置覆盖写回失败的场景：该 config 值永久丢失，游戏保持 mod 数值却显示已全部回滚
- fix: 仅当 restored == Baselines.Count 时 Clear，否则保留失败项并在 Reload 汇总里报出未还原成员
- how to verify the fix: 宿主注入一次 Write 抛异常的 Restore，期望失败基线仍在且 ready/日志含未还原计数

### F-013 Choose/Expire 把异常吞成一行 Warn 后卡片已被消费，不可重试
- severity/confidence: **minor / traced**  (confirmed)
- trigger: 选项 Resolve 或 OnExpire 内部抛异常（如 GameBridge 反射失败、容器未解析）
- expected: 失败应保留卡片或给可见反馈；失败与「本来就没有」必须可区分
- actual: Choose(:106) 先置 _current=null、清 HUD 文本，再 try Resolve(:109)，catch 只 Warn「decision option failed」；Expire 同形状(:90-95)。玩家看到卡片消失、数值未变，无法重试，也无重试入口
- where: `src/DecisionPanel.cs:106` _current = null;
- probe: trace 读 Choose/Expire 全文 + grep 失败字符串测试覆盖
- blast radius: 所有走面板的结算（夜间卡、差事、派系）的异常路径：一次异常即丢失该次作答机会
- fix: 先执行 Resolve，成功后再消费卡片；失败时保留 _current 并在面板追加一行失败提示
- how to verify the fix: 宿主注入 Resolve 抛异常，期望卡片仍在面板且 Choose 可再次调用

### F-014 HUD 构建失败的 Error 级处理器不可达，只留一次性 Warn 并逐帧静默重试
- severity/confidence: **minor / traced**  (confirmed)
- trigger: 真实 Mono 环境里 uGUI 构建中途抛异常（反射 Set 失败、PNG 损坏）
- expected: ModPack.cs:351 的 Error("deferred HUD build failed", e) 应带堆栈告知玩家 HUD 挂了
- actual: ModPackHud.Apply(:97-156) 把整个构建包在自己的 try/catch，catch 只 WarnOnce 一次、置空 _root，不向外抛；Created 恒 false 使 MaybeCreateHud 下一帧再次 Apply，每帧重试每帧静默失败，外层 :351 永不可达
- where: `src/ModPack.cs:351` catch (Exception e) { ModPackLog.Error("deferred HUD build failed", e); }
- probe: trace 读 MaybeCreateHud 与 ModPackHud.Apply/RemoveAll 全链
- blast radius: 任意 HUD 构建失败的实机安装：日志只有一行无堆栈警告，之后每帧静默重试无任何诊断
- fix: Apply 的 catch 改为 rethrow（或在 catch 里直接 Error 带堆栈并停止重试计数）
- how to verify the fix: 宿主注入 Apply 抛异常，期望日志出现 deferred HUD build failed

### F-018 三个 postfix 部分失败时 _applied 仍为真，卡片照发但对应后果静默失效（ready 行 night=1 掩盖）
- severity/confidence: **minor / static-only**  (needs-review)
- trigger: 游戏版本变化使三个反射挂点之一签名不匹配或 Harmony.Patch 抛异常（当前语料三挂点全名/返回类型已核实全部匹配）
- expected: 挂不上的后果不应出现在卡片选项里，或至少在 ready 行/日志区分「挂了 2/3」与「挂了 3/3」
- actual: Patch() 的 type/method 为 null 时静默 return 0 且无日志；_applied=_hooks>0(:301) 只要一个成功即真，卡片照发；部分失败时 MarkTimed 仍写 _until 但无对应 postfix 读取。ContractPatches.Apply 无条件 _armed=true(:253) 并返回 1，ready 的 chores=1 同样不反映真实可发放能力（宿主探针恒 -1 时只剩 HoldNights 合格）
- where: `src/NightEvents.cs:301` _applied = _hooks > 0;
- probe: trace 三类型/方法全名与返回类型对照 + Patch() 失败分支覆盖检查
- blast radius: 版本漂移时的 8 张卡：玩家拿到承诺「干活变慢/多吃/尸潮更大」的卡片却无任何数值变化，日志无法区分
- fix: 任一挂点失败时跳过依赖它的卡片选项（或在 ready 行输出 hooks 明细与缺失名单）
- how to verify the fix: 宿主注入一个 FindType 返回 null，期望 ready 行可区分 hooks=2/3 且对应卡片被跳过

## user_visible -- 9
### F-005 默认配置下 HUD 的当日读数分支不可达：ContractBoard.Armed 被当作「有活动差事」
- severity/confidence: **major / reproduced**  (confirmed)
- trigger: 出厂 complete 配置（Contracts.Enabled=true）开局，进入没有进行中差事的任意时段看 HUD 第二行
- expected: ModPackHud.StatusLine 的注释与文案设计：无差事时显示「今日 | 天气… · 库房… · 夜里… · 画面…」随状态变化的当日读数；本轮用户明确要求文案去技术化且不要堆悬浮窗
- actual: StatusLine(:83) 以 if (ContractBoard.Armed) 提前返回，而 Armed 是整层启用（Contracts.cs:55 Arm 时置真）而非有活动差事；出厂配置下该分支恒不可达，无差事时永远显示固定的一句「今日没有差事 · 先把手头的事忙完」，:388 每 30 帧计算的四个实时入参全部被丢弃。宿主探针：Arm 后无差事时返回固定句，Disarm 后才返回「今日 | …」
- where: `src/ModPackHud.cs:83` if (ContractBoard.Armed) return ContractBoard.StatusLine();
- probe: run dotnet .hunt/evidence/probe/bin/Release/net8.0/IFZ.HuntProbe.dll (P6)
- blast radius: 所有启用差事层的玩家：精心设计的当日读数从不上屏，状态行长期是同一句话；四个实时读数（天气/库房/夜里/画面）白算
- fix: 把门控改为 ContractBoard.Active != null（有活动差事才让位给差事行），或让差事行与当日读数各占一行
- how to verify the fix: 宿主断言：Arm 但无 Active 时 StatusLine 必须包含「今日 |」；当前 Stage 30 断言先 Disarm 再取 idleStatus，恰好绕过该组合

### F-019 默认「单机」下点「开始联机」实际强制开房，与按钮/状态文案矛盾
- severity/confidence: **major / traced**  (fixed)
- trigger: 主菜单点「联机模式」，什么都不选（默认「单机」卡片高亮），点「开始联机」，看状态栏提示和写入的 modpack.json
- expected: 保持单机、联机关闭，或提示先选一种玩法
- actual: StartMode 收到被强制转换的 RoleHost，状态栏显示「开房已就绪…」；RoleOff 分支从 UI 永不可达；Draft.Role 默认即 RoleOff
- where: `src/MenuInject.cs:702` delegate { StartMode(_draft.Role == NetMenuConfig.RoleOff ? NetMenuConfig.RoleHost : _draft.Role); }
- probe: trace python .hunt/evidence/probe_ui_20261118.py
- blast radius: 所有首次打开联机面板、未主动选卡片的玩家
- fix: applied 2026-11-18: see .hunt/report-2.md
- how to verify the fix: (state the probe that must now pass)

### F-023 IP/端口输入框的 Text Area 无 RectTransform，viewport 赋值静默失败
- severity/confidence: **major / traced**  (fixed)
- trigger: 主菜单点「联机模式」，点 IP 输入框输入地址，看文字与光标
- expected: 输入框文字与光标正常显示，可点击输入
- actual: 「Text Area」由 new GameObject 创建且无 UI 组件，只有普通 Transform；Rect() 的 anchoredPosition/sizeDelta 对它静默失败，textViewport 赋 RectTransform 失败并只打日志
- where: `src/MenuInject.cs:1340` object area = NewGo("Text Area", go);
- probe: trace python .hunt/evidence/probe_ui_20261118.py
- blast radius: 联机面板两个输入框（IP、端口）
- fix: applied 2026-11-18: see .hunt/report-2.md
- how to verify the fix: (state the probe that must now pass)

### F-029 「送口粮/送弹药」成功后无提示无刷新，失败显示英文资源ID
- severity/confidence: **major / traced**  (fixed)
- trigger: 客机联机中点「送口粮 ×10」或「送弹药 ×10」，看按钮与屏幕反馈
- expected: 同面板兄弟按钮都有 Run+Refresh，认领还有 PushNotice；送礼成功应告诉玩家已送出，失败应说中文原因
- actual: 礼物按钮只 Run(GiftFood/GiftAmmo) 不 Refresh 不 PushNotice；CmdResult 成功分支只在 detail 含 base claimed 时提示；失败显示原始 'not enough res_food_rations'
- where: `src/NetMenus.cs:583` Button(panel, "送口粮 ×10", -85, -84, 270, 48, delegate { Run(GiftFood); });
- probe: compare diff NetMenus button handlers 576-589; grep OnCmdResult PushNotice
- blast radius: 所有客机每次送礼；无反馈导致重复点击 → 房主侧重复扣物资
- fix: applied 2026-11-18: see .hunt/report-2.md
- how to verify the fix: (state the probe that must now pass)

### F-030 给客机的提示仍让玩家按 Alt+E 认领 / Alt+H 看键，但所有热键已删除
- severity/confidence: **major / traced**  (fixed)
- trigger: 客机首次进联机局看引导提示；认领成功后看回执
- expected: 提示里的操作键必须真实可用；mod 已改为无热键全走面板按钮
- actual: 两处 PushNotice 仍写 Alt+E/Alt+H，但 NetPatches.cs:338-342 明确 No keybinds，src 无任何 KeyCode.E/H 绑定；用户按键无反应，不知道如何认领基地
- where: `src/NetPatches.cs:415` PushNotice("你还没有基地：走到一栋楼旁按 Alt+E 认领（Alt+H 看全部键）", 15f);
- probe: diff grep Alt+E|Alt+H|KeyCode.E|KeyCode.H modpack/src
- blast radius: 所有客机首次进入联机局必看错误引导；基地缺失会持续触发该提示且工作/战斗受限
- fix: applied 2026-11-18: see .hunt/report-2.md
- how to verify the fix: (state the probe that must now pass)

### F-006 「门口来了辆车」的 B 选项与到期结算都是零后果，cardsClean 断言用「A、B 同时为空」放过
- severity/confidence: **minor / reproduced**  (confirmed)
- trigger: 抽到该卡选「不交易，放他们走」，或放着不管让 OnExpire 结算
- expected: 研究文档与类注释承诺每张卡两个选项都落到真实数值（intent F3「每张卡都有真数值后果」）
- actual: Trader.B = new NightEffect[0] 是 8 张卡唯一空 B；Settle(kind,false) 走空数组，ApplyEffects 返回 0，不扣不看不记日志；宿主断言 cardsClean 只在 !a && !b 时判失败（RuntimeHarness.cs:2872），A 非空即通过。探针实测 b=0、applied=0、cardsClean=True
- where: `src/NightEvents.cs:107` B = new NightEffect[0] },
- probe: run dotnet .hunt/evidence/probe/bin/Release/net8.0/IFZ.HuntProbe.dll (P7)
- blast radius: 抽到该卡的玩家（确定性抽签 1/8）选 B 或放到期都毫无发生感，与文档承诺不符；同形状的「单侧空选项」未来变异也会被断言放过
- fix: 给 B 一个真实效果（例如「放他们走」换 1 份药，或小幅口粮损耗），并把断言改为 !a || !b
- how to verify the fix: 宿主断言改为单侧非空后重跑，期望对当前 Cards 数组变红

### F-020 游戏内联机面板指引引用不存在的按钮名「并开始」
- severity/confidence: **minor / traced**  (fixed)
- trigger: 联机关闭时在游戏内暂停菜单点「联机」，读面板说明，回主菜单按指引找「并开始」按钮
- expected: 指引中的按钮名与真实按钮一致
- actual: 主菜单实际按钮叫「开始联机」，没有「并开始」
- where: `src/NetMenus.cs:560` + "选开房或加入，再点「并开始」，然后正常进一局。\n"
- probe: trace python .hunt/evidence/probe_ui_20261118.py
- blast radius: 所有未配置联机、从游戏内联机面板读指引的玩家
- fix: applied 2026-11-18: see .hunt/report-2.md
- how to verify the fix: (state the probe that must now pass)

### F-021 联机面板所有按钮无条件显示「✓ 已发送」，失败与本地命令也报成功
- severity/confidence: **minor / traced**  (fixed)
- trigger: 联机后打开游戏内联机面板，点「尸潮压力 +」或「送口粮 ×10」，看按钮文字
- expected: 按钮反馈反映命令真实结果；命令失败时不显示成功
- actual: BindClick 在调用 onClick 前无条件把文字改为「✓ 已发送」；Run() 吞异常只写日志，按钮仍报成功；本地调整类按钮也被标成「已发送」
- where: `src/NetMenus.cs:929` SetText(txt, "✓ 已发送");
- probe: trace python .hunt/evidence/probe_ui_20261118.py
- blast radius: NetMenus 面板全部 10 个按钮
- fix: applied 2026-11-18: see .hunt/report-2.md
- how to verify the fix: (state the probe that must now pass)

### F-022 夜间事件「放着不管按最麻烦的算」与实际过期结算不符
- severity/confidence: **minor / traced**  (needs-review)
- trigger: 夜间事件「门口来了辆车」弹出时不按任何键，等 AnswerDays 到期，看实际结算结果
- expected: 按提示取代价最大/最麻烦的那种结果
- actual: 过期走 Settle(card.Kind,false)，与主动选 OptionB「不交易，放他们走」完全相同；OptionB 并非最麻烦（OptionA 才需拿 20 口粮换 25 子弹）
- where: `src/NightEvents.cs:259` Hint = "按住 Alt 按数字选；放着不管，就按最麻烦的那种算。"
- probe: trace python .hunt/evidence/probe_ui_20261118.py
- blast radius: 全部夜间事件卡片共用该 Hint 与同一过期分支
- fix: (not proposed)
- how to verify the fix: (state the probe that must now pass)

## wiring_reach -- 3
### F-007 BepInEx 模式接受并回显 --profile，但运行时只释放内嵌的 complete 配置
- severity/confidence: **major / traced**  (confirmed)
- trigger: 按文档运行 python install.py --bepinex --profile hardcore|performance-first|vanilla-plus 并启动游戏
- expected: 安装器回显的 profile 必须等于游戏实际加载的配置（build_manifest.py:72 还对外宣称 3 switchable profiles）
- actual: compile.py:51 只嵌 config/modpack.json（DLL 资源表实测只有这一个配置资源）；install_bepinex 明确 SKIP config 复制且无任何 profile 落盘写点；EnsureConfig 只释放内嵌的 complete；ModPackConfig.Load 读的正是该文件。所选 profile 只被写进 manifest 并在 verify 时回显，C# 运行时不读 manifest
- where: `install/install.py:275` SKIP config/art (embedded, auto-released on first run)
- probe: trace 只读扫描 modpack/bin/IFZ.ModPack.dll 嵌入资源名 + 全链 grep
- blast radius: 全部 BepInEx 安装用户：三档难度与 vanilla-plus 的整层开关全部静默退化为 complete，还得到 verify 的误导性确认
- fix: BepInEx 安装时把所选 profile 的 JSON 复制进插件目录（与 DLL 同级的 IFZ.ModPack/），或在 args.profile != complete 时给出明确警告/拒绝
- how to verify the fix: 在合成 BepInEx 树上 --bepinex --profile hardcore 安装后检查插件目录配置，期望内容为 hardcore 数值

### F-008 禁用 mod 后 HUD 被每帧泵立刻重建，Reload 的 teardown 形同虚设
- severity/confidence: **major / traced**  (confirmed)
- trigger: 关卡进行中把 Enabled 改为 false 后热重载（ModPackBootstrap.Reload 的 disabled 分支）
- expected: Reload disabled 分支 :463 调 ModPackHud.RemoveAll 后覆盖层应消失且不再出现（intent F7，历史 F-003/主菜单 HUD 事故的同类防护）
- actual: Update() 顶部没有 cfg.Enabled 守卫，SafeTick("hud") 每帧调 MaybeCreateHud(_config)；MaybeCreateHud(:340) 只检查 cfg.Hud.Enabled 而从不检查 cfg.Enabled；GameStarted() 在关卡内为真，ModPackHud.Created 刚被 RemoveAll 置 false，下一帧 :350 重新 Apply 并常驻
- where: `src/ModPack.cs:340` if (cfg == null || cfg.Hud == null || !cfg.Hud.Enabled) return;
- probe: trace grep Update/MaybeCreateHud/RemoveAll 全链 + 读 disabled 分支
- blast radius: 所有热重载关闭 mod 的玩家：mod 显示已禁用，HUD 三行与决策浮层仍在关卡上持续可见
- fix: MaybeCreateHud 开头补 !cfg.Enabled 即返回；或 disabled 分支销毁 ModPackRunner 组件
- how to verify the fix: 宿主断言：模拟 cfg.Enabled=false 后连续两帧驱动 Update，期望 ModPackHud.Created 保持 false

### F-010 Stage 30 回归门整体绕过真实驱动链：断言与静态契约全部假绿
- severity/confidence: **major / traced**  (confirmed)
- trigger: 运行 python modpack/tests/run_regression.py 并据其判定 F3/F5 实机可用（CI/发布前）
- expected: 项目纪律「断言必须能抓住改回旧写法的变异」；断言应从 Apply -> SafeTick(Tick) -> GameBridge 读数 -> DecisionPanel.Push/Tick/Expire -> GameBridge 资源的端到端链验证
- actual: Stage 30 全部宿主断言直接调纯静态方法并喂人工常量，从不调用任何 Patches.Apply/Tick，_applied/_armed 在测试中从未置位；「moves two real resources」断言读的是无条件 EffectSink、「pays a real reward」走 RewardSink 测试缝（真实 Pay 分支被短路）；静态契约只做源码子串匹配（:458-470），preset 契约只校验 Disturbance.Enabled 而从不读 Contracts 的产出值；F-008 游标名单（:281-290）不含两个新层；Stage 12/13/14 读的是生成器自评的 preset-validation.json。全部 71 条在上述每一处都 PASS
- where: `tests/RuntimeHarness.cs:2924` DisturbancePatches.Settle(NightCard.Trader, true, 100f);
- probe: trace grep 'Patches.Tick|Patches.Apply|DecisionPanel.Expire' tests/RuntimeHarness.cs -> 0 命中
- blast radius: F3/F5 的全部新增断言对实机可达性零保证；本轮 4 个 reproduced 缺陷（P1/P2/P6/P7）全部在这条门禁下绿灯通过，与 Stage 29 剧情层假绿同型
- fix: 为每个新层补一条经 FactionPatches.Tick/DecisionPanel 全链驱动的端到端断言，并让静态契约升级为行为断言（如 Expire 调用点归属）
- how to verify the fix: 宿主新增「faction-off 下夜间卡过期」断言：期望当前源码变红，修复 F-003 后变绿

## timing_concurrency -- 6
### F-025 大城市存档加载时，每个 tile 重复 5 次 MethodInfo 反射查找且无缓存
- severity/confidence: **major / traced**  (needs-review)
- trigger: 加载大城市存档，用 CPU profiler 观察加载阶段 MethodInfo/GetMethod 占比
- expected: GetCachePath/GetFileName/FileExists 的 MethodInfo 在循环外解析一次复用
- actual: ReadTile 方法体内对每个 tile 执行 5 次 cacheType.GetMethod，由 LoadAllTiles 的 for 循环按 tile 调用 total 次，合计 5×total 次反射查找
- where: `src/LoadSpeed.cs:419` MethodInfo getCachePath = cacheType.GetMethod("GetCachePath", BindingFlags.Public | BindingFlags.Instance);
- probe: trace python .hunt/evidence/probe_ui_20261118.py
- blast radius: 所有读档，随地图 tile 数线性放大
- fix: (not proposed)
- how to verify the fix: (state the probe that must now pass)

### F-026 大城市存档加载时一次性发起 total 个并发磁盘读任务，无并发上限
- severity/confidence: **major / traced**  (needs-review)
- trigger: 加载大城市存档，观察加载期间磁盘队列长度、线程池与内存峰值
- expected: 对同时读盘数设并发闸门（如 SemaphoreSlim）
- actual: LoadAllTiles 用 new List<Task<TileBlob>>(total) 一次性 Add total 个 ReadTile 任务，await Task.WhenAll(reads)，无并发限制
- where: `src/LoadSpeed.cs:342` List<Task<TileBlob>> reads = new List<Task<TileBlob>>(total); for (int i = 0; i < total; i++) reads.Add(ReadTile(...)); TileBlob[] blobs = await Task.WhenAll(re
- probe: trace python .hunt/evidence/probe_ui_20261118.py
- blast radius: 所有读档，尤其 tile 多、机械硬盘或低内存机器
- fix: (not proposed)
- how to verify the fix: (state the probe that must now pass)

### F-015 ReapplyIntervalSeconds 周期重放只回放 config+perf 两个引擎，F-003 在定时器路径残留
- severity/confidence: **minor / traced**  (confirmed)
- trigger: 在 modpack.json 设 ReapplyIntervalSeconds>0，运行中修改任一非 config-overrides 的 Section
- expected: 字段注释(:235)「>0 = re-apply periodically」与 F-003 修复语义：周期重放应像 Reload(:471) 与 Boot(:504) 一样 ApplyAll 全引擎
- actual: Boot 的周期循环 :518-519 只调 ConfigOverrideEngine.Apply 与 PerformanceEngine.Apply，其余约 24 个层 Apply 从不在此路径重放；F-003 静态契约(:119-120)只断言 runner 文本含 ApplyAll(); 字符串，不检查循环体用了什么
- where: `src/ModPack.cs:518` ConfigOverrideEngine.Apply(_config);
- probe: trace grep ApplyAll/ConfigOverrideEngine.Apply/ReapplyInterval 全链
- blast radius: 启用周期重放并热改配置的用户：除配置覆盖与性能外的全部层整个会话不响应改动（F-003 原始症状换入口复发）
- fix: 循环体改为 ApplyAll()（与 :471/:504 同一入口），并让静态契约检查循环体内容
- how to verify the fix: 宿主/静态契约：循环体内必须出现 ApplyAll 调用而非两个单层 Apply

### F-016 EnsureTime 解析前置 _timeResolved=true 且不重试，一次未命中让整局用单位不一致的哨兵
- severity/confidence: **minor / traced**  (confirmed)
- trigger: 首次触达 GameBridge.Now/Day/Hour 时 TimeController 程序集尚未加载（启动早期/特殊安装）
- expected: 与同文件 Stockrooms(:258 每 5 秒重试) 及 ConfigOverrideEngine.FindConfigsType(:436 每次重查) 一致地重试；降级时 Now/Day/Hour/HourSeconds 同单位且 F-008 回退可检测
- actual: EnsureTime(:56-59) 先置位再 FindType，未命中后只有 GameBridge.Reset（ApplyAll/Reload 才调）会复位；整局用 Now=Time.time（真实秒、单调）、Day=1、Hour=0、HourSeconds=60f——Now 单调使 F-008 回退判定永不成立，且 Now 与 HourSeconds 在 NightEvents.cs:203 等处被直接换算，单位口径不同
- where: `src/GameBridge.cs:57` _timeResolved = true;
- probe: trace 读 EnsureTime/Now/Day/Hour/HourSeconds + sibling 重试实现对照
- blast radius: 反射首触失败的安装：所有依赖游戏时钟的层整局用错误单位、读档回退保护失效
- fix: 未命中时按 Stockrooms 的 5 秒节流重查；Now 的 fallback 改为与 HourSeconds 同单位（如 0）
- how to verify the fix: 宿主注入 FindType 返回 null，期望数秒后能恢复解析而非整局哨兵

### F-024 诱饵系统启用后，每帧通过反射 Invoke 检查小队存活并重建 HUD 字符串
- severity/confidence: **minor / traced**  (needs-review)
- trigger: 游戏内启用诱饵系统并选中小队开始引诱，保持激活，观察帧率与 GC 分配
- expected: 每帧路径只读缓存字段，无反射 Invoke、无字符串拼接
- actual: Tick 每帧调用 SquadAlive() 对缓存 MethodInfo 执行 _isEmpty.Invoke；StatusLine() 每帧字符串拼接并 SetDecoyLine；GameBridge.Alive/PositionOfSwarm 每次未缓存 GetProperty/GetField
- where: `src/DecoySystem.cs:407` DecoyControl.Tick(_s, GameBridge.Now, SquadAlive(), delegate (float amount) { return GameBridge.ConsumeResource("res_ammo", amount); });
- probe: trace python .hunt/evidence/probe_ui_20261118.py
- blast radius: 所有启用并激活诱饵的会话
- fix: (not proposed)
- how to verify the fix: (state the probe that must now pass)

### F-027 联机主机模式下每帧为工地结算与建筑认领分配新 List，即使结果为空
- severity/confidence: **minor / traced**  (needs-review)
- trigger: 开启联机主机并保持有工地在建/建筑认领活动，观察每帧 GC 分配
- expected: 仅在有结果时分配，或复用集合
- actual: NetPatches.TickInner 每帧调用 NetBuild.Tick 与 NetAdopt.Tick，两者无论是否有结果都 new List
- where: `src/NetAdopt.cs:298` List<int> finishedSites = NetBuild.Tick(Time.unscaledDeltaTime);
- probe: trace python .hunt/evidence/probe_ui_20261118.py
- blast radius: 所有联机主机会话，每帧持续
- fix: (not proposed)
- how to verify the fix: (state the probe that must now pass)

## Coverage ledger

| cell | status | calls/floor | findings | evidence |
|---|---|---|---|---|
| data_flow/src#1/8 | CLOSED-FINDINGS | 35/8 | 0 | Explore-7 lens hunter: config→game value chain + NetCmd wire fields traced, 2 candidates ( |
| state_lifecycle/src#1/8 | CLOSED-CLEAN | 20/8 | 0 | Explore-5 traced decision/combat/resume lifecycle across 3 producers; F-008 rewind guards  |
| chain_contract/src#1/8 | CLOSED-FINDINGS | 39/8 | 0 | Explore-5 area hunter: self-check overlay / gift feedback / stale Alt+E notices; decision  |
| error_path/src#1/8 | CLOSED-FINDINGS | 35/8 | 0 | Explore-7 lens hunter: 118 empty-catch leads from wiring_sweep, examined user-reachable pa |
| user_visible/src#1/8 | CLOSED-FINDINGS | 50/8 | 0 | Explore-3 lens hunter: 143 UI entry points + 369 Chinese strings enumerated, 5 candidates  |
| wiring_reach/src#1/8 | CLOSED-FINDINGS | 18/8 | 0 | wiring_sweep 10 orphan-file leads examined: all are reflection-registered Apply() layers ( |
| timing_concurrency/src#1/8 | CLOSED-FINDINGS | 48/8 | 0 | Explore-4 lens hunter: 57 per-frame entry points enumerated, 4 candidates (decoy reflectio |
