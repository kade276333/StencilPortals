using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace Portals
{
    /// <summary>
    /// Stencil portals drawn into the main eye buffer, all inside the main native render pass:
    ///   BeforeRenderingOpaques  PortalDepth    doorway depth, so geometry behind a portal is never shaded
    ///   (URP opaques, skybox)
    ///   AfterRenderingSkybox    PortalStencil  mark doorway pixels nothing in front covers
    ///                           PortalFill     far depth + sky/fill colour (all portals at once)
    ///                           Portal View N  per portal: virtual stereo matrices, inner portals, opaques, transparents, restore matrices
    ///                           PortalRestore  portal-plane depth back in doorway pixels (for URP's transparents)
    ///   (URP transparents)
    /// Every raster pass writes only activeColorTexture / activeDepthTexture and samples nothing.
    /// </summary>
    public class PortalRendererFeature : ScriptableRendererFeature
    {
        DepthPass m_DepthPass;
        PortalPass m_PortalPass;

        public override void Create()
        {
            m_DepthPass = new DepthPass { renderPassEvent = RenderPassEvent.BeforeRenderingOpaques };
            m_PortalPass = new PortalPass { renderPassEvent = RenderPassEvent.AfterRenderingSkybox };
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (!PortalSystem.HasPortals || PortalSystem.MaskLayerMask == 0) return;
            Camera camera = renderingData.cameraData.camera;
            if (camera.cameraType == CameraType.Preview || camera.cameraType == CameraType.Reflection) return;
            if (PortalSystem.SkipCamera != null && PortalSystem.SkipCamera(camera)) return; // e.g. mirror cameras
            // no portal mask in view: record nothing at all
            if (!PortalSystem.AnyMaskVisible(camera)) return;
            renderer.EnqueuePass(m_DepthPass);
            renderer.EnqueuePass(m_PortalPass);
        }

        // ---- shared helpers -------------------------------------------------------------------------

        // In their own class so they initialise on first use while rendering, not during the
        // ScriptableObject constructor (Unity forbids TagToID there).
        static class Tags
        {
            public static readonly ShaderTagId Depth = new ShaderTagId("PortalDepth");
            public static readonly ShaderTagId Stencil = new ShaderTagId("PortalStencil");
            public static readonly ShaderTagId Fill = new ShaderTagId("PortalFill");
            public static readonly ShaderTagId Inner = new ShaderTagId("PortalInner");
            public static readonly ShaderTagId Restore = new ShaderTagId("PortalRestore");
            public static readonly ShaderTagId Fade = new ShaderTagId("PortalFade");
            public static readonly ShaderTagId[] Forward =
            {
                new ShaderTagId("UniversalForward"),
                new ShaderTagId("UniversalForwardOnly"),
                new ShaderTagId("SRPDefaultUnlit"),
            };
        }

        static void SetupAttachments(IRasterRenderGraphBuilder builder, UniversalCameraData cameraData, UniversalResourceData resourceData)
        {
            builder.SetRenderAttachment(resourceData.activeColorTexture, 0, AccessFlags.ReadWrite);
            builder.SetRenderAttachmentDepth(resourceData.activeDepthTexture, AccessFlags.ReadWrite);
            if (cameraData.xr.enabled)
            {
                // must match URP's opaque pass so the native render pass doesn't break
                bool canFoveateIntermediate = !Application.isMobilePlatform || XRSystem.GetRenderViewportScale() == 1.0f;
                bool passSupportsFoveation = canFoveateIntermediate || resourceData.isActiveTargetBackBuffer;
                builder.EnableFoveatedRasterization(cameraData.xr.supportsFoveatedRendering && passSupportsFoveation);
                builder.SetExtendedFeatureFlags(ExtendedFeatureFlags.MultiviewRenderRegionsCompatible);
            }
        }

        /// <summary>Renderer list of the portal masks (PortalMask layer) for one LightMode.</summary>
        static RendererListHandle MaskList(RenderGraph rg, CullingResults cull, Camera camera, ShaderTagId tag)
        {
            var ds = new DrawingSettings(tag, new SortingSettings(camera) { criteria = SortingCriteria.CommonOpaque })
            {
                perObjectData = PerObjectData.None,
                enableInstancing = true,
                enableDynamicBatching = false,
            };
            var fs = new FilteringSettings(RenderQueueRange.all, PortalSystem.MaskLayerMask);
            return rg.CreateRendererList(new RendererListParams(cull, ds, fs));
        }

        static RendererListHandle ListWithState(RenderGraph rg, CullingResults cull, DrawingSettings ds, FilteringSettings fs, RenderStateBlock rsb)
        {
            var tagValues = new NativeArray<ShaderTagId>(1, Allocator.Temp);
            var stateBlocks = new NativeArray<RenderStateBlock>(1, Allocator.Temp);
            tagValues[0] = ShaderTagId.none;
            stateBlocks[0] = rsb;
            var param = new RendererListParams(cull, ds, fs)
            {
                tagValues = tagValues,
                stateBlocks = stateBlocks,
                isPassTagName = false,
            };
            return rg.CreateRendererList(param);
        }

        static bool IsYFlipped(in RasterGraphContext ctx, in TextureHandle target)
        {
            return SystemInfo.graphicsUVStartsAtTop && ctx.GetTextureUVOrigin(target) == TextureUVOrigin.BottomLeft;
        }

        // ---- 1. depth (before opaques) --------------------------------------------------------------

        class DepthPass : ScriptableRenderPass
        {
            class PassData { public RendererListHandle list; }

            public DepthPass() { profilingSampler = new ProfilingSampler("Portal Depth"); }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var renderingData = frameData.Get<UniversalRenderingData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                var resourceData = frameData.Get<UniversalResourceData>();

                using var builder = renderGraph.AddRasterRenderPass<PassData>("Portal Depth", out PassData data, profilingSampler);
                data.list = MaskList(renderGraph, renderingData.cullResults, cameraData.camera, Tags.Depth);
                builder.UseRendererList(data.list);
                SetupAttachments(builder, cameraData, resourceData);
                builder.SetRenderFunc(static (PassData d, RasterGraphContext ctx) => ctx.cmd.DrawRendererList(d.list));
            }
        }

        // ---- 2. stencil, fill, views, restore (after skybox) -----------------------------------------

        class PortalPass : ScriptableRenderPass
        {
            class MaskData { public RendererListHandle list; }

            class ViewData
            {
                public UniversalCameraData cameraData;
                public TextureHandle color;
                public RendererListHandle inner, opaque, transparent;
                public PortalMatrices.ClipParams clip;
                public bool drawInner;
                public Matrix4x4 shineView, shineMain; // the shine's light turned by this portal, and back
            }

            readonly ProfilingSampler m_StencilSampler = new ProfilingSampler("Portal Stencil");
            readonly ProfilingSampler m_FillSampler = new ProfilingSampler("Portal Fill");
            readonly ProfilingSampler m_ViewSampler = new ProfilingSampler("Portal View");
            readonly ProfilingSampler m_RestoreSampler = new ProfilingSampler("Portal Restore");

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var renderingData = frameData.Get<UniversalRenderingData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                var resourceData = frameData.Get<UniversalResourceData>();
                Camera camera = cameraData.camera;

                AddMaskPass(renderGraph, "Portal Stencil", m_StencilSampler, renderingData, cameraData, resourceData, Tags.Stencil);
                AddMaskPass(renderGraph, "Portal Fill", m_FillSampler, renderingData, cameraData, resourceData, Tags.Fill);

                PortalSystem system = PortalSystem.Instance;
                int viewCount = system != null ? system.ViewCountFor(camera) : 0;
                for (int i = 0; i < viewCount; i++)
                    AddViewPass(renderGraph, cameraData, resourceData, system, system.views[i]);

                AddMaskPass(renderGraph, "Portal Fade", m_RestoreSampler, renderingData, cameraData, resourceData, Tags.Fade);
                AddMaskPass(renderGraph, "Portal Restore", m_RestoreSampler, renderingData, cameraData, resourceData, Tags.Restore);
            }

            static void AddMaskPass(RenderGraph rg, string name, ProfilingSampler sampler, UniversalRenderingData renderingData,
                UniversalCameraData cameraData, UniversalResourceData resourceData, ShaderTagId tag)
            {
                using var builder = rg.AddRasterRenderPass<MaskData>(name, out MaskData data, sampler);
                data.list = MaskList(rg, renderingData.cullResults, cameraData.camera, tag);
                builder.UseRendererList(data.list);
                SetupAttachments(builder, cameraData, resourceData);
                builder.SetRenderFunc(static (MaskData d, RasterGraphContext ctx) => ctx.cmd.DrawRendererList(d.list));
            }

            void AddViewPass(RenderGraph rg, UniversalCameraData cameraData, UniversalResourceData resourceData,
                PortalSystem system, in PortalSystem.View v)
            {
                using var builder = rg.AddRasterRenderPass<ViewData>("Portal View", out ViewData data, m_ViewSampler);
                Camera camera = cameraData.camera;

                // stencil == ref | filled, never written
                var rsb = new RenderStateBlock(RenderStateMask.Stencil)
                {
                    stencilReference = v.stencilRef | Portal.FilledBit,
                    stencilState = new StencilState(true, 15, 0, CompareFunction.Equal, StencilOp.Keep, StencilOp.Keep, StencilOp.Keep),
                };

                // portals seen through this portal: sky/fill only
                var innerDs = new DrawingSettings(Tags.Inner, new SortingSettings(camera) { criteria = SortingCriteria.CommonOpaque })
                {
                    perObjectData = PerObjectData.None,
                    enableInstancing = true,
                    enableDynamicBatching = false,
                };
                data.inner = ListWithState(rg, v.cull, innerDs, new FilteringSettings(RenderQueueRange.all, PortalSystem.MaskLayerMask), rsb);

                const PerObjectData perObject = PerObjectData.Lightmaps | PerObjectData.LightProbe | PerObjectData.OcclusionProbe | PerObjectData.ReflectionProbes;

                var opaqueSort = new SortingSettings(camera)
                {
                    criteria = SortingCriteria.CommonOpaque,
                    worldToCameraMatrix = v.virtualView,
                    cameraPosition = v.virtualEye,
                };
                var opaqueDs = new DrawingSettings(Tags.Forward[0], opaqueSort)
                {
                    perObjectData = perObject,
                    enableInstancing = true,
                    enableDynamicBatching = false,
                    mainLightIndex = -1,
                };
                for (int t = 1; t < Tags.Forward.Length; t++) opaqueDs.SetShaderPassName(t, Tags.Forward[t]);
                // not the ghost copy of your own head made for this portal (it sits at this view's eye)
                uint renderingLayers = ~PortalSystem.GhostSelfBit(v.stencilRef);
                data.opaque = ListWithState(rg, v.cull, opaqueDs, new FilteringSettings(RenderQueueRange.opaque, v.layerMask, renderingLayers), rsb);

                var transparentSort = opaqueSort;
                transparentSort.criteria = SortingCriteria.CommonTransparent;
                var transparentDs = opaqueDs;
                transparentDs.sortingSettings = transparentSort;
                data.transparent = ListWithState(rg, v.cull, transparentDs, new FilteringSettings(RenderQueueRange.transparent, v.layerMask, renderingLayers), rsb);

                builder.UseRendererList(data.inner);
                builder.UseRendererList(data.opaque);
                builder.UseRendererList(data.transparent);
                SetupAttachments(builder, cameraData, resourceData);
                builder.AllowGlobalStateModification(true);

                data.cameraData = cameraData;
                data.color = resourceData.activeColorTexture;
                data.clip = new PortalMatrices.ClipParams
                {
                    Tinv = v.Tinv,
                    oblique = v.oblique,
                    exitPosition = v.exitPosition,
                    beyondNormal = v.beyondNormal,
                    exitLocalToWorld = v.exitLocalToWorld,
                    exitHalfSize = v.exit.size * 0.5f,
                    clipOffset = system.clipPlaneOffset,
                    nearClip = camera.nearClipPlane,
                    fallbackDistance = system.obliqueFallbackDistance,
                    minDepthSteps = system.obliqueMinDepthSteps,
                };
                // Without the oblique plane (debugIdentity) the portal's own mask is in its view; it is not an
                // inner portal, so inner-portal masks are only drawn for real views.
                data.drawInner = v.oblique;
                data.shineView = PortalLighting.ViewShine(v.T);
                data.shineMain = PortalLighting.MainShine;

                builder.SetRenderFunc(static (ViewData d, RasterGraphContext ctx) =>
                {
                    bool yFlip = IsYFlipped(ctx, d.color);
                    PortalMatrices.Push(ctx.cmd, d.cameraData, yFlip, true, d.clip);
                    ctx.cmd.SetGlobalMatrix(PortalLighting.ShineRotPropertyId, d.shineView);
                    if (d.drawInner) ctx.cmd.DrawRendererList(d.inner);
                    ctx.cmd.DrawRendererList(d.opaque);
                    ctx.cmd.DrawRendererList(d.transparent);
                    // never let the virtual matrices (or the turned light) leak into later passes
                    PortalMatrices.Push(ctx.cmd, d.cameraData, yFlip, false, d.clip);
                    ctx.cmd.SetGlobalMatrix(PortalLighting.ShineRotPropertyId, d.shineMain);
                });
            }
        }
    }

    /// <summary>
    /// Sets the camera constants for a portal view ("the camera moves, not the geometry"). Mirrors URP's
    /// UniversalCameraData.PushBuiltinShaderConstantsXR (single-pass stereo, via SRP Core's
    /// XRBuiltinShaderConstants) and ScriptableRenderer.SetCameraMatrices (mono / multi-pass).
    /// With virtualEye = false it pushes the real matrices again.
    /// </summary>
    static class PortalMatrices
    {
        public struct ClipParams
        {
            public Matrix4x4 Tinv;
            public bool oblique;
            public Vector3 exitPosition;
            public Vector3 beyondNormal;       // exit plane normal, pointing away from the virtual eye
            public Matrix4x4 exitLocalToWorld; // exit portal transform (opening corners at +-exitHalfSize, z = 0)
            public Vector2 exitHalfSize;
            public float clipOffset;
            public float nearClip;
            public float fallbackDistance;
            public float minDepthSteps;
        }

        static readonly int s_WorldSpaceCameraPos = Shader.PropertyToID("_WorldSpaceCameraPos");
        static readonly int s_WorldToCamera = Shader.PropertyToID("unity_WorldToCamera");
        static readonly int s_CameraToWorld = Shader.PropertyToID("unity_CameraToWorld");
        static readonly int s_InvView = Shader.PropertyToID("unity_MatrixInvV");
        static readonly int s_InvProj = Shader.PropertyToID("unity_MatrixInvP");
        static readonly int s_InvViewProj = Shader.PropertyToID("unity_MatrixInvVP");

        public static void Push(RasterCommandBuffer cmd, UniversalCameraData cam, bool yFlip, bool virtualEye, in ClipParams clip)
        {
            XRPass xr = cam.xr;
            if (xr.enabled && xr.singlePassEnabled)
            {
                Matrix4x4 view0 = default, proj0 = default;
                for (int i = 0; i < 2; i++)
                {
                    Matrix4x4 view = cam.GetViewMatrix(i);
                    Matrix4x4 proj = cam.GetProjectionMatrix(i);
                    if (virtualEye) Virtualize(ref view, ref proj, clip);
                    if (i == 0) { view0 = view; proj0 = proj; }
                    XRBuiltinShaderConstants.UpdateBuiltinShaderConstants(view, proj, yFlip, i);
                }
                cmd.SetViewProjectionMatrices(view0, proj0);
                XRBuiltinShaderConstants.SetBuiltinShaderConstants(cmd);
                return;
            }

            {
                Matrix4x4 view = cam.GetViewMatrix(0);
                Matrix4x4 proj = cam.GetProjectionMatrix(0);
                if (virtualEye) Virtualize(ref view, ref proj, clip);
                cmd.SetViewProjectionMatrices(view, proj);

                Matrix4x4 gpuProj = GL.GetGPUProjectionMatrix(proj, yFlip);
                Matrix4x4 invView = Matrix4x4.Inverse(view);
                Matrix4x4 invProj = Matrix4x4.Inverse(gpuProj);
                Matrix4x4 worldToCamera = Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) * view;
                cmd.SetGlobalMatrix(s_WorldToCamera, worldToCamera);
                cmd.SetGlobalMatrix(s_CameraToWorld, worldToCamera.inverse);
                cmd.SetGlobalMatrix(s_InvView, invView);
                cmd.SetGlobalMatrix(s_InvProj, invProj);
                cmd.SetGlobalMatrix(s_InvViewProj, invView * invProj);
                cmd.SetGlobalVector(s_WorldSpaceCameraPos, invView.GetColumn(3));
            }
        }

        /// <summary>world -> virtual eye, plus the near plane that removes everything between it and the exit.</summary>
        static void Virtualize(ref Matrix4x4 view, ref Matrix4x4 proj, in ClipParams p)
        {
            view = view * p.Tinv;
            if (!p.oblique) return;

            Matrix4x4 camToWorld = view.inverse;
            Vector3 eye = camToWorld.GetColumn(3);
            Vector3 n = p.beyondNormal;
            float d = Vector3.Dot(n, p.exitPosition - eye);
            // An eye already past the clip plane (head in the doorway, one eye across) is in the destination
            // room: nothing between it and the exit needs clipping, and an oblique plane would face the wrong way.
            // An eye within the near-clip distance of the exit plane: the regular near plane already cuts that
            // thin slab. (The camera must also stay on the plane's negative side; a negative offset moves the
            // plane toward it.)
            if (d <= Mathf.Max(p.nearClip, -p.clipOffset) + 1e-4f) return;

            var planeWorld = new Vector4(n.x, n.y, n.z, -Vector3.Dot(n, p.exitPosition) - p.clipOffset);
            Matrix4x4 oblique = Oblique(proj, camToWorld.transpose * planeWorld);

            // Close to the exit plane and looking across it at a grazing angle, the oblique matrix leaves almost no
            // depth resolution for distant geometry (it all lands at nearly the same depth, far from reversed-Z's
            // precise zero), so the back faces of double-sided things beat their fronts. Then, while the virtual
            // eye is still within fallbackDistance of the exit plane (inside the portal's wall, where only the
            // doorway's own tunnel lies between it and the opening), use the regular projection with its near
            // plane pulled up to the opening's nearest corner: nothing seen through the opening is closer than that.
            if (d < p.fallbackDistance && DepthSteps(oblique, view, p) < p.minDepthSteps)
                proj = WithNear(proj, NearestOpeningDepth(view, p));
            else
                proj = oblique;
        }

        /// <summary>Lengyel's oblique near-plane projection (non-GPU projection, view-space plane).</summary>
        static Matrix4x4 Oblique(Matrix4x4 p, Vector4 clipPlaneView)
        {
            Vector4 q = p.inverse * new Vector4(Mathf.Sign(clipPlaneView.x), Mathf.Sign(clipPlaneView.y), 1f, 1f);
            Vector4 c = clipPlaneView * (2f / Vector4.Dot(clipPlaneView, q));
            p[2] = c.x - p[3];
            p[6] = c.y - p[7];
            p[10] = c.z - p[11];
            p[14] = c.w - p[15];
            return p;
        }

        static Vector3 OpeningPoint(in ClipParams p, int i)
        {
            // 0-3 corners, 4 centre
            if (i == 4) return p.exitLocalToWorld.MultiplyPoint3x4(Vector3.zero);
            float x = (i & 1) == 0 ? -p.exitHalfSize.x : p.exitHalfSize.x;
            float y = (i & 2) == 0 ? -p.exitHalfSize.y : p.exitHalfSize.y;
            return p.exitLocalToWorld.MultiplyPoint3x4(new Vector3(x, y, 0f));
        }

        /// <summary>
        /// Worst depth resolution through the opening: how many depth-buffer steps separate two surfaces 0.5 m
        /// apart at 50 m, along the rays through the opening's corners and centre.
        /// </summary>
        static float DepthSteps(in Matrix4x4 proj, in Matrix4x4 view, in ClipParams p)
        {
            float worst = float.MaxValue;
            for (int i = 0; i < 5; i++)
            {
                Vector3 pv = view.MultiplyPoint3x4(OpeningPoint(p, i));
                if (pv.z > -1e-4f) continue; // beside or behind the eye
                Vector3 u = pv.normalized;
                float z1 = GpuDepth(proj, u * 50f), z2 = GpuDepth(proj, u * 50.5f);
                // float32 ulp at that depth, but never finer than a 24-bit depth buffer
                float unit = Mathf.Max(Mathf.Abs(z1) * 1.1920929e-7f, 5.9604645e-8f);
                worst = Mathf.Min(worst, Mathf.Abs(z1 - z2) / unit);
            }
            return worst;
        }

        static float GpuDepth(in Matrix4x4 proj, Vector3 pView)
        {
            Vector4 h = proj * new Vector4(pView.x, pView.y, pView.z, 1f);
            float ndc = h.z / h.w;
            return SystemInfo.usesReversedZBuffer ? 0.5f - 0.5f * ndc : 0.5f + 0.5f * ndc;
        }

        /// <summary>View depth of the opening's nearest corner (a little in front of it), at least nearClip.</summary>
        static float NearestOpeningDepth(in Matrix4x4 view, in ClipParams p)
        {
            float nearest = float.MaxValue;
            for (int i = 0; i < 4; i++)
            {
                float depth = -view.MultiplyPoint3x4(OpeningPoint(p, i)).z;
                if (depth <= p.nearClip) return p.nearClip;
                nearest = Mathf.Min(nearest, depth);
            }
            return Mathf.Max(p.nearClip, nearest * 0.98f);
        }

        /// <summary>Same perspective projection with a different near plane (off-centre XR projections too).</summary>
        static Matrix4x4 WithNear(Matrix4x4 proj, float nearPlane)
        {
            float m22 = proj.m22, m23 = proj.m23;
            if (Mathf.Abs(m22 - 1f) < 1e-6f || Mathf.Abs(m22 + 1f) < 1e-6f) return proj;
            float n = m23 / (m22 - 1f), f = m23 / (m22 + 1f);
            if (!(nearPlane > n) || !(f > nearPlane)) return proj;
            proj.m22 = -(f + nearPlane) / (f - nearPlane);
            proj.m23 = -2f * f * nearPlane / (f - nearPlane);
            return proj;
        }
    }
}
