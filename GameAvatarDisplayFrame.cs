using System.IO;
using System.Numerics;
using System.Windows.Media.Imaging;
using HelixToolkit.SharpDX.Utilities;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Buffer = SharpDX.Direct3D11.Buffer;
using Device = SharpDX.Direct3D11.Device;

namespace SkyCharacterStudio;

/// <summary>Produces display color through the game's fullscreen composite and SDR tonemap.</summary>
internal sealed class GameAvatarDisplayFrame : IDisposable
{
    private readonly List<IDisposable> _resources = [];
    private readonly GameAvatarLayeredFrame _scene;
    private readonly ShaderResourceViewProxy _fogOutput;
    private readonly ShaderResourceViewProxy _hdrOutput;
    private readonly GameAvatarFullscreenPass _decode;
    private readonly GameAvatarFullscreenPass _tonemap;
    private readonly ShaderResourceView _undistortedLensLut;
    private readonly SamplerState _linearTargetSampler;
    private readonly SamplerState[] _compositeSamplers;
    private readonly GameShaderUniformBlock _frameLayout;
    private readonly int _width;
    private readonly int _height;

    public GameAvatarDisplayFrame(Device device, string shaderDirectory, int width, int height, float lensViewportAspect)
    {
        _width = width;
        _height = height;
        _frameLayout = GameAvatarShaderReflection.ReadFrame(Path.Combine(shaderDirectory, "FogUpsample-13h.win.ref"));
        try
        {
            _scene = Own(new GameAvatarLayeredFrame(device, shaderDirectory, width, height));
            _fogOutput = Own(GameAvatarTransparencyLayer.CreateTarget(device, width, height, Format.R16G16B16A16_Float));
            _hdrOutput = Own(GameAvatarTransparencyLayer.CreateTarget(device, width, height, Format.R16G16B16A16_Float));
            _decode = Own(new GameAvatarFullscreenPass(device, shaderDirectory, "CompositeHDR",
                ["u_texFull", "u_bloomTex", "u_texMotionBlur"]));
            _linearTargetSampler = Own(GameAvatarFullscreenPass.CreateTargetSampler(device, linear: true));
            _compositeSamplers = [_linearTargetSampler, _linearTargetSampler, _linearTargetSampler];
            _tonemap = Own(new GameAvatarFullscreenPass(device, shaderDirectory, "Tonemap_rec709_sRGB",
                ["u_hdr", "u_hud", "u_ldr", "u_texTonemapData", "u_lensLUT"]));
            _undistortedLensLut = Own(CreateUndistortedLensLut(device, width, height, lensViewportAspect));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static ShaderResourceView CreateUndistortedLensLut(Device device, int width, int height, float lensViewportAspect)
    {
        if (!float.IsFinite(lensViewportAspect) || lensViewportAspect <= 0)
            throw new ArgumentOutOfRangeException(nameof(lensViewportAspect));

        const int texelCount = 256;
        const int rowSize = texelCount * sizeof(uint);
        // The native soft-disable update takes two reciprocals in float32.
        var scaledWidth = width / lensViewportAspect;
        var aspect = 1f / (height / scaledWidth);
        var green = BitConverter.SingleToUInt32Bits(1f / aspect);
        var exponent = (green >> 23) & 0xFF;
        var half = exponent switch
        {
            <= 112 => 0u,
            >= 143 => 0x7C00u,
            _ => ((exponent - 112) << 10) | ((green >> 13) & 0x3FF),
        };
        var texel = (half << 16) | 0x3C00;
        using var pixels = new DataStream(rowSize, canRead: true, canWrite: true);
        for (var i = 0; i < texelCount; i++) pixels.Write(texel);
        var description = new Texture2DDescription
        {
            Width = texelCount,
            Height = 1,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R16G16_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Immutable,
            BindFlags = BindFlags.ShaderResource,
        };
        using var texture = new Texture2D(device, description, [new DataBox(pixels.DataPointer, rowSize, rowSize)]);
        return new ShaderResourceView(device, texture);
    }

    public void RenderWithCamera(DeviceContext context, RenderTargetView output, GameAvatarFogInputs fog,
        GameAvatarDisplayInputs display, IReadOnlyList<(GameAvatarLayeredMesh Mesh, GameAvatarMeshInputs Inputs)> meshes,
        GameAvatarFrameCamera camera, byte[] frameData)
    {
        if (camera.Width != _width || camera.Height != _height)
            throw new ArgumentException("Camera viewport does not match the Avatar render targets.", nameof(camera));
        if (frameData.Length != fog.PerFrame.Description.SizeInBytes || fog.PerPass.Description.SizeInBytes != 16)
            throw new ArgumentException("Avatar fullscreen constant buffer sizes do not match the supplied data.", nameof(fog));

        camera.ApplyToFrame(_frameLayout, frameData);
        context.UpdateSubresource(frameData, fog.PerFrame);
        var viewport = camera.Viewport;
        context.UpdateSubresource(ref viewport, fog.PerPass);
        var updated = meshes.Select(part => (part.Mesh, camera.ApplyToMesh(part.Inputs))).ToArray();
        Render(context, output, fog, display, updated);
    }

    public BitmapSource RenderBitmap(DeviceContext context, GameAvatarPreviewSurface output, GameAvatarFogInputs fog,
        GameAvatarDisplayInputs display, IReadOnlyList<(GameAvatarLayeredMesh Mesh, GameAvatarMeshInputs Inputs)> meshes,
        GameAvatarFrameCamera camera, byte[] frameData)
    {
        if (output.Width != _width || output.Height != _height)
            throw new ArgumentException("Preview surface does not match the Avatar render targets.", nameof(output));
        RenderWithCamera(context, output.Target, fog, display, meshes, camera, frameData);
        return output.ReadBitmap(context);
    }

    public void Render(DeviceContext context, RenderTargetView output, GameAvatarFogInputs fog,
        GameAvatarDisplayInputs display, IReadOnlyList<(GameAvatarLayeredMesh Mesh, GameAvatarMeshInputs Inputs)> meshes) =>
        RenderLayers(context, output, fog, display, ctx => DrawMeshes(ctx, "Opaque", meshes),
            ctx => DrawBlendedMeshes(ctx, meshes), ctx => DrawMeshes(ctx, "AlphaTestOpaque", meshes),
            (ctx, color, depth) => DrawBlendedDepthMeshes(ctx, meshes, color, depth));

    private static void DrawBlendedDepthMeshes(DeviceContext context,
        IReadOnlyList<(GameAvatarLayeredMesh Mesh, GameAvatarMeshInputs Inputs)> meshes,
        ShaderResourceView color, ShaderResourceView depth)
    {
        foreach (var (mesh, inputs) in OrderTransparentMeshes(meshes, "BlendedDepth"))
            mesh.DrawBlendedDepth(context, inputs, color, depth);
    }

    private static void DrawBlendedMeshes(DeviceContext context,
        IReadOnlyList<(GameAvatarLayeredMesh Mesh, GameAvatarMeshInputs Inputs)> meshes)
    {
        foreach (var (mesh, inputs) in OrderTransparentMeshes(meshes, "Blended"))
            mesh.Draw(context, inputs);
    }

    private static IEnumerable<(GameAvatarLayeredMesh Mesh, GameAvatarMeshInputs Inputs)> OrderTransparentMeshes(
        IReadOnlyList<(GameAvatarLayeredMesh Mesh, GameAvatarMeshInputs Inputs)> meshes, string group)
    {
        var blended = meshes.Where(part => part.Mesh.ShaderGroup == group)
            .Select(part => (Part: part, Bounds: part.Inputs.GetTransparencyBounds())).ToArray();
        // Older callers already supply their desired order. Native ordering needs
        // actual draw-item bounds; substituting a mesh center changes the key.
        if (blended.Length < 2 || blended.Any(entry => entry.Bounds is null
            || !entry.Part.Inputs.Values.ContainsKey("u_eyePos")))
            return blended.Select(entry => entry.Part);

        return blended.OrderByDescending(entry =>
        {
            var eye = entry.Part.Inputs.Values["u_eyePos"];
            return entry.Bounds!.Value.DistanceToSurfaceSquared(new Vector3(eye.X, eye.Y, eye.Z));
        }).Select(entry => entry.Part);
    }

    private static void DrawMeshes(DeviceContext context, string group,
        IReadOnlyList<(GameAvatarLayeredMesh Mesh, GameAvatarMeshInputs Inputs)> meshes)
    {
        foreach (var (mesh, inputs) in meshes)
            if (mesh.ShaderGroup == group) mesh.Draw(context, inputs);
    }

    public void Render(DeviceContext context, RenderTargetView output, GameAvatarFogInputs fog,
        GameAvatarDisplayInputs display, Action<DeviceContext> drawOpaque, Action<DeviceContext> drawBlended) =>
        RenderLayers(context, output, fog, display, drawOpaque, drawBlended, null);

    private void RenderLayers(DeviceContext context, RenderTargetView output, GameAvatarFogInputs fog,
        GameAvatarDisplayInputs display, Action<DeviceContext> drawOpaque, Action<DeviceContext> drawBlended,
        Action<DeviceContext>? drawAlphaTest,
        Action<DeviceContext, ShaderResourceView, ShaderResourceView>? drawBlendedDepth = null)
    {
        if (output.Description.Format is Format.R8G8B8A8_UNorm_SRgb
            or Format.B8G8R8A8_UNorm_SRgb or Format.B8G8R8X8_UNorm_SRgb)
            throw new ArgumentException("The game SDR tonemap already encodes sRGB; bind a non-sRGB output view.", nameof(output));

        _scene.Render(context, _fogOutput.RenderTargetView!, fog, drawOpaque, drawBlended, drawAlphaTest, drawBlendedDepth);
        try
        {
            var motionBlur = display.Motion is { } motion
                ? motion.Renderer.Render(context, _fogOutput.TextureView!, fog.PerFrame, motion.Inputs)
                : display.MotionBlur;
            var bloom = display.BloomRenderer?.Render(context, motionBlur,
                GameAvatarBloom.GetStepCount(_width, _height)) ?? display.Bloom;
            context.Rasterizer.SetViewport(0, 0, _width, _height);
            context.OutputMerger.SetTargets(_hdrOutput.RenderTargetView);
            _decode.Draw(context, null, display.CompositeObject, fog.PerPass, fog.PerFrame, _compositeSamplers,
                _fogOutput.TextureView!, bloom, motionBlur);
            context.OutputMerger.SetTargets(output);
            // LensDistortion inherits its own clamp sampler, with the same
            // linear min/mag and nearest-mip settings as the render targets.
            _tonemap.Draw(context, null, display.TonemapObject, fog.PerPass, fog.PerFrame,
                [_linearTargetSampler, _linearTargetSampler, _linearTargetSampler, display.TonemapDataSampler, _linearTargetSampler],
                _hdrOutput.TextureView!, display.Hud, display.Ldr, display.TonemapData, display.LensLut ?? _undistortedLensLut);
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

internal sealed record GameAvatarDisplayInputs(
    ShaderResourceView Bloom,
    ShaderResourceView MotionBlur,
    ShaderResourceView Hud,
    ShaderResourceView Ldr,
    ShaderResourceView TonemapData,
    ShaderResourceView? LensLut,
    Buffer CompositeObject,
    Buffer TonemapObject,
    SamplerState TonemapDataSampler,
    GameAvatarBloom? BloomRenderer = null,
    (GameAvatarMotion Renderer, GameAvatarMotionInputs Inputs)? Motion = null);
