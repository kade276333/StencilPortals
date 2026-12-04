# StencilPortals — notes for Claude

This folder is a drop-in portal system living under the user's `Assets/` (not a UPM package). The user wants it
integrated into their game. README.md is the human doc; this file is how you do the integration.

## What's here

- `Runtime/Portal.cs` — one portal end. `PortalToPartner` (Matrix4x4) maps world space at this end to the partner; everything (render, teleport, ghosts, casts) uses it.
- `Runtime/PortalSystem.cs` (+ `PortalHooks.cs`, partial) — one per scene. Chooses views per camera, assigns stencil refs, detects crossings, owns hooks.
- `Runtime/PortalRendererFeature.cs` — URP Render Graph feature that draws masks (custom LightMode passes in `Shaders/PortalMask.shader`) and the views.
- `Runtime/PortalGhosts.cs` — renderer-only clones of rigs/travellers at the partner portal.
- `Runtime/PortalTraveller.cs` — default Rigidbody traveller.
- `Runtime/PortalLighting.cs` + `Shaders/PortalLighting.hlsl` — optional shader-graph lighting continuity.
- `Editor/` — Portal Pair menu, preview window, joined lightmap bake (`PortalJoinedBake` + `LayerIsolatedBake` + `PortalLightmapStitch.ExrImage`), seam probe.
- `Materials/PortalMask_1..7.mat` (stencil ref N, filled ref N+8) and `PortalMaskBox.asset` (shared unit mask mesh). Keep the `.meta` files: materials reference the shader by GUID.

## Integration checklist

Do these in order; check the project first and skip what's already done.

1. **Layer** `PortalMask` in `ProjectSettings/TagManager.asset`. If you edit the YAML directly, use an empty user slot (8-31) and tell the user. Optional layers: `Player`, `Cull` (see README).
2. **Rendering Path**: check each URP Renderer Data asset in use (`m_RenderingMode`: 0 = Forward, 2 = Forward+, 1 = Deferred, 3 = Deferred+). It must be Forward; ask before changing.
3. **Renderer feature**: add `PortalRendererFeature` to every URP Renderer Data asset in use (look up the pipeline assets in `ProjectSettings/GraphicsSettings.asset` / `QualitySettings.asset`). In the Editor this is Add Renderer Feature; done by hand it means adding a sub-asset to the renderer's `m_RendererFeatures` + `m_RendererFeatureMap`. Prefer asking the user to click it if the Editor is open.
4. **Find the player.** Search for the camera rig / locomotion script (XR Origin, CharacterController, a Rigidbody player, a custom `Player` class). Write a small adapter implementing `IPortalPlayer`:
   - `PortalHead` = the tracked/camera transform.
   - `OnPortalCrossed(portal, T)`: transform the rig root by `T` (pos `T.MultiplyPoint3x4`, rot `T.rotation * r`), rotate every world-space velocity / cached position the locomotion keeps (last hand positions, smoothing buffers, rigidbody velocity) by `T.rotation`. CharacterController: disable → move → enable. Then `portal.TransferGravity(...)` if the game has `IPortalGravity`.
   - Register: `PortalSystem.LocalPlayer = this` in OnEnable, clear in OnDisable.
   - Prefer adding the interface to the existing player class if it already owns that state; otherwise a separate component referencing it via a serialized field (no `Find`/`GetComponent` at runtime).
5. **Props**: for plain Rigidbodies, add `PortalTraveller`. For grab/network scripts, implement `IPortalTraveller` on them (`CanPortalTeleport` false while held / kinematic / not state authority; `PortalTeleport` also triggers the network library's teleport/snap so interpolation doesn't smear across the map).
6. **Avatars**: implement `IPortalRig` on the avatar (local + remote) so arms reaching through show on the far side. `RigRoot` = the visual hierarchy root.
7. **Mirror cameras**: if the project has its own reflection/mirror cameras, set `PortalSystem.SkipCamera`.
8. **Portals in scenes**: GameObject → Portals → Portal Pair, or build by hand: Portal GameObject (scale 1) with child `Mask` on layer `PortalMask`, MeshFilter = `PortalMaskBox`, MeshRenderer = `PortalMask_N`, assigned to `Portal.maskRenderer`; set `partner` on both ends; one `PortalSystem` in the scene.

## Rules

- Don't edit the package's runtime code to reach into game types — the dependency goes game → `Portals`, never the other way. Add a hook in `PortalHooks.cs` if one is genuinely missing.
- `Portal` transforms must stay at scale (1,1,1); size lives on `Portal.size`.
- The mask box extends 0.15 m behind the plane; walls/frames around an opening must be at least that thick (0.25 m to avoid the oblique fallback).
- URP Rendering Path must be **Forward**. Forward+ and Deferred are not supported; if the project uses them, tell the user and ask before switching (it changes their lighting limits).
- The renderer feature requires Render Graph (Unity 6 URP default). Don't port it to the legacy `Execute` path.
- Baked-light continuity is `Tools/Portals/Bake Portal Lighting` (the joined bake). Don't add fake lights to hide seams. Never start a bake without asking the user, because it takes a long time and rewrites lightmaps.
- Entering Play mode may have side effects in the user's project (networking, VR runtime). Ask before doing it.

## Verifying without Play mode

Compile check: everything in `Runtime/` and `Editor/` must compile against UnityEngine + URP only. After writing adapters, confirm in the Unity console (or by building) that there are no errors, and confirm `PortalSystem.LocalPlayer` is assigned by the player's OnEnable.
