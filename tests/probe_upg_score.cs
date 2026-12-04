using System;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Cards;
using AiTeammate;

public static class ProbeUpgScore
{
    static CardModel RealCard(string typeName)
    {
        Type t = null;
        foreach (var x in typeof(CardModel).Assembly.GetTypes())
            if (x.Name == typeName && typeof(CardModel).IsAssignableFrom(x)) { t = x; break; }
        if (t == null) return null;
        return (CardModel)Activator.CreateInstance(t, true);
    }
    public static void Main()
    {
        string[] names = { "Apotheosis", "Corruption", "WellLaidPlans", "Apparition", "Discovery", "Hologram",
            "Afterimage", "CalculatedGamble", "StrikeIronclad", "DefendSilent", "Armaments", "Malaise",
            "StormOfSteel", "HiddenDaggers", "KnifeTrap", "TrueGrit", "FeedingFrenzy", "ToolsOfTheTrade" };
        foreach (var n in names)
        {
            CardModel c = RealCard(n);
            if (c == null) { Console.WriteLine(n + " NO_TYPE"); continue; }
            CardUpgradeDiff d = CardUpgradeDiffEvaluator.GetDiff(c);
            double q = CardUpgradeDiffEvaluator.UpgradeQualityScore(d, c, null, null);
            Console.WriteLine(n + " valid=" + d.Valid + " cost=" + d.CostBefore + "->" + d.CostAfter
                + " kwBefore=" + string.Join(",", d.KeywordsBefore.ToArray())
                + " kwAfter=" + string.Join(",", d.KeywordsAfter.ToArray())
                + " Q=" + q.ToString("F1")
                + (string.IsNullOrEmpty(d.Error) ? "" : " ERR=" + d.Error));
        }
        int swept = CardUpgradeDiffEvaluator.SweepAllUpgradeable();
        Console.WriteLine("SWEEP computed=" + swept);
    }
}
