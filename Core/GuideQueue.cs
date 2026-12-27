using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Gifa.Core;

public enum GuideStatus { Queued, InProgress, Completed }

public sealed record GuideFolder(string Id, string Name);

public sealed class GuideEntry
{
    public string Id { get; set; } = string.Empty;
    public string? AvAlias { get; set; }
    public string? FolderId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public string Cover { get; set; } = string.Empty;
    public int Part { get; set; } = 1;
    public int PageCount { get; set; }
    public string PartTitle { get; set; } = string.Empty;
    public double Position { get; set; }
    public double Duration { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool Completed { get; set; }

    [JsonIgnore]
    public GuideStatus Status => Completed ? GuideStatus.Completed
        : UpdatedAt != default || Position > 0 || Duration > 0 ? GuideStatus.InProgress : GuideStatus.Queued;

    [JsonIgnore]
    public int ProgressPercent => Completed ? 100
        : Duration > 0 && double.IsFinite(Duration) && double.IsFinite(Position)
            ? (int)Math.Clamp(Math.Floor(Position / Duration * 100), 0, 100) : 0;
}

public static class GuideQueue
{
    public const int MaxEntries = 100;
    public const int MaxParts = 3000;
    internal const int MaxFolders = 100;
    internal const int MaxFolderNameLength = 40;
    internal const string AllFoldersLabel = "全部攻略";
    internal const string UnfiledLabel = "未归类";

    public static GuideEntry? Find(AppSettings settings, string id)
    {
        var normalized = BiliAddress.NormalizeId(id);
        return normalized is null ? null : FindById(settings.Guides, normalized);
    }

    public static GuideEntry Add(AppSettings settings, BiliVideo video, BiliMetadata? metadata = null, string? folderId = null)
    {
        var (id, alias, info) = Identify(settings.Guides, video, metadata);
        var existing = Reconcile(settings.Guides, id, alias);
        var count = PageCount(info);
        if (existing is not null)
        {
            FillMetadata(existing, info?.Title, info?.Owner, info?.Cover, count, existing.Part, PartTitle(info, existing.Part));
            PromoteLastVideo(settings, id, alias);
            return existing;
        }
        if (settings.Guides.Count >= MaxEntries)
            throw new InvalidOperationException($"The guide queue is full ({MaxEntries} entries).");

        var entry = new GuideEntry
        {
            Id = id, AvAlias = alias, Part = ClampPart(video.Part, count),
            FolderId = FindFolder(settings, folderId)?.Id
        };
        FillMetadata(entry, info?.Title, info?.Owner, info?.Cover, count, entry.Part, PartTitle(info, entry.Part));
        settings.Guides.Add(entry);
        PromoteLastVideo(settings, id, alias);
        return entry;
    }

    public static double Open(AppSettings settings, BiliVideo video, BiliMetadata? metadata = null)
    {
        var (id, alias, info) = Identify(settings.Guides, video, metadata);
        var entry = Reconcile(settings.Guides, id, alias);
        var now = DateTimeOffset.UtcNow;
        var sameVideo = settings.LastVideoId == id || (alias is not null && settings.LastVideoId == alias);
        var count = PageCount(info);
        if (count == 0)
            count = entry is { PageCount: > 0 } ? entry.PageCount : sameVideo ? settings.LastPageCount : 0;
        var part = ClampPart(video.Part, count);
        if (entry is not null && (video.Part is < 1 or > MaxParts || count > 0 && video.Part > count))
            part = ClampPart(entry.Part, count);

        var resume = 0d;
        if (entry is not null)
        {
            var samePart = entry.Part == part;
            var restart = !samePart || entry.Completed || (entry.Duration > 0 && entry.Position >= entry.Duration);
            resume = restart ? 0 : entry.Position;
            entry.Part = part;
            entry.PageCount = count;
            entry.PartTitle = Prefer(PartTitle(info, part), samePart ? entry.PartTitle : string.Empty);
            entry.Title = Prefer(CoreValues.Text(info?.Title, 256), entry.Title);
            entry.Owner = Prefer(CoreValues.Text(info?.Owner, 128), entry.Owner);
            entry.Cover = Prefer(BiliAddress.CoverUrl(info?.Cover), entry.Cover);
            entry.Position = resume;
            if (restart)
                entry.Duration = 0;
            entry.Completed = false;
            Touch(entry, now);
        }

        settings.LastVideoId = id;
        settings.LastPart = part;
        settings.LastPageCount = count;
        settings.LastTitle = Prefer(entry?.Title ?? CoreValues.Text(info?.Title, 256), sameVideo ? settings.LastTitle : string.Empty);
        settings.LastCover = Prefer(entry?.Cover ?? BiliAddress.CoverUrl(info?.Cover), sameVideo ? settings.LastCover : string.Empty);
        settings.LastWatchedAt = sameVideo && settings.LastWatchedAt > now ? settings.LastWatchedAt : now;
        return resume;
    }

    public static bool UpdatePart(AppSettings settings, BiliVideo video, string? partTitle = null)
    {
        var id = BiliAddress.NormalizeId(video.Id);
        if (id is null || video.Part is < 1 or > MaxParts)
            return false;

        var entry = FindById(settings.Guides, id);
        var active = settings.LastVideoId is not null &&
            (settings.LastVideoId == id || (entry is not null && Matches(entry, settings.LastVideoId)));
        var count = entry?.PageCount > 0 ? entry.PageCount : active ? settings.LastPageCount : 0;
        if (count > 0 && video.Part > count)
            return false;

        var now = DateTimeOffset.UtcNow;
        var changed = false;
        if (entry is not null)
        {
            var samePart = video.Part == entry.Part;
            var title = Prefer(CoreValues.Text(partTitle, 256), samePart ? entry.PartTitle : string.Empty);
            if (!samePart || title != entry.PartTitle)
            {
                if (!samePart)
                {
                    entry.Position = 0;
                    entry.Duration = 0;
                    entry.Completed = false;
                }
                entry.Part = video.Part;
                entry.PartTitle = title;
                Touch(entry, now);
                changed = true;
            }
        }
        if (active && settings.LastPart != video.Part)
        {
            settings.LastPart = video.Part;
            if (settings.LastWatchedAt < now)
                settings.LastWatchedAt = now;
            changed = true;
        }
        return changed;
    }

    public static bool Record(AppSettings settings, BiliVideo video, double position, double duration, bool ended = false)
    {
        var entry = Find(settings, video.Id);
        if (entry is null || video.Part != entry.Part || !CoreValues.IsValidSeconds(position) || !CoreValues.IsValidSeconds(duration))
            return false;

        position = Math.Floor(position);
        duration = Math.Floor(duration);
        duration = ended ? Math.Max(Math.Max(entry.Duration, duration), Math.Max(entry.Position, position))
            : duration > 0 ? duration : entry.Duration;
        position = ended ? duration : duration > 0 ? Math.Min(position, duration) : position;
        var completed = entry.Completed || (ended && entry.PageCount > 0 && entry.PageCount == entry.Part);
        if (entry.Position == position && entry.Duration == duration && entry.Completed == completed)
            return false;

        entry.Position = position;
        entry.Duration = duration;
        entry.Completed = completed;
        if (entry.UpdatedAt == default)
            Touch(entry, DateTimeOffset.UtcNow);
        return true;
    }

    public static bool SetCompleted(AppSettings settings, string id, bool completed)
    {
        var entry = Find(settings, id);
        if (entry is null || entry.Completed == completed)
            return false;
        entry.Completed = completed;
        return true;
    }

    public static bool Remove(AppSettings settings, string id) =>
        Find(settings, id) is { } entry && settings.Guides.Remove(entry);

    internal static GuideFolder? FindFolder(AppSettings settings, string? id) =>
        settings.GuideFolders.Find(folder => string.Equals(folder.Id, id, StringComparison.OrdinalIgnoreCase));

    internal static GuideFolder CreateFolder(AppSettings settings, string input)
    {
        if (settings.GuideFolders.Count >= MaxFolders)
            throw new InvalidOperationException($"最多可创建 {MaxFolders} 个视频分类。");
        var folder = new GuideFolder(Guid.NewGuid().ToString("N"), RequireFolderName(settings, input));
        settings.GuideFolders.Add(folder);
        return folder;
    }

    internal static bool RenameFolder(AppSettings settings, string id, string input)
    {
        var index = settings.GuideFolders.FindIndex(folder => folder.Id == id);
        if (index < 0) return false;
        var name = RequireFolderName(settings, input, id);
        settings.GuideFolders[index] = settings.GuideFolders[index] with { Name = name };
        return true;
    }

    internal static bool RemoveFolder(AppSettings settings, string id)
    {
        if (FindFolder(settings, id) is not { } folder || !settings.GuideFolders.Remove(folder)) return false;
        foreach (var entry in settings.Guides.Where(entry => entry.FolderId == folder.Id))
            entry.FolderId = null;
        return true;
    }

    internal static bool MoveToFolder(AppSettings settings, string id, string? folderId)
    {
        var folder = FindFolder(settings, folderId);
        if (Find(settings, id) is not { } entry || (folderId is not null && folder is null) || entry.FolderId == folder?.Id)
            return false;
        entry.FolderId = folder?.Id;
        return true;
    }

    public static IReadOnlyList<GuideEntry> Search(AppSettings settings, string? query = null, GuideStatus? status = null)
    {
        var text = query?.Trim();
        var normalized = BiliAddress.NormalizeId(text);
        return settings.Guides.Where(entry => status is null || entry.Status == status)
            .Where(entry => string.IsNullOrEmpty(text) || (normalized is not null && Matches(entry, normalized)) ||
                Contains(entry.Title, text) || Contains(entry.Owner, text) || Contains(entry.PartTitle, text) ||
                Contains(entry.Id, text) || Contains(entry.AvAlias, text))
            .OrderBy(entry => entry.Status == GuideStatus.InProgress ? 0 : entry.Status == GuideStatus.Queued ? 1 : 2)
            .ToArray();
    }

    internal static int ClampPart(int part, int pageCount = 0) => Math.Clamp(part, 1, pageCount > 0 ? Math.Min(pageCount, MaxParts) : MaxParts);

    internal static List<GuideFolder> SanitizeFolders(IEnumerable<GuideFolder>? raw)
    {
        var folders = new List<GuideFolder>();
        foreach (var source in raw ?? [])
        {
            if (source is null || NormalizeFolderId(source.Id) is not { } id || NormalizeFolderName(source.Name) is not { } name ||
                folders.Any(folder => folder.Id == id || string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase)))
                continue;
            folders.Add(new(id, name));
            if (folders.Count == MaxFolders) break;
        }
        return folders;
    }

    private static string? NormalizeFolderId(string? input) =>
        Guid.TryParseExact(input, "N", out var id) ? id.ToString("N") : null;

    private static string? NormalizeFolderName(string? input)
    {
        var name = input?.Trim();
        return name is { Length: > 0 and <= MaxFolderNameLength } && !name.Any(char.IsControl) &&
            name is not (AllFoldersLabel or UnfiledLabel) ? name : null;
    }

    private static string RequireFolderName(AppSettings settings, string input, string? currentId = null)
    {
        if (NormalizeFolderName(input) is not { } name)
            throw new InvalidOperationException($"请输入 1 至 {MaxFolderNameLength} 个字符的分类名称，避开「{AllFoldersLabel}」和「{UnfiledLabel}」。");
        if (settings.GuideFolders.Any(folder => folder.Id != currentId && string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("已存在同名视频分类。");
        return name;
    }

    internal static List<GuideEntry> Sanitize(IEnumerable<GuideEntry>? raw, IReadOnlySet<string> folderIds)
    {
        var entries = new List<GuideEntry>();
        if (raw is null)
            return entries;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in raw)
        {
            var id = BiliAddress.NormalizeId(source?.Id);
            if (source is null || id is null || !seen.Add(id))
                continue;

            var count = Math.Clamp(source.PageCount, 0, MaxParts);
            var requested = ClampPart(source.Part);
            var part = ClampPart(requested, count);
            var samePart = part == requested && source.Part <= MaxParts;
            var duration = samePart ? CoreValues.Seconds(source.Duration) : 0;
            var position = samePart ? CoreValues.Seconds(source.Position) : 0;
            var alias = IsAv(id) ? null : NormalizeAv(source.AvAlias);
            var existingCanonical = IsAv(id) ? entries.Find(entry => entry.AvAlias == id) : null;
            if (alias is not null && entries.Any(entry => entry.AvAlias == alias))
                alias = null;
            if (entries.Count == MaxEntries && existingCanonical is null &&
                (alias is null || !entries.Any(entry => entry.Id == alias)))
                continue;
            var folderId = NormalizeFolderId(source.FolderId);
            entries.Add(new()
            {
                Id = id, AvAlias = alias, Title = CoreValues.Text(source.Title, 256),
                FolderId = folderId is not null && folderIds.Contains(folderId) ? folderId : null,
                Owner = CoreValues.Text(source.Owner, 128), Cover = BiliAddress.CoverUrl(source.Cover),
                Part = part, PageCount = count, PartTitle = samePart ? CoreValues.Text(source.PartTitle, 256) : string.Empty,
                Position = duration > 0 ? Math.Min(position, duration) : position, Duration = duration,
                UpdatedAt = source.UpdatedAt.ToUniversalTime(), Completed = source.Completed
            });
            if (existingCanonical is not null)
                Reconcile(entries, existingCanonical.Id, id);
            else if (alias is not null)
                Reconcile(entries, id, alias);
        }
        return entries;
    }

    private static (string Id, string? Alias, BiliMetadata? Info) Identify(List<GuideEntry> guides, BiliVideo video, BiliMetadata? metadata)
    {
        var requested = BiliAddress.NormalizeId(video.Id) ?? throw new ArgumentException("Invalid Bilibili video ID.", nameof(video));
        var id = requested;
        var metadataId = BiliAddress.NormalizeId(metadata?.Id);
        var alias = NormalizeAv(metadata?.AvAlias);
        if (metadataId == requested)
            alias = IsAv(requested) ? null : alias;
        else if (IsAv(requested) && metadataId is not null && !IsAv(metadataId) && (alias is null || alias == requested))
            (id, alias) = (metadataId, requested);
        else
            (alias, metadata) = (null, null);

        if (IsAv(id) && FindById(guides, id) is { AvAlias: not null } existing)
            (id, alias) = (existing.Id, id);
        if (alias is not null && guides.Any(entry => entry.AvAlias == alias && entry.Id != id))
            alias = null;
        return (id, alias, metadata);
    }

    private static GuideEntry? Reconcile(List<GuideEntry> guides, string id, string? alias)
    {
        var exact = guides.Find(entry => entry.Id == id);
        var alternate = alias is null ? null : guides.Find(entry => entry.Id == alias);
        var best = exact is null || (alternate is not null && NewerProgress(alternate, exact)) ? alternate : exact;
        if (best is null)
            return null;

        var redundant = ReferenceEquals(best, alternate) ? exact : alternate;
        if (redundant is not null)
        {
            FillMetadata(best, redundant.Title, redundant.Owner, redundant.Cover, redundant.PageCount, redundant.Part, redundant.PartTitle);
            best.FolderId ??= redundant.FolderId;
            guides.Remove(redundant);
        }
        best.Id = id;
        best.AvAlias = alias ?? best.AvAlias;
        return best;
    }

    private static bool NewerProgress(GuideEntry left, GuideEntry right) => left.UpdatedAt != right.UpdatedAt
        ? left.UpdatedAt > right.UpdatedAt : left.Completed != right.Completed ? left.Completed : left.Position > right.Position;

    private static void FillMetadata(GuideEntry entry, string? title, string? owner, string? cover, int count, int part, string? partTitle)
    {
        entry.Title = Prefer(entry.Title, CoreValues.Text(title, 256));
        entry.Owner = Prefer(entry.Owner, CoreValues.Text(owner, 128));
        entry.Cover = Prefer(entry.Cover, BiliAddress.CoverUrl(cover));
        if (entry.PageCount == 0 && count >= entry.Part)
            entry.PageCount = count;
        if (entry.Part == part)
            entry.PartTitle = Prefer(entry.PartTitle, CoreValues.Text(partTitle, 256));
    }

    private static GuideEntry? FindById(List<GuideEntry> guides, string id) =>
        guides.Find(entry => entry.AvAlias == id) ?? guides.Find(entry => entry.Id == id);

    private static bool Matches(GuideEntry entry, string id) => entry.Id == id || entry.AvAlias == id;
    private static bool IsAv(string id) => id.StartsWith("av", StringComparison.Ordinal);
    private static string? NormalizeAv(string? id) => BiliAddress.NormalizeId(id) is { } av && IsAv(av) ? av : null;
    private static string Prefer(string? value, string? fallback) => !string.IsNullOrEmpty(value) ? value : fallback ?? string.Empty;
    private static bool Contains(string? text, string query) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    private static int PageCount(BiliMetadata? metadata) => metadata?.Parts is { } parts
        ? parts.Select(part => part.Number).Where(number => number is > 0 and <= MaxParts).DefaultIfEmpty(0).Max() : 0;
    private static string PartTitle(BiliMetadata? metadata, int part) =>
        CoreValues.Text(metadata?.Parts?.FirstOrDefault(page => page.Number == part)?.Title, 256);

    private static void Touch(GuideEntry entry, DateTimeOffset now)
    {
        if (entry.UpdatedAt < now)
            entry.UpdatedAt = now;
    }

    private static void PromoteLastVideo(AppSettings settings, string id, string? alias)
    {
        if (alias is not null && settings.LastVideoId == alias)
            settings.LastVideoId = id;
    }
}

internal static class CoreValues
{
    internal static string Text(string? value, int limit)
    {
        var span = value.AsSpan().Trim();
        if (span.Length <= limit)
            return span.ToString();
        var end = char.IsHighSurrogate(span[limit - 1]) ? limit - 1 : limit;
        return span[..end].TrimEnd().ToString();
    }

    internal static bool IsValidSeconds(double value) => double.IsFinite(value) && value is >= 0 and <= 9_007_199_254_740_991d;
    internal static double Seconds(double value) => IsValidSeconds(value) ? Math.Floor(value) : 0;
}
