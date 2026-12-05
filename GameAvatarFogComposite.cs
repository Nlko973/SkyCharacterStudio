using SharpDX.Direct3D11;
using Buffer = SharpDX.Direct3D11.Buffer;

namespace SkyCharacterStudio;

/// <summary>Executes the game's FogUpsample pass against an explicitly prepared scene.</summary>
internal sealed class GameAvatarFogComposite : IDisposable
{
    private readonly GameAvatarFullscreenPass _pass;
    private readonly SamplerState _point;
    private readonly SamplerState _linear;
    private readonly SamplerState _atmosphere;

    public GameAvatarFogComposite(Device device, string shaderDirectory)
    {
        _point = GameAvatarFullscreenPass.CreateTargetSampler(device, linear: false);
        SamplerState? linear = null;
        SamplerState? atmosphere = null;
        try
        {
            linear = GameAvatarFullscreenPass.CreateTargetSampler(device, linear: true);
            atmosphere = GameAvatarFullscreenPass.CreateClampSampler(device, Filter.MinMagMipLinear);
            _pass = new GameAvatarFullscreenPass(device, shaderDirectory, "FogUpsample",
                ["u_atmosphereTex", "u_fogTex", "u_opaqueColor", "u_opaqueDepth",
                 "u_alphaTex0", "u_alphaTex1", "u_cloudDepth", "u_cloudFog"]);
            _linear = linear;
            _atmosphere = atmosphere;
        }
        catch
        {
            atmosphere?.Dispose();
            linear?.Dispose();
            _point.Dispose();
            throw;
        }
    }

    // Inputs must use the game's reflected buffer layouts and depth convention.
    public void Draw(DeviceContext context, GameAvatarTransparencyLayer layer,
        ShaderResourceView opaqueColor, ShaderResourceView opaqueDepth, GameAvatarFogInputs inputs)
    {
        // rtFogHalf uses preset 2. The geometry and cloud inputs use preset 1.
        _pass.Draw(context, null, inputs.PerObject, inputs.PerPass, inputs.PerFrame,
            [_atmosphere, _linear, _point, _point, _point, _point, _point, _point],
            inputs.Atmosphere, inputs.Fog, opaqueColor, opaqueDepth,
            layer.Color.TextureView!, layer.DepthAndCoverage.TextureView!, inputs.CloudDepth, inputs.CloudFog);
    }

    public void Dispose()
    {
        _pass.Dispose();
        _atmosphere.Dispose();
        _linear.Dispose();
        _point.Dispose();
    }
}

internal sealed record GameAvatarFogInputs(
    ShaderResourceView Atmosphere,
    ShaderResourceView Fog,
    ShaderResourceView CloudDepth,
    ShaderResourceView CloudFog,
    Buffer PerObject,
    Buffer PerPass,
    Buffer PerFrame);
