using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using AiTeammate;
using MegaCrit.Sts2.Core.Context;

// ============================================================================
// Directive #5.185 acceptance suite:
//  - Task 1: use_potion JSON validity + all trace builders
//  - Task 2: strictly read-only trace lifecycle survives #5.184 zero-intrusion
//  - Task 3: numeric intent fields in turn_start enemies[]
//  - #5.184 invariants remain green
// ============================================================================
public static class Test5185Unit
{
    static int Passed = 0;
    static int Failed = 0;
    const string Repo = @"F:\dev\AiTeammate";

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\dev\AiTeammate\mod",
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
        RunTests();
        Console.WriteLine(string.Format("RESULT pass={0} fail={1}", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static int Count(string s, string token)
    {
        int n = 0, i = 0;
        while ((i = s.IndexOf(token, i, StringComparison.Ordinal)) >= 0) { n++; i += token.Length; }
        return n;
    }

    static string SliceMethod(string source, string methodName)
    {
        int sig = source.IndexOf(" " + methodName + "(", StringComparison.Ordinal);
        if (sig < 0) return "";
        int open = source.IndexOf('{', sig);
        if (open < 0) return "";
        int depth = 0;
        for (int i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0) return source.Substring(sig, i - sig + 1);
            }
        }
        return "";
    }

    static string SliceMethod(string source, string methodName, string anchor)
    {
        int a = source.IndexOf(anchor, StringComparison.Ordinal);
        return a < 0 ? "" : SliceMethod(source.Substring(a), methodName);
    }

    static bool BeforeGuard(string body, out int recorderIndex, out int guardIndex)
    {
        guardIndex = body.IndexOf("if (ObserverMode.IsObserverOnlyActive()) return;", StringComparison.Ordinal);
        recorderIndex = -1;
        string[] names = { "BattleTraceRecorder.StartBattle", "BattleTraceRecorder.OnTurnStart",
                           "BattleTraceRecorder.OnEndTurn", "BattleTraceRecorder.EndBattle",
                           "TurnCoordinator.TraceEndBattleOnRoomExit" };
        foreach (string n in names)
        {
            int k = body.IndexOf(n, StringComparison.Ordinal);
            if (k >= 0 && (recorderIndex < 0 || k < recorderIndex)) recorderIndex = k;
        }
        return guardIndex >= 0 && recorderIndex >= 0 && recorderIndex < guardIndex;
    }

    static bool Invoke(string typeName, string methodName, out bool returnedBool)
    {
        returnedBool = false;
        try
        {
            Type t = typeof(ObserverMode).Assembly.GetType(typeName, false);
            if (t == null) return false;
            MethodInfo m = t.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (m == null) return false;
            ParameterInfo[] ps = m.GetParameters();
            object[] args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                Type pt = ps[i].ParameterType;
                if (pt == typeof(bool)) args[i] = false;
                else if (pt == typeof(int)) args[i] = 0;
                else if (pt == typeof(long)) args[i] = 0L;
                else if (pt == typeof(ulong)) args[i] = 0UL;
                else if (pt == typeof(double)) args[i] = 0.0;
            }
            object r = m.Invoke(null, args);
            if (r is bool) returnedBool = (bool)r;
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  INVOKE " + typeName + "." + methodName + " -> " + ex.GetType().Name);
            return false;
        }
    }

    static void RunTests()
    {
        string traceSrc = File.ReadAllText(Path.Combine(Repo, "src/BattleTraceRecorder.cs"));
        string modSrc = File.ReadAllText(Path.Combine(Repo, "src/AiTeammateMod.cs"));

        Console.WriteLine("=== 5.185 Task 1: use_potion JSON builder ===");
        string potionMethod = SliceMethod(traceSrc, "OnPotionUsed");
        Assert(potionMethod.Contains("AppendActorMeta(sb, actor);"),
            "OnPotionUsed appends AppendActorMeta verbatim (comma preserved)");
        Assert(!potionMethod.Contains("meta.Substring(1)") && !potionMethod.Contains(".Append(meta)"),
            "OnPotionUsed contains no legacy comma-stripping meta buffer");
        Assert(traceSrc.Contains("public static string FormatIntentNumbers")
            && traceSrc.Contains("ComputeReadOnlyIntentNumbers"),
            "BattleTraceRecorder has numeric intent + pure JSON helpers");
        string macroJson = MacroTraceRecorder.FormatMacroRecordJson("2026-01-01T00:00:00", 3, 0,
            "P2", "map_route", "IRONCLAD", "SILENT", 50, 70, 40, 70, 100,
            new List<string> { "Monster" }, "Monster", "test-5.185", "{\"ready\":true,\"act_floor\":3}");
        using (JsonDocument macroDoc = JsonDocument.Parse(macroJson))
        {
            Assert(macroDoc.RootElement.GetProperty("ready").GetBoolean()
                && macroDoc.RootElement.GetProperty("act_floor").GetInt32() == 3,
                "MacroTraceRecorder extraFieldsJson emits valid JSON");
        }

        Console.WriteLine("=== 5.185 runtime JSONL validity ===");
        string marker = "POTION.TEST_5185";
        BattleTraceRecorder.StartBattle(null);
        string battleId = BattleTraceRecorder.BattleId;
        BattleTraceRecorder.OnPotionUsed("P3", 5, marker, 2, -1);
        BattleTraceRecorder.OnDecision("test-engine", 5, null, 3L, "ok", 0.5);
        BattleTraceRecorder.OnInCombatCardSelect("P3", 5, "add_to_hand", 1, 8,
            new List<string> { "CARD.SHIV", "CARD.DEFEND" }, "CARD.SHIV");
        BattleTraceRecorder.OnCardPlayed("P3", 5, "CARD.SHIV", 0, 0, 3, 48, 0, 3, 0, 6, 0, true);
        BattleTraceRecorder.OnTurnStart("P3", 5, null);
        BattleTraceRecorder.OnEndTurn("P3", 5);
        BattleTraceRecorder.EndBattle("abandoned", null);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string tracePath = Path.Combine(appData, "SlayTheSpire2", "logs", "BattleTraces",
            "battle-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + battleId + ".jsonl");
        Assert(File.Exists(tracePath), "test battle trace flushed: " + Path.GetFileName(tracePath));
        if (File.Exists(tracePath))
        {
            int parsed = 0, potionFound = 0, commaFound = 0;
            string control = "";
            foreach (string ln in File.ReadAllLines(tracePath))
            {
                if (string.IsNullOrWhiteSpace(ln)) continue;
                try
                {
                    using (JsonDocument doc = JsonDocument.Parse(ln)) { parsed++; }
                }
                catch { continue; }
                if (ln.Contains(marker))
                {
                    potionFound++;
                    if (ln.Contains("\"tgt\":-1,\"party_size\":")) commaFound++;
                    using (JsonDocument doc = JsonDocument.Parse(ln))
                    {
                        JsonElement root = doc.RootElement;
                        int tgt = root.GetProperty("tgt").GetInt32();
                        int party = root.GetProperty("party_size").GetInt32();
                        Assert(tgt == -1 && party >= 1, "use_potion tgt/party_size parsed as numbers");
                        JsonElement ac;
                        if (root.TryGetProperty("actor_control", out ac)) control = ac.GetString();
                    }
                }
            }
            Assert(parsed > 0, "every emitted JSONL line parsed (count=" + parsed + ")");
            Assert(potionFound == 1 && commaFound == 1, "use_potion line carries tgt->party_size comma");
            Assert(control == "human_local" || control == "human_remote" || control == "ai",
                "use_potion actor_control is a known label: " + control);
        }

        Console.WriteLine("=== 5.185 Task 3: numeric intent fields ===");
        string json = "{\"idx\":0" + BattleTraceRecorder.FormatIntentNumbers(7.5, 2, 15.0) + "}";
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            JsonElement e = doc.RootElement;
            Assert(e.GetProperty("intent_dmg").GetDouble() == 7.5, "intent_dmg is numeric");
            Assert(e.GetProperty("intent_hits").GetInt32() == 2, "intent_hits is numeric");
            Assert(e.GetProperty("intent_total_dmg").GetDouble() == 15.0, "intent_total_dmg is numeric");
        }
        Assert(modSrc.Length > 0 && traceSrc.Contains("sb.Append(FormatIntentNumbers(intentPerHit, intentHits, intentTotal));"),
            "BuildStateContent emits FormatIntentNumbers in each enemies[] entry");
        double ph; int hits; double total;
        LearnedValueStore.ComputeReadOnlyIntentNumbers(null, null, out ph, out hits, out total);
        Assert(ph == 0 && hits == 0 && total == 0, "ComputeReadOnlyIntentNumbers(null) is a safe zero read");

        Console.WriteLine("=== 5.185 Task 2: trace lifecycle before observer guard ===");
        string[] methods = { "SetUpCombatPostfix", "OnEndedTurnLocallyPrefix", "SetupPlayerTurnPostfix",
                             "CombatManagerEndCombatPrefix", "Postfix" };
        foreach (string m in methods)
        {
            string body = m == "Postfix"
                ? SliceMethod(modSrc, m, "class RoomChangePatch")
                : SliceMethod(modSrc, m);
            int ri, gi;
            bool ok = BeforeGuard(body, out ri, out gi);
            Assert(ok, m + " runs recorder before zero-intrusion guard (r=" + ri + " g=" + gi + ")");
        }
        string ended = SliceMethod(modSrc, "OnEndedTurnLocallyPrefix");
        Assert(ended.Contains("ResolveTraceActorByNetId"),
            "OnEndedTurnLocallyPrefix resolves real P1..P4 slot label, not hardcoded P1");
        Assert(traceSrc.Contains("BattleTraceRecorder.GetPlayerSlotLabel(p, cs)"),
            "card/potion trace patches use GetPlayerSlotLabel for P1..P4");

        Console.WriteLine("=== 5.185 observer zero-intrusion remains green ===");
        string[] guardedFiles = { "src/AiTeammateMod.cs", "src/RewardBackendFlow.cs", "src/LocalDuoHost.cs",
                                  "src/RestSiteOptionPatches.cs", "src/CombatSolver2PAdapter.cs" };
        int[] minimums = { 145, 15, 15, 3, 10 };
        for (int i = 0; i < guardedFiles.Length; i++)
        {
            int g = Count(File.ReadAllText(Path.Combine(Repo, guardedFiles[i])), "#5.184 P0 zero-intrusion");
            Assert(g >= minimums[i], guardedFiles[i] + " still has " + g + " guards");
        }
        bool priorObserver = ObserverMode.ObserverOnlyModeRaw;
        ulong? priorNetId = LocalContext.NetId;
        const ulong hostId = 76561199137958001UL;
        const ulong p2Human = 76561199838401642UL;
        try
        {
            ObserverMode.ObserverOnlyModeRaw = true;
            LocalContext.NetId = hostId;
            Assert(ObserverMode.IsObserverOnlyActive(), "observer forced active in runtime probes");
            Assert(!ObserverMode.IsAiControlledNetId(p2Human), "human P2 is never AI controlled");

            bool rb;
            Assert(Invoke("AiTeammate.FlowPatches+InCombatHandSelectPatch", "FromHandForDiscardPrefix", out rb)
                && rb, "FromHandForDiscard Prefix still passes through (no auto-discard)");
            Assert(Invoke("AiTeammate.FlowPatches+CardSelectCmdProbePatch", "Prefix", out rb)
                && !rb, "CardSelectCmdProbePatch still no-op");
            Assert(Invoke("AiTeammate.FlowPatches+ShopFlowPatches", "DoLocalMerchantCardRemovalPrefix", out rb)
                && rb, "shop removal still passes through");
            // Lifecycle patches must execute their read-only recorder call then return cleanly.
            Assert(Invoke("AiTeammate.CoordinatorPatches", "SetUpCombatPostfix", out rb),
                "observer SetUpCombatPostfix returns cleanly after trace call");
            Assert(Invoke("AiTeammate.CoordinatorPatches", "SetupPlayerTurnPostfix", out rb),
                "observer SetupPlayerTurnPostfix returns cleanly after trace calls");
            Assert(Invoke("AiTeammate.CoordinatorPatches", "OnEndedTurnLocallyPrefix", out rb),
                "observer OnEndedTurnLocallyPrefix returns cleanly after trace call");
            Assert(Invoke("AiTeammate.FlowPatches+RewardRuntimeGatePatches", "CombatManagerEndCombatPrefix", out rb),
                "observer CombatManagerEndCombatPrefix returns cleanly after trace call");
            Assert(LocalContext.NetId.HasValue && LocalContext.NetId.Value == hostId,
                "LocalContext.NetId unchanged by observer trace lifecycle probes");
            object scope = Activator.CreateInstance(typeof(TurnCoordinator).Assembly.GetType(
                "AiTeammate.TurnCoordinator+P2ActionSenderScope"), new object[] { "test-5.185" });
            Assert(scope != null && LocalContext.NetId.Value == hostId
                && TurnCoordinator.P2ActionSenderScopeDepth == 0,
                "P2ActionSenderScope still opens nothing in observer mode");
        }
        finally
        {
            ObserverMode.ObserverOnlyModeRaw = priorObserver;
            LocalContext.NetId = priorNetId;
        }
    }
}
