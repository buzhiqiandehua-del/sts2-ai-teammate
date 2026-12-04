using System;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.231 Task 1.2: Multi-worker headless isolation helpers.
    /// - Unique trace filenames keyed by AITEAMMATE_WORKER_ID (e.g. w1..w8) so concurrent
    ///   headless processes writing to shared BattleTraces/ and MacroTraces/ never collide.
    /// - Per-worker save directory / save filename isolation so concurrent headless runs and
    ///   curriculum injections never corrupt or contend on the player's profile1 save.
    /// Everything here is inert when AITEAMMATE_WORKER_ID is unset.
    /// </summary>
    public static class WorkerIsolation5_231
    {
        public const string EnvWorkerId = "AITEAMMATE_WORKER_ID";
        public const string EnvAppDataIsolated = "AITEAMMATE_APPDATA_ISOLATED";
        public const string EnvWorkerSavesDir = "AITEAMMATE_WORKER_SAVES_DIR";
        public const string EnvBattleTraceDir = "AITEAMMATE_BATTLE_TRACE_DIR";
        public const string EnvMacroTraceDir = "AITEAMMATE_MACRO_TRACE_DIR";

        private static bool _patchInstalled;

        public static string SanitizeWorkerId(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            StringBuilder sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        public static string GetWorkerId()
        {
            try
            {
                return SanitizeWorkerId(Environment.GetEnvironmentVariable(EnvWorkerId));
            }
            catch
            {
                return "";
            }
        }

        public static bool IsAppDataIsolated()
        {
            try
            {
                return Environment.GetEnvironmentVariable(EnvAppDataIsolated) == "1";
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Directive #5.239 Task 1: On Windows, Godot OS.GetUserDataDir() resolves via Win32
        /// SHGetKnownFolderPath and ignores %APPDATA%. Therefore, whenever headless is active
        /// with a worker ID, ALWAYS isolate the save filename to current_run_mp_{wid}.save so
        /// workers never contend on or overwrite the user's real profile1 current_run_mp.save.
        /// </summary>
        public static bool ShouldIsolateRunSaveFileName()
        {
            return HeadlessClimbRuntime.IsHeadlessActive
                && !string.IsNullOrEmpty(GetWorkerId());
        }

        public static string GetMultiplayerSaveFileName()
        {
            if (ShouldIsolateRunSaveFileName())
            {
                return "current_run_mp_" + GetWorkerId() + ".save";
            }
            return "current_run_mp.save";
        }

        public static string GetSingleplayerSaveFileName()
        {
            if (ShouldIsolateRunSaveFileName())
            {
                return "current_run_" + GetWorkerId() + ".save";
            }
            return "current_run.save";
        }

        public static string RewriteRunSaveFileName(string fileName)
        {
            if (!ShouldIsolateRunSaveFileName() || string.IsNullOrEmpty(fileName)) return fileName;
            string wid = GetWorkerId();
            if (string.Equals(fileName, "current_run_mp.save", StringComparison.OrdinalIgnoreCase))
            {
                return "current_run_mp_" + wid + ".save";
            }
            if (string.Equals(fileName, "current_run.save", StringComparison.OrdinalIgnoreCase))
            {
                return "current_run_" + wid + ".save";
            }
            return fileName;
        }

        public static string BuildBattleTraceFileName(string timeStamp, string battleId, string workerId)
        {
            string wid = SanitizeWorkerId(workerId);
            if (string.IsNullOrEmpty(wid))
            {
                return string.Format("battle-{0}-{1}.jsonl", timeStamp, battleId);
            }
            return string.Format("battle-{0}-{1}-{2}.jsonl", timeStamp, wid, battleId);
        }

        public static string BuildMacroTraceFileName(string timeStamp, string workerId)
        {
            string wid = SanitizeWorkerId(workerId);
            if (string.IsNullOrEmpty(wid))
            {
                return "macro-" + timeStamp + ".jsonl";
            }
            return string.Format("macro-{0}-{1}.jsonl", timeStamp, wid);
        }

        public static string ResolveBattleTraceDir()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable(EnvBattleTraceDir);
                if (!string.IsNullOrEmpty(env)) return env;
            }
            catch { }
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "SlayTheSpire2", "logs", "BattleTraces");
        }

        public static string ResolveMacroTraceDir()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable(EnvMacroTraceDir);
                if (!string.IsNullOrEmpty(env)) return env;
            }
            catch { }
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "SlayTheSpire2", "logs", "MacroTraces");
        }

        public static string FindSavesDirUnderSts2Root(string sts2DataRoot)
        {
            if (string.IsNullOrEmpty(sts2DataRoot)) return null;
            try
            {
                string steamRoot = Path.Combine(sts2DataRoot, "steam");
                if (!Directory.Exists(steamRoot)) return null;
                string[] userDirs = Directory.GetDirectories(steamRoot);
                string mpFile = GetMultiplayerSaveFileName();
                for (int i = 0; i < userDirs.Length; i++)
                {
                    string moddedP1 = Path.Combine(userDirs[i], "modded", "profile1", "saves");
                    if (File.Exists(Path.Combine(moddedP1, mpFile))) return moddedP1;
                }
                for (int i = 0; i < userDirs.Length; i++)
                {
                    string moddedP1 = Path.Combine(userDirs[i], "modded", "profile1", "saves");
                    if (Directory.Exists(moddedP1)) return moddedP1;
                }
            }
            catch { }
            return null;
        }

        public static string ResolveActiveSavesDir()
        {
            // #5.240 Task 4: Prefer Godot's OS.GetUserDataDir() first so C# injection targets the
            // exact User Data Directory SaveManager reads under Windows multi-worker runs.
            try
            {
                string godotUserDir = Godot.OS.GetUserDataDir();
                if (!string.IsNullOrEmpty(godotUserDir))
                {
                    string norm = godotUserDir.Replace('/', Path.DirectorySeparatorChar);
                    string found = FindSavesDirUnderSts2Root(norm);
                    if (!string.IsNullOrEmpty(found)) return found;
                }
            }
            catch { }

            try
            {
                string explicitWorkerSaves = Environment.GetEnvironmentVariable(EnvWorkerSavesDir);
                if (!string.IsNullOrEmpty(explicitWorkerSaves))
                {
                    if (!Directory.Exists(explicitWorkerSaves)) Directory.CreateDirectory(explicitWorkerSaves);
                    return explicitWorkerSaves;
                }
            }
            catch { }

            try
            {
                string envAppData = Environment.GetEnvironmentVariable("APPDATA");
                if (!string.IsNullOrEmpty(envAppData))
                {
                    string foundEnv = FindSavesDirUnderSts2Root(Path.Combine(envAppData, "SlayTheSpire2"));
                    if (!string.IsNullOrEmpty(foundEnv)) return foundEnv;
                }
            }
            catch { }

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return FindSavesDirUnderSts2Root(Path.Combine(appData, "SlayTheSpire2"));
        }

        public static void InstallPatches(Harmony harmony)
        {
            if (_patchInstalled || harmony == null) return;
            _patchInstalled = true;
            if (!HeadlessClimbRuntime.IsHeadlessActive) return;

            string wid = GetWorkerId();
            if (string.IsNullOrEmpty(wid)) return;

            try
            {
                Type rsmType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager");
                MethodInfo mGetRunSavePath = rsmType != null ? AccessTools.Method(rsmType, "GetRunSavePath") : null;
                if (mGetRunSavePath != null)
                {
                    harmony.Patch(mGetRunSavePath,
                        new HarmonyMethod(typeof(WorkerIsolation5_231), "GetRunSavePathPrefix"),
                        null);
                    try
                    {
                        Godot.GD.Print(string.Format("[AiTeammate][Worker] id={0} patched RunSaveManager.GetRunSavePath -> {1}",
                            wid, GetMultiplayerSaveFileName()));
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                try { Godot.GD.PrintErr("[AiTeammate][Worker] RunSaveManager patch fail-open: " + ex.Message); } catch { }
            }
        }

        public static void GetRunSavePathPrefix(ref string __1)
        {
            __1 = RewriteRunSaveFileName(__1);
        }
    }
}
