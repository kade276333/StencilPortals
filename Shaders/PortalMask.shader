// Stencil portal mask. Drawn only by PortalRendererFeature (renderer lists by LightMode tag), never by
// URP's own passes: the PortalMask layer is removed from the renderer's Opaque/Transparent layer masks.
//
// Stencil layout: bits 0-2 = portal ref (1-7), bit 3 = "filled" (set by PortalFill).
// No discard/clip() and no SV_Depth anywhere, so early depth rejection (LRZ) stays on.
Shader "Hidden/Portal/Mask"
{
    Properties
    {
        [IntRange] _StencilRef ("Stencil Ref", Range(1, 7)) = 1
        // Must be _StencilRef + 8. Set in each PortalMask_N material.
        [IntRange] _StencilRefFilled ("Stencil Ref Filled", Range(9, 15)) = 9
        _FillColor ("Fill Color", Color) = (0.55, 0.75, 1, 1)
        // x = cos(yaw), y = sin(yaw), z = 1 to show the sky instead of _FillColor. Set per portal.
        _PortalSkyRot ("Sky Rotation", Vector) = (1, 0, 0, 0)
        // black overlay over this portal's view (fade-in after going through another portal). Set per portal.
        _PortalFade ("Fade To Black", Float) = 0
        // 1 while a view is drawn through this portal for the current camera. 0 = inactive (scene view, partner
        // disabled/unlinked, out of range): the doorway shows the animated "dead portal" warp instead of the sky.
        _PortalLive ("Live", Float) = 1
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Opaque" "Queue" = "Geometry" }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        CBUFFER_START(UnityPerMaterial)
            half4 _FillColor;
            float4 _PortalSkyRot;
            float _StencilRef;
            float _StencilRefFilled;
            float _PortalFade;
            float _PortalLive;
        CBUFFER_END

        // Globals set by PortalSystem from RenderSettings.skybox (Skybox/Cubemap).
        TEXTURECUBE(_PortalSkyCube);
        SAMPLER(sampler_PortalSkyCube);
        float4 _PortalSkyCube_HDR; // decode instructions (RGBM / dLDR / HDR) for the sky cubemap
        float4 _PortalSkyScale; // rgb = tint * colour-space double * exposure

        #define PORTAL_MASK_DEPTH 0.15
        // The extruded sides lean inward by this much at the back (object units of the unit box, so it scales
        // with the opening), so they never sit exactly on a door frame's inner walls (coplanar faces z-fight when
        // the head is in the opening). Matches Portal.MaskTaper. Object z is unscaled (metres).
        #define PORTAL_MASK_TAPER 0.02

        struct Attributes
        {
            float4 positionOS : POSITION;
            float2 uv : TEXCOORD0; // x = 1 on the front face
            UNITY_VERTEX_INPUT_INSTANCE_ID
        };

        struct VaryingsPos
        {
            float4 positionCS : SV_POSITION;
            UNITY_VERTEX_OUTPUT_STEREO
        };

        struct VaryingsFill
        {
            float4 positionCS : SV_POSITION;
            float3 viewDirWS : TEXCOORD0;
            UNITY_VERTEX_OUTPUT_STEREO
        };

        struct VaryingsRect
        {
            float4 positionCS : SV_POSITION;
            float2 ndc : TEXCOORD0;
            UNITY_VERTEX_OUTPUT_STEREO
        };

        // A camera more than the box depth behind the portal plane is looking at the portal's back:
        // collapse the mask so it never shows from behind. Per eye, so an eye that has just crossed the
        // plane (head still in front) keeps the doorway.
        bool CameraBehindMask()
        {
            float3 camOS = TransformWorldToObject(GetCameraPositionWS());
            return camOS.z < -PORTAL_MASK_DEPTH;
        }

        static const float4 kCollapsed = float4(0, 0, 0, 1); // zero-area triangle: never rasterised

        // An eye already past the portal plane (walking in sideways, head not across yet) looks back at the front
        // face from behind: through it lies the room it came from, which the main scene draws. So for such an eye
        // the front face is not doorway; the box's sides and back still are.
        bool FrontFaceSkipped(Attributes v)
        {
            return v.uv.x > 0.5 && TransformWorldToObject(GetCameraPositionWS()).z < 0.0;
        }

        VaryingsPos VertPos(Attributes v)
        {
            VaryingsPos o;
            UNITY_SETUP_INSTANCE_ID(v);
            UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
            o.positionCS = (CameraBehindMask() || FrontFaceSkipped(v)) ? kCollapsed : TransformObjectToHClip(v.positionOS.xyz);
            return o;
        }

        // Front face only, at its real depth (PortalRestore).
        VaryingsPos VertFront(Attributes v)
        {
            VaryingsPos o;
            UNITY_SETUP_INSTANCE_ID(v);
            UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
            bool keep = v.uv.x > 0.5 && !CameraBehindMask() && !FrontFaceSkipped(v);
            o.positionCS = keep ? TransformObjectToHClip(v.positionOS.xyz) : kCollapsed;
            return o;
        }

        // PortalFill. The front face's 4 vertices become the corners of a screen-space rectangle (this eye's
        // bounds of the whole mask box, or the full screen if any box corner is behind the eye), at the far
        // plane with w = 1. Pushing the box's own vertices to the far plane (z = far * w) breaks near-plane
        // clipping as soon as a corner is behind the eye (head in or beside the doorway): parts of the fill
        // vanish, depth isn't reset, and the doorway flickers sky/black. The stencil test still limits the
        // fill to the doorway pixels.
        VaryingsRect VertFillRect(Attributes v)
        {
            VaryingsRect o;
            UNITY_SETUP_INSTANCE_ID(v);
            UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
            o.ndc = 0;
            if (v.uv.x < 0.5 || CameraBehindMask())
            {
                o.positionCS = kCollapsed;
                return o;
            }

            float hx = abs(v.positionOS.x), hy = abs(v.positionOS.y);
            float2 mn = float2(1e9, 1e9), mx = float2(-1e9, -1e9);
            bool behind = false;
            [unroll]
            for (int i = 0; i < 8; i++)
            {
                bool back = (i & 4) != 0;
                float ex = back ? hx - PORTAL_MASK_TAPER : hx;
                float ey = back ? hy - PORTAL_MASK_TAPER : hy;
                float3 c = float3((i & 1) ? ex : -ex, (i & 2) ? ey : -ey, back ? -PORTAL_MASK_DEPTH : 0.0);
                float4 cs = TransformObjectToHClip(c);
                if (cs.w <= 1e-4)
                {
                    behind = true;
                }
                else
                {
                    float2 n = cs.xy / cs.w;
                    mn = min(mn, n);
                    mx = max(mx, n);
                }
            }
            if (behind)
            {
                mn = float2(-1, -1);
                mx = float2(1, 1);
            }
            mn = clamp(mn, -1.0, 1.0);
            mx = clamp(mx, -1.0, 1.0);

            float2 corner = float2(v.positionOS.x > 0 ? mx.x : mn.x, v.positionOS.y > 0 ? mx.y : mn.y);
            o.positionCS = float4(corner, UNITY_RAW_FAR_CLIP_VALUE, 1.0);
            o.ndc = corner;
            return o;
        }

        VaryingsFill VertFillCommon(Attributes v, bool hidden)
        {
            VaryingsFill o;
            UNITY_SETUP_INSTANCE_ID(v);
            UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
            float3 positionWS = TransformObjectToWorld(v.positionOS.xyz);
            o.positionCS = hidden ? kCollapsed : TransformWorldToHClip(positionWS);
            o.viewDirWS = positionWS - GetCameraPositionWS();
            return o;
        }

        // Inside a portal view the camera is the virtual eye. A portal it sees from behind is not a doorway;
        // that includes the exit portal itself (the virtual eye always sits behind it), which is what lets
        // the oblique clip plane sit exactly on, or slightly before, the exit plane with no seam.
        VaryingsFill VertInner(Attributes v)
        {
            UNITY_SETUP_INSTANCE_ID(v);
            float3 camOS = TransformWorldToObject(GetCameraPositionWS());
            // Also hidden right in front of it: an eye that crossed the plane first (walking in sideways) sees the
            // exit portal from millimetres away, and its sky fill would cover that eye.
            return VertFillCommon(v, camOS.z <= PORTAL_MASK_DEPTH);
        }

        half4 FragNull(VaryingsPos i) : SV_Target
        {
            UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
            return 0;
        }

        // Empty doorway pixels: the sky as seen through the portal (its yaw folded into _PortalSkyRot),
        // or the flat fill colour. d = world-space view direction.
        half4 PortalFillColor(float3 d)
        {
            half3 color = _FillColor.rgb;
            UNITY_BRANCH
            if (_PortalSkyRot.z > 0.5)
            {
                float c = _PortalSkyRot.x, s = _PortalSkyRot.y;
                float3 dir = float3(c * d.x + s * d.z, d.y, -s * d.x + c * d.z);
                // same as Skybox/Cubemap: DecodeHDR(tex, _Tex_HDR) * tint * colour-space double * exposure
                half4 tex = SAMPLE_TEXTURECUBE_LOD(_PortalSkyCube, sampler_PortalSkyCube, dir, 0);
                // DecodeHDREnvironment (EntityLighting.hlsl), inlined: dLDR/RGBM-encoded cubemaps (mobile) need it,
                // true HDR formats decode to themselves
                half alpha = max(_PortalSkyCube_HDR.w * (tex.a - 1.0) + 1.0, 0.0);
                color = (_PortalSkyCube_HDR.x * PositivePow(alpha, _PortalSkyCube_HDR.y)) * tex.rgb * (half3)_PortalSkyScale.rgb;
            }
            return half4(color, 1);
        }

        half4 FragFill(VaryingsFill i) : SV_Target
        {
            UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
            return PortalFillColor(i.viewDirWS);
        }

        // A portal seen through a portal: black (it fades into its real view once you go through, see PortalFade).
        half4 FragInner(VaryingsFill i) : SV_Target
        {
            UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
            return half4(0, 0, 0, 1);
        }

        // PortalFade: same screen rectangle as the fill, skipped entirely when there is nothing to fade.
        VaryingsRect VertFade(Attributes v)
        {
            VaryingsRect o = VertFillRect(v);
            if (_PortalFade <= 0.001) o.positionCS = kCollapsed;
            return o;
        }

        half4 FragFade(VaryingsRect i) : SV_Target
        {
            UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
            return half4(0, 0, 0, saturate(_PortalFade));
        }

        // ---- Inactive portal: a melting, colour-cycling warp on the opening ----------------------------------
        float PortalHash(float2 p)
        {
            p = frac(p * float2(123.34, 456.21));
            p += dot(p, p + 45.32);
            return frac(p.x * p.y);
        }

        float PortalNoise(float2 p)
        {
            float2 i = floor(p), f = frac(p);
            float2 u = f * f * (3.0 - 2.0 * f);
            float a = PortalHash(i), b = PortalHash(i + float2(1, 0)), c = PortalHash(i + float2(0, 1)), d = PortalHash(i + 1.0);
            return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
        }

        float PortalFbm(float2 p)
        {
            float s = 0.0, a = 0.5;
            [unroll] for (int k = 0; k < 4; k++) { s += a * PortalNoise(p); p = p * 2.03 + 17.1; a *= 0.5; }
            return s;
        }

        half3 PortalPalette(float h) { return 0.5 + 0.5 * cos(6.28318 * (h + float3(0.0, 0.33, 0.67))); }

        // m = metres on the opening from its centre, halfSize = half the opening in metres.
        half3 PortalWarp(float2 m, float2 halfSize)
        {
            float t = _Time.y;
            float2 mp = floor(m * 24.0) / 24.0; // pixelated, like the rest of the art
            // melting: everything flows downward and stretches into drips
            float2 p = float2(mp.x * 1.6, mp.y * 0.9 + t * 0.35);
            float2 q = float2(PortalFbm(p + float2(0.0, t * 0.15)), PortalFbm(p + float2(5.2, 1.3) - t * 0.1));
            float2 r = float2(PortalFbm(p + 3.0 * q + float2(1.7, 9.2) + t * 0.12),
                              PortalFbm(p + 3.0 * q + float2(8.3, 2.8) - float2(0.0, t * 0.4)));
            float f = PortalFbm(p + 3.5 * r);
            half3 col = PortalPalette(f * 1.4 + length(q) * 0.6 + t * 0.07);
            col *= 0.35 + 1.1 * f * f + 0.4 * r.y;
            col += 0.5 * smoothstep(0.62, 0.8, f);                      // bright drips along the ridges
            // darker towards the frame, with a thin glowing rim
            float2 e2 = halfSize - abs(mp);
            float e = min(e2.x, e2.y);
            col *= lerp(0.25, 1.0, smoothstep(0.0, 0.25, e));
            col += (1.0 - smoothstep(0.0, 0.05, e)) * 0.9 * PortalPalette(t * 0.2 + mp.y * 0.5);
            return col;
        }

        // The pixel's point on the opening (object space of the unit mask box, z = 0 plane), in metres.
        half4 PortalInactive(float3 dirWS)
        {
            float3 camOS = TransformWorldToObject(GetCameraPositionWS());
            float3 dOS = mul((float3x3)GetWorldToObjectMatrix(), dirWS);
            float k = abs(dOS.z) > 1e-5 ? -camOS.z / dOS.z : 0.0;
            float2 hit = camOS.xy + dOS.xy * k;
            float2 size = float2(length(GetObjectToWorldMatrix()._m00_m10_m20), length(GetObjectToWorldMatrix()._m01_m11_m21));
            return half4(PortalWarp(hit * size, size * 0.5), 1);
        }

        // View direction for this pixel's NDC, from the same projection and view matrices that placed it (not the
        // inverse matrices: URP's unity_MatrixInvP doesn't always carry the render-target flip, which made the sky
        // sample the wrong direction). Perspective: ndc.x = (P00 x + P02 z) / -z, so on the z = -1 plane
        // x = (ndc.x + P02) / P00 (y likewise); the view rotation is orthonormal, so its transpose inverts it.
        half4 FragFillRect(VaryingsRect i) : SV_Target
        {
            UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
            float4x4 P = UNITY_MATRIX_P;
            float3 dirVS = float3((i.ndc.x + P._m02) / P._m00, (i.ndc.y + P._m12) / P._m11, -1.0);
            float3 dirWS = mul(transpose((float3x3)UNITY_MATRIX_V), dirVS);
            UNITY_BRANCH
            if (_PortalLive < 0.5) return PortalInactive(dirWS);
            return PortalFillColor(dirWS);
        }
        ENDHLSL

        // 1. Before opaques: doorway depth, so main-scene geometry behind the portal is never shaded.
        Pass
        {
            Name "PortalDepth"
            Tags { "LightMode" = "PortalDepth" }
            Cull Off
            ZWrite On
            ZTest LEqual
            ColorMask 0

            HLSLPROGRAM
            #pragma target 3.5
            #pragma multi_compile_instancing
            #pragma vertex VertPos
            #pragma fragment FragNull
            ENDHLSL
        }

        // 2. After opaques + skybox: mark doorway pixels that nothing in front of the portal covers.
        Pass
        {
            Name "PortalStencil"
            Tags { "LightMode" = "PortalStencil" }
            Cull Off
            ZWrite Off
            ZTest LEqual
            ColorMask 0
            Stencil
            {
                Ref [_StencilRef]
                Comp Always
                Pass Replace
            }

            HLSLPROGRAM
            #pragma target 3.5
            #pragma multi_compile_instancing
            #pragma vertex VertPos
            #pragma fragment FragNull
            ENDHLSL
        }

        // 3. Reset doorway depth to the far plane and paint the sky/fill colour (screen-space rectangle per
        //    eye, see VertFillRect). Pass Invert on bit 3 marks the pixel filled.
        Pass
        {
            Name "PortalFill"
            Tags { "LightMode" = "PortalFill" }
            Cull Off
            ZWrite On
            ZTest Always
            Stencil
            {
                Ref [_StencilRef]
                ReadMask 15
                WriteMask 8
                Comp Equal
                Pass Invert
            }

            HLSLPROGRAM
            #pragma target 3.5
            #pragma multi_compile_instancing
            #pragma vertex VertFillRect
            #pragma fragment FragFillRect
            ENDHLSL
        }

        // 4. Inside a portal view: a portal seen through a portal shows only its sky/fill (no recursion).
        //    Real depth, so destination geometry behind it is rejected. The stencil test is replaced by
        //    the view pass's RenderStateBlock (outer portal's ref | 8).
        Pass
        {
            Name "PortalInner"
            Tags { "LightMode" = "PortalInner" }
            Cull Off
            ZWrite On
            ZTest LEqual
            Stencil
            {
                Ref 0
                Comp Never
            }

            HLSLPROGRAM
            #pragma target 3.5
            #pragma multi_compile_instancing
            #pragma vertex VertInner
            #pragma fragment FragInner
            ENDHLSL
        }

        // 4b. After the portal views: black overlay while a portal fades in (only drawn when _PortalFade > 0).
        Pass
        {
            Name "PortalFade"
            Tags { "LightMode" = "PortalFade" }
            Cull Off
            ZWrite Off
            ZTest Always
            Blend SrcAlpha OneMinusSrcAlpha
            Stencil
            {
                Ref [_StencilRefFilled]
                ReadMask 15
                Comp Equal
            }

            HLSLPROGRAM
            #pragma target 3.5
            #pragma multi_compile_instancing
            #pragma vertex VertFade
            #pragma fragment FragFade
            ENDHLSL
        }

        // 5. After all portal views: put the portal plane's depth back in filled doorway pixels, so URP's
        //    transparents behind the portal (in the main scene) can't draw over the destination.
        Pass
        {
            Name "PortalRestore"
            Tags { "LightMode" = "PortalRestore" }
            Cull Off
            ZWrite On
            ZTest Always
            ColorMask 0
            Stencil
            {
                Ref [_StencilRefFilled]
                ReadMask 15
                Comp Equal
            }

            HLSLPROGRAM
            #pragma target 3.5
            #pragma multi_compile_instancing
            #pragma vertex VertFront
            #pragma fragment FragNull
            ENDHLSL
        }
    }
}
