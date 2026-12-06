using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;

internal static class ConstructionHookContracts
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Verify(Assembly game, Assembly mod)
    {
        Type bridge = mod.GetType("IFZ.ModPack.NetConstructionOrders", true);
        MethodInfo install = bridge.GetMethod("Install", BindingFlags.Public | BindingFlags.Static);
        List<CodeInstruction> body = PatchProcessor.GetOriginalInstructions(install, out _);
        var resourceBodies = new HashSet<MethodInfo>();
        int direct = 0;
        for (int i = 3; i < body.Count; i++)
        {
            if (!(body[i].operand is MethodInfo call) || call.DeclaringType != bridge || call.Name != "Hook") continue;
            string typeName = body[i - 3].operand as string, methodName = body[i - 2].operand as string;
            if (typeName == null || methodName == null) continue;
            MethodInfo native = game.GetType(typeName, true).GetMethod(methodName, Members);
            RequireBody(native, typeName + "." + methodName);
            if (methodName == "DropResources") resourceBodies.Add(native);
            direct++;
        }
        if (direct != 9) throw new InvalidDataException("construction direct hook inventory changed: " + direct);
        foreach (Type type in game.GetTypes())
            foreach (MethodInfo method in type.GetMethods(Members | BindingFlags.DeclaredOnly))
                if (method.Name == "DropResources" && method.IsVirtual && !method.IsAbstract)
                {
                    RequireBody(method, method.DeclaringType.FullName + ".DropResources");
                    if (!resourceBodies.Contains(method))
                        throw new InvalidDataException("unprotected native resource override: " + method);
                }
        string[][] loopTargets = {
            new[] { "Gameplay.Units.Workers.WorkSystem.Works.ConstructableWork", "Execute", "ExecutePrefix" },
            new[] { "Gameplay.Units.Workers.WorkSystem.Works.BuildStructureWork", "Execute", "ExecutePrefix" },
            new[] { "UI.InfoPanels.StructureInProgressPanelInfo", "UpdateCostProgress", "CostPresentationPrefix" },
            new[] { "UI.InfoPanels.WorksPanels.SplitWorkPanel", "UpdateCostProgress", "CostPresentationPrefix" }
        };
        foreach (string[] target in loopTargets)
        {
            if (!body.Any(i => Equals(i.operand, target[0])) || !body.Any(i => Equals(i.operand, target[2])))
                throw new InvalidDataException("construction loop hook no longer selected: " + target[0]);
            RequireBody(game.GetType(target[0], true).GetMethod(target[1], Members | BindingFlags.DeclaredOnly),
                target[0] + "." + target[1]);
        }
        Console.WriteLine("PASS native construction installation: 13 executable targets and complete resource override coverage");
    }

    private static void RequireBody(MethodInfo method, string label)
    {
        if (method == null || method.IsAbstract || method.ContainsGenericParameters || method.GetMethodBody() == null
            || method.GetMethodBody().GetILAsByteArray().Length == 0)
            throw new InvalidDataException("native construction hook has no executable body: " + label);
    }
}
