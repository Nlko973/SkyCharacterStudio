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

    public static Matrix4x4? GetBindBackBone(MeshData? body)
    {
        var bone = body?.EmbeddedSkeleton?.FirstOrDefault(bone => bone.Name.Equals(BackBone, StringComparison.OrdinalIgnoreCase));
        if (bone?.InverseBindMatrix is not { Length: >= 16 } m) return null;
        var inverseBind = new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7],
            m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
        return Matrix4x4.Invert(inverseBind, out var bind) ? bind : null;
    }

    public static Matrix4x4 ToPreview(Matrix4x4 local, Matrix4x4 boneWorld) =>
        PreviewBasis * local * boneWorld * PreviewBasis;

    private static Vector3 ReadVector(float[]? values) =>
        values is { Length: >= 3 } ? new Vector3(values[0], values[1], values[2]) : Vector3.Zero;
}
