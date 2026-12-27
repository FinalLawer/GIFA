using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Gifa.Input;
using Gifa.UI;

namespace Gifa;

public partial class Launcher
{
    private sealed record KeyEntry(PlayerAction Action, string Title, FrameworkElement Visual);
    private enum ShortcutCategory { All, Playback, Window, Follow }

    private static readonly (PlayerAction Action, string Title, ShortcutCategory Category)[] KeyLabels =
    [
        (PlayerAction.TogglePlay, "播放 / 暂停", ShortcutCategory.Playback),
        (PlayerAction.SeekBack, "后退", ShortcutCategory.Playback),
        (PlayerAction.SeekForward, "前进", ShortcutCategory.Playback),
        (PlayerAction.PreviousPart, "上一分 P", ShortcutCategory.Playback),
        (PlayerAction.NextPart, "下一分 P", ShortcutCategory.Playback),
        (PlayerAction.CycleRate, "循环倍速", ShortcutCategory.Playback),
        (PlayerAction.HoldRate, "按住临时加速", ShortcutCategory.Playback),
        (PlayerAction.ToggleVisible, "显示 / 隐藏浮窗", ShortcutCategory.Window),
        (PlayerAction.TogglePassThrough, "切换鼠标穿透", ShortcutCategory.Window),
        (PlayerAction.ToggleOpacity, "切换半透明", ShortcutCategory.Window),
        (PlayerAction.ToggleImmersion, "切换只显示视频", ShortcutCategory.Window),
        (PlayerAction.ToggleDualScreen, "切换双屏模式", ShortcutCategory.Window),
        (PlayerAction.ToggleBearing, "显示 / 隐藏地图标记", ShortcutCategory.Follow),
        (PlayerAction.FindRewind, "查找回退位置", ShortcutCategory.Follow),
        (PlayerAction.ConfirmRewind, "确认回退到首选时间", ShortcutCategory.Follow)
    ];

    private ShortcutCategory shortcutCategory;
    private PlayerAction? recording;
    private Button? captureButton;
    private bool clearCapture;
    private CheckBox? gameOnlySwitch;
    private TextBlock? gameOnlyTip;
    private Expander? shortcutPreset;

    private string BindingFor(PlayerAction action) => host.Settings.Shortcuts.GetValueOrDefault(action.ToString(), ShortcutService.Defaults.GetValueOrDefault(action.ToString(), ""));

    private static string Pretty(string key) => key switch
    {
        "Space" => "空格", "Left" => "←", "Right" => "→", "Up" => "↑", "Down" => "↓",
        "Mouse4" => "侧键 ◀", "Mouse5" => "侧键 ▶", "RMB" => "右键", "Super" => "Win", _ => key
    };
    private static string FormatShortcut(string binding) => binding.Length > 0
        ? string.Join('+', binding.Split('+').Select(Pretty)) : "未设置";

    private string ShortcutText(PlayerAction action) => FormatShortcut(BindingFor(action));

    internal void ReloadShortcuts()
    {
        if (KeyList is null) return;
        if (gameOnlySwitch is null) ShortcutOptions.Content = CreateShortcutOptions();
        gameOnlySwitch!.IsChecked = host.Settings.GameOnlyHotkeys;
        gameOnlyTip!.Text = host.Settings.GameOnlyHotkeys
            ? "键鼠和手柄的按键也会传给原神。切出游戏会结束临时加速，键鼠快捷键仍可显示浮窗、关闭穿透和退出纯视频。"
            : "组合键通常由 GIFA 独占。单键、鼠标侧键、切换倍速和临时加速仍会把按键传给当前窗口。";
        RefreshKeyList();
        if (shortcutPreset is { IsExpanded: true } preset) RefreshPresetPreview(preset);
        RefreshShortcutStatus();
        QuickKeys.Inlines.Clear();
        QuickKeys.Inlines.Add($"播放 / 暂停  {ShortcutText(PlayerAction.TogglePlay)}     显示 / 隐藏浮窗  {ShortcutText(PlayerAction.ToggleVisible)}");
        ImmersionHint.Text = BindingFor(PlayerAction.ToggleImmersion)=="" ? "隐藏网页和控件，点击会穿过浮窗。可在快捷键页设置切换键。" : $"{ShortcutText(PlayerAction.ToggleImmersion)} 切换。只显示视频，鼠标穿透，退出后恢复窗口。";
        HoldRateHint.Text = BindingFor(PlayerAction.HoldRate)=="" ? "请先在「快捷键」中设置长按加速键。" : $"按住 {ShortcutText(PlayerAction.HoldRate)} 使用这个倍速，松开恢复。";
        CycleRateHint.Text = BindingFor(PlayerAction.CycleRate)=="" ? "可在「快捷键」中设置循环倍速键，在 1、1.25、1.5 和 2 倍间切换。" : $"{ShortcutText(PlayerAction.CycleRate)} 在 1、1.25、1.5 和 2 倍之间切换。常规倍速会自动保存。";
    }

    private void RefreshKeyList()
    {
        KeyList.ItemsSource = KeyLabels
            .Where(entry => shortcutCategory == ShortcutCategory.All || entry.Category == shortcutCategory)
            .Select(entry => new KeyEntry(entry.Action, entry.Title, KeyCaps(BindingFor(entry.Action))))
            .ToArray();
        UpdateKeyListDensity();
    }

    internal void RefreshShortcutStatus()
    {
        if (ShortcutStatus is null) return;
        ShortcutStatus.Text = host.ShortcutConflicts.Count > 0 ? "部分全局快捷键未生效：" + string.Join("、", host.ShortcutConflicts.Select(issue => issue.Accelerator).Distinct())
            : host.LanClient ? "在播放端打开攻略后，快捷键可以控制远程播放。"
            : host.Player is null ? "打开攻略后，即可使用播放快捷键。" : "播放快捷键已就绪。";
        ShortcutStatus.SetResourceReference(TextBlock.ForegroundProperty, host.ShortcutConflicts.Count > 0 ? "WarningBrush" : "MutedBrush");
    }

    private FrameworkElement CreateShortcutOptions()
    {
        var options = new StackPanel();
        var tip = SettingsRows.Text("", muted: true, size: 12);
        options.Children.Add(SettingsRows.SwitchRow("仅在原神前台响应", tip, out var toggle));
        gameOnlySwitch = toggle;
        gameOnlyTip = tip;
        toggle.Click += (_, _) =>
        {
            EndRecording();
            if (host.ConfigureKeys(host.Settings.Shortcuts, gameOnly: toggle.IsChecked == true))
                ReloadShortcuts();
            else toggle.IsChecked = host.Settings.GameOnlyHotkeys;
        };

        var preset = SettingsRows.Details("预览鼠标侧键方案（猫娘预设）", new StackPanel());
        shortcutPreset = preset;
        preset.Margin = new Thickness(0, 6, 0, 4);
        preset.Expanded += (_, _) =>
        {
            EndRecording();
            RefreshPresetPreview(preset);
        };
        options.Children.Add(preset);

        var times = new UniformGrid { Columns = 2 };
        times.Children.Add(SeekOption("后退", host.Settings.BackSeconds, value => host.Settings.BackSeconds = value));
        times.Children.Add(SeekOption("前进", host.Settings.ForwardSeconds, value => host.Settings.ForwardSeconds = value));
        options.Children.Add(times);

        var categories = new WrapPanel { Margin = new Thickness(0, 12, 0, 4) };
        (ShortcutCategory Category, string Title)[] filters =
        [
            (ShortcutCategory.All, "全部"), (ShortcutCategory.Playback, "播放"),
            (ShortcutCategory.Window, "窗口"), (ShortcutCategory.Follow, "跟跑")
        ];
        foreach (var (category, title) in filters)
        {
            var filter = new RadioButton { GroupName = "ShortcutCategories", Content = title, IsChecked = category == shortcutCategory };
            filter.SetResourceReference(StyleProperty, "FilterItem");
            filter.Checked += (_, _) =>
            {
                EndRecording();
                shortcutCategory = category;
                RefreshKeyList();
            };
            categories.Children.Add(filter);
        }
        options.Children.Add(categories);

        var recordingTip = SettingsRows.Text("选择键位后按下新按键。组合侧键需先按住鼠标右键。Esc 取消，Backspace 清除。", muted: true, size: 12);
        recordingTip.Margin = new Thickness(0, 0, 0, 5);
        options.Children.Add(recordingTip);
        return options;
    }

    private void RefreshPresetPreview(Expander preset)
    {
        var values = ShortcutBindingParser.GamePreset(host.Settings.Shortcuts);
        var preview = new StackPanel { Margin = new Thickness(14, 4, 0, 3) };
        preview.Children.Add(SettingsRows.Text("应用会开启原神前台限定，并覆盖以下四项键位。", muted: true, size: 12));
        foreach (var action in new[] { PlayerAction.TogglePlay, PlayerAction.SeekBack, PlayerAction.SeekForward, PlayerAction.HoldRate })
        {
            var title = KeyLabels.First(entry => entry.Action == action).Title;
            var current = ShortcutText(action);
            var next = FormatShortcut(values[action.ToString()]);
            var change = current == next ? $"{next}（已设置）" : $"{current} 改为 {next}";
            var line = SettingsRows.Text($"{title}　{change}", size: 12);
            line.Margin = new Thickness(0, 4, 0, 0);
            preview.Children.Add(line);
        }
        var apply = SettingsRows.Button("应用预设");
        apply.HorizontalAlignment = HorizontalAlignment.Left;
        apply.Margin = new Thickness(0, 8, 0, 4);
        apply.Click += (_, _) =>
        {
            EndRecording();
            if (!host.ConfigureKeys(values, gameOnly: true)) return;
            preset.IsExpanded = false;
            ReloadShortcuts();
            Status("已应用猫娘键位预设，快捷键仅在原神前台响应。");
        };
        preview.Children.Add(apply);
        preset.Content = preview;
    }

    private FrameworkElement SeekOption(string direction, int seconds, Action<int> setSeconds)
    {
        var menu = new ComboBox
        {
            ItemsSource = new[] { 3, 5, 10, 15, 30 }, SelectedItem = seconds, Width = 78,
            ItemStringFormat = "{0} 秒"
        };
        AutomationProperties.SetName(menu, direction + "秒数");
        menu.SelectionChanged += (_, _) =>
        {
            if (menu.SelectedItem is not int value) return;
            EndRecording();
            setSeconds(value);
            host.SaveSoon();
        };
        var row = SettingsRows.Row(direction + "时长", menu);
        row.Margin = new Thickness(0, 0, 12, 0);
        return row;
    }

    private static FrameworkElement KeyCaps(string binding)
    {
        TextBlock Text(string value, string resource)
        {
            var text = new TextBlock { Text = value, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
            text.SetResourceReference(TextBlock.ForegroundProperty, resource);
            return text;
        }
        if (string.IsNullOrEmpty(binding)) return Text("未设置", "DimBrush");
        var list = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var piece in binding.Split('+'))
        {
            if (list.Children.Count != 0)
            {
                var plus = Text("+", "DimBrush");
                plus.Margin = new Thickness(3, 0, 3, 0);
                list.Children.Add(plus);
            }
            var item = new Border { MinWidth = 23, Height = 21, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 0, 6, 0), Child = Text(Pretty(piece), "TextBrush") };
            item.SetResourceReference(Border.BackgroundProperty, "FieldBrush");
            item.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            list.Children.Add(item);
        }
        return list;
    }

    private void KeyListResized(object sender, SizeChangedEventArgs args) => UpdateKeyListDensity();
    private void UpdateKeyListDensity()
    {
        static UniformGrid? Find(DependencyObject node)
        {
            if (node is UniformGrid grid) return grid;
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
                if (Find(VisualTreeHelper.GetChild(node, index)) is { } found) return found;
            return null;
        }
        if (Find(KeyList) is { } panel) panel.Columns = KeyList.ActualWidth >= 700 ? 2 : 1;
    }

    private void ResetKeysClicked(object sender, RoutedEventArgs args)
    {
        EndRecording();
        if (host.ConfigureKeys(new Dictionary<string, string>())) ReloadShortcuts();
    }

    private void RecordKeyClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: KeyEntry entry } button) return;
        EndRecording();
        if (!host.BeginKeyCapture()) return;
        recording = entry.Action;
        captureButton = button;
        button.Content = "按下按键…";
        button.SetResourceReference(Control.BackgroundProperty, "SelectedBrush");
        button.Focus();
        Status($"正在录制「{entry.Title}」。Esc 取消，Backspace 清除。");
    }

    private void EndRecording()
    {
        if (recording is null) return;
        recording = null;
        clearCapture = false;
        if (captureButton is { } button)
        {
            button.ClearValue(Control.BackgroundProperty);
            button.SetBinding(ContentControl.ContentProperty, new System.Windows.Data.Binding(nameof(KeyEntry.Visual)));
        }
        captureButton = null;
        host.EndKeyCapture();
    }

    private void CaptureKey(KeyEventArgs args)
    {
        args.Handled = true;
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        if (args.IsRepeat) return;
        if (key == Key.Escape) { EndRecording(); Status("已取消录制。"); return; }
        if (key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        clearCapture = key == Key.Back && Keyboard.Modifiers == ModifierKeys.None;
        var name = key switch { Key.Return => "Enter", Key.Space => "Space", Key.OemPlus => "Plus", _ => key.ToString() };
        var modifiers = Keyboard.Modifiers;
        var value = clearCapture ? "" : string.Concat((modifiers & ModifierKeys.Control) != 0 ? "Ctrl+" : "",
            (modifiers & ModifierKeys.Alt) != 0 ? "Alt+" : "", (modifiers & ModifierKeys.Shift) != 0 ? "Shift+" : "",
            (modifiers & ModifierKeys.Windows) != 0 ? "Super+" : "", name);
        AcceptKey(value);
    }

    private bool CaptureMouse(MouseButtonEventArgs args)
    {
        if (recording is null || args.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2)) return false;
        args.Handled = true;
        AcceptKey((Mouse.RightButton == MouseButtonState.Pressed ? "RMB+" : "") + (args.ChangedButton == MouseButton.XButton1 ? "Mouse4" : "Mouse5"));
        return true;
    }

    private void AcceptKey(string binding)
    {
        if (recording is not { } action) return;
        var settings = KeyLabels.ToDictionary(entry => entry.Action.ToString(), entry => BindingFor(entry.Action), StringComparer.Ordinal);
        var previous = settings[action.ToString()];
        var swapped = false;
        if (binding.Length > 0 && ShortcutBindingParser.TryParse(action, binding, out var parsed))
        {
            foreach (var (other, _, _) in KeyLabels)
            {
                if (other == action || !ShortcutBindingParser.TryParse(other, settings[other.ToString()], out var otherKey) || otherKey.Pattern != parsed.Pattern) continue;
                settings[other.ToString()] = previous;
                swapped = true;
                break;
            }
        }
        settings[action.ToString()] = binding;
        EndRecording();
        if (!host.ConfigureKeys(settings)) return;
        ReloadShortcuts();
        if (swapped) Status("已交换冲突的两个快捷键。");
    }
}
