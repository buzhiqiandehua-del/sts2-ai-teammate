#nullable enable
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace SpireHost.Driver;

/// <summary>
/// "Canonical classes of identical cards". Given the candidates of a pile-sourced CARD_SELECT
/// prompt in the order the game handed them over, returns one representative per class of cards that encode
/// identically - an element of <paramref name="cards"/> - in canonical (content-key) order, and the class sizes.
/// The result must be a pure function of the PUBLIC faces of the cards (never of the pile order).
/// <paramref name="unpoweredPreviews"/> = CardSelectorPrefs.UnpoweredPreviews of the prompt: the CHOICE rows are then
/// encoded without the preview pass, and the class key must be computed the same way.
/// Registered once by the observation module (the key contains vocabulary ids, so only the encoder can compute it)
/// and reached by the CARD_SELECT owner through <see cref="RunContext.CanonicalCardClasses"/>.
/// </summary>
public delegate void CanonicalCardClasses(RunContext ctx, IReadOnlyList<CardModel> cards, PileType pile, int seat, bool unpoweredPreviews,
                                          List<CardModel> classes, List<int> counts);
