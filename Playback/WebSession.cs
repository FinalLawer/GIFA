using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Gifa.Playback;

internal sealed class WebSession(string folder) : IDisposable
{
    private Task<CoreWebView2Environment>? runtime;
    private Window? login;

    public string UserDataFolder => folder;
    internal CoreWebView2? LoginBrowser { get; private set; }
    public async Task<CoreWebView2Environment> GetEnvironmentAsync()
    {
        if (runtime is not null) return await runtime;
        Directory.CreateDirectory(folder);
        try
        {
            return await (runtime = CoreWebView2Environment.CreateAsync(userDataFolder: folder,
                options: new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required" }));
        }
        catch { runtime = null; throw; }
    }

    public static bool Allowed(string? address, bool login)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        return login ? uri.Host is "passport.bilibili.com" or "www.bilibili.com" : uri.Host == "www.bilibili.com";
    }

    public static void Secure(CoreWebView2 browser, bool login = false)
    {
        browser.Settings.AreDevToolsEnabled = false;
        browser.Settings.AreHostObjectsAllowed = false;
        browser.Settings.IsWebMessageEnabled = !login;
        browser.Settings.IsStatusBarEnabled = false;
        browser.Settings.IsBuiltInErrorPageEnabled = true;
        browser.NavigationStarting += (_, args) => { if (!Allowed(args.Uri, login)) args.Cancel = true; };
        browser.NewWindowRequested += (_, args) => args.Handled = true;
        browser.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        browser.DownloadStarting += (_, args) => args.Cancel = true;
    }

    internal static async Task<bool> HasSessionAsync(CoreWebView2 browser) =>
        (await browser.CookieManager.GetCookiesAsync("https://www.bilibili.com/"))
            .Any(cookie => cookie.Name == "SESSDATA" && !string.IsNullOrEmpty(cookie.Value));

    public async Task OpenLoginAsync(Window owner, Action<bool> accountChanged, Action authenticated)
    {
        if (login is not null)
        {
            if (login.WindowState == WindowState.Minimized) login.WindowState = WindowState.Normal;
            login.Activate();
            return;
        }
        var view = new WebView2();
        var popup = new Window
        {
            Width = Math.Min(SystemParameters.WorkArea.Width - 30, 1000), Height = Math.Min(SystemParameters.WorkArea.Height - 30, 640),
            Content = view, Owner = owner, Title = "账号登录", Topmost = true, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        login = popup;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        var expired = false;
        var polling = false;
        var started = DateTimeOffset.UtcNow;
        popup.Closed += (_, _) =>
        {
            expired = true;
            timer.Stop();
            if (ReferenceEquals(login, popup)) { login = null; LoginBrowser = null; }
            view.Dispose();
        };
        view.SizeChanged += (_, _) =>
        {
            if (view.ActualWidth > 0 && view.ActualHeight > 0)
                view.ZoomFactor = Math.Clamp(Math.Min(view.ActualWidth / 1120, view.ActualHeight / 665), 0.5, 1);
        };
        popup.Show();
        try
        {
            var environment = await GetEnvironmentAsync();
            if (expired) return;
            await view.EnsureCoreWebView2Async(environment);
            if (expired || view.CoreWebView2 is not { } browser) return;
            LoginBrowser = browser;
            Secure(browser, login: true);
            await browser.AddScriptToExecuteOnDocumentCreatedAsync("""
                if (top === window && location.origin === 'https://passport.bilibili.com' && location.pathname === '/login') {
                    document.addEventListener('DOMContentLoaded', () => {
                        const style = document.createElement('style');
                        style.textContent = 'body > footer#biliMainFooter{display:none!important}.login_wp{padding-bottom:20px!important}';
                        (document.head || document.documentElement).appendChild(style);
                    }, { once:true });
                }
                """);
            var wasLoggedIn = await HasSessionAsync(browser);
            if (expired) return;
            accountChanged(wasLoggedIn);
            browser.Navigate("https://passport.bilibili.com/login");
            timer.Tick += async (_, _) =>
            {
                if (expired || DateTimeOffset.UtcNow - started > TimeSpan.FromMinutes(5)) { timer.Stop(); return; }
                if (polling) return;
                polling = true;
                try
                {
                    var loggedIn = await HasSessionAsync(browser);
                    if (expired || wasLoggedIn == loggedIn) return;
                    wasLoggedIn = loggedIn;
                    accountChanged(loggedIn);
                    if (loggedIn)
                    {
                        popup.Close();
                        authenticated();
                    }
                }
                catch (Exception error) { System.Diagnostics.Trace.TraceWarning(error.Message); }
                finally { polling = false; }
            };
            timer.Start();
        }
        catch when (expired) { }
        catch
        {
            popup.Close();
            throw;
        }
    }

    public void Dispose() => login?.Close();
}
