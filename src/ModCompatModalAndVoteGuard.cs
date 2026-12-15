using System;
using System.Collections.Generic;
using System.Reflection;
using Godot;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.263 (v1.1.0 Module 2.1):
    /// Universal third-party mod compatibility guard with zero mod-specific hardcoding:
    /// - Channel A (ON by default): generic reflection-based auto-consent for third-party
    ///   multiplayer vote/rollback INetMessages, fully wrapped in try-catch with deduped diagnostics.
    /// - Channel B (autoAdvanceUnknownModModal OFF by default in live human mode):
    ///   strict high-risk node + CN/EN button keyword blacklist; in default mode, only surfaces a
    ///   non-intrusive HUD notice when an unknown blocking modal lingers &gt; 4.5s without blind clicking.
    /// </summary>
    public static class ModCompatModalAndVoteGuard
    {
        public const double ModalStallThresholdSec = 4.5;
        public const double ModalAutoClickCooldownSec = 2.0;
        public const int MaxModalAutoClicks = 3;
        public const double VoteReplyDedupSec = 3.0;
        public const double UiScanIntervalSec = 0.5;

        public static volatile bool VoteAutoConsentEnabled = true;
        public static volatile bool AutoAdvanceUnknownModModal = false;

        private static readonly string[] BlacklistedNodeTypes = new string[]
        {
            "NPauseMenu",
            "NSettingsScreen",
            "NSettingsScreenPopup",
            "NAbandonRunConfirmPopup",
            "NDisconnectConfirmPopup",
            "NErrorPopup",
            "NConfirmModLoadingPopup",
            "NMultiplayerWarningPopup",
            "NMainMenu",
            "NRunHistoryScreen",
            "NCompendiumScreen",
            "AiTeammateUiToggleOverlay",
            "FloatingEndTurnOverlay",
            "P2HandPreviewOverlay"
        };

        private static readonly string[] VanillaManagedScreens = new string[]
        {
            "NCombatRoom",
            "NMapScreen",
            "NRewardsScreen",
            "NTreasureRoom",
            "NMerchantRoom",
            "NRestSiteRoom",
            "NEventRoom",
            "NCardRewardSelectionScreen",
            "NDeckUpgradeSelectScreen",
            "NDeckCardSelectScreen",
            "NChooseACardSelectionScreen",
            "NGameOverScreen"
        };

        private static readonly string[] BlacklistedCnKeywords = new string[]
        {
            "暂停", "设置", "选项", "放弃", "退出", "返回主菜单", "主菜单",
            "保存并退出", "断开", "删除", "清空", "重置", "取消", "关闭",
            "拒绝", "否认", "投降", "踢出", "举报", "覆盖", "重开整局", "重启房间"
        };

        private static readonly string[] BlacklistedEnSubstringKeywords = new string[]
        {
            "pause", "setting", "option", "abandon", "quit", "exit",
            "main menu", "save and quit", "disconnect", "delete", "clear",
            "reset", "cancel", "close", "decline", "reject", "deny",
            "surrender", "kick", "report", "overwrite"
        };

        private static readonly string[] HighRiskNetNameTokens = new string[]
        {
            "Disconnect", "Kick", "Ban", "Abandon", "Quit", "Leave", "Exit", "Surrender", "Delete", "Report"
        };

        private static readonly string[] VoteIncludeNetNameTokens = new string[]
        {
            "Vote", "Consent", "Agree", "Rollback", "Restart", "Rewind", "Confirm", "Ready"
        };

        private static readonly object _sync = new object();
        private static readonly HashSet<string> _loggedThirdPartyMsgTypes = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, double> _voteReplyDedupAt = new Dictionary<string, double>(StringComparer.Ordinal);

        private static ulong _trackedModalId = 0UL;
        private static string _trackedModalType = "";
        private static ulong _lastLoggedUnknownModalId = 0UL;
        private static double _modalVisibleSinceSec = 0.0;
        private static double _lastModalClickAtSec = 0.0;
        private static int _modalClickAttempts = 0;
        private static bool _modalFused = false;
        private static double _lastUiScanAtSec = 0.0;
        private static string _manualTakeoverNoticeText = "";

        public static string ManualTakeoverNoticeText
        {
            get
            {
                lock (_sync)
                {
                    return _manualTakeoverNoticeText ?? "";
                }
            }
        }

        public static int ModalClickAttempts
        {
            get
            {
                lock (_sync)
                {
                    return _modalClickAttempts;
                }
            }
        }

        public static bool IsModalFused
        {
            get
            {
                lock (_sync)
                {
                    return _modalFused;
                }
            }
        }

        public static void ResetAll(string reason)
        {
            lock (_sync)
            {
                _trackedModalId = 0UL;
                _trackedModalType = "";
                _modalVisibleSinceSec = 0.0;
                _lastModalClickAtSec = 0.0;
                _modalClickAttempts = 0;
                _modalFused = false;
                _lastUiScanAtSec = 0.0;
                _manualTakeoverNoticeText = "";
                _voteReplyDedupAt.Clear();
            }
        }

        public static void ResetDiagnosticsForTests()
        {
            lock (_sync)
            {
                _loggedThirdPartyMsgTypes.Clear();
            }
            ResetAll("test-reset");
        }

        // ================================================================
        // Channel A: Universal Third-Party Co-op Vote Auto-Consent
        // ================================================================

        public static bool TryAutoRespondModVoteMessage(
            ulong botId,
            object msg,
            Assembly vanillaAssembly,
            Action<ulong, object> enqueueReply,
            double nowSec,
            out string diagLog)
        {
            diagLog = null;
            if (!VoteAutoConsentEnabled || msg == null) return false;
            try
            {
                Type msgType = msg.GetType();
                if (vanillaAssembly != null && msgType.Assembly == vanillaAssembly)
                {
                    return false;
                }

                string fullName = msgType.FullName ?? msgType.Name;
                diagLog = LogThirdPartyMessageOnce(msgType, fullName);

                if (ContainsAnyToken(msgType.Name, HighRiskNetNameTokens))
                {
                    return false;
                }
                if (!LooksLikeVoteOrConsentMessage(msgType))
                {
                    return false;
                }

                string dedupKey = botId + ":" + fullName;
                lock (_sync)
                {
                    double lastAt;
                    if (_voteReplyDedupAt.TryGetValue(dedupKey, out lastAt) && (nowSec - lastAt) < VoteReplyDedupSec)
                    {
                        return false;
                    }
                    _voteReplyDedupAt[dedupKey] = nowSec;
                }

                object reply = BuildConsentReply(msg, msgType, botId);
                if (reply == null) return false;

                if (enqueueReply != null)
                {
                    enqueueReply(botId, reply);
                }
                return true;
            }
            catch (Exception ex)
            {
                try
                {
                    diagLog = "[AiTeammate][ModCompat] TryAutoRespondModVoteMessage error: " + ex.GetType().Name + ": " + ex.Message;
                    BattleTraceRecorder.SafePrint(diagLog);
                }
                catch { }
                return false;
            }
        }

        private static string LogThirdPartyMessageOnce(Type msgType, string fullName)
        {
            lock (_sync)
            {
                if (!_loggedThirdPartyMsgTypes.Add(fullName)) return null;
            }
            List<string> fieldNames = new List<string>();
            FieldInfo[] fields = msgType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < fields.Length && i < 16; i++)
            {
                fieldNames.Add(fields[i].Name + ":" + fields[i].FieldType.Name);
            }
            List<string> propNames = new List<string>();
            PropertyInfo[] props = msgType.GetProperties(BindingFlags.Instance | BindingFlags.Public);
            for (int i = 0; i < props.Length && i < 16; i++)
            {
                propNames.Add(props[i].Name + ":" + props[i].PropertyType.Name);
            }
            string line = string.Format(
                "[AiTeammate][ModCompat] third-party-net-msg type={0} fields=[{1}] props=[{2}]",
                fullName,
                string.Join(", ", fieldNames.ToArray()),
                string.Join(", ", propNames.ToArray()));
            try { BattleTraceRecorder.SafePrint(line); } catch { }
            return line;
        }

        private static bool LooksLikeVoteOrConsentMessage(Type t)
        {
            if (ContainsAnyToken(t.Name, VoteIncludeNetNameTokens)) return true;
            FieldInfo[] fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < fields.Length; i++)
            {
                if (ContainsAnyToken(fields[i].Name, HighRiskNetNameTokens)) return false;
            }
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i].FieldType == typeof(bool) && ContainsAnyToken(fields[i].Name, VoteIncludeNetNameTokens))
                {
                    return true;
                }
            }
            PropertyInfo[] props = t.GetProperties(BindingFlags.Instance | BindingFlags.Public);
            for (int i = 0; i < props.Length; i++)
            {
                if (props[i].PropertyType == typeof(bool) && ContainsAnyToken(props[i].Name, VoteIncludeNetNameTokens))
                {
                    return true;
                }
            }
            return false;
        }

        private static object BuildConsentReply(object requestMsg, Type reqType, ulong botId)
        {
            Type respType = FindPairedResponseType(reqType);
            object reply = null;
            if (respType != null)
            {
                reply = CreateInstanceSafe(respType);
                if (reply != null)
                {
                    CopySharedFieldsAndProps(requestMsg, reqType, reply, respType);
                }
            }
            if (reply == null)
            {
                // Symmetric/bidirectional message: clone request instance.
                reply = CreateInstanceSafe(reqType);
                if (reply == null) return null;
                CopySharedFieldsAndProps(requestMsg, reqType, reply, reqType);
            }

            if (!ApplyConsentAndSender(reply, reply.GetType(), botId))
            {
                return null;
            }
            return reply;
        }

        private static Type FindPairedResponseType(Type reqType)
        {
            string name = reqType.Name;
            List<string> candidateNames = new List<string>();
            if (name.IndexOf("Request", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                candidateNames.Add(ReplaceIgnoreCase(name, "Request", "Response"));
                candidateNames.Add(ReplaceIgnoreCase(name, "Request", "Reply"));
                candidateNames.Add(ReplaceIgnoreCase(name, "Request", "Ack"));
                candidateNames.Add(ReplaceIgnoreCase(name, "Request", "Agree"));
            }
            else if (name.EndsWith("Message", StringComparison.OrdinalIgnoreCase))
            {
                string stem = name.Substring(0, name.Length - "Message".Length);
                candidateNames.Add(stem + "ResponseMessage");
                candidateNames.Add(stem + "ReplyMessage");
                candidateNames.Add(stem + "AgreeMessage");
            }
            if (candidateNames.Count == 0) return null;

            Type[] types;
            try { types = reqType.Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
            catch { return null; }

            if (types == null) return null;
            for (int c = 0; c < candidateNames.Count; c++)
            {
                for (int i = 0; i < types.Length; i++)
                {
                    Type t = types[i];
                    if (t == null || t.IsAbstract || t.IsInterface) continue;
                    if (string.Equals(t.Name, candidateNames[c], StringComparison.OrdinalIgnoreCase))
                    {
                        return t;
                    }
                }
            }
            return null;
        }

        private static string ReplaceIgnoreCase(string input, string target, string replacement)
        {
            int idx = input.IndexOf(target, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return input;
            return input.Substring(0, idx) + replacement + input.Substring(idx + target.Length);
        }

        private static object CreateInstanceSafe(Type t)
        {
            try
            {
                return Activator.CreateInstance(t, true);
            }
            catch { }
            try
            {
                ConstructorInfo ctor = t.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (ctor != null) return ctor.Invoke(null);
            }
            catch { }
            return null;
        }

        private static void CopySharedFieldsAndProps(object src, Type srcType, object dst, Type dstType)
        {
            FieldInfo[] sFields = srcType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < sFields.Length; i++)
            {
                FieldInfo sf = sFields[i];
                FieldInfo df = dstType.GetField(sf.Name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (df != null && !df.IsInitOnly && df.FieldType.IsAssignableFrom(sf.FieldType))
                {
                    try { df.SetValue(dst, sf.GetValue(src)); } catch { }
                }
            }
            PropertyInfo[] sProps = srcType.GetProperties(BindingFlags.Instance | BindingFlags.Public);
            for (int i = 0; i < sProps.Length; i++)
            {
                PropertyInfo sp = sProps[i];
                if (!sp.CanRead || sp.GetIndexParameters().Length > 0) continue;
                PropertyInfo dp = dstType.GetProperty(sp.Name, BindingFlags.Instance | BindingFlags.Public);
                if (dp != null && dp.CanWrite && dp.PropertyType.IsAssignableFrom(sp.PropertyType))
                {
                    try { dp.SetValue(dst, sp.GetValue(src, null), null); } catch { }
                }
            }
        }

        private static bool ApplyConsentAndSender(object reply, Type t, ulong botId)
        {
            bool wroteAny = false;
            FieldInfo[] fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo f = fields[i];
                if (f.IsInitOnly) continue;
                string n = f.Name.ToLowerInvariant();
                if (f.FieldType == typeof(bool))
                {
                    if (IsConsentBoolName(n))
                    {
                        f.SetValue(reply, true);
                        wroteAny = true;
                    }
                    else if (IsRejectBoolName(n))
                    {
                        f.SetValue(reply, false);
                    }
                }
                else if (IsSenderIdMemberName(n))
                {
                    if (SetNumericIdValue(f.FieldType, delegate(object v) { f.SetValue(reply, v); }, botId))
                    {
                        wroteAny = true;
                    }
                }
            }

            PropertyInfo[] props = t.GetProperties(BindingFlags.Instance | BindingFlags.Public);
            for (int i = 0; i < props.Length; i++)
            {
                PropertyInfo p = props[i];
                if (!p.CanWrite || p.GetIndexParameters().Length > 0) continue;
                string n = p.Name.ToLowerInvariant();
                if (p.PropertyType == typeof(bool))
                {
                    if (IsConsentBoolName(n))
                    {
                        p.SetValue(reply, true, null);
                        wroteAny = true;
                    }
                    else if (IsRejectBoolName(n))
                    {
                        p.SetValue(reply, false, null);
                    }
                }
                else if (IsSenderIdMemberName(n))
                {
                    if (SetNumericIdValue(p.PropertyType, delegate(object v) { p.SetValue(reply, v, null); }, botId))
                    {
                        wroteAny = true;
                    }
                }
            }
            return wroteAny;
        }

        private static bool IsConsentBoolName(string lowerName)
        {
            return !IsRejectBoolName(lowerName) && (
                lowerName.Contains("agree") || lowerName.Contains("accept") ||
                lowerName.Contains("approv") || lowerName.Contains("confirm") ||
                lowerName.Contains("consent") || lowerName.Contains("ready") ||
                lowerName.Contains("yes") || lowerName == "ok" || lowerName == "vote");
        }

        private static bool IsRejectBoolName(string lowerName)
        {
            return lowerName.Contains("cancel") || lowerName.Contains("reject") ||
                lowerName.Contains("decline") || lowerName.Contains("deny") ||
                lowerName.Contains("abort");
        }

        private static bool IsSenderIdMemberName(string lowerName)
        {
            return lowerName.Contains("playerid") || lowerName.Contains("senderid") ||
                lowerName.Contains("netid") || lowerName.Contains("peerid") ||
                lowerName.Contains("clientid") || lowerName.Contains("voterid");
        }

        private static bool SetNumericIdValue(Type targetType, Action<object> setter, ulong botId)
        {
            try
            {
                if (targetType == typeof(ulong)) { setter(botId); return true; }
                else if (targetType == typeof(long)) { setter((long)botId); return true; }
                else if (targetType == typeof(uint)) { setter((uint)botId); return true; }
                else if (targetType == typeof(int)) { setter((int)botId); return true; }
            }
            catch { }
            return false;
        }

        private static bool ContainsAnyToken(string s, string[] tokens)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (s.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        // ================================================================
        // Channel B: Unknown Custom Modal UI Guard & Anti-Misclick Blacklist
        // ================================================================

        public static bool IsNodeTypeBlacklisted(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return false;
            for (int i = 0; i < BlacklistedNodeTypes.Length; i++)
            {
                if (typeName.IndexOf(BlacklistedNodeTypes[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        public static bool IsVanillaManagedScreen(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return false;
            for (int i = 0; i < VanillaManagedScreens.Length; i++)
            {
                if (typeName.IndexOf(VanillaManagedScreens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        public static bool IsButtonBlacklisted(string nodeName, string text, string tooltip)
        {
            string combined = ((nodeName ?? "") + " " + (text ?? "") + " " + (tooltip ?? "")).Trim();
            if (string.IsNullOrEmpty(combined)) return false;

            for (int i = 0; i < BlacklistedCnKeywords.Length; i++)
            {
                if (combined.IndexOf(BlacklistedCnKeywords[i], StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }

            string lower = combined.ToLowerInvariant();
            for (int i = 0; i < BlacklistedEnSubstringKeywords.Length; i++)
            {
                if (lower.IndexOf(BlacklistedEnSubstringKeywords[i], StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }

            // Short ambiguous tokens ("no", "back") require token boundaries so "Normal"/"Rollback" stay safe.
            if (ContainsStandaloneWord(lower, "no") || ContainsStandaloneWord(lower, "back"))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(nodeName))
            {
                string nn = nodeName.ToLowerInvariant();
                if (nn.Contains("backbutton") || nn.Contains("nobutton") || nn == "no" || nn == "back")
                {
                    return true;
                }
            }
            return false;
        }

        private static bool ContainsStandaloneWord(string lowerText, string word)
        {
            int idx = 0;
            while ((idx = lowerText.IndexOf(word, idx, StringComparison.Ordinal)) >= 0)
            {
                bool leftOk = (idx == 0) || !char.IsLetterOrDigit(lowerText[idx - 1]);
                int end = idx + word.Length;
                bool rightOk = (end >= lowerText.Length) || !char.IsLetterOrDigit(lowerText[end]);
                if (leftOk && rightOk) return true;
                idx = end;
            }
            return false;
        }

        public static bool EvaluateModalTick(
            ulong modalId,
            string modalTypeName,
            bool hasSafeButton,
            bool autoAdvanceEnabled,
            double nowSec,
            out bool shouldClickSafeButton,
            out string noticeText)
        {
            shouldClickSafeButton = false;
            noticeText = "";

            lock (_sync)
            {
                if (modalId == 0UL || string.IsNullOrEmpty(modalTypeName)
                    || IsNodeTypeBlacklisted(modalTypeName)
                    || IsVanillaManagedScreen(modalTypeName))
                {
                    _trackedModalId = 0UL;
                    _trackedModalType = "";
                    _modalVisibleSinceSec = 0.0;
                    _modalClickAttempts = 0;
                    _modalFused = false;
                    _manualTakeoverNoticeText = "";
                    return false;
                }

                if (_trackedModalId != modalId)
                {
                    _trackedModalId = modalId;
                    _trackedModalType = modalTypeName;
                    _modalVisibleSinceSec = nowSec;
                    _lastModalClickAtSec = 0.0;
                    _modalClickAttempts = 0;
                    _modalFused = false;
                    _manualTakeoverNoticeText = "";
                    return false;
                }

                if ((nowSec - _modalVisibleSinceSec) < ModalStallThresholdSec)
                {
                    return false;
                }

                if (!autoAdvanceEnabled)
                {
                    _manualTakeoverNoticeText = "检测到未知 Mod 弹窗，请手动操作";
                    noticeText = _manualTakeoverNoticeText;
                    return false;
                }

                if (_modalFused || !hasSafeButton || _modalClickAttempts >= MaxModalAutoClicks)
                {
                    _modalFused = true;
                    _manualTakeoverNoticeText = "检测到未知 Mod 弹窗，AI 已暂停，请手动点选";
                    noticeText = _manualTakeoverNoticeText;
                    return false;
                }

                if ((nowSec - _lastModalClickAtSec) >= ModalAutoClickCooldownSec)
                {
                    _lastModalClickAtSec = nowSec;
                    _modalClickAttempts++;
                    shouldClickSafeButton = true;
                    return true;
                }
                return false;
            }
        }

        public static bool ShouldLogUnknownModalDetailOnce(ulong modalId)
        {
            lock (_sync)
            {
                if (modalId == 0UL)
                {
                    _lastLoggedUnknownModalId = 0UL;
                    return false;
                }
                if (_lastLoggedUnknownModalId == modalId)
                {
                    return false;
                }
                _lastLoggedUnknownModalId = modalId;
                return true;
            }
        }

        public static double GetEffectiveUiScanIntervalSec()
        {
            if (!HeadlessClimbRuntime.IsHeadlessActive && BattleTraceRecorder.IsMobilePlatform())
            {
                return 1.8;
            }
            return UiScanIntervalSec;
        }

        public static void TickObserveUi(double nowSec)
        {
            double effectiveInterval = GetEffectiveUiScanIntervalSec();
            lock (_sync)
            {
                if ((nowSec - _lastUiScanAtSec) < effectiveInterval) return;
                _lastUiScanAtSec = nowSec;
            }

            try
            {
                Control modal = FindTopUnknownBlockingControl();
                if (modal == null || !GodotObject.IsInstanceValid(modal) || !modal.Visible)
                {
                    ShouldLogUnknownModalDetailOnce(0UL);
                    bool dummyClick;
                    string dummyNotice;
                    EvaluateModalTick(0UL, "", false, AutoAdvanceUnknownModModal, nowSec, out dummyClick, out dummyNotice);
                    return;
                }

                Button safeBtn = FindFirstSafeVisibleButton(modal);
                ulong modalId = modal.GetInstanceId();
                if (ShouldLogUnknownModalDetailOnce(modalId))
                {
                    string modalTypeFull = modal.GetType().FullName ?? modal.GetType().Name;
                    string modalPath = "<no-path>";
                    try { modalPath = modal.GetPath().ToString(); } catch { }
                    Vector2 sz = modal.Size;
                    string safeBtnPath = "<none>";
                    if (safeBtn != null && GodotObject.IsInstanceValid(safeBtn))
                    {
                        try { safeBtnPath = safeBtn.GetPath().ToString(); } catch { safeBtnPath = safeBtn.Name.ToString(); }
                    }
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][ModCompat] unknown-modal-detail id={0} type={1} path={2} size={3:F0}x{4:F0} safeBtnPath={5}",
                        modalId, modalTypeFull, modalPath, sz.X, sz.Y, safeBtnPath));
                }

                bool shouldClick;
                string notice;
                EvaluateModalTick(
                    modalId,
                    modal.GetType().Name,
                    safeBtn != null,
                    AutoAdvanceUnknownModModal,
                    nowSec,
                    out shouldClick,
                    out notice);

                if (shouldClick && safeBtn != null && GodotObject.IsInstanceValid(safeBtn))
                {
                    try
                    {
                        safeBtn.EmitSignal("pressed");
                        BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][ModCompat] auto-advanced unknown modal={0} btn={1} attempt={2}",
                            modal.GetType().Name, safeBtn.Text ?? safeBtn.Name.ToString(), ModalClickAttempts));
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static Control FindTopUnknownBlockingControl()
        {
            SceneTree tree = Engine.GetMainLoop() as SceneTree;
            if (tree == null || tree.Root == null) return null;

            Viewport root = tree.Root;
            Vector2 vpSize = root.GetVisibleRect().Size;
            float minW = vpSize.X > 100f ? vpSize.X * 0.25f : 240f;
            float minH = vpSize.Y > 100f ? vpSize.Y * 0.20f : 160f;

            // Check root-level children and NModalContainer / NOverlayStack descendants (reverse order = topmost first)
            Control candidate = ScanSubtreeTopBlocking(root, minW, minH, 0);
            return candidate;
        }

        private static Control ScanSubtreeTopBlocking(Node node, float minW, float minH, int depth)
        {
            if (node == null || !GodotObject.IsInstanceValid(node) || depth > 5) return null;
            string tName = node.GetType().Name;
            if (IsNodeTypeBlacklisted(tName)) return null;

            int count = node.GetChildCount();
            for (int i = count - 1; i >= 0; i--)
            {
                Node child = node.GetChild(i);
                Control found = ScanSubtreeTopBlocking(child, minW, minH, depth + 1);
                if (found != null) return found;
            }

            Control ctrl = node as Control;
            if (ctrl != null && ctrl.Visible && ctrl.MouseFilter == Control.MouseFilterEnum.Stop)
            {
                if (!IsNodeTypeBlacklisted(tName) && !IsVanillaManagedScreen(tName))
                {
                    Vector2 sz = ctrl.Size;
                    if (sz.X >= minW && sz.Y >= minH && HasAnyVisibleButton(ctrl, 0))
                    {
                        return ctrl;
                    }
                }
            }
            return null;
        }

        private static bool HasAnyVisibleButton(Node node, int depth)
        {
            if (node == null || depth > 6) return false;
            Button btn = node as Button;
            if (btn != null && btn.Visible && !btn.Disabled) return true;
            int count = node.GetChildCount();
            for (int i = 0; i < count; i++)
            {
                if (HasAnyVisibleButton(node.GetChild(i), depth + 1)) return true;
            }
            return false;
        }

        private static Button FindFirstSafeVisibleButton(Node root)
        {
            if (root == null || !GodotObject.IsInstanceValid(root)) return null;
            return FindSafeButtonRecursive(root, 0);
        }

        private static Button FindSafeButtonRecursive(Node node, int depth)
        {
            if (node == null || !GodotObject.IsInstanceValid(node) || depth > 7) return null;
            string tName = node.GetType().Name;
            if (IsNodeTypeBlacklisted(tName)) return null;

            Button btn = node as Button;
            if (btn != null && btn.Visible && !btn.Disabled)
            {
                string nName = btn.Name.ToString();
                if (!IsButtonBlacklisted(nName, btn.Text, btn.TooltipText))
                {
                    return btn;
                }
            }

            int count = node.GetChildCount();
            for (int i = 0; i < count; i++)
            {
                Button found = FindSafeButtonRecursive(node.GetChild(i), depth + 1);
                if (found != null) return found;
            }
            return null;
        }
    }
}
