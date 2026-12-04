using System;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

// #5.168 read-only probe: dump the real NecrobinderCardPool card type names + metadata so the
// acceptance suite can address real cards instead of guessing class names.
public static class Probe5168
{
    public static int Main(string[] args)
    {
        Type[] types;
        try { types = typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(x => x != null).ToArray(); }

        string[] wanted = new string[]
        {
            "Bodyguard","DefendNecrobinder","StrikeNecrobinder","Unleash","Calcify","Squeeze","Rattle",
            "BoneShards","Sacrifice","SicEm","Flatten","Poke","Fetch","Snap","RightHandHand","HighFive",
            "Protector","DevourLife","Haunt","Soulbound","SoulStorm","SpiritOfAsh","Pagestorm","Eidolon",
            "BansheesCry","PullFromBelow","Veilpiercer","Shroud","TimesUp","NoEscape","DeathsDoor",
            "BlightStrike","Deathbringer","EndOfDays","NegativePulse","Oblivion","Scourge","Countdown",
            "ReaperForm","Underworld","CaptureSpirit","Dirge","GlimpseBeyond","GraveWarden","Reave",
            "Seance","Severance","DanseMacabre","SleightOfFlesh","Debilitate","Misery","Neurosurg",
            "Friendship","Cacophony","Demesne","NecroMastery","SentryMode","Lethality","CallOfTheVoid",
            "ForbiddenGrimoire","Afterlife","Cleanse","Invoke","LegionOfBone","PullAggro","Reanimate",
            "Spur","Destroy","Eradicate","Reap","Sow","TheScythe","Dredge","Graveblast","DeathMarch",
            "Defile","BorrowedTime","Delay","Melancholy","Undeath","SculptingStrike","Bury","Parse",
            "DrainPower","Wisp","Transfigure","Defy","Fear","Hang","Putrefy","SharedFate","Malaise"
        };

        foreach (string w in wanted)
        {
            Type t = types.FirstOrDefault(x => x.Name == w && typeof(CardModel).IsAssignableFrom(x));
            if (t == null) { Console.WriteLine("MISSING " + w); continue; }
            string extra = "";
            try
            {
                var card = (CardModel)Activator.CreateInstance(t, true);
                extra = " cost=" + (card.EnergyCost != null ? card.EnergyCost.Canonical.ToString() : "?")
                    + " type=" + card.Type
                    + " target=" + card.TargetType;
                if (card.DynamicVars != null)
                {
                    var keys = card.DynamicVars.Keys.ToArray();
                    extra += " vars=" + string.Join(",", keys);
                }
            }
            catch (Exception ex) { extra = " <ctor: " + ex.GetType().Name + ">"; }
            Console.WriteLine("OK " + w + extra);
        }
        return 0;
    }
}
