// The input modules: Relics.
#nullable disable
using System;
using System.IO;

namespace SpireNet.Brain;

/// <summary>
/// Relics that count something: how far the counter is from its trigger. The network reads numbers as logarithms, where 8 and 9 attacks of a
/// Nunchaku look almost alike, although the 9th means "the next attack gives energy". So every count and every number of steps left has a column of its own.
/// Fills columns 0 to 69 of the relics and sums 0 to 28 of the question.
/// </summary>
internal sealed class RelicMech
{
    private const int Relics = 448, Tags = 32; // rows and columns of the tag table in the network file

    // Columns of a relic. Behind the tags: one column per counter 0 to 16 (16 also stands for more) and one for "has no counter",
    // then one for "no trigger" and one per number of steps left, 0 to 10 (10 also stands for more)
    private const int HighestCount = 16, NoCounter = 17, HighestLeft = 10;
    private const int CounterAt = 32, LeftAt = 50, HasCounter = 62, HasTrigger = 63, Armed = 64, NearlyArmed = 65, Progress = 66, Active = 67, UsedUp = 68, Owned = 69;

    // Tags used here by name; the tables come from the texts of the relics
    private const int KeepsEnergy = 0, KeepsBlock = 1, KeepsHand = 2, AttacksInTurn = 3, SkillsInTurn = 4, Attacks = 6, Skills = 7, Cards = 8, FewCards = 9,
        CardLimit = 10, NoAttack = 11, EmptyHand = 12, BlockAtEnd = 13, Turns = 14, AddsToDeck = 15;

    private enum When
    {
        Always,
        Armed,       // the next step triggers it
        NearlyArmed, // the step after the next
    }

    /// <summary>Sums 0 to 19: does the acting player own a relic of this sort (in this state)?</summary>
    private static readonly (int Tag, When When)[] Owns =
    {
        (KeepsEnergy, When.Always), (KeepsBlock, When.Always), (KeepsHand, When.Always),
        (AddsToDeck, When.Armed), (AddsToDeck, When.NearlyArmed), (AddsToDeck, When.Always),
        (Attacks, When.Armed), (Attacks, When.NearlyArmed), (Skills, When.Armed), (Cards, When.Armed),
        (AttacksInTurn, When.Always), (AttacksInTurn, When.Armed), (SkillsInTurn, When.Always), (SkillsInTurn, When.Armed),
        (FewCards, When.Always), (CardLimit, When.Always), (NoAttack, When.Always), (EmptyHand, When.Always), (BlockAtEnd, When.Always), (Turns, When.Armed),
    };

    // Places in that list which are combined with the state of the turn (sums 20 to 28)
    private const int OwnsKeepsEnergy = 0, OwnsAddsToDeckArmed = 3, OwnsFewCards = 14, OwnsNoAttack = 16, OwnsEmptyHand = 17, OwnsBlockAtEnd = 18, Combined = 20;

    private readonly float[] _tags;          // relics x tags
    private readonly int[] _need, _countsDown; // the count that triggers it, 0 = none; 1 if the counter shows what is left
    private readonly int _active;            // number of the relic status "Active"

    internal RelicMech(NetFile f, Func<string, string, int> id)
    {
        _tags = f.F("mech.relic.tags", Relics, Tags).ToArray();
        _need = f.I("mech.relic.need");
        _countsDown = f.I("mech.relic.countdown");
        _active = Facts.Named(id, "enum:RelicStatus", "Active");
        if (_need.Length != Relics || _countsDown.Length != Relics)
        {
            throw new InvalidDataException("the tables of the relics have different lengths");
        }
    }

    internal void Fill(RowEncoder q, Facts a, Sheet s)
    {
        Span<float> owns = s.Sum.AsSpan(0, Owns.Length);
        for (int i = 0; i < q.Tokens; i++)
        {
            if (q.Types[i] == Kind.Relic)
            {
                Relic(q.Raw.AsSpan(i * RowEncoder.Width, RowEncoder.Width), i, a.OwnRelic(i), owns, s);
            }
        }
        for (int k = 0; k < owns.Length; k++)
        {
            owns[k] = Math.Clamp(owns[k], 0f, 1f); // two relics of the same sort count once
        }
        WithTheTurn(a, s.Sum);
    }

    private void Relic(ReadOnlySpan<short> r, int row, bool own, Span<float> owns, Sheet s)
    {
        int id = Math.Clamp((int)r[Slot.RelicId], 0, Relics - 1), counter = r[Slot.RelicCounter], need = _need[id];
        ReadOnlySpan<float> tags = _tags.AsSpan(id * Tags, Tags);
        bool countsDown = _countsDown[id] != 0, hasCounter = counter >= 0, hasTrigger = need > 0, both = hasCounter && hasTrigger;
        bool everyTurnAnew = tags[AttacksInTurn] > 0.5f || tags[SkillsInTurn] > 0.5f; // Kunai and its kind go on counting past the trigger: 4 of 3 means 1 of 3
        int now = everyTurnAnew && both ? counter % need : counter;
        int left = Math.Max(countsDown ? now : need - now, 0);
        bool armed = both && left == 1, nearly = both && left == 2;

        s.Set(row, 0, tags);
        s.Set(row, CounterAt + (hasCounter ? Math.Min(counter, HighestCount) : NoCounter), true);
        s.Set(row, LeftAt + (both ? Math.Min(left, HighestLeft) + 1 : 0), true);
        s.Set(row, HasCounter, hasCounter);
        s.Set(row, HasTrigger, hasTrigger);
        s.Set(row, Armed, armed);
        s.Set(row, NearlyArmed, nearly);
        if (both)
        {
            float part = (float)now / need;
            s.Set(row, Progress, countsDown ? Math.Clamp(1f - part, 0f, 1f) : Math.Clamp(part, 0f, 2f));
        }
        s.Set(row, Active, r[Slot.RelicStatus] == _active);
        s.Set(row, UsedUp, (r[Slot.RelicFlags] & Code.RelicUsedUp) != 0);
        s.Set(row, Owned, r[Slot.RelicZone] == Code.Owned);

        if (own)
        {
            for (int k = 0; k < Owns.Length; k++)
            {
                (int tag, When when) = Owns[k];
                if (when == When.Always || (when == When.Armed ? armed : nearly))
                {
                    owns[k] += tags[tag];
                }
            }
        }
    }

    /// <summary>Relics whose worth depends on how the acting player stands right now.</summary>
    private static void WithTheTurn(Facts a, float[] sum)
    {
        bool me = a.HasSeat;
        bool noAttackComing = a.HasTurn && a.Incoming <= 0f, losesNothing = a.HasTurn && a.LossNow <= 0f;
        float savesEnergy = me && a.Energy >= 1f ? sum[OwnsKeepsEnergy] : 0f;
        float lastCardForBonus = me && a.CardsPlayed == 3f ? sum[OwnsFewCards] : 0f; // Pocketwatch: three cards played, a fourth would lose the bonus
        sum[Combined] = me && a.MaxHp - a.Hp >= 15f ? sum[OwnsAddsToDeckArmed] : 0f; // Book of Five Rings heals: only of use to someone who is hurt
        sum[Combined + 1] = savesEnergy;
        sum[Combined + 2] = lastCardForBonus;
        sum[Combined + 3] = me && a.AttacksPlayed == 0f ? sum[OwnsNoAttack] : 0f;
        sum[Combined + 4] = me && a.Block < 10f ? sum[OwnsBlockAtEnd] : 0f;
        sum[Combined + 5] = me && a.Hand == 1f ? sum[OwnsEmptyHand] : 0f;
        sum[Combined + 6] = noAttackComing ? savesEnergy : 0f;
        sum[Combined + 7] = losesNothing ? savesEnergy : 0f;
        sum[Combined + 8] = losesNothing ? lastCardForBonus : 0f;
    }
}
