using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Gifa.Bearing;
using Gifa.Gamepad;
using Gifa.Overlays;

namespace Gifa.Tests;

// A WPF Dispatcher starts Application even if Run() was never called.
// Never start the production profile, tray or keyboard service from a check.
internal sealed class CheckApp : App
{
    internal CheckApp()
    {
        ShutdownMode=ShutdownMode.OnExplicitShutdown;
        foreach(var name in new[]{"Dark","Controls"})
            Resources.MergedDictionaries.Add(new ResourceDictionary { Source=new Uri("/GIFA;component/Themes/"+name+".xaml",UriKind.Relative) });
    }
    protected override void OnStartup(StartupEventArgs args) { }
}

internal static class SettingsChecks
{
    internal static void Run(string destination)
    {
        var temp=Directory.CreateTempSubdirectory("ui-check-").FullName;
        if (Directory.Exists(destination)) throw new IOException("Choose a new settings check output directory.");
        Directory.CreateDirectory(destination);
        var app=new CheckApp();

        using var host=new DesktopSession(app,temp,verification:true);
        host.Settings.SidebarExpanded=false;
        var w=new Launcher(host) { WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-28000,Top=-28000,ShowActivated=false,ShowInTaskbar=false };
        using var layer=new BearingLayer(temp,host.Settings,()=>{},_=>{});
        using var pad=new GamepadLayer(temp,host.Settings,()=>{},_=>{},(_,_)=>{});
        using var projections=new ProjectionLayer(host.Settings,()=>{},_=>{});
        using var update = new Gifa.Update.UpdatePanel(_ => { });
        w.BindUpdateSettings(update.CreateView());
        w.BindBearingSettings(layer.SettingsPanel());
        w.BindGamepadSettings(pad.SettingsPanel());
        w.BindProjectionSettings(projections.SettingsPanel());
        w.RefreshNetwork();
        w.Show();
        void Flush()
        {
            w.UpdateLayout();
            w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
            w.UpdateLayout();
        }
        void Snap(string name)
        {
            Flush();
            var target=new RenderTargetBitmap((int)w.Root.ActualWidth,(int)w.Root.ActualHeight,96,96,PixelFormats.Pbgra32);
            target.Render(w.Root);
            var file=new PngBitmapEncoder();
            file.Frames.Add(BitmapFrame.Create(target));
            using var stream=File.Open(Path.Combine(destination,name+".png"), FileMode.CreateNew);
            file.Save(stream);
        }
        var nav=new[]{ w.BearingNavigation,w.DisplayNavigation,w.VideoNavigation,w.ShortcutsNavigation,
            w.PadNavigation,w.AssistanceNavigation,w.LinkNavigation,w.GeneralNavigation,w.GuideNavigation };
        var pages=new[]{w.BearingPage,w.PlayerPage,w.VideoPage,w.ShortcutsPage,w.PadPage,w.AssistancePage,
            w.LinkPage,w.SettingsPage,w.GuidePage};
        foreach(var width in new[]{1100,800})
        {
            w.Width=width;
            w.Height=width==800 ? 450 : 720;
            w.GeneralNavigation.IsChecked=true;
            w.ThemeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Flush();
            Console.WriteLine($"Palette light={host.Settings.LightTheme} resource={app.Resources["BackgroundBrush"]} surface={w.Workspace.Background}");
            if (app.Windows.Count!=1) throw new InvalidOperationException("Unexpected window in isolated settings check");
            if (((SolidColorBrush)w.Workspace.Background).Color.R>128 != host.Settings.LightTheme)
                throw new InvalidOperationException("Palette not applied");
            foreach(var i in Enumerable.Range(0,nav.Length))
            {
                nav[i].IsChecked=true;
                Flush();
                if (!pages[i].IsVisible || pages.Count(page=>page.IsVisible)!=1 ||
                    w.PageTitle.Text!=nav[i].Content.ToString() || w.SidebarExpanded!=(nav[i]!=w.GuideNavigation))
                    throw new InvalidOperationException("Navigation failed "+nav[i].Content);
                if (w.NewGuide.IsVisible!=(nav[i]==w.GuideNavigation) ||
                    w.GuideFolderFilter.IsVisible!=(nav[i]==w.GuideNavigation) ||
                    w.AutoStory.IsVisible!=(nav[i]==w.AssistanceNavigation))
                    throw new InvalidOperationException("Incorrect first guide, category or assistance visibility");
                if (w.GeneralNavigation.TransformToAncestor(w.SideList).Transform(new Point(0, w.GeneralNavigation.ActualHeight)).Y >
                    w.SideList.ActualHeight + 1 || w.GeneralNavigation.ActualHeight < 30)
                    throw new InvalidOperationException("General settings clipped in sidebar");
                Snap($"{width}-{nav[i].Tag}");
                if(nav[i]==w.BearingNavigation)
                {
                    w.BearingPage.ScrollToBottom();
                    Snap($"{width}-follow");
                    w.BearingPage.ScrollToTop();
                }
                if(nav[i]==w.LinkNavigation)
                {
                    w.NetworkRole.SelectedValue="client";
                    Flush();
                    if (!w.ClientDetails.IsVisible || host.LanClient || host.LanHost || w.HostDetails.IsVisible)
                        throw new InvalidOperationException("Network role preview");
                    w.NetworkRole.SelectedValue="local";
                }
                if(nav[i]==w.ShortcutsNavigation)
                {
                    var options=(StackPanel)w.ShortcutOptions.Content;
                    var filter=options.Children.OfType<WrapPanel>().Single();
                    foreach(RadioButton category in filter.Children)
                    {
                        category.IsChecked=true;
                        int expected=category.Content.ToString() switch { "全部"=>15,"播放"=>7,"跟跑"=>3,_=>5 };
                        if (w.KeyList.Items.Count!=expected) throw new InvalidOperationException("Key filter");
                    }
                    var preview=options.Children.OfType<Expander>().Single();
                    preview.IsExpanded=true;
                    Snap($"{width}-preview");
                    preview.IsExpanded=false;
                    ((RadioButton)filter.Children[0]).IsChecked=true;
                }
            }
        }
        w.GeneralNavigation.IsChecked=true;
        host.Settings.LanRole = "client";
        w.RefreshNetwork();
        if (!w.LocalOnly.IsEnabled || !w.NetworkHelp.Text.Contains("回到本机") ||
            !w.NetworkState.Text.Contains("尚未恢复")) throw new InvalidOperationException("Missing LAN recovery prompt");
        w.LocalOnly.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        w.RefreshNetwork();
        if (host.Settings.LanRole != "local" || w.LocalOnly.IsEnabled || !w.NetworkState.Text.Contains("本机模式"))
            throw new InvalidOperationException("Failed to return to local mode");
        w.SettingsSearch.Text="更新";
        ((Button)w.SettingsResults.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Flush();
        if (!w.SettingsPage.IsVisible || w.UpdateSettings.Content is not Expander { IsVisible: true } ||
            w.SettingsPage.VerticalOffset <= 0) throw new InvalidOperationException("Update settings missing");
        w.SettingsSearch.Text="回退";
        Snap("search");
        ((Button)w.SettingsResults.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Flush();
        if(!w.BearingPage.IsVisible || w.BearingPage.VerticalOffset<=0 || w.SettingsSearch.Text!="")
            throw new InvalidOperationException("Settings search did not navigate to rewind");
        layer.OpenGuide("check",484281260,null);
        layer.UsePreset("pangolin");
        w.BearingPage.ScrollToTop();
        Snap("author");
        w.ForceClose();
        Console.WriteLine("PASS 9 launcher destinations, first guide and categories, both themes, 2 sizes, 4 key filters and preset preview");
    }
}
