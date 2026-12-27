using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Gifa.UI;
using Microsoft.Win32;

namespace Gifa.Update;

internal sealed class UpdatePanel : IDisposable
{
    private enum Phase { Idle, Checking, Current, NoRelease, Available, Downloading, Saved, Canceled, Error }

    private static readonly string Prerelease = typeof(UpdatePanel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion.Split('+', 2)[0].Split('-', 2).ElementAtOrDefault(1) ?? string.Empty;
    private static readonly bool IsBeta = Prerelease == "beta" || Prerelease.StartsWith("beta.", StringComparison.Ordinal);
    private readonly Action<string> status;
    private readonly ReleaseUpdates updates = ReleaseUpdates.Create();
    private readonly Version? current = ReadCurrentVersion();
    private readonly Expander view;
    private readonly TextBlock phaseText = SettingsRows.Text("尚未检查更新", size: 14);
    private readonly TextBlock feedback = SettingsRows.Text(string.Empty, muted: true, size: 12);
    private readonly TextBlock hint = SettingsRows.Text(string.Empty, muted: true, size: 12);
    private readonly TextBlock latestVersion = SettingsRows.Text("—");
    private readonly TextBlock downloadSize = SettingsRows.Text("—");
    private readonly StackPanel transfer = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 12, 0, 0) };
    private readonly ProgressBar progress = new() { Height = 8 };
    private readonly TextBlock progressText = SettingsRows.Text(string.Empty, muted: true, size: 12);
    private readonly Button open = SettingsRows.Button("打开官方发布页", small: false);
    private readonly Button action = SettingsRows.Button("检查更新", small: false);
    private Uri officialPage = ReleaseUpdates.ReleasePage();
    private VerifiedUpdate? offer;
    private CancellationTokenSource? operation;
    private Phase phase;
    private bool updateAvailable, disposed;

    internal UpdatePanel(Action<string> status)
    {
        this.status = status;
        var body = new StackPanel { Margin = new Thickness(2, 12, 2, 12) };
        phaseText.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetLiveSetting(phaseText, AutomationLiveSetting.Polite);
        body.Children.Add(phaseText);
        feedback.Margin = new Thickness(0, 4, 0, 0);
        feedback.Visibility = Visibility.Collapsed;
        body.Children.Add(feedback);
        hint.Margin = new Thickness(0, 4, 0, 0);
        hint.Text = current is null ? "无法确认本机版本，仅可访问官方发布页。" : updates.HasTrustConfiguration
            ? "仅在点击后检查；不会自动安装。" : "此构建未配置受信的更新公钥，请从官方发布页手动更新。";
        body.Children.Add(hint);

        var facts = new UniformGrid { Columns = 4, Margin = new Thickness(0, 12, 0, 0) };
        var currentLabel = FormatVersion(current);
        if (IsBeta && current is not null) currentLabel += "-" + Prerelease;
        facts.Children.Add(Fact("当前版本", SettingsRows.Text(currentLabel)));
        facts.Children.Add(Fact("最新版本", latestVersion));
        facts.Children.Add(Fact("版本类型", SettingsRows.Text("Windows x64 ZIP")));
        facts.Children.Add(Fact("下载大小", downloadSize));
        facts.SizeChanged += (_, args) =>
        {
            if (args.WidthChanged) facts.Columns = Math.Clamp((int)((args.NewSize.Width + 12) / 140), 1, 4);
        };
        body.Children.Add(facts);

        AutomationProperties.SetName(progress, "下载及校验进度");
        progress.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
        progress.SetResourceReference(Control.BackgroundProperty, "FieldBrush");
        progressText.Margin = new Thickness(0, 5, 0, 0);
        transfer.Children.Add(progress);
        transfer.Children.Add(progressText);
        body.Children.Add(transfer);

        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        action.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(open);
        actions.Children.Add(action);
        var footer = new Border
        {
            Child = actions, Padding = new Thickness(2, 10, 2, 0), BorderThickness = new Thickness(0, 1, 0, 0)
        };
        footer.SetResourceReference(Border.BorderBrushProperty, "SeparatorBrush");
        var content = new StackPanel();
        content.Children.Add(body);
        content.Children.Add(footer);
        view = SettingsRows.Section("软件更新", "update", content, expanded: false);
        action.Click += async (_, _) =>
        {
            if (operation is { } pending)
            {
                pending.Cancel();
                RefreshButtons();
            }
            else await RunAsync(offer is null ? CheckAsync : SaveAsync);
        };
        open.Click += (_, _) => OpenPage();
        RefreshButtons();
    }

    internal FrameworkElement CreateView() => view;
    internal event Action<bool>? UpdateAvailableChanged;

    private static FrameworkElement Fact(string title, TextBlock value)
    {
        var fact = new StackPanel { Margin = new Thickness(0, 0, 12, 3) };
        fact.Children.Add(SettingsRows.Text(title, muted: true, size: 11.5));
        value.Margin = new Thickness(0, 3, 0, 0);
        fact.Children.Add(value);
        return fact;
    }

    private static string FormatVersion(Version? version) => version is null ? "—" : $"v{version}";

    private static string FormatSize(int? bytes) => bytes is { } size
        ? size >= 1024 * 1024 ? $"{size / (1024d * 1024):0.##} MiB（{size:N0} 字节）"
            : size >= 1024 ? $"{size / 1024d:0.##} KiB（{size:N0} 字节）" : $"{size:N0} 字节"
        : "—";

    private static Version? ReadCurrentVersion()
    {
        var version = typeof(UpdatePanel).Assembly.GetName().Version;
        return version is { Build: >= 0, Revision: 0 } ? ReleaseUpdates.ParseVersion(version.ToString(3)) : null;
    }

    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (current is null) return;
        offer = null;
        officialPage = ReleaseUpdates.ReleasePage();
        latestVersion.Text = downloadSize.Text = "—";
        SetUpdateAvailable(false);
        SetPhase(Phase.Checking, "正在检查官方发行…");
        var result = await updates.CheckAsync(current, cancellationToken, IsBeta);
        if (disposed) return;
        cancellationToken.ThrowIfCancellationRequested();
        officialPage = ReleaseUpdates.ReleasePage(result.Latest);
        offer = result.Offer;
        latestVersion.Text = FormatVersion(result.Latest);
        downloadSize.Text = FormatSize(offer?.Size);
        string version = $"GIFA {FormatVersion(result.Latest)}";
        var (next, message) = result.State switch
        {
            ReleaseState.None => (Phase.NoRelease, "官方发布页暂无符合约定的正式版。"),
            ReleaseState.Current => (Phase.Current, $"未发现更新（官方发行：{version}）。"),
            ReleaseState.NoArchive => (Phase.Available, $"{version} 没有符合约定的 Windows x64 ZIP。"),
            ReleaseState.NoTrust => (Phase.Available, $"发现 {version}，只能从官方发布页手动更新。"),
            ReleaseState.NoManifest => (Phase.Available, $"{version} 未发布签名清单，不能在应用内下载。"),
            ReleaseState.Rejected => (Phase.Available, $"{version} 的签名清单校验失败，不能在应用内下载。"),
            ReleaseState.Verified => (Phase.Available, $"{version} 的发布签名已验证。可保存 ZIP；不会自动安装。"),
            _ => (Phase.Error, "无法确认发行状态。")
        };
        SetUpdateAvailable(next == Phase.Available);
        SetPhase(next, message);
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (current is null || offer is not { } selected) return;
        var dialog = new OpenFolderDialog { Title = "选择保存 GIFA ZIP 的文件夹（不会安装）" };
        var owner = Window.GetWindow(view);
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true) return;
        cancellationToken.ThrowIfCancellationRequested();
        string directory = Path.GetFullPath(dialog.FolderName);
        if (File.Exists(Path.Combine(directory, selected.Name)))
            throw new UpdateFailure("此文件夹中已有同名 ZIP。请选择其他文件夹，应用不会覆盖文件。");

        offer = null;
        progressText.Text = "正在复查发布签名、下载并校验 ZIP…";
        SetPhase(Phase.Downloading, $"正在获取 GIFA v{selected.Version}…");
        byte[] bytes = await updates.DownloadAsync(current, selected, cancellationToken, IsBeta);
        cancellationToken.ThrowIfCancellationRequested();
        progressText.Text = "校验通过，正在保存 ZIP…";
        await SaveNewZipAsync(directory, selected.Name, bytes, cancellationToken);
        SetUpdateAvailable(false);
        SetPhase(Phase.Saved, $"已校验并保存 {selected.Name}。请在退出后手动解压到新目录。");
    }

    private static async Task SaveNewZipAsync(string directory, string name, byte[] bytes, CancellationToken cancellationToken)
    {
        string partial = Path.Combine(directory, $".gifa-{Guid.NewGuid():N}.partial");
        bool created = false;
        try
        {
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                created = true;
                await file.WriteAsync(bytes, cancellationToken);
                await file.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partial, Path.Combine(directory, name), overwrite: false);
            created = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new UpdateFailure("保存 ZIP 失败。请确认文件夹可写，且没有同名 ZIP。");
        }
        finally
        {
            if (created)
            {
                try { File.Delete(partial); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (disposed || operation is not null) return;
        using var pending = new CancellationTokenSource();
        operation = pending;
        RefreshButtons();
        try { await action(pending.Token); }
        catch (UpdateFailure error) { SetPhase(Phase.Error, error.Message); }
        catch (OperationCanceledException)
        {
            if (pending.IsCancellationRequested) SetPhase(Phase.Canceled, "操作已取消。");
            else SetPhase(Phase.Error, "访问 GitHub 超时，请稍后重试。");
        }
        catch (ObjectDisposedException) when (disposed) { }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException)
        {
            SetPhase(Phase.Error, "无法获取更新信息，请检查网络或打开官方发布页。");
        }
        finally
        {
            operation = null;
            if (!disposed) RefreshButtons();
        }
    }

    private void OpenPage()
    {
        if (disposed) return;
        try { using var browser = Process.Start(new ProcessStartInfo(officialPage.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            SetFeedback("无法打开浏览器，请手动访问 GitHub 上 FinalLawer/GIFA 的发布页，选择正式版 ZIP。");
        }
    }

    private void SetUpdateAvailable(bool available)
    {
        if (disposed || updateAvailable == available) return;
        updateAvailable = available;
        UpdateAvailableChanged?.Invoke(available);
    }

    private void SetPhase(Phase next, string message)
    {
        if (disposed) return;
        phase = next;
        phaseText.Text = next switch
        {
            Phase.Checking => "正在检查更新…",
            Phase.Current => "未发现新版本",
            Phase.NoRelease => "未找到正式版",
            Phase.Available => "发现新版本",
            Phase.Downloading => "正在下载更新…",
            Phase.Saved => "更新 ZIP 已保存",
            Phase.Canceled => "更新操作已取消",
            Phase.Error => "更新未完成",
            _ => "尚未检查更新"
        };
        phaseText.SetResourceReference(TextBlock.ForegroundProperty, next switch
        {
            Phase.Current or Phase.Saved => "SuccessBrush",
            Phase.Error => "DangerBrush",
            _ => "TextBrush"
        });
        SetFeedback(message);
        RefreshButtons();
    }

    private void SetFeedback(string message)
    {
        if (disposed) return;
        feedback.Text = message;
        feedback.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        status(message);
    }

    private void RefreshButtons()
    {
        bool busy = operation is not null;
        bool canceling = operation?.IsCancellationRequested == true;
        bool downloading = busy && phase == Phase.Downloading;
        bool manualOnly = current is null || (!busy && phase == Phase.Available && offer is null);
        transfer.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        progress.IsIndeterminate = downloading;
        action.Visibility = current is null ? Visibility.Collapsed : Visibility.Visible;
        action.IsEnabled = !canceling;
        action.Content = busy ? canceling ? "正在取消…" : downloading ? "取消下载" : "取消"
            : offer is not null ? "保存已验证 ZIP…" : phase == Phase.Available ? "重新检查" : "检查更新";
        open.SetResourceReference(FrameworkElement.StyleProperty, manualOnly ? "PrimaryButton" : "QuietButton");
        action.SetResourceReference(FrameworkElement.StyleProperty, manualOnly || busy ? "QuietButton" : "PrimaryButton");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        operation?.Cancel();
        updates.Dispose();
        UpdateAvailableChanged = null;
    }
}
