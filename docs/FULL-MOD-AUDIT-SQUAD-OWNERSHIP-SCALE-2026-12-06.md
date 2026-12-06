# 小队归属扫描专项

## 结论与根因

`NetPatches.HostBroadcast`（`modpack/src/NetPatches.cs:3579`）每帧调用 `NetHost.AttributePlayerSquads`。旧实现每次重新解析 `Squads` 属性，并遍历所有小队及其全部 `Characters`；对每名队员调用 `NetPopulation.AttributedOwner`，重复读取稳定人物 ID 并查归属表。稳定场景的工作量因此是每帧 O(小队数 × 队员数)，而同步入口无需等待或发送新包才会暴露问题。8 人房间上限见 `NetPeerRegistry.MaxPeers`。

原生语料确认 `Group.Characters` 是成员列表视图（`decompiled/Ifz/Gameplay/Units/Group.cs:474`），成员增删更新 `CharactersNumberChanged`，交换成员会触发 `OnCharactersSwaped`（同文件事件声明及 `AddCharacter`、`RemoveCharacter`、`SwapTwoMembers`）。这提供了按真实名单变化更新归属的边界；人物归属表则在 `NetPopulation.Bind` 首次登记身份时变化，`Reset/Import` 会替换整表。

## 修复

- `NetHost` 每支当前小队保存解析后的归属，并订阅原生成员数变化与成员交换事件。稳定广播只检查当前小队引用、缓存状态和 handle，不逐人反射读取 ID。小队首次出现或成员变化时仍完整计算所有成员，保持混合归属沿用现有处理规则。
- `NetPopulation.OwnershipRevision` 在新身份登记及归属表重置时递增。归属存档恢复或首次登记新居民会让下一次归属调用重算现存小队；不加入时间轮询或同步延迟。旧绑定没有成员变化事件时，每次仍执行原全扫描以保留正确性。
- 小队离开控制器列表、场景解析消失或 `NetHost.Unbind` 时解除事件订阅并清除对象缓存。新建、读档后复用 handle、成员数不变的替换、迟到归属登记都在下一次 `AttributePlayerSquads` 调用重新求值。

本专项修改 `modpack/src/NetHost.cs`、`modpack/src/NetPopulation.cs`，新增 `modpack/tests/FullAuditSquadOwnershipScaleRegressionTests.cs`。NetPopulation 文件已有其他未提交审计修改；本专项只增加 revision 属性及首次 Bind、Reset 的递增。没有修改共享 RuntimeHarness、NetCombat、NetView、NetPeerRegistry 或 NetUnits。

## 红绿与可观察断言

独立宿主 `.hunt/full-mod-audit-136-20261205/squad-ownership/` 将实际 `modpack/src/*.cs` 和 `modpack/tests/*.cs` 编入独立 .NET 8 probe，SDK `8.0.427`，使用 `tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/squad-ownership/SquadOwnershipProbe.csproj -t:Rebuild -v:q`。新用例从真实 `NetHost.AttributePlayerSquads`、`NetPopulation`、`NetCmd` 和 `NetGroups.Apply` 边界检查可观察行为。

旧实现的红测见 `red-run.log`：13 项中 10 项功能检查通过，3 项稳定规模断言失败。120 次稳定调用的队员 ID 读取分别为 15,360（8 座位 × 4 队 × 4 人）、245,760（8 × 8 × 32）、122,880（8 × 32 × 4，另有 1,000 条居民归属记录）；所有成员遍历次数相同。

最终重建与绿测见 `final-build.log`、`final-run.log`：构建 0 错误、23 项警告；专项 16/16 通过。8 座位 × 1 队 × 8 人、8 × 4 × 4、8 × 8 × 32，以及 8 × 32 × 4 加 1,000 条居民归属记录的首次归属读取了各自小队实际成员（64、128、2,048、1,024 次）；随后 120 次稳定调用全部为 0 次成员 ID 读取、0 次成员枚举。该宿主计时分别为 1.283 ms、1.139 ms、1.590 ms、5.357 ms；它们是本地 .NET 离线测量，不能换算成 Unity 帧率或真实游戏 CPU 改善。

功能断言还验证：同人数换人立即改变命令归属；旧 handle 错标可按稳定身份纠正；相同名单导入新归属后下一次调用修正；迟到 Bind 后下一次调用修正；混合玩家归属不会窃取小队；小队退出/重入、换房和场景释放恢复订阅正确；缺少原生成员事件的绑定保留全扫描；编码后的 Groups 状态及客机 `NetGroups.Apply` 镜像出新 owner。

## 其余检查与限制

完整独立宿主运行从 `2026-12-06T17:59:27.0039894+08:00` 开始，执行 2,423 条 `PASS` 后在既有 `FullAuditCombatTradeRegressionTests.WoundFallback` 的 `finally`（`modpack/tests/FullAuditCombatTradeRegressionTests.cs:43`）抛出 `FieldAccessException: Cannot set a constant field`。它遍历保存字段时把 `const BindingFlags` 当作可写字段恢复；本专项未修改测试入口或该夹具。完整宿主结果因此不是通过。

当前 1.3.6 语料含有订阅所需原生事件；若运行时没有该事件，代码为正确性退回全量成员扫描，性能改善不适用于该运行时。当前每帧仍遍历控制器内的小队引用以发现新增/退场对象；本专项消除的是每帧的成员级反射与归属扫描。没有在真实 Unity 游戏或双机房间测量。

最终证据关联 SHA-256：`NetHost.cs` `99EC8C25CFBE190EAB60B6A316B128B076A94C5AA6D5ADB858D4DB19BB9BE28B`；`NetPopulation.cs` `317823CA2A6A4BA783CEEFA1D37A7ECB3B7C10D6DB05A4B7551166D22297EA39`；专项测试 `9738CEC52BE09EBC4750409C755BC8021BAF97B770A28634DB29C1FFEE225C45`；probe DLL `E8F001528602EBA9C4838FC0C1A57EDE4B631D122A72697C47C77CE6E5B959BC`。
