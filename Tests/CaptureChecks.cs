using System;
using System.Drawing;
using Gifa.Bearing;

namespace Gifa.Tests;

internal static class CaptureChecks
{
    internal static void Run()
    {
        static void Reject(Action action, string reason)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Capture accepted " + reason);
        }

        var display = new Rectangle(-2560, -360, 2560, 1440);
        var client = new Rectangle(-2500, -250, 1920, 1080);
        var target = new GameMapCapture.Target(101, 202, client, display);
        var area = target.Area(display);
        if (area != new Rectangle(-2500, -250, 410, 410) || target.Area(null) != area)
            throw new InvalidOperationException("Lost client origin, negative coordinates or physical size");
        var narrow = target with { Client = new Rectangle(-320, 0, 320, 640) };
        if (narrow.Area(null) != new Rectangle(-320, 0, 102, 102))
            throw new InvalidOperationException("Sample must respect the 32% width cap");
        Reject(() => target.Area(new Rectangle(0, 0, 1920, 1080)), "wrong monitor");
        Reject(() => (target with { Client = new Rectangle(-409, 0, 1920, 1080) }).Area(null), "split sample");
        Reject(() => (target with { Client = Rectangle.Empty }).Area(null), "empty client");
        Reject(() => (target with { Client = new Rectangle(-300, 0, 299, 480) }).Area(null), "tiny client");

        target.Confirm(target);
        Reject(() => target.Confirm(target with { Window = 102 }), "window switch");
        Reject(() => target.Confirm(target with { Process = 203 }), "process switch");
        Reject(() => target.Confirm(target with { Client = new Rectangle(-2499, -250, 1920, 1080) }), "movement");
        Reject(() => target.Confirm(target with { Client = new Rectangle(-2500, -250, 1930, 1080) }), "resize");
        Reject(() => target.Confirm(target with { Display = new Rectangle(-2560, 0, 2560, 1440) }), "display change");

        GameMapCapture.RequireUncovered(area, new Rectangle(area.Right, area.Top, 1, 30));
        Reject(() => GameMapCapture.RequireUncovered(area, new Rectangle(area.Right - 1, area.Top, 1, 30)), "edge overlay");
        Reject(() => GameMapCapture.RequireUncovered(area, new Rectangle(-2417, -205, 1, 1)), "interior overlay");
        byte[] pixels = [232, 201, 30, 0, 17, 40, 93, 9];
        GameMapCapture.ConvertBgrx(pixels);
        if (!pixels.AsSpan().SequenceEqual(new byte[] { 30, 201, 232, 255, 93, 40, 17, 255 }))
            throw new InvalidOperationException("Incorrect RGBA order or alpha");
        try
        {
            GameMapCapture.ConvertBgrx(new byte[] { 0, 0, 0, 255 });
            throw new Exception("Black frame accepted");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("黑帧")) { }
        foreach (bool compatibility in new[] { false, true })
        {
            try
            {
                GameMapCapture.CaptureAsync(target,display,compatibility,new System.Threading.CancellationToken(true))
                    .GetAwaiter().GetResult();
                throw new Exception("Cancelled capture succeeded");
            }
            catch (OperationCanceledException) { }
            Reject(() => GameMapCapture.CaptureAsync(target with { Window = 0 },display,compatibility,default)
                .GetAwaiter().GetResult(), "unconfirmed window");
        }
    }
}
