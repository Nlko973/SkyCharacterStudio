using System.Numerics;
using HelixToolkit.SharpDX.Utilities;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Buffer = SharpDX.Direct3D11.Buffer;
using Device = SharpDX.Direct3D11.Device;

namespace SkyCharacterStudio;

/// <summary>Prepares the half-resolution HDR motion target consumed by bloom and CompositeHDR.</summary>
internal sealed class GameAvatarMotion : IDisposable
{
    private readonly int _width;
    private readonly int _height;
    private readonly List<IDisposable> _resources = [];
    private readonly GameAvatarFullscreenPass _downsample;
    private readonly GameAvatarFullscreenPass _blur;
    private readonly ShaderResourceViewProxy _downsampled;
    private readonly ShaderResourceViewProxy _blurred;
    private readonly Buffer _viewport;
    private readonly SamplerState[] _downsampleSamplers;
    private readonly SamplerState[] _blurSamplers;

    public GameAvatarMotion(Device device, string shaderDirectory, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _width = width;
        _height = height;
        try
        {
            _downsample = Own(new GameAvatarFullscreenPass(device, shaderDirectory, "MotionDownsample", ["u_texColor", "u_texMotion"]));
            _blur = Own(new GameAvatarFullscreenPass(device, shaderDirectory, "MotionBlur", ["u_texColor", "u_texMotion"]));
            _downsampled = Own(GameAvatarTransparencyLayer.CreateTarget(device, width, height, Format.R16G16B16A16_Float));
            _blurred = Own(GameAvatarTransparencyLayer.CreateTarget(device, width, height, Format.R16G16B16A16_Float));
            _viewport = Own(Buffer.Create(device, BindFlags.ConstantBuffer, new[] { new Vector4(width, height, 1f / width, 1f / height) }));
            var linear = Own(GameAvatarFullscreenPass.CreateTargetSampler(device, linear: true));
            var point = Own(GameAvatarFullscreenPass.CreateTargetSampler(device, linear: false));
            _downsampleSamplers = [linear, linear];
            _blurSamplers = [linear, point];
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public ShaderResourceView Render(DeviceContext context, ShaderResourceView encodedColor, Buffer frame, GameAvatarMotionInputs inputs)
    {
        context.Rasterizer.SetViewport(0, 0, _width, _height);
        context.OutputMerger.SetBlendState(null);
        try
        {
            context.OutputMerger.SetTargets(_downsampled.RenderTargetView);
            _downsample.Draw(context, null, null, _viewport, frame, _downsampleSamplers, encodedColor, inputs.Velocity);
            context.OutputMerger.SetTargets(_blurred.RenderTargetView);
            _blur.Draw(context, null, inputs.BlurObject, _viewport, frame, _blurSamplers, _downsampled.TextureView!, inputs.Velocity);
            return _blurred.TextureView!;
        }
        finally
        {
            context.OutputMerger.ResetTargets();
        }
    }

    public void Dispose()
    {
        for (var i = _resources.Count - 1; i >= 0; i--)
            _resources[i].Dispose();
        _resources.Clear();
    }

    private T Own<T>(T resource) where T : IDisposable
    {
        _resources.Add(resource);
        return resource;
    }
}

internal sealed record GameAvatarMotionInputs(ShaderResourceView Velocity, Buffer BlurObject);
