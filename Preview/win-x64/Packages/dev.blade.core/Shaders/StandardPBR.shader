Shader "Blade/Standard PBR"
{
    Properties
    {
        _BaseColor ("Base Color", Color) = (1, 1, 1, 1)
        _Metallic ("Metallic", Range(0, 1)) = 0
        _Specular ("Specular", Range(0, 1)) = 0.5
        _Roughness ("Roughness", Range(0, 1)) = 0.5
        _Occlusion ("Ambient Occlusion", Range(0, 1)) = 1
        _EmissiveColor ("Emissive Color", Color) = (0, 0, 0, 1)
        _ClearCoat ("Clear Coat", Range(0, 1)) = 0
        _UVTilingOffset ("UV Tiling & Offset", Vector) = (1, 1, 0, 0)
        _BaseColorMap ("Base Color Map", 2D) = "white" {}
        _MetallicRoughnessMap ("Metallic (B) / Roughness (G)", 2D) = "white" {}
        _NormalMap ("Normal Map", 2D) = "bump" {}
        _OcclusionMap ("Ambient Occlusion Map", 2D) = "white" {}
        _EmissiveMap ("Emissive Map", 2D) = "black" {}
    }
    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        Pass
        {
            Cull Back
            ZWrite On
            ZTest Less
            Blend Off

            HLSLPROGRAM
            #pragma vertex VSMain
            #pragma fragment PSMain

            static const float PI = 3.14159265359;

            struct Varyings
            {
                float4 position : SV_POSITION;
                float3 worldPos : TEXCOORD0;
                float2 uv : TEXCOORD1;
                float3 worldNormal : TEXCOORD2;
            };

            Varyings VSMain(float3 position : POSITION, float2 uv : TEXCOORD0, float3 normal : NORMAL)
            {
                Varyings output;
                float4 worldPos = mul(World, float4(position, 1));
                output.position = mul(Projection, mul(View, worldPos));
                output.worldPos = worldPos.xyz;
                output.worldNormal = BladeTransformObjectNormal(normal);
                output.uv = uv * _UVTilingOffset.xy + _UVTilingOffset.zw;
                return output;
            }

            // Unreal-style Cook-Torrance GGX BRDF
            float D_GGX(float a2, float NoH)
            {
                float d = (NoH * a2 - NoH) * NoH + 1.0;
                return a2 / max(PI * d * d, 1e-5);
            }

            float Vis_SmithJointApprox(float a2, float NoV, float NoL)
            {
                float a = sqrt(a2);
                float visV = NoL * (NoV * (1.0 - a) + a);
                float visL = NoV * (NoL * (1.0 - a) + a);
                return 0.5 / max(visV + visL, 1e-5);
            }

            float3 F_Schlick(float3 f0, float VoH)
            {
                float fc = pow(saturate(1.0 - VoH), 5.0);
                return f0 + (1.0 - f0) * fc;
            }

            float4 PSMain(Varyings input) : SV_TARGET
            {
                float3 N = BladeNormalizeSurfaceNormal(input.worldNormal);

                // Camera world position from inverse view translation
                float3 camPos = -float3(
                    dot(View[0].xyz, View._m03_m13_m23),
                    dot(View[1].xyz, View._m03_m13_m23),
                    dot(View[2].xyz, View._m03_m13_m23));
                float3 V = normalize(camPos - input.worldPos);
                float3 L = normalize(float3(0.45, 0.80, 0.38));
                float3 H = normalize(V + L);

                float NoV = saturate(abs(dot(N, V)) + 1e-5);
                float NoL = saturate(dot(N, L));
                float NoH = saturate(dot(N, H));
                float VoH = saturate(dot(V, H));

                float3 baseColor = (Color * _BaseColor).rgb;
                float metallic = saturate(_Metallic);
                float roughness = clamp(_Roughness, 0.045, 1.0);
                float dielectricF0 = 0.08 * saturate(_Specular);
                float3 diffuseColor = baseColor * (1.0 - metallic);
                float3 f0 = lerp(float3(dielectricF0, dielectricF0, dielectricF0), baseColor, metallic);

                float a = roughness * roughness;
                float a2 = a * a;
                float D = D_GGX(a2, NoH);
                float Vis = Vis_SmithJointApprox(a2, NoV, NoL);
                float3 F = F_Schlick(f0, VoH);

                float3 directSpecular = D * Vis * F;
                float3 directDiffuse = diffuseColor * (1.0 / PI) * (1.0 - F);
                float3 directLight = (directDiffuse + directSpecular) * NoL * 2.6;

                // Clear Coat secondary lobe (UE ClearCoat shading model)
                float clearCoat = saturate(_ClearCoat);
                if (clearCoat > 0.001)
                {
                    float ccA2 = pow(0.1, 4.0);
                    float ccD = D_GGX(ccA2, NoH);
                    float ccVis = Vis_SmithJointApprox(ccA2, NoV, NoL);
                    float ccF = F_Schlick(float3(0.04, 0.04, 0.04), VoH).x * clearCoat;
                    directLight = directLight * (1.0 - ccF) + (ccD * ccVis * ccF) * NoL * 2.6;
                }

                // Hemisphere ambient indirect + AO
                float hemi = 0.5 + 0.5 * N.y;
                float3 skyAmb = lerp(float3(0.10, 0.11, 0.13), float3(0.32, 0.38, 0.48), hemi);
                float3 indirect = (diffuseColor * skyAmb + f0 * skyAmb * (1.0 - roughness) * 0.6) * saturate(_Occlusion);

                float3 color = directLight + indirect + _EmissiveColor.rgb;
                return float4(color, (Color * _BaseColor).a);
            }
            ENDHLSL
        }
    }
}
