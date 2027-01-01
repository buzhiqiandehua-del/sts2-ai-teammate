#nullable enable
using System.Collections.Generic;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;

namespace SpireHost.Driver;

/// <summary>
/// Remembers which enemies have begun their move in the enemy turn that is running. The game hides the intent of an enemy
/// at that moment but keeps no mark of its own; a card prompt in the middle of the enemy turn must be shown to the network
/// the way the player sees it, without the intents of those enemies. Only looked at, nothing of the game is changed.
/// </summary>
internal static class EnemyTurns
{
    private static readonly List<Creature> s_acted = new List<Creature>(8);
    private static CombatState? s_fight;
    private static int s_round = -1;

    public static void Install(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(Creature), nameof(Creature.TakeTurn)), prefix: new HarmonyMethod(typeof(EnemyTurns), nameof(Begins)));

    private static void Begins(Creature __instance)
    {
        if (SpireCoach.Settings.Enabled)
        {
            SpireCoach.Guard.Run("enemy turn", () => Note(__instance));
        }
    }

    private static void Note(Creature enemy)
    {
        if (enemy.CombatState is not CombatState fight)
        {
            return;
        }
        if (!ReferenceEquals(fight, s_fight) || fight.RoundNumber != s_round)
        {
            s_acted.Clear();
            s_fight = fight;
            s_round = fight.RoundNumber;
        }
        s_acted.Add(enemy);
    }

    public static bool HasActed(Creature creature)
    {
        if (s_fight == null || !ReferenceEquals(creature.CombatState, s_fight) || s_fight.CurrentSide != CombatSide.Enemy || s_fight.RoundNumber != s_round)
        {
            return false;
        }
        foreach (Creature acted in s_acted)
        {
            if (ReferenceEquals(acted, creature))
            {
                return true;
            }
        }
        return false;
    }
}
