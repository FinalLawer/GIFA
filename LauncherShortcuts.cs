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

    private static readonly (PlayerAction Action, string Title)[] KeyLabels =
    [
        (PlayerAction.TogglePlay, "播放 / 暂停"), (PlayerAction.SeekBack, "后退"),
        (PlayerAction.SeekForward, "前进"), (PlayerAction.PreviousPart, "上一分 P"),
        (PlayerAction.NextPart, "下一分 P"), (PlayerAction.ToggleVisible, "隐藏 / 显示浮窗"),
        (PlayerAction.TogglePassThrough, "鼠标穿透 开 / 关"), (PlayerAction.ToggleOpacity, "半透明 开 / 关"),
        (PlayerAction.ToggleImmersion, "纯视频沉浸 开 / 关"), (PlayerAction.CycleRate, "循环倍速 1 / 1.25 / 1.5 / 2"),
        (PlayerAction.HoldRate, "长按临时加速（松开恢复）"),
        (PlayerAction.ToggleDualScreen, "双屏模式 开 / 关"), (PlayerAction.ToggleBearing, "方位提示 开 / 关")
    ];

    private PlayerAction? recording;
    private Button? captureButton;
    private bool clearCapture;
    private CheckBox? gameOnlySwitch;

    private string BindingFor(PlayerAction action) => host.Settings.Shortcuts.GetValueOrDefault(action.ToString(), ShortcutService.Defaults.GetValueOrDefault(action.ToString(), ""));

    private static string Pretty(string key) => key switch
    {
        "Space" => "空格",
        "Left" => "←",
        "Right" => "→",
        "Up" => "↑",
        "Down" => "↓",
        "Mouse4" => "侧键 ◀",
        "Mouse5" => "侧键 ▶",
        "RMB" => "右键",
        "Super" => "Win",
        _ => key
    };
    private string ShortcutText(PlayerAction action) => BindingFor(action) is { Length: > 0 } binding
        ? string.Join('+', binding.Split('+').Select(Pretty)) : "未设置";

    internal void ReloadShortcuts()
    {
        if (KeyList is null) return;
        if (gameOnlySwitch is null) ShortcutOptions.Content = CreateShortcutOptions();
        gameOnlySwitch!.IsChecked = host.Settings.GameOnlyHotkeys;
        KeyList.ItemsSource = KeyLabels.Select(entry => new KeyEntry(entry.Action, entry.Title, KeyCaps(BindingFor(entry.Action)))).ToArray();
        var parsed = ShortcutBindingParser.Prepare(host.Settings.Shortcuts, host.Settings.GameOnlyHotkeys);
        RefreshShortcutStatus(parsed.Shortcuts.Any(shortcut => !shortcut.IsRegistered));
        QuickKeys.Inlines.Clear();
        QuickKeys.Inlines.Add($"播放 / 暂停  {ShortcutText(PlayerAction.TogglePlay)}     显示 / 隐藏浮窗  {ShortcutText(PlayerAction.ToggleVisible)}");
        ImmersionHint.Text = $"{ShortcutText(PlayerAction.ToggleImmersion)} 切换。只显示视频，鼠标穿透，退出后恢复窗口。";
        HoldRateHint.Text = $"按住 {ShortcutText(PlayerAction.HoldRate)} 使用这个倍速，松开恢复。";
        CycleRateHint.Text = $"{ShortcutText(PlayerAction.CycleRate)} 在 1、1.25、1.5 和 2 倍之间切换。常规倍速会自动保存。";
        UpdateKeyListDensity();
    }

    internal void RefreshShortcutStatus(bool? hasPassive = null)
    {
        if (ShortcutStatus is null) return;
        var passive = hasPassive ?? ShortcutBindingParser.Prepare(host.Settings.Shortcuts).Shortcuts.Any(shortcut => !shortcut.IsRegistered);
        ShortcutStatus.Text = host.ShortcutConflicts.Count > 0 ? "部分全局快捷键未生效：" + string.Join("、", host.ShortcutConflicts.Select(issue => issue.Accelerator).Distinct())
            : host.Settings.GameOnlyHotkeys ? "仅在原神前台响应。切出后可用键鼠快捷键显示浮窗、关闭穿透或退出沉浸。"
            : !passive ? "当前没有单键、侧键、循环倍速或长按绑定，全部走系统独占组合键"
            : host.LanClient ? "在播放端打开攻略后，键鼠将控制远程播放。"
            : host.Player is null ? "单键、侧键与倍速快捷键在浮窗启动后监听。" : "已配置单键、侧键与倍速监听。";
        ShortcutStatus.SetResourceReference(TextBlock.ForegroundProperty, host.ShortcutConflicts.Count > 0 ? "WarningBrush" : "MutedBrush");
    }

    private FrameworkElement CreateShortcutOptions()
    {
        var options = new StackPanel();
        var tip = SettingsRows.Text("限定键盘、鼠标和手柄。切出游戏会结束临时倍速。", muted: true, size: 12);
        options.Children.Add(SettingsRows.SwitchRow("仅在原神位于前台时响应", tip, out var toggle));
        gameOnlySwitch = toggle;
        toggle.Click += (_, _) =>
        {
            EndRecording();
            if (host.ConfigureKeys(host.Settings.Shortcuts, gameOnly: toggle.IsChecked == true))
                ReloadShortcuts();
            else toggle.IsChecked = host.Settings.GameOnlyHotkeys;
        };

        var preset = SettingsRows.Button("应用预设");
        options.Children.Add(SettingsRows.Row("猫娘风格预设", preset,
            "启用原神前台限定，替换四项键位。侧键 ◀ 播放或暂停，← 后退，→ 前进，按住侧键 ▶ 加速。"));
        preset.Click += (_, _) =>
        {
            EndRecording();
            if (host.ConfigureKeys(ShortcutBindingParser.GamePreset(host.Settings.Shortcuts), gameOnly: true))
                ReloadShortcuts();
        };

        var times = new UniformGrid { Columns = 2 };
        times.Children.Add(SeekOption("后退", host.Settings.BackSeconds, value => host.Settings.BackSeconds = value));
        times.Children.Add(SeekOption("前进", host.Settings.ForwardSeconds, value => host.Settings.ForwardSeconds = value));
        options.Children.Add(times);
        return options;
    }

    private FrameworkElement SeekOption(string direction, int seconds, Action<int> setSeconds)
    {
        var menu = new ComboBox
        {
            ItemsSource = new[] { 3, 5, 10, 15, 30 },
            SelectedItem = seconds,
            Width = 78,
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
            var item = new Border
            {
                MinWidth = 23,
                Height = 21,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 0, 6, 0),
                Child = Text(Pretty(piece), "TextBrush")
            };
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
        Status("按下按键或鼠标侧键；Esc 取消，Backspace 清除。");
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
            foreach (var (other, _) in KeyLabels)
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
