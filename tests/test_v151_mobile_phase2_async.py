#!/usr/bin/env python3
"""
v1.5.1 PR-1 + PR-2 verification suite: AlphaDefectSessionManager SessionLease ref-counting,
lock-free deferred Dispose, and AlphaDefectMacroEngine async offload / generation guard /
in-flight dedup / treasure relic conflict resolution (Phase 2: P2-01..P2-10).

Runs completely offline using SetTestSessionHooks and pure helpers (no game launch, no ONNX weight loads).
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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using AiTeammate;
using AiTeammate.AlphaDefect;

class MockSession
{
    public readonly int Id;
    public readonly string Key;
    public int DisposeCalls;

    public MockSession(int id, string key)
    {
        Id = id;
        Key = key;
    }
}

class TestV151Phase2AsyncRunner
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

    static void ResetSessionManager()
    {
        AlphaDefectSessionManager.ClearTestSessionHooks();
        AlphaDefectSessionManager.ClearCache();
        AlphaDefectSessionManager.SetCapacityOverrideForTest(-1);
    }

    static void TestP2_01_LeasePreventsDisposeOnLruEviction()
    {
        int nextId = 0;
        ConcurrentDictionary<int, int> disposeCounts = new ConcurrentDictionary<int, int>();
        try
        {
            AlphaDefectSessionManager.SetTestSessionHooks(
                delegate(string key, int intra, int inter)
                {
                    return new MockSession(Interlocked.Increment(ref nextId), key);
                },
                delegate(object raw)
                {
                    MockSession ms = (MockSession)raw;
                    Interlocked.Increment(ref ms.DisposeCalls);
                    disposeCounts.AddOrUpdate(ms.Id, 1, delegate(int k, int v) { return v + 1; });
                });
            AlphaDefectSessionManager.SetCapacityOverrideForTest(1);

            using (AlphaDefectSessionManager.SessionLease leaseA = AlphaDefectSessionManager.AcquireLeaseByModelSpec("A", null, null, true))
            {
                AlphaDefectSessionManager.LoadedSession sessA = leaseA != null ? leaseA.Session : null;
                MockSession mockA = sessA != null ? (MockSession)typeof(AlphaDefectSessionManager.LoadedSession)
                    .GetField("RawSession", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(sessA) : null;

                Check(leaseA != null && leaseA.IsValid && sessA != null && mockA != null,
                    "P2-01: acquired lease A");

                using (AlphaDefectSessionManager.SessionLease leaseB = AlphaDefectSessionManager.AcquireLeaseByModelSpec("B", null, null, true))
                {
                    Check(leaseB != null && leaseB.IsValid, "P2-01: acquired lease B (evicts A)");
                    Check(AlphaDefectSessionManager.CachedCount == 1,
                        "P2-01: CachedCount == 1 after evicting A (got " + AlphaDefectSessionManager.CachedCount + ")");
                    Check(AlphaDefectSessionManager.EvictionCount == 1,
                        "P2-01: EvictionCount == 1 after evicting A (got " + AlphaDefectSessionManager.EvictionCount + ")");
                    Check(AlphaDefectSessionManager.PendingDisposeCount == 1,
                        "P2-01: PendingDisposeCount == 1 while lease A held (got " + AlphaDefectSessionManager.PendingDisposeCount + ")");
                    Check(!sessA.IsDisposed, "P2-01: A.IsDisposed == false while lease A held");
                    int dispBefore;
                    disposeCounts.TryGetValue(mockA.Id, out dispBefore);
                    Check(dispBefore == 0, "P2-01: disposeHook not invoked for A while lease A held (got " + dispBefore + ")");

                    leaseA.Dispose();

                    Check(AlphaDefectSessionManager.PendingDisposeCount == 0,
                        "P2-01: PendingDisposeCount == 0 after releasing lease A (got " + AlphaDefectSessionManager.PendingDisposeCount + ")");
                    Check(sessA.IsDisposed, "P2-01: A.IsDisposed == true after releasing lease A");
                    int dispAfter;
                    disposeCounts.TryGetValue(mockA.Id, out dispAfter);
                    Check(dispAfter == 1, "P2-01: disposeHook invoked exactly once for A after release (got " + dispAfter + ")");
                }
            }
        }
        finally
        {
            ResetSessionManager();
        }
    }

    static void TestP2_02_LeaseDisposeIdempotent()
    {
        int nextId = 0;
        int disposeTotal = 0;
        try
        {
            AlphaDefectSessionManager.SetTestSessionHooks(
                delegate(string key, int intra, int inter)
                {
                    return new MockSession(Interlocked.Increment(ref nextId), key);
                },
                delegate(object raw)
                {
                    Interlocked.Increment(ref disposeTotal);
                });
            AlphaDefectSessionManager.SetCapacityOverrideForTest(4);

            AlphaDefectSessionManager.SessionLease single = AlphaDefectSessionManager.AcquireLeaseByModelSpec("A", null, null, true);
            Check(single != null && AlphaDefectSessionManager.GetActiveRefCountForTest("A") == 1,
                "P2-02: single lease sets ActiveRefs == 1");
            single.Dispose();
            single.Dispose();
            single.Dispose();
            Check(!single.IsValid && AlphaDefectSessionManager.GetActiveRefCountForTest("A") == 0,
                "P2-02: triple Dispose leaves ActiveRefs == 0 (never negative)");

            AlphaDefectSessionManager.SessionLease l1 = AlphaDefectSessionManager.AcquireLeaseByModelSpec("A", null, null, true);
            AlphaDefectSessionManager.SessionLease l2 = AlphaDefectSessionManager.AcquireLeaseByModelSpec("A", null, null, true);
            Check(AlphaDefectSessionManager.GetActiveRefCountForTest("A") == 2,
                "P2-02: two leases on A set ActiveRefs == 2");
            l1.Dispose();
            l1.Dispose();
            l1.Dispose();
            Check(AlphaDefectSessionManager.GetActiveRefCountForTest("A") == 1,
                "P2-02: triple Dispose on first of two leases leaves ActiveRefs == 1");
            Check(l2.IsValid && !l2.Session.IsDisposed,
                "P2-02: second lease remains valid after first triple Dispose");
            l2.Dispose();
            Check(AlphaDefectSessionManager.GetActiveRefCountForTest("A") == 0,
                "P2-02: releasing second lease brings ActiveRefs == 0");
            Check(disposeTotal == 0, "P2-02: non-evicted A is not disposed");
        }
        finally
        {
            ResetSessionManager();
        }
    }

    static void TestP2_03_ClearCacheDefersActiveLease()
    {
        int nextId = 0;
        ConcurrentDictionary<int, int> disposeCounts = new ConcurrentDictionary<int, int>();
        FieldInfo fRaw = typeof(AlphaDefectSessionManager.LoadedSession)
            .GetField("RawSession", BindingFlags.Instance | BindingFlags.NonPublic);
        try
        {
            AlphaDefectSessionManager.SetTestSessionHooks(
                delegate(string key, int intra, int inter)
                {
                    return new MockSession(Interlocked.Increment(ref nextId), key);
                },
                delegate(object raw)
                {
                    MockSession ms = (MockSession)raw;
                    disposeCounts.AddOrUpdate(ms.Id, 1, delegate(int k, int v) { return v + 1; });
                });
            AlphaDefectSessionManager.SetCapacityOverrideForTest(4);

            AlphaDefectSessionManager.SessionLease leaseA = AlphaDefectSessionManager.AcquireLeaseByModelSpec("A", null, null, true);
            AlphaDefectSessionManager.SessionLease leaseB = AlphaDefectSessionManager.AcquireLeaseByModelSpec("B", null, null, true);
            AlphaDefectSessionManager.LoadedSession sessA = leaseA.Session;
            AlphaDefectSessionManager.LoadedSession sessB = leaseB.Session;
            MockSession mockA = (MockSession)fRaw.GetValue(sessA);
            MockSession mockB = (MockSession)fRaw.GetValue(sessB);

            leaseB.Dispose();
            AlphaDefectSessionManager.ClearCache();

            int dispA, dispB;
            disposeCounts.TryGetValue(mockA.Id, out dispA);
            disposeCounts.TryGetValue(mockB.Id, out dispB);
            Check(sessB.IsDisposed && dispB == 1,
                "P2-03: released session B disposed immediately on ClearCache()");
            Check(!sessA.IsDisposed && dispA == 0,
                "P2-03: leased session A NOT disposed on ClearCache()");
            Check(AlphaDefectSessionManager.PendingDisposeCount == 1,
                "P2-03: PendingDisposeCount == 1 after ClearCache() with active lease A (got " + AlphaDefectSessionManager.PendingDisposeCount + ")");

            leaseA.Dispose();
            disposeCounts.TryGetValue(mockA.Id, out dispA);
            Check(sessA.IsDisposed && dispA == 1,
                "P2-03: session A disposed immediately when lease A released");
            Check(AlphaDefectSessionManager.PendingDisposeCount == 0,
                "P2-03: PendingDisposeCount == 0 after releasing lease A (got " + AlphaDefectSessionManager.PendingDisposeCount + ")");
        }
        finally
        {
            ResetSessionManager();
        }
    }

    static void TestP2_04_ConcurrentAcquireEvictReleaseStress()
    {
        int nextId = 0;
        int totalCreated = 0;
        int totalDisposed = 0;
        int duplicateDisposes = 0;
        int uafCount = 0;
        int exceptionCount = 0;
        int lockHeldCount = 0;
        int leaseNullCount = 0;
        int completedThreads = 0;
        ConcurrentQueue<Exception> errors = new ConcurrentQueue<Exception>();
        string[] keys = new string[] { "K0", "K1", "K2", "K3" };

        try
        {
            AlphaDefectSessionManager.SetTestSessionHooks(
                delegate(string key, int intra, int inter)
                {
                    int id = Interlocked.Increment(ref nextId);
                    Interlocked.Increment(ref totalCreated);
                    return new MockSession(id, key);
                },
                delegate(object raw)
                {
                    if (AlphaDefectSessionManager.IsSyncLockHeldByCurrentThreadForTest())
                    {
                        Interlocked.Increment(ref lockHeldCount);
                    }
                    MockSession ms = (MockSession)raw;
                    if (Interlocked.Increment(ref ms.DisposeCalls) != 1)
                    {
                        Interlocked.Increment(ref duplicateDisposes);
                    }
                    Interlocked.Increment(ref totalDisposed);
                });
            AlphaDefectSessionManager.SetCapacityOverrideForTest(2);

            const int numThreads = 8;
            const int itersPerThread = 500;
            ManualResetEventSlim startGate = new ManualResetEventSlim(false);
            Thread[] threads = new Thread[numThreads];
            for (int t = 0; t < numThreads; t++)
            {
                int tid = t;
                threads[t] = new Thread(delegate()
                {
                    Random rng = new Random(1337 + tid * 97);
                    try
                    {
                        startGate.Wait();
                        for (int i = 0; i < itersPerThread; i++)
                        {
                            string key = keys[(i + rng.Next(keys.Length)) % keys.Length];
                            AlphaDefectSessionManager.SessionLease lease =
                                AlphaDefectSessionManager.AcquireLeaseByModelSpec(key, null, null, true);
                            if (lease == null)
                            {
                                Interlocked.Increment(ref leaseNullCount);
                                Thread.Yield();
                                continue;
                            }
                            try
                            {
                                if (lease.Session == null || lease.Session.IsDisposed || !lease.IsValid)
                                {
                                    Interlocked.Increment(ref uafCount);
                                }
                                int spin = rng.Next(20);
                                if (spin == 0) Thread.Sleep(0);
                                else Thread.SpinWait(spin);
                                if (lease.Session == null || lease.Session.IsDisposed || !lease.IsValid)
                                {
                                    Interlocked.Increment(ref uafCount);
                                }
                            }
                            finally
                            {
                                lease.Dispose();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref exceptionCount);
                        errors.Enqueue(ex);
                    }
                    finally
                    {
                        Interlocked.Increment(ref completedThreads);
                    }
                });
                threads[t].IsBackground = true;
                threads[t].Start();
            }

            startGate.Set();
            bool allJoined = true;
            for (int t = 0; t < numThreads; t++)
            {
                if (!threads[t].Join(30000))
                {
                    allJoined = false;
                }
            }

            Check(allJoined && completedThreads == numThreads,
                "P2-04: all 8 threads completed without deadlock (" + completedThreads + "/" + numThreads + ")");
            Check(exceptionCount == 0,
                "P2-04: zero exceptions during stress test (got " + exceptionCount + ")");
            if (exceptionCount > 0)
            {
                Exception firstErr;
                if (errors.TryDequeue(out firstErr))
                {
                    Console.WriteLine("[C# ERR] First stress exception: " + firstErr);
                }
            }
            Check(uafCount == 0,
                "P2-04: zero UAF observations while leases held (got " + uafCount + ")");
            Check(lockHeldCount == 0,
                "P2-04: zero disposes held _sync lock (got " + lockHeldCount + ")");
            Check(AlphaDefectSessionManager.PendingDisposeCount == 0,
                "P2-04: PendingDisposeCount == 0 after all threads joined (got " + AlphaDefectSessionManager.PendingDisposeCount + ")");

            AlphaDefectSessionManager.ClearCache();
            Check(totalCreated > 0 && totalDisposed == totalCreated && duplicateDisposes == 0,
                string.Format("P2-04: created={0} disposed={1} dup={2} nullFuse={3}",
                    totalCreated, totalDisposed, duplicateDisposes, leaseNullCount));
        }
        finally
        {
            ResetSessionManager();
        }
    }

    static void TestP2_05_DisposeRunsOutsideSyncLock()
    {
        int nextId = 0;
        int lockHeldDuringDispose = 0;
        int disposedCount = 0;
        ConcurrentQueue<string> disposedKeys = new ConcurrentQueue<string>();

        try
        {
            AlphaDefectSessionManager.SetTestSessionHooks(
                delegate(string key, int intra, int inter)
                {
                    return new MockSession(Interlocked.Increment(ref nextId), key);
                },
                delegate(object raw)
                {
                    if (AlphaDefectSessionManager.IsSyncLockHeldByCurrentThreadForTest())
                    {
                        Interlocked.Increment(ref lockHeldDuringDispose);
                    }
                    MockSession ms = (MockSession)raw;
                    Interlocked.Increment(ref disposedCount);
                    disposedKeys.Enqueue(ms.Key);
                });

            // Path 1: LRU eviction (EnforceCapacityLocked)
            AlphaDefectSessionManager.SetCapacityOverrideForTest(1);
            using (var lA = AlphaDefectSessionManager.AcquireLeaseByModelSpec("EVICT_A", null, null, true)) { }
            int beforeEvict = disposedCount;
            using (var lB = AlphaDefectSessionManager.AcquireLeaseByModelSpec("EVICT_B", null, null, true)) { }
            Check(disposedCount == beforeEvict + 1,
                "P2-05 path 1 (LRU eviction): disposed 1 session (delta=" + (disposedCount - beforeEvict) + ")");

            // Path 2: SetCapacityOverrideForTest shrink
            AlphaDefectSessionManager.SetCapacityOverrideForTest(3);
            using (var s1 = AlphaDefectSessionManager.AcquireLeaseByModelSpec("SHRINK_1", null, null, true)) { }
            using (var s2 = AlphaDefectSessionManager.AcquireLeaseByModelSpec("SHRINK_2", null, null, true)) { }
            int beforeShrink = disposedCount;
            AlphaDefectSessionManager.SetCapacityOverrideForTest(1);
            Check(disposedCount == beforeShrink + 2,
                "P2-05 path 2 (SetCapacityOverrideForTest shrink): disposed 2 sessions (delta=" + (disposedCount - beforeShrink) + ")");

            // Path 3: ClearCache()
            int beforeClear = disposedCount;
            AlphaDefectSessionManager.ClearCache();
            Check(disposedCount == beforeClear + 1,
                "P2-05 path 3 (ClearCache): disposed 1 session (delta=" + (disposedCount - beforeClear) + ")");

            // Path 4: ReleaseSessionLease() deferred dispose
            AlphaDefectSessionManager.SetCapacityOverrideForTest(1);
            var activeM = AlphaDefectSessionManager.AcquireLeaseByModelSpec("DEFER_M", null, null, true);
            var activeN = AlphaDefectSessionManager.AcquireLeaseByModelSpec("DEFER_N", null, null, true);
            int beforeDeferred = disposedCount;
            activeM.Dispose();
            Check(disposedCount == beforeDeferred + 1,
                "P2-05 path 4 (ReleaseSessionLease deferred): disposed 1 session (delta=" + (disposedCount - beforeDeferred) + ")");
            activeN.Dispose();
            AlphaDefectSessionManager.ClearCache();

            // Path 5: concurrent raceNode discard path
            int raceCreated = 0;
            int raceDisposed = 0;
            int raceLockHeld = 0;
            Barrier raceBarrier = new Barrier(2);
            AlphaDefectSessionManager.SetCapacityOverrideForTest(4);
            AlphaDefectSessionManager.SetTestSessionHooks(
                delegate(string key, int intra, int inter)
                {
                    int id = Interlocked.Increment(ref raceCreated);
                    if (key == "RACE_KEY")
                    {
                        raceBarrier.SignalAndWait(5000);
                    }
                    return new MockSession(id, key);
                },
                delegate(object raw)
                {
                    if (AlphaDefectSessionManager.IsSyncLockHeldByCurrentThreadForTest())
                    {
                        Interlocked.Increment(ref raceLockHeld);
                    }
                    Interlocked.Increment(ref raceDisposed);
                });

            AlphaDefectSessionManager.SessionLease r1 = null;
            AlphaDefectSessionManager.SessionLease r2 = null;
            Thread t1 = new Thread(delegate()
            {
                r1 = AlphaDefectSessionManager.AcquireLeaseByModelSpec("RACE_KEY", null, null, true);
            });
            Thread t2 = new Thread(delegate()
            {
                r2 = AlphaDefectSessionManager.AcquireLeaseByModelSpec("RACE_KEY", null, null, true);
            });
            t1.Start();
            t2.Start();
            bool raceJoined = t1.Join(10000) && t2.Join(10000);
            Check(raceJoined && r1 != null && r2 != null && object.ReferenceEquals(r1.Session, r2.Session),
                "P2-05 path 5 (raceNode): both threads resolved to same published session");
            Check(raceCreated == 2 && raceDisposed == 1,
                string.Format("P2-05 path 5 (raceNode): created={0} disposed={1} before ClearCache", raceCreated, raceDisposed));
            Check(raceLockHeld == 0,
                "P2-05 path 5 (raceNode): duplicate raw session disposed outside _sync lock (lockHeld=" + raceLockHeld + ")");

            if (r1 != null) r1.Dispose();
            if (r2 != null) r2.Dispose();
            AlphaDefectSessionManager.ClearCache();
            Check(raceDisposed == 2 && raceLockHeld == 0,
                "P2-05 path 5 (raceNode): all race sessions disposed outside _sync lock");

            Check(lockHeldDuringDispose == 0,
                "P2-05 paths 1-4: zero disposes held _sync lock (got " + lockHeldDuringDispose + ")");
        }
        finally
        {
            ResetSessionManager();
        }
    }

    static void TestP2_10_PendingDisposeCapFailOpenToNeural()
    {
        int nextId = 0;
        int createCalls = 0;
        try
        {
            AlphaDefectSessionManager.SetTestSessionHooks(
                delegate(string key, int intra, int inter)
                {
                    Interlocked.Increment(ref createCalls);
                    return new MockSession(Interlocked.Increment(ref nextId), key);
                },
                delegate(object raw)
                {
                });
            AlphaDefectSessionManager.SetCapacityOverrideForTest(1); // threshold = maxCap + 2 = 3

            var lA = AlphaDefectSessionManager.AcquireLeaseByModelSpec("OOM_A", null, null, true);
            var lB = AlphaDefectSessionManager.AcquireLeaseByModelSpec("OOM_B", null, null, true); // evicts A (pending=1)
            var lC = AlphaDefectSessionManager.AcquireLeaseByModelSpec("OOM_C", null, null, true); // evicts B (pending=2)
            var lD = AlphaDefectSessionManager.AcquireLeaseByModelSpec("OOM_D", null, null, true); // evicts C (pending=3)

            Check(lA != null && lB != null && lC != null && lD != null,
                "P2-10: created 4 sessions to reach PendingDisposeCount == 3");
            Check(AlphaDefectSessionManager.PendingDisposeCount == 3,
                "P2-10: PendingDisposeCount == 3 (threshold maxCap+2, got " + AlphaDefectSessionManager.PendingDisposeCount + ")");

            Interlocked.Exchange(ref createCalls, 0);
            var blocked = AlphaDefectSessionManager.AcquireLeaseByModelSpec("OOM_NEW", null, null, true);
            Check(blocked == null && createCalls == 0,
                "P2-10: new key fast-fails returning null without invoking createHook (calls=" + createCalls + ")");

            lA.Dispose();
            Check(AlphaDefectSessionManager.PendingDisposeCount == 2,
                "P2-10: releasing A drops PendingDisposeCount to 2 (got " + AlphaDefectSessionManager.PendingDisposeCount + ")");

            var recovered = AlphaDefectSessionManager.AcquireLeaseByModelSpec("OOM_NEW", null, null, true);
            Check(recovered != null && recovered.IsValid && createCalls == 1,
                "P2-10: new key succeeds once PendingDisposeCount drops below threshold (calls=" + createCalls + ")");

            if (recovered != null) recovered.Dispose();
            lB.Dispose();
            lC.Dispose();
            lD.Dispose();
            Check(AlphaDefectSessionManager.PendingDisposeCount == 0,
                "P2-10: PendingDisposeCount returns to 0 after releasing all leases");
        }
        finally
        {
            ResetSessionManager();
        }
    }

    static void TestP2_06_AsyncOffloadDisabledInHeadless()
    {
        Check(!AlphaDefectMacroEngine.EvaluateShouldOffloadOnnxAsync(true, false, true, false),
            "P2-06: headless=true disables async offload even on mobile smooth tier");
        Check(!AlphaDefectMacroEngine.EvaluateShouldOffloadOnnxAsync(false, true, true, false),
            "P2-06: dualAiTestEnv=true disables async offload");
        Check(!AlphaDefectMacroEngine.EvaluateShouldOffloadOnnxAsync(false, false, false, false),
            "P2-06: mobile=false (desktop) disables async offload");
        Check(!AlphaDefectMacroEngine.EvaluateShouldOffloadOnnxAsync(false, false, true, true),
            "P2-06: mobile=true with highPerf=true disables async offload");
        Check(AlphaDefectMacroEngine.EvaluateShouldOffloadOnnxAsync(false, false, true, false),
            "P2-06: mobile=true & highPerf=false & !headless & !dualAi enables async offload");

        int mismatchCount = 0;
        for (int mask = 0; mask < 16; mask++)
        {
            bool h = (mask & 1) != 0;
            bool d = (mask & 2) != 0;
            bool m = (mask & 4) != 0;
            bool hp = (mask & 8) != 0;
            bool actual = AlphaDefectMacroEngine.EvaluateShouldOffloadOnnxAsync(h, d, m, hp);
            bool expected = !h && !d && m && !hp;
            if (actual != expected) mismatchCount++;
        }
        Check(mismatchCount == 0,
            "P2-06: exhaustive 16-state truth table matches (!headless && !dualAi && mobile && !highPerf)");
    }

    static void TestP2_07_StaleRunGenRoomGenDropsAsyncResult()
    {
        ulong testNetId = 99000207UL;
        int curRunGen = 10;
        int curRoomGen = 20;

        MacroDecisionResult freshRes = new MacroDecisionResult();
        freshRes.Success = true;
        freshRes.ChosenIndex = 1;
        freshRes.ChosenLogit = 2.25;
        freshRes.StateValue = 0.65;
        freshRes.ChosenLabel = "FRESH_CARD";

        MacroDecisionResult committed = AlphaDefectMacroEngine.CommitAsyncDecisionIfFresh(
            testNetId,
            freshRes,
            10,
            20,
            delegate(int g) { return g == curRunGen; },
            delegate(int g) { return g == curRoomGen; });
        MacroDecisionResult attrAfterFresh = AlphaDefectMacroEngine.GetLastAttributionByNetId(testNetId);
        Check(committed != null && committed.Success && committed.ChosenLabel == "FRESH_CARD",
            "P2-07: fresh RunGen/RoomGen commits async result");
        Check(object.ReferenceEquals(attrAfterFresh, freshRes),
            "P2-07: fresh commit updates _lastAttrByPlayer");

        // Case A: RunGen incremented while async eval was in flight
        curRunGen = 11;
        MacroDecisionResult staleRunRes = new MacroDecisionResult();
        staleRunRes.Success = true;
        staleRunRes.ChosenIndex = 2;
        staleRunRes.ChosenLogit = 9.99;
        staleRunRes.ChosenLabel = "STALE_RUN";
        MacroDecisionResult droppedRun = AlphaDefectMacroEngine.CommitAsyncDecisionIfFresh(
            testNetId,
            staleRunRes,
            10,
            20,
            delegate(int g) { return g == curRunGen; },
            delegate(int g) { return g == curRoomGen; });
        MacroDecisionResult attrAfterStaleRun = AlphaDefectMacroEngine.GetLastAttributionByNetId(testNetId);
        Check(droppedRun != null && !droppedRun.Success && droppedRun.FallbackReason == "stale-generation",
            "P2-07: incremented RunGen drops result with stale-generation");
        Check(object.ReferenceEquals(attrAfterStaleRun, freshRes),
            "P2-07: stale RunGen does not overwrite _lastAttrByPlayer");

        // Case B: RoomGen incremented while async eval was in flight
        curRunGen = 10;
        curRoomGen = 21;
        MacroDecisionResult staleRoomRes = new MacroDecisionResult();
        staleRoomRes.Success = true;
        staleRoomRes.ChosenIndex = 0;
        staleRoomRes.ChosenLogit = 8.88;
        staleRoomRes.ChosenLabel = "STALE_ROOM";
        MacroDecisionResult droppedRoom = AlphaDefectMacroEngine.CommitAsyncDecisionIfFresh(
            testNetId,
            staleRoomRes,
            10,
            20,
            delegate(int g) { return g == curRunGen; },
            delegate(int g) { return g == curRoomGen; });
        MacroDecisionResult attrAfterStaleRoom = AlphaDefectMacroEngine.GetLastAttributionByNetId(testNetId);
        Check(droppedRoom != null && !droppedRoom.Success && droppedRoom.FallbackReason == "stale-generation",
            "P2-07: incremented RoomGen drops result with stale-generation");
        Check(object.ReferenceEquals(attrAfterStaleRoom, freshRes),
            "P2-07: stale RoomGen does not overwrite _lastAttrByPlayer");
    }

    static void TestP2_08_CardRewardSyncInFlightDedup()
    {
        InFlightDedupGate<string> gate = new InFlightDedupGate<string>();
        int seqEntered = 0;
        for (int i = 0; i < 5; i++)
        {
            if (gate.TryEnter("card-reward-key-1")) seqEntered++;
        }
        Check(seqEntered == 1 && gate.Count == 1,
            "P2-08: 5 sequential TryEnter calls allow exactly 1 entry (entered=" + seqEntered + ", count=" + gate.Count + ")");
        Check(gate.Exit("card-reward-key-1") && gate.Count == 0,
            "P2-08: Exit releases key cleanly");
        Check(gate.TryEnter("card-reward-key-1"),
            "P2-08: key can re-enter after Exit");
        gate.Exit("card-reward-key-1");

        // Concurrent 5-thread verification
        const int numThreads = 5;
        int concEntered = 0;
        ManualResetEventSlim startGate = new ManualResetEventSlim(false);
        Thread[] threads = new Thread[numThreads];
        for (int t = 0; t < numThreads; t++)
        {
            threads[t] = new Thread(delegate()
            {
                startGate.Wait();
                if (gate.TryEnter("card-reward-concurrent"))
                {
                    Interlocked.Increment(ref concEntered);
                }
            });
            threads[t].IsBackground = true;
            threads[t].Start();
        }
        startGate.Set();
        bool allJoined = true;
        for (int t = 0; t < numThreads; t++)
        {
            if (!threads[t].Join(5000)) allJoined = false;
        }
        Check(allJoined && concEntered == 1 && gate.Count == 1,
            "P2-08: 5 concurrent threads allow exactly 1 entry (entered=" + concEntered + ", count=" + gate.Count + ")");
        gate.Exit("card-reward-concurrent");
        Check(gate.TryEnter("card-reward-concurrent"),
            "P2-08: concurrent key can re-enter after Exit");
        gate.Clear();
        Check(gate.Count == 0, "P2-08: Clear empties gate");
    }

    static void TestP2_09_TreasureRelicTakenIndexConflictAfterAsync()
    {
        float[] allLogits = new float[] { 0.2f, 2.5f, 1.8f, -0.5f };
        HashSet<int> taken = new HashSet<int>();

        int initialPick = AlphaDefectMacroEngine.SelectBestAvailableRelicIndex(allLogits, 4, taken);
        Check(initialPick == 1,
            "P2-09: picks top-1 index 1 when none taken (got " + initialPick + ")");

        taken.Add(1);
        int conflictPick = AlphaDefectMacroEngine.SelectBestAvailableRelicIndex(allLogits, 4, taken);
        Check(conflictPick == 2,
            "P2-09: switches to runner-up index 2 when top-1 index 1 is taken (got " + conflictPick + ")");

        taken.Add(0);
        taken.Add(2);
        taken.Add(3);
        int exhaustedPick = AlphaDefectMacroEngine.SelectBestAvailableRelicIndex(allLogits, 4, taken);
        Check(exhaustedPick == -1,
            "P2-09: returns -1 when all relic indices are taken (got " + exhaustedPick + ")");

        Check(AlphaDefectMacroEngine.SelectBestAvailableRelicIndex(null, 4, taken) == -1
            && AlphaDefectMacroEngine.SelectBestAvailableRelicIndex(allLogits, 0, null) == -1,
            "P2-09: returns -1 on null logits or non-positive relicCount");
    }

    static int RunAllTests()
    {
        TestP2_01_LeasePreventsDisposeOnLruEviction();
        TestP2_02_LeaseDisposeIdempotent();
        TestP2_03_ClearCacheDefersActiveLease();
        TestP2_04_ConcurrentAcquireEvictReleaseStress();
        TestP2_05_DisposeRunsOutsideSyncLock();
        TestP2_06_AsyncOffloadDisabledInHeadless();
        TestP2_07_StaleRunGenRoomGenDropsAsyncResult();
        TestP2_08_CardRewardSyncInFlightDedup();
        TestP2_09_TreasureRelicTakenIndexConflictAfterAsync();
        TestP2_10_PendingDisposeCapFailOpenToNeural();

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
        print(f"\n[test_v151_mobile_phase2_async] Summary: pass={_pass} fail={_fail}")
        return 1

    with tempfile.TemporaryDirectory(prefix="test_v151_p2_") as tmp_str:
        tmp_dir = Path(tmp_str)
        temp_mod_dll = tmp_dir / "AiTeammate.dll"
        shutil.copy2(REPO_DLL, temp_mod_dll)
        for dep in ("AiTeammate.json", "Microsoft.ML.OnnxRuntime.dll"):
            src_dep = REPO / "mod" / dep
            if src_dep.exists():
                shutil.copy2(src_dep, tmp_dir / dep)

        cs_path = tmp_dir / "TestV151Phase2AsyncRunner.cs"
        exe_path = tmp_dir / "TestV151Phase2AsyncRunner.exe"
        rc_path = tmp_dir / "TestV151Phase2AsyncRunner.runtimeconfig.json"
        cs_path.write_text(CS_RUNNER, encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Runtime.Extensions.dll", "System.Collections.dll", "System.Collections.Concurrent.dll",
            "System.Console.dll", "System.Linq.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Threading.dll", "System.Threading.Thread.dll",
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
        check(comp.returncode == 0, f"C# TestV151Phase2AsyncRunner compiled cleanly (rc={comp.returncode})")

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
            check(proc.returncode == 0, f"C# TestV151Phase2AsyncRunner passed all runtime assertions (rc={proc.returncode})")

    print(f"\n[test_v151_mobile_phase2_async] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
