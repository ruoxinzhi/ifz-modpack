using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Install the embedded default configuration on first run. Player edits always win.
    ///
    /// Biome overlays are deliberately NOT embedded: the game reads StreamingAssets/Biomes
    /// before our Init runs, and biome files are loader-independent install.py payloads
    /// (normal overlay is a no-op vs the shipped biomes; only performance-first's aggressive
    /// set is a real change and is placed by install.py).
    /// </summary>
    public static class EmbeddedResources
    {
        private const string CFG = "IFZ.ModPack.Resources.config.modpack.json";

        /// <summary>Abstraction over a resource bag so tests can run without a real embedded assembly.</summary>
        public interface IResourceSource
        {
            Stream Open(string name);
        }

        public sealed class AssemblySource : IResourceSource
        {
            public Stream Open(string name) => Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        }

        /// <summary>In-memory source used by tests.</summary>
        public sealed class MapSource : IResourceSource
        {
            private readonly Dictionary<string, byte[]> _map;
            public MapSource(Dictionary<string, byte[]> map) { _map = map; }
            public Stream Open(string name) => _map.TryGetValue(name, out var b) ? new MemoryStream(b) : null;
        }

        public static string GameRoot()
        {
            return Directory.GetParent(Application.dataPath).FullName;
        }

        public static void ExtractAll(IResourceSource src, string gameRoot)
        {
            try { EnsureConfig(src, gameRoot); }
            catch (Exception e) { ModPackLog.Error("extract config failed", e); }
        }

        public static void EnsureConfig(IResourceSource src, string gameRoot)
        {
            string dir = Path.Combine(gameRoot, ModPackInfo.ConfigFolder);
            string path = Path.Combine(dir, ModPackInfo.ConfigFile);
            if (File.Exists(path)) return;                       // never overwrite a user/edited config
            byte[] data;
            using (Stream s = src.Open(CFG))
            {
                if (s == null) return;                          // no embedded config -> let Load() fall back to built-in defaults
                data = ReadAll(s);
            }
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, data);
            ModPackLog.Info("extracted default config -> " + path);
        }

        private static byte[] ReadAll(Stream s)
        {
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }
    }
}
