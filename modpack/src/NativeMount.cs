using System;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Mounts our own panels into a live native menu instead of floating a second canvas
    /// on top of the game. The game keeps each menu's children in a private RectTransform
    /// called panelsParent; a control parented there inherits the native canvas order,
    /// scaler, raycaster and show/hide lifecycle. That is what "incremental UI extension"
    /// means here: we add a child to the game's own tree, we do not draw a parallel UI.
    ///
    /// Deliberately does NOT touch the game's _isChildPanelOpen state machine or call its
    /// private ShowChildPanel: our panel manages its own visibility, so the native settings
    /// window and our co-op window cannot fight over the same flag.
    ///
    /// A missing or retiring menu leaves the game in control of focus and ordering.
    /// </summary>
    public static class NativeMount
    {
        private const string PauseMenu = "UI.EscMenuCanvas";
        private const string TitleMenu = "UI.EscMenu.MenuCanvas";

        private static object _lastMenu;    // most recent live menu we saw
        private static string _lastType = "";

        /// <summary>True when the last attempted mount found a native parent.</summary>
        public static bool Mounted { get; private set; }
        internal static object CurrentMenu { get { return Resolve() ? _lastMenu : null; } }
        internal static bool PauseMenuVisible
        {
            get
            {
                object menu = CurrentMenu;
                object visible = GameBridge.Member(menu, "panelToShow");
                return menu != null && visible != null
                    && !Equals(GameBridge.Member(visible, "activeInHierarchy"), false);
            }
        }

        internal static bool MainMenuActive()
        {
            if (NetPatches.SceneSwitching()) return false;
            Type scenes = ReflectionUtil.FindType("ZenjectExtensions.Installers.ScenesManager");
            PropertyInfo main = scenes == null ? null : scenes.GetProperty("IsMainSceneActive",
                BindingFlags.Public | BindingFlags.Static);
            return main != null && Equals(main.GetValue(null, null), true);
        }

        // GameStarted=false also covers the Game scene while its map is generating.
        // Neither that interval nor the transition scene owns interactive Mod windows.
        internal static bool SceneReady()
        {
            return !NetPatches.SceneSwitching() && (ModPackRunner.GameStarted() || MainMenuActive());
        }

        public static string Diagnostics()
        {
            return "mount=" + (Mounted ? "native" : "waiting")
                   + " menu=" + (_lastType.Length == 0 ? "none" : _lastType);
        }

        public static void Reset()
        {
            _lastMenu = null;
            _lastType = "";
            Mounted = false;
        }

        /// <summary>
        /// Remember a menu that just woke. Called from every native Awake/ShowPanel hook so
        /// a later panel build can mount into a live object even if it is rebuilt per scene.
        /// </summary>
        public static void Remember(object menu)
        {
            if (!Alive(menu) || ReferenceEquals(menu, _lastMenu)) return;
            _lastMenu = menu;
            Mounted = false;
            _lastType = menu.GetType().FullName ?? "";
        }

        /// <summary>Find a live menu of the given type via Object.FindObjectsOfType(Type).</summary>
        public static object FindLive(string typeName)
        {
            Type t = ReflectionUtil.FindType(typeName);
            if (t == null) return null;
            try
            {
                Type objType = ReflectionUtil.FindType("UnityEngine.Object");
                MethodInfo find = objType == null ? null : objType.GetMethod(
                    "FindObjectsOfType", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(Type) }, null);
                Array found = find == null ? null : find.Invoke(null, new object[] { t }) as Array;
                if (found != null)
                    foreach (object menu in found) if (Alive(menu)) return menu;
                return null;
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// During a scene switch the outgoing menu can still compare alive. Never parent
        /// progress or management windows to a menu from the opposite scene.
        /// </summary>
        public static bool Resolve()
        {
            if (NetPatches.SceneSwitching()) return false;
            string expected = ModPackRunner.GameStarted() ? PauseMenu : TitleMenu;
            if (Alive(_lastMenu) && (_lastType == expected || _lastType != TitleMenu && _lastType != PauseMenu))
                return true;
            Reset();
            Remember(FindLive(expected));
            return _lastMenu != null;
        }

        private static object ParentOf(object menu)
        {
            for (Type type = menu.GetType(); type != null; type = type.BaseType)
            {
                FieldInfo field = GameBridge.Field(type, "panelsParent");
                if (field == null) continue;
                object parent = field.GetValue(menu);
                if (Alive(parent)) return parent;
                break;
            }
            // The menu column is a sibling of the game's other windows. Keep its
            // canvas even if the serialized panelsParent reference is missing.
            object column = GameBridge.Member(menu, "menuPanel");
            if (!Alive(column)) return null;
            return GameBridge.Member(GameBridge.Member(column, "transform") ?? column, "parent");
        }

        /// <summary>
        /// Parent our root under the native panelsParent. worldPositionStays=false keeps the
        /// root's local rect, so our existing Rect()/anchoredPosition coordinates still apply.
        /// Returns false when there is no live native parent.
        /// </summary>
        public static bool Mount(object rootTransform, MethodInfo setParent)
        {
            return Mount(rootTransform, setParent, out _);
        }

        internal static bool Mount(object rootTransform, MethodInfo setParent, out object owner)
        {
            owner = null;
            Mounted = false;
            if (rootTransform == null || setParent == null) return false;
            if (!Resolve()) return false;
            try
            {
                object parent = ParentOf(_lastMenu);
                if (!Alive(parent)) return false;
                // worldPositionStays=false: keep our local rect, so every existing Rect()
                // coordinate keeps meaning. The native canvas supplies scaling/raycasting.
                setParent.Invoke(rootTransform, new object[] { parent, false });
                // The menu's own button column is also a child of panelsParent. Draw our
                // panel after it so the native list cannot cover the co-op controls.
                MethodInfo last = rootTransform.GetType().GetMethod("SetAsLastSibling");
                if (last != null) last.Invoke(rootTransform, null);
                owner = _lastMenu;
                Mounted = true;
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native mount failed: " + e.Message);
                return false;
            }
        }

        internal static bool MountUnder(object rootTransform, MethodInfo setParent, object parent, object owner,
                                        out object mountedOwner)
        {
            mountedOwner = null;
            Mounted = false;
            if (!Alive(rootTransform) || setParent == null || !Alive(parent)) return false;
            try
            {
                setParent.Invoke(rootTransform, new object[] { parent, false });
                MethodInfo last = rootTransform.GetType().GetMethod("SetAsLastSibling");
                if (last != null) last.Invoke(rootTransform, null);
                mountedOwner = owner ?? parent;
                Mounted = true;
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native child mount failed: " + e.Message);
                return false;
            }
        }

        /// <summary>Engine truth test: a destroyed UnityEngine.Object is C# non-null but false.
        /// Exposed so panels can detect a root destroyed by a scene change.</summary>
        public static bool Alive(object o)
        {
            return GameBridge.Alive(o);
        }
    }
}
