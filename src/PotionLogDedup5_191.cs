// Directive #5.191 Task 3 - dedupe the [Potion] normal-room-allow breadcrumb.
//
// ScoreCombatPotionUse is evaluated once per beam node; a single turn produced ~2490 identical
// lines in the headless log. The breadcrumb is a diagnostic, so one line per
// (combat, turn, potionId, reason) is enough. The key is kept per turn and the table is bounded so
// a long batch cannot grow without limit. Godot-free: unit tests drive the pure decision directly.

using System;
using System.Collections.Generic;

namespace AiTeammate
{
    public static class PotionLogDedup5_191
    {
        public const int MaxKeysPerTurn = 512;

        private static readonly object Gate = new object();
        private static readonly HashSet<string> Seen = new HashSet<string>();
        private static int _combatToken = int.MinValue;
        private static int _turn = int.MinValue;

        /// <summary>PURE: stable identity for one combat instance (object identity, not Equals).</summary>
        public static int CombatToken(object combatState)
        {
            if (combatState == null) return 0;
            return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(combatState);
        }

        /// <summary>PURE: the exact dedup key contract from the directive.</summary>
        public static string BuildKey(int combatToken, int turn, string potionId, string reason)
        {
            return combatToken.ToString("X8") + ":" + turn.ToString("X8") + ":"
                + (potionId ?? "") + ":" + (reason ?? "");
        }

        /// <summary>
        /// True only for the first evaluation of this (combat, turn, potion, reason). Changing either
        /// combat or turn starts a fresh window, so next turn's identical decision is still logged.
        /// </summary>
        public static bool ShouldLog(int combatToken, int turn, string potionId, string reason)
        {
            lock (Gate)
            {
                if (combatToken != _combatToken || turn != _turn)
                {
                    Seen.Clear();
                    _combatToken = combatToken;
                    _turn = turn;
                }
                string key = BuildKey(combatToken, turn, potionId, reason);
                if (Seen.Contains(key)) return false;
                if (Seen.Count >= MaxKeysPerTurn)
                {
                    Seen.Clear();
                }
                Seen.Add(key);
                return true;
            }
        }

        public static void ResetForTests()
        {
            lock (Gate)
            {
                Seen.Clear();
                _combatToken = int.MinValue;
                _turn = int.MinValue;
            }
        }
    }
}
