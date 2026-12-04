using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Portals
{
    /// <summary>
    /// Registry of portals plus the per-frame work: which portals get a view this frame and their culling
    /// results (beginCameraRendering), the head-crossing teleport and ghost rigs (onBeforeRender).
    /// One per scene.
    /// </summary>
    [ExecuteAlways, DisallowMultipleComponent, DefaultExecutionOrder(-100)]
    public partial class PortalSystem : MonoBehaviour
    {
        public static PortalSystem Instance { get; private set; }

        static readonly List<Portal> s_Portals = new List<Portal>();
        public static IReadOnlyList<Portal> Portals => s_Portals;
        public static bool HasPortals => s_Portals.Count > 0;

        internal static void Register(Portal p) { if (!s_Portals.Contains(p)) s_Portals.Add(p); }
        internal static void Unregister(Portal p) { s_Portals.Remove(p); }

        [Header("Rendering")]
        [Tooltip("Camera that gets portal views. Empty = Camera.main. Other cameras see the doorway sky/fill only.")]
        public Camera renderCamera;

        [Tooltip("Portal views per frame. Further visible portals show only their sky/fill.")]
        [Range(0, 4)] public int maxPortalViews = 2;

        [Tooltip("Skip portals whose doorway is hidden behind level geometry (raycasts from the head to points across the " +
                 "opening; any clear ray counts as visible). Hidden portals are only drawn if the view budget has room left.")]
        public bool occlusionTest = true;

        [Tooltip("Layers that can hide a portal. Empty = everything except PortalMask, Player, Ignore Raycast, UI and the " +
                 "self-only layers. Colliders on rigidbodies (props, players) never hide portals.")]
        public LayerMask occluderLayers;

        [Tooltip("Within this distance a portal is never treated as hidden.")]
        public float occlusionMinDistance = 1.5f;

        [Tooltip("Debug: destination = the portal itself, no oblique projection. The doorway must look exactly like the scene behind it in both eyes.")]
        public bool debugIdentity;

        [Tooltip("Debug: masks, stencil and fill only (Phase 2 check). Doorways show the sky/fill.")]
        public bool disableViews;

        [Tooltip("Layers the main camera skips but portal views draw: your own head (on 'Cull'), so you can see yourself " +
                 "through portals. Empty = the 'Cull' layer.")]
        public LayerMask selfOnlyLayers;

        /// <summary>
        /// Rendering-layer bits 24-30 (one per stencil ref 1-7) on the ghost copy of your own head: the view through that
        /// portal filters it out (the copy sits at that view's eye); other portal views draw it.
        /// </summary>
        public const uint GhostSelfBitsAll = 0x7Fu << 24;
        public static uint GhostSelfBit(int stencilRef) => 1u << (23 + Mathf.Clamp(stencilRef, 1, 7));

        static int s_CullLayer = -2;
        internal static int SelfOnlyMask
        {
            get
            {
                if (Instance != null && Instance.selfOnlyLayers.value != 0) return Instance.selfOnlyLayers.value;
                if (s_CullLayer == -2) s_CullLayer = LayerMask.NameToLayer("Cull");
                return s_CullLayer >= 0 ? 1 << s_CullLayer : 0;
            }
        }

        [Tooltip("Show the skybox (Skybox/Cubemap, rotated through the portal) in empty doorway pixels instead of the flat fill colour.")]
        public bool skyFill = true;

        [Tooltip("Oblique near plane sits this far beyond the exit portal's plane. Slightly negative = the part of the " +
                 "destination just behind the exit plane is kept, so an arm through the portal overlaps its real half " +
                 "instead of leaving a seam.")]
        public float clipPlaneOffset = -0.002f;

        [Tooltip("While the virtual eye is closer than this to the exit portal's plane, a view whose oblique projection would " +
                 "leave too little depth precision (peeking up close at a grazing angle) uses a regular projection instead. " +
                 "Keep it below the thickness of the wall/frame around every portal: within it, only the doorway's tunnel lies " +
                 "between the virtual eye and the opening.")]
        public float obliqueFallbackDistance = 0.25f;

        [Tooltip("Minimum depth-buffer steps between surfaces 0.5 m apart at 50 m for the oblique projection to be used.")]
        public float obliqueMinDepthSteps = 500f;

        [Tooltip("Culling planes through the exit opening are pushed out this far (latency / rounding margin).")]
        public float cullPadding = 0.05f;

        [Header("Gameplay")]
        [Tooltip("Ghost rigs for arms reaching through portals, and head-crossing teleports. Play mode only.")]
        public bool enableGameplay = true;

        [Tooltip("The ghost copy of your own head (what comes out of the other portal while your head goes into one) is shown " +
                 "in your normal view, except right at your eyes. Off = it only ever shows through portals.")]
        public bool ownGhostHeadInNormalView = true;

        [Tooltip("After going through a portal, the other portals (black when seen through a portal) fade into their real view over this many seconds.")]
        public float portalFadeInTime = 0.4f;

        [Tooltip("A head step longer than this in one frame (respawn, spectate) is not treated as walking through a portal.")]
        public float maxHeadStepPerFrame = 1.5f;

        public PortalGhosts Ghosts { get; } = new PortalGhosts();

        // ---- per-camera view data, written in beginCameraRendering and read by PortalRendererFeature ----

        internal struct View
        {
            public Portal portal;        // the portal looked through
            public Portal exit;          // its partner (or itself in debugIdentity)
            public Matrix4x4 T;          // PortalToPartner (identity in debugIdentity)
            public Matrix4x4 Tinv;
            public Vector3 exitPosition;
            public Matrix4x4 exitLocalToWorld;
            public Vector3 beyondNormal; // exit plane normal pointing away from the virtual eye
            public bool oblique;
            public int layerMask;        // destination layers actually drawn (no PortalMask)
            public int stencilRef;
            public Vector3 virtualEye;   // centre eye, for sorting
            public Matrix4x4 virtualView;
            public CullingResults cull;
        }

        internal readonly View[] views = new View[4];
        internal int viewCount;
        internal Camera viewCamera;

        /// <summary>Portal views prepared for this camera this frame (empty for every other camera).</summary>
        internal int ViewCountFor(Camera cam) => cam == viewCamera ? viewCount : 0;

        /// <summary>Diagnostics: portal views prepared for the last camera that rendered.</summary>
        public int LastViewCount => viewCount;

        static int s_MaskLayer = -2;
        public static int MaskLayer
        {
            get
            {
                if (s_MaskLayer == -2) s_MaskLayer = LayerMask.NameToLayer(Portal.MaskLayerName);
                return s_MaskLayer;
            }
        }
        public static int MaskLayerMask => MaskLayer >= 0 ? 1 << MaskLayer : 0;

        // scratch, no per-frame allocation
        readonly Plane[][] eyePlanes = { new Plane[6], new Plane[6] };
        readonly Vector3[] eyePos = new Vector3[2];
        readonly Matrix4x4[] eyeViewProj = new Matrix4x4[2];
        readonly List<(float score, Portal portal)> candidates = new List<(float, Portal)>(8);
        Vector3[] clipA = new Vector3[32], clipB = new Vector3[32];
        readonly RaycastHit[] occlusionHits = new RaycastHit[8];
        readonly HashSet<Portal> liveLastFrame = new HashSet<Portal>();
        readonly Vector3[] corners = new Vector3[4];
        readonly Plane[] cullPlanes = new Plane[6];

        static readonly int SkyCubeId = Shader.PropertyToID("_PortalSkyCube");
        static readonly int SkyScaleId = Shader.PropertyToID("_PortalSkyScale");
        static readonly int StencilRefId = Shader.PropertyToID("_StencilRef");
        static readonly int StencilRefFilledId = Shader.PropertyToID("_StencilRefFilled");

        bool skyMode;
        float skyRotation;
        Shader cachedSkyShader;
        bool cachedSkyIsCubemap;
        static readonly HashSet<Portal> s_Validated = new HashSet<Portal>();
        internal static void Revalidate(Portal p) { s_Validated.Remove(p); }

        // cameras with at least one portal mask in view this frame (else the feature records nothing)
        static Camera s_MaskCamera;
        static bool s_MaskVisible;
        internal static bool AnyMaskVisible(Camera cam) => cam == s_MaskCamera && s_MaskVisible;

        void OnEnable()
        {
            if (Instance != null && Instance != this)
            {
                Debug.LogWarning("[PortalSystem] More than one PortalSystem; this one is ignored.", this);
                return;
            }
            Instance = this;
            s_MaskLayer = -2;
            RenderPipelineManager.beginCameraRendering += OnBeginCamera;
            Application.onBeforeRender += OnBeforeRender;
        }

        void OnDisable()
        {
            if (Instance != this) return;
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            Application.onBeforeRender -= OnBeforeRender;
            Ghosts.DestroyAll();
            viewCount = 0;
            viewCamera = null;
            Instance = null;
        }

        // ---------------------------------------------------------------------------------------------
        // Gameplay: after the tracked pose driver (-30000) has written this frame's final head pose and
        // before any camera renders, so the frame that renders already uses the teleported pose.
        // ---------------------------------------------------------------------------------------------

        Vector3 lastHead;
        bool hasLastHead;

        [BeforeRenderOrder(-29000)]
        void OnBeforeRender()
        {
            if (!Application.isPlaying || !enableGameplay) return;
            float step = portalFadeInTime > 0f ? Time.unscaledDeltaTime / portalFadeInTime : 1f;
            for (int i = 0; i < s_Portals.Count; i++)
                if (s_Portals[i].viewFade < 1f) s_Portals[i].viewFade = Mathf.Min(1f, s_Portals[i].viewFade + step);
            TickCrossing();
            Ghosts.Tick(this);
            Camera eyeCam = renderCamera != null ? renderCamera : Camera.main;
            if (eyeCam != null) PortalLighting.UpdateGlobals(s_Portals, eyeCam.transform.position);
        }

        void TickCrossing()
        {
            IPortalPlayer player = LocalPlayer;
            if (player is Object o && o == null) { LocalPlayer = player = null; }
            Transform headT = player?.PortalHead;
            if (headT == null) { hasLastHead = false; return; }

            Vector3 head = headT.position;
            if (hasLastHead && (head - lastHead).sqrMagnitude <= maxHeadStepPerFrame * maxHeadStepPerFrame)
            {
                if (FindEntry(lastHead, head, out Portal p, out _))
                {
                    Matrix4x4 T = p.PortalToPartner;
                    player.OnPortalCrossed(p, T);
                    PortalLighting.OnCrossed(p);    // the shine's light turns with you
                    // portals you only saw through this one (black) are now seen directly: fade them in
                    for (int i = 0; i < s_Portals.Count; i++)
                        if (s_Portals[i] != p && s_Portals[i] != p.partner) s_Portals[i].viewFade = 0f;
                    RaisePlayerCrossed(p, T);
                    head = headT.position;
                }
            }
            lastHead = head;
            hasLastHead = true;
        }

        /// <summary>
        /// The first linked portal whose opening the segment a -> b enters from the front, and where (t in [0, 1]).
        /// </summary>
        public static bool FindEntry(Vector3 a, Vector3 b, out Portal portal, out float t)
        {
            portal = null;
            t = 1f;
            for (int i = 0; i < s_Portals.Count; i++)
            {
                Portal p = s_Portals[i];
                if (!p.IsLinked) continue;
                if (p.SegmentEntersFront(a, b, out float pt) && pt < t)
                {
                    t = pt;
                    portal = p;
                }
            }
            return portal != null;
        }

        /// <summary>Physics.SphereCast that continues through a portal opening into the partner's space.</summary>
        public static bool SphereCast(Vector3 origin, float radius, Vector3 direction, out RaycastHit hit, float maxDistance, int layerMask)
        {
            float len = direction.magnitude;
            if (len < 1e-6f || maxDistance <= 0f)
                return Physics.SphereCast(origin, radius, direction, out hit, maxDistance, layerMask);
            Vector3 dir = direction / len;
            if (FindEntry(origin, origin + dir * maxDistance, out Portal p, out float t))
            {
                float d1 = maxDistance * t;
                if (Physics.SphereCast(origin, radius, dir, out hit, d1, layerMask)) return true;
                Matrix4x4 T = p.PortalToPartner;
                return Physics.SphereCast(T.MultiplyPoint3x4(origin + dir * d1), radius, T.rotation * dir, out hit, maxDistance - d1, layerMask);
            }
            return Physics.SphereCast(origin, radius, dir, out hit, maxDistance, layerMask);
        }

        // ---------------------------------------------------------------------------------------------
        // Rendering: visibility + culling. Render Graph passes get no ScriptableRenderContext, so cull here.
        // ---------------------------------------------------------------------------------------------

        void OnBeginCamera(ScriptableRenderContext context, Camera cam)
        {
            BuildViews(context, cam);
            // Per camera: a portal is "live" only if a view is drawn through it for this camera. Others (scene view,
            // partner disabled/unlinked, out of range, over budget) show the inactive warp in their doorway.
            for (int i = 0; i < s_Portals.Count; i++)
            {
                Portal p = s_Portals[i];
                bool live = false;
                for (int v = 0; v < viewCount && !live; v++) live = views[v].portal == p;
                p.SetLive(live);
            }
        }

        void BuildViews(ScriptableRenderContext context, Camera cam)
        {
            viewCamera = cam;
            viewCount = 0;
            s_MaskCamera = cam;
            s_MaskVisible = false;
            if (s_Portals.Count == 0 || MaskLayer < 0) return;

            UpdateMaskProperties();

            int eyeCount = GetEyes(cam);
            for (int i = 0; i < s_Portals.Count && !s_MaskVisible; i++)
            {
                MeshRenderer mr = s_Portals[i].maskRenderer;
                if (mr == null || !mr.enabled || !mr.gameObject.activeInHierarchy) continue;
                Bounds b = mr.bounds;
                for (int e = 0; e < eyeCount && !s_MaskVisible; e++)
                    s_MaskVisible = GeometryUtility.TestPlanesAABB(eyePlanes[e], b);
            }
            if (!s_MaskVisible) return;

            if (disableViews || maxPortalViews <= 0) return;
            Camera target = renderCamera != null ? renderCamera : Camera.main;
            if (cam != target || cam.cameraType != CameraType.Game) return;

            Vector3 head = cam.transform.position;
            if (Application.isPlaying) AssignStencilRefs(head, eyeCount);

            // 1. visibility: head in front, within range, the opening itself (not its bounding box) on screen in either
            //    eye. Score = on-screen area, so the portal you're looking at wins over one that's merely closer.
            //    Hidden behind geometry: still a candidate, but ranked after every unhidden one.
            candidates.Clear();
            int occluderMask = OccluderMask();
            for (int i = 0; i < s_Portals.Count; i++)
            {
                Portal p = s_Portals[i];
                if (!p.IsLinked || p.maskRenderer == null || !p.maskRenderer.enabled || !p.maskRenderer.gameObject.activeInHierarchy) continue;
                Transform pt = p.transform;
                Vector3 toHead = head - pt.position;
                if (Vector3.Dot(toHead, pt.forward) <= 0f) continue;
                float dist = toHead.magnitude;
                if (dist > p.maxViewDistance) continue;
                float area = 0f;
                for (int e = 0; e < eyeCount; e++) area = Mathf.Max(area, ScreenArea(p, e));
                if (area <= 0f) continue;
                float score = area;
                if (liveLastFrame.Contains(p)) score *= 1.25f; // hysteresis: no flicker between two similar portals
                if (occlusionTest && dist > occlusionMinDistance && IsOccluded(p, head, occluderMask)) score -= 1000f;
                candidates.Add((score, p));
            }
            liveLastFrame.Clear();
            if (candidates.Count == 0) return;

            // 2. budget: biggest on screen first
            candidates.Sort((x, y) => y.score.CompareTo(x.score));
            int budget = Mathf.Min(Mathf.Min(maxPortalViews, views.Length), candidates.Count);
            for (int c = 0; c < budget; c++) liveLastFrame.Add(candidates[c].portal);

            // 3. cull each from its virtual eye
            for (int c = 0; c < budget; c++)
            {
                Portal p = candidates[c].portal;
                if (!cam.TryGetCullingParameters(false, out ScriptableCullingParameters cp)) break;

                View v = default;
                v.portal = p;
                v.exit = debugIdentity ? p : p.partner;
                v.T = debugIdentity ? Matrix4x4.identity : p.PortalToPartner;
                v.Tinv = v.T.inverse;
                v.oblique = !debugIdentity;
                v.stencilRef = p.stencilRef;
                v.layerMask = p.destinationLayers.value & (cam.cullingMask | SelfOnlyMask) & ~MaskLayerMask;
                if (p.hidePlayers)
                {
                    int playerLayer = LayerMask.NameToLayer("Player");
                    v.layerMask &= ~SelfOnlyMask & ~(playerLayer >= 0 ? 1 << playerLayer : 0);
                }

                Transform q = v.exit.transform;
                v.exitPosition = q.position;
                v.exitLocalToWorld = q.localToWorldMatrix;
                v.virtualEye = v.T.MultiplyPoint3x4(head);
                v.virtualView = cam.worldToCameraMatrix * v.Tinv;
                float side = Vector3.Dot(q.forward, v.exitPosition - v.virtualEye);
                v.beyondNormal = side >= 0f ? q.forward : -q.forward;

                cp.origin = v.virtualEye;
                cp.cullingMask = (uint)(v.layerMask | MaskLayerMask);
                cp.cullingOptions &= ~(CullingOptions.ShadowCasters | CullingOptions.OcclusionCull | CullingOptions.NeedsLighting);
                cp.shadowDistance = 0f;
                cp.cullingMatrix = cam.projectionMatrix * v.virtualView;
                LODParameters lod = cp.lodParameters;
                lod.cameraPosition = v.virtualEye;
                cp.lodParameters = lod;

                int planeCount = BuildCullPlanes(v, p, eyeCount);
                cp.cullingPlaneCount = planeCount;
                for (int i = 0; i < planeCount; i++) cp.SetCullingPlane(i, cullPlanes[i]);

                v.cull = context.Cull(ref cp);
                views[viewCount++] = v;
            }
        }

        // ---------------------------------------------------------------------------------------------
        // Automatic stencil refs (play mode): every portal whose mask is on screen gets a unique ref 1-7, nearest
        // first, keeping its current ref when it can so refs (and the ghost self-head bits) rarely change. Mask
        // materials come from a pool of runtime copies, one per ref, so any number of PortalSets works as long as
        // no more than 7 masks are on screen at once.
        // ---------------------------------------------------------------------------------------------

        readonly List<(float dist, Portal portal)> refCandidates = new List<(float, Portal)>(16);
        readonly bool[] refUsed = new bool[8];
        readonly bool[] refKept = new bool[7];
        static readonly Material[] s_RefMaterials = new Material[8];

        void AssignStencilRefs(Vector3 head, int eyeCount)
        {
            refCandidates.Clear();
            for (int i = 0; i < s_Portals.Count; i++)
            {
                Portal p = s_Portals[i];
                MeshRenderer mr = p.maskRenderer;
                if (mr == null || !mr.enabled || !mr.gameObject.activeInHierarchy || mr.sharedMaterial == null) continue;
                Bounds b = mr.bounds;
                bool visible = false;
                for (int e = 0; e < eyeCount && !visible; e++)
                    visible = GeometryUtility.TestPlanesAABB(eyePlanes[e], b);
                if (visible) refCandidates.Add(((head - p.transform.position).sqrMagnitude, p));
            }
            if (refCandidates.Count == 0) return;
            if (refCandidates.Count > 1) refCandidates.Sort((x, y) => x.dist.CompareTo(y.dist));
            int n = Mathf.Min(7, refCandidates.Count);

            System.Array.Clear(refUsed, 0, refUsed.Length);
            for (int i = 0; i < n; i++)
            {
                int r = Mathf.Clamp(refCandidates[i].portal.stencilRef, 1, 7);
                refKept[i] = !refUsed[r];
                refUsed[r] = true;
            }

            bool changed = false;
            int free = 1;
            for (int i = 0; i < n; i++)
            {
                Portal p = refCandidates[i].portal;
                int r = Mathf.Clamp(p.stencilRef, 1, 7);
                if (!refKept[i])
                {
                    while (refUsed[free]) free++; // n <= 7, so a free ref always exists
                    r = free;
                    refUsed[r] = true;
                }
                if (r != p.stencilRef) { p.stencilRef = r; changed = true; }
                ApplyRefMaterial(p, r);
            }
            if (changed) Ghosts.RefreshSelfBits();
        }

        static void ApplyRefMaterial(Portal p, int r)
        {
            Material m = s_RefMaterials[r];
            if (m == null)
            {
                m = new Material(p.maskRenderer.sharedMaterial) { name = "PortalMask_auto" + r, hideFlags = HideFlags.DontSave };
                m.SetFloat(StencilRefId, r);
                m.SetFloat(StencilRefFilledId, r + Portal.FilledBit);
                s_RefMaterials[r] = m;
            }
            if (p.maskRenderer.sharedMaterial != m) p.maskRenderer.sharedMaterial = m;
        }

        /// <summary>Fills eyePos / eyePlanes for this camera. Returns the eye count (2 in stereo).</summary>
        int GetEyes(Camera cam)
        {
            if (cam.stereoEnabled)
            {
                bool ok = true;
                for (int e = 0; e < 2; e++)
                {
                    var eye = (Camera.StereoscopicEye)e;
                    Matrix4x4 view = cam.GetStereoViewMatrix(eye);
                    Matrix4x4 proj = cam.GetStereoProjectionMatrix(eye);
                    if (view == Matrix4x4.identity || proj == Matrix4x4.identity || Mathf.Abs(view.determinant) < 1e-6f) { ok = false; break; }
                    eyePos[e] = view.inverse.GetColumn(3);
                    eyeViewProj[e] = proj * view;
                    GeometryUtility.CalculateFrustumPlanes(eyeViewProj[e], eyePlanes[e]);
                }
                if (ok) return 2;

                // Stereo matrices not available yet: assume a generous IPD around the centre eye and use the
                // camera's culling frustum (covers both eyes in XR), so neither eye's view gets culled short.
                Transform t = cam.transform;
                eyePos[0] = t.position - t.right * 0.04f;
                eyePos[1] = t.position + t.right * 0.04f;
                eyeViewProj[0] = eyeViewProj[1] = cam.cullingMatrix;
                GeometryUtility.CalculateFrustumPlanes(cam.cullingMatrix, eyePlanes[0]);
                System.Array.Copy(eyePlanes[0], eyePlanes[1], 6);
                return 2;
            }
            eyePos[0] = cam.transform.position;
            eyeViewProj[0] = cam.cullingMatrix;
            GeometryUtility.CalculateFrustumPlanes(cam.cullingMatrix, eyePlanes[0]);
            return 1;
        }

        /// <summary>
        /// Fraction of eye e's screen covered by the portal's opening (the quad clipped to the frustum), 0 if it's off
        /// screen. A little margin around the opening so a doorway right at the screen edge still counts.
        /// </summary>
        float ScreenArea(Portal p, int e)
        {
            float hx = p.size.x * 0.5f + 0.05f, hy = p.size.y * 0.5f + 0.05f;
            Matrix4x4 l2w = p.transform.localToWorldMatrix;
            clipA[0] = l2w.MultiplyPoint3x4(new Vector3(-hx, -hy, 0f));
            clipA[1] = l2w.MultiplyPoint3x4(new Vector3(hx, -hy, 0f));
            clipA[2] = l2w.MultiplyPoint3x4(new Vector3(hx, hy, 0f));
            clipA[3] = l2w.MultiplyPoint3x4(new Vector3(-hx, hy, 0f));
            int n = 4;
            Plane[] planes = eyePlanes[e];
            for (int i = 0; i < 6 && n > 0; i++)
            {
                n = ClipPolygon(clipA, n, planes[i], clipB);
                (clipA, clipB) = (clipB, clipA);
            }
            if (n < 3) return 0f;

            // shoelace in NDC (clipped polygon is in front of the eye, so w > 0)
            Matrix4x4 vp = eyeViewProj[e];
            float area = 0f;
            Vector2 prev = ToNdc(vp, clipA[n - 1]);
            for (int i = 0; i < n; i++)
            {
                Vector2 cur = ToNdc(vp, clipA[i]);
                area += prev.x * cur.y - cur.x * prev.y;
                prev = cur;
            }
            // NDC spans 2x2; a sliver still counts as visible
            return Mathf.Max(Mathf.Abs(area) * 0.125f, 1e-5f);
        }

        static Vector2 ToNdc(in Matrix4x4 vp, Vector3 w)
        {
            Vector4 c = vp * new Vector4(w.x, w.y, w.z, 1f);
            float iw = c.w > 1e-6f ? 1f / c.w : 1e6f;
            return new Vector2(c.x * iw, c.y * iw);
        }

        /// <summary>Sutherland-Hodgman: keep the part of the polygon on the plane's positive side.</summary>
        static int ClipPolygon(Vector3[] src, int n, Plane plane, Vector3[] dst)
        {
            int m = 0;
            Vector3 a = src[n - 1];
            float da = plane.GetDistanceToPoint(a);
            for (int i = 0; i < n; i++)
            {
                Vector3 b = src[i];
                float db = plane.GetDistanceToPoint(b);
                if (db >= 0f)
                {
                    if (da < 0f && m < dst.Length) dst[m++] = Vector3.Lerp(a, b, da / (da - db));
                    if (m < dst.Length) dst[m++] = b;
                }
                else if (da >= 0f && m < dst.Length)
                {
                    dst[m++] = Vector3.Lerp(a, b, da / (da - db));
                }
                a = b;
                da = db;
            }
            return m;
        }

        int OccluderMask()
        {
            if (occluderLayers.value != 0) return occluderLayers.value;
            int mask = ~0;
            foreach (string n in new[] { Portal.MaskLayerName, "Player", "Ignore Raycast", "UI" })
            {
                int l = LayerMask.NameToLayer(n);
                if (l >= 0) mask &= ~(1 << l);
            }
            return mask & ~SelfOnlyMask;
        }

        // Sample grid across the opening (local, as a fraction of the half size). Edges are inset a bit so a ray
        // doesn't graze the door frame.
        static readonly Vector2[] s_OcclusionSamples =
        {
            new Vector2(0f, 0f),
            new Vector2(-0.85f, -0.85f), new Vector2(0.85f, -0.85f), new Vector2(0.85f, 0.85f), new Vector2(-0.85f, 0.85f),
            new Vector2(0f, -0.85f), new Vector2(0f, 0.85f), new Vector2(-0.85f, 0f), new Vector2(0.85f, 0f),
            new Vector2(-0.45f, -0.45f), new Vector2(0.45f, -0.45f), new Vector2(0.45f, 0.45f), new Vector2(-0.45f, 0.45f),
        };

        /// <summary>
        /// True only if every ray from the head to a point across the opening is blocked by static level geometry
        /// before reaching the portal plane. Anything on a rigidbody (props, players), triggers, and hits right at the
        /// plane (the wall the portal sits in) don't count, so this errs on the side of "visible".
        /// </summary>
        /// <summary>Diagnostics: would this portal count as hidden behind geometry from this head position?</summary>
        public bool IsPortalOccluded(Portal p, Vector3 head) => IsOccluded(p, head, OccluderMask());

        bool IsOccluded(Portal p, Vector3 head, int mask)
        {
            Matrix4x4 l2w = p.transform.localToWorldMatrix;
            Vector3 n = p.transform.forward;
            float hx = p.size.x * 0.5f, hy = p.size.y * 0.5f;
            for (int i = 0; i < s_OcclusionSamples.Length; i++)
            {
                Vector2 s = s_OcclusionSamples[i];
                Vector3 target = l2w.MultiplyPoint3x4(new Vector3(s.x * hx, s.y * hy, 0f));
                Vector3 d = target - head;
                float len = d.magnitude;
                if (len < 1e-4f) return false;
                d /= len;
                // stop short of the plane by a margin measured along the ray (grazing rays need more)
                float cos = Mathf.Abs(Vector3.Dot(d, n));
                float stop = len - Mathf.Min(0.1f / Mathf.Max(cos, 0.1f), len * 0.5f);
                if (!RayBlocked(head, d, stop, mask)) return false;
            }
            return true;
        }

        bool RayBlocked(Vector3 origin, Vector3 dir, float dist, int mask)
        {
            int count = Physics.RaycastNonAlloc(origin, dir, occlusionHits, dist, mask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
            {
                if (occlusionHits[i].collider.attachedRigidbody == null) return true;
            }
            return false;
        }

        /// <summary>
        /// Planes from the virtual eyes through the exit opening's edges (the more outward of the two eyes per
        /// edge, padded), the exit plane as near, and a far cap at maxViewDistance. Normals point into the volume.
        /// </summary>
        int BuildCullPlanes(in View v, Portal p, int eyeCount)
        {
            Transform q = v.exit.transform;
            Vector3 n = v.beyondNormal;
            int count = 0;

            // near: the exit plane; far: maxViewDistance beyond it
            cullPlanes[count++] = new Plane(n, v.exitPosition);
            cullPlanes[count++] = new Plane(-n, v.exitPosition + n * p.maxViewDistance);

            // edges are only meaningful while every virtual eye is clearly on the near side of the exit plane
            for (int e = 0; e < eyeCount; e++)
            {
                Vector3 ve = v.T.MultiplyPoint3x4(eyePos[e]);
                if (Vector3.Dot(n, v.exitPosition - ve) < 0.05f) return count;
            }

            float hx = v.exit.size.x * 0.5f, hy = v.exit.size.y * 0.5f;
            Matrix4x4 l2w = q.localToWorldMatrix;
            corners[0] = l2w.MultiplyPoint3x4(new Vector3(-hx, -hy, 0f));
            corners[1] = l2w.MultiplyPoint3x4(new Vector3(hx, -hy, 0f));
            corners[2] = l2w.MultiplyPoint3x4(new Vector3(hx, hy, 0f));
            corners[3] = l2w.MultiplyPoint3x4(new Vector3(-hx, hy, 0f));
            Vector3 centre = v.exitPosition;

            for (int i = 0; i < 4; i++)
            {
                Vector3 a = corners[i], b = corners[(i + 1) & 3];
                Plane best = default;
                float bestOut = float.NegativeInfinity;
                for (int e = 0; e < eyeCount; e++)
                {
                    Vector3 ve = v.T.MultiplyPoint3x4(eyePos[e]);
                    Vector3 normal = Vector3.Cross(a - ve, b - ve);
                    if (normal.sqrMagnitude < 1e-10f) continue;
                    normal.Normalize();
                    var plane = new Plane(normal, a);
                    if (plane.GetDistanceToPoint(centre) < 0f) plane.Flip();
                    // the more the inward normal leans along the beyond direction, the wider the wedge past the opening
                    float outward = Vector3.Dot(plane.normal, n);
                    if (outward > bestOut) { bestOut = outward; best = plane; }
                }
                if (float.IsNegativeInfinity(bestOut)) return 2;
                best.distance += cullPadding;
                cullPlanes[count++] = best;
            }
            return count;
        }

        /// <summary>Sky globals and per-portal mask properties (fill colour, sky yaw through the portal).</summary>
        void UpdateMaskProperties()
        {
            Material sky = RenderSettings.skybox;
            skyMode = false;
            Shader skyShader = sky != null ? sky.shader : null;
            if (skyShader != cachedSkyShader)
            {
                cachedSkyShader = skyShader; // Object.name allocates; check once per shader
                cachedSkyIsCubemap = skyShader != null && skyShader.name == "Skybox/Cubemap";
            }
            if (skyFill && cachedSkyIsCubemap && sky.HasProperty("_Tex"))
            {
                Texture tex = sky.GetTexture("_Tex");
                if (tex is Cubemap || (tex != null && tex.dimension == TextureDimension.Cube))
                {
                    skyMode = true;
                    bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
                    Color tint = sky.HasProperty("_Tint") ? sky.GetColor("_Tint") : new Color(0.5f, 0.5f, 0.5f, 0.5f);
                    float exposure = sky.HasProperty("_Exposure") ? sky.GetFloat("_Exposure") : 1f;
                    // Skybox/Cubemap: tex * _Tint * unity_ColorSpaceDouble * _Exposure ([Gamma] exposure)
                    float csDouble = linear ? 4.59479380f : 2f;
                    Color t = linear ? tint.linear : tint;
                    float e = linear ? Mathf.GammaToLinearSpace(exposure) : exposure;
                    Shader.SetGlobalTexture(SkyCubeId, tex);
                    Shader.SetGlobalVector(SkyScaleId, new Vector4(t.r * csDouble * e, t.g * csDouble * e, t.b * csDouble * e, 1f));
                    skyRotation = sky.HasProperty("_Rotation") ? sky.GetFloat("_Rotation") : 0f;
                }
            }

            for (int i = 0; i < s_Portals.Count; i++)
            {
                Portal p = s_Portals[i];
                if (!Application.isPlaying) p.SyncMaskTransform();
                if (p.maskRenderer == null) continue;
                float yaw = 0f;
                if (!debugIdentity && p.IsLinked) yaw = p.PortalToPartner.rotation.eulerAngles.y;
                p.ApplyMaskProperties(skyMode, yaw + skyRotation);
                ValidatePortal(p);
            }
        }

        void ValidatePortal(Portal p)
        {
            if (!s_Validated.Add(p)) return; // once per portal until it changes (OnValidate)
            string problem = null;
            Material m = p.maskRenderer.sharedMaterial;
            Vector3 s = p.transform.lossyScale;
            if (m == null || m.shader == null || m.shader.name != "Hidden/Portal/Mask")
                problem = "mask material must use Hidden/Portal/Mask (PortalMask_N material)";
            else if (!p.maskRenderer.TryGetComponent(out MeshFilter mf) || mf.sharedMesh == null)
                problem = "mask needs a MeshFilter with the PortalMaskBox mesh (Tools/Portals/Rebuild Mask Mesh)";
            else if (!Application.isPlaying && Mathf.RoundToInt(m.GetFloat(StencilRefId)) != p.stencilRef || Mathf.RoundToInt(m.GetFloat(StencilRefFilledId)) != p.stencilRef + Portal.FilledBit)
                problem = $"mask material {m.name} doesn't match stencilRef {p.stencilRef} (use PortalMask_{p.stencilRef})";
            else if (MaskLayer >= 0 && p.maskRenderer.gameObject.layer != MaskLayer)
                problem = "mask renderer must be on the PortalMask layer";
            else if (Mathf.Abs(s.x - 1f) > 1e-3f || Mathf.Abs(s.y - 1f) > 1e-3f || Mathf.Abs(s.z - 1f) > 1e-3f)
                problem = "portal transform must have world scale (1, 1, 1); put the opening size in 'size'";
            else if (p.partner != null && p.partner.partner != p)
                problem = $"partner {p.partner.name} doesn't point back at this portal";
            else if (p.partner != null && (p.partner.size - p.size).sqrMagnitude > 1e-6f)
                problem = "both ends must have the same size";
            else if (MaskLayer < 0)
                problem = "the PortalMask layer doesn't exist";
            if (problem == null) return;
            Debug.LogWarning($"[Portal] {p.name}: {problem}.", p);
        }
    }
}
