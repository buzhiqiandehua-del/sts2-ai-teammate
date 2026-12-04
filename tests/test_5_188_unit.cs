using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rewards;

// ============================================================================
// Directive #5.188 acceptance suite — 4 stability / card-choice defects found by the
// 10-run headless shakedown.
//
//   T1  event loop guard: fingerprint identity (page/option aware)
//   T2  event loop guard: 3 no-progress submits -> blacklist -> forced rotation
//   T3  event loop guard: reset on page change, Proceed preference, all-blacklisted
//   T4  turn recovery policy: force-end deferral while P1 owns an in-flight action
//   T5  turn recovery policy: stuck PlayerActionsDisabled preconditions + 8s threshold
//   T6  P1 card-selection in-flight flag (Task 3 interlock)
//   T7  P2 card-skip ownership guard (never touches a foreign screen/reward)
//   T8  live entry points stay inert / safe offline (no combat, no run)
// ============================================================================
public static class Test5188Unit
{
    static int Passed = 0;
    static int Failed = 0;

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\dev\AiTeammate\mod",
                @"F:\dev\AiTeammate\scratch\bin",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
            };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };

        RunAll();
        Console.WriteLine(string.Format("RESULT pass={0} fail={1}", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- harness

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void AssertEq(int a, int b, string name)
    {
        Assert(a == b, string.Format("{0} (got={1} want={2})", name, a, b));
    }

    static void AssertEq(double a, double b, string name)
    {
        Assert(Math.Abs(a - b) < 1e-9, string.Format("{0} (got={1:F4} want={2:F4})", name, a, b));
    }

    static void RunAll()
    {
        TestFingerprint();
        TestBlacklistRotation();
        TestGuardResetAndProceedPreference();
        TestForceEndDeferral();
        TestStuckActionsRecovery();
        TestP1CardSelectionFlag();
        TestP2SkipGuard();
        TestLiveEntryPointsOffline();
        TestEndTurnRepeatGuard();
        TestEndTurnTurnNumberAuthoritative();
    }

    // ---------------------------------------------------------------- T1

    static void TestFingerprint()
    {
        var keys = new List<string> { "EV.A:0", "EV.A:1" };
        string a = EventLoopGuard.Fingerprint(20, "CRYSTAL_SPHERE", keys, "pay gold");
        string b = EventLoopGuard.Fingerprint(20, "CRYSTAL_SPHERE", keys, "pay gold");
        Assert(string.Equals(a, b, StringComparison.Ordinal), "T1.1 identical page+options -> identical fingerprint");

        string descChanged = EventLoopGuard.Fingerprint(20, "CRYSTAL_SPHERE", keys, "the crystal dims");
        Assert(!string.Equals(a, descChanged, StringComparison.Ordinal), "T1.2 page description change breaks the fingerprint");

        var keys2 = new List<string> { "EV.A:0" };
        Assert(!string.Equals(a, EventLoopGuard.Fingerprint(20, "CRYSTAL_SPHERE", keys2, "pay gold"), StringComparison.Ordinal),
            "T1.3 option-count change breaks the fingerprint");
        Assert(!string.Equals(a, EventLoopGuard.Fingerprint(21, "CRYSTAL_SPHERE", keys, "pay gold"), StringComparison.Ordinal),
            "T1.4 floor change breaks the fingerprint");
        Assert(!string.Equals(a, EventLoopGuard.Fingerprint(20, "OTHER_EVENT", keys, "pay gold"), StringComparison.Ordinal),
            "T1.5 event id change breaks the fingerprint");

        string nullSafe = EventLoopGuard.Fingerprint(0, null, null, null);
        Assert(nullSafe != null && nullSafe.Length > 0, "T1.6 fingerprint tolerates null event/options/description");
    }

    // ---------------------------------------------------------------- T2

    static void TestBlacklistRotation()
    {
        var state = new EventLoopGuardState();
        var valid = new List<int> { 0, 1 };
        var proceed = new List<bool> { false, false };
        var lethal = new List<bool> { false, false };
        string fp = EventLoopGuard.Fingerprint(20, "CRYSTAL_SPHERE", new List<string> { "k0", "k1" }, "init");

        string reason;
        bool banned;

        // The live defect: option 1 re-chosen every tick, page never moves.
        int r1 = EventLoopGuard.Resolve(state, fp, 1, valid, proceed, lethal, out reason, out banned);
        AssertEq(r1, 1, "T2.1 first submit is honored");
        AssertEq(state.RepeatCount, 1, "T2.2 repeat counter starts at 1");
        Assert(!banned, "T2.3 first submit blacklists nothing");

        int r2 = EventLoopGuard.Resolve(state, fp, 1, valid, proceed, lethal, out reason, out banned);
        AssertEq(r2, 1, "T2.4 second identical submit still honored");
        AssertEq(state.RepeatCount, 2, "T2.5 repeat counter reaches 2");
        Assert(!banned, "T2.6 two repeats are not enough to blacklist");

        int r3 = EventLoopGuard.Resolve(state, fp, 1, valid, proceed, lethal, out reason, out banned);
        Assert(banned, "T2.7 third identical submit blacklists the option");
        Assert(state.Blacklist.Contains(1), "T2.8 option 1 is in the per-page blacklist");
        AssertEq(r3, 0, "T2.9 the pick rotates away from the blacklisted option");
        Assert(string.Equals(reason, "state_no_progress_rotate", StringComparison.Ordinal),
            "T2.10 rotation is reported as state_no_progress_rotate");

        // Subsequent ticks: the chooser keeps proposing 1, the guard keeps refusing it.
        for (int i = 0; i < 4; i++)
        {
            int rn = EventLoopGuard.Resolve(state, fp, 1, valid, proceed, lethal, out reason, out banned);
            AssertEq(rn, 0, "T2.11 subsequent submit stays off the blacklisted option #" + i);
        }

        // Blacklist is bounded to this page only.
        AssertEq(state.Blacklist.Count >= 1 ? 1 : 0, 1, "T2.12 blacklist keeps at least the banned option");
    }

    // ---------------------------------------------------------------- T3

    static void TestGuardResetAndProceedPreference()
    {
        var state = new EventLoopGuardState();
        var valid = new List<int> { 0, 1 };
        var proceed = new List<bool> { false, false };
        var lethal = new List<bool> { false, false };
        string pageA = EventLoopGuard.Fingerprint(20, "EV", new List<string> { "a0", "a1" }, "page A");

        string reason;
        bool banned;
        for (int i = 0; i < 3; i++)
            EventLoopGuard.Resolve(state, pageA, 0, valid, proceed, lethal, out reason, out banned);
        Assert(state.Blacklist.Contains(0), "T3.1 option 0 blacklisted on page A");

        // Same event, next page: the guard must start clean, otherwise every multi-page event
        // would lose its first option.
        string pageB = EventLoopGuard.Fingerprint(20, "EV", new List<string> { "b0", "b1" }, "page B");
        int rB = EventLoopGuard.Resolve(state, pageB, 0, valid, proceed, lethal, out reason, out banned);
        AssertEq(state.Blacklist.Count, 0, "T3.2 page change clears the blacklist");
        AssertEq(rB, 0, "T3.3 option 0 is playable again on a new page");
        AssertEq(state.RepeatCount, 1, "T3.4 repeat counter restarts on a new page");

        // Rotation must prefer a Proceed / safe-exit option over an arbitrary one.
        var state2 = new EventLoopGuardState();
        var valid3 = new List<int> { 0, 1, 2 };
        var proceed3 = new List<bool> { false, false, true };
        var lethal3 = new List<bool> { false, true, false };
        string fp3 = EventLoopGuard.Fingerprint(30, "EV", new List<string> { "x", "y", "z" }, "p");
        for (int i = 0; i < 3; i++)
            EventLoopGuard.Resolve(state2, fp3, 0, valid3, proceed3, lethal3, out reason, out banned);
        AssertEq(EventLoopGuard.PickNonBlacklisted(state2, valid3, proceed3, lethal3), 2,
            "T3.5 rotation prefers the Proceed option over a lethal one");

        // Everything blacklisted: never invent an index, let the caller keep its choice.
        var state3 = new EventLoopGuardState();
        var valid2 = new List<int> { 0, 1 };
        state3.Blacklist.Add(0);
        state3.Blacklist.Add(1);
        AssertEq(EventLoopGuard.PickNonBlacklisted(state3, valid2, proceed, lethal), -1,
            "T3.6 all-blacklisted page yields -1 instead of a bogus index");
        AssertEq(EventLoopGuard.BlacklistAfterRepeats, 3, "T3.7 blacklist threshold is exactly 3");
    }

    // ---------------------------------------------------------------- T4

    static void TestForceEndDeferral()
    {
        Assert(TurnRecoveryPolicy.ShouldDeferForceEndForP1InFlight(false, 1, false),
            "T4.1 queued P1 card defers the P2 force-end");
        Assert(TurnRecoveryPolicy.ShouldDeferForceEndForP1InFlight(false, 0, true),
            "T4.2 executing P1 card defers the P2 force-end");
        Assert(!TurnRecoveryPolicy.ShouldDeferForceEndForP1InFlight(false, 0, false),
            "T4.3 idle P1 never blocks the force-end");
        Assert(!TurnRecoveryPolicy.ShouldDeferForceEndForP1InFlight(true, 2, true),
            "T4.4 a dead P1 never blocks the force-end");
    }

    // ---------------------------------------------------------------- T5

    static StuckTurnSnapshot HealthyStuck()
    {
        var s = new StuckTurnSnapshot();
        s.InProgress = true;
        s.OverOrEnding = false;
        s.PlayerActionsDisabled = true;
        s.EndingPlayerTurnPhaseOne = false;
        s.EndingPlayerTurnPhaseTwo = false;
        s.EnemyTurnStarted = false;
        s.PlayerSideActive = true;
        s.PlayPhase = true;
        s.P1Alive = true;
        s.P1ReadyToEndTurn = false;
        s.P1ActionExecuting = false;
        s.P2PendingChoice = false;
        s.QueueEmpty = true;
        s.P1QueueCount = 0;
        s.P2QueueCount = 0;
        s.P1ChoiceScreenActive = false;
        return s;
    }

    static void TestStuckActionsRecovery()
    {
        AssertEq(TurnRecoveryPolicy.StuckActionsRecoverySeconds, 8.0, "T5.1 recovery threshold is 8s");
        Assert(TurnRecoveryPolicy.PreconditionsMet(HealthyStuck()), "T5.2 the frozen-board snapshot qualifies");

        Assert(!TurnRecoveryPolicy.ShouldRecoverStuckActions(HealthyStuck(), 7.9),
            "T5.3 7.9s of a frozen board is not long enough");
        Assert(TurnRecoveryPolicy.ShouldRecoverStuckActions(HealthyStuck(), 8.0),
            "T5.4 8.0s of a frozen board triggers the recovery");
        Assert(TurnRecoveryPolicy.ShouldRecoverStuckActions(HealthyStuck(), 30.0),
            "T5.5 a long stall still triggers the recovery");

        // Every single precondition must veto on its own.
        var s = HealthyStuck(); s.PlayerActionsDisabled = false;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.6 no-op when actions are not disabled");
        s = HealthyStuck(); s.EndingPlayerTurnPhaseOne = true;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.7 veto: ending-turn phase one");
        s = HealthyStuck(); s.EndingPlayerTurnPhaseTwo = true;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.8 veto: ending-turn phase two");
        s = HealthyStuck(); s.EnemyTurnStarted = true;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.9 veto: enemy turn started");
        s = HealthyStuck(); s.PlayerSideActive = false;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.10 veto: not the player side");
        s = HealthyStuck(); s.PlayPhase = false;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.11 veto: not the play phase");
        s = HealthyStuck(); s.P1ReadyToEndTurn = true;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.12 veto: P1 already ended the turn");
        s = HealthyStuck(); s.P1Alive = false;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.13 veto: P1 is dead");
        s = HealthyStuck(); s.P1ActionExecuting = true;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.14 veto: a P1 action is still executing");
        s = HealthyStuck(); s.P2PendingChoice = true;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.15 veto: P2 has a pending choice");
        s = HealthyStuck(); s.QueueEmpty = false;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.16 veto: action queue not empty");
        s = HealthyStuck(); s.P1QueueCount = 1;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.17 veto: P1 queue non-empty");
        s = HealthyStuck(); s.P2QueueCount = 1;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.18 veto: P2 queue non-empty");
        s = HealthyStuck(); s.P1ChoiceScreenActive = true;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.19 veto: a P1 choice screen owns the input");
        s = HealthyStuck(); s.OverOrEnding = true;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.20 veto: combat is over/ending");
        s = HealthyStuck(); s.InProgress = false;
        Assert(!TurnRecoveryPolicy.PreconditionsMet(s), "T5.21 veto: no combat in progress");
    }

    // ---------------------------------------------------------------- T6

    static void TestP1CardSelectionFlag()
    {
        FlowCoordinator.ClearP1CardSelectionPending();
        Assert(!FlowCoordinator.IsP1CardSelectionPending(), "T6.1 flag starts clear");

        FlowCoordinator.NoteP1CardSelectionStarted();
        Assert(FlowCoordinator.IsP1CardSelectionPending(), "T6.2 flag is raised for a P1 card selection");

        FlowCoordinator.ClearP1CardSelectionPending();
        Assert(!FlowCoordinator.IsP1CardSelectionPending(), "T6.3 flag clears when the selection task ends");

        // Idempotent: clearing twice must not throw or resurrect the flag.
        FlowCoordinator.ClearP1CardSelectionPending();
        Assert(!FlowCoordinator.IsP1CardSelectionPending(), "T6.4 repeated clear stays clear");
    }

    // ---------------------------------------------------------------- T7

    static void TestP2SkipGuard()
    {
        // No P2 identity (offline / observer / single player): never touch anything.
        Assert(CardSkipPolicy.ShouldRefuseSkip(0, 0, false, true),
            "T7.1 no P2 net id -> skip refused");
        Assert(CardSkipPolicy.ShouldRefuseSkip(0, 7, true, true),
            "T7.2 P2 net id 0 refuses even with a known owner");

        // Owner mismatch is the live defect: P1's reward handed to the P2 skip path.
        Assert(CardSkipPolicy.ShouldRefuseSkip(2, 1, true, true),
            "T7.3 P1-owned reward is never released by the P2 skip path");
        Assert(!CardSkipPolicy.ShouldRefuseSkip(2, 2, true, true),
            "T7.4 a verified P2 reward may be skipped");

        // Unknown owner or a screen that does not offer these cards both refuse.
        Assert(CardSkipPolicy.ShouldRefuseSkip(2, 2, false, true),
            "T7.5 unknown reward owner -> refused");
        Assert(CardSkipPolicy.ShouldRefuseSkip(2, 2, true, false),
            "T7.6 screen/option mismatch -> refused");

        // The entry point still exists and is reachable (binding regression guard).
        // Two overloads exist since #5.188 (the 4-arg form reports "refused because mismatch").
        MethodInfo m = typeof(RewardBackendFlow)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .FirstOrDefault(x => x.Name == "SkipP2CardRewardSingle" && x.GetParameters().Length == 3);
        Assert(m != null && m.ReturnType == typeof(bool)
            && m.GetParameters()[1].ParameterType == typeof(CardReward),
            "T7.7 SkipP2CardRewardSingle(screen, CardReward, source) binding intact");

        MethodInfo m4 = typeof(RewardBackendFlow)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .FirstOrDefault(x => x.Name == "SkipP2CardRewardSingle" && x.GetParameters().Length == 4
                && x.GetParameters()[3].ParameterType == typeof(bool).MakeByRefType());
        Assert(m4 != null, "T7.7b SkipP2CardRewardSingle(..., out refusedMismatch) overload is wired");

        MethodInfo backendOnly = typeof(RewardBackendFlow).GetMethod("ReleaseP2CardRewardBackendOnly",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert(backendOnly != null, "T7.7c backend-only P2 release path exists");

        MethodInfo match = typeof(RewardBackendFlow).GetMethod("MatchRewardToScreen",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert(match != null, "T7.8 screen->reward attribution helper is wired");

        FlowCoordinator.ClearP1CardSelectionPending();
        Assert(!FlowCoordinator.IsP1CardSelectionPending(), "T7.9 skip path sees no phantom P1 selection");
        AssertEq(RewardBackendFlow.CardScreenBindingCount(), 0, "T7.10 no card screen is bound offline");
    }

    // ---------------------------------------------------------------- T8

    static void TestLiveEntryPointsOffline()
    {
        // With no CombatManager.Instance the recovery must be a no-op, not a throw.
        MethodInfo m = typeof(LocalDuoHost).GetMethod("TryRecoverStuckCombatTurnState",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert(m != null, "T8.1 stuck-turn recovery entry point exists");
        bool threw = false;
        object ret = null;
        try { ret = m.Invoke(null, new object[] { 1000.0 }); }
        catch { threw = true; }
        Assert(!threw, "T8.2 stuck-turn recovery is fail-safe with no live combat");
        Assert(ret is bool && !(bool)ret, "T8.3 stuck-turn recovery declines outside a combat");

        MethodInfo sub = typeof(LocalDuoHost).GetMethod("TryHandleEventSubScreen",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert(sub != null, "T8.4 event sub-screen handler exists");
        threw = false;
        try { ret = sub.Invoke(null, new object[] { 1000.0, null }); }
        catch { threw = true; }
        Assert(!threw, "T8.5 event sub-screen handler is fail-safe with no screen");

        // The blacklist must never leak across runs: a fresh fingerprint clears it.
        var st = new EventLoopGuardState();
        st.Blacklist.Add(1);
        st.RepeatCount = 5;
        string reason;
        bool banned;
        EventLoopGuard.Resolve(st, "fresh", 0, new List<int> { 0, 1 }, new List<bool> { false, false },
            new List<bool> { false, false }, out reason, out banned);
        AssertEq(st.Blacklist.Count, 0, "T8.6 a new run/page starts with an empty blacklist");
        AssertEq(st.RepeatCount, 1, "T8.7 a new run/page restarts the repeat counter");
    }

    // ---------------------------------------------------------------- T9 (#5.188 T4.5)

    static void TestEndTurnRepeatGuard()
    {
        var g = new EndTurnRepeatGuard(3);
        Assert(!g.ShouldBackOff(4), "T9.1 nothing observed yet -> no back-off");

        g.Observe(4);
        Assert(!g.ShouldBackOff(4), "T9.2 a single end turn for a turn number is healthy");
        AssertEq(g.Count, 1, "T9.3 counter tracks the first attempt");

        g.Observe(4);
        Assert(!g.ShouldBackOff(4), "T9.4 two attempts still allowed (one legitimate retry)");

        g.Observe(4);
        Assert(g.ShouldBackOff(4), "T9.5 three attempts on the same turn number -> back off (run 3 storm shape)");
        Assert(!g.ShouldBackOff(5), "T9.6 the guard is scoped to that turn number only");

        g.ClearCount();
        Assert(!g.ShouldBackOff(4), "T9.7 after the cool-off the driver may try again");

        g.Observe(5);
        AssertEq(g.Count, 1, "T9.8 a new turn number restarts the streak");
        Assert(!g.ShouldBackOff(4), "T9.9 the stale turn number no longer backs off");

        g.Observe(6); g.Observe(6); g.Observe(6);
        Assert(g.ShouldBackOff(6), "T9.10 the next turn can back off independently");
        g.Reset();
        Assert(!g.ShouldBackOff(6), "T9.11 leaving combat clears the streak (next battle turn 1 is never pre-suppressed)");
        AssertEq(g.ObservedNumber, -1, "T9.12 reset forgets the observed turn number");

        var g1 = new EndTurnRepeatGuard(0);
        Assert(g1.Limit >= 1, "T9.13 a non-positive limit clamps to 1 instead of backing off on the first attempt");
        g1.Observe(1);
        Assert(g1.ShouldBackOff(1), "T9.14 clamped limit of 1 backs off after the first repeat");
    }

    static void TestEndTurnTurnNumberAuthoritative()
    {
        // #5.188 T4.5: EndPlayerTurnAction.ExecuteAction compares _turnNumber against
        // Player.PlayerCombatState.TurnNumber. If we keep building the action from
        // CombatState.RoundNumber, any drift between the two produces the 157x
        // "Ignoring end turn action" storm seen in live run 3.
        MethodInfo resolve = typeof(LocalDuoHost).GetMethod("ResolvePlayerTurnNumber",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert(resolve != null, "T9.15 ResolvePlayerTurnNumber helper exists");
        Assert(resolve != null && resolve.ReturnType == typeof(int), "T9.16 helper returns the turn number as int");
        Assert(resolve != null && resolve.GetParameters().Length == 2, "T9.17 helper takes (Player, CombatState)");

        // No live player/combat offline -> falls back to the round number argument path, never throws.
        bool threw = false;
        object ret = null;
        try { ret = resolve.Invoke(null, new object[] { null, null }); }
        catch { threw = true; }
        Assert(!threw, "T9.18 helper is fail-safe with no live player");
        Assert(ret is int && (int)ret == 1, "T9.19 helper falls back to turn 1 without any state");
    }
}
