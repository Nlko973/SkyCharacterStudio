using System.Numerics;
using System.Windows.Media.Media3D;
using SkyModel.Core.Models;

namespace SkyCharacterStudio;

internal static class SkyMeshPose
{
    public static Matrix4x4? GetBindBone(MeshData? mesh, string name)
    {
        var bone = mesh?.EmbeddedSkeleton?.FirstOrDefault(bone => bone.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (bone?.InverseBindMatrix is not { Length: >= 16 } m) return null;
        var inverseBind = new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7],
            m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
        return Matrix4x4.Invert(inverseBind, out var bind) ? bind : null;
    }

    public static Matrix4x4[] BuildWorld(IReadOnlyList<SkyBone> bones, SkyPose[] frame)
    {
        var world = new Matrix4x4[bones.Count];
        var worldReady = new bool[bones.Count];
        var worldActive = new bool[bones.Count];
        Matrix4x4 GetWorld(int index)
        {
            if (worldReady[index]) return world[index];
            if (worldActive[index]) return Matrix4x4.Identity;
            worldActive[index] = true;
            var localPose = frame[index];
            var local = Matrix4x4.CreateScale(localPose.Scale)
                * Matrix4x4.CreateFromQuaternion(localPose.Rotation)
                * Matrix4x4.CreateTranslation(localPose.Translation);
            var parent = bones[index].ParentIndex;
            world[index] = parent >= 0 && parent < bones.Count ? local * GetWorld(parent) : local;
            worldActive[index] = false;
            worldReady[index] = true;
            return world[index];
        }
        for (var i = 0; i < bones.Count; i++) _ = GetWorld(i);
        return world;
    }

    public static Point3DCollection SkinPositions(MeshData data,
        IReadOnlyDictionary<string, int> nameToIndex, IReadOnlyList<Matrix4x4> world)
    {
        var skeleton = data.EmbeddedSkeleton!;
        var skin = new Matrix4x4[skeleton.Count];
        var mapped = new bool[skeleton.Count];
        for (var i = 0; i < skeleton.Count; i++)
        {
            if (!nameToIndex.TryGetValue(skeleton[i].Name, out var animationBone)) continue;
            var m = skeleton[i].InverseBindMatrix;
            if (m.Length < 16) continue;
            var inverseBind = new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7],
                m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
            skin[i] = inverseBind * world[animationBone];
            mapped[i] = true;
        }

        var positions = new Point3DCollection(data.Vertices.Count);
        for (var vertex = 0; vertex < data.Vertices.Count; vertex++)
        {
            var source = data.Vertices[vertex];
            var original = new Vector3(source.X, source.Y, source.Z);
            var result = Vector3.Zero;
            var totalWeight = 0f;
            foreach (var influence in data.BoneWeights[vertex])
            {
                if ((uint)influence.BoneIndex >= (uint)skin.Length || !mapped[influence.BoneIndex]) continue;
                result += Vector3.Transform(original, skin[influence.BoneIndex]) * influence.Weight;
                totalWeight += influence.Weight;
            }
            if (totalWeight > 1e-5f) result /= totalWeight;
            else result = original;
            positions.Add(new Point3D(-result.X, result.Y, -result.Z));
        }
        return positions;
    }
}
