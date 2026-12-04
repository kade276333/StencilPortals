using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Portals
{
    /// <summary>
    /// Arms through portals: while a player's hand (or head) is in a portal's zone, a visual-only clone of
    /// that player's rig hierarchy (IPortalRig) is posed at the partner portal through PortalToPartner. Runs on every
    /// client for every player (local and remote). Ghosts only copy Transforms and renderers; no colliders,
    /// rigidbodies, scripts, audio or network components ever exist on them.
    /// </summary>
    public class PortalGhosts
    {
        /// <summary>Zone around an opening: this far in front of and behind the plane.</summary>
        public float zoneFront = 1.5f;
        public float zoneBack = 1.5f;
        /// <summary>Zone extends this far past the opening's edges (elbows, hand radius).</summary>
        public float zoneMargin = 0.5f;

        readonly List<GhostRig> active = new List<GhostRig>();
        Vector3 eye;
        int selfVisibleLayer;
        /// <summary>The ghost copy of your own head is never drawn this close to your eyes (m).</summary>
        const float SelfHideRadius = 0.5f;

        static int s_PlayerLayer = -2;
        static int PlayerLayer()
        {
            if (s_PlayerLayer == -2) s_PlayerLayer = LayerMask.NameToLayer("Player");
            return s_PlayerLayer;
        }
        readonly Dictionary<Component, List<GhostRig>> pool = new Dictionary<Component, List<GhostRig>>();
        readonly List<Component> deadKeys = new List<Component>();
        Transform container;

        public int ActiveCount => active.Count;

        internal void Tick(PortalSystem system)
        {
            for (int i = 0; i < active.Count; i++) active[i].used = false;

            // your eyes: the ghost copy of your own head is never drawn near them (crossing frame: it sits exactly there)
            Camera cam = system.renderCamera != null ? system.renderCamera : Camera.main;
            eye = cam != null ? cam.transform.position : new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            selfVisibleLayer = system.ownGhostHeadInNormalView ? PlayerLayer() : -1;

            IReadOnlyList<Portal> portals = PortalSystem.Portals;
            IReadOnlyList<IPortalRig> players = PortalSystem.Rigs;
            for (int n = 0; n < players.Count; n++)
            {
                IPortalRig np = players[n];
                if (np == null || (np is Object npo && npo == null) || !np.RigGhostEnabled) continue;
                Transform root = np.RigRoot;
                if (root == null || !root.gameObject.activeInHierarchy) continue;
                Transform head = np.RigHead, left = np.RigLeftHand, right = np.RigRightHand;
                if (head == null || left == null || right == null) continue;

                for (int i = 0; i < portals.Count; i++)
                {
                    Portal p = portals[i];
                    if (!p.IsLinked) continue;
                    Matrix4x4 w2l = p.transform.worldToLocalMatrix;
                    if (!InZone(p, w2l.MultiplyPoint3x4(left.position))
                        && !InZone(p, w2l.MultiplyPoint3x4(right.position))
                        && !InZone(p, w2l.MultiplyPoint3x4(head.position)))
                        continue;

                    GhostRig g = Acquire(root, root, p);
                    if (g == null) continue;
                    g.used = true;
                    // your own head's ghost is hidden by where the head is, not where its renderer's object sits
                    // (the eyes are a skinned mesh whose transform is down at the model's root)
                    if (!g.Sync(p.PortalToPartner, eye, selfVisibleLayer, head.position)) Discard(g); // hierarchy changed: rebuild next time
                }
            }

            // grabbables straddling an opening (held or free): the part behind the plane shows at the partner
            IReadOnlyList<IPortalTraveller> items = PortalSystem.Travellers;
            for (int n = 0; n < items.Count; n++)
            {
                IPortalTraveller item = items[n];
                if (item == null || (item is Object io && io == null)) continue;
                Transform itemRoot = item.TravellerRoot;
                if (itemRoot == null || !itemRoot.gameObject.activeInHierarchy) continue;
                Vector3 centre = item.PortalCentre;
                float r = item.PortalRadius;
                // held all the way through: the line from the holder's head to it passes through that opening
                Portal heldThrough = null;
                Transform holderHead = item.HolderHead;
                if (holderHead != null) PortalSystem.FindEntry(holderHead.position, centre, out heldThrough, out _);
                for (int i = 0; i < portals.Count; i++)
                {
                    Portal p = portals[i];
                    if (!p.IsLinked) continue;
                    Vector3 local = p.transform.worldToLocalMatrix.MultiplyPoint3x4(centre);
                    bool straddling = Mathf.Abs(local.z) <= r && p.InsideRect(local, r);
                    if (!straddling && p != heldThrough) continue;

                    GhostRig g = Acquire(itemRoot, itemRoot, p);
                    if (g == null) continue;
                    g.used = true;
                    if (!g.Sync(p.PortalToPartner, eye, selfVisibleLayer, null)) Discard(g);
                }
            }

            for (int i = active.Count - 1; i >= 0; i--)
                if (!active[i].used) Release(active[i]);

            // players that left: drop their pooled ghosts
            deadKeys.Clear();
            foreach (var kv in pool)
                if (kv.Key == null) deadKeys.Add(kv.Key);
            for (int i = 0; i < deadKeys.Count; i++)
            {
                foreach (GhostRig g in pool[deadKeys[i]]) g.Destroy();
                pool.Remove(deadKeys[i]);
            }
        }

        bool InZone(Portal p, Vector3 local)
        {
            return local.z <= zoneFront && local.z >= -zoneBack && p.InsideRect(local, zoneMargin);
        }

        GhostRig Acquire(Component owner, Transform root, Portal p)
        {
            for (int i = 0; i < active.Count; i++)
                if (active[i].owner == owner && active[i].portal == p) return active[i];

            if (!pool.TryGetValue(owner, out List<GhostRig> free))
            {
                free = new List<GhostRig>(1);
                pool.Add(owner, free);
            }
            GhostRig g;
            if (free.Count > 0)
            {
                g = free[free.Count - 1];
                free.RemoveAt(free.Count - 1);
            }
            else
            {
                if (container == null)
                {
                    // scene root at identity, so ghost world poses aren't affected by any parent transform
                    var go = new GameObject("Portal Ghosts") { hideFlags = HideFlags.DontSave };
                    container = go.transform;
                }
                g = GhostRig.Build(owner, root, container);
                if (g == null) return null;
            }
            g.SetPortal(p);
            g.SetActive(true);
            active.Add(g);
            return g;
        }

        /// <summary>Stencil refs are reassigned at runtime; re-tag self-head copies with their portal's current bit.</summary>
        internal void RefreshSelfBits()
        {
            for (int i = 0; i < active.Count; i++) active[i].SetPortal(active[i].portal);
        }

        void Release(GhostRig g)
        {
            active.Remove(g);
            g.SetActive(false);
            g.portal = null;
            if (g.owner != null && pool.TryGetValue(g.owner, out List<GhostRig> free)) free.Add(g);
            else g.Destroy();
        }

        void Discard(GhostRig g)
        {
            active.Remove(g);
            g.Destroy();
        }

        internal void DestroyAll()
        {
            foreach (GhostRig g in active) g.Destroy();
            active.Clear();
            foreach (var kv in pool)
                foreach (GhostRig g in kv.Value) g.Destroy();
            pool.Clear();
            if (container != null) Object.Destroy(container.gameObject);
            container = null;
        }

        /// <summary>One visual clone of a rig / traveller hierarchy.</summary>
        sealed class GhostRig
        {
            public Component owner;
            public Portal portal;
            public bool used;

            Transform srcRoot;
            GameObject root;
            // paired arrays, index 0 is the root
            Transform[] src, dst;
            GameObject[] srcGo, dstGo;
            Transform[] srcParent; // to detect re-parenting (ragdoll)
            Renderer[] srcR, dstR;
            MeshFilter[] srcMf, dstMf;
            SkinnedMeshRenderer[] srcSmr, dstSmr;
            Renderer[] selfRenderers; // copies of your own (self-only) head

            /// <summary>
            /// Your own head's copy sits exactly at the eye of the view through this ghost's portal, so it carries that
            /// portal's rendering-layer bit and that view filters it out. Other portal views still draw it.
            /// </summary>
            public void SetPortal(Portal p)
            {
                portal = p;
                if (selfRenderers == null || p == null) return;
                // only that bit: rendering-layer filtering draws a renderer if ANY of its bits match
                uint bit = PortalSystem.GhostSelfBit(p.stencilRef);
                foreach (Renderer r in selfRenderers)
                    if (r != null) r.renderingLayerMask = bit;
            }
            readonly List<Material> mats = new List<Material>(4);

            public static GhostRig Build(Component owner, Transform rootT, Transform container)
            {
                var renderers = rootT.GetComponentsInChildren<Renderer>(true);

                // which transforms the ghost needs: renderers, skinning bones, and their ancestors
                var needed = new HashSet<Transform>();
                var keptR = new List<Renderer>();
                foreach (Renderer r in renderers)
                {
                    bool isSmr = r is SkinnedMeshRenderer;
                    bool isMesh = r is MeshRenderer && r.TryGetComponent(out MeshFilter _);
                    if (!isSmr && !isMesh) continue;
                    if (r.GetComponent("TextMeshPro") != null) continue; // 3D text (name tags) faces the viewer; skip (by name: no TMP dependency)
                    if (r.GetComponentInParent<Canvas>(true) != null) continue;
                    keptR.Add(r);
                    MarkWithAncestors(r.transform, rootT, needed);
                    if (r is SkinnedMeshRenderer smr)
                    {
                        if (smr.rootBone != null) MarkWithAncestors(smr.rootBone, rootT, needed);
                        foreach (Transform b in smr.bones)
                            if (b != null) MarkWithAncestors(b, rootT, needed);
                    }
                }
                if (keptR.Count == 0) return null;

                var g = new GhostRig { owner = owner, srcRoot = rootT };
                var srcList = new List<Transform>();
                var dstList = new List<Transform>();
                var map = new Dictionary<Transform, Transform>();

                g.root = new GameObject($"Ghost ({rootT.name})") { hideFlags = HideFlags.DontSave };
                g.root.SetActive(false);
                Transform gr = g.root.transform;
                gr.SetParent(container, false);
                gr.localScale = rootT.lossyScale;
                g.root.layer = rootT.gameObject.layer;
                map[rootT] = gr;
                srcList.Add(rootT);
                dstList.Add(gr);

                // GetComponentsInChildren is depth-first, so parents come before children
                foreach (Transform t in rootT.GetComponentsInChildren<Transform>(true))
                {
                    if (t == rootT || !needed.Contains(t)) continue;
                    var go = new GameObject(t.name) { hideFlags = HideFlags.DontSave };
                    go.layer = t.gameObject.layer;
                    Transform d = go.transform;
                    d.SetParent(map[t.parent], false);
                    t.GetLocalPositionAndRotation(out Vector3 lp, out Quaternion lr);
                    d.SetLocalPositionAndRotation(lp, lr);
                    d.localScale = t.localScale;
                    go.SetActive(t.gameObject.activeSelf);
                    map[t] = d;
                    srcList.Add(t);
                    dstList.Add(d);
                }

                g.src = srcList.ToArray();
                g.dst = dstList.ToArray();
                g.srcGo = new GameObject[g.src.Length];
                g.dstGo = new GameObject[g.src.Length];
                g.srcParent = new Transform[g.src.Length];
                for (int i = 0; i < g.src.Length; i++)
                {
                    g.srcGo[i] = g.src[i].gameObject;
                    g.dstGo[i] = g.dst[i].gameObject;
                    g.srcParent[i] = g.src[i].parent;
                }

                var selfR = new List<Renderer>();
                var sR = new List<Renderer>(); var dR = new List<Renderer>();
                var sMf = new List<MeshFilter>(); var dMf = new List<MeshFilter>();
                var sSmr = new List<SkinnedMeshRenderer>(); var dSmr = new List<SkinnedMeshRenderer>();
                foreach (Renderer r in keptR)
                {
                    GameObject target = map[r.transform].gameObject;
                    Renderer copy;
                    if (r is SkinnedMeshRenderer smr)
                    {
                        var c = target.AddComponent<SkinnedMeshRenderer>();
                        c.sharedMesh = smr.sharedMesh;
                        Transform[] bones = smr.bones;
                        var mapped = new Transform[bones.Length];
                        for (int i = 0; i < bones.Length; i++)
                            mapped[i] = bones[i] != null && map.TryGetValue(bones[i], out Transform mb) ? mb : null;
                        c.bones = mapped;
                        c.rootBone = smr.rootBone != null && map.TryGetValue(smr.rootBone, out Transform rb) ? rb : null;
                        c.localBounds = smr.localBounds;
                        c.quality = smr.quality;
                        // Real bounds every frame: often only an arm comes out of the exit portal while the body sits
                        // behind it, and the original's fixed bounds (around the body) would cull the whole ghost.
                        c.updateWhenOffscreen = true;
                        c.skinnedMotionVectors = false;
                        sSmr.Add(smr); dSmr.Add(c);
                        copy = c;
                    }
                    else
                    {
                        var mf = r.GetComponent<MeshFilter>();
                        var cmf = target.AddComponent<MeshFilter>();
                        cmf.sharedMesh = mf.sharedMesh;
                        sMf.Add(mf); dMf.Add(cmf);
                        copy = target.AddComponent<MeshRenderer>();
                    }
                    r.GetSharedMaterials(g.mats);
                    copy.SetSharedMaterials(g.mats);
                    copy.shadowCastingMode = ShadowCastingMode.Off; // no realtime shadows in portal views
                    copy.receiveShadows = r.receiveShadows;
                    copy.lightProbeUsage = r.lightProbeUsage;
                    copy.reflectionProbeUsage = r.reflectionProbeUsage;
                    copy.renderingLayerMask = r.renderingLayerMask;
                    // the local player's hidden head: remembered so SetPortal can keep it out of its own portal's view
                    if ((PortalSystem.SelfOnlyMask & (1 << r.gameObject.layer)) != 0) selfR.Add(copy);
                    copy.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
                    // the ghost's body is usually inside the wall behind the exit portal: baked occlusion would hide it
                    copy.allowOcclusionWhenDynamic = false;
                    copy.enabled = r.enabled;
                    sR.Add(r); dR.Add(copy);
                }
                g.srcR = sR.ToArray(); g.dstR = dR.ToArray();
                g.srcMf = sMf.ToArray(); g.dstMf = dMf.ToArray();
                g.srcSmr = sSmr.ToArray(); g.dstSmr = dSmr.ToArray();
                g.selfRenderers = selfR.ToArray();
                return g;
            }

            static void MarkWithAncestors(Transform t, Transform root, HashSet<Transform> needed)
            {
                for (; t != null && t != root; t = t.parent)
                    if (!needed.Add(t)) return; // ancestors already marked
            }

            public void SetActive(bool on)
            {
                if (root != null && root.activeSelf != on) root.SetActive(on);
            }

            /// <summary>Pose the ghost at T * original. Returns false if the original's hierarchy changed.</summary>
            static MaterialPropertyBlock ghostBlock;

            public bool Sync(Matrix4x4 T, Vector3 eye, int selfVisibleLayer, Vector3? selfAnchor)
            {
                // one test for every self-only part: is this ghost's head at your eyes?
                ghostBlock ??= new MaterialPropertyBlock();
                bool anchorNearEye = selfAnchor.HasValue && (T.MultiplyPoint3x4(selfAnchor.Value) - eye).sqrMagnitude < SelfHideRadius * SelfHideRadius;
                if (srcRoot == null || root == null) return false;
                for (int i = 1; i < src.Length; i++)
                    if (src[i] == null || src[i].parent != srcParent[i]) return false;

                root.transform.SetPositionAndRotation(T.MultiplyPoint3x4(srcRoot.position), T.rotation * srcRoot.rotation);

                for (int i = 1; i < src.Length; i++)
                {
                    bool on = srcGo[i].activeSelf;
                    if (dstGo[i].activeSelf != on) dstGo[i].SetActive(on);
                    if (!on) continue;
                    src[i].GetLocalPositionAndRotation(out Vector3 lp, out Quaternion lr);
                    dst[i].SetLocalPositionAndRotation(lp, lr);
                    Vector3 ls = src[i].localScale;
                    if (dst[i].localScale != ls) dst[i].localScale = ls;
                    // Your own head (self-only layer): the ghost copy is what comes out of the exit portal, so the
                    // normal view shows it, except within SelfHideRadius of your eyes, where it keeps the hidden
                    // layer. The view through this ghost's own portal never draws it (SetPortal).
                    int layer = srcGo[i].layer;
                    if (selfVisibleLayer >= 0 && (PortalSystem.SelfOnlyMask & (1 << layer)) != 0
                        && (selfAnchor.HasValue ? !anchorNearEye : (dst[i].position - eye).sqrMagnitude >= SelfHideRadius * SelfHideRadius))
                        layer = selfVisibleLayer;
                    if (dstGo[i].layer != layer) dstGo[i].layer = layer;
                }

                for (int i = 0; i < srcR.Length; i++)
                {
                    Renderer s = srcR[i], d = dstR[i];
                    if (s == null) continue;
                    if (d.enabled != s.enabled) d.enabled = s.enabled;
                    // per-renderer values (blood on your hand, ESP tint): the ghost half has to show the same
                    if (s.HasPropertyBlock())
                    {
                        s.GetPropertyBlock(ghostBlock);
                        d.SetPropertyBlock(ghostBlock);
                    }
                    else if (d.HasPropertyBlock()) d.SetPropertyBlock(null);
                    // cosmetics / colour material swaps (sharedMaterial doesn't allocate)
                    if (d.sharedMaterial != s.sharedMaterial)
                    {
                        s.GetSharedMaterials(mats);
                        d.SetSharedMaterials(mats);
                    }
                }
                for (int i = 0; i < srcMf.Length; i++)
                    if (srcMf[i] != null && dstMf[i].sharedMesh != srcMf[i].sharedMesh) dstMf[i].sharedMesh = srcMf[i].sharedMesh;
                for (int i = 0; i < srcSmr.Length; i++)
                {
                    SkinnedMeshRenderer s = srcSmr[i], d = dstSmr[i];
                    if (s == null) continue;
                    if (d.sharedMesh != s.sharedMesh) d.sharedMesh = s.sharedMesh;
                    Mesh m = s.sharedMesh;
                    int shapes = m != null ? m.blendShapeCount : 0;
                    for (int b = 0; b < shapes; b++)
                    {
                        float w = s.GetBlendShapeWeight(b);
                        if (d.GetBlendShapeWeight(b) != w) d.SetBlendShapeWeight(b, w);
                    }
                }
                return true;
            }

            public void Destroy()
            {
                if (root != null) Object.Destroy(root);
                root = null;
            }
        }
    }
}
