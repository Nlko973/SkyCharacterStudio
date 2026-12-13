using System.Numerics;
using SkyModel.Core.Models;

namespace SkyCharacterStudio;

internal static class GameAvatarPropAttachment
{
    public const string BackBone = "M_WingBRoot";

    private static readonly Matrix4x4 BackOrientation = new(
        0, -1, 0, 0,
        -1, 0, 0, 0,
        0, 0, -1, 0,
        0, 0, 0, 1);
    private static readonly Matrix4x4 PreviewBasis = Matrix4x4.CreateScale(-1, 1, -1);

    public static Matrix4x4 CreateBackLocal(IEnumerable<WardrobeEntry> equipped)
    {
        var offset = Vector3.Zero;
        var rotation = Vector3.Zero;
        var scale = 1f;
        foreach (var item in equipped)
        {
            var definition = item.Definition;
            offset += ReadVector(definition.PropOffset);
            rotation += ReadVector(definition.PropRotation);
            if (definition.PropScale is { Length: > 0 } values)
                scale *= values[0];
        }

        var radians = rotation * (MathF.PI / 180);
        return Matrix4x4.CreateScale(scale) * BackOrientation
            * Matrix4x4.CreateRotationX(radians.X) * Matrix4x4.CreateRotationY(radians.Y) * Matrix4x4.CreateRotationZ(radians.Z)
            * Matrix4x4.CreateTranslation(offset);
    }

    public static Matrix4x4? GetBindBackBone(MeshData? body) => SkyMeshPose.GetBindBone(body, BackBone);

    public static Matrix4x4 ToPreview(Matrix4x4 local, Matrix4x4 boneWorld) =>
        PreviewBasis * local * boneWorld * PreviewBasis;

    private static Vector3 ReadVector(float[]? values) =>
        values is { Length: >= 3 } ? new Vector3(values[0], values[1], values[2]) : Vector3.Zero;
}
