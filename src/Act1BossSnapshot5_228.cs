using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.228 Task 1: Act 1 Boss Segment Curriculum.
    /// Captures a read-only copy of current_run_mp.save when a non-curriculum headless run
    /// reaches Act 1 Boss approach (act == 0 && floor in [14, 16]), keeping up to 100 diverse
    /// snapshots in Act1BossSnapshots/. During AITEAMMATE_ACT1_BOSS_CURRICULUM=1, injects
    /// snapshots with lightweight RNG perturbation and early-stops as a win on entering Act 2.
    /// </summary>
    public static class Act1BossSnapshot5_228
    {
        public const int MaxSnapshots = 100;
        private static bool _capturedThisRun;
        private static int _curriculumCursor;

        public static void ResetForNewRun()
        {
            _capturedThisRun = false;
        }

        public static bool IsAct1BossCurriculumActive()
        {
            try
            {
                return Environment.GetEnvironmentVariable("AITEAMMATE_ACT1_BOSS_CURRICULUM") == "1";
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
                string env = Environment.GetEnvironmentVariable("AITEAMMATE_ACT1_BOSS_SNAPSHOT_DIR");
                if (!string.IsNullOrEmpty(env)) return env;
            }
            catch { }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SlayTheSpire2", "logs", "Act1BossSnapshots");
        }

        public static bool SaveFileHasExactAct(string savePath, int expectedActIndex)
        {
            if (string.IsNullOrEmpty(savePath) || !File.Exists(savePath)) return false;
            try
            {
                string txt = File.ReadAllText(savePath);
                int idx = txt.IndexOf("\"current_act_index\"", StringComparison.Ordinal);
                if (idx < 0) return false;
                int colon = txt.IndexOf(':', idx + 19);
                if (colon < 0) return false;
                int p = colon + 1;
                while (p < txt.Length && (txt[p] == ' ' || txt[p] == '\t' || txt[p] == '\r' || txt[p] == '\n')) p++;
                int start = p;
                while (p < txt.Length && (char.IsDigit(txt[p]) || txt[p] == '-')) p++;
                if (p <= start) return false;
                int val;
                if (int.TryParse(txt.Substring(start, p - start), out val))
                {
                    return val == expectedActIndex;
                }
            }
            catch { }
            return false;
        }

        public static List<string> ListCurriculumSnapshots(string explicitSnapRoot)
        {
            var trueAct1 = new List<string>();
            var fallback = new List<string>();
            string snapRoot = !string.IsNullOrEmpty(explicitSnapRoot) ? explicitSnapRoot : DefaultSnapshotRoot();
            if (string.IsNullOrEmpty(snapRoot) || !Directory.Exists(snapRoot)) return fallback;
            int reqPartySize = Act2Snapshot5_200.GetRequestedCurriculumPartySize();
            try
            {
                string[] dirs = Directory.GetDirectories(snapRoot, "snap-*");
                Array.Sort(dirs, StringComparer.Ordinal);
                for (int i = 0; i < dirs.Length; i++)
                {
                    if (!Act2Snapshot5_200.IsValidSnapshotDirForPartySize(dirs[i], reqPartySize)) continue;
                    string mp = Path.Combine(dirs[i], "current_run_mp.save");
                    fallback.Add(dirs[i]);
                    if (SaveFileHasExactAct(mp, 0)) trueAct1.Add(dirs[i]);
                }
            }
            catch { }
            return trueAct1.Count > 0 ? trueAct1 : fallback;
        }

        public static bool InjectNextCurriculumSnapshot(string explicitSnapRoot, string explicitSavesDir, out string injectedDir)
        {
            injectedDir = null;
            try
            {
                var snaps = ListCurriculumSnapshots(explicitSnapRoot);
                if (snaps.Count == 0) return false;
                string savesDir = !string.IsNullOrEmpty(explicitSavesDir) ? explicitSavesDir : Act2Snapshot5_200.FindActiveSavesDir();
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

        public static string BuildSnapshotDedupKey(string savePath, string p1Fallback, string p2Fallback)
        {
            if (string.IsNullOrEmpty(savePath) || !File.Exists(savePath)) return "";
            try
            {
                string txt = File.ReadAllText(savePath);
                string seed = Act2Snapshot5_200.ExtractSeedFromSaveText(txt);
                MatchCollection mc = Regex.Matches(txt, "\"character_id\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.CultureInvariant);
                string chars;
                if (mc.Count >= 2)
                {
                    var parts = new string[mc.Count];
                    for (int i = 0; i < mc.Count; i++) parts[i] = mc[i].Groups[1].Value;
                    chars = string.Join("|", parts);
                }
                else
                {
                    chars = (p1Fallback ?? "UNK") + "|" + (p2Fallback ?? "UNK");
                }
                return seed + "|" + chars;
            }
            catch
            {
                return "";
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
                    string existingKey = BuildSnapshotDedupKey(mp, "", "");
                    if (string.Equals(existingKey, key, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        public static bool TryCaptureAct1BossSnapshot(
            int act, int floor, string p1Char, string p2Char,
            string explicitSavesDir, string explicitSnapRoot, out string savedDir)
        {
            savedDir = null;
            try
            {
                if (Environment.GetEnvironmentVariable("AITEAMMATE_ACT1_BOSS_CURRICULUM") == "1") return false;
                if (Environment.GetEnvironmentVariable("AITEAMMATE_ACT2_CURRICULUM") == "1") return false;
            }
            catch { }
            if (_capturedThisRun || act != 0 || floor < 14 || floor > 16) return false;

            try
            {
                string savesDir = !string.IsNullOrEmpty(explicitSavesDir) ? explicitSavesDir : Act2Snapshot5_200.FindActiveSavesDir();
                if (string.IsNullOrEmpty(savesDir)) return false;
                string mpSave = Path.Combine(savesDir, WorkerIsolation5_231.GetMultiplayerSaveFileName());
                if (!File.Exists(mpSave)) return false;
                FileInfo fi = new FileInfo(mpSave);
                if (fi.Length <= 0) return false;
                if (!SaveFileHasExactAct(mpSave, 0)) return false;

                string snapRoot = !string.IsNullOrEmpty(explicitSnapRoot) ? explicitSnapRoot : DefaultSnapshotRoot();
                Directory.CreateDirectory(snapRoot);

                string p1 = string.IsNullOrEmpty(p1Char) ? "UNK" : p1Char.ToUpperInvariant();
                string p2 = string.IsNullOrEmpty(p2Char) ? "UNK" : p2Char.ToUpperInvariant();
                string newKey = BuildSnapshotDedupKey(mpSave, p1, p2);
                if (!string.IsNullOrEmpty(newKey) && SnapshotKeyExists(snapRoot, newKey))
                {
                    _capturedThisRun = true;
                    return false;
                }

                string ts = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
                string dirName = string.Format("snap-{0}-{1}_{2}", ts, p1, p2);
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
