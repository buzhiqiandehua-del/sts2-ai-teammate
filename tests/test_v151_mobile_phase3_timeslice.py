#!/usr/bin/env python3
"""
v1.5.1 PR-4 verification suite: Mobile 6-8ms cross-frame time-sliced Beam Search
state machine, BeamRootCache & LocalContext.NetId frame-boundary restore,
invalidation hooks, cooldown gating, and hard caps (Phase 3: P3-01..P3-10).

Runs completely offline without launching the game or loading ONNX weights.
"""

from __future__ import annotations

import json
import shutil
import subprocess
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = shutil.which("dotnet") or r"C:\Program Files\dotnet\dotnet.exe"

_pass = 0
_fail = 0


def check(cond: bool, msg: str) -> None:
    global _pass, _fail
    if cond:
        _pass += 1
        print(f"[PASS] {msg}")
    else:
        _fail += 1
        print(f"[FAIL] {msg}")


CS_RUNNER = r"""
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using AiTeammate;
using MegaCrit.Sts2.Core.Context;

class TestV151Phase3TimeSliceRunner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond)
        {
            _pass++;
            Console.WriteLine("[C# PASS] " + msg);
        }
        else
        {
            _fail++;
            Console.WriteLine("[C# FAIL] " + msg);
        }
    }

    static void SpinMs(double ms)
    {
        Stopwatch w = Stopwatch.StartNew();
        while (w.Elapsed.TotalMilliseconds < ms)
        {
            Thread.SpinWait(50);
        }
    }

    static NativeTacticalRlEngine.BeamTimeSliceState CreateSyntheticState(
        string actorTag,
        int maxDepth,
        int maxBeamWidth,
        int maxBeamNodes,
        int maxTotalSlices,
        double maxTotalComputeMs)
    {
        NativeTacticalRlEngine.BeamNode root = new NativeTacticalRlEngine.BeamNode();
        root.Energy = 3;
        root.TotalScore = 0.0;
        root.Steps = new List<NativePlannedAction>();

        NativeTacticalRlEngine.BeamTimeSliceState st = new NativeTacticalRlEngine.BeamTimeSliceState();
        st.ActorTag = actorTag;
        st.Depth = 0;
        st.MaxDepth = maxDepth;
        st.Bi = 0;
        st.Beam = new List<NativeTacticalRlEngine.BeamNode>();
        st.Beam.Add(root);
        st.NextBeam = new List<NativeTacticalRlEngine.BeamNode>();
        st.RootNode = root;
        st.BestComplete = root;
        st.BestCompleteTerminal = 0.0;
        st.AllCandidateNodes = new List<NativeTacticalRlEngine.BeamNode>();
        st.VisitedStates = new Dictionary<long, double>();
        st.NodesEvaluated = 1;
        st.MaxBeamNodes = maxBeamNodes;
        st.MaxBeamWidth = maxBeamWidth;
        st.MaxTotalSlices = maxTotalSlices;
        st.MaxTotalComputeMs = maxTotalComputeMs;
        st.Status = NativeTacticalRlEngine.TimeSliceSearchStatus.InProgress;
        return st;
    }

    static void ExpandSyntheticNode(
        NativeTacticalRlEngine.BeamTimeSliceState state,
        NativeTacticalRlEngine.BeamNode node,
        int branchFactor,
        double spinMsPerNode)
    {
        if (spinMsPerNode > 0.0) SpinMs(spinMsPerNode);
        for (int b = 0; b < branchFactor; b++)
        {
            int actionId = (state.Depth + 1) * 100 + (state.Bi + 1) * 10 + b;
            double delta = ((actionId * 37 + 13) % 29) - 5.0;
            NativePlannedAction act = new NativePlannedAction();
            act.Action = new EngineAction { Kind = "play_card", Card = "SYN_" + actionId, Tgt = b, Ord = node.Steps.Count };
            List<NativePlannedAction> nextSteps = new List<NativePlannedAction>(node.Steps);
            nextSteps.Add(act);
            NativeTacticalRlEngine.BeamNode child = new NativeTacticalRlEngine.BeamNode();
            child.Energy = Math.Max(0, node.Energy - 1);
            child.TotalScore = node.TotalScore + delta;
            child.Steps = nextSteps;

            state.NodesEvaluated++;
            state.NextBeam.Add(child);
            state.AllCandidateNodes.Add(child);
            if (child.TotalScore > state.BestCompleteTerminal)
            {
                state.BestCompleteTerminal = child.TotalScore;
                state.BestComplete = child;
            }
        }
    }

    static void SortAndPruneSynthetic(NativeTacticalRlEngine.BeamTimeSliceState state)
    {
        state.NextBeam.Sort(delegate(NativeTacticalRlEngine.BeamNode a, NativeTacticalRlEngine.BeamNode b)
        {
            return b.TotalScore.CompareTo(a.TotalScore);
        });
        if (state.NextBeam.Count > state.MaxBeamWidth)
        {
            state.NextBeam.RemoveRange(state.MaxBeamWidth, state.NextBeam.Count - state.MaxBeamWidth);
        }
        state.Beam = state.NextBeam;
        state.NextBeam = new List<NativeTacticalRlEngine.BeamNode>();
    }

    static List<NativePlannedAction> FinalizeSynthetic(NativeTacticalRlEngine.BeamTimeSliceState state, double elapsedMs)
    {
        List<NativePlannedAction> plan = new List<NativePlannedAction>();
        if (state.BestComplete != null && state.BestComplete.Steps != null)
        {
            for (int i = 0; i < state.BestComplete.Steps.Count; i++)
            {
                plan.Add(state.BestComplete.Steps[i]);
            }
        }
        state.ResultPlan = plan;
        state.Status = NativeTacticalRlEngine.TimeSliceSearchStatus.Completed;
        return plan;
    }

    static string FormatPlan(List<NativePlannedAction> plan)
    {
        if (plan == null) return "<null>";
        List<string> parts = new List<string>(plan.Count);
        for (int i = 0; i < plan.Count; i++)
        {
            EngineAction a = plan[i] != null ? plan[i].Action : null;
            parts.Add(a != null ? (a.Kind + ":" + (a.Card ?? "") + "@" + a.Tgt) : "null");
        }
        return string.Join("->", parts.ToArray());
    }

    static void TestP3_01_TimeSliceEquivalenceVsSync()
    {
        NativeTacticalRlEngine.ClearAllTimeSliceSearches("p3-01-init");

        NativeTacticalRlEngine.BeamTimeSliceState syncCaptured = null;
        List<NativePlannedAction> syncPlan;
        NativeTacticalRlEngine.TimeSliceSearchStatus syncStatus = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
            "P2_SYNC",
            2UL,
            false,
            1.0,
            10000.0,
            delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
            delegate() { return LearnedValueStore.BeginBeamRootCache(null, null); },
            delegate()
            {
                syncCaptured = CreateSyntheticState("P2_SYNC", 3, 3, 200, 100, 10000.0);
                return syncCaptured;
            },
            delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
            {
                ExpandSyntheticNode(s, n, 4, 0.0);
            },
            SortAndPruneSynthetic,
            FinalizeSynthetic,
            null,
            out syncPlan);

        NativeTacticalRlEngine.BeamTimeSliceState sliceCaptured = null;
        List<NativePlannedAction> slicePlan = null;
        int inProgressFrames = 0;
        NativeTacticalRlEngine.TimeSliceSearchStatus sliceStatus = NativeTacticalRlEngine.TimeSliceSearchStatus.Idle;
        for (int frame = 0; frame < 50; frame++)
        {
            sliceStatus = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
                "P2_SLICE",
                2UL,
                false,
                2.0 + frame * 0.016,
                0.000001,
                delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
                delegate() { return LearnedValueStore.BeginBeamRootCache(null, null); },
                delegate()
                {
                    sliceCaptured = CreateSyntheticState("P2_SLICE", 3, 3, 200, 100, 10000.0);
                    return sliceCaptured;
                },
                delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
                {
                    ExpandSyntheticNode(s, n, 4, 0.05);
                },
                SortAndPruneSynthetic,
                FinalizeSynthetic,
                null,
                out slicePlan);
            if (sliceStatus == NativeTacticalRlEngine.TimeSliceSearchStatus.InProgress)
            {
                inProgressFrames++;
            }
            else
            {
                break;
            }
        }

        string syncFmt = FormatPlan(syncPlan);
        string sliceFmt = FormatPlan(slicePlan);
        Check(syncStatus == NativeTacticalRlEngine.TimeSliceSearchStatus.Completed
            && sliceStatus == NativeTacticalRlEngine.TimeSliceSearchStatus.Completed,
            "P3-01: both sync and multi-frame sliced search reach Completed");
        Check(inProgressFrames >= 4,
            "P3-01: sliced search yielded across multiple frames (inProgressFrames=" + inProgressFrames + ")");
        Check(syncFmt == sliceFmt,
            "P3-01: exact action sequence matches sync 100% (" + sliceFmt + ")");
        Check(syncCaptured != null && sliceCaptured != null
            && Math.Abs(syncCaptured.BestCompleteTerminal - sliceCaptured.BestCompleteTerminal) < 1e-9
            && syncCaptured.NodesEvaluated == sliceCaptured.NodesEvaluated,
            string.Format("P3-01: BestCompleteTerminal ({0:F2} vs {1:F2}) and NodesEvaluated ({2} vs {3}) identical",
                syncCaptured != null ? syncCaptured.BestCompleteTerminal : -1.0,
                sliceCaptured != null ? sliceCaptured.BestCompleteTerminal : -1.0,
                syncCaptured != null ? syncCaptured.NodesEvaluated : -1,
                sliceCaptured != null ? sliceCaptured.NodesEvaluated : -1));
    }

    static void TestP3_02_TimeSliceRespects6To8MsBudget()
    {
        NativeTacticalRlEngine.ClearAllTimeSliceSearches("p3-02-init");
        int inProgressFrames = 0;
        bool everyFrameMadeProgress = true;
        double maxFrameMs = 0.0;
        List<NativePlannedAction> plan = null;
        NativeTacticalRlEngine.TimeSliceSearchStatus status = NativeTacticalRlEngine.TimeSliceSearchStatus.Idle;

        for (int frame = 0; frame < 30; frame++)
        {
            int expandsThisFrame = 0;
            Stopwatch frameSw = Stopwatch.StartNew();
            status = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
                "P2_BUDGET",
                2UL,
                false,
                5.0 + frame * 0.016,
                7.0,
                delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
                delegate() { return LearnedValueStore.BeginBeamRootCache(null, null); },
                delegate()
                {
                    return CreateSyntheticState("P2_BUDGET", 3, 4, 400, 30, 500.0);
                },
                delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
                {
                    expandsThisFrame++;
                    ExpandSyntheticNode(s, n, 4, 2.5);
                },
                SortAndPruneSynthetic,
                FinalizeSynthetic,
                null,
                out plan);
            double elapsed = frameSw.Elapsed.TotalMilliseconds;
            if (elapsed > maxFrameMs) maxFrameMs = elapsed;
            if (status == NativeTacticalRlEngine.TimeSliceSearchStatus.InProgress)
            {
                inProgressFrames++;
                if (expandsThisFrame < 1) everyFrameMadeProgress = false;
            }
            else
            {
                break;
            }
        }

        Check(status == NativeTacticalRlEngine.TimeSliceSearchStatus.Completed && inProgressFrames >= 2,
            "P3-02: 7ms budget splits search across multiple InProgress frames (frames=" + inProgressFrames + ")");
        Check(everyFrameMadeProgress,
            "P3-02: every InProgress frame expanded at least 1 bi node");
        Check(maxFrameMs < 60.0,
            string.Format("P3-02: single slice bounded near 7ms budget (maxFrameMs={0:F2})", maxFrameMs));
    }

    static void TestP3_03_BeamRootCacheRestoredAndClearedEveryFrame()
    {
        NativeTacticalRlEngine.ClearAllTimeSliceSearches("p3-03-init");
        LearnedValueStore.BeamRootEncounterCache sentinel = new LearnedValueStore.BeamRootEncounterCache();
        LearnedValueStore.BeamRootEncounterCache orig = LearnedValueStore.RestoreBeamRootCache(sentinel);
        try
        {
            int beginCalls = 0;
            LearnedValueStore.BeamRootEncounterCache frame1Cache = null;
            bool allFramesSawSameCache = true;
            bool allFramesRestoredSentinel = true;
            int framesRun = 0;
            List<NativePlannedAction> plan = null;
            NativeTacticalRlEngine.TimeSliceSearchStatus status = NativeTacticalRlEngine.TimeSliceSearchStatus.Idle;

            for (int f = 0; f < 10; f++)
            {
                status = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
                    "P2_CACHE",
                    2UL,
                    false,
                    1.0 + f * 0.016,
                    0.000001,
                    delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
                    delegate()
                    {
                        beginCalls++;
                        return LearnedValueStore.BeginBeamRootCache(null, null);
                    },
                    delegate()
                    {
                        return CreateSyntheticState("P2_CACHE", 2, 2, 100, 12, 500.0);
                    },
                    delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
                    {
                        LearnedValueStore.BeamRootEncounterCache cur = LearnedValueStore.GetCurrentThreadBeamRootCacheForTest();
                        if (frame1Cache == null) frame1Cache = cur;
                        if (cur == null || !object.ReferenceEquals(cur, frame1Cache))
                        {
                            allFramesSawSameCache = false;
                        }
                        ExpandSyntheticNode(s, n, 2, 0.05);
                    },
                    SortAndPruneSynthetic,
                    FinalizeSynthetic,
                    null,
                    out plan);
                framesRun++;
                if (!object.ReferenceEquals(LearnedValueStore.GetCurrentThreadBeamRootCacheForTest(), sentinel))
                {
                    allFramesRestoredSentinel = false;
                }
                if (status == NativeTacticalRlEngine.TimeSliceSearchStatus.Completed) break;
            }

            Check(beginCalls == 1 && framesRun >= 3,
                "P3-03: BeginBeamRootCache called once across " + framesRun + " frames (beginCalls=" + beginCalls + ")");
            Check(frame1Cache != null && !object.ReferenceEquals(frame1Cache, sentinel) && allFramesSawSameCache,
                "P3-03: subsequent frames restored exact same RootCache instance");
            Check(allFramesRestoredSentinel,
                "P3-03: thread _beamRootCache restored to prev sentinel after every frame");

            // Exception path check
            NativeTacticalRlEngine.ClearAllTimeSliceSearches("p3-03-ex-init");
            int exFrame = 0;
            for (int f = 0; f < 3; f++)
            {
                NativeTacticalRlEngine.StepTimeSliceCoreForTest(
                    "P2_CACHE_EX",
                    2UL,
                    false,
                    2.0 + f * 0.016,
                    0.000001,
                    delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
                    delegate() { return LearnedValueStore.BeginBeamRootCache(null, null); },
                    delegate() { return CreateSyntheticState("P2_CACHE_EX", 2, 2, 100, 12, 500.0); },
                    delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
                    {
                        exFrame++;
                        if (exFrame == 2) throw new InvalidOperationException("p3-03-injected");
                        ExpandSyntheticNode(s, n, 2, 0.05);
                    },
                    SortAndPruneSynthetic,
                    FinalizeSynthetic,
                    null,
                    out plan);
                if (exFrame >= 2) break;
            }
            Check(object.ReferenceEquals(LearnedValueStore.GetCurrentThreadBeamRootCacheForTest(), sentinel),
                "P3-03: thread _beamRootCache restored to sentinel even after exception");
        }
        finally
        {
            LearnedValueStore.EndBeamRootCache(orig);
        }
    }

    static void TestP3_04_LocalContextNetIdRestoredEveryFrame()
    {
        NativeTacticalRlEngine.ClearAllTimeSliceSearches("p3-04-init");
        ulong? origNetId = LocalContext.NetId;
        try
        {
            LocalContext.NetId = 1UL;
            bool insideSawBot2 = true;
            bool outsideSawP1 = true;
            int frames = 0;
            List<NativePlannedAction> plan = null;
            for (int f = 0; f < 10; f++)
            {
                NativeTacticalRlEngine.TimeSliceSearchStatus st = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
                    "P2_NETID",
                    2UL,
                    true,
                    1.0 + f * 0.016,
                    0.000001,
                    delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
                    delegate() { return LearnedValueStore.BeginBeamRootCache(null, null); },
                    delegate() { return CreateSyntheticState("P2_NETID", 2, 2, 100, 12, 500.0); },
                    delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
                    {
                        if (!LocalContext.NetId.HasValue || LocalContext.NetId.Value != 2UL) insideSawBot2 = false;
                        ExpandSyntheticNode(s, n, 2, 0.05);
                    },
                    SortAndPruneSynthetic,
                    FinalizeSynthetic,
                    null,
                    out plan);
                frames++;
                if (!LocalContext.NetId.HasValue || LocalContext.NetId.Value != 1UL) outsideSawP1 = false;
                if (st == NativeTacticalRlEngine.TimeSliceSearchStatus.Completed) break;
            }
            Check(frames >= 3 && insideSawBot2 && outsideSawP1,
                "P3-04: normal bot switches LocalContext.NetId=2 inside slice and restores 1 after every frame (frames=" + frames + ")");

            // Hybrid bot mode: shouldSwitchLocalCtx == false -> NetId MUST NOT change
            bool hybridNeverChanged = true;
            for (int f = 0; f < 5; f++)
            {
                NativeTacticalRlEngine.TimeSliceSearchStatus st = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
                    "P2_HYBRID",
                    99UL,
                    false,
                    2.0 + f * 0.016,
                    0.000001,
                    delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
                    delegate() { return LearnedValueStore.BeginBeamRootCache(null, null); },
                    delegate() { return CreateSyntheticState("P2_HYBRID", 2, 2, 100, 12, 500.0); },
                    delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
                    {
                        if (!LocalContext.NetId.HasValue || LocalContext.NetId.Value != 1UL) hybridNeverChanged = false;
                        ExpandSyntheticNode(s, n, 2, 0.05);
                    },
                    SortAndPruneSynthetic,
                    FinalizeSynthetic,
                    null,
                    out plan);
                if (!LocalContext.NetId.HasValue || LocalContext.NetId.Value != 1UL) hybridNeverChanged = false;
                if (st == NativeTacticalRlEngine.TimeSliceSearchStatus.Completed) break;
            }
            Check(hybridNeverChanged,
                "P3-04: hybrid bot mode never modifies LocalContext.NetId");
        }
        finally
        {
            LocalContext.NetId = origNetId;
        }
    }

    static void TestP3_05_InvalidateBotCombatPlansAbortsSlice()
    {
        NativeTacticalRlEngine.ClearAllTimeSliceSearches("p3-05-init");
        int beginCalls = 0;
        LearnedValueStore.BeamRootEncounterCache cache1 = null;
        LearnedValueStore.BeamRootEncounterCache cache2 = null;
        NativeTacticalRlEngine.BeamTimeSliceState stateAfterReset = null;
        List<NativePlannedAction> plan;

        NativeTacticalRlEngine.TimeSliceSearchStatus st1 = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
            "P2_INV",
            2UL,
            false,
            1.0,
            0.000001,
            delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
            delegate()
            {
                beginCalls++;
                return LearnedValueStore.BeginBeamRootCache(null, null);
            },
            delegate() { return CreateSyntheticState("P2_INV", 3, 3, 200, 12, 500.0); },
            delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
            {
                cache1 = LearnedValueStore.GetCurrentThreadBeamRootCacheForTest();
                ExpandSyntheticNode(s, n, 3, 0.05);
            },
            SortAndPruneSynthetic,
            FinalizeSynthetic,
            null,
            out plan);

        Check(st1 == NativeTacticalRlEngine.TimeSliceSearchStatus.InProgress
            && NativeTacticalRlEngine.HasActiveTimeSliceSearch("P2_INV"),
            "P3-05: frame 1 leaves slice InProgress in _activeTimeSliceByActor");

        LocalDuoHost.InvalidateBotCombatPlans("p1-card-executed");
        Check(!NativeTacticalRlEngine.HasActiveTimeSliceSearch("P2_INV")
            && NativeTacticalRlEngine.ActiveTimeSliceCountForTest == 0,
            "P3-05: InvalidateBotCombatPlans clears active slice immediately");

        int observedDepthOnRestart = -1;
        int observedBiOnRestart = -1;
        NativeTacticalRlEngine.StepTimeSliceCoreForTest(
            "P2_INV",
            2UL,
            false,
            1.02,
            0.000001,
            delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
            delegate()
            {
                beginCalls++;
                return LearnedValueStore.BeginBeamRootCache(null, null);
            },
            delegate()
            {
                stateAfterReset = CreateSyntheticState("P2_INV", 3, 3, 200, 12, 500.0);
                return stateAfterReset;
            },
            delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
            {
                observedDepthOnRestart = s.Depth;
                observedBiOnRestart = s.Bi;
                cache2 = LearnedValueStore.GetCurrentThreadBeamRootCacheForTest();
                ExpandSyntheticNode(s, n, 3, 0.05);
            },
            SortAndPruneSynthetic,
            FinalizeSynthetic,
            null,
            out plan);

        Check(beginCalls == 2 && observedDepthOnRestart == 0 && observedBiOnRestart == 0
            && cache1 != null && cache2 != null && !object.ReferenceEquals(cache1, cache2),
            "P3-05: next frame restarts from Depth=0, Bi=0 with a fresh RootCache");
        NativeTacticalRlEngine.ClearAllTimeSliceSearches("p3-05-cleanup");
    }

    static void TestP3_06_CombatEndClearsSliceState()
    {
        NativeTacticalRlEngine.ClearAllTimeSliceSearches("p3-06-init");
        List<NativePlannedAction> plan;
        NativeTacticalRlEngine.TimeSliceSearchStatus st = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
            "P2_END",
            2UL,
            false,
            1.0,
            0.000001,
            delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
            delegate() { return LearnedValueStore.BeginBeamRootCache(null, null); },
            delegate() { return CreateSyntheticState("P2_END", 3, 3, 200, 12, 500.0); },
            delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
            {
                ExpandSyntheticNode(s, n, 3, 0.05);
            },
            SortAndPruneSynthetic,
            FinalizeSynthetic,
            null,
            out plan);

        Check(st == NativeTacticalRlEngine.TimeSliceSearchStatus.InProgress
            && NativeTacticalRlEngine.ActiveTimeSliceCountForTest == 1,
            "P3-06: active slice registered before combat end");

        LocalDuoHost.ResetCombatTickStateForCombatEndForTest();
        Check(NativeTacticalRlEngine.ActiveTimeSliceCountForTest == 0
            && !NativeTacticalRlEngine.HasActiveTimeSliceSearch("P2_END"),
            "P3-06: ResetCombatTickStateForCombatEnd clears all active time-slice states");
    }

    static void TestP3_07_CooldownRecordedOnlyAfterCompleted()
    {
        NativeTacticalRlEngine.ClearAllTimeSliceSearches("p3-07-init");
        LocalDuoHost.ResetMobileSmoothSearchCooldown();

        double[] tickTimes = new double[] { 10.00, 10.02, 10.04, 10.06 };
        List<NativePlannedAction> plan = null;
        bool inProgressKeptCooldownUnset = true;
        bool completedRecordedAt1006 = false;

        for (int i = 0; i < tickTimes.Length; i++)
        {
            double now = tickTimes[i];
            bool resuming = NativeTacticalRlEngine.HasActiveTimeSliceSearch("P2_CD");
            bool allowed = resuming || LocalDuoHost.CanRunMobileSmoothSearchCore(false, true, false, now);
            if (!allowed) inProgressKeptCooldownUnset = false;

            NativeTacticalRlEngine.TimeSliceSearchStatus st = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
                "P2_CD",
                2UL,
                false,
                now,
                0.000001,
                delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
                delegate() { return LearnedValueStore.BeginBeamRootCache(null, null); },
                delegate() { return CreateSyntheticState("P2_CD", 2, 2, 100, 4, 500.0); },
                delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
                {
                    ExpandSyntheticNode(s, n, 2, 0.05);
                },
                SortAndPruneSynthetic,
                FinalizeSynthetic,
                null,
                out plan);

            if (st == NativeTacticalRlEngine.TimeSliceSearchStatus.InProgress)
            {
                if (LocalDuoHost.GetLastMobileSearchAtSecForTest() >= 0.0)
                {
                    inProgressKeptCooldownUnset = false;
                }
            }
            else if (st == NativeTacticalRlEngine.TimeSliceSearchStatus.Completed)
            {
                LocalDuoHost.RecordMobileSmoothSearchAt(now);
                completedRecordedAt1006 = Math.Abs(LocalDuoHost.GetLastMobileSearchAtSecForTest() - now) < 1e-9;
                break;
            }
        }

        double recordedAt = LocalDuoHost.GetLastMobileSearchAtSecForTest();
        Check(inProgressKeptCooldownUnset,
            "P3-07: InProgress frames do not write _lastMobileSearchAtSec and allow continuation");
        Check(completedRecordedAt1006 && recordedAt > 0.0,
            "P3-07: Completed frame writes _lastMobileSearchAtSec=" + recordedAt);
        Check(!LocalDuoHost.CanRunMobileSmoothSearchCore(false, true, false, recordedAt + 0.04),
            "P3-07: new search within 0.25s cooldown is blocked");
        Check(LocalDuoHost.CanRunMobileSmoothSearchCore(false, true, false, recordedAt + 0.26),
            "P3-07: new search after >= 0.25s cooldown is allowed");

        LocalDuoHost.ResetMobileSmoothSearchCooldown();
        NativeTacticalRlEngine.ClearAllTimeSliceSearches("p3-07-cleanup");
    }

    static void TestP3_08_MaxFramesAndTotalComputeCapTerminates()
    {
        NativeTacticalRlEngine.ClearAllTimeSliceSearches("p3-08-init");

        // Subcase A: MaxTotalSlices = 3
        NativeTacticalRlEngine.BeamTimeSliceState capFramesState = null;
        List<NativePlannedAction> capFramesPlan = null;
        int callsA = 0;
        NativeTacticalRlEngine.TimeSliceSearchStatus stA = NativeTacticalRlEngine.TimeSliceSearchStatus.Idle;
        for (int f = 0; f < 10; f++)
        {
            callsA++;
            stA = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
                "P2_CAP_FRAMES",
                2UL,
                false,
                1.0 + f * 0.016,
                0.000001,
                delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
                delegate() { return LearnedValueStore.BeginBeamRootCache(null, null); },
                delegate()
                {
                    capFramesState = CreateSyntheticState("P2_CAP_FRAMES", 5, 6, 1000, 3, 10000.0);
                    return capFramesState;
                },
                delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
                {
                    ExpandSyntheticNode(s, n, 4, 0.05);
                },
                SortAndPruneSynthetic,
                FinalizeSynthetic,
                null,
                out capFramesPlan);
            if (stA == NativeTacticalRlEngine.TimeSliceSearchStatus.Completed) break;
        }
        Check(stA == NativeTacticalRlEngine.TimeSliceSearchStatus.Completed
            && callsA == 3
            && capFramesState != null && capFramesState.HitBudgetOrCap
            && capFramesPlan != null && capFramesPlan.Count > 0
            && capFramesPlan[capFramesPlan.Count - 1].Action.Kind == "end_turn"
            && !NativeTacticalRlEngine.HasActiveTimeSliceSearch("P2_CAP_FRAMES"),
            "P3-08A: MaxTotalSlices=3 forces Completed on frame 3 with valid plan (calls=" + callsA + ")");

        // Subcase B: MaxTotalComputeMs = 12.0
        NativeTacticalRlEngine.BeamTimeSliceState capMsState = null;
        List<NativePlannedAction> capMsPlan = null;
        int callsB = 0;
        NativeTacticalRlEngine.TimeSliceSearchStatus stB = NativeTacticalRlEngine.TimeSliceSearchStatus.Idle;
        for (int f = 0; f < 20; f++)
        {
            callsB++;
            stB = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
                "P2_CAP_MS",
                2UL,
                false,
                2.0 + f * 0.016,
                5.0,
                delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
                delegate() { return LearnedValueStore.BeginBeamRootCache(null, null); },
                delegate()
                {
                    capMsState = CreateSyntheticState("P2_CAP_MS", 5, 6, 1000, 50, 12.0);
                    return capMsState;
                },
                delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
                {
                    ExpandSyntheticNode(s, n, 4, 4.0);
                },
                SortAndPruneSynthetic,
                FinalizeSynthetic,
                null,
                out capMsPlan);
            if (stB == NativeTacticalRlEngine.TimeSliceSearchStatus.Completed) break;
        }
        Check(stB == NativeTacticalRlEngine.TimeSliceSearchStatus.Completed
            && capMsState != null && capMsState.HitBudgetOrCap
            && capMsPlan != null && capMsPlan.Count > 0
            && capMsPlan[capMsPlan.Count - 1].Action.Kind == "end_turn"
            && !NativeTacticalRlEngine.HasActiveTimeSliceSearch("P2_CAP_MS"),
            string.Format("P3-08B: MaxTotalComputeMs=12ms forces Completed (calls={0}, totalMs={1:F2})",
                callsB, capMsState != null ? capMsState.TotalElapsedMs : -1.0));
    }

    static void TestP3_09_ExceptionInSliceCleansUpAndFallsBack()
    {
        NativeTacticalRlEngine.ClearAllTimeSliceSearches("p3-09-init");
        ulong? origNetId = LocalContext.NetId;
        LearnedValueStore.BeamRootEncounterCache sentinel = new LearnedValueStore.BeamRootEncounterCache();
        LearnedValueStore.BeamRootEncounterCache origCache = LearnedValueStore.RestoreBeamRootCache(sentinel);
        try
        {
            LocalContext.NetId = 1UL;
            int expandCount = 0;
            bool fallbackCalled = false;
            List<NativePlannedAction> plan = null;
            NativeTacticalRlEngine.TimeSliceSearchStatus st1 = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
                "P2_BOOM",
                2UL,
                true,
                1.0,
                0.000001,
                delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
                delegate() { return LearnedValueStore.BeginBeamRootCache(null, null); },
                delegate() { return CreateSyntheticState("P2_BOOM", 3, 3, 200, 12, 500.0); },
                delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
                {
                    expandCount++;
                    ExpandSyntheticNode(s, n, 3, 0.05);
                },
                SortAndPruneSynthetic,
                FinalizeSynthetic,
                delegate()
                {
                    fallbackCalled = true;
                    List<NativePlannedAction> fb = new List<NativePlannedAction>();
                    fb.Add(new NativePlannedAction { Action = new EngineAction { Kind = "end_turn", Ord = 0 } });
                    return fb;
                },
                out plan);

            bool threwOut = false;
            NativeTacticalRlEngine.TimeSliceSearchStatus st2 = NativeTacticalRlEngine.TimeSliceSearchStatus.Idle;
            try
            {
                st2 = NativeTacticalRlEngine.StepTimeSliceCoreForTest(
                    "P2_BOOM",
                    2UL,
                    true,
                    1.02,
                    0.000001,
                    delegate(NativeTacticalRlEngine.BeamTimeSliceState s) { return true; },
                    delegate() { return LearnedValueStore.BeginBeamRootCache(null, null); },
                    delegate() { return CreateSyntheticState("P2_BOOM", 3, 3, 200, 12, 500.0); },
                    delegate(NativeTacticalRlEngine.BeamTimeSliceState s, NativeTacticalRlEngine.BeamNode n)
                    {
                        expandCount++;
                        throw new InvalidOperationException("injected-frame-2-boom");
                    },
                    SortAndPruneSynthetic,
                    FinalizeSynthetic,
                    delegate()
                    {
                        fallbackCalled = true;
                        List<NativePlannedAction> fb = new List<NativePlannedAction>();
                        fb.Add(new NativePlannedAction { Action = new EngineAction { Kind = "end_turn", Ord = 0 } });
                        return fb;
                    },
                    out plan);
            }
            catch
            {
                threwOut = true;
            }

            Check(st1 == NativeTacticalRlEngine.TimeSliceSearchStatus.InProgress && !threwOut,
                "P3-09: frame 2 exception caught cleanly without propagating");
            Check(st2 == NativeTacticalRlEngine.TimeSliceSearchStatus.Completed && fallbackCalled
                && plan != null && plan.Count > 0 && plan[plan.Count - 1].Action.Kind == "end_turn",
                "P3-09: returns safe Completed fallback plan on exception");
            Check(!NativeTacticalRlEngine.HasActiveTimeSliceSearch("P2_BOOM"),
                "P3-09: active slice cleared on exception");
            Check(object.ReferenceEquals(LearnedValueStore.GetCurrentThreadBeamRootCacheForTest(), sentinel),
                "P3-09: _beamRootCache restored on exception");
            Check(LocalContext.NetId.HasValue && LocalContext.NetId.Value == 1UL,
                "P3-09: LocalContext.NetId restored to 1 on exception");
        }
        finally
        {
            LearnedValueStore.EndBeamRootCache(origCache);
            LocalContext.NetId = origNetId;
        }
    }

    static void TestP3_10_HeadlessAndPcBypassTimeSlice()
    {
        Check(!NativeTacticalRlEngine.EvaluateShouldUseMobileTimeSliceSearch(true, false, true, false),
            "P3-10: headless=true bypasses time-slice search");
        Check(!NativeTacticalRlEngine.EvaluateShouldUseMobileTimeSliceSearch(false, true, true, false),
            "P3-10: dualAiTestEnv=true bypasses time-slice search");
        Check(!NativeTacticalRlEngine.EvaluateShouldUseMobileTimeSliceSearch(false, false, false, false),
            "P3-10: desktop (mobile=false) bypasses time-slice search");
        Check(!NativeTacticalRlEngine.EvaluateShouldUseMobileTimeSliceSearch(false, false, true, true),
            "P3-10: mobile high-perf bypasses time-slice search");
        Check(NativeTacticalRlEngine.EvaluateShouldUseMobileTimeSliceSearch(false, false, true, false),
            "P3-10: mobile smooth non-headless enables time-slice search");

        int mismatch = 0;
        for (int mask = 0; mask < 16; mask++)
        {
            bool h = (mask & 1) != 0;
            bool d = (mask & 2) != 0;
            bool m = (mask & 4) != 0;
            bool hp = (mask & 8) != 0;
            if (NativeTacticalRlEngine.EvaluateShouldUseMobileTimeSliceSearch(h, d, m, hp) != (!h && !d && m && !hp))
            {
                mismatch++;
            }
        }
        Check(mismatch == 0, "P3-10: exhaustive 16-state truth table matches (!headless && !dualAi && mobile && !highPerf)");

        string prevEnv = Environment.GetEnvironmentVariable("AITEAMMATE_MOBILE_SLICE_MS");
        try
        {
            Environment.SetEnvironmentVariable("AITEAMMATE_MOBILE_SLICE_MS", null);
            Check(Math.Abs(NativeTacticalRlEngine.GetEffectiveSliceBudgetMs() - 7.0) < 1e-9,
                "P3-10: unset AITEAMMATE_MOBILE_SLICE_MS defaults to 7.0ms");
            Environment.SetEnvironmentVariable("AITEAMMATE_MOBILE_SLICE_MS", "0.5");
            Check(Math.Abs(NativeTacticalRlEngine.GetEffectiveSliceBudgetMs() - 2.0) < 1e-9,
                "P3-10: AITEAMMATE_MOBILE_SLICE_MS=0.5 clamps to 2.0ms");
            Environment.SetEnvironmentVariable("AITEAMMATE_MOBILE_SLICE_MS", "25.0");
            Check(Math.Abs(NativeTacticalRlEngine.GetEffectiveSliceBudgetMs() - 20.0) < 1e-9,
                "P3-10: AITEAMMATE_MOBILE_SLICE_MS=25.0 clamps to 20.0ms");
            Environment.SetEnvironmentVariable("AITEAMMATE_MOBILE_SLICE_MS", "9.5");
            Check(Math.Abs(NativeTacticalRlEngine.GetEffectiveSliceBudgetMs() - 9.5) < 1e-9,
                "P3-10: AITEAMMATE_MOBILE_SLICE_MS=9.5 returns 9.5ms");
            Environment.SetEnvironmentVariable("AITEAMMATE_MOBILE_SLICE_MS", "not-a-number");
            Check(Math.Abs(NativeTacticalRlEngine.GetEffectiveSliceBudgetMs() - 7.0) < 1e-9,
                "P3-10: invalid AITEAMMATE_MOBILE_SLICE_MS falls back to 7.0ms");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AITEAMMATE_MOBILE_SLICE_MS", prevEnv);
        }
    }

    static int RunAllTests()
    {
        TestP3_01_TimeSliceEquivalenceVsSync();
        TestP3_02_TimeSliceRespects6To8MsBudget();
        TestP3_03_BeamRootCacheRestoredAndClearedEveryFrame();
        TestP3_04_LocalContextNetIdRestoredEveryFrame();
        TestP3_05_InvalidateBotCombatPlansAbortsSlice();
        TestP3_06_CombatEndClearsSliceState();
        TestP3_07_CooldownRecordedOnlyAfterCompleted();
        TestP3_08_MaxFramesAndTotalComputeCapTerminates();
        TestP3_09_ExceptionInSliceCleansUpAndFallsBack();
        TestP3_10_HeadlessAndPcBypassTimeSlice();

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }

    public static int Main(string[] args)
    {
        string tempDir = args.Length > 0 ? args[0] : AppDomain.CurrentDomain.BaseDirectory;
        string sts2Dir = args.Length > 1 ? args[1] : null;
        if (!string.IsNullOrEmpty(sts2Dir))
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
            {
                string simpleName = new AssemblyName(e.Name).Name;
                string cand1 = Path.Combine(tempDir, simpleName + ".dll");
                if (File.Exists(cand1)) return Assembly.LoadFrom(cand1);
                string cand2 = Path.Combine(sts2Dir, simpleName + ".dll");
                if (File.Exists(cand2)) return Assembly.LoadFrom(cand2);
                return null;
            };
        }
        return RunAllTests();
    }
}
"""


def main() -> int:
    check(REPO_DLL.exists(), f"AiTeammate.dll exists at {REPO_DLL}")
    if not REPO_DLL.exists():
        print(f"\n[test_v151_mobile_phase3_timeslice] Summary: pass={_pass} fail={_fail}")
        return 1

    with tempfile.TemporaryDirectory(prefix="test_v151_p3_") as tmp_str:
        tmp_dir = Path(tmp_str)
        temp_mod_dll = tmp_dir / "AiTeammate.dll"
        shutil.copy2(REPO_DLL, temp_mod_dll)
        for dep in ("AiTeammate.json",):
            src_dep = REPO / "mod" / dep
            if src_dep.exists():
                shutil.copy2(src_dep, tmp_dir / dep)

        cs_path = tmp_dir / "TestV151Phase3TimeSliceRunner.cs"
        exe_path = tmp_dir / "TestV151Phase3TimeSliceRunner.exe"
        rc_path = tmp_dir / "TestV151Phase3TimeSliceRunner.runtimeconfig.json"
        cs_path.write_text(CS_RUNNER, encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Runtime.Extensions.dll", "System.Collections.dll", "System.Collections.Concurrent.dll",
            "System.Console.dll", "System.Linq.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Threading.dll", "System.Threading.Thread.dll", "System.Diagnostics.Process.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        cmd = [
            CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_path}", f"/r:{temp_mod_dll}",
        ]
        for r in refs:
            rp = STS2_DIR / r
            if rp.exists():
                cmd.append(f"/r:{rp}")
        cmd.append(str(cs_path))

        comp = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if comp.stdout:
            print(comp.stdout)
        if comp.stderr:
            print(comp.stderr)
        check(comp.returncode == 0, f"C# TestV151Phase3TimeSliceRunner compiled cleanly (rc={comp.returncode})")

        if comp.returncode == 0:
            rc_path.write_text(json.dumps({
                "runtimeOptions": {
                    "tfm": "net10.0",
                    "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                    "additionalProbingPaths": [str(STS2_DIR)],
                }
            }), encoding="utf-8")
            proc = subprocess.run(
                [DOTNET, "exec", str(exe_path), str(tmp_dir), str(STS2_DIR)],
                capture_output=True, text=True, encoding="utf-8", errors="replace",
            )
            if proc.stdout:
                print(proc.stdout)
            if proc.stderr:
                print(proc.stderr)
            check(proc.returncode == 0, f"C# TestV151Phase3TimeSliceRunner passed all runtime assertions (rc={proc.returncode})")

    print(f"\n[test_v151_mobile_phase3_timeslice] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
