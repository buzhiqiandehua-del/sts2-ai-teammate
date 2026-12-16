using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.200 Task 3: Act 2 Snapshot Curriculum.
    /// Captures a read-only copy of current_run_mp.save when a headless run first
    /// enters Act 2 (act == 1), keeping up to 100 diverse snapshots.
    /// </summary>
    public static class Act2Snapshot5_200
    {
        public const int MaxSnapshots = 100;
        private static bool _capturedThisRun;
        private static int _curriculumCursor;

        public static void ResetForNewRun()
        {
            _capturedThisRun = false;
        }

        public static bool SaveFileHasActAtLeast(string savePath, int minActIndex)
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
                    return val >= minActIndex;
                }
            }
            catch { }
            return false;
        }

        public static int GetRequestedCurriculumPartySize()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable("AITEAMMATE_PARTY_SIZE");
                int ps;
                if (!string.IsNullOrEmpty(env) && int.TryParse(env.Trim(), out ps) && ps >= 2 && ps <= 4)
                {
                    return ps;
                }
            }
            catch { }
            return 0;
        }

        public static int DetectPartySizeFromJsonText(string txt)
        {
            if (string.IsNullOrEmpty(txt)) return 0;
            int idx = txt.IndexOf("\"players\"", StringComparison.Ordinal);
            if (idx >= 0)
            {
                int colon = txt.IndexOf(':', idx + 9);
                if (colon >= 0)
                {
                    int arrStart = txt.IndexOf('[', colon + 1);
                    if (arrStart >= 0)
                    {
                        int bracketDepth = 0;
                        int braceDepth = 0;
                        int count = 0;
                        bool inStr = false;
                        bool esc = false;
                        for (int i = arrStart; i < txt.Length; i++)
                        {
                            char c = txt[i];
                            if (inStr)
                            {
                                if (esc) { esc = false; continue; }
                                if (c == '\\') { esc = true; continue; }
                                if (c == '"') { inStr = false; continue; }
                                continue;
                            }
                            if (c == '"') { inStr = true; continue; }
                            if (c == '[') bracketDepth++;
                            else if (c == ']')
                            {
                                bracketDepth--;
                                if (bracketDepth <= 0) break;
                            }
                            else if (c == '{')
                            {
                                if (bracketDepth == 1 && braceDepth == 0) count++;
                                braceDepth++;
                            }
                            else if (c == '}')
                            {
                                if (braceDepth > 0) braceDepth--;
                            }
                        }
                        if (count > 0) return count;
                    }
                }
            }
            int psIdx = txt.IndexOf("\"party_size\"", StringComparison.Ordinal);
            if (psIdx >= 0)
            {
                int colon = txt.IndexOf(':', psIdx + 12);
                if (colon >= 0)
                {
                    int p = colon + 1;
                    while (p < txt.Length && (txt[p] == ' ' || txt[p] == '\t' || txt[p] == '\r' || txt[p] == '\n')) p++;
                    int start = p;
                    while (p < txt.Length && char.IsDigit(txt[p])) p++;
                    int psVal;
                    if (p > start && int.TryParse(txt.Substring(start, p - start), out psVal) && psVal > 0)
                        return psVal;
                }
            }
            return 0;
        }

        public static bool IsValidSnapshotDirForPartySize(string snapDir, int requestedPartySize)
        {
            if (string.IsNullOrEmpty(snapDir) || !Directory.Exists(snapDir)) return false;
            string mp = Path.Combine(snapDir, "current_run_mp.save");
            if (!File.Exists(mp)) return false;
            try
            {
                FileInfo fi = new FileInfo(mp);
                if (fi.Length <= 0) return false;
                if (requestedPartySize <= 0) return true;
                int detected = DetectPartySizeFromJsonText(File.ReadAllText(mp));
                if (detected <= 0)
                {
                    string[] jsons = Directory.GetFiles(snapDir, "*.json");
                    Array.Sort(jsons, StringComparer.Ordinal);
                    for (int i = 0; i < jsons.Length; i++)
                    {
                        FileInfo jfi = new FileInfo(jsons[i]);
                        if (jfi.Length <= 0) continue;
                        detected = DetectPartySizeFromJsonText(File.ReadAllText(jsons[i]));
                        if (detected > 0) break;
                    }
                }
                if (detected > 0) return detected == requestedPartySize;
                return true; // fallback when player count cannot be parsed
            }
            catch { return true; }
        }

        public static List<string> ListCurriculumSnapshots(string explicitSnapRoot)
        {
            var trueAct2 = new List<string>();
            var fallback = new List<string>();
            string snapRoot = !string.IsNullOrEmpty(explicitSnapRoot) ? explicitSnapRoot : DefaultSnapshotRoot();
            if (string.IsNullOrEmpty(snapRoot) || !Directory.Exists(snapRoot)) return fallback;
            int reqPartySize = GetRequestedCurriculumPartySize();
            try
            {
                string[] dirs = Directory.GetDirectories(snapRoot, "snap-*");
                Array.Sort(dirs, StringComparer.Ordinal);
                for (int i = 0; i < dirs.Length; i++)
                {
                    if (!IsValidSnapshotDirForPartySize(dirs[i], reqPartySize)) continue;
                    string mp = Path.Combine(dirs[i], "current_run_mp.save");
                    fallback.Add(dirs[i]);
                    if (SaveFileHasActAtLeast(mp, 1)) trueAct2.Add(dirs[i]);
                }
            }
            catch { }
            return trueAct2.Count > 0 ? trueAct2 : fallback;
        }

        public static bool InjectNextCurriculumSnapshot(string explicitSnapRoot, string explicitSavesDir, out string injectedDir)
        {
            injectedDir = null;
            try
            {
                string chosen = null;
                try
                {
                    string pinnedDir = Environment.GetEnvironmentVariable(HeadlessClimbRuntime.EnvPinnedSnapshotDir);
                    if (!string.IsNullOrEmpty(pinnedDir) && File.Exists(Path.Combine(pinnedDir.Trim(), "current_run_mp.save")))
                    {
                        chosen = pinnedDir.Trim();
                    }
                }
                catch { }
                if (string.IsNullOrEmpty(chosen))
                {
                    var snaps = ListCurriculumSnapshots(explicitSnapRoot);
                    if (snaps.Count == 0) return false;
                    int idx = Math.Abs(_curriculumCursor++) % snaps.Count;
                    chosen = snaps[idx];
                }
                else
                {
                    _curriculumCursor++;
                }
                string savesDir = !string.IsNullOrEmpty(explicitSavesDir) ? explicitSavesDir : FindActiveSavesDir();
                if (string.IsNullOrEmpty(savesDir)) return false;
                Directory.CreateDirectory(savesDir);

                string src = Path.Combine(chosen, "current_run_mp.save");
                if (!File.Exists(src)) return false;
                string dst = Path.Combine(savesDir, WorkerIsolation5_231.GetMultiplayerSaveFileName());
                File.Copy(src, dst, true);
                NormalizeSaveForLocalDuo(dst);
                int salt = Math.Abs(_curriculumCursor) + Environment.TickCount;
                try
                {
                    int numericSeed;
                    string seedStr = HeadlessClimbRuntime.ResolveSeedForRun(out numericSeed);
                    if (!string.IsNullOrEmpty(seedStr))
                    {
                        salt = (numericSeed == 0 || numericSeed == int.MinValue) ? 1 : Math.Abs(numericSeed);
                    }
                    else
                    {
                        string snapSeedEnv = Environment.GetEnvironmentVariable("AITEAMMATE_SNAPSHOT_SEED");
                        int snapSeed;
                        if (!string.IsNullOrEmpty(snapSeedEnv) && int.TryParse(snapSeedEnv.Trim(), out snapSeed))
                        {
                            salt = (snapSeed == 0 || snapSeed == int.MinValue) ? 1 : Math.Abs(snapSeed);
                        }
                    }
                }
                catch { }
                PerturbSaveRng(dst, salt);

                string bakSrc = Path.Combine(chosen, "current_run_mp.save.backup");
                string bakDst = dst + ".backup";
                if (File.Exists(bakSrc))
                {
                    File.Copy(bakSrc, bakDst, true);
                    NormalizeSaveForLocalDuo(bakDst);
                    PerturbSaveRng(bakDst, salt);
                }
                else if (File.Exists(bakDst)) { try { File.Delete(bakDst); } catch { } }

                injectedDir = chosen;
                return true;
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
                string env = Environment.GetEnvironmentVariable("AITEAMMATE_SNAPSHOT_DIR");
                if (string.IsNullOrEmpty(env)) env = Environment.GetEnvironmentVariable("AITEAMMATE_ACT2_SNAPSHOT_DIR");
                if (!string.IsNullOrEmpty(env)) return env;
            }
            catch { }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SlayTheSpire2", "logs", "Act2Snapshots");
        }

        public static string FindActiveSavesDir()
        {
            return WorkerIsolation5_231.ResolveActiveSavesDir();
        }

        public static bool TryCaptureAct2Snapshot(
            int act, int floor, string p1Char, string p2Char,
            string explicitSavesDir, string explicitSnapRoot, out string savedDir)
        {
            savedDir = null;
            try
            {
                if (Environment.GetEnvironmentVariable("AITEAMMATE_ACT2_CURRICULUM") == "1") return false;
            }
            catch { }
            if (_capturedThisRun || act != 1) return false;
            try
            {
                string savesDir = !string.IsNullOrEmpty(explicitSavesDir) ? explicitSavesDir : FindActiveSavesDir();
                if (string.IsNullOrEmpty(savesDir)) return false;
                string mpSave = Path.Combine(savesDir, WorkerIsolation5_231.GetMultiplayerSaveFileName());
                if (!File.Exists(mpSave)) return false;
                FileInfo fi = new FileInfo(mpSave);
                if (fi.Length <= 0) return false;
                // #5.203 Task 2: wait until current_act_index >= 1 is actually flushed to disk
                if (!SaveFileHasActAtLeast(mpSave, 1)) return false;

                string snapRoot = !string.IsNullOrEmpty(explicitSnapRoot) ? explicitSnapRoot : DefaultSnapshotRoot();
                Directory.CreateDirectory(snapRoot);

                string p1 = string.IsNullOrEmpty(p1Char) ? "UNK" : p1Char.ToUpperInvariant();
                string p2 = string.IsNullOrEmpty(p2Char) ? "UNK" : p2Char.ToUpperInvariant();
                // #5.204 Task 1: deduplicate by seed + p1_char + p2_char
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
                EnforceSnapshotRetention(snapRoot, MaxSnapshots);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void EnforceSnapshotRetention(string snapRoot, int maxKeep)
        {
            if (string.IsNullOrEmpty(snapRoot) || !Directory.Exists(snapRoot) || maxKeep <= 0) return;
            try
            {
                string[] dirs = Directory.GetDirectories(snapRoot, "snap-*");
                if (dirs.Length <= maxKeep) return;
                Array.Sort(dirs, delegate(string a, string b)
                {
                    return Directory.GetCreationTimeUtc(a).CompareTo(Directory.GetCreationTimeUtc(b));
                });

                // Preserve at least 1 newest snapshot per character-pair suffix for diversity
                var pairCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var pairs = new string[dirs.Length];
                for (int i = 0; i < dirs.Length; i++)
                {
                    string nm = Path.GetFileName(dirs[i]) ?? "";
                    int lastDash = nm.LastIndexOf('-');
                    string pair = lastDash >= 0 ? nm.Substring(lastDash + 1) : "UNK";
                    pairs[i] = pair;
                    int c;
                    pairCounts.TryGetValue(pair, out c);
                    pairCounts[pair] = c + 1;
                }

                int remaining = dirs.Length;
                for (int i = 0; i < dirs.Length && remaining > maxKeep; i++)
                {
                    if (pairCounts[pairs[i]] > 1)
                    {
                        try
                        {
                            Directory.Delete(dirs[i], true);
                            pairCounts[pairs[i]]--;
                            remaining--;
                        }
                        catch { }
                    }
                }
                for (int i = 0; i < dirs.Length && remaining > maxKeep; i++)
                {
                    if (Directory.Exists(dirs[i]))
                    {
                        try
                        {
                            Directory.Delete(dirs[i], true);
                            remaining--;
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        public static string ExtractSeedFromSaveText(string txt)
        {
            if (string.IsNullOrEmpty(txt)) return "";
            try
            {
                Match m = Regex.Match(txt, "\"seed\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.CultureInvariant);
                if (m.Success) return m.Groups[1].Value;
            }
            catch { }
            return "";
        }

        public static string BuildSnapshotDedupKey(string savePath, string p1Fallback, string p2Fallback)
        {
            if (string.IsNullOrEmpty(savePath) || !File.Exists(savePath)) return "";
            try
            {
                string txt = File.ReadAllText(savePath);
                string seed = ExtractSeedFromSaveText(txt);
                string chars = "";
                MatchCollection mc = Regex.Matches(txt, "\"character_id\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.CultureInvariant);
                if (mc.Count >= 2)
                {
                    chars = mc[0].Groups[1].Value + "|" + mc[1].Groups[1].Value;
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

        public static int DeduplicateSnapshots(string explicitSnapRoot)
        {
            int removed = 0;
            string snapRoot = !string.IsNullOrEmpty(explicitSnapRoot) ? explicitSnapRoot : DefaultSnapshotRoot();
            if (string.IsNullOrEmpty(snapRoot) || !Directory.Exists(snapRoot)) return 0;
            try
            {
                string[] dirs = Directory.GetDirectories(snapRoot, "snap-*");
                Array.Sort(dirs, StringComparer.Ordinal);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // Iterate newest first so we keep the latest true-Act2 snapshot per seed+pair
                for (int i = dirs.Length - 1; i >= 0; i--)
                {
                    string mp = Path.Combine(dirs[i], "current_run_mp.save");
                    if (!File.Exists(mp))
                    {
                        try { Directory.Delete(dirs[i], true); removed++; } catch { }
                        continue;
                    }
                    string key = BuildSnapshotDedupKey(mp, "", "");
                    if (string.IsNullOrEmpty(key)) continue;
                    if (!seen.Add(key))
                    {
                        try { Directory.Delete(dirs[i], true); removed++; } catch { }
                    }
                }
            }
            catch { }
            return removed;
        }

        public static bool PerturbSaveRng(string savePath, int salt)
        {
            if (string.IsNullOrEmpty(savePath) || !File.Exists(savePath)) return false;
            try
            {
                string txt = File.ReadAllText(savePath);
                uint uSalt = (uint)(salt == 0 ? 1 : Math.Abs(salt));
                StringBuilder sb = new StringBuilder(txt.Length + 64);
                int searchFrom = 0;
                int blockIdx = 0;

                while (searchFrom < txt.Length)
                {
                    int rngsIdx = txt.IndexOf("\"rngs\"", searchFrom, StringComparison.Ordinal);
                    if (rngsIdx < 0) break;

                    int colonIdx = txt.IndexOf(':', rngsIdx + 6);
                    if (colonIdx < 0) { searchFrom = rngsIdx + 6; continue; }

                    int braceStart = -1;
                    for (int i = colonIdx + 1; i < txt.Length; i++)
                    {
                        char ch = txt[i];
                        if (ch == ' ' || ch == '\t' || ch == '\r' || ch == '\n') continue;
                        if (ch == '{') braceStart = i;
                        break;
                    }
                    if (braceStart < 0) { searchFrom = colonIdx + 1; continue; }

                    int depth = 0;
                    int braceEnd = -1;
                    bool inString = false;
                    bool escaped = false;
                    for (int i = braceStart; i < txt.Length; i++)
                    {
                        char ch = txt[i];
                        if (escaped) { escaped = false; continue; }
                        if (inString)
                        {
                            if (ch == '\\') escaped = true;
                            else if (ch == '"') inString = false;
                            continue;
                        }
                        if (ch == '"') { inString = true; continue; }
                        if (ch == '{') depth++;
                        else if (ch == '}')
                        {
                            depth--;
                            if (depth == 0) { braceEnd = i; break; }
                        }
                    }
                    if (braceEnd < 0) break;

                    blockIdx++;
                    int curBlock = blockIdx;
                    int fieldIdx = 0;
                    string rngsBlock = txt.Substring(braceStart, braceEnd - braceStart + 1);
                    string perturbed = Regex.Replace(
                        rngsBlock,
                        "\"(counter|s0|s1)\"\\s*:\\s*(\\d+)",
                        delegate(Match m)
                        {
                            fieldIdx++;
                            string k = m.Groups[1].Value;
                            string vStr = m.Groups[2].Value;
                            if (k == "counter")
                            {
                                int cv;
                                if (int.TryParse(vStr, out cv))
                                {
                                    int nv = Math.Abs(cv + (int)((uSalt % 997u) + (uint)(curBlock * 37 + fieldIdx * 13)) + 1);
                                    return "\"counter\": " + nv.ToString();
                                }
                            }
                            else
                            {
                                ulong sv;
                                if (ulong.TryParse(vStr, out sv))
                                {
                                    ulong mix = ((ulong)(uSalt + (uint)curBlock * 17u) * 6364136223846793005UL)
                                        ^ ((ulong)(fieldIdx + curBlock * 101) * 2654435761UL);
                                    ulong nv = sv + mix;
                                    if (nv == 0UL) nv = 1UL;
                                    return "\"" + k + "\": " + nv.ToString();
                                }
                            }
                            return m.Value;
                        },
                        RegexOptions.CultureInvariant);

                    sb.Append(txt, searchFrom, braceStart - searchFrom);
                    sb.Append(perturbed);
                    searchFrom = braceEnd + 1;
                }

                if (blockIdx <= 0) return false;
                if (searchFrom < txt.Length) sb.Append(txt, searchFrom, txt.Length - searchFrom);
                File.WriteAllText(savePath, sb.ToString(), new UTF8Encoding(false));
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Directive #5.239 Task 1.2: Normalize external human Steam multiplayer saves for LocalDuo
        /// loopback play by remapping players[i].net_id (>16) across the entire JSON copy to 1..K and
        /// setting platform_type to "none". Operates only on the injected target copy.
        /// </summary>
        public static bool NormalizeSaveForLocalDuo(string savePath)
        {
            if (string.IsNullOrEmpty(savePath) || !File.Exists(savePath)) return false;
            try
            {
                string txt = File.ReadAllText(savePath);
                Match mPlat = Regex.Match(txt, "\"platform_type\"\\s*:\\s*\"([^\"]*)\"", RegexOptions.CultureInvariant);
                bool hasSteamPlat = mPlat.Success && string.Equals(mPlat.Groups[1].Value, "steam", StringComparison.OrdinalIgnoreCase);

                var orderedIds = new List<string>();
                int playersIdx = txt.IndexOf("\"players\"", StringComparison.Ordinal);
                if (playersIdx >= 0)
                {
                    int arrStart = txt.IndexOf('[', playersIdx + 9);
                    if (arrStart >= 0)
                    {
                        bool inStr = false;
                        bool esc = false;
                        int arrDepth = 0;
                        int objDepth = 0;
                        int curObjStart = -1;
                        for (int i = arrStart; i < txt.Length; i++)
                        {
                            char ch = txt[i];
                            if (esc) { esc = false; continue; }
                            if (inStr)
                            {
                                if (ch == '\\') esc = true;
                                else if (ch == '"') inStr = false;
                                continue;
                            }
                            if (ch == '"') { inStr = true; continue; }
                            if (ch == '[') arrDepth++;
                            else if (ch == ']')
                            {
                                arrDepth--;
                                if (arrDepth == 0) break;
                            }
                            else if (arrDepth == 1)
                            {
                                if (ch == '{')
                                {
                                    if (objDepth == 0) curObjStart = i;
                                    objDepth++;
                                }
                                else if (ch == '}')
                                {
                                    objDepth--;
                                    if (objDepth == 0 && curObjStart >= 0)
                                    {
                                        string playerJson = txt.Substring(curObjStart, i - curObjStart + 1);
                                        Match mId = Regex.Match(playerJson, "\"net_id\"\\s*:\\s*(\\d+)", RegexOptions.CultureInvariant);
                                        if (mId.Success)
                                        {
                                            string idStr = mId.Groups[1].Value;
                                            if (!orderedIds.Contains(idStr)) orderedIds.Add(idStr);
                                        }
                                        curObjStart = -1;
                                    }
                                }
                            }
                        }
                    }
                }

                bool hasLargeId = false;
                for (int i = 0; i < orderedIds.Count; i++)
                {
                    ulong parsed;
                    if (ulong.TryParse(orderedIds[i], out parsed) && parsed > 16UL)
                    {
                        hasLargeId = true;
                        break;
                    }
                }

                if (!hasSteamPlat && !hasLargeId) return false;

                string result = txt;
                if (hasSteamPlat)
                {
                    result = Regex.Replace(
                        result,
                        "\"platform_type\"\\s*:\\s*\"[^\"]*\"",
                        "\"platform_type\":\"none\"",
                        RegexOptions.CultureInvariant);
                }

                if (orderedIds.Count > 0)
                {
                    var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
                    var altParts = new List<string>();
                    for (int i = 0; i < orderedIds.Count; i++)
                    {
                        string oldId = orderedIds[i];
                        string newId = (i + 1).ToString();
                        idMap[oldId] = newId;
                        altParts.Add(Regex.Escape(oldId));
                    }
                    // Sort longest-first so shorter numeric IDs cannot match a prefix first.
                    altParts.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
                    string pattern = "(?<!\\d)(?:" + string.Join("|", altParts.ToArray()) + ")(?!\\d)";
                    result = Regex.Replace(
                        result,
                        pattern,
                        delegate(Match m)
                        {
                            string mapped;
                            return idMap.TryGetValue(m.Value, out mapped) ? mapped : m.Value;
                        },
                        RegexOptions.CultureInvariant);
                }

                File.WriteAllText(savePath, result, new UTF8Encoding(false));
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
