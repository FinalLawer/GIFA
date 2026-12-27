using System;
using System.Drawing;
using System.IO;
using System.Linq;
using Gifa.Core;
using Gifa.Bearing;
using Gifa.Playback;

namespace Gifa;

internal static class Program
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--settings", var output])
        {
            Tests.SettingsChecks.Run(output);
            return;
        }
        if (args.Contains("--window-capture"))
        {
            Tests.WindowCaptureChecks.RunAsync().GetAwaiter().GetResult();
            Console.WriteLine("PASS window capture");
            return;
        }
        Tests.FollowCaptureChecks.Run();
        Tests.FollowMatchChecks.Run();
        Console.WriteLine("PASS follow checks");
        if (args is ["--pairs", var directory])
        {
            Tests.FollowMatchChecks.RunPairs(directory);
            return;
        }
        CalibrationChecks.Run();
        var temp = Directory.CreateTempSubdirectory("dual-check-").FullName;
        Tests.LayoutChecks.Run(temp);
        Console.WriteLine("PASS layout memory");
        var a = new DisplayTarget("A", "main", new Rectangle(0, 0, 2560, 1440), true);
        var b = new DisplayTarget("B", "left", new Rectangle(-1920, -240, 1920, 1080), false);
        var s = new AppSettings
        {
            ScreenMode = "dual",
            GameScreen = "B",
            VideoScreen = "A",
            GameOnlyHotkeys = true,
            ForwardSeconds = 10,
            BackSeconds = 3
        };
        var store = new SettingsStore(temp);
        File.WriteAllText(Path.Combine(temp, "settings.json"), """{"Volume":0.25}""");
        Check(store.Load() is { ScreenMode: "single", HideOnGameExit: false, EnableBearing: false, EnableViewBearing: false, LanRole: "local", Volume: .25 },
            "legacy profile keeps floating playback");
        store.Save(s);
        var saved = store.Load();
        Check(saved.GameOnlyHotkeys && saved.ForwardSeconds == 10 && saved.BackSeconds == 3, "game controls persist");
        DisplayPlan Plan(params DisplayTarget[] connected) => DisplayPlan.Resolve(connected, saved.ScreenMode, saved.GameScreen, saved.VideoScreen);
        Check(Plan(a, b) is { Game.Id: "B", Video.Id: "A" }, "manual pair with negative origin");
        Check(!Plan(a).Dual && !Plan(b).Dual && !Plan().Dual, "disconnected");
        Check(Plan(b, a).Dual && Plan(b, a).Game == b, "reconnect and enumeration order");
        Check(!Plan(a, b with { Id = "C" }).Dual, "no silent substitution");
        Check(!Plan(a, b with { Bounds = a.Bounds }).Dual, "mirrored screens");
        Check(!DisplayPlan.Resolve([a, b], "dual", "A", "A").Dual, "duplicate selection");
        Check(!DisplayPlan.Resolve([a, b], "single", "A", "B").Dual, "explicit single");
        Check(DisplayPlan.Resolve([b, a], "auto", "", "").Game == a, "automatic primary");
        Check(DisplayPlan.Resolve([a, b], "auto", "B", "").Video == a, "automatic foreground game on secondary");
        s.BackSeconds = -3;
        s.ForwardSeconds = 600;
        s.ScreenMode = "unsafe";
        store.Save(s);
        Check(store.Load() is { ScreenMode: "single", BackSeconds: 5, ForwardSeconds: 5 }, "invalid preference fallback");
        var prefs = new BearingPreferences(temp, error => throw new Exception(error));
        saved.HideOnGameExit = true;
        store.Save(saved);
        Check(store.Load().HideOnGameExit, "exit option enabled");
        saved.HideOnGameExit = false;
        store.Save(saved);
        Check(!store.Load().HideOnGameExit, "exit option persisted");
        prefs.SelectVideo("alpha", 484281260, "renamed");
        Check(prefs.Active.Id == "pangolin", "Pangolin UID");
        prefs.SelectVideo("beta", 431073645);
        Check(prefs.Active.Id == "builtin", "Ying UID");
        prefs.SelectVideo("gamma", 0, "提瓦特高级特工穿山甲");
        Check(prefs.Active.Id == "pangolin" && BearingPreferences.AuthorLayout(12, "你的影月月") == null, "author fallback");
        prefs.Select("builtin");
        prefs.Remember("alpha");
        prefs.SelectVideo("alpha", 484281260);
        Check(prefs.Active.Id == "builtin", "manual overrides UID");
        var proposed = new BearingRoi(.14, .25, .137);
        Check(prefs.Create("自动标定 1", proposed), "create confirmed layout");
        prefs.Remember("calibrated");
        prefs.Save();
        prefs = new BearingPreferences(temp, error => throw new Exception(error));
        Check(prefs.SelectVideo("calibrated", 484281260) && prefs.Active.Roi == proposed, "confirmed layout survives restart and profile match");
        prefs.Select("builtin");
        var old = new MarkerPlacement(257, 158, 85);
        prefs.CommitPlacement(old);
        prefs.SetScreen(b);
        prefs.CommitPlacement(new(-1800, -150, 80));
        prefs.Remember("one");
        prefs.Select("pangolin");
        prefs.Remember("two");
        prefs.Save();
        prefs = new BearingPreferences(temp, error => throw new Exception(error));
        Check(prefs.Placement == old, "single marker independent");
        prefs.SetScreen(b with { Bounds = new Rectangle(2560, 0, 1920, 1080) });
        Check(prefs.Placement == new MarkerPlacement(2680, 90, 80), "monitor translation");
        prefs.SetScreen(b with { Bounds = new Rectangle(0, 0, 2880, 1620) });
        Check(prefs.Placement == new MarkerPlacement(180, 135, 120), "resolution scaling");
        prefs.SetScreen(null);
        Check(prefs.Placement == old, "single marker restored");
        Check(prefs.SelectVideo("two") && prefs.Active.Id == "pangolin" && prefs.SelectVideo("one")
            && prefs.Active.Id == "builtin", "per-guide layouts");
        var rate = new VideoSample("rate-selected", "", "", 3, 2, 60, true, false, false, 0, true, 2, 1280, 720, 0, 1, 0, "", 11);
        Check(!BrowserPlayer.CanSaveRate(rate with { Kind = "ratechange" }, null, 11)
            && !BrowserPlayer.CanSaveRate(rate, 2, 11) && !BrowserPlayer.CanSaveRate(rate, null, 12)
            && BrowserPlayer.CanSaveRate(rate with { RateRevision = 12 }, null, 12), "late hold sample ignored");
        SyntheticMap();
        InputChecks.Run();
        Console.WriteLine("PASS input suite");
        Gifa.Tests.DeviceChecks.Run(temp);
        Check(Lan.Request.Fresh(2000, 1350) && !Lan.Request.Fresh(2000, 1349) && !Lan.Request.Fresh(2000, 2001), "stale and future timestamps");
        Check(new Lan.Request(1, 1, 1, "jump", 0, -10).Allowed && !new Lan.Request(1, 1, 1, "jump", 0, 80).Allowed &&
              !new Lan.Request(1, 1, 1, "open").Allowed && !new Lan.Request(1, 1, 1, "sync", 8).Allowed, "bounded remote actions");
        var adapter = new Lan.Discovery.Adapter(System.Net.IPAddress.Parse("192.168.10.1"), System.Net.IPAddress.Parse("255.255.255.0"), "test");
        Check(adapter.Contains(System.Net.IPAddress.Parse("192.168.10.2")) && !adapter.Contains(System.Net.IPAddress.Parse("192.168.11.2")) &&
            !Lan.Discovery.Private(System.Net.IPAddress.Loopback), "selected subnet only");
        var config = new AppSettings { LanRole = "client", LanAddress = "192.168.10.1" };
        store.Save(config);
        Check(store.Load().LanRole == "client" && store.Load().LanAddress == config.LanAddress, "restart role");
        store.Save(saved);
        FollowPreferences(temp);
        if (args.Contains("--desktop")) Native(temp);
    }

    private static void FollowPreferences(string temp)
    {
        var directory = Directory.CreateDirectory(Path.Combine(temp, "follow-settings")).FullName;
        var settingsPath = Path.Combine(directory, "settings.json");
        File.WriteAllText(settingsPath, "{\"enableBearing\":false}");
        var store = new SettingsStore(directory);
        var settings = store.Load();
        int saves = 0;
        BearingLayer Layer(AppSettings options, bool restoringLan = false) => new(directory, options,
            () => { store.Save(options); saves++; }, error => throw new InvalidOperationException(error), restoringLan);

        using (var layer = Layer(settings))
        {
            Check(!settings.EnableFollow && !layer.Following && !settings.EnableBearing, "legacy config defaults follow off");
            layer.SetFollowPreference(true);
            Check(layer.Following && store.Load().EnableFollow && saves == 1, "user opt-in persists");
        }

        using (var layer = Layer(store.Load()))
        {
            Check(layer.Following && saves == 1, "local restart resumes follow without saving");
            layer.SetLanMode(true, false);
            layer.SetFollowPreference(false);
            Check(!layer.Following && !layer.FollowAvailable && store.Load().EnableFollow && saves == 1,
                "LAN host pauses capture and retains local preference");
            layer.SetLanMode(false, true);
            Check(!layer.Following && !layer.FollowAvailable, "LAN client keeps follow paused");
            layer.SetLanMode(false, false);
            Check(layer.Following && saves == 1, "returning to local resumes follow without saving");
        }

        settings = store.Load();
        settings.LanRole = "client";
        settings.LanAddress = "192.168.10.1";
        store.Save(settings);
        using (var layer = Layer(store.Load(), restoringLan: true))
        {
            layer.SetFollowPreference(false);
            Check(!layer.Following && !layer.FollowAvailable && store.Load().EnableFollow && saves == 1,
                "unavailable LAN restore keeps follow paused and preference intact");
            layer.SetLanMode(false, false);
            Check(layer.Following && layer.FollowAvailable && saves == 1,
                "explicit local selection resumes when the saved LAN role could not start");
        }

        using (var layer = Layer(store.Load(), restoringLan: true))
        {
            Check(!layer.Following, "no follow capture while LAN role is restoring");
            layer.SetLanMode(false, true);
            Check(!layer.Following, "LAN restore never enables local follow");
            layer.SetLanMode(false, false);
            Check(layer.Following, "explicit local selection resumes after LAN startup");
            layer.SetFollowPreference(false);
            Check(!layer.Following && !store.Load().EnableFollow && saves == 2, "explicit off persists");
        }

        using (var layer = Layer(store.Load()))
        {
            layer.SetLanMode(false, true);
            layer.SetLanMode(false, false);
            Check(!layer.Following && saves == 2, "restart and LAN role changes preserve explicit off");
        }
    }

    private static void SyntheticMap()
    {
        var arrow = new ArrowRecognizer();
        var cone = new ConeRecognizer();
        var image = new RgbaSquare(new byte[96 * 96 * 4], 96);
        Check(arrow.Recognize(image, 170).Reading == null && cone.Recognize(image, 240).Reading == null, "blank map rejected");
        foreach (var angle in new[] { 0, 90, 180, 270 })
        {
            double radians = angle * Math.PI / 180;
            for (int y = 0; y < 96; y++)
                for (int x = 0; x < 96; x++)
                {
                    var dx = x - 47.5;
                    var dy = 47.5 - y;
                    var forward = dx * Math.Cos(radians) + dy * Math.Sin(radians);
                    var side = Math.Abs(-dx * Math.Sin(radians) + dy * Math.Cos(radians));
                    var cyan = forward <= 14 && forward >= -7 - side * .55 && side <= (15 - forward) * .55;
                    var light = (byte)(forward >= side ? 112 : 70);
                    int i = image.At(x, y);
                    image.Pixels[i] = cyan ? (byte)0 : light;
                    image.Pixels[i + 1] = image.Pixels[i + 2] = cyan ? (byte)240 : light;
                    image.Pixels[i + 3] = 255;
                }
            var a = arrow.Recognize(image, 170).Reading;
            var c = cone.Recognize(image, 240).Reading;
            Check(a != null && Math.Abs(BearingAngles.Difference(a.Value.Degrees, angle)) < 6, $"synthetic arrow {angle} ({a})");
            Check(c != null && Math.Abs(BearingAngles.Difference(c.Value.Degrees, angle)) < 6, $"synthetic view {angle} ({c})");
        }
    }

    private static void Native(string temp)
    {
        var screens = DisplayTarget.Connected();
        Console.WriteLine("Monitor count " + screens.Length);
        using (var window = new NativeVideoWindow(null, IntPtr.Zero))
        {
            var original = window.SaveBounds();
            foreach (var screen in screens)
            {
                Check(window.SetDualScreen(screen.Bounds) && window.SetPresentation(false, 1), "Win32 fullscreen");
                Check(window.DualScreen && !window.Visible && !window.PassThrough &&
                    window.ContentBounds.Size == screen.Bounds.Size && window.SaveBounds() == original, "hidden full video surface");
                Check(window.SetDualScreen(null) && window.SaveBounds() == original, "Win32 restored");
            }
        }
        var app = new Tests.CheckApp();

        using (var session = new DesktopSession(app, temp, verification: true))
        {
            var launcher = new Launcher(session);
            launcher.Measure(new System.Windows.Size(1120, 680));
            launcher.Arrange(new System.Windows.Rect(0, 0, 1120, 680));
            Check(launcher.DisplayMode.SelectedValue is string && launcher.ShortcutOptions.Content != null, "WPF settings loaded");
            Check(launcher.HideOnGameExit.IsChecked == false, "load disabled exit option");
            using (var layer = new BearingLayer(temp, new AppSettings(), () => { }, _ => { }))
                layer.SettingsPanel().Measure(new System.Windows.Size(640, double.PositiveInfinity));
            new System.Windows.Interop.WindowInteropHelper(launcher).EnsureHandle();
            var preview = new BearingRoiEditor(launcher, new(.148, .25, .15), new RgbaSquare(new byte[256 * 256 * 4], 256),
                640, 360, _ => throw new Exception("unexpected zoom"), new FrameArea(0, 0, 223d / 640, 223d / 360, 223));
            preview.Measure(new System.Windows.Size(560, 680));
            Check(preview.Roi == new BearingRoi(.148, .25, .15), "preview preserves candidate");
            preview.Close();
            launcher.ForceClose();
        }
        var dispatcher = app.Dispatcher;
        var frame = new System.Windows.Threading.DispatcherFrame();
        Exception? failure = null;
        dispatcher.InvokeAsync(async () =>
        {
            try { await Gifa.Tests.LinkChecks.RunAsync(temp); }
            catch (Exception e) { failure = e; }
            finally { frame.Continue = false; }
        });
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        if (failure != null) throw new Exception("LAN failure", failure);
        Console.WriteLine("PASS LAN link");
        app.Shutdown();
    }
}
