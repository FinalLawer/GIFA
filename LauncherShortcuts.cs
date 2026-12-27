using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Gifa.Input;

namespace Gifa;

public partial class Launcher
{
    private sealed record KeyEntry(PlayerAction Action, string Title, FrameworkElement Visual, int Index);

    private static readonly (PlayerAction Action, string Title)[] KeyLabels =
    [
        (PlayerAction.TogglePlay, "播放 / 暂停"), (PlayerAction.SeekBack, "后退 5 秒"),
        (PlayerAction.SeekForward, "前进 5 秒"), (PlayerAction.PreviousPart, "上一分 P"),
        (PlayerAction.NextPart, "下一分 P"), (PlayerAction.ToggleVisible, "隐藏 / 显示浮窗"),
        (PlayerAction.TogglePassThrough, "鼠标穿透 开 / 关"), (PlayerAction.ToggleOpacity, "半透明 开 / 关"),
        (PlayerAction.ToggleImmersion, "纯视频沉浸 开 / 关"), (PlayerAction.CycleRate, "循环倍速 1 / 1.25 / 1.5 / 2"),
        (PlayerAction.HoldRate, "长按临时加速（松开恢复）")
    ];

    private PlayerAction? recording;
    private Button? captureButton;
    private bool clearCapture;

    private string BindingFor(PlayerAction action) => host.Settings.Shortcuts.GetValueOrDefault(action.ToString(), ShortcutService.Defaults.GetValueOrDefault(action.ToString(), ""));

    private static string Pretty(string key) => key switch
    {
        "Space" => "空格", "Left" => "←", "Right" => "→", "Up" => "↑", "Down" => "↓",
        "Mouse4" => "侧键 ◀", "Mouse5" => "侧键 ▶", "RMB" => "右键", "Super" => "Win", _ => key
    };
    private string ShortcutText(PlayerAction action) => BindingFor(action) is { Length: > 0 } binding
        ? string.Join('+', binding.Split('+').Select(Pretty)) : "未设置";

    internal void ReloadShortcuts()
    {
        if (KeyList is null) return;
        KeyList.ItemsSource = KeyLabels.Select((entry, index) =>
            new KeyEntry(entry.Action, entry.Title, KeyCaps(BindingFor(entry.Action)), index)).ToArray();
        var parsed = ShortcutBindingParser.Prepare(host.Settings.Shortcuts);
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
            : !passive ? "当前没有单键、侧键、循环倍速或长按绑定，全部走系统独占组合键"
            : host.Player is null ? "单键、侧键与倍速快捷键在浮窗启动后监听。" : "已配置单键、侧键与倍速监听。";
        ShortcutStatus.SetResourceReference(TextBlock.ForegroundProperty, host.ShortcutConflicts.Count > 0 ? "WarningBrush" : "MutedBrush");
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

    private void KeyboardSettingsCollapsed(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, args.OriginalSource)) EndRecording();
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
