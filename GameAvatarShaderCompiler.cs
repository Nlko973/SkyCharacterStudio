using System.Collections.Concurrent;
using System.IO;
using System.Text.RegularExpressions;
using SPIRVCross.NET;
using SharpDX.D3DCompiler;
using HelixToolkit.SharpDX;
using HelixToolkit.SharpDX.Shaders;
using SkyModel.Core.Resources;

namespace SkyCharacterStudio;

internal sealed record GameAvatarShaderProgram(
    string ShaderName,
    string VertexSource,
    string FragmentSource,
    byte[] VertexBytecode,
    byte[] FragmentBytecode,
    SharpDX.Direct3D11.InputElement[] VertexInputElements,
    IReadOnlyList<GameShaderUniformBlock> UniformBlocks,
    IReadOnlyList<GameShaderBinding> Bindings,
    string ShaderGroup,
    string AssetDirectory)
{
    // The layered renderer consumes linear RGB and supplies its own SDR pass.
    public byte[] ViewportFragmentBytecode { get; init; } = FragmentBytecode;
    public (int Color, int Depth)? ViewportRefraction { get; init; }
}

/// <summary>
/// Loads the game's compiled Avatar SPIR-V stages and cross-compiles them to
/// Direct3D 11 HLSL and then native DXBC. The generated stages are ready to be
/// registered as a Direct3D shader pass in the custom viewport pipeline.
/// </summary>
internal static class GameAvatarShaderCompiler
{
    private static readonly ConcurrentDictionary<string, GameAvatarShaderProgram> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static GameAvatarShaderProgram LoadForMesh(string meshPath, string shaderName)
    {
        if (string.IsNullOrWhiteSpace(meshPath))
            throw new ArgumentException("A mesh path is required to locate the game's asset package.", nameof(meshPath));

        shaderName = string.IsNullOrWhiteSpace(shaderName) ? "Avatar" : shaderName.Trim();
        var assetDirectory = FindShaderDirectory(meshPath, shaderName);
        var shaderGroup = SkyResourceResolver.FindShaderGroup(meshPath, shaderName) ?? string.Empty;
        var key = Path.Combine(assetDirectory, shaderName + "-13h.win");
        return Cache.GetOrAdd(key, _ => Compile(assetDirectory, shaderName, shaderGroup));
    }

    private static GameAvatarShaderProgram Compile(string assetDirectory, string shaderName, string shaderGroup)
    {
        var vertexPath = Path.Combine(assetDirectory, $"{shaderName}-13h.win.vs.spv");
        var fragmentPath = Path.Combine(assetDirectory, $"{shaderName}-13h.win.fs.spv");
        var reflectionPath = Path.Combine(assetDirectory, $"{shaderName}-13h.win.ref");
        if (!File.Exists(vertexPath) || !File.Exists(fragmentPath))
            throw new FileNotFoundException($"Game shader stages were not found for '{shaderName}' (13h/win).");
        if (!File.Exists(reflectionPath))
            throw new FileNotFoundException($"Game shader reflection was not found for '{shaderName}' (13h/win).");

        using var context = new Context();
        var vertexCompiler = context.CreateHLSLCompiler(File.ReadAllBytes(vertexPath));
        vertexCompiler.hlslOptions.shaderModel = 50;
        var vertexSource = vertexCompiler.Compile();

        var fragmentCompiler = context.CreateHLSLCompiler(File.ReadAllBytes(fragmentPath));
        fragmentCompiler.hlslOptions.shaderModel = 50;
        var fragmentSource = fragmentCompiler.Compile();

        GameAvatarShaderReflection.ValidateVertexInputs(reflectionPath);
        var helixVertexSource = AdaptVertexInputLayout(vertexSource);
        var vertexStageSource = RenameStageBuffers(helixVertexSource, shaderName, "Vertex");
        var fragmentStageSource = RenameStageBuffers(fragmentSource, shaderName, "Fragment");
        var vertexBytecode = CompileHlsl(vertexStageSource, "vs_5_0", vertexPath);
        var fragmentBytecode = CompileHlsl(fragmentStageSource, "ps_5_0", fragmentPath);

        var bindings = ReadBindings(vertexBytecode, fragmentBytecode);
        var fragmentTextures = GameAvatarShaderReflection.ReadTextureSlots(reflectionPath);
        var vertexTextures = GameAvatarShaderReflection.ReadTextureSlots(reflectionPath, ["u_windPattern"]);
        bindings = bindings.Select(binding =>
        {
            var textureSlots = binding.Stage == "Vertex" ? vertexTextures : fragmentTextures;
            if (binding.ResourceType.Contains("texture", StringComparison.OrdinalIgnoreCase)
                && textureSlots.TryGetValue(binding.Slot, out var resourceName))
                return binding with { Name = resourceName };
            return binding;
        }).ToList();

        var d3dUniformBlocks = ReadD3dUniformBlocks(vertexBytecode, fragmentBytecode, bindings);
        var reflectedBlocks = GameAvatarShaderReflection.Read(reflectionPath);
        var uniformBlocks = new List<GameShaderUniformBlock>(reflectedBlocks.Count);
        foreach (var reflected in reflectedBlocks)
        {
            var compiled = d3dUniformBlocks.FirstOrDefault(block =>
                block.Stage.Equals(reflected.Stage, StringComparison.OrdinalIgnoreCase)
                && block.Register == reflected.Register);
            if (compiled is null)
                throw new InvalidDataException($"Game .ref uniform block {reflected.Stage}.{reflected.Name} is missing from the compiled Avatar stage.");
            foreach (var expected in reflected.Fields)
            {
                if (expected.Offset < 0 || expected.Offset + expected.Size > Math.Max(compiled.ByteSize, reflected.ByteSize))
                    throw new InvalidDataException($"Game .ref field {reflected.Stage}.{expected.Name} exceeds its compiled constant buffer.");
            }
            // SPIR-V strips the original member and resource names. Keep the
            // DXBC buffer identity for Helix binding, but restore the game's
            // semantic member names and offsets from the adjacent .ref file.
            uniformBlocks.Add(new GameShaderUniformBlock(
                compiled.Name,
                reflected.Stage,
                compiled.Register,
                Math.Max(compiled.ByteSize, reflected.ByteSize),
                reflected.Fields));
        }
        var program = new GameAvatarShaderProgram(shaderName, vertexStageSource, fragmentStageSource, vertexBytecode, fragmentBytecode, CreateHelixInputLayout(), uniformBlocks, bindings, shaderGroup, assetDirectory);
        // The direct UNORM viewport lacks the game's final display transfer.
        // Keep alpha, discard, and the second depth/coverage output intact.
        if ((shaderName, shaderGroup) is ("AvatarCham", "Opaque") or ("AvatarScrollAlphaTest", "AlphaTestOpaque")
            or ("AvatarChamGlitterAlphaAttrib", "Blended"))
            return program with { ViewportFragmentBytecode = CompileSdrOutput(program, fragmentPath) };
        if (shaderGroup == "BlendedDepth" && bindings.Any(b => b.Name == "u_scrollDiffuseTex"))
            return AdaptViewportRefraction(program, fragmentPath);
        return program;
    }

    private static GameAvatarShaderProgram AdaptViewportRefraction(GameAvatarShaderProgram program, string path)
    {
        var source = program.FragmentSource;
        var color = program.Bindings.FirstOrDefault(b => b.Stage == "Fragment" && b.Name == "u_opaqueColor");
        var depth = program.Bindings.FirstOrDefault(b => b.Stage == "Fragment" && b.Name == "u_opaqueDepth");
        if (color is null || depth is null) return program;

        // Projected UVs in the game address a bottom-up framebuffer. The
        // Helix viewport is top-down and clears conventional depth to 1.
        // Only adapt the two scene reads, never the material UVs or layered pass.
        foreach (var binding in new[] { color, depth })
        {
            var texture = Regex.Match(source, $@"Texture2D<float4>\s+(\w+)\s*:\s*register\(t{binding.Slot}\)");
            if (!texture.Success) return program;
            var sample = new Regex($@"\b({texture.Groups[1].Value}\.SampleLevel\(\w+,\s*)(\w+\.xy)(,\s*0\.0f\))"
                + (binding == depth ? @"\.x == 0\.0f" : ""));
            if (sample.Matches(source).Count != 1) return program;
            source = sample.Replace(source, "$1(float2(0, 1) + $2 * float2(1, -1))$3"
                + (binding == depth ? ".x == 1.0f" : ""));
        }
        return program with
        {
            ViewportFragmentBytecode = CompileHlsl(source, "ps_5_0", path),
            ViewportRefraction = (color.Slot, depth.Slot),
        };
    }

    private static byte[] CompileSdrOutput(GameAvatarShaderProgram program, string path)
    {
        var source = program.FragmentSource;
        var output = Regex.Match(source, @"struct SPIRV_Cross_Output\s*\{\s*float4 (?<color>\w+)\s*:\s*SV_Target0;\s*(?:float4 \w+\s*:\s*SV_Target1;\s*)?\};");
        var insertAt = source.LastIndexOf("return stage_output;", StringComparison.Ordinal);
        if (!output.Success || insertAt < 0) return program.FragmentBytecode;

        // Final RGB transfer from Tonemap_rec709_sRGB-13h, before dither.
        // Preserve the material's alpha, discard, lighting and dye calculations.
        var color = output.Groups["color"].Value;
        var transfer = $$"""
            float3 rgb = saturate(stage_output.{{color}}.rgb);
            stage_output.{{color}}.rgb = lerp(1.0546875 * pow(rgb, 0.41650390625) - 0.05499267578125,
                12.9140625 * rgb, step(rgb, 0.0031299591064453125));

            """;
        return CompileHlsl(source.Insert(insertAt, transfer), "ps_5_0", path);
    }

    private static string RenameStageBuffers(string source, string shaderName, string stage)
    {
        var safeShaderName = Regex.Replace(shaderName, "[^A-Za-z0-9_]", "_");
        var prefix = $"Sky_{safeShaderName}_{stage}";
        var suffix = 0;
        return Regex.Replace(source, @"(?m)^cbuffer\s+\w+\s*:\s*register\(b(\d+)\)", match =>
        {
            var slot = match.Groups[1].Value;
            return $"cbuffer {prefix}_b{slot}_{suffix++} : register(b{slot})";
        });
    }

    private static IReadOnlyList<GameShaderUniformBlock> ReadD3dUniformBlocks(
        byte[] vertexBytecode,
        byte[] fragmentBytecode,
        IReadOnlyList<GameShaderBinding> bindings)
    {
        var blocks = new List<GameShaderUniformBlock>();
        AddStage(vertexBytecode, "Vertex");
        AddStage(fragmentBytecode, "Fragment");
        return blocks;

        void AddStage(byte[] bytecode, string stage)
        {
            using var reflection = new ShaderReflection(bytecode);
            var description = reflection.Description;
            for (var i = 0; i < description.ConstantBuffers; i++)
            {
                var buffer = reflection.GetConstantBuffer(i);
                var bufferDescription = buffer.Description;
                var binding = bindings.FirstOrDefault(item => item.Stage.Equals(stage, StringComparison.OrdinalIgnoreCase)
                    && item.Name.Equals(bufferDescription.Name, StringComparison.OrdinalIgnoreCase)
                    && item.ResourceType.Equals("constant buffer", StringComparison.OrdinalIgnoreCase));
                if (binding is null) continue;

                var fields = new List<GameShaderUniformField>();
                for (var variableIndex = 0; variableIndex < bufferDescription.VariableCount; variableIndex++)
                {
                    var variable = buffer.GetVariable(variableIndex);
                    var variableDescription = variable.Description;
                    var typeDescription = variable.GetVariableType().Description;
                    var type = MapUniformType(typeDescription);
                    if (type == 0 || !variableDescription.Name.StartsWith("u_", StringComparison.Ordinal)) continue;
                    fields.Add(new GameShaderUniformField(
                        variableDescription.Name,
                        type,
                        Math.Max(1, typeDescription.ElementCount),
                        variableDescription.StartOffset,
                        variableDescription.Size));
                }

                blocks.Add(new GameShaderUniformBlock(bufferDescription.Name, stage, binding.Slot, bufferDescription.Size, fields));
            }
        }
    }

    private static int MapUniformType(ShaderTypeDescription description)
    {
        if (description.Class is ShaderVariableClass.MatrixRows or ShaderVariableClass.MatrixColumns)
            return description.RowCount == 4 && description.ColumnCount == 4 ? 0x23 : 0;
        if (description.Class is not (ShaderVariableClass.Scalar or ShaderVariableClass.Vector)) return 0;
        if (description.Type is ShaderVariableType.Int or ShaderVariableType.UInt or ShaderVariableType.Bool) return 9;
        if (description.Type != ShaderVariableType.Float) return 0;
        return description.ColumnCount switch { 1 => 1, 2 => 2, 3 => 3, 4 => 4, _ => 0 };
    }

    private static IReadOnlyList<GameShaderBinding> ReadBindings(byte[] vertexBytecode, byte[] fragmentBytecode)
    {
        var bindings = new List<GameShaderBinding>();
        AddBindings(vertexBytecode, ShaderStage.Vertex, "Vertex", bindings);
        AddBindings(fragmentBytecode, ShaderStage.Pixel, "Fragment", bindings);
        return bindings;
    }

    private static void AddBindings(byte[] bytecode, ShaderStage stage, string stageName, ICollection<GameShaderBinding> bindings)
    {
        var reflector = new ShaderReflector();
        reflector.Parse(bytecode, stage);
        foreach (var mapping in reflector.ConstantBufferMappings.Values)
        {
            var buffer = mapping.Description;
            bindings.Add(new GameShaderBinding(buffer.Name, stageName, mapping.Slot, "constant buffer", buffer.StructSize));
        }
        foreach (var mapping in reflector.TextureMappings.Values)
            bindings.Add(new GameShaderBinding(mapping.Description.Name, stageName, mapping.Slot, mapping.Description.Type.ToString()));
        foreach (var mapping in reflector.SamplerMappings.Values)
            bindings.Add(new GameShaderBinding(mapping.Name, stageName, mapping.Slot, "sampler"));
    }

    private static string AdaptVertexInputLayout(string source)
    {
        // SPIRV-Cross derives names from SPIR-V IDs, which can change without
        // changing the vertex signature of the game's 13h variants.
        var layout = Regex.Match(source,
            @"struct SPIRV_Cross_Input\s*\{\s*float4 (?<position>\w+) : TEXCOORD0;\s*" +
            @"float4 (?<color>\w+) : TEXCOORD1;\s*float3 (?<normal>\w+) : TEXCOORD2;\s*" +
            @"float4 (?<uv0>\w+) : TEXCOORD3;\s*float4 (?<uv1>\w+) : TEXCOORD4;\s*\};");
        if (!layout.Success)
            throw new InvalidDataException("Avatar vertex inputs differ from the known 13h Helix vertex layout.");

        var uv0 = layout.Groups["uv0"].Value;
        var uv1 = layout.Groups["uv1"].Value;
        var uv0Assignment = $"{uv0} = stage_input.{uv0};";
        var uv1Assignment = $"{uv1} = stage_input.{uv1};";
        if (!source.Contains(uv0Assignment, StringComparison.Ordinal)
            || !source.Contains(uv1Assignment, StringComparison.Ordinal))
            throw new InvalidDataException("Avatar vertex input assignments could not be adapted for Helix.");

        var inputs = $$"""
            struct SPIRV_Cross_Input
            {
                float4 {{layout.Groups["position"].Value}} : POSITION;
                float4 {{layout.Groups["color"].Value}} : COLOR0;
                float3 {{layout.Groups["normal"].Value}} : NORMAL;
                float3 packedUv0 : TANGENT;
                float3 packedUv1 : BINORMAL;
                float2 uvTail : TEXCOORD0;
            };
            """;
        return source.Remove(layout.Index, layout.Length).Insert(layout.Index, inputs)
            .Replace(uv0Assignment, $"{uv0} = float4(stage_input.packedUv0, stage_input.packedUv1.x);", StringComparison.Ordinal)
            .Replace(uv1Assignment, $"{uv1} = float4(stage_input.packedUv1.yz, stage_input.uvTail);", StringComparison.Ordinal);
    }

    private static SharpDX.Direct3D11.InputElement[] CreateHelixInputLayout() =>
    [
        // MeshGeometry3D's default buffer is split into streams: DefaultVertex
        // (POSITION/NORMAL/TANGENT/BINORMAL) is slot 0, texture coordinates are
        // slot 1, and colors are slot 2. Keep explicit offsets because the Sky
        // shader reuses tangent/binormal components as packed UV sets.
        new("POSITION", 0, SharpDX.DXGI.Format.R32G32B32A32_Float, 0, 0),
        new("COLOR", 0, SharpDX.DXGI.Format.R32G32B32A32_Float, 0, 2),
        new("NORMAL", 0, SharpDX.DXGI.Format.R32G32B32_Float, 16, 0),
        new("TANGENT", 0, SharpDX.DXGI.Format.R32G32B32_Float, 28, 0),
        new("BINORMAL", 0, SharpDX.DXGI.Format.R32G32B32_Float, 40, 0),
        new("TEXCOORD", 0, SharpDX.DXGI.Format.R32G32_Float, 0, 1),
    ];

    internal static byte[] CompileHlsl(string source, string profile, string sourceName)
    {
        using var result = ShaderBytecode.Compile(
            source,
            "main",
            profile,
            ShaderFlags.OptimizationLevel3,
            EffectFlags.None,
            sourceName);
        return result.Bytecode.Data;
    }

    private static string FindShaderDirectory(string meshPath, string shaderName)
    {
        var cursor = Path.GetDirectoryName(Path.GetFullPath(meshPath));
        string? assetsRoot = null;
        while (!string.IsNullOrEmpty(cursor))
        {
            if (Path.GetFileName(cursor).Equals("assets", StringComparison.OrdinalIgnoreCase))
            {
                assetsRoot = cursor;
                break;
            }
            cursor = Path.GetDirectoryName(cursor);
        }

        if (assetsRoot is null)
            throw new DirectoryNotFoundException("The selected mesh is not inside a Sky assets package.");

        var relativeMeshPath = Path.GetRelativePath(assetsRoot, Path.GetFullPath(meshPath));
        var packageName = relativeMeshPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        var packages = new[] { packageName, "initial" }
            .Concat(Directory.EnumerateDirectories(assetsRoot).Select(path => Path.GetFileName(path)).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var package in packages)
        {
            if (string.IsNullOrWhiteSpace(package)) continue;
            var directory = Path.Combine(assetsRoot, package, "Data", "Shaders", "Bin");
            if (File.Exists(Path.Combine(directory, $"{shaderName}-13h.win.vs.spv"))
                && File.Exists(Path.Combine(directory, $"{shaderName}-13h.win.fs.spv")))
                return directory;
        }

        throw new FileNotFoundException($"Could not find the game's 13h Windows shader '{shaderName}' under '{assetsRoot}'.");
    }
}
