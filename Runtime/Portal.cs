using UnityEngine;

namespace Portals
{
    /// <summary>
    /// One end of a stencil portal pair. transform.forward points out of the portal's front face,
    /// into the room the portal is viewed from. The transform must have scale (1, 1, 1): <see cref="size"/>
    /// lives on the Mask child's scale (a shared unit box mesh) so <see cref="PortalToPartner"/> stays rigid.
    /// </summary>
    [ExecuteAlways, DisallowMultipleComponent]
    public class Portal : MonoBehaviour
    {
        public const string MaskLayerName = "PortalMask";
        /// <summary>How far the mask box extends behind the portal plane (must exceed the camera near clip).</summary>
        public const float MaskDepth = 0.15f;
        /// <summary>The box's back face is inset by this much on each side (in the unit box's x/y units, so it scales with
        /// size), so the extruded sides lean inward and never sit exactly on a door frame's inner walls (coplanar faces
        /// z-fight). Must match PORTAL_MASK_TAPER in the shader.</summary>
        public const float MaskTaper = 0.02f;
        /// <summary>Stencil bit set on a doorway pixel once PortalFill has run on it.</summary>
        public const int FilledBit = 8;

        [Tooltip("The other end. Pairs must point at each other.")]
        public Portal partner;

        [Tooltip("Opening width and height in metres. Must match the partner.")]
        public Vector2 size = new Vector2(1.2f, 2.2f);

        [Tooltip("Child 'Mask' on the PortalMask layer: MeshFilter with PortalMaskBox (unit box), MeshRenderer with PortalMask_N. " +
                 "Its local transform is kept at identity with scale (size.x, size.y, 1).")]
        public MeshRenderer maskRenderer;

        [Tooltip("1-7. In play mode PortalSystem reassigns this automatically so on-screen portals never share a ref " +
                 "(and swaps in a matching mask material). In edit mode it must match the mask material (PortalMask_N).")]
        [Range(1, 7)] public int stencilRef = 1;

        [Tooltip("What is drawn through this portal (environment, players, props). PortalMask is always removed.")]
        public LayerMask destinationLayers = ~0;

        [Tooltip("Don't draw players (yourself, other players, their ghosts) through this portal.")]
        public bool hidePlayers;

        [Tooltip("Cap on what is drawn through the portal, measured from the partner's plane.")]
        public float maxViewDistance = 1000f;

        [Tooltip("Colour of doorway pixels where nothing is drawn. Only used when the sky is not a Skybox/Cubemap.")]
        public Color fillColor = new Color(0.55f, 0.75f, 1f, 1f);

        [Header("Baked lighting (Tools/Portals/Bake Portal Lighting)")]
        [Tooltip("This portal pair never moves. Baked/Mixed lights on either side shine through it (both ways) in the " +
                 "lightmap/APV bake. Ticking either end is enough.")]
        public bool isStatic;

        [Tooltip("Static portals only, usually leave OFF: also bake a glowing panel over the opening with the average " +
                 "light seen through it. In testing it made the seam worse (it double-counts lamps " +
                 "the light copies already carry) and darkened the area behind the portal. Direct light is always transferred.")]
        public bool bakeLightSpill;

        [Tooltip("Multiplier on the baked spill. 1 = physically matched to what you see through the portal.")]
        [Range(0f, 4f)] public float spillStrength = 1f;

        public enum GravityTransfer
        {
            [Tooltip("Gravity is not changed. The traveller's rig turns back to line up with its gravity.")]
            Keep,
            [Tooltip("Gravity is carried through the portal like everything else: 'down' relative to the portal stays " +
                     "the same, so walking through a floor portal into a wall portal makes that wall the new floor.")]
            RotateThrough,
            [Tooltip("Gravity is set to Exit Gravity Direction (world space).")]
            SetDirection,
            [Tooltip("Gravity goes back to Physics.gravity.")]
            ResetToDefault,
        }

        [Header("Gravity")]
        [Tooltip("What happens to the gravity of anything (players, items) that goes in through THIS end. " +
                 "Set each end separately for the two directions.")]
        public GravityTransfer gravityOnEnter = GravityTransfer.Keep;

        [Tooltip("SetDirection only: world-space direction gravity points after coming out of the partner.")]
        public Vector3 exitGravityDirection = Vector3.down;

        /// <summary>Apply this end's gravity rule to something that just went in through it.</summary>
        public void TransferGravity(IPortalGravity b)
        {
            if (b == null || partner == null) return;
            switch (gravityOnEnter)
            {
                case GravityTransfer.RotateThrough: b.SetGravity(PortalToPartner.rotation * b.Raw); break;
                case GravityTransfer.SetDirection: b.SetGravityDirection(exitGravityDirection); break;
                case GravityTransfer.ResetToDefault: b.ResetToDefault(); break;
            }
        }

        [Tooltip("Gizmo only: a point in this portal's local space, drawn with a line to where it maps at the partner.")]
        public Vector3 gizmoTestPoint = new Vector3(0.3f, 1.2f, 0.8f);

        MaterialPropertyBlock mpb;

        static readonly Matrix4x4 Rotate180 = Matrix4x4.Rotate(Quaternion.Euler(0f, 180f, 0f));
        static readonly int FillColorId = Shader.PropertyToID("_FillColor");
        static readonly int SkyRotId = Shader.PropertyToID("_PortalSkyRot");
        static readonly int FadeId = Shader.PropertyToID("_PortalFade");
        static readonly int LiveId = Shader.PropertyToID("_PortalLive");

        /// <summary>0 = black, 1 = real view. Reset by PortalSystem when you go through another portal.</summary>
        [System.NonSerialized] public float viewFade = 1f;

        public bool IsLinked => partner != null && partner != this && partner.isActiveAndEnabled;

        /// <summary>
        /// Maps world space at this portal to world space at the partner. The 180° yaw makes it a
        /// doorway: enter this portal's front, exit the partner's front. Rendering, teleporting, ghost
        /// rigs and hand physics all use this one matrix.
        /// </summary>
        public Matrix4x4 PortalToPartner =>
            partner.transform.localToWorldMatrix
            * Rotate180
            * transform.worldToLocalMatrix;

        /// <summary>True if a world point is inside the opening rectangle's extrusion (any depth), in local x/y.</summary>
        public bool InsideRect(Vector3 local, float margin = 0f)
        {
            return Mathf.Abs(local.x) <= size.x * 0.5f + margin && Mathf.Abs(local.y) <= size.y * 0.5f + margin;
        }

        /// <summary>
        /// If the segment a -> b crosses this portal's plane from front to back inside the opening,
        /// returns true with t in [0, 1] at the crossing.
        /// </summary>
        public bool SegmentEntersFront(Vector3 aWorld, Vector3 bWorld, out float t)
        {
            Matrix4x4 w2l = transform.worldToLocalMatrix;
            Vector3 a = w2l.MultiplyPoint3x4(aWorld);
            Vector3 b = w2l.MultiplyPoint3x4(bWorld);
            t = 0f;
            if (!(a.z > 0f && b.z <= 0f)) return false;
            t = a.z / (a.z - b.z);
            return InsideRect(Vector3.LerpUnclamped(a, b, t));
        }

        /// <summary>
        /// If the segment a -> b crosses this portal's plane from back to front, returns true with t at
        /// the crossing and whether the crossing point is inside the opening.
        /// </summary>
        public bool SegmentExitsBack(Vector3 aWorld, Vector3 bWorld, out float t, out bool insideRect)
        {
            Matrix4x4 w2l = transform.worldToLocalMatrix;
            Vector3 a = w2l.MultiplyPoint3x4(aWorld);
            Vector3 b = w2l.MultiplyPoint3x4(bWorld);
            t = 0f;
            insideRect = false;
            if (!(a.z <= 0f && b.z > 0f)) return false;
            t = a.z / (a.z - b.z);
            insideRect = InsideRect(Vector3.LerpUnclamped(a, b, t));
            return true;
        }

        void OnEnable()
        {
            PortalSystem.Register(this);
            SyncMaskTransform();
        }

        void OnDisable()
        {
            PortalSystem.Unregister(this);
            SetLive(false); // the mask may still render (its own renderer): show the inactive warp
        }

        float appliedLive = -1f;

        /// <summary>A view was drawn through this portal for the last camera that rendered (else it shows the warp).</summary>
        public bool IsLive => appliedLive > 0.5f;

        /// <summary>
        /// Whether a view is drawn through this portal for the camera about to render (set by PortalSystem per
        /// camera). When false the doorway shows the animated inactive warp instead of the sky.
        /// </summary>
        internal void SetLive(bool live)
        {
            float v = live ? 1f : 0f;
            if (maskRenderer == null || v == appliedLive) return;
            appliedLive = v;
            mpb ??= new MaterialPropertyBlock();
            maskRenderer.GetPropertyBlock(mpb);
            mpb.SetFloat(LiveId, v);
            maskRenderer.SetPropertyBlock(mpb);
        }

        void OnValidate()
        {
            size.x = Mathf.Max(0.05f, size.x);
            size.y = Mathf.Max(0.05f, size.y);
            maxViewDistance = Mathf.Max(0.1f, maxViewDistance);
            int maskLayer = LayerMask.NameToLayer(MaskLayerName);
            if (maskLayer >= 0) destinationLayers &= ~(1 << maskLayer);
            appliedRenderer = null; // re-upload mask properties
            appliedLive = -1f;
            PortalSystem.Revalidate(this);
        }

        /// <summary>
        /// Keeps the Mask child at the portal's origin with scale (size.x, size.y, 1), so the shared unit box covers
        /// the opening. Called from OnEnable and, in edit mode, every frame by PortalSystem (size edits).
        /// </summary>
        public void SyncMaskTransform()
        {
            if (maskRenderer == null) return;
            Transform t = maskRenderer.transform;
            if (t.parent != transform) return;
            t.GetLocalPositionAndRotation(out Vector3 lp, out Quaternion lr);
            if (lp != Vector3.zero || lr != Quaternion.identity) t.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
            var scale = new Vector3(size.x, size.y, 1f);
            if (t.localScale != scale) t.localScale = scale;
        }

        Vector4 appliedSky = new Vector4(float.NaN, 0f, 0f, 0f);
        Color appliedFill;
        MeshRenderer appliedRenderer;

        /// <summary>Per-renderer values for the mask shader (only uploaded when they change).</summary>
        internal void ApplyMaskProperties(bool skyMode, float skyYawDegrees)
        {
            if (maskRenderer == null) return;
            var sky = new Vector4(skyYawDegrees, skyMode ? 1f : 0f, 1f - viewFade, 0f);
            if (sky == appliedSky && fillColor == appliedFill && maskRenderer == appliedRenderer) return;
            appliedSky = sky;
            appliedFill = fillColor;
            appliedRenderer = maskRenderer;

            mpb ??= new MaterialPropertyBlock();
            maskRenderer.GetPropertyBlock(mpb);
            mpb.SetColor(FillColorId, fillColor);
            float rad = skyYawDegrees * Mathf.Deg2Rad;
            mpb.SetVector(SkyRotId, new Vector4(Mathf.Cos(rad), Mathf.Sin(rad), skyMode ? 1f : 0f, 0f));
            mpb.SetFloat(FadeId, 1f - viewFade);
            maskRenderer.SetPropertyBlock(mpb);
        }

        /// <summary>
        /// The shared mask mesh (Materials/PortalMaskBox.asset in this package, rebuilt by Tools/Portals/Rebuild Mask Mesh): a 1 x 1 box
        /// from the portal plane (z = 0) back to z = -MaskDepth, back face inset by MaskTaper. 24 vertices so every face
        /// has its own; uv.x = 1 marks the front face (PortalFill and PortalRestore use only its 4 vertices).
        /// </summary>
        public static void BuildUnitBox(Mesh mesh)
        {
            const float x = 0.5f, y = 0.5f, z0 = 0f, z1 = -MaskDepth;
            const float bx = x - MaskTaper, by = y - MaskTaper;
            var v = new Vector3[24];
            var uv = new Vector2[24];
            var tris = new int[36];
            int vi = 0, ti = 0;

            void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, bool front)
            {
                // outward winding (clockwise seen from outside, Unity convention)
                v[vi] = a; v[vi + 1] = b; v[vi + 2] = c; v[vi + 3] = d;
                float f = front ? 1f : 0f;
                uv[vi] = uv[vi + 1] = uv[vi + 2] = uv[vi + 3] = new Vector2(f, 0f);
                tris[ti++] = vi; tris[ti++] = vi + 1; tris[ti++] = vi + 2;
                tris[ti++] = vi; tris[ti++] = vi + 2; tris[ti++] = vi + 3;
                vi += 4;
            }

            // front (+z), seen from +z
            Quad(new Vector3(x, -y, z0), new Vector3(x, y, z0), new Vector3(-x, y, z0), new Vector3(-x, -y, z0), true);
            // back (-z), inset
            Quad(new Vector3(-bx, -by, z1), new Vector3(-bx, by, z1), new Vector3(bx, by, z1), new Vector3(bx, -by, z1), false);
            // right (+x)
            Quad(new Vector3(bx, -by, z1), new Vector3(bx, by, z1), new Vector3(x, y, z0), new Vector3(x, -y, z0), false);
            // left (-x)
            Quad(new Vector3(-x, -y, z0), new Vector3(-x, y, z0), new Vector3(-bx, by, z1), new Vector3(-bx, -by, z1), false);
            // top (+y)
            Quad(new Vector3(-x, y, z0), new Vector3(x, y, z0), new Vector3(bx, by, z1), new Vector3(-bx, by, z1), false);
            // bottom (-y)
            Quad(new Vector3(-bx, -by, z1), new Vector3(bx, -by, z1), new Vector3(x, -y, z0), new Vector3(-x, -y, z0), false);

            mesh.Clear();
            mesh.name = "PortalMaskBox";
            mesh.vertices = v;
            mesh.uv = uv;
            mesh.triangles = tris;
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
        }

#if UNITY_EDITOR
        void OnDrawGizmos()
        {
            Matrix4x4 l2w = transform.localToWorldMatrix;
            Vector3 c0 = l2w.MultiplyPoint3x4(new Vector3(-size.x * 0.5f, -size.y * 0.5f, 0f));
            Vector3 c1 = l2w.MultiplyPoint3x4(new Vector3(size.x * 0.5f, -size.y * 0.5f, 0f));
            Vector3 c2 = l2w.MultiplyPoint3x4(new Vector3(size.x * 0.5f, size.y * 0.5f, 0f));
            Vector3 c3 = l2w.MultiplyPoint3x4(new Vector3(-size.x * 0.5f, size.y * 0.5f, 0f));

            Gizmos.color = new Color(0.2f, 0.8f, 1f, 1f);
            Gizmos.DrawLine(c0, c1); Gizmos.DrawLine(c1, c2); Gizmos.DrawLine(c2, c3); Gizmos.DrawLine(c3, c0);

            Vector3 centre = transform.position;
            Gizmos.color = Color.blue;
            Gizmos.DrawLine(centre, centre + transform.forward * 0.5f);
            Gizmos.DrawSphere(centre + transform.forward * 0.5f, 0.03f);

            if (partner == null) return;
            Vector3 p = l2w.MultiplyPoint3x4(gizmoTestPoint);
            Vector3 q = PortalToPartner.MultiplyPoint3x4(p);
            Gizmos.color = Color.yellow;
            Gizmos.DrawSphere(p, 0.04f);
            Gizmos.DrawLine(p, q);
            Gizmos.color = Color.magenta;
            Gizmos.DrawSphere(q, 0.04f);
        }
#endif
    }
}
