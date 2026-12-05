using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

// The host borrows the scene's actual container. Pure colony tests supply the
// same read/write boundary rather than accidentally exercising a stale ledger.
internal sealed class NativeHostTreasuryFixture : IDisposable
{
    private readonly Dictionary<FieldInfo, object> _saved = new Dictionary<FieldInfo, object>();
    public NativeHostTreasuryFixture()
    {
        var rooms = new Controllers.StockroomsController();
        Set(typeof(GameBridge), "_stockrooms", rooms);
        Type container = rooms.Container.GetType();
        Set(typeof(NetTreasury), "_resourceIdType", typeof(Gameplay.GameResources.ResourceID));
        Set(typeof(NetTreasury), "_getQuantity", container.GetMethod("GetResourceQuantity"));
        Set(typeof(NetTreasury), "_tryRemove", container.GetMethod("TryRemoveResource"));
        Set(typeof(NetTreasury), "_add", container.GetMethod("AddResource"));
        Set(typeof(NetTreasury), "_forceAdd", container.GetMethod("ForceAddResource"));
    }
    private void Set(Type type, string name, object value)
    {
        FieldInfo field = type.GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
        _saved[field] = field.GetValue(null); field.SetValue(null, value);
    }
    public void Dispose() { foreach (var entry in _saved) entry.Key.SetValue(null, entry.Value); }
}
