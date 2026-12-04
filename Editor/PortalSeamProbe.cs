using System.Text;
using Portals;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

/// <summary>
/// Measures how visible the lighting seam at each static portal is. For each static portal, renders the view into it
/// from 5 m in front (eye height), then compares mean luminance in a thin band just inside each edge of the opening
/// (seen through the portal) with a band just outside it (this side). Reports the jump per edge as a ratio
/// (1.00 = seamless) and saves the image to Temp/PortalSeam_<name>.png. Tools/Portals/Measure Seams.
/// </summary>
public static class PortalSeamProbe
{
    [MenuItem("Tools/Portals/Measure Seams")]
    public static void MeasureMenu() => Debug.Log(Measure(true));

    /// <summary>How far before/after the plane each surface is sampled. Small, so a smooth falloff from a nearby lamp
    /// isn't mistaken for a seam.</summary>
    public static float SampleOffset = 0.06f;

    public static string Measure(bool savePng)
    {
        var sys = PortalSystem.Instance;
        if (sys == null) return "no PortalSystem";
        const int w = 960, h = 540;
        var desc = new RenderTextureDescriptor(w, h, RenderTextureFormat.ARGBHalf, 24)
            { depthStencilFormat = GraphicsFormat.D24_UNorm_S8_UInt, msaaSamples = 1 };
        var rt = new RenderTexture(desc);
        var go = new GameObject("SeamProbeCam") { hideFlags = HideFlags.HideAndDontSave };
        var cam = go.AddComponent<Camera>();
        cam.enabled = false;
        cam.fieldOfView = 75;
        cam.nearClipPlane = 0.05f;
        cam.farClipPlane = 500;
        cam.targetTexture = rt;
        var tex = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
        Camera prevTarget = sys.renderCamera;
        var sb = new StringBuilder("[PortalSeam] same surface just past the plane / just before it (1.00 = seamless):\n");
        float worst = 1f;
        try
        {
            sys.renderCamera = cam;
            foreach (var p in Object.FindObjectsByType<Portal>(FindObjectsSortMode.None))
            {
                if (!p.IsLinked || !(p.isStatic || p.partner.isStatic)) continue;
                Transform t = p.transform;
                Vector3 floorC = t.position - t.up * (p.size.y * 0.5f);
                go.transform.SetPositionAndRotation(floorC + t.forward * 3f + Vector3.up * 1.6f,
                    Quaternion.LookRotation(-t.forward, Vector3.up));
                cam.Render();
                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                tex.Apply(false);
                RenderTexture.active = prev;

                // The same surfaces just before and just after the portal plane: floor, both walls and ceiling of the
                // space, found by casting from the opening centre (temporary colliders, so meshes without colliders count).
                sb.Append($"  {p.name}: ");
                var groups = new System.Collections.Generic.Dictionary<string, (System.Collections.Generic.List<float> near, System.Collections.Generic.List<float> far)>();
                foreach (var probe in Surfaces(p))
                {
                    float near = Sample(cam, tex, w, h, probe.Item2 + t.forward * SampleOffset);
                    float far = Sample(cam, tex, w, h, probe.Item2 - t.forward * SampleOffset);
                    // skip off-screen points and light fixtures (emissive panels render far brighter than any wall)
                    if (near < 0f || far < 0f || near > 0.6f || far > 0.6f) continue;
                    if (!groups.TryGetValue(probe.Item1, out var g)) groups[probe.Item1] = g = (new System.Collections.Generic.List<float>(), new System.Collections.Generic.List<float>());
                    g.near.Add(near);
                    g.far.Add(far);
                }
                foreach (var kv in groups)
                {
                    if (kv.Value.near.Count < 3) { sb.Append($"{kv.Key} (too few)  "); continue; }
                    float ratio = Median(kv.Value.far) / Mathf.Max(1e-5f, Median(kv.Value.near));
                    worst = Mathf.Max(worst, ratio > 1f ? ratio : 1f / ratio);
                    sb.Append($"{kv.Key} {ratio:0.00} (n{kv.Value.near.Count})  ");
                }
                sb.Append('\n');
                if (savePng)
                {
                    var ldr = new Texture2D(w, h, TextureFormat.RGB24, false);
                    var px = tex.GetPixels();
                    for (int i = 0; i < px.Length; i++) px[i] = px[i].gamma;
                    ldr.SetPixels(px);
                    System.IO.File.WriteAllBytes($"Temp/PortalSeam_{p.name.Replace(" ", "")}.png", ldr.EncodeToPNG());
                    Object.DestroyImmediate(ldr);
                }
            }
        }
        finally
        {
            sys.renderCamera = prevTarget;
            Object.DestroyImmediate(go);
            rt.Release();
            Object.DestroyImmediate(rt);
            Object.DestroyImmediate(tex);
        }
        sb.Append($"  worst jump: {worst:0.00}x");
        return sb.ToString();
    }

    /// <summary>Median luminance of a 7x7 patch around a world point's screen position (-1 if off screen).</summary>
    static float Sample(Camera cam, Texture2D tex, int w, int h, Vector3 world)
    {
        Vector3 sp = cam.WorldToScreenPoint(world);
        if (sp.z <= 0f || sp.x < 4 || sp.y < 4 || sp.x >= w - 4 || sp.y >= h - 4) return -1f;
        var v = new System.Collections.Generic.List<float>(49);
        for (int dy = -3; dy <= 3; dy++)
        for (int dx = -3; dx <= 3; dx++)
            v.Add(Lum(tex.GetPixel((int)sp.x + dx, (int)sp.y + dy)));
        return Median(v);
    }

    /// <summary>Points on the floor/walls/ceiling where they cross the portal plane (several across each surface).</summary>
    static System.Collections.Generic.List<(string, Vector3)> Surfaces(Portal p)
    {
        Transform t = p.transform;
        var list = new System.Collections.Generic.List<(string, Vector3)>();
        var temps = new System.Collections.Generic.List<GameObject>();
        foreach (var r in Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
        {
            if (!r.enabled || r.gameObject.layer == LayerMask.NameToLayer(Portal.MaskLayerName)) continue;
            if ((r.bounds.ClosestPoint(t.position) - t.position).sqrMagnitude > 100f) continue;
            var mf = r.GetComponent<MeshFilter>();
            if (!mf || !mf.sharedMesh) continue;
            var g = new GameObject("SeamProbeCollider") { hideFlags = HideFlags.HideAndDontSave, layer = 2 };
            g.transform.SetPositionAndRotation(r.transform.position, r.transform.rotation);
            g.transform.localScale = r.transform.lossyScale;
            g.AddComponent<MeshCollider>().sharedMesh = mf.sharedMesh;
            temps.Add(g);
        }
        Physics.SyncTransforms();
        try
        {
            Vector3 o = t.position;
            float Dist(Vector3 dir)
            {
                float best = 50f;
                foreach (var hit in Physics.RaycastAll(o, dir, 50f, 1 << 2)) best = Mathf.Min(best, hit.distance);
                return best;
            }
            float r0 = Dist(t.right), l0 = Dist(-t.right), u0 = Dist(t.up), d0 = Dist(-t.up);
            for (int k = 0; k < 17; k++)
            {
                float f = Mathf.Lerp(-0.85f, 0.85f, k / 16f);
                list.Add(("floor", o - t.up * (d0 - 0.01f) + t.right * f * Mathf.Min(r0, l0)));
                list.Add(("ceiling", o + t.up * (u0 - 0.01f) + t.right * f * Mathf.Min(r0, l0)));
                list.Add(("wallL", o - t.right * (l0 - 0.01f) + t.up * f * Mathf.Min(u0, d0)));
                list.Add(("wallR", o + t.right * (r0 - 0.01f) + t.up * f * Mathf.Min(u0, d0)));
            }
        }
        finally
        {
            foreach (var g in temps) Object.DestroyImmediate(g);
        }
        return list;
    }

    static float Median(System.Collections.Generic.List<float> v) { v.Sort(); return v[v.Count / 2]; }

    static bool In(Vector2Int p, int w, int h) => p.x >= 0 && p.y >= 0 && p.x < w && p.y < h;
    static float Lum(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
}
