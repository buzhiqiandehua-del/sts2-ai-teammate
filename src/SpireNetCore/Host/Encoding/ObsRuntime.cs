#nullable enable
using System;
using SpireHost.Driver;
using SpireHost.Driver.Combat;
using SpireHost.Driver.Rooms;
using SpireHost.Obs.Encoding;
using SpireHost.Obs.Vocab;

namespace SpireHost.Obs;

/// <summary>Makes encoders and knows which classes work on a question.</summary>
public static class ObsRuntime
{
    /// <summary>What <see cref="WarmUp"/> has to translate before the first question.</summary>
    public static readonly Type[] TypesForWarmUp =
    {
        typeof(ObsEncoder), typeof(FrameWriter), typeof(QuestionInSlices), typeof(EncoderOptions), typeof(EncoderStats), typeof(GameNumbers), typeof(ListenerScope), typeof(VocabSet),
        typeof(Templates), typeof(LocText), typeof(NameLists), typeof(RunContext), typeof(FightsWon), typeof(EnemyTurns), typeof(Decision), typeof(LegalAction), typeof(GameRef),
        typeof(CombatContext), typeof(CombatSeatInfo), typeof(PlayerDrawKnowledge), typeof(DrawPileKnowledge), typeof(DrawPileKnowledgePatches),
        // the list of moves
        typeof(CombatHandler), typeof(CombatReadiness), typeof(OutOfCombatPotions), typeof(CardSelectFrame), typeof(CardSelectContext), typeof(SelectionRules), typeof(CanonicalCandidates),
        typeof(CardClassKey), typeof(RemoteCandidates), typeof(SelectionCapture),
    };

    /// <param name="catalogHash">Stands in the head of every question; the network's file was made for the same one.</param>
    public static ObsEncoder NewEncoder(VocabSet names, int catalogHash) => new ObsEncoder(names, new Templates()) { CatalogHash = catalogHash };
}
