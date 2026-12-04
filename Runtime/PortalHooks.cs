using System.Collections.Generic;
using UnityEngine;

namespace Portals
{
    /// <summary>
    /// Gravity that a portal can rotate/replace (see <see cref="Portal.gravityOnEnter"/>). Implement it on whatever
    /// holds per-object gravity in your game. Skip it entirely if your game only uses Physics.gravity.
    /// </summary>
    public interface IPortalGravity
    {
        /// <summary>Current gravity vector (world space, with magnitude).</summary>
        Vector3 Raw { get; }
        void SetGravity(Vector3 gravity);
        /// <summary>Point gravity this way (world space), keeping its strength.</summary>
        void SetGravityDirection(Vector3 direction);
        /// <summary>Back to Physics.gravity.</summary>
        void ResetToDefault();
    }

    /// <summary>
    /// The local player (one per client). PortalSystem watches <see cref="PortalHead"/> each frame (before render) and
    /// calls <see cref="OnPortalCrossed"/> the frame the head goes in through a portal opening.
    /// Register with <c>PortalSystem.LocalPlayer = this</c> (and set it back to null when destroyed).
    /// </summary>
    public interface IPortalPlayer
    {
        /// <summary>The tracked head / camera transform. Null = skip crossing checks this frame.</summary>
        Transform PortalHead { get; }

        /// <summary>
        /// The head just went through <paramref name="portal"/>. Move the whole rig by <paramref name="portalToPartner"/>
        /// (position: T.MultiplyPoint3x4, rotation: T.rotation * rot, velocity: T.rotation * v) so the head ends up at
        /// the partner. Also the place to call <c>portal.TransferGravity(...)</c> on your gravity and held items.
        /// It must be done by the time this returns: the frame about to render uses the new pose.
        /// </summary>
        void OnPortalCrossed(Portal portal, Matrix4x4 portalToPartner);
    }

    /// <summary>
    /// Any body (local or remote player avatar) that should show a visual "ghost" clone at the partner portal while its
    /// head or hands are near an opening, so arms reaching through a portal come out the other side.
    /// Register with <see cref="PortalSystem.RegisterRig"/> in OnEnable and unregister in OnDisable.
    /// </summary>
    public interface IPortalRig
    {
        /// <summary>Root of the hierarchy to clone (renderers only are copied; no colliders, scripts or audio).</summary>
        Transform RigRoot { get; }
        Transform RigHead { get; }
        Transform RigLeftHand { get; }
        Transform RigRightHand { get; }
        /// <summary>False = no ghost right now (ragdolled, dead, hidden...).</summary>
        bool RigGhostEnabled { get; }
    }

    /// <summary>
    /// A free object (prop, projectile) that teleports when its centre crosses an opening and shows a ghost while it
    /// straddles one. <see cref="PortalTraveller"/> is a ready-made Rigidbody implementation.
    /// Register with <see cref="PortalSystem.RegisterTraveller"/> in OnEnable and unregister in OnDisable.
    /// </summary>
    public interface IPortalTraveller
    {
        Transform TravellerRoot { get; }
        /// <summary>World-space centre used for crossing tests (e.g. Rigidbody.worldCenterOfMass).</summary>
        Vector3 PortalCentre { get; }
        /// <summary>Rough radius; a ghost is shown while the centre is this close to an opening.</summary>
        float PortalRadius { get; }
        /// <summary>
        /// False = don't teleport it now (held, kinematic, owned by another client). Its last centre is still tracked.
        /// </summary>
        bool CanPortalTeleport { get; }
        /// <summary>Head of whoever holds it, or null. Held all the way through an opening still gets a ghost.</summary>
        Transform HolderHead { get; }
        /// <summary>Move pose and velocities through T (and network it as a snap if you need to).</summary>
        void PortalTeleport(Portal portal, Matrix4x4 portalToPartner);
    }

    public partial class PortalSystem
    {
        static readonly List<IPortalRig> s_Rigs = new List<IPortalRig>();
        static readonly List<IPortalTraveller> s_Travellers = new List<IPortalTraveller>();
        static readonly Dictionary<IPortalTraveller, Vector3> s_LastCentre = new Dictionary<IPortalTraveller, Vector3>();

        /// <summary>Return true for cameras that must never draw portal views (mirror / reflection cameras of your own).</summary>
        public static System.Func<Camera, bool> SkipCamera;

        /// <summary>The local player whose head crossings teleport the rig. Null = no player teleports.</summary>
        public static IPortalPlayer LocalPlayer { get; set; }

        public static IReadOnlyList<IPortalRig> Rigs => s_Rigs;
        public static IReadOnlyList<IPortalTraveller> Travellers => s_Travellers;

        public static void RegisterRig(IPortalRig r) { if (r != null && !s_Rigs.Contains(r)) s_Rigs.Add(r); }
        public static void UnregisterRig(IPortalRig r) { s_Rigs.Remove(r); }

        public static void RegisterTraveller(IPortalTraveller t)
        {
            if (t == null || s_Travellers.Contains(t)) return;
            s_Travellers.Add(t);
            s_LastCentre.Remove(t);
        }

        public static void UnregisterTraveller(IPortalTraveller t)
        {
            s_Travellers.Remove(t);
            s_LastCentre.Remove(t);
        }

        /// <summary>Forget a traveller's last centre (call after you teleport it yourself, e.g. respawn).</summary>
        public static void ResetTraveller(IPortalTraveller t) { s_LastCentre.Remove(t); }

        /// <summary>Raised after the local player crossed a portal (after <see cref="IPortalPlayer.OnPortalCrossed"/>).</summary>
        public static event System.Action<Portal, Matrix4x4> PlayerCrossed;

        /// <summary>Raised after a traveller was teleported through a portal.</summary>
        public static event System.Action<IPortalTraveller, Portal, Matrix4x4> TravellerCrossed;

        // Free travellers: teleport when the centre crosses an opening. Runs before this step's physics,
        // so the segment is last step's result to this one's start.
        void FixedUpdate()
        {
            if (!Application.isPlaying || !enableGameplay || Instance != this) return;
            for (int i = s_Travellers.Count - 1; i >= 0; i--)
            {
                IPortalTraveller g = s_Travellers[i];
                if (g == null || (g is Object o && o == null)) { s_Travellers.RemoveAt(i); continue; }
                Vector3 c = g.PortalCentre;
                if (g.CanPortalTeleport
                    && s_LastCentre.TryGetValue(g, out Vector3 last)
                    && (c - last).sqrMagnitude < 25f
                    && FindEntry(last, c, out Portal p, out _))
                {
                    Matrix4x4 T = p.PortalToPartner;
                    g.PortalTeleport(p, T);
                    if (g is Component comp && comp.TryGetComponent(out IPortalGravity grav)) p.TransferGravity(grav);
                    s_LastCentre[g] = g.PortalCentre;
                    TravellerCrossed?.Invoke(g, p, T);
                    continue;
                }
                s_LastCentre[g] = c;
            }
        }

        static void RaisePlayerCrossed(Portal p, Matrix4x4 T) => PlayerCrossed?.Invoke(p, T);
    }
}
