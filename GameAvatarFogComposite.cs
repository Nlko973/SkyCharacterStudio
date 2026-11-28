using SharpDX.Direct3D11;
using Buffer = SharpDX.Direct3D11.Buffer;

namespace SkyCharacterStudio;

/// <summary>Executes the game's FogUpsample pass against an explicitly prepared scene.</summary>
internal sealed class GameAvatarFogComposite(Device device, string shaderDirectory) : IDisposable
{
    private readonly GameAvatarFullscreenPass _pass = new(device, shaderDirectory, "FogUpsample",
        ["u_atmosphereTex", "u_fogTex", "u_opaqueColor", "u_opaqueDepth",
         "u_alphaTex0", "u_alphaTex1", "u_cloudDepth", "u_cloudFog"]);

    // Inputs must use the game's reflected buffer layouts and depth convention.
    public void Draw(DeviceContext context, GameAvatarTransparencyLayer layer,
        ShaderResourceView opaqueColor, ShaderResourceView opaqueDepth, GameAvatarFogInputs inputs) =>
        _pass.Draw(context, null, inputs.PerObject, inputs.PerPass, inputs.PerFrame, inputs.Samplers,
            inputs.Atmosphere, inputs.Fog, opaqueColor, opaqueDepth,
            layer.Color.TextureView!, layer.DepthAndCoverage.TextureView!, inputs.CloudDepth, inputs.CloudFog);

    public void Dispose() => _pass.Dispose();
}

internal sealed record GameAvatarFogInputs(
    ShaderResourceView Atmosphere,
    ShaderResourceView Fog,
    ShaderResourceView CloudDepth,
    ShaderResourceView CloudFog,
    Buffer PerObject,
    Buffer PerPass,
    Buffer PerFrame,
    SamplerState[] Samplers);
