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
    /// Reflection-only (offline host has no uGUI types). Returns false when no live menu or
    /// no panelsParent exists; callers keep their self-owned canvas in that case.
    /// </summary>
    public static class NativeMount
    {
        private static readonly string[] MenuTypes =
        {
            "UI.EscMenuCanvas",          // in-game pause menu
            "UI.EscMenu.MenuCanvas"      // main menu
        };

        private static object _lastMenu;    // most recent live menu we saw
        private static FieldInfo _lastParent;
        private static string _lastType = "";

        /// <summary>True when the last attempted mount found a native parent.</summary>
        public static bool Mounted { get; private set; }
        internal static object CurrentMenu { get { return Resolve() ? _lastMenu : null; } }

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
            return "mount=" + (Mounted ? "native" : "own-canvas")
                   + " menu=" + (_lastType.Length == 0 ? "none" : _lastType);
        }

        public static void Reset()
        {
            _lastMenu = null;
            _lastParent = null;
            _lastType = "";
            Mounted = false;
        }

        /// <summary>
        /// Remember a menu that just woke. Called from every native Awake/ShowPanel hook so
        /// a later panel build can mount into a live object even if it is rebuilt per scene.
        /// </summary>
        public static void Remember(object menu)
        {
            if (menu == null) return;
            _lastMenu = menu;
            _lastParent = null;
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
                if (found == null || found.Length == 0) return null;
                return found.GetValue(0);
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Locate a live native menu (remembered one first, then a scene scan) and cache a
        /// Reflector for its panelsParent field. Works for both pause and main menus.
        /// </summary>
        public static bool Resolve()
        {
            object menu = Alive(_lastMenu) ? _lastMenu : null;
            string typeName = "";
            if (menu != null) typeName = _lastType;
            else
            {
                for (int i = 0; i < MenuTypes.Length; i++)
                {
                    menu = FindLive(MenuTypes[i]);
                    if (menu != null) { typeName = MenuTypes[i]; break; }
                }
            }
            if (menu == null) return false;

            Type mt = menu.GetType();
            FieldInfo parentField = mt.GetField("panelsParent",
                BindingFlags.NonPublic | BindingFlags.Instance);
            // panelsParent is declared on the menu class itself in both builds. Walk up
            // the hierarchy once in case a future game version moves it to a base class.
            Type walk = mt.BaseType;
            while (parentField == null && walk != null)
            {
                parentField = walk.GetField("panelsParent",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                walk = walk.BaseType;
            }
            if (parentField == null) return false;

            _lastMenu = menu;
            _lastType = typeName;
            _lastParent = parentField;
            return true;
        }

        /// <summary>
        /// Parent our root under the native panelsParent. worldPositionStays=false keeps the
        /// root's local rect, so our existing Rect()/anchoredPosition coordinates still apply.
        /// Returns false when no native parent is available (caller keeps its own canvas).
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
                object parent = _lastParent.GetValue(_lastMenu);
                if (parent == null || !Alive(parent)) return false;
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

        /// <summary>Engine truth test: a destroyed UnityEngine.Object is C# non-null but false.
        /// Exposed so panels can detect a root destroyed by a scene change.</summary>
        public static bool Alive(object o)
        {
            if (o == null) return false;
            try
            {
                Type objType = ReflectionUtil.FindType("UnityEngine.Object");
                if (objType == null || !objType.IsInstanceOfType(o)) return true;
                MethodInfo op = objType.GetMethod("op_Implicit",
                    BindingFlags.Public | BindingFlags.Static, null, new[] { objType }, null);
                if (op == null || op.ReturnType != typeof(bool)) return true;
                return (bool)op.Invoke(null, new object[] { o });
            }
            catch (Exception) { return false; }
        }
    }
}
