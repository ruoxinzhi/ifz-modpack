# 接管、总部与人口初始化生命周期深审

## 范围与状态

- 审查 `NetAdopt` 全文件，贯通 `NetBuild.AttachPurse/CompleteOwnedStructure`、`NetEconomy.BindStructure`、`NetCoop.BindStructure/ForgetStructure`、`NetBasesPatches.ClaimBuilding`、`NetHeadquarters` 选择/确认/重试与 `NetPopulation.Seed/EnsureInitialized`。
- 原生依据为现有 `AdaptController`、`Building`、`Structure`、`StructureStateMachine`、`ConstructingState`、`BuildingConstructingState`、`BuildingExtraAdaptingState`、`BuildingAbandonedState`、`HqSetterController`、`StartAdaptHqCursor` 与 `SquadsCreator`，不重复反编译。
- 已新增 `FullAuditAdoptionLifecycleRegressionTests.cs` 的 10 个生产入口用例。主会话已接入 selector 并观察 `adoption-lifecycle-red.log`：10/10 失败。随后修改 `NetAdopt.cs` 与 `NetBasesPatches.cs`，隔离输出构建后 `adoption-lifecycle-green-01.log`：10/10 通过。
- 隔离构建使用 `.hunt/full-mod-audit-136-20261205/adopt-obj/` 与 `adopt-bin/`，不写共享 harness 输出；实际构建 12 个警告、0 个错误。首次 `--no-restore` 缺隔离 assets，随后在相同隔离路径还原构建通过。

## AD01：启动事务的失败清理缺失

### 完整改造

`NetAdopt.Start` 查找目标后，依次 `AttachPurse`、`BindStructure`、`AdaptController.StartFullAdapt`、记录 `Claim`。原生完整改造首先改材质/目标值，然后 `Building.StartAdapt`，后者有自己的 `CanAdapt` 条件且可能无操作返回。原生状态切换会先设置当前状态，再执行退出/进入回调，因此异常可能发生在原生已部分生效之后。

旧保护只把适配控制器查找前移；没有记录和恢复原生库房依赖、刚新增的归属，亦不要求创建施工任务。调用抛异常时返回失败而遗留归属/库房；调用无操作且 `BuildWork == null` 时反而创建空 `Claim`，下次 Tick 的空任务分支会进入 `Finish`。

### 局部/追加改造

`StartPartial` 先绑定归属和库房，才检查材质、样式签名、局部组件、追加入口与位置。材质缺失、追加入口缺失及后面的失败均直接返回，没有撤销前面的写入；样式/目标几何也可能已改变。

### 新红测试计划

1. 完整改造在原生开始前抛错，拒绝必须恢复原归属及所有原有库房依赖，不产生 Claim。
2. 局部改造缺材质，在任何归属/库房修改前拒绝。
3. 原生无操作不能变成空 Claim，更不能在 Tick 后自动宣称接管完成。
4. 追加接口不存在时，不改动既有目标比例、方向、归属或任务。

### 修复机制要求

- 将可预检的控制器、组件、位置、反射签名检查移到修改前。
- 从实际原生状态和原生任务判定是否已进入有效施工，不用“调用未抛异常”判断成功。
- 对未进入施工的拒绝恢复本次新增的归属及原有库房依赖；不能销毁原城市楼。对已形成有效施工但末端呈现回调抛错的情况保留并跟踪真实任务，避免报告失败后留下无人跟踪的工地。
- 原生状态已经切换但没建出任务的中间失败需要走原生状态退出/恢复，不能仅把私有状态字段写回或清理 mod 字典。

## AD02：施工轮询混淆异常、取消与完成

- `NetAdopt.Tick` 对任意异常直接 `Claims.RemoveAt`。一次原生属性读取或 worker 反射异常，会丢掉仍在施工的任务、完成通知与保存记录。`NetBuild.Tick` 已有保留真实任务的有界报告/重试语义，接管路径没有沿用。
- 没有 `GameBridge.Alive` 和原生取消状态检查。原生完整改造取消会进入 `Abandoned`；`BuildWork` 原引用仍可能留在建筑/Claim 中，旧轮询继续持有并尝试执行它。
- 原生追加改造的 `OnDone` 与 `OnDeleted` 共享 `HandleExtraAdaptationEnd`，都会回到 `Completed`。仅看建筑 `IsDone` 无法分辨成功追加与取消，旧轮询会把取消记录为成功接管。
- 空任务与完成共用 `Finish`，会把未开始/失败的施工误当完成，或者在缺少任务时直接认领城市建筑。

### 新红测试计划

5. 临时 `IsDone` 读取失败保留同一 Claim，恢复后只完成一次、不重开原生工。
6. 完整改造取消退休 Claim，原城市楼不被标记为完成或继续占有。
7. 追加取消保留原有建筑归属，退休任务且不发虚假的 `OpAdopted` 完成。
8. Unity 已销毁目标释放 Claim，不永久持有原生包装对象。

## HQ01：前置条件在不可逆原生修改之后检查

`ClaimBuilding` 先 `AttachPurse`，后查总部蓝图和样式；再 `BindStructure`、原生 `AdaptImmediately`、`CompleteOwnedStructure`，最后才 `NetPopulation.EnsureInitialized` 和 `NetBases.Register`。

- 缺总部蓝图时仍已把原城市楼全部库房依赖切给认领者。
- 独立人口钩子未就绪是可提前判断的服务条件，却在原生已转换总部并认领后才拒绝，留下 mod 基地表未登记的原生总部。
- 当前 `alreadyHq && assigned == owner` 保护允许重试同一栋楼时跳过重复改造；`SeedState` 按玩家保存进度，已有居民不会全部重复生成。这是有效保护，修复不能破坏。
- 核对原生选择器后，排除了“重试总部必因 `CanAdapt == false` 无法再次选择”的早期猜想：`StartAdaptHqCursor` 实际依据 `FirstHqPossibility`，不是 `CanAdapt`。不能据此宣称已确认不可重试。

### 新红测试计划

9. 缺总部蓝图时建筑保持原库房和原归属。
10. 独立人口钩子未就绪时，在原生转换前拒绝，不留下半登记总部。

## 继续核对的具体边界

- 人口创建中途失败后，拒绝、原生总部、未登记基地与下一次换楼认领之间的恢复策略；不能只修提前检查就认为整个总部事务闭环。
- `Seed` 已逐人记数，但 `Bind` 成功计数后 `SetHouse` 抛错，重试能否补齐该居民的住所/库房。
- `EnsureInitialized` 将原生小队返回 null 也算进 `SquadAttempts`；需按原生缺工语义区分合理不足与暂时服务失败，避免无条件重复赠小队或静默永久少队。
- 追加改造取消后，真实几何状态/费用由原生负责恢复；mod 退休任务时不能把已完成建筑当新接管建筑删除归属。
- 存档恢复仅靠声明的目标/任务引用时，对已取消、已完成、改换任务和原生对象 ID 重用的判别。
- `NetAdopt.Unbind` 未清除 `_partialBound` 反射缓存；类型固定的同一进程下不构成已确认缺陷，缺绑定恢复或场景组件更换需单独核对，不按字段名推断。

## 用例运行

主会话已加 `--full-audit-adoption-lifecycle-only`。用例只有测试侧原生边界模型，不使用生产专用测试入口。

## 本次生产修复

- 完整/局部入口先完成组件、样式、原生接口和位置预检。记录城市楼原有状态、蓝图、几何、归属与库房依赖；未形成原生工时走原生状态恢复，再还原原有绑定。不会以销毁城市楼作为回滚。
- 只有有效原生施工/已完成原生工才登记 Claim。原生末端回调抛错但真实任务已经生成时，记录该真实任务并保留推进；不伪称拒绝后留无主任务。
- Tick 区分原生完成、追加取消、完整取消、销毁和临时异常。异常仅报一次并保留任务；退休不发成功消息；完整取消恢复未接管楼，追加取消保留已完成建筑归属。
- 总部蓝图、样式与已知人口钩子就绪条件检查前移到库房改写和原生转换之前。
- `SaveData` 恢复 Claim 同时保留稳定 Key，用于死亡/取消清理。

## 首轮当时未闭环

- 10 项通过不覆盖所有原生状态进入中途异常、恢复回调本身抛错、人口已创建后总部失败等链路。这些具体未决保持在上文，不能因专项通过而标成全链完成。
- 既有 `NativeFixRegressionTests.PartialBuilding` 只提供 `IsDone` 与裸 `object BuildWork`，缺少真实原生 `IsConstructing`。新的有效施工判断可能揭示该夹具缺口，整合回归若命中应按语料补齐夹具，不在生产逻辑放宽成“只要有 object 就算施工”。

## 第二轮失败证据（2026-12-06）

- 依据原生 `Structure.IsConstructing/IsExtraAdapting` 均来自状态机，已补齐既有 `NativeFixRegressionTests.PartialBuilding` 的两项状态属性，未放宽生产有效施工判断。
- 专用 selector 扩为 16 项，隔离构建 12 警告、0 错误。`adoption-recovery-red-16.log`：11 通过、5 失败。
- 已确认：若原生进入施工状态、创建任务前失败，且原生 `ChangeTo` 恢复也抛异常，现有修复只返回恢复失败，没有持久化待恢复项；因此后续 Tick 和存档都不会继续恢复该半切换建筑。两条红灯分别覆盖进程内恢复和 JSON 存档往返。
- 已确认：`Seed` 在 `Bind` 时先记 `Adults/Created`，随后 `SetHouse` 抛错。下一次只按缺额造新居民，不修已记数但住所未绑定的居民，最终可以返回成功而遗留无住所人口；保存/读取 `SeedState` 也保留这个缺口。两条红灯覆盖同局重试和保存后重试。
- 已确认：当独立人口钩子 ready，但后续人口配置暂不可用时，首栋楼已变总部且登记结构归属；玩家另选一栋楼仍可再变总部。两次均返回失败，`NetBases` 都未登记，地图却留下两栋属于同人的原生总部。新增红灯要求未完成初始化时不重复转换其他楼。
- 原生末端回调抛错但任务已创建的测试已通过，说明首轮修复保住了这一真实工路径。

### 下一步实现约束

- 接管恢复需要显式 `Recovery` 状态及可序列化的原有状态/几何/归属，不得把恢复任务当施工推进。原生恢复失败不能丢任务；自动重试须有上限，耗尽后保留记录并给玩家明确重试操作。
- 总部应在原生转换前预检全部初始化服务，并对原生已转换、人口尚未完成的旧状态保留同栋恢复和不同栋拒绝。不能通过提前登记完整基地而向客机假报就绪。
- 人口修复需改 `NetPopulation.cs`：重试前根据现有 `SeedState.Created` 和真实居民注册表补完已有居民的归属/库房/住所；完整成功前不能只靠计数跳过失败步骤。该文件仍由主会话协调后再改。

## 第三轮恢复闭环与儿童边界（2026-12-06）

### 根因与原生依据

- `decompiled/Ifz/Gameplay/Buildings/Building.cs:1739` 的 `AdaptImmediately` 先更新总部体积和库容量，再改材质、比例、蓝图，切入 `Constructing`，最后 `BuildImmediately`。原生蓝图已换不能代表转换完成。`Structure.cs:264,288` 的 `IsDone` 来自状态机；`IsHq` 还允许维修、追加、装修状态，因此总部事务以 `IsHq && IsDone` 同时成立为完成边界。
- `StructureStateMachine.cs:432` 在进入/退出回调前就设置当前状态。恢复的进入回调抛错时，当前状态可能已经等于原状态，必须保留“该状态进入尚未完成”的重试标记，不能仅凭状态名退休恢复任务。
- `CitizensController.cs:175,201` 的儿童创建经过 `AddCitizen`。人口前缀已经为新儿童写入 `People/SeedState.Created` 并计数，原先创建后仅处理 `!People.ContainsKey` 的分支会漏掉这些已归属儿童的住所；人口计数去重本身有效。

### 最终行为

- 总部转换前用现有 `NativeMutation` 捕获原状态、蓝图、几何、归属、库房，以及总部入口会修改的原楼体积和库容量。转换中途失败走原生恢复；恢复失败保存为现有 `NetAdopt` 恢复任务，不把它当施工完成，也不销毁城市楼。
- `RecoveryData` 保存原体积/容量和未完成的状态进入标记；重试真正完成原生状态回调后才退休任务。沿用最多十次自动恢复、耗尽后显示“重试建筑恢复”的有界机制。
- 当前内存恢复任务和导入后尚未附着的恢复记录都会阻止该总部的再次转换，并阻止同一玩家另选楼重复创建。已原生完成但库房/人口/基地登记尚未完成的状态，仍仅允许同栋续初始化；原生转换的末端回调抛错但 `IsHq && IsDone` 已成立时继续登记，不重复 `AdaptImmediately`。
- 人口初始化在创建前和全部创建后统一补完本次 `SeedState.Created` 中已有居民的归属、消费者库房和住所。重复 `Bind` 不增加人数；创建后已被原生前缀归属的儿童也会补住所。失败保存后重试补原人，不多赠儿童，不改已归属其他玩家的居民。
- 关于初始小队的历史疑点：原生 `SquadsCreator.cs:177` 在可用工人为零时返回 null，真正创建异常会重新抛出；原生开局入口自身也固定尝试一或三次。当前 `SquadAttempts` 对正常 null 消耗一次尝试、对抛错不递增，与此原生边界一致，未为缺工追加无限赠队重试。

### 实际验证与再运行

- 主会话已提供 `.hunt/full-mod-audit-136-20261205/adoption-recovery-integration-root-22.log`：22 项中 21 通过，儿童前置归属漏住所为唯一红灯；本轮实际读取并沿用。
- 新增五项总部/儿童边界后，隔离构建成功，`hq-deep-red-27.log` 为 21 通过、6 失败。补齐核心事务与儿童补完后，`hq-deep-green-27.log` 为 26 通过、1 失败；随后按原生状态进入/体积容量语义完善夹具并增加一项恢复回调测试，`hq-deep-state-red-28.log` 为 25 通过、3 失败。
- 最终隔离构建记录 `hq-deep-final-build.log`，12 警告、0 错误；`hq-deep-green-28.log`：28/28 通过。关联 `NativeFixRegressionTests`、`NativeAdoptPersistenceRegressionTests`、`CoopNativeSaveRegressionTests`、`WarCaptureRegressionTests` 由既有 `AdoptionBoundaryProbe` 调用，`hq-deep-related-green.log`：108 条断言、0 失败。
- 此次受测隔离测试 DLL 的 SHA256 为 `A9FFBAED6D688E0AF3F3C52777AA594521F3C89341E172262DDC72E8897CD2F5`，用于识别本轮离线候选，不是正式游戏部署 DLL。
- 后续奖励审查发现既有 `AdoptionBoundaryProbe` 静态引用会优先装载旧 DLL，因此本轮又以无静态依赖的 `RewardsBoundaryProbe` 明确加载上述 `hq-deep-bin` 候选，重验 108/108 通过；纠正后关联证据为 `hq-deep-related-green-reflection.log`。
- 输出仅写 `.hunt/full-mod-audit-136-20261205/hq-deep-obj/` 与 `hq-deep-bin/`，没有改共享 harness 入口/manifest、正式版本号，没有提交、推送、发布或部署。本机仅安装 .NET 10.0.15 运行时，因此运行 net8.0 测试 DLL 使用 `dotnet --roll-forward Major`。
- 构建命令：`dotnet build modpack/tests/IFZ.ModPack.Tests.csproj -c Release --no-restore -p:BaseIntermediateOutputPath=<repo>/.hunt/full-mod-audit-136-20261205/hq-deep-obj/ -p:OutputPath=<repo>/.hunt/full-mod-audit-136-20261205/hq-deep-bin/ --nologo`；首次独立目录构建不带 `--no-restore` 生成 assets。专项运行：`dotnet --roll-forward Major <repo>/.hunt/full-mod-audit-136-20261205/hq-deep-bin/IFZ.ModPack.Tests.dll --full-audit-adoption-lifecycle-only`。
- 曾有一次独立构建在并行写入阶段遇到 `NetGroups` / `NetUnits` 缺方法的四个错误（`hq-deep-green-build.log`），未修改这些文件；确认相关方法已落地后同路径重建成功。该失败未算入最终候选通过证据。最终全量集成由主会话统一执行。
- 此处证明离线生产入口、原生边界模型和 JSON 保存往返行为；真实游戏中的总部转换、原生保存/加载、HUD 原生按钮和多人同步仍需按主会话验收范围验证。
