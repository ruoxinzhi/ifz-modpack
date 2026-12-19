using System;
using System.Reflection;
using IFZ.ModPack;

internal static class RegressionLifecycle
{
    private const BindingFlags HiddenStatic = BindingFlags.NonPublic | BindingFlags.Static;

    internal static void OpenNetworkWork()
    {
        MethodInfo posted = typeof(NetPatches).GetMethod("OpenPostedWork", HiddenStatic);
        MethodInfo lobby = typeof(NetPatches).GetMethod("OpenLobbyWorkGate", HiddenStatic);
        if (posted == null || lobby == null)
            throw new MissingMethodException("NetPatches lifecycle gate is unavailable");
        posted.Invoke(null, null);
        lobby.Invoke(null, null);
        NetLobby.OpenBackgroundReleases();
    }
}
