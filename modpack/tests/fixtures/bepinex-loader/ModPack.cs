namespace IFZ.ModPack
{
    public static class ModPackInfo
    {
        public const string Version = "9.8.7";
    }

    public static class ModPackBootstrap
    {
        public static int Calls;
        public static void Init() { Calls++; }
    }
}
