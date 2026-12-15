using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace AiTeammate
{
    /// <summary>
    /// Local loopback HTTP JSON worker bridge (127.0.0.1:18765 default) exposing DualCombatEnv
    /// to external Python RL workers. Main-thread-safe for live CombatState attachment.
    /// Strict C# 5 compatible (no C# 6+ syntax).
    /// </summary>
    public static class SimWorkerServer
    {
        public sealed class MainThreadWorkItem
        {
            public Func<object> Fn;
            public object Result;
            public Exception Error;
            public ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        private sealed class EnvSlot
        {
            public string EnvId;
            public string ParentEnvId;
            public DualCombatEnv Env;
            public readonly object SyncLock = new object();
        }

        public static bool Enabled = true;
        public static bool ExplicitlyEnabledByConfigOrEnv = false;
        public static int Port = 18765;

        /// <summary>
        /// Optional factory override used for headless/offline testing or custom attach hooks.
        /// If null, AttachLive queries the live CombatManager.Instance.DebugOnlyGetState().
        /// </summary>
        public static Func<DualCombatEnv> LiveEnvFactoryOverride;

        /// <summary>
        /// When true (e.g., unit tests without Godot main loop), EnqueueMainThread invokes inline.
        /// </summary>
        public static bool BypassMainThreadQueueForTests = false;

        private static readonly object _lifecycleLock = new object();
        private static readonly Queue<MainThreadWorkItem> _mainThreadQueue = new Queue<MainThreadWorkItem>();
        private static readonly object _mainQueueLock = new object();
        private static readonly Dictionary<string, EnvSlot> _envs = new Dictionary<string, EnvSlot>(StringComparer.Ordinal);
        private static readonly object _envsLock = new object();

        private static TcpListener _listener;
        private static Thread _acceptThread;
        private static volatile bool _running;
        private static int _envSeq;
        private static readonly Stopwatch _uptime = new Stopwatch();

        public static bool IsRunning { get { return _running; } }

        public static int ActiveEnvCount
        {
            get
            {
                lock (_envsLock) return _envs.Count;
            }
        }

        public static bool ShouldStartOnCurrentPlatform()
        {
            if (!Enabled)
            {
                return false;
            }
            if (HeadlessClimbRuntime.IsHeadlessActive)
            {
                return true;
            }
            if (BattleTraceRecorder.IsMobilePlatform())
            {
                if (ExplicitlyEnabledByConfigOrEnv)
                {
                    return true;
                }
                try
                {
                    string envEnable = System.Environment.GetEnvironmentVariable("AITEAMMATE_ENABLE_SIM_WORKER");
                    if (!string.IsNullOrEmpty(envEnable) &&
                        (envEnable == "1" || string.Equals(envEnable, "true", StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
                catch { }
                return false;
            }
            return true;
        }

        public static void StartIfConfigured()
        {
            if (!ShouldStartOnCurrentPlatform())
            {
                Log(BattleTraceRecorder.IsMobilePlatform()
                    ? "[AiTeammate][SimWorker] disabled by default on mobile platform."
                    : "[AiTeammate][SimWorker] disabled by settings (simWorkerEnabled=false).");
                return;
            }
            Start(Port);
        }

        public static bool Start(int port)
        {
            lock (_lifecycleLock)
            {
                if (_running) return true;
                int basePort = port > 0 ? port : 18765;
                Exception lastEx = null;
                for (int offset = 0; offset <= 10; offset++)
                {
                    int candidatePort = basePort + offset;
                    TcpListener candidate = null;
                    try
                    {
                        candidate = new TcpListener(IPAddress.Loopback, candidatePort);
                        candidate.Start(64);
                        _listener = candidate;
                        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                        _running = true;
                        _uptime.Restart();
                        _acceptThread = new Thread(AcceptLoop);
                        _acceptThread.IsBackground = true;
                        _acceptThread.Name = "AiTeammate-SimWorker";
                        _acceptThread.Start();
                        Log("[AiTeammate][SimWorker] listening on http://127.0.0.1:" + Port + "/");
                        return true;
                    }
                    catch (System.Net.Sockets.SocketException sex)
                    {
                        lastEx = sex;
                        try { if (candidate != null) candidate.Stop(); } catch { }
                    }
                    catch (Exception ex)
                    {
                        lastEx = ex;
                        try { if (candidate != null) candidate.Stop(); } catch { }
                        break;
                    }
                }
                _running = false;
                _listener = null;
                LogErr("[AiTeammate][SimWorker] failed to start on port " + basePort + "..+" + 10 + ": " + (lastEx != null ? lastEx.Message : "unknown error"));
                return false;
            }
        }

        public static void Stop()
        {
            lock (_lifecycleLock)
            {
                _running = false;
                try { if (_listener != null) _listener.Stop(); } catch { }
                _listener = null;
                lock (_envsLock)
                {
                    _envs.Clear();
                }
                lock (_mainQueueLock)
                {
                    while (_mainThreadQueue.Count > 0)
                    {
                        var item = _mainThreadQueue.Dequeue();
                        item.Error = new ObjectDisposedException("SimWorkerServer stopped");
                        item.Done.Set();
                    }
                }
            }
        }

        /// <summary>
        /// Must be called periodically from Godot main thread (e.g. AiTeammateUiToggleOverlay._Process).
        /// Processes queued live-combat snapshot captures safely on the main thread.
        /// </summary>
        public static void ProcessMainThreadQueue()
        {
            int processed = 0;
            while (processed < 16)
            {
                MainThreadWorkItem item = null;
                lock (_mainQueueLock)
                {
                    if (_mainThreadQueue.Count > 0) item = _mainThreadQueue.Dequeue();
                }
                if (item == null) break;
                processed++;
                try
                {
                    item.Result = item.Fn();
                }
                catch (Exception ex)
                {
                    item.Error = ex;
                }
                finally
                {
                    item.Done.Set();
                }
            }
        }

        public static object EnqueueMainThread(Func<object> fn, int timeoutMs)
        {
            if (BypassMainThreadQueueForTests || IsOnGameMainThread())
            {
                return fn();
            }

            var item = new MainThreadWorkItem { Fn = fn };
            lock (_mainQueueLock)
            {
                _mainThreadQueue.Enqueue(item);
            }
            if (!item.Done.Wait(timeoutMs))
            {
                throw new TimeoutException("Timed out waiting for Godot main thread queue (" + timeoutMs + " ms)");
            }
            if (item.Error != null) throw item.Error;
            return item.Result;
        }

        private static bool IsOnGameMainThread()
        {
            if (BypassMainThreadQueueForTests) return true;
            try
            {
                return TryCheckGodotMainThread();
            }
            catch
            {
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryCheckGodotMainThread()
        {
            return MegaCrit.Sts2.Core.Nodes.NGame.IsMainThread();
        }

        private static void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    var listener = _listener;
                    if (listener == null) break;
                    TcpClient client = listener.AcceptTcpClient();
                    client.NoDelay = true;
                    ThreadPool.QueueUserWorkItem(HandleClientCallback, client);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!_running) break;
                    if (ex is SocketException) break;
                    if (_running) LogErr("[AiTeammate][SimWorker] accept error: " + ex.Message);
                }
            }
        }

        private static void HandleClientCallback(object state)
        {
            var client = state as TcpClient;
            if (client == null) return;
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using (client)
                using (NetworkStream stream = client.GetStream())
                {
                    ProcessHttpRequest(stream);
                }
            }
            catch
            {
                // Ignore transient client disconnects
            }
        }

        private static void ProcessHttpRequest(NetworkStream stream)
        {
            var headerBuf = new MemoryStream();
            var tmp = new byte[4096];
            int headerEnd = -1;
            int totalRead = 0;

            while (headerEnd < 0 && totalRead < 65536)
            {
                int n = stream.Read(tmp, 0, tmp.Length);
                if (n <= 0) break;
                headerBuf.Write(tmp, 0, n);
                totalRead += n;
                headerEnd = FindHeaderEnd(headerBuf.GetBuffer(), (int)headerBuf.Length);
            }

            if (headerEnd < 0)
            {
                WriteJsonResponse(stream, 400, "{\"ok\":false,\"error\":\"bad_http_request\"}");
                return;
            }

            byte[] rawBytes = headerBuf.GetBuffer();
            int rawLen = (int)headerBuf.Length;
            string headerText = Encoding.ASCII.GetString(rawBytes, 0, headerEnd);
            string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0)
            {
                WriteJsonResponse(stream, 400, "{\"ok\":false,\"error\":\"empty_request\"}");
                return;
            }

            string[] reqParts = lines[0].Split(' ');
            if (reqParts.Length < 2)
            {
                WriteJsonResponse(stream, 400, "{\"ok\":false,\"error\":\"malformed_request_line\"}");
                return;
            }

            string method = reqParts[0].ToUpperInvariant();
            string path = reqParts[1];
            int qIdx = path.IndexOf('?');
            if (qIdx >= 0) path = path.Substring(0, qIdx);

            int contentLength = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    string hName = line.Substring(0, colon).Trim();
                    if (string.Equals(hName, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        int cl;
                        if (int.TryParse(line.Substring(colon + 1).Trim(), out cl) && cl >= 0)
                            contentLength = cl;
                    }
                }
            }

            string body = "";
            if (contentLength > 0)
            {
                if (contentLength > 4 * 1024 * 1024)
                {
                    WriteJsonResponse(stream, 413, "{\"ok\":false,\"error\":\"payload_too_large\"}");
                    return;
                }
                int bodyStart = headerEnd + 4;
                int already = Math.Max(0, rawLen - bodyStart);
                byte[] bodyBytes = new byte[contentLength];
                int copied = Math.Min(already, contentLength);
                if (copied > 0) Buffer.BlockCopy(rawBytes, bodyStart, bodyBytes, 0, copied);
                int offset = copied;
                while (offset < contentLength)
                {
                    int n = stream.Read(bodyBytes, offset, contentLength - offset);
                    if (n <= 0) break;
                    offset += n;
                }
                body = Encoding.UTF8.GetString(bodyBytes, 0, offset);
            }

            int statusCode;
            string respJson = RouteRequest(method, path, body, out statusCode);
            WriteJsonResponse(stream, statusCode, respJson);
        }

        private static int FindHeaderEnd(byte[] buf, int len)
        {
            for (int i = 0; i <= len - 4; i++)
            {
                if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        private static string RouteRequest(string method, string path, string body, out int statusCode)
        {
            try
            {
                if (method == "GET" && path == "/health")
                {
                    statusCode = 200;
                    return BuildHealthJson();
                }

                Dictionary<string, object> payload = string.IsNullOrWhiteSpace(body)
                    ? new Dictionary<string, object>(StringComparer.Ordinal)
                    : MiniJson.ParseObject(body);

                if (method == "POST" && path == "/env/attach_live")
                {
                    int maxRounds = MiniJson.GetInt(payload, "max_rounds", 50);
                    return HandleAttachLive(maxRounds, out statusCode);
                }
                if (method == "POST" && path == "/env/fork")
                {
                    string envId = MiniJson.GetString(payload, "env_id", "");
                    return HandleFork(envId, out statusCode);
                }
                if (method == "POST" && path == "/env/reset")
                {
                    string envId = MiniJson.GetString(payload, "env_id", "");
                    return HandleReset(envId, out statusCode);
                }
                if (method == "POST" && path == "/env/step")
                {
                    return HandleStep(payload, out statusCode);
                }
                if (method == "POST" && path == "/env/close")
                {
                    string envId = MiniJson.GetString(payload, "env_id", "");
                    return HandleClose(envId, out statusCode);
                }

                statusCode = 404;
                return "{\"ok\":false,\"error\":\"not_found\"}";
            }
            catch (FormatException fex)
            {
                statusCode = 400;
                return "{\"ok\":false,\"error\":\"invalid_json:" + MiniJson.EscapeString(fex.Message) + "\"}";
            }
            catch (Exception ex)
            {
                Exception rootEx = ex;
                while (rootEx is System.Reflection.TargetInvocationException && rootEx.InnerException != null)
                {
                    rootEx = rootEx.InnerException;
                }
                statusCode = 500;
                return "{\"ok\":false,\"error\":\"" + MiniJson.EscapeString(rootEx.GetType().Name + ": " + rootEx.Message) + "\"}";
            }
        }

        private static string BuildHealthJson()
        {
            bool liveReady = HasLiveCombatSafe();
            return string.Format(
                "{{\"ok\":true,\"version\":\"5.105\",\"port\":{0},\"active_envs\":{1},\"live_attached_ready\":{2},\"uptime_ms\":{3}}}",
                Port,
                ActiveEnvCount,
                liveReady ? "true" : "false",
                _uptime.ElapsedMilliseconds);
        }

        private static bool HasLiveCombatSafe()
        {
            if (LiveEnvFactoryOverride != null) return true;
            try
            {
                return TryCheckLiveCombatInternal();
            }
            catch
            {
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryCheckLiveCombatInternal()
        {
            var cm = MegaCrit.Sts2.Core.Combat.CombatManager.Instance;
            if (cm == null || !cm.IsInProgress || cm.IsOverOrEnding) return false;
            var cs = cm.DebugOnlyGetState();
            if (cs == null || cs.Players == null || cs.Players.Count == 0) return false;
            if (cs.RoundNumber <= 1)
            {
                if (cm.IsStarting || cm.PlayerActionsDisabled) return false;
                for (int i = 0; i < cs.Players.Count; i++)
                {
                    var p = cs.Players[i];
                    if (p == null || p.Creature == null || !p.Creature.IsAlive) continue;
                    var pcs = p.PlayerCombatState;
                    if (pcs == null || pcs.Hand == null || pcs.Hand.Cards.Count == 0 || pcs.Energy <= 0)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private static bool TryCheckLiveCombatInternalSafe()
        {
            try { return TryCheckLiveCombatInternal(); }
            catch { return false; }
        }

        private static string HandleAttachLive(int maxRounds, out int statusCode)
        {
            DualCombatEnv env;
            if (LiveEnvFactoryOverride != null)
            {
                env = (DualCombatEnv)EnqueueMainThread(new Func<object>(delegate
                {
                    return LiveEnvFactoryOverride();
                }), 5000);
            }
            else
            {
                if (!TryCheckLiveCombatInternalSafe())
                {
                    statusCode = 409;
                    return "{\"ok\":false,\"error\":\"no_live_combat\"}";
                }
                env = (DualCombatEnv)EnqueueMainThread(new Func<object>(delegate
                {
                    return TryAttachLiveCombatInternal(maxRounds);
                }), 5000);
            }

            if (env == null)
            {
                statusCode = 409;
                return "{\"ok\":false,\"error\":\"no_live_combat\"}";
            }

            string envId = RegisterEnv(env, null);
            statusCode = 200;
            return BuildEnvPayloadJson(true, envId, null, env, null, false, 0, 0, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static DualCombatEnv TryAttachLiveCombatInternal(int maxRounds)
        {
            if (!TryCheckLiveCombatInternal()) return null;
            var cm = MegaCrit.Sts2.Core.Combat.CombatManager.Instance;
            var cs = cm != null ? cm.DebugOnlyGetState() : null;
            if (cs == null) return null;
            return DualCombatEnv.AttachLive(cs, maxRounds);
        }

        private static string HandleFork(string envId, out int statusCode)
        {
            EnvSlot slot = GetEnvSlot(envId);
            if (slot == null)
            {
                statusCode = 404;
                return "{\"ok\":false,\"error\":\"env_not_found\"}";
            }

            DualCombatEnv forked;
            lock (slot.SyncLock)
            {
                forked = slot.Env.Fork();
            }
            string newId = RegisterEnv(forked, envId);
            statusCode = 200;
            return BuildEnvPayloadJson(true, newId, envId, forked, null, false, 0, 0, null);
        }

        private static string HandleReset(string envId, out int statusCode)
        {
            EnvSlot slot = GetEnvSlot(envId);
            if (slot == null)
            {
                statusCode = 404;
                return "{\"ok\":false,\"error\":\"env_not_found\"}";
            }

            lock (slot.SyncLock)
            {
                slot.Env.Reset();
                statusCode = 200;
                return BuildEnvPayloadJson(true, envId, slot.ParentEnvId, slot.Env, null, false, 0, 0, null);
            }
        }

        private static string HandleStep(Dictionary<string, object> payload, out int statusCode)
        {
            string envId = MiniJson.GetString(payload, "env_id", "");
            EnvSlot slot = GetEnvSlot(envId);
            if (slot == null)
            {
                statusCode = 404;
                return "{\"ok\":false,\"error\":\"env_not_found\"}";
            }

            string actionType = MiniJson.GetString(payload, "action_type", "");
            if (string.IsNullOrEmpty(actionType))
            {
                statusCode = 400;
                return "{\"ok\":false,\"error\":\"missing_action_type\"}";
            }

            var action = new DualEnvAction
            {
                Actor = MiniJson.GetInt(payload, "actor", slot.Env.ActiveActor),
                Kind = actionType,
                HandIndex = MiniJson.GetInt(payload, "hand_index", -1),
                PotionSlot = MiniJson.GetInt(payload, "potion_index", MiniJson.GetInt(payload, "potion_slot", -1)),
                TargetEnemyIndex = MiniJson.GetInt(payload, "target_index", MiniJson.GetInt(payload, "target_enemy_index", -1))
            };

            DualEnvStepResult stepRes;
            int enemyDmgDelta = 0;
            int playerDmgTakenDelta = 0;
            bool rolloverExecuted = false;
            lock (slot.SyncLock)
            {
                DualEnvStateSnapshot before = slot.Env.GetSnapshot();
                stepRes = slot.Env.Step(action);
                DualEnvStateSnapshot after = slot.Env.GetSnapshot();
                if (stepRes != null && stepRes.Ok)
                {
                    rolloverExecuted = (after.RoundNumber != before.RoundNumber);
                    int beforeEnemyHp = SumEnemyHp(before);
                    int afterEnemyHp = SumEnemyHp(after);
                    if (beforeEnemyHp > afterEnemyHp) enemyDmgDelta = beforeEnemyHp - afterEnemyHp;
                    int beforePlayerHp = SumPlayerHp(before);
                    int afterPlayerHp = SumPlayerHp(after);
                    if (beforePlayerHp > afterPlayerHp) playerDmgTakenDelta = beforePlayerHp - afterPlayerHp;
                }
                statusCode = (stepRes != null && stepRes.Ok) ? 200 : 400;
                if (statusCode != 200)
                {
                    LogErr("[SimWorker] /env/step 400: " + (stepRes != null ? stepRes.Error : "null_step_result"));
                }
                return BuildEnvPayloadJson(
                    stepRes != null && stepRes.Ok,
                    envId,
                    slot.ParentEnvId,
                    slot.Env,
                    stepRes,
                    rolloverExecuted,
                    enemyDmgDelta,
                    playerDmgTakenDelta,
                    stepRes != null ? stepRes.Error : "step_failed");
            }
        }

        private static string HandleClose(string envId, out int statusCode)
        {
            if (string.IsNullOrEmpty(envId))
            {
                statusCode = 400;
                return "{\"ok\":false,\"error\":\"missing_env_id\"}";
            }
            bool removed;
            lock (_envsLock)
            {
                removed = _envs.Remove(envId);
            }
            if (!removed)
            {
                statusCode = 404;
                return "{\"ok\":false,\"error\":\"env_not_found\"}";
            }
            statusCode = 200;
            return "{\"ok\":true,\"closed\":\"" + MiniJson.EscapeString(envId) + "\"}";
        }

        private static string RegisterEnv(DualCombatEnv env, string parentEnvId)
        {
            int seq = Interlocked.Increment(ref _envSeq);
            string id = "env_" + seq;
            var slot = new EnvSlot
            {
                EnvId = id,
                ParentEnvId = parentEnvId,
                Env = env
            };
            lock (_envsLock)
            {
                _envs[id] = slot;
            }
            return id;
        }

        private static EnvSlot GetEnvSlot(string envId)
        {
            if (string.IsNullOrEmpty(envId)) return null;
            lock (_envsLock)
            {
                EnvSlot slot;
                if (_envs.TryGetValue(envId, out slot)) return slot;
                return null;
            }
        }

        private static int SumEnemyHp(DualEnvStateSnapshot s)
        {
            if (s == null || s.Enemies == null) return 0;
            int sum = 0;
            for (int i = 0; i < s.Enemies.Count; i++)
            {
                if (s.Enemies[i].Hp > 0) sum += s.Enemies[i].Hp;
            }
            return sum;
        }

        private static int SumPlayerHp(DualEnvStateSnapshot s)
        {
            if (s == null || s.Players == null) return 0;
            int sum = 0;
            for (int i = 0; i < s.Players.Count; i++)
            {
                if (s.Players[i].Hp > 0) sum += s.Players[i].Hp;
            }
            return sum;
        }

        private static string BuildEnvPayloadJson(
            bool ok,
            string envId,
            string parentEnvId,
            DualCombatEnv env,
            DualEnvStepResult stepRes,
            bool rolloverExecuted,
            int enemyDmgDelta,
            int playerDmgTakenDelta,
            string error)
        {
            var sb = new StringBuilder(1536);
            sb.Append("{");
            sb.Append("\"ok\":").Append(ok ? "true" : "false").Append(",");
            sb.Append("\"env_id\":\"").Append(MiniJson.EscapeString(envId ?? "")).Append("\",");
            if (!string.IsNullOrEmpty(parentEnvId))
                sb.Append("\"parent_env_id\":\"").Append(MiniJson.EscapeString(parentEnvId)).Append("\",");
            if (!string.IsNullOrEmpty(error))
                sb.Append("\"error\":\"").Append(MiniJson.EscapeString(error)).Append("\",");

            sb.Append("\"done\":").Append(env.IsDone ? "true" : "false").Append(",");
            sb.Append("\"terminal_status\":\"").Append(MiniJson.EscapeString(env.TerminalStatus ?? "")).Append("\",");
            sb.Append("\"round_number\":").Append(env.RoundNumber).Append(",");
            sb.Append("\"active_actor\":").Append(env.ActiveActor).Append(",");

            if (stepRes != null)
            {
                bool win = string.Equals(env.TerminalStatus, "Victory", StringComparison.OrdinalIgnoreCase);
                bool loss = string.Equals(env.TerminalStatus, "Defeat", StringComparison.OrdinalIgnoreCase);
                sb.Append("\"step\":{");
                sb.Append("\"accepted\":").Append(stepRes.Ok ? "true" : "false").Append(",");
                sb.Append("\"step_ms\":").Append(stepRes.StepMs.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append(",");
                sb.Append("\"rollover_executed\":").Append(rolloverExecuted ? "true" : "false").Append(",");
                sb.Append("\"reward_signals\":{");
                sb.Append("\"enemy_damage\":").Append(enemyDmgDelta).Append(",");
                sb.Append("\"player_damage_taken\":").Append(playerDmgTakenDelta).Append(",");
                sb.Append("\"terminal_win\":").Append(win ? "true" : "false").Append(",");
                sb.Append("\"terminal_loss\":").Append(loss ? "true" : "false");
                sb.Append("}},");
            }

            sb.Append("\"state\":").Append(env.GetStateJson()).Append(",");
            sb.Append("\"legal_actions\":").Append(env.GetLegalActionsJson());
            sb.Append("}");
            return sb.ToString();
        }

        private static void WriteJsonResponse(NetworkStream stream, int statusCode, string jsonBody)
        {
            byte[] bodyBytes = Encoding.UTF8.GetBytes(jsonBody ?? "{}");
            string statusText = statusCode == 200 ? "OK" : (statusCode == 400 ? "Bad Request" : (statusCode == 404 ? "Not Found" : (statusCode == 409 ? "Conflict" : "Error")));
            string header =
                "HTTP/1.1 " + statusCode + " " + statusText + "\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                "Content-Length: " + bodyBytes.Length + "\r\n" +
                "Connection: close\r\n" +
                "\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.Write(bodyBytes, 0, bodyBytes.Length);
            stream.Flush();
        }

        public static Action<string> LogSink;
        public static Action<string> LogErrSink;

        private static void Log(string msg)
        {
            try
            {
                if (LogSink != null) LogSink(msg);
                else Console.WriteLine(msg);
            }
            catch { }
        }

        private static void LogErr(string msg)
        {
            try
            {
                if (LogErrSink != null) LogErrSink(msg);
                else Console.Error.WriteLine(msg);
            }
            catch { }
        }
    }
}
