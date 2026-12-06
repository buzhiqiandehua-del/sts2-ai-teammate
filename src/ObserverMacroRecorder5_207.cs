using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.207 Task 1: Strictly read-only HarmonyPostfix MacroTraces recorder
    /// for remote multiplayer ObserverMode.
    /// Zero Prefixes, zero game-state / UI / network / RNG / LocalContext mutations.
    /// </summary>
    public static class ObserverMacroRecorder5_207
    {
        public const string ObserverSource = "human_observer";
        private static bool _patchesInstalled;

        public static bool IsObserverRecordingActive()
        {
            try
            {
                return ObserverMode.IsObserverOnlyActive() && !HeadlessClimbRuntime.IsHeadlessActive;
            }
            catch
            {
                return false;
            }
        }

        public static string DefaultHumanMacroArchiveDir()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "SlayTheSpire2", "logs", "MacroTraces", "HumanMacroArchive");
        }

        public static bool MirrorHumanMacroLineToArchive(string sessionFileName, string jsonLine, string explicitArchiveDir)
        {
            if (string.IsNullOrEmpty(sessionFileName) || string.IsNullOrEmpty(jsonLine)) return false;
            try
            {
                string dir = !string.IsNullOrEmpty(explicitArchiveDir) ? explicitArchiveDir : DefaultHumanMacroArchiveDir();
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string dst = Path.Combine(dir, sessionFileName);
                File.AppendAllText(dst, jsonLine + Environment.NewLine, new UTF8Encoding(false));
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void InstallPatches(Harmony harmony)
        {
            if (_patchesInstalled || harmony == null) return;
            _patchesInstalled = true;

            int installed = 0;
            var missed = new List<string>();
            if (TryPostfix(harmony, typeof(NCardRewardSelectionScreen), "SelectCard", "CardRewardSelectPostfix", missed)) installed++;
            if (TryPostfix(harmony, typeof(NCardRewardSelectionScreen), "OnAlternateRewardSelected", "CardRewardAltPostfix", missed)) installed++;
            if (TryPostfix(harmony, typeof(NChooseARelicSelection), "SelectHolder", "RelicSelectPostfix", missed)) installed++;
            if (TryPostfix(harmony, typeof(MerchantCardEntry), "OnTryPurchaseInternal", "MerchantCardPostfix", missed)) installed++;
            if (TryPostfix(harmony, typeof(MerchantRelicEntry), "OnTryPurchaseInternal", "MerchantRelicPostfix", missed)) installed++;
            if (TryPostfix(harmony, typeof(MerchantCardRemovalEntry), "DoCardRemoval", "MerchantRemovalPostfix", missed)) installed++;
            if (TryPostfix(harmony, AccessTools.TypeByName("MegaCrit.Sts2.Core.Entities.RestSite.HealRestSiteOption"), "ExecuteRestSiteHeal", "RestHealPostfix", missed)) installed++;
            if (TryPostfix(harmony, AccessTools.TypeByName("MegaCrit.Sts2.Core.Entities.RestSite.SmithRestSiteOption"), "OnSelect", "RestSmithPostfix", missed)) installed++;
            if (TryPostfix(harmony, AccessTools.TypeByName("MegaCrit.Sts2.Core.Multiplayer.Game.EventSynchronizer"), "ChooseOptionForEvent", "EventLocalPostfix", missed)) installed++;
            if (TryPostfix(harmony, AccessTools.TypeByName("MegaCrit.Sts2.Core.Multiplayer.Game.EventSynchronizer"), "ChooseOptionForSharedEvent", "EventSharedPostfix", missed)) installed++;
            if (TryPostfix(harmony, typeof(NMapScreen), "OnMapPointSelectedLocally", "MapRoutePostfix", missed)) installed++;
            if (TryPostfix(harmony, typeof(RunManager), "OnEnded", "RunEndedPostfix", missed)) installed++;
            if (TryPostfix(harmony, typeof(RunManager), "AbandonInternal", "RunAbandonPostfix", missed)) installed++;

            try
            {
                Godot.GD.Print(string.Format("[AiTeammate][ObserverMacro] patches installed={0}/13", installed));
                if (missed.Count > 0)
                {
                    Godot.GD.PrintErr("[AiTeammate][ObserverMacro] missed patches: " + string.Join(", ", missed.ToArray()));
                }
            }
            catch { }
        }

        private static bool TryPostfix(Harmony harmony, Type targetType, string methodName, string postfixMethodName, List<string> missed)
        {
            string label = (targetType != null ? targetType.Name : "<null>") + "." + methodName;
            try
            {
                if (targetType == null)
                {
                    if (missed != null) missed.Add(label);
                    return false;
                }
                MethodInfo m = AccessTools.Method(targetType, methodName);
                MethodInfo post = AccessTools.Method(typeof(ObserverMacroRecorder5_207), postfixMethodName);
                if (m != null && post != null)
                {
                    harmony.Patch(m, null, new HarmonyMethod(post));
                    return true;
                }
                if (missed != null) missed.Add(label + (m == null ? "(target-missing)" : "(postfix-missing)"));
                return false;
            }
            catch (Exception ex)
            {
                if (missed != null) missed.Add(label + "(" + ex.Message + ")");
                return false;
            }
        }

        private static string FormatCardId(CardModel c)
        {
            if (c == null || c.Id == null) return "unknown";
            return (c.Id.Entry ?? "unknown") + (c.IsUpgraded ? "+1" : "+0");
        }

        private static List<string> ReadCardRewardCandidates(NCardRewardSelectionScreen screen)
        {
            var list = new List<string>();
            if (screen == null) return list;
            try
            {
                FieldInfo f = AccessTools.Field(typeof(NCardRewardSelectionScreen), "_options");
                var opts = f != null ? f.GetValue(screen) as IEnumerable : null;
                if (opts != null)
                {
                    foreach (object obj in opts)
                    {
                        var card = obj as CardModel;
                        if (card != null) list.Add(FormatCardId(card));
                        else
                        {
                            PropertyInfo p = obj != null ? obj.GetType().GetProperty("CardModel") : null;
                            CardModel cm = p != null ? p.GetValue(obj, null) as CardModel : null;
                            if (cm != null) list.Add(FormatCardId(cm));
                        }
                    }
                }
            }
            catch { }
            return list;
        }

        private static List<AbstractModel> ReadCardRewardCandidateModels(NCardRewardSelectionScreen screen)
        {
            var list = new List<AbstractModel>();
            if (screen == null) return list;
            try
            {
                FieldInfo f = AccessTools.Field(typeof(NCardRewardSelectionScreen), "_options");
                var opts = f != null ? f.GetValue(screen) as IEnumerable : null;
                if (opts != null)
                {
                    foreach (object obj in opts)
                    {
                        var card = obj as CardModel;
                        if (card != null) list.Add(card);
                        else
                        {
                            PropertyInfo p = obj != null ? obj.GetType().GetProperty("CardModel") : null;
                            CardModel cm = p != null ? p.GetValue(obj, null) as CardModel : null;
                            if (cm != null) list.Add(cm);
                        }
                    }
                }
            }
            catch { }
            return list;
        }

        public static void CardRewardSelectPostfix(NCardRewardSelectionScreen __instance, NCardHolder cardHolder)
        {
            try
            {
                if (ModAdaptiveLedger.Enabled && !HeadlessClimbRuntime.IsHeadlessActive && !ObserverMode.IsVanillaSingleplayerSilent())
                {
                    var pickedCard = (cardHolder != null) ? cardHolder.CardModel : null;
                    var offeredModels = ReadCardRewardCandidateModels(__instance);
                    ModAdaptiveLedger.RecordHumanPairwiseModelChoice("card", pickedCard, offeredModels);
                }
            }
            catch { }
            if (!IsObserverRecordingActive()) return;
            try
            {
                var cands = ReadCardRewardCandidates(__instance);
                string chosen = (cardHolder != null && cardHolder.CardModel != null) ? FormatCardId(cardHolder.CardModel) : "unknown";
                MacroTraceRecorder.RecordDecision("P1", "card_reward", cands, chosen, ObserverSource);
            }
            catch { }
        }

        public static void CardRewardAltPostfix(NCardRewardSelectionScreen __instance, int index)
        {
            if (!IsObserverRecordingActive()) return;
            try
            {
                var cands = ReadCardRewardCandidates(__instance);
                string chosen = index == 0 ? "SKIP" : ("ALT:" + index.ToString());
                MacroTraceRecorder.RecordDecision("P1", "card_reward", cands, chosen, ObserverSource);
            }
            catch { }
        }

        public static void RelicSelectPostfix(NChooseARelicSelection __instance, NRelicBasicHolder relicHolder)
        {
            try
            {
                if (ModAdaptiveLedger.Enabled && !HeadlessClimbRuntime.IsHeadlessActive && !ObserverMode.IsVanillaSingleplayerSilent())
                {
                    var offeredRelics = new List<AbstractModel>();
                    try
                    {
                        FieldInfo fMod = AccessTools.Field(typeof(NChooseARelicSelection), "_relics");
                        var relicsMod = fMod != null ? fMod.GetValue(__instance) as IEnumerable : null;
                        if (relicsMod != null)
                        {
                            foreach (object r in relicsMod)
                            {
                                var rm = r as RelicModel;
                                if (rm != null) offeredRelics.Add(rm);
                            }
                        }
                    }
                    catch { }
                    RelicModel pickedRelic = null;
                    try
                    {
                        PropertyInfo pMod = relicHolder != null ? relicHolder.GetType().GetProperty("Relic") : null;
                        object rObj = pMod != null ? pMod.GetValue(relicHolder, null) : null;
                        pickedRelic = rObj as RelicModel;
                    }
                    catch { }
                    ModAdaptiveLedger.RecordHumanPairwiseModelChoice("relic", pickedRelic, offeredRelics);
                }
            }
            catch { }
            if (!IsObserverRecordingActive()) return;
            try
            {
                var cands = new List<string>();
                try
                {
                    FieldInfo f = AccessTools.Field(typeof(NChooseARelicSelection), "_relics");
                    var relics = f != null ? f.GetValue(__instance) as IEnumerable : null;
                    if (relics != null)
                    {
                        foreach (object r in relics)
                        {
                            var rm = r as RelicModel;
                            if (rm != null && rm.Id != null) cands.Add(rm.Id.Entry ?? "unknown");
                        }
                    }
                }
                catch { }
                string chosenId = "unknown";
                try
                {
                    PropertyInfo p = relicHolder != null ? relicHolder.GetType().GetProperty("Relic") : null;
                    object rObj = p != null ? p.GetValue(relicHolder, null) : null;
                    var rm = rObj as RelicModel;
                    if (rm != null && rm.Id != null) chosenId = rm.Id.Entry ?? "unknown";
                }
                catch { }
                MacroTraceRecorder.RecordDecision("P1", "relic_choice", cands, "relic:" + chosenId, ObserverSource);
            }
            catch { }
        }

        public static void MerchantCardPostfix(MerchantCardEntry __instance)
        {
            if (!IsObserverRecordingActive() || __instance == null) return;
            try
            {
                if (!__instance.IsStocked && __instance.CreationResult != null && __instance.CreationResult.Card != null)
                {
                    string cid = FormatCardId(__instance.CreationResult.Card);
                    MacroTraceRecorder.RecordDecision("P1", "shop_purchase", new string[] { "card:" + cid }, "card:" + cid, ObserverSource);
                }
            }
            catch { }
        }

        public static void MerchantRelicPostfix(MerchantRelicEntry __instance)
        {
            if (!IsObserverRecordingActive() || __instance == null) return;
            try
            {
                if (!__instance.IsStocked && __instance.Model != null && __instance.Model.Id != null)
                {
                    string rid = __instance.Model.Id.Entry ?? "unknown";
                    MacroTraceRecorder.RecordDecision("P1", "shop_purchase", new string[] { "relic:" + rid }, "relic:" + rid, ObserverSource);
                }
            }
            catch { }
        }

        public static void MerchantRemovalPostfix(MerchantCardRemovalEntry __instance)
        {
            if (!IsObserverRecordingActive()) return;
            try
            {
                MacroTraceRecorder.RecordDecision("P1", "card_removal", new string[] { "card_removal" }, "card_removal", ObserverSource);
            }
            catch { }
        }

        public static void RestHealPostfix()
        {
            if (!IsObserverRecordingActive()) return;
            try
            {
                MacroTraceRecorder.RecordDecision("P1", "rest_site", new string[] { "REST", "SMITH" }, "REST", ObserverSource);
            }
            catch { }
        }

        public static void RestSmithPostfix()
        {
            if (!IsObserverRecordingActive()) return;
            try
            {
                MacroTraceRecorder.RecordDecision("P1", "rest_site", new string[] { "REST", "SMITH" }, "SMITH", ObserverSource);
            }
            catch { }
        }

        public static void EventLocalPostfix(object __instance, int optionIndex)
        {
            if (!IsObserverRecordingActive()) return;
            try
            {
                string evId = ReadEventId(__instance);
                string chosen = "EV:" + evId + ":" + optionIndex.ToString();
                MacroTraceRecorder.RecordDecision("P1", "event_choice", new string[] { chosen }, chosen, ObserverSource);
            }
            catch { }
        }

        public static void EventSharedPostfix(object __instance, uint optionIndex)
        {
            if (!IsObserverRecordingActive()) return;
            try
            {
                string evId = ReadEventId(__instance);
                string chosen = "EV:" + evId + ":" + optionIndex.ToString();
                MacroTraceRecorder.RecordDecision("P1", "event_choice", new string[] { chosen }, chosen, ObserverSource);
            }
            catch { }
        }

        private static string ReadEventId(object syncObj)
        {
            try
            {
                if (syncObj == null) return "EVENT";
                MethodInfo m = AccessTools.Method(syncObj.GetType(), "GetLocalEvent");
                object ev = m != null ? m.Invoke(syncObj, null) : null;
                PropertyInfo pId = ev != null ? ev.GetType().GetProperty("Id") : null;
                object idObj = pId != null ? pId.GetValue(ev, null) : null;
                PropertyInfo pEntry = idObj != null ? idObj.GetType().GetProperty("Entry") : null;
                string entry = pEntry != null ? pEntry.GetValue(idObj, null) as string : null;
                return string.IsNullOrEmpty(entry) ? "EVENT" : entry;
            }
            catch
            {
                return "EVENT";
            }
        }

        public static void MapRoutePostfix(NMapPoint point)
        {
            if (!IsObserverRecordingActive() || point == null) return;
            try
            {
                string pt = (point.Point != null) ? point.Point.PointType.ToString() : "unknown";
                MacroTraceRecorder.RecordDecision("P1", "map_route", new string[] { pt }, pt, ObserverSource);
            }
            catch { }
        }

        public static void RunEndedPostfix(bool isVictory)
        {
            try
            {
                if (ModAdaptiveLedger.Enabled && !HeadlessClimbRuntime.IsHeadlessActive && !ObserverMode.IsVanillaSingleplayerSilent())
                {
                    RunState rsEnd = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                    if (rsEnd != null) ModAdaptiveLedger.RecordCombatOutcomeForRun(rsEnd, isVictory);
                    ModAdaptiveLedger.FlushIfDirty("run-ended", true);
                }
            }
            catch { }
            if (!IsObserverRecordingActive()) return;
            try
            {
                RecordRunEnd(isVictory ? "win" : "lose");
            }
            catch { }
        }

        public static void RunAbandonPostfix()
        {
            try
            {
                if (ModAdaptiveLedger.Enabled && !HeadlessClimbRuntime.IsHeadlessActive && !ObserverMode.IsVanillaSingleplayerSilent())
                {
                    ModAdaptiveLedger.FlushIfDirty("run-abandon", true);
                }
            }
            catch { }
            if (!IsObserverRecordingActive()) return;
            try
            {
                RecordRunEnd("abandoned");
            }
            catch { }
        }

        private static void RecordRunEnd(string result)
        {
            int maxAct = 0;
            int maxFloor = 0;
            try
            {
                RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                if (rs != null)
                {
                    maxAct = rs.CurrentActIndex;
                    maxFloor = rs.TotalFloor;
                }
            }
            catch { }
            string extra = string.Format("\"max_act\":{0},\"max_floor\":{1}", maxAct, maxFloor);
            MacroTraceRecorder.RecordDecision("P1", "run_end", new string[] { result }, result, ObserverSource, extra);
        }
    }
}
