using System;
using System.IO;
using System.Linq;
using System.Reflection;

internal static class AreaNativeContracts
{
    internal static void Verify(Assembly game)
    {
        BindingFlags flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        string[][] cases={
         new[]{"Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaWorkController","CreateAreaWork","4"},
         new[]{"Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaWorkController","CreateTree","2"},
         new[]{"Gameplay.Units.Workers.AggregateWork","Initialize","3"},
         new[]{"Gameplay.Units.Workers.AggregateWork","DeleteWork","0"},
         new[]{"Gameplay.Units.Player.Workers.WorkSystem.WorkBase","GetTiredWorkersCount","0"},
         new[]{"UI.InfoPanels.WorksPanels.AreaWorkPanel","DeleteAreaWork","0"},
         new[]{"UI.InfoPanels.WorksPanels.PlaceItemsAreaWorkInfoPanel","DeleteAreaWork","0"},
         new[]{"Gameplay.Units.Workers.WorkSystem.Works.GatherResourcesWork","Execute","1"},
         new[]{"Gameplay.Units.Workers.PlantTreeWork","Execute","1"},
         new[]{"Gameplay.Units.Workers.WorkSystem.Works.GatherResourcesWork","GatheringDone","1"},
         new[]{"Gameplay.Units.Workers.WorkSystem.Works.GatherResourcesWork","MarkDone","0"},
         new[]{"Gameplay.Units.Workers.AggregatableWork","SetDone","0"},
         new[]{"Gameplay.ObjectOnMap.GatherableObject","RemoveFromMapData","0"},
         new[]{"Controllers.GatherableObjectContainer","AddGatherableObj","1"},
         new[]{"Controllers.GatherableObjectsFactory","Create","3"},
         new[]{"RegatherableObjectsController","CreateRegatherable","5"},
         new[]{"RegatherableObjectsController","Regrow","1"},
         new[]{"RegatherableObjectsController","OnDayChanged","1"},
         new[]{"Gameplay.ObjectOnMap.Tree","SetStartValues","4"},
         new[]{"Gameplay.ObjectOnMap.Tree","LoadCurrentState","1"}
        };
        foreach(string[] test in cases){Type type=game.GetType(test[0],true)!;MethodInfo method=type.GetMethods(flags).Single(m=>m.Name==test[1]&&m.GetParameters().Length==int.Parse(test[2]));Console.WriteLine("PASS "+method.DeclaringType!.FullName+"."+method);}
        Type area=game.GetType("Gameplay.Units.Workers.AreaWork",true)!,work=game.GetType("Gameplay.Units.Player.Workers.WorkSystem.WorkBase",true)!;
        string owner = area.GetMethod("DeleteWork",flags)!.DeclaringType!.Name;
        if(owner!="AggregateWork" && owner!="AreaWork")throw new Exception("native delete override drift: "+owner);
        foreach(string name in new[]{"OnWorkerAdded","OnWorkerRemoved","OnMaxWorkerChange","OnWorkersCountChange","OnPriorityChanged","OnWorkerRested"}){if(work.GetField(name,flags)==null)throw new Exception("native event backing field missing: "+name);Console.WriteLine("PASS native event "+name);}
        Type icon=game.GetType("Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaWorkIcon",true)!;
        if(!icon.GetMethods(flags).Any(m=>m.Name.EndsWith(".OnSpawned")&&m.GetParameters().Length==3))throw new Exception("native icon capture missing");
        Console.WriteLine("PASS native icon spawn and early aggregate delete gate");
        Type factory=game.GetType("Gameplay.Units.Workers.WorkSystem.Works.GatherResourcesWork+Factory",true)!;
        if(!factory.GetMethods(flags).Any(m=>m.Name=="Create"&&m.GetParameters().Length==1))throw new Exception("native detached work factory missing");
        Console.WriteLine("PASS native detached gathering factory Create(Data)");
        Type aggregate=game.GetType("Gameplay.Units.Workers.AggregateWork",true)!;
        if(!aggregate.GetMethods(flags).Any(m=>m.Name=="RemoveWorker"&&m.GetParameters().Length==1&&m.GetParameters()[0].ParameterType.FullName=="Gameplay.Units.Characters.Character"))throw new Exception("native roster removal missing");
        Console.WriteLine("PASS native RemoveWorker(Character) restore path");
        Type gather=game.GetType("Gameplay.Units.Workers.WorkSystem.Works.GatherResourcesWork",true)!;
        foreach(string name in new[]{"_data","_position","_timeGathering","_timeToGather"})if(gather.GetField(name,flags)==null)throw new Exception("native detached state field missing: "+name);
        if(gather.GetField("_timeGathering",flags)!.FieldType!=typeof(float)||gather.GetField("_timeToGather",flags)!.FieldType!=typeof(float))throw new Exception("native gather timing field type drift");
        if(area.GetField("_completedWorks",flags)==null)throw new Exception("native completed work state field missing");
        Console.WriteLine("PASS native detached state, gather timing and completed work fields");
        Console.WriteLine("NATIVE AREA SIGNATURES: 30 PASS");
    }
}
