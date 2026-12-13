using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Releases native satellite blur textures after the game replaces its terrain bindings.</summary>
    public static class NativeTextureLifetime
    {
        private const string HarmonyId="ifz.modpack.satellite-textures";
        private const string TextureProperty="_Image";
        private static readonly Harmony Harmony=new Harmony(HarmonyId);
        private sealed class IdentityComparer:IEqualityComparer<object>
        {
            public new bool Equals(object left,object right){return ReferenceEquals(left,right);}
            public int GetHashCode(object value){return value==null?0:RuntimeHelpers.GetHashCode(value);}
        }
        private sealed class Ownership
        {
            public readonly HashSet<object> Textures=new HashSet<object>(new IdentityComparer());
            public WeakReference Handler;
            public bool Listed,Disposed,Waiting;
        }
        private sealed class Completion
        {
            public object Handler;
            public Array Textures;
            public bool Dispose,SatelliteLoad;
        }
        private sealed class Binding
        {
            public object Texture;
        }
        private static readonly ConditionalWeakTable<object,Ownership> Owners=new ConditionalWeakTable<object,Ownership>();
        private static readonly List<Ownership> Handlers=new List<Ownership>();
        private static readonly ConcurrentQueue<Completion> Completed=new ConcurrentQueue<Completion>();
        private static readonly IdentityComparer Comparer=new IdentityComparer();
        private static int _mainThread;
        private static bool _collecting,_cleanupHooks;

        private static Ownership NewOwnership(object handler){return new Ownership{Handler=new WeakReference(handler)};}

        public static int Apply()
        {
            _collecting=true;
            return InstallHooks(true);
        }

        private static int InstallHooks(bool collect)
        {
            RemoveHooks();
            Type handler=ReflectionUtil.FindType("MapEssentials.SatelliteImagesHandler");
            if(handler==null)return 0;
            MethodInfo blur=Find(handler,"BlurTextures",2);
            MethodInfo set=Find(handler,"SetTerrainBlur",2);
            MethodInfo load=Find(handler,"LoadSatelliteImagesAsync",2);
            MethodInfo dispose=Find(handler,"Dispose",0);
            int count=0;
            try
            {
                if(collect&&blur!=null)
                {Harmony.Patch(blur,null,new HarmonyMethod(typeof(NativeTextureLifetime).GetMethod("BlurPostfix",BindingFlags.NonPublic|BindingFlags.Static)));count++;}
                if(set!=null)
                {Harmony.Patch(set,null,new HarmonyMethod(typeof(NativeTextureLifetime).GetMethod("SetTerrainBlurPostfix",BindingFlags.NonPublic|BindingFlags.Static)));count++;}
                if(load!=null)
                {Harmony.Patch(load,null,new HarmonyMethod(typeof(NativeTextureLifetime).GetMethod("SatelliteLoadPostfix",BindingFlags.NonPublic|BindingFlags.Static)));count++;}
                if(dispose!=null)
                {Harmony.Patch(dispose,null,new HarmonyMethod(typeof(NativeTextureLifetime).GetMethod("DisposePostfix",BindingFlags.NonPublic|BindingFlags.Static)));count++;}
                _mainThread=Thread.CurrentThread.ManagedThreadId;
                _cleanupHooks=!collect&&count>0;
                return count;
            }
            catch(Exception error)
            {
                Harmony.UnpatchAll(HarmonyId);
                ModPackLog.VerboseInfo("satellite texture cleanup unavailable: "+error.Message);
                return 0;
            }
        }

        private static MethodInfo Find(Type type,string name,int parameterCount)
        {
            foreach(MethodInfo method in type.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance))
                if(method.Name==name&&method.GetParameters().Length==parameterCount)return method;
            return null;
        }

        private static void BlurPostfix(object __instance,object __result)
        {
            Task task=__result as Task;
            if(__instance==null||task==null)return;
            Completed.Enqueue(new Completion{Handler=__instance});
            task.ContinueWith(delegate(Task completed)
            {
                Completed.Enqueue(new Completion{Handler=__instance,Textures=ResultArray(completed)});
            },CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        }

        private static void SetTerrainBlurPostfix(object __instance,object __result)
        {
            Task task=__result as Task;
            if(__instance==null||task==null)return;
            task.ContinueWith(delegate(Task completed)
            { Completed.Enqueue(new Completion{Handler=__instance}); },
                CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        }

        private static void SatelliteLoadPostfix(object __instance,object __result)
        {
            Task task=__result as Task;
            if(__instance==null||task==null)return;
            task.ContinueWith(delegate(Task completed)
            { Completed.Enqueue(new Completion{Handler=__instance,SatelliteLoad=true}); },
                CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        }

        private static void DisposePostfix(object __instance)
        {
            if(__instance==null)return;
            Completed.Enqueue(new Completion{Handler=__instance,Dispose=true});
        }

        private static Array ResultArray(Task task)
        {
            if(task==null||task.Status!=TaskStatus.RanToCompletion)return null;
            try
            {
                for(Type type=task.GetType();type!=null;type=type.BaseType)
                    if(type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(Task<>))
                    {
                        PropertyInfo result=type.GetProperty("Result",BindingFlags.Public|BindingFlags.Instance);
                        return result==null?null:result.GetValue(task,null) as Array;
                    }
            }
            catch(Exception) { }
            return null;
        }

        public static void Tick()
        {
            if(Thread.CurrentThread.ManagedThreadId!=_mainThread)return;
            bool sweep=false;
            Completion item;
            while(Completed.TryDequeue(out item))
            {
                if(item.Handler==null)continue;
                Ownership owner=Owners.GetValue(item.Handler,NewOwnership);
                if(!owner.Listed){owner.Listed=true;Handlers.Add(owner);}
                if(item.Dispose)owner.Disposed=true;
                if(item.SatelliteLoad&&!owner.Disposed&&!NativeDisposed(item.Handler)
                    &&!SatelliteImagesReady(item.Handler)&&!WorkPending(item.Handler))
                    RestoreNativeSurface(item.Handler);
                if(item.Textures!=null)
                    foreach(object texture in item.Textures)
                        if(texture!=null)owner.Textures.Add(texture);
                sweep=true;
            }
            if(Handlers.Count==0)
            {if(!_collecting&&_cleanupHooks)RemoveHooks();return;}
            foreach(Ownership owner in Handlers)
            {
                object handler=owner.Handler.Target;
                bool waiting=handler!=null&&WorkPending(handler);
                if(owner.Waiting&&!waiting)sweep=true;
                owner.Waiting=waiting;
                if(!owner.Disposed&&(handler==null||NativeDisposed(handler)))owner.Disposed=true;
                if(owner.Disposed&&!waiting)sweep=true;
            }
            if(!sweep)return;
            List<Binding> bindings;
            if(!Bindings(out bindings))return;
            var used=new HashSet<object>(Comparer);
            foreach(Binding binding in bindings)if(binding.Texture!=null)used.Add(binding.Texture);
            // Loading and settings blur can overlap. Protect every consumer before
            // collecting any handler's output, including completions after RemoveAll.
            foreach(Ownership owner in Handlers)if(owner.Waiting)used.UnionWith(owner.Textures);
            for(int i=Handlers.Count-1;i>=0;i--)
            {
                Ownership owner=Handlers[i];
                if(owner.Waiting)continue;
                Sweep(owner,used);
                if(owner.Textures.Count==0){owner.Listed=false;Handlers.RemoveAt(i);}
            }
            if(Handlers.Count==0&&!_collecting&&_cleanupHooks)RemoveHooks();
        }

        private static bool SatelliteImagesReady(object handler)
        {
            object loaded=GameBridge.Member(handler,"_areSatellitesLoaded");
            if(!(loaded is bool)||(bool)loaded==false)return false;
            ICollection textures=GameBridge.Member(handler,"_satelliteTextures") as ICollection;
            return textures!=null&&textures.Count>0;
        }

        private static void RestoreNativeSurface(object handler)
        {
            try
            {
                MethodInfo fallback=Find(handler.GetType(),"OnImagesUnloaded",0);
                if(fallback==null)throw new MissingMethodException(handler.GetType().FullName,"OnImagesUnloaded");
                fallback.Invoke(handler,null);
                ModPackLog.Warn("satellite imagery incomplete; terrain rendering restored without the image overlay");
            }
            catch(Exception error)
            {ModPackLog.Warn("satellite imagery fallback unavailable: "+error.GetType().Name);}
        }

        private static bool WorkPending(object handler)
        {
            Task loading=GameBridge.Member(handler,"_loadingImagesTask") as Task;
            Task blurring=GameBridge.Member(handler,"_blurringTask") as Task;
            return loading!=null&&!loading.IsCompleted||blurring!=null&&!blurring.IsCompleted;
        }

        private static bool NativeDisposed(object handler)
        {
            FieldInfo source=GameBridge.Field(handler.GetType(),"_satelliteTextures");
            return source!=null&&source.GetValue(handler)==null;
        }

        private static void Sweep(Ownership owner,HashSet<object> used)
        {
            var expired=new List<object>();
            foreach(object texture in owner.Textures)if(!used.Contains(texture))expired.Add(texture);
            for(int i=0;i<expired.Count;i++)
            {Destroy(expired[i]);owner.Textures.Remove(expired[i]);}
        }

        private static bool Bindings(out List<Binding> bindings)
        {
            bindings=new List<Binding>();
            Type terrain=ReflectionUtil.FindType("UnityEngine.Terrain");
            PropertyInfo active=terrain==null?null:terrain.GetProperty("activeTerrains",BindingFlags.Public|BindingFlags.Static);
            if(active==null)return false;
            IEnumerable terrains;
            try{terrains=active.GetValue(null,null) as IEnumerable;}
            catch(Exception){return false;}
            if(terrains==null)return true;
            foreach(object item in terrains)
            {
                if(!GameBridge.Alive(item))continue;
                object material=GameBridge.Member(item,"materialTemplate");
                if(!GameBridge.Alive(material))continue;
                MethodInfo get=material.GetType().GetMethod("GetTexture",BindingFlags.Public|BindingFlags.Instance,
                    null,new[]{typeof(string)},null);
                if(get==null)return false;
                object texture;
                try{texture=get.Invoke(material,new object[]{TextureProperty});}
                catch(Exception){return false;}
                bindings.Add(new Binding{Texture=texture});
            }
            return true;
        }

        private static void Destroy(object texture)
        {
            UnityEngine.Object native=texture as UnityEngine.Object;
            if(native!=null)UnityEngine.Object.Destroy(native);
        }

        public static void RemoveAll()
        {
            _collecting=false;
            if(Handlers.Count!=0||!Completed.IsEmpty)InstallHooks(false);
            else RemoveHooks();
            Tick();
        }

        private static void RemoveHooks()
        {
            try{Harmony.UnpatchAll(HarmonyId);}
            catch(Exception error){ModPackLog.VerboseInfo("satellite texture unpatch: "+error.Message);}
            _cleanupHooks=false;
        }
    }
}
