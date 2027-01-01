#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;

namespace SpireHost.Driver;

/// <summary>
/// What a question needs besides the game itself: the run, what is publicly known about the draw piles, the fights won so
/// far. One object per run, made when the run is first seen. Main thread only. It only remembers; it never acts.
/// </summary>
public sealed class RunContext
{
    public const int MaxSeats = 4;

    public RunContext(RunState run)
    {
        Run = run;
    }

    /// <summary>The run that is being played; null at the main menu. The draw-pile knowledge is kept for this run only.</summary>
    public static RunContext? Current { get; set; }

    public RunState Run { get; }

    public RunManager RunManager => RunManager.Instance;

    public CombatManager CombatManager => CombatManager.Instance;

    /// <summary>The players in the order of the run (seat 0 = the host).</summary>
    public IReadOnlyList<Player> Seats => Run.Players;

    public int SeatCount => Run.Players.Count;

    /// <summary>Per player: which cards everybody can know to lie on top of or at the bottom of the draw pile.</summary>
    public DrawPileKnowledge DrawKnowledge { get; } = new DrawPileKnowledge();

    /// <summary>Whether "take the end of the turn back" is in the list of moves of a player who has ended the turn.</summary>
    public bool OfferUndoEndTurn { get; set; }

    /// <summary>Which cards of a list look the same to the network (set once, by the encoder).</summary>
    public CanonicalCardClasses? CanonicalCardClasses { get; set; }

    public FightsWon Fights { get; } = new FightsWon();

    // ---- what the players see of each other in a room without a fight ----

    /// <summary>Per seat, bits of <see cref="SeatStatus"/>. The mod leaves them at 0.</summary>
    public int[] SeatStatusBits { get; } = new int[MaxSeats];

    /// <summary>Per seat: a teammate has a reward screen open. The mod leaves it false.</summary>
    public bool[] RewardsOpen { get; } = new bool[MaxSeats];

    /// <summary>The kind of screen a player has open, as far as it follows from the room.</summary>
    public DecisionKind SeatScreen(int seat)
    {
        if (CombatManager.IsInProgress)
        {
            return DecisionKind.Combat;
        }
        if (seat != 0 && RewardsOpen[seat])
        {
            return DecisionKind.Reward;
        }
        if ((SeatStatusBits[seat] & (int)SeatStatus.ActReady) != 0)
        {
            return DecisionKind.None;
        }
        AbstractRoom? room = Run.CurrentRoom;
        if ((SeatStatusBits[seat] & (int)SeatStatus.Proceeded) != 0 || room is MapRoom)
        {
            return DecisionKind.Map;
        }
        return room switch
        {
            EventRoom => DecisionKind.Event,
            MerchantRoom => DecisionKind.Shop,
            RestSiteRoom => DecisionKind.Rest,
            TreasureRoom => DecisionKind.Treasure,
            _ => DecisionKind.None,
        };
    }

    /// <summary>The player has already asked for this potion and it is not drunk yet.</summary>
    public bool IsPotionQueued(PotionModel potion) => potion.IsQueued;

    /// <summary>The enemy has begun its move this turn, so its intent is no longer shown.</summary>
    public bool IntentPerformed(Creature enemy) => EnemyTurns.HasActed(enemy);

    /// <summary>No question can be asked now. The caller catches it, gives no advice and tries again later.</summary>
    [DoesNotReturn]
    public void Fail(string what, string message) => throw new QuestionException(what + ": " + message);
}

/// <summary>A question cannot be built from what the game shows at this moment.</summary>
public sealed class QuestionException : Exception
{
    public QuestionException(string message) : base(message)
    {
    }
}

/// <summary>The fights won in this run, read from the run's own history before every question.</summary>
public sealed class FightsWon
{
    public int All;
    public int Elites;
    public int Bosses;

    /// <summary>(int)RoomType of the last fight that was won, and its floor; -1 = none yet.</summary>
    public int LastRoomType = -1;
    public int LastFloor = -1;

    public void Read(RunState run)
    {
        All = Elites = Bosses = 0;
        LastRoomType = LastFloor = -1;
        // the last fight of the history is the one going on now, so each fight counts only when the next one is found
        int openType = -1, openFloor = -1, floor = 0;
        foreach (IReadOnlyList<MapPointHistoryEntry> act in run.MapPointHistory)
        {
            foreach (MapPointHistoryEntry place in act)
            {
                floor++;
                foreach (MapPointRoomHistoryEntry room in place.Rooms)
                {
                    if (room.RoomType is RoomType.Monster or RoomType.Elite or RoomType.Boss)
                    {
                        Count(openType, openFloor);
                        openType = (int)room.RoomType;
                        openFloor = floor;
                    }
                }
            }
        }
        if (!CombatManager.Instance.IsInProgress)
        {
            Count(openType, openFloor);
        }
    }

    private void Count(int type, int floor)
    {
        if (type < 0)
        {
            return;
        }
        All++;
        Elites += type == (int)RoomType.Elite ? 1 : 0;
        Bosses += type == (int)RoomType.Boss ? 1 : 0;
        LastRoomType = type;
        LastFloor = floor;
    }
}
