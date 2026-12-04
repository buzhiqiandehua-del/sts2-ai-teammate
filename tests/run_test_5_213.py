"""Directive #5.213 verification.

Proves that EndTurn de-duplication / per-turn state is isolated per (botNetId, turn)
so Bot 4 can no longer block Bot 2 / Bot 3 in 3P/4P combat.
"""

import json
import os
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

py_pass = 0
py_fail = 0


def check(cond, msg):
    global py_pass, py_fail
    if cond:
        py_pass += 1
        print("[PASS] " + msg)
    else:
        py_fail += 1
        print("[FAIL] " + msg)


mod_src = open(os.path.join(REPO, "src", "AiTeammateMod.cs"), encoding="utf-8").read()
duo_src = open(os.path.join(REPO, "src", "LocalDuoHost.cs"), encoding="utf-8").read()
squad_src = open(os.path.join(REPO, "src", "LocalSquadManager5_209.cs"), encoding="utf-8").read()

# 1. Source audit: global scalar dedup is gone; per-bot dictionaries are in place.
for field in [
    "P2EndTurnEnqueuedTurnByBot",
    "P2EndTurnEnqueuedCountByBot",
    "P2EndTurnSeenTurnByBot",
    "P2EndTurnConfirmedTurnByBot",
    "P2EndTurnRetryCountByBot",
    "P2EndTurnFailedOpenTurnByBot",
    "P2FallbackEndTurnQueuedTurnByBot",
]:
    check("Dictionary<ulong, int> " + field in mod_src,
          "AiTeammateMod.cs declares " + field)
check("p2-end-turn-deduped turn={0} owner=P{1}" in mod_src,
      "p2-end-turn-deduped log carries owner=P{netId}")
check("P2EndTurnEnqueuedKeys.Contains(key) || P2EndTurnEnqueuedCountThisTurn > 0" not in mod_src,
      "no process-wide already-enqueued latch remains")
check("ClearPerBotEndTurnState(source)" in mod_src,
      "per-bot EndTurn state cleared on turn switch")
check("ClearPerBotEndTurnStateForBot(p2.NetId" in mod_src,
      "per-bot EndTurn baseline is isolated per owner")
check("telemetryBots.Sort(delegate(Player a, Player b)" in mod_src,
      "SetupPlayerTurnPostfix initializes every managed bot, not just Players[Count-1]")
check("TryRegisterP2EndTurnForRound(p2.NetId, cs.RoundNumber" in duo_src,
      "LocalDuoHost native EndTurn path registers per bot")
check("Dictionary<ulong, EndTurnRepeatGuard> _p2EndTurnGuardByBot" in duo_src,
      "LocalDuoHost end-turn repeat guard is per bot")
check("ResetCombatTurnPipelineForNewRound" in squad_src,
      "serial bot pipeline rewinds on each new round")
check("IsP2TurnSettledForBot" in mod_src,
      "turn-settled check is per bot")
check("RegisterP2CombatCardChoice" in duo_src and "FromMutableCombatCards(cardResultCards)" in duo_src,
      "combat FromHand card choices answer with card results, not indexes")
check('string.Equals(methodName, "FromHand", StringComparison.Ordinal)' in mod_src,
      "CardSelectCmd.FromHand registers real hand candidates")
check("CardSelectFromHandBotPatch" in mod_src and "bot-fromhand-choice-resolved" in mod_src,
      "managed bots resolve in-combat FromHand choices locally (no remote-choice stall)")

# 2. Offline C# verification of the real compiled runtime state machine.
CS_CODE = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AiTeammate;

public class Test5213
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5213()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            string p = Path.Combine(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64", name);
            if (File.Exists(p)) return Assembly.LoadFrom(p);
            return null;
        };
    }

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    public static int Main(string[] args)
    {
        TurnCoordinator.ClearPerBotEndTurnState("Test5213-init");

        // Scenario from the live repro: Bot 4 enqueues EndTurn FIRST in turn 1.
        string reason;
        Check(TurnCoordinator.TryRegisterP2EndTurnForRound(4UL, 1, "Bot4-EndTurn", out reason),
              "Bot 4 first EndTurn in turn 1 is accepted");
        Check(reason == "registered", "Bot 4 registration reason=registered");

        // Bot 2 and Bot 3 must NOT be deduped by Bot 4's registration.
        Check(TurnCoordinator.TryRegisterP2EndTurnForRound(2UL, 1, "Bot2-EndTurn", out reason),
              "Bot 2 EndTurn in same turn is NOT blocked by Bot 4");
        Check(TurnCoordinator.TryRegisterP2EndTurnForRound(3UL, 1, "Bot3-EndTurn", out reason),
              "Bot 3 EndTurn in same turn is NOT blocked by Bot 4");
        Check(TurnCoordinator.P2EndTurnEnqueuedTurnByBot.Count == 3,
              "three different bots have three independent turn-1 registrations");
        Check(TurnCoordinator.P2EndTurnEnqueuedCountThisTurn == 3,
              "aggregate enqueue count is 3 (one per bot)");

        // Same bot + same turn must still be idempotent.
        Check(!TurnCoordinator.TryRegisterP2EndTurnForRound(4UL, 1, "Bot4-repeat", out reason),
              "Bot 4 duplicate EndTurn in same turn is deduped");
        Check(reason == "already-enqueued", "duplicate reason=already-enqueued");
        Check(!TurnCoordinator.TryRegisterP2EndTurnForRound(2UL, 1, "Bot2-repeat", out reason),
              "Bot 2 duplicate EndTurn in same turn is deduped");
        Check(!TurnCoordinator.TryRegisterP2EndTurnForRound(3UL, 1, "Bot3-repeat", out reason),
              "Bot 3 duplicate EndTurn in same turn is deduped");
        Check(TurnCoordinator.P2EndTurnEnqueuedCountThisTurn == 3,
              "duplicates do not increment any bot's enqueue count");

        // Same bot, next turn is a fresh registration after the turn-switch clear.
        TurnCoordinator.ClearPerBotEndTurnState("Test5213-turn-2");
        Check(TurnCoordinator.TryRegisterP2EndTurnForRound(2UL, 2, "Bot2-turn2", out reason),
              "Bot 2 can register again on turn 2");
        Check(TurnCoordinator.IsP2EndTurnEnqueuedForRound(2UL, 2) &&
              !TurnCoordinator.IsP2EndTurnEnqueuedForRound(2UL, 1),
              "turn switch clears stale round registrations but keeps the new one");
        Check(TurnCoordinator.GetP2EndTurnEnqueuedCountForRound(2UL, 2) == 1,
              "Bot 2 turn-2 enqueue count is exactly 1");

        // Retry / fail-open / fallback budgets must not leak between owners.
        TurnCoordinator.IncrementP2EndTurnRetryForRound(4UL, 1);
        Check(TurnCoordinator.GetP2EndTurnRetryCountForRound(4UL, 1) == 1 &&
              TurnCoordinator.GetP2EndTurnRetryCountForRound(2UL, 1) == 0,
              "retry budget is per bot");
        TurnCoordinator.MarkP2EndTurnFailedOpenForRound(4UL, 1);
        Check(TurnCoordinator.IsP2EndTurnFailedOpenForRound(4UL, 1) &&
              !TurnCoordinator.IsP2EndTurnFailedOpenForRound(2UL, 1),
              "fail-open latch is per bot");
        TurnCoordinator.MarkP2FallbackEndTurnQueuedForRound(4UL, 1);
        Check(TurnCoordinator.IsP2FallbackEndTurnQueuedForRound(4UL, 1) &&
              !TurnCoordinator.IsP2FallbackEndTurnQueuedForRound(2UL, 1),
              "fallback EndTurn latch is per bot");
        TurnCoordinator.MarkP2EndTurnSeenForRound(4UL, 1);
        TurnCoordinator.MarkP2TurnConfirmedForRound(4UL, 1);
        Check(!TurnCoordinator.IsP2EndTurnSeenForRound(2UL, 1) &&
              !TurnCoordinator.IsP2TurnConfirmedForRound(2UL, 1),
              "seen/confirmed turn state is per bot");

        // Invalid owner is rejected.
        Check(!TurnCoordinator.TryRegisterP2EndTurnForRound(0UL, 1, "invalid", out reason) &&
              reason == "invalid-owner-or-round",
              "netId=0 is rejected by the per-bot ledger");

        // Turn / combat reset clears ALL bots.
        TurnCoordinator.ClearPerBotEndTurnState("Test5213-new-turn");
        Check(TurnCoordinator.P2EndTurnEnqueuedTurnByBot.Count == 0 &&
              TurnCoordinator.P2FallbackEndTurnQueuedTurnByBot.Count == 0 &&
              TurnCoordinator.P2EndTurnRetryCountByBot.Count == 0,
              "new turn clears every bot's EndTurn state");
        Check(TurnCoordinator.TryRegisterP2EndTurnForRound(2UL, 1, "Bot2-after-reset", out reason),
              "Bot 2 can register after the turn reset");

        // Serial pipeline still starts at Bot 2, holds it, then advances 3 -> 4.
        var snaps = new List<LocalSquadManager5_209.BotTurnSnapshot>();
        snaps.Add(new LocalSquadManager5_209.BotTurnSnapshot { NetId = 2UL, IsAlive = true, IsReadyToEndTurn = false });
        snaps.Add(new LocalSquadManager5_209.BotTurnSnapshot { NetId = 3UL, IsAlive = true, IsReadyToEndTurn = false });
        snaps.Add(new LocalSquadManager5_209.BotTurnSnapshot { NetId = 4UL, IsAlive = true, IsReadyToEndTurn = false });
        Check(LocalSquadManager5_209.PickNextActiveBot(snaps, 0UL) == 2UL,
              "serial pipeline starts at Bot 2");
        Check(LocalSquadManager5_209.PickNextActiveBot(snaps, 2UL) == 2UL,
              "serial pipeline holds Bot 2 until it ends its turn");
        snaps[0] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 2UL, IsAlive = true, IsReadyToEndTurn = true };
        Check(LocalSquadManager5_209.PickNextActiveBot(snaps, 2UL) == 3UL,
              "serial pipeline advances to Bot 3 (not Bot 4)");
        snaps[1] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 3UL, IsAlive = true, IsReadyToEndTurn = true };
        Check(LocalSquadManager5_209.PickNextActiveBot(snaps, 3UL) == 4UL,
              "serial pipeline advances to Bot 4 last");
        snaps[2] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 4UL, IsAlive = true, IsReadyToEndTurn = true };
        Check(LocalSquadManager5_209.PickNextActiveBot(snaps, 4UL) == 0UL,
              "serial pipeline completes when all bots ended turn");

        LocalSquadManager5_209.ResetCombatTurnPipelineForNewRound(1);
        LocalSquadManager5_209.ActiveCombatBotNetId = 4UL;
        LocalSquadManager5_209.ResetCombatTurnPipelineForNewRound(2);
        Check(LocalSquadManager5_209.ActiveCombatBotNetId == 0UL,
              "new round rewinds a stale Bot 4 cursor to Bot 2 starting position");

        // ObserverMode zero-intrusion.
        bool prevObs = ObserverMode.ObserverOnlyModeRaw;
        try
        {
            ObserverMode.ObserverOnlyModeRaw = true;
            Check(!TurnCoordinator.IsManagedBotNetId(2UL) &&
                  !TurnCoordinator.IsManagedBotNetId(4UL),
                  "ObserverMode keeps all managed bots out of the coordinator");
        }
        finally
        {
            ObserverMode.ObserverOnlyModeRaw = prevObs;
        }

        TurnCoordinator.ClearPerBotEndTurnState("Test5213-done");
        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
cs_path = os.path.join(SCRATCH_BIN, "Test5213.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5213.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5213.runtimeconfig.json")
with open(cs_path, "w", encoding="utf-8") as f:
    f.write(CS_CODE)
with open(rc_path, "w", encoding="utf-8") as f:
    json.dump({
        "runtimeOptions": {
            "tfm": "net10.0",
            "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
            "additionalProbingPaths": [STS2_DIR, SCRATCH_BIN],
        }
    }, f)

cmd = [
    CSC, "/nologo", "/noconfig", "/nostdlib+", "/target:exe", "/out:" + exe_path,
    "/r:" + os.path.join(STS2_DIR, "mscorlib.dll"),
    "/r:" + os.path.join(STS2_DIR, "netstandard.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Private.CoreLib.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Runtime.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Collections.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Console.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Runtime.Serialization.Formatters.dll"),
    "/r:" + os.path.join(STS2_DIR, "GodotSharp.dll"),
    "/r:" + MOD_DLL,
    "/r:" + os.path.join(STS2_DIR, "sts2.dll"),
    cs_path,
]
c_res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
if c_res.returncode != 0:
    print(c_res.stdout)
    print(c_res.stderr)
    sys.exit(1)

r_res = subprocess.run(["dotnet", exe_path], capture_output=True, text=True, encoding="utf-8", errors="replace")
print(r_res.stdout)
if r_res.stderr:
    print(r_res.stderr)
if r_res.returncode != 0 or py_fail > 0:
    sys.exit(1)

print("ALL_5_213_TESTS_PASSED")
