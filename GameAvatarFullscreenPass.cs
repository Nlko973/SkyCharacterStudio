using System.IO;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SPIRVCross.NET;
using Buffer = SharpDX.Direct3D11.Buffer;

namespace SkyCharacterStudio;

/// <summary>Runs a game fullscreen shader pair with its reflected texture slots.</summary>
internal sealed class GameAvatarFullscreenPass : IDisposable
{
    private readonly int _firstTextureSlot;
    private readonly ShaderResourceView[] _unboundTextures;
    private readonly VertexShader _vertex;
    private readonly PixelShader _fragment;

    public GameAvatarFullscreenPass(Device device, string directory, string name, string[] textureNames, int firstTextureSlot = 3)
    {
        _firstTextureSlot = firstTextureSlot;
        var prefix = Path.Combine(directory, name + "-13h.win");
        var slots = GameAvatarShaderReflection.ReadTextureSlots(prefix + ".ref", textureNames);
        for (var i = 0; i < textureNames.Length; i++)
            if (!slots.TryGetValue(firstTextureSlot + i, out var texture) || texture != textureNames[i])
                throw new InvalidDataException($"{name} reflection does not bind {textureNames[i]} at t{firstTextureSlot + i}.");

        _unboundTextures = new ShaderResourceView[textureNames.Length];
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
        if (samplers.Length != _unboundTextures.Length || textures.Length != _unboundTextures.Length)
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
        context.PixelShader.SetSamplers(_firstTextureSlot, samplers);
        context.PixelShader.SetShaderResources(_firstTextureSlot, textures);
        try
        {
            context.Draw(3, 0);
        }
        finally
        {
            context.PixelShader.SetShaderResources(_firstTextureSlot, _unboundTextures);
        }
    }

    public void Dispose()
    {
        _fragment.Dispose();
        _vertex.Dispose();
    }

    private static byte[] Compile(Context cross, string path, string profile, bool flipY)
    {
        var compiler = cross.CreateHLSLCompiler(File.ReadAllBytes(path));
        compiler.hlslOptions.shaderModel = 50;
        // Preserve the game UVs and adapt only vertex clip coordinates.
        compiler.options.flipVertexY = flipY;
        return GameAvatarShaderCompiler.CompileHlsl(compiler.Compile(), profile, path);
    }
}
