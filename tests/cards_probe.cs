using System;using System.IO;using System.Reflection;
public class Program{public static void Main(){AppDomain.CurrentDomain.AssemblyResolve+=(s,a)=>{var n=new AssemblyName(a.Name).Name+".dll";var p=Path.Combine(@"F:/SteamLibrary/steamapps/common/Slay the Spire 2/data_sts2_windows_x86_64",n);return File.Exists(p)?Assembly.LoadFrom(p):null;};
var asm=Assembly.LoadFrom(@"F:/SteamLibrary/steamapps/common/Slay the Spire 2/data_sts2_windows_x86_64/sts2.dll");
Type cb=null; foreach(var t in asm.GetTypes()){ if(t.Name=="CardModel"&&t.IsClass){cb=t;break;} }
string[] want={"BladeDance","CloakAndDagger","InfiniteBlades","Uppercut","Bash","ShrugItOff","HeavyBlade","Inflame","DeadlyPoison","NoxiousFumes","Catalyst","BouncingFlask","Acrobatics","Prepared","CalculatedGamble","Backflip","DaggerThrow","Neutralize","Survivor","LegSweep","Dualcast","BallLightning","ColdSnap","Zap","StrikeNecrobinder","DefendNecrobinder","DefendDefect","StrikeDefect","DaggerSpray","Offering","Whirlwind","Bludgeon","StrikeSilent","DefendSilent","DefendIronclad","StrikeIronclad","Stardust","Nock","Uproar","ShadowShield"};
foreach(var t in asm.GetTypes()){ if(!t.IsClass||t.IsAbstract||!cb.IsAssignableFrom(t)) continue; for(int i=0;i<want.Length;i++){ if(t.Name==want[i]) Console.WriteLine("OK "+want[i]); } }
}}
