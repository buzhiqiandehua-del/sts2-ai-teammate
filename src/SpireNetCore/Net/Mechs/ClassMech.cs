// The input modules: Characters, card numbers, creatures, cards, potions.
#nullable disable
using System;

namespace SpireNet.Brain;

/// <summary>
/// What the characters live from: the Defect's orbs, the Necrobinder's Osty and Doom, the Fool's arrows and melody, the Regent's blade and stars, the
/// Silent's Shivs; also the printed numbers of cards, and potions. Much of it is worked out here because the network would have to put it together from
/// several rows ("does the Doom on this enemy reach its life?").
/// Fills columns 70 to 160 (card numbers, creatures, cards, potions) and sums 29 to 98 of the question.
/// </summary>
internal sealed class ClassMech
{
    private const int Cards = 896, Potions = 256, Numbers = 512;           // rows of the three tag tables in the network file
    private const int CardTags = 24, PotionTags = 12, NumberTags = 10;     // and their columns
    private const int ShootTag = 19, ChangingNumberTags = 6;               // card tag "Shoot" (Fool); the first 6 tags of a card number: it is worked out during the fight

    // Columns. A card number: one column per value 0 to 16, one for more, one for below 0
    private const int NumberAt = 70, NumberAbove = 17, NumberBelowZero = 18, NumberTagsAt = 89, NumberIsZero = 99, NumberIsPositive = 100;
    private const int HasDoom = 101, DoomKills = 102, DoomPart = 103, DoomAmount = 104, DoomMissing = 105, IsOsty = 106, OstyLife = 107, OstyPart = 108,
        EnemyHittable = 109, EnemyLife = 110, EnemyBlocks = 111, EnemyDoomKills = 112;
    private const int CardTagsAt = 113, CardInHand = 137, CardPlayable = 138, CardShivs = 139, CardManyShivs = 140, BladeDamage = 141, KnifeTrapDamage = 142,
        CardChangingNumbers = 143, CardShoots = 144;
    private const int PotionTagsAt = 145, PotionOwned = 157, PotionUsable = 158, PotionBeltFull = 159, PotionOnOffer = 160;

    // Sums of the question: 52 numbers, then the arrows as one of 10 columns, then the melody as one of 8
    private const int FirstSum = 29, ArrowsAt = FirstSum + 52, MelodyAt = ArrowsAt + 10;

    private readonly float[] _cardTags, _potionTags, _numberTags;
    private readonly bool[] _changes; // per name of a card number: worked out during the fight
    private readonly int _doom, _accuracy, _strength, _plating, _orichalcum, _fakeOrichalcum, _osty, _arrowReady, _arrowAway, _arrowDestroyed, _knifeTrap, _blade,
        _shivsNumber, _damageNumber, _hitsNumber;

    /// <summary>What the powers and printed numbers say about the row they belong to.</summary>
    private struct Attached
    {
        internal float Doom, Shivs, Damage, Hits, Changing;
    }

    private Attached[] _attached = Array.Empty<Attached>();

    // Added up over one question, for the player who acts
    private float _accuracyNow, _strengthNow, _platingNow, _relicBlock;
    private float _ostys, _ostyLife, _ostyPart, _doomKills, _doomParts, _enemyLife;
    private float _arrowsReady, _arrowsAway, _arrowsDestroyed;
    private float _knifeTraps, _knifeTrapShivs, _knifeTrapDamage, _blades, _bladeDamage, _shootCards;
    private float _potionsOwned, _potionsUsable, _potionsOffered;

    internal ClassMech(NetFile f, Func<string, string, int> id)
    {
        _cardTags = f.F("mech.card.tags", Cards, CardTags).ToArray();
        _potionTags = f.F("mech.potion.tags", Potions, PotionTags).ToArray();
        _numberTags = f.F("mech.var.tags", Numbers, NumberTags).ToArray();
        _changes = new bool[Numbers];
        for (int i = 0; i < Numbers * NumberTags; i++)
        {
            _changes[i / NumberTags] |= i % NumberTags < ChangingNumberTags && _numberTags[i] > 0.5f;
        }
        _doom = Facts.Named(id, "power", "DOOM_POWER");
        _accuracy = Facts.Named(id, "power", "ACCURACY_POWER");
        _strength = Facts.Named(id, "power", "STRENGTH_POWER");
        _plating = Facts.Named(id, "power", "PLATING_POWER");
        _orichalcum = Facts.Named(id, "relic", "ORICHALCUM");
        _fakeOrichalcum = Facts.Named(id, "relic", "FAKE_ORICHALCUM");
        _osty = f.I("rows.regions")[Code.Pet] + Facts.Named(id, "monster", "OSTY"); // a creature row names its model by the row of the big name table; the regions begin with the four kinds of creatures
        _arrowReady = Facts.Named(id, "enum:ArrowStatus", "Retrieved");
        _arrowAway = Facts.Named(id, "enum:ArrowStatus", "Away");
        _arrowDestroyed = Facts.Named(id, "enum:ArrowStatus", "Destroyed"); // no longer in the game since 0.114, but the network still has its number
        _knifeTrap = Facts.Named(id, "card", "KNIFE_TRAP");
        _blade = Facts.Named(id, "card", "SOVEREIGN_BLADE");
        _shivsNumber = Facts.Named(id, "var_name", "CalculatedShivs");
        _damageNumber = Facts.Named(id, "var_name", "Damage");
        _hitsNumber = Facts.Named(id, "var_name", "HitCount");
    }

    internal void Fill(RowEncoder q, Facts a, Sheet s)
    {
        Begin(q.Tokens);
        for (int i = q.Tokens; i < q.Rows; i++) // first what hangs on other rows: the rows it hangs on need it below
        {
            ReadOnlySpan<short> r = q.Raw.AsSpan(i * RowEncoder.Width, RowEncoder.Width);
            switch (q.Types[i])
            {
                case Kind.Power:
                    Power(r, a.Owner(i), a);
                    break;
                case Kind.Var:
                    CardNumber(r, i, a.Owner(i), s);
                    break;
            }
        }
        for (int i = 0; i < q.Tokens; i++)
        {
            ReadOnlySpan<short> r = q.Raw.AsSpan(i * RowEncoder.Width, RowEncoder.Width);
            switch (q.Types[i])
            {
                case Kind.Creature:
                    Creature(r, i, a, s);
                    break;
                case Kind.Card:
                    Card(r, i, a.InHand(i), s);
                    break;
                case Kind.Relic when a.OwnRelic(i):
                    _relicBlock += r[Slot.RelicId] == _orichalcum ? 6f : r[Slot.RelicId] == _fakeOrichalcum ? 3f : 0f;
                    break;
                case Kind.Arrow when r[Slot.ArrowSeat] == a.Seat:
                    _arrowsReady += r[Slot.ArrowStatus] == _arrowReady ? 1f : 0f;
                    _arrowsAway += r[Slot.ArrowStatus] == _arrowAway ? 1f : 0f;
                    _arrowsDestroyed += r[Slot.ArrowStatus] == _arrowDestroyed ? 1f : 0f;
                    break;
                case Kind.Potion:
                    _potionsOwned += a.OwnPotion(i) ? 1f : 0f;
                    _potionsUsable += a.UsablePotion(i) ? 1f : 0f;
                    _potionsOffered += r[Slot.PotionZone] == Code.Offered ? 1f : 0f;
                    break;
                case Kind.Option:
                    _potionsOffered += r[Slot.OptionTable] == Code.PotionTable ? 1f : 0f;
                    break;
            }
        }
        float slots = Known(a.PotionSlots);
        bool beltFull = slots > 0.5f && _potionsOwned >= slots, offered = _potionsOffered > 0.5f;
        for (int i = 0; i < q.Tokens; i++) // potions last: each of them also says whether the belt is full, which takes all of them to know
        {
            if (q.Types[i] == Kind.Potion)
            {
                int id = Math.Clamp((int)q.Raw[i * RowEncoder.Width + Slot.PotionId], 0, Potions - 1);
                s.Set(i, PotionTagsAt, _potionTags.AsSpan(id * PotionTags, PotionTags));
                s.Set(i, PotionOwned, a.OwnPotion(i));
                s.Set(i, PotionUsable, a.UsablePotion(i));
                s.Set(i, PotionBeltFull, beltFull);
                s.Set(i, PotionOnOffer, offered);
            }
        }
        Question(a, slots, beltFull, offered, s.Sum);
    }

    private void Begin(int tokens)
    {
        if (_attached.Length < tokens)
        {
            _attached = new Attached[2 * tokens];
        }
        Array.Clear(_attached, 0, tokens);
        (_accuracyNow, _strengthNow, _platingNow, _relicBlock) = (0f, 0f, 0f, 0f);
        (_ostys, _ostyLife, _ostyPart, _doomKills, _doomParts, _enemyLife) = (0f, 0f, 0f, 0f, 0f, 0f);
        (_arrowsReady, _arrowsAway, _arrowsDestroyed) = (0f, 0f, 0f);
        (_knifeTraps, _knifeTrapShivs, _knifeTrapDamage, _blades, _bladeDamage, _shootCards) = (0f, 0f, 0f, 0f, 0f, 0f);
        (_potionsOwned, _potionsUsable, _potionsOffered) = (0f, 0f, 0f);
    }

    private void Power(ReadOnlySpan<short> r, int owner, Facts a)
    {
        if (owner < 0)
        {
            return;
        }
        int power = r[Slot.PowerId];
        float amount = r[Slot.PowerAmount];
        if (power == _doom)
        {
            _attached[owner].Doom += Known(amount);
        }
        if (a.Role(owner) == 1)
        {
            _accuracyNow += power == _accuracy ? amount : 0f;
            _strengthNow += power == _strength ? amount : 0f;
            _platingNow += power == _plating ? Known(amount) : 0f;
        }
    }

    /// <summary>A number printed on a card ("Damage 9").</summary>
    private void CardNumber(ReadOnlySpan<short> r, int row, int owner, Sheet s)
    {
        int name = Math.Clamp((int)r[Slot.VarId], 0, Numbers - 1), value = r[Slot.VarShown];
        s.Set(row, NumberAt + (value < 0 ? NumberBelowZero : Math.Min(value, NumberAbove)), true);
        s.Set(row, NumberTagsAt, _numberTags.AsSpan(name * NumberTags, NumberTags));
        s.Set(row, NumberIsZero, value == 0);
        s.Set(row, NumberIsPositive, value > 0);

        // The number of an enchantment, or one that holds for a single target only, does not count for the card itself
        if (owner >= 0 && (r[Slot.VarFlags] & Code.VarFromEnchantment) == 0 && r[Slot.VarTarget] < 0)
        {
            float counted = Known(value);
            ref Attached card = ref _attached[owner];
            card.Shivs += name == _shivsNumber ? counted : 0f;
            card.Damage += name == _damageNumber ? counted : 0f;
            card.Hits += name == _hitsNumber ? counted : 0f;
            card.Changing += _changes[name] ? counted : 0f;
        }
    }

    private void Creature(ReadOnlySpan<short> r, int row, Facts a, Sheet s)
    {
        float life = r[Slot.CreatureHp], maxLife = r[Slot.CreatureMaxHp], block = Known(r[Slot.CreatureBlock]), doom = _attached[row].Doom;
        bool alive = r[Slot.CreatureAlive] == 1, lifeKnown = life >= 0f, enemy = a.Role(row) == 2;

        // Doom kills at the end of the turn if there is at least as much of it as life
        bool doomed = doom > 0f && alive, kills = doomed && lifeKnown && doom >= life;
        float doomPart = doomed && lifeKnown ? Math.Clamp(doom / Math.Max(life, 1f), 0f, 2f) : 0f;
        s.Set(row, HasDoom, doomed);
        s.Set(row, DoomKills, kills);
        s.Set(row, DoomPart, doomPart);
        s.Set(row, DoomAmount, Log(doom)); // also of a creature that is dead already
        s.Set(row, DoomMissing, doomed && lifeKnown ? Log(Math.Max(life - doom, 0f)) : 0f);

        if (alive && r[Slot.CreatureKind] == Code.Pet && r[Slot.CreatureSeat] == a.Seat && r[Slot.CreatureModel] == _osty)
        {
            float ostyLife = lifeKnown ? life : 0f, part = Math.Clamp(ostyLife / (maxLife > 0f ? maxLife : 1f), 0f, 2f);
            s.Set(row, IsOsty, true);
            s.Set(row, OstyLife, Log(ostyLife));
            s.Set(row, OstyPart, part);
            _ostys++;
            _ostyLife += ostyLife;
            _ostyPart += part;
        }
        if (enemy)
        {
            float toBreak = lifeKnown ? life + block : 0f;
            s.Set(row, EnemyHittable, r[Slot.CreatureHittable] == 1);
            s.Set(row, EnemyLife, Log(toBreak));
            s.Set(row, EnemyBlocks, block > 0f);
            s.Set(row, EnemyDoomKills, kills);
            _doomKills += kills ? 1f : 0f;
            _doomParts += doomPart;
            _enemyLife += toBreak;
        }
    }

    private void Card(ReadOnlySpan<short> r, int row, bool inHand, Sheet s)
    {
        int id = Math.Clamp((int)r[Slot.CardId], 0, Cards - 1);
        ReadOnlySpan<float> tags = _cardTags.AsSpan(id * CardTags, CardTags);
        s.Set(row, CardTagsAt, tags);
        if (!inHand)
        {
            return; // only cards in hand have the live numbers
        }
        ref Attached printed = ref _attached[row];
        bool playable = (r[Slot.CardHandFlags] & Code.CardCanPlay) != 0, shoots = playable && tags[ShootTag] > 0.5f;
        s.Set(row, CardInHand, true);
        s.Set(row, CardPlayable, playable);
        s.Set(row, CardShivs, Log(printed.Shivs));
        s.Set(row, CardManyShivs, printed.Shivs >= 3f);
        s.Set(row, CardChangingNumbers, Log(printed.Changing));
        s.Set(row, CardShoots, shoots);
        _shootCards += shoots ? 1f : 0f;
        if (id == _blade)
        {
            float hits = printed.Hits > 0.5f ? printed.Hits : 1f, times = 1f + Known(r[Slot.CardReplay]);
            float damage = printed.Damage * hits * times;
            s.Set(row, BladeDamage, Log(damage));
            _blades++;
            _bladeDamage += damage;
        }
        if (id == _knifeTrap)
        {
            // Knife Trap throws every exhausted Shiv; upgraded it upgrades them first (6 instead of 4)
            float perShiv = (r[Slot.CardUpgrade] > 0 ? 6f : 4f) + _accuracyNow + _strengthNow, damage = printed.Shivs * Math.Max(perShiv, 0f);
            s.Set(row, KnifeTrapDamage, Log(damage));
            _knifeTraps++;
            _knifeTrapShivs += printed.Shivs;
            _knifeTrapDamage += damage;
        }
    }

    /// <summary>The 70 numbers of the question as a whole, in the order the network was taught with.</summary>
    private void Question(Facts a, float potionSlots, bool beltFull, bool potionOffered, float[] sum)
    {
        ReadOnlySpan<float> orbs = a.Orbs;
        float life = Known(a.Hp), block = Known(a.Block), orbSlots = Known(a.OrbSlots), stars = Known(a.Stars);
        float incoming = Known(a.Incoming), endBlock = Known(a.EndBlock), endDamage = Known(a.EndDamage), lossNow = Known(a.LossNow);
        int at = FirstSum;

        // Orbs
        float frost = orbs[OrbSum.FrostPassive];
        sum[at++] = orbs[OrbSum.Count] * 0.1f;
        sum[at++] = orbSlots * 0.1f;
        sum[at++] = Math.Max(orbSlots - orbs[OrbSum.Count], 0f) * 0.1f;
        sum[at++] = Is(orbSlots > 0.5f && orbs[OrbSum.Count] >= orbSlots);
        sum[at++] = orbs[OrbSum.Frost] * 0.2f;
        sum[at++] = orbs[OrbSum.Lightning] * 0.2f;
        sum[at++] = orbs[OrbSum.Dark] * 0.2f;
        sum[at++] = orbs[OrbSum.Plasma] * 0.2f;
        sum[at++] = orbs[OrbSum.Glass] * 0.2f;
        sum[at++] = Log(frost);
        sum[at++] = Math.Clamp(frost * 0.05f, 0f, 4f);
        sum[at++] = Log(orbs[OrbSum.LightningPassive]);
        sum[at++] = Log(orbs[OrbSum.DarkEvoke]);
        sum[at++] = orbs[OrbSum.FrontFrost];
        sum[at++] = orbs[OrbSum.FrontLightning];
        sum[at++] = orbs[OrbSum.FrontDark];
        sum[at++] = orbs[OrbSum.FrontPlasma];
        sum[at++] = Log(orbs[OrbSum.FrontEvoke]);

        // Does the block of the frost orbs hold? The mod's block at the end of the turn may contain it already: what is left of that block after
        // Plating and Orichalcum is taken for frost, so that it is not counted twice.
        float relicBlock = block <= 0f ? _relicBlock : 0f; // Orichalcum works only without block
        float frostCounted = Math.Max(endBlock - (_platingNow + relicBlock), 0f), frostExtra = Math.Max(frost - frostCounted, 0f);
        float withFrost = Math.Max(incoming + endDamage - block - endBlock - frostExtra, 0f);
        sum[at++] = Log(withFrost);
        sum[at++] = Math.Clamp(withFrost / Math.Max(life, 1f), 0f, 2f);
        sum[at++] = Is(incoming > 0f && frost > 0f && withFrost <= 0f);
        sum[at++] = Is(life > 0f && lossNow >= life && withFrost < life);

        // Osty takes hits for the Necrobinder; "loss now" already has him in it
        float withoutOsty = Math.Max(incoming + endDamage - block - endBlock, 0f);
        sum[at++] = Is(_ostys > 0.5f);
        sum[at++] = Log(_ostyLife);
        sum[at++] = Math.Clamp(_ostyPart, 0f, 2f);
        sum[at++] = Log(lossNow);
        sum[at++] = Is(_ostyLife > 0f && withoutOsty > 0f && lossNow <= 0f);
        sum[at++] = Is(_ostyLife > 0f && life > 0f && withoutOsty >= life && lossNow < life);
        sum[at++] = Math.Clamp(_doomKills, 0f, 5f) * 0.2f;
        sum[at++] = Math.Clamp(_doomParts, 0f, 4f) * 0.25f;

        // Arrows and melody of the Fool
        float arrows = Math.Max(Known(a.Arrows), _arrowsReady);
        int first = a.Melody & 1, second = a.Melody >> 1 & 1, third = a.Melody >> 2 & 1;
        sum[at++] = Is(arrows > 0.5f);
        sum[at++] = _arrowsAway * 0.2f;
        sum[at++] = _arrowsDestroyed * 0.2f;
        sum[at++] = first;
        sum[at++] = second;
        sum[at++] = third;
        sum[at++] = (first + second + third) * (float)(1.0 / 3.0);
        sum[at++] = Is(_shootCards > arrows);

        // Stars and blade of the Regent, Knife Trap of the Silent
        sum[at++] = Log(stars);
        sum[at++] = Is(stars >= 1f);
        sum[at++] = Is(stars >= 3f);
        sum[at++] = Log(Known(a.StarsGained));
        sum[at++] = Is(_blades > 0.5f);
        sum[at++] = Log(_bladeDamage);
        sum[at++] = Is(_knifeTraps > 0.5f);
        sum[at++] = Log(_knifeTrapShivs);
        sum[at++] = Log(_knifeTrapDamage);
        sum[at++] = Math.Clamp(_knifeTrapDamage / Math.Max(_enemyLife, 1f), 0f, 2f);

        // Potions
        sum[at++] = Math.Clamp(_potionsOwned / Math.Max(potionSlots, 1f), 0f, 2f);
        sum[at++] = Is(beltFull);
        sum[at++] = Is(potionOffered);
        sum[at++] = Math.Clamp(_potionsUsable * (float)(1.0 / 3.0), 0f, 2f);

        sum[ArrowsAt + Math.Clamp((int)arrows, 0, 9)] = 1f;
        sum[MelodyAt + a.Melody] = 1f;
    }

    /// <summary>Rows say -1 where something is not known; here that counts as 0.</summary>
    private static float Known(float v) => Math.Max(v, 0f);

    private static float Is(bool yes) => yes ? 1f : 0f;

    /// <summary>ln(1 + v) for v from 0 on. In double, because MathF.Log(1 + v) would lose the last digits that a log1p keeps.</summary>
    private static float Log(float v) => (float)Math.Log(1.0 + v);
}
