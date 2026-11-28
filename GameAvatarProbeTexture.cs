using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

namespace SkyCharacterStudio;

/// <summary>Uploads the encoded cube samples from the game's CPU probe buffer.</summary>
internal static class GameAvatarProbeTexture
{
    private const int FaceCount = 6;
    private const int FaceSize = 32;
    private const int MipCount = 6;
    private const int TexelSize = 4;
    private const int BufferLength = 8190 * TexelSize;

    public static Vector4 CreateAverageColor(Vector3 linearRgb)
    {
        // The native probe stores luminance in the fourth component.
        var luminance = linearRgb.X * 0.2126f + linearRgb.Y * 0.7152f + linearRgb.Z * 0.0722f;
        return new Vector4(linearRgb, MathF.Max(luminance, 1.17549435e-38f));
    }

    public static ShaderResourceView Create(Device device, byte[] encodedProbe)
    {
        if (encodedProbe.Length != BufferLength)
            throw new ArgumentException($"The native probe must contain {BufferLength} bytes.", nameof(encodedProbe));

        using var pixels = DataStream.Create(encodedProbe, canRead: true, canWrite: false);
        var subresources = new DataBox[FaceCount * MipCount];
        for (var face = 0; face < FaceCount; face++)
        {
            for (var mip = 0; mip < MipCount; mip++)
            {
                var side = FaceSize >> mip;
                var texels = side * side;
                // The CPU buffer groups faces by mip. D3D11 indexes mip first within each face.
                var offset = (8192 - (8 - face) * texels) * TexelSize;
                subresources[face * MipCount + mip] = new DataBox(
                    pixels.DataPointer + offset, side * TexelSize, texels * TexelSize);
            }
        }

        using var texture = new Texture2D(device, new Texture2DDescription
        {
            Width = FaceSize,
            Height = FaceSize,
            MipLevels = MipCount,
            ArraySize = FaceCount,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Immutable,
            BindFlags = BindFlags.ShaderResource,
            OptionFlags = ResourceOptionFlags.TextureCube,
        }, subresources);
        return new ShaderResourceView(device, texture);
    }
}
