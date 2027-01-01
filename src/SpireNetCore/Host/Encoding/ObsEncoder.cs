#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;
using SpireHost.Obs.Schema;
using SpireHost.Obs.Vocab;

namespace SpireHost.Obs.Encoding;

/// <summary>
/// Writes one question: the decision, what belongs to it (Decision.Context) and what the game shows, as the numbers the
/// network learned with.
/// 
/// Only what the player can know is read. The run's seed, the state of the random numbers, the order of a draw pile and
/// rewards not yet shown are never looked at. The fixed patterns of the enemies' moves are read for the forecast of their
/// next moves; nothing is drawn from them.
/// 
/// Every list is written either in the order the player sees (hand, relics, potions, powers, buttons) or in an order that
/// says nothing about a hidden one. Creatures stand as the fight lists them (players and their pets, then enemies), cards of
/// the hand in hand order, the places of the map by row and column. The moves come in one fixed order (kind of move, player,
/// card, target).
/// 
/// Three things of the game write while they are asked: the preview numbers of a card, a copy of a card for "what would the
/// upgrade show", and "who is the local player". All three are put back before the step ends, also after an error.
/// </summary>
public sealed partial class ObsEncoder
{
    private readonly VocabSet _v;
    private readonly Templates _tpl;
    private readonly FrameWriter _w = new FrameWriter();

    public EncoderOptions Options = new EncoderOptions();
    public readonly EncoderStats Stats = new EncoderStats();

    public int CatalogHash;

    // ---- per-frame state ----
    private RunContext _ctx = null!;
    private RunState _run = null!;
    private Decision? _d;
    private CombatState? _cs;
    private bool _inCombat;
    private int _nSeats;
    private bool _hasUpgradePreview;
    private bool _hasTargetPreview;

    private readonly Dictionary<Creature, int> _creatureRow = new Dictionary<Creature, int>(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CardModel, int> _cardRow = new Dictionary<CardModel, int>(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<MapPoint, int> _mapRow = new Dictionary<MapPoint, int>(ReferenceEqualityComparer.Instance);
    private readonly int[] _seatCreatureRow = new int[4];
    private readonly int[] _potionRow = new int[4 * 16];
    private int[] _optRow = new int[64];
    private int _optRefKind;
    private int[] _choiceRow = new int[64];
    private int[] _offerCardRow = new int[64];

    private readonly GameNumbers _hooks = new GameNumbers();

    public ObsEncoder(VocabSet vocab, Templates templates)
    {
        _v = vocab;
        _tpl = templates;
    }

    public FrameWriter Writer => _w;

    public VocabSet Vocab => _v;

    /// <summary>The row of every creature in the last question.</summary>
    public IReadOnlyDictionary<Creature, int> CreatureRows => _creatureRow;

    /// <summary>The bytes of the last encoded frame (valid until the next Encode*).</summary>
    public ReadOnlySpan<byte> Payload => _w.Payload;

    // =====================================================================================================
    //  Entry points
    // =====================================================================================================

    /// <summary>Encodes an OBS frame for a decision point (main thread; the engine is quiescent).</summary>
    public void EncodeDecision(Decision d, int episodeId, int stepId, int autoSteps)
    {
        StartDecision(d, episodeId, stepId, autoSteps);
        Continue(long.MaxValue);
    }

    private void SetHeader(int msg, int episodeId, int stepId, int autoSteps, int result)
    {
        _w.Header[Hd.MsgType] = msg;
        _w.Header[Hd.VocabHash] = _v.Hash;
        _w.Header[Hd.CatalogHash] = CatalogHash;
        _w.Header[Hd.EpisodeId] = episodeId;
        _w.Header[Hd.StepId] = stepId;
        _w.Header[Hd.Result] = result;
        _w.Header[Hd.AutoSteps] = autoSteps;
    }

    private void Begin(RunContext ctx, Decision? d)
    {
        _w.Clear();
        _ctx = ctx;
        _run = ctx.Run;
        _d = d;
        _nSeats = _run.Players.Count;
        CombatManager cm = CombatManager.Instance;
        _inCombat = cm.IsInProgress && _run.CurrentRoom is CombatRoom;
        _cs = _inCombat ? ((CombatRoom)_run.CurrentRoom!).CombatState : null;
        _hasUpgradePreview = false;
        _hasTargetPreview = false;
        _creatureRow.Clear();
        _cardRow.Clear();
        _mapRow.Clear();
        Array.Fill(_seatCreatureRow, -1);
        Array.Fill(_potionRow, -1);
        Array.Fill(_drawRangeStart, 0);
        Array.Fill(_drawRangeEnd, 0);
        _optRefKind = -1;
        _lastTurnEndBlock = 0;
        _calcFoePhaseFlagsValid = false;
        Array.Clear(_calcFoePhaseFlags);
        _calcFoeGuardedValid = false;
        Array.Clear(_calcFoeGuarded);
        Array.Clear(_intentAttacks);
        Array.Clear(_drawAllSkill);
        Array.Clear(_discardAllSkill);
        Array.Clear(_drawTopGuaranteedSkill);
        Array.Clear(_drawTop2GuaranteedSkill);
        ResetCalc5Scratch();
        ResetCalc6Scratch();
    }

    private int _lastTurnEndBlock;
    private readonly int[] _calcFoePhaseFlags = new int[SchemaV1.MaxRows[T.Creatures]];
    private bool _calcFoePhaseFlagsValid;
    private readonly bool[] _calcFoeGuarded = new bool[SchemaV1.MaxRows[T.Creatures]];
    private bool _calcFoeGuardedValid;
    private readonly AttackIntent?[] _intentAttacks = new AttackIntent?[SchemaV1.MaxRows[T.Intents]];
    private readonly bool[] _drawAllSkill = new bool[4];
    private readonly bool[] _discardAllSkill = new bool[4];
    private readonly bool[] _drawTopGuaranteedSkill = new bool[4];
    private readonly bool[] _drawTop2GuaranteedSkill = new bool[4];

    /// <summary>The last step: header and flags, then all tables into one block of bytes.</summary>
    private void Finish()
    {
        int msg = _msg;
        SetHeader(msg, _episodeId, _stepId, _autoSteps, _result);
        int flags = 0;
        if (msg == MsgType.Terminal)
        {
            flags |= FrameFlag.Terminal;
        }
        if (_w.Count(T.MapNodes) > 0)
        {
            flags |= FrameFlag.HasMap;
        }
        if (_inCombat && (Options.DeckInCombat))
        {
            flags |= FrameFlag.DeckInCombat;
        }
        if (Options.ViewMode == 0)
        {
            flags |= FrameFlag.TeamView;
        }
        if (_hasUpgradePreview)
        {
            flags |= FrameFlag.UpgradePreview;
        }
        if (_hasTargetPreview)
        {
            flags |= FrameFlag.TargetPreview;
        }
        _w.Header[Hd.Flags] = flags;
        long us = _workTicks * 1_000_000 / Stopwatch.Frequency;
        _w.Header[Hd.HostUs] = (int)Math.Min(int.MaxValue, us);
        _w.Build(Options.Forecast, Options.Calc, Options.StructuredRefs, Options.PublicInputsV2, Options.Calc5Truth, Options.Calc6Truth);
        if (Options.StructuredRefs)
        {
            Stats.StructRefRows += _w.StructRefCount;
        }
        if (_w.Overflowed)
        {
            Stats.Overflows++;
        }
    }

    private void Count()
    {
        long total = _workTicks * 1_000_000 / Stopwatch.Frequency;
        Stats.Frames++;
        Stats.TotalUs += total;
        if (total > Stats.MaxUs)
        {
            Stats.MaxUs = total;
        }
    }

    // =====================================================================================================
    //  Body: every table except ACTIONS
    // =====================================================================================================

    private int SeatOf(Player? p)
    {
        if (p == null)
        {
            return -1;
        }
        IReadOnlyList<Player> players = _run.Players;
        for (int i = 0; i < players.Count; i++)
        {
            if (ReferenceEquals(players[i], p))
            {
                return i;
            }
        }
        return -1;
    }

    private void EncodeGlobal(DecisionKind kind, int subKind, int actingSeat)
    {
        int[] g = _w.Global;
        RunState run = _run;
        g[Gl.Kind] = (int)kind;
        g[Gl.KindSub] = kind == DecisionKind.CardSelect || kind == DecisionKind.Treasure ? subKind : 0;
        g[Gl.NSeats] = _nSeats;
        g[Gl.ViewMode] = Options.ViewMode;
        g[Gl.ViewSeat] = Options.ViewSeat;
        g[Gl.ActingSeat] = actingSeat;
        g[Gl.Ascension] = run.AscensionLevel;
        g[Gl.GameMode] = Enum(Ev.GameMode, (int)run.GameMode);
        g[Gl.ActIndex] = run.CurrentActIndex;
        ActModel act = run.Act;
        g[Gl.ActId] = _v.Model("act", act);
        g[Gl.ActFloor] = run.ActFloor;
        g[Gl.TotalFloor] = run.TotalFloor;
        ActMap map = run.Map;
        g[Gl.MapRows] = MapRows(map);
        MapCoord? cur = run.CurrentMapCoord;
        g[Gl.CurRow] = cur.HasValue ? cur.Value.row : -1;
        g[Gl.CurCol] = cur.HasValue ? cur.Value.col : -1;
        AbstractRoom? room = run.CurrentRoom;
        g[Gl.RoomType] = room == null ? 0 : Enum(Ev.RoomType, (int)room.RoomType);
        g[Gl.BossEncounter] = _v.Model("encounter", act.BossEncounter);
        g[Gl.SecondBossEncounter] = _v.Model("encounter", act.SecondBossEncounter);
        // The Ancient is shown on the map's starting node only when that node is an Ancient.
        g[Gl.AncientEvent] = map.StartingMapPoint != null && map.StartingMapPoint.PointType == MapPointType.Ancient ? _v.Model("event", act.Ancient) : 0;
        g[Gl.InCombat] = _inCombat ? 1 : 0;
        if (_inCombat)
        {
            CombatState cs = _cs!;
            g[Gl.CombatRound] = cs.RoundNumber;
            g[Gl.CombatSide] = Enum(Ev.CombatSide, (int)cs.CurrentSide);
            int phaseSeat = actingSeat >= 0 ? actingSeat : 0;
            PlayerCombatState? pcs = phaseSeat < _nSeats ? run.Players[phaseSeat].PlayerCombatState : null;
            g[Gl.PlayerPhase] = pcs == null ? 0 : Enum(Ev.PlayerTurnPhase, (int)pcs.Phase);
        }
        int alive = 0;
        for (int s = 0; s < _nSeats; s++)
        {
            if (run.Players[s].Creature.IsAlive)
            {
                alive++;
            }
        }
        g[Gl.PlayersAlive] = alive;
        // Public history (GLOBAL 44-48): maintained by the code that builds the decision from CombatManager.CombatWon.
        FightsWon h = _ctx.Fights;
        g[Gl.CombatsWon] = h.All;
        g[Gl.ElitesWon] = h.Elites;
        g[Gl.BossesWon] = h.Bosses;
        g[Gl.LastWonRoomType] = h.LastRoomType < 0 ? 0 : Enum(Ev.RoomType, h.LastRoomType);
        g[Gl.LastWonTotalFloor] = h.LastFloor;
        if (_nSeats > 1)
        {
            // what every player sees of the teammates' progress (the screen type shown on the teammate panel,
            // the votes). The seat whose own screen is being asked has the frame's kind. Single-seat frames keep 0 here.
            for (int s = 0; s < _nSeats; s++)
            {
                g[Gl.SeatScreen0 + s] = _d != null && s == actingSeat ? (int)kind : (int)_ctx.SeatScreen(s);
                g[Gl.SeatStatus0 + s] = _ctx.SeatStatusBits[s];
            }
        }
        if (Options.Calc5Truth)
        {
            EncodeActDominion(g);
        }
    }

    private static int MapRows(ActMap map)
    {
        int max = -1;
        foreach (MapPoint p in map.GetAllMapPoints())
        {
            if (p.coord.row > max)
            {
                max = p.coord.row;
            }
        }
        if (map.BossMapPoint != null && map.BossMapPoint.coord.row > max)
        {
            max = map.BossMapPoint.coord.row;
        }
        if (map.SecondBossMapPoint != null && map.SecondBossMapPoint.coord.row > max)
        {
            max = map.SecondBossMapPoint.coord.row;
        }
        return max + 1;
    }

    // =====================================================================================================
    //  SEATS
    // =====================================================================================================

    private void EncodeSeats()
    {
        CombatManager cm = CombatManager.Instance;
        if (_inCombat)
        {
            CountHistory();
        }
        for (int s = 0; s < _nSeats; s++)
        {
            Player p = _run.Players[s];
            Creature c = p.Creature;
            int r = _w.AddRow(T.Seats);
            Span<int> row = _w.Row(T.Seats, r);
            bool priv = Options.SeesPrivate(s);
            row[SeatC.Seat] = s;
            row[SeatC.CharacterId] = _v.Model("character", p.Character);
            row[SeatC.CreatureRow] = -1; // filled by EncodeCreatures
            row[SeatC.PrivateVisible] = priv ? 1 : 0;
            row[SeatC.Alive] = c.IsAlive ? 1 : 0;
            row[SeatC.Hp] = c.CurrentHp;
            row[SeatC.MaxHp] = c.MaxHp;
            row[SeatC.Gold] = p.Gold;
            row[SeatC.PotionSlots] = p.MaxPotionCount;
            row[SeatC.DeckCount] = p.Deck.Cards.Count;
            PlayerCombatState? pcs = _inCombat ? p.PlayerCombatState : null;
            if (pcs == null)
            {
                row[SeatC.Energy] = -1;
                row[SeatC.MaxEnergy] = p.MaxEnergy;
                continue;
            }
            row[SeatC.Block] = c.Block;
            row[SeatC.Energy] = pcs.Energy;
            row[SeatC.MaxEnergy] = _hooks.MaxEnergy(pcs);
            row[SeatC.Stars] = pcs.Stars;
            row[SeatC.OrbCapacity] = pcs.OrbQueue.Capacity;
            row[SeatC.HandCount] = pcs.Hand.Cards.Count;
            row[SeatC.DrawCount] = priv ? pcs.DrawPile.Cards.Count : -1;
            row[SeatC.DiscardCount] = priv ? pcs.DiscardPile.Cards.Count : -1;
            row[SeatC.ExhaustCount] = priv ? pcs.ExhaustPile.Cards.Count : -1;
            row[SeatC.ReadyToEndTurn] = cm.IsPlayerReadyToEndTurn(p) ? 1 : 0;
            row[SeatC.TurnNumber] = pcs.TurnNumber;
            (int slots, int available) = Versions.Arrows(pcs);
            row[SeatC.ArrowSlots] = slots;
            row[SeatC.ArrowsAvailable] = available;
            row[SeatC.MelodyBits] = MelodyBits(p);
            HistoryCounters(s, row);
        }
    }
}
