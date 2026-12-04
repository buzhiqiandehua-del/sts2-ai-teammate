using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Rooms;

public static class Test5158Unit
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
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate"
            };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };
        return RunTests();
    }

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void SetFieldOrProp(object obj, string name, object val)
    {
        if (obj == null) return;
        Type t = obj.GetType();
        while (t != null)
        {
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            t = t.BaseType;
        }
    }

    private sealed class FakeRewardsSync
    {
        public bool Completed = false;
        public int SkipCalls = 0;
        public ulong NetIdAtSkip = 0;

        public bool IsRewardsSetCompleted(object set)
        {
            return Completed;
        }

        public void SkipLocalRewardsSet()
        {
            SkipCalls++;
            NetIdAtSkip = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
            Completed = true;
        }
    }

    static int RunTests()
    {
        // 1. Verify EnforceLocalPlayer1Identity restores LocalContext.NetId from 2 -> 1
        LocalContext.NetId = 2UL;
        bool changed = TurnCoordinator.EnforceLocalPlayer1Identity("unit-test", 1UL);
        ulong after1 = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
        bool unchanged = TurnCoordinator.EnforceLocalPlayer1Identity("unit-test-noop", 1UL);
        Assert(changed && after1 == 1UL && !unchanged, "EnforceLocalPlayer1Identity restores NetId=1 from drifted NetId=2");

        // 2. Verify sts2.dll hook targets exist for combat-end & rewards screen guards
        MethodInfo mBegin = typeof(RewardsSetSynchronizer).GetMethod("BeginRewardsSet", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo mShow = typeof(NRewardsScreen).GetMethod("ShowScreen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo mEndCombat = typeof(CombatManager).GetMethod("EndCombatInternal", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
        Assert(mBegin != null && mShow != null && mEndCombat != null, "sts2.dll targets BeginRewardsSet, NRewardsScreen.ShowScreen, CombatManager.EndCombatInternal exist");

        // 3. Verify Harmony prefix methods exist and are safe to invoke
        FlowPatches.RewardRuntimeGatePatches.CombatManagerEndCombatPrefix();
        FlowPatches.RewardRuntimeGatePatches.RewardsSetBeginPrefix();
        FlowPatches.RewardRuntimeGatePatches.RewardsScreenShowScreenPrefix();
        Assert(true, "RewardRuntimeGatePatches P1 identity prefix methods execute safely");

        // 4. Verify ResolveActiveCombatRoom & HasVisibleProceedButton handle CombatRoom / EventRoom safely
        var evRoom = (EventRoom)FormatterServices.GetUninitializedObject(typeof(EventRoom));
        var cbRoom = (CombatRoom)FormatterServices.GetUninitializedObject(typeof(CombatRoom));
        var resolvedNull1 = LocalDuoHost.ResolveActiveCombatRoom(evRoom, null, null);
        var resolvedNull2 = LocalDuoHost.ResolveActiveCombatRoom(cbRoom, null, null);
        bool hasProceedNull = LocalDuoHost.HasVisibleProceedButton(null);
        Assert(resolvedNull1 == null && resolvedNull2 == null && !hasProceedNull, "ResolveActiveCombatRoom & HasVisibleProceedButton handle null rooms safely");

        // 5. Verify TryEnsureLocalRewardsSetCompletedOrSkipped enforces NetId=1 BEFORE SkipLocalRewardsSet
        var p1 = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p1, "<NetId>k__BackingField", 1UL);
        var fakeSync = new FakeRewardsSync();
        var fakeSet = new object();
        LocalContext.NetId = 2UL;
        bool didSkip = LocalDuoHost.TryEnsureLocalRewardsSetCompletedOrSkipped(fakeSync, p1, fakeSet, "unit-stall");
        bool secondSkip = LocalDuoHost.TryEnsureLocalRewardsSetCompletedOrSkipped(fakeSync, p1, fakeSet, "unit-stall-2");
        Assert(didSkip && fakeSync.SkipCalls == 1 && fakeSync.NetIdAtSkip == 1UL && !secondSkip,
            "TryEnsureLocalRewardsSetCompletedOrSkipped enforces P1 NetId=1 before SkipLocalRewardsSet and avoids double-skip");

        // 6. Verify source-level wiring in AiTeammateMod.cs & LocalDuoHost.cs
        string modSrc = File.ReadAllText(@"F:\dev\AiTeammate\src\AiTeammateMod.cs");
        string duoSrc = File.ReadAllText(@"F:\dev\AiTeammate\src\LocalDuoHost.cs");
        Assert(modSrc.Contains("Directive #5.158") || modSrc.Contains("Directive #5.159") || modSrc.Contains("Directive #5.16"), "Build Fingerprint updated to Directive #5.158 or later");
        Assert(duoSrc.Contains("EmbeddedCombatRoom") && duoSrc.Contains("No native reward set state"),
            "LocalDuoHost handles NEventRoom.EmbeddedCombatRoom ProceedButton & No native reward set state recovery");

        Console.WriteLine(string.Format("Summary: {0} passed, {1} failed", Passed, Failed));
        return Failed > 0 ? 1 : 0;
    }
}
