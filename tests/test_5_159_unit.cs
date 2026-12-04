using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Enchantments;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;

public static class Test5159Unit
{
    static int Passed = 0;
    static int Failed = 0;

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate",
                @"F:\dev\AiTeammate\mod"
            };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };
        return RunTests();
    }

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void SetFieldOrProp(object obj, string name, object val)
    {
        if (obj == null) return;
        Type t = obj.GetType();
        while (t != null)
        {
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            t = t.BaseType;
        }
    }

    static void SetCardEnchantment(CardModel card, EnchantmentModel enchantment)
    {
        var f = typeof(CardModel).GetField("<Enchantment>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null) f.SetValue(card, enchantment);
        if (enchantment != null)
        {
            var cf = typeof(EnchantmentModel).GetField("_card", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (cf != null) cf.SetValue(enchantment, card);
        }
    }

    static void SetCardType(CardModel card, CardType type)
    {
        var f = typeof(CardModel).GetField("<Type>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null) f.SetValue(card, type);
    }

    static void SetPlayerCreature(Player player, Creature creature)
    {
        var f = typeof(Player).GetField("<Creature>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null) f.SetValue(player, creature);
    }

    static void SetModelId(object model, string entry)
    {
        Type t = model.GetType();
        while (t != null)
        {
            var f = t.GetField("<Id>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(model, new ModelId("sts2", entry)); return; }
            t = t.BaseType;
        }
    }

    static void SetCardEnergyCost(CardModel card, int cost)
    {
        var cf = typeof(CardModel).GetField("<CanonicalEnergyCost>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (cf != null) cf.SetValue(card, cost);
        try
        {
            var ec = new CardEnergyCost(card, cost, false);
            var f = typeof(CardModel).GetField("_energyCost", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f != null) f.SetValue(card, ec);
        }
        catch { }
    }

    static int RunTests()
    {
        Console.WriteLine("=== Running Directive #5.159 EnchantmentModel Unit Tests ===");

        // 1. Reflection audit of all 23 non-Mock EnchantmentModel subclasses in sts2.dll
        Assembly sts2Asm = typeof(EnchantmentModel).Assembly;
        string[] expected23 = new string[]
        {
            "Adroit", "Clone", "Corrupted", "DeprecatedEnchantment", "Glam", "Goopy", "Imbued", "Inky",
            "Instinct", "Momentum", "Nimble", "PerfectFit", "RoyallyApproved", "Sharp", "Slither",
            "SlumberingEssence", "SoulsPower", "Sown", "Spiral", "Steady", "Swift", "TezcatarasEmber", "Vigorous"
        };
        int foundCount = 0;
        int mappedCount = 0;
        foreach (string name in expected23)
        {
            Type t = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments." + name);
            if (t != null && typeof(EnchantmentModel).IsAssignableFrom(t))
            {
                foundCount++;
                try
                {
                    var inst = FormatterServices.GetUninitializedObject(t);
                    string key = FlowPatches.CardSelectFromDeckForEnchantmentPatch.MapEnchantmentToCoreKey(inst);
                    if (!string.IsNullOrEmpty(key)) mappedCount++;
                }
                catch { }
            }
        }
        Assert(foundCount == 23, "All 23 non-Mock EnchantmentModel subclasses discovered in sts2.dll (" + foundCount + "/23)");
        Assert(mappedCount == 23, "MapEnchantmentToCoreKey maps all 23 Enchantment subclasses to non-null keys (" + mappedCount + "/23)");

        // 2. Play Count Replay (Spiral & Glam)
        var spiralType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments.Spiral");
        var glamType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments.Glam");
        var spiralInst = FormatterServices.GetUninitializedObject(spiralType) as EnchantmentModel;
        var glamInst = FormatterServices.GetUninitializedObject(glamType) as EnchantmentModel;
        SetFieldOrProp(glamInst, "_status", EnchantmentStatus.Normal);

        Type strikeType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad");
        Type defendType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Cards.DefendIronclad");
        Type bludgeonType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Cards.Bludgeon");
        Type angerType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Cards.Anger");
        Type offeringType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Cards.Offering");

        var cardSpiral = FormatterServices.GetUninitializedObject(strikeType) as CardModel;
        SetCardType(cardSpiral, CardType.Attack);
        SetCardEnchantment(cardSpiral, spiralInst);

        var cardGlam = FormatterServices.GetUninitializedObject(strikeType) as CardModel;
        SetCardType(cardGlam, CardType.Attack);
        SetCardEnchantment(cardGlam, glamInst);

        var cardPlain = FormatterServices.GetUninitializedObject(strikeType) as CardModel;
        SetCardType(cardPlain, CardType.Attack);

        int spiralCount = LearnedValueStore.EstimateEffectivePlayCount(cardSpiral, null, null);
        int glamCount = LearnedValueStore.EstimateEffectivePlayCount(cardGlam, null, null);
        int plainCount = LearnedValueStore.EstimateEffectivePlayCount(cardPlain, null, null);

        var overlay = new LearnedValueStore.SimCombatOverlay();
        overlay.SimConsumedEnchantments.Add(cardGlam);
        int glamConsumedCount = LearnedValueStore.EstimateEffectivePlayCount(cardGlam, null, overlay);

        SetFieldOrProp(glamInst, "_status", EnchantmentStatus.Disabled);
        int glamDisabledCount = LearnedValueStore.EstimateEffectivePlayCount(cardGlam, null, null);

        Assert(spiralCount == 2 && glamCount == 2 && plainCount == 1, "Spiral and Glam grant 2x play count; plain card is 1x");
        Assert(glamConsumedCount == 1 && glamDisabledCount == 1, "Glam replay gated when Disabled or consumed in SimCombatOverlay");

        // 3. Damage Modifiers (Sharp, Vigorous, Instinct, Corrupted, TezcatarasEmber)
        var sharpType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments.Sharp");
        var vigType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments.Vigorous");
        var instType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments.Instinct");
        var corrType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments.Corrupted");
        var tezcType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments.TezcatarasEmber");

        var sharpInst = FormatterServices.GetUninitializedObject(sharpType) as EnchantmentModel;
        SetFieldOrProp(sharpInst, "_amount", 4);
        var vigInst = FormatterServices.GetUninitializedObject(vigType) as EnchantmentModel;
        SetFieldOrProp(vigInst, "_amount", 5);
        SetFieldOrProp(vigInst, "_status", EnchantmentStatus.Normal);
        var tezcInst = FormatterServices.GetUninitializedObject(tezcType) as EnchantmentModel;
        var instInst = FormatterServices.GetUninitializedObject(instType) as EnchantmentModel;
        var corrInst = FormatterServices.GetUninitializedObject(corrType) as EnchantmentModel;

        var cardSharp = FormatterServices.GetUninitializedObject(strikeType) as CardModel;
        SetCardType(cardSharp, CardType.Attack);
        SetCardEnchantment(cardSharp, sharpInst);

        var cardVig = FormatterServices.GetUninitializedObject(strikeType) as CardModel;
        SetCardType(cardVig, CardType.Attack);
        SetCardEnchantment(cardVig, vigInst);

        var cardTezc = FormatterServices.GetUninitializedObject(strikeType) as CardModel;
        SetCardType(cardTezc, CardType.Attack);
        SetCardEnchantment(cardTezc, tezcInst);

        var cardInst = FormatterServices.GetUninitializedObject(strikeType) as CardModel;
        SetCardType(cardInst, CardType.Attack);
        SetCardEnchantment(cardInst, instInst);

        var cardCorr = FormatterServices.GetUninitializedObject(strikeType) as CardModel;
        SetCardType(cardCorr, CardType.Attack);
        SetCardEnchantment(cardCorr, corrInst);

        double sharpAdd = LearnedValueStore.GetEnchantmentDamageAdditive(cardSharp, null);
        double vigAdd = LearnedValueStore.GetEnchantmentDamageAdditive(cardVig, null);
        double tezcAdd = LearnedValueStore.GetEnchantmentDamageAdditive(cardTezc, null);
        double instMul = LearnedValueStore.GetEnchantmentDamageMultiplier(cardInst);
        double corrMul = LearnedValueStore.GetEnchantmentDamageMultiplier(cardCorr);

        Assert(Math.Abs(sharpAdd - 4.0) < 0.001 && Math.Abs(vigAdd - 5.0) < 0.001 && Math.Abs(tezcAdd - 3.0) < 0.001, "Sharp (+4), Vigorous (+5), TezcatarasEmber (+3) additive damage matches sts2.dll");
        Assert(Math.Abs(instMul - 2.0) < 0.001 && Math.Abs(corrMul - 1.5) < 0.001, "Instinct (x2.0) and Corrupted (x1.5) multipliers match sts2.dll");

        SetFieldOrProp(vigInst, "_status", EnchantmentStatus.Disabled);
        double vigDisabledAdd = LearnedValueStore.GetEnchantmentDamageAdditive(cardVig, null);
        Assert(Math.Abs(vigDisabledAdd) < 0.001, "Vigorous additive damage disabled when Status == Disabled");

        // 4. Block Modifiers (Nimble, Goopy, Adroit)
        var nimbleType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments.Nimble");
        var goopyType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments.Goopy");
        var adroitType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments.Adroit");

        var nimbleInst = FormatterServices.GetUninitializedObject(nimbleType) as EnchantmentModel;
        SetFieldOrProp(nimbleInst, "_amount", 3);
        var goopyInst = FormatterServices.GetUninitializedObject(goopyType) as EnchantmentModel;
        SetFieldOrProp(goopyInst, "_amount", 2);
        var adroitInst = FormatterServices.GetUninitializedObject(adroitType) as EnchantmentModel;
        SetFieldOrProp(adroitInst, "_amount", 4);

        var cardNimble = FormatterServices.GetUninitializedObject(defendType) as CardModel;
        SetCardType(cardNimble, CardType.Skill);
        SetCardEnchantment(cardNimble, nimbleInst);

        var cardGoopy = FormatterServices.GetUninitializedObject(defendType) as CardModel;
        SetCardType(cardGoopy, CardType.Skill);
        SetCardEnchantment(cardGoopy, goopyInst);

        var cardAdroitAttack = FormatterServices.GetUninitializedObject(strikeType) as CardModel;
        SetCardType(cardAdroitAttack, CardType.Attack);
        SetCardEnchantment(cardAdroitAttack, adroitInst);
        SetModelId(cardAdroitAttack, "STRIKE_IRONCLAD");

        double nimbBlk = LearnedValueStore.GetEnchantmentBlockAdditive(cardNimble);
        double goopBlk = LearnedValueStore.GetEnchantmentBlockAdditive(cardGoopy);
        double adrBlk = LearnedValueStore.GetEnchantmentBlockAdditive(cardAdroitAttack);
        double estAdroitBlock = LearnedValueStore.EstimateCardEffectiveBlock(cardAdroitAttack, null, null);
        Assert(Math.Abs(nimbBlk - 3.0) < 0.001 && Math.Abs(goopBlk - 2.0) < 0.001 && Math.Abs(adrBlk - 4.0) < 0.001, "Nimble (+3), Goopy (+2), Adroit (+4) block additive amounts match");

        Assert(Math.Abs(estAdroitBlock - 4.0) < 0.001, "Adroit Attack card provides 4 block even with 0 native BlockVar");

        // 5. Corrupted self-damage & Beam Search Lethal Guard
        var simNodeSuicide = new NativeTacticalRlEngine.BeamNode();
        simNodeSuicide.Steps = new List<NativePlannedAction> { new NativePlannedAction() };
        simNodeSuicide.Sim = new LearnedValueStore.SimCombatOverlay();
        simNodeSuicide.Sim.SimSelfHpLossFromCards = 2; // Corrupted self-damage 2 HP

        var creature = FormatterServices.GetUninitializedObject(typeof(Creature)) as Creature;
        SetFieldOrProp(creature, "_currentHp", 2); // 2 HP -> taking 2 self damage leaves 0 HP!
        SetFieldOrProp(creature, "_maxHp", 50);
        var player = FormatterServices.GetUninitializedObject(typeof(Player)) as Player;
        SetPlayerCreature(player, creature);

        double scoreLethal = NativeTacticalRlEngine.EvaluateTerminalBeamScore(null, player, 3, simNodeSuicide);
        Assert(scoreLethal <= -20000.0, "Beam search rejects lethal Corrupted self-damage dropping actor HP <= 0 (score=" + scoreLethal + ")");

        SetFieldOrProp(creature, "_currentHp", 30); // 30 HP -> safe to take 2 self damage
        double scoreSafe = NativeTacticalRlEngine.EvaluateTerminalBeamScore(null, player, 3, simNodeSuicide);
        Assert(scoreSafe > -100.0, "Beam search permits non-lethal Corrupted self-damage (score=" + scoreSafe + ")");

        // 6. Smart Enchantment Card Selection (ScoreCardForEnchantment)
        var cardCost3 = FormatterServices.GetUninitializedObject(bludgeonType) as CardModel;
        SetCardType(cardCost3, CardType.Attack);
        SetModelId(cardCost3, "BLUDGEON");
        SetCardEnergyCost(cardCost3, 3);

        var cardCost0 = FormatterServices.GetUninitializedObject(angerType) as CardModel;
        SetCardType(cardCost0, CardType.Attack);
        SetModelId(cardCost0, "ANGER");
        SetCardEnergyCost(cardCost0, 0);

        var slitherType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments.Slither");
        var slitherInst = FormatterServices.GetUninitializedObject(slitherType) as EnchantmentModel;
        double scSlither3 = DeckSynergyEvaluator.ScoreCardForEnchantment(cardCost3, slitherInst, player, null);
        double scSlither0 = DeckSynergyEvaluator.ScoreCardForEnchantment(cardCost0, slitherInst, player, null);
        Assert(scSlither3 > scSlither0 + 20.0, "Slither prefers 3-cost Bludgeon over 0-cost Anger (3-cost=" + scSlither3 + ", 0-cost=" + scSlither0 + ")");

        var cardExhaust = FormatterServices.GetUninitializedObject(offeringType) as CardModel;
        SetCardType(cardExhaust, CardType.Skill);
        SetModelId(cardExhaust, "OFFERING");
        SetCardEnergyCost(cardExhaust, 0);
        SetFieldOrProp(cardExhaust, "<Keywords>k__BackingField", new HashSet<CardKeyword>() { CardKeyword.Exhaust });

        var cardNonExhaust = FormatterServices.GetUninitializedObject(defendType) as CardModel;
        SetCardType(cardNonExhaust, CardType.Skill);
        SetModelId(cardNonExhaust, "DEFEND_IRONCLAD");
        SetCardEnergyCost(cardNonExhaust, 1);

        var soulsPowerType = sts2Asm.GetType("MegaCrit.Sts2.Core.Models.Enchantments.SoulsPower");
        var soulsPowerInst = FormatterServices.GetUninitializedObject(soulsPowerType) as EnchantmentModel;
        double scSoulsExhaust = DeckSynergyEvaluator.ScoreCardForEnchantment(cardExhaust, soulsPowerInst, player, null);
        double scSoulsNonExhaust = DeckSynergyEvaluator.ScoreCardForEnchantment(cardNonExhaust, soulsPowerInst, player, null);
        Assert(scSoulsExhaust > scSoulsNonExhaust + 30.0, "SoulsPower strongly prefers Exhaust card Offering over Defend (Exhaust=" + scSoulsExhaust + ", NonExhaust=" + scSoulsNonExhaust + ")");

        // 7. Official Chinese HUD Localization & BBCode Stripping
        string sharpSummary = LearnedValueStore.GetLocalizedEnchantmentSummary(sharpInst);
        string sharpTag = LearnedValueStore.GetLocalizedEnchantmentShortTag(sharpInst);
        Assert(!sharpSummary.Contains("[style") && !sharpSummary.Contains("[/style]"), "BBCode stripped from localized summary: " + sharpSummary);
        Assert(sharpTag == "[锋利+4]", "Short tag formatted correctly: " + sharpTag);

        // 8. Build Fingerprint verification
        string code = File.ReadAllText(@"F:\dev\AiTeammate\src\AiTeammateMod.cs");
        bool hasFingerprint = code.Contains("Directive #5.159") || code.Contains("Directive #5.16");
        Assert(hasFingerprint, "Build Fingerprint matches Directive #5.159 string");

        Console.WriteLine("\nSummary: " + Passed + " passed, " + Failed + " failed");
        return Failed == 0 ? 0 : 1;
    }
}
