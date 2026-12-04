using System.Collections.Generic;
using UnityEngine;

namespace Portals
{
    /// <summary>
    /// Shader globals that keep lighting continuous through portals (Shader/PortalLighting.hlsl, used by the Master
    /// graph):
    ///   - the shine's light direction turns with every portal you walk through, and each portal view turns it by
    ///     that portal, so highlights don't jump when you cross a portal whose ends face different ways;
    ///   - the nearest few portal openings, so probe (APV) light blends across them instead of popping.
    /// Driven by PortalSystem (crossing, per-frame update, per-view push).
    /// </summary>
    public static class PortalLighting
    {
        const int MaxApvPortals = 8;
        /// <summary>How far in front of an opening probe light blends toward the other side (m).</summary>
        public const float ApvBlendDistance = 1.5f;

        static readonly int ShineRotId = Shader.PropertyToID("_PortalShineRot");
        static readonly int ShineOnId = Shader.PropertyToID("_PortalShineOn");
        static readonly int ApvW2LId = Shader.PropertyToID("_PortalApvWorldToLocal");
        static readonly int ApvMirrorId = Shader.PropertyToID("_PortalApvMirrorToPartner");
        static readonly int ApvToPartnerId = Shader.PropertyToID("_PortalApvToPartner");
        static readonly int ApvParamsId = Shader.PropertyToID("_PortalApvParams");
        static readonly int ApvCountId = Shader.PropertyToID("_PortalApvCount");

        static readonly Matrix4x4[] w2l = new Matrix4x4[MaxApvPortals];
        static readonly Matrix4x4[] mirror = new Matrix4x4[MaxApvPortals];
        static readonly Matrix4x4[] toPartner = new Matrix4x4[MaxApvPortals];
        static readonly Vector4[] prms = new Vector4[MaxApvPortals];
        static readonly List<Portal> nearest = new List<Portal>();
        static Vector3 sortFrom;

        /// <summary>Accumulated rotation of every portal the local player has walked through.</summary>
        public static Quaternion ShineRotation { get; private set; } = Quaternion.identity;

        /// <summary>The shine rotation for the main view.</summary>
        public static Matrix4x4 MainShine => Matrix4x4.Rotate(ShineRotation);

        /// <summary>The shine rotation for a view through a portal (T = that portal's PortalToPartner).</summary>
        public static Matrix4x4 ViewShine(in Matrix4x4 T) => Matrix4x4.Rotate(T.rotation * ShineRotation);

        /// <summary>The local player went through p.</summary>
        public static void OnCrossed(Portal p)
        {
            ShineRotation = (p.PortalToPartner.rotation * ShineRotation).normalized;
            Shader.SetGlobalMatrix(ShineRotId, MainShine);
        }

        /// <summary>Back to the world's own light direction (respawn: you didn't arrive through a portal).</summary>
        public static void ResetShine()
        {
            ShineRotation = Quaternion.identity;
            Shader.SetGlobalMatrix(ShineRotId, MainShine);
        }

        /// <summary>Every frame before rendering: main-view shine and the openings nearest the eye.</summary>
        public static void UpdateGlobals(IReadOnlyList<Portal> portals, Vector3 eye)
        {
            Shader.SetGlobalMatrix(ShineRotId, MainShine);
            Shader.SetGlobalFloat(ShineOnId, 1f);

            nearest.Clear();
            for (int i = 0; i < portals.Count; i++)
                if (portals[i] != null && portals[i].IsLinked) nearest.Add(portals[i]);
            sortFrom = eye;
            if (nearest.Count > MaxApvPortals)
                nearest.Sort((a, b) => (a.transform.position - sortFrom).sqrMagnitude.CompareTo((b.transform.position - sortFrom).sqrMagnitude));

            int n = Mathf.Min(nearest.Count, MaxApvPortals);
            Matrix4x4 flipZ = Matrix4x4.Scale(new Vector3(1f, 1f, -1f));
            for (int i = 0; i < n; i++)
            {
                Portal p = nearest[i];
                Transform t = p.transform;
                Matrix4x4 T = p.PortalToPartner;
                w2l[i] = t.worldToLocalMatrix;
                // in front of this end at depth d  ->  in front of the partner at depth d (not behind it, where T alone
                // would put it): mirror through this end's plane first
                mirror[i] = T * t.localToWorldMatrix * flipZ * t.worldToLocalMatrix;
                toPartner[i] = T;
                // opening half size in local units (worldToLocal includes the portal's scale)
                prms[i] = new Vector4(p.size.x * 0.5f, p.size.y * 0.5f, ApvBlendDistance / Mathf.Max(1e-4f, t.lossyScale.z), 0f);
            }
            for (int i = n; i < MaxApvPortals; i++) { w2l[i] = Matrix4x4.identity; mirror[i] = Matrix4x4.identity; toPartner[i] = Matrix4x4.identity; prms[i] = Vector4.zero; }
            Shader.SetGlobalMatrixArray(ApvW2LId, w2l);
            Shader.SetGlobalMatrixArray(ApvMirrorId, mirror);
            Shader.SetGlobalMatrixArray(ApvToPartnerId, toPartner);
            Shader.SetGlobalVectorArray(ApvParamsId, prms);
            Shader.SetGlobalFloat(ApvCountId, n);
        }

        public static int ShineRotPropertyId => ShineRotId;
    }
}
