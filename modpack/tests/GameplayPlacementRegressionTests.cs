using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class GameplayPlacementRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    public static void Run(Action<string, bool, string> check)
    {
        PlacementState(check);
        PlacementWireAndAuthority(check);
    }

    private static void PlacementState(Action<string, bool, string> check)
    {
        Rect oldBound = MapEssentials.Map.RawBound;
        MapEssentials.TerrainMapper oldMapper = MapEssentials.Map.Mapper;
        var mapTypes = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        mapTypes["MapEssentials.Map"] = typeof(MapEssentials.Map);
        MapEssentials.Map.Mapper = new MapEssentials.TerrainMapper { TerrainHeight = 17.5f };
        MapEssentials.Map.RawBound = new Rect(-50f, -50f, 100f, 100f);
        var submitted = new List<string>();
        object squad = new object();
        object oldCursor = GameInput.CursorsManager.CurrentCursor;
        NativeGameplayPlacement.CanControl = target => ReferenceEquals(target, squad);
        NativeGameplayPlacement.CanSubmit = () => true;
        NativeGameplayPlacement.WorldMousePosition = () => new Vector3(12.34f, 4.56f, -7.89f);
        NativeGameplayPlacement.Submit = (target, action, position) =>
            submitted.Add(action + ":" + position.x + "," + position.y + "," + position.z);
        NativeGameplayPlacement.IsWorldCursor = (Func<object, bool>)Delegate.CreateDelegate(typeof(Func<object, bool>),
            typeof(UiGameplayBridge).GetMethod("IsWorldCursor", Hidden));
        NativeGameplayPlacement.PointerOverUi = () => false;
        try
        {
            NativeGameplayPlacement.Apply();
            check("Gameplay placement: default, squad and weapon cursors install placement and cancel hooks",
                NativeGameplayPlacement.InputAvailable && HarmonyLib.Harmony.CountFor("ifz.modpack.gameplay-placement") == 6,
                "hook count=" + HarmonyLib.Harmony.CountFor("ifz.modpack.gameplay-placement"));
            bool began = NativeGameplayPlacement.Begin(squad, 1);
            NativeGameplayPlacement.WorldMousePosition = () => new Vector3(51f, 0f, 0f);
            bool vanillaPrimary = NativeGameplayPlacement.PrimaryPrefix(new GameInput.DefaultGameCursor(), 0.05f);
            check("Gameplay placement: an out-of-map click keeps placement active and suppresses native squad movement",
                began && !vanillaPrimary && NativeGameplayPlacement.Active && submitted.Count == 0,
                "active=" + NativeGameplayPlacement.Active + " submitted=" + submitted.Count);

            bool secondaryContinuesVanilla = NativeGameplayPlacement.SecondaryPrefix(new GameInput.DefaultGameCursor(), 0.05f);
            check("Gameplay placement: right-click cancels without issuing a native squad order",
                !secondaryContinuesVanilla && !NativeGameplayPlacement.Active && submitted.Count == 0,
                "active=" + NativeGameplayPlacement.Active + " submitted=" + submitted.Count);

            NativeGameplayPlacement.Begin(squad, 0);
            Input.Down[KeyCode.Escape] = true;
            NativeGameplayPlacement.Tick();
            Input.Down.Remove(KeyCode.Escape);
            check("Gameplay placement: Escape cancels and leaves no stale target",
                !NativeGameplayPlacement.Active && submitted.Count == 0,
                "active=" + NativeGameplayPlacement.Active);

            NativeGameplayPlacement.Begin(squad, 0);
            bool openPause = NetMenus.GameplayEscapePrefix();
            check("Gameplay placement: the game's Escape route cancels placement without opening pause",
                !openPause && !NativeGameplayPlacement.Active,
                "pause route continued=" + openPause + " active=" + NativeGameplayPlacement.Active);

            NativeGameplayPlacement.Begin(squad, 0);
            Input.Down[KeyCode.Escape] = true;
            NativeGameplayPlacement.Tick();
            bool pauseAfterTick = NetMenus.GameplayEscapePrefix();
            Input.Down.Remove(KeyCode.Escape);
            check("Gameplay placement: cancelling in the mod tick also suppresses pause for that frame",
                !pauseAfterTick && !NativeGameplayPlacement.Active,
                "pause route continued=" + pauseAfterTick + " active=" + NativeGameplayPlacement.Active);

            NativeGameplayPlacement.WorldMousePosition = () => new Vector3(12.34f, 4.56f, -7.89f);
            foreach (object selection in new object[] { new Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaScavengeCursor(),
                                                     new Gameplay.Units.SquadsSelectionCursor() })
            {
                string name = selection.GetType().Name;
                GameInput.CursorsManager.CurrentCursor = selection;
                bool armed = NativeGameplayPlacement.Begin(squad, 1);
                check("Gameplay placement: an active " + name + " keeps its own map gesture",
                    !armed && !NativeGameplayPlacement.Active, "armed=" + armed);
                NativeGameplayPlacement.Cancel();

                GameInput.CursorsManager.CurrentCursor = new Gameplay.Units.Cursors.SquadCursor();
                bool started = NativeGameplayPlacement.Begin(squad, 0);
                GameInput.CursorsManager.CurrentCursor = selection;
                NativeGameplayPlacement.Tick();
                check("Gameplay placement: switching to " + name + " dismisses the placement prompt before release",
                    started && !NativeGameplayPlacement.Active && submitted.Count == 0,
                    "active=" + NativeGameplayPlacement.Active + " submitted=" + submitted.Count);
                NativeGameplayPlacement.Cancel();

                GameInput.CursorsManager.CurrentCursor = new Gameplay.Units.Cursors.SquadCursor();
                started = NativeGameplayPlacement.Begin(squad, 1);
                GameInput.CursorsManager.CurrentCursor = selection;
                // CursorsManager can dispatch mouse-up before the mod's next Tick.
                bool nativeRelease = NativeGameplayPlacement.PrimaryPrefix(selection, .3f);
                check("Gameplay placement: same-frame " + name + " release reaches native drag cleanup without deploying",
                    started && nativeRelease && !NativeGameplayPlacement.Active && submitted.Count == 0,
                    "nativeRelease=" + nativeRelease + " submitted=" + submitted.Count);
                NativeGameplayPlacement.Cancel(); submitted.Clear();
            }
            GameInput.CursorsManager.CurrentCursor = new Gameplay.Units.Cursors.SquadWeaponCursor();
            NativeGameplayPlacement.Begin(squad, 1);
            bool continueVanilla = NativeGameplayPlacement.PrimaryPrefix(new Gameplay.Units.Cursors.SquadWeaponCursor(), 0.05f);
            check("Gameplay placement: one valid primary map click submits the exact action and point once",
                !continueVanilla && !NativeGameplayPlacement.Active
                    && submitted.Count == 1 && submitted[0] == "1:12.34,4.56,-7.89",
                submitted.Count == 0 ? "no command" : submitted[0]);
        }
        finally
        {
            NativeGameplayPlacement.RemoveAll();
            GameInput.CursorsManager.CurrentCursor = oldCursor;
            MapEssentials.Map.RawBound = oldBound;
            MapEssentials.Map.Mapper = oldMapper;
            Input.Down.Remove(KeyCode.Escape);
        }
    }

    private static void PlacementWireAndAuthority(Action<string, bool, string> check)
    {
        Vector3 requested = new Vector3(12.34f, 5.67f, -8.9f);
        NetMessage frame = NetCmd.EncGameplayPlacement(1, 77, requested, 9);
        byte action; int handle; Vector3 decoded;
        bool roundTrip = NetCmd.DecGameplayPlacement(frame.Payload, out action, out handle, out decoded);
        check("Gameplay placement protocol: the placement action, owned squad and 3D map coordinate round-trip",
            roundTrip && action == 1 && handle == 77 && Math.Abs(decoded.x - requested.x) < .011f
                && Math.Abs(decoded.y - requested.y) < .011f && Math.Abs(decoded.z - requested.z) < .011f,
            "ok=" + roundTrip + " handle=" + handle + " action=" + action);

        byte[] extended = new byte[frame.Payload.Length + 1];
        Array.Copy(frame.Payload, extended, frame.Payload.Length);
        check("Gameplay placement protocol: an unexpected trailing byte is rejected",
            !NetCmd.DecGameplayPlacement(extended, out action, out handle, out decoded), "");

        NetMessage cancel = NetCmd.EncGameplayPlacementCancel(77, 10);
        bool cancelRoundTrip = NetCmd.DecGameplayPlacement(cancel.Payload, out action, out handle, out decoded);
        check("Gameplay placement protocol: cancelling travel uses the same bounded command without a map point",
            cancelRoundTrip && action == 2 && handle == 77
                && decoded.x == 0f && decoded.y == 0f && decoded.z == 0f,
            "ok=" + cancelRoundTrip + " action=" + action + " handle=" + handle);
        bool invalidAction = !NetCmd.DecGameplayPlacement(
            NetCmd.EncGameplayPlacement(3, 77, Vector3.zero, 10).Payload,
            out action, out handle, out decoded);
        check("Gameplay placement protocol: unknown placement operations stay rejected", invalidAction, "");

        IDictionary handles = (IDictionary)typeof(NetHost).GetField("Handles", Hidden).GetValue(null);
        IDictionary byHandle = (IDictionary)typeof(NetHost).GetField("ByHandle", Hidden).GetValue(null);
        IDictionary owners = (IDictionary)typeof(NetCoop).GetField("SquadOwner", Hidden).GetValue(null);
        int nextHandle = (int)typeof(NetHost).GetField("_nextHandle", Hidden).GetValue(null);
        FieldInfo revisionField = typeof(NetCoop).GetField("<SquadOwnershipRevision>k__BackingField", Hidden);
        int revision = (int)revisionField.GetValue(null);
        string priorOwner = NetCoop.CurrentOwner;
        Rect oldBound = MapEssentials.Map.RawBound;
        MapEssentials.TerrainMapper oldMapper = MapEssentials.Map.Mapper;
        var mapTypes = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        object squad = new object();
        int squadHandle = 0, executed = 0;
        byte receivedAction = 255;
        Vector3 received = Vector3.zero;
        string detail = null;
        try
        {
            MapEssentials.Map.RawBound = new Rect(-50f, -50f, 100f, 100f);
            mapTypes["MapEssentials.Map"] = typeof(MapEssentials.Map);
            var mapper = new MapEssentials.TerrainMapper { TerrainHeight = 23.75f };
            MapEssentials.Map.Mapper = mapper;
            Vector3 ground;
            bool sampled = GameplayPlacementMap.TrySampleGroundForPlacement(new Vector3(8f, 999f, 9f), out ground);
            check("Gameplay placement: host replaces camera height with the sampled terrain height",
                sampled && ground.x == 8f && ground.y == 23.75f && ground.z == 9f,
                "ground=" + ground.x + "," + ground.y + "," + ground.z);
            mapper.ThrowOnSample = true;
            Vector3 failedGround;
            check("Gameplay placement: a failed terrain sample rejects placement instead of using camera height",
                !GameplayPlacementMap.TrySampleGroundForPlacement(new Vector3(8f, 999f, 9f), out failedGround)
                    && failedGround.y == 999f, "fallback height must remain unused");
            mapper.ThrowOnSample = false;
            NetCoop.Enter("p0");
            squadHandle = NetHost.HandleOf(squad);
            NetCoop.NoteSquadOwner(squadHandle, "p0");
            var env = new NetCmd.Env
            {
                HostAuthority = false,
                ResolveGroup = candidate => candidate == squadHandle ? squad : null,
                GameplayPlacement = (kind, target, point) =>
                {
                    executed++;
                    receivedAction = kind;
                    if (kind != 2) received = point;
                    return null;
                }
            };
            NetMessage accepted = NetCmd.Execute(NetCmd.EncGameplayPlacement(0, squadHandle,
                new Vector3(8f, 2f, 9f), 11), env);
            NetReader ok = new NetReader(accepted.Payload); ok.U16();
            bool acceptedPlacement = ok.Bool(); detail = ok.Text();
            check("Gameplay placement authority: the host executes a valid placement for its owner's squad",
                acceptedPlacement && executed == 1 && received.x == 8f && received.y == 2f && received.z == 9f,
                detail);

            Vector3 beforeCancel = received;
            MapEssentials.Map.RawBound = new Rect(100f, 100f, 20f, 20f);
            NetMessage canceled = NetCmd.Execute(NetCmd.EncGameplayPlacementCancel(squadHandle, 111), env);
            NetReader cancelOk = new NetReader(canceled.Payload); cancelOk.U16();
            bool acceptedCancel = cancelOk.Bool(); string cancelDetail = cancelOk.Text();
            check("Gameplay placement authority: cancel travel is accepted even when the origin is outside the map",
                acceptedCancel && executed == 2 && receivedAction == 2 && received.x == beforeCancel.x
                    && received.y == beforeCancel.y && received.z == beforeCancel.z,
                cancelDetail);
            MapEssentials.Map.RawBound = new Rect(-50f, -50f, 100f, 100f);

            NetMessage outside = NetCmd.Execute(NetCmd.EncGameplayPlacement(1, squadHandle,
                new Vector3(51f, 0f, 0f), 12), env);
            NetReader outOfBounds = new NetReader(outside.Payload); outOfBounds.U16();
            bool rejectedBounds = !outOfBounds.Bool();
            check("Gameplay placement authority: the host rejects map-edge violations before execution",
                rejectedBounds && executed == 2, "executed=" + executed);

            NetCoop.NoteSquadOwner(squadHandle, "p1");
            NetMessage foreign = NetCmd.Execute(NetCmd.EncGameplayPlacement(1, squadHandle,
                new Vector3(1f, 0f, 1f), 13), env);
            NetReader ownership = new NetReader(foreign.Payload); ownership.U16();
            bool rejectedOwner = !ownership.Bool();
            check("Gameplay placement authority: a guest cannot place against another seat's squad",
                rejectedOwner && executed == 2, "executed=" + executed);
        }
        finally
        {
            if (squadHandle != 0)
            {
                handles.Remove(squad); byHandle.Remove(squadHandle); owners.Remove(squadHandle);
            }
            typeof(NetHost).GetField("_nextHandle", Hidden).SetValue(null, nextHandle);
            revisionField.SetValue(null, revision);
            NetCoop.Enter(priorOwner);
            MapEssentials.Map.RawBound = oldBound;
            MapEssentials.Map.Mapper = oldMapper;
        }
    }
}

namespace GameInput
{
    internal static class CursorsManager { public static object CurrentCursor { get; set; } }
}

namespace Gameplay.Units
{
    internal sealed class SquadsSelectionCursor : GameInput.DefaultGameCursor { }
}

namespace Gameplay.Units.Workers.WorkSystem.AreaWorkSystem
{
    internal sealed class AreaScavengeCursor : GameInput.DefaultGameCursor { }
}
