using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using MegaCrit.Sts2.Core.Models;
public static class P {
  public static int Main() {
    Type[] all;
    try { all = typeof(CardModel).Assembly.GetTypes(); } catch (ReflectionTypeLoadException ex) { var l=new List<Type>(); foreach(var t in ex.Types) if(t!=null) l.Add(t); all=l.ToArray(); }
    string[] names = new string[]{"Bludgeon","Backflip","Corruption","StrikeIronclad","DefendIronclad","DingyDagger","Strike","Defend","Shiv"};
    foreach (string n in names) {
      Type t=null; foreach(var x in all) if(x!=null && x.Name==n && typeof(CardModel).IsAssignableFrom(x)) { t=x; break; }
      if (t==null) { Console.WriteLine(n+" | TYPE MISSING"); continue; }
      object inst=null; string how="ctor";
      try { inst = Activator.CreateInstance(t, true); }
      catch (Exception ex) { how = "fail:"+(ex.InnerException!=null?ex.InnerException.GetType().Name:ex.GetType().Name); try { inst = FormatterServices.GetUninitializedObject(t); } catch {} }
      string typeVal="?"; 
      try { var p=t.GetProperty("Type", BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance); typeVal = p!=null? Convert.ToString(p.GetValue(inst,null)) : "no-prop"; } catch(Exception e){ typeVal="ex:"+e.GetType().Name; }
      PropertyInfo tp = typeof(CardModel).GetProperty("Type", BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance);
      var fs = typeof(CardModel).GetFields(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.DeclaredOnly);
      foreach (var f in fs) Console.WriteLine("      field " + f.FieldType.Name + " " + f.Name);
      Console.WriteLine(n+" | "+how+" | Type="+typeVal+" | propDecl="+(tp!=null?tp.DeclaringType.Name:"none")+" virtual="+(tp!=null&&tp.GetGetMethod(true)!=null&&tp.GetGetMethod(true).IsVirtual));
    }
    return 0;
  }
}
