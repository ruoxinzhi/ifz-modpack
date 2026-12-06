# 1.3.6 Horde Native Contract Audit

The continuation below implements the four source-level gaps from the initial attrition audit. Final room acceptance still requires the root-owned NetPatches integration and Unity runtime validation. Initial findings and logs remain recorded further below as historical phase-one evidence.

## Closure Continuation

Source freeze observation: 2026-12-06 19:08:51 +08:00. NetHorde SHA256 is `1EEF6E67E6CE671545DA6A5370BDCA48E0DDAAF1A674ACB205E9236698B81D11`. No NetGroups, NetInputGuard, NetSession, NetPatches, or shared RuntimeHarness file was edited by this worker. The root owns the facade integration described in `.hunt/full-mod-audit-136-20261205/horde-contract/ROOT-INTEGRATION.md`.

The new standalone test file is `modpack/tests/FullAuditHordeNativeLifecycleRegressionTests.cs`. Its `Run` method executes **18 checks**. The original `FullAuditHordeContractRegressionTests.Run` executes **6 checks**. The latest standalone runner executes these 24 task checks plus 25 existing entity lifecycle, 12 existing infected, and 10 existing visibility checks, for **71 checks / 0 failures** (`closure-candidate.log`, process exit 0). The old 28-check result included adjacent suites and must not be described as 28 new task checks. Every MSBuild invocation used `-t:Rebuild` and isolated output/intermediate directories.

| Confirmed cause | Implemented boundary | Red evidence | Green evidence |
| --- | --- | --- | --- |
| Events bypass hourly suppression; queued coroutine can roll after joining | Guest prefixes on native `SpawnHorde` and `SpawnGroupFromAction.MoveNext`; event action acknowledges delegation, coroutine ends before random draws | `closure-red.log`: queued=1, spawned=1 | `closure-candidate.log`: queued=0, spawned=0; offline path still spawns |
| Loose virtual event groups never enter native Swarm collection | Existing `Wave` envelope with reserved NUL-prefixed `VirtualGroupsId`, dispatched by `ApplyWaveMessage`; inventory only reads loose non-player virtual groups | `closure-red.log`: missing inventory | Final inventory contains loose group only; duplicate receipt creates one virtual body and zero synthetic swarms |
| Existing virtual group only supports shrinking in initial patch | Concrete `VirtualCharacter.Factory.Create(group, new CharacterInfo(), CharacterDraft)` then native `VirtualGroup.Add`; preserve group and survivors on factory exception | `closure-red.log`: requested 5/7, stayed 2 | Final same native group grows 2 -> 5 -> 7, factory counts 3 -> 5, no duplicate group |
| Clearing destination/mirror indices duplicates bodies after reconnect | Retained-scene `ResetRoomTransient`, `BeginBaseline` re-registration and `CompleteBaseline` stale-mirror retirement; `ApplyPhysicalGroups` wraps existing Groups application | `alias-red.log`: physical bodies=2; `closure-red.log`: swarms=2, virtuals=2 | Final reconnect keeps one body/swarm/virtual identity; absent baseline waves retire; host transition does not kill authoritative native objects |

Additional real failure boundaries were tested and fixed: native kill/retirement refusal retains indexed bodies; main-thread `ApplyPending` retries one-shot retirement packets; growth failure during a reconnect inventory does not retire a still-wanted group; a later authoritative inventory repairs growth; loose physical infected groups are included in per-model visibility checks. Red logs are `recovery-red.log`, `retire-red.log`, `visibility-red.log`, and `baseline-retry-red.log`. All are retained.

Physical event groups continue on `GroupsController.Groups -> NetGroups.Gather -> Collect/BaselineStream -> Groups` messages. They are not also placed in virtual inventory or a synthetic Swarm. `ApplyPhysicalGroups` retains native infected aliases for reconnect and forwards the original decoded message to NetGroups. Native Swarm groups continue through ordinary Wave snapshots and adopt existing Groups-channel bodies, preserving Groups-before-Wave and Wave-before-Groups behavior.

`CollectVirtualGroups` returns null when the native virtual controller is unavailable, rather than treating an unavailable source as an authoritative empty roster. A real empty controller produces an empty inventory that retires mirrored loose groups. `VirtualGroup.TryConvertingGroup` is guarded on guests, preserving the host's conversion decision; a subsequent physical body comes exclusively from the existing Groups route.

Transport loss in the retained guest scene keeps the event/conversion guards installed and `Suppressed=true`; a real scene reset clears that retention. Host reset drops mirror ownership without killing native objects. Root must provide the actual role before clearing its hosting flag. Failed retirements remain indexed and `ApplyPending` processes at most eight pending waves and eight entries from each retirement category per call.

### Native Contract And Installation Evidence

The updated probe loads the same repository Ifz DLL hash `42CEFA0649388AAADE602399123D2D33D1FB12FC184C4F91EE3CA5EBFB276720`, verifies 15 reflected signatures, inspects the existing event coroutine IL without decompilation, confirms `VirtualCharacter.Factory.Create` and `VirtualGroup.Add(VirtualCharacter)`, and checks both new `bool __result` prefix signatures. `native-closure-contracts.log` exits 0.

Actual installation was attempted separately, with exception type/message/stack captured without relying on Exception.ToString:

- **.NET Framework:** `native-closure-framework-install.log` exits 1. Harmony successfully installed `SwarmSpawner.OnHourChanged -> DecidePrefix` and `EventsSystemController.SpawnHorde -> EventSpawnPrefix`. Installing `EventsSystemController+<SpawnGroupFromAction>d__172.MoveNext -> EventStepPrefix` then failed with `System.TypeLoadException`, message `接口中的非抽象、非 .cctor 方法。` (non-abstract non-.cctor method in an interface). Stack: `RuntimeMethodHandle.GetMethodBody -> RuntimeMethodInfo.GetMethodBody -> HarmonyLib.MethodCreatorTools.DeclareOriginalLocalVariables -> MethodCreator.CreateReplacement -> PatchFunctions.UpdateWrapper -> PatchProcessor.Patch`. The owner was removed in finally. This CLR cannot fully load the game's default-interface-method-dependent coroutine method body.
- **.NET 8:** `native-closure-net8-install.log` exits 1 after zero installed hooks. The first `OnHourChanged` patch fails with `MissingMethodException` for `System.Reflection.Emit.ILGenerator.MarkSequencePoint(ISymbolDocumentWriter, int, int, int, int)`. Stack: `MonoMod.Utils._DMDEmit.Generate -> DMDEmitDynamicMethodGenerator.GenerateCore -> DMDGenerator.Generate -> DynamicMethodDefinition.Generate -> HarmonyLib.MethodCreator.CreateReplacement -> PatchFunctions.UpdateWrapper -> PatchProcessor.Patch`. The owner was removed in finally. The bundled Harmony/MonoMod targets the Framework API unavailable on this .NET 8 host.

Thus two real Framework hooks installed, and the complete signature/IL contract probe passed; complete Unity Harmony installation and live event coroutine execution remain unverified. The installer failures are environment-specific observations, not waived passes or evidence that Unity installation fails. No game process was launched by this worker.

### Frozen Artifacts

| Artifact | SHA256 |
| --- | --- |
| `modpack/src/NetHorde.cs` | `1EEF6E67E6CE671545DA6A5370BDCA48E0DDAAF1A674ACB205E9236698B81D11` |
| `FullAuditHordeContractRegressionTests.cs` | `B440A0C48280DAA098F6C64076A9FAC4FD0A23F7C3B32B8DAE182864EFA1A1D3` |
| `FullAuditHordeNativeLifecycleRegressionTests.cs` | `DDF89815C67A81F70DE3A4133AFA29F0A5F2B7442FC31F8A79258C835A8AFF84` |
| `bin-closure-candidate/IFZ.HordeContract.Tests.dll` | `2E7F4B81FFA541A546F5A2557E7861A1595E60CC1C9338DE35BF414EF01DA8E5` |
| Audit-only `plugin-closure/IFZ.ModPack.dll` | `01B2CB156AAE4E2C534D85D60FB560BB78F2A6FCC9ADC62F2EF7E6DDBEE8E693` |

The audit plugin is built by `horde-contract/Build-AuditPlugin.ps1`; it intentionally omits release resource embedding and is not a release/deployment candidate. Final integrated release DLL identity belongs to the root session.

### Reproduction Of Closure Candidate

```powershell
& tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/horde-contract/HordeContract.csproj -c Release -t:Rebuild --nologo -v:quiet '-p:BaseIntermediateOutputPath=obj-closure-candidate/' '-p:OutputPath=bin-closure-candidate/'
& tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/horde-contract/bin-closure-candidate/IFZ.HordeContract.Tests.dll
& .hunt/full-mod-audit-136-20261205/horde-contract/Build-AuditPlugin.ps1
& tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/horde-contract/NativeProbe/NativeHordeProbe.csproj -c Release -t:Rebuild --nologo -v:quiet '-p:BaseIntermediateOutputPath=obj-closure/' '-p:OutputPath=bin-closure/'
& tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/horde-contract/NativeProbe/bin-closure/NativeHordeProbe.dll (Get-Location).Path .hunt/full-mod-audit-136-20261205/horde-contract/plugin-closure/IFZ.ModPack.dll --contracts-only
```

The initial four source gaps below are superseded by this continuation. Their historical test limitations, source paths and original logs are retained for traceability. This worker does not claim the root's facade wiring or live Unity acceptance is complete.

## Scope and Candidate

- Observed working tree: `C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev`, `main`, HEAD `5cae287f7bdf2e16eb388861f94137c71b94a4f4`, with pre-existing uncommitted source and audit work.
- Runtime clock observations: 2026-12-06 18:16:44.5901257 +08:00 and 18:26:40.8021578 +08:00. These are observations during the stage, not an asserted start/end interval.
- Existing decompiled corpus was read; no assembly was decompiled again.
- Writes: `modpack/src/NetHorde.cs`, new `modpack/tests/FullAuditHordeContractRegressionTests.cs`, this report, and `.hunt/full-mod-audit-136-20261205/horde-contract/`.
- `NetCombat`, `NetHost`, `NetBases`, `NetBasesPatches`, `RuntimeHarness`, and shared build/bin/obj output were not edited by this stage.
- The 56 added / 9 removed lines already present in `NetHorde.cs` at entry were preserved as the task baseline. They are not claimed as this stage's implementation.
- No commit, push, deployment, game launch, original-log deletion, or real multiplayer acceptance occurred.

## Fixed Defect

`NetHorde.ApplyWave` accepted new positions and group identity for an existing virtual group but never reconciled `WaveGroup.Members`. A host-side virtual group losing members stayed at its initial strength on the guest until it converted or vanished entirely. The existing physical Groups channel cannot repair this: it enumerates `Enemy.GroupsController.Groups`, which contains physical `Group` instances.

The production fix reconciles each virtual roster before accepting replacement/retirement work. It invokes the actual member `Health.Kill(optional reason)` boundary, observes that the native roster shrank, and refuses to declare that snapshot complete if death did not remove the member. It does not directly delete roster entries or recreate surviving groups.

The test passes through production `NetCmd.EncWave -> NetCmd.DecWave -> NetHorde.ApplyWave -> reflected Health.Kill`. The unavoidable offline member fixture models synchronous native health-death removal; it is not a claim that Unity combat or rendering ran.

| Run | Result | Evidence |
| --- | --- | --- |
| Initial red | 26 checks, 2 failures | `horde-contract/red.log`: requested 8/5 -> 3/4, observed 8/5, 0 deaths; duplicate attrition also failed |
| First green | 26 checks, 0 failures | `horde-contract/green.log`: observed 3/4 and exactly 6 native death calls |
| Final focused | 28 checks, 0 failures | `horde-contract/final.log`: adds native death refusal and recovery checks |

The focused run also executes the existing `InfectedRegressionTests.Run` and `HordeVisibilityRegressionTests.Run`. Its verified scope includes duplicate packets; two independent virtual groups; zero-member retirement; empty retirement idempotence; conversion reuse when Groups arrives before Wave; mixed virtual/physical late join ordering; existing native-wave baseline; native-wave disappearance retirement; target owner applied after native Add; native visibility refusal; indoor members; inactive view parents; and missing model bindings.

## Native Assembly Contracts

The probe loads `binaries/managed/Ifz.dll`, SHA256 `42CEFA0649388AAADE602399123D2D33D1FB12FC184C4F91EE3CA5EBFB276720`. `native-contracts.log` records 13 real reflected signatures, including:

- `SwarmSpawner.SpawnSwarm(string) -> Swarm`; its event-mode branch returns null.
- `SwarmSpawner.CreateSwarm(string) -> Swarm`; this registers the swarm in the spawner collection and subscribes destruction.
- `SwarmSpawner.OnHourChanged() -> void`; its IL has no call to a spawn method.
- `Swarm.Add(Group) -> void` and `Swarm.Add(VirtualGroup) -> void`; virtual additions are rejected after physical additions.
- `Swarm.ConvertGroup(Vector3) -> void`, `Swarm.StartAttackingHq() -> void`, and `Swarm.TryDestroy() -> void`.
- `VirtualGroup.ConvertToGroup() -> Group` and `VirtualGroup.KillAllCharacters(SubtractionHpReason) -> void`.
- `Health.Kill(SubtractionHpReason) -> void`; its reason parameter is optional, and concrete `VirtualCharacter.Health` is present.
- `EventsSystemController.SpawnHorde(ActionDraft) -> bool` and `SpawnGroupFromAction(ActionDraft, MarkerPositionResult) -> IEnumerator`.

The native event coroutine IL confirms calls to `GroupBuilder` and `VirtualGroupsController.Create`, with no call to `SwarmSpawner`. The contracts-only native probe exits 0.

Actual Harmony registration is **not verified**. The net472 Harmony library on the .NET 8 probe failed before the first registered patch with missing `ILGenerator.MarkSequencePoint`. A .NET Framework probe reached native signatures and hourly IL but failed while examining the event iterator; the runtime could not render the exception string. A .NET 8 retry selecting the Cecil generator still hit the first missing-method failure. These outputs are retained separately in `native-fixed2.log`, `native-framework.log`, and `native-cecil.log`; none is a passing installation check.

## Confirmed Gaps At The First Freeze

1. **Event generation is outside the guest suppression guard.** `InstallGuestGuard` patches `SwarmSpawner.OnHourChanged`, `Swarm.ConvertGroup`, and `Swarm.StartAttackingHq`. The first method only maintains loss weighting. Native event horde creation is `EventsSystemController.SpawnHorde -> SpawnGroupFromAction`, so a guest running the same event still performs its own random generation. No production patch in the current source targets that event entry/coroutine. The current header comment claiming hourly suppression prevents wave rolls is incorrect for this DLL.
2. **Standalone event virtual groups have no replication reader.** Event-mode `SpawnSwarm` returns null, and the event coroutine creates loose physical/virtual groups rather than a `Swarm`. `NetHorde.Collect` only reads `SwarmSpawner.Swarms`; `NetGroups`, `NetHost`, and `NetUnits` physical-group readers do not enumerate `VirtualGroupsController.Groups`. Thus the half-second native-wave sweep cannot supply expedition event virtual hordes to current or late guests. Loose physical groups do reach the existing Groups reader; they must not be falsely described as native Swarm objects.
3. **A virtual mirror that already has fewer members than the authoritative count is not repaired by this fix.** The new reconciliation returns incomplete in that case. Native virtual combat can run locally on the guest; there is no verified test here proving local virtual damage is suppressed. Repairing growth or preventing local damage needs a separate tested ownership boundary.
4. **Reset/reconnect native object reuse remains unaccepted.** `NetHorde.Reset` drops the mirror dictionaries without retiring or reindexing existing native swarms/virtual groups. Reapplying an active baseline can create another swarm with the same host id. Existing focused baseline tests reuse active native-wave descriptions but do not run a disconnect/reset/reconnect cycle against native scene objects.

These gaps were not patched in this stage after source freeze. Full event lifecycle acceptance needs coverage of the actual event coroutine, loose virtual groups, host-only generation, reconnect cleanup/reindexing, event target semantics, and native OnEmpty/deferred destruction in Unity.

## Native Lifecycle Observations

- `VirtualGroup.OnCharacterDeath` removes members synchronously, emits `OnEmpty` at zero, and schedules Unity destruction. `VirtualGroupsController` removes that group on `OnEmpty`; `Swarm` removes it on `OnDestroyed`.
- `VirtualGroup.ConvertToGroup` builds the physical group, kills all virtual characters, schedules destruction, and returns the new body. `Swarm.ConvertGroup` adds that physical body before removing the virtual list entry. The existing guest implementation follows the necessary replacement-before-retirement order.
- `Swarm.Add(Group)` targets the static main headquarters before firing `GroupAdded`, while the network layer reapplies a nonempty target owner afterwards. Native sunrise and null/non-HQ target semantics were inspected but not fully recreated by the wave protocol.
- Native physical death emits `Group.OnEmpty`; both `GroupsController` and `Swarm.GroupDefeated` consume it, with `Swarm.TryDestroy` emitting `OnEmpty` and scheduling wave-object destruction when both lists are empty. Offline fixtures do not prove all delayed Unity callbacks.

## Reproduction

Use the repository-local `tools/dotnet-sdk/dotnet.exe`. Every MSBuild command in this stage used `-t:Rebuild`, and each output/intermediate directory is inside the horde-contract evidence directory.

```powershell
& tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/horde-contract/HordeContract.csproj -c Release -t:Rebuild --nologo -v:quiet '-p:BaseIntermediateOutputPath=obj-final/' '-p:OutputPath=bin-final/'
& tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/horde-contract/bin-final/IFZ.HordeContract.Tests.dll

& tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/horde-contract/NativeProbe/NativeHordeProbe.csproj -c Release -t:Rebuild --nologo -v:quiet '-p:BaseIntermediateOutputPath=obj-contracts/' '-p:OutputPath=bin-contracts/'
& tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/horde-contract/NativeProbe/bin-contracts/NativeHordeProbe.dll (Get-Location).Path .hunt/full-mod-audit-136-20261205/horde-contract/plugin/IFZ.ModPack.dll --contracts-only
```

The net472 plugin under `horde-contract/plugin/` was compiled directly with the repository Roslyn compiler and the same references as `modpack/tools/compile.py`. It intentionally lacks release resource embedding and is an audit-only artifact. Do not treat its hash as the root session's final release candidate.

`FullAuditHordeContractRegressionTests.Run(Action<string,bool,string>)` is the integration entry. `HORDE_CONTRACT_ENTRY` conditionally supplies a standalone Main; this leaves `RuntimeHarness.cs` untouched. The parent can call `Run` in its owned harness integration.

## Hashes at Source Freeze

| Artifact | SHA256 |
| --- | --- |
| `modpack/src/NetHorde.cs` | `9D4150136B871B45FC68DFD3FEA14C292F9EDF2C92B969224D7FDA270559BBBA` |
| `modpack/tests/FullAuditHordeContractRegressionTests.cs` | `EADAFC5BF04B5BD1846946CAB34018286E6F863CCF63E2597D012EC4E60067C1` |
| Red harness DLL | `B4358412107ECCDCC3C05E73E73ECE6B78BF7F1F70FE76EEB18A19103D46372D` |
| First green harness DLL | `8E1FB9AC31B1113E9D5628E7595927B9F1937F3F0D3F14515A32FAEA379499F1` |
| Final focused harness DLL | `387114E13A63C7C201C202C837E510A1B5047BDAFF05CD9F74D51F35D7861A43` |
| Audit-only net472 plugin | `82D0FB7C2ACC50445F14AE45E6BD4B8C2037C13C2A5C5022BDE797940A2309A2` |
| Native contracts probe DLL | `6E17342CA72C0621E23E57C9E8C947836912474A58A3DB03653BF87AC9100A23` |

The isolated full runtime harness is recorded separately in `horde-contract/suite.log`. It runs the owning shared harness against its build-time source snapshot, not a frozen whole-repository candidate; the root session owns final candidate validation. This run did **not** pass. It printed 10 failed assertions and then terminated with `NullReferenceException` at `NetRegressionTests.cs:600`, called from `RuntimeHarness.cs:8032` (process exit `-1073741819`). The failure names were:

- `Chat receipt: host broadcasts the message but acknowledges only its sending connection`
- `Chat receipt: rejection identifies the rejected submission without entering room history`
- `Chat receipt: admitted guests can chat without requesting a submission receipt`
- `联机全流程：房主不在客人地图就绪前抢发世界基线`
- `联机全流程：房主按顺序发完名单世界和资源后才确认基线完成`
- `网络回归：两个待握手连接都进入房间`
- `网络回归：每连接每帧只泵一次`
- `网络回归：客人停战同步给所有连接`
- `网络回归：主连接掉线房间保持活动`
- `网络回归：掉线席位离线但保留基地停战`

The run has no final HARNESS PASS line. No causality between these failures and the NetHorde change was established; the affected shared networking/harness files are owned by other workers and were left intact. The focused 28-check horde run and native contract probe still stand as their narrower observed results.

## Follow-up Repair And Root Integration

The four first-freeze gaps above have since been implemented. The new native lifecycle suite exercises event action/coroutine suppression, native virtual factory growth with retained identity and failure recovery, loose virtual inventory without synthetic Swarms, retained-scene reconnect aliases, complete-baseline retirement, and host-role reset without killing authoritative objects. Physical loose groups remain on the existing Groups route.

Root wired CollectVirtualGroups into periodic broadcast and InitialStateStream before BaselineReady; ApplyWaveMessage and ApplyPhysicalGroups into the actual session receivers; BeginBaseline/CompleteBaseline into guest readiness; ApplyPending into guest main-thread updates; and role-aware ResetRoomTransient into scene/transport teardown. The inventory continues to use the existing Wave envelope; no wire version change was introduced.

Two final-boundary assertions were collected as red (final-boundary-red.log: 73 checks, 2 failures). Physical event groups no longer inflate ReceivedWaves. A failed physical retirement retains both the mirror and pending retirement through reconnect. The offline physical fixture now supplies both native Characters reflection handles, matching Bind.

Root added four real session-wiring assertions, then proved their detection independently by removing just those four root connections in an isolated mutant: root-wiring-mutant-red-v2.log reports exactly four journey failures. The initial mutant launcher omitted its net8.0 output folder and failed to launch; that earlier log is preserved and is not red behavior evidence.

Another root review found starvation in the head-eight retry loops. integration-21-horde-pending-red.log has two expected failures: eight persistently blocked entries prevented a recoverable ninth wave/loose group from retiring. Separate rotating cursors now retain the limit of eight native operations per category while moving past failures.

Shared forced Rebuild harness-integration-22-build.log: 0 errors, 22 warnings. integration-22-horde-pending-green.log: **32/32**, comprising 6 original attrition checks, 20 native lifecycle checks, 2 retry-fairness checks, and 4 real root-wiring checks. This remains offline behavior/native-contract evidence; Unity installation/rendering is still being exercised by root.

| Current root artifact | SHA256 |
| --- | --- |
| NetHorde.cs | 44C4D252D0189164E1F8C73B193F8186E98048B00BE24F1CA77FF6998480DBC0 |
| FullAuditHordeNativeLifecycleRegressionTests.cs | 9548D283D3717110AB42E81646F71A2BD0AC2E00D15A635F0081C256B0FF2261 |
| NetPatches.cs at integration-22 | 8F25A5104B6F0C0567928AD702C55AA23732C37D811DE4331B610018D1F41015 |
