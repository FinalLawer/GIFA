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
    private bool settingsExpanded = true;

    internal Launcher(DesktopSession host)
    {
        this.host = host;
        InitializeComponent();
        var work = SystemParameters.WorkArea;
        Width = Math.Round(Math.Min(1280, Math.Min(Math.Max(800, work.Width - 80), Math.Max(450, work.Height - 70) * 16 / 9)));
        Height = Math.Round(Width * 9 / 16);
        using var identity = WindowsIdentity.GetCurrent();
        var elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        ShortcutElevation.Visibility = elevated ? Visibility.Collapsed : Visibility.Visible;
        ElevationBanner.Visibility = elevated || host.Settings.ElevationHintSeen ? Visibility.Collapsed : Visibility.Visible;
        if (ElevationBanner.Visibility == Visibility.Visible)
        {
            Loaded += (_, _) =>
            {
                host.Settings.ElevationHintSeen = true;
                host.SaveSoon();
            };
        }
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
        if (IsAddingGuide || (adding && IsFirstGuide) || string.IsNullOrWhiteSpace(text) || text == DesktopSession.ReadyStatus || !IsLoaded) return;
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
        if (GuideNavigation.IsChecked==true)
        {
            host.Settings.SidebarExpanded=!SidebarExpanded;
            host.SaveSoon();
        }
        else settingsExpanded=!SidebarExpanded;
        ApplySidebar(!SidebarExpanded);
    }

    private void PageSelected(object sender, RoutedEventArgs args)
    {
        if (sender is not RadioButton { Tag: string page } || GuidePage is null) return;
        EndRecording();
        PageTitle.Text = ((RadioButton)sender).Content.ToString();
        ApplySidebar(page=="guides" ? host.Settings.SidebarExpanded : settingsExpanded);
        VideoPage.Visibility = PageVisibility("video");
        LinkPage.Visibility = PageVisibility("link");
        PadPage.Visibility = PageVisibility("pad");
        PageIcon.Symbol = page;
        GuidePage.Visibility = PageVisibility("guides");
        BearingPage.Visibility = PageVisibility("bearing");
        PlayerPage.Visibility = PageVisibility("player");
        ShortcutsPage.Visibility = PageVisibility("shortcuts");
        AssistancePage.Visibility = PageVisibility("assistance");
        SettingsPage.Visibility = PageVisibility("settings");
        Visibility PageVisibility(string name) => page == name ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchSettings(object sender, TextChangedEventArgs args)
    {
        if (SettingsResults==null) return;
        SettingsResults.Children.Clear();
        var query=SettingsSearch.Text.Trim();
        if (query.Length==0) return;
        (RadioButton Nav, FrameworkElement Target,string Title,string Keywords)[] entries =
        [
            (BearingNavigation,BearingSettings,"选择攻略布局、对齐游戏","方位 标定 穿山甲 影月月 自动识别 摆放 圆环 取样"),
            (BearingNavigation,BearingSettings,"显示博主位置、查找回退位置","智能跟跑 地形 金环 菱形 红箭头 绿弧 方向 识别详情"),
            (DisplayNavigation,DisplayMode,"选择游戏屏和攻略屏","显示与布局 扩展屏 自动 双屏 交换 主屏 副屏"),
            (DisplayNavigation,HideOnGameExit,"退出原神后隐藏攻略","自动关闭 隐藏标记"),
            (DisplayNavigation,FloatHint,"置顶、透明度、点击穿透","不透明度 沉浸 只显示视频 变淡"),
            (VideoNavigation,VolumeControl,"视频音量、隐藏推荐","声音 静音 网页"),
            (VideoNavigation,HoldRateControl,"长按加速与循环倍速","播放速度"),
            (VideoNavigation,ProjectionSettings,"弹幕与字幕","投影 字号"),
            (ShortcutsNavigation,ShortcutOptions,"修改键位与前进、后退时长","鼠标 侧键 键盘 预设 猫娘 前台 回退 加速 管理员 权限"),
            (AssistanceNavigation,AutoStory,"自动剧情","原神 对白 选项 每日委托 探索派遣"),
            (PadNavigation,GamepadSettings,"设置摇杆圆盘","手柄 L3 Xbox PS"),
            (LinkNavigation,NetworkRole,"两台电脑配对","电脑 局域网 配对码 连接 本机 LAN 播放端 游戏端"),
            (GeneralNavigation,ResumePreference,"启动时续播、关闭到托盘","打开 继续播放 退出"),
            (GeneralNavigation,ThemeButton,"切换深色和浅色","主题 外观 颜色模式 夜间"),
            (GeneralNavigation,UpdateSettings,"软件更新","版本 更新 关于 GIFA")
        ];
        foreach (var (nav,target,title,words) in entries)
        {
            if (!$"{nav.Content} {title} {words}".Contains(query,StringComparison.OrdinalIgnoreCase)) continue;
            var result=new Button { Content=$"{nav.Content}   ›   {title}", HorizontalContentAlignment=HorizontalAlignment.Left,
                Margin=new Thickness(0,0,0,6), MinHeight=32 };
            result.Click+=(_,_) =>
            {
                SettingsSearch.Clear();
                nav.IsChecked=true;
                nav.Focus();
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!target.IsVisible) return;
                    if (target==BearingSettings && title.Contains("回退")) BearingPage.ScrollToBottom();
                    else if (target==BearingSettings) BearingPage.ScrollToTop();
                    else if (target==UpdateSettings) SettingsPage.ScrollToBottom();
                    else target.BringIntoView();
                }));
            };
            SettingsResults.Children.Add(result);
        }
        if (SettingsResults.Children.Count==0)
            SettingsResults.Children.Add(new TextBlock { Text="没找到相关设置，试试更短的关键词。",Margin=new Thickness(0,0,0,14) });
    }

    private void SettingsSearchKey(object sender, KeyEventArgs args)
    {
        if (args.Key==Key.Escape) { SettingsSearch.Clear(); args.Handled=true; }
        if (args.Key==Key.Enter && SettingsResults.Children.OfType<Button>().FirstOrDefault() is { } first)
        {
            first.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            args.Handled=true;
        }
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
            AutoStory.IsChecked = settings.EnableAutoStory;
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
        Immersion.IsEnabled = !host.LanClient && player is { DualScreen:false };
        FloatHint.Text=host.LanClient ? "请在播放攻略的电脑上调整浮窗。" :
            player?.DualScreen==true ? "当前全屏播放。切到浮窗后，可以调整下方选项。" :
            player==null ? "打开攻略浮窗后，可以使用「只显示视频」和「点击穿过浮窗」。" :
            player.Immersive ? "已隐藏播放控件。关闭「只显示视频」可恢复操作。" : "以下选项只影响浮窗。";
        VideoAdvice.Visibility=host.LanClient ? Visibility.Visible : Visibility.Collapsed;
        VideoAdvice.Text="当前由另一台电脑播放。下方设置仅用于本机播放。";
        Pin.IsEnabled = Fade.IsEnabled = OpacityControl.IsEnabled = !host.LanClient && player?.DualScreen != true;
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
            bool remote=host.LanHost || host.LanClient;
            bool manual=host.Settings.ScreenMode=="dual";
            ModeRow.Visibility=remote ? Visibility.Collapsed : Visibility.Visible;
            DisplayPair.Visibility=host.Screens.Length>=2 && (remote || manual) ? Visibility.Visible : Visibility.Collapsed;
            SwapButton.Visibility=remote ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetColumn(VideoScreenSelector,host.LanHost ? 0 : 2);
            Grid.SetColumnSpan(VideoScreenSelector,host.LanHost ? 3 : 1);
            Grid.SetColumnSpan(GameScreenSelector,host.LanClient ? 3 : 1);
            GameScreenSelector.Visibility=host.LanHost ? Visibility.Collapsed : Visibility.Visible;
            VideoScreenSelector.Visibility=host.LanClient ? Visibility.Collapsed : Visibility.Visible;
            DisplayHint.Text=host.Settings.ScreenMode switch
            {
                "single" => "攻略以小窗播放，接入其他屏幕时也不变。",
                "dual" => "分别选择游戏屏和攻略屏。只移动攻略和标记，不移动原神。",
                _ => "一块屏幕用浮窗。连接扩展屏后，攻略自动在游戏以外的屏幕全屏播放。"
            };
            DisplayAdvice.Text=remote ? "要改回同一台电脑播放，请到「双机连接」选择「回到本机」。" :
                manual && host.Screens.Length<2 ? "请接入第二块屏幕，并将 Windows 多显示器设为扩展。" :
                host.Settings.ScreenMode=="auto" && host.Screens.Length>=2 ? "要交换两块屏幕，请选「双屏 · 手动指定」。" :
                "看不到小地图标记时，请先将原神设为窗口或无边框模式。";
            DisplaySummary.Text = host.Layout.Status;
            MarkerVisibility.Content = host.MarkerHidden ? "显示地图标记" : "隐藏地图标记";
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
        var mode = host.LanHost ? host.Settings.ScreenMode : "dual";
        var gameId = mode=="dual" ? game.Id : host.Settings.GameScreen;
        await host.TryAsync(() => host.ChangeDisplaysAsync(mode, gameId, video.Id));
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
    internal void BindUpdateSettings(FrameworkElement content) => UpdateSettings.Content = content;
    internal void BindBearingSettings(FrameworkElement content) => BearingSettings.Content = content;
    internal void BindGamepadSettings(FrameworkElement content) => GamepadSettings.Content = content;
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

    private void AutoStoryChanged(object sender, RoutedEventArgs args)
    {
        if (!updating) host.SetAutoStory(AutoStory.IsChecked == true);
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
        Application.Current.Resources.MergedDictionaries[0]=palette;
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
    private void DismissElevationClicked(object sender, RoutedEventArgs args) => ElevationBanner.Visibility = Visibility.Collapsed;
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
        if (args.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
        {
            args.Handled=true;
            GeneralNavigation.IsChecked=true;
            SettingsPage.ScrollToTop();
            SettingsSearch.Focus();
            SettingsSearch.SelectAll();
        }
        else if (args.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            args.Handled = true;
            GuideNavigation.IsChecked = true;
            (IsFirstGuide ? NewGuide : SearchGuide).Focus();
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
