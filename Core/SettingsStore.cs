using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Gifa.Core;

public sealed class SettingsStore
{
    private const int MaxSettingsBytes = 2 * 1024 * 1024;
    private const int MaxShortcuts = 64;
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };
    private readonly string _directory;
    private readonly string _settingsPath;
    private readonly object _gate = new();

    public SettingsStore(string dataDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        _directory = Path.GetFullPath(dataDir);
        _settingsPath = Path.Combine(_directory, "settings.json");
    }

    public AppSettings Load()
    {
        lock (_gate)
        {
            try
            {
                using var stream = new FileStream(_settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length is <= 0 or > MaxSettingsBytes)
                    return new();
                using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 32 });
                var settings = ReadSettings(json.RootElement);
                Sanitize(settings);
                return settings;
            }
            catch (IOException) { return new(); }
            catch (UnauthorizedAccessException) { return new(); }
            catch (JsonException) { return new(); }
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            var snapshot = settings.Copy();
            Sanitize(snapshot);
            Directory.CreateDirectory(_directory);
            var temporary = Path.Combine(_directory, $".settings-{Guid.NewGuid():N}.tmp");
            var created = false;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    JsonSerializer.Serialize(stream, snapshot, WriteOptions);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, _settingsPath, overwrite: true);
                created = false;
            }
            finally
            {
                if (created)
                {
                    try { File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
    }

    private static AppSettings ReadSettings(JsonElement root) => new()
    {
        Guides = ReadGuides(Property(root, nameof(AppSettings.Guides))),
        GuideFolders = ReadGuideFolders(Property(root, nameof(AppSettings.GuideFolders))),
        LastVideoId = Text(root, nameof(AppSettings.LastVideoId)),
        LastPart = Integer(root, nameof(AppSettings.LastPart), 1),
        LastTitle = Text(root, nameof(AppSettings.LastTitle)) ?? string.Empty,
        LastCover = Text(root, nameof(AppSettings.LastCover)) ?? string.Empty,
        LastPageCount = Integer(root, nameof(AppSettings.LastPageCount)),
        LastWatchedAt = Date(root, nameof(AppSettings.LastWatchedAt)),
        LightTheme = Boolean(root, nameof(AppSettings.LightTheme)),
        SidebarExpanded = Boolean(root, nameof(AppSettings.SidebarExpanded)),
        ElevationHintSeen = Boolean(root, nameof(AppSettings.ElevationHintSeen)),
        CloseAction = Text(root, nameof(AppSettings.CloseAction)) switch
        {
            nameof(LauncherCloseAction.HideToTray) => LauncherCloseAction.HideToTray,
            nameof(LauncherCloseAction.Exit) => LauncherCloseAction.Exit,
            _ => LauncherCloseAction.Ask
        },
        ResumeOnLaunch = Boolean(root, nameof(AppSettings.ResumeOnLaunch), true),
        Pinned = Boolean(root, nameof(AppSettings.Pinned), true),
        HoverFade = Boolean(root, nameof(AppSettings.HoverFade), true),
        LeanPage = Boolean(root, nameof(AppSettings.LeanPage)),
        Volume = Number(root, nameof(AppSettings.Volume), .6),
        Muted = Boolean(root, nameof(AppSettings.Muted), true),
        Rate = Number(root, nameof(AppSettings.Rate), 1),
        HoldRate = Number(root, nameof(AppSettings.HoldRate), 2),
        Opacity = Number(root, nameof(AppSettings.Opacity), 1),
        EnableDanmaku = Boolean(root, nameof(AppSettings.EnableDanmaku)),
        EnableSubtitle = Boolean(root, nameof(AppSettings.EnableSubtitle)),
        EnableBearing = Boolean(root, nameof(AppSettings.EnableBearing)),
        EnableViewBearing = Boolean(root, nameof(AppSettings.EnableViewBearing)),
        ShowBearingLayoutPicker = Boolean(root, nameof(AppSettings.ShowBearingLayoutPicker), true),
        EnableFollow = Boolean(root, nameof(AppSettings.EnableFollow)),
        LanRole = Text(root, nameof(AppSettings.LanRole)) ?? "local",
        LanAddress = Text(root, nameof(AppSettings.LanAddress)) ?? "",
        ScreenMode = Text(root, nameof(AppSettings.ScreenMode)) ?? "single",
        GameScreen = Text(root, nameof(AppSettings.GameScreen)) ?? "",
        VideoScreen = Text(root, nameof(AppSettings.VideoScreen)) ?? "",
        HideOnGameExit = Boolean(root, nameof(AppSettings.HideOnGameExit), false),
        GameOnlyHotkeys = Boolean(root, nameof(AppSettings.GameOnlyHotkeys)),
        ForwardSeconds = Integer(root, nameof(AppSettings.ForwardSeconds), 5),
        BackSeconds = Integer(root, nameof(AppSettings.BackSeconds), 5),
        EnableGamepad = Boolean(root, nameof(AppSettings.EnableGamepad)),
        EnableAutoStory = Boolean(root, nameof(AppSettings.EnableAutoStory)),
        DanmakuOpacity = Number(root, nameof(AppSettings.DanmakuOpacity), .8),
        DanmakuScale = Number(root, nameof(AppSettings.DanmakuScale), 1),
        DanmakuSpeed = Number(root, nameof(AppSettings.DanmakuSpeed), 1),
        DanmakuCoverage = Number(root, nameof(AppSettings.DanmakuCoverage), AppSettings.DefaultDanmakuCoverage),
        Shortcuts = ReadShortcuts(Property(root, nameof(AppSettings.Shortcuts))),
        PlayerBounds = ReadBounds(Property(root, nameof(AppSettings.PlayerBounds)))
    };

    private static List<GuideEntry> ReadGuides(JsonElement raw)
    {
        var guides = new List<GuideEntry>();
        if (raw.ValueKind != JsonValueKind.Array)
            return guides;
        foreach (var source in raw.EnumerateArray())
        {
            if (Text(source, nameof(GuideEntry.Id)) is not { } id)
                continue;
            guides.Add(new()
            {
                Id = id, AvAlias = Text(source, nameof(GuideEntry.AvAlias)),
                FolderId = Text(source, nameof(GuideEntry.FolderId)),
                Title = Text(source, nameof(GuideEntry.Title)) ?? string.Empty,
                Owner = Text(source, nameof(GuideEntry.Owner)) ?? string.Empty,
                Cover = Text(source, nameof(GuideEntry.Cover)) ?? string.Empty,
                Part = Integer(source, nameof(GuideEntry.Part), 1),
                PageCount = Integer(source, nameof(GuideEntry.PageCount)),
                PartTitle = Text(source, nameof(GuideEntry.PartTitle)) ?? string.Empty,
                Position = Number(source, nameof(GuideEntry.Position), 0),
                Duration = Number(source, nameof(GuideEntry.Duration), 0),
                UpdatedAt = Date(source, nameof(GuideEntry.UpdatedAt)),
                Completed = Boolean(source, nameof(GuideEntry.Completed))
            });
        }
        return guides;
    }

    private static List<GuideFolder> ReadGuideFolders(JsonElement raw)
    {
        var folders = new List<GuideFolder>();
        if (raw.ValueKind != JsonValueKind.Array)
            return folders;
        foreach (var source in raw.EnumerateArray())
        {
            if (Text(source, nameof(GuideFolder.Id)) is { } id && Text(source, nameof(GuideFolder.Name)) is { } name)
                folders.Add(new(id, name));
        }
        return folders;
    }

    private static Dictionary<string, string> ReadShortcuts(JsonElement raw)
    {
        var shortcuts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (raw.ValueKind != JsonValueKind.Object)
            return shortcuts;
        foreach (var item in raw.EnumerateObject())
        {
            if (item.Value.ValueKind == JsonValueKind.String)
                AddShortcut(shortcuts, item.Name, item.Value.GetString());
            if (shortcuts.Count == MaxShortcuts)
                break;
        }
        return shortcuts;
    }

    private static WindowBounds? ReadBounds(JsonElement raw) => raw.ValueKind != JsonValueKind.Object ? null : new(
        Number(raw, nameof(WindowBounds.X), double.NaN), Number(raw, nameof(WindowBounds.Y), double.NaN),
        Number(raw, nameof(WindowBounds.Width), double.NaN), Number(raw, nameof(WindowBounds.Height), double.NaN));

    private static void Sanitize(AppSettings settings)
    {
        settings.GuideFolders = GuideQueue.SanitizeFolders(settings.GuideFolders);
        settings.Guides = GuideQueue.Sanitize(settings.Guides, settings.GuideFolders.Select(folder => folder.Id).ToHashSet(StringComparer.Ordinal));
        settings.LastVideoId = BiliAddress.NormalizeId(settings.LastVideoId);
        if (settings.LastVideoId is null)
        {
            settings.LastPart = 1;
            settings.LastPageCount = 0;
            settings.LastTitle = string.Empty;
            settings.LastCover = string.Empty;
            settings.LastWatchedAt = default;
        }
        else
        {
            var guide = GuideQueue.Find(settings, settings.LastVideoId);
            settings.LastVideoId = guide?.Id ?? settings.LastVideoId;
            settings.LastPageCount = Math.Clamp(settings.LastPageCount, 0, GuideQueue.MaxParts);
            if (settings.LastPageCount == 0 && guide is not null)
                settings.LastPageCount = guide.PageCount;
            settings.LastPart = GuideQueue.ClampPart(settings.LastPart, settings.LastPageCount);
            settings.LastTitle = CoreValues.Text(settings.LastTitle, 256);
            settings.LastCover = BiliAddress.CoverUrl(settings.LastCover);
            settings.LastWatchedAt = settings.LastWatchedAt.ToUniversalTime();
        }
        settings.ClickThrough = false;
        if (settings.LanRole is not ("client" or "host") || settings.LanAddress is not { Length: > 0 and <= 15 })
        {
            settings.LanRole = "local";
            settings.LanAddress = "";
        }
        if (settings.ScreenMode is not ("auto" or "single" or "dual")) settings.ScreenMode = "single";
        if (settings.GameScreen is not { Length: <= 512 }) settings.GameScreen = "";
        if (settings.VideoScreen is not { Length: <= 512 }) settings.VideoScreen = "";
        if (settings.ForwardSeconds is not (3 or 5 or 10 or 15 or 30)) settings.ForwardSeconds = 5;
        if (settings.BackSeconds is not (3 or 5 or 10 or 15 or 30)) settings.BackSeconds = 5;
        settings.Volume = Clamp(settings.Volume, 0, 1, .6);
        settings.Rate = Clamp(settings.Rate, .25, 3, 1);
        settings.HoldRate = Clamp(settings.HoldRate, 1.25, 3, 2);
        settings.Opacity = Clamp(settings.Opacity, .3, 1, 1);
        settings.DanmakuOpacity = Clamp(settings.DanmakuOpacity, .1, 1, .8);
        settings.DanmakuScale = Clamp(settings.DanmakuScale, .5, 2, 1);
        settings.DanmakuSpeed = Clamp(settings.DanmakuSpeed, AppSettings.MinimumDanmakuSpeed, AppSettings.MaximumDanmakuSpeed, 1);
        settings.DanmakuCoverage = AppSettings.NormalizeDanmakuCoverage(settings.DanmakuCoverage);
        settings.PlayerBounds = SanitizeBounds(settings.PlayerBounds);

        var shortcuts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (settings.Shortcuts is not null)
        {
            foreach (var (key, value) in settings.Shortcuts)
            {
                AddShortcut(shortcuts, key, value);
                if (shortcuts.Count == MaxShortcuts)
                    break;
            }
        }
        settings.Shortcuts = shortcuts;
    }

    private static void AddShortcut(Dictionary<string, string> shortcuts, string rawKey, string? rawValue)
    {
        var key = rawKey.Trim();
        var value = rawValue?.Trim();
        if (key.Length is > 0 and <= 64 && value is { Length: <= 128 } &&
            !key.Any(char.IsControl) && !value.Any(char.IsControl))
            shortcuts.TryAdd(key, value);
    }

    private static WindowBounds? SanitizeBounds(WindowBounds? bounds)
    {
        if (bounds is null || !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) ||
            !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) || bounds.Width <= 0 || bounds.Height <= 0)
            return null;
        return new(Math.Clamp(bounds.X, -100_000, 100_000), Math.Clamp(bounds.Y, -100_000, 100_000),
            Math.Clamp(bounds.Width, 240, 16_384), Math.Clamp(bounds.Height, 150, 16_384));
    }

    private static double Clamp(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static JsonElement Property(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return default;
        return root.TryGetProperty(JsonNamingPolicy.CamelCase.ConvertName(name), out var property) ||
            root.TryGetProperty(name, out property) ? property : default;
    }

    private static string? Text(JsonElement root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool Boolean(JsonElement root, string name, bool fallback = false) => Property(root, name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => fallback
    };

    private static int Integer(JsonElement root, string name, int fallback = 0) =>
        Property(root, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var result) ? result : fallback;

    private static double Number(JsonElement root, string name, double fallback) =>
        Property(root, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var result) ? result : fallback;

    private static DateTimeOffset Date(JsonElement root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.String } value && value.TryGetDateTimeOffset(out var result) ? result : default;
}
