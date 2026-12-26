// Directive v1.6.1-PR2-BotCustomNames:
// Custom display names for up to 3 AI teammates (Hybrid Multiplayer + LocalDuo).
// Strict C# 5 compatible; zero hot-path reflection; zero protocol intrusion for unmodded clients.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;

namespace AiTeammate
{
    /// <summary>
    /// Thread-safe store, sanitizer, slot resolver, and JSON serializer/parser for AI teammate custom names.
    /// Pure C# 5 logic, 100% unit-testable without Godot native runtime.
    /// </summary>
    public static class BotCustomNameStore
    {
        public const int MaxSlots = 3;
        public const int MaxNameLength = 24;

        private static readonly object _lock = new object();
        private static readonly string[] _customNames = new string[MaxSlots] { "", "", "" };
        private static bool _testLocalDuoActiveOverride = false;

        internal static void SetTestLocalDuoActiveForUnitTests(bool active)
        {
            lock (_lock)
            {
                _testLocalDuoActiveOverride = active;
            }
        }

        public static void ResetAllForTests()
        {
            lock (_lock)
            {
                for (int i = 0; i < MaxSlots; i++)
                {
                    _customNames[i] = "";
                }
                _testLocalDuoActiveOverride = false;
            }
        }

        /// <summary>
        /// Sanitizes a user-provided bot name:
        /// - null / whitespace-only -> ""
        /// - strips \r, \n, \t and all control characters (char.IsControl)
        /// - trims leading/trailing whitespace
        /// - truncates to MaxNameLength (24) characters
        /// </summary>
        public static string SanitizeName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            StringBuilder sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == '\r' || c == '\n' || c == '\t' || char.IsControl(c))
                {
                    continue;
                }
                sb.Append(c);
            }
            string trimmed = sb.ToString().Trim();
            if (trimmed.Length == 0) return "";
            if (trimmed.Length > MaxNameLength)
            {
                trimmed = trimmed.Substring(0, MaxNameLength).TrimEnd();
            }
            return trimmed;
        }

        public static string GetCustomName(int slotIndex)
        {
            if (slotIndex < 1 || slotIndex > MaxSlots) return "";
            lock (_lock)
            {
                return _customNames[slotIndex - 1] ?? "";
            }
        }

        public static bool SetCustomName(int slotIndex, string rawName)
        {
            if (slotIndex < 1 || slotIndex > MaxSlots) return false;
            string cleaned = SanitizeName(rawName);
            lock (_lock)
            {
                _customNames[slotIndex - 1] = cleaned;
            }
            return true;
        }

        public static string[] GetAllCustomNamesCopy()
        {
            lock (_lock)
            {
                string[] copy = new string[MaxSlots];
                for (int i = 0; i < MaxSlots; i++)
                {
                    copy[i] = _customNames[i] ?? "";
                }
                return copy;
            }
        }

        public static void SetAllCustomNames(IList<string> names)
        {
            lock (_lock)
            {
                for (int i = 0; i < MaxSlots; i++)
                {
                    string raw = (names != null && i < names.Count) ? names[i] : "";
                    _customNames[i] = SanitizeName(raw);
                }
            }
        }

        /// <summary>
        /// O(1), zero-allocation slot resolution. Never matches vanilla 1P, real human peers, or 0UL.
        /// </summary>
        public static bool TryResolveBotSlot(ulong playerId, out int slotIndex)
        {
            slotIndex = 0;
            if (playerId == 0UL) return false;

            if (HybridRoomRoster.IsVirtualBotReservedRange(playerId) || HybridRoomRoster.IsRegisteredVirtualBot(playerId))
            {
                int slot = HybridRoomRoster.GetBotSlotNumber(playerId);
                if (slot >= 1 && slot <= MaxSlots)
                {
                    slotIndex = slot;
                    return true;
                }
            }

            bool localDuoActive;
            lock (_lock)
            {
                localDuoActive = _testLocalDuoActiveOverride;
            }
            if (!localDuoActive)
            {
                localDuoActive = LocalDuoHost.IsLocalDuoHostActive;
            }

            if (localDuoActive)
            {
                if (playerId >= 2UL && playerId <= 4UL)
                {
                    slotIndex = (int)(playerId - 1UL);
                    return true;
                }
                if (playerId == 1000UL)
                {
                    slotIndex = 1;
                    return true;
                }
                if (playerId == 2000UL)
                {
                    slotIndex = 2;
                    return true;
                }
                if (playerId == 3000UL)
                {
                    slotIndex = 3;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Resolves display name for managed AI bots.
        /// Returns false for non-bot players (zero intrusion on 1P / pure human multiplayer / clients).
        /// Returns custom name if configured, otherwise friendly default "AI #N".
        /// </summary>
        public static bool TryResolveDisplayName(ulong playerId, out string displayName)
        {
            displayName = null;
            int slotIndex;
            if (!TryResolveBotSlot(playerId, out slotIndex))
            {
                return false;
            }
            string custom = GetCustomName(slotIndex);
            if (!string.IsNullOrEmpty(custom))
            {
                displayName = custom;
                return true;
            }
            displayName = string.Format("AI #{0}", slotIndex);
            return true;
        }

        public static string EscapeJsonString(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            StringBuilder sb = new StringBuilder(value.Length + 8);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            return sb.ToString();
        }

        public static string SerializeCustomNamesJsonArray(IList<string> names = null)
        {
            string[] arr = names != null ? new string[MaxSlots] : GetAllCustomNamesCopy();
            if (names != null)
            {
                for (int i = 0; i < MaxSlots; i++)
                {
                    arr[i] = SanitizeName(i < names.Count ? names[i] : "");
                }
            }
            StringBuilder sb = new StringBuilder(64);
            sb.Append('[');
            for (int i = 0; i < MaxSlots; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append('"');
                sb.Append(EscapeJsonString(arr[i]));
                sb.Append('"');
            }
            sb.Append(']');
            return sb.ToString();
        }

        /// <summary>
        /// Parses "botCustomNames": ["...", "...", "..."] from settings JSON without external JSON libraries.
        /// Backward-compatible: missing key or malformed content cleanly returns ["", "", ""].
        /// </summary>
        public static string[] ParseCustomNamesFromSettingsJson(string json)
        {
            string[] result = new string[MaxSlots] { "", "", "" };
            if (string.IsNullOrEmpty(json)) return result;

            int keyIdx = FindJsonPropertyKey(json, "botCustomNames");
            if (keyIdx < 0) return result;

            int pos = keyIdx;
            int len = json.Length;
            while (pos < len && json[pos] != ':') pos++;
            if (pos >= len) return result;
            pos++; // skip ':'
            while (pos < len && char.IsWhiteSpace(json[pos])) pos++;
            if (pos >= len || json[pos] != '[') return result;
            pos++; // skip '['

            int slot = 0;
            while (pos < len && slot < MaxSlots)
            {
                while (pos < len && char.IsWhiteSpace(json[pos])) pos++;
                if (pos >= len || json[pos] == ']') break;

                if (json[pos] == '"')
                {
                    string parsed;
                    if (!TryReadJsonString(json, ref pos, out parsed))
                    {
                        break;
                    }
                    result[slot] = SanitizeName(parsed);
                    slot++;
                }
                else if (pos + 4 <= len && string.Compare(json, pos, "null", 0, 4, StringComparison.Ordinal) == 0)
                {
                    result[slot] = "";
                    slot++;
                    pos += 4;
                }
                else
                {
                    break;
                }

                while (pos < len && char.IsWhiteSpace(json[pos])) pos++;
                if (pos < len && json[pos] == ',')
                {
                    pos++;
                }
                else if (pos < len && json[pos] == ']')
                {
                    break;
                }
            }

            return result;
        }

        private static int FindJsonPropertyKey(string json, string key)
        {
            int len = json.Length;
            int pos = 0;
            while (pos < len)
            {
                char c = json[pos];
                if (c == '"')
                {
                    int tokenStart = pos;
                    string strVal;
                    if (!TryReadJsonString(json, ref pos, out strVal))
                    {
                        return -1;
                    }
                    int look = pos;
                    while (look < len && char.IsWhiteSpace(json[look])) look++;
                    if (look < len && json[look] == ':' && string.Equals(strVal, key, StringComparison.Ordinal))
                    {
                        return look;
                    }
                    if (pos <= tokenStart) pos = tokenStart + 1;
                }
                else
                {
                    pos++;
                }
            }
            return -1;
        }

        private static bool TryReadJsonString(string json, ref int pos, out string value)
        {
            value = "";
            int len = json.Length;
            if (pos >= len || json[pos] != '"') return false;
            pos++; // skip opening '"'
            StringBuilder sb = new StringBuilder();
            while (pos < len)
            {
                char c = json[pos++];
                if (c == '"')
                {
                    value = sb.ToString();
                    return true;
                }
                if (c == '\\')
                {
                    if (pos >= len) return false;
                    char esc = json[pos++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (pos + 4 <= len)
                            {
                                string hex = json.Substring(pos, 4);
                                int codePoint;
                                if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out codePoint))
                                {
                                    sb.Append((char)codePoint);
                                    pos += 4;
                                    break;
                                }
                            }
                            return false;
                        default:
                            sb.Append(esc);
                            break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Harmony hooks on concrete platform name strategies (NOT PlatformUtil.GetPlayerName, which is 13B and JIT-inlined).
    /// </summary>
    public static class BotCustomNamePatches
    {
        private static bool _installed = false;

        public static void InstallPatches(Harmony harmony)
        {
            if (_installed || harmony == null) return;
            _installed = true;
            try
            {
                HarmonyMethod postfix = new HarmonyMethod(typeof(BotCustomNamePatches), "GetPlayerNamePostfix");
                PatchStrategy(harmony, "MegaCrit.Sts2.Core.Platform.Steam.SteamPlatformUtilStrategy", postfix);
                PatchStrategy(harmony, "MegaCrit.Sts2.Core.Platform.Null.NullPlatformUtilStrategy", postfix);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][BotName] InstallPatches error: " + ex.Message);
            }
        }

        private static void PatchStrategy(Harmony harmony, string fullTypeName, HarmonyMethod postfix)
        {
            Type strategyType = AccessTools.TypeByName(fullTypeName);
            if (strategyType == null)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][BotName] Strategy type not found: " + fullTypeName);
                return;
            }
            MethodInfo mGetPlayerName = AccessTools.Method(strategyType, "GetPlayerName", new Type[] { typeof(ulong) });
            if (mGetPlayerName == null)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][BotName] GetPlayerName(ulong) not found on " + fullTypeName);
                return;
            }
            harmony.Patch(mGetPlayerName, null, postfix);
            BattleTraceRecorder.SafePrint("[AiTeammate][BotName] Patched " + fullTypeName + ".GetPlayerName(ulong)");
        }

        public static void GetPlayerNamePostfix(ulong __0, ref string __result)
        {
            try
            {
                string customName;
                if (BotCustomNameStore.TryResolveDisplayName(__0, out customName))
                {
                    __result = customName;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][BotName] GetPlayerNamePostfix error: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Refreshes one-shot cached UI nameplates (NRemoteLobbyPlayer._nameplateLabel and
    /// NMultiplayerPlayerState._nameplateLabel) immediately after a bot name is edited.
    /// Uses static cached FieldInfo / MethodInfo only (zero hot-path reflection).
    /// </summary>
    public static class BotNameplateRefresher
    {
        private static readonly FieldInfo _fRemoteLobbyPlayerId = AccessTools.Field(typeof(NRemoteLobbyPlayer), "_playerId");
        private static readonly FieldInfo _fRemoteLobbyNameplate = AccessTools.Field(typeof(NRemoteLobbyPlayer), "_nameplateLabel");
        private static readonly FieldInfo _fMpStatePlayer = AccessTools.Field(typeof(NMultiplayerPlayerState), "<Player>k__BackingField");
        private static readonly FieldInfo _fMpStateNameplate = AccessTools.Field(typeof(NMultiplayerPlayerState), "_nameplateLabel");
        private static readonly Type _megaLabelType = AccessTools.TypeByName("MegaCrit.Sts2.addons.mega_text.MegaLabel");
        private static readonly MethodInfo _mMegaLabelSetTextAutoSize = _megaLabelType != null
            ? AccessTools.Method(_megaLabelType, "SetTextAutoSize", new Type[] { typeof(string) })
            : null;

        public static void CommitCustomNameAndRefresh(int slotIndex, string rawName, string source)
        {
            if (!BotCustomNameStore.SetCustomName(slotIndex, rawName)) return;
            FlowCoordinator.SaveSettings(source ?? "bot-custom-name");
            RefreshAllVisibleNameplates();
        }

        public static int RefreshAllVisibleNameplates()
        {
            if (!LocalDuoHost.IsGodotNativeLoaded()) return 0;
            int updated = 0;
            try
            {
                SceneTree tree = Engine.GetMainLoop() as SceneTree;
                if (tree == null || tree.Root == null || !GodotObject.IsInstanceValid(tree.Root)) return 0;

                Stack<Node> stack = new Stack<Node>(128);
                stack.Push(tree.Root);
                while (stack.Count > 0)
                {
                    Node node = stack.Pop();
                    if (node == null || !GodotObject.IsInstanceValid(node)) continue;

                    NRemoteLobbyPlayer lobbyPlayer = node as NRemoteLobbyPlayer;
                    if (lobbyPlayer != null)
                    {
                        if (TryRefreshRemoteLobbyPlayer(lobbyPlayer)) updated++;
                    }
                    else
                    {
                        NMultiplayerPlayerState mpState = node as NMultiplayerPlayerState;
                        if (mpState != null)
                        {
                            if (TryRefreshMultiplayerPlayerState(mpState)) updated++;
                        }
                    }

                    int childCount = node.GetChildCount();
                    for (int i = 0; i < childCount; i++)
                    {
                        Node child = node.GetChild(i);
                        if (child != null && GodotObject.IsInstanceValid(child))
                        {
                            stack.Push(child);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][BotName] RefreshAllVisibleNameplates error: " + ex.Message);
            }
            return updated;
        }

        private static bool TryRefreshRemoteLobbyPlayer(NRemoteLobbyPlayer lobbyPlayer)
        {
            if (lobbyPlayer == null || !GodotObject.IsInstanceValid(lobbyPlayer)) return false;
            if (_fRemoteLobbyPlayerId == null || _fRemoteLobbyNameplate == null) return false;
            try
            {
                object idObj = _fRemoteLobbyPlayerId.GetValue(lobbyPlayer);
                if (!(idObj is ulong)) return false;
                ulong playerId = (ulong)idObj;
                string displayName;
                if (!BotCustomNameStore.TryResolveDisplayName(playerId, out displayName)) return false;
                object labelObj = _fRemoteLobbyNameplate.GetValue(lobbyPlayer);
                return TryApplyNameplateText(labelObj, displayName);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][BotName] TryRefreshRemoteLobbyPlayer error: " + ex.Message);
                return false;
            }
        }

        private static bool TryRefreshMultiplayerPlayerState(NMultiplayerPlayerState mpState)
        {
            if (mpState == null || !GodotObject.IsInstanceValid(mpState)) return false;
            if (_fMpStatePlayer == null || _fMpStateNameplate == null) return false;
            try
            {
                Player p = _fMpStatePlayer.GetValue(mpState) as Player;
                if (p == null) return false;
                string displayName;
                if (!BotCustomNameStore.TryResolveDisplayName(p.NetId, out displayName)) return false;
                object labelObj = _fMpStateNameplate.GetValue(mpState);
                return TryApplyNameplateText(labelObj, displayName);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][BotName] TryRefreshMultiplayerPlayerState error: " + ex.Message);
                return false;
            }
        }

        private static bool TryApplyNameplateText(object labelObj, string text)
        {
            GodotObject gObj = labelObj as GodotObject;
            if (gObj == null || !GodotObject.IsInstanceValid(gObj)) return false;
            try
            {
                if (_mMegaLabelSetTextAutoSize != null && _megaLabelType != null && _megaLabelType.IsInstanceOfType(labelObj))
                {
                    _mMegaLabelSetTextAutoSize.Invoke(labelObj, new object[] { text });
                    return true;
                }
                Label lbl = labelObj as Label;
                if (lbl != null)
                {
                    lbl.Text = text;
                    return true;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][BotName] TryApplyNameplateText error: " + ex.Message);
            }
            return false;
        }
    }
}
