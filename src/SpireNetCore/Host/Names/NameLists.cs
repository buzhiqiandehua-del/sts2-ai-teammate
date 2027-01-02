#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Entities.Ascension;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Enchantments;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Combat;

namespace SpireHost.Obs.Vocab;

/// <summary>The lists of the game's own values that the names file speaks of, and the name of an event's option in it.</summary>
public static class NameLists
{
    public static readonly (string Name, Type? Type)[] EnumCategories =
    {
        ("CardType", typeof(CardType)), ("CardRarity", typeof(CardRarity)), ("TargetType", typeof(TargetType)),
        ("CardKeyword", typeof(CardKeyword)), ("CardTag", typeof(CardTag)), ("CardCostColor", typeof(CardCostColor)),
        ("PileType", typeof(PileType)), ("UnplayableReason", typeof(UnplayableReason)), ("OrbEvokeType", typeof(OrbEvokeType)),
        ("CardMultiplayerConstraint", typeof(CardMultiplayerConstraint)), ("IntentType", typeof(IntentType)),
        ("PowerType", typeof(PowerType)), ("PowerStackType", typeof(PowerStackType)), ("PowerInstanceType", typeof(PowerInstanceType)),
        ("RelicRarity", typeof(RelicRarity)), ("RelicStatus", typeof(RelicStatus)), ("PotionRarity", typeof(PotionRarity)),
        ("PotionUsage", typeof(PotionUsage)), ("EnchantmentStatus", typeof(EnchantmentStatus)), ("HpDisplay", typeof(HpDisplay)),
        ("CombatSide", typeof(CombatSide)), ("PlayerTurnPhase", typeof(PlayerTurnPhase)), ("MapPointType", typeof(MapPointType)),
        ("MapPointState", typeof(MapPointState)), ("RoomType", typeof(RoomType)), ("RewardType", typeof(RewardType)),
        ("GameMode", typeof(GameMode)), ("AscensionLevel", typeof(AscensionLevel)), ("ArrowStatus", Versions.ArrowStatusType),
        ("StaticHoverTip", typeof(StaticHoverTip)),
    };

    public const string RelicOptionKey = "RELIC_OPTION";
    public const string ProceedOptionKey = "PROCEED";
    public const string DialogueSuffix = ".dialogue";

    private static readonly Regex DialogueKey = new Regex(@"^(\w+)\.dialogue\.\d+$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The name of an event's option: its text key when the file knows it; else a name for its kind, "EVENT.dialogue" for
    /// the buttons of a talk and RELIC_OPTION for an option that offers a relic; else the key itself (an unknown name).
    /// </summary>
    public static string EventOptionName(VocabSet v, string textKey, bool offersRelic)
    {
        VocabSet.Category c = v["event_option_key"];
        if (c.Index.ContainsKey(textKey))
        {
            return textKey;
        }
        Match m = DialogueKey.Match(textKey);
        if (m.Success && c.Index.ContainsKey(m.Groups[1].Value + DialogueSuffix))
        {
            return m.Groups[1].Value + DialogueSuffix;
        }
        return offersRelic ? RelicOptionKey : textKey;
    }
}
