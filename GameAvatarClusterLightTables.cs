using System.Buffers.Binary;
using System.Numerics;
using HelixToolkit.SharpDX;
using SharpDX.DXGI;

namespace SkyCharacterStudio;

internal readonly record struct GameAvatarClusterPointLight(
    Vector3 ViewPosition, float Radius, Vector3 Color, float Intensity, float InnerRadiusFraction);

/// <summary>Encodes already assigned point lights using the game's LightPost table layout.</summary>
internal sealed class GameAvatarClusterLightTables(TextureModel positions, TextureModel colors)
{
    private const int Columns = 128;
    private const int Rows = 512;
    private const int TexelBytes = 4 * sizeof(ushort);
    internal static readonly TextureModel Empty = CreateTexture(new byte[Columns * Rows * TexelBytes]);

    public TextureModel Positions { get; } = positions;
    public TextureModel Colors { get; } = colors;

    public static GameAvatarClusterLightTables Create(IReadOnlyList<GameAvatarClusterPointLight>?[] tiles)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        if (tiles.Length != Rows)
            throw new ArgumentException("Point light tables require the game's 32×16 tiles.", nameof(tiles));

        var pr = new byte[Columns * Rows * TexelBytes];
        var cs = new byte[pr.Length];
        for (var tile = 0; tile < tiles.Length; tile++)
        {
            var lights = tiles[tile];
            var count = lights?.Count ?? 0;
            if (count >= Columns)
                throw new ArgumentException("A light row can hold at most 127 entries.", nameof(tiles));

            var start = tile * Columns * TexelBytes;
            WriteTexel(pr.AsSpan(start), new Vector4(tile, Rows - tile, count, 0));
            if (lights is null) continue;
            for (var index = 0; index < lights.Count; index++)
            {
                var light = lights[index];
                var fraction = Math.Clamp(light.InnerRadiusFraction, 0.07f, 0.995f);
                var falloff = fraction * fraction;
                var offset = start + (index + 1) * TexelBytes;
                WriteTexel(pr.AsSpan(offset), new Vector4(light.ViewPosition, (light.Radius * light.Radius) * falloff));
                WriteTexel(cs.AsSpan(offset), new Vector4(light.Color * light.Intensity, falloff));
            }
        }
        return new GameAvatarClusterLightTables(CreateTexture(pr), CreateTexture(cs));
    }

    private static TextureModel CreateTexture(byte[] data) =>
        new(data, Format.R16G16B16A16_Float, Columns, Rows);

    private static void WriteTexel(Span<byte> destination, Vector4 value)
    {
        WriteHalf(destination, value.X);
        WriteHalf(destination[2..], value.Y);
        WriteHalf(destination[4..], value.Z);
        WriteHalf(destination[6..], value.W);
    }

    private static void WriteHalf(Span<byte> destination, float value)
    {
        var half = (Half)value;
        if (!Half.IsFinite(half))
            throw new ArgumentOutOfRangeException(nameof(value), "Point light texel must fit in a finite binary16 value.");
        BinaryPrimitives.WriteUInt16LittleEndian(destination, BitConverter.HalfToUInt16Bits(half));
    }
}
