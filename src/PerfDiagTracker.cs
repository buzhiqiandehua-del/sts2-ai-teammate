using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

namespace AiTeammate
{
    /// <summary>
    /// Directive v1.2.1-Perf-1 (Task 5):
    /// Zero-allocation spike profiler for Tick (>=12ms), Beam search (>=40ms), and ONNX eval (>=40ms).
    /// Produces zero strings and zero logs below threshold, and throttles each kind to once per 5.0s.
    /// Strict C# 5 compatible.
    /// </summary>
    public static class PerfDiagTracker
    {
        public const double TickThresholdMs = 12.0;
        public const double BeamThresholdMs = 40.0;
        public const double OnnxThresholdMs = 40.0;
        public const double ThrottleSeconds = 5.0;

        private static readonly object _lock = new object();
        private static readonly Dictionary<string, double> _lastLogSecByKind = new Dictionary<string, double>(StringComparer.Ordinal);
        private static readonly double TicksToMs = 1000.0 / (double)Stopwatch.Frequency;
        private static readonly double TicksToSec = 1.0 / (double)Stopwatch.Frequency;

        public static void Reset()
        {
            lock (_lock)
            {
                _lastLogSecByKind.Clear();
            }
        }

        public static long BeginTimestamp()
        {
            return Stopwatch.GetTimestamp();
        }

        public static double ElapsedMs(long startTicks)
        {
            return (double)(Stopwatch.GetTimestamp() - startTicks) * TicksToMs;
        }

        public static double NowSeconds()
        {
            return (double)Stopwatch.GetTimestamp() * TicksToSec;
        }

        public static string TryFormatSpike(string kind, double ms, int nodes, double nowSec, double thresholdMs)
        {
            if (ms < thresholdMs || string.IsNullOrEmpty(kind)) return null;
            lock (_lock)
            {
                double lastSec;
                if (_lastLogSecByKind.TryGetValue(kind, out lastSec) && (nowSec - lastSec) < ThrottleSeconds)
                {
                    return null;
                }
                _lastLogSecByKind[kind] = nowSec;
            }
            return string.Format(
                CultureInfo.InvariantCulture,
                "[AiTeammate][PerfDiag] kind={0} ms={1:F1} nodes={2}",
                kind, ms, nodes);
        }

        public static void RecordTick(long startTicks)
        {
            double ms = ElapsedMs(startTicks);
            if (ms < TickThresholdMs) return;
            string msg = TryFormatSpike("Tick", ms, 0, NowSeconds(), TickThresholdMs);
            if (msg != null) SafeEmit(msg);
        }

        public static void RecordBeamSearch(double ms, int nodes)
        {
            if (ms < BeamThresholdMs) return;
            string msg = TryFormatSpike("BeamSearch", ms, nodes, NowSeconds(), BeamThresholdMs);
            if (msg != null) SafeEmit(msg);
        }

        public static void RecordOnnxEval(long startTicks)
        {
            double ms = ElapsedMs(startTicks);
            if (ms < OnnxThresholdMs) return;
            string msg = TryFormatSpike("OnnxEval", ms, 1, NowSeconds(), OnnxThresholdMs);
            if (msg != null) SafeEmit(msg);
        }

        private static void SafeEmit(string line)
        {
            try { BattleTraceRecorder.SafePrint(line); }
            catch
            {
                try { Console.WriteLine(line); }
                catch { }
            }
        }
    }
}
