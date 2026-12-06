# 总部确认失效与恢复闭环

## 范围与基线

- 接续 guest-cross25 的 GX25-05。工作仓为 `C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev`，版本保持1.3.6，main包含协调中的未提交修复。
- 本分线仅修改 `modpack/src/NetHeadquarters.cs`、`modpack/tests/FullAuditHqClaimRecoveryRegressionTests.cs`，以及自有 `.hunt/full-mod-audit-136-20261205/hq-final27/` 工程/证据和本报告。未改共享RuntimeHarness、NetMenus、NetPatches、正式产物或清单，未提交/部署。
- 沿用仓库 `decompiled/Ifz/Controllers/HqSetterController.cs`、`Controllers/HqSelectionKeyboardController.cs`、`GameInput/CursorsManager.cs`、`UI/Clock/TimeSpeedSetter.cs`，未重新反编译。

## 根因与修复

### 已成功请求的总部在原生确认前失效

客机经原生选择发出claim，房主成功ACK使通用待回执队列移除请求；但总部层独立的pending仍等待同一个key。随后总部死亡、换主或被另一总部替代时，旧状态机一直返回，原生选址、暂停和操作锁无法结束。旧红证据 `guest-cross25/hq-red.log` 为5/9，四条失败证明状态与恢复入口未释放。

原生 `OnSelectionDenied` 只清除当前楼宇的改造展示、弹窗暂停和选中状态，仍保留选址模式。修复先解除mod pending，调用该原生拒绝路径，再调用既有CancelNative解除游戏暂停、时间切换锁、全楼宇选择锁、原生HUD阻塞，恢复键盘、鼠标、迷雾与图层。随后发布带代际和notice身份保护的原生恢复提示及Mod操作重试入口；旧成功ACK和旧提示按钮不能影响下一次请求。

### 不能只比较ACK之后的新名单

前一修复只在成功ACK时记录roster序号；失效roster先到、成功ACK后到时序号已相等，仍然卡住。简单改成“请求后有任何名单就失败”也不成立：房主ACK是控制消息，可先于排队中的世界名单送出，旧名单可能尚未包含新总部；原址重建时旧名单还能带着此前的退役/毁坏记录。

最终在发请求时记录roster边界和原目标的owner/alive/fallenDay，记录是否见过该请求对应的活总部。只有见过活总部后消失，或请求后出现新的死亡/换主/退役终态，才能认定已失效。目标尚无记录、旧总部仍在、原址旧墓碑未改变以及活记录仅缺本机镜像，都继续等权威数据。房主本地执行直接使用权威状态，无需等远端名单。

### 恢复提示出现后又自动打开选址

失效清理把selecting置false后，下一帧发现本机没有总部便自动BeginSelection，再次锁住游戏，恢复提示形同虚设。新增明确的等待玩家重试状态，自动Tick不能绕过它；显式重试或新的场景边界解除。关闭提示保持游戏解锁，Mod操作里的重试仍有效。

### Unity已销毁对象仍通过C#空值判断

Base.Structure为object，旧 `mine.Structure == null` 不使用Unity的存活语义。已销毁镜像仍可能进入原生OnSelectionConfirmed。现使用GameBridge.Alive，等待正常镜像绑定后才完成确认。

### 房主本地重建的重试分流

失效清理会清除selectionRequested，原RetrySetup据此把房主送去“仅绑定总部”，没有重新选择。恢复阶段现在显式决定按钮文案和重试分流；房主的本地重建失效后无需远端roster，也能一次打开新的选择流程。

## 测试隔离与契约

正式测试不再声明全名 `DecisionPopup.PopupButtonSettings`、`GameInput.GameKeysController`、`GameInput.CursorsManager`。这些全局假类型会影响同程序集其他测试的反射探测。现在使用测试内部类型，在fixture范围内映射ReflectionUtil缓存和DecisionPanel设置，finally恢复原缓存、程序集计数、弹窗绑定与总部回调。构建警告恢复到现有22项，没有为测试添加生产注入入口。

夹具与原生形状核对：Buildings是属性；PauseController是公开字段；键盘管理器用无参泛型SetKeyboardController；SelectDefaultCursor无参数；Unity Destroy后对象仍有C#引用但按引擎语义失活。替换总部场景通过真实NetBases.Register保留旧总部退役历史，不再用省略全部旧历史的伪名单支撑结论。

## 实际验证

所有以下HQ-final27运行编译当前真实 `modpack/src/*.cs` 和 `modpack/tests/*.cs`，输出仅在分线bin/obj。旧standalone工程的自建NetBases/DecisionPanel等替身不作为最终验证来源。

| 证据 | 实际结果 | 解释 |
|---|---|---|
| red-build.log / red.log | 0错误/22警告，6/15 | 新时序/自动重开红测，含4条恢复按钮夹具前置错误；如实保留，不将其算产品失败 |
| red2-build.log / red2.log | 0错误/22警告，11/17 | 纠正弹窗绑定失败次数前置后，6条真实失败：ACK前失效3、恢复自动重开2、销毁镜像1 |
| green-build.log / green.log | 0错误/22警告，130/132 | 剩一条旧替换名单夹具不符及一条主线交易旧提示断言 |
| host-red-build.log / host-red.log | 0错误/22警告，17/18 | 房主本地重建失效后的重试只绑定、不选址，实际红测 |
| final-build.log | 0错误/22警告 | Rebuild、UseSharedCompilation=false，耗时33.56秒 |
| final.log | 132/133 | HQ18/18；Home、DecisionRecovery、GuestFlow、ConnectionJourney邻接114/115 |
| final-hq.log | 18/18，exit0 | 最终冻结候选HQ专项再次单独执行 |

`final.log` 唯一未通过项是 Guest flow: convoy success is visible only after its host acknowledgement。测试仍期待“车队已出发”，主线已按用户新合同显示“贸易提案已发送，等待 host 接受”。已向主会话报告，由其更新对应旧交易断言；本分线未改该测试。不存在未报告的HQ失败。

- final邻接运行：2026-12-06T23:05:15左右至23:05:16.9557143+08:00，确切开始时间见final.log首行。
- final-hq结束：2026-12-06T23:07:39.5482574+08:00。
- `git diff --check -- modpack/src/NetHeadquarters.cs modpack/tests/FullAuditHqClaimRecoveryRegressionTests.cs` 退出0，仅提示Git后续会将LF换为CRLF。
- 验证覆盖生产状态机和按原生契约构造的交互边界，未启动Unity进行本条场景现场操作；主线统一候选完整门禁与运行验收仍由主会话执行。

## 冻结哈希与重现

| 文件 | SHA256 |
|---|---|
| NetHeadquarters.cs | B6DEC6649F1FDF9792A9EAB278041FF304FB2FC4CD3140944E189FF86F1646F8 |
| FullAuditHqClaimRecoveryRegressionTests.cs | 923ACEF45DC9880E5231490D54B5820BA03A92730ABA828CE071CF8F640D292C |

```powershell
& tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/hq-final27/HqFinalProbe.csproj -c Release -t:Rebuild -p:UseSharedCompilation=false
& tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/hq-final27/bin/Release/net8.0/HqFinalProbe.dll
& tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/hq-final27/bin/Release/net8.0/HqFinalProbe.dll --neighbors
```

主线需要将 `FullAuditHqClaimRecoveryRegressionTests.Run(Check)` 接入共享正式入口，然后在合并分支后的统一候选复验。
