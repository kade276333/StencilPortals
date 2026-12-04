using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Portals;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Removes the lighting seam at static portals by editing the baked lightmaps (zero runtime cost).
///
/// The bake treats the two ends of a portal as unrelated places, so the surfaces that meet at the opening (floor,
/// walls, ceiling) generally come out at different brightness on each side, and you see an edge where the view
/// through the portal starts. Making the bake itself "portal aware" (light copies, leak cuts) gets close, but bounce
/// light, AO and leaks still differ. So after the bake, for every lightmap texel on a surface within StitchDistance in
/// front of a static portal:
///   own   = this side's lightmap value at the seam (same surface, same position along the edge),
///   other = the partner side's value at the matching seam point,
///   texel *= lerp(1, average(own, other) / own, falloff(distance from the plane))
/// Both sides then meet at exactly the same value at the plane and fade back to the original bake over
/// StitchDistance. Runs automatically after Tools/Portals/Bake Portal Lighting, or from Tools/Portals/Stitch
/// Lightmap Seams. Re-running is harmless (the seams already match, so the correction is ~1).
///
/// Lightmaps are edited in their source EXR files (Unity writes half-float RGBA, ZIP compressed). They are written
/// back uncompressed, which Unity imports the same way.
/// </summary>
public static class PortalLightmapStitch
{
    /// <summary>How far from the portal plane the correction fades out (metres).</summary>
    public const float StitchDistance = 2.0f;
    /// <summary>Texels closer than this to the plane define the seam value.</summary>
    const float SeamBand = 0.2f;
    const float GridCell = 0.1f;

    [MenuItem("Tools/Portals/Legacy/Stitch Lightmap Seams")]
    static void Menu() => Run(true);

    struct Texel
    {
        public int lm, x, y;     // lightmap index and pixel (x right, y up as in lightmap UV)
        public Vector3 local;    // position in the portal's local space (z = distance in front of the plane)
    }

    class Side
    {
        public Portal portal;
        public readonly List<Texel> texels = new List<Texel>();
        public readonly Dictionary<long, (Vector3 sum, int n)> seam = new Dictionary<long, (Vector3, int)>();
    }

    public static string Run(bool log)
    {
        var lightmaps = LightmapSettings.lightmaps;
        if (lightmaps == null || lightmaps.Length == 0) return "no lightmaps";

        var pairs = new List<(Portal, Portal)>();
        foreach (var p in UnityEngine.Object.FindObjectsByType<Portal>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            if (p.IsLinked && (p.isStatic || p.partner.isStatic) && p.GetInstanceID() < p.partner.GetInstanceID())
                pairs.Add((p, p.partner));
        if (pairs.Count == 0) return "no static portals";

        // 1. Find the lightmap texels in front of every static portal end.
        var sides = new List<Side>();
        foreach (var (a, b) in pairs)
        {
            sides.Add(Collect(a));
            sides.Add(Collect(b));
        }

        // 2. Load the lightmaps those texels live in.
        var images = new Dictionary<int, ExrImage>();
        foreach (var s in sides)
        foreach (var t in s.texels)
            if (!images.ContainsKey(t.lm))
            {
                string path = AssetDatabase.GetAssetPath(lightmaps[t.lm].lightmapColor);
                images[t.lm] = ExrImage.Load(path);
            }

        // 3. Seam values from the ORIGINAL data (both sides of every pair) before anything is changed.
        foreach (var s in sides)
        foreach (var t in s.texels)
        {
            if (t.local.z > SeamBand) continue;
            long k = Key(t.local.x, t.local.y);
            Vector3 c = images[t.lm].Get(t.x, t.y);
            s.seam.TryGetValue(k, out var acc);
            s.seam[k] = (acc.sum + c, acc.n + 1);
        }

        // 4. Gains per texel, then apply (with a 2-texel dilation into chart padding so bilinear sampling at chart
        //    edges doesn't show the old values).
        var gains = new Dictionary<int, Dictionary<int, Vector3>>();
        int changed = 0;
        float maxDev = 0f;
        for (int i = 0; i < sides.Count; i++)
        {
            Side own = sides[i], other = sides[i ^ 1];
            foreach (var t in own.texels)
            {
                // the partner's matching seam point: P-local (x, y) is S-local (-x, y) (180 deg turn through the doorway)
                if (!SeamValue(own, t.local.x, t.local.y, out Vector3 mine)) continue;
                if (!SeamValue(other, -t.local.x, t.local.y, out Vector3 theirs)) continue;
                Vector3 target = 0.5f * (mine + theirs);
                Vector3 g = new Vector3(Ratio(target.x, mine.x), Ratio(target.y, mine.y), Ratio(target.z, mine.z));
                float w = 1f - Mathf.SmoothStep(0f, 1f, t.local.z / StitchDistance);
                g = Vector3.one + (g - Vector3.one) * w;
                if (!gains.TryGetValue(t.lm, out var map)) gains[t.lm] = map = new Dictionary<int, Vector3>();
                map[t.y * images[t.lm].width + t.x] = g;
                maxDev = Mathf.Max(maxDev, Mathf.Abs(g.x - 1f), Mathf.Abs(g.y - 1f), Mathf.Abs(g.z - 1f));
            }
        }
        foreach (var kv in gains)
        {
            ExrImage img = images[kv.Key];
            Dilate(kv.Value, img.width, img.height, 2);
            foreach (var g in kv.Value)
            {
                int x = g.Key % img.width, y = g.Key / img.width;
                Vector3 c = img.Get(x, y);
                img.Set(x, y, Vector3.Scale(c, g.Value));
                changed++;
            }
        }

        // 5. Write back and reimport.
        foreach (var kv in gains)
        {
            string path = AssetDatabase.GetAssetPath(lightmaps[kv.Key].lightmapColor);
            images[kv.Key].Save(path);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
        }

        string msg = $"[PortalStitch] {pairs.Count} portal pair(s): adjusted {changed} lightmap texels in {gains.Count} lightmap(s), " +
                     $"largest correction {maxDev * 100f:0}% (at the plane, fading out over {StitchDistance} m).";
        if (log) Debug.Log(msg);
        return msg;
    }

    /// <summary>Round-trip check of the EXR reader/writer on a copy (never touches the source).</summary>
    public static string SelfTest(string exrPath, string copyPath)
    {
        var a = ExrImage.Load(exrPath);
        a.Save(copyPath);
        var b = ExrImage.Load(copyPath);
        int diff = 0;
        float max = 0f;
        for (int y = 0; y < a.height; y++)
        for (int x = 0; x < a.width; x++)
        {
            Vector3 ca = a.Get(x, y), cb = b.Get(x, y);
            if (ca != cb) diff++;
            max = Mathf.Max(max, ca.x, ca.y, ca.z);
        }
        Vector3 s = a.Get(512, 1023 - 512);
        return $"{a.width}x{a.height}, differing texels after round trip: {diff}, max value {max:0.00}, sample(512,511 from top)={s}";
    }

    static float Ratio(float target, float mine) => mine > 1e-5f ? Mathf.Clamp(target / mine, 0.33f, 3f) : 1f;

    static long Key(float x, float y) => ((long)Mathf.FloorToInt(x / GridCell) << 32) ^ (uint)Mathf.FloorToInt(y / GridCell);

    /// <summary>Average seam colour of this side around portal-local (x, y): 3x3 cells, widening once if empty.</summary>
    static bool SeamValue(Side s, float x, float y, out Vector3 value)
    {
        int cx = Mathf.FloorToInt(x / GridCell), cy = Mathf.FloorToInt(y / GridCell);
        for (int r = 1; r <= 2; r++)
        {
            Vector3 sum = Vector3.zero;
            int n = 0;
            for (int dy = -r; dy <= r; dy++)
            for (int dx = -r; dx <= r; dx++)
                if (s.seam.TryGetValue(((long)(cx + dx) << 32) ^ (uint)(cy + dy), out var acc)) { sum += acc.sum; n += acc.n; }
            if (n > 0) { value = sum / n; return true; }
        }
        value = default;
        return false;
    }

    /// <summary>Lightmap texels on surfaces in front of p's opening (floor, walls, ceiling running through it).</summary>
    static Side Collect(Portal p)
    {
        var side = new Side { portal = p };
        Transform pt = p.transform;
        float hx = p.size.x * 0.5f + 0.4f, hy = p.size.y * 0.5f + 0.4f;
        Vector3 f = pt.forward;
        var region = new Bounds(pt.position + f * (StitchDistance * 0.5f), Vector3.zero);
        foreach (var c in new[] { new Vector3(-hx, -hy, -0.1f), new Vector3(hx, hy, StitchDistance + 0.1f), new Vector3(-hx, hy, 0), new Vector3(hx, -hy, StitchDistance) })
            region.Encapsulate(pt.TransformPoint(c));
        region.Expand(0.2f);

        var lightmaps = LightmapSettings.lightmaps;
        foreach (var r in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if (!r.enabled || r.lightmapIndex < 0 || r.lightmapIndex >= lightmaps.Length) continue;
            if (!GameObjectUtility.GetStaticEditorFlags(r.gameObject).HasFlag(StaticEditorFlags.ContributeGI)) continue;
            if (!r.bounds.Intersects(region)) continue;
            var mf = r.GetComponent<MeshFilter>();
            Mesh mesh = mf ? mf.sharedMesh : null;
            if (!mesh) continue;
            Vector3[] v = mesh.vertices;
            Vector3[] nrm = mesh.normals;
            Vector2[] uv = mesh.uv2 != null && mesh.uv2.Length == v.Length ? mesh.uv2 : mesh.uv;
            if (uv == null || uv.Length != v.Length) continue;
            int[] tri = mesh.triangles;
            Matrix4x4 toLocal = pt.worldToLocalMatrix * r.transform.localToWorldMatrix;
            Matrix4x4 nToLocal = toLocal.inverse.transpose;
            Vector4 so = r.lightmapScaleOffset;
            Texture2D lmTex = lightmaps[r.lightmapIndex].lightmapColor;
            int W = lmTex.width, H = lmTex.height;

            for (int i = 0; i < tri.Length; i += 3)
            {
                Vector3 a = toLocal.MultiplyPoint3x4(v[tri[i]]), b = toLocal.MultiplyPoint3x4(v[tri[i + 1]]), c = toLocal.MultiplyPoint3x4(v[tri[i + 2]]);
                // quick reject: triangle entirely outside the front region
                if (Mathf.Max(a.z, b.z, c.z) < -0.05f || Mathf.Min(a.z, b.z, c.z) > StitchDistance) continue;
                if (Mathf.Min(a.x, b.x, c.x) > hx || Mathf.Max(a.x, b.x, c.x) < -hx) continue;
                if (Mathf.Min(a.y, b.y, c.y) > hy || Mathf.Max(a.y, b.y, c.y) < -hy) continue;
                // only surfaces that run through the plane (floor/walls/ceiling), not ones facing the opening
                Vector3 n = nrm != null && nrm.Length == v.Length
                    ? nToLocal.MultiplyVector(nrm[tri[i]] + nrm[tri[i + 1]] + nrm[tri[i + 2]]).normalized
                    : Vector3.Cross(b - a, c - a).normalized;
                if (Mathf.Abs(n.z) > 0.4f) continue;

                Vector2 A = Lm(uv[tri[i]], so, W, H), B = Lm(uv[tri[i + 1]], so, W, H), C = Lm(uv[tri[i + 2]], so, W, H);
                int x0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(A.x, B.x, C.x))), x1 = Mathf.Min(W - 1, Mathf.CeilToInt(Mathf.Max(A.x, B.x, C.x)));
                int y0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(A.y, B.y, C.y))), y1 = Mathf.Min(H - 1, Mathf.CeilToInt(Mathf.Max(A.y, B.y, C.y)));
                float area = (B.x - A.x) * (C.y - A.y) - (C.x - A.x) * (B.y - A.y);
                if (Mathf.Abs(area) < 1e-8f) continue;
                for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    var P = new Vector2(x + 0.5f, y + 0.5f);
                    float w0 = ((B.x - P.x) * (C.y - P.y) - (C.x - P.x) * (B.y - P.y)) / area;
                    float w1 = ((C.x - P.x) * (A.y - P.y) - (A.x - P.x) * (C.y - P.y)) / area;
                    float w2 = 1f - w0 - w1;
                    if (w0 < -0.01f || w1 < -0.01f || w2 < -0.01f) continue;
                    Vector3 local = a * w0 + b * w1 + c * w2;
                    if (local.z < 0f || local.z > StitchDistance) continue;
                    if (Mathf.Abs(local.x) > hx || Mathf.Abs(local.y) > hy) continue;
                    side.texels.Add(new Texel { lm = r.lightmapIndex, x = x, y = y, local = local });
                }
            }
        }
        return side;
    }

    static Vector2 Lm(Vector2 uv, Vector4 so, int W, int H) => new Vector2((uv.x * so.x + so.z) * W, (uv.y * so.y + so.w) * H);

    /// <summary>Copies gains into untouched neighbouring texels (chart padding) so bilinear filtering stays consistent.</summary>
    static void Dilate(Dictionary<int, Vector3> map, int W, int H, int iterations)
    {
        for (int it = 0; it < iterations; it++)
        {
            var add = new Dictionary<int, Vector3>();
            foreach (var kv in map)
            {
                int x = kv.Key % W, y = kv.Key / W;
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= W || ny >= H) continue;
                    int k = ny * W + nx;
                    if (!map.ContainsKey(k) && !add.ContainsKey(k)) add[k] = kv.Value;
                }
            }
            foreach (var kv in add) map[kv.Key] = kv.Value;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Minimal OpenEXR scanline reader/writer for Unity's lightmaps: half-float channels, NO or ZIP(S) compression.
    // ---------------------------------------------------------------------------------------------
    internal class ExrImage
    {
        public int width, height;
        byte[] header;                 // original header bytes (attributes + terminator)
        int compressionOffset;         // byte offset of the compression attribute's value in header
        string[] channels;             // in file order (alphabetical, e.g. A B G R)
        int[] types;                   // 1 = half, 2 = float
        float[][] data;                // per channel, row-major from the TOP row (EXR order)

        public Vector3 Get(int x, int yUp)
        {
            int i = (height - 1 - yUp) * width + x;
            return new Vector3(Chan("R")[i], Chan("G")[i], Chan("B")[i]);
        }

        public void Set(int x, int yUp, Vector3 c)
        {
            int i = (height - 1 - yUp) * width + x;
            Chan("R")[i] = c.x;
            Chan("G")[i] = c.y;
            Chan("B")[i] = c.z;
        }

        /// <summary>Bilinear sample at lightmap UV (v up), clamped to the image.</summary>
        public Vector3 SampleUV(Vector2 uv)
        {
            float fx = uv.x * width - 0.5f, fy = uv.y * height - 0.5f;
            int x0 = Mathf.Clamp(Mathf.FloorToInt(fx), 0, width - 1), y0 = Mathf.Clamp(Mathf.FloorToInt(fy), 0, height - 1);
            int x1 = Mathf.Min(x0 + 1, width - 1), y1 = Mathf.Min(y0 + 1, height - 1);
            float tx = Mathf.Clamp01(fx - x0), ty = Mathf.Clamp01(fy - y0);
            return Vector3.Lerp(Vector3.Lerp(Get(x0, y0), Get(x1, y0), tx), Vector3.Lerp(Get(x0, y1), Get(x1, y1), tx), ty);
        }

        float[] Chan(string n) => data[Array.IndexOf(channels, n)];
        int Bytes(int c) => types[c] == 1 ? 2 : 4;

        internal static ExrImage Load(string path)
        {
            byte[] d = File.ReadAllBytes(path);
            if (BitConverter.ToInt32(d, 0) != 20000630) throw new Exception("not an EXR: " + path);
            var img = new ExrImage();
            int p = 8, compression = -1;
            var chans = new List<(string name, int type)>();
            int xMin = 0, yMin = 0, xMax = 0, yMax = 0;
            while (d[p] != 0)
            {
                string name = ReadZ(d, ref p);
                ReadZ(d, ref p); // type
                int size = BitConverter.ToInt32(d, p);
                p += 4;
                if (name == "compression") { compression = d[p]; img.compressionOffset = p; }
                else if (name == "dataWindow")
                {
                    xMin = BitConverter.ToInt32(d, p); yMin = BitConverter.ToInt32(d, p + 4);
                    xMax = BitConverter.ToInt32(d, p + 8); yMax = BitConverter.ToInt32(d, p + 12);
                }
                else if (name == "channels")
                {
                    int q = p;
                    while (d[q] != 0)
                    {
                        string cn = ReadZ(d, ref q);
                        int pt = BitConverter.ToInt32(d, q);
                        q += 16;
                        chans.Add((cn, pt));
                    }
                }
                p += size;
            }
            p++; // header terminator
            img.header = new byte[p];
            Array.Copy(d, img.header, p);
            img.width = xMax - xMin + 1;
            img.height = yMax - yMin + 1;
            foreach (var c in chans) if (c.type != 1 && c.type != 2) throw new Exception("unsupported EXR channel type: " + path);
            if (compression != 0 && compression != 2 && compression != 3) throw new Exception($"unsupported EXR compression {compression}: {path}");
            img.channels = chans.ConvertAll(c => c.name).ToArray();
            img.types = chans.ConvertAll(c => c.type).ToArray();
            img.data = new float[chans.Count][];
            for (int c = 0; c < chans.Count; c++) img.data[c] = new float[img.width * img.height];

            int linesPerBlock = compression == 3 ? 16 : 1;
            int blocks = (img.height + linesPerBlock - 1) / linesPerBlock;
            int rowBytes = 0;
            for (int c = 0; c < chans.Count; c++) rowBytes += img.width * img.Bytes(c);
            for (int bIdx = 0; bIdx < blocks; bIdx++)
            {
                long off = BitConverter.ToInt64(d, p + bIdx * 8);
                int y = BitConverter.ToInt32(d, (int)off) - yMin;
                int size = BitConverter.ToInt32(d, (int)off + 4);
                int lines = Math.Min(linesPerBlock, img.height - y);
                int raw = rowBytes * lines;
                byte[] block;
                if (compression == 0 || size == raw)
                {
                    block = new byte[raw];
                    Array.Copy(d, (int)off + 8, block, 0, raw);
                }
                else
                {
                    var z = new byte[raw];
                    using (var ms = new MemoryStream(d, (int)off + 8 + 2, size - 2)) // skip the 2-byte zlib header
                    using (var ds = new DeflateStream(ms, CompressionMode.Decompress))
                    {
                        int read = 0;
                        while (read < raw)
                        {
                            int r = ds.Read(z, read, raw - read);
                            if (r <= 0) break;
                            read += r;
                        }
                        if (read != raw) throw new Exception($"EXR block {bIdx} decompressed to {read} of {raw} bytes: {path}");
                    }
                    for (int i = 1; i < raw; i++) z[i] = (byte)(z[i - 1] + z[i] - 128); // predictor
                    block = new byte[raw];
                    int half = (raw + 1) / 2;
                    for (int i = 0; i < raw; i++) block[i] = (i & 1) == 0 ? z[i / 2] : z[half + i / 2]; // de-interleave
                }
                int src = 0;
                for (int l = 0; l < lines; l++)
                for (int c = 0; c < chans.Count; c++)
                {
                    int dst = (y + l) * img.width;
                    if (img.types[c] == 1)
                    {
                        for (int x = 0; x < img.width; x++, src += 2)
                            img.data[c][dst + x] = Mathf.HalfToFloat((ushort)(block[src] | (block[src + 1] << 8)));
                    }
                    else
                    {
                        for (int x = 0; x < img.width; x++, src += 4)
                            img.data[c][dst + x] = BitConverter.ToSingle(block, src);
                    }
                }
            }
            return img;
        }

        /// <summary>Writes the image back uncompressed (same header and channel types, compression set to NONE).</summary>
        public void Save(string path)
        {
            byte[] hdr = (byte[])header.Clone();
            hdr[compressionOffset] = 0;
            int rowBytes = 0;
            for (int c = 0; c < channels.Length; c++) rowBytes += width * Bytes(c);
            string tmp = Path.Combine(Path.GetFullPath("Temp"), Path.GetFileName(path) + ".stitch-tmp"); // outside Assets: no stray import
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(hdr);
                long first = fs.Position + 8L * height;
                for (int y = 0; y < height; y++) bw.Write(first + (long)y * (8 + rowBytes));
                var row = new byte[rowBytes];
                for (int y = 0; y < height; y++)
                {
                    int o = 0;
                    for (int c = 0; c < channels.Length; c++)
                    {
                        float[] ch = data[c];
                        int src = y * width;
                        if (types[c] == 1)
                        {
                            for (int x = 0; x < width; x++, o += 2)
                            {
                                ushort h = Mathf.FloatToHalf(ch[src + x]);
                                row[o] = (byte)h;
                                row[o + 1] = (byte)(h >> 8);
                            }
                        }
                        else
                        {
                            for (int x = 0; x < width; x++, o += 4)
                            {
                                byte[] b = BitConverter.GetBytes(ch[src + x]);
                                row[o] = b[0]; row[o + 1] = b[1]; row[o + 2] = b[2]; row[o + 3] = b[3];
                            }
                        }
                    }
                    bw.Write(y);
                    bw.Write(rowBytes);
                    bw.Write(row);
                }
            }
            File.Copy(tmp, path, true); // replace in place (no rename across the asset folder)
            File.Delete(tmp);
        }

        static string ReadZ(byte[] d, ref int p)
        {
            int s = p;
            while (d[p] != 0) p++;
            string r = System.Text.Encoding.ASCII.GetString(d, s, p - s);
            p++;
            return r;
        }
    }
}
