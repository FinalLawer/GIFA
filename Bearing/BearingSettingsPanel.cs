using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Gifa.Core;
using Gifa.UI;
using Microsoft.Win32;

namespace Gifa.Bearing;

internal sealed class BearingSettingsPanel : StackPanel
{
    private enum NameMode { None, Create, Rename }

    private readonly BearingLayer layer;
    private readonly AppSettings settings;
    private readonly BearingPreferences preferences;
    private readonly CheckBox arrow, view;
    private readonly StackPanel videoControls = new(), placementControls = new();
    private readonly TextBlock arrowHint = SettingsRows.Text("", muted: true, size: 12);
    private readonly TextBlock viewHint = SettingsRows.Text("", muted: true, size: 12);
    private readonly ComboBox presets = new()
    {
        Width = 248,
        MinHeight = 31,
        DisplayMemberPath = nameof(BearingPreset.Name),
        SelectedValuePath = nameof(BearingPreset.Id)
    };
    private readonly TextBox name = new() { Width = 248, MinHeight = 31, MaxLength = 40, Tag = "布局名称或 UP 主昵称" };
    private readonly TextBlock detail = SettingsRows.Text(string.Empty, muted: true, size: 12);
    private readonly Slider size = new()
    {
        Minimum = MarkerPlacement.MinRadius,
        Maximum = MarkerPlacement.MaxRadius,
        SmallChange = 5,
        LargeChange = 15,
        TickFrequency = 5,
        IsSnapToTickEnabled = true
    };
    private readonly TextBlock sizeValue = SettingsRows.Text(string.Empty, muted: true, size: 12);
    private readonly WrapPanel nameForm = new() { Visibility = Visibility.Collapsed };
    private readonly Button autoVideo, autoGame, compatibleGame;
    private CancellationTokenSource? pendingGame;
    private readonly TextBlock gameHint = SettingsRows.Text("10 秒内切回原神。默认取一帧原神窗口，仅分析左上角，不保存。", muted: true, size: 12);
    private readonly Button add, rename, calibrate, remove, makeDefault, submitName, cancelName, recenter, dump, openDump, place;
    private NameMode nameMode;
    private string? namePresetId, exportFolder;
    private bool refreshing, editing, exporting, resizing, resizePending;

    internal BearingSettingsPanel(BearingLayer layer, AppSettings settings, BearingPreferences preferences)
    {
        this.layer = layer;
        this.settings = settings;
        this.preferences = preferences;

        Children.Add(videoControls);
        videoControls.Children.Add(SettingsRows.Heading("攻略里的小地图", SettingsIcon.Target));
        var picker = new WrapPanel();
        var pickerLabel = SettingsRows.Text("视频布局");
        pickerLabel.FontWeight = FontWeights.Medium;
        AddToRow(picker, pickerLabel, gap: 11);
        AddToRow(picker, presets);
        AutomationProperties.SetLabeledBy(presets, pickerLabel);
        presets.SelectionChanged += (_, _) =>
        {
            if (refreshing || presets.SelectedValue is not string id) return;
            HideNameForm();
            layer.UsePreset(id);
        };
        makeDefault = Button("设为启动默认", () =>
        {
            preferences.SetDefault();
            layer.PresetChanged("已设置启动默认布局。", reset: false);
        });
        AddToRow(picker, makeDefault);
        videoControls.Children.Add(picker);

        var actions = new WrapPanel();
        autoVideo = Button("自动标定视频", () => _ = AutoVideoAsync());
        AddToRow(actions, autoVideo);
        add = Button("新增布局", () => ShowNameForm(NameMode.Create));
        calibrate = Button("调整范围", () => _ = EditRoiAsync());
        rename = Button("重命名", () => ShowNameForm(NameMode.Rename));
        remove = Button("删除布局", Remove, style: "DangerButton");
        foreach (var button in new[] { add, calibrate, rename, remove }) AddToRow(actions, button);
        videoControls.Children.Add(actions);

        AutomationProperties.SetName(name, "布局名称");
        name.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter) { SubmitName(); args.Handled = true; }
            else if (args.Key == Key.Escape && !editing) { HideNameForm(); add.Focus(); args.Handled = true; }
        };
        submitName = Button("去框选", SubmitName);
        cancelName = Button("取消", () => { HideNameForm(); add.Focus(); }, style: "QuietButton");
        foreach (var element in new FrameworkElement[] { name, submitName, cancelName }) AddToRow(nameForm, element);
        videoControls.Children.Add(nameForm);
        detail.Margin = new Thickness(0, 8, 0, 0);
        AutomationProperties.SetLiveSetting(detail, AutomationLiveSetting.Polite);
        videoControls.Children.Add(detail);

        var tools = new StackPanel();
        var toolActions = new WrapPanel();
        recenter = Button("重新对准圆心", () =>
        {
            if (preferences.Active.BuiltIn) ShowNameForm(NameMode.Create);
            else _ = EditRoiAsync();
        });
        recenter.ToolTip = "打开手动标定，不会自动识别圆心。内置布局会另存为新布局。";
        dump = Button("抓一帧核对", () => _ = ExportCropAsync());
        dump.ToolTip = "导出当前识别使用的 96 × 96 视频小地图裁片。";
        openDump = Button("打开导出位置", OpenExportFolder);
        foreach (var button in new[] { recenter, dump, openDump }) AddToRow(toolActions, button, top: 5);
        tools.Children.Add(toolActions);
        var disclosure = SettingsRows.Details("识别工具", tools);
        disclosure.Margin = new Thickness(0, 8, 0, 0);
        videoControls.Children.Add(disclosure);

        var markerHeading = SettingsRows.Heading("游戏里的标记", SettingsIcon.Compass);
        markerHeading.Margin = new Thickness(0, 20, 0, 0);
        Children.Add(markerHeading);
        Children.Add(SettingsRows.SwitchRow("显示方位箭头", arrowHint, out var arrowSwitch));
        Children.Add(SettingsRows.SwitchRow("显示镜头朝向绿弧", viewHint, out var viewSwitch));
        (arrow, view) = (arrowSwitch, viewSwitch);
        arrow.Click += (_, _) => ChangeOptions();
        view.Click += (_, _) => ChangeOptions();

        var sizeControl = new DockPanel { Width = 210 };
        sizeValue.Width = 41;
        sizeValue.TextAlignment = TextAlignment.Right;
        sizeValue.VerticalAlignment = VerticalAlignment.Center;
        sizeValue.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(sizeValue, Dock.Right);
        sizeControl.Children.Add(sizeValue);
        sizeControl.Children.Add(size);
        AutomationProperties.SetName(size, "标记大小（像素）");
        size.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => resizing = true));
        size.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => FinishResize()));
        size.ValueChanged += (_, args) =>
        {
            if (refreshing) return;
            var radius = (int)Math.Round(args.NewValue);
            ShowSize(radius);
            resizePending = resizing;
            layer.ResizeMarker(radius, persist: !resizing);
        };
        SizeChanged += (_, args) =>
        {
            if (!args.WidthChanged) return;
            double width = args.NewSize.Width;
            sizeControl.Width = Math.Clamp(width * .52, 80, width >= 748 ? 340 : 210);
        };
        Children.Add(placementControls);
        placementControls.Children.Add(SettingsRows.Row("标记大小", sizeControl));
        place = Button("摆放方位标记 ›", Place, small: false);
        AutomationProperties.SetName(place, "摆放方位标记");
        autoGame = Button("自动对齐游戏", () => _ = AutoGameAsync(false), small: false);
        compatibleGame = Button("兼容取样", () => _ = AutoGameAsync(true), style: "QuietButton", small: false);
        compatibleGame.ToolTip = "窗口捕获不受支持时使用。请移开左上角悬浮窗，再切回原神。";
        var placement = new WrapPanel();
        AddToRow(placement, autoGame);
        AddToRow(placement, compatibleGame);
        AddToRow(placement, place);
        placementControls.Children.Add(placement);
        placementControls.Children.Add(gameHint);
        IsVisibleChanged += (_, _) => { if (!IsVisible) pendingGame?.Cancel(); };

        Loaded += (_, _) => { layer.LayoutChanged += Refresh; Refresh(); };
        Unloaded += (_, _) => { layer.LayoutChanged -= Refresh; FinishResize(); };
        Refresh();
    }

    private void ChangeOptions()
    {
        settings.EnableBearing = arrow.IsChecked == true;
        settings.EnableViewBearing = view.IsChecked == true;
        layer.OptionsChanged();
    }

    private void Refresh()
    {
        videoControls.Visibility = layer.LanClient ? Visibility.Collapsed : Visibility.Visible;
        placementControls.Visibility = layer.LanHost ? Visibility.Collapsed : Visibility.Visible;
        if (layer.LanHost) pendingGame?.Cancel();
        arrowHint.Text = layer.LanHost ? "识别攻略角色的朝向并发送到游戏端。" :
            layer.LanClient ? "显示播放端识别的角色朝向。" : "显示攻略角色的朝向。关掉时停止识别角色箭头。";
        viewHint.Text = layer.LanHost ? "识别攻略镜头的朝向并发送到游戏端。" :
            layer.LanClient ? "显示播放端识别的镜头朝向。" : "从视频小地图识别镜头朝向，关掉时停止扇形扫描。";
        refreshing = true;
        arrow.IsChecked = settings.EnableBearing;
        view.IsChecked = settings.EnableViewBearing;
        size.Value = preferences.Placement.Radius;
        ShowSize(preferences.Placement.Radius);
        refreshing = false;
        RefreshLayout();
    }

    private void RefreshLayout()
    {
        var preset = preferences.Active;
        if (nameMode != NameMode.None && namePresetId != preset.Id) HideNameForm();
        refreshing = true;
        presets.ItemsSource = preferences.Presets.ToArray();
        presets.SelectedValue = preset.Id;
        refreshing = false;
        detail.Text = $"{(preset.BuiltIn ? "内置 · " : "")}圆心 {preset.Roi.CenterX:P2} / {preset.Roi.CenterY:P2}，半径为视频宽度的 {preset.Roi.Radius:P2}。";
        RefreshAvailability();
    }

    private void RefreshAvailability()
    {
        var preset = preferences.Active;
        bool busy = editing || exporting || layer.IsPlacingMarker;
        bool isDefault = preset.Id == preferences.DefaultId;
        place.IsEnabled = size.IsEnabled = !busy;
        autoVideo.IsEnabled = !busy && preferences.CanCreate;
        autoVideo.ToolTip = preferences.CanCreate ? "播放时对比多帧，暂停时检查当前画面。确认后另存为新布局。" : "布局数量已达上限，请先移除不用的自定义布局。";
        autoGame.IsEnabled = !busy || pendingGame != null;
        compatibleGame.IsEnabled = !busy;
        makeDefault.Content = isDefault ? "启动默认布局" : "设为启动默认";
        makeDefault.IsEnabled = !busy && !isDefault;
        calibrate.IsEnabled = rename.IsEnabled = remove.IsEnabled = !busy && !preset.BuiltIn;
        add.IsEnabled = !busy && preferences.CanCreate;
        recenter.IsEnabled = !busy && (!preset.BuiltIn || preferences.CanCreate);
        dump.IsEnabled = !busy;
        openDump.IsEnabled = !busy && exportFolder is not null;
        openDump.ToolTip = exportFolder;
        presets.IsEnabled = !busy;
        name.IsEnabled = submitName.IsEnabled = cancelName.IsEnabled = !busy;
    }

    private void ShowNameForm(NameMode next)
    {
        nameMode = next;
        namePresetId = preferences.Active.Id;
        name.Text = next == NameMode.Rename ? preferences.Active.Name : string.Empty;
        submitName.Content = next == NameMode.Rename ? "保存名称" : "去框选";
        nameForm.Visibility = Visibility.Visible;
        name.Focus();
        name.SelectAll();
    }

    private void HideNameForm()
    {
        nameMode = NameMode.None;
        namePresetId = null;
        nameForm.Visibility = Visibility.Collapsed;
    }

    private void SubmitName()
    {
        if (editing || exporting || nameMode == NameMode.None || namePresetId != preferences.Active.Id) return;
        var input = string.Join(' ', name.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (input.Length is < 1 or > 40 || input.Any(char.IsControl) || preferences.Presets.Any(item =>
            (nameMode != NameMode.Rename || item.Id != namePresetId) && string.Equals(item.Name, input, StringComparison.OrdinalIgnoreCase)))
        {
            detail.Text = "请输入 1–40 字且不重复的布局名称。";
            name.Focus();
            return;
        }
        if (nameMode == NameMode.Create) { _ = EditRoiAsync(input); return; }
        if (!preferences.Rename(input)) return;
        HideNameForm();
        layer.PresetChanged("已重命名布局。", reset: false);
        rename.Focus();
    }

    private void Remove()
    {
        if (Window.GetWindow(this) is not { } owner || preferences.Active.BuiltIn) return;
        if (MessageBox.Show(owner, $"删除布局「{preferences.Active.Name}」？", "删除布局", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes || !preferences.RemoveActive()) return;
        HideNameForm();
        layer.PresetChanged("已删除布局。", reset: true);
    }

    private async Task AutoVideoAsync()
    {
        if (editing || exporting || Window.GetWindow(this) is not { } owner) return;
        HideNameForm();
        editing = true;
        RefreshAvailability();
        var active = preferences.Active;
        detail.Text = "正在检查小地图圆心和边缘…";
        try
        {
            var match = await layer.FindVideoMapAsync();
            if (!IsVisible || !owner.IsVisible || preferences.Active != active) { RefreshLayout(); return; }
            if (match == null || !layer.StillCurrent(match))
            {
                detail.Text = "未找到稳定的小地图。请保持播放窗可见，暂停在清晰的探索画面后重试，或新增布局手动框选。";
                return;
            }
            var dialog = new BearingRoiEditor(owner, match.Roi, match.Frame, match.Width, match.Height,
                roi => layer.CalibrationFrameAsync(roi), match.Area);
            if (dialog.ShowDialog() != true) { RefreshLayout(); return; }
            if (!layer.StillCurrent(match) || preferences.Active != active)
            {
                detail.Text = "视频或布局已变化，本次未保存。请重新标定。";
                return;
            }
            var name = Enumerable.Range(1, 100).Select(i => $"自动标定 {i}")
                .First(n => !preferences.Presets.Any(p => p.Name == n));
            if (preferences.Create(name, dialog.Roi)) layer.PresetChanged($"已保存「{name}」，可重命名。", true);
            else detail.Text = "布局已满或参数无效，本次未保存。";
        }
        catch (InvalidOperationException) { detail.Text = "无法打开标定预览，请重试。"; }
        finally { editing = false; RefreshAvailability(); }
    }

    private async Task AutoGameAsync(bool compatibility)
    {
        if (pendingGame != null) { pendingGame.Cancel(); return; }
        if (editing || exporting || layer.IsPlacingMarker || Window.GetWindow(this) is not { } owner) return;
        FinishResize();
        using var cancel = new CancellationTokenSource();
        pendingGame = cancel;
        editing = true;
        autoGame.Content = "取消取样";
        RefreshAvailability();
        try
        {
            var mode = compatibility ? "兼容取样" : "窗口取样";
            var point = await layer.FindGameMapAsync(seconds => gameHint.Text = seconds > 0
                ? $"{mode} · 请切到原神探索画面，剩余 {seconds} 秒。"
                : $"{mode} · 正在对齐，请保持窗口不动。", compatibility, cancel.Token);
            if (!IsVisible || !owner.IsVisible || cancel.IsCancellationRequested) return;
            gameHint.Text = "请点「锁定位置」或「取消」，也可点击圆环后按 Enter 或 Esc。";
            layer.PlaceMarker(owner, () => { gameHint.Text = "再次标定时请在 10 秒内切回原神。画面不保存。"; Refresh(); }, point);
        }
        catch (OperationCanceledException) { gameHint.Text = "已取消，保留原标记位置。"; }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException or
            System.Runtime.InteropServices.ExternalException or TimeoutException or NotSupportedException)
        {
            if (!IsVisible || !owner.IsVisible || cancel.IsCancellationRequested) return;
            var reason = error switch
            {
                UnauthorizedAccessException or { HResult: unchecked((int)0x80070005) } => "没有读取游戏窗口的权限。请检查 Windows 屏幕捕获权限，或手动摆放。",
                TimeoutException => "取样超时。请保持探索画面可见，或试用兼容取样。",
                InvalidOperationException => error.Message,
                _ => "当前系统无法捕获游戏窗口。可试用兼容取样或手动摆放。"
            };
            gameHint.Text = (compatibility ? "兼容取样" : "窗口取样") + " · " + reason;
            layer.ReportAlignmentError(gameHint.Text);
        }
        finally
        {
            pendingGame = null;
            autoGame.Content = "自动对齐游戏";
            editing = false;
            RefreshAvailability();
        }
    }

    private async Task EditRoiAsync(string? newName = null)
    {
        if (editing || exporting || Window.GetWindow(this) is not { } owner) return;
        if (newName is null) HideNameForm();
        editing = true;
        RefreshAvailability();
        try
        {
            var active = preferences.Active;
            var (frame, width, height, _) = await layer.CalibrationFrameAsync();
            if (!owner.IsVisible || preferences.Active != active) return;
            var dialog = new BearingRoiEditor(owner, active.Roi, frame, width, height, roi => layer.CalibrationFrameAsync(roi));
            if (dialog.ShowDialog() != true || preferences.Active != active) return;
            var changed = newName is not null ? preferences.Create(newName, dialog.Roi) : preferences.SetRoi(dialog.Roi);
            if (changed)
            {
                HideNameForm();
                layer.PresetChanged("已保存视频小地图标定。", reset: true);
            }
            else detail.Text = "布局无法保存：请检查名称及圆心、半径取值。";
        }
        finally
        {
            editing = false;
            RefreshAvailability();
        }
    }

    private void ShowSize(int radius)
    {
        sizeValue.Text = radius.ToString(CultureInfo.CurrentCulture);
        size.ToolTip = radius is < 60 or > 240 ? $"原保存值为 {radius}；调整后使用 60–240 像素。" : "屏幕像素";
    }

    private void FinishResize()
    {
        resizing = false;
        if (!resizePending) return;
        resizePending = false;
        layer.ResizeMarker(preferences.Placement.Radius, persist: true);
    }

    private void Place()
    {
        if (editing || exporting || layer.IsPlacingMarker || Window.GetWindow(this) is not { } owner) return;
        FinishResize();
        layer.PlaceMarker(owner, Refresh);
        RefreshAvailability();
    }

    private async Task ExportCropAsync()
    {
        if (editing || exporting || Window.GetWindow(this) is not { } owner) return;
        if (!settings.EnableBearing && !settings.EnableViewBearing)
        {
            detail.Text = "请先开启方位箭头或镜头朝向绿弧，再抓取视频小地图。";
            return;
        }
        exporting = true;
        RefreshAvailability();
        try
        {
            detail.Text = "正在抓取视频小地图裁片…";
            var result = await layer.RecognitionCropAsync();
            if (!owner.IsVisible) return;
            if (result is not { } frame)
            {
                detail.Text = "当前视频裁片不可读。请播放含小地图的片段并确认布局圆心未贴近边缘。";
                return;
            }
            var dialog = new SaveFileDialog
            {
                Title = "保存视频小地图识别裁片",
                Filter = "PNG 图片 (*.png)|*.png",
                DefaultExt = ".png",
                AddExtension = true,
                OverwritePrompt = false,
                FileName = $"gifa-crop-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.png"
            };
            if (exportFolder is not null) dialog.InitialDirectory = exportFolder;
            if (dialog.ShowDialog(owner) != true) { detail.Text = "已取消导出。"; return; }
            if (File.Exists(dialog.FileName)) { detail.Text = "已有同名文件，未覆盖；请选择另一个文件名。"; return; }
            SavePng(frame, dialog.FileName);
            exportFolder = Path.GetDirectoryName(dialog.FileName);
            detail.Text = $"已导出视频小地图裁片：{Path.GetFileName(dialog.FileName)}（{frame.Edge} × {frame.Edge}）。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            detail.Text = "未能保存裁片。请确认所选目录可写，且没有同名文件。";
        }
        finally
        {
            exporting = false;
            RefreshAvailability();
        }
    }

    private static void SavePng(RgbaSquare frame, string destination)
    {
        var pixels = new byte[frame.Edge * frame.Edge * 4];
        for (int row = 0; row < frame.Edge; row++)
            for (int column = 0; column < frame.Edge; column++)
            {
                int source = frame.At(column, row);
                int target = (row * frame.Edge + column) * 4;
                pixels[target] = frame.Pixels[source + 2];
                pixels[target + 1] = frame.Pixels[source + 1];
                pixels[target + 2] = frame.Pixels[source];
                pixels[target + 3] = frame.Pixels[source + 3];
            }
        var bitmap = BitmapSource.Create(frame.Edge, frame.Edge, 96, 96, PixelFormats.Bgra32, null, pixels, frame.Edge * 4);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        png.Save(file);
    }

    private void OpenExportFolder()
    {
        if (exportFolder is not { } path || !Directory.Exists(path)) { detail.Text = "导出目录已不存在。"; return; }
        try { using var explorer = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        { detail.Text = $"无法打开导出目录：{path}"; }
    }

    private static Button Button(string text, Action click, string? style = null, bool small = true)
    {
        var button = SettingsRows.Button(text, small, style);
        button.Click += (_, _) => click();
        return button;
    }

    private static void AddToRow(WrapPanel row, FrameworkElement item, double gap = 7, double top = 8)
    {
        item.Margin = new Thickness(0, top, gap, 0);
        item.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(item);
    }
}
