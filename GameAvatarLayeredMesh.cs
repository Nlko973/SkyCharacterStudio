using System.Numerics;
using System.Runtime.InteropServices;
using HelixToolkit.SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Buffer = SharpDX.Direct3D11.Buffer;
using Device = SharpDX.Direct3D11.Device;
using PixelShader = SharpDX.Direct3D11.PixelShader;
using VertexShader = SharpDX.Direct3D11.VertexShader;

namespace SkyCharacterStudio;

/// <summary>Draws an Avatar mesh into the targets and depth/blend state selected by the frame.</summary>
internal sealed class GameAvatarLayeredMesh : IDisposable
{
    private readonly GameAvatarShaderProgram _program;
    private readonly List<IDisposable> _resources = [];
    private readonly InputLayout _layout;
    private readonly VertexShader _vertex;
    private readonly PixelShader _fragment;
    private readonly RasterizerState? _passRasterizer;
    private readonly VertexBufferBinding[] _streams;
    private readonly AvatarVertex[] _vertices;
    private readonly Buffer _indices;
    private readonly int _indexCount;
    private readonly (GameShaderUniformBlock Layout, byte[] Data, Buffer Buffer)[] _constants;

    public string ShaderGroup => _program.ShaderGroup;

    public GameAvatarLayeredMesh(Device device, GameAvatarShaderProgram program, MeshGeometry3D geometry)
    {
        if (program.ShaderGroup is not ("Opaque" or "AlphaTestOpaque" or "Blended" or "BlendedDepth"))
            throw new NotSupportedException($"The layered frame has no pass for {program.ShaderGroup}.");
        _program = program;
        if (geometry.Positions is not { Count: > 0 } positions || geometry.Indices is not { Count: > 0 } indices
            || geometry.Normals is not { } normals || geometry.Tangents is not { } tangents
            || geometry.BiTangents is not { } bitangents || geometry.TextureCoordinates is not { } texcoords
            || geometry.Colors is not { } colors || normals.Count != positions.Count
            || tangents.Count != positions.Count || bitangents.Count != positions.Count
            || texcoords.Count != positions.Count || colors.Count != positions.Count)
            throw new ArgumentException("Avatar mesh is missing vertex data or indices.", nameof(geometry));
        _indexCount = indices.Count;

        _vertices = new AvatarVertex[positions.Count];
        var vertexColors = new Vector4[positions.Count];
        for (var i = 0; i < positions.Count; i++)
        {
            _vertices[i] = new AvatarVertex(new Vector4(positions[i], 1), normals[i], tangents[i], bitangents[i]);
            var color = colors[i];
            vertexColors[i] = new Vector4(color.Red, color.Green, color.Blue, color.Alpha);
        }

        try
        {
            _layout = Own(new InputLayout(device, program.VertexBytecode, program.VertexInputElements));
            _vertex = Own(new VertexShader(device, program.VertexBytecode));
            _fragment = Own(new PixelShader(device, program.FragmentBytecode));
            if (program.ShaderGroup is "AlphaTestOpaque" or "BlendedDepth")
            {
                var rasterizer = RasterizerStateDescription.Default();
                rasterizer.CullMode = program.ShaderGroup == "AlphaTestOpaque" ? CullMode.None : CullMode.Back;
                _passRasterizer = Own(new RasterizerState(device, rasterizer));
            }
            _streams =
            [
                new(Own(Buffer.Create(device, BindFlags.VertexBuffer, _vertices)), Marshal.SizeOf<AvatarVertex>(), 0),
                new(Own(Buffer.Create(device, BindFlags.VertexBuffer, texcoords.ToArray())), 8, 0),
                new(Own(Buffer.Create(device, BindFlags.VertexBuffer, vertexColors)), 16, 0),
            ];
            _indices = Own(Buffer.Create(device, BindFlags.IndexBuffer, indices.ToArray()));
            _constants = GameAvatarUniformBuffers.Create(program).Select((data, index) =>
                (program.UniformBlocks[index], data.Data, Own(Buffer.Create(device, BindFlags.ConstantBuffer, data.Data)))).ToArray();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // Pose updates change only position and normal. The same stream also
    // holds two packed UV fields, which must survive every update.
    public void UpdatePose(DeviceContext context, IReadOnlyList<Vector3> positions, IReadOnlyList<Vector3> normals)
    {
        if (positions.Count != _vertices.Length || normals.Count != _vertices.Length)
            throw new ArgumentException("The pose vertex count differs from the uploaded Avatar mesh.");
        for (var i = 0; i < _vertices.Length; i++)
            _vertices[i] = _vertices[i] with { Position = new Vector4(positions[i], 1), Normal = normals[i] };
        context.UpdateSubresource(_vertices, _streams[0].Buffer);
    }

    public void Draw(DeviceContext context, GameAvatarMeshInputs inputs) => DrawCore(context, inputs, null, null);

    public void DrawBlendedDepth(DeviceContext context, GameAvatarMeshInputs inputs,
        ShaderResourceView opaqueColor, ShaderResourceView opaqueDepth)
    {
        try
        {
            DrawCore(context, inputs, opaqueColor, opaqueDepth);
        }
        finally
        {
            foreach (var binding in _program.Bindings.Where(binding => binding.Name is "u_opaqueColor" or "u_opaqueDepth"))
            {
                if (binding.Stage == "Vertex") context.VertexShader.SetShaderResource(binding.Slot, null);
                else context.PixelShader.SetShaderResource(binding.Slot, null);
            }
        }
    }

    private void DrawCore(DeviceContext context, GameAvatarMeshInputs inputs,
        ShaderResourceView? opaqueColor, ShaderResourceView? opaqueDepth)
    {
        foreach (var (layout, data, buffer) in _constants)
        {
            Array.Clear(data);
            GameAvatarUniformBuffers.Write(layout, data, inputs.Values, inputs.Matrices);
            context.UpdateSubresource(data, buffer);
            if (layout.Stage == "Vertex") context.VertexShader.SetConstantBuffer(layout.Register, buffer);
            else context.PixelShader.SetConstantBuffer(layout.Register, buffer);
        }

        context.Rasterizer.State = _passRasterizer ?? inputs.Rasterizer;
        context.InputAssembler.InputLayout = _layout;
        context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
        context.InputAssembler.SetVertexBuffers(0, _streams);
        context.InputAssembler.SetIndexBuffer(_indices, Format.R32_UInt, 0);
        context.VertexShader.Set(_vertex);
        context.PixelShader.Set(_fragment);
        foreach (var binding in _program.Bindings)
        {
            var vertex = binding.Stage == "Vertex";
            if (binding.ResourceType.Equals("sampler", StringComparison.OrdinalIgnoreCase))
            {
                var sampler = inputs.Samplers[(vertex, binding.Slot)];
                if (vertex) context.VertexShader.SetSampler(binding.Slot, sampler);
                else context.PixelShader.SetSampler(binding.Slot, sampler);
            }
            else if (binding.ResourceType.Contains("texture", StringComparison.OrdinalIgnoreCase))
            {
                var texture = binding.Name switch
                {
                    "u_opaqueColor" when opaqueColor is not null => opaqueColor,
                    "u_opaqueDepth" when opaqueDepth is not null => opaqueDepth,
                    _ => inputs.Textures[(vertex, binding.Slot)],
                };
                if (vertex) context.VertexShader.SetShaderResource(binding.Slot, texture);
                else context.PixelShader.SetShaderResource(binding.Slot, texture);
            }
        }
        context.DrawIndexed(_indexCount, 0, 0);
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

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly record struct AvatarVertex(Vector4 Position, Vector3 Normal, Vector3 Tangent, Vector3 BiTangent);
}

internal sealed record GameAvatarMeshInputs(
    IReadOnlyDictionary<string, Vector4> Values,
    IReadOnlyDictionary<string, Matrix4x4> Matrices,
    IReadOnlyDictionary<(bool Vertex, int Slot), ShaderResourceView?> Textures,
    IReadOnlyDictionary<(bool Vertex, int Slot), SamplerState> Samplers,
    RasterizerState Rasterizer)
{
    public GameAvatarTransparencyBounds? TransparencyBounds { get; init; }
    public Matrix4x4? AvatarHipWorld { get; init; }

    public GameAvatarTransparencyBounds? GetTransparencyBounds() => TransparencyBounds
        ?? (AvatarHipWorld is { } hip ? GameAvatarTransparencyBounds.FromAvatarHip(hip) : null);
}
