using System;
using System.Collections.Generic;
using System.IO;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.233 Task 2: Act 3 Start Auto-Snapshot Collector & Curriculum Interface.
    /// Captures a read-only copy of the active multiplayer save when any non-Act3-curriculum
    /// headless run (normal climbing, --act2-curriculum, or --act2-boss-curriculum victory)
    /// enters Act 3 (act >= 2, current_act_index >= 2), keeping up to 100 diverse snapshots
    /// in Act3Snapshots/. Also exposes AITEAMMATE_ACT3_CURRICULUM=1 injection hooks.
    /// </summary>
    public static class Act3Snapshot5_233
    {
        public const int MaxSnapshots = 100;
        private static bool _capturedThisRun;
        private static int _curriculumCursor;

        public static void ResetForNewRun()
        {
            _capturedThisRun = false;
        }

        public static bool IsAct3CurriculumActive()
        {
            try
            {
                return Environment.GetEnvironmentVariable("AITEAMMATE_ACT3_CURRICULUM") == "1";
            }
            catch
            {
                return false;
            }
        }

        public static string DefaultSnapshotRoot()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable("AITEAMMATE_ACT3_SNAPSHOT_DIR");
                if (!string.IsNullOrEmpty(env)) return env;
            }
            catch { }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SlayTheSpire2", "logs", "Act3Snapshots");
        }

        public static List<string> ListCurriculumSnapshots(string explicitSnapRoot)
        {
            var act3Snaps = new List<string>();
            string snapRoot = !string.IsNullOrEmpty(explicitSnapRoot) ? explicitSnapRoot : DefaultSnapshotRoot();
            if (string.IsNullOrEmpty(snapRoot) || !Directory.Exists(snapRoot)) return act3Snaps;
            int reqPartySize = Act2Snapshot5_200.GetRequestedCurriculumPartySize();
            try
            {
                string[] dirs = Directory.GetDirectories(snapRoot, "snap-*");
                Array.Sort(dirs, StringComparer.Ordinal);
                for (int i = 0; i < dirs.Length; i++)
                {
                    if (!Act2Snapshot5_200.IsValidSnapshotDirForPartySize(dirs[i], reqPartySize)) continue;
                    string mp = Path.Combine(dirs[i], "current_run_mp.save");
                    if (Act2Snapshot5_200.SaveFileHasActAtLeast(mp, 2))
                    {
                        act3Snaps.Add(dirs[i]);
                    }
                }
            }
            catch { }
            return act3Snaps;
        }

        public static bool InjectNextCurriculumSnapshot(string explicitSnapRoot, string explicitSavesDir, out string injectedDir)
        {
            injectedDir = null;
            try
            {
                var snaps = ListCurriculumSnapshots(explicitSnapRoot);
                if (snaps.Count == 0) return false;
                string savesDir = !string.IsNullOrEmpty(explicitSavesDir) ? explicitSavesDir : WorkerIsolation5_231.ResolveActiveSavesDir();
                if (string.IsNullOrEmpty(savesDir)) return false;
                Directory.CreateDirectory(savesDir);

                int idx = Math.Abs(_curriculumCursor++) % snaps.Count;
                string chosen = snaps[idx];
                string src = Path.Combine(chosen, "current_run_mp.save");
                if (!File.Exists(src)) return false;
                string dst = Path.Combine(savesDir, WorkerIsolation5_231.GetMultiplayerSaveFileName());
                File.Copy(src, dst, true);
                Act2Snapshot5_200.NormalizeSaveForLocalDuo(dst);
                int salt = Math.Abs(_curriculumCursor) + Environment.TickCount;
                Act2Snapshot5_200.PerturbSaveRng(dst, salt);

                string bakSrc = Path.Combine(chosen, "current_run_mp.save.backup");
                string bakDst = dst + ".backup";
                if (File.Exists(bakSrc))
                {
                    File.Copy(bakSrc, bakDst, true);
                    Act2Snapshot5_200.NormalizeSaveForLocalDuo(bakDst);
                    Act2Snapshot5_200.PerturbSaveRng(bakDst, salt);
                }
                else if (File.Exists(bakDst))
                {
                    try { File.Delete(bakDst); } catch { }
                }

                injectedDir = chosen;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool SnapshotKeyExists(string snapRoot, string key)
        {
            try
            {
                string[] dirs = Directory.GetDirectories(snapRoot, "snap-*");
                for (int i = 0; i < dirs.Length; i++)
                {
                    string mp = Path.Combine(dirs[i], "current_run_mp.save");
                    if (!File.Exists(mp)) continue;
                    string existingKey = Act1BossSnapshot5_228.BuildSnapshotDedupKey(mp, "", "");
                    if (string.Equals(existingKey, key, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        public static bool TryCaptureAct3Snapshot(
            int act, int floor, string p1Char, string p2Char,
            string explicitSavesDir, string explicitSnapRoot, out string savedDir)
        {
            savedDir = null;
            if (IsAct3CurriculumActive()) return false;
            if (_capturedThisRun || act < 2) return false;

            try
            {
                string savesDir = !string.IsNullOrEmpty(explicitSavesDir) ? explicitSavesDir : WorkerIsolation5_231.ResolveActiveSavesDir();
                if (string.IsNullOrEmpty(savesDir)) return false;
                string mpSave = Path.Combine(savesDir, WorkerIsolation5_231.GetMultiplayerSaveFileName());
                if (!File.Exists(mpSave)) return false;
                FileInfo fi = new FileInfo(mpSave);
                if (fi.Length <= 0) return false;
                if (!Act2Snapshot5_200.SaveFileHasActAtLeast(mpSave, 2)) return false;

                string snapRoot = !string.IsNullOrEmpty(explicitSnapRoot) ? explicitSnapRoot : DefaultSnapshotRoot();
                Directory.CreateDirectory(snapRoot);

                string p1 = string.IsNullOrEmpty(p1Char) ? "UNK" : p1Char.ToUpperInvariant();
                string p2 = string.IsNullOrEmpty(p2Char) ? "UNK" : p2Char.ToUpperInvariant();
                string newKey = Act1BossSnapshot5_228.BuildSnapshotDedupKey(mpSave, p1, p2);
                if (!string.IsNullOrEmpty(newKey) && SnapshotKeyExists(snapRoot, newKey))
                {
                    _capturedThisRun = true;
                    return false;
                }

                string wid = WorkerIsolation5_231.GetWorkerId();
                string widTag = string.IsNullOrEmpty(wid) ? "" : ("-" + wid);
                string ts = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
                string dirName = string.Format("snap-{0}{1}-{2}_{3}", ts, widTag, p1, p2);
                string dstDir = Path.Combine(snapRoot, dirName);
                Directory.CreateDirectory(dstDir);

                File.Copy(mpSave, Path.Combine(dstDir, "current_run_mp.save"), true);
                string mpBak = mpSave + ".backup";
                if (File.Exists(mpBak))
                {
                    File.Copy(mpBak, Path.Combine(dstDir, "current_run_mp.save.backup"), true);
                }

                _capturedThisRun = true;
                savedDir = dstDir;
                Act2Snapshot5_200.EnforceSnapshotRetention(snapRoot, MaxSnapshots);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
