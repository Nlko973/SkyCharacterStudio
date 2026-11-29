using System.Numerics;

namespace SkyCharacterStudio;

/// <summary>Derives the mesh projection and fullscreen view rays from one camera.</summary>
internal sealed class GameAvatarFrameCamera
{
    public int Width { get; }
    public int Height { get; }
    public Vector4 Viewport { get; }
    public IReadOnlyDictionary<string, Vector4> FrameValues { get; }
    public IReadOnlyDictionary<string, Matrix4x4> Matrices { get; }

    public static double VerticalFieldOfViewDegrees(double horizontalDegrees, double aspectRatio) =>
        2 * Math.Atan(Math.Tan(horizontalDegrees * Math.PI / 360) / aspectRatio) * 180 / Math.PI;

    public GameAvatarFrameCamera(Vector3 eye, Vector3 target, Vector3 up,
        float verticalFieldOfView, float near, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
        Viewport = new Vector4(width, height, 1f / width, 1f / height);
        var view = Matrix4x4.CreateLookAt(eye, target, up);
        var projection = GameAvatarLayeredFrame.CreateProjection(verticalFieldOfView, (float)width / height, near);
        var viewProjection = view * projection;
        if (!Matrix4x4.Invert(view, out var camera) || !Matrix4x4.Invert(viewProjection, out var inverseViewProjection)
            || !float.IsFinite(inverseViewProjection.M11))
            throw new ArgumentException("Invalid Avatar camera basis or projection.");

        // On the view plane at depth one, the inverse projection directly
        // determines the horizontal and vertical ray extents.
        var x = 1f / projection.M11;
        var y = 1f / projection.M22;
        FrameValues = new Dictionary<string, Vector4>(StringComparer.Ordinal)
        {
            ["u_eyePos"] = new Vector4(eye, 0),
            ["u_zNear"] = new Vector4(near),
            ["u_texSizeFull"] = Viewport,
            ["u_texSizeHalf"] = new Vector4(width * 0.5f, height * 0.5f, 2f / width, 2f / height),
            ["u_projPlaneOrigin"] = new Vector4(Vector3.TransformNormal(new Vector3(-x, y, -1), camera), 0),
            ["u_projPlaneU"] = new Vector4(Vector3.TransformNormal(new Vector3(2 * x, 0, 0), camera), 0),
            ["u_projPlaneV"] = new Vector4(Vector3.TransformNormal(new Vector3(0, -2 * y, 0), camera), 0),
        };
        Matrices = new Dictionary<string, Matrix4x4>(StringComparer.Ordinal)
        {
            ["u_view"] = view,
            ["u_proj"] = projection,
            ["u_viewProj"] = viewProjection,
            ["u_viewProjInv"] = inverseViewProjection,
            ["u_camMat"] = camera,
        };
    }

    public void ApplyToFrame(GameShaderUniformBlock layout, byte[] frameData)
    {
        var fields = layout.Fields
            .Where(field => FrameValues.ContainsKey(field.Name) || Matrices.ContainsKey(field.Name)).ToArray();
        if (fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != FrameValues.Count + Matrices.Count)
            throw new System.IO.InvalidDataException("The reflected layout is missing an Avatar camera field.");
        GameAvatarUniformBuffers.Write(layout with { Fields = fields }, frameData, FrameValues, Matrices);
    }

    public GameAvatarMeshInputs ApplyToMesh(GameAvatarMeshInputs inputs)
    {
        var values = new Dictionary<string, Vector4>(inputs.Values, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in FrameValues) values[name] = value;
        values["u_viewportSize"] = Viewport;
        var matrices = new Dictionary<string, Matrix4x4>(inputs.Matrices, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, matrix) in Matrices) matrices[name] = matrix;
        return inputs with { Values = values, Matrices = matrices };
    }
}
