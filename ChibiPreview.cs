using System.Numerics;
using System.Windows.Media.Media3D;
using SkyModel.Core.Models;

namespace SkyCharacterStudio;

/// <summary>Apply a single size profile after assembling the rig and its attachments.</summary>
internal sealed class ChibiPreview
{
    // NpcDefs.test_chibi. The height-to-rig mapping is a preview approximation.
    private const double Scale = 0.8;
    private const double Height = -2;
    private const string Neck = "M_neckTop";
    private readonly double _neckHeight;
    private readonly double _heightRatio;
    private readonly ScaleTransform3D _body;
    private readonly Transform3DGroup _head = new();
    private readonly TranslateTransform3D _headAnchor = new();

    public ChibiPreview(MeshData? body)
    {
        _neckHeight = SkyMeshPose.GetBindBone(body, Neck)?.Translation.Y ?? 0;
        _heightRatio = _neckHeight > -Height ? 1 + Height / _neckHeight : 1;
        _body = new ScaleTransform3D(Scale, Scale * _heightRatio, Scale);
        // Keep head proportions. The head and torso meet at the same point
        // in both the bind pose and each animated pose.
        _headAnchor.OffsetY = _neckHeight * (_heightRatio - 1);
        _head.Children.Add(_headAnchor);
        _head.Children.Add(new ScaleTransform3D(Scale, Scale, Scale));
    }

    public void UpdatePose(IReadOnlyDictionary<string, int> indices, Matrix4x4[] world)
    {
        var y = indices.TryGetValue(Neck, out var index) ? world[index].Translation.Y : _neckHeight;
        _headAnchor.OffsetY = y * (_heightRatio - 1);
    }

    public Transform3D Apply(Transform3D attachment, string type)
    {
        var head = type is "mask" or "hair" or "hat" or "horn" or "face" or "glasses";
        var result = new Transform3DGroup();
        result.Children.Add(attachment);
        result.Children.Add(head ? _head : _body);
        return result;
    }
}
