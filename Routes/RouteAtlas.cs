using System.IO;
using System.Text.Json;
using OpenCvSharp;
using Point = System.Windows.Point;

namespace Gifa.Routes;

internal sealed class RouteAtlas(string folder)
{
    private const int PatchEdge = 576;
    private const int MaxRegionBytes = 48 * 1024 * 1024;
    private static readonly string[] RegionIndexes =
    [
        "mapback_info.json", "mapback_6_0_info.json", "template_match_studio_mapback.json",
        "mapback_abyssalpalace_info.json", "mapback_thechasm_info.json"
    ];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<string, Region[]> regions = new(StringComparer.Ordinal);
    private readonly List<Patch> patches = new(3);
    private Region? preferred;

    internal static string? ResolveFolder(string path)
    {
        foreach (var folder in new[] { Path.Combine(path, "Assets", "Map"), path })
            if (Directory.Exists(Path.Combine(folder, "Teyvat"))) return folder;
        return null;
    }

    internal MapTransform? Locate(string map, Point near, MapFeatures game)
    {
        if (!regions.TryGetValue(map, out var choices)) choices = regions[map] = LoadRegions(map);
        MapMatch? best = null;
        MapTransform? projection = null;
        foreach (var region in choices.OrderByDescending(region => region == preferred))
        {
            var center = new Point((region.Left - near.X) * region.Scale, (region.Top - near.Y) * region.Scale);
            var found = GetPatch(region, center);
            if (found?.Features is not { } features ||
                MiniMapMatching.Align(game, features, .32, 3.8) is not { } match || match.Inliers <= (best?.Inliers ?? 0))
                continue;
            var mapToWorld = new MapTransform(-1 / region.Scale, 0,
                region.Left - found.Left / region.Scale, region.Top - found.Top / region.Scale);
            var gameToWorld = match.Transform.Then(mapToWorld);
            if ((gameToWorld.Apply(MiniMapMatching.Center) - near).Length > 260) continue;
            (best, projection) = (match, gameToWorld.Inverse());
            preferred = region;
            if (match.Inliers >= 20) break;
        }
        return projection;
    }

    private Patch? GetPatch(Region region, Point center)
    {
        if (center.X < -90 || center.Y < -90 ||
            region.Width is { } width && center.X > width + 90 || region.Height is { } height && center.Y > height + 90)
            return null;
        var hit = patches.FindIndex(patch => patch.Region == region && (center - patch.Center).LengthSquared < 120 * 120);
        if (hit >= 0)
        {
            var cached = patches[hit];
            patches.RemoveAt(hit);
            patches.Add(cached);
            return cached;
        }

        // Cache the extracted local features. A full atlas tile is released before returning to the player.
        var left = 0;
        var top = 0;
        MapFeatures? features = null;
        var info = new FileInfo(region.File);
        if (info.Exists && info.Length is > 0 and <= MaxRegionBytes)
        {
            using var image = Cv2.ImDecode(File.ReadAllBytes(region.File), ImreadModes.Grayscale);
            region.Width = image.Width;
            region.Height = image.Height;
            if (image.Width >= 160 && image.Height >= 160 && center.X <= image.Width + 90 && center.Y <= image.Height + 90)
            {
                left = Math.Clamp((int)center.X - PatchEdge / 2, 0, Math.Max(0, image.Width - PatchEdge));
                top = Math.Clamp((int)center.Y - PatchEdge / 2, 0, Math.Max(0, image.Height - PatchEdge));
                using var crop = new Mat(image, new Rect(left, top, Math.Min(PatchEdge, image.Width - left), Math.Min(PatchEdge, image.Height - top)));
                features = MiniMapMatching.Extract(crop, null, 1800);
            }
        }
        var patch = new Patch(region, center, left, top, features);
        if (patches.Count == 3) patches.RemoveAt(0);
        patches.Add(patch);
        return patch;
    }

    private Region[] LoadRegions(string map)
    {
        var mapFolder = Path.Combine(folder, map);
        var tiles = new List<Region>();
        foreach (var name in RegionIndexes)
        {
            var file = Path.Combine(mapFolder, name);
            if (!File.Exists(file) || new FileInfo(file).Length > 64 * 1024) continue;
            var index = JsonSerializer.Deserialize<RegionEntry?[]>(File.ReadAllText(file), Json);
            foreach (var entry in index ?? [])
            {
                if (entry is not { Floor: 0, Scale: >= .5 and <= 4, LayerId: { Length: > 0 and <= 48 } id } ||
                    !id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_') ||
                    !double.IsFinite(entry.Left) || !double.IsFinite(entry.Top)) continue;
                var tile = Path.Combine(mapFolder, $"{id}_gray.webp");
                if (File.Exists(tile) && !tiles.Any(item => item.File == tile)) tiles.Add(new(tile, entry.Left, entry.Top, entry.Scale));
            }
        }
        if (tiles.Count == 0 && Origin(map) is { } origin)
        {
            var tile = Path.Combine(mapFolder, $"{map}_0_1024.png");
            if (File.Exists(tile)) tiles.Add(new(tile, origin.X, origin.Y, 1));
        }
        return tiles.ToArray();
    }

    private static Point? Origin(string map) => map switch
    {
        "Teyvat" => new(16 * 1024, 12 * 1024),
        "Enkanomiya" or "TheChasm" or "AncientSacredMountain" or "TempleOfSpace" => new(2 * 1024, 2 * 1024),
        "SeaOfBygoneEras" => new(6 * 1024, 3 * 1024),
        "MoonCanon" => new(11 * 1024, 4 * 1024),
        _ => null
    };

    private sealed record RegionEntry(string? LayerId, int Floor, double Left, double Top, double Scale);

    private sealed class Region(string file, double left, double top, double scale)
    {
        internal string File { get; } = file;
        internal double Left { get; } = left;
        internal double Top { get; } = top;
        internal double Scale { get; } = scale;
        internal int? Width { get; set; }
        internal int? Height { get; set; }
    }

    private sealed record Patch(Region Region, Point Center, int Left, int Top, MapFeatures? Features);
}
