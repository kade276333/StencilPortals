# Stencil Portals for Unity (URP)

Seamless see-through, walk-through portals for Unity 6 URP, built for VR (single-pass stereo) and flat screens.

> **Made by AI.** Nearly all of this, including the code, shaders, editor tools and docs, was written by Claude
> (Anthropic's AI model) through Claude Code. A human directed it and tested it in a VR game. Review it as you
> would any AI-generated code.

- Stencil-masked portal views drawn in the main camera pass (no render textures), up to 4 views per frame, 7 on screen.
- Oblique near-plane clipping, portal-aware culling, occlusion test, recursion-free "sky fill" for doorways seen through other portals.
- Head-crossing teleport for the local player, Rigidbody props that fly through, and "ghost" clones so arms and objects that are halfway through show up on the other side.
- Per-portal gravity rules (keep / rotate through / set / reset).
- Editor: one-click **Portal Pair**, a portal preview window, seam measurement, and a **joined lightmap bake** so baked light flows seamlessly through static portals.

## Requirements

- Unity 6 (developed on 6000.3) with **URP** and Render Graph enabled (the default; not "Compatibility Mode").
- URP Renderer **Rendering Path: Forward**. Made and tested for Forward only. Forward+ and Deferred are not supported.
- Nothing else. Networking, locomotion and gravity are plugged in through small interfaces.

## Install (into `Assets/`)

Pick one, from your project's root folder:

```bash
git clone https://github.com/kade276333/StencilPortals.git Assets/StencilPortals
```

```bash
git submodule add https://github.com/kade276333/StencilPortals.git Assets/StencilPortals
```

Or download the ZIP from GitHub and unzip it to `Assets/StencilPortals`. The folder can live anywhere under `Assets/`.

## Setup (5 minutes)

1. **Layer.** Project Settings → Tags and Layers: add a layer named exactly `PortalMask`. Make sure your main camera's Culling Mask includes it (Everything does).
2. **Renderer feature.** Open your URP Renderer asset (e.g. `PC_Renderer` / `Mobile_Renderer`) → Add Renderer Feature → **Portal Renderer Feature**. Do this on every renderer your platforms use.
3. **Create portals.** Hierarchy → right-click → **Portals → Portal Pair**. This makes two linked portals and a `PortalSystem` (one per scene) if there isn't one.
4. **Place them.** Each portal's blue arrow (`transform.forward`) points *out of* the front face, into the room you look at it from. Keep the portal transform's scale at (1,1,1); set the opening with **Size** (both ends must match). Put the portal flush in a door frame or wall opening at least `0.15 m` deep (the mask box goes that far behind the plane).
5. **Press Play.** You should see through each portal into the other one's room. Walking through needs step 6.

### Optional layers

| Layer | Used for |
|---|---|
| `Player` | Your avatar's renderers. Excluded from the portal occlusion test, and the layer your own ghost head is shown on. |
| `Cull` | Things the main camera does *not* draw but portal views should (your own head, so you can see yourself through a portal). Or set **Self Only Layers** on PortalSystem. |

## Hooking up your game

All gameplay goes through interfaces in `Runtime/PortalHooks.cs`. Implement only what you need.

### Walking through (local player) — `IPortalPlayer`

```csharp
using Portals;
using UnityEngine;

public class MyPlayerPortals : MonoBehaviour, IPortalPlayer
{
    [SerializeField] Transform head;      // the VR camera / FPS camera
    [SerializeField] Rigidbody body;      // or your CharacterController root

    public Transform PortalHead => head;

    void OnEnable()  => PortalSystem.LocalPlayer = this;
    void OnDisable() { if ((Object)PortalSystem.LocalPlayer == this) PortalSystem.LocalPlayer = null; }

    public void OnPortalCrossed(Portal portal, Matrix4x4 T)
    {
        // Move the whole rig so the head lands at the same spot relative to the partner portal.
        Transform rig = transform;
        rig.SetPositionAndRotation(T.MultiplyPoint3x4(rig.position), T.rotation * rig.rotation);
        if (body != null)
        {
            body.position = rig.position;
            body.rotation = rig.rotation;
            body.linearVelocity = T.rotation * body.linearVelocity;
        }
        // Rotate anything else that holds world-space state: velocities, last-frame hand positions, smoothing buffers.
    }
}
```

The crossing is detected in `Application.onBeforeRender` (after the tracked pose driver), so the frame that renders already shows the new side. Notes:
- A rig that is turned by the portal (portal ends not facing opposite ways) will be tilted/yawed. For VR, rotating the XR Origin by `T.rotation` is correct.
- With `CharacterController`, disable it, move, re-enable (or call `Physics.SyncTransforms()`).
- Respawning/teleporting further than **Max Head Step Per Frame** (1.5 m) is ignored, so it never counts as a crossing.
- `PortalSystem.PlayerCrossed` fires after your callback (sounds, effects).

### Props — `PortalTraveller` or `IPortalTraveller`

Add **PortalTraveller** to any Rigidbody: it teleports pose and velocity when its centre of mass goes through, and shows a ghost while it straddles an opening. For grabbable/networked objects implement `IPortalTraveller` on your own script:

- `CanPortalTeleport` → false while held, kinematic, or owned by another client.
- `HolderHead` → the head of whoever holds it (gives a ghost when held through an opening).
- `PortalTeleport(portal, T)` → move pose + velocities through `T`; send a network "snap/teleport" here if your networking interpolates.
- Register in `OnEnable` with `PortalSystem.RegisterTraveller(this)` and unregister in `OnDisable`.

Held objects normally ride along with the player's hands, so they cross when the player does.

### Arms through portals (ghosts) — `IPortalRig`

Implement on every player avatar (local and remote) and register with `PortalSystem.RegisterRig(this)` / `UnregisterRig(this)`. While the head or a hand is within 1.5 m of an opening, a renderer-only clone of `RigRoot` is posed at the partner portal. Return `RigGhostEnabled = false` while ragdolled/dead/hidden.

### Gravity — `IPortalGravity`

If your game has per-object gravity, implement `IPortalGravity` on that component. Each portal's **Gravity On Enter** then applies to:
- travellers that have the component on the same GameObject (automatic), and
- the player, if you call `portal.TransferGravity(myGravity)` inside `OnPortalCrossed`.

### Other hooks

- `PortalSystem.SkipCamera = cam => ...` — return true for your own mirror/reflection cameras so they never draw portal views.
- `PortalSystem.SphereCast(...)` / `PortalSystem.FindEntry(a, b, ...)` — casts and segment tests that continue through openings.
- `PortalSystem.ResetTraveller(t)` — after you teleport a traveller yourself (respawn).
- `PortalLighting.ResetShine()` — on respawn, if you use the shader lighting below.

## Portal settings

**Portal**: `partner`, `size`, `destinationLayers` (what is drawn through), `hidePlayers`, `maxViewDistance`, `fillColor` (shown when there's no view / sky), `isStatic` (joins baked lighting), `gravityOnEnter`.

**PortalSystem**: `renderCamera` (empty = `Camera.main`), `maxPortalViews` (0-4, cost ≈ one extra scene draw each), `occlusionTest` / `occluderLayers`, `skyFill` (rotated Skybox/Cubemap in empty doorways), `enableGameplay`, `portalFadeInTime`, debug toggles.

Stencil refs 1-7 are reassigned automatically at runtime by distance; any number of portals is fine as long as no more than 7 masks are on screen.

## Baked lighting through portals

1. Tick **Is Static** on one end of each pair that never moves.
2. **Tools → Portals → Bake Portal Lighting**. This runs a normal bake, then for each static portal end bakes a temporary scene with the partner's side moved through the opening and merges the result into the real lightmaps near the opening (it edits the lightmap EXRs).
3. **Tools → Portals → Measure Seams** reports how well the two sides match.

Lights whose culling mask leaves out `Default` are "isolated" (they only light their own layer, e.g. one area with its own sun); those areas are baked separately. Put **IsolatedBakeSky** on such an area's root to give it its own ambient sky.

## Shader-side lighting (optional)

`Shaders/PortalLighting.hlsl` has Shader Graph Custom Function nodes (`File` mode):

- `PortalProbeBlend(Emission, BaseColor, PositionWS, NormalWS) → Out`: near an opening, probe/APV lighting fades 50/50 toward the probe lighting on the other side, so dynamic objects don't pop as they go through. Feed its output into Emission.
- `ToonShine(...)`: a stylised highlight whose light direction turns with you as you go through rotated portals. Specific to a toon look; copy the idea rather than the node if your style differs.

Globals are set every frame by `PortalLighting.cs`; nothing to wire.

## Editor tools

- **GameObject → Portals → Portal Pair**
- **Tools → Portals → Preview From Scene View**: what the scene camera would see through the selected portal.
- **Tools → Portals → Rebuild Mask Mesh**: regenerates `Materials/PortalMaskBox.asset` in place.
- **Tools → Portals → Bake Portal Lighting** (+ "portal pass only"), **Measure Seams**, and **Legacy/Stitch Lightmap Seams**.

## Troubleshooting

- **Doorway shows only a flat colour / sky**: the renderer uses Forward+ or Deferred (switch it to Forward), the renderer feature is missing on the active URP renderer, the `PortalMask` layer doesn't exist, `partner` isn't set, or `maxPortalViews` is 0.
- **Nothing visible at all**: the camera's Culling Mask excludes `PortalMask`, or the mask material on `Mask` isn't one of `PortalMask_1..7`.
- **Flicker or a seam at the opening**: the frame/wall must be thicker than `obliqueFallbackDistance` (0.25 m) around the opening, and the portal plane flush with it.
- **Portal looks black right after crossing**: intended — other portals seen through a portal fade in over `portalFadeInTime`.
- **Player doesn't teleport**: `PortalSystem.LocalPlayer` isn't set, or `enableGameplay` is off.

## Using Claude Code

This folder has a `CLAUDE.md` with the integration steps. Open your project in Claude Code and paste this:

```text
Install the StencilPortals portal system into this Unity project and hook it up to my game.

1. Clone https://github.com/kade276333/StencilPortals into Assets/StencilPortals (git submodule if this
   project is a git repo, plain clone otherwise). Then read Assets/StencilPortals/CLAUDE.md and README.md
   and follow CLAUDE.md's integration checklist.
2. Before changing anything, look through the project and tell me:
   - the Unity version, the URP renderer assets in use and their Rendering Path (StencilPortals needs
     Forward; if a renderer is Forward+ or Deferred, ask me before switching it),
   - my player / camera rig and locomotion script, my grabbable or physics prop scripts, my avatar
     scripts, any per-object gravity, any mirror/reflection cameras, and my networking library,
   - which StencilPortals hooks (IPortalPlayer, IPortalTraveller, IPortalRig, IPortalGravity,
     SkipCamera) you plan to implement on which of my classes.
   Wait for my OK on that plan.
3. Then do it: add the PortalMask layer, add Portal Renderer Feature to every URP renderer in use, and
   write the adapters. Keep the dependency one-way (my code uses Portals, never edit StencilPortals'
   runtime code to reference my types). Wire references with serialized fields, not Find/GetComponent at
   runtime.
4. Don't enter Play mode, start a lightmap bake, or change scenes/prefabs beyond what's needed without
   asking me. When done, make sure everything compiles, and list every file you changed and anything I
   still need to do by hand in the Editor (e.g. placing a Portal Pair).
```

## Credits

Written almost entirely by Claude (Anthropic) through Claude Code, under kade276333's direction.

## License

Custom, see `LICENSE`. In short:
- **You can** use and modify it in any project, free or commercial, including games you sell.
- **You can't** sell the portal system itself (on an asset store, as a kit or template, behind a paywall, and so on), however heavily it has been modified.
- If you share it, share it for free and keep the license.
