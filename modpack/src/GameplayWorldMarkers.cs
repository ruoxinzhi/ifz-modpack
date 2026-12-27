using System;
using System.Collections.Generic;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Lightweight, collision-free map markers for active gameplay actions.</summary>
    internal static class GameplayWorldMarkers
    {
        internal sealed class Marker
        {
            public string Key;
            public byte Kind;
            public Vector3 Position;
            public float Remaining;
            internal GameObject Root;
            internal readonly List<GameObject> Parts = new List<GameObject>();
        }

        private sealed class Part
        {
            internal PrimitiveType Shape;
            internal string Material;
            internal Vector3 Offset, Scale;
            internal Part(PrimitiveType shape, string material, Vector3 offset, Vector3 scale)
            { Shape = shape; Material = material; Offset = offset; Scale = scale; }
        }

        private static readonly Dictionary<string, Marker> Markers =
            new Dictionary<string, Marker>(StringComparer.Ordinal);
        private static readonly HashSet<string> Seen = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Material> Materials =
            new Dictionary<string, Material>(StringComparer.Ordinal);
        private const int MaximumMarkers = GameplayPresentation.MaxWorldMarkers;

        internal static List<Marker> Current
        {
            get { return new List<Marker>(Markers.Values); }
        }

        internal static void Sync(IList<GameplayPresentation.WorldMarker> requested)
        {
            Seen.Clear();
            GameplayPresentation.WorldMarker decoy = null;
            if (requested != null)
                for (int i = 0; i < requested.Count; i++)
                {
                    GameplayPresentation.WorldMarker spec = requested[i];
                    if (spec == null || string.IsNullOrEmpty(spec.Key) || !Finite(spec.Position)) continue;
                    if (spec.Kind == GameplayPresentation.DecoyMarker) decoy = spec;
                    Marker marker;
                    if (!Markers.ContainsKey(spec.Key) && Markers.Count >= MaximumMarkers) continue;
                    Seen.Add(spec.Key);
                    if (!Markers.TryGetValue(spec.Key, out marker))
                    {
                        marker = Create(spec);
                        if (marker == null) continue;
                        Markers.Add(spec.Key, marker);
                    }
                    marker.Kind = spec.Kind;
                    marker.Position = spec.Position;
                    marker.Remaining = spec.Remaining;
                    if (marker.Root != null)
                    {
                        marker.Root.name = "IFZ.ModPack.Marker." + marker.Kind;
                        marker.Root.transform.position = spec.Position;
                    }
                }

            // The HUD must survive a missing primitive, shader, or world-space model.
            DecoyMapHud.Sync(decoy);

            var retired = new List<string>();
            foreach (KeyValuePair<string, Marker> item in Markers)
                if (!Seen.Contains(item.Key)) retired.Add(item.Key);
            for (int i = 0; i < retired.Count; i++)
            {
                Destroy(Markers[retired[i]]);
                Markers.Remove(retired[i]);
            }
        }

        private static Marker Create(GameplayPresentation.WorldMarker spec)
        {
            try
            {
                var marker = new Marker
                {
                    Key = spec.Key,
                    Kind = spec.Kind,
                    Position = spec.Position,
                    Remaining = spec.Remaining,
                    Root = new GameObject("IFZ.ModPack.Marker." + spec.Kind)
                };
                List<Part> parts = Parts(spec.Kind);
                for (int i = 0; i < parts.Count; i++)
                {
                    Part part = parts[i];
                    GameObject visual = GameObject.CreatePrimitive(part.Shape);
                    if (visual == null) continue;
                    visual.name = "IFZ.ModPack.MarkerPart." + part.Material;
                    visual.transform.SetParent(marker.Root.transform, false);
                    visual.transform.localPosition = part.Offset;
                    visual.transform.localScale = part.Scale;
                    Collider collider = visual.GetComponent<Collider>();
                    if (collider != null) collider.enabled = false;
                    Renderer renderer = visual.GetComponent<Renderer>();
                    Material material = GetMaterial(part.Material);
                    if (renderer != null && material != null) renderer.sharedMaterial = material;
                    marker.Parts.Add(visual);
                }
                if (marker.Parts.Count == 0)
                {
                    Destroy(marker);
                    return null;
                }
                marker.Root.transform.position = spec.Position;
                return marker;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("world marker create: " + ModPackLog.Detail(e));
                return null;
            }
        }

        private static List<Part> Parts(byte kind)
        {
            if (kind == GameplayPresentation.MineMarker)
                return new List<Part>
                {
                    new Part(PrimitiveType.Cylinder, "dark", new Vector3(0f, .16f, 0f), new Vector3(2f, .16f, 2f)),
                    new Part(PrimitiveType.Cylinder, "orange", new Vector3(0f, .39f, 0f), new Vector3(1.32f, .16f, 1.32f)),
                    new Part(PrimitiveType.Sphere, "amber", new Vector3(0f, .68f, 0f), new Vector3(.58f, .42f, .58f)),
                    new Part(PrimitiveType.Sphere, "amber", new Vector3(.9f, .42f, 0f), new Vector3(.2f, .2f, .2f)),
                    new Part(PrimitiveType.Sphere, "amber", new Vector3(-.9f, .42f, 0f), new Vector3(.2f, .2f, .2f)),
                    new Part(PrimitiveType.Sphere, "amber", new Vector3(0f, .42f, .9f), new Vector3(.2f, .2f, .2f)),
                    new Part(PrimitiveType.Sphere, "amber", new Vector3(0f, .42f, -.9f), new Vector3(.2f, .2f, .2f))
                };
            if (kind == GameplayPresentation.DecoyMarker)
                return new List<Part>
                {
                    new Part(PrimitiveType.Cylinder, "dark", new Vector3(0f, .18f, 0f), new Vector3(1.6f, .18f, 1.6f)),
                    new Part(PrimitiveType.Cylinder, "cyan", new Vector3(0f, 2.15f, 0f), new Vector3(.2f, 2f, .2f)),
                    new Part(PrimitiveType.Cylinder, "orange", new Vector3(0f, .85f, 0f), new Vector3(.95f, .12f, .95f)),
                    new Part(PrimitiveType.Cylinder, "orange", new Vector3(0f, 3.35f, 0f), new Vector3(.95f, .12f, .95f)),
                    new Part(PrimitiveType.Cylinder, "cyan", new Vector3(.7f, 2f, 0f), new Vector3(.1f, 1.8f, .1f)),
                    new Part(PrimitiveType.Cylinder, "cyan", new Vector3(-.7f, 2f, 0f), new Vector3(.1f, 1.8f, .1f)),
                    new Part(PrimitiveType.Sphere, "amber", new Vector3(0f, 4.05f, 0f), new Vector3(.68f, .68f, .68f)),
                    new Part(PrimitiveType.Sphere, "cyan", new Vector3(0f, 4.65f, 0f), new Vector3(.28f, .28f, .28f))
                };
            if (kind == GameplayPresentation.MineDeploymentMarker)
                return new List<Part>
                {
                    new Part(PrimitiveType.Cylinder, "blue", new Vector3(0f, .13f, 0f), new Vector3(.95f, .13f, .95f)),
                    new Part(PrimitiveType.Cylinder, "cyan", new Vector3(0f, 1.75f, 0f), new Vector3(.18f, 1.65f, .18f)),
                    new Part(PrimitiveType.Sphere, "blue", new Vector3(0f, 3.35f, 0f), new Vector3(.48f, .48f, .48f))
                };
            return new List<Part>
            {
                new Part(PrimitiveType.Cylinder, "blue", new Vector3(0f, .13f, 0f), new Vector3(1.05f, .13f, 1.05f)),
                new Part(PrimitiveType.Cylinder, "cyan", new Vector3(0f, 1.8f, 0f), new Vector3(.18f, 1.7f, .18f)),
                new Part(PrimitiveType.Sphere, "cyan", new Vector3(0f, 3.45f, 0f), new Vector3(.58f, .58f, .58f))
            };
        }

        private static Material GetMaterial(string key)
        {
            Material material;
            if (Materials.TryGetValue(key, out material) && GameBridge.Alive(material)) return material;
            Shader shader = Shader.Find("Unlit/Color") ?? Shader.Find("Sprites/Default") ?? Shader.Find("Standard");
            if (shader == null) return null;
            material = new Material(shader);
            switch (key)
            {
                case "dark": material.color = new Color(.075f, .09f, .1f, 1f); break;
                case "orange": material.color = new Color(.95f, .24f, .055f, 1f); break;
                case "amber": material.color = new Color(1f, .76f, .12f, 1f); break;
                case "cyan": material.color = new Color(.08f, .78f, .91f, 1f); break;
                default: material.color = new Color(.16f, .5f, .98f, 1f); break;
            }
            Materials[key] = material;
            return material;
        }

        private static void Destroy(Marker marker)
        {
            if (marker == null) return;
            for (int i = 0; i < marker.Parts.Count; i++)
                if (marker.Parts[i] != null) UnityEngine.Object.Destroy(marker.Parts[i]);
            marker.Parts.Clear();
            if (marker.Root != null) UnityEngine.Object.Destroy(marker.Root);
            marker.Root = null;
        }

        internal static void Reset()
        {
            DecoyMapHud.Sync(null);
            foreach (Marker marker in Markers.Values) Destroy(marker);
            Markers.Clear();
            Seen.Clear();
            foreach (Material material in Materials.Values)
                if (material != null) UnityEngine.Object.Destroy(material);
            Materials.Clear();
        }

        private static bool Finite(Vector3 value)
        { return Finite(value.x) && Finite(value.y) && Finite(value.z); }
        private static bool Finite(float value)
        { return !float.IsNaN(value) && !float.IsInfinity(value); }
    }
}
