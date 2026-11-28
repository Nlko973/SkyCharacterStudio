using System.Numerics;
using HelixToolkit.SharpDX.Utilities;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Buffer = SharpDX.Direct3D11.Buffer;
using Device = SharpDX.Direct3D11.Device;

namespace SkyCharacterStudio;

/// <summary>Runs the game's old bloom pyramid with a half-resolution rtMotionBlurred input.</summary>
internal sealed class GameAvatarBloom : IDisposable
{
    private const int LevelCount = 8;
    private const float Scalar = 5.5f;
    private readonly List<IDisposable> _resources = [];
    private readonly Level[] _levels;
    private readonly GameAvatarFullscreenPass _down;
    private readonly GameAvatarFullscreenPass _up;
    private readonly Buffer _vertexObject;
    private readonly Buffer _fragmentObject;
    private readonly SamplerState[] _downSamplers;
    private readonly SamplerState[] _upSamplers;
    private readonly BlendState _intermediateBlend;
    private readonly BlendState _additiveBlend;
    private readonly RasterizerState _rasterizer;

    // Sizes are the render-target extents for rtBloom_0 and rtBloomChain_1 through _7.
    // Samplers belong to the caller. The optional list-35 draw uses the engine's RGBA-add state.
    public GameAvatarBloom(Device device, string shaderDirectory, IReadOnlyList<(int Width, int Height)> sizes,
        SamplerState downSampler, SamplerState upSampler)
    {
        if (sizes.Count != LevelCount || sizes.Any(size => size.Width < 1 || size.Height < 1))
            throw new ArgumentException("The native bloom pyramid needs eight positive target sizes.", nameof(sizes));
        _downSamplers = [downSampler];
        _upSamplers = [upSampler];
        _levels = new Level[LevelCount];
        try
        {
            for (var i = 0; i < _levels.Length; i++)
            {
                var (width, height) = sizes[i];
                _levels[i] = new Level(width, height,
                    Own(GameAvatarTransparencyLayer.CreateTarget(device, width, height, Format.R16G16B16A16_Float)));
            }
            _down = Own(new GameAvatarFullscreenPass(device, shaderDirectory, "BloomDownOld", ["u_texHi"], firstTextureSlot: 0));
            _up = Own(new GameAvatarFullscreenPass(device, shaderDirectory, "BloomUpOld", ["u_texLo"]));
            _vertexObject = Own(Buffer.Create(device, BindFlags.ConstantBuffer, new[] { Vector4.Zero }));
            _fragmentObject = Own(Buffer.Create(device, BindFlags.ConstantBuffer, new[] { Vector4.Zero }));
            var intermediate = BlendStateDescription.Default();
            intermediate.RenderTarget[0] = new RenderTargetBlendDescription
            {
                IsBlendEnabled = true,
                SourceBlend = BlendOption.SourceAlpha,
                DestinationBlend = BlendOption.InverseSourceAlpha,
                BlendOperation = BlendOperation.Add,
                SourceAlphaBlend = BlendOption.One,
                DestinationAlphaBlend = BlendOption.Zero,
                AlphaBlendOperation = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteMaskFlags.Red | ColorWriteMaskFlags.Green | ColorWriteMaskFlags.Blue,
            };
            _intermediateBlend = Own(new BlendState(device, intermediate));
            var additive = BlendStateDescription.Default();
            additive.RenderTarget[0] = new RenderTargetBlendDescription
            {
                IsBlendEnabled = true,
                SourceBlend = BlendOption.One,
                DestinationBlend = BlendOption.One,
                BlendOperation = BlendOperation.Add,
                SourceAlphaBlend = BlendOption.One,
                DestinationAlphaBlend = BlendOption.One,
                AlphaBlendOperation = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteMaskFlags.All,
            };
            _additiveBlend = Own(new BlendState(device, additive));
            var rasterizer = RasterizerStateDescription.Default();
            rasterizer.CullMode = CullMode.None;
            _rasterizer = Own(new RasterizerState(device, rasterizer));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public ShaderResourceView Render(DeviceContext context, ShaderResourceView motionBlurred, int steps, float quality = 0.75f,
        Action<DeviceContext>? drawAdditive = null)
    {
        if (steps < 2 || steps >= LevelCount) throw new ArgumentOutOfRangeException(nameof(steps));
        using var source = motionBlurred.ResourceAs<Texture2D>();
        var first = _levels[0];
        if (motionBlurred.Description.Dimension != SharpDX.Direct3D.ShaderResourceViewDimension.Texture2D
            || motionBlurred.Description.Texture2D.MostDetailedMip != 0
            || source.Description.Format != Format.R16G16B16A16_Float
            || source.Description.Width != first.Width || source.Description.Height != first.Height)
            throw new ArgumentException("Bloom requires the half-resolution RGBA16F rtMotionBlurred.", nameof(motionBlurred));
        var mixes = GetMixes(quality);
        context.Rasterizer.State = _rasterizer;
        context.OutputMerger.SetBlendState(null);
        try
        {
            var input = motionBlurred;
            for (var i = 1; i <= steps; i++)
            {
                var high = _levels[i - 1];
                var low = _levels[i];
                PrepareDraw(context, high, low, low);
                _down.Draw(context, _vertexObject, null, null, null, _downSamplers, input);
                input = low.Target.TextureView!;
            }

            context.OutputMerger.SetBlendState(_intermediateBlend);
            for (var i = steps - 1; i >= 0; i--)
            {
                var high = _levels[i];
                var low = _levels[i + 1];
                if (i == 0) context.OutputMerger.SetBlendState(null);
                PrepareDraw(context, high, low, high);
                var fragment = new Vector4(low.Width, low.Height, mixes[i], Scalar);
                context.UpdateSubresource(ref fragment, _fragmentObject);
                _up.Draw(context, _vertexObject, _fragmentObject, null, null, _upSamplers, low.Target.TextureView!);
            }

            if (drawAdditive is not null)
            {
                context.OutputMerger.SetBlendState(_additiveBlend);
                drawAdditive(context);
            }
            return first.Target.TextureView!;
        }
        finally
        {
            context.OutputMerger.ResetTargets();
            context.OutputMerger.SetBlendState(null);
        }
    }

    private void PrepareDraw(DeviceContext context, Level high, Level low, Level output)
    {
        var vertex = new Vector4(high.Width, high.Height, low.Width, low.Height);
        context.UpdateSubresource(ref vertex, _vertexObject);
        context.Rasterizer.SetViewport(0, 0, output.Width, output.Height);
        context.OutputMerger.SetTargets(output.Target.RenderTargetView);
    }

    public static int GetStepCount(int width, int height)
    {
        var scale = Math.Max(1, Math.Max(width, height) / 20);
        return Math.Clamp(BitOperations.Log2((uint)scale) + 1, 2, LevelCount - 1);
    }

    private static float[] GetMixes(float quality)
    {
        if (!float.IsFinite(quality) || quality < 0)
            throw new ArgumentOutOfRangeException(nameof(quality));
        var mixes = new float[LevelCount - 1];
        mixes[0] = 1;
        var series = 1f;
        for (var i = mixes.Length - 1; i > 0; i--)
        {
            series = MathF.FusedMultiplyAdd(series, quality, 1f);
            mixes[i] = 1f - 1f / series;
        }
        return mixes;
    }

    private T Own<T>(T resource) where T : IDisposable
    {
        _resources.Add(resource);
        return resource;
    }

    public void Dispose()
    {
        for (var i = _resources.Count - 1; i >= 0; i--)
            _resources[i].Dispose();
        _resources.Clear();
    }

    private sealed record Level(int Width, int Height, ShaderResourceViewProxy Target);
}
