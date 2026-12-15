using Gifa.Core;
using System.IO;
using System.Text.Json;

namespace Gifa.Bearing;

internal readonly record struct BearingRoi(double CenterX, double CenterY, double Radius)
{
    internal bool Valid => CenterX is > 0 and < 1 && CenterY is > 0 and < 1 && Radius is >= .01 and <= .5;
}

internal readonly record struct FrameArea(double X, double Y, double Width, double Height, int SourceEdge)
{
    internal object Request => new { x = X, y = Y, width = Width, height = Height, edge = BearingFrame.Edge };
    internal static FrameArea Entire => new(0, 0, 1, 1, 0);

    internal static FrameArea? Around(BearingRoi roi, int width, int height, bool view)
    {
        if (!roi.Valid || width < 64 || height < 64) return null;
        var centerX = roi.CenterX * width;
        var centerY = roi.CenterY * height;
        var radius = Math.Max(18, roi.Radius * width);
        var desired = (int)Math.Floor(Math.Clamp(radius * (view ? 1.5 : .62), 64, view ? 512 : 320) + .5);
        var room = (int)Math.Floor(2 * Math.Min(Math.Min(centerX, width - centerX), Math.Min(centerY, height - centerY)));
        var edge = Math.Min(desired, room);
        if (edge < 64) return null;
        var left = (int)Math.Floor(centerX - edge / 2d + .5);
        var top = (int)Math.Floor(centerY - edge / 2d + .5);
        return new(left / (double)width, top / (double)height, edge / (double)width, edge / (double)height, edge);
    }
}

internal static class BearingFrame
{
    internal const int Edge = 96;
    internal const int Bytes = Edge * Edge * 4;
    private const int Base64Length = Bytes / 3 * 4;
    internal static RgbaSquare? Decode(string? result) => DecodePixels(result, 1) is { } pixels ? new(pixels, Edge) : null;

    internal static byte[]? DecodePixels(string? result, int crops)
    {
        if (crops is < 1 or > 2) return null;
        var length = Base64Length * crops;
        var size = Bytes * crops;
        if (result is null || result.Length < length + 2 || result.Length > length * 6 + 16) return null;
        // WebView2 normally returns a quoted, unescaped base64 string. Decode it directly without copying it.
        if (result.Length == length + 2 && result[0] == '"' && result[^1] == '"')
            return DecodeBase64(result.AsSpan(1, length), size);
        try
        {
            using var json = JsonDocument.Parse(result);
            return json.RootElement.ValueKind == JsonValueKind.String && json.RootElement.GetString() is { } encoded && encoded.Length == length
                ? DecodeBase64(encoded, size) : null;
        }
        catch (JsonException) { return null; }
    }

    private static byte[]? DecodeBase64(ReadOnlySpan<char> text, int size)
    {
        var bytes = new byte[size];
        return Convert.TryFromBase64Chars(text, bytes, out var written) && written == size ? bytes : null;
    }
}

internal sealed record BearingPreset(string Id, string Name, BearingRoi Roi, bool BuiltIn = false);
internal readonly record struct MarkerPlacement(int? X, int? Y, int Radius)
{
    internal const int MinRadius = 50;
    internal const int MaxRadius = 400;
    internal static MarkerPlacement Default => new(null, null, 110);
    internal bool Valid => Radius is >= MinRadius and <= MaxRadius &&
        (X is null && Y is null || X is >= -1000000 and <= 1000000 && Y is >= -1000000 and <= 1000000);
}

internal sealed class BearingPreferences
{
    private const int MaxPresets = 48;
    private static readonly BearingPreset[] BuiltIns =
    [
        new("builtin", "你的影月月", new(282d / 1920, 266d / 1080, 276d / 1920), true),
        new("pangolin", "提瓦特高级特工穿山甲", new(258d / 1920, 284d / 1080, 260d / 1920), true)
    ];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, MaxDepth = 12 };
    private readonly string file;
    private readonly List<BearingPreset> presets = [.. BuiltIns];
    internal IReadOnlyList<BearingPreset> Presets => presets;
    internal BearingPreset Active { get; private set; } = BuiltIns[0];
    internal string DefaultId { get; private set; } = BuiltIns[0].Id;
    internal MarkerPlacement Placement { get; set; } = MarkerPlacement.Default;
    private readonly Dictionary<string, ScreenAnchor> anchors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> videos = new(StringComparer.Ordinal);
    // Older versions remembered every calibration, including untested automatic crops.
    private readonly HashSet<string> manualVideos = new(StringComparer.Ordinal);
    private DisplayTarget? screen;
    private MarkerPlacement single = MarkerPlacement.Default;

    internal bool HasPlacement => screen is null ? single.X!=null && single.Y!=null : anchors.ContainsKey(screen.Id);
    internal bool Remembered(string? id) => id!=null && manualVideos.Contains(id) && videos.GetValueOrDefault(id)==Active.Id;

    internal void SetScreen(DisplayTarget? next)
    {
        if (screen == next) return;
        if (screen is null) single = Placement;
        screen = next;
        if (next is null) { Placement = single; return; }
        var area = next.Bounds;
        Placement = anchors.TryGetValue(next.Id, out var anchor) ? anchor.Resolve(area)
            : single.X is int x && single.Y is int y && area.Contains(x, y) ? single
            : new(area.Left + Math.Min(260, area.Width / 2), area.Top + Math.Min(260, area.Height / 2), single.Radius);
    }

    internal void CommitPlacement(MarkerPlacement point)
    {
        Placement = point;
        if (screen is null) single = point;
        else
        {
            if (!anchors.ContainsKey(screen.Id) && anchors.Count >= 12) anchors.Remove(anchors.Keys.First());
            anchors[screen.Id] = ScreenAnchor.Capture(screen.Bounds, point);
        }
    }

    internal static string? AuthorLayout(long ownerId, string? owner) => ownerId switch
    {
        484281260 => "pangolin",
        431073645 => "builtin",
        0 when owner?.Trim() == "提瓦特高级特工穿山甲" => "pangolin",
        0 when owner?.Trim() == "你的影月月" => "builtin",
        _ => null
    };

    internal static BearingRoi? BuiltInRoi(string? layout) => BuiltIns.FirstOrDefault(item => item.Id == layout)?.Roi;

    internal bool SelectVideo(string id, long ownerId = 0, string? owner = null) =>
        SelectGuide(id, AuthorLayout(ownerId, owner));

    internal bool SelectGuide(string id, string? authorLayout)
    {
        if (videos.TryGetValue(id, out var preset) && (manualVideos.Contains(id) || authorLayout is null))
            return Select(preset);
        return Select(authorLayout ?? DefaultId);
    }

    internal void Remember(string id)
    {
        if (id.Length is < 1 or > 32) return;
        if (!videos.ContainsKey(id) && videos.Count >= 100) Forget(videos.Keys.First());
        videos[id] = Active.Id;
        manualVideos.Add(id);
    }

    private void Forget(string id)
    {
        videos.Remove(id);
        manualVideos.Remove(id);
    }

    internal bool CanCreate => presets.Count < MaxPresets;

    internal BearingPreferences(string dataFolder, Action<string> status)
    {
        file = Path.Combine(dataFolder, "bearing.json");
        try
        {
            using var stream = File.OpenRead(file);
            if (stream.Length > 256 * 1024) throw new InvalidDataException();
            if (JsonSerializer.Deserialize<Stored>(stream, Json) is not { Version: 1 } stored) throw new InvalidDataException();
            foreach (var saved in stored.Layouts ?? [])
            {
                if (!CanCreate) break;
                if (saved is null || !Guid.TryParseExact(saved.Id, "N", out _) || !saved.Roi.Valid ||
                    Find(saved.Id) is not null || !NameAvailable(saved.Name, null, out var name)) continue;
                presets.Add(saved with { Name = name, BuiltIn = false });
            }
            Active = Find(stored.DefaultId) ?? BuiltIns[0];
            DefaultId = Active.Id;
            if (stored.Placement.Valid) single = Placement = stored.Placement;
            if (stored.Anchors != null)
                foreach (var (key, anchor) in stored.Anchors.Take(12))
                    if (key.Length is > 0 and <= 512 && anchor is { Valid: true }) anchors[key] = anchor;
            if (stored.Videos != null)
                foreach (var (key, id) in stored.Videos.Take(100))
                    if (key.Length is > 0 and <= 32 && Find(id) != null) videos[key] = id;
            foreach (var key in stored.ManualVideos ?? [])
                if (key != null && videos.ContainsKey(key)) manualVideos.Add(key);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        { status("方位设置无法读取，已使用默认布局。"); }
    }

    internal void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, new Stored(1, DefaultId, presets.Where(item => !item.BuiltIn).ToArray(),
                    screen is null ? Placement : single, anchors, videos, manualVideos.ToArray()), Json);
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal bool Select(string id)
    {
        if (Find(id) is not { } item || item == Active) return false;
        Active = item;
        return true;
    }

    internal void SetDefault() => DefaultId = Active.Id;
    internal bool RemoveActive()
    {
        if (Active.BuiltIn) return false;
        foreach (var key in videos.Where(pair => pair.Value == Active.Id).Select(pair => pair.Key).ToArray()) Forget(key);
        presets.Remove(Active);
        if (DefaultId == Active.Id) DefaultId = BuiltIns[0].Id;
        Active = Find(DefaultId) ?? BuiltIns[0];
        return true;
    }

    internal bool Create(string input, BearingRoi roi)
    {
        if (!CanCreate || !roi.Valid || !NameAvailable(input, null, out var name)) return false;
        Active = new(Guid.NewGuid().ToString("N"), name, roi);
        presets.Add(Active);
        return true;
    }

    internal bool Rename(string input)
    {
        if (Active.BuiltIn || !NameAvailable(input, Active.Id, out var name)) return false;
        Replace(Active with { Name = name });
        return true;
    }

    internal bool SetRoi(BearingRoi roi)
    {
        if (Active.BuiltIn || !roi.Valid) return false;
        Replace(Active with { Roi = roi });
        return true;
    }

    private BearingPreset? Find(string? id) => presets.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
    private void Replace(BearingPreset preset)
    {
        presets[presets.IndexOf(Active)] = preset;
        Active = preset;
    }

    private bool NameAvailable(string? input, string? id, out string name)
    {
        name = input is { Length: <= 256 } ? string.Join(' ', input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : "";
        if (name.Length is < 1 or > 40 || name.Any(char.IsControl)) return false;
        var candidate = name;
        return !presets.Any(item => item.Id != id && string.Equals(item.Name, candidate, StringComparison.OrdinalIgnoreCase));
    }

    private sealed record Stored(int Version, string? DefaultId, BearingPreset?[]? Layouts, MarkerPlacement Placement,
        Dictionary<string, ScreenAnchor>? Anchors, Dictionary<string, string>? Videos, string[]? ManualVideos);
}
