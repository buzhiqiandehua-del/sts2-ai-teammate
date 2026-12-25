// Directive #6.0.3 — v1.6.0 Stage 0 PR-2: env-gated 4P combat value sample exporter.
//
// Zero-overhead & zero-intrusion guarantees:
//   - When AITEAMMATE_EXPORT_4P_SAMPLES is unset or not "1"/"true" (case-insensitive),
//     IsEnabled is false and every entry point returns on line 1 (0 heap alloc, 0 file I/O).
//   - Single-player (party_size < 2) never samples.
//   - Strict C# 5 syntax (csc.exe v4.0.319). Zero empty catch blocks. Zero hot-path reflection.
//   - Writes one line per sample to samples_<split>_pid<ProcessId>.jsonl on clean win/lose only.
//   - Discards abandoned / stall / interrupted battles without touching disk.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    public static class CoopValueSampleExporter6_0
    {
        public const int SchemaVersion = 1;
        public const string EnvEnable = "AITEAMMATE_EXPORT_4P_SAMPLES";
        public const string EnvDir = "AITEAMMATE_EXPORT_4P_SAMPLES_DIR";
        public const string EnvSplit = "AITEAMMATE_EXPORT_4P_SPLIT";
        public const string EnvSeedFallback = "AITEAMMATE_HEADLESS_SEED";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly object _lock = new object();

        // Cached env state: -1 = uninitialized, 0 = disabled, 1 = enabled.
        private static int _enabledCache = -1;
        private static string _cachedDir = null;
        private static string _cachedSplit = null;
        private static string _cachedOutPath = null;

        private static string _activeBattleId = "";
        private static int _firstDeathSlot = -1;
        private static readonly List<PendingSample> _pending = new List<PendingSample>(64);
        private static readonly HashSet<string> _seenActorKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> _seenRoundKeys = new HashSet<string>(StringComparer.Ordinal);
        private static int _errorLogCount = 0;
        private const int MaxErrorLogs = 16;

        private sealed class PendingSample
        {
            public string BattleId;
            public string Split;
            public string Seed;
            public int Act;
            public int Floor;
            public string RoomType;
            public string EncounterId;
            public int PartySize;
            public int Round;
            public string Phase;
            public int ActorSlot;
            public int NnueActorSlot;
            public string ActorChar;
            public float[] Nnue56;
            public string AlliesJson;
            public string EnemiesJson;
            public int TeamHpNow;
            public int TeamMaxHp;
            public int ActorHpNow;
            public int AliveCountNow;
        }

        public static bool IsEnabled
        {
            get
            {
                int c = _enabledCache;
                if (c >= 0) return c == 1;
                return InitEnvCache();
            }
        }

        internal static void ResetEnvCacheForTests()
        {
            lock (_lock)
            {
                _enabledCache = -1;
                _cachedDir = null;
                _cachedSplit = null;
                _cachedOutPath = null;
                _activeBattleId = "";
                _firstDeathSlot = -1;
                _pending.Clear();
                _seenActorKeys.Clear();
                _seenRoundKeys.Clear();
                _errorLogCount = 0;
            }
        }

        internal static int PendingCountForTests
        {
            get { lock (_lock) { return _pending.Count; } }
        }

        internal static string ResolveOutputPathForTests()
        {
            if (!IsEnabled) return "";
            lock (_lock)
            {
                return _cachedOutPath ?? "";
            }
        }

        private static bool InitEnvCache()
        {
            lock (_lock)
            {
                if (_enabledCache >= 0) return _enabledCache == 1;
                bool on = false;
                try
                {
                    string raw = Environment.GetEnvironmentVariable(EnvEnable);
                    if (!string.IsNullOrEmpty(raw))
                    {
                        string trimmed = raw.Trim();
                        on = string.Equals(trimmed, "1", StringComparison.Ordinal)
                            || string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase);
                    }
                    if (on)
                    {
                        string dir = Environment.GetEnvironmentVariable(EnvDir);
                        if (string.IsNullOrEmpty(dir) || dir.Trim().Length == 0)
                        {
                            dir = Path.Combine(Directory.GetCurrentDirectory(), "scratch", "v16_samples");
                        }
                        else
                        {
                            dir = dir.Trim();
                        }
                        string split = Environment.GetEnvironmentVariable(EnvSplit);
                        if (string.IsNullOrEmpty(split) || split.Trim().Length == 0)
                        {
                            split = "train";
                        }
                        else
                        {
                            split = SanitizeSplitLabel(split.Trim());
                        }
                        int pid = 0;
                        try
                        {
                            pid = Process.GetCurrentProcess().Id;
                        }
                        catch (Exception pidEx)
                        {
                            LogThrottled("GetProcessId failed: " + pidEx.Message);
                        }
                        _cachedDir = dir;
                        _cachedSplit = split;
                        _cachedOutPath = Path.Combine(dir, "samples_" + split + "_pid" + pid.ToString(CultureInfo.InvariantCulture) + ".jsonl");
                    }
                }
                catch (Exception ex)
                {
                    on = false;
                    LogThrottled("InitEnvCache failed: " + ex.Message);
                }
                _enabledCache = on ? 1 : 0;
                return on;
            }
        }

        private static string SanitizeSplitLabel(string split)
        {
            StringBuilder sb = new StringBuilder(split.Length);
            for (int i = 0; i < split.Length; i++)
            {
                char ch = split[i];
                if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z')
                    || (ch >= '0' && ch <= '9') || ch == '_' || ch == '-')
                {
                    sb.Append(ch);
                }
                else
                {
                    sb.Append('_');
                }
            }
            return sb.Length > 0 ? sb.ToString() : "train";
        }

        private static void LogThrottled(string msg)
        {
            if (_errorLogCount >= MaxErrorLogs) return;
            _errorLogCount++;
            try
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][SampleExp] " + msg);
            }
            catch (Exception)
            {
                // Avoid recursive failure if logging itself throws during teardown.
                return;
            }
        }

        private static float SanitizeFloat(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return 0f;
            return v;
        }

        private static double SanitizeDouble(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return 0.0;
            return v;
        }

        private static string FmtFloat(float v)
        {
            return SanitizeFloat(v).ToString("0.######", CultureInfo.InvariantCulture);
        }

        private static string FmtDouble(double v)
        {
            return SanitizeDouble(v).ToString("0.######", CultureInfo.InvariantCulture);
        }

        public static void OnBattleStart(string battleId, CombatState cs)
        {
            if (!IsEnabled) return;
            lock (_lock)
            {
                _activeBattleId = battleId ?? "";
                _firstDeathSlot = -1;
                _pending.Clear();
                _seenActorKeys.Clear();
                _seenRoundKeys.Clear();
            }
        }

        public static void OnActorTurnEnd(CombatState cs, Player actor, int round)
        {
            if (!IsEnabled) return;
            if (cs == null || cs.Players == null || cs.Players.Count < 2) return;
            if (actor == null) return;

            try
            {
                int actorSlot = ResolvePlayerSlot(cs, actor);
                if (actorSlot < 0) return;

                int effectiveRound = ResolveEffectiveRound(cs, round);
                bool emitActor = false;
                bool emitRound = false;
                int roundNnueSlot = -1;
                string battleId;
                string split;

                lock (_lock)
                {
                    if (string.IsNullOrEmpty(_activeBattleId))
                    {
                        _activeBattleId = Guid.NewGuid().ToString("N").Substring(0, 8);
                    }
                    battleId = _activeBattleId;
                    split = _cachedSplit ?? "train";

                    TrackFirstDeathLocked(cs);

                    string actorKey = battleId + "|" + effectiveRound.ToString(CultureInfo.InvariantCulture)
                        + "|" + actorSlot.ToString(CultureInfo.InvariantCulture) + "|actor_turn_end";
                    if (_seenActorKeys.Add(actorKey))
                    {
                        emitActor = true;
                    }

                    string roundKey = battleId + "|" + effectiveRound.ToString(CultureInfo.InvariantCulture) + "|round_end";
                    if (!_seenRoundKeys.Contains(roundKey) && AreAllAlivePlayersReady(cs, actorSlot, out roundNnueSlot))
                    {
                        _seenRoundKeys.Add(roundKey);
                        emitRound = true;
                    }
                }

                if (!emitActor && !emitRound) return;

                if (emitActor)
                {
                    PendingSample sActor = CaptureSample(battleId, split, cs, actor, actorSlot, actorSlot, effectiveRound, "actor_turn_end", actorSlot);
                    if (sActor != null)
                    {
                        lock (_lock)
                        {
                            if (string.Equals(_activeBattleId, battleId, StringComparison.Ordinal))
                            {
                                _pending.Add(sActor);
                            }
                        }
                    }
                }

                if (emitRound && roundNnueSlot >= 0 && roundNnueSlot < cs.Players.Count)
                {
                    Player roundViewActor = cs.Players[roundNnueSlot];
                    if (roundViewActor != null)
                    {
                        PendingSample sRound = CaptureSample(battleId, split, cs, roundViewActor, -1, roundNnueSlot, effectiveRound, "round_end", actorSlot);
                        if (sRound != null)
                        {
                            lock (_lock)
                            {
                                if (string.Equals(_activeBattleId, battleId, StringComparison.Ordinal))
                                {
                                    _pending.Add(sRound);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogThrottled("OnActorTurnEnd failed: " + ex.Message);
            }
        }

        public static void OnBattleEnd(string battleId, string resolvedResult, CombatState cs)
        {
            if (!IsEnabled) return;

            List<PendingSample> snapshot = null;
            string outDir = null;
            string outPath = null;
            bool isClean = string.Equals(resolvedResult, "win", StringComparison.Ordinal)
                || string.Equals(resolvedResult, "lose", StringComparison.Ordinal);

            lock (_lock)
            {
                if (!isClean)
                {
                    _pending.Clear();
                    _seenActorKeys.Clear();
                    _seenRoundKeys.Clear();
                    _activeBattleId = "";
                    _firstDeathSlot = -1;
                    return;
                }

                if (_pending.Count == 0)
                {
                    _seenActorKeys.Clear();
                    _seenRoundKeys.Clear();
                    _activeBattleId = "";
                    _firstDeathSlot = -1;
                    return;
                }

                snapshot = new List<PendingSample>(_pending);
                _pending.Clear();
                _seenActorKeys.Clear();
                _seenRoundKeys.Clear();
                _activeBattleId = "";
                _firstDeathSlot = -1;
                outDir = _cachedDir;
                outPath = _cachedOutPath;
            }

            try
            {
                if (string.IsNullOrEmpty(outDir) || string.IsNullOrEmpty(outPath)) return;

                int fightWon = string.Equals(resolvedResult, "win", StringComparison.Ordinal) ? 1 : 0;

                int maxSampleRound = 1;
                int fallbackPartySize = 0;
                for (int i = 0; i < snapshot.Count; i++)
                {
                    if (snapshot[i].Round > maxSampleRound) maxSampleRound = snapshot[i].Round;
                    if (snapshot[i].PartySize > fallbackPartySize) fallbackPartySize = snapshot[i].PartySize;
                }

                int endRound = maxSampleRound;
                if (cs != null && cs.RoundNumber > endRound) endRound = cs.RoundNumber;

                int playerCount = (cs != null && cs.Players != null) ? cs.Players.Count : fallbackPartySize;
                if (playerCount < 0) playerCount = 0;
                int[] slotHpEnd = new int[playerCount];
                int teamHpEnd = 0;
                int aliveCountEnd = 0;
                float minAllyHpRatioEnd = 1f;
                bool hasAnyPlayer = false;

                if (cs != null && cs.Players != null)
                {
                    for (int i = 0; i < cs.Players.Count; i++)
                    {
                        Player pl = cs.Players[i];
                        if (pl == null || pl.Creature == null)
                        {
                            slotHpEnd[i] = 0;
                            minAllyHpRatioEnd = 0f;
                            continue;
                        }
                        hasAnyPlayer = true;
                        int hp = Math.Max(0, pl.Creature.CurrentHp);
                        int maxHp = Math.Max(1, pl.Creature.MaxHp);
                        bool alive = pl.Creature.IsAlive && hp > 0;
                        if (!alive) hp = 0;
                        slotHpEnd[i] = hp;
                        teamHpEnd += hp;
                        if (alive) aliveCountEnd++;
                        float ratio = (float)hp / (float)maxHp;
                        if (ratio < 0f) ratio = 0f;
                        if (ratio > 1f) ratio = 1f;
                        if (ratio < minAllyHpRatioEnd) minAllyHpRatioEnd = ratio;
                    }
                }
                if (!hasAnyPlayer)
                {
                    minAllyHpRatioEnd = 0f;
                }
                minAllyHpRatioEnd = SanitizeFloat(minAllyHpRatioEnd);

                StringBuilder sb = new StringBuilder(snapshot.Count * 1024);
                for (int i = 0; i < snapshot.Count; i++)
                {
                    PendingSample s = snapshot[i];
                    int remTurns = Math.Max(0, endRound - s.Round);
                    int teamHpLossRem = Math.Max(0, s.TeamHpNow - teamHpEnd);
                    int teamNetHpDelta = teamHpEnd - s.TeamHpNow;
                    int viewSlot = s.ActorSlot >= 0 ? s.ActorSlot : s.NnueActorSlot;
                    int actorHpEnd = (viewSlot >= 0 && viewSlot < slotHpEnd.Length) ? slotHpEnd[viewSlot] : 0;
                    int selfHpLossRem = Math.Max(0, s.ActorHpNow - actorHpEnd);
                    int alliesDiedAfter = Math.Max(0, s.AliveCountNow - aliveCountEnd);

                    AppendSampleJsonLine(
                        sb, s, fightWon, remTurns, teamHpLossRem,
                        teamNetHpDelta, selfHpLossRem, alliesDiedAfter, minAllyHpRatioEnd);
                    sb.Append('\n');
                }

                if (!Directory.Exists(outDir))
                {
                    Directory.CreateDirectory(outDir);
                }
                File.AppendAllText(outPath, sb.ToString(), Utf8NoBom);
            }
            catch (Exception ex)
            {
                LogThrottled("OnBattleEnd flush failed: " + ex.Message);
            }
        }

        private static void AppendSampleJsonLine(
            StringBuilder sb,
            PendingSample s,
            int fightWon,
            int remainingTurns,
            int teamHpLossRemaining,
            int teamNetHpDelta,
            int selfHpLossRemaining,
            int alliesDiedAfter,
            float minAllyHpRatioEnd)
        {
            sb.Append("{\"schema_ver\":").Append(SchemaVersion)
              .Append(",\"split\":\"").Append(BattleTraceRecorder.EscapeJson(s.Split))
              .Append("\",\"battle_id\":\"").Append(BattleTraceRecorder.EscapeJson(s.BattleId))
              .Append("\",\"seed\":\"").Append(BattleTraceRecorder.EscapeJson(s.Seed))
              .Append("\",\"act\":").Append(s.Act)
              .Append(",\"floor\":").Append(s.Floor)
              .Append(",\"room_type\":\"").Append(BattleTraceRecorder.EscapeJson(s.RoomType))
              .Append("\",\"encounter_id\":\"").Append(BattleTraceRecorder.EscapeJson(s.EncounterId))
              .Append("\",\"party_size\":").Append(s.PartySize)
              .Append(",\"round\":").Append(s.Round)
              .Append(",\"phase\":\"").Append(BattleTraceRecorder.EscapeJson(s.Phase))
              .Append("\",\"actor_slot\":").Append(s.ActorSlot)
              .Append(",\"nnue_actor_slot\":").Append(s.NnueActorSlot)
              .Append(",\"actor_char\":\"").Append(BattleTraceRecorder.EscapeJson(s.ActorChar))
              .Append("\",\"nnue56\":[");

            if (s.Nnue56 != null)
            {
                for (int i = 0; i < s.Nnue56.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(FmtFloat(s.Nnue56[i]));
                }
            }
            sb.Append("],\"allies\":").Append(s.AlliesJson)
              .Append(",\"enemies\":").Append(s.EnemiesJson)
              .Append(",\"team_hp_now\":").Append(s.TeamHpNow)
              .Append(",\"team_max_hp\":").Append(s.TeamMaxHp)
              .Append(",\"actor_hp_now\":").Append(s.ActorHpNow)
              .Append(",\"alive_count_now\":").Append(s.AliveCountNow)
              .Append(",\"fight_won\":").Append(fightWon)
              .Append(",\"remaining_turns\":").Append(remainingTurns)
              .Append(",\"team_hp_loss_remaining\":").Append(teamHpLossRemaining)
              .Append(",\"team_net_hp_delta\":").Append(teamNetHpDelta)
              .Append(",\"self_hp_loss_remaining\":").Append(selfHpLossRemaining)
              .Append(",\"allies_died_after\":").Append(alliesDiedAfter)
              .Append(",\"min_ally_hp_ratio_end\":").Append(FmtFloat(minAllyHpRatioEnd))
              .Append('}');
        }

        private static PendingSample CaptureSample(
            string battleId,
            string split,
            CombatState cs,
            Player viewActor,
            int actorSlot,
            int nnueActorSlot,
            int round,
            string phase,
            int assumeReadySlot)
        {
            int partySize = cs.Players.Count;
            string seed = ResolveSeed();
            int act = 0;
            int floor = 0;
            string roomType = "monster";
            string encounterId = "";
            ResolveRunMeta(cs, out act, out floor, out roomType, out encounterId);

            int actorEnergy = 0;
            if (viewActor.PlayerCombatState != null)
            {
                actorEnergy = Math.Max(0, viewActor.PlayerCombatState.Energy);
            }

            int actorRawInc = 0;
            int actorNetInc = 0;
            try
            {
                CombatCrossAttnReranker5_226.EstimatePlayerIncomingAndNetDamage(cs, viewActor, null, out actorRawInc, out actorNetInc);
            }
            catch (Exception ex)
            {
                LogThrottled("EstimatePlayerIncomingAndNetDamage(actor) failed: " + ex.Message);
            }

            bool boardCleared = true;
            if (cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e != null && e.IsAlive && e.CurrentHp > 0)
                    {
                        boardCleared = false;
                        break;
                    }
                }
            }

            float[] nnue56 = new float[CombatNnueEvaluator5_193.InputDim];
            try
            {
                CombatNnueEvaluator5_193.ExtractFeatures(
                    cs, viewActor, null, actorEnergy, actorNetInc, actorRawInc, boardCleared, boardCleared, nnue56);
                for (int i = 0; i < nnue56.Length; i++)
                {
                    nnue56[i] = SanitizeFloat(nnue56[i]);
                }
            }
            catch (Exception ex)
            {
                LogThrottled("ExtractFeatures failed: " + ex.Message);
            }

            int teamHpNow = 0;
            int teamMaxHp = 0;
            int aliveCountNow = 0;
            int actorHpNow = 0;
            StringBuilder alliesSb = new StringBuilder(partySize * 256);
            alliesSb.Append('[');
            List<Creature> aliveTargets = new List<Creature>(partySize);
            for (int i = 0; i < partySize; i++)
            {
                Player pl = cs.Players[i];
                if (i > 0) alliesSb.Append(',');
                int hp = 0, maxHp = 0, block = 0, energy = 0, stars = 0;
                int handN = 0, drawN = 0, discardN = 0, exhaustN = 0, deckN = 0, potionsN = 0;
                int ready = 0, alive = 0, rawInc = 0, netInc = 0;
                int str = 0, dex = 0, focus = 0, vuln = 0, weak = 0, frail = 0;
                int artifact = 0, plated = 0, thorns = 0, poison = 0, ostyHp = 0, orbsN = 0;
                string charId = "";

                if (pl != null)
                {
                    if (pl.Character != null && pl.Character.Id != null)
                    {
                        charId = pl.Character.Id.Entry ?? "";
                    }
                    if (pl.Creature != null)
                    {
                        maxHp = Math.Max(0, pl.Creature.MaxHp);
                        hp = Math.Max(0, pl.Creature.CurrentHp);
                        block = Math.Max(0, pl.Creature.Block);
                        alive = (pl.Creature.IsAlive && hp > 0) ? 1 : 0;
                        if (alive == 0) hp = 0;
                        teamHpNow += hp;
                        teamMaxHp += maxHp;
                        if (alive == 1)
                        {
                            aliveCountNow++;
                            aliveTargets.Add(pl.Creature);
                        }
                        if (i == nnueActorSlot)
                        {
                            actorHpNow = hp;
                        }
                        try
                        {
                            str = LearnedValueStore.GetPowerAmount(pl.Creature, "STRENGTH");
                            dex = LearnedValueStore.GetPowerAmount(pl.Creature, "DEXTERITY");
                            focus = LearnedValueStore.GetPowerAmount(pl.Creature, "FOCUS");
                            vuln = LearnedValueStore.GetPowerAmountExact(pl.Creature, "VULNERABLE_POWER", "VulnerablePower");
                            weak = LearnedValueStore.GetPowerAmountExact(pl.Creature, "WEAK_POWER", "WeakPower");
                            frail = LearnedValueStore.GetPowerAmountExact(pl.Creature, "FRAIL_POWER", "FrailPower");
                            artifact = LearnedValueStore.GetPowerAmountExact(pl.Creature, "ARTIFACT_POWER", "ArtifactPower");
                            plated = LearnedValueStore.GetPowerAmountExact(pl.Creature, "PLATED_ARMOR_POWER", "PlatedArmorPower");
                            thorns = LearnedValueStore.GetPowerAmountExact(pl.Creature, "THORNS_POWER", "ThornsPower");
                            poison = LearnedValueStore.GetPowerAmountExact(pl.Creature, "POISON_POWER", "PoisonPower");
                        }
                        catch (Exception ex)
                        {
                            LogThrottled("ally power read failed: " + ex.Message);
                        }
                    }
                    if (pl.PlayerCombatState != null)
                    {
                        PlayerCombatState pcs = pl.PlayerCombatState;
                        energy = Math.Max(0, pcs.Energy);
                        if (pcs.Hand != null && pcs.Hand.Cards != null) handN = pcs.Hand.Cards.Count;
                        if (pcs.DrawPile != null && pcs.DrawPile.Cards != null) drawN = pcs.DrawPile.Cards.Count;
                        if (pcs.DiscardPile != null && pcs.DiscardPile.Cards != null) discardN = pcs.DiscardPile.Cards.Count;
                        if (pcs.ExhaustPile != null && pcs.ExhaustPile.Cards != null) exhaustN = pcs.ExhaustPile.Cards.Count;
                        if (pcs.OrbQueue != null && pcs.OrbQueue.Orbs != null) orbsN = pcs.OrbQueue.Orbs.Count;
                    }
                    if (pl.Deck != null && pl.Deck.Cards != null) deckN = pl.Deck.Cards.Count;
                    if (pl.PotionSlots != null)
                    {
                        for (int pi = 0; pi < pl.PotionSlots.Count; pi++)
                        {
                            if (pl.PotionSlots[pi] != null) potionsN++;
                        }
                    }
                    try { stars = Math.Max(0, LearnedValueStore.GetActorAvailableStars(pl, null)); }
                    catch (Exception ex) { LogThrottled("GetActorAvailableStars failed: " + ex.Message); }
                    try { ostyHp = Math.Max(0, LearnedValueStore.GetActorOstyHp(pl, null)); }
                    catch (Exception ex) { LogThrottled("GetActorOstyHp failed: " + ex.Message); }

                    if (alive == 1)
                    {
                        if (i == assumeReadySlot || TurnCoordinator.GetPlayerReadyToEndTurn(pl)) ready = 1;
                        if (i == nnueActorSlot)
                        {
                            rawInc = actorRawInc;
                            netInc = actorNetInc;
                        }
                        else
                        {
                            try
                            {
                                CombatCrossAttnReranker5_226.EstimatePlayerIncomingAndNetDamage(cs, pl, null, out rawInc, out netInc);
                            }
                            catch (Exception ex)
                            {
                                LogThrottled("EstimatePlayerIncomingAndNetDamage(ally) failed: " + ex.Message);
                            }
                        }
                    }
                }

                alliesSb.Append("{\"slot\":").Append(i)
                    .Append(",\"char_id\":\"").Append(BattleTraceRecorder.EscapeJson(charId))
                    .Append("\",\"alive\":").Append(alive)
                    .Append(",\"hp\":").Append(hp)
                    .Append(",\"max_hp\":").Append(maxHp)
                    .Append(",\"block\":").Append(block)
                    .Append(",\"energy\":").Append(energy)
                    .Append(",\"stars\":").Append(stars)
                    .Append(",\"hand_n\":").Append(handN)
                    .Append(",\"draw_n\":").Append(drawN)
                    .Append(",\"discard_n\":").Append(discardN)
                    .Append(",\"exhaust_n\":").Append(exhaustN)
                    .Append(",\"deck_n\":").Append(deckN)
                    .Append(",\"potions_n\":").Append(potionsN)
                    .Append(",\"ready_end_turn\":").Append(ready)
                    .Append(",\"net_incoming\":").Append(netInc)
                    .Append(",\"raw_incoming\":").Append(rawInc)
                    .Append(",\"str\":").Append(str)
                    .Append(",\"dex\":").Append(dex)
                    .Append(",\"focus\":").Append(focus)
                    .Append(",\"vuln\":").Append(vuln)
                    .Append(",\"weak\":").Append(weak)
                    .Append(",\"frail\":").Append(frail)
                    .Append(",\"artifact\":").Append(artifact)
                    .Append(",\"plated\":").Append(plated)
                    .Append(",\"thorns\":").Append(thorns)
                    .Append(",\"poison\":").Append(poison)
                    .Append(",\"osty_hp\":").Append(ostyHp)
                    .Append(",\"orbs_n\":").Append(orbsN)
                    .Append('}');
            }
            alliesSb.Append(']');

            StringBuilder enemiesSb = new StringBuilder(512);
            enemiesSb.Append('[');
            bool firstEnemy = true;
            if (cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    if (!firstEnemy) enemiesSb.Append(',');
                    firstEnemy = false;

                    string monsterId = "";
                    int eHp = Math.Max(0, e.CurrentHp);
                    int eMaxHp = Math.Max(0, e.MaxHp);
                    int eBlock = Math.Max(0, e.Block);
                    double intentDmgTotal = 0.0;
                    int intentHits = 0;
                    int intentIsAttack = 0;
                    int eStr = 0, eVuln = 0, eWeak = 0, ePoison = 0, eDoom = 0;
                    int eArtifact = 0, eThorns = 0, hasReviveOrPhase = 0;

                    if (e.Monster != null)
                    {
                        if (e.Monster.Id != null) monsterId = e.Monster.Id.Entry ?? "";
                        try
                        {
                            if (e.Monster.NextMove != null && e.Monster.NextMove.Intents != null)
                            {
                                for (int ii = 0; ii < e.Monster.NextMove.Intents.Count; ii++)
                                {
                                    AttackIntent ai = e.Monster.NextMove.Intents[ii] as AttackIntent;
                                    if (ai == null) continue;
                                    intentIsAttack = 1;
                                    intentHits += Math.Max(1, ai.Repeats);
                                    intentDmgTotal += LearnedValueStore.ComputeEnemyAttackIntentDamage(ai, aliveTargets, e, false, false);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            LogThrottled("enemy intent read failed: " + ex.Message);
                        }
                    }

                    try
                    {
                        eStr = LearnedValueStore.GetPowerAmount(e, "STRENGTH");
                        eVuln = LearnedValueStore.GetPowerAmountExact(e, "VULNERABLE_POWER", "VulnerablePower");
                        eWeak = LearnedValueStore.GetPowerAmountExact(e, "WEAK_POWER", "WeakPower");
                        ePoison = LearnedValueStore.GetPowerAmountExact(e, "POISON_POWER", "PoisonPower");
                        eDoom = (int)Math.Max(0, Math.Round((double)LearnedValueStore.GetCreatureTotalDoom(e, null)));
                        eArtifact = LearnedValueStore.GetPowerAmountExact(e, "ARTIFACT_POWER", "ArtifactPower");
                        eThorns = LearnedValueStore.GetPowerAmountExact(e, "THORNS_POWER", "ThornsPower");
                        hasReviveOrPhase = CoopIntentBlackboard5_320.HasReviveOrMultiPhaseProtection(e) ? 1 : 0;
                    }
                    catch (Exception ex)
                    {
                        LogThrottled("enemy power read failed: " + ex.Message);
                    }

                    enemiesSb.Append("{\"idx\":").Append(i)
                        .Append(",\"monster_id\":\"").Append(BattleTraceRecorder.EscapeJson(monsterId))
                        .Append("\",\"hp\":").Append(eHp)
                        .Append(",\"max_hp\":").Append(eMaxHp)
                        .Append(",\"block\":").Append(eBlock)
                        .Append(",\"intent_dmg_total\":").Append(FmtDouble(intentDmgTotal))
                        .Append(",\"intent_hits\":").Append(intentHits)
                        .Append(",\"intent_is_attack\":").Append(intentIsAttack)
                        .Append(",\"str\":").Append(eStr)
                        .Append(",\"vuln\":").Append(eVuln)
                        .Append(",\"weak\":").Append(eWeak)
                        .Append(",\"poison\":").Append(ePoison)
                        .Append(",\"doom\":").Append(eDoom)
                        .Append(",\"artifact\":").Append(eArtifact)
                        .Append(",\"thorns\":").Append(eThorns)
                        .Append(",\"has_revive_or_phase\":").Append(hasReviveOrPhase)
                        .Append('}');
                }
            }
            enemiesSb.Append(']');

            string actorChar = "";
            if (viewActor.Character != null && viewActor.Character.Id != null)
            {
                actorChar = viewActor.Character.Id.Entry ?? "";
            }

            PendingSample s = new PendingSample();
            s.BattleId = battleId;
            s.Split = split;
            s.Seed = seed;
            s.Act = act;
            s.Floor = floor;
            s.RoomType = roomType;
            s.EncounterId = encounterId;
            s.PartySize = partySize;
            s.Round = round;
            s.Phase = phase;
            s.ActorSlot = actorSlot;
            s.NnueActorSlot = nnueActorSlot;
            s.ActorChar = actorChar;
            s.Nnue56 = nnue56;
            s.AlliesJson = alliesSb.ToString();
            s.EnemiesJson = enemiesSb.ToString();
            s.TeamHpNow = teamHpNow;
            s.TeamMaxHp = teamMaxHp;
            s.ActorHpNow = actorHpNow;
            s.AliveCountNow = aliveCountNow;
            return s;
        }

        private static int ResolvePlayerSlot(CombatState cs, Player actor)
        {
            if (cs == null || cs.Players == null || actor == null) return -1;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player pl = cs.Players[i];
                if (pl == null) continue;
                if (object.ReferenceEquals(pl, actor) || (pl.NetId != 0UL && pl.NetId == actor.NetId))
                {
                    return i;
                }
            }
            return -1;
        }

        private static int ResolveEffectiveRound(CombatState cs, int round)
        {
            if (round > 0) return round;
            if (cs != null && cs.RoundNumber > 0) return cs.RoundNumber;
            return 1;
        }

        private static void TrackFirstDeathLocked(CombatState cs)
        {
            if (_firstDeathSlot >= 0 || cs == null || cs.Players == null) return;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player pl = cs.Players[i];
                if (pl != null && pl.Creature != null && (!pl.Creature.IsAlive || pl.Creature.CurrentHp <= 0))
                {
                    _firstDeathSlot = i;
                    return;
                }
            }
        }

        private static bool AreAllAlivePlayersReady(CombatState cs, int assumeReadySlot, out int firstAliveSlot)
        {
            firstAliveSlot = -1;
            if (cs == null || cs.Players == null || cs.Players.Count == 0) return false;
            int aliveCount = 0;
            bool allReady = true;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player pl = cs.Players[i];
                if (pl == null || pl.Creature == null || !pl.Creature.IsAlive || pl.Creature.CurrentHp <= 0) continue;
                if (firstAliveSlot < 0) firstAliveSlot = i;
                aliveCount++;
                if (i == assumeReadySlot) continue;
                if (!TurnCoordinator.GetPlayerReadyToEndTurn(pl))
                {
                    allReady = false;
                }
            }
            return aliveCount > 0 && allReady;
        }

        private static string ResolveSeed()
        {
            try
            {
                int numericSeed;
                string headlessSeed = HeadlessClimbRuntime.ResolveSeedForRun(out numericSeed);
                if (!string.IsNullOrEmpty(headlessSeed))
                {
                    return headlessSeed;
                }
            }
            catch (Exception ex)
            {
                LogThrottled("ResolveSeed(Headless) failed: " + ex.Message);
            }

            try
            {
                RunManager rm = RunManager.Instance;
                RunState rs = rm != null ? rm.DebugOnlyGetState() : null;
                if (rs != null && rs.get_Rng() != null)
                {
                    string s = rs.get_Rng().StringSeed;
                    if (!string.IsNullOrEmpty(s)) return s;
                    return rs.get_Rng().Seed.ToString(CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ex)
            {
                LogThrottled("ResolveSeed(RunManager) failed: " + ex.Message);
            }

            try
            {
                string envSeed = Environment.GetEnvironmentVariable(EnvSeedFallback);
                if (!string.IsNullOrEmpty(envSeed)) return envSeed.Trim();
            }
            catch (Exception ex)
            {
                LogThrottled("ResolveSeed(env) failed: " + ex.Message);
            }
            return "";
        }

        private static void ResolveRunMeta(CombatState cs, out int act, out int floor, out string roomType, out string encounterId)
        {
            act = 0;
            floor = 0;
            roomType = "monster";
            encounterId = "";
            string rawRoom = "";

            try
            {
                RunManager rm = RunManager.Instance;
                RunState rs = rm != null ? rm.DebugOnlyGetState() : null;
                if (rs != null)
                {
                    act = rs.CurrentActIndex + 1;
                    floor = rs.TotalFloor;
                    if (rs.CurrentRoom != null)
                    {
                        rawRoom = rs.CurrentRoom.RoomType.ToString();
                    }
                }
            }
            catch (Exception ex)
            {
                LogThrottled("ResolveRunMeta(RunManager) failed: " + ex.Message);
            }

            try
            {
                if (cs != null && cs.Encounter != null)
                {
                    if (cs.Encounter.Id != null)
                    {
                        encounterId = cs.Encounter.Id.Entry ?? "";
                    }
                    if (string.IsNullOrEmpty(rawRoom) || rawRoom.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) < 0 && rawRoom.IndexOf("Elite", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        rawRoom = rawRoom + " " + cs.Encounter.RoomType.ToString() + " " + encounterId;
                    }
                }
            }
            catch (Exception ex)
            {
                LogThrottled("ResolveRunMeta(Encounter) failed: " + ex.Message);
            }

            if (rawRoom.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                roomType = "boss";
            }
            else if (rawRoom.IndexOf("Elite", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                roomType = "elite";
            }
            else
            {
                roomType = "monster";
            }
        }
    }
}
