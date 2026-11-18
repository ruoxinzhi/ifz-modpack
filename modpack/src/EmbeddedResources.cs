using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Self-contained delivery. The config file and HUD art are embedded into this assembly
    /// and written to disk on first run, so installing the mod is just "drop IFZ.ModPack.dll
    /// (+0Harmony.dll) into BepInEx/plugins". Existing files are never overwritten - user
    /// edits always win.
    ///
    /// Biome overlays are deliberately NOT embedded: the game reads StreamingAssets/Biomes
    /// before our Init runs, and biome files are loader-independent install.py payloads
    /// (normal overlay is a no-op vs the shipped biomes; only performance-first's aggressive
    /// set is a real change and is placed by install.py).
    /// </summary>
    public static class EmbeddedResources
    {
        private const string RES_PREFIX = "IFZ.ModPack.Resources.";
        private const string CFG = RES_PREFIX + "config.modpack.json";
        private const string ASSET_PREFIX = RES_PREFIX + "assets.";

        /// <summary>Abstraction over a resource bag so tests can run without a real embedded assembly.</summary>
        public interface IResourceSource
        {
            string[] Names { get; }
            Stream Open(string name);
        }

        public sealed class AssemblySource : IResourceSource
        {
            public string[] Names => Assembly.GetExecutingAssembly().GetManifestResourceNames();
            public Stream Open(string name) => Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        }

        /// <summary>In-memory source used by tests.</summary>
        public sealed class MapSource : IResourceSource
        {
            private readonly Dictionary<string, byte[]> _map;
            public MapSource(Dictionary<string, byte[]> map) { _map = map; }
            public string[] Names
            {
                get { var a = new string[_map.Count]; _map.Keys.CopyTo(a, 0); return a; }
            }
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
            try { EnsureAssets(src, gameRoot); }
            catch (Exception e) { ModPackLog.Error("extract HUD art failed", e); }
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

        public static void EnsureAssets(IResourceSource src, string gameRoot)
        {
            string dir = Path.Combine(gameRoot, ModPackInfo.ConfigFolder, "assets");
            foreach (string name in src.Names)
            {
                if (!name.StartsWith(ASSET_PREFIX)) continue;
                string fileName = name.Substring(ASSET_PREFIX.Length);
                Directory.CreateDirectory(dir);
                string dst = Path.Combine(dir, fileName);
                if (File.Exists(dst)) continue;                 // never overwrite an edited asset
                using (Stream s = src.Open(name))
                using (FileStream f = File.Create(dst))
                {
                    if (s != null) s.CopyTo(f);
                }
                ModPackLog.Info("extracted HUD art -> " + dst);
            }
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
