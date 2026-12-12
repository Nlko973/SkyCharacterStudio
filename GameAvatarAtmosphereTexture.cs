using System.Numerics;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using Vector3 = System.Numerics.Vector3;

namespace SkyCharacterStudio;

/// <summary>Builds the game AtmosphereTex for five already resolved linear ambience tints.</summary>
internal static class GameAvatarAtmosphereTexture
{
    internal const int Size = 64;

    public static ShaderResourceView CreateFromLevelDefault(Device device, string path) =>
        CreateFromAmbience(device, GameLevelAtmosphere.ReadDefault(path));

    public static ShaderResourceView CreateFromAmbience(Device device, GameLevelAmbience ambience) =>
        Create(device, ambience.Tints);

    public static ShaderResourceView Create(Device device, ReadOnlySpan<Vector3> tints)
    {
        var colors = BuildColors(tints);
        using var pixels = new DataStream(Size * Size * sizeof(uint), true, true);
        foreach (var color in colors)
            pixels.Write(PackChannel(color.X, 6) | (PackChannel(color.Y, 6) << 11) | (PackChannel(color.Z, 5) << 22));
        var description = new Texture2DDescription
        {
            Width = Size,
            Height = Size,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R11G11B10_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Immutable,
            BindFlags = BindFlags.ShaderResource,
        };
        using var texture = new Texture2D(device, description,
            [new DataBox(pixels.DataPointer, Size * sizeof(uint), Size * Size * sizeof(uint))]);
        return new ShaderResourceView(device, texture);
    }

    internal static Vector3[] BuildColors(ReadOnlySpan<Vector3> tints)
    {
        var colors = new Vector3[Size * Size];
        BuildSphericalRamp(tints, colors.AsSpan(0, Size));

        // Each successive row samples the previous row with mirrored taps
        // whose distance from the center increases every four rows.
        for (var y = 1; y < Size; y++)
        {
            var previous = (y - 1) * Size;
            var spacing = y / 4 + 1;
            for (var x = 0; x < Size; x++)
            {
                var left = Math.Abs(x - spacing);
                var right = x + spacing;
                if (right >= Size) right = 2 * (Size - 1) - right;
                colors[y * Size + x] = 0.2f * colors[previous + x]
                    + 0.4f * (colors[previous + left] + colors[previous + right]);
            }
        }
        return colors;
    }

    // The spherical atmosphere keeps the unquantized first row for CPU probe rays.
    internal static void BuildSphericalRamp(ReadOnlySpan<Vector3> tints, Span<Vector3> ramp)
    {
        if (tints.Length != 5) throw new ArgumentException("Ambience has five atmospheric tints.", nameof(tints));
        if (ramp.Length != Size) throw new ArgumentException($"The atmosphere ramp has {Size} entries.", nameof(ramp));
        foreach (var tint in tints)
            if (!float.IsFinite(tint.X) || !float.IsFinite(tint.Y) || !float.IsFinite(tint.Z))
                throw new ArgumentException("Atmospheric tints must be finite.", nameof(tints));

        for (var x = 0; x < Size; x++)
        {
            var t = x / (float)(Size - 1);
            var top = Weight(t, 1) + Weight(t, 1.25f);
            var midTop = Weight(t, 0.75f);
            var middle = Weight(t, 0.5f);
            var midBottom = Weight(t, 0.25f);
            var bottom = Weight(t, 0) + Weight(t, -0.25f);
            ramp[x] = (top * tints[0] + midTop * tints[1] + middle * tints[2] + midBottom * tints[3] + bottom * tints[4])
                / (top + midTop + middle + midBottom + bottom);
        }
    }

    private static float Weight(float t, float center)
    {
        var delta = center - t;
        return MathF.Exp(-10f * delta * delta);
    }

    private static uint PackChannel(float value, int mantissaBits)
    {
        if (value <= 0) return 0;
        var max = (31u << mantissaBits) - 1;
        var exponent = Math.Max(-14, MathF.ILogB(value));
        if (exponent > 15) return max;
        var significand = (uint)MathF.Round(MathF.ScaleB(value, mantissaBits - exponent));
        return Math.Min(max, ((uint)(exponent + 14) << mantissaBits) + significand);
    }
}
