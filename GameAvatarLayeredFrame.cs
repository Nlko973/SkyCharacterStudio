using System.Numerics;
using HelixToolkit.SharpDX.Utilities;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using Device = SharpDX.Direct3D11.Device;

namespace SkyCharacterStudio;

/// <summary>Runs the opaque and transparent Avatar passes and FogUpsample offscreen.</summary>
internal sealed class GameAvatarLayeredFrame : IDisposable
{
    private readonly int _width;
    private readonly int _height;
    private readonly List<IDisposable> _resources = [];
    private readonly ShaderResourceViewProxy _opaque;
    private readonly DepthStencilView _depthTarget;
    private readonly ShaderResourceView _depthTexture;
    private readonly DepthStencilView _fullDepthTarget;
    private readonly GameAvatarTransparencyLayer _transparency;
    private readonly BlendState _blended;
    private readonly BlendState _alphaTestColor;
    private readonly DepthStencilState _opaqueDepth;
    private readonly DepthStencilState _blendedDepth;
    private readonly DepthStencilState _depthInitialization;
    private readonly BlendState _depthOnly;
    private readonly RasterizerState _fullscreenRasterizer;
    private readonly GameAvatarFogComposite _composite;
    private readonly GameAvatarFullscreenPass _prepareBlendedDepth;
    private readonly SamplerState[] _blendedDepthSamplers;

    public GameAvatarLayeredFrame(Device device, string shaderDirectory, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _width = width;
        _height = height;
        try
        {
            _opaque = Own(GameAvatarTransparencyLayer.CreateTarget(device, width, height, Format.R16G16B16A16_Float));
            using var depth = new Texture2D(device, new Texture2DDescription
            {
                Width = width,
                Height = height,
                ArraySize = 1,
                MipLevels = 1,
                SampleDescription = new SampleDescription(1, 0),
                Format = Format.R32_Typeless,
                BindFlags = BindFlags.DepthStencil | BindFlags.ShaderResource,
            });
            _depthTarget = Own(new DepthStencilView(device, depth, new DepthStencilViewDescription
            {
                Dimension = DepthStencilViewDimension.Texture2D,
                Format = Format.D32_Float,
            }));
            _depthTexture = Own(new ShaderResourceView(device, depth, new ShaderResourceViewDescription
            {
                Dimension = ShaderResourceViewDimension.Texture2D,
                Format = Format.R32_Float,
                Texture2D = new ShaderResourceViewDescription.Texture2DResource { MipLevels = 1 },
            }));
            using var fullDepth = new Texture2D(device, new Texture2DDescription
            {
                Width = width,
                Height = height,
                ArraySize = 1,
                MipLevels = 1,
                Format = Format.D32_Float,
                SampleDescription = new SampleDescription(1, 0),
                BindFlags = BindFlags.DepthStencil,
            });
            _fullDepthTarget = Own(new DepthStencilView(device, fullDepth));
            _transparency = Own(new GameAvatarTransparencyLayer(device, width, height));
            _blended = Own(new BlendState(device, GameAvatarTransparencyLayer.CreateBlendState()));
            var alphaTestColor = BlendStateDescription.Default();
            alphaTestColor.RenderTarget[0].RenderTargetWriteMask =
                ColorWriteMaskFlags.Red | ColorWriteMaskFlags.Green | ColorWriteMaskFlags.Blue;
            _alphaTestColor = Own(new BlendState(device, alphaTestColor));
            var depthState = DepthStencilStateDescription.Default();
            depthState.DepthComparison = Comparison.GreaterEqual;
            _opaqueDepth = Own(new DepthStencilState(device, depthState));
            depthState.DepthWriteMask = DepthWriteMask.Zero;
            _blendedDepth = Own(new DepthStencilState(device, depthState));
            depthState.DepthComparison = Comparison.Always;
            depthState.DepthWriteMask = DepthWriteMask.All;
            _depthInitialization = Own(new DepthStencilState(device, depthState));
            var depthOnly = BlendStateDescription.Default();
            depthOnly.RenderTarget[0].RenderTargetWriteMask = 0;
            _depthOnly = Own(new BlendState(device, depthOnly));
            var rasterizer = RasterizerStateDescription.Default();
            rasterizer.CullMode = CullMode.None;
            _fullscreenRasterizer = Own(new RasterizerState(device, rasterizer));
            _composite = Own(new GameAvatarFogComposite(device, shaderDirectory));
            _prepareBlendedDepth = Own(new GameAvatarFullscreenPass(device, shaderDirectory, "BlendedDepth",
                ["u_opaqueDepth", "u_cloudDepth"]));
            var pointSampler = Own(GameAvatarFullscreenPass.CreateTargetSampler(device, linear: false));
            _blendedDepthSamplers = [pointSampler, pointSampler];
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // Mesh draw callbacks use the bound targets and blend/depth state with this reversed-Z projection.
    // FogUpsample writes its intermediate result to output. The game tone mapping follows separately.
    public void Render(DeviceContext context, RenderTargetView output, GameAvatarFogInputs fog,
        Action<DeviceContext> drawOpaque, Action<DeviceContext> drawBlended, Action<DeviceContext>? drawAlphaTest = null,
        Action<DeviceContext, ShaderResourceView, ShaderResourceView>? drawBlendedDepth = null)
    {
        context.Rasterizer.SetViewport(0, 0, _width, _height);
        try
        {
            context.ClearRenderTargetView(_opaque.RenderTargetView, new RawColor4());
            context.ClearDepthStencilView(_depthTarget, DepthStencilClearFlags.Depth, 0, 0);
            context.OutputMerger.SetTargets(_depthTarget, _opaque.RenderTargetView);
            context.OutputMerger.SetBlendState(null);
            context.OutputMerger.SetDepthStencilState(_opaqueDepth);
            drawOpaque(context);
            if (drawAlphaTest is not null)
            {
                // Queue 14 uses the opaque depth state and preserves target alpha.
                context.OutputMerger.SetBlendState(_alphaTestColor);
                drawAlphaTest(context);
            }

            // Both transparent queues test against full scene depth. Refraction
            // and FogUpsample sample the original opaque targets independently.
            _transparency.ClearAndBind(context, _fullDepthTarget);
            context.OutputMerger.SetDepthStencilState(_depthInitialization);
            context.OutputMerger.SetBlendState(_depthOnly);
            context.Rasterizer.State = _fullscreenRasterizer;
            _prepareBlendedDepth.Draw(context, null, null, fog.PerPass, fog.PerFrame, _blendedDepthSamplers,
                _depthTexture, fog.CloudDepth);
            if (drawBlendedDepth is not null)
            {
                context.OutputMerger.SetDepthStencilState(_opaqueDepth);
                context.OutputMerger.SetBlendState(null);
                drawBlendedDepth(context, _opaque.TextureView!, _depthTexture);
            }
            context.OutputMerger.SetBlendState(_blended);
            context.OutputMerger.SetDepthStencilState(_blendedDepth);
            drawBlended(context);

            context.OutputMerger.SetTargets(output);
            context.OutputMerger.SetBlendState(null);
            context.Rasterizer.State = _fullscreenRasterizer;
            _composite.Draw(context, _transparency, _opaque.TextureView!, _depthTexture, fog);
        }
        finally
        {
            context.OutputMerger.ResetTargets();
        }
    }

    // FogUpsample reconstructs view depth as near / deviceDepth.
    public static Matrix4x4 CreateProjection(float verticalFieldOfView, float aspectRatio, float near)
    {
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(verticalFieldOfView, aspectRatio, near, float.PositiveInfinity);
        projection.M33 = 0;
        projection.M43 = near;
        return projection;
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
