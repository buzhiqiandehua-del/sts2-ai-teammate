#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using SpireHost.Driver;
using SpireHost.Obs.Schema;
using SpireHost.Obs.Vocab;

namespace SpireHost.Obs.Encoding;

/// <summary>
/// The order of work for one question, cut into small steps, so that a question need not be built within one frame of the
/// game. After every step the game is exactly as it was before: a card whose numbers were worked out has its old numbers
/// back, a copied card is gone again. A question built in one piece runs through the same steps, so both ways give the same.
///
/// Everything here runs on the game's main thread. Between two calls of <see cref="Continue"/> the game may go on; the
/// caller must then look whether it still shows the same position, and call <see cref="GiveUp"/> when it does not
/// (<see cref="QuestionInSlices"/> does both).
/// </summary>
public sealed partial class ObsEncoder
{
    /// <summary>The steps in their order. Later ones read the rows that earlier ones wrote.</summary>
    public enum Part
    {
        Nothing,
        Global,
        Seats,
        CreatureRows,
        Creature,
        Hand,
        Draw,
        Discard,
        Exhaust,
        Play,
        Deck,
        Choice,
        Items,
        Map,
        Kind,
        Actions,
        CalcSeat,
        CalcRoute,
        PublicRun,
        PublicFoes,
        PublicMap,
        PublicMenu,
        Potions,
        CardsWithX,
        Foes,
        Orbs,
        Build,
        Done,
    }

    private Part _part;
    private int _at;   // within the part: which card, creature or player
    private int _seat; // Hand: whose card
    private int _msg, _result, _episodeId, _stepId, _autoSteps;
    private DecisionKind _kind;
    private int _subKind, _actingSeat;
    private long _workTicks;

    /// <summary>True from Start* until the question is finished or given up.</summary>
    public bool Busy => _part != Part.Nothing;

    /// <summary>Begins the question for a decision; nothing of the game is read beyond the kind of room yet.</summary>
    public void StartDecision(Decision d, int episodeId, int stepId, int autoSteps)
    {
        Start(d.Episode, d, MsgType.Obs, Result.InProgress, d.Kind, d.SubKind, d.ActingSeat, episodeId, stepId, autoSteps);
    }

    private void Start(RunContext ctx, Decision? d, int msg, int result, DecisionKind kind, int subKind, int actingSeat, int episodeId, int stepId, int autoSteps)
    {
        _msg = msg;
        _result = result;
        _kind = kind;
        _subKind = subKind;
        _actingSeat = actingSeat;
        _episodeId = episodeId;
        _stepId = stepId;
        _autoSteps = autoSteps;
        _workTicks = 0;
        Begin(ctx, d);
        _part = Part.Global;
        _at = 0;
        _seat = 0;
    }

    /// <summary>
    /// Works on the question for at least one step and until <paramref name="ticks"/> of the stopwatch are used up.
    /// True when the question is finished; its bytes are then in <see cref="Payload"/>.
    /// </summary>
    public bool Continue(long ticks)
    {
        long begun = Stopwatch.GetTimestamp();
        long last = begun;
        bool good = false;
        // the listeners are asked anew in every slice: between two slices the game was not under our eyes
        _hooks.Begin(_run, _cs);
        try
        {
            while (_part != Part.Done)
            {
                Part part = _part;
                if (part == Part.Build)
                {
                    _workTicks += last - begun;
                    begun = last;
                }
                Step();
                long now = Stopwatch.GetTimestamp();
                last = now;
                if (now - begun >= ticks)
                {
                    break;
                }
            }
            good = true;
        }
        finally
        {
            _hooks.End(); // also after an error: the game goes on and must ask anew
            _workTicks += last - begun;
            if (!good)
            {
                GiveUp();
            }
        }
        if (_part != Part.Done)
        {
            return false;
        }
        Count();
        GiveUp();
        return true;
    }

    /// <summary>Forgets a half question. The game was not changed, so there is nothing to put back.</summary>
    public void GiveUp()
    {
        _part = Part.Nothing;
        Array.Clear(_intentAttacks);
        _ctx = null!;
        _run = null!;
        _d = null;
        _cs = null;
    }

    private void Next()
    {
        _part++;
        _at = 0;
        _seat = 0;
    }

    /// <summary>Does one step for the row <see cref="_at"/> and goes to the next part after the last row.</summary>
    private void Step()
    {
        switch (_part)
        {
            case Part.Global:
                EncodeGlobal(_kind, _subKind, _actingSeat);
                Next();
                break;
            case Part.Seats:
                EncodeSeats();
                Next();
                break;
            case Part.CreatureRows:
                if (_inCombat)
                {
                    EncodeCreatureRows();
                }
                Next();
                break;
            case Part.Creature:
                // powers and intents point to other creatures, so they come after all creature rows
                if (_inCombat && _at < _w.Count(T.Creatures))
                {
                    EncodeCreatureDetails(_at++);
                }
                else
                {
                    Next();
                }
                break;
            case Part.Hand:
                if (!HandCard())
                {
                    Next();
                }
                break;
            case Part.Draw:
                PileOfSeat(Zone.Draw, PileType.Draw);
                break;
            case Part.Discard:
                PileOfSeat(Zone.Discard, PileType.Discard);
                break;
            case Part.Exhaust:
                PileOfSeat(Zone.Exhaust, PileType.Exhaust);
                break;
            case Part.Play:
                if (_inCombat)
                {
                    EncodePlayPiles();
                }
                Next();
                break;
            case Part.Deck:
                if ((!_inCombat || Options.DeckInCombat) && _at < _nSeats)
                {
                    EncodeMultiset(_run.Players[_at].Deck.Cards, Zone.Deck, _at);
                    _at++;
                }
                else
                {
                    Next();
                }
                break;
            case Part.Choice:
                if (_kind != DecisionKind.CardSelect || _d?.Context is not CardSelectContext sel || !EncodeChoice(sel, _at++))
                {
                    Next();
                }
                break;
            case Part.Items:
                EncodeOwnedRelicsAndPotions();
                if (_inCombat)
                {
                    EncodeOrbsAndArrows();
                }
                Next();
                break;
            case Part.Map:
                if (!_inCombat || Options.MapInCombat || _kind == DecisionKind.Map)
                {
                    EncodeMap(_kind);
                }
                Next();
                break;
            case Part.Kind:
                EncodeKindSpecific(_kind);
                Next();
                break;
            case Part.Actions:
                if (_d != null)
                {
                    EncodeActions(_d);
                }
                Next();
                break;
            case Part.CalcSeat:
                if (!Options.Calc || !EncodeCalcSeat(_at++))
                {
                    Next();
                }
                break;
            case Part.CalcRoute:
                if (Options.Calc && _w.Count(T.MapNodes) > 0)
                {
                    CalcRoute();
                }
                Next();
                break;
            case Part.PublicRun:
                if (Options.PublicInputsV2)
                {
                    EncodePubRun();
                }
                Next();
                break;
            case Part.PublicFoes:
                if (Options.PublicInputsV2)
                {
                    EncodePubFoePassive();
                }
                Next();
                break;
            case Part.PublicMap:
                if (Options.PublicInputsV2)
                {
                    EncodePubMapNodeOdds();
                }
                Next();
                break;
            case Part.PublicMenu:
                if (Options.PublicInputsV2)
                {
                    EncodePubParentMenu();
                }
                Next();
                break;
            case Part.Potions:
                if (Options.Calc5Truth && _cs != null)
                {
                    EncodePotCalc();
                }
                Next();
                break;
            case Part.CardsWithX:
                if (Options.Calc5Truth && _cs != null)
                {
                    EncodeCardXCalc();
                }
                Next();
                break;
            case Part.Foes:
                if (Options.Calc5Truth && _cs != null)
                {
                    EncodeFoeCalc5();
                }
                Next();
                break;
            case Part.Orbs:
                if (Options.Calc6Truth)
                {
                    EncodeCalc6Tables();
                }
                Next();
                break;
            case Part.Build:
                Finish();
                Next();
                break;
            default:
                throw new InvalidOperationException("no question was started");
        }
    }

    /// <summary>The next hand card (of any player whose cards are visible); false when there is none left.</summary>
    private bool HandCard()
    {
        for (; _inCombat && _seat < _nSeats; _seat++, _at = 0)
        {
            Player player = _run.Players[_seat];
            PlayerCombatState? pcs = player.PlayerCombatState;
            if (pcs == null || !Options.SeesPrivate(_seat) || _at >= pcs.Hand.Cards.Count)
            {
                continue;
            }
            CardModel card = pcs.Hand.Cards[_at];
            _handKnown = KnownPlayability(_seat, player, pcs.Hand.Cards.Count);
            _handIndex = _at;
            int row = EncodeCardRow(card, Zone.Hand, _seat, _at, 1, CardPreviewMode.Normal, unpowered: false, linkRow: -1, aux: -1, selCount: 0);
            _handKnown = null;
            _cardRow[card] = row;
            if (Options.PublicInputsV2)
            {
                RecordSingleCardRowExtra(card, Zone.Hand, row);
            }
            _at++;
            return true;
        }
        return false;
    }

    private void PileOfSeat(int zone, PileType pile)
    {
        if (_inCombat && _at < _nSeats)
        {
            EncodePileZone(zone, pile, _at++);
        }
        else
        {
            Next();
        }
    }

}

/// <summary>
/// Builds one question over several frames: call <see cref="Tick"/> once per frame. It works for a set time at most (plus
/// the rest of the step it is in) and throws the half question away as soon as the game shows another position.
/// </summary>
public sealed class QuestionInSlices
{
    public enum State
    {
        Idle,
        Working,
        Ready,
        ThrownAway,
    }

    private readonly ObsEncoder _encoder;
    private readonly long _budget;
    private Func<bool>? _stillTheSame;

    /// <param name="milliseconds">Time per frame.</param>
    public QuestionInSlices(ObsEncoder encoder, double milliseconds)
    {
        _encoder = encoder;
        _budget = (long)(milliseconds * Stopwatch.Frequency / 1000);
    }

    /// <param name="stillTheSame">Asked before every slice but the first: does the game still show the position of the start?</param>
    public void Start(Decision decision, int episodeId, int stepId, int autoSteps, Func<bool> stillTheSame)
    {
        _encoder.StartDecision(decision, episodeId, stepId, autoSteps);
        _stillTheSame = stillTheSame;
        _first = true;
    }

    private bool _first;

    /// <summary>One slice. After Ready the question is in the encoder's Payload until the next Start.</summary>
    public State Tick()
    {
        if (!_encoder.Busy)
        {
            return State.Idle;
        }
        long begun = Stopwatch.GetTimestamp();
        if (!_first && !_stillTheSame!())
        {
            Stop();
            return State.ThrownAway;
        }
        _first = false;
        long left = _budget - (Stopwatch.GetTimestamp() - begun);
        return _encoder.Continue(left) ? State.Ready : State.Working;
    }

    public void Stop()
    {
        _encoder.GiveUp();
        _stillTheSame = null;
    }
}
