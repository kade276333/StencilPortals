using UnityEngine;

namespace Portals
{
    /// <summary>
    /// Drop-in <see cref="IPortalTraveller"/> for a Rigidbody prop: teleports it (pose + velocities) when its centre of
    /// mass goes through a portal and shows a ghost while it straddles an opening. For held / networked objects,
    /// implement IPortalTraveller on your own grab script instead (see CLAUDE.md / README).
    /// </summary>
    [RequireComponent(typeof(Rigidbody)), DisallowMultipleComponent]
    public class PortalTraveller : MonoBehaviour, IPortalTraveller
    {
        [SerializeField, Tooltip("Filled in automatically (Reset/OnValidate).")]
        Rigidbody body;

        [SerializeField, Tooltip("Ghost radius around the centre of mass. Reset computes it from the colliders.")]
        float radius = 0.25f;

        public Transform TravellerRoot => transform;
        public Vector3 PortalCentre => body != null ? body.worldCenterOfMass : transform.position;
        public float PortalRadius => radius;
        public virtual bool CanPortalTeleport => body != null && !body.isKinematic;
        public virtual Transform HolderHead => null;

        void Reset()
        {
            body = GetComponent<Rigidbody>();
            var cols = GetComponentsInChildren<Collider>(true);
            if (cols.Length == 0) return;
            Bounds b = cols[0].bounds;
            for (int i = 1; i < cols.Length; i++) b.Encapsulate(cols[i].bounds);
            radius = Mathf.Max(0.02f, b.extents.magnitude);
        }

        void OnValidate()
        {
            if (body == null) body = GetComponent<Rigidbody>();
        }

        protected virtual void OnEnable() => PortalSystem.RegisterTraveller(this);
        protected virtual void OnDisable() => PortalSystem.UnregisterTraveller(this);

        public virtual void PortalTeleport(Portal portal, Matrix4x4 T)
        {
            Quaternion r = T.rotation;
            Vector3 pos = T.MultiplyPoint3x4(body.position);
            Quaternion rot = r * body.rotation;
            body.position = pos;
            body.rotation = rot;
            transform.SetPositionAndRotation(pos, rot);
            if (!body.isKinematic)
            {
                body.linearVelocity = r * body.linearVelocity;
                body.angularVelocity = r * body.angularVelocity;
            }
        }
    }
}
