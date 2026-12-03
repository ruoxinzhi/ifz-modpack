using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using IFZ.ModPack;

internal static class StructureRegistrationRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        string directory = Path.Combine(Path.GetTempPath(), "ifz-structure-registration-" + Guid.NewGuid().ToString("N"));
        try
        {
            NetCoop.Reset(); NetBases.Reset();
            object structure = null;
            int before = NetCoop.OwnershipRevision;
            bool registered = NetCoop.RegisterControlledStructure("stable-building", "p1", 1f, 2f, structure);
            int registeredRevision = NetCoop.OwnershipRevision;
            check("Structure registration: first registration publishes one ownership change",
                registered && registeredRevision == before + 1 && NetCoop.Dirty,
                "the first ownership record must remain observable by the roster and persistence");
            NetCoop.Save(directory);
            bool repeated = true;
            for (int i = 0; i < 200; i++)
                repeated &= NetCoop.RegisterControlledStructure("stable-building", "p1", 1f, 2f, structure);
            check("Structure registration: repeated unchanged scans do not publish or dirty the world",
                repeated && NetCoop.OwnershipRevision == registeredRevision && !NetCoop.Dirty
                    && NetCoop.ControlledStructures.Count == 1,
                "a completed-building scan runs every half second; identical records must be idempotent");

            bool moved = NetCoop.RegisterControlledStructure("stable-building", "p1", 3f, 4f, structure);
            var buildings = NetCoop.ControlledStructures;
            check("Structure registration: real position changes remain observable",
                moved && NetCoop.OwnershipRevision == registeredRevision + 1 && NetCoop.Dirty
                    && buildings.Count == 1 && buildings[0].X == 3f && buildings[0].Z == 4f,
                "idempotence must not suppress updated positions in the controlled-building roster");

            NetCoop.Save(directory);
            int movedRevision = NetCoop.OwnershipRevision;
            bool captured = NetCoop.TransferControlledStructure("stable-building", "p2");
            int captureRevision = NetCoop.OwnershipRevision;
            bool staleRejected = !NetCoop.RegisterControlledStructure("stable-building", "p1", 3f, 4f, structure);
            NetCoop.Save(directory);
            bool sameNewOwner = NetCoop.RegisterControlledStructure("stable-building", "p2", 3f, 4f, structure);
            check("Structure registration: capture publishes once and later scans preserve the new owner",
                captured && captureRevision == movedRevision + 1 && staleRejected && sameNewOwner
                    && NetCoop.StructureOwner("stable-building") == "p2"
                    && NetCoop.OwnershipRevision == captureRevision && !NetCoop.Dirty,
                "a stale scan cannot take back captured territory or broadcast an unchanged ownership table");
            TransferContext(check, true);
            TransferContext(check, false);
        }
        finally
        {
            NetCoop.Reset(); NetBases.Reset();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private static void TransferContext(Action<string, bool, string> check, bool success)
    {
        NetCoop.Reset(); NetBases.Reset();
        using (var native = new NativeContext(success))
        {
            var structure = new Consumer(native.Old);
            NetCoop.RegisterControlledStructure("context-building", "p1", 1f, 2f, structure);
            NetCoop.Enter("p3");
            bool transferred = NetCoop.TransferControlledStructure("context-building", "p2");
            check("Structure transfer: " + (success ? "success" : "refusal") + " restores both caller owner contexts",
                transferred == success && NetCoop.CurrentOwner == "p3" && NetTreasury.CurrentOwner == "p3"
                    && NetCoop.StructureOwner("context-building") == (success ? "p2" : "p1")
                    && ReferenceEquals(structure.Controller, success ? native.New : native.Old),
                "colony context and purse context must both return to the caller after a native ownership transfer");
        }
    }

    private sealed class Controller
    {
        private void TryAddStockroom(object structure) { }
    }

    private sealed class Consumer
    {
        private Controller _controller;
        public Consumer(Controller controller) { _controller = controller; }
        public Controller Controller { get { return _controller; } }
    }

    private sealed class NativeContext : IDisposable
    {
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
        private readonly Dictionary<FieldInfo, object> Fields = new Dictionary<FieldInfo, object>();
        private readonly Dictionary<object, object> Previous = new Dictionary<object, object>();
        private readonly IDictionary Purses;
        public readonly Controller Old = new Controller(), New = new Controller();

        public NativeContext(bool allowDestination)
        {
            Purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Static).GetValue(null);
            foreach (DictionaryEntry pair in Purses) Previous[pair.Key] = pair.Value;
            Purses.Clear();
            Set("_typesResolved", true); Set("_stockroomsType", typeof(Controller));
            Set("_tryAddStockroom", typeof(Controller).GetMethod("TryAddStockroom", BindingFlags.Instance | BindingFlags.NonPublic));
            Purses["p1"] = Seat(Old, true); Purses["p2"] = Seat(New, allowDestination);
        }

        private void Set(string name, object value)
        {
            FieldInfo field = typeof(NetTreasury).GetField(name, Static);
            Fields[field] = field.GetValue(null); field.SetValue(null, value);
        }

        private static object Seat(Controller controller, bool native)
        {
            Type type = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(type, true);
            type.GetField("Native").SetValue(seat, native); type.GetField("Controller").SetValue(seat, controller);
            return seat;
        }

        public void Dispose()
        {
            foreach (var pair in Fields) pair.Key.SetValue(null, pair.Value);
            Purses.Clear(); foreach (var pair in Previous) Purses[pair.Key] = pair.Value;
            NetCoop.Enter("p1");
        }
    }
}
