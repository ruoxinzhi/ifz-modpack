# Trade Consent Core 26

## Scope and Decision

- Candidate: 1.3.6, shared `main` at `5cae287` plus existing coordinated uncommitted changes. No commit, publication, deployment, game launch, or shared build output was performed by this task.
- User decision: the online recipient must explicitly accept; offline players cannot trade. This fixes GX25-01 in `FULL-MOD-AUDIT-GUEST-CROSS25-2026-12-06.md`.
- Owned changes: `NetTrade.cs`, new `NetTradeConsent.cs`, new `FullAuditTradeConsentRegressionTests.cs`, and the affected trade cases in `FunctionalSettlementRegressionTests.cs` and `FunctionalRoomAuditRegressionTests.cs`. The coordinator additionally authorized only the callback overloads and notification handling in `NetCoop.cs` and `NetTreasury.cs`. Existing unrelated changes were preserved.
- Wire commands, private snapshots, native decision UI, session hooks, and the shared harness are coordinator-owned integration work. This report establishes the core behavior, not completion of those integration checks.

## Result

- Legacy public `NetTrade.Dispatch` refuses all unauthorized dispatches. A host-owned temporary proposal must pass `NetTradeConsent.Request`, followed by the designated recipient's `Decide(..., Accept)`. Acceptance consumes the GUID before inventory callbacks, so replay cannot dispatch twice.
- Pending proposals reserve no goods or squads. Terms are immutable internally; public snapshots are copies. Proposals expire after 60 unscaled seconds, with at most 32 total, four outgoing per player, and one outgoing per recipient. Empty ticks allocate no temporary removal list.
- Both participants must be active and pass the coordinator's `IsReady` synchronization check. Accept rechecks the base, squad ownership and availability, vehicle capacity, and both balances. Recipient rejects; sender cancels. Disconnect, room reset, clock rewind, and load invalidate outstanding consent.
- Outbound delivery requires both participants still ready and the exact accepted cargo intact. Offline players, missing target base, insufficient payment, or raid damage return the remaining original cargo. One-way consignments also require acceptance. The physical convoy, siege, loss, rescue, and paid return rules remain.
- The target's debit is recorded in the convoy's `PaymentResource`/`PaymentAmount` before native inventory events. Outbound credit commits the return cargo before events. A failed credit refunds the exact payment; a failed refund retains the payment record, retries at most five times, and stops with `refundblocked`. An authorized existing recall resumes the stopped refund.
- Dispatch debit, delivery credit, and refunds use existing treasury semantics with commit callbacks. Original overloads without callbacks keep their existing contracts. A save invoked inside a native inventory event captures consistent purse and convoy records.
- Loading old or newly saved outbound convoys cancels transport consent and returns the original goods. Existing homeward paid cargo stays on the vehicle. A room-generation guard prevents an old refund callback from continuing movement after reset.

## Coordinator API

```csharp
Func<string, bool> NetTradeConsent.IsReady;
Action NetTradeConsent.OnChanged;
string Request(string owner, string target, string giveResource, float giveAmount,
               string wantResource, float wantAmount, int escort, out string offerId);
string Decide(string owner, string offerId, Decision decision); // Accept=1, Reject=2, Cancel=3
List<OfferSnapshot> SnapshotFor(string owner);
void Tick(float unscaledNow);
void Disconnect(string owner);
void Reset();
```

Null result means the requested operation succeeded; non-null is a player-facing refusal. `OfferSnapshot` fields are `Id`, `Owner`, `Target`, `GiveResource`, `WantResource`, `GiveAmount`, `WantAmount`, `Escort`, `ExpiresAt`. `Reset` retains callbacks, so teardown must explicitly unhook them. `All` is the host-wide snapshot; network recipients should receive `SnapshotFor(owner)`. New convoy event kinds are `recalled` and `refundblocked`.

## Verification

- Initial red, 2026-12-06 22:02:22 +08:00: original public dispatch changed sender wood 100 to 80 and target ammo 100 to 90, with no recipient approval. `red.log`: 0/1 passed.
- Additional red, 2026-12-06 22:24:44 +08:00: refund notification reset the room, but old tick still issued a move. `reentrant-red.log`: 27/28 passed. The generation guard fixes this observed failure.
- Final dedicated `Rebuild`, `UseSharedCompilation=false`: exit 0, 0 errors, 22 warnings; `final-build.log`. Output only in the dedicated probe's `obj` and `bin`. It compiles actual `modpack/src/*.cs` and `modpack/tests/*.cs`; there are no shadow production source files.
- Final core run, 2026-12-06 22:30:25.8325140 to 22:30:26.2679775 +08:00: **28/28 passed**, exit 0, `final.log`. Coverage includes sender/recipient/third-party decisions, immutable terms, replay and native reentry, offline/sync gates, expiry during pause, room boundaries, changed stock and ownership, failed movement/delivery/refund, old saves, paid returns, and four native notification save stages using `NetCoop.CaptureSaveSnapshot`.
- Final neighbor run, 2026-12-06 22:30:25.8323031 to 22:30:26.6861708 +08:00: **89/89 passed**, exit 0, `final-neighbors.log`. Includes both adjusted trade suites, vehicle capacity loss between proposal and acceptance, `FullAuditCombatTradeRegressionTests`, and `FullAuditRewardSettlementRegressionTests`.
- `git diff --check` for the owned files passed. No full shared regression, real game, Steam, multiplayer room, native UI interaction, or network integration acceptance was run by this task.

Reproduce from repository root:

```powershell
& ./tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/trade-consent26/TradeConsent26Probe.csproj -c Release --nologo -t:Rebuild -p:UseSharedCompilation=false -clp:ErrorsOnly
& ./tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/trade-consent26/bin/Release/net8.0/TradeConsent26Probe.dll
& ./tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/trade-consent26/bin/Release/net8.0/TradeConsent26Probe.dll --neighbors
```

## Final SHA256

These hashes identify this core candidate; later coordinator integration may change shared files.

| File | SHA256 |
| --- | --- |
| NetTrade.cs | 676DA2F30D7735BB090782EA635E382D557D0F977D50B30940B059D6551A312F |
| NetTradeConsent.cs | 89A67B4A0C9100323FFCB21298FB8DC8AB9B3569E8EBC60EF719C94BE8549476 |
| NetCoop.cs | CD3C0A8992EEE0D6692CF316C1A471ED7A0955EA6D27119C93B3C14627351771 |
| NetTreasury.cs | F59AFA2CF8CEF6FA4D87BEB32C847534F75AB09D5D6BBB702E5146AB23FC51A5 |
| FullAuditTradeConsentRegressionTests.cs | D4B800D75093FC776AF08E5B0BD00DC602204F12764DE7443D04671D9BDF5BC9 |
| FunctionalSettlementRegressionTests.cs | AFFC86053CABD4114BB7576B62CEF7C63C727FB50593D79BBDB8AC1C43504DFF |
| FunctionalRoomAuditRegressionTests.cs | 9CD8C478BE2D3A763ACC47B340E67A826044F7AC925DFDC652A5453ABB712665 |
| TradeConsent26Probe.dll | D275BD1D4CBDAAEDADD2479CB268015282C2494F5B630F9FAAD0F6EF701FCD26 |
