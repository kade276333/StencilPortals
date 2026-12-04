// PortalLighting.hlsl
// Custom Functions for Master.shadergraph that make lighting continuous through portals. Globals are set by
// Portals.PortalLighting (C#).
//
//  * ToonShine: the stylised highlight + rim. Its light direction is rotated by the portals: every portal you
//    walk through turns it with you, and a view through a portal turns it by that portal. So the light seems to come
//    from the same side before, while and after you go through, however the two ends are rotated.
//  * PortalProbeBlend: near a portal opening, probe (APV) lighting fades halfway toward the probe lighting at the same
//    spot in front of the partner portal. Both sides meet at the same 50/50 mix in the opening, so nothing lit by
//    probes (players, items, props) pops as it goes through. Lightmapped surfaces are left alone (the portal bake
//    joins those). Done as a correction on emission: albedo * (blended - own probe light).

#ifndef PORTAL_LIGHTING_INCLUDED
#define PORTAL_LIGHTING_INCLUDED

#define PORTAL_APV_MAX 8

float4x4 _PortalShineRot;   // rotation for the shine's light direction (3x3 part)
float _PortalShineOn;       // 0 until the C# side has set _PortalShineRot (an unset matrix is all zeros)

float4x4 _PortalApvWorldToLocal[PORTAL_APV_MAX]; // world -> portal space (opening at z = 0, front = +z)
float4x4 _PortalApvMirrorToPartner[PORTAL_APV_MAX]; // world -> the mirrored spot in front of the partner
float4x4 _PortalApvToPartner[PORTAL_APV_MAX];    // world -> partner (rotation used for normals / view)
float4 _PortalApvParams[PORTAL_APV_MAX];         // xy = opening half size, z = blend distance (m), w unused
float _PortalApvCount;

// ---------------------------------------------------------------------------------------------------------------
// Shine (was an inline function in the graph; same maths, plus the portal rotation of L)

void ToonShine_float(float3 MainNormalTS, UnityTexture2D ShineNormalMap, float2 UV, float NormalStrength,
                     float3 NormalWS, float3 TangentWS, float3 BitangentWS, float3 ViewWS, float3 DPIn,
                     float FollowLight, float Power, float Edge, float Size, float Softness,
                     float HighlightStrength, float RimStrength, out float Shine)
{
    // --- shine normal: blend main normal map with the shine detail normal (whiteout), then TS -> WS
    float3 d = UnpackNormalScale(SAMPLE_TEXTURE2D(ShineNormalMap.tex, ShineNormalMap.samplerstate, UV), NormalStrength);
    float3 m = normalize(MainNormalTS);
    float3 nts = normalize(float3(m.xy + d.xy, m.z * d.z));
    float3 n = normalize(TangentWS * nts.x + BitangentWS * nts.y + NormalWS * nts.z);
    float3 v = normalize(ViewWS);

    // --- light dir: fixed DPIn, optionally blended toward URP main light, then turned by the portals
    float3 L = DPIn;
    L = dot(L, L) > 1e-5 ? normalize(L) : float3(0, 1, 0);
#if !defined(SHADERGRAPH_PREVIEW)
    float3 ml = _MainLightPosition.xyz;
    if (dot(ml, ml) > 1e-4) L = normalize(lerp(L, normalize(ml), saturate(FollowLight)) + 1e-5);
    if (_PortalShineOn > 0.5) L = normalize(mul((float3x3)_PortalShineRot, L) + 1e-6);
#endif

    float ndv = saturate(dot(n, v));

    // --- toon highlight blob (Blinn half-vector, hard AA'd edge)
    float3 h = normalize(L + v);
    float specPow = exp2(lerp(10.0, 3.0, saturate(Size)));   // Size 0 = pin-point, 1 = big blob
    float spec = pow(saturate(dot(n, h)), specPow);
    float sw = max(Softness, fwidth(spec) * 1.5);
    float hi = smoothstep(0.5 - sw, 0.5 + sw, spec);
    // small inner hot-spot for that glossy "plastic toy" pop
    float core = smoothstep(0.92 - sw, 0.92 + sw, spec);
    hi = hi + core * 0.5;

    // --- rim (fresnel^Power masked by the light side, thresholded at Edge), AA'd
    float rim = pow(1.0 - ndv, max(Power, 0.01)) * saturate(dot(n, L));
    float rw = max(Softness, fwidth(rim) * 1.5);
    rim = smoothstep(Edge - rw, Edge + rw, rim);

    Shine = max(hi * HighlightStrength, rim * RimStrength);
}

void ToonShine_half(half3 MainNormalTS, UnityTexture2D ShineNormalMap, half2 UV, half NormalStrength,
                    half3 NormalWS, half3 TangentWS, half3 BitangentWS, half3 ViewWS, half3 DPIn,
                    half FollowLight, half Power, half Edge, half Size, half Softness,
                    half HighlightStrength, half RimStrength, out half Shine)
{
    float s;
    ToonShine_float(MainNormalTS, ShineNormalMap, UV, NormalStrength, NormalWS, TangentWS, BitangentWS, ViewWS, DPIn,
                    FollowLight, Power, Edge, Size, Softness, HighlightStrength, RimStrength, s);
    Shine = s;
}

// ---------------------------------------------------------------------------------------------------------------
// Probe light blended through portal openings

void PortalProbeBlend_float(float3 Emission, float3 BaseColor, float3 PositionWS, float3 NormalWS, out float3 Out)
{
    Out = Emission;
#if !defined(SHADERGRAPH_PREVIEW) && !defined(LIGHTMAP_ON) && defined(UNIVERSAL_GLOBAL_ILLUMINATION_INCLUDED) && (defined(PROBE_VOLUMES_L1) || defined(PROBE_VOLUMES_L2))
    int count = (int)_PortalApvCount;
    [loop] for (int i = 0; i < count; i++)
    {
        float3 l = mul(_PortalApvWorldToLocal[i], float4(PositionWS, 1.0)).xyz;
        float4 prm = _PortalApvParams[i];
        if (l.z < 0.0 || l.z > prm.z) continue;          // only in front of the opening, within the blend distance
        float2 outside = max(abs(l.xy) - prm.xy, 0.0);    // beyond the frame: fade out sideways too
        float side = saturate(1.0 - length(outside) / max(prm.z * 0.5, 1e-3));
        float w = 0.5 * (1.0 - l.z / prm.z) * side;
        if (w <= 0.001) continue;

        float3 n = normalize(NormalWS);
        float3 v = GetWorldSpaceNormalizeViewDir(PositionWS);
        float3x3 R = (float3x3)_PortalApvToPartner[i];
        float3 p2 = mul(_PortalApvMirrorToPartner[i], float4(PositionWS, 1.0)).xyz;
        float3 n2 = normalize(mul(R, n));
        float3 v2 = normalize(mul(R, v));
        uint layer = GetMeshRenderingLayer();

        float3 here, there;
        float4 occ;
        EvaluateAdaptiveProbeVolume(PositionWS, n, v, float2(0, 0), layer, here, occ);
        EvaluateAdaptiveProbeVolume(p2, n2, v2, float2(0, 0), layer, there, occ);
        Out += BaseColor * (there - here) * w;
        break; // the nearest opening is enough (openings don't overlap)
    }
#endif
}

void PortalProbeBlend_half(half3 Emission, half3 BaseColor, float3 PositionWS, half3 NormalWS, out half3 Out)
{
    float3 o;
    PortalProbeBlend_float(Emission, BaseColor, PositionWS, NormalWS, o);
    Out = o;
}

#endif
