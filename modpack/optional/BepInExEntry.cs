using BepInEx;

[BepInPlugin("ifz.modpack.adapter", "IFZ.ModPack Adapter", IFZ.ModPack.ModPackInfo.Version)]
public sealed class ModPackBepInExEntry : BaseUnityPlugin
{
    private void Awake()
    {
        IFZ.ModPack.ModPackBootstrap.Init();
        Logger.LogInfo("IFZ.ModPack bootstrap invoked via BepInEx");
    }
}
