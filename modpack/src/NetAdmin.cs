using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace IFZ.ModPack
{
    /// <summary>
    /// Room moderation. A public room needs three verbs before anyone will host one:
    /// see who is in it, remove someone, and keep them out.
    ///
    /// Bans key on the Steam id when there is one, because an IP changes and a display
    /// name is a lie. Name bans stay as a fallback for TCP-only rooms. The list is written
    /// next to the colony file so a restart does not invite the same person back.
    /// </summary>
    public static class NetAdmin
    {
        public const string FileName = "admin.json";

        public sealed class Paper
        {
            public List<string> BannedSteamIds = new List<string>();
            public List<string> BannedNames = new List<string>();
            public string Note;
        }

        private static readonly HashSet<string> BannedIds = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> BannedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static int BanCount { get { return BannedIds.Count + BannedNames.Count; } }
        public static int Kicks { get; private set; }
        public static string LastAction { get; private set; }

        public static void Reset()
        {
            BannedIds.Clear();
            BannedNames.Clear();
            Kicks = 0;
        }

        /// <summary>True when this peer must not enter. Empty fields are simply not matched.</summary>
        public static bool IsBanned(string steamId, string name)
        {
            if (!string.IsNullOrEmpty(steamId) && BannedIds.Contains(steamId)) return true;
            if (!string.IsNullOrEmpty(name) && BannedNames.Contains(name)) return true;
            return false;
        }

        /// <summary>Ban by Steam id when known, otherwise by name. Returns what was stored.</summary>
        public static string Ban(string steamId, string name)
        {
            if (!string.IsNullOrEmpty(steamId))
            {
                BannedIds.Add(steamId);
                LastAction = "ban " + steamId;
                return "steam:" + steamId;
            }
            if (string.IsNullOrEmpty(name)) return null;
            BannedNames.Add(name);
            LastAction = "ban " + name;
            return "name:" + name;
        }

        public static bool Unban(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            if (key.StartsWith("steam:", StringComparison.Ordinal))
                return BannedIds.Remove(key.Substring(6));
            if (key.StartsWith("name:", StringComparison.Ordinal))
                return BannedNames.Remove(key.Substring(5));
            return BannedIds.Remove(key) || BannedNames.Remove(key);
        }

        public static void NoteKick(string owner, string name)
        {
            Kicks++;
            LastAction = "kick " + (string.IsNullOrEmpty(owner) ? name : owner);
        }

        /// <summary>One line for the admin tab.</summary>
        public static string Line()
        {
            if (BanCount == 0) return "封禁名单：空 · 已踢 " + Kicks + " 次";
            return "封禁 " + BanCount + " 条 · 已踢 " + Kicks + " 次";
        }

        public static List<string> Keys()
        {
            var list = new List<string>();
            foreach (string id in BannedIds) list.Add("steam:" + id);
            foreach (string n in BannedNames) list.Add("name:" + n);
            return list;
        }

        // ---------------------------------------------------------- persistence

        public static void Save(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return;
            try
            {
                Directory.CreateDirectory(directory);
                var paper = new Paper { Note = "IFZ.ModPack moderation" };
                foreach (string id in BannedIds) paper.BannedSteamIds.Add(id);
                foreach (string n in BannedNames) paper.BannedNames.Add(n);
                File.WriteAllText(Path.Combine(directory, FileName),
                    Newtonsoft.Json.JsonConvert.SerializeObject(paper,
                        Newtonsoft.Json.Formatting.Indented), Encoding.UTF8);
            }
            catch (Exception e) { ModPackLog.Warn("admin save failed: " + e.Message); }
        }

        public static int Load(string directory)
        {
            try
            {
                string path = Path.Combine(directory ?? "", FileName);
                if (!File.Exists(path)) return 0;
                Paper paper = Newtonsoft.Json.JsonConvert.DeserializeObject<Paper>(
                    File.ReadAllText(path, Encoding.UTF8));
                if (paper == null) return 0;
                BannedIds.Clear();
                BannedNames.Clear();
                if (paper.BannedSteamIds != null)
                    for (int i = 0; i < paper.BannedSteamIds.Count; i++)
                        if (!string.IsNullOrEmpty(paper.BannedSteamIds[i]))
                            BannedIds.Add(paper.BannedSteamIds[i]);
                if (paper.BannedNames != null)
                    for (int i = 0; i < paper.BannedNames.Count; i++)
                        if (!string.IsNullOrEmpty(paper.BannedNames[i]))
                            BannedNames.Add(paper.BannedNames[i]);
                return BanCount;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("admin load failed: " + e.Message);
                return 0;
            }
        }
    }
}
