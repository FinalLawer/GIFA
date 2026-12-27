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
    private readonly GroupBox videoSection, gameSection, markerSection;
    private readonly TextBlock lanHint = SettingsRows.Text("", muted: true, size: 12);
    private readonly TextBlock arrowHint = SettingsRows.Text("", muted: true, size: 12);
    private readonly TextBlock viewHint = SettingsRows.Text("", muted: true, size: 12);
    private readonly ComboBox presets = new()
    {
        Width = 200, MinHeight = 31, DisplayMemberPath = nameof(BearingPreset.Name), SelectedValuePath = nameof(BearingPreset.Id)
    };
    private readonly TextBox name = new() { Width = 248, MinHeight = 31, MaxLength = 40, Tag = "布局名称或 UP 主昵称" };
    private readonly TextBlock detail = SettingsRows.Text("", size: 12);
    private readonly TextBlock geometry = SettingsRows.Text("", muted: true, size: 12);
    private readonly Slider size = new()
    {
        Minimum = MarkerPlacement.MinRadius, Maximum = MarkerPlacement.MaxRadius, SmallChange = 5, LargeChange = 15, TickFrequency = 5, IsSnapToTickEnabled = true
    };
    private readonly TextBlock sizeValue = SettingsRows.Text(string.Empty, muted: true, size: 12);
    private readonly WrapPanel nameForm = new() { Visibility = Visibility.Collapsed };
    private readonly Button autoVideo, autoGame, compatibleGame, remember;
    private CancellationTokenSource? pendingGame;
    private const string GameInstructions = "开始后 10 秒内切回原神。圆环对准小地图后，选择「锁定位置」。";
    private readonly TextBlock gameHint = SettingsRows.Text(GameInstructions, size: 12);
    private readonly Button add, rename, calibrate, remove, makeDefault, submitName, cancelName, recenter, dump, openDump, place;
    private NameMode nameMode;
    private string? namePresetId, exportFolder;
    private bool refreshing, editing, exporting, resizing, resizePending;

    internal BearingSettingsPanel(BearingLayer layer, AppSettings settings, BearingPreferences preferences)
    {
        this.layer = layer;
        this.settings = settings;
        this.preferences = preferences;

        var videoControls = new StackPanel();
        videoSection = Section("攻略小地图", "video", videoControls);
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
        var showLayoutPicker = SettingsRows.Switch("浮窗显示 UP 主切换");
        showLayoutPicker.IsChecked = settings.ShowBearingLayoutPicker;
        showLayoutPicker.Checked += (_, _) => layer.SetLayoutPickerVisible(true);
        showLayoutPicker.Unchecked += (_, _) => layer.SetLayoutPickerVisible(false);
        AddToRow(picker, showLayoutPicker);
        autoVideo = Button("自动识别", () => _ = AutoVideoAsync(), small: false);
        AddToRow(picker, autoVideo);
        remember = Button("为本攻略记住", () => layer.UsePreset(preferences.Active.Id), small: false);
        remember.ToolTip = "下次打开这条攻略的任意分 P，优先用这个布局。";
        AddToRow(picker, remember);
        videoControls.Children.Add(picker);
        detail.Margin = new Thickness(0, 7, 0, 4);
        AutomationProperties.SetLiveSetting(detail, AutomationLiveSetting.Polite);
        videoControls.Children.Add(detail);

        var manage = new StackPanel();
        var actions = new WrapPanel();
        add = Button("新增布局", () => ShowNameForm(NameMode.Create));
        calibrate = Button("调整范围", () => _ = EditRoiAsync());
        rename = Button("重命名", () => ShowNameForm(NameMode.Rename));
        remove = Button("删除布局", Remove, style: "DangerButton");
        makeDefault = Button("设为启动默认", () =>
        {
            preferences.SetDefault();
            layer.PresetChanged("已设置启动默认布局。", reset: false);
        });
        makeDefault.ToolTip = "攻略没有记住的布局和对应的作者布局时，使用启动默认布局。";
        foreach (var button in new[] { add, calibrate, rename, makeDefault, remove }) AddToRow(actions, button);
        manage.Children.Add(actions);

        AutomationProperties.SetName(name, "布局名称");
        name.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter) { SubmitName(); args.Handled = true; }
            else if (args.Key == Key.Escape && !editing) { HideNameForm(); add.Focus(); args.Handled = true; }
        };
        submitName = Button("去框选", SubmitName);
        cancelName = Button("取消", () => { HideNameForm(); add.Focus(); }, style: "QuietButton");
        foreach (var element in new FrameworkElement[] { SettingsRows.Text("布局名称"), name, submitName, cancelName }) AddToRow(nameForm, element);
        manage.Children.Add(nameForm);

        var toolActions = new WrapPanel();
        recenter = Button("重新对准圆心", () =>
        {
            if (preferences.Active.BuiltIn) ShowNameForm(NameMode.Create);
            else _ = EditRoiAsync();
        });
        recenter.ToolTip = "手动调整圆心。内置布局会另存为新布局。";
        dump = Button("导出识别截图", () => _ = ExportCropAsync());
        dump.ToolTip = "只导出用于识别方向的 96 × 96 像素视频区域。";
        openDump = Button("打开导出文件夹", OpenExportFolder);
        geometry.Margin = new Thickness(0, 8, 0, 0);
        manage.Children.Add(geometry);
        foreach (var button in new[] { recenter, dump, openDump }) AddToRow(toolActions, button, top: 5);
        manage.Children.Add(toolActions);
        videoControls.Children.Add(SettingsRows.Details("手动框选与布局管理", manage));

        var placementControls = new StackPanel();
        gameSection = Section("游戏小地图", "player", placementControls);
        autoGame = Button("自动对齐游戏", () => _ = AutoGameAsync(false), style: "PrimaryButton", small: false);
        autoGame.ToolTip = "从原神窗口取一帧，只分析左上角，不保存画面。";
        place = Button("手动摆放", Place, small: false);
        place.ToolTip = "拖动圆环对准游戏小地图，用滚轮调整大小。";
        var placement = new WrapPanel();
        AddToRow(placement, autoGame);
        AddToRow(placement, place);
        placementControls.Children.Add(placement);
        gameHint.Margin = new Thickness(0, 7, 0, 4);
        placementControls.Children.Add(gameHint);
        var fineTune = new StackPanel();
        compatibleGame = Button("兼容取样", () => _ = AutoGameAsync(true), small: false);
        fineTune.Children.Add(SettingsRows.Row("自动对齐读不到窗口时", compatibleGame, "移开遮住小地图的浮窗，再切回原神。"));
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
        fineTune.Children.Add(SettingsRows.Row("标记半径（像素）", sizeControl));
        placementControls.Children.Add(SettingsRows.Details("兼容取样与标记大小", fineTune));
        IsVisibleChanged += (_, _) => { if (!IsVisible) pendingGame?.Cancel(); };

        var markers = new StackPanel();
        markerSection = Section("跟跑与方向", "bearing", markers);
        lanHint.Margin = new Thickness(0, 7, 0, 4);
        markers.Children.Add(lanHint);
        markers.Children.Add(followPanel);
        AddFollowControls();
        markers.Children.Add(SettingsRows.SwitchRow("角色朝向（红箭头）", arrowHint, out var arrowSwitch));
        markers.Children.Add(SettingsRows.SwitchRow("镜头朝向（绿弧）", viewHint, out var viewSwitch));
        (arrow, view) = (arrowSwitch, viewSwitch);
        arrow.Click += (_, _) => ChangeOptions();
        view.Click += (_, _) => ChangeOptions();
        Loaded += (_, _) => { layer.LayoutChanged += Refresh; layer.FollowChanged += RefreshFollow; Refresh(); };
        Unloaded += (_, _) => { layer.LayoutChanged -= Refresh; layer.FollowChanged -= RefreshFollow; FinishResize(); };
        Refresh();
    }

    private GroupBox Section(string title, string icon, StackPanel body)
    {
        var section = new GroupBox { Header = title, Tag = icon, Content = body };
        section.SetResourceReference(StyleProperty, "SettingCard");
        Children.Add(section);
        return section;
    }

    private readonly StackPanel followPanel = new();
    private readonly WrapPanel offers = new();
    private readonly TextBlock followStatus = SettingsRows.Text("");
    private readonly TextBlock diagnostics = SettingsRows.Text("", muted: true, size: 12);
    private readonly TextBlock rewindStatus = SettingsRows.Text("", size: 12);
    private Expander recognitionDetails = null!;
    private CheckBox followToggle = null!;
    private Button find = null!;
    private void AddFollowControls()
    {
        var note = SettingsRows.Text("金色菱形标出博主的位置，金环表示你们已靠近。两边的小地图都要固定北向。\n本机会记住开关。原神在前台时读取窗口左上角，不保存或上传画面。", muted: true, size: 12);
        followPanel.Children.Add(SettingsRows.SwitchRow("显示博主位置", note, out followToggle));
        followToggle.Click += (_, _) => layer.SetFollowPreference(followToggle.IsChecked == true);

        var current = new StackPanel();
        followStatus.FontWeight = FontWeights.SemiBold;
        current.Children.Add(followStatus);
        recognitionDetails = SettingsRows.Details("识别详情", diagnostics);
        current.Children.Add(recognitionDetails);
        var row = new DockPanel();
        find = Button("查找回退位置", () => _ = layer.FindRewindAsync(), small: false);
        find.ToolTip = "也可以在「快捷键」里设置查找和确认回退的按键。";
        DockPanel.SetDock(find, Dock.Right);
        find.Margin = new Thickness(12, 0, 0, 0);
        find.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(find);
        var hint = SettingsRows.Text("查找最近 2 分钟内的相似位置。切出游戏后 15 秒内选定时间才会回退。", muted: true, size: 12);
        hint.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(hint);
        row.Margin = new Thickness(0, 5, 0, 0);
        current.Children.Add(row);
        rewindStatus.Margin = new Thickness(0, 4, 0, 0);
        AutomationProperties.SetLiveSetting(rewindStatus, AutomationLiveSetting.Polite);
        current.Children.Add(rewindStatus);
        current.Children.Add(offers);
        var statusArea = SettingsRows.Rule(current, padding: new Thickness(10, 7, 10, 8));
        statusArea.SetResourceReference(Border.BackgroundProperty, "DetailBrush");
        followPanel.Children.Add(statusArea);
    }

    private double[] shown=[];
    private void RefreshFollow()
    {
        followPanel.Visibility = layer.LanHost || layer.LanClient ? Visibility.Collapsed : Visibility.Visible;
        followToggle.IsEnabled = layer.FollowAvailable;
        followToggle.IsChecked = settings.EnableFollow;
        find.IsEnabled = layer.Following;
        // The first line reports the current action. Keep previous observations and scores in the disclosure.
        var status = layer.FollowStatus;
        int split = status.IndexOf('\n');
        followStatus.Text = !layer.FollowAvailable ? "双机连接期间，位置跟跑已暂停。" :
            !layer.Following ? "开启「显示博主位置」后可查找回退位置。" :
            split < 0 ? status : status[..split];
        diagnostics.Text = split < 0 ? "" : status[(split + 1)..];
        if (layer.Following && diagnostics.Text.StartsWith("上次取样 · "))
            followStatus.Text += "\n" + diagnostics.Text.Split('\n')[0];
        recognitionDetails.Visibility = split < 0 ? Visibility.Collapsed : Visibility.Visible;
        rewindStatus.Text = layer.RewindStatus;
        rewindStatus.Visibility = rewindStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (shown.SequenceEqual(layer.Choices)) return;
        shown=layer.Choices.ToArray();
        offers.Children.Clear();
        for(int i=0;i<shown.Length;i++)
        {
            int choice=i;
            var button=Button("确认回退至 "+BearingLayer.At(shown[i]),()=>_=layer.ConfirmRewindAsync(choice));
            AddToRow(offers,button,top:5);
        }
    }

    private void ChangeOptions()
    {
        settings.EnableBearing = arrow.IsChecked == true;
        settings.EnableViewBearing = view.IsChecked == true;
        layer.OptionsChanged();
    }

    private void Refresh()
    {
        RefreshFollow();
        videoSection.Visibility = layer.LanClient ? Visibility.Collapsed : Visibility.Visible;
        gameSection.Visibility = layer.LanHost ? Visibility.Collapsed : Visibility.Visible;
        markerSection.Header = layer.LanHost ? "发送攻略方向" : layer.LanClient ? "显示攻略方向" : "跟跑与方向";
        lanHint.Visibility = layer.LanHost || layer.LanClient ? Visibility.Visible : Visibility.Collapsed;
        lanHint.Text = "双机模式下无法跟跑和回退。要恢复，请在「双机连接」回到本机。";
        if (layer.LanHost) pendingGame?.Cancel();
        arrowHint.Text = layer.LanHost ? "把攻略角色的朝向发给游戏端。" :
            layer.LanClient ? "显示播放端发来的角色朝向。" : "显示攻略里的角色面向哪边。";
        viewHint.Text = layer.LanHost ? "把攻略镜头的朝向发给游戏端。" :
            layer.LanClient ? "显示播放端发来的镜头朝向。" : "显示博主的镜头正看向哪边。";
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
        presets.ToolTip = layer.GuideLayoutLabel;
        geometry.Text = $"{(preset.BuiltIn ? "内置布局" : "自定义布局")}　圆心 X {preset.Roi.CenterX:P2}，Y {preset.Roi.CenterY:P2}，半径占视频宽度的 {preset.Roi.Radius:P2}。";
        detail.Text = layer.TryingLayout
            ? "正在试用新布局。对齐后选「为本攻略记住」，也可以切回原布局。"
            : layer.GuideId is null ? "先播放攻略，等视频左上角出现放大的小地图。"
            : "手动切换布局会记住这条攻略的选择，所有分 P 共用。对不准时可自动识别。";
        if (!preferences.CanCreate) detail.Text += " 布局已满，删除闲置的自定义布局后可新增。";
        detail.FontWeight = layer.TryingLayout ? FontWeights.SemiBold : FontWeights.Normal;
        RefreshAvailability();
    }

    private void RefreshAvailability()
    {
        var preset = preferences.Active;
        bool busy = editing || exporting || layer.IsPlacingMarker;
        bool isDefault = preset.Id == preferences.DefaultId;
        place.IsEnabled = size.IsEnabled = !busy;
        autoVideo.IsEnabled = !busy && preferences.CanCreate && layer.GuideId is not null;
        autoVideo.ToolTip = "识别视频左上角的小地图。保存后先试用新布局，原布局保留。";
        bool saved = !layer.TryingLayout && preferences.Remembered(layer.GuideId);
        remember.Content=saved ? "已为本攻略记住" : "为本攻略记住";
        remember.IsEnabled = !busy && !saved && layer.GuideId != null;
        if (pendingGame==null && !busy && (gameHint.Text==GameInstructions || gameHint.Text.StartsWith("已保存游戏")))
        {
            gameHint.Text=preferences.HasPlacement ? "已保存游戏小地图位置。标记偏移时再重新对齐。" : GameInstructions;
            autoGame.Content=preferences.HasPlacement ? "重新对齐游戏" : "自动对齐游戏";
        }
        autoGame.IsEnabled = !busy || pendingGame != null;
        compatibleGame.IsEnabled = !busy;
        makeDefault.Content = isDefault ? "已是启动默认" : "设为启动默认";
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
        var active = preferences.Active;
        if (MessageBox.Show(owner, $"删除布局「{active.Name}」？使用这个布局的攻略也会忘记该选择，删除后无法恢复。", "删除布局", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes || preferences.Active != active) return;
        HideNameForm();
        layer.RemoveLayout();
    }

    private async Task AutoVideoAsync()
    {
        if (editing || exporting || Window.GetWindow(this) is not { } owner) return;
        HideNameForm();
        editing = true;
        RefreshAvailability();
        var active = preferences.Active;
        detail.Text="正在识别攻略小地图…";
        try
        {
            var match = await layer.FindVideoMapAsync();
            if (!IsVisible || !owner.IsVisible || preferences.Active != active) { RefreshLayout(); return; }
            if (match == null || !layer.StillCurrent(match))
            {
                detail.Text="没找到小地图。保持播放窗可见，暂停在清晰的探索画面后重试，或手动框选。";
                return;
            }
            var dialog = new BearingRoiEditor(owner, match.Roi, match.Frame, match.Width, match.Height,
                roi => layer.CalibrationFrameAsync(roi), match.Area);
            if (dialog.ShowDialog() != true) { RefreshLayout(); return; }
            if (!layer.StillCurrent(match) || preferences.Active != active)
            {
                detail.Text="视频或布局已变化，本次未保存。请重新识别。";
                return;
            }
            var name = Enumerable.Range(1, 100).Select(i => $"自动标定 {i}")
                .First(n => !preferences.Presets.Any(p => p.Name == n));
            if (!layer.TryAutoLayout(name,dialog.Roi)) detail.Text="布局已满或参数无效，本次未保存。";
        }
        catch (InvalidOperationException) { detail.Text="无法打开小地图预览，请重试。"; }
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
        autoGame.Content="取消对齐";
        RefreshAvailability();
        try
        {
            var mode = compatibility ? "兼容取样" : "窗口取样";
            var point = await layer.FindGameMapAsync(seconds => gameHint.Text = seconds > 0
                ? $"{mode} · 请切到原神探索画面，剩余 {seconds} 秒。"
                : $"{mode} · 正在对齐，请保持窗口不动。", compatibility, cancel.Token);
            if (!IsVisible || !owner.IsVisible || cancel.IsCancellationRequested) return;
            gameHint.Text="圆环对准小地图后选「锁定位置」。取消会保留原位置。";
            layer.PlaceMarker(owner, () => { gameHint.Text=GameInstructions; Refresh(); },point);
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
            var guide = layer.GuideId;
            var (frame, width, height, _) = await layer.CalibrationFrameAsync();
            if (!owner.IsVisible || preferences.Active != active || layer.GuideId != guide) return;
            var dialog = new BearingRoiEditor(owner, active.Roi, frame, width, height, roi => layer.CalibrationFrameAsync(roi));
            if (dialog.ShowDialog() != true || preferences.Active != active || layer.GuideId != guide) return;
            var changed = newName is not null ? preferences.Create(newName, dialog.Roi) : preferences.SetRoi(dialog.Roi);
            if (changed)
            {
                HideNameForm();
                layer.PresetChanged("已保存视频小地图标定。", reset: true, remember: newName != null || !layer.TryingLayout);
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
        size.ToolTip = $"可调范围为 {MarkerPlacement.MinRadius}–{MarkerPlacement.MaxRadius} 像素。";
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
            detail.Text = "请先开启角色朝向或镜头朝向，再导出识别截图。";
            return;
        }
        exporting = true;
        RefreshAvailability();
        try
        {
            detail.Text = "正在截取攻略小地图…";
            var result = await layer.RecognitionCropAsync();
            if (!owner.IsVisible) return;
            if (result is not { } frame)
            {
                detail.Text = "读不到攻略小地图。请播放含小地图的片段，检查圆心是否太靠近画面边缘。";
                return;
            }
            var dialog = new SaveFileDialog
            {
                Title = "导出识别截图", Filter = "PNG 图片 (*.png)|*.png",
                DefaultExt = ".png", AddExtension = true, OverwritePrompt = false,
                FileName = $"gifa-crop-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.png"
            };
            if (exportFolder is not null) dialog.InitialDirectory = exportFolder;
            if (dialog.ShowDialog(owner) != true) { detail.Text = "已取消导出。"; return; }
            if (File.Exists(dialog.FileName)) { detail.Text = "已有同名文件，未覆盖。请换个文件名。"; return; }
            SavePng(frame, dialog.FileName);
            exportFolder = Path.GetDirectoryName(dialog.FileName);
            detail.Text = $"已导出 {Path.GetFileName(dialog.FileName)}（{frame.Edge} × {frame.Edge}）。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            detail.Text = "保存截图失败。请确认所选文件夹可写，且没有同名文件。";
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
