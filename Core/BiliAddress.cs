using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Gifa.Core;

public sealed record BiliVideo(string Id, int Part)
{
    public Uri Url => BiliAddress.VideoUrl(Id, Part);
}

public static class BiliAddress
{
    private const int MaxInputLength = 4096;
    private const int MaxCoverLength = 2048;
    private const string VideoPath = "/video/";
    private static readonly char[] AuthorityDelimiters = ['/', '?', '#'];
    private static readonly char[] TrailingPunctuation = ['.', ',', ';', '!', '?'];
    private static readonly Regex LinkPattern = new(
        """(?:[a-z][a-z0-9+.-]*:)?//[^\s<>"'\[\]{}()【】（）。，；、！？]+|(?<![a-z0-9_.%@/-])(?:[a-z0-9-]+\.)+[a-z0-9-]+/[^\s<>"'\[\]{}()【】（）。，；、！？]*""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex InlineIdPattern = new(
        """(?<![a-z0-9_])(?:bv[a-z0-9]{10}|av[0-9]+)(?![a-z0-9_])""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static string? NormalizeId(string? value)
    {
        if (value is null || value.Length > 128)
            return null;

        var id = value.AsSpan().Trim();
        if (id.Length == 12 && id.StartsWith("BV", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var character in id[2..])
            {
                if (!char.IsAsciiLetterOrDigit(character))
                    return null;
            }
            return string.Concat("BV", id[2..]);
        }

        if (!id.StartsWith("av", StringComparison.OrdinalIgnoreCase))
            return null;
        var digits = id[2..];
        foreach (var character in digits)
        {
            if (!char.IsAsciiDigit(character))
                return null;
        }
        return ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var aid) && aid != 0
            ? string.Concat("av", aid.ToString(CultureInfo.InvariantCulture))
            : null;
    }

    public static BiliVideo? Parse(string? text)
    {
        if (!IsUsableInput(text))
            return null;

        foreach (var link in Links(text!))
        {
            if (VideoFromLink(link) is { } video)
                return video;
        }
        return StandaloneVideo(text!);
    }

    internal static bool IsUsableInput(string? text) =>
        text is { Length: > 0 and <= MaxInputLength } && !string.IsNullOrWhiteSpace(text);

    internal static IEnumerable<Uri> Links(string text)
    {
        foreach (Match match in LinkPattern.Matches(text))
        {
            var raw = match.Value.TrimEnd(TrailingPunctuation);
            if (raw.StartsWith("//", StringComparison.Ordinal))
                raw = $"https:{raw}";
            else if (!raw.Contains("://", StringComparison.Ordinal))
                raw = $"https://{raw}";

            if (OfficialLink(raw, upgradeHttp: true) is { } uri)
                yield return uri;
        }
    }

    internal static BiliVideo? StandaloneVideo(string text)
    {
        if (NormalizeId(text) is { } exact)
            return new(exact, 1);

        var unlinked = LinkPattern.Replace(text, " ");
        foreach (Match match in InlineIdPattern.Matches(unlinked))
        {
            if (NormalizeId(match.Value) is { } id)
                return new(id, 1);
        }
        return null;
    }

    internal static BiliVideo? VideoFromLink(Uri url)
    {
        if (!IsVideoHost(url.Host) || !url.AbsolutePath.StartsWith(VideoPath, StringComparison.Ordinal))
            return null;

        var path = url.AbsolutePath.AsSpan(VideoPath.Length);
        if (path.EndsWith("/", StringComparison.Ordinal))
            path = path[..^1];
        if (path.Contains('/') || path.IsEmpty || !path.SequenceEqual(path.Trim()) || NormalizeId(path.ToString()) is not { } id)
            return null;

        string? page = null;
        if (url.Query.Length > 1)
        {
            foreach (var item in url.Query[1..].Split('&'))
            {
                var equals = item.IndexOf('=');
                var key = Uri.UnescapeDataString(equals < 0 ? item : item[..equals]);
                var value = equals < 0 ? string.Empty : item[(equals + 1)..];
                if (key == "p")
                    return new(id, ParsePart(value));
                if (key == "page" && page is null)
                    page = value;
            }
        }
        return new(id, ParsePart(page));
    }

    internal static bool IsShortHost(ReadOnlySpan<char> host) =>
        host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("bili2233.cn", StringComparison.OrdinalIgnoreCase);

    internal static Uri? RedirectTarget(Uri from, string location)
    {
        if (location.Length is 0 or > MaxInputLength || !CleanUrlText(location))
            return null;
        if (location.StartsWith("//", StringComparison.Ordinal))
            return OfficialLink($"https:{location}", upgradeHttp: false);

        var colon = location.IndexOf(':');
        if (colon > 0 && Uri.CheckSchemeName(location[..colon]))
            return OfficialLink(location, upgradeHttp: false);

        return Uri.TryCreate(from, location, out var target)
            ? OfficialLink(target.AbsoluteUri, upgradeHttp: false)
            : null;
    }

    internal static Uri VideoUrl(string id, int part, bool autoplay = true)
    {
        var validId = NormalizeId(id) ?? throw new ArgumentException("Invalid Bilibili video ID.", nameof(id));
        var page = Math.Max(1, part).ToString(CultureInfo.InvariantCulture);
        return new($"https://www.bilibili.com{VideoPath}{validId}/?p={page}&autoplay={(autoplay ? 1 : 0)}");
    }

    internal static string CoverUrl(string? value)
    {
        if (value is null || value.Length > MaxCoverLength)
            return string.Empty;

        var raw = value.Trim();
        if (raw.StartsWith("//", StringComparison.Ordinal))
            raw = $"https:{raw}";
        var host = Authority(raw, upgradeHttp: true, out var schemeLength);
        if (!host.EndsWith(".hdslb.com", StringComparison.OrdinalIgnoreCase) &&
            !host.EndsWith(".biliimg.com", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        foreach (var label in host.ToString().Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' ||
                !label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
                return string.Empty;
        }

        var url = CreateHttpsUri(raw, schemeLength)?.AbsoluteUri;
        return url is { Length: <= MaxCoverLength } ? url : string.Empty;
    }

    private static int ParsePart(string? value) =>
        value is not null && int.TryParse(Uri.UnescapeDataString(value), NumberStyles.None,
            CultureInfo.InvariantCulture, out var part) && part > 0 ? part : 1;

    private static bool IsVideoHost(ReadOnlySpan<char> host) =>
        host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("www.bilibili.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("m.bilibili.com", StringComparison.OrdinalIgnoreCase);

    private static Uri? OfficialLink(string raw, bool upgradeHttp)
    {
        if (raw.Length > MaxInputLength)
            return null;
        var host = Authority(raw, upgradeHttp, out var schemeLength);
        return IsVideoHost(host) || IsShortHost(host) ? CreateHttpsUri(raw, schemeLength) : null;
    }

    private static ReadOnlySpan<char> Authority(string raw, bool upgradeHttp, out int schemeLength)
    {
        schemeLength = raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 5
            : upgradeHttp && raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 4 : 0;
        if (schemeLength == 0 || !CleanUrlText(raw))
            return default;
        var authority = raw.AsSpan(schemeLength + 3);
        var delimiter = authority.IndexOfAny(AuthorityDelimiters);
        return delimiter >= 0 ? authority[..delimiter] : authority;
    }

    private static bool CleanUrlText(string text) =>
        !text.Any(character => character == '\\' || char.IsWhiteSpace(character) || char.IsControl(character));

    private static Uri? CreateHttpsUri(string raw, int schemeLength) =>
        Uri.TryCreate(schemeLength == 4 ? $"https{raw[4..]}" : raw, UriKind.Absolute, out var url) ? url : null;
}
