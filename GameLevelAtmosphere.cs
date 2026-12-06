using System.IO;
using System.Numerics;
using System.Text;

namespace SkyCharacterStudio;

/// <summary>Reads authored atmosphere and lighting inputs from a level's TGCL object file.</summary>
internal static class GameLevelAtmosphere
{
    private static readonly string[] TintNames = ["tintTop", "tintMidTop", "tintMidMid", "tintMidBot", "tintBot"];
    private static readonly HashSet<string> ScalarNames = new(StringComparer.Ordinal)
    {
        "sunAngleXZ", "sunAngleY", "sunInt", "atmosphereDensity", "fogDensity", "fogHeight", "drawDistance", "exposure",
    };

    public static GameLevelAmbience ReadDefault(string path) => Read(path, null);

    public static GameLevelAmbience ReadVolume(string path, string objectName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        return Read(path, objectName);
    }

    private static GameLevelAmbience Read(string path, string? volumeName)
    {
        var volumeNameBytes = volumeName is null ? null : Encoding.UTF8.GetBytes(volumeName);
        var data = File.ReadAllBytes(path);
        using var stream = new MemoryStream(data, writable: false);
        using var reader = new BinaryReader(stream);
        if (data.Length < 44 || !data.AsSpan(0, 4).SequenceEqual("TGCL"u8))
            throw new InvalidDataException("Expected a TGCL level object file.");
        stream.Position = 4;
        if (reader.ReadInt32() != 1)
            throw new InvalidDataException("Unsupported TGCL version.");

        var typeCount = reader.ReadInt32();
        var fieldCount = reader.ReadInt32();
        var objectCount = reader.ReadInt32();
        reader.ReadInt32(); // Reference count is not needed for sequential reading.
        var typesOffset = reader.ReadInt32();
        var fieldsOffset = reader.ReadInt32();
        var stringsOffset = reader.ReadInt32();
        var objectsOffset = reader.ReadInt32();
        var fileSize = reader.ReadInt32();
        if (fileSize != data.Length || typesOffset < 44 || stringsOffset > objectsOffset || objectsOffset > fileSize
            || typeCount < 0 || fieldsOffset < typesOffset || typeCount > (fieldsOffset - typesOffset) / 12
            || fieldCount < 0 || stringsOffset < fieldsOffset || fieldCount > (stringsOffset - fieldsOffset) / 16
            || objectCount < 0 || objectCount > (fileSize - objectsOffset) / 5)
            throw new InvalidDataException("Invalid TGCL table bounds.");

        var types = new ObjectType[typeCount];
        stream.Position = typesOffset;
        for (var i = 0; i < types.Length; i++)
        {
            var name = ReadPoolName(reader.ReadInt32());
            var first = reader.ReadInt32();
            var count = reader.ReadInt32();
            if (first < 0 || first > fieldCount || count < 0 || count > fieldCount - first)
                throw new InvalidDataException("Invalid TGCL type field range.");
            types[i] = new ObjectType(name, first, count);
        }

        var fields = new Field[fieldCount];
        stream.Position = fieldsOffset;
        for (var i = 0; i < fields.Length; i++)
        {
            var kind = reader.ReadInt32();
            var name = ReadPoolName(reader.ReadInt32());
            var size = reader.ReadInt32();
            var elementType = reader.ReadUInt32();
            fields[i] = new Field(kind, name, size, elementType);
        }

        stream.Position = objectsOffset;
        for (var i = 0; i < objectCount; i++)
        {
            var type = GetType(reader.ReadUInt32());
            var nameStart = (int)stream.Position;
            SkipName();
            var isRequestedAmbience = volumeNameBytes is null
                ? type.Name == "SetEnvDefault"
                : type.Name == "EnvNode" && data.AsSpan(nameStart, (int)stream.Position - nameStart - 1).SequenceEqual(volumeNameBytes);
            var vectors = isRequestedAmbience ? new Dictionary<string, Vector3>(StringComparer.Ordinal) : null;
            var scalars = isRequestedAmbience ? new Dictionary<string, float>(StringComparer.Ordinal) : null;
            var enabled = true;
            foreach (var field in fields.AsSpan(type.First, type.Count))
            {
                var start = stream.Position;
                SkipField(field, 0);
                if (vectors is null || scalars is null || field.Kind != 0) continue;
                if (field.Name == "enabled" && field.Size > 0) enabled = data[(int)start] != 0;
                var offset = (int)start;
                if (ScalarNames.Contains(field.Name) && field.Size == 4)
                    scalars[field.Name] = BitConverter.ToSingle(data, offset);
                else if ((field.Name == "sunColor" || Array.IndexOf(TintNames, field.Name) >= 0)
                    && field.Size >= 12 && field.Size % 4 == 0)
                    vectors[field.Name] = new Vector3(BitConverter.ToSingle(data, offset),
                        BitConverter.ToSingle(data, offset + 4), BitConverter.ToSingle(data, offset + 8));
            }
            if (vectors is null || scalars is null || !enabled) continue;
            if (TintNames.Any(name => !vectors.ContainsKey(name)))
                throw new InvalidDataException($"{type.Name} is missing an atmospheric tint.");
            return new GameLevelAmbience(TintNames.Select(name => vectors[name]).ToArray(), vectors, scalars);
        }
        throw new InvalidDataException(volumeName is null
            ? "The level has no enabled SetEnvDefault object."
            : $"The level has no enabled EnvNode named {volumeName}.");

        ObjectType GetType(uint index) => index < types.Length ? types[index]
            : throw new InvalidDataException("Invalid TGCL object type index.");

        string ReadPoolName(int relative)
        {
            if (relative < 0 || relative >= objectsOffset - stringsOffset)
                throw new InvalidDataException("Invalid TGCL string offset.");
            var start = stringsOffset + relative;
            var end = Array.IndexOf(data, (byte)0, start, objectsOffset - start);
            if (end < 0) throw new InvalidDataException("Unterminated TGCL schema name.");
            return Encoding.UTF8.GetString(data, start, end - start);
        }

        void SkipName()
        {
            var end = Array.IndexOf(data, (byte)0, (int)stream.Position);
            if (end < 0) throw new InvalidDataException("Unterminated TGCL object string.");
            stream.Position = end + 1L;
        }

        void SkipBytes(long count)
        {
            if (count < 0 || count > stream.Length - stream.Position)
                throw new InvalidDataException("Invalid TGCL field length.");
            stream.Position += count;
        }

        void SkipField(Field field, int depth)
        {
            switch (field.Kind)
            {
                case 0: SkipBytes(field.Size); return;
                case 1: SkipName(); return;
                case 2: SkipBytes(4); return;
                case 3:
                    var count = reader.ReadUInt32();
                    if (field.ElementType == uint.MaxValue)
                    {
                        SkipBytes(4L * count);
                        return;
                    }
                    var element = GetType(field.ElementType);
                    if (element.Count == 0) return;
                    if (depth >= 8 || count > fileSize)
                        throw new InvalidDataException("Invalid TGCL struct array.");
                    for (var i = 0u; i < count; i++)
                        foreach (var child in fields.AsSpan(element.First, element.Count))
                            SkipField(child, depth + 1);
                    return;
                default:
                    throw new InvalidDataException($"Unsupported TGCL field kind {field.Kind}.");
            }
        }
    }

    private readonly record struct ObjectType(string Name, int First, int Count);
    private readonly record struct Field(int Kind, string Name, int Size, uint ElementType);
}

internal sealed class GameLevelAmbience(
    Vector3[] tints, IReadOnlyDictionary<string, Vector3> vectors, IReadOnlyDictionary<string, float> scalars)
{
    // The game initializes the atmosphere sphere tangent to the world origin.
    private static readonly Vector4 EarthPositionAndRadius = new(0, -640_000, 0, 640_000);

    public ReadOnlySpan<Vector3> Tints => tints;
    public float Exposure => Scalar("exposure");

    public void ApplyToFrame(GameShaderUniformBlock layout, byte[] frameData)
    {
        var values = CreateShaderValues();
        var fields = layout.Fields.Where(field => values.ContainsKey(field.Name)).ToArray();
        if (fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != values.Count)
            throw new InvalidDataException("The reflected frame layout is missing an ambience field.");
        GameAvatarUniformBuffers.Write(layout with { Fields = fields }, frameData, values);
    }

    public IReadOnlyDictionary<string, Vector4> CreateShaderValues()
    {
        var azimuth = Scalar("sunAngleXZ") * MathF.PI / 180;
        var elevation = Scalar("sunAngleY") * MathF.PI / 180;
        var horizontal = MathF.Cos(elevation);
        var sunDirection = new Vector3(MathF.Sin(azimuth) * horizontal, MathF.Sin(elevation),
            MathF.Cos(azimuth) * horizontal);
        if (!vectors.TryGetValue("sunColor", out var color)
            || !float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z))
            throw new InvalidDataException("The ambience has no valid sunColor.");
        var sunColor = new Vector4(color * Scalar("sunInt"), 0);
        var fogHeight = Scalar("fogHeight");
        return new Dictionary<string, Vector4>(StringComparer.Ordinal)
        {
            ["u_earthPosRad"] = EarthPositionAndRadius,
            ["u_sunDir"] = new Vector4(-sunDirection, 0),
            ["u_sunColor"] = sunColor,
            ["u_atmosphereSunColor"] = sunColor,
            ["u_atmosphereDensity"] = new Vector4(Scalar("atmosphereDensity")),
            ["u_fogDensityHeightDist"] = new Vector4(Scalar("fogDensity") * 0.01f,
                fogHeight == 0 ? 0.001f : fogHeight, Scalar("drawDistance"), 0),
        };
    }

    private float Scalar(string name) =>
        scalars.TryGetValue(name, out var value) && float.IsFinite(value) ? value
            : throw new InvalidDataException($"The ambience has no valid {name}.");
}
