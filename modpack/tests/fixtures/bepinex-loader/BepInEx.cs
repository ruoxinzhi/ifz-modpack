using System;

namespace BepInEx
{
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class BepInPlugin : Attribute
    {
        public readonly string GUID;
        public readonly string Name;
        public readonly string Version;
        public BepInPlugin(string guid, string name, string version)
        {
            GUID = guid;
            Name = name;
            Version = version;
        }
    }

    public class TestLogger
    {
        public void LogInfo(object message) { }
    }

    public class BaseUnityPlugin : UnityEngine.MonoBehaviour
    {
        protected TestLogger Logger { get { return new TestLogger(); } }
    }
}
