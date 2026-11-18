using System;
using IFZ.ModPack;

/// <summary>
/// Stage-4 probe host. Read-only: it never writes game or source files, only prints
/// observed state. Run with tools/dotnet-sdk/dotnet.exe run -c Release.
/// </summary>
public static class HuntProbe
{
    static int _fail = 0;

    static void Say(string k, string v) { Console.WriteLine("PROBE " + k + " = " + v); }
    static void Check(string name, bool ok, string detail)
    {
        Console.WriteLine((ok ? "PROBE-PASS " : "PROBE-FAIL ") + name + " | " + detail);
        if (!ok) _fail++;
    }

    public static int Main()
    {
        // ---- P1: card expiry is driven by the faction layer, not by its owner ----
        DecisionPanel.Reset();
        int expiredCalls = 0;
        Decision d = new Decision {
            Id = "probe_night", Title = "probe", Body = "probe",
            ExpiresOnDay = 3,
            Options = { new DecisionOption { Label = "a" } }
        };
        d.OnExpire = delegate { expiredCalls++; };
        DecisionPanel.Push(d);

        // Simulate the real driver after FactionPatches.RemoveAll() (or a failed faction
        // Apply): FactionPatches.Tick() still calls DecisionPanel.Tick(), but Expire(day)
        // only runs inside `if (_applied && _s != null)`.
        FactionPatches.RemoveAll();          // _applied=false, also calls DecisionPanel.Reset()
        DecisionPanel.Push(d);
        FactionPatches.Tick();               // takes queue head, does NOT call Expire
        for (int day = 0; day <= 20; day++) FactionPatches.Tick();
        Say("P1.pending_after_21_ticks", DecisionPanel.Pending.ToString());
        Say("P1.onExpire_calls", expiredCalls.ToString());
        Check("P1 faction-off leaves cards unexpired",
              DecisionPanel.Pending == 1 && expiredCalls == 0,
              "pending=" + DecisionPanel.Pending + " onExpire=" + expiredCalls);

        // Control: when the faction layer IS armed, Expire(day) must settle it.
        DecisionPanel.Reset();
        expiredCalls = 0;
        DecisionPanel.Push(new Decision {
            Id = "probe_ctrl", Title = "probe", ExpiresOnDay = 3,
            Options = { new DecisionOption { Label = "a" } },
            OnExpire = delegate { expiredCalls++; }
        });
        DecisionPanel.Tick();
        DecisionPanel.Expire(4);
        Say("P1.control_onExpire_calls", expiredCalls.ToString());
        Check("P1 control: explicit Expire settles the card", expiredCalls == 1,
              "onExpire=" + expiredCalls);

        // ---- P2: rewind does not re-anchor NextCardDay ----
        DisturbanceSection ds = new DisturbanceSection {
            Enabled = true, MinDaysBetween = 1, MaxDaysBetween = 2, TriggerHour = 6,
            EffectHours = 12f, SlowWorkPenalty = 0.10f, ExtraFoodBurn = 0.12f,
            BiggerHordeBonus = 0.15f, AnswerDays = 1 };
        DisturbanceDeck.Arm(ds, 5);
        for (int day = 5; day <= 50; day++)
            DisturbanceDeck.OnHour(day, 6, day * 3600f, 0.2f, 0.5f);
        int beforeRewind = DisturbanceDeck.NextCardDay;
        DisturbanceDeck.Reanchor(0f, 5);      // load an older save: day 50 -> day 5
        int afterRewind = DisturbanceDeck.NextCardDay;
        int cardsBetween = 0;
        for (int day = 6; day <= 20; day++)
            if (DisturbanceDeck.OnHour(day, 6, day * 3600f, 0.2f, 0.5f) != null) cardsBetween++;
        Say("P2.nextCardDay_before_rewind", beforeRewind.ToString());
        Say("P2.nextCardDay_after_rewind", afterRewind.ToString());
        Say("P2.cards_days_6_to_20", cardsBetween.ToString());
        Check("P2 rewind leaves a stale schedule", afterRewind > 20 && cardsBetween == 0,
              "after=" + afterRewind + " cards(6..20)=" + cardsBetween);

        // ---- P3: rewind does not re-anchor NextIssueDay / Active.Baseline ----
        ContractSection cs = new ContractSection {
            Enabled = true, DaysBetween = 3, DueDays = 3, FoodTarget = 120f,
            AmmoTarget = 90f, WoodTarget = 80f, LairsTarget = 4,
            NightsTarget = 3, RewardAmount = 30f };
        ContractBoard.RewardSink = delegate(string r, float a) { };
        DecisionPanel.Reset();
        ContractBoard.Arm(cs, 5);
        for (int day = 6; day <= 50; day++) ContractBoard.OnDay(day, 100f, 50f, 40f, 0);
        int issueBefore = ContractBoard.NextIssueDay;
        ContractBoard.OnDay(5, 100f, 50f, 40f, 0);   // rewind to day 5
        int issueAfter = ContractBoard.NextIssueDay;
        int issuedBefore = ContractBoard.Issued;
        for (int day = 6; day <= 20; day++) ContractBoard.OnDay(day, 100f, 50f, 40f, 0);
        Say("P3.nextIssueDay_before_rewind", issueBefore.ToString());
        Say("P3.nextIssueDay_after_rewind", issueAfter.ToString());
        Say("P3.issued_delta_days_6_to_20", (ContractBoard.Issued - issuedBefore).ToString());
        Check("P3 rewind leaves a stale issue schedule", issueAfter > 20
              && ContractBoard.Issued == issuedBefore,
              "after=" + issueAfter + " newChores=" + (ContractBoard.Issued - issuedBefore));

        // ---- P4: a chore issued before a rewind keeps a stale Baseline ----
        ContractBoard.Arm(cs, 5);
        ContractBoard.OnDay(6, 500f, 50f, 400f, 0);   // high-stock save
        Contract c = ContractBoard.Active;
        float baseline = c == null ? -1f : c.Baseline;
        object before = c;
        ContractBoard.OnDay(5, 100f, 50f, 40f, 0);   // older save, different stock
        Contract c2 = ContractBoard.Active;
        bool sameObject = object.ReferenceEquals(before, c2);
        float baselineAfter = c2 == null ? -1f : c2.Baseline;
        Say("P4.active_before_rewind", (c == null ? "none" : c.Kind.ToString()));
        Say("P4.baseline_before", baseline.ToString("0"));
        Say("P4.baseline_after_rewind", baselineAfter.ToString("0"));
        Say("P4.same_contract_object_after_rewind", sameObject.ToString());
        Check("P4 the in-flight chore survives the rewind with its old baseline",
              c2 != null && sameObject && baselineAfter == baseline,
              "kind=" + (c2 == null ? "none" : c2.Kind.ToString())
              + " baseline=" + baselineAfter + " sameObject=" + sameObject);

        // ---- P5: EffectSink reports declared effects, not landed resources ----
        // Stage 15 of RuntimeHarness registers a FakeResourcesContainer into
        // GameBridge._stockrooms; that cache survives into Stage 30.
        Controllers.StockroomsController rooms = new Controllers.StockroomsController();
        LogisticsPatches.CaptureStockroomsPostfix(rooms);
        int sinkEvents = 0;
        DisturbancePatches.EffectSink = delegate(NightEffectKind k, float a) { sinkEvents++; };
        int appliedReal = DisturbancePatches.Settle(NightCard.Trader, true, 100f);
        Say("P5.effectSink_events", sinkEvents.ToString());
        Say("P5.applied_real", appliedReal.ToString());
        Check("P5 the assertion counts declared effects, not landed resources",
              sinkEvents == 2 && appliedReal < 2,
              "sink=" + sinkEvents + " applied=" + appliedReal);
        DisturbancePatches.EffectSink = null;

        // ---- P6: default config makes the plain-language daily reading unreachable ----
        ContractBoard.Arm(cs, 5);      // Armed == true, but no Active chore yet
        string armedIdle = ModPackHud.StatusLine(true, true, 0.5f, 1);
        Say("P6.status_when_armed_without_chore", armedIdle);
        Check("P6 the daily reading never renders under the shipped config",
              armedIdle.Contains("今日没有差事") && !armedIdle.Contains("今日 |"),
              "status=" + armedIdle);
        ContractBoard.Disarm();
        string disarmedIdle = ModPackHud.StatusLine(true, true, 0.5f, 1);
        Say("P6.status_when_layer_disabled", disarmedIdle);
        Check("P6 control: disarming does expose the daily reading",
              disarmedIdle.Contains("今日 |"), "status=" + disarmedIdle);

        // ---- P7: Trader option B is a no-op but the cardsClean assertion passes ----
        NightCardSpec trader = DisturbanceDeck.Spec(NightCard.Trader);
        int bLen = trader.B == null ? -1 : trader.B.Length;
        int appliedB = DisturbancePatches.Settle(NightCard.Trader, false, 100f);
        bool cardsClean = true;
        foreach (NightCardSpec cs2 in DisturbanceDeck.Cards)
        {
            bool a = cs2.A != null && cs2.A.Length > 0;
            bool b = cs2.B != null && cs2.B.Length > 0;
            if (!a && !b) cardsClean = false;
        }
        Say("P7.trader_B_effects", bLen.ToString());
        Say("P7.trader_B_applied", appliedB.ToString());
        Say("P7.stage30_cardsClean", cardsClean.ToString());
        Check("P7 an option with zero consequences passes the every-card-contract assertion",
              bLen == 0 && appliedB == 0 && cardsClean,
              "b=" + bLen + " applied=" + appliedB + " cardsClean=" + cardsClean);

        DecisionPanel.Reset();
        ContractBoard.RewardSink = null;
        Console.WriteLine("PROBE DONE failures=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
