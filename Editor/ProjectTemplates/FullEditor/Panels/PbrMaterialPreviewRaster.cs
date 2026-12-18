using System.Numerics;
using BladeEngine;

namespace BladeEditor.Panels;

/// <summary>Deterministic material sphere under fixed studio lighting in the Inspector.</summary>
internal sealed class PbrMaterialPreviewRaster
{
    internal const int Size = 144;
    private static readonly Vector3 Key = Vector3.Normalize(new(-0.52f, 0.69f, 0.57f));
    private static readonly Vector3 Fill = Vector3.Normalize(new(0.69f, 0.1f, -0.55f));
    private Surface? _previous;

    private byte[]? _pixels;

    internal byte[] Render(Material material)
    {
        var surface = new Surface(ReadColor(material.Color, Vector4.One), ReadColor(material.Emission, Vector4.Zero) * material.EmissiveIntensity,
            material.Metallic, material.Roughness, material.Occlusion, material.DielectricF0, material.NormalScale,
            material.AlphaClip, material.AlphaCutoff, material.BlendEnabled,
            ReadColor(material.UVTilingOffset, new(1, 1, 0, 0)),
            material.ClearCoat, material.ClearCoatRoughness, material.DetailScale, material.DetailStrength,
            material.Weathering, material.Oxidation, material.Wetness, material.PuddleAmount, material.RippleStrength,
            Read(MaterialTextureSlot.BaseColor), Read(MaterialTextureSlot.MetallicRoughness), Read(MaterialTextureSlot.Normal),
            Read(MaterialTextureSlot.Occlusion), Read(MaterialTextureSlot.Emission));
        if (_previous == surface && _pixels != null) return _pixels;

        byte[] pixels = new byte[Size * Size * 4];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                float background = ((x / 12 + y / 12) & 1) == 0 ? 0.023f : 0.037f;
                var display = new Vector3(background);
                float nx = (x - (Size - 1) * 0.5f) / (Size * 0.43f);
                float ny = ((Size - 1) * 0.5f - y) / (Size * 0.43f);
                float radial = nx * nx + ny * ny;
                if (radial < 1)
                {
                    var normal = new Vector3(nx, ny, MathF.Sqrt(1 - radial));
                    var lit = Shade(surface, normal, out float alpha);
                    float coverage = Math.Clamp((1 - radial) * (Size * 0.22f), 0, 1);
                    display = Vector3.Lerp(display, lit, alpha * coverage);
                }

                int offset = 4 * (y * Size + x);
                pixels[offset] = ToSrgbByte(display.X);
                pixels[offset + 1] = ToSrgbByte(display.Y);
                pixels[offset + 2] = ToSrgbByte(display.Z);
                pixels[offset + 3] = 255;
            }

        _previous = surface;
        _pixels = pixels;
        return pixels;

        Map Read(MaterialTextureSlot slot)
        {
            var reference = material.GetTexture(slot);
            return new(reference.ColorSpace, reference.Sampling == MaterialTextureSampling.Virtual
                ? material.GetVirtualTextureTail(slot) : material.GetTextureData(slot));
        }
    }

    private static Vector3 Shade(Surface surface, Vector3 normal, out float alpha)
    {
        float u = MathF.Atan2(normal.Z, normal.X) / (2 * MathF.PI) + 0.5f;
        float v = MathF.Acos(normal.Y) / MathF.PI;
        // Rotate the visible hemisphere so it shows the center of the source image.
        u = (u - 0.25f) * surface.UV.X + surface.UV.Z;
        v = v * surface.UV.Y + surface.UV.W;
        var baseColor = surface.Color * surface.BaseColorMap.Sample(u, v);
        float baseAlpha = Math.Clamp(baseColor.W, 0, 1);
        if (surface.AlphaClip && baseAlpha < surface.AlphaCutoff)
        {
            alpha = 0;
            return Vector3.Zero;
        }
        alpha = surface.Blend ? baseAlpha : 1;

        var packed = surface.MetallicRoughnessMap.Sample(u, v);
        float metallic = surface.Metallic * packed.Z;
        float roughness = MathF.Max(0.045f, surface.Roughness * packed.Y);
        float occlusion = surface.Occlusion * surface.OcclusionMap.Sample(u, v).X;
        var emission = Rgb(surface.Emission * surface.EmissionMap.Sample(u, v));
        var albedo = Vector3.Clamp(Rgb(baseColor), Vector3.Zero, Vector3.One);
        var geometry = normal;

        if (surface.NormalMap.Pixels != null && surface.NormalScale > 0)
        {
            var tangent = Vector3.Normalize(new Vector3(-normal.Z, 0, normal.X));
            var bitangent = Vector3.Cross(normal, tangent);
            var mapped = Rgb(surface.NormalMap.Sample(u, v)) * 2 - Vector3.One;
            var adjusted = surface.NormalScale * (tangent * mapped.X + bitangent * mapped.Y) + normal * mapped.Z;
            if (adjusted.LengthSquared() > 1e-8f) normal = Vector3.Normalize(adjusted);
        }

        if (surface.Scale > 0 && surface.Wear + surface.Oxidation + surface.Wetness + surface.Pools + surface.Detail > 0)
            Weather(surface, geometry, ref normal, ref albedo, ref metallic, ref roughness, ref occlusion);
        var f0 = Vector3.Lerp(new Vector3(surface.DielectricF0), albedo, metallic);
        var hemisphere = Vector3.Lerp(new(0.085f, 0.073f, 0.065f), new(0.29f, 0.35f, 0.45f), normal.Y * 0.5f + 0.5f);
        float reflection = 0.12f + 0.23f * Math.Clamp(Vector3.Dot(Vector3.Reflect(-Vector3.UnitZ, normal), Key), 0, 1);
        var ambient = ((Vector3.One - f0) * albedo * (1 - metallic) * hemisphere + f0 * reflection) * occlusion;
        var lit = ambient + Specular(Key, normal, albedo, f0, metallic, roughness) * new Vector3(3.4f, 3.15f, 2.95f)
            + Specular(Fill, normal, albedo, f0, metallic, roughness) * new Vector3(1.1f, 1.45f, 2f) + emission;
        if (surface.Coat > 0)
        {
            var coatF0 = new Vector3(.04f);
            float coatRoughness = MathF.Max(.045f, surface.CoatRoughness);
            float fresnel = .04f + .96f * MathF.Pow(1 - Math.Clamp(normal.Z, 0, 1), 5);
            var coat = Specular(Key, normal, Vector3.Zero, coatF0, 1, coatRoughness) * new Vector3(3.4f, 3.15f, 2.95f)
                + Specular(Fill, normal, Vector3.Zero, coatF0, 1, coatRoughness) * new Vector3(1.1f, 1.45f, 2f);
            lit = lit * (1 - surface.Coat * fresnel) + surface.Coat * (coat + new Vector3(fresnel * reflection));
        }
        lit = Vector3.Min(lit, new Vector3(10000));
        return lit / (Vector3.One + lit);
    }

    // A fixed one-metre studio sphere with a stationary ripple phase. This
    // approximates the world-space layers without a GPU or a live scene.
    private static void Weather(Surface s, Vector3 geometry, ref Vector3 normal, ref Vector3 color,
        ref float metal, ref float roughness, ref float ao)
    {
        var p = new Vector2(geometry.X, geometry.Y) * (.5f * s.Scale) + new Vector2(1.7f, .65f);
        float coarse = Noise(p * .74f), mid = Noise(p * 4.7f + new Vector2(3.9f)), grit = Noise(p * 51.3f);
        float variation = (coarse - .5f) * .78f + (mid - .5f) * .64f + (grit - .5f) * .76f;
        color *= MathF.Max(.24f, 1 + s.Detail * variation);
        roughness += s.Detail * variation * .23f;
        if (s.Wear + s.Oxidation > 0)
        {
            float streak = Noise(p * new Vector2(58, 2.03f) + new Vector2(mid * .47f));
            float stains = Noise(p * new Vector2(9.7f, 1.04f) + new Vector2(coarse * .64f));
            float grime = Smooth((coarse * .46f + stains * .27f + mid * .16f + streak * .11f - .46f) / .42f);
            float darken = s.Wear * MathF.Min(1, .14f + .91f * grime + .24f * streak);
            ao *= 1 - .58f * darken;
            color *= 1 - .77f * darken;
            float rust = Smooth((coarse * .30f + mid * .31f + stains * .18f + grit * .21f - .86f + .45f * s.Oxidation) / .16f)
                * MathF.Min(1, 5 * s.Oxidation);
            color = Vector3.Lerp(color, Vector3.Lerp(new(.043f, .014f, .006f), new(.37f, .108f, .025f), grit), rust);
            metal *= 1 - rust;
            roughness += (.86f - roughness) * MathF.Min(1, rust + darken * .46f);
        }
        float level = coarse * .59f + mid * .22f + Noise(p * 1.95f) * .19f;
        float water = Smooth((level - .89f + .90f * s.Pools) / .13f) * Smooth((geometry.Y - .68f) / .30f) * MathF.Min(1, s.Pools * 10);
        float film = MathF.Min(1, s.Wetness * (.6f + coarse * .63f) + water);
        color *= 1 - .59f * film;
        roughness += (MathF.Min(roughness, .28f) - roughness) * film;
        roughness = Math.Clamp(roughness + (.066f + .065f * mid - roughness) * water, .045f, 1f);
        var ripple = MathF.Sin(p.Length() * 105) * s.Ripples * water * .05f;
        var slope = s.Detail * (1 - water) * new Vector3(grit - .5f, mid - .5f, 0) * .15f + new Vector3(ripple, -ripple, 0);
        var perturbed = Vector3.Lerp(normal, geometry, .85f * water) - slope + geometry * Vector3.Dot(slope, geometry);
        if (perturbed.LengthSquared() > 1e-8f) normal = Vector3.Normalize(perturbed);
    }

    private static float Smooth(float v)
    {
        v = Math.Clamp(v, 0, 1);
        return v * v * (3 - 2 * v);
    }

    private static float Noise(Vector2 p)
    {
        static float Hash(int x, int y)
        {
            unchecked
            {
                uint u = ((uint)x ^ (uint)y * 1597334677u) * 3812015801u;
                u = (u ^ (u >> 16)) * 2246822519u;
                return (u ^ (u >> 13)) * (1f / 4294967296f);
            }
        }
        int x = (int)MathF.Floor(p.X), y = (int)MathF.Floor(p.Y);
        float u = Smooth(p.X - x), v = Smooth(p.Y - y);
        return (1 - v) * ((1 - u) * Hash(x, y) + u * Hash(x + 1, y))
            + v * ((1 - u) * Hash(x, y + 1) + u * Hash(x + 1, y + 1));
    }

    private static Vector3 Specular(Vector3 light, Vector3 normal, Vector3 albedo, Vector3 f0, float metallic, float roughness)
    {
        float nDotL = MathF.Max(0, Vector3.Dot(normal, light));
        float nDotV = MathF.Max(1e-4f, normal.Z);
        if (nDotL == 0) return Vector3.Zero;
        var half = Vector3.Normalize(light + Vector3.UnitZ);
        float nDotH = MathF.Max(0, Vector3.Dot(normal, half));
        float vDotH = MathF.Max(0, half.Z);
        float alphaSquared = roughness * roughness * roughness * roughness;
        float distributionFactor = nDotH * nDotH * (alphaSquared - 1) + 1;
        float distribution = alphaSquared / (MathF.PI * distributionFactor * distributionFactor);
        float viewMask = nDotL * MathF.Sqrt(nDotV * nDotV * (1 - alphaSquared) + alphaSquared);
        float lightMask = nDotV * MathF.Sqrt(nDotL * nDotL * (1 - alphaSquared) + alphaSquared);
        float visibility = 0.5f / MathF.Max(1e-6f, viewMask + lightMask);
        var fresnel = f0 + (Vector3.One - f0) * MathF.Pow(1 - vDotH, 5);
        var diffuse = (Vector3.One - fresnel) * albedo * ((1 - metallic) / MathF.PI);
        return (diffuse + fresnel * (distribution * visibility)) * nDotL;
    }

    private static Vector4 ReadColor(float[] values, Vector4 fallback) => values is { Length: >= 4 } && values.All(float.IsFinite)
        ? new(values[0], values[1], values[2], values[3]) : fallback;
    private static Vector3 Rgb(Vector4 color) => new(color.X, color.Y, color.Z);
    private static float ToLinear(float value) => value <= 0.04045f ? value / 12.92f : MathF.Pow((value + 0.055f) / 1.055f, 2.4f);
    private static byte ToSrgbByte(float value)
    {
        float srgb = value <= 0.0031308f ? value * 12.92f : 1.055f * MathF.Pow(value, 1 / 2.4f) - 0.055f;
        return (byte)Math.Clamp(MathF.Round(srgb * 255), 0, 255);
    }

    private readonly record struct Surface(Vector4 Color, Vector4 Emission, float Metallic, float Roughness, float Occlusion,
        float DielectricF0, float NormalScale, bool AlphaClip, float AlphaCutoff, bool Blend, Vector4 UV,
        float Coat, float CoatRoughness, float Scale, float Detail, float Wear, float Oxidation, float Wetness, float Pools, float Ripples,
        Map BaseColorMap, Map MetallicRoughnessMap, Map NormalMap, Map OcclusionMap, Map EmissionMap);

    private readonly record struct Map(TextureColorSpace ColorSpace, MaterialTextureData? Pixels)
    {
        internal Vector4 Sample(float u, float v)
        {
            if (Pixels is not { } image) return Vector4.One;
            float x = (u - MathF.Floor(u)) * image.Width - 0.5f;
            float y = v * image.Height - 0.5f;
            int left = (int)MathF.Floor(x), top = (int)MathF.Floor(y);
            int x0 = (left + image.Width) % image.Width, x1 = (x0 + 1) % image.Width;
            int y0 = Math.Clamp(top, 0, image.Height - 1), y1 = Math.Clamp(top + 1, 0, image.Height - 1);
            var a = Vector4.Lerp(Read(image, x0, y0), Read(image, x1, y0), x - left);
            var b = Vector4.Lerp(Read(image, x0, y1), Read(image, x1, y1), x - left);
            return Vector4.Lerp(a, b, y - top);
        }

        private Vector4 Read(MaterialTextureData image, int x, int y)
        {
            var texel = image.Rgba8.Span.Slice((y * image.Width + x) * 4, 4);
            var color = new Vector4(texel[0], texel[1], texel[2], texel[3]) / 255f;
            return ColorSpace == TextureColorSpace.SRgb ? new(ToLinear(color.X), ToLinear(color.Y), ToLinear(color.Z), color.W) : color;
        }
    }
}
