#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace SpireHost.Driver;

/// <summary>
/// Remembers, for the length of one question, who listens to the game's hooks.
///
/// Why: the numbers on a card (damage, block, cost ...) come from the game's own methods, and each of them asks the
/// combat "who may change this number?". The game answers by walking over every power, relic, potion, orb and card of
/// every player, each time anew, four times for a single damage number. One question of the advisor needs hundreds of
/// such numbers while the game stands still, so the answer is the same every time.
///
/// What: while a scope is open, CombatState.IterateHookListeners and RunState.IterateHookListeners give back a list that
/// was made once, by the game's own method, in the game's own order. Left out are listeners that cannot change a number:
/// models of the game itself whose type overrides none of the hooks that answer with a value. All arithmetic stays where
/// it is, in the game. Models that come from other mods are never left out, because such a mod may look for its own
/// types in this list.
///
/// Outside a scope, on another thread or for another combat the game's method runs as if this class did not exist.
/// </summary>
internal sealed class ListenerScope
{
    /// <summary>One remembered answer: for the combat, for the run together with a combat, or for the run alone.</summary>
    private sealed class View
    {
        public Source From;
        public int LeftOut;
        public readonly List<AbstractModel> List = new List<AbstractModel>(64);
    }

    private enum Source
    {
        Combat,
        RunAndCombat,
        RunOnly,
    }

    private static ListenerScope? s_current;

    /// <summary>Calls answered from memory, and lists made by the game's method, since the program began.</summary>
    public static long Answered, ListsMade;

    private readonly bool _keepAll;
    private readonly List<View> _views = new List<View>();
    private int _used;
    private RunState? _run;
    private CombatState? _combat;
    private ListenerScope? _outer;
    private int _thread;
    private bool _open;
    private int _making;
    private int _leftOut;
    private Func<AbstractModel, int, bool>? _isLeftOut;

    /// <param name="keepAll">True: the list keeps also the listeners that cannot change a number (for comparisons).</param>
    public ListenerScope(bool keepAll = false)
    {
        _keepAll = keepAll;
    }

    public bool IsOpenFor(ICombatState? combat) => _open && ReferenceEquals(combat, _combat);

    /// <summary>From here until <see cref="Close"/> the game must stand still. Always close in a finally block.</summary>
    public void Open(IRunState? run, ICombatState? combat)
    {
        if (_open)
        {
            Close();
        }
        _run = run as RunState;
        _combat = combat as CombatState;
        _used = 0;
        _leftOut = 0;
        _making = 0;
        _thread = Environment.CurrentManagedThreadId;
        _outer = s_current;
        _open = true;
        s_current = this;
    }

    public void Close()
    {
        if (!_open)
        {
            return;
        }
        _open = false;
        s_current = _outer;
        _outer = null;
        for (int i = 0; i < _used; i++)
        {
            _views[i].List.Clear();
        }
        _used = 0;
        _run = null;
        _combat = null;
    }

    /// <summary>
    /// Until <see cref="LeaveNobodyOut"/> the lists come without the listeners for which <paramref name="isLeftOut"/> says yes
    /// ("what would this card do without Vigor?"). <paramref name="which"/> is handed on to it and must describe the choice fully.
    /// </summary>
    public void LeaveOut(int which, Func<AbstractModel, int, bool> isLeftOut)
    {
        _leftOut = which;
        _isLeftOut = isLeftOut;
    }

    public void LeaveNobodyOut() => _leftOut = 0;

    // ------------------------------------------------------------------------------------------------ the two patches

    public static MethodInfo CombatMethod => AccessTools.Method(typeof(CombatState), nameof(CombatState.IterateHookListeners));

    public static MethodInfo RunMethod => AccessTools.Method(typeof(RunState), nameof(RunState.IterateHookListeners));

    /// <summary>For a program that keeps no list of its patches: installs both.</summary>
    public static void Install(Harmony harmony)
    {
        harmony.Patch(CombatMethod, prefix: new HarmonyMethod(typeof(ListenerScope), nameof(CombatPrefix)));
        harmony.Patch(RunMethod, prefix: new HarmonyMethod(typeof(ListenerScope), nameof(RunPrefix)));
    }

    public static bool CombatPrefix(CombatState __instance, ref IEnumerable<AbstractModel> __result)
    {
        ListenerScope? scope = s_current;
        if (scope == null || !ReferenceEquals(scope._combat, __instance))
        {
            return true;
        }
        return !scope.Answer(Source.Combat, ref __result);
    }

    public static bool RunPrefix(RunState __instance, ICombatState? __0, ref IEnumerable<AbstractModel> __result)
    {
        ListenerScope? scope = s_current;
        if (scope == null || !ReferenceEquals(scope._run, __instance) || (__0 != null && !ReferenceEquals(scope._combat, __0)))
        {
            return true;
        }
        return !scope.Answer(__0 == null ? Source.RunOnly : Source.RunAndCombat, ref __result);
    }

    // ------------------------------------------------------------------------------------------------ the lists

    private bool Answer(Source from, ref IEnumerable<AbstractModel> result)
    {
        if ((_making & (1 << (int)from)) != 0 || Environment.CurrentManagedThreadId != _thread)
        {
            return false; // the game's own method is just making this list for us, or somebody else asks
        }
        List<AbstractModel> list = ListFor(from, _leftOut);
        Answered++;
        // an empty array has one enumerator for everybody, a list makes a new one per question
        result = list.Count == 0 ? Array.Empty<AbstractModel>() : list;
        return true;
    }

    private List<AbstractModel> ListFor(Source from, int leftOut)
    {
        for (int i = 0; i < _used; i++)
        {
            if (_views[i].From == from && _views[i].LeftOut == leftOut)
            {
                return _views[i].List;
            }
        }
        List<AbstractModel>? all = leftOut == 0 ? null : ListFor(from, 0);
        if (all == null && from == Source.RunAndCombat)
        {
            ListFor(Source.Combat, 0); // the run asks the combat in its turn: that list first, so that it has its own place
        }
        if (_used == _views.Count)
        {
            _views.Add(new View());
        }
        View view = _views[_used];
        view.List.Clear();
        if (all != null)
        {
            for (int i = 0; i < all.Count; i++)
            {
                if (!_isLeftOut!(all[i], leftOut))
                {
                    view.List.Add(all[i]);
                }
            }
        }
        else
        {
            AskGame(from, view.List);
        }
        view.From = from;
        view.LeftOut = leftOut;
        _used++;
        return view.List;
    }

    private void AskGame(Source from, List<AbstractModel> into)
    {
        int leftOut = _leftOut;
        _leftOut = 0;
        _making |= 1 << (int)from;
        try
        {
            ListsMade++;
            IEnumerable<AbstractModel> game = from == Source.Combat ? _combat!.IterateHookListeners() : _run!.IterateHookListeners(from == Source.RunOnly ? null : _combat);
            foreach (AbstractModel model in game)
            {
                if (_keepAll || CanChangeANumber(model.GetType()))
                {
                    into.Add(model);
                }
            }
        }
        finally
        {
            _making &= ~(1 << (int)from);
            _leftOut = leftOut;
        }
    }

    // ------------------------------------------------------------------------------------------------ who can change a number

    private static readonly Dictionary<Type, bool> s_canChange = new Dictionary<Type, bool>();
    private static readonly HashSet<MethodInfo> s_valueHooks = FindValueHooks();

    /// <summary>
    /// The hooks that answer with a value: public virtual methods of AbstractModel that are no properties, do not belong to
    /// an interface (CompareTo) and do not return a Task (those are events: "after a card was played").
    /// </summary>
    private static HashSet<MethodInfo> FindValueHooks()
    {
        HashSet<MethodInfo> hooks = new HashSet<MethodInfo>();
        HashSet<MethodInfo> ofInterfaces = new HashSet<MethodInfo>();
        foreach (Type i in typeof(AbstractModel).GetInterfaces())
        {
            ofInterfaces.UnionWith(typeof(AbstractModel).GetInterfaceMap(i).TargetMethods);
        }
        foreach (MethodInfo m in typeof(AbstractModel).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
        {
            if (m.IsVirtual && !m.IsFinal && !m.IsAbstract && !m.IsSpecialName && !typeof(Task).IsAssignableFrom(m.ReturnType) && !ofInterfaces.Contains(m) && m.GetBaseDefinition() == m)
            {
                hooks.Add(m);
            }
        }
        return hooks;
    }

    private static bool CanChangeANumber(Type type)
    {
        if (s_canChange.TryGetValue(type, out bool can))
        {
            return can;
        }
        can = type.Assembly != typeof(AbstractModel).Assembly;
        if (!can)
        {
            foreach (MethodInfo m in type.GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                if (m.IsVirtual && m.DeclaringType != typeof(AbstractModel) && s_valueHooks.Contains(m.GetBaseDefinition()))
                {
                    can = true;
                    break;
                }
            }
        }
        s_canChange[type] = can;
        return can;
    }

    public static (int Hooks, int Types, int Kept) Known()
    {
        int kept = 0;
        foreach (bool v in s_canChange.Values)
        {
            kept += v ? 1 : 0;
        }
        return (s_valueHooks.Count, s_canChange.Count, kept);
    }
}
