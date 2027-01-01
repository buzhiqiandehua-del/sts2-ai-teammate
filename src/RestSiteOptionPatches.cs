// Directive #5.174 Task 1.2 / 1.3 - rest-site option runtime safety.
//
// Ground truth (sts2.dll IL, decompiled by reflection in tests/probe_5_174c.cs):
//
//   MendRestSiteOption.OnSelect()  [async state machine <OnSelect>d__11::MoveNext]
//     choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(Owner)   // ALWAYS
//     target   = null
//     if (LocalContext.IsMe(Owner)) {
//        NRestSiteRoom.Instance.AnimateDescriptionDown();
//        var button = NRestSiteRoom.Instance.GetButtonForOption(this);   // <-- NRE when the node
//        var pos    = button.GlobalPosition + button.Size * 0.5f;        //     tree has no button
//        NTargetManager.Instance.StartTargeting(TargetType=5, pos, mode, ShouldCancelTargeting,
//                                               AllowHoveringNode);
//        await NTargetManager.Instance.SelectionFinished();              // <-- blocks forever
//        ... focus wiring / signal connects ...
//     } else {
//        var result = await PlayerChoiceSynchronizer.WaitForRemoteChoice(Owner, choiceId);
//        var pid    = result.AsPlayerId();
//        if (pid.HasValue) target = Owner.RunState.GetPlayer(pid.Value);
//     }
//     if (target != null) {
//        await CreatureCmd.Heal(target.Creature, GetHealAmount(target), playAnim: true);
//        await Hook.AfterRestSiteHeal(target.RunState, target, isMimicked: false);
//     }
//     return true;
//
// So an AI-driven Mend is a guaranteed deadlock: either the P2 driver has LocalContext.NetId set
// to P2 (IsMe == true -> null NRestSiteRoom button -> NRE, leftover choiceId, black screen while
// the room waits) or it is not (IsMe == false -> WaitForRemoteChoice on a choice nobody will ever
// sync). The Prefix below supplies the whole contract without touching a single Godot node.
//
//   EvolveRestSiteOption.OnSelect()  [<OnSelect>d__5::MoveNext]
//     byrdpip = Owner.GetRelic<Byrdpip>();  if (null) return false;
//     skin      = byrdpip.Skin.Replace("version", "hair/v");
//     byrdine   = ModelDb.Relic<Byrdine>().ToMutable();  byrdine.Hair = skin;
//     if (TestMode.IsOff() && LocalContext.IsMe(Owner)) {
//         travelWasEnabled  = NMapScreen.Instance?.IsTravelEnabled ?? false;
//         mapButtonWasEnabled = NRun.Instance.GlobalUi.TopBar.Map.IsEnabled;   // <-- no null chain
//         proceedWasEnabled   = NRestSiteRoom.Instance.ProceedButton.IsEnabled;
//         try { NRun...Map.Disable(); NMapScreen.SetTravelEnabled(false);
//               NRestSiteRoom.Instance.ProceedButton.Disable();
//               await NByrdEvolutionVfx.ShowScreen(pip, byrdine).PlayAnimation(); await Cmd.Wait(0.25f); }
//         finally { ...re-enable per the STALE captured flags... }
//     }
//     await RelicCmd.Replace(byrdpip, byrdine); return true;
//
// The stale-flag restore is what disables P1's continue button: while P2 is "the local player",
// P1's proceed button is captured as disabled, then re-disabled after the animation. The Prefix
// re-runs only the model half (relic replacement) with zero UI.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using Godot;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Decides whether an AI (P2, or P1 while the AutoClimb harness owns it) is the one executing
    /// this rest-site option. A human clicking P1's own Mend/Evolve button must keep the native
    /// targeting / VFX flow untouched.
    /// </summary>
    public static class RestSiteAiOwnership
    {
        /// <summary>`RestSiteOption.Owner` is protected in sts2.dll - read it through reflection.</summary>
        public static Player GetOwner(RestSiteOption option)
        {
            if (option == null) return null;
            try
            {
                System.Reflection.PropertyInfo pi = typeof(RestSiteOption).GetProperty(
                    "Owner", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (pi != null) return pi.GetValue(option, null) as Player;
            }
            catch { }
            return null;
        }

        public static bool IsAiDriven(Player owner)
        {
            if (owner == null) return false;
            // #5.176: observer mode must NEVER take over Mend / Evolve (zero intrusion).
            if (ObserverMode.IsObserverOnlyActive()) return false;
            try
            {
                // P2 is always driven by this mod.
                Player p2 = FlowCoordinator.GetPlayer2();
                if (p2 != null && p2.NetId == owner.NetId) return true;

                // P1 only while the AutoClimb harness is the one playing (no human at the keyboard).
                if (LocalDuoHost.IsAutoClimbP1Active) return true;
            }
            catch { }
            return false;
        }
    }

    public static class MendRestSiteOptionAutoTarget
    {
        private static int _takeOvers;
        private static int _failures;

        public static int TakeOverCount { get { return _takeOvers; } }
        public static int FailureCount { get { return _failures; } }

        public static bool Prefix(MendRestSiteOption __instance, ref Task<bool> __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                if (__instance == null) return true;
                Player owner = RestSiteAiOwnership.GetOwner(__instance);
                if (owner == null) return true;
                if (!LocalSquadManager5_209.IsAiBot(owner) && !RestSiteAiOwnership.IsAiDriven(owner)) return true;   // human P1 / remote humans: native targeting UI

                if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(owner))
                {
                    Player target = PickTarget(owner);
                    ulong? targetNetId = target != null ? (ulong?)target.NetId : (ulong?)null;
                    if (FlowPatches.HybridCardSelectBridge.TryPassThrough(
                        owner,
                        delegate { return PlayerChoiceResult.FromPlayerId(targetNetId).ToNetData(); },
                        "MendRestSiteOption",
                        target != null ? ("target=P" + target.NetId) : "target=null"))
                    {
                        _takeOvers++;
                        return true;
                    }
                }

                _takeOvers++;
                __result = ExecuteAsync(__instance, owner);
                return false;
            }
            catch (Exception ex)
            {
                _failures++;
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] mend-prefix-failed exception=" + ex);
                // Never fall through to the native body: it would call NTargetManager and deadlock.
                // M2.13 D1: the fallback MUST resolve `true`. RestSiteSynchronizer.ChooseOption
                // (`<ChooseOption>d__31`, IL_02A6-02AC) returns immediately WITHOUT calling
                // completionTaskSource.SetResult() whenever OnSelect resolves false, which leaves
                // RestSiteRoom.Exit -> AfterAllRestSitesCompleted() awaiting forever (black screen).
                // true => ChooseOption still clears/consumes the option and completes the room.
                __result = Task.FromResult(true);
                return false;
            }
        }

        public static void CleanupPostfix(MendRestSiteOption __instance, Task<bool> __result)
        {
            // M2.13 D3: a throw here escapes into ChooseOption AFTER the option ran and turns into a
            // SetException that never completes completionTaskSource. Log and swallow instead.
            try
            {
                Player owner = __instance != null ? RestSiteAiOwnership.GetOwner(__instance) : null;
                if (owner != null)
                {
                    FlowPatches.HybridCardSelectBridge.CleanupIfSyncCompleted(new object[] { owner }, __result);
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] mend-cleanup-failed exception=" + ex);
            }
        }

        /// <summary>Lowest-HP living teammate; null when the owner is alone / everyone else is dead.</summary>
        public static Player PickTarget(Player owner)
        {
            if (owner == null) return null;
            IRunState run = null;
            try { run = owner.RunState; } catch { }
            if (run == null || run.Players == null) return null;

            if (SpireNetBrainAdapter.IsEnabled)
            {
                int mendSeat = SpireNetBrainAdapter.ConsumeMendTargetSeat(owner);
                if (mendSeat >= 0 && mendSeat < run.Players.Count)
                {
                    Player preferred = run.Players[mendSeat];
                    if (preferred != null && preferred.NetId != owner.NetId
                        && preferred.Creature != null && preferred.Creature.IsAlive)
                    {
                        return preferred;
                    }
                }
            }

            Player best = null;
            double bestRatio = double.MaxValue;
            for (int i = 0; i < run.Players.Count; i++)
            {
                Player p = run.Players[i];
                if (p == null || ReferenceEquals(p, owner)) continue;
                if (p.Creature == null || !p.Creature.IsAlive) continue;
                if (p.Creature.MaxHp <= 0) continue;
                double ratio = (double)p.Creature.CurrentHp / (double)p.Creature.MaxHp;
                if (ratio < bestRatio) { bestRatio = ratio; best = p; }
            }
            return best;
        }

        private static async Task<bool> ExecuteAsync(MendRestSiteOption option, Player owner)
        {
            PlayerChoiceSynchronizer sync = null;
            uint choiceId = 0u;
            bool reserved = false;
            bool synced = false;
            try
            {
                if (RunManager.Instance != null) sync = RunManager.Instance.PlayerChoiceSynchronizer;
                if (sync != null)
                {
                    choiceId = sync.ReserveChoiceId(owner);
                    reserved = true;
                }

                Player target = PickTarget(owner);
                if (target == null)
                {
                    // Nobody to mend: resolve the reserved id as an explicit "no target" so no peer
                    // is left inside WaitForRemoteChoice.
                    if (reserved)
                    {
                        sync.SyncLocalChoice(owner, choiceId, PlayerChoiceResult.FromPlayerId((ulong?)null));
                        synced = true;
                    }
                    GD.Print("[AiTeammate][Rest] mend-auto-target: no living teammate, choice resolved as null choice_id=" + choiceId);
                    // M2.13 D1: `true` so ChooseOption still completes the PlayerRestSite TCS.
                    return true;
                }

                if (reserved)
                {
                    sync.SyncLocalChoice(owner, choiceId, PlayerChoiceResult.FromPlayerId((ulong?)target.NetId));
                    synced = true;
                }

                decimal heal = MendRestSiteOption.GetHealAmount(target);
                await CreatureCmd.Heal(target.Creature, heal, true);
                await MegaCrit.Sts2.Core.Hooks.Hook.AfterRestSiteHeal(owner.RunState, target, false);

                GD.Print(string.Format(
                    "[AiTeammate][Rest] mend-auto-target ok owner={0} target={1} heal={2} choice_id={3} synced={4}",
                    owner.NetId, target.NetId, heal, choiceId, synced));
                return true;
            }
            catch (Exception ex)
            {
                _failures++;
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] mend-auto-target exception owner=" + (owner != null ? owner.NetId : 0)
                    + " choice_id=" + choiceId + " reserved=" + reserved + " synced=" + synced + " ex=" + ex);
                // Best-effort: if the id was reserved but never synced, still resolve it so the room
                // can never sit on a dangling choice.
                try
                {
                    if (reserved && !synced && sync != null)
                        sync.SyncLocalChoice(owner, choiceId, PlayerChoiceResult.FromPlayerId((ulong?)null));
                }
                catch (Exception ex2)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] mend-auto-target cleanup failed: " + ex2.Message);
                }
                // M2.13 D1: `true` (not false) so ChooseOption still completes the room TCS.
                return true;
            }
        }
    }

    public static class EvolveRestSiteOptionAi
    {
        private static int _takeOvers;

        public static int TakeOverCount { get { return _takeOvers; } }

        public static bool Prefix(EvolveRestSiteOption __instance, ref Task<bool> __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                if (__instance == null) return true;
                Player owner = RestSiteAiOwnership.GetOwner(__instance);
                if (owner == null) return true;
                if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(owner)) return true;
                if (!RestSiteAiOwnership.IsAiDriven(owner)) return true;   // human P1 keeps the VFX

                _takeOvers++;
                __result = ExecuteAsync(owner);
                return false;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] evolve-prefix-failed exception=" + ex);
                // M2.13 D1: `true` keeps ChooseOption's completionTaskSource.SetResult() alive.
                __result = Task.FromResult(true);
                return false;
            }
        }

        private static async Task<bool> ExecuteAsync(Player owner)
        {
            try
            {
                Byrdpip pip = null;
                if (owner.Relics != null)
                {
                    for (int i = 0; i < owner.Relics.Count; i++)
                    {
                        Byrdpip p = owner.Relics[i] as Byrdpip;
                        if (p != null) { pip = p; break; }
                    }
                }
                if (pip == null)
                {
                    GD.Print("[AiTeammate][Rest] evolve-auto: no Byrdpip on owner=" + owner.NetId);
                    // M2.13 D1: `true` => the campfire still completes for this player.
                    return true;
                }

                string skin = pip.Skin;
                if (skin == null) skin = "";
                skin = skin.Replace("version", "hair/v");

                Byrdine byrdine = ModelDb.Relic<Byrdine>().ToMutable() as Byrdine;
                if (byrdine == null)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] evolve-auto: Byrdine canonical instance unavailable");
                    // M2.13 D1: never resolve false (ChooseOption would skip SetResult).
                    return true;
                }
                byrdine.Hair = skin;

                await RelicCmd.Replace(pip, byrdine);
                GD.Print("[AiTeammate][Rest] evolve-auto ok owner=" + owner.NetId + " hair=" + skin + " (no UI path)");
                return true;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] evolve-auto exception owner=" + (owner != null ? owner.NetId : 0) + " ex=" + ex);
                // M2.13 D1: `true` => the campfire still completes for this player.
                return true;
            }
        }
    }

    // =========================================================================================
    // Directive #5.181 Task 1.1 - NRelicInventory.AnimateRelic defensive guard.
    //
    // Live root cause (godot.log:75480-75625, verified against sts2.dll IL):
    //   AnimateRelic(RelicModel relic, Vector2? startPosition, float? startScale)
    //     if (!LocalContext.IsMine(relic)) return;
    //     var holder = _relicNodes.First(h => h.Relic.Model == relic);   // <-- throws when the
    //     holder.PlayNewlyAcquiredAnimation(...);                            //     inventory is
    //                                                                        //     showing P1's
    //                                                                        //     relics but the
    //                                                                        //     relic belongs to
    //                                                                        //     P2 (LocalContext
    //                                                                        //    .NetId was flipped
    //                                                                        //     to P2 by
    //                                                                        //     ResolveP2RestSite).
    //   DigRestSiteOption.OnSelect() -> RelicCmd.Obtain(relic, owner, -1) -> OnRelicObtained ->
    //   AnimateRelic -> InvalidOperationException -> RestSiteSynchronizer.ChooseOption faults
    //   BEFORE PlayerRestSite.completionTaskSource.SetResult() -> P1 proceeds -> FadeOut ->
    //   AfterAllRestSitesCompleted() awaits the never-completed source -> permanent black screen.
    //
    // The guard below skips the animation whenever the relic is not the one displayed by THIS
    // inventory, and a Finalizer swallows the exact "Sequence contains no matching element"
    // InvalidOperationException as a last line of defence (e.g. a third-party prefix racing us).
    // =========================================================================================
    public static class AnimateRelicGuardDecision
    {
        /// <summary>
        /// Pure, unit-testable decision. Returns true when AnimateRelic must be skipped.
        /// `relicNodes` items are NRelicInventoryHolder instances; `displayedPlayer` is the
        /// inventory's `_player`. Reflection-based readers live in the Prefix so this core stays
        /// Godot-free.
        /// </summary>
        public static bool ShouldSkip(RelicModel relic, Player displayedPlayer, IList relicNodes, out string reason)
        {
            reason = null;
            if (relic == null) { reason = "relic-null"; return true; }

            Player owner = null;
            try
            {
                PropertyInfo op = relic.GetType().GetProperty("Owner",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (op != null) owner = op.GetValue(relic, null) as Player;
            }
            catch { }

            if (displayedPlayer != null && owner != null && owner.NetId != displayedPlayer.NetId)
            {
                reason = "owner-not-displayed";
                return true;
            }

            if (relicNodes != null)
            {
                for (int i = 0; i < relicNodes.Count; i++)
                {
                    object holder = relicNodes[i];
                    if (HolderMatches(holder, relic)) { reason = null; return false; }
                }
            }
            reason = "holder-missing";
            return true;
        }

        /// <summary>`holder.Relic?.Model == relic` (with a `_model` field fallback).</summary>
        public static bool HolderMatches(object holder, RelicModel relic)
        {
            if (holder == null || relic == null) return false;
            try
            {
                PropertyInfo rp = holder.GetType().GetProperty("Relic",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object nrel = rp != null ? rp.GetValue(holder, null) : null;
                if (nrel != null)
                {
                    PropertyInfo mp = nrel.GetType().GetProperty("Model",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (mp != null && ReferenceEquals(mp.GetValue(nrel, null), relic)) return true;
                }
            }
            catch { }
            try
            {
                FieldInfo mf = holder.GetType().GetField("_model",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (mf != null && ReferenceEquals(mf.GetValue(holder), relic)) return true;
            }
            catch { }
            return false;
        }
    }

    public static class NRelicInventoryAnimateRelicGuard
    {
        private static int _skips;
        private static int _suppressed;
        private static readonly HashSet<string> _loggedReasons = new HashSet<string>(StringComparer.Ordinal);

        public static int SkipCount { get { return _skips; } }
        public static int SuppressedCount { get { return _suppressed; } }

        static Player ReadDisplayedPlayer(NRelicInventory inventory)
        {
            if (inventory == null) return null;
            try
            {
                FieldInfo f = typeof(NRelicInventory).GetField("_player",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f != null ? f.GetValue(inventory) as Player : null;
            }
            catch { return null; }
        }

        static IList ReadRelicNodes(NRelicInventory inventory)
        {
            if (inventory == null) return null;
            try
            {
                FieldInfo f = typeof(NRelicInventory).GetField("_relicNodes",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f != null ? f.GetValue(inventory) as IList : null;
            }
            catch { return null; }
        }

        static void LogSkipOnce(string reason, RelicModel relic)
        {
            _skips++;
            string key = reason ?? "?";
            bool first;
            lock (_loggedReasons) { first = _loggedReasons.Add(key); }
            if (!first) return;
            string relicName = relic != null ? relic.GetType().Name : "null";
            try
            {
                GD.Print("[AiTeammate][Rest] animate-relic-skip reason=" + key + " relic=" + relicName
                    + " (AI/non-local relic obtain; model state already applied)");
            }
            catch { }
        }

        /// <summary>FIRST-priority prefix: must run before any third-party AnimateRelic patch.</summary>
        [HarmonyPriority(Priority.First)]
        public static bool Prefix(NRelicInventory __instance, RelicModel relic)
        {
            try
            {
                // Observer mode is strictly zero-intrusion; never change native behaviour there.
                if (ObserverMode.IsObserverOnlyActive()) return true;

                string reason;
                bool skip = AnimateRelicGuardDecision.ShouldSkip(
                    relic, ReadDisplayedPlayer(__instance), ReadRelicNodes(__instance), out reason);
                if (skip) { LogSkipOnce(reason, relic); return false; }
                return true;
            }
            catch (Exception ex)
            {
                // Fail closed: a reader that throws must never let the original First() throw into
                // a TaskCompletionSource path.
                LogSkipOnce("guard-exception:" + ex.GetType().Name, relic);
                return false;
            }
        }

        /// <summary>
        /// Finalizer belt-and-braces. Returning null suppresses the original exception (Harmony 2).
        /// </summary>
        public static Exception Finalizer(Exception __exception)
        {            if (ObserverMode.IsObserverOnlyActive()) return null;  // #5.184 P0 zero-intrusion

            if (__exception == null) return null;
            Exception inner = __exception;
            while (inner.InnerException != null) inner = inner.InnerException;
            string msg = inner.Message ?? "";
            if (inner is InvalidOperationException &&
                msg.IndexOf("Sequence contains no matching element", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _suppressed++;
                try
                {
                    GD.PrintErr("[AiTeammate][Rest] animate-relic-fault-suppressed "
                        + "(NRelicInventory._relicNodes missed the obtained relic; rest-site flow preserved)");
                }
                catch { }
                return null;
            }
            return __exception;
        }
    }

    // =========================================================================================
    // Directive #5.181 Task 1.2 - UI-free Dig / Hatch / Cook paths for AI-driven campfires.
    //
    // sts2.dll IL (verified by tests/probe_5_181_rest.cs):
    //   DigRestSiteOption.OnSelect  -> RelicFactory.PullNextRelicForRewardFromFront(owner)
    //                                   .ToMutable(); await RelicCmd.Obtain(relic, owner, -1)
    //   HatchRestSiteOption.OnSelect-> await RelicCmd.Obtain(owner)
    //   CookRestSiteOption.OnSelect -> await CardSelectCmd.FromDeckForRemoval(owner, prefs, null)
    //                                   -> CardPileCmd.RemoveFromDeck(card, 1) for each
    //                                   -> CreatureCmd.GainMaxHp(owner.Creature, 5)
    // The first two only need the AnimateRelic guard; the third needs a real UI-free replacement
    // because CardSelectCmd.FromDeckForRemoval blocks on NCardSelectionScreen forever for an AI.
    // All three prefixes return a Task<bool> that ALWAYS resolves true on the AI path, because
    // ChooseOption skips completionTaskSource.SetResult() whenever OnSelect returns false.
    // =========================================================================================
    public static class DigRestSiteOptionAi
    {
        private static int _takeOvers;
        public static int TakeOverCount { get { return _takeOvers; } }

        public static bool Prefix(DigRestSiteOption __instance, ref Task<bool> __result)
        {
            try
            {
                if (__instance == null) return true;
                Player owner = RestSiteAiOwnership.GetOwner(__instance);
                if (owner == null || !RestSiteAiOwnership.IsAiDriven(owner)) return true;
                if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(owner)) return true;
                _takeOvers++;
                __result = ExecuteAsync(owner);
                return false;
            }
            catch (Exception ex)
            {
                try { GD.PrintErr("[AiTeammate][Rest] dig-prefix-failed exception=" + ex); } catch { }
                __result = Task.FromResult(true);   // true => ChooseOption still completes the room
                return false;
            }
        }

        /// <summary>Relic roll + obtain, no Godot nodes. Null-safe / fail-open.</summary>
        public static async Task<bool> ExecuteAsync(Player owner)
        {
            try
            {
                if (owner == null) return true;
                RelicModel relic = DrawDigRelic(owner);
                if (relic == null)
                {
                    try { GD.Print("[AiTeammate][Rest] dig-auto: no relic rolled owner=" + owner.NetId); } catch { }
                    return true;
                }
                await RelicCmd.Obtain(relic, owner, -1);
                try { GD.Print("[AiTeammate][Rest] dig-auto ok owner=" + owner.NetId + " relic=" + relic.GetType().Name); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                try { GD.PrintErr("[AiTeammate][Rest] dig-auto exception=" + ex); } catch { }
                return true;
            }
        }

        static RelicModel DrawDigRelic(Player owner)
        {
            try
            {
                Assembly asm = typeof(RelicModel).Assembly;
                Type factory = null;
                Type[] all = asm.GetTypes();
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null && all[i].Name == "RelicFactory") { factory = all[i]; break; }
                }
                if (factory == null) return null;
                MethodInfo pull = null;
                foreach (MethodInfo m in factory.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (m.Name != "PullNextRelicForRewardFromFront") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 1 && typeof(Player).IsAssignableFrom(ps[0].ParameterType)) { pull = m; break; }
                }
                if (pull == null) return null;
                object rolled = pull.Invoke(null, new object[] { owner });
                if (rolled == null) return null;
                MethodInfo toMutable = rolled.GetType().GetMethod("ToMutable",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return toMutable != null ? toMutable.Invoke(rolled, null) as RelicModel : rolled as RelicModel;
            }
            catch { return null; }
        }
    }

    public static class HatchRestSiteOptionAi
    {
        private static int _takeOvers;
        public static int TakeOverCount { get { return _takeOvers; } }

        public static bool Prefix(HatchRestSiteOption __instance, ref Task<bool> __result)
        {
            try
            {
                if (__instance == null) return true;
                Player owner = RestSiteAiOwnership.GetOwner(__instance);
                if (owner == null || !RestSiteAiOwnership.IsAiDriven(owner)) return true;
                if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(owner)) return true;
                _takeOvers++;
                __result = ExecuteAsync(owner);
                return false;
            }
            catch (Exception ex)
            {
                try { GD.PrintErr("[AiTeammate][Rest] hatch-prefix-failed exception=" + ex); } catch { }
                __result = Task.FromResult(true);
                return false;
            }
        }

        public static async Task<bool> ExecuteAsync(Player owner)
        {
            try
            {
                if (owner == null) return true;
                await RelicCmd.Obtain<Byrdpip>(owner);
                try { GD.Print("[AiTeammate][Rest] hatch-auto ok owner=" + owner.NetId + " (no UI path)"); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                try { GD.PrintErr("[AiTeammate][Rest] hatch-auto exception=" + ex); } catch { }
                return true;
            }
        }
    }

    public static class CookAiDecision
    {
        /// <summary>
        /// Pure helper: indices of the `count` lowest-scoring cards (lower = worse card to keep).
        /// The runtime caller supplies scores (curse/status = low, expensive/upgraded = higher).
        /// </summary>
        public static int[] PickRemovalIndices(IList<double> scores, int count)
        {
            if (scores == null || count <= 0) return new int[0];
            int n = scores.Count;
            if (count > n) count = n;
            var order = new List<int>(n);
            for (int i = 0; i < n; i++) order.Add(i);
            order.Sort(delegate (int a, int b)
            {
                int c = scores[a].CompareTo(scores[b]);
                return c != 0 ? c : a.CompareTo(b);
            });
            var picked = new int[count];
            for (int i = 0; i < count; i++) picked[i] = order[i];
            System.Array.Sort(picked);
            return picked;
        }

        public static double ScoreCard(object card)
        {
            if (card == null) return -1000.0;
            double s = 0.0;
            try
            {
                string typeName = "";
                PropertyInfo tp = card.GetType().GetProperty("Type",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (tp != null && tp.GetValue(card, null) != null) typeName = tp.GetValue(card, null).ToString();
                if (typeName.IndexOf("Curse", StringComparison.OrdinalIgnoreCase) >= 0) s -= 1000.0;
                else if (typeName.IndexOf("Status", StringComparison.OrdinalIgnoreCase) >= 0) s -= 500.0;
            }
            catch { }
            try
            {
                PropertyInfo cp = card.GetType().GetProperty("Cost",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (cp != null && cp.GetValue(card, null) != null) s += Convert.ToDouble(cp.GetValue(card, null));
            }
            catch { }
            try
            {
                PropertyInfo up = card.GetType().GetProperty("IsUpgraded",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (up != null && up.GetValue(card, null) is bool && (bool)up.GetValue(card, null)) s += 20.0;
            }
            catch { }
            return s;
        }
    }

    public static class CookRestSiteOptionAi
    {
        private static int _takeOvers;
        public static int TakeOverCount { get { return _takeOvers; } }

        public static bool Prefix(CookRestSiteOption __instance, ref Task<bool> __result)
        {
            try
            {
                if (__instance == null) return true;
                Player owner = RestSiteAiOwnership.GetOwner(__instance);
                if (owner == null || !RestSiteAiOwnership.IsAiDriven(owner)) return true;
                if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(owner)) return true;
                _takeOvers++;
                __result = ExecuteAsync(owner);
                return false;
            }
            catch (Exception ex)
            {
                try { GD.PrintErr("[AiTeammate][Rest] cook-prefix-failed exception=" + ex); } catch { }
                __result = Task.FromResult(true);
                return false;
            }
        }

        public static async Task<bool> ExecuteAsync(Player owner)
        {
            try
            {
                if (owner == null) return true;
                int toRemove = 2, hpGain = 5;
                try
                {
                    FieldInfo rf = typeof(CookRestSiteOption).GetField("_cardsToRemove",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    FieldInfo hf = typeof(CookRestSiteOption).GetField("_maxHpGain",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (rf != null) toRemove = Convert.ToInt32(rf.GetValue(null));
                    if (hf != null) hpGain = Convert.ToInt32(hf.GetValue(null));
                }
                catch { }

                var deck = owner.Deck != null && owner.Deck.Cards != null
                    ? new List<object>(owner.Deck.Cards.Count) : new List<object>();
                var scores = new List<double>();
                if (owner.Deck != null && owner.Deck.Cards != null)
                {
                    for (int i = 0; i < owner.Deck.Cards.Count; i++)
                    {
                        deck.Add(owner.Deck.Cards[i]);
                        scores.Add(CookAiDecision.ScoreCard(owner.Deck.Cards[i]));
                    }
                }
                int[] picked = CookAiDecision.PickRemovalIndices(scores, toRemove);
                // Remove in reverse index order so earlier indices stay valid.
                System.Array.Reverse(picked);
                for (int i = 0; i < picked.Length; i++)
                {
                    object card = deck[picked[i]];
                    MethodInfo rm = FindCommand("CardPileCmd", "RemoveFromDeck", 2);
                    if (rm == null) break;
                    object task = rm.Invoke(null, new object[] { card, 1 });
                    await (Task)task;
                }
                if (hpGain > 0 && owner.Creature != null)
                {
                    MethodInfo gh = FindCommand("CreatureCmd", "GainMaxHp", 2);
                    if (gh != null) await (Task)gh.Invoke(null, new object[] { owner.Creature, (decimal)hpGain });
                }
                try { GD.Print("[AiTeammate][Rest] cook-auto ok owner=" + owner.NetId + " removed=" + picked.Length + " (no UI path)"); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                try { GD.PrintErr("[AiTeammate][Rest] cook-auto exception=" + ex); } catch { }
                return true;
            }
        }

        static MethodInfo FindCommand(string typeName, string methodName, int paramCount)
        {
            try
            {
                Assembly asm = typeof(RelicModel).Assembly;
                Type[] all = asm.GetTypes();
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] == null || all[i].Name != typeName) continue;
                    foreach (MethodInfo m in all[i].GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        if (m.Name != methodName) continue;
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length == paramCount) return m;
                    }
                }
            }
            catch { }
            return null;
        }
    }

    /// <summary>Pure safety-net decision used by ResolveP2RestSite (unit-tested).</summary>
    public static class RestSiteCompletionSafety
    {
        public static bool ShouldForceComplete(bool completionAlreadyDone, bool aiDriven, bool taskFaulted, bool taskTimedOut)
        {
            if (completionAlreadyDone || !aiDriven) return false;
            return taskFaulted || taskTimedOut;
        }
    }

    /// <summary>
    /// #5.174 Task 1.3 - last line of defence for the campfire black screen. The native Mend path
    /// parks `NTargetManager` inside StartTargeting/SelectionFinished; if an older assembly (or a
    /// mod/UI race) leaves a targeting session open, the room transition waits forever. While the
    /// AutoClimb harness owns the run (no human is targeting anything) any selection that stays open
    /// for >= 2s is cancelled so the room can settle.
    /// </summary>
    public static class RestTargetWatchdog
    {
        public const double DanglingSeconds = 2.0;

        private static DateTime _selectionStartedUtc = DateTime.MinValue;
        private static bool _wasInSelection;
        private static int _cancellations;

        public static int CancellationCount { get { return _cancellations; } }
        public static bool WasInSelection { get { return _wasInSelection; } }

        public static void Reset()
        {
            _selectionStartedUtc = DateTime.MinValue;
            _wasInSelection = false;
        }

        /// <summary>Pure decision helper (unit-tested): may we cancel now?</summary>
        public static bool ShouldCancel(bool inSelection, DateTime startedUtc, DateTime nowUtc)
        {
            if (!inSelection) return false;
            if (startedUtc == DateTime.MinValue) return false;
            return (nowUtc - startedUtc).TotalSeconds >= DanglingSeconds;
        }

        public static void Tick(string source)
        {
            try
            {
                if (!LocalDuoHost.IsAutoClimbP1Active) { _wasInSelection = false; return; }

                // Only inside the rest site: in combat the solver legitimately opens targeting.
                NRestSiteRoom room = NRestSiteRoom.Instance;
                if (room == null || !GodotObject.IsInstanceValid(room)) { _wasInSelection = false; return; }

                NTargetManager mgr = NTargetManager.Instance;
                if (mgr == null) { _wasInSelection = false; return; }

                bool inSelection = mgr.IsInSelection;
                DateTime now = DateTime.UtcNow;
                if (inSelection && !_wasInSelection) _selectionStartedUtc = now;

                if (ShouldCancel(inSelection, _selectionStartedUtc, now))
                {
                    _cancellations++;
                    _wasInSelection = false;
                    _selectionStartedUtc = DateTime.MinValue;
                    GD.PrintErr("[AiTeammate][Rest] watchdog cancelled dangling NTargetManager selection after "
                        + DanglingSeconds.ToString("F1") + "s source=" + (source != null ? source : "?"));
                    try { mgr.CancelTargeting(); } catch (Exception ex) { GD.PrintErr("[AiTeammate][Rest] watchdog CancelTargeting failed: " + ex.Message); }
                    return;
                }

                _wasInSelection = inSelection;
            }
            catch { }
        }
    }

    /// <summary>Registers the three rest-site hooks. Called from the mod bootstrap.</summary>
    public static class RestSiteOptionPatches
    {
        public static bool Registered;

        public static void Init(Harmony harmony)
        {
            if (harmony == null || Registered) return;
            try
            {
                System.Reflection.MethodInfo mend = AccessTools.Method(typeof(MendRestSiteOption), "OnSelect", Type.EmptyTypes);
                if (mend != null)
                {
                    harmony.Patch(mend,
                        new HarmonyMethod(typeof(MendRestSiteOptionAutoTarget), "Prefix"),
                        new HarmonyMethod(typeof(MendRestSiteOptionAutoTarget), "CleanupPostfix"));
                    GD.Print("[AiTeammate] Patched MendRestSiteOption.OnSelect (AI auto-target + hybrid CleanupPostfix).");
                }
                else GD.PrintErr("[AiTeammate] INIT-FAIL: MendRestSiteOption.OnSelect not found");

                System.Reflection.MethodInfo evolve = AccessTools.Method(typeof(EvolveRestSiteOption), "OnSelect", Type.EmptyTypes);
                if (evolve != null)
                {
                    harmony.Patch(evolve, new HarmonyMethod(typeof(EvolveRestSiteOptionAi), "Prefix"), null);
                    GD.Print("[AiTeammate] Patched EvolveRestSiteOption.OnSelect (AI model-only evolve, no UI).");
                }
                else GD.PrintErr("[AiTeammate] INIT-FAIL: EvolveRestSiteOption.OnSelect not found");

                // #5.181 Task 1.1: AnimateRelic Prefix (Priority.First, ahead of third-party patches)
                // + Finalizer. This is the direct root-cause fix for the Dig/Hatch black screen.
                try
                {
                    System.Reflection.MethodInfo animate = AccessTools.Method(
                        typeof(MegaCrit.Sts2.Core.Nodes.Relics.NRelicInventory), "AnimateRelic");
                    if (animate != null)
                    {
                        harmony.Patch(animate,
                            new HarmonyMethod(typeof(NRelicInventoryAnimateRelicGuard), "Prefix"),
                            null, null,
                            new HarmonyMethod(typeof(NRelicInventoryAnimateRelicGuard), "Finalizer"));
                        GD.Print("[AiTeammate] Patched NRelicInventory.AnimateRelic (missing-holder guard + finalizer).");
                    }
                    else GD.PrintErr("[AiTeammate] INIT-FAIL: NRelicInventory.AnimateRelic not found");
                }
                catch (Exception ex)
                {
                    GD.PrintErr("[AiTeammate] INIT-FAIL: AnimateRelic guard: " + ex.Message);
                }

                // #5.181 Task 1.2: UI-free AI paths for every quest-critical rest option that can
                // reach a TaskCompletionSource. Lift / Kindle / Restore are already pure model
                // mutations in sts2.dll IL (no node/UI lookup) and need no prefix.
                RegisterAiPrefix("DigRestSiteOption", typeof(DigRestSiteOption), harmony);
                RegisterAiPrefix("HatchRestSiteOption", typeof(HatchRestSiteOption), harmony);
                RegisterAiPrefix("CookRestSiteOption", typeof(CookRestSiteOption), harmony);

                Registered = true;
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate] INIT-FAIL: RestSiteOptionPatches: " + ex);
            }
        }

        static void RegisterAiPrefix(string label, Type optionType, Harmony harmony)
        {
            try
            {
                Harmony h = harmony;
                if (h == null) return;
                System.Reflection.MethodInfo onSelect = AccessTools.Method(optionType, "OnSelect", Type.EmptyTypes);
                if (onSelect == null) { GD.PrintErr("[AiTeammate] INIT-FAIL: " + label + ".OnSelect not found"); return; }
                Type guard = label == "DigRestSiteOption" ? typeof(DigRestSiteOptionAi)
                           : label == "HatchRestSiteOption" ? typeof(HatchRestSiteOptionAi)
                           : typeof(CookRestSiteOptionAi);
                h.Patch(onSelect, new HarmonyMethod(guard, "Prefix"), null);
                GD.Print("[AiTeammate] Patched " + label + ".OnSelect (AI UI-free path).");
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate] INIT-FAIL: " + label + " AI prefix: " + ex.Message);
            }
        }
    }
}
