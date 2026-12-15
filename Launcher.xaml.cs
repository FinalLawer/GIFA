using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Gifa.Core;
using Gifa.Input;

namespace Gifa;

public partial class Launcher : Window
{
    internal sealed record PartChoice(int Number, string Label);
    private sealed record RateChoice(double Rate)
    {
        public string Label => $"{Rate:0.##} 倍";
    }

    public static readonly DependencyProperty SidebarExpandedProperty = DependencyProperty.Register(nameof(SidebarExpanded),
        typeof(bool), typeof(Launcher), new PropertyMetadata(false));
    public bool SidebarExpanded { get => (bool)GetValue(SidebarExpandedProperty); private set => SetValue(SidebarExpandedProperty, value); }

    private readonly DesktopSession host;
    private readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(3.2) };
    private bool updating = true;
    private bool closing;
    private bool closeRequestPending;
    private bool? appliedLightTheme;

    internal Launcher(DesktopSession host)
    {
        this.host = host;
        InitializeComponent();
        var work = SystemParameters.WorkArea;
        Width = Math.Round(Math.Min(1280, Math.Min(Math.Max(800, work.Width - 80), Math.Max(450, work.Height - 70) * 16 / 9)));
        Height = Math.Round(Width * 9 / 16);
        using var identity = WindowsIdentity.GetCurrent();
        ElevationBanner.Visibility = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
            ? Visibility.Collapsed : Visibility.Visible;
        toastTimer.Tick += (_, _) => { toastTimer.Stop(); ToastBox.Visibility = Visibility.Collapsed; };
        HoldRateControl.DisplayMemberPath = nameof(RateChoice.Label);
        HoldRateControl.ItemsSource = new[] { 1.25, 1.5, 2d, 2.5, 3d }.Select(rate => new RateChoice(rate)).ToArray();
        ApplySidebar(host.Settings.SidebarExpanded);
        RefreshDisplays();
        SetupGuideList();
        GuideNavigation.IsChecked = true;
        AllFilter.IsChecked = true;
        RefreshPreferences();
        ReloadShortcuts();
        RefreshQueue();
        RefreshPlaybackActions();
    }

    internal bool SuppressesHotkeys => closeRequestPending || IsActive && (recording != null || IsAddingGuide || Keyboard.FocusedElement is TextBoxBase);
    internal void Status(string text)
    {
        if (IsAddingGuide || string.IsNullOrWhiteSpace(text) || text == "选择攻略后开始跟跑" || !IsLoaded) return;
        Banner.Text = text;
        ToastBox.Visibility = Visibility.Visible;
        toastTimer.Stop();
        toastTimer.Start();
    }

    private void ApplySidebar(bool expanded)
    {
        SidebarExpanded = expanded;
        SidebarColumn.Width = new GridLength(expanded ? 184 : 48);
        RailHead.Margin = expanded ? new Thickness(9, 0, 9, 0) : new Thickness(0);
        SideList.Margin = expanded ? new Thickness(9, 6, 9, 6) : new Thickness(7, 8, 7, 6);
        Brand.HorizontalAlignment = expanded ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        Brand.Margin = expanded ? new Thickness(6, 0, 0, 0) : new Thickness(0);
        BrandText.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        BrandText.IsHitTestVisible = false;
        BearingNavigation.Margin = expanded ? new Thickness(0, 0, 0, 2) : new Thickness(0, 7, 0, 2);
        SidebarToggleRow.Height = new GridLength(expanded ? 0 : 32);
        Grid.SetRow(SidebarToggle, expanded ? 0 : 1);
        Grid.SetColumn(SidebarToggle, expanded ? 1 : 0);
        if (expanded) SidebarToggle.SetResourceReference(Control.BackgroundProperty, "SelectedBrush");
        else SidebarToggle.ClearValue(Control.BackgroundProperty);
        var label = expanded ? "收起侧栏" : "展开侧栏";
        AutomationProperties.SetName(SidebarToggle, label);
        SidebarToggle.ToolTip = label;
    }

    private void SidebarClicked(object sender, RoutedEventArgs args)
    {
        host.Settings.SidebarExpanded = !SidebarExpanded;
        ApplySidebar(host.Settings.SidebarExpanded);
        host.SaveSoon();
    }

    private void PageSelected(object sender, RoutedEventArgs args)
    {
        if (sender is not RadioButton { Tag: string page } || GuidePage is null) return;
        EndRecording();
        PageTitle.Text = page switch { "bearing" => "方位标定", "player" => "显示与布局", "shortcuts" => "快捷键", "settings" => "设置", _ => "攻略队列" };
        PageIcon.Symbol = page;
        GuidePage.Visibility = PageVisibility("guides");
        BearingPage.Visibility = PageVisibility("bearing");
        PlayerPage.Visibility = PageVisibility("player");
        ShortcutsPage.Visibility = PageVisibility("shortcuts");
        SettingsPage.Visibility = PageVisibility("settings");
        Visibility PageVisibility(string name) => page == name ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowShortcutsClicked(object sender, RoutedEventArgs args)
    {
        ShortcutsNavigation.IsChecked = true;
        ShortcutsNavigation.Focus();
    }

    private void CaptionState()
    {
        Shell.Margin = WindowState == WindowState.Maximized ? new Thickness(8, 8, 16, 16) : new Thickness(0, 0, 8, 8);
        MaximizeIcon.Symbol = WindowState == WindowState.Maximized ? "restore" : "maximize";
    }

    protected override void OnStateChanged(EventArgs args) { base.OnStateChanged(args); if (Shell is not null) CaptionState(); }
    private void MinimizeClicked(object sender, RoutedEventArgs args) => SystemCommands.MinimizeWindow(this);
    private void MaximizeClicked(object sender, RoutedEventArgs args)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseClicked(object sender, RoutedEventArgs args) => Close();

    internal void RefreshPreferences()
    {
        updating = true;
        try
        {
            var settings = host.Settings;
            Pin.IsChecked = settings.Pinned;
            Fade.IsChecked = settings.HoverFade;
            LeanPage.IsChecked = settings.LeanPage;
            VolumeControl.Value = settings.Muted ? 0 : settings.Volume;
            OpacityControl.Value = settings.Opacity;
            HoldRateControl.SelectedItem = ((RateChoice[])HoldRateControl.ItemsSource).FirstOrDefault(rate => rate.Rate == settings.HoldRate);
            ClosePreference.SelectedValue = settings.CloseAction;
            ResumePreference.IsChecked = settings.ResumeOnLaunch;
            SetPalette(settings.LightTheme);
        }
        finally { updating = false; }
    }

    internal void RefreshPlaybackActions()
    {
        var player = host.Player;
        StopPlayerButton.Visibility = player is null ? Visibility.Collapsed : Visibility.Visible;
        if (ActualWidth > 0) UpdateToolbarDensity(ActualWidth);
        var label = host.LanClient ? (host.RemoteVisible ? "远程攻略" : host.RemoteReady ? "远程已隐藏" : "等待攻略") : player is null ? "浮窗未启动" : player.DualScreen && player.Visible ? "双屏攻略" : player.Immersive ? "沉浸模式" : player.Visible ? "浮窗已启动" : "浮窗已隐藏";
        if (PlayerState.Text != label)
        {
            PlayerState.Text = label;
            PlayerIndicator.SetResourceReference(System.Windows.Shapes.Ellipse.FillProperty,
                player?.Visible == true || host.RemoteVisible ? "SuccessBrush" : "DimBrush");
        }
        Immersion.IsChecked = player?.Immersive == true;
        Pass.IsChecked = player?.Passthrough == true;
        Pass.IsEnabled = player is { Immersive: false, DualScreen: false };
        Immersion.IsEnabled = !host.LanClient && player?.DualScreen != true;
        Pin.IsEnabled = Fade.IsEnabled = OpacityControl.IsEnabled = player?.DualScreen != true;
    }

    private void ChangeGameExit(object sender, RoutedEventArgs args)
    {
        host.Settings.HideOnGameExit = HideOnGameExit.IsChecked == true;
        host.ResetGameWatch();
        host.SaveSoon();
    }

    private bool changingScreens;
    internal void RefreshDisplays()
    {
        changingScreens = true;
        try
        {
            HideOnGameExit.Visibility = MarkerVisibility.Visibility = host.LanHost ? Visibility.Collapsed : Visibility.Visible;
            HideOnGameExit.IsChecked = host.Settings.HideOnGameExit;
            DisplayMode.SelectedValue = host.Settings.ScreenMode;
            GameDisplay.ItemsSource = VideoDisplay.ItemsSource = host.Screens;
            GameDisplay.SelectedItem = host.Layout.Game ?? host.Screens.FirstOrDefault(s => s.Id == host.Settings.GameScreen) ?? host.Screens.FirstOrDefault();
            VideoDisplay.SelectedItem = host.Layout.Video ?? host.Screens.FirstOrDefault(s => s.Id == host.Settings.VideoScreen) ??
                host.Screens.FirstOrDefault(s => !Equals(s, GameDisplay.SelectedItem));
            GameDisplay.IsEnabled = VideoDisplay.IsEnabled = host.Screens.Length >= 2;
            DisplaySummary.Text = host.Layout.Status;
            MarkerVisibility.Content = host.MarkerHidden ? "显示方向" : "隐藏方向";
        }
        finally { changingScreens = false; }
    }

    private async void DisplayModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (changingScreens || DisplayMode.SelectedValue is not string mode) return;
        await host.TryAsync(() => host.ChangeDisplaysAsync(mode, mode == "auto" ? "" : host.Settings.GameScreen,
            mode == "auto" ? "" : host.Settings.VideoScreen));
    }

    private async void ScreenChanged(object sender, SelectionChangedEventArgs args)
    {
        if (changingScreens || GameDisplay.SelectedItem is not DisplayTarget game || VideoDisplay.SelectedItem is not DisplayTarget video) return;
        if (game == video)
        {
            var previous = args.RemovedItems.OfType<DisplayTarget>().FirstOrDefault(s => host.Screens.Contains(s) && s != game)
                ?? host.Screens.FirstOrDefault(s => s != game);
            if (previous == null) return;
            if (sender == GameDisplay) video = previous;
            else game = previous;
        }
        await host.TryAsync(() => host.ChangeDisplaysAsync("dual", game.Id, video.Id));
    }

    private async void SwapDisplays(object sender, RoutedEventArgs args)
    {
        if (GameDisplay.SelectedItem is DisplayTarget game && VideoDisplay.SelectedItem is DisplayTarget video)
            await host.TryAsync(() => host.ChangeDisplaysAsync("dual", video.Id, game.Id));
        else host.Status("请先连接扩展屏。");
    }

    private async void DetectDisplays(object sender, RoutedEventArgs args) =>
        await host.TryAsync(() => host.ChangeDisplaysAsync(host.Settings.ScreenMode, host.Settings.GameScreen, host.Settings.VideoScreen));
    private void MarkerVisibilityClicked(object sender, RoutedEventArgs args) => host.ToggleMarker();
    private void GoToBearing(object sender, RoutedEventArgs args) => BearingNavigation.IsChecked = true;

    internal void BindProjectionSettings(FrameworkElement content) => ProjectionSettings.Content = content;
    internal void BindBearingSettings(FrameworkElement content) => BearingSettings.Content = content;
    internal void BindGamepadSettings(FrameworkElement content) => GamepadSettings.Content = content;
    internal void BindUpdateSettings(FrameworkElement content) => UpdateSettings.Content = content;
    internal void SetUpdateAvailable(bool available) => UpdateDot.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
    internal void SetAccountState(string? nickname)
    {
        var hasLogin = nickname is not null;
        AccountText.Text = hasLogin ? string.IsNullOrWhiteSpace(nickname) ? "已登录 B 站" : nickname : "登录 B 站";
        AccountButton.ToolTip = hasLogin ? AccountText.Text + " · 打开账号登录" : "登录 B 站";
        AccountText.SetResourceReference(TextBlock.ForegroundProperty, hasLogin ? "SuccessBrush" : "MutedBrush");
        AutomationProperties.SetName(AccountButton, AccountText.Text);
    }

    private async void LoginClicked(object sender, RoutedEventArgs args) => await host.TryAsync(host.LoginAsync);
    private void StopClicked(object sender, RoutedEventArgs args) => host.StopPlayer();
    private async void ImmersionClicked(object sender, RoutedEventArgs args)
    {
        await host.RunActionAsync(PlayerAction.ToggleImmersion);
        RefreshPlaybackActions();
    }
    private async void PassClicked(object sender, RoutedEventArgs args)
    {
        await host.RunActionAsync(PlayerAction.TogglePassThrough);
        RefreshPlaybackActions();
    }

    private async void LeanPageChanged(object sender, RoutedEventArgs args)
    {
        if (updating) return;
        host.Settings.LeanPage = LeanPage.IsChecked == true;
        host.SaveSoon();
        if (host.Player is { } player) await host.TryAsync(player.ApplyPageRenderingAsync);
    }

    private async void PlaybackPreferenceChanged(object sender, RoutedEventArgs args)
    {
        if (updating) return;
        var settings = host.Settings;
        settings.Pinned = Pin.IsChecked == true;
        settings.HoverFade = Fade.IsChecked == true;
        if (ReferenceEquals(sender, VolumeControl))
        {
            settings.Volume = VolumeControl.Value;
            settings.Muted = VolumeControl.Value == 0;
        }
        settings.Opacity = OpacityControl.Value;
        if (HoldRateControl.SelectedItem is RateChoice rate) settings.HoldRate = rate.Rate;
        await host.TryAsync(host.ApplyPlaybackSettingsAsync);
    }
    private void LauncherPreferenceChanged(object sender, RoutedEventArgs args)
    {
        if (updating) return;
        host.Settings.ResumeOnLaunch = ResumePreference.IsChecked == true;
        host.SaveSoon();
    }

    private void ClosePreferenceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || ClosePreference.SelectedValue is not LauncherCloseAction action) return;
        host.Settings.CloseAction = action;
        host.SaveSoon();
    }

    private void ThemeClicked(object sender, RoutedEventArgs args)
    {
        host.Settings.LightTheme = !host.Settings.LightTheme;
        SetPalette(host.Settings.LightTheme);
        host.SaveSoon();
    }
    private void SetPalette(bool light)
    {
        if (appliedLightTheme == light) return;
        var palette = new ResourceDictionary { Source = new Uri(light ? "/GIFA;component/Themes/Light.xaml" : "/GIFA;component/Themes/Dark.xaml", UriKind.Relative) };
        Application.Current.Resources.MergedDictionaries[0] = palette;
        appliedLightTheme = light;
        ThemeLabel.Text = light ? "切换为深色" : "切换为浅色";
        ThemeIcon.Symbol = light ? "moon" : "sun";
        AutomationProperties.SetName(ThemeButton, ThemeLabel.Text);
        UpdateCaption(light);
    }

    protected override void OnSourceInitialized(EventArgs args)
    {
        base.OnSourceInitialized(args);
        UpdateCaption(host.Settings.LightTheme);
    }

    private void UpdateCaption(bool light)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        var dark = light ? 0 : 1;
        _ = DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    private void ElevationClicked(object sender, RoutedEventArgs args) => host.RequestElevation();

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (AccountText is not null) UpdateToolbarDensity(sizeInfo.NewSize.Width);
    }

    private void UpdateToolbarDensity(double width)
    {
        var visibility = width <= 1000 ? Visibility.Collapsed : Visibility.Visible;
        AccountText.Visibility = StopPlayerText.Visibility = visibility;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs args)
    {
        if (IsAddingGuide)
        {
            if (args.Key == Key.Escape) { args.Handled = true; CloseAdd(); }
            return;
        }
        if (recording is not null) { CaptureKey(args); return; }
        if (args.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            args.Handled = true;
            GuideNavigation.IsChecked = true;
            SearchGuide.Focus();
        }
        else base.OnPreviewKeyDown(args);
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs args)
    {
        if (!CaptureMouse(args)) base.OnPreviewMouseDown(args);
    }

    protected override void OnDeactivated(EventArgs args)
    {
        EndRecording();
        base.OnDeactivated(args);
    }

    internal void ForceClose() { search?.Cancel(); closing = true; Close(); }
    protected override void OnClosing(System.ComponentModel.CancelEventArgs args)
    {
        base.OnClosing(args);
        if (args.Cancel || closing || host.IsExiting || Dispatcher.HasShutdownStarted) return;
        args.Cancel = true;
        if (closeRequestPending) return;
        closeRequestPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(ChooseCloseAction));
    }

    private void ChooseCloseAction()
    {
        try
        {
            if (closing || host.IsExiting || !IsVisible) return;
            EndRecording();
            var action = host.Settings.CloseAction;
            if (action == LauncherCloseAction.Ask)
            {
                var prompt = new UI.LauncherCloseDialog(this);
                if (prompt.ShowDialog() != true || host.IsExiting || closing) return;
                action = prompt.Choice;
                if (prompt.Remember)
                {
                    host.Settings.CloseAction = action;
                    host.SaveSoon();
                }
            }
            if (action == LauncherCloseAction.HideToTray) host.HideLauncher();
            else if (action == LauncherCloseAction.Exit) host.Exit();
        }
        finally { closeRequestPending = false; }
    }

    protected override void OnClosed(EventArgs args)
    {
        toastTimer.Stop();
        CancelCover();
        base.OnClosed(args);
    }
}
