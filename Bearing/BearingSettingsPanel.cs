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
    private readonly ComboBox presets = new()
    {
        Width = 248, MinHeight = 31, DisplayMemberPath = nameof(BearingPreset.Name), SelectedValuePath = nameof(BearingPreset.Id)
    };
    private readonly TextBox name = new() { Width = 248, MinHeight = 31, MaxLength = 40, Tag = "布局名称或 UP 主昵称" };
    private readonly TextBlock detail = SettingsRows.Text(string.Empty, muted: true, size: 12);
    private readonly Slider size = new()
    {
        Minimum = 60, Maximum = 240, SmallChange = 5, LargeChange = 15, TickFrequency = 5, IsSnapToTickEnabled = true
    };
    private readonly TextBlock sizeValue = SettingsRows.Text(string.Empty, muted: true, size: 12);
    private readonly WrapPanel nameForm = new() { Visibility = Visibility.Collapsed };
    private readonly Button add, rename, calibrate, remove, makeDefault, submitName, cancelName, recenter, dump, openDump, place;
    private NameMode nameMode;
    private string? namePresetId, exportFolder;
    private bool refreshing, editing, exporting, resizing, resizePending;

    internal BearingSettingsPanel(BearingLayer layer, AppSettings settings, BearingPreferences preferences)
    {
        this.layer = layer;
        this.settings = settings;
        this.preferences = preferences;

        var layout = new StackPanel();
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
        makeDefault = Button("设为启动默认", () =>
        {
            preferences.SetDefault();
            layer.PresetChanged("已设置启动默认布局。", reset: false);
        });
        AddToRow(picker, makeDefault);
        layout.Children.Add(picker);

        var actions = new WrapPanel();
        add = Button("新增布局", () => ShowNameForm(NameMode.Create));
        calibrate = Button("调整范围", () => _ = EditRoiAsync());
        rename = Button("重命名", () => ShowNameForm(NameMode.Rename));
        remove = Button("删除布局", Remove, style: "DangerButton");
        foreach (var button in new[] { add, calibrate, rename, remove }) AddToRow(actions, button);
        layout.Children.Add(actions);

        AutomationProperties.SetName(name, "布局名称");
        name.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter) { SubmitName(); args.Handled = true; }
            else if (args.Key == Key.Escape && !editing) { HideNameForm(); add.Focus(); args.Handled = true; }
        };
        submitName = Button("去框选", SubmitName);
        cancelName = Button("取消", () => { HideNameForm(); add.Focus(); }, style: "QuietButton");
        foreach (var element in new FrameworkElement[] { name, submitName, cancelName }) AddToRow(nameForm, element);
        layout.Children.Add(nameForm);
        detail.Margin = new Thickness(0, 8, 0, 0);
        AutomationProperties.SetLiveSetting(detail, AutomationLiveSetting.Polite);
        layout.Children.Add(detail);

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
        disclosure.Margin = new Thickness(0, 4, 0, 0);
        layout.Children.Add(disclosure);
        Children.Add(SettingsRows.Section("视频里的小地图", "target", layout));

        var marker = new StackPanel();
        marker.Children.Add(SettingsRows.SwitchRow("显示方位箭头", SettingsRows.Text("显示角色的行进方向，关掉时停止识别角色箭头。", muted: true, size: 12), out var arrowSwitch));
        marker.Children.Add(SettingsRows.SwitchRow("显示镜头朝向绿弧", SettingsRows.Text("从视频小地图识别镜头朝向，关掉时停止扇形扫描。", muted: true, size: 12), out var viewSwitch));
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
        marker.SizeChanged += (_, args) =>
        {
            if (!args.WidthChanged) return;
            double width = args.NewSize.Width;
            sizeControl.Width = Math.Clamp(width * .52, 80, width >= 748 ? 340 : 210);
        };
        marker.Children.Add(SettingsRows.Row("标记大小", sizeControl));
        place = Button("摆放方位标记 ›", Place, small: false);
        AutomationProperties.SetName(place, "摆放方位标记");
        marker.Children.Add(SettingsRows.Row("屏幕位置", place, "直接拖动桌面圆环，滚轮调大小，再锁定位置。", separator: false));
        Children.Add(SettingsRows.Section("游戏里的标记", "bearing", marker));
        Children.Add(GuidePositionSettings());

        Loaded += (_, _) => { layer.LayoutChanged += RefreshLayout; Refresh(); };
        Unloaded += (_, _) => { layer.LayoutChanged -= RefreshLayout; FinishResize(); };
        Refresh();
    }

    private SettingsSection GuidePositionSettings()
    {
        var position = new StackPanel();
        position.Children.Add(SettingsRows.SwitchRow("在游戏小地图上标记博主位置",
            SettingsRows.Text("黄点随视频更新。沿用上方标定，原神小地图请设为固定朝向。", muted: true, size: 12), out var toggle));
        toggle.IsChecked = settings.EnableFutureRoute;
        toggle.Click += (_, _) =>
        {
            settings.EnableFutureRoute = toggle.IsChecked == true;
            layer.OptionsChanged();
        };

        var positionStatus = SettingsRows.Text(layer.GuidePosition.Status, muted: true, size: 12);
        positionStatus.Margin = new Thickness(2, 8, 0, 0);
        AutomationProperties.SetLiveSetting(positionStatus, AutomationLiveSetting.Polite);
        void RefreshStatus(string message) => positionStatus.Text = message;
        Loaded += (_, _) => { layer.GuidePosition.StatusChanged += RefreshStatus; RefreshStatus(layer.GuidePosition.Status); };
        Unloaded += (_, _) => layer.GuidePosition.StatusChanged -= RefreshStatus;
        position.Children.Add(positionStatus);

        var actions = new WrapPanel();
        var notice = SettingsRows.Text("", muted: true, size: 12);
        var import = SettingsRows.Button("导入路线文件");
        import.Click += async (_, _) =>
        {
            var dialog = new OpenFileDialog { Title = "导入 BetterGI 视频路线", Filter = "视频路线 (*.json)|*.json" };
            if (Window.GetWindow(this) is not { } owner || dialog.ShowDialog(owner) != true) return;
            import.IsEnabled = false;
            try { notice.Text = await layer.GuidePosition.ImportAsync(dialog.FileName); }
            finally { import.IsEnabled = true; }
        };
        var atlas = SettingsRows.Button("选择底图目录");
        atlas.ToolTip = "导入路线时使用，可选 BetterGI 安装目录或 Assets\\Map。";
        atlas.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = "选择 BetterGI 安装目录或底图目录" };
            if (Window.GetWindow(this) is not { } owner || dialog.ShowDialog(owner) != true) return;
            var selected = layer.GuidePosition.SelectAtlas(dialog.FolderName);
            notice.Text = selected ? "已选择 BetterGI 底图。" : "该目录下未找到 BetterGI 的 Assets\\Map。";
            if (selected) layer.OptionsChanged();
        };
        AddToRow(actions, import);
        AddToRow(actions, atlas);
        position.Children.Add(actions);
        position.Children.Add(notice);
        return SettingsRows.Section("博主位置", "target", position);
    }

    private void ChangeOptions()
    {
        settings.EnableBearing = arrow.IsChecked == true;
        settings.EnableViewBearing = view.IsChecked == true;
        layer.OptionsChanged();
    }

    private void Refresh()
    {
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
                Title = "保存视频小地图识别裁片", Filter = "PNG 图片 (*.png)|*.png",
                DefaultExt = ".png", AddExtension = true, OverwritePrompt = false,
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
