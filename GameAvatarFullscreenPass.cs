using System.IO;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SPIRVCross.NET;
using Buffer = SharpDX.Direct3D11.Buffer;

namespace SkyCharacterStudio;

/// <summary>Runs a game fullscreen shader pair with its reflected texture slots.</summary>
internal sealed class GameAvatarFullscreenPass : IDisposable
{
    private readonly int[] _textureSlots;
    private readonly VertexShader _vertex;
    private readonly PixelShader _fragment;

    public GameAvatarFullscreenPass(Device device, string directory, string name, string[] textureNames)
    {
        var prefix = Path.Combine(directory, name + "-13h.win");
        var slots = GameAvatarShaderReflection.ReadTextureSlots(prefix + ".ref", textureNames);
        var locations = slots.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
        _textureSlots = textureNames.Select(texture => locations.TryGetValue(texture, out var slot) ? slot
            : throw new InvalidDataException($"{name} reflection does not bind {texture}.")).ToArray();
        using var cross = new Context();
        _vertex = new VertexShader(device, Compile(cross, prefix + ".vs.spv", "vs_5_0", flipY: true));
        try
        {
            _fragment = new PixelShader(device, Compile(cross, prefix + ".fs.spv", "ps_5_0", flipY: false));
        }
        catch
        {
            _vertex.Dispose();
            throw;
        }
    }

    // The caller sets the output target, viewport and fullscreen raster/depth state.
    public void Draw(DeviceContext context, Buffer? vertexObject, Buffer? fragmentObject, Buffer? perPass, Buffer? perFrame,
        SamplerState[] samplers, params ShaderResourceView[] textures)
    {
        if (samplers.Length != _textureSlots.Length || textures.Length != _textureSlots.Length)
            throw new ArgumentException("Fullscreen resources do not match the reflected slots.");
        context.InputAssembler.InputLayout = null;
        context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
        context.VertexShader.Set(_vertex);
        context.VertexShader.SetConstantBuffer(0, vertexObject);
        context.VertexShader.SetConstantBuffer(1, perPass);
        context.VertexShader.SetConstantBuffer(2, perFrame);
        context.PixelShader.Set(_fragment);
        context.PixelShader.SetConstantBuffer(0, fragmentObject);
        context.PixelShader.SetConstantBuffer(1, perPass);
        context.PixelShader.SetConstantBuffer(2, perFrame);
        try
        {
            for (var i = 0; i < _textureSlots.Length; i++)
            {
                context.PixelShader.SetSampler(_textureSlots[i], samplers[i]);
                context.PixelShader.SetShaderResource(_textureSlots[i], textures[i]);
            }
            context.Draw(3, 0);
        }
        finally
        {
            foreach (var slot in _textureSlots) context.PixelShader.SetShaderResource(slot, null);
        }
    }

    public void Dispose()
    {
        _fragment.Dispose();
        _vertex.Dispose();
    }

    // Sky render-target sampler presets 1 (point) and 2 (linear min/mag).
    internal static SamplerState CreateTargetSampler(Device device, bool linear) =>
        CreateClampSampler(device, linear ? Filter.MinMagLinearMipPoint : Filter.MinMagMipPoint);

    internal static SamplerState CreateClampSampler(Device device, Filter filter) => new(device, ClampSamplerDescription(filter));

    internal static SamplerStateDescription ClampSamplerDescription(Filter filter) => new()
    {
        Filter = filter,
        AddressU = TextureAddressMode.Clamp,
        AddressV = TextureAddressMode.Clamp,
        AddressW = TextureAddressMode.Clamp,
        MinimumLod = -1000,
        MaximumLod = 1000,
        MaximumAnisotropy = 1,
        ComparisonFunction = Comparison.Never,
    };

    private static byte[] Compile(Context cross, string path, string profile, bool flipY)
    {
        var compiler = cross.CreateHLSLCompiler(File.ReadAllBytes(path));
        compiler.hlslOptions.shaderModel = 50;
        // Preserve the game UVs and adapt only vertex clip coordinates.
        compiler.options.flipVertexY = flipY;
        return GameAvatarShaderCompiler.CompileHlsl(compiler.Compile(), profile, path);
    }
}
