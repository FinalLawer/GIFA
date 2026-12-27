using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Gifa.Core;

public sealed record WindowBounds(double X, double Y, double Width, double Height);

[JsonConverter(typeof(JsonStringEnumConverter<LauncherCloseAction>))]
public enum LauncherCloseAction { Ask, HideToTray, Exit }

public sealed class AppSettings
{
    public List<GuideEntry> Guides { get; set; } = [];
    public List<GuideFolder> GuideFolders { get; set; } = [];
    public string? LastVideoId { get; set; }
    public int LastPart { get; set; } = 1;
    public string LastTitle { get; set; } = string.Empty;
    public string LastCover { get; set; } = string.Empty;
    public int LastPageCount { get; set; }
    public DateTimeOffset LastWatchedAt { get; set; }
    public bool LightTheme { get; set; }
    public bool SidebarExpanded { get; set; }
    public bool ElevationHintSeen { get; set; }
    public LauncherCloseAction CloseAction { get; set; } = LauncherCloseAction.Ask;
    public bool ResumeOnLaunch { get; set; } = true;
    public bool Pinned { get; set; } = true;
    public bool ClickThrough { get; set; }
    public bool HoverFade { get; set; } = true;
    public bool LeanPage { get; set; }
    public double Volume { get; set; } = .6;
    public bool Muted { get; set; } = true;
    public double Rate { get; set; } = 1;
    public double HoldRate { get; set; } = 2;
    public double Opacity { get; set; } = 1;
    public bool EnableDanmaku { get; set; }
    public bool EnableSubtitle { get; set; }
    public bool EnableBearing { get; set; }
    public bool EnableViewBearing { get; set; }
    public bool ShowBearingLayoutPicker { get; set; } = true;
    public bool EnableFollow { get; set; }
    public string LanRole { get; set; } = "local";
    public string LanAddress { get; set; } = "";
    public string ScreenMode { get; set; } = "single";
    public string GameScreen { get; set; } = "";
    public string VideoScreen { get; set; } = "";
    public bool HideOnGameExit { get; set; }
    public bool GameOnlyHotkeys { get; set; }
    public int ForwardSeconds { get; set; } = 5;
    public int BackSeconds { get; set; } = 5;
    public bool EnableGamepad { get; set; }
    public bool EnableAutoStory { get; set; }
    internal const double MinimumDanmakuSpeed = .5;
    internal const double MaximumDanmakuSpeed = 2;
    public double DanmakuOpacity { get; set; } = .8;
    public double DanmakuScale { get; set; } = 1;
    public double DanmakuSpeed { get; set; } = 1;
    internal const double MinimumDanmakuCoverage = .10;
    internal const double MaximumDanmakuCoverage = 1;
    internal const double DefaultDanmakuCoverage = .62;
    public double DanmakuCoverage { get; set; } = DefaultDanmakuCoverage;

    internal static double NormalizeDanmakuCoverage(double value) => double.IsFinite(value)
        ? Math.Clamp(value, MinimumDanmakuCoverage, MaximumDanmakuCoverage) : DefaultDanmakuCoverage;
    public Dictionary<string, string> Shortcuts { get; set; } = new(StringComparer.Ordinal);
    public WindowBounds? PlayerBounds { get; set; }

    internal AppSettings Copy() => (AppSettings)MemberwiseClone();
}
