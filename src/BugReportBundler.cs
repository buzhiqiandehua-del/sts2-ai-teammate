using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AiTeammate.AlphaDefect;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.272:
    /// One-click local bug-report bundler (F11 / HUD button).
    /// Strictly local, strictly read-only on game state, zero credentials/Steam tokens,
    /// blocked in Headless mode, and safe against Godot's active write handle on godot.log.
    /// Strict C# 5 compatible.
    /// </summary>
    public static class BugReportBundler
    {
        public const double CooldownSeconds = 3.0;
        public const long MaxRawLogBytes = 8L * 1024L * 1024L;
        public const int TruncateHeadBytes = 1024 * 1024;
        public const int TruncateTailBytes = 4 * 1024 * 1024;

        private static readonly object _triggerLock = new object();
        private static double _lastTriggerSec = -1.0;

        public static double NowMonotonicSeconds()
        {
            return (double)Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        }

        public static bool CanTrigger(double nowSec, double lastTriggerSec)
        {
            if (lastTriggerSec < 0.0) return true;
            return (nowSec - lastTriggerSec) >= CooldownSeconds;
        }

        public static bool TryTriggerBugReport(string source, bool openExplorer, out string exportedZipPath, out string statusReason)
        {
            exportedZipPath = null;
            statusReason = "ok";

            if (HeadlessClimbRuntime.IsHeadlessActive)
            {
                statusReason = "headless-disabled";
                return false;
            }

            lock (_triggerLock)
            {
                double nowSec = NowMonotonicSeconds();
                if (!CanTrigger(nowSec, _lastTriggerSec))
                {
                    statusReason = "cooldown";
                    return false;
                }
                _lastTriggerSec = nowSec;
            }

            bool ok = ExportBundle(null, null, null, out exportedZipPath, out statusReason);
            if (!ok)
            {
                return false;
            }

            if (openExplorer && !HeadlessClimbRuntime.IsHeadlessActive && !string.IsNullOrEmpty(exportedZipPath))
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = "explorer.exe";
                    psi.Arguments = "/select,\"" + exportedZipPath + "\"";
                    psi.UseShellExecute = true;
                    Process.Start(psi);
                }
                catch (Exception exExp)
                {
                    BattleTraceRecorder.SafePrint("[AiTeammate][BugReport] Explorer launch skipped: " + exExp.Message);
                }
            }

            return true;
        }

        public static bool ExportBundle(
            string explicitOutputDir,
            string explicitGodotLogPath,
            string explicitLedgerPath,
            out string exportedZipPath,
            out string errorMsg)
        {
            exportedZipPath = null;
            errorMsg = null;

            if (HeadlessClimbRuntime.IsHeadlessActive)
            {
                errorMsg = "headless-disabled";
                return false;
            }

            try
            {
                string outDir = ResolveOutputDirectory(explicitOutputDir);
                if (string.IsNullOrEmpty(outDir))
                {
                    errorMsg = "no-writable-output-dir";
                    return false;
                }

                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                string zipPath = Path.Combine(outDir, "AiTeammate_BugReport_" + stamp + ".zip");
                if (File.Exists(zipPath))
                {
                    zipPath = Path.Combine(
                        outDir,
                        string.Format(CultureInfo.InvariantCulture, "AiTeammate_BugReport_{0}_{1}.zip", stamp, Environment.TickCount & 0xFFFF));
                }

                string logPath = !string.IsNullOrEmpty(explicitGodotLogPath) ? explicitGodotLogPath : GetDefaultGodotLogPath();
                string ledgerPath = !string.IsNullOrEmpty(explicitLedgerPath) ? explicitLedgerPath : ModAdaptiveLedger.GetDefaultLedgerPath();
                string snapshotText = BuildRuntimeSnapshotText();

                using (FileStream zipFs = new FileStream(zipPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                using (ZipArchive archive = new ZipArchive(zipFs, ZipArchiveMode.Create, false, Encoding.UTF8))
                {
                    // 1. godot_snapshot.log
                    long origBytes;
                    bool truncated;
                    string logErr;
                    byte[] logData = ReadGodotSnapshotBytes(logPath, out origBytes, out truncated, out logErr);
                    ZipArchiveEntry logEntry = archive.CreateEntry("godot_snapshot.log", CompressionLevel.Optimal);
                    using (Stream entryStream = logEntry.Open())
                    {
                        if (logData != null && logData.Length > 0)
                        {
                            entryStream.Write(logData, 0, logData.Length);
                        }
                        else
                        {
                            byte[] fallbackMsg = Encoding.UTF8.GetBytes(
                                string.Format(CultureInfo.InvariantCulture, "[AiTeammate][BugReport] godot.log unavailable: path={0} reason={1}\n", logPath ?? "<null>", logErr ?? "empty"));
                            entryStream.Write(fallbackMsg, 0, fallbackMsg.Length);
                        }
                    }

                    // 2. runtime_snapshot.txt
                    ZipArchiveEntry snapEntry = archive.CreateEntry("runtime_snapshot.txt", CompressionLevel.Optimal);
                    using (Stream entryStream = snapEntry.Open())
                    {
                        byte[] snapBytes = Encoding.UTF8.GetBytes(snapshotText ?? "");
                        entryStream.Write(snapBytes, 0, snapBytes.Length);
                    }

                    // 3. mod_learned_profile.json (if present)
                    if (!string.IsNullOrEmpty(ledgerPath) && File.Exists(ledgerPath))
                    {
                        byte[] ledgerBytes = ReadFileSharedSafe(ledgerPath);
                        if (ledgerBytes != null && ledgerBytes.Length > 0)
                        {
                            ZipArchiveEntry ledgerEntry = archive.CreateEntry("mod_learned_profile.json", CompressionLevel.Optimal);
                            using (Stream entryStream = ledgerEntry.Open())
                            {
                                entryStream.Write(ledgerBytes, 0, ledgerBytes.Length);
                            }
                        }
                    }
                }

                long zipLen = 0L;
                try { zipLen = new FileInfo(zipPath).Length; } catch { }
                exportedZipPath = zipPath;
                BattleTraceRecorder.SafePrint(string.Format(
                    CultureInfo.InvariantCulture,
                    "[AiTeammate][BugReport] Exported bundle -> {0} (size={1})",
                    zipPath, zipLen));
                return true;
            }
            catch (Exception ex)
            {
                errorMsg = ex.GetType().Name + ": " + ex.Message;
                BattleTraceRecorder.SafePrint("[AiTeammate][BugReport] ExportBundle failed: " + errorMsg);
                return false;
            }
        }

        public static string GetDefaultGodotLogPath()
        {
            string appData = "";
            try { appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData); } catch { }
            if (string.IsNullOrEmpty(appData)) appData = ".";
            return Path.Combine(appData, "SlayTheSpire2", "logs", "godot.log");
        }

        public static string ResolveOutputDirectory(string explicitOutputDir)
        {
            if (!string.IsNullOrEmpty(explicitOutputDir))
            {
                if (EnsureWritableDirectory(explicitOutputDir)) return explicitOutputDir;
                return null;
            }

            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (!string.IsNullOrEmpty(desktop) && EnsureWritableDirectory(desktop))
                {
                    return desktop;
                }
            }
            catch { }

            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (!string.IsNullOrEmpty(appData))
                {
                    string fallback = Path.Combine(appData, "SlayTheSpire2", "logs", "AiTeammate", "bug_reports");
                    if (EnsureWritableDirectory(fallback)) return fallback;
                }
            }
            catch { }

            return null;
        }

        private static bool EnsureWritableDirectory(string dirPath)
        {
            if (string.IsNullOrEmpty(dirPath)) return false;
            try
            {
                if (!Directory.Exists(dirPath))
                {
                    Directory.CreateDirectory(dirPath);
                }
                string probeFile = Path.Combine(dirPath, ".aiteammate_write_probe_" + Guid.NewGuid().ToString("N") + ".tmp");
                using (FileStream fs = new FileStream(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.WriteByte(0x20);
                }
                File.Delete(probeFile);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static byte[] ReadGodotSnapshotBytes(string logPath, out long originalLength, out bool truncated, out string errorReason)
        {
            originalLength = 0L;
            truncated = false;
            errorReason = null;
            if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
            {
                errorReason = "missing";
                return null;
            }

            try
            {
                using (FileStream fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    originalLength = fs.Length;
                    return ReadSnapshotBytesFromStream(fs, out truncated);
                }
            }
            catch (Exception ex)
            {
                errorReason = ex.GetType().Name + ": " + ex.Message;
                return null;
            }
        }

        public static byte[] ReadSnapshotBytesFromStream(Stream stream, out bool truncated)
        {
            truncated = false;
            if (stream == null) return new byte[0];

            long totalLen = stream.Length;
            if (totalLen <= 0L) return new byte[0];

            if (totalLen <= MaxRawLogBytes)
            {
                stream.Seek(0L, SeekOrigin.Begin);
                return ReadExactBytes(stream, (int)totalLen);
            }

            truncated = true;
            stream.Seek(0L, SeekOrigin.Begin);
            byte[] head = ReadExactBytes(stream, TruncateHeadBytes);

            long tailOffset = Math.Max(0L, totalLen - TruncateTailBytes);
            stream.Seek(tailOffset, SeekOrigin.Begin);
            byte[] tail = ReadExactBytes(stream, TruncateTailBytes);

            byte[] marker = Encoding.UTF8.GetBytes(string.Format(
                CultureInfo.InvariantCulture,
                "\r\n\r\n========== [AiTeammate BugReport] TRUNCATED MIDDLE LOG (original={0} bytes, kept head={1} bytes + tail={2} bytes) ==========\r\n\r\n",
                totalLen, head.Length, tail.Length));

            byte[] combined = new byte[head.Length + marker.Length + tail.Length];
            Buffer.BlockCopy(head, 0, combined, 0, head.Length);
            Buffer.BlockCopy(marker, 0, combined, head.Length, marker.Length);
            Buffer.BlockCopy(tail, 0, combined, head.Length + marker.Length, tail.Length);
            return combined;
        }

        private static byte[] ReadExactBytes(Stream stream, int maxCount)
        {
            if (maxCount <= 0) return new byte[0];
            byte[] buf = new byte[maxCount];
            int offset = 0;
            while (offset < maxCount)
            {
                int read = stream.Read(buf, offset, maxCount - offset);
                if (read <= 0) break;
                offset += read;
            }
            if (offset == maxCount) return buf;
            byte[] trimmed = new byte[offset];
            Buffer.BlockCopy(buf, 0, trimmed, 0, offset);
            return trimmed;
        }

        private static byte[] ReadFileSharedSafe(string path)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (fs.Length <= 0L) return new byte[0];
                    int len = (int)Math.Min(fs.Length, 16L * 1024L * 1024L);
                    return ReadExactBytes(fs, len);
                }
            }
            catch
            {
                return null;
            }
        }

        public static string BuildRuntimeSnapshotText()
        {
            StringBuilder sb = new StringBuilder(4096);
            sb.AppendLine("============================================================");
            sb.AppendLine("AiTeammate Runtime Bug Report Snapshot (Directive #5.272)");
            sb.AppendLine("============================================================");

            // 1. Timestamps
            try
            {
                sb.AppendLine("TimestampUtc: " + DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                sb.AppendLine("LocalTime:    " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            }
            catch (Exception ex) { sb.AppendLine("TimestampsError: " + ex.Message); }

            // 2. Version & Assembly Location
            string modDir = ResolveModDirectory();
            try
            {
                string asmLoc = "";
                try { asmLoc = typeof(BugReportBundler).Assembly.Location ?? ""; } catch { }
                string version = ReadManifestVersion(modDir);
                if (string.IsNullOrEmpty(version))
                {
                    version = typeof(BugReportBundler).Assembly.GetName().Version.ToString();
                }
                sb.AppendLine("AiTeammateVersion: " + version);
                sb.AppendLine("ModDirectory:      " + (modDir ?? "<unknown>"));
                sb.AppendLine("AssemblyLocation:  " + (string.IsNullOrEmpty(asmLoc) ? "<empty>" : asmLoc));
            }
            catch (Exception ex) { sb.AppendLine("VersionError: " + ex.Message); }

            // 3. Loaded Mods (Assemblies + mods/*.json)
            sb.AppendLine();
            sb.AppendLine("--- LoadedMods ---");
            try
            {
                AppendLoadedModsInfo(sb, modDir);
            }
            catch (Exception ex) { sb.AppendLine("LoadedModsError: " + ex.Message); }

            // 4. AlphaDefect Weights & ORT Native State
            sb.AppendLine();
            sb.AppendLine("--- AlphaDefectWeightsPresent ---");
            try
            {
                AppendAlphaDefectInfo(sb, modDir);
            }
            catch (Exception ex) { sb.AppendLine("AlphaDefectError: " + ex.Message); }

            // 5. Mode Flags & Watchdog Generations
            sb.AppendLine();
            sb.AppendLine("--- ModeFlags ---");
            try
            {
                sb.AppendLine("IsLocalDuoHostActive:        " + LocalDuoHost.IsLocalDuoHostActive);
                sb.AppendLine("HasHybridRealMultiBots:      " + HybridRoomRoster.HasHybridRealMultiplayerBots());
                sb.AppendLine("HybridBotCount:              " + HybridRoomRoster.GetRegisteredBotCount());
                sb.AppendLine("IsObserverOnlyActive:        " + ObserverMode.IsObserverOnlyActive());
                sb.AppendLine("IsVanillaSingleplayerSilent: " + ObserverMode.IsVanillaSingleplayerSilent());
                sb.AppendLine("IsHeadlessActive:            " + HeadlessClimbRuntime.IsHeadlessActive);
                sb.AppendLine("HighPerformanceCombatAi:     " + FlowCoordinator.HighPerformanceCombatAi);
                sb.AppendLine("WaitForHumanFirst:           " + FlowCoordinator.WaitForHumanFirst);
                sb.AppendLine("HoldKillEnabled:             " + TurnCoordinator.HoldKillEnabled);
                sb.AppendLine("EnableModAdaptiveLearning:   " + ModAdaptiveLedger.Enabled);
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "WatchdogGen:                 RunGen={0}, RoomGen={1}, CombatGen={2}, PurgeCount={3}",
                    ReloadGenerationWatchdog5_262.RunGen,
                    ReloadGenerationWatchdog5_262.RoomGen,
                    ReloadGenerationWatchdog5_262.CombatGen,
                    ReloadGenerationWatchdog5_262.PurgeCount));
            }
            catch (Exception ex) { sb.AppendLine("ModeFlagsError: " + ex.Message); }

            // 6. RoomSnapshot (read-only)
            sb.AppendLine();
            sb.AppendLine("--- RoomSnapshot ---");
            try
            {
                AppendRoomSnapshotInfo(sb);
            }
            catch (Exception ex) { sb.AppendLine("RoomSnapshotError: " + ex.Message); }

            // 7. PartyRoster (read-only)
            sb.AppendLine();
            sb.AppendLine("--- PartyRoster ---");
            try
            {
                AppendPartyRosterInfo(sb);
            }
            catch (Exception ex) { sb.AppendLine("PartyRosterError: " + ex.Message); }

            // 8. SettingsJson
            sb.AppendLine();
            sb.AppendLine("--- SettingsJson ---");
            try
            {
                AppendSettingsJsonInfo(sb, modDir);
            }
            catch (Exception ex) { sb.AppendLine("SettingsJsonError: " + ex.Message); }

            return sb.ToString();
        }

        private static string ResolveModDirectory()
        {
            try
            {
                string loc = typeof(BugReportBundler).Assembly.Location;
                if (!string.IsNullOrEmpty(loc))
                {
                    string dir = Path.GetDirectoryName(loc);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
                }
            }
            catch { }

            try
            {
                string settingsPath = ModEntry.ResolvedSettingsPath;
                if (!string.IsNullOrEmpty(settingsPath))
                {
                    string sDir = Path.GetDirectoryName(settingsPath);
                    if (!string.IsNullOrEmpty(sDir) && Directory.Exists(sDir)) return sDir;
                }
            }
            catch { }

            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                if (!string.IsNullOrEmpty(baseDir))
                {
                    string candidate = Path.Combine(baseDir, "mods", "AiTeammate");
                    if (Directory.Exists(candidate)) return candidate;
                }
            }
            catch { }

            return null;
        }

        private static string ReadManifestVersion(string modDir)
        {
            if (string.IsNullOrEmpty(modDir)) return null;
            try
            {
                string manifestPath = Path.Combine(modDir, "AiTeammate.json");
                if (!File.Exists(manifestPath)) return null;
                byte[] raw = ReadFileSharedSafe(manifestPath);
                if (raw == null || raw.Length == 0) return null;
                using (JsonDocument doc = JsonDocument.Parse(Encoding.UTF8.GetString(raw)))
                {
                    JsonElement verEl;
                    if (doc.RootElement.TryGetProperty("version", out verEl) && verEl.ValueKind == JsonValueKind.String)
                    {
                        return verEl.GetString();
                    }
                }
            }
            catch { }
            return null;
        }

        private static void AppendLoadedModsInfo(StringBuilder sb, string modDir)
        {
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            sb.AppendLine("NonSystemAssemblies:");
            if (asms != null)
            {
                for (int i = 0; i < asms.Length; i++)
                {
                    Assembly a = asms[i];
                    if (a == null) continue;
                    string name = "";
                    try { name = a.GetName().Name ?? ""; } catch { continue; }
                    if (name.StartsWith("System", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "mscorlib", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "netstandard", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "GodotSharp", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "sts2", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "0Harmony", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("Mono", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string ver = "";
                    try { ver = a.GetName().Version.ToString(); } catch { }
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  [Assembly] {0} v{1}", name, ver));
                }
            }

            // Scan mods/*.json directories if present
            HashSet<string> modsRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!string.IsNullOrEmpty(modDir))
                {
                    string parent = Path.GetDirectoryName(modDir);
                    if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)) modsRoots.Add(parent);
                }
            }
            catch { }
            try
            {
                string baseMods = Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? "", "mods");
                if (Directory.Exists(baseMods)) modsRoots.Add(baseMods);
            }
            catch { }

            sb.AppendLine("ModsManifests:");
            foreach (string root in modsRoots)
            {
                try
                {
                    string[] subDirs = Directory.GetDirectories(root);
                    for (int i = 0; i < subDirs.Length; i++)
                    {
                        string[] jsons = Directory.GetFiles(subDirs[i], "*.json", SearchOption.TopDirectoryOnly);
                        for (int j = 0; j < jsons.Length; j++)
                        {
                            string jf = jsons[j];
                            if (Path.GetFileName(jf).Equals("aiteammate_settings.json", StringComparison.OrdinalIgnoreCase)
                                || Path.GetFileName(jf).StartsWith("vocab_", StringComparison.OrdinalIgnoreCase)
                                || Path.GetFileName(jf).StartsWith("macro_", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            try
                            {
                                byte[] data = ReadFileSharedSafe(jf);
                                if (data == null || data.Length == 0) continue;
                                using (JsonDocument doc = JsonDocument.Parse(Encoding.UTF8.GetString(data)))
                                {
                                    JsonElement r = doc.RootElement;
                                    if (r.ValueKind != JsonValueKind.Object) continue;
                                    string id = ReadJsonStringProp(r, "id");
                                    string name = ReadJsonStringProp(r, "name");
                                    string ver = ReadJsonStringProp(r, "version");
                                    if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(name)) continue;
                                    sb.AppendLine(string.Format(
                                        CultureInfo.InvariantCulture,
                                        "  [Manifest] dir={0} id={1} name={2} ver={3}",
                                        Path.GetFileName(subDirs[i]), id ?? "?", name ?? "?", ver ?? "?"));
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }
        }

        private static void AppendAlphaDefectInfo(StringBuilder sb, string modDir)
        {
            sb.AppendLine("OrtManagedPath: " + (OrtNativeBootstrap.ResolvedManagedPath ?? "<unset>"));
            sb.AppendLine("OrtNativePath:  " + (OrtNativeBootstrap.ResolvedNativePath ?? "<unset>"));
            sb.AppendLine("OrtLastError:   " + (OrtNativeBootstrap.LastError ?? "none"));

            if (string.IsNullOrEmpty(modDir) || !Directory.Exists(modDir))
            {
                sb.AppendLine("WeightsFiles:   <mod directory not found>");
                return;
            }
            string[] files = Directory.GetFiles(modDir, "macro_*_fp16.onnx", SearchOption.TopDirectoryOnly);
            if (files == null || files.Length == 0)
            {
                sb.AppendLine("WeightsFiles:   <none found in " + modDir + ">");
                return;
            }
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Length; i++)
            {
                long sz = 0L;
                try { sz = new FileInfo(files[i]).Length; } catch { }
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  {0} ({1} bytes)", Path.GetFileName(files[i]), sz));
            }
        }

        private static void AppendRoomSnapshotInfo(StringBuilder sb)
        {
            RunManager rm = RunManager.Instance;
            RunState rs = (rm != null) ? rm.DebugOnlyGetState() : null;
            if (rs == null)
            {
                sb.AppendLine("RunState: <null / not in run>");
                sb.AppendLine("InCombat: " + TurnCoordinator.IsInCombat());
                return;
            }

            object curRoom = null;
            try { curRoom = rs.CurrentRoom; } catch { }
            string roomType = (curRoom != null) ? curRoom.GetType().FullName : "<null>";
            bool isTreasure = (curRoom != null && curRoom.GetType().Name.IndexOf("Treasure", StringComparison.OrdinalIgnoreCase) >= 0);
            bool isMerchant = (curRoom != null && curRoom.GetType().Name.IndexOf("Merchant", StringComparison.OrdinalIgnoreCase) >= 0);

            sb.AppendLine("TotalFloor:      " + rs.TotalFloor);
            sb.AppendLine("CurrentActIndex: " + rs.CurrentActIndex);
            sb.AppendLine("CurrentRoom:     " + roomType);
            sb.AppendLine("InCombat:        " + TurnCoordinator.IsInCombat());
            sb.AppendLine("IsTreasureRoom:  " + isTreasure);
            sb.AppendLine("IsMerchantRoom:  " + isMerchant);

            if (isTreasure || (rm != null && rm.TreasureRoomRelicSynchronizer != null))
            {
                try
                {
                    var ts = rm.TreasureRoomRelicSynchronizer;
                    if (ts != null)
                    {
                        int relicCount = (ts.CurrentRelics != null) ? ts.CurrentRelics.Count : 0;
                        int roundIdx = -1;
                        try
                        {
                            FieldInfo fRound = AccessTools.Field(ts.GetType(), "_currentRound");
                            if (fRound != null)
                            {
                                object rv = fRound.GetValue(ts);
                                if (rv is int) roundIdx = (int)rv;
                            }
                        }
                        catch { }

                        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "TreasureSync: CurrentRelics={0}, _currentRound={1}", relicCount, roundIdx));
                        if (rs.Players != null)
                        {
                            for (int i = 0; i < rs.Players.Count; i++)
                            {
                                Player p = rs.Players[i];
                                if (p == null) continue;
                                try
                                {
                                    var vote = ts.GetPlayerVote(p);
                                    sb.AppendLine(string.Format(
                                        CultureInfo.InvariantCulture,
                                        "  TreasureVote P{0}: voteReceived={1}, index={2}",
                                        p.NetId, vote.voteReceived, vote.index.HasValue ? vote.index.Value.ToString(CultureInfo.InvariantCulture) : "null"));
                                }
                                catch (Exception exVote)
                                {
                                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  TreasureVote P{0}: error={1}", p.NetId, exVote.Message));
                                }
                            }
                        }
                    }
                }
                catch (Exception exTreas)
                {
                    sb.AppendLine("TreasureSyncError: " + exTreas.Message);
                }
            }
        }

        private static void AppendPartyRosterInfo(StringBuilder sb)
        {
            RunManager rm = RunManager.Instance;
            RunState rs = (rm != null) ? rm.DebugOnlyGetState() : null;
            if (rs == null || rs.Players == null || rs.Players.Count == 0)
            {
                sb.AppendLine("<no active party>");
                return;
            }

            for (int i = 0; i < rs.Players.Count; i++)
            {
                Player p = rs.Players[i];
                if (p == null) continue;
                string charId = "<unknown>";
                try { if (p.Character != null && p.Character.Id != null) charId = p.Character.Id.Entry ?? charId; } catch { }
                int curHp = 0, maxHp = 0;
                try { if (p.Creature != null) { curHp = p.Creature.CurrentHp; maxHp = p.Creature.MaxHp; } } catch { }
                int gold = 0;
                try { gold = p.Gold; } catch { }
                int deckCount = 0;
                try { if (p.Deck != null && p.Deck.Cards != null) deckCount = p.Deck.Cards.Count; } catch { }
                int relicCount = 0;
                try { if (p.Relics != null) relicCount = p.Relics.Count; } catch { }

                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "  P{0}: Char={1}, HP={2}/{3}, Gold={4}, Deck={5}, Relics={6}",
                    p.NetId, charId, curHp, maxHp, gold, deckCount, relicCount));
            }
        }

        private static void AppendSettingsJsonInfo(StringBuilder sb, string modDir)
        {
            string settingsPath = null;
            try { settingsPath = ModEntry.ResolvedSettingsPath; } catch { }
            if (string.IsNullOrEmpty(settingsPath) && !string.IsNullOrEmpty(modDir))
            {
                settingsPath = Path.Combine(modDir, "aiteammate_settings.json");
            }
            if (string.IsNullOrEmpty(settingsPath) || !File.Exists(settingsPath))
            {
                sb.AppendLine("<settings file not found>");
                return;
            }
            byte[] raw = ReadFileSharedSafe(settingsPath);
            if (raw == null || raw.Length == 0)
            {
                sb.AppendLine("<empty or unreadable>");
                return;
            }
            sb.AppendLine("Path: " + settingsPath);
            sb.AppendLine(Encoding.UTF8.GetString(raw));
        }

        private static string ReadJsonStringProp(JsonElement obj, string propName)
        {
            JsonElement el;
            if (obj.TryGetProperty(propName, out el) && el.ValueKind == JsonValueKind.String)
            {
                return el.GetString();
            }
            return null;
        }
    }
}
