Shader "Blade/Procedural Sky"
{
    SubShader
    {
        Tags { "Type" = "Sky" }
        Pass
        {
            HLSLPROGRAM
            // Start with the engine's default atmosphere, sun, clouds and stars.
            // RenderEnvironment.SkyMaterial exposes their named parameters.
            // Return linear HDR RGB; sky rotation and intensity are applied by the engine.
            float3 EvaluateSky(float3 direction)
            {
                float3 sky = EvaluateBuiltinSky(direction);
                // Add your own weather, color grading or procedural detail here.
                return sky;
            }
            ENDHLSL
        }
    }
}
