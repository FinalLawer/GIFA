using System.Windows;
using System.Windows.Controls;
using Gifa.Input;
using Gifa.Lan;

namespace Gifa;

public partial class Launcher
{
    private bool firstNetwork = true;
    private CancellationTokenSource? search;

    internal void RefreshNetwork()
    {
        if (NetworkState == null) return;
        var link = host.Network;
        if (firstNetwork && link.Ready)
        {
            firstNetwork = false;
            NetworkRole.SelectedValue = host.LanHost ? "host" : host.LanClient ? "client" :
                link.Paired ? (link.SavedHost == "" ? "host" : "client") : "local";
            if (HostIp.Text.Length == 0) HostIp.Text = link.SavedHost;
        }
        var pending = !host.LanHost && !host.LanClient && host.Settings.LanRole != "local";
        var mode = pending ? "双机模式尚未恢复" : host.LanHost ? "播放端" : host.LanClient ? "游戏端" : "本机模式";
        NetworkState.Text = $"{mode}  ·  {link.Status}" + (host.LanAddress == "" ? "" : $"  {host.LanAddress}");
        NetworkHelp.Text = pending ? "本机跟跑已暂停。请检查连接或重新配对，也可以选择「回到本机」恢复本机设置。" :
            host.DiscoveryFailed ? "自动发现不可用，请在游戏端输入地址。" :
            host.LanClient && host.LanSummary != "" ? host.LanSummary :
            "仅在可信的家庭网络启用。配对后下次启动自动连接，回到本机会停止联网并保留配对。";
        LocalOnly.IsEnabled = host.LanHost || host.LanClient || host.Settings.LanRole != "local";
        ForgetDevice.IsEnabled = link.Ready && (link.Paired || link.Status.Contains("不可用") || link.Status.Contains("解除配对"));
        HostScreen.Visibility = host.LanHost ? Visibility.Visible : Visibility.Collapsed;
        RemoteShow.Visibility = RemotePlay.Visibility = host.LanClient ? Visibility.Visible : Visibility.Collapsed;
        RemoteShow.IsEnabled = RemotePlay.IsEnabled = host.RemoteReady;
        CodeEntry.Visibility = link.Paired ? Visibility.Collapsed : Visibility.Visible;
        if (link.Paired) CodeEntry.Clear();
        PairCode.Text = link.Code;
        PairCode.Visibility = link.Code == "" ? Visibility.Collapsed : Visibility.Visible;
        ConnectClient.IsEnabled = StartHosting.IsEnabled = link.Ready;
        StartHosting.Content = host.LanHost ? "重启播放端" : "启动播放端";
        RefreshPlaybackActions();
    }

    private void NetworkRoleChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ClientDetails == null) return;
        var role = NetworkRole.SelectedValue as string;
        HostDetails.Visibility = role == "host" ? Visibility.Visible : Visibility.Collapsed;
        ClientDetails.Visibility = role == "client" ? Visibility.Visible : Visibility.Collapsed;
        if (role == "host") LoadAdapters();
        else if (role == "client" && host.Network.SavedHost != "" && HostIp.Text.Length == 0) HostIp.Text = host.Network.SavedHost;
        // Opening the settings pane only previews the role. Discovery starts on explicit search.
    }

    private void LoadAdapters()
    {
        var choices = Discovery.Local();
        HostAdapter.ItemsSource = choices;
        HostAdapter.SelectedItem = choices.FirstOrDefault(a => a.Address.ToString() == host.Settings.LanAddress) ?? choices.FirstOrDefault();
    }
    private void RefreshAdapters(object sender, RoutedEventArgs args) => LoadAdapters();
    private void StartHostingClicked(object sender, RoutedEventArgs args)
    {
        if (HostAdapter.SelectedItem is Discovery.Adapter a) host.StartLan("host", a.Address.ToString(), "");
        else host.Status("未找到可用的局域网 IPv4 地址。");
    }
    private void LocalClicked(object sender, RoutedEventArgs args)
    {
        search?.Cancel();
        host.StartLan("local", "", "");
        if (!host.LanHost && !host.LanClient) NetworkRole.SelectedValue = "local";
    }
    private void ForgetDeviceClicked(object sender, RoutedEventArgs args)
    {
        if (MessageBox.Show(this, "解除后两台电脑都要重新配对。继续吗？", "解除本机配对", MessageBoxButton.OKCancel,
            MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        LocalClicked(sender, args);
        if (host.LanClient || host.LanHost) return;
        host.Network.Forget();
        HostIp.Clear();
        CodeEntry.Clear();
    }
    private void ConnectClientClicked(object sender, RoutedEventArgs args) => host.StartLan("client", HostIp.Text.Trim(), CodeEntry.Text.Trim());
    private async void HostScreenClicked(object sender, RoutedEventArgs args) => await host.TryAsync(host.ToggleHostScreenAsync);
    private async void RemotePlayClicked(object sender, RoutedEventArgs args) => await host.RunActionAsync(PlayerAction.TogglePlay);
    private async void RemoteShowClicked(object sender, RoutedEventArgs args) => await host.RunActionAsync(PlayerAction.ToggleVisible);
    private void SelectHost(object sender, SelectionChangedEventArgs args)
    {
        if (FoundHosts.SelectedItem is string address) HostIp.Text = address;
    }
    private async void FindHostClicked(object sender, RoutedEventArgs args)
    {
        if (search != null) return;
        using var cancel = search = new();
        FindHost.IsEnabled = false;
        FindHint.Text = "正在搜索同网段播放端…";
        try
        {
            var before = HostIp.Text;
            var addresses = await Discovery.FindAsync(cancel.Token);
            if (cancel.IsCancellationRequested) { FindHint.Text = ""; return; }
            FoundHosts.ItemsSource = addresses;
            FoundHosts.Visibility = addresses.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (addresses.Length == 1 && HostIp.Text == before) HostIp.Text = addresses[0];
            FindHint.Text = addresses.Length switch
            {
                0 => "未发现播放端。可以直接填入播放端显示的 IPv4。",
                1 => "发现 " + addresses[0] + "，请核对地址。",
                _ => "发现多台设备，请选择播放端。"
            };
        }
        catch (Exception) { FindHint.Text = "搜索不可用，请直接填写播放端地址。"; }
        finally { FindHost.IsEnabled = true; search = null; }
    }
}
