using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;

internal static class PopulationNativeContracts
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Verify(Assembly game)
    {
        Type serializer = game.GetType("Serialization.SaveLoaders.WorkSerializer", true);
        MethodInfo load = serializer.GetMethod("Load", Instance, null, Type.EmptyTypes, null);
        Require(load != null && load.ReturnType == typeof(Task), "native workforce restore: WorkSerializer.Load returns Task");
        MethodInfo prepare = serializer.GetMethod("GetWorkBase", Instance);
        Type work = game.GetType("Gameplay.Units.Player.Workers.WorkSystem.WorkBase", true);
        Require(prepare != null && prepare.ReturnType == work && prepare.GetParameters().Length == 1
            && prepare.GetParameters()[0].ParameterType.FullName == "WorkSerializedInfo",
            "native workforce restore: GetWorkBase receives the saved roster record");
        PropertyInfo maximum = work.GetProperty("MaxWorkers", Instance);
        Require(maximum != null && maximum.PropertyType == typeof(int) && maximum.SetMethod != null,
            "native workforce restore: capacity has its native integer setter");
        Type saved = game.GetType("WorkSerializedInfo", true);
        Require(saved.GetProperty("MaxWorkers", Instance)?.PropertyType == typeof(int),
            "native workforce restore: serialized capacity retains integer units");
        FieldInfo customize = serializer.GetField("_gameCustomize", Instance);
        Require(customize?.FieldType.GetProperty("WorkManagement", Instance)?.PropertyType == typeof(int),
            "native workforce restore: work management mode binding");
        Type controller = game.GetType("Gameplay.Units.Workers.WorkSystem.WorkController", true);
        MethodInfo automatic = controller.GetMethod("AssignWorker", Instance);
        Require(automatic != null && automatic.ReturnType == typeof(void)
            && automatic.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { work }),
            "native workforce restore: automatic assignment boundary is separate from explicit restoration");
        MethodInfo add = work.GetMethod("AddWorker", Instance);
        Require(add != null && add.ReturnType == typeof(bool) && add.GetParameters().Length == 1
            && add.GetParameters()[0].ParameterType.FullName == "Gameplay.Units.Characters.Character",
            "native workforce restore: explicit saved worker assignment");

        Type citizens = game.GetType("Controllers.CharacterLogic.CitizensController", true);
        Type character = game.GetType("Gameplay.Units.Characters.Character", true);
        MethodInfo removeCitizen = citizens.GetMethod("RemoveCitizen", Instance, null, new[] { character }, null);
        Require(removeCitizen != null && removeCitizen.IsPublic && removeCitizen.ReturnType == typeof(void),
            "native resident death: public RemoveCitizen(Character) capture boundary");
        MethodInfo addCitizen = citizens.GetMethod("AddCitizen", Instance);
        Require(PatchProcessor.GetOriginalInstructions(addCitizen, out _).Any(i => Equals(i.operand, removeCitizen)),
            "native resident death: every citizen subscribes removal to character destruction");
        FieldInfo destroyed = character.GetField("OnCharacterDestroyed", Instance);
        MethodInfo destroyCharacter = character.GetMethod("DestroyCharacter", Instance);
        var deathIl = PatchProcessor.GetOriginalInstructions(destroyCharacter, out _);
        int notify = deathIl.FindIndex(i => Equals(i.operand, destroyed));
        Require(destroyed?.FieldType == typeof(Action<>).MakeGenericType(character) && notify >= 0
            && deathIl.FindIndex(notify, i => i.operand is MethodInfo method
                && method.DeclaringType.FullName == "UnityEngine.Object" && method.Name == "Destroy") > notify,
            "native resident death: destruction event runs before the Unity wrapper is destroyed");

        Type group = game.GetType("Gameplay.Units.Group", true);
        EventInfo changed = group.GetEvent("CharactersNumberChanged", Instance);
        EventInfo swapped = group.GetEvent("OnCharactersSwaped", Instance);
        Require(changed?.EventHandlerType == typeof(Action<int>) && swapped?.EventHandlerType == typeof(Action),
            "native squad ownership: member count and member swap callback signatures");
        foreach (string name in new[] { "HandleCharacterAdded", "RemoveCharacter" })
        {
            FieldInfo signal = group.GetField("CharactersNumberChanged", Instance);
            bool publishes = group.GetMethods(Instance).Where(m => m.Name == name).Any(m =>
                PatchProcessor.GetOriginalInstructions(m, out _).Any(i => Equals(i.operand, signal)));
            Require(publishes, "native squad ownership: " + name + " publishes member changes");
        }
        MethodInfo swap = group.GetMethod("SwapTwoMembers", Instance);
        Require(swap != null && PatchProcessor.GetOriginalInstructions(swap, out _).Any(i =>
            Equals(i.operand, group.GetField("OnCharactersSwaped", Instance))),
            "native squad ownership: equal-size swaps publish invalidation");

        Type hq = game.GetType("Controllers.HqController", true);
        MethodInfo reset = hq.GetMethod("TryResetHq", Instance);
        var resetIl = PatchProcessor.GetOriginalInstructions(reset, out _);
        FieldInfo noHq = hq.GetField("OnNoHq", Instance);
        Require(hq.GetEvent("OnNoHq", Instance)?.EventHandlerType?.GetGenericTypeDefinition() == typeof(Action<>)
            && noHq != null && resetIl.Any(i => Equals(i.operand, noHq))
            && resetIl.Any(i => i.operand is MethodInfo method && method.Name == "Invoke"
                && method.DeclaringType == noHq.FieldType),
            "native headquarters: last-HQ callback executes synchronously in TryResetHq");
        Type ending = game.GetType("Controllers.GameOverController", true);
        MethodInfo fallen = ending.GetMethod("HandleHqFallen", Instance);
        Require(fallen != null && PatchProcessor.GetOriginalInstructions(fallen, out _).Any(i =>
            i.operand is MethodInfo method && method.Name == "PlayEndgameSequence"),
            "native headquarters: failure callback immediately enters native result sequence");
        Type manager = game.GetType("GameManager", true);
        Require(manager.GetMethods(Instance).Where(m => m.GetMethodBody() != null).Any(m =>
            PatchProcessor.GetOriginalInstructions(m, out _).Any(i => Equals(i.operand, fallen))),
            "native headquarters: GameManager wires the actual failure callback");
        Type structure = game.GetType("Gameplay.Rebuilding.Structure", true);
        MethodInfo clear = structure.GetMethod("Clear", Instance);
        Require(clear != null && PatchProcessor.GetOriginalInstructions(clear, out _).Any(i =>
            i.operand is MethodInfo method && method.Name == "Clear"
                && method.DeclaringType.FullName == "Gameplay.Rebuilding.StateMachine.StructureStateMachine"),
            "native headquarters: structure destruction clears state before delayed watchers");
    }

    private static void Require(bool result, string detail)
    {
        if (!result) throw new InvalidDataException(detail);
        Console.WriteLine("PASS " + detail);
    }
}
