using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Native map work keeps its native UI and runs in the host's world.</summary>
    public static class NetAreaWorks
    {
        public const byte CommandKind = 28, MessageType = 30;
        public const byte Create = 1, Cancel = 2, Workforce = 3;
        private const int MaxTasks = 4096, MaxItems = 8192, MaxPeople = 16384;
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const string HarmonyId = "ifz.modpack.area-work";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly JsonSerializerSettings SafeNativeJsonSettings = CreateSafeNativeJsonSettings();

        private sealed class UnityVector3JsonConverter : JsonConverter
        {
            public override bool CanConvert(Type objectType) { return objectType == typeof(Vector3); }

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                Vector3 vector = (Vector3)value;
                writer.WriteStartObject();
                writer.WritePropertyName("x"); writer.WriteValue(vector.x);
                writer.WritePropertyName("y"); writer.WriteValue(vector.y);
                writer.WritePropertyName("z"); writer.WriteValue(vector.z);
                writer.WriteEndObject();
            }

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue,
                JsonSerializer serializer)
            {
                JObject value = JObject.Load(reader);
                JToken x = value["x"], y = value["y"], z = value["z"];
                if (x == null || y == null || z == null)
                    throw new JsonSerializationException("area vector must contain x, y and z");
                return new Vector3((float)x, (float)y, (float)z);
            }
        }

        private static JsonSerializerSettings CreateSafeNativeJsonSettings()
        {
            var settings = new JsonSerializerSettings
            {
                MaxDepth = 64,
                TypeNameHandling = TypeNameHandling.None,
                ReferenceLoopHandling = ReferenceLoopHandling.Ignore
            };
            settings.Converters.Add(new UnityVector3JsonConverter());
            return settings;
        }

        public static Func<bool> Active, GuestMode, CanSend;
        public static Func<string> MySeat;
        public static Action<Intent> Submit;
        public static Action<NetMessage> Publish;
        public static Action<string> Say;

        public sealed class Item
        {
            public string MapId = "", TreeType = "", Draft = "", NativeData = "";
            public float X, Y, Z, Rotation, Progress;
            public bool Plant, Gathered;
            internal WeakReference Native;
        }
        public sealed class Intent
        {
            public byte Kind, WorkKind;
            public string Key = "", Type = "", Resource = "";
            public int Generation, Amount;
            public bool All;
            public readonly List<Item> Items = new List<Item>();
        }
        public sealed class SaveData
        {
            public string Key, Owner, Type, Resource;
            public int Generation;
            public List<Item> Items = new List<Item>();
            public List<string> People;
        }
        public sealed class WorldData
        {
            public string MapId, Draft, PointJson, GrowthJson;
            public bool Removed, GatheringDisable;
            public float X,Y,Z,Rotation,StartX,StartY,StartZ,ScaleX,ScaleY,ScaleZ,CurrentX,CurrentY,CurrentZ;
            internal WeakReference Native;
            internal bool GrowthCaptured;
            internal GrowthSnapshot GrowthState;
            internal WorldSnapshot LastPublished;
        }
        internal struct GrowthSnapshot
        {
            internal bool Present, IgnoreDailyLimit, BeingReplanted;
            internal long Id;
            internal int ChoppingDay;
            internal CompactVector RotationCompact, PositionCompact, StartScaleCompact, CurrentScaleCompact;
            internal Vector3 StartPosition, StartScale, CurrentScale;
            internal Quaternion StartRotation;
        }
        internal struct CompactVector
        {
            internal bool Present;
            internal float X,Y,Z;
        }
        internal struct WorldSnapshot
        {
            internal bool Valid, Removed, GatheringDisable;
            internal string MapId, Draft, PointJson, GrowthJson;
            internal float X,Y,Z,Rotation,StartX,StartY,StartZ,ScaleX,ScaleY,ScaleZ,CurrentX,CurrentY,CurrentZ;
        }
        private sealed class State
        {
            internal string Key, Owner, Type, Resource;
            internal int Generation, Maximum, Initial, Priority, Tired, Completed;
            internal float Progress;
            internal bool Retired;
            internal readonly List<Item> Items = new List<Item>();
            internal readonly List<string> People = new List<string>();
            internal readonly Dictionary<string, float> Profit = new Dictionary<string, float>(StringComparer.Ordinal);
            internal readonly Dictionary<string, float> StartingProfit = new Dictionary<string, float>(StringComparer.Ordinal);
        }
        private sealed class Record
        {
            internal object Work; internal State State; internal byte[] Last;
        }
        private sealed class Context
        {
            internal string Owner; internal Context Previous; internal bool Mirror;
            internal object Controller, Work, Icon;
            internal readonly Dictionary<object, string> PreviousOwners = new Dictionary<object, string>();
            internal readonly Dictionary<object, object> PreviousPurses = new Dictionary<object, object>();
            internal readonly List<object> Children = new List<object>();
        }
        private sealed class MirrorQueue<T> where T : class
        {
            internal sealed class Entry
            {
                internal string Key;
                internal T State;
                internal int Failures;
                internal float RetryAt;
            }

            private readonly Dictionary<string, LinkedListNode<Entry>> _entries =
                new Dictionary<string, LinkedListNode<Entry>>(StringComparer.Ordinal);
            private readonly LinkedList<Entry> _order = new LinkedList<Entry>();

            public int Count { get { return _entries.Count; } }
            internal IEnumerable<string> Keys { get { return _entries.Keys; } }
            internal IEnumerable<T> Values
            {
                get { foreach (Entry entry in _order) yield return entry.State; }
            }
            internal T Get(string key)
            {
                LinkedListNode<Entry> node;
                return _entries.TryGetValue(key, out node) ? node.Value.State : null;
            }
            internal void Set(string key, T state)
            {
                LinkedListNode<Entry> node;
                if (!_entries.TryGetValue(key, out node))
                {
                    node = _order.AddLast(new Entry { Key = key });
                    _entries.Add(key, node);
                }
                node.Value.State = state;
                node.Value.Failures = 0;
                node.Value.RetryAt = 0f;
            }
            internal Entry Rotate()
            {
                LinkedListNode<Entry> node = _order.First;
                _order.RemoveFirst();
                _order.AddLast(node);
                return node.Value;
            }
            internal void Remove(string key)
            {
                LinkedListNode<Entry> node;
                if (!_entries.TryGetValue(key, out node)) return;
                _entries.Remove(key);
                _order.Remove(node);
            }
            internal void Clear()
            {
                _entries.Clear();
                _order.Clear();
            }
            internal void Failed(Entry entry, string label, Exception error)
            {
                // A native member that is not there never appears on a retry, so a reflection
                // mismatch used to cost three warnings and four seconds before it gave up.
                bool permanent = IsPermanent(error);
                int failures = ++entry.Failures;
                if (permanent || failures >= MirrorFailureLimit)
                {
                    Remove(entry.Key);
                    ModPackLog.Warn(label + (permanent
                        ? " dropped: native member missing | map="
                        : " dropped after " + MirrorFailureLimit + " failures | map=")
                        + entry.Key + " | " + Detail(error));
                    return;
                }
                entry.RetryAt = Time.unscaledTime + (failures == 1 ? .5f : 2f);
                ModPackLog.Warn(label + ": " + Detail(error));
            }

            private static bool IsPermanent(Exception error)
            {
                for (Exception e = error; e != null; e = e.InnerException)
                    if (e is MissingMethodException || e is MissingFieldException) return true;
                return false;
            }
        }
        private static readonly Dictionary<string, Record> Tasks = new Dictionary<string, Record>(StringComparer.Ordinal);
        private static readonly Dictionary<object, string> Owners = new Dictionary<object, string>();
        private static readonly MirrorQueue<State> Pending = new MirrorQueue<State>();
        private static readonly Dictionary<string, int> Retired = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly HashSet<string> Gathered = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<SaveData> Restoring = new List<SaveData>();
        private static readonly Dictionary<string,WorldData> World = new Dictionary<string,WorldData>(StringComparer.Ordinal);
        private static readonly MirrorQueue<WorldData> PendingWorld = new MirrorQueue<WorldData>();
        private const int MirrorFailureLimit=3;
        private static readonly List<string> WorldOrder = new List<string>();
        private static readonly Queue<string> DirtyWorld = new Queue<string>();
        private static readonly HashSet<string> DirtyWorldKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> BaselineKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<string,Item> SavedNativeItems = new Dictionary<string,Item>(StringComparer.Ordinal);
        private static readonly HashSet<string> MapManifest = new HashSet<string>(StringComparer.Ordinal);
        private static bool _hasMapManifest;
        private static bool _receivingBaseline, _visionBaseline;
        private static Context _creating;
        private static int _mirror, _generation, _worldCursor;
        private static float _nextSample;
        private static bool Enabled() { return Active != null && Active(); }
        private static bool IsGuest() { return GuestMode != null && GuestMode(); }
        private static void Notify(string value) { if (Say != null) Say(value); }
        private static object Controller()
        { return GameBridge.Resolve("Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaWorkController"); }

        public static int Install()
        {
            Harmony.UnpatchAll(HarmonyId); int count = 0;
            Type controller = ReflectionUtil.FindType("Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaWorkController");
            MethodInfo create = controller == null ? null : controller.GetMethod("CreateAreaWork", Instance);
            if (create != null)
            {
                Harmony.Patch(create, new HarmonyMethod(typeof(NetAreaWorks).GetMethod("CreatePrefix")),
                    new HarmonyMethod(typeof(NetAreaWorks).GetMethod("CreatePostfix")), null,
                    new HarmonyMethod(typeof(NetAreaWorks).GetMethod("CreateFinalizer"))); count++;
            }
            count += Hook("Gameplay.Units.Workers.AggregateWork", "Initialize", "InitializePrefix");
            count += Hook("Gameplay.Units.Player.Workers.WorkSystem.WorkBase", "DeleteWork", "CancelPrefix");
            count += Hook("Gameplay.Units.Workers.AggregateWork", "DeleteWork", "CancelPrefix");
            count += Hook("Gameplay.Units.Workers.AreaWork", "DeleteWork", "CancelPrefix");
            count += Hook("Gameplay.Units.Player.Workers.WorkSystem.WorkBase", "GetTiredWorkersCount", "TiredCountPrefix");
            count += Hook("UI.InfoPanels.WorksPanels.AreaWorkPanel", "DeleteAreaWork", "CancelUiPrefix");
            count += Hook("UI.InfoPanels.WorksPanels.PlaceItemsAreaWorkInfoPanel", "DeleteAreaWork", "CancelUiPrefix");
            Type iconType = ReflectionUtil.FindType("Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaWorkIcon");
            if (iconType != null) foreach (MethodInfo method in iconType.GetMethods(Instance | BindingFlags.DeclaredOnly))
                if (method.Name.EndsWith(".OnSpawned", StringComparison.Ordinal) && method.GetParameters().Length == 3)
                { Harmony.Patch(method, new HarmonyMethod(typeof(NetAreaWorks).GetMethod("CreateIconPrefix")), null); count++; }
            count += HookExecute("Gameplay.Units.Workers.WorkSystem.Works.GatherResourcesWork");
            count += HookExecute("Gameplay.Units.Workers.PlantTreeWork");
            Type gather = ReflectionUtil.FindType("Gameplay.Units.Workers.WorkSystem.Works.GatherResourcesWork");
            MethodInfo gathered = gather == null ? null : gather.GetMethod("GatheringDone", Instance);
            if(gathered!=null){Harmony.Patch(gathered,null,new HarmonyMethod(typeof(NetAreaWorks).GetMethod("GatheringPostfix")));count++;}
            Type mapObject=ReflectionUtil.FindType("Gameplay.ObjectOnMap.GatherableObject");
            MethodInfo removed=mapObject==null?null:mapObject.GetMethod("RemoveFromMapData",Instance);
            if(removed!=null){Harmony.Patch(removed,null,new HarmonyMethod(typeof(NetAreaWorks).GetMethod("MapRemovedPostfix")));count++;}
            Type container=ReflectionUtil.FindType("Controllers.GatherableObjectContainer");
            MethodInfo added=container==null?null:container.GetMethod("AddGatherableObj",Instance);
            if(added!=null){Harmony.Patch(added,null,new HarmonyMethod(typeof(NetAreaWorks).GetMethod("MapAddedPostfix")));count++;}
            Type factory = ReflectionUtil.FindType("Controllers.GatherableObjectsFactory");
            if(factory!=null)foreach(MethodInfo method in factory.GetMethods(Instance))
                if(method.Name=="Create"&&method.GetParameters().Length==3)
                {Harmony.Patch(method,null,new HarmonyMethod(typeof(NetAreaWorks).GetMethod("MapCreatedPostfix")));count++;}
            count += Hook("RegatherableObjectsController","Regrow","WorldSimulationPrefix");
            count += Hook("RegatherableObjectsController","OnDayChanged","WorldSimulationPrefix");
            return count;
        }
        private static int HookExecute(string typeName)
        {
            Type type=ReflectionUtil.FindType(typeName);MethodInfo execute=type==null?null:type.GetMethod("Execute",Instance);
            if(execute==null||!execute.ReturnType.IsEnum||!Enum.IsDefined(execute.ReturnType,"InProgress"))return 0;
            MethodInfo prefix=typeof(NetAreaWorks).GetMethod("ExecutePrefix").MakeGenericMethod(execute.ReturnType);
            Harmony.Patch(execute,new HarmonyMethod(prefix),null);return 1;
        }
        private static int Hook(string typeName, string name, string prefix)
        {
            Type type = ReflectionUtil.FindType(typeName); MethodInfo method = type == null ? null : type.GetMethod(name, name=="DeleteWork"?Instance|BindingFlags.DeclaredOnly:Instance);
            if (method == null) return 0; Harmony.Patch(method, new HarmonyMethod(typeof(NetAreaWorks).GetMethod(prefix)), null); return 1;
        }
        public static void RemoveAll()
        { Harmony.UnpatchAll(HarmonyId); Reset(); Active = GuestMode = CanSend = null; MySeat = null; Submit = null; Publish = null; Say = null; }
        public static void Reset()
        { Tasks.Clear(); Owners.Clear(); Pending.Clear(); Retired.Clear(); Gathered.Clear(); Restoring.Clear(); World.Clear();PendingWorld.Clear();WorldOrder.Clear();DirtyWorld.Clear();DirtyWorldKeys.Clear(); BaselineKeys.Clear();SavedNativeItems.Clear();MapManifest.Clear();_hasMapManifest=false;_receivingBaseline=_visionBaseline=false; _creating = null; _mirror = _generation = _worldCursor = 0; _nextSample = 0f; }
        public static void ResetTransport()
        {
            Pending.Clear(); PendingWorld.Clear(); BaselineKeys.Clear(); _receivingBaseline=_visionBaseline=false;
            foreach(Record record in Tasks.Values)record.Last=null;
            // A new room gets the complete map in its baseline, including unsent changes from the old room.
            DirtyWorld.Clear(); DirtyWorldKeys.Clear();
            foreach(WorldData data in World.Values)data.LastPublished.Valid=false;
            _nextSample=0f;
        }
        public static bool HasSaveState { get { return Tasks.Count != 0 || Restoring.Count != 0 || World.Count != 0; } }
        public static void CollectRecoveryAssetOwners(HashSet<string> owners)
        { if(owners==null)return;foreach(Record record in Tasks.Values)if(!string.IsNullOrEmpty(record.State.Owner))owners.Add(record.State.Owner);foreach(SaveData saved in Restoring)if(!string.IsNullOrEmpty(saved.Owner))owners.Add(saved.Owner); }

        public static bool CreatePrefix(object __instance, object[] __args, ref object __result, out object __state)
        {
            __state = null; if (!Enabled()) return true;
            if (GameplayPersistence.NativeSaveInProgress)
            { Notify("房主正在存档，暂时不能改变世界状态。"); __result = null; return false; }
            if (__args == null || __args.Length != 4) throw new InvalidOperationException("区域任务原生接口不匹配");
            IList works = __args[1] as IList;
            if (_mirror == 0 && IsGuest())
            {
                try
                {
                    var intent = DescribeIntent(__args[0], works);
                    if (CanSend == null || !CanSend() || Submit == null) Notify("世界尚未同步，区域任务没有发出。");
                    else Submit(intent);
                }
                catch (Exception error) { Notify("区域任务未发出：" + Detail(error)); }
                finally
                {
                    // Native planting already made previews before this call. They are
                    // not map objects and must not survive a refused/sent guest intent.
                    if (works != null) foreach (object child in works)
                        if (GameBridge.Member(child, "GhostTree") != null) Invoke(child, "DeleteWork");
                }
                __result = null; return false;
            }
            string owner = _creating == null ? (MySeat == null ? NetBases.HostSeat : MySeat()) : _creating.Owner;
            if (string.IsNullOrEmpty(owner)) throw new InvalidOperationException("区域任务缺少玩家归属");
            var context = new Context { Owner = owner, Previous = _creating, Mirror = _mirror > 0, Controller=__instance };
            _creating = context; __state = context;
            if (works != null) foreach (object child in works) {context.Children.Add(child);BindWork(child, owner, context.Mirror);}
            return true;
        }
        public static void CreatePostfix(object __result, object __state)
        {
            Context context = __state as Context; if (context == null || __result == null || context.Mirror) return;
            Track(__result, context.Owner, null); NetCoop.MarkDirty();
        }
        public static Exception CreateFinalizer(Exception __exception, object __state)
        {
            Context context = __state as Context; if (context != null)
            { try {if(__exception!=null)RollbackCreation(context);} finally {_creating = context.Previous;} } return __exception;
        }
        public static void InitializePrefix(object __instance)
        { if (Enabled() && _creating != null) {_creating.Work=__instance;BindWork(__instance, _creating.Owner, _creating.Mirror);} }
        public static void CreateIconPrefix(object __instance,object[] __args)
        {if(Enabled()&&_creating!=null&&__args!=null&&__args.Length==3){_creating.Icon=__instance;_creating.Work=__args[1];}}
        private static void RollbackCreation(Context context)
        {
            _mirror++;try
            {
                if(context.Work!=null)
                {
                    try{Invoke(context.Work,"DeleteWork");}catch(Exception error){ModPackLog.Warn("area rollback work: "+Detail(error));}
                    Record record=ForWork(context.Work);if(record!=null)RemoveRecord(record.State.Key);
                    IList list=GameBridge.Member(context.Controller,"_areaWorks") as IList;if(list!=null)list.Remove(context.Work);
                }
                foreach(object child in context.Children)
                {
                    object ghost=GameBridge.Member(child,"GhostTree");
                    if(GameBridge.Alive(ghost)&&!Flag(ghost,"IsDestroyed"))try{Invoke(child,"DeleteWork");}catch(Exception error){ModPackLog.Warn("area rollback preview: "+Detail(error));}
                }
                if(context.Icon!=null&&!Flag(context.Icon,"_isInPool"))
                    try{Invoke(GameBridge.Member(context.Controller,"_iconsPool"),"Despawn",context.Icon);}catch(Exception error){ModPackLog.Warn("area rollback icon: "+Detail(error));}
                foreach(var pair in context.PreviousOwners)if(pair.Value==null)Owners.Remove(pair.Key);else Owners[pair.Key]=pair.Value;
                foreach(var pair in context.PreviousPurses){FieldInfo purse=Field(pair.Key,"_stockroomsController");if(purse!=null)purse.SetValue(pair.Key,pair.Value);}
            }finally{_mirror--;}
        }
        private static void BindWork(object work, string owner, bool mirror)
        {
            if (work == null) return;
            if(_creating!=null&&!_creating.PreviousOwners.ContainsKey(work))
            {string previous;Owners.TryGetValue(work,out previous);_creating.PreviousOwners.Add(work,previous);_creating.PreviousPurses.Add(work,GameBridge.Member(work,"_stockroomsController"));}
            Owners[work] = owner;
            if (mirror) return; object purse = NetEconomy.PurseFor(owner);
            if (purse == null) throw new InvalidOperationException("区域任务的玩家库房尚未就绪");
            NetEconomy.BindConsumer(work, purse);
        }
        public static string OwnerOfWork(object work)
        {
            for (int depth = 0; work != null && depth < 4; depth++)
            { string owner; if (Owners.TryGetValue(work, out owner)) return owner; work = GameBridge.Member(work, "ParentWork"); }
            return null;
        }
        public static bool OwnsWork(object work) { return OwnerOfWork(work) != null; }
        public static bool SimulationPrefix() { return !Enabled() || !IsGuest(); }
        public static bool ExecutePrefix<T>(ref T __result)
        {
            if(!Enabled()||!IsGuest())return true;
            __result=(T)Enum.Parse(typeof(T),"InProgress");return false;
        }
        public static bool WorldSimulationPrefix(){return !Enabled()||!IsGuest()||_mirror>0;}
        public static void GatheringPostfix(object __instance,object[] __args)
        {
            if(!Enabled()||IsGuest()||_mirror>0)return;
            MapRemovedPostfix(GameBridge.Member(__instance,"GatherableObject"));
        }
        public static void MapRemovedPostfix(object __instance)
        {
            if(!Enabled()||IsGuest()||_mirror>0)return;
            string id=Convert.ToString(GameBridge.Member(__instance,"Id"),CultureInfo.InvariantCulture);
            long parsed;if(!long.TryParse(id,NumberStyles.Integer,CultureInfo.InvariantCulture,out parsed)||parsed==0||parsed==-1)return;
            if(!World.ContainsKey(id)&&World.Count>=65536)throw new InvalidOperationException("地图变化记录已满");
            RegisterWorld(new WorldData{MapId=id,Removed=true}, changed:true);NetCoop.MarkDirty();_nextSample=0f;
        }
        public static void MapAddedPostfix(object __0,bool __result)
        {
            if(!Enabled()||!IsGuest()||!__result||_mirror>0)return;
            string id=Convert.ToString(GameBridge.Member(__0,"Id"),CultureInfo.InvariantCulture);
            if(string.IsNullOrEmpty(id)||!Gathered.Contains(id)&&(!_hasMapManifest||MapManifest.Contains(id)))return;
            Gathered.Remove(id);ApplyGather(new Item{MapId=id,Gathered=true});
        }
        public static void MapCreatedPostfix(object __result,object[] __args)
        {
            if(!Enabled()||IsGuest()||_mirror>0||__result==null||__args==null||__args.Length!=3)return;
            Type treeType=ReflectionUtil.FindType("Gameplay.ObjectOnMap.Tree");
            if(treeType==null||!treeType.IsInstanceOfType(__result))return;
            string id=Convert.ToString(GameBridge.Member(__result,"Id"),CultureInfo.InvariantCulture);
            long parsed;if(!long.TryParse(id,NumberStyles.Integer,CultureInfo.InvariantCulture,out parsed)||parsed==0||parsed==-1)return;
            IDictionary tags=GameBridge.Member(__args[0],"Tags") as IDictionary;
            string declared=tags==null?null:tags["prefab"] as string;
            object draft=string.IsNullOrEmpty(declared)?null:AnyTreeDraft(declared);
            if(draft==null)draft=DraftForPrefab(Controller(),__args[2]);
            string draftName=draft==null?declared:Text(draft,"PrefabName");
            if(string.IsNullOrEmpty(draftName))
            {ModPackLog.Warn("native new tree has no stable prefab identity: "+id);return;}
            if(!World.ContainsKey(id)&&World.Count>=65536)throw new InvalidOperationException("地图变化记录已满");
            var data=new WorldData{MapId=id,Draft=draftName,PointJson=JsonConvert.SerializeObject(__args[0], SafeNativeJsonSettings),Native=new WeakReference(__result)};
            RegisterWorld(data, changed:true);NetCoop.MarkDirty();_nextSample=0f;
        }
        private static void RegisterWorld(WorldData data, bool changed)
        {
            if(!World.ContainsKey(data.MapId))WorldOrder.Add(data.MapId);World[data.MapId]=data;
            data.LastPublished.Valid=false;
            if(changed && DirtyWorldKeys.Add(data.MapId))DirtyWorld.Enqueue(data.MapId);
        }
        public static bool CancelPrefix(object __instance)
        {
            if (!Enabled() || _mirror > 0) return true;
            if (GameplayPersistence.NativeSaveInProgress)
            { Notify("房主正在存档，暂时不能改变世界状态。"); return false; }
            if (!IsGuest()) return true;
            Record record = ForWork(__instance); if (record == null) return true;
            if (MySeat == null || MySeat() != record.State.Owner) { Notify("只能取消自己安排的区域任务。"); return false; }
            if (CanSend == null || !CanSend() || Submit == null) { Notify("世界尚未同步，取消任务没有发出。"); return false; }
            Submit(new Intent { Kind = Cancel, Key = record.State.Key, Generation = record.State.Generation }); return false;
        }
        public static bool CancelUiPrefix(object __instance)
        {
            if(!Enabled())return true;
            if (GameplayPersistence.NativeSaveInProgress)
            { Notify("房主正在存档，暂时不能改变世界状态。"); return false; }
            Record record=ForWork(GameBridge.Member(__instance,"_areaWork"));
            if(record==null)
            {if(!IsGuest())return true;Notify("这项区域任务尚未同步，请等待房主的任务状态。");return false;}
            if(MySeat!=null&&MySeat()==record.State.Owner)return true;
            Notify("只能取消自己安排的区域任务。");return false;
        }

        private static Intent DescribeIntent(object type, IList works)
        {
            if (type == null || works == null || works.Count == 0 || works.Count > MaxItems) throw new InvalidOperationException("区域任务物件数量无效");
            var result = new Intent { Kind = Create, Type = Text(type, "Name"), Resource = Text(type, "ResourceID") };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (object work in works)
            { Item item = DescribeItem(work); string identity = ItemKey(item); if (!seen.Add(identity)) throw new InvalidOperationException("区域任务含重复物件"); result.Items.Add(item); }
            return result;
        }
        private static Item DescribeItem(object work)
        {
            object ghost = GameBridge.Member(work, "GhostTree");
            object map = ghost ?? GameBridge.Member(work, "GatherableObject");
            if (!GameBridge.Alive(map))
            {
                foreach(Record record in Tasks.Values)foreach(Item known in record.State.Items)
                    if(known.Native!=null&&ReferenceEquals(known.Native.Target,work))
                    {Item rebound=Copy(known);rebound.Native=new WeakReference(work);return rebound;}
                Vector3 at=(Vector3)Invoke(work,"GetPosition");Item saved;
                if(SavedNativeItems.TryGetValue(PositionKey(at.x,at.z),out saved))
                {Item rebound=Copy(saved);rebound.Native=new WeakReference(work);return rebound;}
                object data=GameBridge.Member(work,"_data");if(data!=null)return new Item{MapId="-2",X=at.x,Y=at.y,Z=at.z,Gathered=true,Progress=Value(work,"Progress"),NativeData=JsonConvert.SerializeObject(data, SafeNativeJsonSettings),Native=new WeakReference(work)};
                throw new InvalidOperationException("区域任务物件已经消失");
            }
            Vector3 position = Position(map);
            var item = new Item { Plant = ghost != null, X = position.x, Y = position.y, Z = position.z, Native = new WeakReference(work) };
            if (item.Plant)
            {
                item.TreeType = Text(work, "_treeType"); object draft = GameBridge.Member(work, "_treeDraft");
                item.Draft = Text(draft, "PrefabName"); item.Rotation = Rotation(map);
            }
            else {item.MapId = Convert.ToString(GameBridge.Member(map, "Id"), CultureInfo.InvariantCulture);object data=GameBridge.Member(work,"_data");if(data!=null)item.NativeData=JsonConvert.SerializeObject(data, SafeNativeJsonSettings);}
            ValidateItem(item); return item;
        }
        private static string ItemKey(Item item)
        { return item.Plant ? "p:" + PositionKey(item.X,item.Z) : item.MapId=="-2"?"d:"+PositionKey(item.X,item.Z):"g:" + item.MapId; }
        private static string PositionKey(float x,float z){return x.ToString("R",CultureInfo.InvariantCulture)+":"+z.ToString("R",CultureInfo.InvariantCulture);}
        private static void ValidateItem(Item item)
        {
            if(item==null||item.NativeData!=null&&item.NativeData.Length>32768)throw new InvalidOperationException("区域子工作数据无效");
            if (!Finite(item.X) || !Finite(item.Y) || !Finite(item.Z) || Math.Abs(item.X) > 200000 || Math.Abs(item.Z) > 200000
                || !Finite(item.Rotation) || Math.Abs(item.Rotation) > 36000 || !Finite(item.Progress) || item.Progress < 0f || item.Progress > 1f)
                throw new InvalidOperationException("区域任务位置或进度无效");
            long id;
            if (!item.Plant && (!long.TryParse(item.MapId, NumberStyles.Integer, CultureInfo.InvariantCulture, out id) || id == 0 || id == -1)
                || item.Plant && (item.TreeType != "coniferous" && item.TreeType != "deciduous" && item.TreeType != "palms" && item.TreeType != "tropical"
                || string.IsNullOrEmpty(item.Draft) || item.Draft.Length > 256)) throw new InvalidOperationException("区域任务地图身份无效");
        }
        public static NetMessage EncodeIntent(Intent intent, ushort command)
        {
            var writer = new NetWriter().U16(command).U8(CommandKind).U8(intent.Kind).Text(intent.Key).I32(intent.Generation)
                .Text(intent.Type).Text(intent.Resource).U8(intent.WorkKind).I32(intent.Amount).Bool(intent.All);
            WriteItems(writer, intent.Items); return new NetMessage(NetMsg.Command, writer.Build());
        }
        public static string ExecutePayload(byte[] payload)
        {
            if (!Enabled() || IsGuest()) return "区域任务只能由房主执行";
            try
            {
                var reader = new NetReader(payload); reader.U16(); if (reader.U8() != CommandKind) return "无效的区域任务命令";
                Intent intent = ReadIntent(reader); return Execute(intent);
            }
            catch (Exception error) { return "区域任务未完成：" + Detail(error); }
        }
        public static Intent ReadIntent(NetReader reader)
        {
            var intent = new Intent { Kind = reader.U8(), Key = reader.Text(), Generation = reader.I32(), Type = reader.Text(),
                Resource = reader.Text(), WorkKind = reader.U8(), Amount = reader.I32(), All = reader.Bool() };
            intent.Items.AddRange(ReadItems(reader));
            if (reader.HasMore()) throw new InvalidOperationException("区域任务含额外数据"); return intent;
        }
        public static string Execute(Intent intent)
        {
            if (GameplayPersistence.NativeSaveInProgress) return "房主正在存档，暂时不能改变世界状态。";
            if (!Enabled() || IsGuest()) return "区域任务只能由房主执行";
            if (intent == null || intent.Kind < Create || intent.Kind > Workforce || intent.Key.Length > 128
                || intent.Type.Length > 128 || intent.Resource.Length > 128) return "无效的区域任务";
            string owner = NetCoop.CurrentOwner; object controller = Controller(); if (controller == null) return "区域任务控制器尚未就绪";
            try
            {
                if (intent.Kind == Create)
                {
                    if (Tasks.Count >= MaxTasks || intent.Items.Count == 0 || intent.Items.Count > MaxItems) return "区域任务数量已达到上限";
                    object type = WorkType(controller, intent.Type, intent.Resource); if (type == null) return "原生区域任务类型不可用";
                    foreach(Item item in intent.Items)if(item.Plant!=(intent.Type=="PlantTree"))return "区域任务与物件类型不符";
                    ValidateSelection(controller,intent.Items,intent.Type=="PlantTree");
                    int automaticWorkers=AutoAssignLimit();
                    if(NetEconomy.PurseFor(owner)==null)return "区域任务的玩家库房尚未就绪";
                    object nativeList = ResolveItems(controller, intent.Items, intent.Resource, false);
                    var context = new Context { Owner = owner, Previous = _creating }; _creating = context;
                    try
                    {
                        object result = Invoke(controller, "CreateAreaWork", type, nativeList, automaticWorkers, true);
                        if (result == null) return "原生区域任务没有创建成功";
                        if (ForWork(result) == null) Track(result, owner, null);
                        NetCoop.MarkDirty(); return null;
                    }
                    finally { _creating = context.Previous; }
                }
                Record record; if (!Tasks.TryGetValue(intent.Key, out record) || record.State.Owner != owner) return "区域任务不存在或不属于你";
                if (record.State.Generation != intent.Generation || Flag(record.Work, "IsDone")) return "区域任务已经变化，请重新打开面板";
                if (intent.Kind == Cancel) Invoke(record.Work, "DeleteWork"); else ExecuteWork(record, intent);
                NetCoop.MarkDirty(); _nextSample = 0f; return null;
            }
            catch (Exception error) { return "区域任务未完成：" + Detail(error); }
        }
        private static int AutoAssignLimit()
        {
            object value=GameBridge.Member(Config("Gameplay.EconomyConfig"),"MaxAutoAssignWorkers");
            if(value==null)throw new InvalidOperationException("原生劳工配置尚未就绪");
            return Math.Max(0,Math.Min(MaxPeople,Convert.ToInt32(value)));
        }
        private static object Config(string name)
        {
            object config = GameBridge.Resolve(name);
            if (config == null)
            {
                Type type = ReflectionUtil.FindType(name);
                Type configs = ReflectionUtil.FindType("JutsuGamesConfig.Runtime.Configs");
                if (configs != null && type != null)
                    foreach (MethodInfo getter in configs.GetMethods(BindingFlags.Static | BindingFlags.Public))
                        if (getter.Name == "GetConfig" && getter.IsGenericMethodDefinition
                            && getter.GetGenericArguments().Length == 1 && getter.GetParameters().Length == 0)
                        { config = getter.MakeGenericMethod(type).Invoke(null, null); break; }
            }
            return config;
        }
        private static void ValidateSelection(object controller,List<Item> items,bool planting)
        {
            object game=GameBridge.Member(GameBridge.Member(controller,"_cursor"),"_gameConfig")??Config("Game.GameConfig");
            object configured=GameBridge.Member(game,planting?"maxAreaTreePlantingDiameter":"maxAreaWorkDiameter");
            if(configured==null)throw new InvalidOperationException("原生区域范围配置尚未就绪");
            float diameter=Convert.ToSingle(configured);if(!Finite(diameter)||diameter<=0)throw new InvalidOperationException("原生区域范围配置无效");
            int limit=1000;
            if(planting)
            {
                object value=GameBridge.Member(Config("RegenerableObjectsConfig"),"MaxObjectsInOneCursor");
                if(value==null)throw new InvalidOperationException("原生种树数量配置尚未就绪");limit=Convert.ToInt32(value);
            }
            else
            {
                Array buffer=GameBridge.Member(GameBridge.Member(GameBridge.Member(controller,"_cursor"),"_areaWorkObjectsSelector"),"_buffer") as Array;
                if(buffer!=null)limit=buffer.Length;
            }
            if(limit<=0||items.Count>Math.Min(MaxItems,limit))throw new InvalidOperationException("区域物件数量超过原生光标限制");
            float squared=diameter*diameter;
            for(int i=0;i<items.Count;i++)for(int j=0;j<i;j++)
            {float dx=items[i].X-items[j].X,dz=items[i].Z-items[j].Z;if(dx*dx+dz*dz>squared+.01f)throw new InvalidOperationException("区域物件超出原生光标范围");}
        }
        private static object ResolveItems(object controller, List<Item> items, string resource, bool mirror)
        {
            MethodInfo create = Method(controller, "CreateAreaWork", 4);
            if (create == null) throw new MissingMethodException("CreateAreaWork");
            IList list = (IList)Activator.CreateInstance(create.GetParameters()[1].ParameterType);
            var created = new List<object>(); var seen = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (Item item in items)
                {
                    ValidateItem(item); if (!seen.Add(ItemKey(item))) throw new InvalidOperationException("区域任务含重复地图物件");
                    object child;
                    if(mirror&&!item.Plant&&item.Gathered)
                    {
                        object factory=GameBridge.Resolve("Gameplay.Units.Workers.WorkSystem.Works.GatherResourcesWork+Factory");MethodInfo createWork=Method(factory,"Create",1);
                        if(createWork==null||string.IsNullOrEmpty(item.NativeData))throw new InvalidOperationException("原生搬运任务数据尚未就绪");
                        object data=JsonConvert.DeserializeObject(item.NativeData,createWork.GetParameters()[0].ParameterType,SafeNativeJsonSettings);child=createWork.Invoke(factory,new[]{data});
                        SetField(child,"_position",new Vector3(item.X,item.Y,item.Z));
                    }
                    else if (item.Plant)
                    {
                        object draft = TreeDraft(controller, item.Draft, item.TreeType); if (draft == null) throw new InvalidOperationException("种树蓝图不可用");
                        object tree = Invoke(controller, "CreateTree", draft, item.TreeType); created.Add(tree);
                        Invoke(tree, "SetPosition", new Vector3(item.X, item.Y, item.Z)); Invoke(tree, "SetRotation", item.Rotation);
                        child = Invoke(tree, "OnCursorReleased", true); if (child == null) throw new InvalidOperationException("这处位置不能种树");
                    }
                    else
                    {
                        object map = FindMapObject(item.MapId);
                        if (!GameBridge.Alive(map) || Flag(map, "IsDestroyed") || !mirror && Flag(map, "IsGatheringBlocked"))
                            throw new InvalidOperationException("所选地图物已经被采集或安排了其他工作");
                        Vector3 position = Position(map);
                        float dx=position.x-item.X, dy=position.y-item.Y, dz=position.z-item.Z;
                        if (dx*dx+dy*dy+dz*dz > 1f) throw new InvalidOperationException("地图物位置已经变化: map=" + item.MapId + " host=" + item.X + "," + item.Y + "," + item.Z + " local=" + position.x + "," + position.y + "," + position.z);
                        child = Invoke(map, "GetWork");
                        if (!mirror && resource != "None" && !string.Equals(Text(child, "ResourceToDrop"), resource, StringComparison.Ordinal))
                            throw new InvalidOperationException("所选地图物与资源类型不符");
                        if (child == null || !mirror && Flag(child, "IsDone")) throw new InvalidOperationException("所选采集工作已经结束");
                    }
                    list.Add(child); item.Native = new WeakReference(child);
                }
                return list;
            }
            catch
            { foreach (object tree in created) if (GameBridge.Alive(tree)) Invoke(tree, "RemoveMe"); throw; }
        }
        private static object FindMapObject(string id)
        {
            long key;if(!long.TryParse(id,NumberStyles.Integer,CultureInfo.InvariantCulture,out key))return null;
            object objects=MapObjectIndex();
            MethodInfo tryGet=objects==null?null:objects.GetType().GetMethod("TryGetValue");
            if(tryGet==null)return null;
            object[] args={key,null};
            return Equals(tryGet.Invoke(objects,args),true)?args[1]:null;
        }
        private static void ForgetStaleMapRegistration(string id, object point)
        {
            long key;if(!long.TryParse(id,NumberStyles.Integer,CultureInfo.InvariantCulture,out key)||point==null)throw new InvalidOperationException("地图物件身份无效");
            object container=GameBridge.Resolve("Controllers.GatherableObjectContainer"),stale=FindMapObject(id);
            MethodInfo detach=null;
            if(stale!=null&&container!=null)
                foreach(MethodInfo candidate in container.GetType().GetMethods(Instance))
                    if(candidate.Name=="RemoveGatherable"&&candidate.GetParameters().Length==1
                        &&candidate.GetParameters()[0].ParameterType.IsInstanceOfType(stale))
                    {detach=candidate;break;}
            if(detach!=null)detach.Invoke(container,new[]{stale});
            else
            {
                object objects=MapObjectIndex();
                MethodInfo removeObject=objects==null?null:objects.GetType().GetMethod("Remove",new[]{typeof(long)});
                if(removeObject!=null)removeObject.Invoke(objects,new object[]{key});
            }

            object map=GameBridge.Resolve("MapEssentials.Map"),data=GameBridge.Member(map,"Data");
            if(data==null)return;
            MethodInfo tryGet=null;
            foreach(MethodInfo candidate in data.GetType().GetMethods(BindingFlags.Public|BindingFlags.Instance))
                if(candidate.Name=="TryGet"&&candidate.IsGenericMethodDefinition&&candidate.GetGenericArguments().Length==1
                    &&candidate.GetParameters().Length==2&&candidate.GetParameters()[0].ParameterType==typeof(long)
                    &&candidate.GetParameters()[1].ParameterType==candidate.GetGenericArguments()[0].MakeByRefType())
                {tryGet=candidate;break;}
            bool hadMapPoint=false;
            if(tryGet!=null)
            {
                object[] found={key,null};
                hadMapPoint=Equals(tryGet.MakeGenericMethod(point.GetType()).Invoke(data,found),true);
            }
            MethodInfo remove=null;
            foreach(MethodInfo candidate in data.GetType().GetMethods(BindingFlags.Public|BindingFlags.Instance))
                if(candidate.Name=="Remove"&&candidate.IsGenericMethodDefinition&&candidate.GetGenericArguments().Length==1
                    &&candidate.GetParameters().Length==1&&candidate.GetParameters()[0].ParameterType==candidate.GetGenericArguments()[0])
                {remove=candidate;break;}
            if(remove==null)return;
            remove.MakeGenericMethod(point.GetType()).Invoke(data,new[]{point});
            if(hadMapPoint)RemoveStaleTilePoint(data,key);
        }
        private static void RemoveStaleTilePoint(object data,long key)
        {
            object builders=GameBridge.Member(data,"ObjectsInTiles");
            IEnumerable values=builders==null?null:GameBridge.Member(builders,"Values") as IEnumerable;
            if(values==null)return;
            foreach(object builder in values)
            {
                IList points=GameBridge.Member(builder,"_points") as IList;
                if(points==null)continue;
                for(int i=points.Count-1;i>=0;i--)
                {
                    object id=GameBridge.Member(points[i],"ID");
                    long parsed;if(id!=null&&long.TryParse(Convert.ToString(id,CultureInfo.InvariantCulture),out parsed)&&parsed==key)points.RemoveAt(i);
                }
            }
        }
        private static object MapObjectIndex()
        {
            object container=GameBridge.Resolve("Controllers.GatherableObjectContainer");
            return GameBridge.Member(container,"GatherableObjects")??GameBridge.Member(container,"_gatherableObjects");
        }
        private static object WorkType(object controller, string name, string resource)
        {
            object container = GameBridge.Member(controller, "AreaWorkTypesContainer");
            IEnumerable values = GameBridge.Member(container, "Types") as IEnumerable ?? GameBridge.Member(container, "All") as IEnumerable;
            if (values != null) foreach (object value in values) if (Text(value, "Name") == name && Text(value, "ResourceID") == resource) return value;
            Type ids = ReflectionUtil.FindType("Gameplay.GameResources.ResourceID");
            if (ids == null || !Enum.IsDefined(ids, resource)) return null;
            object result = Invoke(container, "GetType", Enum.Parse(ids, resource));
            return Text(result, "Name") == name ? result : null;
        }
        private static object TreeDraft(object controller, string name, string type)
        {
            object configs = GameBridge.Member(controller, "_treesConfig");
            string set = type == "coniferous" ? "ConiferousTreeSet" : type == "deciduous" ? "DeciduousTreeSet" : type == "palms" ? "PalmsTreeSet" : "TropicalTreeSet";
            object trees = GameBridge.Member(GameBridge.Member(configs, set), "Trees");
            IEnumerable values = GameBridge.Member(trees, "Elements") as IEnumerable;
            if (values != null) foreach (object draft in values) if (Text(draft, "PrefabName") == name) return draft;
            return null;
        }
        private static object DraftForPrefab(object controller,object prefab)
        {
            object configs=GameBridge.Member(controller,"_treesConfig");
            foreach(string set in new[]{"ConiferousTreeSet","DeciduousTreeSet","PalmsTreeSet","TropicalTreeSet"})
            {
                IEnumerable drafts=GameBridge.Member(GameBridge.Member(GameBridge.Member(configs,set),"Trees"),"Elements") as IEnumerable;
                if(drafts==null)continue;foreach(object draft in drafts)
                {
                    object go=GameBridge.Member(draft,"Prefab"),actual=GameBridge.Member(prefab,"gameObject");
                    if(ReferenceEquals(go,actual)||Text(go,"name")==Text(actual,"name")&&!string.IsNullOrEmpty(Text(go,"name")))return draft;
                }
            }return null;
        }
        private static object AnyTreeDraft(string name)
        {
            foreach(string type in new[]{"coniferous","deciduous","palms","tropical"})
            {object draft=TreeDraft(Controller(),name,type);if(draft!=null)return draft;}return null;
        }
        private static void SampleWorld(WorldData data, bool pendingChange)
        {
            CaptureWorld(data);
            // Observe restored and pre-room objects once. A joining guest's baseline must
            // never advance an established snapshot or consume a live create/remove event.
            if (!pendingChange && !data.LastPublished.Valid) data.LastPublished=Snapshot(data);
        }
        private static void CaptureWorld(WorldData data)
        {
            if(data.Removed)return;object tree=data.Native==null?FindMapObject(data.MapId):data.Native.Target;
            if(!GameBridge.Alive(tree)||Flag(tree,"IsDestroyed")){data.Removed=true;return;}
            data.GatheringDisable=Flag(tree,"GatheringDisable");
            Vector3 p=Position(tree),start=Vector(GameBridge.Member(tree,"StartPosition")),scale=Vector(GameBridge.Member(tree,"StartLocalScale"));
            Vector3 current=Vector(GameBridge.Member(tree,"CurrentLocalScale"));
            data.X=p.x;data.Y=p.y;data.Z=p.z;data.StartX=start.x;data.StartY=start.y;data.StartZ=start.z;
            data.ScaleX=scale.x;data.ScaleY=scale.y;data.ScaleZ=scale.z;data.CurrentX=current.x;data.CurrentY=current.y;data.CurrentZ=current.z;
            object rotation=GameBridge.Member(tree,"StartRotation");data.Rotation=rotation is Quaternion?((Quaternion)rotation).eulerAngles.y:Rotation(tree);
            object controller=GameBridge.Resolve("RegatherableObjectsController");IDictionary growth=GameBridge.Member(controller,"_growingTreeInfos") as IDictionary;
            long id=long.Parse(data.MapId,CultureInfo.InvariantCulture);object info=growth==null?null:growth[id];
            CaptureGrowth(data,info);
        }
        internal static void CaptureGrowth(WorldData data,object info)
        {
            if(data==null)return;
            GrowthSnapshot state=DescribeGrowth(info);
            if(!data.GrowthCaptured||!SameGrowth(data.GrowthState,state))
            {data.GrowthJson=info==null?"":JsonConvert.SerializeObject(info, SafeNativeJsonSettings);data.GrowthState=state;data.GrowthCaptured=true;}
        }
        private static GrowthSnapshot DescribeGrowth(object info)
        {
            if(info==null)return new GrowthSnapshot();
            object rotation=GameBridge.Member(info,"StartRotation");
            return new GrowthSnapshot{Present=true,Id=Convert.ToInt64(GameBridge.Member(info,"ID")??0L),
                ChoppingDay=Number(info,"ChoppingDay"),IgnoreDailyLimit=Flag(info,"IgnoreRegrowthDayilyLimit"),
                BeingReplanted=Flag(info,"IsBeingReplanted"),StartRotation=rotation is Quaternion?(Quaternion)rotation:Quaternion.identity,
                StartPosition=Vector(GameBridge.Member(info,"StartPosition")),StartScale=Vector(GameBridge.Member(info,"StartLocalScale")),
                CurrentScale=Vector(GameBridge.Member(info,"CurrentLocalScale")),
                RotationCompact=Compact(GameBridge.Member(info,"StartRotationCompact")),
                PositionCompact=Compact(GameBridge.Member(info,"StartPositionCompact")),
                StartScaleCompact=Compact(GameBridge.Member(info,"StartLocalScaleCompact")),
                CurrentScaleCompact=Compact(GameBridge.Member(info,"CurrentLocalScaleCompact"))};
        }
        private static bool SameGrowth(GrowthSnapshot left,GrowthSnapshot right)
        {
            return left.Present==right.Present&&left.Id==right.Id&&left.ChoppingDay==right.ChoppingDay
                &&left.IgnoreDailyLimit==right.IgnoreDailyLimit&&left.BeingReplanted==right.BeingReplanted
                &&left.StartRotation.Equals(right.StartRotation)&&left.StartPosition.Equals(right.StartPosition)
                &&left.StartScale.Equals(right.StartScale)&&left.CurrentScale.Equals(right.CurrentScale)
                &&SameCompact(left.RotationCompact,right.RotationCompact)&&SameCompact(left.PositionCompact,right.PositionCompact)
                &&SameCompact(left.StartScaleCompact,right.StartScaleCompact)&&SameCompact(left.CurrentScaleCompact,right.CurrentScaleCompact);
        }
        private static bool SameCompact(CompactVector left,CompactVector right)
        {return left.Present==right.Present&&left.X.Equals(right.X)&&left.Y.Equals(right.Y)&&left.Z.Equals(right.Z);}
        private static CompactVector Compact(object value)
        {
            if(value==null)return new CompactVector();
            return new CompactVector{Present=true,X=Value(value,"x"),Y=Value(value,"y"),Z=Value(value,"z")};
        }
        private static NetMessage EncodeWorld(WorldData data)
        {
            return new NetMessage(MessageType,new NetWriter().U8(2).Text(data.MapId).Bool(data.Removed).Bool(data.GatheringDisable).Text(data.Draft).Text(data.PointJson).Text(data.GrowthJson)
                .F32(data.X).F32(data.Y).F32(data.Z).F32(data.Rotation).F32(data.StartX).F32(data.StartY).F32(data.StartZ)
                .F32(data.ScaleX).F32(data.ScaleY).F32(data.ScaleZ).F32(data.CurrentX).F32(data.CurrentY).F32(data.CurrentZ).Build());
        }
        private static WorldSnapshot Snapshot(WorldData data)
        {
            return new WorldSnapshot{Valid=true,MapId=data.MapId,Removed=data.Removed,GatheringDisable=data.GatheringDisable,
                Draft=data.Draft,PointJson=data.PointJson,GrowthJson=data.GrowthJson,
                X=data.X,Y=data.Y,Z=data.Z,Rotation=data.Rotation,StartX=data.StartX,StartY=data.StartY,StartZ=data.StartZ,
                ScaleX=data.ScaleX,ScaleY=data.ScaleY,ScaleZ=data.ScaleZ,CurrentX=data.CurrentX,CurrentY=data.CurrentY,CurrentZ=data.CurrentZ};
        }
        private static bool SameWorld(WorldData data,WorldSnapshot previous)
        {
            return previous.Valid&&string.Equals(data.MapId,previous.MapId,StringComparison.Ordinal)
                &&data.Removed==previous.Removed&&data.GatheringDisable==previous.GatheringDisable
                &&string.Equals(data.Draft,previous.Draft,StringComparison.Ordinal)
                &&string.Equals(data.PointJson,previous.PointJson,StringComparison.Ordinal)
                &&string.Equals(data.GrowthJson,previous.GrowthJson,StringComparison.Ordinal)
                &&data.X.Equals(previous.X)&&data.Y.Equals(previous.Y)&&data.Z.Equals(previous.Z)&&data.Rotation.Equals(previous.Rotation)
                &&data.StartX.Equals(previous.StartX)&&data.StartY.Equals(previous.StartY)&&data.StartZ.Equals(previous.StartZ)
                &&data.ScaleX.Equals(previous.ScaleX)&&data.ScaleY.Equals(previous.ScaleY)&&data.ScaleZ.Equals(previous.ScaleZ)
                &&data.CurrentX.Equals(previous.CurrentX)&&data.CurrentY.Equals(previous.CurrentY)&&data.CurrentZ.Equals(previous.CurrentZ);
        }
        private static void ReceiveWorld(NetReader reader)
        {
            var data=new WorldData{MapId=reader.Text(),Removed=reader.Bool(),GatheringDisable=reader.Bool(),Draft=reader.Text(),PointJson=reader.Text(),GrowthJson=reader.Text(),
                X=reader.F32(),Y=reader.F32(),Z=reader.F32(),Rotation=reader.F32(),StartX=reader.F32(),StartY=reader.F32(),StartZ=reader.F32(),
                ScaleX=reader.F32(),ScaleY=reader.F32(),ScaleZ=reader.F32(),CurrentX=reader.F32(),CurrentY=reader.F32(),CurrentZ=reader.F32()};
            ValidateWorld(data);if(reader.HasMore())throw new InvalidOperationException("地图物件状态含额外数据");
            if(PendingWorld.Count>=65536&&PendingWorld.Get(data.MapId)==null)throw new InvalidOperationException("地图变化等待队列已满");
            PendingWorld.Set(data.MapId,data);
            if(_hasMapManifest){if(data.Removed)MapManifest.Remove(data.MapId);else MapManifest.Add(data.MapId);}
        }
        private static void ValidateWorld(WorldData data)
        {
            long id;if(data==null||!long.TryParse(data.MapId,NumberStyles.Integer,CultureInfo.InvariantCulture,out id)||id==0||id==-1
                ||data.Draft!=null&&data.Draft.Length>256||data.PointJson!=null&&data.PointJson.Length>32768||data.GrowthJson!=null&&data.GrowthJson.Length>32768)
                throw new InvalidOperationException("地图物件身份无效");
            foreach(float value in new[]{data.X,data.Y,data.Z,data.Rotation,data.StartX,data.StartY,data.StartZ,data.ScaleX,data.ScaleY,data.ScaleZ,data.CurrentX,data.CurrentY,data.CurrentZ})
                if(!Finite(value)||Math.Abs(value)>200000)throw new InvalidOperationException("地图物件几何无效");
            if(!data.Removed&&(string.IsNullOrEmpty(data.Draft)||string.IsNullOrEmpty(data.PointJson)))throw new InvalidOperationException("地图物件蓝图或数据缺失");
        }
        private static void ApplyPendingWorld()
        {
            int budget = Math.Min(PendingWorld.Count, 32);
            for (int i = 0; i < budget && PendingWorld.Count > 0; i++)
            {
                MirrorQueue<WorldData>.Entry entry = PendingWorld.Rotate();
                string key = entry.Key; WorldData data = entry.State;
                if (Time.unscaledTime < entry.RetryAt) continue;
                try
                {
                    if(data.Removed){ApplyGather(new Item{MapId=data.MapId,Gathered=true});PendingWorld.Remove(key);continue;}
                    object tree=FindMapObject(data.MapId);
                    if(!GameBridge.Alive(tree)||Flag(tree,"IsDestroyed"))
                    {
                        object draft=AnyTreeDraft(data.Draft),controller=GameBridge.Resolve("RegatherableObjectsController");
                        MethodInfo create=Method(controller,"CreateRegatherable",5);if(draft==null||create==null){entry.RetryAt=Time.unscaledTime+1f;continue;}
                        object point=JsonConvert.DeserializeObject(data.PointJson,create.GetParameters()[0].ParameterType,SafeNativeJsonSettings);
                        if(!string.Equals(Convert.ToString(GameBridge.Member(point,"ID"),CultureInfo.InvariantCulture),data.MapId,StringComparison.Ordinal))throw new InvalidOperationException("地图点编号与状态不匹配");
                        ForgetStaleMapRegistration(data.MapId,point);
                        object prefabObject=GameBridge.Member(draft,"Prefab");MethodInfo get=prefabObject==null?null:prefabObject.GetType().GetMethod("GetComponent",Instance,null,new[]{typeof(Type)},null);
                        object prefab=get==null?null:get.Invoke(prefabObject,new object[]{create.GetParameters()[1].ParameterType});if(prefab==null){entry.RetryAt=Time.unscaledTime+1f;continue;}
                        _mirror++;try{create.Invoke(controller,new[]{point,prefab,(object)new Vector3(data.X,data.Y,data.Z),Quaternion.Euler(0f,data.Rotation,0f),new Vector3(data.ScaleX,data.ScaleY,data.ScaleZ)});}finally{_mirror--;}
                        tree=FindMapObject(data.MapId);if(!GameBridge.Alive(tree))throw new InvalidOperationException("原生新树创建后未登记");
                    }
                    Invoke(tree,"SetStartValues",Quaternion.Euler(0f,data.Rotation,0f),new Vector3(data.StartX,data.StartY,data.StartZ),new Vector3(data.ScaleX,data.ScaleY,data.ScaleZ),true);
                    Invoke(tree,"SetCurrentLocalScale",new Vector3(data.CurrentX,data.CurrentY,data.CurrentZ));
                    SetMember(tree,"GatheringDisable",data.GatheringDisable);
                    if(!string.IsNullOrEmpty(data.GrowthJson))
                    {
                        object controller=GameBridge.Resolve("RegatherableObjectsController");IDictionary infos=GameBridge.Member(controller,"_growingTreeInfos") as IDictionary;
                        Type[] args=infos==null?null:infos.GetType().GetGenericArguments();
                        if(args==null||args.Length!=2){entry.RetryAt=Time.unscaledTime+1f;continue;}object info=JsonConvert.DeserializeObject(data.GrowthJson,args[1],SafeNativeJsonSettings);
                        if(!string.Equals(Convert.ToString(GameBridge.Member(info,"ID"),CultureInfo.InvariantCulture),data.MapId,StringComparison.Ordinal))throw new InvalidOperationException("树木生长编号不匹配");
                        SetMember(info,"StartRotation",Quaternion.Euler(0f,data.Rotation,0f));SetMember(info,"StartPosition",new Vector3(data.StartX,data.StartY,data.StartZ));
                        SetMember(info,"StartLocalScale",new Vector3(data.ScaleX,data.ScaleY,data.ScaleZ));SetMember(info,"CurrentLocalScale",new Vector3(data.CurrentX,data.CurrentY,data.CurrentZ));
                        infos[long.Parse(data.MapId,CultureInfo.InvariantCulture)]=info;Invoke(tree,"LoadCurrentState",info);
                    }
                    else {IDictionary infos=GameBridge.Member(GameBridge.Resolve("RegatherableObjectsController"),"_growingTreeInfos") as IDictionary;if(infos!=null)infos.Remove(long.Parse(data.MapId,CultureInfo.InvariantCulture));}
                    PendingWorld.Remove(key);
                }catch(Exception error){PendingWorld.Failed(entry,"area map mirror",error);}
            }
        }
        public static List<WorldData> ExportWorld()
        {var result=new List<WorldData>();foreach(WorldData data in World.Values){CaptureWorld(data);result.Add(data);}return result;}
        public static void ImportWorld(List<WorldData> saved)
        {
            if(saved==null)return;if(saved.Count>65536)throw new InvalidOperationException("地图变化存档过多");
            var prepared=new Dictionary<string,WorldData>(StringComparer.Ordinal);foreach(WorldData data in saved){ValidateWorld(data);if(prepared.ContainsKey(data.MapId))throw new InvalidOperationException("重复地图变化");prepared.Add(data.MapId,data);}
            World.Clear();WorldOrder.Clear();DirtyWorld.Clear();DirtyWorldKeys.Clear();_worldCursor=0;
            foreach(var pair in prepared)RegisterWorld(pair.Value, changed:false);
        }
        private static void Track(object work, string owner, SaveData saved)
        {
            if (ForWork(work) != null) return;
            if (Tasks.Count >= MaxTasks || _generation == int.MaxValue) throw new InvalidOperationException("区域任务容量已满");
            IList works = GameBridge.Member(work, "Works") as IList;
            Intent description = DescribeIntent(GameBridge.Member(work, "AreaWorkType"), works);
            var state = new State { Key = saved == null ? Guid.NewGuid().ToString("N") : saved.Key, Owner = owner,
                Generation = saved == null ? ++_generation : saved.Generation, Type = description.Type, Resource = description.Resource };
            _generation = Math.Max(_generation, state.Generation); state.Items.AddRange(description.Items);
            Tasks.Add(state.Key, new Record { Work = work, State = state }); Owners[work] = owner;
            if (works != null) foreach (object child in works) Owners[child] = owner;
        }
        private static Record ForWork(object work)
        { foreach (Record record in Tasks.Values) if (ReferenceEquals(record.Work, work)) return record; return null; }

        public static bool WorkforcePrefix(object panel, MethodBase original, object[] args)
        {
            if (!Enabled()) return true; object work = GameBridge.Member(panel, "_work"); Record record = ForWork(work);
            if (record == null) return true;
            if (GameplayPersistence.NativeSaveInProgress)
            { Notify("房主正在存档，暂时不能改变世界状态。"); return false; }
            if (original.Name == "OnPriorityPressed" && (args == null || args.Length < 2 || !Equals(args[1], true))) return true;
            if (MySeat == null || MySeat() != record.State.Owner) { Notify("只能安排自己区域任务的居民。"); return false; }
            string name = original.Name; byte kind = name == "Add" ? NetWorkOrders.Add : name == "Remove" ? NetWorkOrders.Remove
                : name == "AddMaxWorkers" ? NetWorkOrders.Fill : name == "RemoveAllWorkers" ? NetWorkOrders.Clear
                : name == "IncreaseMaxWorkers" ? NetWorkOrders.Increase : name == "DecreaseMaxWorkers" ? NetWorkOrders.Decrease : NetWorkOrders.Priority;
            bool shift = Flag(GameBridge.Member(panel, "_gameKeysController"), "IsShifPressed");
            int amount = shift ? 10 : 1; if (kind == NetWorkOrders.Priority) { amount = Convert.ToInt32(args[0]); if (amount > 0 && Flag(panel, "_isAlarm")) amount += 5; }
            var intent = new Intent { Kind = Workforce, Key = record.State.Key, Generation = record.State.Generation, WorkKind = kind, Amount = amount, All = kind == NetWorkOrders.Priority && shift };
            if (IsGuest())
            { if (CanSend == null || !CanSend() || Submit == null) Notify("世界尚未同步，劳工安排没有发出。"); else Submit(intent); }
            else
            { string keep = NetCoop.CurrentOwner; try { NetCoop.Enter(record.State.Owner); string error = Execute(intent); if (error != null) Notify(error); } finally { NetCoop.Enter(keep); } }
            return false;
        }
        private static void ExecuteWork(Record record, Intent intent)
        {
            if (intent.WorkKind < NetWorkOrders.Add || intent.WorkKind > NetWorkOrders.Priority
                || intent.All && intent.WorkKind != NetWorkOrders.Priority
                || (intent.WorkKind == NetWorkOrders.Priority ? intent.Amount < 0 || intent.Amount > 10 : intent.Amount != 1 && intent.Amount != 10))
                throw new InvalidOperationException("无效的区域劳工安排");
            object work = record.Work, controller = GameBridge.Resolve("Gameplay.Units.Workers.WorkSystem.WorkController");
            int maximum = Number(work, "MaxWorkers"), count = Count(GameBridge.Member(work, "Workers"));
            if (intent.WorkKind == NetWorkOrders.Add || intent.WorkKind == NetWorkOrders.Fill)
            {
                int amount = intent.WorkKind == NetWorkOrders.Fill ? Math.Max(0, maximum-count) : intent.Amount;
                MethodInfo method = Method(controller, "AssignWorkers", 1); if (method == null) throw new MissingMethodException("AssignWorkers");
                object signal = Activator.CreateInstance(method.GetParameters()[0].ParameterType, new[] { work, (object)amount, true }); method.Invoke(controller, new[] { signal });
            }
            else if (intent.WorkKind == NetWorkOrders.Remove)
            { for (int i = 0; i < intent.Amount && Count(GameBridge.Member(work, "Workers")) > 0; i++) Invoke(work, "RemoveWorker"); }
            else if (intent.WorkKind == NetWorkOrders.Clear) Invoke(work, "RemoveAllWorkers");
            else if (intent.WorkKind == NetWorkOrders.Increase || intent.WorkKind == NetWorkOrders.Decrease)
            {
                int target = intent.WorkKind == NetWorkOrders.Decrease ? Math.Max(0, maximum-intent.Amount) : Math.Max(maximum, Math.Min(Number(work, "InitialMaxWorkers"), maximum+intent.Amount));
                PropertyInfo max = work.GetType().GetProperty("MaxWorkers", Instance); if (max == null || !max.CanWrite) throw new MissingMemberException("MaxWorkers"); max.SetValue(work, target, null);
            }
            else
            {
                // Native AllBuildings walks every area work of the same type. Invoke
                // its single-work path for each owned task to retain reassignment.
                foreach (Record target in Tasks.Values)
                {
                    if (!ReferenceEquals(target, record) && (!intent.All || target.State.Owner != record.State.Owner || target.State.Type != record.State.Type)) continue;
                    MethodInfo method = Method(controller, "OnPriorityChange", 1); if (method == null) throw new MissingMethodException("OnPriorityChange");
                    object signal = Activator.CreateInstance(method.GetParameters()[0].ParameterType, new[] { target.Work, (object)intent.Amount, false }); method.Invoke(controller, new[] { signal });
                }
            }
        }

        public static IEnumerable<NetMessage> Baseline()
        {
            if (!Enabled() || IsGuest()) yield break; Restore();
            string hostOwner=MySeat==null?NetBases.HostSeat:MySeat();
            List<object> nativeWorks=SnapshotNativeWorks();
            foreach(object work in nativeWorks)if(ForWork(work)==null)
            {BindWork(work,hostOwner,false);IEnumerable children=GameBridge.Member(work,"Works") as IEnumerable;if(children!=null)foreach(object child in children)BindWork(child,hostOwner,false);Track(work,hostOwner,null);}
            // Work created while this stream yields belongs to deferred live updates,
            // not the older native-membership snapshot used by this baseline.
            string[] keys = new string[Tasks.Count]; Tasks.Keys.CopyTo(keys, 0);
            HashSet<object> liveWorks = new HashSet<object>(nativeWorks, NetEconomy.ReferenceComparer.Instance);
            yield return new NetMessage(MessageType,new byte[]{3});
            IDictionary nativeObjects=MapObjects();
            if(nativeObjects!=null)
            {
                var ids=new List<string>();foreach(DictionaryEntry entry in nativeObjects)if(GameBridge.Alive(entry.Value)&&!Flag(entry.Value,"IsDestroyed"))ids.Add(Convert.ToString(entry.Key,CultureInfo.InvariantCulture));
                for(int start=0;start<ids.Count;start+=512){int count=Math.Min(512,ids.Count-start);var writer=new NetWriter().U8(5).U16((ushort)count);for(int i=0;i<count;i++)writer.Text(ids[start+i]);yield return new NetMessage(MessageType,writer.Build());}
                if(ids.Count==0)yield return new NetMessage(MessageType,new NetWriter().U8(5).U16(0).Build());
                SeedNativeTrees(nativeObjects);
            }
            string[] worldKeys=new string[World.Count];World.Keys.CopyTo(worldKeys,0);
            foreach(string worldKey in worldKeys)
            {
                WorldData data;
                if(!World.TryGetValue(worldKey,out data))continue;
                SampleWorld(data, DirtyWorldKeys.Contains(worldKey));
                yield return EncodeWorld(data);
            }
            foreach (string key in keys) { Record record; if (Tasks.TryGetValue(key, out record)) { Capture(record, liveWorks); yield return Encode(record.State); } }
            yield return new NetMessage(MessageType,new byte[]{4});
        }
        private static IDictionary MapObjects()
        {object container=GameBridge.Resolve("Controllers.GatherableObjectContainer");return GameBridge.Member(container,"GatherableObjects") as IDictionary??GameBridge.Member(container,"_gatherableObjects") as IDictionary;}
        private static void SeedNativeTrees(IDictionary nativeObjects)
        {
            object map=GameBridge.Member(Controller(),"_map")??GameBridge.Resolve("MapEssentials.Map");
            IEnumerable points=GameBridge.Member(GameBridge.Member(map,"Data"),"Points") as IEnumerable;if(points==null)return;
            Type treeType=ReflectionUtil.FindType("Gameplay.ObjectOnMap.Tree");if(treeType==null)return;
            foreach(object point in points)
            {
                long id=Convert.ToInt64(GameBridge.Member(point,"ID")??0L);object tree=nativeObjects[id];if(!GameBridge.Alive(tree)||Flag(tree,"IsDestroyed")||!treeType.IsInstanceOfType(tree))continue;
                string key=id.ToString(CultureInfo.InvariantCulture);WorldData existing;if(World.TryGetValue(key,out existing)){if(!existing.Removed)existing.Native=new WeakReference(tree);continue;}
                IDictionary tags=GameBridge.Member(point,"Tags") as IDictionary;string draft=tags==null?null:tags["prefab"] as string;if(string.IsNullOrEmpty(draft))draft=Text(GameBridge.Member(tree,"TreeDraft"),"PrefabName");
                if(string.IsNullOrEmpty(draft))continue;if(World.Count>=65536)throw new InvalidOperationException("地图变化记录已满");
                RegisterWorld(new WorldData{MapId=key,Draft=draft,PointJson=JsonConvert.SerializeObject(point, SafeNativeJsonSettings),Native=new WeakReference(tree)}, changed:false);
            }
        }
        public static void Tick()
        {
            if (!Enabled()) return; if (IsGuest()) { ApplyPending(); return; }
            if (Time.unscaledTime < _nextSample) return; _nextSample = Time.unscaledTime + .25f; Restore();
            var sampledWorld=new HashSet<string>(StringComparer.Ordinal);int worldBudget=32;
            while(worldBudget>0&&(DirtyWorld.Count>0||sampledWorld.Count<WorldOrder.Count))
            {
                string worldKey;
                bool pendingChange = DirtyWorld.Count>0;
                if(pendingChange){worldKey=DirtyWorld.Dequeue();DirtyWorldKeys.Remove(worldKey);}
                else{if(_worldCursor>=WorldOrder.Count)_worldCursor=0;worldKey=WorldOrder[_worldCursor++];}
                if(!sampledWorld.Add(worldKey))continue;worldBudget--;WorldData data=World[worldKey];
                SampleWorld(data, pendingChange);
                if(SameWorld(data,data.LastPublished))continue;
                NetMessage message=EncodeWorld(data);if(Publish!=null)Publish(message);data.LastPublished=Snapshot(data);
            }
            var remove = new List<string>();
            HashSet<object> liveWorks = new HashSet<object>(SnapshotNativeWorks(), NetEconomy.ReferenceComparer.Instance);
            foreach (Record record in Tasks.Values)
            {
                Capture(record, liveWorks); NetMessage message = Encode(record.State);
                if (!Same(record.Last, message.Payload)) { if (Publish != null) Publish(message); record.Last = message.Payload; }
                if (record.State.Retired) remove.Add(record.State.Key);
            }
            foreach (string key in remove) RemoveRecord(key);
        }
        private static List<object> SnapshotNativeWorks()
        {
            var works = new List<object>();
            IEnumerable native = GameBridge.Member(Controller(), "_areaWorks") as IEnumerable;
            if (native != null) foreach (object work in native) works.Add(work);
            return works;
        }

        private static void Capture(Record record, HashSet<object> liveWorks)
        {
            State state = record.State; object work = record.Work;
            state.Retired = work == null || Flag(work, "IsDone") || !liveWorks.Contains(work);
            if (work == null) return; state.Maximum = Number(work, "MaxWorkers"); state.Initial = Number(work, "InitialMaxWorkers");
            state.Priority = Number(work, "Priority"); state.Tired = Convert.ToInt32(Invoke(work, "GetTiredWorkersCount"));
            state.Completed = Number(work, "CompletedWorks"); state.Progress = Math.Max(0f, Math.Min(1f, Value(work, "Progress")));
            state.People.Clear(); IEnumerable people = GameBridge.Member(work, "Workers") as IEnumerable;
            if (people != null) foreach (object person in people) { string id = Text(person, "Id"); if (!string.IsNullOrEmpty(id)) state.People.Add(id); }
            ReadAmounts(GameBridge.Member(work, "Profit"), state.Profit); ReadAmounts(GameBridge.Member(work, "StartingProfit"), state.StartingProfit);
            foreach (Item item in state.Items)
            {
                object child = item.Native == null ? null : item.Native.Target; if (child == null) continue;
                item.Progress = Math.Max(0f, Math.Min(1f, Value(child, "Progress")));
                if (!item.Plant && (Flag(child, "IsGatheringDone") || item.Progress >= 1f)) item.Gathered = true;
                if(item.Plant&&Flag(child,"IsDone"))item.Progress=1f;
            }
        }
        private static NetMessage Encode(State state)
        {
            var writer = new NetWriter().U8(1).Text(state.Key).Text(state.Owner).I32(state.Generation).Bool(state.Retired)
                .Text(state.Type).Text(state.Resource).I32(state.Maximum).I32(state.Initial).U8((byte)state.Priority)
                .U16((ushort)state.Tired).I32(state.Completed).F32(state.Progress);
            WriteItems(writer, state.Items); writer.U16((ushort)state.People.Count); foreach (string id in state.People) writer.Text(id);
            WriteAmounts(writer, state.Profit); WriteAmounts(writer, state.StartingProfit);
            byte[] payload = writer.Build(); if (payload.Length > 4*1024*1024) throw new InvalidOperationException("区域任务状态超过传输限制");
            return new NetMessage(MessageType, payload);
        }
        internal static NetMessage FilterVision(NetMessage message, Func<NetAssetVision.Entry, bool> include)
        {
            if (message == null || message.Type != MessageType) return message;
            var reader = new NetReader(message.Payload); byte format = reader.U8();
            if (format != 1) return message;
            State state = ReadState(reader);
            var positions = new List<Vector3>();
            foreach (Item item in state.Items)
                if (!item.Gathered && item.Progress < 1f) positions.Add(new Vector3(item.X, item.Y, item.Z));
            return include(new NetAssetVision.Entry { Channel = MessageType, Key = state.Key, Owner = state.Owner,
                Generation = state.Generation, Terminal = state.Retired, Positions = positions.ToArray(), Message = message }) ? message : null;
        }
        internal static bool VisionExists(string key)
        { Record record; return key != null && Tasks.TryGetValue(key, out record) && record.Work != null && !record.State.Retired; }
        internal static void HideForVision(string key)
        {
            if (!IsGuest() || string.IsNullOrEmpty(key)) return;
            Pending.Remove(key); Record record;
            if (Tasks.TryGetValue(key, out record)) { RetireReplica(record.Work); RemoveRecord(key); }
        }
        private static void RetireReplica(object work)
        {
            if (work == null) return;
            NetAssetVision.ClosePanels(GameBridge.Resolve("Controllers.InfoPanelController"), work, work);
            NetWorkOrders.ClearReplicaWorkers(work);
            IEnumerable children = GameBridge.Member(work, "Works") as IEnumerable;
            if (children != null) foreach (object child in children) NetWorkOrders.ClearReplicaWorkers(child);
            // Native removal credits StartingProfit to collection statistics.
            // A visibility withdrawal is not a completed collection task.
            IDictionary profit = GameBridge.Member(work, "_profit") as IDictionary;
            IDictionary starting = GameBridge.Member(work, "_startingProfit") as IDictionary;
            if (profit != null) profit.Clear(); if (starting != null) starting.Clear();
            _mirror++; try { Invoke(work, "DeleteWork"); } finally { _mirror--; }
        }
        internal static void ResetVision()
        {
            if (!IsGuest()) return;
            var keys = new HashSet<string>(Tasks.Keys, StringComparer.Ordinal); keys.UnionWith(Pending.Keys);
            foreach (string key in keys)
                try { HideForVision(key); } catch (Exception error) { ModPackLog.Warn("area visibility cleanup: " + Detail(error)); }
        }
        internal static void BeginVisionBaseline()
        { if (Enabled() && IsGuest()) BeginBaseline(true); }
        internal static void EndVisionBaseline()
        { if (Enabled() && IsGuest() && _visionBaseline) FinishBaseline(); }
        private static void BeginBaseline(bool vision)
        { BaselineKeys.Clear(); MapManifest.Clear(); _hasMapManifest = false; _receivingBaseline = true; _visionBaseline = vision; }
        private static void FinishBaseline()
        {
            if (!_receivingBaseline) return;
            try
            {
                if (_visionBaseline)
                {
                    var hidden = new HashSet<string>(Tasks.Keys, StringComparer.Ordinal); hidden.UnionWith(Pending.Keys);
                    foreach (string key in hidden) if (!BaselineKeys.Contains(key)) HideForVision(key);
                }
                else foreach (Record record in Tasks.Values) if (!BaselineKeys.Contains(record.State.Key))
                    Pending.Set(record.State.Key, new State { Key = record.State.Key, Owner = record.State.Owner, Generation = record.State.Generation, Retired = true });
                IEnumerable loaded = GameBridge.Member(Controller(), "_areaWorks") as IEnumerable; var unmatched = new List<object>();
                if (loaded != null) foreach (object work in loaded) if (ForWork(work) == null)
                {
                    bool claimed = false;
                    foreach (State waiting in Pending.Values) if (!waiting.Retired && SameNative(work, waiting.Type, waiting.Items)) { claimed = true; break; }
                    if (!claimed) unmatched.Add(work);
                }
                foreach (object work in unmatched)
                {
                    if (_visionBaseline) RetireReplica(work);
                    else { _mirror++; try { Invoke(work, "DeleteWork"); } finally { _mirror--; } }
                }
                if (_hasMapManifest)
                {
                    IDictionary objects = MapObjects(); var removed = new List<string>();
                    if (objects != null) foreach (DictionaryEntry entry in objects)
                    { string id = Convert.ToString(entry.Key, CultureInfo.InvariantCulture); if (!MapManifest.Contains(id)) removed.Add(id); }
                    foreach (string id in removed) ApplyGather(new Item { MapId = id, Gathered = true });
                }
            }
            finally { _receivingBaseline = _visionBaseline = false; BaselineKeys.Clear(); }
        }
        public static void Receive(byte[] payload)
        {
            if (!Enabled() || !IsGuest()) return; var reader = new NetReader(payload);byte format=reader.U8();
            if(format==3||format==4)
            {
                if(reader.HasMore())throw new InvalidOperationException("区域基线标记含额外数据");
                if (format == 3) BeginBaseline(false); else FinishBaseline(); return;
            }
            if(format==2){ReceiveWorld(reader);return;}
            if(format==5)
            {
                int mapCount=reader.U16();if(!_receivingBaseline||mapCount>512)throw new InvalidOperationException("地图名册超出基线");var ids=new List<string>();
                for(int i=0;i<mapCount;i++){string id=reader.Text();long parsed;if(!long.TryParse(id,NumberStyles.Integer,CultureInfo.InvariantCulture,out parsed)||parsed==0||parsed==-1)throw new InvalidOperationException("地图名册编号无效");ids.Add(id);}
                if(reader.HasMore()||MapManifest.Count+ids.Count>1000000)throw new InvalidOperationException("地图名册无效");foreach(string id in ids)MapManifest.Add(id);_hasMapManifest=true;return;
            }
            if (format != 1) throw new InvalidOperationException("未知区域任务状态");
            State state = ReadState(reader);
            if(_receivingBaseline)BaselineKeys.Add(state.Key);
            int retired; if (Retired.TryGetValue(state.Key, out retired) && retired >= state.Generation) return;
            State waiting = Pending.Get(state.Key); if (waiting != null && waiting.Generation > state.Generation) return;
            Record current; if (Tasks.TryGetValue(state.Key, out current) && current.State.Generation > state.Generation) return;
            if (waiting == null && Pending.Count >= MaxTasks) throw new InvalidOperationException("区域任务等待队列已满");
            Pending.Set(state.Key, state);
        }
        private static State ReadState(NetReader reader)
        {
            var state = new State { Key = reader.Text(), Owner = reader.Text(), Generation = reader.I32(), Retired = reader.Bool(), Type = reader.Text(),
                Resource = reader.Text(), Maximum = reader.I32(), Initial = reader.I32(), Priority = reader.U8(), Tired = reader.U16(), Completed = reader.I32(), Progress = reader.F32() };
            if (string.IsNullOrEmpty(state.Key) || state.Key.Length > 128 || string.IsNullOrEmpty(state.Owner) || state.Owner.Length > 128
                || state.Generation <= 0 || state.Type.Length > 128 || state.Resource.Length > 128 || state.Maximum < 0 || state.Maximum > MaxPeople
                || state.Initial < 0 || state.Initial > MaxPeople || state.Priority > 10 || state.Completed < 0 || state.Completed > MaxItems
                || !Finite(state.Progress) || state.Progress < 0f || state.Progress > 1f) throw new InvalidOperationException("无效区域任务状态");
            state.Items.AddRange(ReadItems(reader)); int count = reader.U16(); if (count > MaxPeople || state.Tired > count) throw new InvalidOperationException("无效区域任务名册");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++) { string id = reader.Text(); if (string.IsNullOrEmpty(id) || id.Length > 256 || !seen.Add(id)) throw new InvalidOperationException("无效区域居民身份"); state.People.Add(id); }
            ReadAmounts(reader, state.Profit); ReadAmounts(reader, state.StartingProfit); if (reader.HasMore()) throw new InvalidOperationException("区域任务状态含多余数据");
            return state;
        }
        public static void ApplyPending()
        {
            if (!Enabled() || !IsGuest()) return;
            ApplyPendingWorld();
            int budget = Math.Min(Pending.Count, 8);
            for (int i = 0; i < budget && Pending.Count > 0; i++)
            {
                MirrorQueue<State>.Entry entry = Pending.Rotate();
                string key = entry.Key; State state = entry.State;
                if (Time.unscaledTime < entry.RetryAt) continue;
                try
                {
                    Record record; Tasks.TryGetValue(key, out record);
                    if (state.Retired)
                    {
                        foreach (Item item in state.Items) ApplyGather(item);
                        if (record != null) { _mirror++; try { Invoke(record.Work, "DeleteWork"); } finally { _mirror--; } RemoveRecord(key); }
                        if (Retired.Count >= MaxTasks) Retired.Clear(); Retired[key] = state.Generation; Pending.Remove(key); continue;
                    }
                    if (record == null)
                    {
                        object controller = Controller(); if (controller == null){entry.RetryAt=Time.unscaledTime+1f;continue;}
                        object type = WorkType(controller, state.Type, state.Resource); if (type == null){entry.RetryAt=Time.unscaledTime+1f;continue;}
                        var remaining = new List<Item>(); foreach (Item item in state.Items) { ApplyGather(item); if (item.Progress<1f) remaining.Add(item); }
                        if (remaining.Count == 0) { Pending.Remove(key); continue; }
                        object native = FindNative(state.Type, remaining);
                        if (native == null)
                        {
                            object works = ResolveItems(controller, remaining, state.Resource, true);
                            Context previous = _creating; _creating = new Context { Owner = state.Owner, Previous = previous, Mirror = true }; _mirror++;
                            try { native = Invoke(controller, "CreateAreaWork", type, works, 0, false); } finally { _mirror--; _creating = previous; }
                        }
                        if (native == null){entry.RetryAt=Time.unscaledTime+.5f;continue;} record = new Record { Work = native, State = state }; Tasks[key] = record;
                    }
                    else {foreach(Item item in state.Items)foreach(Item previous in record.State.Items)if(ItemKey(item)==ItemKey(previous)){item.Native=previous.Native;break;}record.State = state;}
                    Owners[record.Work] = state.Owner; bool complete = MirrorWork(record);
                    foreach (Item item in state.Items) ApplyGather(item);
                    if (complete) Pending.Remove(key);
                    else entry.RetryAt = Time.unscaledTime + .25f;
                }
                catch (Exception error) { Pending.Failed(entry, "area task mirror", error); }
            }
        }
        private static bool MirrorWork(Record record)
        {
            State state = record.State; object work = record.Work;
            int oldMaximum=Number(work,"MaxWorkers"),oldInitial=Number(work,"InitialMaxWorkers"),oldPriority=Number(work,"Priority");
            IList workers = GameBridge.Member(work, "_workers") as IList; bool complete = workers != null;
            var previous=new List<object>();if(workers!=null)foreach(object person in workers)previous.Add(person);
            if (workers != null)
            {
                var values = new List<object>(); foreach (string id in state.People) { object person = NetUnits.Find(id); if (!GameBridge.Alive(person)) complete = false; else values.Add(person); }
                workers.Clear(); foreach (object person in values) workers.Add(person);
            }
            IEnumerable children = GameBridge.Member(work, "Works") as IEnumerable;var childrenCopy=new List<object>();if(children!=null)foreach(object child in children)childrenCopy.Add(child);
            foreach (object child in childrenCopy)
            {
                Owners[child] = state.Owner; Item local = DescribeItem(child);
                foreach (Item item in state.Items) if (ItemKey(item) == ItemKey(local))
                {
                    item.Native=new WeakReference(child);Invoke(child, "SetProgress", item.Progress, true);
                    if(item.Progress>=1f){_mirror++;try{if(item.Plant){object ghost=GameBridge.Member(child,"GhostTree");Invoke(child,"SetDone");if(GameBridge.Alive(ghost))Invoke(ghost,"RemoveMe");}else Invoke(child,"MarkDone");}finally{_mirror--;}}break;
                }
            }
            // Native child completion changes aggregate counters and limits. Apply
            // the authoritative totals after those callbacks have finished.
            int completedMaximum=Number(work,"MaxWorkers");
            SetField(work, "_maxWorkers", state.Maximum); SetField(work, "_initialMaxWorkers", state.Initial); SetField(work, "_priority", state.Priority);
            FieldInfo completed = Field(work, "_completedWorks"); if (completed != null) completed.SetValue(work, state.Completed);
            Invoke(work, "SetProgress", state.Progress, false);
            SetAmounts(GameBridge.Member(work, "_profit"), state.Profit); SetAmounts(GameBridge.Member(work, "_startingProfit"), state.StartingProfit);
            if(workers!=null)
            {
                foreach(object person in previous)if(!workers.Contains(person))Raise(work,"OnWorkerRemoved",person);
                foreach(object person in workers)if(!previous.Contains(person))Raise(work,"OnWorkerAdded",person);
                Raise(work,"OnWorkersCountChange",work,Number(work,"WorkersWorking"));
            }
            if(oldMaximum!=state.Maximum||oldInitial!=state.Initial||completedMaximum!=state.Maximum)Raise(work,"OnMaxWorkerChange",oldMaximum,work);
            if(oldPriority!=state.Priority)Raise(work,"OnPriorityChanged");
            Raise(work,"OnWorkerRested");Raise(work,"OnProfitChanged",work);
            return complete;
        }
        public static bool TiredCountPrefix(object __instance,ref int __result)
        {
            if(!Enabled()||!IsGuest())return true;Record record=ForWork(__instance);if(record==null)return true;
            __result=record.State.Tired;return false;
        }
        private static void Raise(object work,string name,params object[] args)
        {FieldInfo field=Field(work,name);Delegate handler=field==null?null:field.GetValue(work) as Delegate;if(handler!=null)handler.DynamicInvoke(args);}
        private static void ApplyGather(Item item)
        {
            if (item.Plant || !item.Gathered || Gathered.Contains(item.MapId)) return;
            object map = FindMapObject(item.MapId);
            if (GameBridge.Alive(map) && !Flag(map, "IsDestroyed"))
            {
                object work = Invoke(map, "GetWork");FieldInfo elapsed=Field(work,"_timeGathering");
                if(elapsed!=null)elapsed.SetValue(work,Math.Max(Value(work,"_timeGathering"),Value(work,"_timeToGather")+.001f));
                Invoke(work, "GatheringDone", false);
            }
            Gathered.Add(item.MapId);
        }
        private static void RemoveRecord(string key)
        {
            Record record; if (!Tasks.TryGetValue(key, out record)) return;
            Owners.Remove(record.Work); foreach (Item item in record.State.Items) if (item.Native != null && item.Native.Target != null) Owners.Remove(item.Native.Target);
            IEnumerable children = GameBridge.Member(record.Work, "Works") as IEnumerable;
            if (children != null) foreach (object child in children) Owners.Remove(child);
            Tasks.Remove(key);
        }
        private static object FindNative(string type, List<Item> items)
        {
            IEnumerable works = GameBridge.Member(Controller(), "_areaWorks") as IEnumerable;
            if (works == null) return null; object match = null;
            foreach (object work in works)
            {
                if (ForWork(work) != null || Text(GameBridge.Member(work, "AreaWorkType"), "Name") != type) continue;
                if(!SameNative(work,type,items))continue;
                if (match != null) throw new InvalidOperationException("原生区域任务存在重复身份，等待任务清理");
                match = work;
            }
            return match;
        }
        private static bool SameNative(object work,string type,List<Item> items)
        {
            if(Text(GameBridge.Member(work,"AreaWorkType"),"Name")!=type)return false;IList children=GameBridge.Member(work,"Works") as IList;if(children==null||children.Count!=items.Count)return false;
            var ids=new HashSet<string>(StringComparer.Ordinal);foreach(object child in children)ids.Add(ItemKey(DescribeItem(child)));foreach(Item item in items)if(!ids.Contains(ItemKey(item)))return false;return true;
        }
        public static List<SaveData> Export()
        {
            HashSet<object> liveWorks = new HashSet<object>(SnapshotNativeWorks(), NetEconomy.ReferenceComparer.Instance);
            var result = new List<SaveData>(); foreach (SaveData saved in Restoring)if(!Tasks.ContainsKey(saved.Key))result.Add(saved);
            foreach (Record record in Tasks.Values)
            {
                Capture(record, liveWorks); if (record.State.Retired) continue; var save = new SaveData { Key = record.State.Key, Owner = record.State.Owner,
                    Generation = record.State.Generation, Type = record.State.Type, Resource = record.State.Resource };
                save.People=new List<string>(record.State.People);IEnumerable children=GameBridge.Member(record.Work,"Works") as IEnumerable;if(children!=null)foreach(object child in children)save.Items.Add(Copy(DescribeItem(child)));result.Add(save);
            }
            return result;
        }
        public static void Import(List<SaveData> saved)
        {
            if (saved == null) {Reset();return;} if (saved.Count > MaxTasks) throw new InvalidOperationException("区域存档任务过多");
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var prepared=new List<SaveData>();
            foreach (SaveData entry in saved)
            {
                if (entry == null || string.IsNullOrEmpty(entry.Key) || entry.Key.Length > 128 || !keys.Add(entry.Key)
                    || string.IsNullOrEmpty(entry.Owner) || entry.Owner.Length > 128 || entry.Generation <= 0
                    || string.IsNullOrEmpty(entry.Type)||entry.Type.Length>128||entry.Resource==null||entry.Resource.Length>128
                    || entry.Items == null || entry.Items.Count > MaxItems)
                    throw new InvalidOperationException("区域任务存档无效");
                var copy=new SaveData{Key=entry.Key,Owner=entry.Owner,Generation=entry.Generation,Type=entry.Type,Resource=entry.Resource};
                if(entry.People!=null){if(entry.People.Count>MaxPeople)throw new InvalidOperationException("存档区域劳工过多");copy.People=new List<string>();var people=new HashSet<string>(StringComparer.Ordinal);foreach(string id in entry.People){if(string.IsNullOrEmpty(id)||id.Length>256||!people.Add(id))throw new InvalidOperationException("存档区域劳工身份无效");copy.People.Add(id);}}
                var identities=new HashSet<string>(StringComparer.Ordinal);
                foreach (Item item in entry.Items)
                {ValidateItem(item);if(!identities.Add(ItemKey(item)))throw new InvalidOperationException("区域任务含重复存档物件");copy.Items.Add(Copy(item));}
                prepared.Add(copy);
            }
            Reset();foreach(SaveData entry in prepared){Restoring.Add(entry);_generation=Math.Max(_generation,entry.Generation);foreach(Item item in entry.Items)if(!item.Plant)SavedNativeItems[PositionKey(item.X,item.Z)]=item;}
        }
        public static void Restore()
        {
            if (!Enabled() || IsGuest() || Restoring.Count == 0) return;
            IEnumerable works = GameBridge.Member(Controller(), "_areaWorks") as IEnumerable; if (works == null) return;
            for (int i = Restoring.Count-1; i >= 0; i--)
            {
                SaveData saved = Restoring[i];Record tracked;object match=Tasks.TryGetValue(saved.Key,out tracked)?tracked.Work:FindNative(saved.Type, saved.Items);
                if (match == null) continue; BindWork(match, saved.Owner, false);
                IEnumerable childrenOfMatch = GameBridge.Member(match, "Works") as IEnumerable; if (childrenOfMatch != null) foreach (object child in childrenOfMatch) BindWork(child, saved.Owner, false);
                Track(match, saved.Owner, saved);if(RestoreWorkers(match,saved))Restoring.RemoveAt(i);
            }
        }
        private static bool RestoreWorkers(object work,SaveData saved)
        {
            IEnumerable workers=GameBridge.Member(work,"Workers") as IEnumerable;var current=new List<object>();if(workers!=null)foreach(object person in workers)current.Add(person);
            foreach(object person in new List<object>(current))if(NetPopulation.OwnerOf(person)!=saved.Owner||saved.People!=null&&!saved.People.Contains(Text(person,"Id")))
            {
                MethodInfo remove=null;foreach(MethodInfo method in work.GetType().GetMethods(Instance))if(method.Name=="RemoveWorker"&&method.GetParameters().Length==1&&method.GetParameters()[0].ParameterType.IsInstanceOfType(person)){remove=method;break;}
                if(remove==null)throw new MissingMethodException("RemoveWorker(Character)");remove.Invoke(work,new[]{person});current.Remove(person);
            }
            bool complete=true;if(saved.People!=null)foreach(string id in saved.People)
            {
                bool found=false;foreach(object person in current)if(Text(person,"Id")==id){found=true;break;}if(found)continue;
                object missing=NetUnits.Find(id);if(!GameBridge.Alive(missing)||NetPopulation.OwnerOf(missing)!=saved.Owner){complete=false;continue;}
                Invoke(work,"AddWorker",missing);
            }return complete;
        }

        private static Item Copy(Item item)
        { return new Item { MapId=item.MapId, TreeType=item.TreeType, Draft=item.Draft, NativeData=item.NativeData,X=item.X,Y=item.Y,Z=item.Z,Rotation=item.Rotation, Progress=item.Progress,Plant=item.Plant,Gathered=item.Gathered }; }
        private static void WriteItems(NetWriter writer, List<Item> items)
        {
            if (items.Count > MaxItems) throw new InvalidOperationException("区域任务物件过多"); writer.U16((ushort)items.Count);
            foreach (Item item in items) writer.Bool(item.Plant).Text(item.MapId).Text(item.TreeType).Text(item.Draft).F32(item.X).F32(item.Y).F32(item.Z).F32(item.Rotation).F32(item.Progress).Bool(item.Gathered).Text(item.NativeData);
        }
        private static List<Item> ReadItems(NetReader reader)
        {
            int count = reader.U16(); if (count > MaxItems) throw new InvalidOperationException("区域任务物件过多");
            var result = new List<Item>(); var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i=0;i<count;i++)
            {
                var item = new Item { Plant=reader.Bool(),MapId=reader.Text(),TreeType=reader.Text(),Draft=reader.Text(),X=reader.F32(),Y=reader.F32(),Z=reader.F32(),Rotation=reader.F32(),Progress=reader.F32(),Gathered=reader.Bool(),NativeData=reader.Text() };
                ValidateItem(item); if (!seen.Add(ItemKey(item))) throw new InvalidOperationException("重复区域地图物件"); result.Add(item);
            } return result;
        }
        private static void WriteAmounts(NetWriter writer, Dictionary<string,float> values)
        { writer.U16((ushort)values.Count); foreach (var pair in values) writer.Text(pair.Key).F32(pair.Value); }
        private static void ReadAmounts(NetReader reader, Dictionary<string,float> values)
        {
            int count=reader.U16(); if(count>256)throw new InvalidOperationException("区域资源种类过多");
            for(int i=0;i<count;i++){string id=reader.Text();float amount=reader.F32();if(string.IsNullOrEmpty(id)||id.Length>128||!Finite(amount)||amount<0f||values.ContainsKey(id))throw new InvalidOperationException("区域资源状态无效");values.Add(id,amount);}
        }
        private static void ReadAmounts(object source,Dictionary<string,float> target)
        { target.Clear(); IDictionary values=source as IDictionary;if(values!=null)foreach(DictionaryEntry pair in values)target[pair.Key.ToString()]=Convert.ToSingle(pair.Value); }
        private static void SetAmounts(object target,Dictionary<string,float> source)
        {
            IDictionary values=target as IDictionary;if(values==null)return;Type[] args=target.GetType().GetGenericArguments();if(args.Length!=2)return;values.Clear();
            foreach(var pair in source)values.Add(args[0].IsEnum?Enum.Parse(args[0],pair.Key):(object)pair.Key,pair.Value);
        }
        private static bool Same(byte[] left,byte[] right)
        {if(left==null||right==null||left.Length!=right.Length)return false;for(int i=0;i<left.Length;i++)if(left[i]!=right[i])return false;return true;}
        private static bool Finite(float value){return !float.IsNaN(value)&&!float.IsInfinity(value);}
        private static int Count(object value){ICollection list=value as ICollection;return list==null?0:list.Count;}
        private static bool Flag(object target,string name){return Equals(GameBridge.Member(target,name),true);}
        private static string Text(object target,string name){object value=GameBridge.Member(target,name);return value==null?"":value.ToString();}
        private static int Number(object target,string name){return Convert.ToInt32(GameBridge.Member(target,name)??0);}
        private static float Value(object target,string name){return Convert.ToSingle(GameBridge.Member(target,name)??0f);}
        private static Vector3 Position(object target){object position=GameBridge.Member(target,"Position")??GameBridge.Member(GameBridge.Member(target,"transform"),"position");return position is Vector3?(Vector3)position:Vector3.zero;}
        private static Vector3 Vector(object value){return value is Vector3?(Vector3)value:Vector3.zero;}
        private static float Rotation(object target){object vector=GameBridge.Member(GameBridge.Member(target,"transform"),"localEulerAngles");return vector is Vector3?((Vector3)vector).y:0f;}
        private static FieldInfo Field(object target,string name){return target==null?null:GameBridge.DeclaredField(target.GetType(),name);}
        private static void SetField(object target,string name,object value){FieldInfo field=Field(target,name);if(field==null)throw new MissingFieldException(name);field.SetValue(target,value);}
        private static void SetMember(object target,string name,object value){PropertyInfo property=target==null?null:GameBridge.Prop(target.GetType(),name);if(property!=null&&property.CanWrite)property.SetValue(target,value,null);else SetField(target,name,value);}
        private static MethodInfo Method(object target,string name,int count){return target==null?null:GameBridge.Method(target.GetType(),name,count);}
        private static object Invoke(object target,string name,params object[] args){MethodInfo method=Method(target,name,args.Length);if(method==null)throw new MissingMethodException(name+" ("+args.Length+" args) not found on "+(target==null?"<null>":target.GetType().FullName));return method.Invoke(target,args);}
        private static string Detail(Exception error){return (error.InnerException??error).Message;}
    }
}
