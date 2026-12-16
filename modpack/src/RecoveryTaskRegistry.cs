using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    internal static class RecoveryTaskRegistry
    {
        internal sealed class Entry
        {
            internal string Key, Label, Description;
            internal Action Handler;
        }

        private static readonly List<Entry> Tasks = new List<Entry>();

        internal static void Register(string key, string label, string description, Action handler)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(description) || handler == null)
            { Remove(key); return; }

            foreach (Entry task in Tasks)
            {
                if (task.Key != key) continue;
                task.Label = label;
                task.Description = description;
                task.Handler = handler;
                return;
            }
            Tasks.Add(new Entry { Key = key, Label = label, Description = description, Handler = handler });
        }

        internal static bool Contains(string key, Action handler)
        {
            if (string.IsNullOrEmpty(key) || handler == null) return false;
            foreach (Entry task in Tasks)
                if (task.Key == key && ReferenceEquals(task.Handler, handler)) return true;
            return false;
        }

        internal static bool Remove(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            for (int i = Tasks.Count - 1; i >= 0; i--)
                if (Tasks[i].Key == key) Tasks.RemoveAt(i);
            return true;
        }

        internal static List<Entry> Snapshot()
        { return new List<Entry>(Tasks); }

        internal static void Clear()
        { Tasks.Clear(); }
    }
}
