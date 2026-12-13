using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using IFZ.ModPack;
using UnityEngine;

internal static class NativeTextureLifetimeRegressionTests
{
    private const BindingFlags Hidden=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
    internal sealed class Texture : UnityEngine.Object { }
    internal sealed class Material
    {
        public UnityEngine.Object Image;
        public UnityEngine.Object GetTexture(string name) { return name=="_Image"?Image:null; }
        public void SetTexture(string name,UnityEngine.Object texture) { if(name=="_Image")Image=texture; }
    }
    internal sealed class Terrain
    {
        private static Terrain[] _active=new Terrain[0];
        public static int ActiveReads;
        public static Terrain[] activeTerrains { get { ActiveReads++;return _active; } set { _active=value; } }
        public Material materialTemplate { get; }=new Material();
    }
    internal sealed class Handler
    {
        public List<Texture> _satelliteTextures=new List<Texture>();
        public Task _loadingImagesTask=Task.CompletedTask,_blurringTask=Task.CompletedTask;
        public bool _areSatellitesLoaded;
        public int FallbackCalls;
        public static float SatelliteIntensity=1f;
        public static bool RoadsEnabled;
        public Task<Texture[]> BlurTextures(object settings,CancellationToken token) { return Task.FromResult(new Texture[0]); }
        public Task SetTerrainBlur(object settings,CancellationToken token) { return Task.CompletedTask; }
        public Task LoadSatelliteImagesAsync(object settings,CancellationToken token) { return Task.CompletedTask; }
        private void OnImagesUnloaded() { FallbackCalls++; SatelliteIntensity=0f; RoadsEnabled=true; }
        public void Dispose() { }
    }
    private static Type Owner { get { return typeof(NetPatches).Assembly.GetType("IFZ.ModPack.NativeTextureLifetime"); } }
    private static void Call(string name,params object[] args)
    { Owner.GetMethod(name,Hidden).Invoke(null,args); }
    internal static void Run(Action<string,bool,string> check)
    {
        if(Owner==null)
        {check("Native texture lifetime: replaced official satellite blur textures release their GPU object",false,"native resource ownership is missing");return;}
        var types=(Dictionary<string,Type>)typeof(ReflectionUtil).GetField("Resolved",Hidden).GetValue(null);
        var original=new Dictionary<string,Type>(types,StringComparer.Ordinal);
        object assemblyCount=typeof(ReflectionUtil).GetField("_assemblyCount",Hidden).GetValue(null);
        types["UnityEngine.Terrain"]=typeof(Terrain);
        types["MapEssentials.SatelliteImagesHandler"]=typeof(Handler);
        typeof(ReflectionUtil).GetField("_assemblyCount",Hidden).SetValue(null,AppDomain.CurrentDomain.GetAssemblies().Length);
        var handler=new Handler();var source=new Texture();handler._satelliteTextures.Add(source);
        var first=new Texture();var second=new Texture();var partial=new Texture();
        Terrain.activeTerrains=new[]{new Terrain()};
        try
        {
            int hooks=Convert.ToInt32(Owner.GetMethod("Apply",Hidden).Invoke(null,null));
            Call("BlurPostfix",handler,Task.FromResult(new[]{first}));
            Terrain.activeTerrains[0].materialTemplate.Image=first;Call("SetTerrainBlurPostfix",handler,Task.CompletedTask);Call("Tick");
            Owner.GetMethod("Apply",Hidden).Invoke(null,null);
            check("Native texture lifetime: the currently displayed blur and original image remain alive",
                GameBridge.Alive(first)&&GameBridge.Alive(source),"reapplying hooks retains active blur and original source");
            var pending=new TaskCompletionSource<bool>();handler._blurringTask=pending.Task;
            Call("BlurPostfix",handler,Task.FromResult(new[]{second}));Call("Tick");
            check("Native texture lifetime: an in-flight native consumer keeps both texture generations alive",
                GameBridge.Alive(first)&&GameBridge.Alive(second),"replacement cannot be collected before native assignment");
            Terrain.activeTerrains[0].materialTemplate.Image=second;pending.SetResult(true);
            Call("SetTerrainBlurPostfix",handler,Task.CompletedTask);Call("Tick");
            check("Native texture lifetime: replaced official satellite blur textures release their GPU object",
                !GameBridge.Alive(first)&&GameBridge.Alive(second)&&GameBridge.Alive(source),"old blur released; displayed blur and original image retained");
            Terrain.activeTerrains[0].materialTemplate.Image=source;Call("SetTerrainBlurPostfix",handler,Task.CompletedTask);Call("Tick");
            check("Native texture lifetime: switching to the unblurred image releases only the generated blur",
                !GameBridge.Alive(second)&&GameBridge.Alive(source),"generatedAlive="+GameBridge.Alive(second)+" sourceAlive="+GameBridge.Alive(source));
            var canceledConsumer=new TaskCompletionSource<bool>();handler._loadingImagesTask=canceledConsumer.Task;
            Call("BlurPostfix",handler,Task.FromResult(new Texture[]{partial,null}));Call("DisposePostfix",handler);Call("Tick");
            bool deferred=GameBridge.Alive(partial);canceledConsumer.SetCanceled();Call("Tick");
            check("Native texture lifetime: scene disposal waits for canceled native work then releases partial output",
                hooks>=3&&deferred&&!GameBridge.Alive(partial)&&GameBridge.Alive(source),"hooks="+hooks+" deferred="+deferred+" partialAlive="+GameBridge.Alive(partial));
            DisabledMod(check);
            DisabledInFlight(check);
            ConcurrentConsumers(check);
            FailedConsumer(check);
            FailedSatelliteImagesRestoreTerrain(check);
            SharedTexture(check);
            CollectedHandler(check);
            StableTracking(check);
        }
        finally
        {
            handler._loadingImagesTask=handler._blurringTask=Task.CompletedTask;
            Call("DisposePostfix",handler);Call("Tick");Terrain.activeTerrains=new Terrain[0];
            Call("RemoveAll");types.Clear();foreach(var pair in original)types[pair.Key]=pair.Value;
            typeof(ReflectionUtil).GetField("_assemblyCount",Hidden).SetValue(null,assemblyCount);
        }
    }

    private static void DisabledMod(Action<string,bool,string> check)
    {
        Call("Apply");
        var handler = new Handler();
        var source = new Texture(); handler._satelliteTextures.Add(source);
        var shown = new Texture();
        Terrain.activeTerrains[0].materialTemplate.Image = shown;
        Call("BlurPostfix", handler, Task.FromResult(new[] { shown })); Call("Tick");
        Call("RemoveAll"); Call("Tick");
        check("Native texture lifetime: disabling the mod preserves the currently rendered native satellite image",
            GameBridge.Alive(shown) && ReferenceEquals(Terrain.activeTerrains[0].materialTemplate.Image, shown),
            "alive=" + GameBridge.Alive(shown) + " stillBound=" + ReferenceEquals(Terrain.activeTerrains[0].materialTemplate.Image, shown));
        handler._satelliteTextures = null;
        Terrain.activeTerrains[0].materialTemplate.Image = null;
        Call("Tick");
        check("Native texture lifetime: native scene disposal still releases a texture retained while the mod was disabled",
            !GameBridge.Alive(shown) && GameBridge.Alive(source),
            "generatedAlive=" + GameBridge.Alive(shown) + " sourceAlive=" + GameBridge.Alive(source));
    }

    private static void DisabledInFlight(Action<string,bool,string> check)
    {
        Call("Apply");
        var handler = new Handler();
        var source = new Texture(); handler._satelliteTextures.Add(source);
        var previous = new Texture();
        Terrain.activeTerrains[0].materialTemplate.Image = previous;
        Call("BlurPostfix", handler, Task.FromResult(new[] { previous })); Call("Tick");
        var pending = new TaskCompletionSource<bool>(); handler._loadingImagesTask = pending.Task;
        var result = new TaskCompletionSource<Texture[]>();
        var late = new Texture();
        Call("BlurPostfix", handler, result.Task);
        Call("RemoveAll"); Call("Tick");
        result.SetResult(new[] { late }); Call("Tick");
        bool pendingAlive = GameBridge.Alive(late);
        Terrain.activeTerrains[0].materialTemplate.Image = late;
        pending.SetResult(true); Call("Tick");
        check("Native texture lifetime: disabling during loading preserves late blur output until native assignment",
            pendingAlive && GameBridge.Alive(late)
                && ReferenceEquals(Terrain.activeTerrains[0].materialTemplate.Image, late),
            "beforeAssignment=" + pendingAlive + " afterAssignment=" + GameBridge.Alive(late));

        Call("Apply");
        var replacement = new Texture();
        Call("BlurPostfix", handler, Task.FromResult(new[] { replacement }));
        Terrain.activeTerrains[0].materialTemplate.Image = replacement;
        Call("SetTerrainBlurPostfix", handler, Task.CompletedTask); Call("Tick");
        check("Native texture lifetime: re-enabling cleanup replaces a retained blur without retiring its live handler",
            !GameBridge.Alive(late) && GameBridge.Alive(replacement) && GameBridge.Alive(source),
            "oldAlive=" + GameBridge.Alive(late) + " replacementAlive=" + GameBridge.Alive(replacement));
        handler._satelliteTextures = null;
        Terrain.activeTerrains[0].materialTemplate.Image = null; Call("Tick");
        check("Native texture lifetime: a native scene retirement releases retained output without a new settings callback",
            !GameBridge.Alive(replacement), "replacementAlive=" + GameBridge.Alive(replacement));
    }

    private static void ConcurrentConsumers(Action<string,bool,string> check)
    {
        Call("Apply");
        var handler = new Handler();
        var pending = new TaskCompletionSource<bool>(); handler._loadingImagesTask = pending.Task;
        var output = new Texture();
        Call("BlurPostfix", handler, Task.FromResult(new[] { output }));
        Call("SetTerrainBlurPostfix", handler, Task.CompletedTask); Call("Tick");
        bool keptForLoading = GameBridge.Alive(output);
        handler._satelliteTextures = null;
        Call("DisposePostfix", handler); Call("Tick");
        bool keptForDisposal = GameBridge.Alive(output);
        pending.SetCanceled(); Call("Tick");
        check("Native texture lifetime: one completed blur request cannot collect a concurrent loading consumer's output",
            keptForLoading && keptForDisposal && !GameBridge.Alive(output),
            "loadingAlive=" + keptForLoading + " disposalAlive=" + keptForDisposal + " afterCancelAlive=" + GameBridge.Alive(output));
    }

    private static void FailedConsumer(Action<string,bool,string> check)
    {
        Call("Apply");
        var handler = new Handler();
        var shown = new Texture(); var unused = new Texture();
        Terrain.activeTerrains[0].materialTemplate.Image = shown;
        Call("BlurPostfix", handler, Task.FromResult(new[] { shown })); Call("Tick");
        Call("BlurPostfix", handler, Task.FromResult(new[] { unused }));
        Call("SetTerrainBlurPostfix", handler, Task.FromException(new InvalidOperationException("native blur failed"))); Call("Tick");
        check("Native texture lifetime: a faulted native consumer releases unused output while retaining the displayed image",
            GameBridge.Alive(shown) && !GameBridge.Alive(unused),
            "shownAlive=" + GameBridge.Alive(shown) + " unusedAlive=" + GameBridge.Alive(unused));
        var canceled = new Texture();
        Call("BlurPostfix", handler, Task.FromResult(new[] { canceled }));
        Call("SetTerrainBlurPostfix", handler, Task.FromCanceled(new CancellationToken(true))); Call("Tick");
        check("Native texture lifetime: canceled consumers release their unused output without waiting for another settings change",
            GameBridge.Alive(shown) && !GameBridge.Alive(canceled),
            "shownAlive=" + GameBridge.Alive(shown) + " canceledAlive=" + GameBridge.Alive(canceled));
        Terrain.activeTerrains[0].materialTemplate.Image = null;
        handler._satelliteTextures = null; Call("DisposePostfix", handler); Call("Tick");
    }

    private static void SharedTexture(Action<string,bool,string> check)
    {
        Call("Apply");
        var first = new Handler(); var second = new Handler();
        var shared = new Texture();
        var pending = new TaskCompletionSource<bool>(); second._loadingImagesTask = pending.Task;
        Call("BlurPostfix", first, Task.FromResult(new[] { shared }));
        Call("BlurPostfix", second, Task.FromResult(new[] { shared })); Call("Tick");
        first._satelliteTextures = null;
        Call("DisposePostfix", first); Call("Tick");
        bool consumerAlive = GameBridge.Alive(shared);
        Terrain.activeTerrains = new[] { new Terrain(), new Terrain() };
        Terrain.activeTerrains[0].materialTemplate.Image = shared;
        Terrain.activeTerrains[1].materialTemplate.Image = shared;
        pending.SetResult(true); Call("SetTerrainBlurPostfix", second, Task.CompletedTask); Call("Tick");
        Terrain.activeTerrains[0].materialTemplate.Image = null;
        Call("SetTerrainBlurPostfix", second, Task.CompletedTask); Call("Tick");
        bool secondTerrainAlive = GameBridge.Alive(shared);
        Terrain.activeTerrains[1].materialTemplate.Image = null;
        second._satelliteTextures = null; Call("DisposePostfix", second); Call("Tick");
        check("Native texture lifetime: retiring one handler or terrain retains a texture used by another native consumer",
            consumerAlive && secondTerrainAlive && !GameBridge.Alive(shared),
            "pendingConsumerAlive=" + consumerAlive + " secondTerrainAlive=" + secondTerrainAlive + " afterReleaseAlive=" + GameBridge.Alive(shared));
    }

    private static void FailedSatelliteImagesRestoreTerrain(Action<string,bool,string> check)
    {
        Call("Apply");
        var handler = new Handler();
        Terrain.activeTerrains = new[] { new Terrain() };
        Handler.SatelliteIntensity = 1f; Handler.RoadsEnabled = false;
        Call("SatelliteLoadPostfix", handler, Task.CompletedTask);
        Call("Tick");
        bool fallback = handler.FallbackCalls == 1 && Handler.SatelliteIntensity == 0f
            && Handler.RoadsEnabled && GameBridge.Alive(Terrain.activeTerrains[0]);

        var pending = new TaskCompletionSource<bool>(); handler._loadingImagesTask = pending.Task;
        Handler.SatelliteIntensity = 1f; Handler.RoadsEnabled = false;
        Call("SatelliteLoadPostfix", handler, Task.CompletedTask);
        Call("Tick");
        bool pendingLoadPreserved = handler.FallbackCalls == 1 && Handler.SatelliteIntensity == 1f
            && !Handler.RoadsEnabled;
        pending.SetResult(true); handler._loadingImagesTask = Task.CompletedTask;
        handler._areSatellitesLoaded = true; handler._satelliteTextures.Add(new Texture());
        Call("SatelliteLoadPostfix", handler, Task.CompletedTask); Call("Tick");
        bool successfulLoadPreserved = handler.FallbackCalls == 1 && Handler.SatelliteIntensity == 1f
            && !Handler.RoadsEnabled;
        check("Native texture lifetime: failed satellite imagery restores terrain rendering without hiding an active retry",
            fallback && pendingLoadPreserved && successfulLoadPreserved,
            "fallback=" + fallback + " pendingPreserved=" + pendingLoadPreserved
                + " successfulPreserved=" + successfulLoadPreserved + " calls=" + handler.FallbackCalls);
        Call("DisposePostfix", handler); handler._satelliteTextures = null; Call("Tick");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference TrackRetiredHandler(Texture shown)
    {
        var handler = new Handler();
        Terrain.activeTerrains[0].materialTemplate.Image = shown;
        Call("BlurPostfix", handler, Task.FromResult(new[] { shown })); Call("Tick");
        handler._satelliteTextures = null;
        Call("DisposePostfix", handler); Call("Tick");
        return new WeakReference(handler);
    }

    private static void CollectedHandler(Action<string,bool,string> check)
    {
        Call("Apply");
        var shown = new Texture();
        WeakReference handler = TrackRetiredHandler(shown);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        bool retainedWhileBound = GameBridge.Alive(shown);
        Terrain.activeTerrains[0].materialTemplate.Image = null; Call("Tick");
        check("Native texture lifetime: native handler collection cannot discard cleanup of a terrain's retained output",
            !handler.IsAlive && retainedWhileBound && !GameBridge.Alive(shown),
            "handlerAlive=" + handler.IsAlive + " boundAlive=" + retainedWhileBound + " afterDetachAlive=" + GameBridge.Alive(shown));
    }

    private static void StableTracking(Action<string,bool,string> check)
    {
        Call("Apply");
        var handler = new Handler(); var shown = new Texture();
        Terrain.activeTerrains[0].materialTemplate.Image = shown;
        Call("BlurPostfix", handler, Task.FromResult(new[] { shown })); Call("Tick");
        int reads = Terrain.ActiveReads;
        for (int i = 0; i < 120; i++) Call("Tick");
        check("Native texture lifetime: a stable displayed image does not resample all terrain bindings every frame",
            GameBridge.Alive(shown) && Terrain.ActiveReads == reads,
            "stableTicks=120 terrainArrayReads=" + (Terrain.ActiveReads - reads));
        Terrain.activeTerrains[0].materialTemplate.Image = null;
        handler._satelliteTextures = null; Call("DisposePostfix", handler); Call("Tick");
    }
}
