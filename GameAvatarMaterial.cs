using HelixToolkit.SharpDX;
using HelixToolkit.SharpDX.Model;
using HelixToolkit.SharpDX.Render;
using HelixToolkit.SharpDX.Shaders;
using HelixToolkit.SharpDX.Utilities;
using SkyModel.Core.Models;
using System.Numerics;
using SharpDX.Direct3D11;

namespace SkyCharacterStudio;

internal sealed class GameAvatarMaterial(GameAvatarMaterialCore core) : HelixToolkit.Wpf.SharpDX.Material(core)
{
    protected override MaterialCore OnCreateCore() => core;
    protected override System.Windows.Freezable CreateInstanceCore() => new GameAvatarMaterial(core);
}

/// <summary>Material core that selects the registered game Avatar shader pass.</summary>
internal sealed class GameAvatarMaterialCore : MaterialCore
{
    internal const float OrdinaryAvatarWindIntensity = 0.13f;
    // The game uses this vector when a material has no enabled subsurface override.
    internal static readonly Vector4 DefaultSubsurfaceColor = new(1f, 0.6f, 0.075f, 0.3f);

    // Environment wind drift when no ambient or local wind sources are present.
    internal static Vector4 GetWindScrollWithoutSources(double elapsedSeconds)
    {
        var x = -0.02880132757127285f * elapsedSeconds;
        var z = -0.05012752488255501f * elapsedSeconds;
        return new Vector4((float)(x - Math.Floor(x)), 0, (float)(z - Math.Floor(z)), 0);
    }

    private readonly GameAvatarShaderProgram _program;
    private readonly Dictionary<string, Vector4> _values;
    private readonly Dictionary<string, Matrix4x4> _matrices;
    private readonly IReadOnlyDictionary<string, TextureModel> _textures;
    private readonly object _uniformSync = new();
    private readonly bool _matchPreviewProbe;
    private readonly bool _useProbeEmission;
    internal bool UseWingEffectSamplers { get; init; }

    public GameAvatarMaterialCore(
        GameAvatarShaderProgram program,
        IReadOnlyDictionary<string, Vector4>? values = null,
        IReadOnlyDictionary<string, Matrix4x4>? matrices = null,
        IReadOnlyDictionary<string, TextureModel>? textures = null)
        : this(program, values, matrices, textures, null) { }

    internal GameAvatarMaterialCore(GameAvatarShaderProgram program, IReadOnlyDictionary<string, Vector4>? values,
        IReadOnlyDictionary<string, Matrix4x4>? matrices, IReadOnlyDictionary<string, TextureModel>? textures,
        OutfitDefinition? definition)
    {
        _program = program;
        _values = values is null
            ? new Dictionary<string, Vector4>(StringComparer.OrdinalIgnoreCase)
            : values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        _matrices = matrices is null
            ? new Dictionary<string, Matrix4x4>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, Matrix4x4>(matrices, StringComparer.OrdinalIgnoreCase);
        _textures = textures ?? new Dictionary<string, TextureModel>();
        // The game initializes frame luminance to 1 before scene adaptation.
        // A zero-initialized buffer suppresses the entire caustic contribution.
        if (program.Bindings.Any(binding => binding.Name == "u_scrollDiffuseTex"))
            _values.TryAdd("u_averageLum", Vector4.One);
        _matchPreviewProbe = program.ShaderName == "AvatarHairClipped"
            || (program.ShaderName == "Avatar" && definition is
                { Type: "body", MaskTexture: "Mask_Ramp" } or
                { Type: "mask", DiffuseTexture: "CharRampS2", MaskTexture: "Mask_General" });
        _useProbeEmission = program.ShaderName == "Avatar" && definition is
            { Type: "body", MaskTexture: "Mask_Ramp", AttributeTexture: "Attrib_General" }
            && definition.ShaderParams?.Floats?.Any(p =>
                string.Equals(p.Name, "u_emissionScale", StringComparison.OrdinalIgnoreCase)) != true;
        UpdatePreviewProbe();
    }

    private void UpdatePreviewProbe()
    {
        if (!_matchPreviewProbe || !_values.TryGetValue("u_averageProbeColor", out var average)) return;
        // The direct viewport binds a constant grey cube. Match its decoded
        // radiance to the diffuse probe for the verified hair and ramp materials.
        _values["u_probeExposure"] = new Vector4(average.W / NeutralProbeCubeCache.LinearLuminance);
        if (_useProbeEmission)
        {
            // The Avatar writer uses peak linear RGB (not luminance) to scale
            // the blue emission channel of the attribute map in dim scenes.
            float peak = MathF.Max(average.X, MathF.Max(average.Y, average.Z));
            float t = Math.Clamp((peak - 0.08f) / 0.15f, 0f, 1f);
            _values["u_emissionScale"] = new Vector4(100f - 75f * t);
        }
    }

    public override MaterialVariable CreateMaterialVariables(IEffectsManager manager, IRenderTechnique technique) =>
        new GameAvatarMaterialVariable(manager, technique, this, _program, _textures);

    internal IReadOnlyList<GameAvatarUniformBuffer> CreateUniformBuffers()
    {
        lock (_uniformSync)
            return GameAvatarUniformBuffers.Create(_program, _values, _matrices);
    }

    internal void UploadDrawUniforms(GameAvatarConstantBufferSet buffers, DeviceContextProxy context,
        Matrix4x4 view, Matrix4x4 projection, GlobalTransformStruct draw)
    {
        var viewProjection = view * projection;
        Matrix4x4.Invert(viewProjection, out var inverseViewProjection);
        Matrix4x4.Invert(view, out var camera);
        lock (_uniformSync)
        {
            _matrices["u_model"] = GameAvatarGeometryAdapter.NativeModelMatrix;
            _matrices["u_view"] = view;
            _matrices["u_proj"] = projection;
            _matrices["u_viewProj"] = viewProjection;
            _matrices["u_viewProjInv"] = inverseViewProjection;
            _matrices["u_camMat"] = camera;
            _values["u_eyePos"] = new Vector4(draw.EyePos.X, draw.EyePos.Y, draw.EyePos.Z, 0);
            _values["u_viewportSize"] = new Vector4(draw.Viewport.X, draw.Viewport.Y, draw.Viewport.Z, draw.Viewport.W);
            buffers.Upload(context, _values, _matrices);
        }
    }

    public void UpdateAnimatedValues(float timeSeconds, float deltaSeconds, Vector4 windScroll)
    {
        lock (_uniformSync)
        {
            _values["u_time"] = new Vector4(timeSeconds);
            _values["u_levelTime"] = new Vector4(timeSeconds);
            _values["u_dt"] = new Vector4(deltaSeconds);
            _values["u_averagedt"] = new Vector4(deltaSeconds);
            _values["u_windScroll1"] = windScroll;
        }
    }

    public void UpdateValues(IReadOnlyDictionary<string, Vector4> values)
    {
        lock (_uniformSync)
        {
            foreach (var pair in values) _values[pair.Key] = pair.Value;
            if (values.ContainsKey("u_averageProbeColor")) UpdatePreviewProbe();
        }
    }
}

/// <summary>Uploads reflected per-stage buffers while Helix renders a game-avatar mesh.</summary>
internal sealed class GameAvatarMaterialVariable : MaterialVariable
{
    internal static int ResourceBindCount;
    internal static int DrawCallCount;
    internal static int MaterialVariableCount;
    private readonly ShaderPass _pass;
    private readonly GameAvatarConstantBufferSet _constantBuffers;
    private readonly IReadOnlyList<(GameShaderBinding Binding, ShaderResourceViewProxy View)> _textures;
    private readonly IReadOnlyList<(GameShaderBinding Binding, SamplerStateProxy State)> _samplers;
    private readonly GameAvatarMaterialCore _material;
    private readonly GameAvatarShaderProgram _program;
    private readonly ShaderResourceView? _neutralProbeCube;
    private RenderContext? _refractionContext;

    public GameAvatarMaterialVariable(
        IEffectsManager manager,
        IRenderTechnique technique,
        GameAvatarMaterialCore material,
        GameAvatarShaderProgram program,
        IReadOnlyDictionary<string, TextureModel> textures)
        // MeshRenderCore calls UpdateMaterialStruct before binding any material
        // resources. A null mesh-buffer description makes that base method
        // return false, so Helix silently skips every draw for this custom pass.
        // The game shader does not consume this Helix buffer; it only satisfies
        // the core's readiness contract while the reflected Sky buffers below
        // carry the actual object and frame uniforms.
        : base(manager, technique, DefaultMeshConstantBufferDesc, material)
    {
        _material = material;
        Interlocked.Increment(ref MaterialVariableCount);
        _program = program;
        _samplers = CreateSamplers(manager, program, material.UseWingEffectSamplers);
        if (program.Bindings.Any(binding => binding.Name.Equals("u_probeCube", StringComparison.OrdinalIgnoreCase))
            && manager is EffectsManager effectsManager && effectsManager.Device is { } device)
            _neutralProbeCube = NeutralProbeCubeCache.Get(device);
        var passName = GameAvatarEffectsManager.PassName(program.ShaderName);
        _pass = technique.GetPass(passName)
            ?? throw new InvalidOperationException($"Technique is missing pass {passName}.");
        _constantBuffers = new GameAvatarConstantBufferSet(manager, program);
        var textureManager = manager.MaterialTextureManager
            ?? throw new InvalidOperationException("Helix material texture manager is not initialized.");
        var boundTextures = new List<(GameShaderBinding Binding, ShaderResourceViewProxy View)>();
        foreach (var binding in program.Bindings.Where(binding => binding.ResourceType.Contains("texture", StringComparison.OrdinalIgnoreCase)))
        {
            if (!textures.TryGetValue(binding.Name, out var texture)) continue;
            var view = binding.Name is "u_lightPRTex" or "u_lightCSTex"
                ? textureManager.Register(texture, enableAutoGenMipMap: false)
                : textureManager.Register(texture);
            if (view is not null) boundTextures.Add((binding, view));
        }
        _textures = boundTextures;
    }

    public override bool BindMaterialResources(RenderContext context, DeviceContextProxy deviceContext, ShaderPass shaderPass)
    {
        Interlocked.Increment(ref ResourceBindCount);
        // Use the matrices that Helix actually used for this render target.
        // The side-by-side WPF viewport can be resized or collapsed while a
        // shader load is in flight, so cached WPF dimensions can otherwise
        // produce a different projection and apparent model size.
        var sourceView = context.ViewMatrix;
        var viewMatrix = new Matrix4x4(
            sourceView.M11, sourceView.M12, sourceView.M13, sourceView.M14,
            sourceView.M21, sourceView.M22, sourceView.M23, sourceView.M24,
            sourceView.M31, sourceView.M32, sourceView.M33, sourceView.M34,
            sourceView.M41, sourceView.M42, sourceView.M43, sourceView.M44);
        var sourceProjection = context.ProjectionMatrix;
        var projection = new Matrix4x4(
            sourceProjection.M11, sourceProjection.M12, sourceProjection.M13, sourceProjection.M14,
            sourceProjection.M21, sourceProjection.M22, sourceProjection.M23, sourceProjection.M24,
            sourceProjection.M31, sourceProjection.M32, sourceProjection.M33, sourceProjection.M34,
            sourceProjection.M41, sourceProjection.M42, sourceProjection.M43, sourceProjection.M44);
        _material.UploadDrawUniforms(_constantBuffers, deviceContext, viewMatrix, projection, context.GlobalTransform);
        foreach (var (binding, view) in _textures)
        {
            if (binding.Stage.Equals("Vertex", StringComparison.OrdinalIgnoreCase))
                deviceContext.SetShaderResource(HelixToolkit.SharpDX.Shaders.VertexShader.Type, binding.Slot, view.TextureView);
            else if (binding.Stage.Equals("Fragment", StringComparison.OrdinalIgnoreCase))
                deviceContext.SetShaderResource(HelixToolkit.SharpDX.Shaders.PixelShader.Type, binding.Slot, view.TextureView);
        }
        if (_program.ViewportRefraction.HasValue)
            _refractionContext = context.OITRenderStage == OITRenderStage.None ? context : null;
        // The official glass shader refracts the opaque scene. In the weighted
        // transparency pass, its target is separate from the opaque color.
        if (context.OITRenderStage == OITRenderStage.SinglePassWeighted
            && context.RenderHost.RenderBuffer?.ColorBuffer?.TextureView is { } opaqueColor)
        {
            foreach (var binding in _program.Bindings.Where(binding =>
                         binding.Name.Equals("u_opaqueColor", StringComparison.OrdinalIgnoreCase)
                         && binding.Stage.Equals("Fragment", StringComparison.OrdinalIgnoreCase)))
                deviceContext.SetShaderResource(HelixToolkit.SharpDX.Shaders.PixelShader.Type, binding.Slot, opaqueColor);
        }
        foreach (var (binding, sampler) in _samplers)
        {
            if (binding.Stage.Equals("Vertex", StringComparison.OrdinalIgnoreCase))
                deviceContext.SetSampler(HelixToolkit.SharpDX.Shaders.VertexShader.Type, binding.Slot, sampler.State);
            else if (binding.Stage.Equals("Fragment", StringComparison.OrdinalIgnoreCase))
                deviceContext.SetSampler(HelixToolkit.SharpDX.Shaders.PixelShader.Type, binding.Slot, sampler.State);
        }
        if (_neutralProbeCube is not null)
        {
            foreach (var binding in _program.Bindings.Where(binding => binding.Name.Equals("u_probeCube", StringComparison.OrdinalIgnoreCase)
                         && binding.Stage.Equals("Fragment", StringComparison.OrdinalIgnoreCase)))
                deviceContext.SetShaderResource(HelixToolkit.SharpDX.Shaders.PixelShader.Type, binding.Slot, _neutralProbeCube);
        }
        return true;
    }

    public override ShaderPass GetPass(RenderType renderType, RenderContext context) => _pass;
    public override ShaderPass GetShadowPass(RenderType renderType, RenderContext context) => ShaderPass.NullPass;
    public override ShaderPass GetWireframePass(RenderType renderType, RenderContext context) => _pass;
    public override ShaderPass GetDepthPass(RenderType renderType, RenderContext context) => ShaderPass.NullPass;

    public override void Draw(DeviceContextProxy deviceContext, IAttachableBufferModel bufferModel, int instanceCount)
    {
        var indexCount = bufferModel.IndexBuffer?.ElementCount ?? 0;
        Interlocked.Increment(ref DrawCallCount);
        var context = _refractionContext;
        _refractionContext = null;
        if (indexCount <= 0) return;
        if (context?.RenderHost.RenderBuffer is not { } buffer || _program.ViewportRefraction is not { } slots
            || buffer.ColorBuffer?.Resource is not Texture2D color || buffer.DepthStencilBuffer?.Resource is not Texture2D depth
            || color.Description.SampleDescription.Count != 1 || depth.Description.SampleDescription.Count != 1
            || buffer.DepthStencilBuffer.DepthStencilView is not { } depthView)
        {
            DrawIndexed(deviceContext, indexCount, instanceCount);
            return;
        }

        // Snapshot both writable targets before the refracting draw. The
        // full-size copies go back to the viewport pool after unbinding.
        using var sceneColor = context.GetOffScreenRT(OffScreenTextureSize.Full, color.Description.Format);
        using var sceneDepth = context.GetOffScreenDS(OffScreenTextureSize.Full, depthView.Description.Format);
        if (sceneColor?.Resource is not Texture2D colorCopy || sceneDepth?.Resource is not Texture2D depthCopy
            || sceneColor.TextureView is null || sceneDepth.TextureView is null)
        {
            DrawIndexed(deviceContext, indexCount, instanceCount);
            return;
        }
        deviceContext.CopyResource(color, colorCopy);
        deviceContext.CopyResource(depth, depthCopy);
        var pixel = HelixToolkit.SharpDX.Shaders.PixelShader.Type;
        try
        {
            deviceContext.SetShaderResource(pixel, slots.Color, sceneColor.TextureView);
            deviceContext.SetShaderResource(pixel, slots.Depth, sceneDepth.TextureView);
            DrawIndexed(deviceContext, indexCount, instanceCount);
        }
        finally
        {
            deviceContext.SetShaderResource(pixel, slots.Color, null);
            deviceContext.SetShaderResource(pixel, slots.Depth, null);
        }
    }

    protected override void OnDispose(bool disposeManagedResources)
    {
        if (disposeManagedResources)
            foreach (var (_, state) in _samplers)
            {
                var sampler = state;
                DisposeObject.RemoveAndDispose(ref sampler);
            }
        base.OnDispose(disposeManagedResources);
    }

    private static IReadOnlyList<(GameShaderBinding Binding, SamplerStateProxy State)> CreateSamplers(
        IEffectsManager manager, GameAvatarShaderProgram program, bool useWingEffectSamplers)
    {
        var samplerBindings = program.Bindings
            .Where(binding => binding.ResourceType.Contains("sampler", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (samplerBindings.Length == 0) return [];

        var stateManager = manager.StateManager
            ?? throw new InvalidOperationException("Helix sampler state manager is not initialized.");
        return samplerBindings.Select(binding =>
        {
            var textureName = program.Bindings.FirstOrDefault(candidate =>
                candidate.Stage.Equals(binding.Stage, StringComparison.OrdinalIgnoreCase)
                && candidate.Slot == binding.Slot
                && candidate.ResourceType.Contains("texture", StringComparison.OrdinalIgnoreCase))?.Name;
            var authored = useWingEffectSamplers ? GameAvatarTextureLoader.GetWingEffectSampler(textureName) : null;
            var descriptor = authored ?? (textureName switch
            {
                "u_probeCube" => DefaultSamplers.IBLSampler,
                "u_opaqueColor" or "u_opaqueDepth" when program.ViewportRefraction.HasValue
                    => GameAvatarFullscreenPass.ClampSamplerDescription(Filter.MinMagMipPoint),
                "u_windPattern" => DefaultSamplers.LinearSamplerWrapAni1,
                "u_lightPRTex" or "u_lightCSTex" or "u_capeIntegrityNoise" => DefaultSamplers.LinearSamplerClampAni1,
                _ => DefaultSamplers.LinearSamplerWrapAni4,
            });
            var state = stateManager.Register(descriptor)
                ?? throw new InvalidOperationException($"Could not create sampler for {binding.Name} at s{binding.Slot}.");
            return (binding, state);
        }).ToArray();
    }
}
