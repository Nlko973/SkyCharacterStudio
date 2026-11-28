using HelixToolkit.SharpDX.Utilities;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using Device = SharpDX.Direct3D11.Device;

namespace SkyCharacterStudio;

/// <summary>The two render targets accumulated by the game's Blended pass.</summary>
internal sealed class GameAvatarTransparencyLayer : IDisposable
{
    public ShaderResourceViewProxy Color { get; }
    public ShaderResourceViewProxy DepthAndCoverage { get; }

    public GameAvatarTransparencyLayer(Device device, int width, int height)
    {
        Color = CreateTarget(device, width, height, Format.R11G11B10_Float);
        try
        {
            DepthAndCoverage = CreateTarget(device, width, height, Format.R16G16B16A16_Float);
        }
        catch
        {
            Color.Dispose();
            throw;
        }
    }

    // The caller sets viewport and depth state, and unbinds the targets before sampling them.
    public void ClearAndBind(DeviceContext context, DepthStencilView? opaqueDepth)
    {
        context.ClearRenderTargetView(Color.RenderTargetView, new RawColor4());
        context.ClearRenderTargetView(DepthAndCoverage.RenderTargetView, new RawColor4());
        context.OutputMerger.SetTargets(opaqueDepth, Color.RenderTargetView, DepthAndCoverage.RenderTargetView);
    }

    internal static BlendStateDescription CreateBlendState()
    {
        var state = BlendStateDescription.Default();
        // Both game attachments use the same descriptor. D3D11 applies slot 0
        // to all bound targets when independent blending is disabled.
        state.IndependentBlendEnable = false;
        state.RenderTarget[0] = new RenderTargetBlendDescription
        {
            IsBlendEnabled = true,
            SourceBlend = BlendOption.SourceAlpha,
            DestinationBlend = BlendOption.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceAlphaBlend = BlendOption.One,
            DestinationAlphaBlend = BlendOption.InverseSourceAlpha,
            AlphaBlendOperation = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteMaskFlags.All,
        };
        return state;
    }

    public void Dispose()
    {
        DepthAndCoverage.Dispose();
        Color.Dispose();
    }

    internal static ShaderResourceViewProxy CreateTarget(Device device, int width, int height, Format format)
    {
        var target = new ShaderResourceViewProxy(device, new Texture2DDescription
        {
            Width = width,
            Height = height,
            ArraySize = 1,
            MipLevels = 1,
            Format = format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        try
        {
            target.CreateRenderTargetView();
            target.CreateTextureView();
            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }
}
