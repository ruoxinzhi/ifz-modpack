using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class NetAreaMirrorRecoveryRegressionTests
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private sealed class Point
    {
        public long ID;
    }

    private sealed class TreeElements
    {
        public readonly List<Draft> Elements = new List<Draft>();
    }

    private sealed class TreeSet
    {
        public readonly TreeElements Trees = new TreeElements();
    }

    private sealed class TreesConfig
    {
        public readonly TreeSet ConiferousTreeSet = new TreeSet();
        public readonly TreeSet DeciduousTreeSet = new TreeSet();
        public readonly TreeSet PalmsTreeSet = new TreeSet();
        public readonly TreeSet TropicalTreeSet = new TreeSet();
    }

    private sealed class Draft
    {
        public string PrefabName = "test_tree";
        public readonly PrefabHolder Prefab = new PrefabHolder();
    }

    private sealed class PrefabHolder
    {
        public object GetComponent(Type type) { return new object(); }
    }

    private sealed class MapData
    {
        public readonly Dictionary<long, Point> Points = new Dictionary<long, Point>();
        public int AddCalls, DuplicateAdds;

        public void Add(Point point)
        {
            AddCalls++;
            if (Points.ContainsKey(point.ID))
            {
                DuplicateAdds++;
                throw new ArgumentException("An item with the same key has already been added. Key: " + point.ID);
            }
            Points.Add(point.ID, point);
        }

        public void Remove<T>(T point)
        {
            FieldInfo id = typeof(T).GetField("ID", BindingFlags.Public | BindingFlags.Instance);
            if (id != null) Points.Remove((long)id.GetValue(point));
        }
    }

    private sealed class AreaMap
    {
        public readonly MapData Data = new MapData();
    }

    private sealed class Tree : MonoBehaviour
    {
        public long Id;
        public bool IsDestroyed;
        public bool GatheringDisable;
        public Action<Tree> Destroyed;

        public void SetStartValues(Quaternion rotation, Vector3 position, Vector3 scale, bool ignore)
        { transform.position = position; }

        public void SetCurrentLocalScale(Vector3 scale) { transform.localScale = scale; }
        public void FireDestroyed() { Action<Tree> callback = Destroyed; if (callback != null) callback(this); }
    }

    private sealed class Container
    {
        public readonly Dictionary<long, Tree> GatherableObjects = new Dictionary<long, Tree>();
        public void Add(Tree tree)
        {
            tree.Destroyed += RemoveGatherable;
            GatherableObjects[tree.Id] = tree;
        }
        private void RemoveGatherable(Tree tree)
        {
            tree.Destroyed -= RemoveGatherable;
            GatherableObjects.Remove(tree.Id);
        }
    }

    private sealed class Controller
    {
        private readonly AreaMap _map;
        private readonly Container _container;
        public readonly TreesConfig _treesConfig = new TreesConfig();
        public readonly Dictionary<long, Point> _growingTreeInfos = new Dictionary<long, Point>();
        public bool FailAlways;
        public int Created, Leaked;

        public Controller(AreaMap map, Container container)
        {
            _map = map;
            _container = container;
            Draft draft = new Draft();
            _treesConfig.DeciduousTreeSet.Trees.Elements.Add(draft);
        }

        public void CreateRegatherable(Point point, object prefab, Vector3 position, Quaternion rotation, Vector3 scale)
        {
            Created++;
            Tree tree = new Tree { Id = point.ID };
            if (FailAlways)
            {
                Leaked++;
                throw new InvalidOperationException("native creation failed after instantiation");
            }
            try { _map.Data.Add(point); }
            catch
            {
                Leaked++;
                throw;
            }
            _container.Add(tree);
        }
    }

    private static void ResetAndBind(AreaMap map, Container container, Controller controller)
    {
        NetAreaWorks.Reset();
        NetAreaWorks.Active = () => true;
        NetAreaWorks.GuestMode = () => true;
        NetAreaWorks.MySeat = () => "p1";
        Time.unscaledTime = 100f;
        GameBridge.ClearResolveCache();
        Bind("MapEssentials.Map", typeof(AreaMap), map);
        Bind("Controllers.GatherableObjectContainer", typeof(Container), container);
        Bind("RegatherableObjectsController", typeof(Controller), controller);
        Bind("Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaWorkController", typeof(Controller), controller);
    }

    private static void Bind(string name, Type type, object instance)
    {
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", All).GetValue(null);
        types[name] = type;
        typeof(ReflectionUtil).GetField("_assemblyCount", All)
            .SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
        var resolved = (IDictionary)typeof(GameBridge).GetField("Resolved", All).GetValue(null);
        resolved[type] = instance;
        var times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", All).GetValue(null);
        times[type] = Time.unscaledTime;
    }

    private static void ReceiveWorld(string id)
    {
        NetMessage message = new NetMessage(NetAreaWorks.MessageType, new NetWriter()
            .U8(2).Text(id).Bool(false).Bool(false).Text("test_tree")
            .Text("{\"ID\":" + id + "}").Text("")
            .F32(1f).F32(2f).F32(3f).F32(0f)
            .F32(1f).F32(2f).F32(3f).F32(1f).F32(1f).F32(1f)
            .F32(1f).F32(1f).F32(1f).Build());
        NetAreaWorks.Receive(message.Payload);
    }

    private static int PendingWorldCount()
    {
        return ((IDictionary)typeof(NetAreaWorks).GetField("PendingWorld", All).GetValue(null)).Count;
    }

    public static void Run(Action<string, bool, string> check)
    {
        IDictionary types = (IDictionary)typeof(ReflectionUtil).GetField("Resolved", All).GetValue(null);
        IDictionary instances = (IDictionary)typeof(GameBridge).GetField("Resolved", All).GetValue(null);
        IDictionary times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", All).GetValue(null);
        Dictionary<object, object> oldTypes = Copy(types), oldInstances = Copy(instances), oldTimes = Copy(times);
        FieldInfo assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", All);
        object oldCount = assemblyCount.GetValue(null);
        float oldTime = Time.unscaledTime;
        List<string> oldMessages = new List<string>(UnityEngine.Debug.Messages);
        Func<bool> active = NetAreaWorks.Active, guest = NetAreaWorks.GuestMode;
        Func<string> seat = NetAreaWorks.MySeat;
        try
        {
            const string id = "239537284";
            long staleId = long.Parse(id);
            Newtonsoft.Json.JsonConvert.DeserializeObject<Point>("{\"ID\":1}");
            var map = new AreaMap();
            map.Data.Points[staleId] = new Point { ID = staleId };
            var container = new Container();
            var stale = new Tree { Id = staleId, IsDestroyed = true };
            container.Add(stale);
            UnityEngine.Object.Destroy(stale);
            var controller = new Controller(map, container);
            ResetAndBind(map, container, controller);
            ReceiveWorld(id);
            UnityEngine.Debug.Messages.Clear();
            NetAreaWorks.ApplyPending();
            string warning = UnityEngine.Debug.Messages.Count == 0 ? ""
                : UnityEngine.Debug.Messages[UnityEngine.Debug.Messages.Count - 1];
            bool repaired = controller.Created == 1 && controller.Leaked == 0
                && PendingWorldCount() == 0 && container.GatherableObjects.ContainsKey(stale.Id)
                && GameBridge.Alive(container.GatherableObjects[stale.Id]);
            NetAreaWorks.ApplyPending();
            stale.FireDestroyed();
            check("Area mirror recovery: stale native map data is retired before recreating one tree",
                repaired && controller.Created == 1 && controller.Leaked == 0 && PendingWorldCount() == 0
                    && container.GatherableObjects.ContainsKey(stale.Id)
                    && GameBridge.Alive(container.GatherableObjects[stale.Id]),
                "created=" + controller.Created + " leaked=" + controller.Leaked
                    + " duplicates=" + map.Data.DuplicateAdds + " pending=" + PendingWorldCount()
                    + (warning.Length == 0 ? "" : " warning=" + warning));

            NetAreaWorks.Reset();
            map = new AreaMap();
            map.Data.Points[staleId] = new Point { ID = staleId };
            container = new Container();
            stale = new Tree { Id = staleId, IsDestroyed = true };
            container.Add(stale);
            UnityEngine.Object.Destroy(stale);
            controller = new Controller(map, container) { FailAlways = true };
            ResetAndBind(map, container, controller);
            ReceiveWorld(id);
            for (int i = 0; i < 200; i++)
            {
                Time.unscaledTime += 60f;
                Bind("MapEssentials.Map", typeof(AreaMap), map);
                Bind("Controllers.GatherableObjectContainer", typeof(Container), container);
                Bind("RegatherableObjectsController", typeof(Controller), controller);
                Bind("Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaWorkController", typeof(Controller), controller);
                NetAreaWorks.ApplyPending();
            }
            check("Area mirror recovery: persistent construction failures stop after bounded retries",
                controller.Created <= 3 && PendingWorldCount() == 0,
                "attempts=" + controller.Created + " pending=" + PendingWorldCount());
        }
        finally
        {
            NetAreaWorks.Reset();
            NetAreaWorks.Active = active; NetAreaWorks.GuestMode = guest; NetAreaWorks.MySeat = seat;
            Restore(types, oldTypes); Restore(instances, oldInstances); Restore(times, oldTimes);
            assemblyCount.SetValue(null, oldCount); Time.unscaledTime = oldTime;
            UnityEngine.Debug.Messages.Clear(); UnityEngine.Debug.Messages.AddRange(oldMessages);
        }
    }
    private static Dictionary<object, object> Copy(IDictionary source)
    {
        var copy = new Dictionary<object, object>();
        foreach (DictionaryEntry entry in source) copy[entry.Key] = entry.Value;
        return copy;
    }
    private static void Restore(IDictionary target, Dictionary<object, object> source)
    {
        target.Clear();
        foreach (var pair in source) target[pair.Key] = pair.Value;
    }
}
