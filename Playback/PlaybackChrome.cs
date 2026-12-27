using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using PixelPoint = System.Drawing.Point;
using PixelRect = System.Drawing.Rectangle;

namespace Gifa.Playback;

internal sealed class PlaybackChrome : IDisposable
{
    private const string DefaultRateHint = "循环倍速：1 → 1.25 → 1.5 → 2";
    private static readonly SolidColorBrush Base = ColorBrush(0x0C0D11);
    private static readonly SolidColorBrush Bar = ColorBrush(0x14151B);
    internal static readonly SolidColorBrush Accent = ColorBrush(0x49B2FC);
    private static readonly SolidColorBrush Foreground = ColorBrush(0xECEAE6);
    private static readonly SolidColorBrush Subtle = ColorBrush(0xC6C5CC);
    private static readonly SolidColorBrush Line = ColorBrush(0xFFFFFF, 23);
    private static readonly SolidColorBrush Warning = ColorBrush(0xFF6B6B);
    private static readonly FontFamily Font = new("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
    private readonly NativeVideoWindow window;
    private readonly ResourceDictionary theme;
    private readonly ChromeSurface topHost, footerHost, stageHost, feedbackHost;
    private readonly TextBlock feedback;
    private long feedbackUntil;
    private readonly Grid topRoot, footerRoot, stageRoot, footer, grip;
    private readonly DockPanel title;
    private readonly StackPanel tools, stageActions;
    private readonly Border titleCell, address, videoGlyph, toolSeparator, footerFrame, footerLine;
    private readonly TextBlock brandName, titleText, time, stageMessage, stageHint, urlHint;
    private readonly TextBox edit;
    private readonly ComboBox parts, layouts;
    private readonly Button link, settings, minimize, maximize, close, load, play, rate, mute, retry, openBrowser, exitDual;
    private readonly PlaybackSeekBar seek = new();
    private readonly Dictionary<int, ComboBoxItem> partItems = new();
    private bool stageVisible = true;
    private bool showLayoutPicker;
    private bool playing, muted, changingChoices, maximized;
    private bool footerShown = true;
    private int activePart;
    private long lastUse = Environment.TickCount64;
    private PixelPoint? lastCursor;

    internal event Action? LauncherRequested, RateRequested, PlayRequested, MuteRequested, RetryRequested, BrowserRequested;
    internal event Action<string>? LinkRequested, LayoutRequested;
    internal event Action<int>? PartRequested;
    internal event Action<double>? SeekRequested, JumpRequested;
    internal event Action? SeekUnavailable;
    internal event Action? ExitDualRequested;
    internal bool StageVisible => stageVisible && !window.Immersive;
    internal bool IsEditing => window.Visible && !window.DualScreen && !window.PassThrough && window.IsForeground &&
        (edit.IsKeyboardFocusWithin || parts.IsKeyboardFocusWithin || layouts.IsKeyboardFocusWithin ||
            parts.IsDropDownOpen || layouts.IsDropDownOpen);

    internal PlaybackChrome(NativeVideoWindow window)
    {
        this.window = window;
        theme = (ResourceDictionary)Application.LoadComponent(new Uri(
            $"/{typeof(PlaybackChrome).Assembly.GetName().Name};component/Playback/PlaybackChromeTheme.xaml", UriKind.Relative));
        topRoot = Root(Bar);
        topRoot.RowDefinitions.Add(new() { Height = new(NativeVideoWindow.TitleHeight) });
        topRoot.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var titleBorder = new Border { BorderBrush = Line, BorderThickness = new(0, 0, 0, 1), Padding = new(10, 0, 4, 0) };
        title = new DockPanel();
        titleBorder.Child = title;
        Add(topRoot, titleBorder);
        var brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Grid { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, ClipToBounds = false };
        dot.Children.Add(new Ellipse { Fill = ColorBrush(0x49B2FC, 46), Width = 13, Height = 13, Margin = new(-3) });
        dot.Children.Add(new Ellipse { Fill = Accent, Width = 7, Height = 7 });
        brand.Children.Add(dot);
        brandName = Text("GIFA", 12, Subtle, new(7, 0, 0, 0));
        brandName.FontWeight = FontWeights.SemiBold;
        brand.Children.Add(brandName);
        titleText = Text("", 11.5, Foreground);
        titleText.TextTrimming = TextTrimming.CharacterEllipsis;
        titleCell = new Border { Child = titleText, BorderBrush = Line, Margin = new(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent };
        layouts = Select("layoutSelect", "视频小地图布局", 112);
        parts = Select("partSelect", "分 P", 150);
        layouts.Margin = parts.Margin = new(0, 0, 4, 0);
        link = CreateButton("btnLink", "换视频（粘贴链接）", "ChromeButton", Icon(LinkIcon), ToggleAddress);
        settings = CreateButton("btnSettings", "打开启动器（全部设置）", "ChromeButton", Icon(GearIcon), () => LauncherRequested?.Invoke());
        minimize = CreateButton("btnMin", "最小化", "ChromeButton", Icon(MinIcon), window.Minimize);
        maximize = CreateButton("btnMax", "最大化", "ChromeButton", Icon(MaxIcon), window.ToggleMaximize);
        close = CreateButton("btnClose", "关闭浮窗", "ChromeClose", Icon(CloseIcon), window.Dispose);
        toolSeparator = new Border { Width = 1, Height = 12, Background = Line, Margin = new(5, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        link.Margin = minimize.Margin = maximize.Margin = new(0, 0, 2, 0);
        foreach (var element in new UIElement[] { layouts, parts, link, settings, toolSeparator, minimize, maximize, close }) tools.Children.Add(element);
        DockPanel.SetDock(tools, Dock.Right);
        title.Children.Add(tools);
        title.Children.Add(brand);
        title.Children.Add(titleCell);

        address = new Border { BorderBrush = Line, BorderThickness = new(0, 0, 0, 1), Padding = new(8, 6, 8, 6) };
        var form = Columns(new(1, GridUnitType.Star), GridLength.Auto);
        address.Child = form;
        Add(topRoot, address, row: 1);
        var inputHost = new Grid();
        edit = new TextBox { Style = Style("ChromeUrl"), MaxLength = 4096, VerticalAlignment = VerticalAlignment.Center };
        Identify(edit, "urlInput", "粘贴 B 站链接 / BV 号，回车载入");
        urlHint = Text("粘贴 B 站链接 / BV 号，回车载入", 11.5, ColorBrush(0x6F6F7B), new(9, 0, 7, 0));
        urlHint.IsHitTestVisible = false;
        urlHint.TextTrimming = TextTrimming.CharacterEllipsis;
        inputHost.Children.Add(edit);
        inputHost.Children.Add(urlHint);
        Add(form, inputHost);
        edit.TextChanged += (_, _) => urlHint.Visibility = edit.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        load = CreateButton("btnLoad", "载入", "ChromePrimary", "载入", Submit);
        load.Margin = new(6, 0, 0, 0);
        Add(form, load, 1);

        footerRoot = Root(Base);
        footer = Columns(GridLength.Auto, GridLength.Auto, new(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto);
        footerFrame = new Border { Background = Bar, Child = footer, Margin = new(0, 1, 0, 0), Padding = new(8, 0, 14, 0) };
        footerRoot.Children.Add(footerFrame);
        footerLine = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Top, Background = Line, IsHitTestVisible = false };
        footerRoot.Children.Add(footerLine);
        play = CreateButton("btnPlay", "播放 / 暂停", "ChromePlay", Icon(PlayIcon, filled: true, strokeWidth: 1.2), () => PlayRequested?.Invoke());
        time = Text("00:00 / 00:00", 11, Subtle);
        Typography.SetNumeralAlignment(time, FontNumeralAlignment.Tabular);
        seek.Height = 16;
        seek.MinWidth = 30;
        seek.VerticalAlignment = VerticalAlignment.Center;
        Identify(seek, "progress", "播放进度");
        seek.SeekRequested += seconds => SeekRequested?.Invoke(seconds);
        seek.PreviewChanged += WriteTime;
        seek.SeekUnavailable += () => SeekUnavailable?.Invoke();
        rate = CreateButton("btnSpeed", DefaultRateHint, "ChromeMini", "1.0×", () => RateRequested?.Invoke());
        Typography.SetNumeralAlignment(rate, FontNumeralAlignment.Tabular);
        mute = CreateButton("btnMute", "静音", "ChromeMini", Icon(VolumeIcon), () => MuteRequested?.Invoke());
        Add(footer, play);
        Add(footer, time, 1);
        Add(footer, seek, 2);
        Add(footer, rate, 3);
        Add(footer, mute, 4);
        exitDual = CreateButton("btnExitDual", "返回普通浮窗", "ChromePrimary", "返回浮窗", () => ExitDualRequested?.Invoke());
        exitDual.Margin = new(12, 0, 0, 0);
        exitDual.Visibility = Visibility.Collapsed;
        Add(footer, exitDual, 5);
        grip = new Grid { Width = 14, Height = 14, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false };
        grip.Children.Add(new Path { Data = Geometry.Parse("M 4,10 L 10,4 M 7,14 L 14,7"), Stroke = ColorBrush(0xFFFFFF, 71), StrokeThickness = .9 });
        footerRoot.Children.Add(grip);

        var background = new RadialGradientBrush(Color.FromRgb(15, 24, 35), Color.FromRgb(10, 11, 15))
        { Center = new(.5, .42), GradientOrigin = new(.5, .42), RadiusX = .64, RadiusY = .74 };
        stageRoot = Root(background);
        var stage = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new(16, 0, 16, 0) };
        stageRoot.Children.Add(stage);
        videoGlyph = new Border
        {
            Width = 44, Height = 44, Margin = new(0, 0, 0, 6), CornerRadius = new(12), Background = ColorBrush(0x49B2FC, 41),
            Child = Icon(VideoIcon, 22, strokeWidth: 1.6, color: Accent)
        };
        stage.Children.Add(videoGlyph);
        stageMessage = Text("粘贴一个 B 站视频链接", 13, Foreground, new(0, 6, 0, 0));
        stageHint = Text("支持 BV 号、av 号、b23.tv 短链、带分 P 的链接", 11, ColorBrush(0x8E919E), new(0, 6, 0, 0));
        stageHint.TextWrapping = stageMessage.TextWrapping = TextWrapping.Wrap;
        stageHint.TextAlignment = stageMessage.TextAlignment = TextAlignment.Center;
        stage.Children.Add(stageMessage);
        stage.Children.Add(stageHint);
        stageActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 6, 0, 0), Visibility = Visibility.Collapsed };
        retry = CreateButton("btnRetry", "重试", "ChromePrimary", "重试", () => RetryRequested?.Invoke());
        openBrowser = CreateButton("btnBrowser", "在浏览器打开", "ChromeGhost", "在浏览器打开", () => BrowserRequested?.Invoke());
        openBrowser.Margin = new(6, 0, 0, 0);
        stageActions.Children.Add(retry);
        stageActions.Children.Add(openBrowser);
        stage.Children.Add(stageActions);

        parts.SelectionChanged += (_, _) =>
        {
            if (!changingChoices && parts.SelectedItem is ComboBoxItem { Tag: int number } && number != activePart)
                PartRequested?.Invoke(number);
        };
        layouts.SelectionChanged += (_, _) =>
        {
            if (!changingChoices && layouts.SelectedItem is ComboBoxItem { Tag: string id }) LayoutRequested?.Invoke(id);
        };
        foreach (var root in new[] { topRoot, footerRoot, stageRoot })
        {
            root.PreviewKeyDown += OnKey;
            root.PreviewMouseMove += (_, _) => WakeFooter();
            root.PreviewGotKeyboardFocus += (_, args) => { if (!window.IsForeground) args.Handled = true; };
        }
        feedback = Text("", 14, Foreground, new(12, 0, 12, 0));
        feedback.FontWeight = FontWeights.SemiBold;
        feedback.TextTrimming = TextTrimming.CharacterEllipsis;
        var feedbackRoot = Root(Bar);
        feedbackRoot.Children.Add(feedback);
        ChromeSurface? createdTop = null, createdFooter = null, createdStage = null;
        try
        {
            topHost = createdTop = new(window, "GIFA playback toolbar", topRoot, Bar.Color, WindowMessage);
            footerHost = createdFooter = new(window, "GIFA playback controls", footerRoot, Base.Color, WindowMessage);
            stageHost = createdStage = new(window, "GIFA playback status", stageRoot, Color.FromRgb(10, 11, 15), WindowMessage);
            feedbackHost = new(window, "GIFA playback feedback", feedbackRoot, Bar.Color, WindowMessage);
        }
        catch
        {
            createdStage?.Dispose();
            createdFooter?.Dispose();
            createdTop?.Dispose();
            throw;
        }
    }

    internal void Layout(PlaybackRects rects, bool allowStatusCover = true)
    {
        var dual = window.DualScreen;
        var width = (dual ? rects.Bottom.Width : rects.Top.Width) / rects.PixelsPerDip;
        var showLayouts = showLayoutPicker && width > 458 && layouts.Items.Count >= 2;
        var compact = width <= 458 || (showLayouts && width <= 560);
        var tight = width <= (dual ? 430 : 328);
        if (window.Maximized != maximized)
        {
            maximized = window.Maximized;
            maximize.Content = Icon(maximized ? RestoreIcon : MaxIcon);
            var label = maximized ? "还原" : "最大化";
            maximize.ToolTip = label;
            AutomationProperties.SetName(maximize, label);
        }
        exitDual.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        grip.Visibility = dual || maximized ? Visibility.Collapsed : Visibility.Visible;
        rate.Visibility = mute.Visibility = dual && width < 300 ? Visibility.Collapsed : Visibility.Visible;
        brandName.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        layouts.Visibility = showLayouts ? Visibility.Visible : Visibility.Collapsed;
        // Reserve space for the window controls even with two long drop-down labels.
        parts.MaxWidth = compact ? Math.Clamp(width - 182, 54, 96) : 150;
        UpdateTitleBorder();
        toolSeparator.Visibility = time.Visibility = tight ? Visibility.Collapsed : Visibility.Visible;
        var gap = tight ? 6 : 9;
        seek.Margin = rate.Margin = mute.Margin = new(gap, 0, 0, 0);
        time.Margin = new(gap, 0, 0, 0);
        var visible = window.Visible && !window.Immersive;
        if (!visible || window.PassThrough) CloseTransientInputs();
        topHost.Place(rects.Top, visible && !dual);
        stageHost.Place(rects.Stage, visible && stageVisible && allowStatusCover);
        footerHost.Place(rects.Bottom, visible && (!dual || footerShown), raise: dual);
        PlaceFeedback(rects);
    }

    internal void ShowFeedback(string text)
    {
        if (!window.Visible) return;
        feedback.Text = text;
        feedbackUntil = Environment.TickCount64 + 1500;
        PlaceFeedback(window.ChromeBounds);
    }

    private void PlaceFeedback(PlaybackRects rects)
    {
        if (feedbackUntil == 0) return;
        if (!window.Visible || Environment.TickCount64 >= feedbackUntil)
        {
            feedbackUntil = 0;
            feedbackHost.Place(PixelRect.Empty, false);
            return;
        }
        feedback.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var scale = rects.PixelsPerDip;
        var inset = (int)Math.Round(16 * scale);
        var width = Math.Min(rects.Stage.Width - 2 * inset, (int)Math.Ceiling(feedback.DesiredSize.Width * scale) + 2);
        var height = (int)Math.Round(34 * scale);
        feedbackHost.Place(new(rects.Stage.Left + inset, rects.Stage.Top + inset, width, height),
            rects.Stage.Height >= height + inset, raise: true);
    }

    internal void CloseTransientInputs()
    {
        parts.IsDropDownOpen = layouts.IsDropDownOpen = false;
        if (seek.IsMouseCaptured) seek.ReleaseMouseCapture();
    }

    internal void BeginLoad(string url)
    {
        edit.Text = url;
        SetAddressVisible(false);
        SetStage("正在打开 B 站播放页…", "", failed: false, canOpenBrowser: false);
        ResetSample();
    }

    internal void ShowFailure(string message, string hint, bool canOpenBrowser)
    {
        SetStage(message, hint, failed: true, canOpenBrowser);
        ResetSample();
    }

    internal void ShowMedia()
    {
        stageVisible = false;
        stageHost.Place(PixelRect.Empty, false);
    }

    private void SetStage(string message, string hint, bool failed, bool canOpenBrowser)
    {
        stageMessage.Text = message;
        stageHint.Text = hint;
        stageHint.Visibility = hint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        videoGlyph.Visibility = failed ? Visibility.Collapsed : Visibility.Visible;
        stageActions.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        openBrowser.Visibility = canOpenBrowser ? Visibility.Visible : Visibility.Collapsed;
        stageVisible = true;
    }

    internal void SetTitle(string value)
    {
        if (titleText.Text == value) return;
        titleText.Text = value;
        titleCell.ToolTip = value.Length == 0 ? null : value;
        UpdateTitleBorder();
    }

    private void UpdateTitleBorder()
    {
        var lined = brandName.Visibility == Visibility.Visible && titleText.Text.Length != 0;
        titleCell.BorderThickness = lined ? new(1, 0, 0, 0) : new(0);
        titleCell.Padding = lined ? new(9, 0, 0, 0) : new(0);
    }

    internal void SetPartOptions(IReadOnlyList<(int Number, string Label)> options, int? selected)
    {
        changingChoices = true;
        try
        {
            parts.IsDropDownOpen = false;
            parts.Items.Clear();
            partItems.Clear();
            foreach (var (number, label) in options)
            {
                if (number < 1 || partItems.ContainsKey(number)) continue;
                var prefix = $"P{number}";
                var name = label?.Trim() ?? "";
                if (name.StartsWith(prefix + " ·", StringComparison.Ordinal)) name = name[(prefix.Length + 2)..].Trim();
                else if (name == prefix) name = "";
                var display = $"{prefix}/{options.Count} {name}".TrimEnd();
                var option = Option(number, display);
                Identify(option, $"part-option-{number}", display);
                partItems.Add(number, option);
                parts.Items.Add(option);
            }
            parts.Visibility = parts.Items.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
            activePart = 0;
        }
        finally { changingChoices = false; }
        SetCurrentPart(selected ?? 1);
    }

    internal void SetCurrentPart(int number)
    {
        if (number == activePart) return;
        changingChoices = true;
        try
        {
            if (partItems.TryGetValue(activePart, out var before)) before.Content = before.ToolTip;
            activePart = number;
            if (partItems.TryGetValue(number, out var next)) next.Content = "▶ " + next.ToolTip;
            parts.SelectedItem = next;
            parts.ToolTip = next is null ? "分 P" : "当前 " + next.ToolTip;
        }
        finally { changingChoices = false; }
    }

    internal void SetLayoutOptions(IReadOnlyList<(string Id, string Name)> options, string? activeId, bool showPicker)
    {
        changingChoices = true;
        try
        {
            showLayoutPicker = showPicker;
            layouts.IsDropDownOpen = false;
            layouts.Items.Clear();
            ComboBoxItem? selected = null;
            foreach (var (id, name) in options)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                var item = Option(id, name);
                layouts.Items.Add(item);
                if (id == activeId) selected = item;
            }
            layouts.SelectedItem = selected;
            layouts.ToolTip = selected is null ? "视频小地图布局" : "视频小地图布局：" + selected.Content;
            Layout(window.ChromeBounds);
        }
        finally { changingChoices = false; }
    }

    internal void PaintSample(VideoSample sample)
    {
        if (playing != sample.Playing)
        {
            playing = sample.Playing;
            play.Content = playing ? Icon(PauseIcon, strokeWidth: 2.6) : Icon(PlayIcon, filled: true, strokeWidth: 1.2);
            if (!playing) WakeFooter();
        }
        PaintMuted(sample.Muted || sample.Volume == 0);
        WriteRate(sample.Rate);
        seek.Report(sample.Position, sample.Duration, sample.Kind == "seeked");
        WriteTime(seek.Value, seek.Maximum);
    }

    internal void PaintPreferences(double normalRate, double? temporaryRate, bool silent)
    {
        if (temporaryRate.HasValue) rate.Foreground = Accent;
        else rate.ClearValue(Control.ForegroundProperty);
        WriteRate(temporaryRate ?? normalRate);
        rate.ToolTip = temporaryRate is { } held ? $"临时 {held:0.##}× · 松开恢复 {normalRate:0.##}×" : DefaultRateHint;
        PaintMuted(silent);
    }

    private void ResetSample()
    {
        playing = false;
        play.Content = Icon(PlayIcon, filled: true, strokeWidth: 1.2);
        seek.Reset();
        WriteTime(0, 0);
        WakeFooter();
    }

    private void PaintMuted(bool value)
    {
        if (muted == value) return;
        muted = value;
        mute.Content = Icon(muted ? MuteIcon : VolumeIcon);
        if (muted) mute.Foreground = Warning;
        else mute.ClearValue(Control.ForegroundProperty);
        mute.ToolTip = muted ? "取消静音" : "静音";
        AutomationProperties.SetName(mute, (string)mute.ToolTip);
    }

    private void WriteRate(double value)
    {
        var text = value.ToString("0.0#", CultureInfo.InvariantCulture) + "×";
        if (!Equals(rate.Content, text)) rate.Content = text;
    }

    private void WriteTime(double position, double duration)
    {
        var text = $"{Format(position)} / {Format(duration)}";
        if (time.Text != text) time.Text = text;
    }

    private static string Format(double seconds)
    {
        var secondsTotal = (int)Math.Max(0, seconds);
        var hours = secondsTotal / 3600;
        var minutes = secondsTotal / 60 % 60;
        var trailing = secondsTotal % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{trailing:00}" : $"{minutes:00}:{trailing:00}";
    }

    internal void CheckIdle()
    {
        if (feedbackUntil != 0 && Environment.TickCount64 >= feedbackUntil) PlaceFeedback(window.ChromeBounds);
        if (!window.Visible || window.Immersive) return;
        if (NativeVideoWindow.GetCursor(out var cursor) && cursor != lastCursor)
        {
            lastCursor = cursor;
            if (!window.PassThrough && window.CursorInside() && window.OwnsScreenPoint(cursor)) WakeFooter();
        }
        if (!playing || seek.IsMouseCaptured || (window.DualScreen ? footerRoot.IsMouseOver : topRoot.IsMouseOver) || IsEditing ||
            window.IsForeground && footer.IsKeyboardFocusWithin) return;
        if (Environment.TickCount64 - lastUse >= 2600) SetFooter(false);
    }

    internal void WakeFooter()
    {
        lastUse = Environment.TickCount64;
        SetFooter(true);
    }

    private void SetFooter(bool show)
    {
        if (footerShown == show) return;
        footerShown = show;
        footerFrame.Opacity = show ? 1 : 0;
        footerFrame.IsHitTestVisible = show;
        footerLine.Opacity = show ? 1 : 0;
        if (window.DualScreen) footerHost.Place(window.ChromeBounds.Bottom, show && window.Visible, raise: true);
    }

    private void Submit()
    {
        var text = edit.Text.Trim();
        LinkRequested?.Invoke(text);
    }

    private void ToggleAddress() => SetAddressVisible(!address.IsVisible, focus: true);

    private void SetAddressVisible(bool show, bool focus = false)
    {
        var restore = !show && edit.IsKeyboardFocusWithin;
        address.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        window.SetAddressOpen(show);
        if (focus && show)
        {
            window.ActivateForInput();
            if (edit.Focus()) edit.SelectAll();
        }
        else if (restore && window.IsForeground) link.Focus();
    }

    private void OnKey(object sender, KeyEventArgs args)
    {
        WakeFooter();
        if (edit.IsKeyboardFocusWithin)
        {
            if (args.Key == Key.Enter) { args.Handled = true; Submit(); }
            else if (args.Key == Key.Escape) { args.Handled = true; SetAddressVisible(false); }
            if (args.Key != Key.Tab) return;
        }
        if (parts.IsDropDownOpen || layouts.IsDropDownOpen) return;
        if (args.Key == Key.Tab && (Keyboard.Modifiers & ~ModifierKeys.Shift) == 0)
        {
            var order = new Control[] { layouts, parts, link, settings, minimize, maximize, close, edit, load, retry, openBrowser, play, seek, rate, mute, exitDual }
                .Where(element => element.IsVisible && element.IsEnabled && (footerShown || !footer.IsKeyboardFocusWithin)).ToArray();
            var index = Array.FindIndex(order, element => element.IsKeyboardFocusWithin);
            if (order.Length != 0)
            {
                var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1;
                index = index < 0 ? (step == 1 ? 0 : order.Length - 1) : (index + step + order.Length) % order.Length;
                args.Handled = order[index].Focus();
            }
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None || layouts.IsKeyboardFocusWithin || seek.IsKeyboardFocusWithin) return;
        // A closed part picker can retain focus after selection. Its default Left/Right
        // changes the selected part, but these keys seek while the list is closed.
        if (args.Key is Key.Left or Key.Right)
        {
            args.Handled = true;
            JumpRequested?.Invoke(args.Key == Key.Left ? -5 : 5);
        }
        else if (args.Key == Key.Space && !parts.IsKeyboardFocusWithin && Keyboard.FocusedElement is not Button)
        {
            args.Handled = true;
            PlayRequested?.Invoke();
        }
    }

    private IntPtr WindowMessage(FrameworkElement root, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0084)
        {
            var point = NativeVideoWindow.ScreenPoint(lParam);
            if (root == feedback.Parent || window.PassThrough || window.ResizeHit(point) != 1 || root == topRoot && In(title, point) && !In(tools, point))
            {
                handled = true;
                return new(-1);
            }
        }
        if (message == 0x0021)
        {
            handled = true;
            var focusInput = root == topRoot && NativeVideoWindow.GetCursor(out var point) &&
                (In(edit, point) || In(parts, point) || In(layouts, point));
            return new(window.IsForeground || focusInput ? 1 : 3);
        }
        return IntPtr.Zero;
    }

    private static bool In(FrameworkElement element, PixelPoint point)
    {
        if (!element.IsVisible || element.ActualWidth == 0 || element.ActualHeight == 0) return false;
        var local = element.PointFromScreen(new Point(point.X, point.Y));
        return local.X >= 0 && local.Y >= 0 && local.X < element.ActualWidth && local.Y < element.ActualHeight;
    }

    private static Grid Root(Brush background)
    {
        var root = new Grid { Background = background, ClipToBounds = true, UseLayoutRounding = true, SnapsToDevicePixels = true };
        TextElement.SetFontFamily(root, Font);
        TextElement.SetForeground(root, Foreground);
        TextElement.SetFontSize(root, 12);
        TextOptions.SetTextFormattingMode(root, TextFormattingMode.Display);
        return root;
    }

    private static Grid Columns(params GridLength[] widths)
    {
        var grid = new Grid();
        foreach (var width in widths) grid.ColumnDefinitions.Add(new() { Width = width });
        return grid;
    }

    private static void Add(Grid grid, UIElement element, int column = 0, int row = 0)
    {
        Grid.SetColumn(element, column);
        Grid.SetRow(element, row);
        grid.Children.Add(element);
    }

    private Style Style(string key) => (Style)theme[key];

    private Button CreateButton(string id, string label, string style, object content, Action click)
    {
        var button = new Button { Content = content, Style = Style(style), ToolTip = label };
        Identify(button, id, label);
        button.Click += (_, _) => click();
        return button;
    }

    private ComboBox Select(string id, string label, double maxWidth)
    {
        var box = new ComboBox { MaxWidth = maxWidth, MaxDropDownHeight = 270, Visibility = Visibility.Collapsed, Style = Style("ChromeSelect"), ToolTip = label };
        Identify(box, id, label);
        return box;
    }

    private ComboBoxItem Option(object value, string caption) =>
        new() { Content = caption, ToolTip = caption, Tag = value, Style = Style("ChromeOption") };

    private static void Identify(DependencyObject element, string id, string label)
    {
        AutomationProperties.SetAutomationId(element, id);
        AutomationProperties.SetName(element, label);
    }

    private static TextBlock Text(string text, double size, Brush color, Thickness margin = default) =>
        new() { Text = text, FontSize = size, Foreground = color, VerticalAlignment = VerticalAlignment.Center, Margin = margin };

    internal static SolidColorBrush ColorBrush(uint rgb, byte alpha = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    private static Viewbox Icon(Geometry geometry, double size = 14, bool filled = false, double strokeWidth = 1.8, Brush? color = null)
    {
        var path = new Path
        {
            Data = geometry, StrokeThickness = strokeWidth, StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false
        };
        if (color is not null) path.Stroke = color;
        else path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground)) { RelativeSource = new(RelativeSourceMode.FindAncestor, typeof(Button), 1) });
        if (filled) path.SetBinding(Shape.FillProperty, new Binding(nameof(Shape.Stroke)) { Source = path });
        var canvas = new Canvas { Width = 24, Height = 24, IsHitTestVisible = false };
        canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = canvas, IsHitTestVisible = false };
    }

    private static Geometry GeometryFor(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    private static readonly Geometry LinkIcon = GeometryFor("M10 13a5 5 0 0 0 7.54 .54l3 -3a5 5 0 0 0 -7.07 -7.07l-1.72 1.71 M14 11a5 5 0 0 0 -7.54 -.54l-3 3a5 5 0 0 0 7.07 7.07l1.71 -1.71");
    private static readonly Geometry GearIcon = GeometryFor("M15 12 A3 3 0 1 1 9 12 A3 3 0 1 1 15 12 M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06 .06a2 2 0 0 1 0 2.83 2 2 0 0 1 -2.83 0l-.06 -.06a1.65 1.65 0 0 0 -1.82 -.33 1.65 1.65 0 0 0 -1 1.51V21a2 2 0 0 1 -2 2 2 2 0 0 1 -2 -2v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0 -1.82 .33l-.06 .06a2 2 0 0 1 -2.83 0 2 2 0 0 1 0 -2.83l.06 -.06a1.65 1.65 0 0 0 .33 -1.82 1.65 1.65 0 0 0 -1.51 -1H3a2 2 0 0 1 -2 -2 2 2 0 0 1 2 -2h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0 -.33 -1.82l-.06 -.06a2 2 0 0 1 0 -2.83 2 2 0 0 1 2.83 0l.06 .06a1.65 1.65 0 0 0 1.82 .33H9a1.65 1.65 0 0 0 1 -1.51V3a2 2 0 0 1 2 -2 2 2 0 0 1 2 2v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82 -.33l.06 -.06a2 2 0 0 1 2.83 0 2 2 0 0 1 0 2.83l-.06 .06a1.65 1.65 0 0 0 -.33 1.82V9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 0 1 2 2 2 2 0 0 1 -2 2h-.09a1.65 1.65 0 0 0 -1.51 1z");
    private static readonly Geometry MinIcon = GeometryFor("M6 12.5h12");
    private static readonly Geometry MaxIcon = GeometryFor("M5 5H19V19H5Z");
    private static readonly Geometry RestoreIcon = GeometryFor("M5 9H15V19H5Z M9 6V5H19V15H18");
    private static readonly Geometry CloseIcon = GeometryFor("M6.5 6.5l11 11 M17.5 6.5l-11 11");
    private static readonly Geometry PlayIcon = GeometryFor("M8 5v14l11 -7z");
    private static readonly Geometry PauseIcon = GeometryFor("M8.5 5.5v13 M15.5 5.5v13");
    private static readonly Geometry VolumeIcon = GeometryFor("M4 9v6h4l5 4V5L8 9z M17 9a4 4 0 0 1 0 6 M19.5 6.5a7.5 7.5 0 0 1 0 11");
    private static readonly Geometry MuteIcon = GeometryFor("M4 9v6h4l5 4V5L8 9z M17 9.5l4.5 5 M21.5 9.5l-4.5 5");
    private static readonly Geometry VideoIcon = GeometryFor("M5 5H14 A2 2 0 0 1 16 7V17 A2 2 0 0 1 14 19H5 A2 2 0 0 1 3 17V7 A2 2 0 0 1 5 5 z M16 10l5 -3v10l-5 -3z");

    public void Dispose()
    {
        CloseTransientInputs();
        stageHost.Dispose();
        feedbackHost.Dispose();
        footerHost.Dispose();
        topHost.Dispose();
    }

    private sealed class ChromeSurface : IDisposable
    {
        internal delegate IntPtr MessageHandler(FrameworkElement root, int message, IntPtr wParam, IntPtr lParam, ref bool handled);
        private readonly HwndSource source;
        private PixelRect bounds;
        private bool shown;

        internal ChromeSurface(NativeVideoWindow parent, string title, FrameworkElement root, Color background, MessageHandler message)
        {
            source = new HwndSource(new HwndSourceParameters(title, 1, 1)
            {
                ParentWindow = parent.Handle,
                WindowStyle = 0x40000000 | 0x04000000,
                HwndSourceHook = (IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                    message(root, msg, wParam, lParam, ref handled)
            });
            try
            {
                source.CompositionTarget.BackgroundColor = background;
                source.RootVisual = new AdornerDecorator { Child = root };
            }
            catch { source.Dispose(); throw; }
        }

        internal void Place(PixelRect next, bool show, bool raise = false)
        {
            show = show && next.Width > 0 && next.Height > 0;
            if (shown == show && (!show || bounds == next && !raise)) return;
            SetWindowPos(source.Handle, IntPtr.Zero, next.X, next.Y, next.Width, next.Height,
                (raise ? 0x10u : 0x14u) | (!show ? 0x0083u : shown ? 0 : 0x0040u));
            shown = show;
            bounds = next;
        }

        public void Dispose() => source.Dispose();

        [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int left, int top, int width, int height, uint flags);
    }
}
