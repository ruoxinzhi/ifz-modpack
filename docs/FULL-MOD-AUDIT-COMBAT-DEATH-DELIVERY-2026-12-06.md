# Resident Death Delivery Audit

Scope: candidate 1.3.6, wire 7, shared dirty main tree at `C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev`. Existing work was preserved. The initial correction changes `NetCombat.cs`, combat flags in `NetCmd.cs`, and one reset in `NetPatches`. The follow-up below additionally connects the NetUnits identity application boundary and host admission checks. It adds `FullAuditCombatDeathDeliveryRegressionTests.cs`. It does not change RuntimeHarness, deploy, publish, or push.

## Root Cause And Native Contract

The earlier population probe (`population-scale/death-loss-verified-red.log`) already established the original behavior: one live resident was sent, native death removed it before the next roster refresh, zero death states crossed the wire, and the guest stayed at 100 HP.

The existing corpus confirms `Character.OnCharacterDeath:1287 -> DestroyCharacter:1169 -> OnCharacterDestroyed:1236`. `CitizensController.AddCitizen:201` subscribes `RemoveCitizen`, and `RemoveCitizen:241` removes the resident immediately. `WorkersController.AddWorker:231` also calls AddCitizen, so ordinary workers share the same resident identity and death removal boundary; `RemoveWorker:260` separately removes the worker role. Health is still available when RemoveCitizen is entered. A current-roster ring poll cannot observe an object that has already left that roster. Native disappearance alone does not establish death: role conversion and retirement also remove objects. No corpus was re-decompiled.

The fix installs an idempotent Harmony prefix on `CitizensController.RemoveCitizen(Character)`. It captures only host-authoritative, valid native objects whose health is zero, before list removal and wrapper destruction. It records strings only. The pending queue drains ahead of live wounds even when the current combat roster is empty, respecting the existing message cap.

Death IDs are retained for private newcomer/reconnect baselines until room/world reset; private reads never consume room broadcast work. Both pending delivery and retained history are bounded by 32768 identities. At saturation existing guest sessions are explicitly disconnected rather than continuing a falsely synchronized live session; the warning is `combat death backlog exceeded`. This saturation path has source inspection, but no dedicated runtime overflow regression in this task. A room must be reopened after exhaustion to establish a new native baseline.

Combat payload size is unchanged: bit 0 remains Dead; bit 1 marks a native resident death. The guest applies this terminal state only if the resolved body's own native ID still matches. This prevents a retired/recycled alias from killing a different live body while preserving the existing NPC combat alias behavior for ordinary wound states. Both peers should use the same candidate DLL/hash.

`NetCombat.Reset()` clears the pending queue and retained IDs. A single call in `NetPatches.ResetRoomTransient` covers room start, leave and world initialization; Unbind also removes the owned Harmony patch and clears the records. No Unity object is retained by the death history.

## Delivery Behavior

The existing transport already supplies reliable bounded retry: `NetSession.Send` defers a Combat frame if `INetBackpressureLink.TrySend` rejects it, and `PumpOutbound` retries it. Queue exhaustion rejects/disconnects the session. TCP enqueue/send failures close the connection, while Steam uses reliable chunks and closes on native rejection. This task exercises the production session queue using a backpressured transport boundary. No extra timed retries or silent expiry were added to the combat queue.

## Evidence

All evidence is under `.hunt/full-mod-audit-136-20261205/combat-death-delivery/`. The runtime is the repository's `tools/dotnet-sdk/dotnet.exe` targeting net8.0. Every candidate compilation uses `-t:Rebuild` and task-private output. Times below are actual recorded local UTC+08:00 times.

- `red-run.log`: 2026-12-06T17:51:08.5314968+08:00 to 17:51:09.0509610+08:00, exit 1, 3/10 passed. Original symptom was `before=1 deaths=0 guestHp=100 callbacks=0`. Input NetCombat SHA256 was `24E9A445DC7768FA8AD6602D8CB62B9848391FD3D815DF7C094BD3F151458483`.
- `final-run.log`: 2026-12-06T18:13:36.8088238+08:00 to 18:13:37.1507106+08:00, exit 0, 10/10 passed. Original path now reads `before=1 deaths=1 guestHp=0 callbacks=1`. Cases cover unsampled deaths, private snapshots, bounded batches, non-death removal and role changes, recycled aliases, guest simulation filtering, session backpressure, room/world reset, and unbind/rebind.
- `final-adjacent-run.log`: 2026-12-06T18:13:58.1818838+08:00 to 18:14:00.2208284+08:00, exit 0, 56/56 passed, including the ten death assertions plus NetworkLatencyRegressionTests, FullAuditCombatTradeRegressionTests, and FullAuditPopulationScaleRegressionTests.
- `verified-build.log`: final Rebuild, exit 0, zero errors, 22 pre-existing warnings. The final test introduces no new compiler warnings.
- `git diff --check` over the three touched production files and new test passed after source freeze.

The standalone Unity/Harmony host records patch registration but does not rewrite native IL. The death fixture explicitly invokes the production prefix before removing the native lists and destroying the wrapper. The production Collect, combat wire encoder/decoder, ApplyTo, and NetSession queue are used. Actual Unity native execution, death animations, multiplayer timing and both game instances remain live acceptance work.

## Full Harness Attempts And Limits

An initial complete Program.Main attempt (`green-full-run.log`) reached 2424 existing PASS rows, then its older combat fixture attempted to restore a newly added private const through reflection. Those two private constants were changed to static readonly; that particular failure no longer reproduces, including in the adjacent group.

The next complete attempt (`verified-full-run.log`, started 2026-12-06T18:04:17.4651705+08:00) reached 2459 existing PASS rows, reported 13 FAIL rows and then terminated in `FullAuditTelemetryPersistenceRegressionTests.UploadBacklogDoesNotDuplicateLocalHistory` at line 103 because IFZ.Telemetry.jsonl did not exist. Its exact end time was not logged. This is not a passing full-suite result.

Six failures concerned native persistence hook installation/counting and world lifecycle assertions: the actual ApplyAll ten-hook assertion, F-003 reload stacking, re-enable count, native initialization cleanup, menu cleanup, and the ten-hook direct installation assertion. Their attribution was not established by this task. Seven telemetry restart/crash assertions failed because the task-private runner does not forward `--telemetry-restart-child` to Program.Main; child invocations instead run the death suite and exit without writing telemetry. The telemetry crash follows that runner limitation. The runner was not changed to conceal or bypass these results. Main-line final acceptance should run its ordinary shared entry point after integrating the new test.

## Final Candidate Hashes

| File | SHA256 |
| --- | --- |
| modpack/src/NetCombat.cs | 796456402EF9916FC4405B3008F0D9A890F72DC0BF9D60920C2A88B1C8DAC1F7 |
| modpack/src/NetCmd.cs | 5D98AA2B04B186CC46CF10BA37240830D60CEA8C8A7A0272F226054CBD16379D |
| modpack/src/NetPatches.cs | 67795436326D2409B63C7EFC8CE569CBC4E4F3FE6E101F1E2A91FEE63056CB6E |
| modpack/tests/FullAuditCombatDeathDeliveryRegressionTests.cs | 7986B8B7ABDC24E1EC4C31DD04F3E909BC3DC436E84C0AB0796DAA39768B0914 |
| verified-bin/CombatDeathProbe.dll | D003BCD45D924468C118DCEC43F76C8F19121C922D7C441FC335AEB5A9AEB04F |

The DLL is an offline test host, not a released game mod DLL. Hashes identify this candidate amid concurrent shared-tree work. The root agent owns final shared-tree acceptance.

## Reproduction And Integration

```powershell
tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/combat-death-delivery/CombatDeathProbe.csproj -t:Rebuild -v:q -p:OutputPath=verified-bin/
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/combat-death-delivery/verified-bin/CombatDeathProbe.dll
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/combat-death-delivery/verified-bin/CombatDeathProbe.dll --adjacent
```

Add `FullAuditCombatDeathDeliveryRegressionTests.Run(Check)` to the main harness and any desired focused switch. This task leaves RuntimeHarness untouched. Production/test source freeze was announced after the final 10/10 and 56/56 runs; subsequent work in this task only writes this report. No commit was made.

## Follow-up: Deferred Guest Identities And Admission

The root requested one further reachable chain after the initial source freeze. `InitialStateStream` emits Units before Combat, but `NetUnits.Apply` may postpone creation in Pending if `NetPopulation.SpawnMirror` cannot yet resolve an owner HQ, CharacterInfo type or native registry. `NetPatches` pumps session messages before `NetUnits.ApplyPending`; message ordering alone therefore does not establish that a Units frame created its resident before Combat is applied. The same SpawnMirror/Pending path handles live births and other newly defined residents. Role conversion uses the same indexed body and does not establish a replacement identity.

The first follow-up red build exercised real wired `OnUnits`/`OnCombat` behavior with delayed creation. The missing resolver case produced a later 100-HP resident; a rejected recycled alias also lost the terminal state when the correct native ID arrived later. The receiver now retains native resident terminal IDs before lookup. `NetUnits.Apply` checks that terminal ledger before its spawn/role path, removes stale Pending definitions, and either avoids materializing the dead resident or replays native Kill on an already existing matching body. Stale healthy combat frames cannot revive an ID with a recorded terminal state. Reset clears the receiver ledger. No object references or polling timer are retained.

`Bound`/`Bind()` still describes the pre-existing health reflection contract and can be true when the removal hook is missing; callers can now inspect the distinct `DeathCaptureReady` state. `HostAdmissionRefusal` requires that death hook, and also exposes a sticky terminal-history overflow. `NetPatches.Wire` supplies it to the production `NetSession.AdmissionCheck` before seating/Welcome and checks it again on WorldReady. Thus missing capture is explicit and cannot admit a new guest as a synchronized world.

The old 32768 policy disconnected only current guests and silently permitted later signed handshakes. Runtime tests now cover the actual boundary: production capture accepts identity 32768, identity 32769 latches an error without increasing or evicting the bounded history, and all later signed handshakes are rejected before Welcome. If overflow occurs after the handshake but before WorldReady, baseline generation is rejected. ResetRoomTransient clears the sticky room failure together with the records; reopening a room establishes a new room boundary. The separate baseline/creation correctness of every new room remains part of whole-product acceptance.

### Follow-up Evidence

- `followup-red-build.log` is a task-private Rebuild, zero errors. `followup-red-run.log` ran from 2026-12-06T18:21:01.4191234+08:00 to 18:21:02.3178765+08:00, exit 1, 11/17 passed. Six expected failures: delayed Units/ApplyPending live body, stale definition resurrection, recycled alias recovery, absent capture admitting a proved guest, overflow admitting a later proved guest, and overflow still starting a baseline.
- `followup-final-build.log`: final task-private Rebuild, exit 0, zero errors, 22 existing warnings.
- `followup-final-run.log`: 2026-12-06T18:24:57.5064040+08:00 to 18:24:58.6790404+08:00, exit 0, 20/20 passed. The delayed body is no longer created (`created=0`), a later already existing matching body is killed once (`matchingHp=0 callbacks=1`), and the recycled live body stays 100 HP. Missing-hook and overflow admissions both end Dropped without Welcome.
- `followup-final-adjacent.log`: 2026-12-06T18:25:11.0504210+08:00 to 18:25:13.2016245+08:00, exit 0, 66/66 passed (20 death assertions plus the same NetworkLatency, CombatTrade and PopulationScale adjacent groups).
- `git diff --check` on all four production files and the new test returned 0 after final source freeze. Git reported the existing NetUnits LF-to-CRLF worktree conversion notice, with no whitespace error. No process handle remains running.

The final follow-up hash table supersedes the initial candidate table above:

| File | SHA256 |
| --- | --- |
| modpack/src/NetCombat.cs | A86E8303A485E72EDB013963335C55D932486A531810899B283538E0384AFE42 |
| modpack/src/NetUnits.cs | 302D5B9CE43B20F45A9502916534B77C42DA7E32FC8DE73876DAFD160F6AB669 |
| modpack/src/NetCmd.cs | 5D98AA2B04B186CC46CF10BA37240830D60CEA8C8A7A0272F226054CBD16379D |
| modpack/src/NetPatches.cs | 7F0AC339DE01FD95E7947F26FB9293F9812FB1A9C1C88C33212436AC94237480 |
| modpack/tests/FullAuditCombatDeathDeliveryRegressionTests.cs | 64E25C35316E85379C93875E334055F34255AB45909BDF9978CE714CA4CF325E |
| followup-final-bin/CombatDeathProbe.dll | 675410E144312BA79AA34336FA076AC87FA0CE04EF7F6A99D66BC9E5326537DA |

Main-line entry remains `FullAuditCombatDeathDeliveryRegressionTests.Run(Check)`. No RuntimeHarness or shared build output was edited. The existing offline Controllers.CharacterLogic.CitizensController stand-in lacks native RemoveCitizen(Character); normal handshake fixtures using that stand-in must expose the actual supported removal signature to satisfy the now-explicit capture gate. That fixture gap was reported to the root and was not hidden by weakening production admission. The root owns the final shared harness Rebuild and complete-suite result. Reproduce the follow-up by changing the output folder in the command above to `followup-final-bin/`, then execute that DLL with no argument or `--adjacent`.
