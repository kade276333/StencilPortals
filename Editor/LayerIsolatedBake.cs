using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

/// <summary>
/// Makes baked lights' Culling Masks actually hold in the bake (the GPU lightmapper ignores them). Runs inside
/// Tools/Portals/Bake Portal Lighting; nothing to do by hand.
///
/// "Isolated" light = an enabled Baked light whose culling mask does not include Default (e.g. "Area Sun", mask =
/// its own layer only). "Isolated layers" = the layers those lights hit.
///  1. Main bake: isolated lights are set to intensity 0, so they light nothing in the rest of the scene but still
///     count as baked (they never turn realtime). Their intensity is put back right after.
///  2. Portal pass: skips isolated lights (PortalJoinedBake.Gather).
///  3. Here: the lightmap-static renderers on isolated layers are baked on their own in a temporary scene, with only
///     the baked lights whose culling mask includes their layer (so the main sun, which excludes it, is left out), and
///     the area's IsolatedBakeSky as ambient if it has one. Their charts in the real lightmaps are then overwritten
///     with that result (+1 texel of padding). Lightmaps are edited in their EXR files (PortalLightmapStitch.ExrImage).
/// </summary>
public static class LayerIsolatedBake
{
    const string TempFolder = "Assets/__LayerIsolatedBake";
    const string PendingKey = "LayerIsolatedBake.Pending";

    static bool IsIsolated(Light l) =>
        l && l.enabled && l.lightmapBakeType == LightmapBakeType.Baked && (l.cullingMask & 1) == 0 && l.cullingMask != 0;

    // ---------------------------------------------------------------------------------------------
    // Main bake: silence isolated lights, restore after
    // ---------------------------------------------------------------------------------------------

    /// <summary>Call right before the main bake. Isolated lights go to intensity 0 until <see cref="RestoreLights"/>.</summary>
    public static void SilenceLights()
    {
        RestoreLights(); // never stack
        var saved = new List<string>();
        foreach (var l in Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if (!IsIsolated(l)) continue;
            saved.Add(GlobalObjectId.GetGlobalObjectIdSlow(l) + "|" + l.intensity.ToString("R"));
            l.intensity = 0f;
        }
        if (saved.Count > 0) SessionState.SetString(PendingKey, string.Join("\n", saved));
        if (saved.Count > 0) Debug.Log($"[LayerIsolated] {saved.Count} layer-only light(s) silenced for the main bake.");
    }

    /// <summary>Puts silenced lights' intensity back. Safe to call any time.</summary>
    public static void RestoreLights()
    {
        string s = SessionState.GetString(PendingKey, "");
        if (string.IsNullOrEmpty(s)) return;
        foreach (var line in s.Split('\n'))
        {
            int bar = line.LastIndexOf('|');
            if (bar < 0 || !GlobalObjectId.TryParse(line.Substring(0, bar), out var id)) continue;
            if (GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id) is Light l && float.TryParse(line.Substring(bar + 1), out float v))
                l.intensity = v;
        }
        SessionState.EraseString(PendingKey);
    }

    [InitializeOnLoadMethod]
    static void RestoreAfterReload()
    {
        // a domain reload or cancelled bake must never leave lights at 0
        EditorApplication.delayCall += () => { if (!Lightmapping.isRunning) RestoreLights(); };
        Lightmapping.bakeCancelled += RestoreLights;
    }

    // ---------------------------------------------------------------------------------------------
    // Isolated pass
    // ---------------------------------------------------------------------------------------------

    class Item
    {
        public string path;
        public Mesh mesh;
        public Material[] materials;
        public Matrix4x4 localToWorld;
        public float scale;
        public LightmapParameters parameters;
        public ShadowCastingMode cast;
        public MeshRenderer temp;
        public int tempIndex = -1;
        public Vector4 tempSO;
    }

    struct LightCopy
    {
        public LightType type;
        public Vector3 position;
        public Quaternion rotation;
        public Vector2 areaSize;
        public float intensity, range, spotAngle, innerSpotAngle, bounce, shadowRadius, shadowAngle, temperature;
        public Color color;
        public bool useTemp;
        public LightShadows shadows;
    }

    /// <summary>Bakes every isolated layer on its own and writes it into the real lightmaps. The open scene must be saved at mainPath.</summary>
    public static void Run(string mainPath)
    {
        RestoreLights();
        int isoLayers = 0;
        foreach (var l in Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            if (IsIsolated(l)) isoLayers |= l.cullingMask;
        if (isoLayers == 0) return;

        var items = new List<Item>();
        Bounds area = default; bool any = false;
        IsolatedBakeSky sky = null;
        foreach (var r in Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if ((isoLayers & (1 << r.gameObject.layer)) == 0 || !r.enabled || r.lightmapIndex < 0 || r.lightmapIndex >= 0xFFFE) continue;
            if (!GameObjectUtility.GetStaticEditorFlags(r.gameObject).HasFlag(StaticEditorFlags.ContributeGI)) continue;
            var mf = r.GetComponent<MeshFilter>();
            if (!mf || !mf.sharedMesh) continue;
            var so = new SerializedObject(r);
            items.Add(new Item
            {
                path = PathOf(r.transform), mesh = mf.sharedMesh, materials = r.sharedMaterials,
                localToWorld = r.transform.localToWorldMatrix, cast = r.shadowCastingMode,
                scale = so.FindProperty("m_ScaleInLightmap").floatValue,
                parameters = so.FindProperty("m_LightmapParameters").objectReferenceValue as LightmapParameters,
            });
            if (!any) { area = r.bounds; any = true; } else area.Encapsulate(r.bounds);
            if (!sky) sky = r.GetComponentInParent<IsolatedBakeSky>();
        }
        if (items.Count == 0) { Debug.LogWarning("[LayerIsolated] Layer-only lights found, but no lightmapped static renderers on their layers."); return; }

        // lights that reach these layers: directional always, others only if their range touches the area
        var lights = new List<LightCopy>();
        foreach (var l in Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if (!l.enabled || l.intensity <= 0f || l.lightmapBakeType == LightmapBakeType.Realtime) continue;
            if ((l.cullingMask & isoLayers) == 0) continue;
            if (l.type != LightType.Directional && area.SqrDistance(l.transform.position) > l.range * l.range) continue;
            lights.Add(Copy(l));
        }

        var settings = Lightmapping.lightingSettings;
        var env = (skybox: RenderSettings.skybox, mode: RenderSettings.ambientMode, intensity: RenderSettings.ambientIntensity);
        var images = new Dictionary<int, PortalLightmapStitch.ExrImage>();
        try
        {
            if (AssetDatabase.IsValidFolder(TempFolder)) AssetDatabase.DeleteAsset(TempFolder);
            AssetDatabase.CreateFolder("Assets", "__LayerIsolatedBake");
            Material skyMat = null;
            if (sky && sky.sky)
            {
                skyMat = new Material(Shader.Find("Skybox/Cubemap"));
                skyMat.SetTexture("_Tex", sky.sky);
                skyMat.SetColor("_Tint", sky.tint * 0.5f); // Skybox/Cubemap's tint is centred on grey
                AssetDatabase.CreateAsset(skyMat, TempFolder + "/Sky.mat");
            }

            Scene temp = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (settings != null) Lightmapping.SetLightingSettingsForScene(temp, settings);
            RenderSettings.skybox = skyMat ? skyMat : env.skybox;
            RenderSettings.ambientMode = AmbientMode.Skybox;
            RenderSettings.ambientIntensity = skyMat ? sky.intensity : env.intensity;
            RenderSettings.sun = null;

            foreach (var it in items)
            {
                var go = new GameObject(it.path.Replace('/', '_'));
                go.transform.SetPositionAndRotation(it.localToWorld.GetPosition(), it.localToWorld.rotation);
                go.transform.localScale = it.localToWorld.lossyScale;
                go.AddComponent<MeshFilter>().sharedMesh = it.mesh;
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterials = it.materials;
                mr.shadowCastingMode = it.cast;
                mr.receiveGI = ReceiveGI.Lightmaps;
                var so = new SerializedObject(mr);
                so.FindProperty("m_ScaleInLightmap").floatValue = it.scale;
                so.FindProperty("m_LightmapParameters").objectReferenceValue = it.parameters;
                so.ApplyModifiedPropertiesWithoutUndo();
                GameObjectUtility.SetStaticEditorFlags(go, StaticEditorFlags.ContributeGI);
                it.temp = mr;
            }
            foreach (var lc in lights) MakeLight(lc);

            EditorSceneManager.SaveScene(temp, TempFolder + "/Isolated.unity");
            if (settings != null && Lightmapping.lightingSettings != settings) Lightmapping.lightingSettings = settings;

            // No APV in the temp scene (it would ask to add a probe volume); URP turns it back on next render.
            var prv = ProbeReferenceVolume.instance;
            prv.SetEnableStateFromSRP(false);
            bool baked;
            try { baked = Lightmapping.Bake(); }
            finally { prv.SetEnableStateFromSRP(true); }
            if (!baked) { Debug.LogError("[LayerIsolated] Isolated bake failed or was cancelled; the area keeps the normal bake."); return; }

            var maps = LightmapSettings.lightmaps;
            foreach (var it in items)
            {
                it.tempIndex = it.temp.lightmapIndex;
                it.tempSO = it.temp.lightmapScaleOffset;
                if (it.tempIndex >= 0 && it.tempIndex < maps.Length && !images.ContainsKey(it.tempIndex))
                    images[it.tempIndex] = PortalLightmapStitch.ExrImage.Load(AssetDatabase.GetAssetPath(maps[it.tempIndex].lightmapColor));
            }
        }
        finally
        {
            EditorSceneManager.OpenScene(mainPath, OpenSceneMode.Single);
        }

        string msg = Merge(items, images);
        AssetDatabase.DeleteAsset(TempFolder);
        Debug.Log($"[LayerIsolated] {items.Count} renderer(s) on layer-only lighting, {lights.Count} light(s): {msg}");
    }

    static string Merge(List<Item> items, Dictionary<int, PortalLightmapStitch.ExrImage> srcImages)
    {
        var lightmaps = LightmapSettings.lightmaps;
        var images = new Dictionary<int, PortalLightmapStitch.ExrImage>();
        var written = new Dictionary<int, HashSet<int>>();
        int texels = 0;
        foreach (var it in items)
        {
            if (it.tempIndex < 0 || !srcImages.TryGetValue(it.tempIndex, out var src)) continue;
            var r = FindByPath(it.path)?.GetComponent<MeshRenderer>();
            if (r == null || r.lightmapIndex < 0 || r.lightmapIndex >= lightmaps.Length) continue;
            ReadLightmapUVs(it.mesh, out Vector2[] uv, out int[] tri);
            if (uv == null || tri == null) { Debug.LogWarning($"[LayerIsolated] couldn't read mesh data of {it.path}."); continue; }
            if (!images.TryGetValue(r.lightmapIndex, out var img))
                images[r.lightmapIndex] = img = PortalLightmapStitch.ExrImage.Load(AssetDatabase.GetAssetPath(lightmaps[r.lightmapIndex].lightmapColor));
            if (!written.TryGetValue(r.lightmapIndex, out var set)) written[r.lightmapIndex] = set = new HashSet<int>();

            Vector4 so = r.lightmapScaleOffset, tso = it.tempSO;
            int W = img.width, H = img.height;
            for (int i = 0; i < tri.Length; i += 3)
            {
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
                    if (w0 < -0.02f || w1 < -0.02f || w2 < -0.02f) continue;
                    int key = y * W + x;
                    if (!set.Add(key)) continue;
                    Vector2 lm = ua * w0 + ub * w1 + uc * w2;
                    img.Set(x, y, src.SampleUV(new Vector2(lm.x * tso.x + tso.z, lm.y * tso.y + tso.w)));
                    texels++;
                }
            }
        }

        // 1 texel of chart padding (bilinear filtering at chart edges reads it). Only 1: Unity's padding between charts
        // is shared, so going further could bleed into a neighbouring object's chart.
        foreach (var kv in written)
        {
            var img = images[kv.Key];
            var done = kv.Value;
            if (done.Count == 0) continue;
            var add = new Dictionary<int, Vector3>();
            foreach (int k in done)
            {
                int x = k % img.width, y = k / img.width;
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= img.width || ny >= img.height) continue;
                    int nk = ny * img.width + nx;
                    if (!done.Contains(nk) && !add.ContainsKey(nk)) add[nk] = img.Get(x, y);
                }
            }
            foreach (var a in add) img.Set(a.Key % img.width, a.Key / img.width, a.Value);
            string path = AssetDatabase.GetAssetPath(lightmaps[kv.Key].lightmapColor);
            img.Save(path);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
        }
        return $"{texels} texels written in {written.Count} lightmap(s).";
    }

    static void ReadLightmapUVs(Mesh mesh, out Vector2[] uv, out int[] tri)
    {
        uv = null; tri = null;
        using (var arr = Mesh.AcquireReadOnlyMeshData(mesh))
        {
            var md = arr[0];
            int channel = md.HasVertexAttribute(VertexAttribute.TexCoord1) ? 1 : 0;
            if (!md.HasVertexAttribute(channel == 1 ? VertexAttribute.TexCoord1 : VertexAttribute.TexCoord0)) return;
            using (var uvs = new Unity.Collections.NativeArray<Vector2>(md.vertexCount, Unity.Collections.Allocator.Temp))
            {
                md.GetUVs(channel, uvs);
                uv = uvs.ToArray();
            }
            var all = new List<int>();
            for (int s = 0; s < md.subMeshCount; s++)
            {
                var sm = md.GetSubMesh(s);
                if (sm.topology != MeshTopology.Triangles) continue;
                using (var idx = new Unity.Collections.NativeArray<int>(sm.indexCount, Unity.Collections.Allocator.Temp))
                {
                    md.GetIndices(idx, s);
                    all.AddRange(idx);
                }
            }
            tri = all.ToArray();
        }
    }

    static LightCopy Copy(Light l) => new LightCopy
    {
        type = l.type, position = l.transform.position, rotation = l.transform.rotation, areaSize = l.areaSize,
        intensity = l.intensity, range = l.range, spotAngle = l.spotAngle, innerSpotAngle = l.innerSpotAngle,
        bounce = l.bounceIntensity, shadowRadius = l.shadowRadius, shadowAngle = l.shadowAngle, color = l.color,
        useTemp = l.useColorTemperature, temperature = l.colorTemperature, shadows = l.shadows,
    };

    static void MakeLight(LightCopy lc)
    {
        var go = new GameObject("IsolatedBakeLight");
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
