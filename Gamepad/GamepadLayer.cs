using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Gifa.Core;
using Gifa.Input;
using Gifa.Playback;
using Gifa.UI;
using Microsoft.Win32;

namespace Gifa.Gamepad;

internal sealed class GamepadLayer : IDisposable
{
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly AppSettings settings;
    private readonly string dataFolder;
    private readonly string executable = Path.Combine(AppContext.BaseDirectory, "Assets", "GIFA-GamepadPoller.exe");
    private readonly Action save;
    private readonly Action<string> status;
    private readonly Action<PlayerAction, InputPhase> dispatch;
    private readonly GamepadControls controls = new();
    private GamepadBindings bindings;
    private WeakReference<TextBlock>? statusView;
    private BrowserPlayer? player;
    private bool remoteAvailable;
    private GamepadDisc? disc;
    private nint anchor;
    private PollerStatus pollerStatus = PollerStatus.Connecting;
    private CancellationTokenSource? workerStop;
    private Task worker = Task.CompletedTask;
    private bool holdSent, locked, suspended, powerEvents, sessionEvents, disposed;

    internal GamepadLayer(string dataFolder, AppSettings settings, Action save, Action<string> status,
        Action<PlayerAction, InputPhase> dispatch)
    {
        this.dataFolder = dataFolder;
        this.settings = settings;
        this.save = save;
        this.status = status;
        this.dispatch = dispatch;
        bindings = GamepadBindings.Load(dataFolder);
    }

    internal Func<bool>? SuppressInput { get; set; }

    internal FrameworkElement SettingsPanel()
    {
        dispatcher.VerifyAccess();
        var panel = new StackPanel { Margin = new Thickness(0, 20, 0, 0) };
        var reset = SettingsRows.Button("恢复默认");
        AutomationProperties.SetName(reset, "恢复默认手柄映射");
        panel.Children.Add(SettingsRows.Heading("手柄快捷键", SettingsIcon.Compass, reset));

        var devices = SettingsRows.Text("正在检测手柄…", muted: true, size: 12);
        AutomationProperties.SetLiveSetting(devices, AutomationLiveSetting.Polite);
        statusView = new(devices);
        panel.Children.Add(SettingsRows.SwitchRow("启用手柄快捷键", devices, out var enable));
        enable.IsChecked = settings.EnableGamepad;
        enable.Click += (_, _) =>
        {
            if (disposed || settings.EnableGamepad == (enable.IsChecked == true)) return;
            settings.EnableGamepad = enable.IsChecked == true;
            Update(player, remoteAvailable);
            save();
        };

        var body = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var preview = new GamepadDiscPreview { Margin = new Thickness(0, 0, 16, 0) };
        body.Children.Add(preview);
        var rows = new UniformGrid { Columns = 1, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(rows, 1);
        body.Children.Add(rows);
        var selections = new ComboBox[GamepadBindings.Directions.Length];
        var names = GamepadBindings.Choices.Select(choice => choice.Title).ToArray();
        var refreshing = false;
        void RefreshSelections()
        {
            refreshing = true;
            for (var index = 0; index < selections.Length; index++)
                selections[index].SelectedIndex = GamepadBindings.ChoiceIndex(bindings[index]);
            refreshing = false;
        }

        var monospace = new FontFamily("Cascadia Mono, Consolas");
        for (var item = 0; item < selections.Length; item++)
        {
            var sector = (item + 6) % selections.Length;
            var direction = GamepadBindings.Directions[sector];
            var row = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            var tooltip = $"{direction.Title}方向绑定的动作";
            var menu = new ComboBox
            {
                ItemsSource = names, ToolTip = tooltip, MinHeight = 31, Width = 140,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(menu, tooltip);
            DockPanel.SetDock(menu, Dock.Right);
            row.Children.Add(menu);
            var label = SettingsRows.Text(direction.Id, size: 12);
            label.FontFamily = monospace;
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);
            selections[sector] = menu;
            menu.SelectionChanged += (_, _) =>
            {
                if (disposed || refreshing || menu.SelectedIndex < 0 || menu.SelectedIndex >= GamepadBindings.Choices.Length) return;
                var action = GamepadBindings.Choices[menu.SelectedIndex].Action;
                if (action != bindings[sector] && !SaveBindings(bindings.With(sector, action))) RefreshSelections();
            };
            rows.Children.Add(SettingsRows.Rule(row, 40));
        }
        body.SizeChanged += (_, args) =>
        {
            if (!args.WidthChanged) return;
            double width = args.NewSize.Width;
            bool sideBySide = width >= GamepadDiscPreview.Extent + 16 + 286;
            bool twoColumns = width >= 748;
            Grid.SetColumnSpan(preview, sideBySide ? 1 : 2);
            preview.Margin = sideBySide ? new Thickness(0, 0, 16, 0) : new Thickness(0, 0, 0, 8);
            Grid.SetRow(rows, sideBySide ? 0 : 1);
            Grid.SetColumn(rows, sideBySide ? 1 : 0);
            Grid.SetColumnSpan(rows, sideBySide ? 1 : 2);
            rows.Columns = twoColumns ? 2 : 1;
            for (int index = 0; index < rows.Children.Count; index++)
                ((FrameworkElement)rows.Children[index]).Margin = !twoColumns ? new Thickness(0) :
                    index % 2 == 0 ? new Thickness(0, 0, 12, 0) : new Thickness(12, 0, 0, 0);
            double listWidth = width - (sideBySide ? GamepadDiscPreview.Extent + 16 : 0);
            double columnWidth = twoColumns ? (listWidth - 24) / 2 : listWidth;
            foreach (var menu in selections) menu.Width = Math.Clamp(columnWidth - 30, 52, 230);
        };
        panel.Children.Add(body);
        var tip = SettingsRows.Text("按住左摇杆（PS 的 L3 / Xbox 的 LS）打开圆盘，推右摇杆选择动作，回中执行。提前松开左摇杆可取消。「长按加速」在推到该方向时开始，离开方向或松开左摇杆即恢复。", muted: true, size: 12);
        tip.Margin = new Thickness(0, 8, 0, 0);
        panel.Children.Add(tip);
        RefreshSelections();
        reset.Click += (_, _) => { if (!disposed && SaveBindings(GamepadBindings.Defaults())) RefreshSelections(); };
        RefreshStatus();
        return panel;
    }

    internal void Update(BrowserPlayer? player, bool remoteAvailable = false)
    {
        dispatcher.VerifyAccess();
        if (disposed) return;
        if (remoteAvailable) player = null;
        if (!ReferenceEquals(this.player, player) || remoteAvailable != this.remoteAvailable) CancelSession();
        this.player = player;
        this.remoteAvailable = remoteAvailable;
        RefreshAnchor();
        if (!settings.EnableGamepad)
        {
            StopPoller();
            return;
        }
        if (workerStop is null) StartPoller();
        if (!CanUseGamepad()) CancelSession();
        else if (disc is { IsVisible: true } visible && !TryPlace(visible, null, repositionOnly: true)) CancelSession();
    }

    internal static nint DiscAnchor(nint visiblePlayer, bool remoteAvailable, nint foreground) =>
        remoteAvailable ? foreground : visiblePlayer;

    private void RefreshAnchor()
    {
        // The client has no browser window. Keep the disc on the foreground monitor
        // and cancel pending input if focus moves before the next stick report.
        var next = DiscAnchor(player is { Visible: true } ? player.Handle : 0, remoteAvailable,
            remoteAvailable ? GameForeground.GetForegroundWindow() : 0);
        if (next == anchor) return;
        CancelSession();
        anchor = next;
    }

    private bool CanUseGamepad() => !disposed && settings.EnableGamepad && anchor != 0 && (remoteAvailable || player is { Visible: true }) &&
        !locked && !suspended && (SuppressInput?.Invoke() != true) &&
        Keyboard.FocusedElement is not (TextBoxBase or PasswordBox);

    private void HandleReport(GamepadReport report)
    {
        if (remoteAvailable) RefreshAnchor();
        var result = controls.Update(report, bindings, CanUseGamepad());
        if (result.DeviceListChanged) RefreshStatus();
        if (result.Selection is not { } selection) return;
        if (selection.Release is not null) ReleaseHold();
        if (!selection.Active)
        {
            disc?.Dismiss();
            return;
        }
        if (!TryPlace(null, selection.Highlight))
        {
            CancelSession();
            return;
        }
        if (selection.Press is { } press && !holdSent)
        {
            holdSent = true;
            dispatch(press, InputPhase.Pressed);
        }
        if (selection.Fire is { } fire) dispatch(fire, InputPhase.Pressed);
    }

    private bool TryPlace(GamepadDisc? existing, int? highlight, bool repositionOnly = false)
    {
        try
        {
            var window = existing ?? (disc ??= new GamepadDisc());
            return repositionOnly ? window.Reposition(anchor) : window.Present(anchor, bindings, highlight);
        }
        catch (InvalidOperationException)
        {
            CloseDisc();
            status("无法显示手柄快捷圆盘。");
            return false;
        }
        catch (Win32Exception)
        {
            CloseDisc();
            status("无法定位手柄快捷圆盘。");
            return false;
        }
    }

    private void CancelSession()
    {
        controls.Cancel();
        disc?.Dismiss();
        ReleaseHold();
    }

    private void ReleaseHold()
    {
        if (!holdSent) return;
        holdSent = false;
        dispatch(PlayerAction.HoldRate, InputPhase.Released);
    }

    private void CloseDisc()
    {
        var window = disc;
        disc = null;
        window?.Close();
    }

    private bool SaveBindings(GamepadBindings next)
    {
        try { next.Save(dataFolder); }
        catch (IOException) { status("手柄映射未保存：请检查数据目录。"); return false; }
        catch (UnauthorizedAccessException) { status("手柄映射未保存：数据目录不可写。"); return false; }
        CancelSession();
        bindings = next;
        status("已保存手柄映射。");
        return true;
    }

    private void StartPoller()
    {
        var previous = worker;
        var owner = new CancellationTokenSource();
        workerStop = owner;
        pollerStatus = PollerStatus.Connecting;
        SubscribeToSystemEvents();
        RefreshStatus();
        worker = Task.Run(async () =>
        {
            var stop = owner.Token;
            try
            {
                await previous.ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                await PollerTransport.RunAsync(executable,
                    (report, token) => OnUiAsync(owner, token, () => HandleReport(report)),
                    (state, token) => OnUiAsync(owner, token, () => SetPollerStatus(state)), stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                if (!stop.IsCancellationRequested)
                {
                    try { await OnUiAsync(owner, stop, () =>
                    {
                        HandleReport(new(GamepadReportKind.Reset));
                        SetPollerStatus(PollerStatus.Failed);
                    }).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
            }
        });
    }

    private Task OnUiAsync(CancellationTokenSource owner, CancellationToken stop, Action action) =>
        dispatcher.HasShutdownStarted ? Task.CompletedTask : dispatcher.InvokeAsync(() =>
        {
            if (!disposed && !stop.IsCancellationRequested && ReferenceEquals(workerStop, owner)) action();
        }, DispatcherPriority.Background, stop).Task;

    private void StopPoller()
    {
        if (workerStop is { } owner)
        {
            workerStop = null;
            owner.Cancel();
            _ = ReleaseOwnerAsync(worker, owner);
            UnsubscribeFromSystemEvents();
            controls.Update(new(GamepadReportKind.Reset), bindings, false);
        }
        CancelSession();
        CloseDisc();
        RefreshStatus();
    }

    private static async Task ReleaseOwnerAsync(Task finishing, CancellationTokenSource owner)
    {
        try { await finishing.ConfigureAwait(false); }
        catch (Exception) { }
        finally { owner.Dispose(); }
    }

    private void SetPollerStatus(PollerStatus next)
    {
        pollerStatus = next;
        RefreshStatus();
        if (next is PollerStatus.Missing or PollerStatus.Unavailable or PollerStatus.Failed) status(StatusText(next));
    }

    private void RefreshStatus()
    {
        if (statusView?.TryGetTarget(out var text) != true) return;
        if (!settings.EnableGamepad || disposed)
        {
            text!.Text = "手柄输入已关闭。";
            return;
        }
        var devices = controls.Devices.GroupBy(model => model)
            .Select(group => group.Count() > 1 ? $"{DeviceName(group.Key)} ×{group.Count()}" : DeviceName(group.Key));
        var connected = string.Join("、", devices);
        text!.Text = connected.Length > 0 ? $"已连接：{connected}" : StatusText(pollerStatus);
    }

    private static string StatusText(PollerStatus state) => state switch
    {
        PollerStatus.Listening => "正在监听，尚未检测到手柄。",
        PollerStatus.Restarting => "手柄输入中断，正在重试…",
        PollerStatus.Missing => "手柄辅助程序缺失，请检查安装包。",
        PollerStatus.Unavailable => "Windows 的手柄输入后端不可用。",
        PollerStatus.Failed => "手柄辅助程序停止；请关闭后重新启用手柄。",
        _ => "正在启动手柄辅助程序…"
    };

    private static string DeviceName(GamepadModel model) => model switch
    {
        GamepadModel.DualShock4 => "DualShock 4",
        GamepadModel.DualSense => "DualSense",
        GamepadModel.DualSenseEdge => "DualSense Edge",
        _ => "Xbox / XInput"
    };

    private void SubscribeToSystemEvents()
    {
        try { SystemEvents.PowerModeChanged += OnPowerMode; powerEvents = true; }
        catch (InvalidOperationException) { }
        try { SystemEvents.SessionSwitch += OnSessionSwitch; sessionEvents = true; }
        catch (InvalidOperationException) { }
    }

    private void UnsubscribeFromSystemEvents()
    {
        if (powerEvents) SystemEvents.PowerModeChanged -= OnPowerMode;
        if (sessionEvents) SystemEvents.SessionSwitch -= OnSessionSwitch;
        powerEvents = sessionEvents = suspended = locked = false;
    }

    private void OnPowerMode(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode is PowerModes.Suspend or PowerModes.Resume)
            PostInterruption(() => suspended = args.Mode == PowerModes.Suspend);
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs args)
    {
        if (args.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)
            PostInterruption(() => locked = args.Reason == SessionSwitchReason.SessionLock);
    }

    private void PostInterruption(Action change)
    {
        if (dispatcher.HasShutdownStarted) return;
        dispatcher.InvokeAsync(() =>
        {
            if (disposed || workerStop is null) return;
            change();
            CancelSession();
        }, DispatcherPriority.Input);
    }

    public void Dispose()
    {
        dispatcher.VerifyAccess();
        if (disposed) return;
        disposed = true;
        StopPoller();
        player = null;
        remoteAvailable = false;
        anchor = 0;
    }
}
