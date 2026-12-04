using System.Collections.Generic;
using Portals;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

/// <summary>
/// Seamless baked lighting through static portals.
///
/// Tools/Portals/Bake Portal Lighting:
///  1. Normal bake of the open scene.
///  2. For every end P of every static portal pair (partner S), a small temporary bake of what P's surroundings look
///     like *with the portal working*: the real geometry and lights around P, except the "tunnel" behind P's opening
///     (the volume behind the plane, inside the opening's outline), which is replaced by S's content from inside S's
///     own tunnel, moved through the portal. Plus P's sun and sky. So light, bounce and AO across the opening behave
///     as the player sees it, while everything outside the opening (shadows of nearby objects, the sky) stays real.
///  3. P's surfaces that run through its opening (floor/walls/ceiling of a passage) get those values: fully up to Core
///     metres in front of the plane, fading to the normal bake by Fade. The same change is carried, fading, into the
///     space behind the plane (a one-sided portal is see-through from the back).
///  4. Temporary scenes and lightmaps are deleted.
/// Limitation: partner lights outside the partner's tunnel don't shine through (corridor lamps do).
/// Lightmaps are edited in their source EXR files (see PortalLightmapStitch.ExrImage).
/// </summary>
public static class PortalJoinedBake
{
    const float Region = 12f;        // real surroundings / tunnel depth taken into each end's bake
    const float MergeMargin = 0.5f;  // texels within the opening's outline (+ this) get the new values
    const float Core = 3f;           // new values used fully up to here (in front of the plane)
    const float Fade = 6f;           // ...blended back to the normal bake by here (both sides of the plane)
    const float Eps = 0.005f;        // tunnel starts this far behind / in front of the plane
    const string TempFolder = "Assets/__PortalJoinedBake";

    [MenuItem("Tools/Portals/Bake Portal Lighting")]
    static void BakeMenu()
    {
        if (Lightmapping.isRunning) { Debug.LogWarning("[PortalJoined] A bake is already running."); return; }
        Scene main = SceneManager.GetActiveScene();
        if (string.IsNullOrEmpty(main.path)) { Debug.LogError("[PortalJoined] Save the scene first."); return; }
        if (!EditorSceneManager.SaveScene(main)) { Debug.LogError("[PortalJoined] Couldn't save the scene."); return; }
        Debug.Log("[PortalJoined] 1/3 normal bake running in the background.");
        s_MainPath = main.path;
        s_Done = false;
        Lightmapping.bakeCompleted += OnMainBakeCompleted;
        LayerIsolatedBake.SilenceLights(); // layer-only lights (culling mask without Default) stay out of the main bake
        if (!Lightmapping.BakeAsync())
        {
            Lightmapping.bakeCompleted -= OnMainBakeCompleted;
            LayerIsolatedBake.RestoreLights();
            Debug.LogError("[PortalJoined] Couldn't start the bake.");
        }
    }

    [MenuItem("Tools/Portals/Bake Portal Lighting (portal pass only)")]
    static void PortalPassMenu()
    {
        Scene main = SceneManager.GetActiveScene();
        if (!EditorSceneManager.SaveScene(main)) { Debug.LogError("[PortalJoined] Couldn't save the scene."); return; }
        s_MainPath = main.path;
        RunPortalPass();
        LayerIsolatedBake.Run(s_MainPath);
        UseAstcLightmaps();
    }

    /// <summary>
    /// On Android (Quest) Unity compresses lightmaps to ETC2 even at High Quality, which bands and blocks smooth
    /// light. ASTC 4x4 is the same size (8 bits per pixel) and far cleaner, and Quest supports it, so every lightmap
    /// gets that Android override once the bake is done.
    /// </summary>
    public static void UseAstcLightmaps()
    {
        int n = 0;
        foreach (var lm in LightmapSettings.lightmaps)
            foreach (Texture t in new Texture[] { lm.lightmapColor, lm.lightmapDir })
            {
                if (t == null) continue;
                if (!(AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(t)) is TextureImporter imp)) continue;
                var android = imp.GetPlatformTextureSettings("Android");
                if (android.overridden && android.format == TextureImporterFormat.ASTC_4x4) continue;
                android.overridden = true;
                android.format = TextureImporterFormat.ASTC_4x4;
                android.maxTextureSize = imp.maxTextureSize;
                imp.SetPlatformTextureSettings(android);
                imp.SaveAndReimport();
                n++;
            }
        if (n > 0) Debug.Log($"[PortalJoined] {n} lightmap(s) set to ASTC 4x4 on Android.");
    }

    static string s_MainPath;
    static bool s_Done;

    static void OnMainBakeCompleted()
    {
        Lightmapping.bakeCompleted -= OnMainBakeCompleted;
        LayerIsolatedBake.RestoreLights();
        if (s_Done) return;
        s_Done = true;
        EditorApplication.delayCall += () => EditorApplication.delayCall += () =>
        {
            RunPortalPass();
            LayerIsolatedBake.Run(s_MainPath); // areas lit only by their own layer-masked lights
            UseAstcLightmaps();
        };
    }

    // ---------------------------------------------------------------------------------------------

    class Piece
    {
        public bool real;            // P's own geometry (its texels get the new values); false = partner tunnel content
        public string name, sourcePath;
        public Mesh mesh;            // clipped copy, vertices already in place, same lightmap UVs as the source
        public Material[] materials;
        public float scaleInLightmap;
        public ShadowCastingMode castShadows;
        public LightmapParameters parameters;
        public MeshRenderer temp;
        public int tempLightmap = -1;
        public Vector4 tempScaleOffset;
    }

    struct LightCopy
    {
        public LightType type;
        public Vector3 position;
        public Quaternion rotation;
        public Vector2 areaSize;
        public float intensity, range, spotAngle, innerSpotAngle, bounce, shadowRadius, shadowAngle;
        public Color color;
        public bool useTemp;
        public float temperature;
        public LightShadows shadows;
    }

    /// <summary>Everything needed to bake and merge one portal end.</summary>
    class End
    {
        public string portalPath;
        public Vector2 size;
        public Matrix4x4 worldToLocal;
        public readonly List<Piece> pieces = new List<Piece>();
        public readonly List<LightCopy> lights = new List<LightCopy>();
        public readonly Dictionary<int, PortalLightmapStitch.ExrImage> images = new Dictionary<int, PortalLightmapStitch.ExrImage>();
    }

    static void RunPortalPass()
    {
        var ends = new List<End>();
        var seen = new HashSet<Portal>();
        foreach (var p in Object.FindObjectsByType<Portal>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if (!p.IsLinked || !(p.isStatic || p.partner.isStatic) || !seen.Add(p)) continue;
            var e = new End { portalPath = PathOf(p.transform), size = p.size, worldToLocal = p.transform.worldToLocalMatrix };
            Gather(p, e);
            if (e.pieces.Exists(x => x.real)) ends.Add(e);
        }
        if (ends.Count == 0) { Debug.LogWarning("[PortalJoined] No static portals with lightmap-static geometry around them."); return; }

        var settings = Lightmapping.lightingSettings;
        var env = CaptureEnvironment();
        string mainPath = s_MainPath ?? SceneManager.GetActiveScene().path;
        Debug.Log($"[PortalJoined] 2/3 portal bakes: {ends.Count} portal ends.");

        try
        {
            if (AssetDatabase.IsValidFolder(TempFolder)) AssetDatabase.DeleteAsset(TempFolder);
            AssetDatabase.CreateFolder("Assets", "__PortalJoinedBake");
            // The pieces must be real assets: switching scenes unloads unreferenced in-memory meshes.
            Mesh first = null;
            foreach (var e in ends)
            foreach (var pc in e.pieces)
            {
                if (first == null) { first = pc.mesh; AssetDatabase.CreateAsset(first, TempFolder + "/Pieces.asset"); }
                else AssetDatabase.AddObjectToAsset(pc.mesh, first);
            }
            AssetDatabase.SaveAssets();

            for (int i = 0; i < ends.Count; i++)
            {
                End e = ends[i];
                Scene temp = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                if (settings != null) Lightmapping.SetLightingSettingsForScene(temp, settings);
                ApplyEnvironment(env);
                foreach (var pc in e.pieces)
                {
                    var go = new GameObject((pc.real ? "Real_" : "Tunnel_") + pc.name);
                    go.AddComponent<MeshFilter>().sharedMesh = pc.mesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    mr.sharedMaterials = pc.materials;
                    mr.shadowCastingMode = pc.castShadows;
                    mr.receiveGI = ReceiveGI.Lightmaps;
                    var so = new SerializedObject(mr);
                    so.FindProperty("m_ScaleInLightmap").floatValue = pc.scaleInLightmap;
                    so.FindProperty("m_LightmapParameters").objectReferenceValue = pc.parameters;
                    so.ApplyModifiedPropertiesWithoutUndo();
                    GameObjectUtility.SetStaticEditorFlags(go, StaticEditorFlags.ContributeGI);
                    pc.temp = mr;
                }
                foreach (var lc in e.lights) MakeLight(lc);
                EditorSceneManager.SaveScene(temp, $"{TempFolder}/End{i}.unity");
                if (settings != null && Lightmapping.lightingSettings != settings) Lightmapping.lightingSettings = settings;
                if (settings != null && Lightmapping.lightingSettings != settings)
                {
                    Debug.LogError("[PortalJoined] couldn't apply the scene's lighting settings to the portal bake; stopping.");
                    return;
                }

                // No APV here: the temporary scene has no probe volume and APV would ask to add one every time.
                // URP sets this flag again on its next render, so the real scene's APV is untouched.
                var prv = ProbeReferenceVolume.instance;
                prv.SetEnableStateFromSRP(false);
                bool baked;
                try { baked = Lightmapping.Bake(); }
                finally { prv.SetEnableStateFromSRP(true); }
                if (!baked) { Debug.LogError("[PortalJoined] Portal bake failed or was cancelled."); return; }

                var maps = LightmapSettings.lightmaps;
                foreach (var pc in e.pieces)
                {
                    if (!pc.real || !pc.temp) continue;
                    pc.tempLightmap = pc.temp.lightmapIndex;
                    pc.tempScaleOffset = pc.temp.lightmapScaleOffset;
                    int li = pc.tempLightmap;
                    if (li >= 0 && li < maps.Length && !e.images.ContainsKey(li))
                        e.images[li] = PortalLightmapStitch.ExrImage.Load(AssetDatabase.GetAssetPath(maps[li].lightmapColor));
                }
                Debug.Log($"[PortalJoined] bake {i + 1}/{ends.Count} done ({e.portalPath}: {e.pieces.Count} pieces, {e.lights.Count} lights).");
            }
        }
        finally
        {
            EditorSceneManager.OpenScene(mainPath, OpenSceneMode.Single);
        }

        string msg = Merge(ends);
        AssetDatabase.DeleteAsset(TempFolder);
        Debug.Log("[PortalJoined] 3/3 " + msg);
    }

    // ---------------------------------------------------------------------------------------------
    // Gathering one end's scene
    // ---------------------------------------------------------------------------------------------

    static void Gather(Portal p, End e)
    {
        Portal s = p.partner;
        Matrix4x4 sToP = s.PortalToPartner; // partner world -> this end's world (through the doorway)
        int maskLayer = LayerMask.NameToLayer(Portal.MaskLayerName);

        foreach (var r in Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if (!r.enabled || r.gameObject.layer == maskLayer) continue;
            if (!GameObjectUtility.GetStaticEditorFlags(r.gameObject).HasFlag(StaticEditorFlags.ContributeGI)) continue;
            var mf = r.GetComponent<MeshFilter>();
            if (!mf || !mf.sharedMesh) continue;
            var so = new SerializedObject(r);
            float scale = so.FindProperty("m_ScaleInLightmap").floatValue;
            var parms = so.FindProperty("m_LightmapParameters").objectReferenceValue as LightmapParameters;

            // this end's real surroundings, minus the tunnel behind its opening
            if (r.bounds.Intersects(LocalBox(p.transform, new Vector3(-Region, -Region, -Region), new Vector3(Region, Region, Region))))
            {
                Mesh m = Clip(mf.sharedMesh, r.transform.localToWorldMatrix, p, Matrix4x4.identity, real: true);
                if (m != null)
                {
                    // Unity sizes a lightmap chart by surface area, but the piece keeps the whole object's lightmap UV
                    // layout with only part of its area: scale it up so it gets the same texels per metre (otherwise
                    // thin AO bands like wall/ceiling corners blur away).
                    float full = WorldArea(mf.sharedMesh, r.transform.localToWorldMatrix), part = WorldArea(m, Matrix4x4.identity);
                    float fix = part > 1e-6f ? Mathf.Sqrt(full / part) : 1f;
                    e.pieces.Add(NewPiece(r, m, true, scale * fix, parms));
                }
            }
            // the partner's content inside its own tunnel, moved behind this end's opening
            Vector2 h = s.size * 0.5f;
            if (r.bounds.Intersects(LocalBox(s.transform, new Vector3(-h.x, -h.y, 0f), new Vector3(h.x, h.y, Region))))
            {
                Mesh m = Clip(mf.sharedMesh, r.transform.localToWorldMatrix, s, sToP, real: false);
                if (m != null) e.pieces.Add(NewPiece(r, m, false, scale, parms));
            }
        }

        foreach (var l in Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if (!l.enabled || l.intensity <= 0f || l.lightmapBakeType == LightmapBakeType.Realtime) continue;
            if ((l.cullingMask & 1) == 0) continue; // layer-only light (e.g. an area sun), baked by LayerIsolatedBake
            var lc = Copy(l);
            if (l.type == LightType.Directional) { e.lights.Add(lc); continue; } // this end's own sun
            // real light around this end, unless it is inside the tunnel behind the opening
            if (KeepReal(p, ref lc)) e.lights.Add(lc);
            // partner light inside the partner's tunnel, moved through
            lc = Copy(l);
            if (KeepTunnel(s, ref lc))
            {
                lc.position = sToP.MultiplyPoint3x4(lc.position);
                lc.rotation = sToP.rotation * lc.rotation;
                e.lights.Add(lc);
            }
        }
    }

    static Piece NewPiece(Renderer r, Mesh m, bool real, float scale, LightmapParameters parms) => new Piece
    {
        real = real, name = r.name, sourcePath = PathOf(r.transform), mesh = m, materials = r.sharedMaterials,
        scaleInLightmap = scale, castShadows = r.shadowCastingMode, parameters = parms,
    };

    static LightCopy Copy(Light l) => new LightCopy
    {
        type = l.type, position = l.transform.position, rotation = l.transform.rotation, areaSize = l.areaSize, intensity = l.intensity,
        range = l.range, spotAngle = l.spotAngle, innerSpotAngle = l.innerSpotAngle, bounce = l.bounceIntensity,
        shadowRadius = l.shadowRadius, shadowAngle = l.shadowAngle, color = l.color, useTemp = l.useColorTemperature,
        temperature = l.colorTemperature, shadows = l.shadows,
    };

    static bool InTube(Portal p, Vector3 local, float pad) =>
        Mathf.Abs(local.x) <= p.size.x * 0.5f + pad && Mathf.Abs(local.y) <= p.size.y * 0.5f + pad;

    /// <summary>A real light near p, dropped if it sits inside the tunnel behind p (trimmed if it straddles the plane).</summary>
    static bool KeepReal(Portal p, ref LightCopy lc)
    {
        Vector3 local = p.transform.InverseTransformPoint(lc.position);
        float reach = Region + lc.range;
        if (Mathf.Abs(local.x) > reach || Mathf.Abs(local.y) > reach || Mathf.Abs(local.z) > reach) return false;
        if (!InTube(p, local, 0f)) return true;
        if (lc.type == LightType.Rectangle) return TrimRectToFront(p.transform, ref lc);
        return local.z >= 0f;
    }

    /// <summary>A partner light inside the partner's tunnel (in front of it), trimmed if it straddles the plane.</summary>
    static bool KeepTunnel(Portal s, ref LightCopy lc)
    {
        Vector3 local = s.transform.InverseTransformPoint(lc.position);
        if (!InTube(s, local, 0f) || local.z > Region) return false;
        if (lc.type == LightType.Rectangle) return TrimRectToFront(s.transform, ref lc);
        return local.z > 0f;
    }

    /// <summary>World AABB of a box given in a transform's local space.</summary>
    static Bounds LocalBox(Transform t, Vector3 min, Vector3 max)
    {
        var b = new Bounds(t.TransformPoint((min + max) * 0.5f), Vector3.zero);
        for (int i = 0; i < 8; i++)
            b.Encapsulate(t.TransformPoint(new Vector3((i & 1) == 0 ? min.x : max.x, (i & 2) == 0 ? min.y : max.y, (i & 4) == 0 ? min.z : max.z)));
        b.Expand(0.1f);
        return b;
    }

    static float WorldArea(Mesh m, Matrix4x4 toWorld)
    {
        Vector3[] v = m.vertices;
        int[] t = m.triangles;
        float a = 0f;
        for (int i = 0; i < t.Length; i += 3)
        {
            Vector3 p0 = toWorld.MultiplyPoint3x4(v[t[i]]), p1 = toWorld.MultiplyPoint3x4(v[t[i + 1]]), p2 = toWorld.MultiplyPoint3x4(v[t[i + 2]]);
            a += 0.5f * Vector3.Cross(p1 - p0, p2 - p0).magnitude;
        }
        return a;
    }

    /// <summary>A rectangle area light that straddles the portal plane keeps only the part in front of it.</summary>
    static bool TrimRectToFront(Transform pt, ref LightCopy lc)
    {
        Vector3 f = pt.forward;
        Vector3 c = lc.position;
        Vector3 ex = lc.rotation * Vector3.right, ey = lc.rotation * Vector3.up;
        float zc = Vector3.Dot(c - pt.position, f);
        float hx = lc.areaSize.x * 0.5f, hy = lc.areaSize.y * 0.5f;
        float dx = Vector3.Dot(ex, f) * hx, dy = Vector3.Dot(ey, f) * hy;
        float zmin = zc - Mathf.Abs(dx) - Mathf.Abs(dy), zmax = zc + Mathf.Abs(dx) + Mathf.Abs(dy);
        if (zmax <= 0f) return false;
        if (zmin >= 0f) return true;
        bool alongX = Mathf.Abs(Vector3.Dot(ex, f)) >= Mathf.Abs(Vector3.Dot(ey, f));
        Vector3 axis = alongX ? ex : ey;
        float half = alongX ? hx : hy;
        float slope = Vector3.Dot(axis, f);
        if (Mathf.Abs(slope) < 1e-4f) return zc > 0f;
        float tCut = -zc / slope;
        float t0 = slope > 0 ? Mathf.Max(-half, tCut) : -half;
        float t1 = slope > 0 ? half : Mathf.Min(half, tCut);
        if (t1 - t0 < 0.01f) return false;
        lc.position = c + axis * ((t0 + t1) * 0.5f);
        if (alongX) lc.areaSize.x = t1 - t0; else lc.areaSize.y = t1 - t0;
        return true;
    }

    // ---------------------------------------------------------------------------------------------
    // Mesh clipping (Sutherland-Hodgman per triangle, in the portal's local space)
    // ---------------------------------------------------------------------------------------------

    struct V
    {
        public Vector3 obj, n, l; // object-space position, object-space normal, portal-local position
        public Vector2 a, b;      // uv0, lightmap uv
        public static V Lerp(V p, V q, float t) => new V
        {
            obj = Vector3.Lerp(p.obj, q.obj, t), n = Vector3.Lerp(p.n, q.n, t), l = Vector3.Lerp(p.l, q.l, t),
            a = Vector2.Lerp(p.a, q.a, t), b = Vector2.Lerp(p.b, q.b, t),
        };
    }

    /// <summary>Keeps the part of poly where dot(plane.xyz, l) + plane.w >= 0.</summary>
    static List<V> ClipPoly(List<V> poly, Vector4 plane)
    {
        var o = new List<V>(poly.Count + 2);
        for (int k = 0; k < poly.Count; k++)
        {
            V cur = poly[k], nxt = poly[(k + 1) % poly.Count];
            float dc = plane.x * cur.l.x + plane.y * cur.l.y + plane.z * cur.l.z + plane.w;
            float dn = plane.x * nxt.l.x + plane.y * nxt.l.y + plane.z * nxt.l.z + plane.w;
            if (dc >= 0f) o.Add(cur);
            if ((dc >= 0f) != (dn >= 0f)) o.Add(V.Lerp(cur, nxt, dc / (dc - dn)));
        }
        return o;
    }

    /// <summary>
    /// real: this end's surroundings within Region, without the tunnel behind the opening (z &lt; Eps inside the
    /// outline). Otherwise: only the tunnel in front of the (partner) portal (z &gt;= Eps inside the outline, z &lt;= Region),
    /// moved by `place`. Vertices are written in world space (after `place`); lightmap UVs are kept.
    /// </summary>
    static Mesh Clip(Mesh src, Matrix4x4 toWorld, Portal p, Matrix4x4 place, bool real)
    {
        Vector3[] v = src.vertices;
        Vector3[] n = src.normals;
        Vector2[] uv0 = src.uv, uv1 = src.uv2;
        bool hasN = n != null && n.Length == v.Length, has0 = uv0 != null && uv0.Length == v.Length, has1 = uv1 != null && uv1.Length == v.Length;
        Matrix4x4 toLocal = p.transform.worldToLocalMatrix * toWorld;
        Matrix4x4 vMat = place * toWorld, nMat = vMat.inverse.transpose;
        float hx = p.size.x * 0.5f, hy = p.size.y * 0.5f;

        var outV = new List<Vector3>();
        var outN = new List<Vector3>();
        var out0 = new List<Vector2>();
        var out1 = new List<Vector2>();
        var subs = new List<List<int>>();
        var kept = new List<List<V>>(6);
        bool any = false;

        for (int s = 0; s < src.subMeshCount; s++)
        {
            var list = new List<int>();
            subs.Add(list);
            int[] tri = src.GetTriangles(s);
            for (int i = 0; i < tri.Length; i += 3)
            {
                var poly = new List<V>(3);
                Vector3 mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), mx = -mn;
                for (int k = 0; k < 3; k++)
                {
                    int idx = tri[i + k];
                    var vv = new V { obj = v[idx], n = hasN ? n[idx] : Vector3.up, a = has0 ? uv0[idx] : Vector2.zero, b = has1 ? uv1[idx] : Vector2.zero };
                    vv.l = toLocal.MultiplyPoint3x4(v[idx]);
                    mn = Vector3.Min(mn, vv.l);
                    mx = Vector3.Max(mx, vv.l);
                    poly.Add(vv);
                }
                kept.Clear();
                if (real)
                {
                    if (mn.x > Region || mx.x < -Region || mn.y > Region || mx.y < -Region || mn.z > Region || mx.z < -Region) continue;
                    // in front of the plane: keep; behind: keep only what is outside the opening's outline
                    kept.Add(ClipPoly(poly, new Vector4(0, 0, 1, -Eps)));
                    var back = ClipPoly(poly, new Vector4(0, 0, -1, Eps));
                    if (back.Count >= 3)
                    {
                        kept.Add(ClipPoly(back, new Vector4(1, 0, 0, -hx)));                     // x >= hx
                        var rem = ClipPoly(back, new Vector4(-1, 0, 0, hx));                     // x <= hx
                        kept.Add(ClipPoly(rem, new Vector4(-1, 0, 0, -hx)));                     // x <= -hx
                        rem = ClipPoly(rem, new Vector4(1, 0, 0, hx));                           // x >= -hx
                        kept.Add(ClipPoly(rem, new Vector4(0, 1, 0, -hy)));                      // y >= hy
                        rem = ClipPoly(rem, new Vector4(0, -1, 0, hy));                          // y <= hy
                        kept.Add(ClipPoly(rem, new Vector4(0, -1, 0, -hy)));                     // y <= -hy
                    }
                }
                else
                {
                    if (mx.z < Eps || mn.z > Region || mn.x > hx || mx.x < -hx || mn.y > hy || mx.y < -hy) continue;
                    var t = ClipPoly(poly, new Vector4(0, 0, 1, -Eps));
                    if (t.Count >= 3) t = ClipPoly(t, new Vector4(-1, 0, 0, hx));
                    if (t.Count >= 3) t = ClipPoly(t, new Vector4(1, 0, 0, hx));
                    if (t.Count >= 3) t = ClipPoly(t, new Vector4(0, -1, 0, hy));
                    if (t.Count >= 3) t = ClipPoly(t, new Vector4(0, 1, 0, hy));
                    kept.Add(t);
                }
                foreach (var pl in kept)
                {
                    if (pl.Count < 3) continue;
                    int baseIdx = outV.Count;
                    foreach (var c in pl)
                    {
                        outV.Add(vMat.MultiplyPoint3x4(c.obj));
                        outN.Add(nMat.MultiplyVector(c.n).normalized);
                        out0.Add(c.a);
                        out1.Add(c.b);
                    }
                    for (int k = 1; k + 1 < pl.Count; k++) { list.Add(baseIdx); list.Add(baseIdx + k); list.Add(baseIdx + k + 1); }
                    any = true;
                }
            }
        }
        if (!any) return null;
        var m = new Mesh { name = src.name + (real ? "_real" : "_tunnel"), indexFormat = outV.Count > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
        m.SetVertices(outV);
        m.SetNormals(outN);
        m.SetUVs(0, out0);
        if (has1) m.SetUVs(1, out1);
        m.subMeshCount = subs.Count;
        for (int s = 0; s < subs.Count; s++) m.SetTriangles(subs[s], s);
        m.RecalculateBounds();
        m.RecalculateTangents();
        return m;
    }

    static void MakeLight(LightCopy lc)
    {
        var go = new GameObject("PortalBakeLight");
        go.transform.SetPositionAndRotation(lc.position, lc.rotation);
        var l = go.AddComponent<Light>();
        l.type = lc.type;
        l.lightmapBakeType = LightmapBakeType.Baked;
        l.color = lc.color;
        l.useColorTemperature = lc.useTemp;
        l.colorTemperature = lc.temperature;
        l.intensity = lc.intensity;
        l.bounceIntensity = lc.bounce;
        l.range = lc.range;
        l.spotAngle = lc.spotAngle;
        l.innerSpotAngle = lc.innerSpotAngle;
        l.areaSize = lc.areaSize;
        l.shadows = lc.shadows;
        l.shadowRadius = lc.shadowRadius;
        l.shadowAngle = lc.shadowAngle;
    }

    // ---------------------------------------------------------------------------------------------
    // Environment (sky / ambient) copied into the temporary scenes
    // ---------------------------------------------------------------------------------------------

    struct Env
    {
        public Material skybox;
        public AmbientMode mode;
        public Color sky, equator, ground, flat, subtractive;
        public float intensity;
    }

    static Env CaptureEnvironment() => new Env
    {
        skybox = RenderSettings.skybox, mode = RenderSettings.ambientMode, sky = RenderSettings.ambientSkyColor,
        equator = RenderSettings.ambientEquatorColor, ground = RenderSettings.ambientGroundColor, flat = RenderSettings.ambientLight,
        intensity = RenderSettings.ambientIntensity, subtractive = RenderSettings.subtractiveShadowColor,
    };

    static void ApplyEnvironment(Env e)
    {
        RenderSettings.skybox = e.skybox;
        RenderSettings.ambientMode = e.mode;
        RenderSettings.ambientSkyColor = e.sky;
        RenderSettings.ambientEquatorColor = e.equator;
        RenderSettings.ambientGroundColor = e.ground;
        RenderSettings.ambientLight = e.flat;
        RenderSettings.ambientIntensity = e.intensity;
        RenderSettings.subtractiveShadowColor = e.subtractive;
        RenderSettings.sun = null;
    }

    // ---------------------------------------------------------------------------------------------
    // Merge the new values into the real lightmaps
    // ---------------------------------------------------------------------------------------------

    static string Merge(List<End> ends)
    {
        var lightmaps = LightmapSettings.lightmaps;
        var mainImages = new Dictionary<int, PortalLightmapStitch.ExrImage>();
        var changed = new Dictionary<int, Dictionary<int, Vector3>>(); // lightmap -> texel -> ratio new/old
        int texels = 0;

        foreach (var e in ends)
        {
            Transform pt = FindByPath(e.portalPath);
            if (!pt) continue;
            Matrix4x4 w2p = pt.worldToLocalMatrix;
            float mx = e.size.x * 0.5f + MergeMargin, my = e.size.y * 0.5f + MergeMargin;

            foreach (var pc in e.pieces)
            {
                if (!pc.real || pc.tempLightmap < 0 || !e.images.TryGetValue(pc.tempLightmap, out var tempImg)) continue;
                var r = FindByPath(pc.sourcePath)?.GetComponent<Renderer>();
                if (r == null || r.lightmapIndex < 0 || r.lightmapIndex >= lightmaps.Length) continue;
                if (!mainImages.TryGetValue(r.lightmapIndex, out var img))
                    mainImages[r.lightmapIndex] = img = PortalLightmapStitch.ExrImage.Load(AssetDatabase.GetAssetPath(lightmaps[r.lightmapIndex].lightmapColor));
                if (!changed.TryGetValue(r.lightmapIndex, out var map)) changed[r.lightmapIndex] = map = new Dictionary<int, Vector3>();

                Mesh mesh = r.GetComponent<MeshFilter>().sharedMesh;
                Vector3[] v = mesh.vertices;
                Vector2[] uv = mesh.uv2 != null && mesh.uv2.Length == v.Length ? mesh.uv2 : mesh.uv;
                int[] tri = mesh.triangles;
                Matrix4x4 toLocal = w2p * r.transform.localToWorldMatrix;
                Vector4 so = r.lightmapScaleOffset, tso = pc.tempScaleOffset;
                int W = img.width, H = img.height;
                var seam = new Dictionary<long, (Vector3 sum, int n)>();
                var behind = new Dictionary<int, Vector3>();

                for (int i = 0; i < tri.Length; i += 3)
                {
                    Vector3 a = toLocal.MultiplyPoint3x4(v[tri[i]]), b = toLocal.MultiplyPoint3x4(v[tri[i + 1]]), c = toLocal.MultiplyPoint3x4(v[tri[i + 2]]);
                    if (Mathf.Max(a.z, b.z, c.z) < -Fade || Mathf.Min(a.z, b.z, c.z) > Fade) continue;
                    if (Mathf.Min(a.x, b.x, c.x) > mx || Mathf.Max(a.x, b.x, c.x) < -mx) continue;
                    if (Mathf.Min(a.y, b.y, c.y) > my || Mathf.Max(a.y, b.y, c.y) < -my) continue;
                    // only surfaces that run through the opening; ones facing the portal keep the normal bake
                    Vector3 tn = Vector3.Cross(b - a, c - a);
                    if (tn.sqrMagnitude < 1e-12f || Mathf.Abs(tn.normalized.z) > 0.5f) continue;
                    Vector2 ua = uv[tri[i]], ub = uv[tri[i + 1]], uc = uv[tri[i + 2]];
                    Vector2 A = Px(ua, so, W, H), B = Px(ub, so, W, H), C = Px(uc, so, W, H);
                    float area = (B.x - A.x) * (C.y - A.y) - (C.x - A.x) * (B.y - A.y);
                    if (Mathf.Abs(area) < 1e-8f) continue;
                    int x0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(A.x, B.x, C.x))), x1 = Mathf.Min(W - 1, Mathf.CeilToInt(Mathf.Max(A.x, B.x, C.x)));
                    int y0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(A.y, B.y, C.y))), y1 = Mathf.Min(H - 1, Mathf.CeilToInt(Mathf.Max(A.y, B.y, C.y)));
                    for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        var P = new Vector2(x + 0.5f, y + 0.5f);
                        float w0 = ((B.x - P.x) * (C.y - P.y) - (C.x - P.x) * (B.y - P.y)) / area;
                        float w1 = ((C.x - P.x) * (A.y - P.y) - (A.x - P.x) * (C.y - P.y)) / area;
                        float w2 = 1f - w0 - w1;
                        if (w0 < -0.01f || w1 < -0.01f || w2 < -0.01f) continue;
                        Vector3 local = a * w0 + b * w1 + c * w2;
                        if (local.z > Fade || Mathf.Abs(local.x) > mx || Mathf.Abs(local.y) > my) continue;
                        int key = y * W + x;
                        if (local.z < 2f * Eps)
                        {
                            if (local.z >= -Fade) behind[key] = local;
                            continue;
                        }
                        if (map.ContainsKey(key)) continue;
                        Vector2 lmUV = ua * w0 + ub * w1 + uc * w2;
                        Vector3 bakedHere = tempImg.SampleUV(new Vector2(lmUV.x * tso.x + tso.z, lmUV.y * tso.y + tso.w));
                        Vector3 old = img.Get(x, y);
                        float wgt = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(Core, Fade, local.z));
                        Vector3 now = Vector3.Lerp(old, bakedHere, wgt);
                        img.Set(x, y, now);
                        Vector3 ratio = new Vector3(Ratio(now.x, old.x), Ratio(now.y, old.y), Ratio(now.z, old.z));
                        map[key] = ratio;
                        if (local.z < 0.3f)
                        {
                            long k = SeamKey(local.x, local.y);
                            seam.TryGetValue(k, out var acc);
                            seam[k] = (acc.sum + ratio, acc.n + 1);
                        }
                        texels++;
                    }
                }

                // Behind the plane: a one-sided portal is see-through from the back, so carry the change at the plane,
                // fading back to the normal bake over Fade (otherwise there is a hard edge at the plane from behind).
                foreach (var kv in behind)
                {
                    if (map.ContainsKey(kv.Key)) continue;
                    if (!SeamRatio(seam, kv.Value.x, kv.Value.y, out Vector3 ratio)) continue;
                    float w = 1f - Mathf.SmoothStep(0f, 1f, Mathf.Max(0f, -kv.Value.z) / Fade);
                    Vector3 g = Vector3.one + (ratio - Vector3.one) * w;
                    int x = kv.Key % W, y = kv.Key / W;
                    img.Set(x, y, Vector3.Scale(img.Get(x, y), g));
                    map[kv.Key] = g;
                    texels++;
                }
            }
        }

        // carry the change 2 texels into chart padding (bilinear sampling at chart edges), then save
        foreach (var kv in changed)
        {
            var img = mainImages[kv.Key];
            var pad = new Dictionary<int, Vector3>();
            for (int it = 0; it < 2; it++)
            {
                var add = new Dictionary<int, Vector3>();
                foreach (var e in kv.Value)
                {
                    int x = e.Key % img.width, y = e.Key / img.width;
                    for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= img.width || ny >= img.height) continue;
                        int k = ny * img.width + nx;
                        if (!kv.Value.ContainsKey(k) && !pad.ContainsKey(k) && !add.ContainsKey(k)) add[k] = e.Value;
                    }
                }
                foreach (var e in add) { pad[e.Key] = e.Value; kv.Value[e.Key] = e.Value; }
            }
            foreach (var e in pad)
            {
                int x = e.Key % img.width, y = e.Key / img.width;
                img.Set(x, y, Vector3.Scale(img.Get(x, y), e.Value));
            }
            if (kv.Value.Count == 0) continue;
            string path = AssetDatabase.GetAssetPath(lightmaps[kv.Key].lightmapColor);
            img.Save(path);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
        }
        return $"portal lighting written to {texels} texels in {changed.Count} lightmap(s) around {ends.Count} portal ends.";
    }

    const float SeamCell = 0.2f;
    static long SeamKey(float x, float y) => ((long)Mathf.FloorToInt(x / SeamCell) << 32) ^ (uint)Mathf.FloorToInt(y / SeamCell);

    static bool SeamRatio(Dictionary<long, (Vector3 sum, int n)> seam, float x, float y, out Vector3 ratio)
    {
        int cx = Mathf.FloorToInt(x / SeamCell), cy = Mathf.FloorToInt(y / SeamCell);
        for (int r = 1; r <= 3; r++)
        {
            Vector3 sum = Vector3.zero;
            int n = 0;
            for (int dy = -r; dy <= r; dy++)
            for (int dx = -r; dx <= r; dx++)
                if (seam.TryGetValue(((long)(cx + dx) << 32) ^ (uint)(cy + dy), out var acc)) { sum += acc.sum; n += acc.n; }
            if (n > 0) { ratio = sum / n; return true; }
        }
        ratio = Vector3.one;
        return false;
    }

    static float Ratio(float now, float old) => old > 1e-5f ? Mathf.Clamp(now / old, 0.1f, 10f) : 1f;

    static Vector2 Px(Vector2 uv, Vector4 so, int W, int H) => new Vector2((uv.x * so.x + so.z) * W, (uv.y * so.y + so.w) * H);

    static string PathOf(Transform t)
    {
        string s = t.name;
        while (t.parent) { t = t.parent; s = t.name + "/" + s; }
        return s;
    }

    static Transform FindByPath(string path)
    {
        foreach (var root in SceneManager.GetActiveScene().GetRootGameObjects())
        {
            if (!path.StartsWith(root.name)) continue;
            if (path == root.name) return root.transform;
            var t = root.transform.Find(path.Substring(root.name.Length + 1));
            if (t) return t;
        }
        return null;
    }
}
