#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireHost.Obs.Encoding;

/// <summary>
/// .NET translates a method into machine code when it is called for the first time. The methods that build a question are
/// long, so the first question of a game would make the picture stand still for half a second. This asks .NET to translate
/// them beforehand, on a thread of low priority while the game loads. The methods are only translated, none of them is
/// run, so nothing of the game is touched from the other thread. An error costs a slower first question and nothing else.
/// </summary>
public static class WarmUp
{
    /// <summary>Methods translated so far, those .NET refused (they are translated at their first call as usual), and types that could not be loaded.</summary>
    public static int Methods, Failed, Skipped;

    /// <summary>
    /// The parts of the game that a question asks for its numbers. Most of them the game has used before the first
    /// question; what it has not is translated here. A name that no longer exists after an update is no harm.
    /// </summary>
    private static readonly HashSet<string> s_askedParts = new HashSet<string>
    {
        "MegaCrit.Sts2.Core.Hooks",
        "MegaCrit.Sts2.Core.Localization.DynamicVars",
        "MegaCrit.Sts2.Core.Entities.Cards",
        "MegaCrit.Sts2.Core.Entities.Players",
        "MegaCrit.Sts2.Core.Entities.Creatures",
        "MegaCrit.Sts2.Core.Entities.Merchant",
        "MegaCrit.Sts2.Core.Helpers.Models",
        "MegaCrit.Sts2.Core.Combat",
        "MegaCrit.Sts2.Core.Combat.History",
        "MegaCrit.Sts2.Core.Combat.History.Entries",
        "MegaCrit.Sts2.Core.MonsterMoves.Intents",
        "MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine",
        "MegaCrit.Sts2.Core.Map",
        "MegaCrit.Sts2.Core.Models",
        "MegaCrit.Sts2.Core.Runs",
        "MegaCrit.Sts2.Core.Runs.History",
    };

    /// <summary>Collections of small values: .NET makes separate code for each of them.</summary>
    private static readonly Type[] s_collections =
    {
        typeof(List<bool>), typeof(List<long>), typeof(List<UnplayableReason>), typeof(HashSet<RoomType>), typeof(HashSet<CardKeyword>), typeof(Dictionary<RoomType, float>),
        typeof(Dictionary<ulong, int>), typeof(Dictionary<ulong, int>.Enumerator), typeof(Dictionary<(int, int, int), int>), typeof(Dictionary<(int, int, int), int>.Enumerator),
    };

    /// <param name="own">Our classes that build questions; classes nested in them are included.</param>
    /// <param name="say">Gets one line for the log at the end.</param>
    public static Thread Start(IReadOnlyList<Type> own, Action<string>? say = null)
    {
        Thread thread = new Thread(() => Run(own, typeof(AbstractModel).Assembly, say, cleanUp: true)) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "SpireCoach warm-up" };
        thread.Start();
        return thread;
    }

    /// <summary>The whole job, on the thread that calls it. It never throws: an exception that leaves a thread of its own would end the game.</summary>
    /// <param name="cleanUp">.NET cleans up its memory at the end, while the game is still loading, and not in the middle of the first question. It can hold
    /// the picture for a moment, so not during a run.</param>
    public static void Run(IReadOnlyList<Type> own, Assembly game, Action<string>? say, bool cleanUp)
    {
        string end = "";
        try
        {
            Translate(own, game);
            if (cleanUp)
            {
                GC.Collect();
            }
        }
        catch (Exception e)
        {
            end = $", ended early: {e.GetType().Name}: {e.Message}";
        }
        try
        {
            say?.Invoke($"warm-up: {Methods} methods translated, {Failed} refused, {Skipped} types skipped{end}.");
        }
        catch (Exception)
        {
            // no line then
        }
    }

    private static void Translate(IReadOnlyList<Type> own, Assembly game)
    {
        foreach (Type type in own)
        {
            Prepare(type);
        }
        foreach (Type type in s_collections)
        {
            Prepare(type);
        }
        List<long> some = new List<long>();
        for (int i = 0; i < 40; i++)
        {
            some.Add(i * 7919 % 41);
        }
        some.Sort(); // the parts of a sort cannot be named, so one is done
        foreach (Type type in TypesOf(game))
        {
            if (type.Namespace != null && s_askedParts.Contains(type.Namespace) && !type.IsNested)
            {
                Prepare(type);
            }
        }
    }

    /// <summary>All types that can be loaded; the others are counted.</summary>
    private static IEnumerable<Type> TypesOf(Assembly game)
    {
        try
        {
            return game.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            Type[] there = Array.FindAll(e.Types, static t => t != null)!;
            Skipped += e.Types.Length - there.Length;
            return there;
        }
    }

    private static void Prepare(Type type)
    {
        try
        {
            PrepareMethods(type);
        }
        catch (Exception)
        {
            Skipped++; // it names something that is not there
        }
    }

    private static void PrepareMethods(Type type)
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        RuntimeTypeHandle[]? arguments = type.IsConstructedGenericType ? Array.ConvertAll(type.GetGenericArguments(), t => t.TypeHandle) : null;
        if (!type.ContainsGenericParameters)
        {
            foreach (MemberInfo member in type.GetMembers(all))
            {
                if (member is not MethodBase method || method.IsAbstract || method.ContainsGenericParameters)
                {
                    continue;
                }
                try
                {
                    RuntimeHelpers.PrepareMethod(method.MethodHandle, arguments);
                    Methods++;
                }
                catch (Exception)
                {
                    Failed++;
                }
            }
        }
        foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            Prepare(nested);
        }
    }
}
