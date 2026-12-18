Shader "Blade/Unlit Tint"
{
    Properties
    {
        Tint ("Tint", Color) = (1, 1, 1, 1)
    }
    SubShader
    {
        Pass
        {
            Cull Back
            ZWrite On
            ZTest Less
            Blend Off

            HLSLPROGRAM
            #pragma vertex VSMain
            #pragma fragment PSMain

            // View, Projection, World, Color and property aliases are supplied by Blade.
            struct Varyings
            {
                float4 position : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            Varyings VSMain(float3 position : POSITION, float2 uv : TEXCOORD0)
            {
                Varyings output;
                output.position = mul(Projection, mul(View, mul(World, float4(position, 1))));
                output.uv = uv;
                return output;
            }

            float4 PSMain(Varyings input) : SV_TARGET
            {
                return Color * Tint;
            }
            ENDHLSL
        }
    }
}
