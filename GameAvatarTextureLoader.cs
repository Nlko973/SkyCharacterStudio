using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;
using HelixToolkit.Maths;
using HelixToolkit.SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SkyModel.Core.Resources;

namespace SkyCharacterStudio;

/// <summary>Decodes Sky texture assets through the editor's texture decoder for Helix's D3D texture pool.</summary>
internal static class GameAvatarTextureLoader
{
    private static readonly ConcurrentDictionary<(string Path, bool IsColor), TextureModel> Cache = new();
    private static readonly TextureModel BlackTexture = new([new Color4(0, 0, 0, 0)], 1, 1);
    private static readonly TextureModel FlatNormalTexture = new([new Color4(0.5f, 0.5f, 1, 1)], 1, 1);
    // Both native clustered-light tables start as zeroed RGBA16F resources.
    // Use the full table shape even before the preview has local lights.
    private const int LightTableWidth = 128;
    private const int LightTableHeight = 512;
    private static readonly TextureModel EmptyLightTable = new(
        new byte[LightTableWidth * LightTableHeight * 4 * sizeof(ushort)],
        Format.R16G16B16A16_Float, LightTableWidth, LightTableHeight);
    private static readonly TextureModel NeutralDepthTexture = new([new Color4(1, 1, 1, 1)], 1, 1);
    private static readonly TextureModel NeutralOpaqueColorTexture = new([new Color4(0, 0, 0, 1)], 1, 1);

    internal static SamplerStateDescription? GetWingEffectSampler(string? textureName) =>
        textureName is "u_noise" or "u_capeIntegrityNoise"
            ? new SamplerStateDescription
            {
                AddressU = TextureAddressMode.Wrap,
                AddressV = TextureAddressMode.Wrap,
                AddressW = TextureAddressMode.Wrap,
                Filter = Filter.Anisotropic,
                MaximumAnisotropy = 2,
                ComparisonFunction = Comparison.Never,
                MinimumLod = -1000,
                MaximumLod = 1000,
            }
            : null;

    public static IReadOnlyDictionary<string, TextureModel> LoadForItem(WardrobeEntry item)
    {
        var result = LoadAuthoredTextures(item);
        if (item.MeshPath is null) return result;

        // The standalone viewport supplies its existing preview substitutes.
        result.TryAdd("u_diffuse2Tex", BlackTexture);
        result.TryAdd("u_normTex", FlatNormalTexture);
        result.TryAdd("u_lightPRTex", EmptyLightTable);
        result.TryAdd("u_lightCSTex", EmptyLightTable);
        result.TryAdd("u_opaqueDepth", NeutralDepthTexture);
        result.TryAdd("u_opaqueColor", NeutralOpaqueColorTexture);
        return result;
    }

    internal static IReadOnlyDictionary<string, TextureModel> LoadAuthoredForItem(WardrobeEntry item) =>
        LoadAuthoredTextures(item);

    private static Dictionary<string, TextureModel> LoadAuthoredTextures(WardrobeEntry item)
    {
        var result = new Dictionary<string, TextureModel>(StringComparer.OrdinalIgnoreCase);
        if (item.MeshPath is null) return result;

        var material = SkyResourceResolver.ResolveMaterial(item.MeshPath);
        var diffuse = Resolve(item, item.Definition.DiffuseTexture, material?.DiffuseTex);
        var diffuse2 = Resolve(item, item.Definition.MaskTexture, material?.MaskTex, material?.Diffuse2Tex);
        var normal = Resolve(item, item.Definition.NormalTexture, material?.NormTex);
        var attrib = Resolve(item, item.Definition.AttributeTexture, material?.AttribTex);
        var noiseName = item.Definition.Type == "wing" ? item.Definition.WingStar switch
        {
            "Coin" => "CoinNoise",
            "Heart" => "HeartNoise",
            "TGCWireframe" => "TGCWireframeNoise",
            _ => "FeatherNoise",
        } : "Noise2Ch";
        var noise = Resolve(item, noiseName);
        var capeIntegrity = Resolve(item, "CapeIntegrity");
        var windPattern = Resolve(item, "GrassNorTex1");

        // The game samples diffuse/albedo in sRGB and the GPU converts it to
        // linear before lighting. Mask, normal, and packed attribute maps are
        // numeric data and must keep their original channel values.
        Add(result, "u_diffuse1Tex", diffuse, isColor: true);
        Add(result, "u_diffuse2Tex", diffuse2);
        Add(result, "u_normTex", normal);
        Add(result, "u_attribTex", attrib);
        Add(result, "u_noise", noise);
        Add(result, "u_capeIntegrityNoise", capeIntegrity);
        Add(result, "u_windPattern", windPattern);
        return result;
    }

    private static string? Resolve(WardrobeEntry item, params string?[] names)
    {
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var path = SkyResourceResolver.FindTextureFile(item.MeshPath!, name);
            if (path is not null) return path;
        }
        return null;
    }

    private static void Add(
        IDictionary<string, TextureModel> target,
        string name,
        string? path,
        bool isColor = false)
    {
        if (path is not null)
        {
            var key = (Path.GetFullPath(path), isColor);
            target[name] = Cache.GetOrAdd(key, static cacheKey => LoadTexture(cacheKey.Path, cacheKey.IsColor));
            return;
        }
    }

    private static TextureModel LoadTexture(string path, bool isColor)
    {
        if (Path.GetExtension(path).Equals(".ktx", StringComparison.OrdinalIgnoreCase)
            && GameTextureLoader.BuildDdsFromKtx(path, isColor) is { } dds)
        {
            // Preserve the game's BC block data and authored mip chain, while
            // selecting sRGB/linear sampling from the Avatar material slot.
            // Preserve the authored filtering inputs for noise and integrity masks.
            return new TextureModel(new MemoryStream(dds, writable: false));
        }

        var source = GameTextureLoader.Load(path) as BitmapSource
            ?? throw new InvalidDataException($"Sky texture could not be decoded: {Path.GetFileName(path)}");
        var bgra = new FormatConvertedBitmap(source, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        var stride = checked(bgra.PixelWidth * 4);
        var pixels = new byte[checked(stride * bgra.PixelHeight)];
        bgra.CopyPixels(pixels, stride, 0);
        var colors = new Color4[bgra.PixelWidth * bgra.PixelHeight];
        for (var i = 0; i < colors.Length; i++)
        {
            var offset = i * 4;
            var r = pixels[offset + 2] / 255f;
            var g = pixels[offset + 1] / 255f;
            var b = pixels[offset] / 255f;
            if (isColor)
            {
                r = GameColorMath.SrgbToLinear(r);
                g = GameColorMath.SrgbToLinear(g);
                b = GameColorMath.SrgbToLinear(b);
            }
            colors[i] = new Color4(r, g, b, pixels[offset + 3] / 255f);
        }
        return new TextureModel(colors, bgra.PixelWidth, bgra.PixelHeight);
    }
}
