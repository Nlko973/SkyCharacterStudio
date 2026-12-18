using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkyModel.Core.Resources;

namespace SkyCharacterStudio;

/// <summary>Loads standalone game icons or extracts an ImageRegion from a UI atlas.</summary>
internal static class GameIconLoader
{
    private sealed record Region(string Atlas, double U0, double V0, double U1, double V1);
    private static readonly Dictionary<string, Region> Regions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    public static BitmapSource? Load(string sourcePath, string iconName, float[]? iconHsv = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(iconName)) return null;
        if (SkyResourceResolver.FindTextureFile(sourcePath, iconName) is { } direct
            && GameTextureLoader.Load(direct) is BitmapSource directBitmap) return directBitmap;
        var region = FindRegion(sourcePath, iconName);
        if (region is null && iconName.StartsWith("UiEmote", StringComparison.Ordinal) &&
            iconName.EndsWith("Anim", StringComparison.Ordinal))
            region = FindRegion(sourcePath, iconName[..^4] + "0");
        if (region is null) return null;
        var atlasPath = SkyResourceResolver.FindTextureFile(sourcePath, region.Atlas);
        if (atlasPath is null || GameTextureLoader.Load(atlasPath) is not BitmapSource atlas) return null;
        var left = Math.Clamp((int)Math.Floor(region.U0 * atlas.PixelWidth), 0, atlas.PixelWidth - 1);
        // ImageRegion UVs use the same top-down atlas origin as the game UI.
        // The previous 1-v flip selected an adjacent row of unrelated icons.
        var top = Math.Clamp((int)Math.Floor(region.V0 * atlas.PixelHeight), 0, atlas.PixelHeight - 1);
        var right = Math.Clamp((int)Math.Ceiling(region.U1 * atlas.PixelWidth), left + 1, atlas.PixelWidth);
        var bottom = Math.Clamp((int)Math.Ceiling(region.V1 * atlas.PixelHeight), top + 1, atlas.PixelHeight);
        var crop = new CroppedBitmap(atlas, new Int32Rect(left, top, right - left, bottom - top));
        crop.Freeze();
        return ConvertAtlasMask(crop, iconHsv);
    }

    public static IReadOnlyDictionary<string, BitmapSource?> LoadForClips(string animationPackPath, IEnumerable<string> clipNames)
    {
        var candidates = ReadEmoteIconCandidates(animationPackPath);
        var bitmaps = new Dictionary<string, BitmapSource?>(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, BitmapSource?>(StringComparer.OrdinalIgnoreCase);
        foreach (var clipName in clipNames)
        {
            if (result.ContainsKey(clipName)) continue;
            var clip = Normalize(clipName);
            var icon = candidates.FirstOrDefault(candidate => clip.Contains(candidate.Key, StringComparison.Ordinal)).Icon;
            if (icon is null) continue;
            if (!bitmaps.TryGetValue(icon, out var bitmap))
                bitmaps[icon] = bitmap = Load(animationPackPath, icon);
            result[clipName] = bitmap;
        }
        return result;
    }

    private static (string Key, string Icon)[] ReadEmoteIconCandidates(string animationPackPath)
    {
        var resources = FindResourcesDirectory(animationPackPath);
        var path = resources is null ? null : Path.Combine(resources, "CollectibleDefs.json");
        if (path is null || !File.Exists(path)) return [];
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var candidates = new List<(string Key, string Icon)>();
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !string.Equals(ReadString(entry, "type"), "emote", StringComparison.OrdinalIgnoreCase)) continue;
                var icon = ReadString(entry, "icon");
                if (string.IsNullOrWhiteSpace(icon)) continue;
                foreach (var keyName in new[] { "params", "name" })
                {
                    var key = Normalize(ReadString(entry, keyName) ?? string.Empty).Replace("emote", string.Empty, StringComparison.Ordinal);
                    if (key.Length >= 4) candidates.Add((key, icon));
                }
            }
            return candidates.OrderByDescending(candidate => candidate.Key.Length).ToArray();
        }
        catch (JsonException) { return []; }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static string? ReadString(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static BitmapSource ConvertAtlasMask(BitmapSource source, float[]? hsv)
    {
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[checked(converted.PixelWidth * converted.PixelHeight * 4)];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        var tint = hsv is { Length: >= 3 }
            ? GameColorMath.FromHsvData(hsv)
            : Colors.White;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            // UIPackedAtlas images are BC4 single-channel masks (ImageDefs
            // marks them isIcon); GameTextureLoader exposes that channel as R.
            // The UI expects it as white coverage/alpha, not a red RGB texture.
            var alpha = pixels[i + 2];
            pixels[i] = tint.B;
            pixels[i + 1] = tint.G;
            pixels[i + 2] = tint.R;
            pixels[i + 3] = alpha;
        }
        var result = BitmapSource.Create(converted.PixelWidth, converted.PixelHeight, 96, 96,
            PixelFormats.Bgra32, null, pixels, converted.PixelWidth * 4);
        result.Freeze();
        return result;
    }

    private static Region? FindRegion(string sourcePath, string iconName)
    {
        lock (Gate) if (Regions.TryGetValue(iconName, out var cached)) return cached;
        var resources = FindResourcesDirectory(sourcePath);
        var atlasFile = resources is null ? null : Path.Combine(resources, "UIPackedAtlas.lua");
        if (atlasFile is null || !File.Exists(atlasFile)) return null;
        try
        {
            var text = File.ReadAllText(atlasFile);
            var pattern = "resource\\s+\"ImageRegion\"\\s+\"" + Regex.Escape(iconName)
                + "\"\\s*\\{\\s*image\\s*=\\s*\"([^\"]+)\"\\s*,\\s*uv\\s*=\\s*\\{([^}]+)\\}";
            var match = Regex.Match(text, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (!match.Success) return null;
            var values = match.Groups[2].Value.Split(',').Select(ParseNumber).ToArray();
            if (values.Length < 4 || values.Any(value => value is null)) return null;
            var region = new Region(match.Groups[1].Value, values[0]!.Value, values[1]!.Value, values[2]!.Value, values[3]!.Value);
            lock (Gate) Regions[iconName] = region;
            return region;
        }
        catch { return null; }
    }

    private static double? ParseNumber(string value)
    {
        var pieces = value.Trim().Split('/');
        if (pieces.Length == 1 && double.TryParse(pieces[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return number;
        if (pieces.Length == 2
            && double.TryParse(pieces[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator)
            && double.TryParse(pieces[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator)
            && denominator != 0) return numerator / denominator;
        return null;
    }

    private static string? FindResourcesDirectory(string sourcePath)
    {
        var current = Directory.Exists(sourcePath) ? sourcePath : Path.GetDirectoryName(sourcePath);
        while (!string.IsNullOrWhiteSpace(current))
        {
            var resources = Path.Combine(current, "Data", "Resources");
            if (Directory.Exists(resources)) return resources;
            resources = Path.Combine(current, "Resources");
            if (Directory.Exists(resources)) return resources;
            current = Directory.GetParent(current)?.FullName;
        }
        return null;
    }

    private static string Normalize(string value) => Regex.Replace(value, "[^A-Za-z0-9]", "").ToLowerInvariant();
}
