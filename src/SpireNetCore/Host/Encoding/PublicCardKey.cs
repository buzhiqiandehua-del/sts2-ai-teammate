#nullable enable
using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using SpireHost.Driver;
using SpireHost.Obs.Schema;

namespace SpireHost.Obs.Encoding;

public sealed partial class ObsEncoder
{
    private ObsEncoder? _keyEncoder;

    /// <summary>
    /// Canonical classes of selection candidates that come from a pile: cards whose
    /// CHOICE rows would encode identically (content key: row columns + printed VARS) form one class; classes
    /// are returned in ascending key order with their sizes; the representative is the class's first instance in that
    /// order. This is the order the CARD_SELECT owner must give CardSelectContext.Options / OptionCounts so that the
    /// deduplicated CHOICE rows are canonical. This is the canonical card-class provider (signature
    /// CanonicalCardClasses; registered by ObsModule in every mode).
    /// <paramref name="unpoweredPreviews"/> = CardSelectorPrefs.UnpoweredPreviews of the prompt: the CHOICE rows are then
    /// encoded without the preview pass, and so is the key. Uses a private scratch encoder; no frame state is touched.
    /// </summary>
    public void CanonicalClasses(RunContext ctx, IReadOnlyList<CardModel> cards, PileType pile, int seat, bool unpoweredPreviews, List<CardModel> classes, List<int> counts)
    {
        classes.Clear();
        counts.Clear();
        if (cards.Count == 0)
        {
            return;
        }
        _keyEncoder ??= new ObsEncoder(_v, _tpl) { Options = new EncoderOptions { TargetPreviews = false, UpgradePreviews = false } };
        _keyEncoder.KeyClasses(ctx, cards, pile, seat, unpoweredPreviews, classes, counts);
    }

    private void KeyClasses(RunContext ctx, IReadOnlyList<CardModel> cards, PileType pile, int seat, bool unpowered, List<CardModel> classes, List<int> counts)
    {
        Begin(ctx, null);
        _hooks.Begin(_run, _cs);
        int aux = pile == PileType.None ? 0 : Enum(Ev.PileType, (int)pile);
        int n = cards.Count;
        for (int i = 0; i < n; i++)
        {
            EncodeCardRow(cards[i], Zone.Choice, seat, -1, 1, CardPreviewMode.Normal, unpowered, linkRow: -1, aux, selCount: 0);
        }
        int groups = Canonicalize(0, n);
        // _repOf[g] = instance index of the class representative (first instance in key order), _counts[g] = class size
        for (int g = 0; g < groups; g++)
        {
            classes.Add(cards[_repOf[g]]);
            counts.Add(_counts[g]);
        }
        _w.Clear();
        _hooks.End();
        _ctx = null!;
        _run = null!;
        _cs = null;
    }
}
