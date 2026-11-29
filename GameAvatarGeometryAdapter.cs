using System.Numerics;
using HelixToolkit;
using HelixToolkit.Maths;
using HelixToolkit.SharpDX;
using SkyModel.Core.Models;
using WpfPoint3DCollection = System.Windows.Media.Media3D.Point3DCollection;
using WpfTransform3D = System.Windows.Media.Media3D.Transform3D;

namespace SkyCharacterStudio;

/// <summary>
/// Packs the fields consumed by Avatar-13h into Helix's default mesh streams.
/// The game vertex shader reads tangent/binormal only as packed varying inputs,
/// so those streams can carry the four half2 UV sets without changing its math.
/// </summary>
internal static class GameAvatarGeometryAdapter
{
    // Sky scales the animated root basis by this factor before updating the rig.
    public const float MeshToWorldScale = 0.07f;
    public static readonly Matrix4x4 NativeModelMatrix = Matrix4x4.CreateScale(MeshToWorldScale);

    public static MeshGeometry3D Create(
        MeshData data,
        WpfTransform3D? itemTransform = null,
        WpfPoint3DCollection? posedPositions = null)
    {
        var count = data.Vertices.Count;
        var geometry = new MeshGeometry3D
        {
            Positions = new Vector3Collection(count),
            Normals = new Vector3Collection(count),
            Tangents = new Vector3Collection(count),
            BiTangents = new Vector3Collection(count),
            TextureCoordinates = new Vector2Collection(count),
            Colors = new Color4Collection(count),
            TriangleIndices = new IntCollection(data.Indices.Count * 3),
            PreDefinedVertexCount = count,
        };

        for (var i = 0; i < count; i++)
        {
            geometry.Positions.Add(default);
            geometry.Normals.Add(default);
        }

        foreach (var (a, b, c) in data.Indices)
        {
            if (a < 0 || b < 0 || c < 0 || a >= count || b >= count || c >= count) continue;
            geometry.TriangleIndices.Add(a);
            geometry.TriangleIndices.Add(b);
            geometry.TriangleIndices.Add(c);
        }

        for (var i = 0; i < count; i++)
        {
            var uv0 = At(data.Uv0, i);
            var uv1 = At(data.Uv1, i);
            var uv2 = At(data.Uv2, i);
            var uv3 = At(data.Uv3, i);
            geometry.Tangents.Add(new Vector3(uv0.U, uv0.V, uv1.U));
            geometry.BiTangents.Add(new Vector3(uv1.V, uv2.U, uv2.V));
            geometry.TextureCoordinates.Add(new Vector2(uv3.U, uv3.V));

            // Avatar-13h consumes COLOR0. TgcMeshReader preserves the four
            // bytes that follow each position, which are the packed per-vertex
            // attribute stream. D3D's normalized color input expects 0..1.
            if (data.PackedVertexAttrs.Count > i)
            {
                var packed = data.PackedVertexAttrs[i];
                geometry.Colors.Add(new Color4(packed.B0 / 255f, packed.B1 / 255f, packed.B2 / 255f, packed.B3 / 255f));
            }
            else
            {
                geometry.Colors.Add(new Color4(1, 1, 1, 1));
            }
        }

        UpdatePose(geometry, data, itemTransform, posedPositions);
        return geometry;
    }

    public static void UpdatePose(MeshGeometry3D geometry, MeshData data, WpfTransform3D? itemTransform,
        WpfPoint3DCollection? posedPositions)
    {
        var positions = geometry.Positions!;
        var normals = geometry.Normals!;
        var usePose = posedPositions?.Count == positions.Count;
        for (var i = 0; i < positions.Count; i++)
        {
            var (x, y, z) = data.Vertices[i];
            var position = usePose ? posedPositions![i] : new System.Windows.Media.Media3D.Point3D(-x, y, -z);
            if (itemTransform is not null) position = itemTransform.Transform(position);
            positions[i] = new Vector3((float)position.X, (float)position.Y, (float)position.Z);
            normals[i] = default;
        }

        var indices = geometry.TriangleIndices!;
        for (var i = 0; i + 2 < indices.Count; i += 3)
        {
            var a = indices[i];
            var b = indices[i + 1];
            var c = indices[i + 2];
            var normal = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            normals[a] += normal;
            normals[b] += normal;
            normals[c] += normal;
        }
        for (var i = 0; i < normals.Count; i++)
            if (normals[i].LengthSquared() > 1e-12f) normals[i] = Vector3.Normalize(normals[i]);
        if (!usePose && (data.EmbeddedSkeleton is not { Count: > 0 } || data.BoneWeights.Count != positions.Count)
            && data.AuthoredNormals.Count == positions.Count)
        {
            ApplyAuthoredNormals(geometry, data, itemTransform);
        }

        geometry.UpdateBounds();
        geometry.UpdateVertices();
    }

    private static void ApplyAuthoredNormals(MeshGeometry3D geometry, MeshData data, WpfTransform3D? itemTransform)
    {
        var basis = itemTransform?.Value ?? System.Windows.Media.Media3D.Matrix3D.Identity;
        if (!Matrix4x4.Invert(new Matrix4x4(
            (float)basis.M11, (float)basis.M12, (float)basis.M13, 0,
            (float)basis.M21, (float)basis.M22, (float)basis.M23, 0,
            (float)basis.M31, (float)basis.M32, (float)basis.M33, 0,
            0, 0, 0, 1), out var inverse)) return;
        var normalTransform = Matrix4x4.Transpose(inverse);
        for (var i = 0; i < data.AuthoredNormals.Count; i++)
        {
            var source = data.AuthoredNormals[i];
            var normal = Vector3.TransformNormal(new Vector3(-source.X, source.Y, -source.Z), normalTransform);
            if (normal.LengthSquared() > 1e-12f)
                geometry.Normals![i] = Vector3.Normalize(normal);
        }
    }

    private static (float U, float V) At(IReadOnlyList<(float U, float V)> values, int index) =>
        values.Count > index ? values[index] : (0, 0);
}
