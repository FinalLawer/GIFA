using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Gifa.Bearing;

namespace Gifa.Tests;

internal static class WindowCaptureChecks
{
    private sealed class TestWindow : Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    internal static Task RunAsync()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Run();
                completed.SetResult();
            }
            catch (Exception ex) { completed.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completed.Task;
    }

    private static void Run()
    {
        const int size = 96;
        var outer = new Rectangle(-2130, -320, 410, 321);
        var inner = new Rectangle(-2125, -284, 400, 280);
        if (WindowMapCapture.ClientCrop(outer, inner, outer.Size, size) != new Rectangle(5, 36, size, size) ||
            WindowMapCapture.ClientCrop(inner, inner, inner.Size, size) != new Rectangle(0, 0, size, size))
            throw new InvalidOperationException("Incorrect client origin with negative screen coordinates");
        Reject(() => WindowMapCapture.ClientCrop(outer, inner, inner.Size, size));
        Reject(() => WindowMapCapture.ClientCrop(outer, inner, outer.Size, inner.Height + 1));
        Reject(() => WindowMapCapture.ClientCrop(outer, inner, outer.Size, 0));

        using var window = new TestWindow
        {
            Text = "GIFA WGC test", ShowInTaskbar = false, StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(400, 280), BackColor = Color.Black
        };
        window.Paint += (_, e) =>
        {
            e.Graphics.FillRectangle(Brushes.Red, 0, 0, 48, 48);
            e.Graphics.FillRectangle(Brushes.Lime, 48, 0, 48, 48);
            e.Graphics.FillRectangle(Brushes.Blue, 0, 48, 48, 48);
            e.Graphics.FillRectangle(Brushes.White, 48, 48, 48, 48);
        };
        Exception? failure = null;
        bool passed = false;
        window.Shown += async (_, _) =>
        {
            try
            {
                window.Refresh();
                var client = window.RectangleToScreen(window.ClientRectangle);
                var target = new GameMapCapture.Target(window.Handle, (uint)Environment.ProcessId, client,
                    Screen.FromHandle(window.Handle).Bounds);
                using var cover = new TestWindow
                {
                    ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, FormBorderStyle = FormBorderStyle.None,
                    Location = client.Location, ClientSize = new Size(120, 120), BackColor = Color.Magenta
                };
                cover.Show();
                cover.Refresh();
                await Task.Delay(350);
                var point = new Point(client.X + 48, client.Y + 48);
                if (WindowFromPoint(point) != cover.Handle)
                    throw new InvalidOperationException("Synthetic overlay is not covering the test window");
                var cancelled = new CancellationToken(true);
                try
                {
                    await WindowMapCapture.CaptureAsync(target, size, cancelled, () => true);
                    throw new InvalidOperationException("Pre-cancelled capture succeeded");
                }
                catch (OperationCanceledException ex) when (ex.CancellationToken == cancelled) { }
                try
                {
                    await WindowMapCapture.CaptureAsync(target with { Process = 0 }, size, CancellationToken.None, () => true);
                    throw new InvalidOperationException("Mismatched process was accepted");
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("边框位置")) { }
                try
                {
                    await WindowMapCapture.CaptureAsync(target, size, CancellationToken.None);
                    throw new InvalidOperationException("Default capture accepted a non-game test window");
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("保持原神在前台")) { }

                // The third authorization check runs after TryGetNextFrame, before copying the crop.
                using var inFlight = new CancellationTokenSource();
                int cancellationChecks = 0;
                try
                {
                    await WindowMapCapture.CaptureAsync(target, size, inFlight.Token, () =>
                    {
                        if (++cancellationChecks == 3) inFlight.Cancel();
                        return true;
                    });
                    throw new InvalidOperationException("Capture returned pixels after in-flight cancellation");
                }
                catch (OperationCanceledException ex) when (cancellationChecks == 3 && ex.CancellationToken == inFlight.Token) { }
                int foregroundChecks = 0;
                try
                {
                    await WindowMapCapture.CaptureAsync(target, size, CancellationToken.None, () => ++foregroundChecks < 3);
                    throw new InvalidOperationException("Capture returned pixels after losing the foreground");
                }
                catch (InvalidOperationException ex) when (foregroundChecks == 3 && ex.Message.Contains("保持原神在前台")) { }

                // The same HWND must still be usable after both aborted sessions.
                var frame = await WindowMapCapture.CaptureAsync(target, size, CancellationToken.None, () => true);
                if (WindowFromPoint(point) != cover.Handle)
                    throw new InvalidOperationException("Synthetic overlay moved during capture");
                CheckGrid(frame, Color.Red, Color.Lime, Color.Blue, Color.White);

                // Capture the borderless overlay itself using a different pattern to detect stale pixels.
                cover.Paint += (_, e) =>
                {
                    e.Graphics.FillRectangle(Brushes.White, 0, 0, 48, 48);
                    e.Graphics.FillRectangle(Brushes.Blue, 48, 0, 48, 48);
                    e.Graphics.FillRectangle(Brushes.Lime, 0, 48, 48, 48);
                    e.Graphics.FillRectangle(Brushes.Red, 48, 48, 48, 48);
                };
                cover.Refresh();
                await Task.Delay(150);
                var borderless = new GameMapCapture.Target(cover.Handle, (uint)Environment.ProcessId,
                    cover.RectangleToScreen(cover.ClientRectangle), Screen.FromHandle(cover.Handle).Bounds);
                var second = await WindowMapCapture.CaptureAsync(borderless, size, CancellationToken.None, () => true);
                CheckGrid(second, Color.White, Color.Blue, Color.Lime, Color.Red);
                passed = true;
            }
            catch (Exception ex) { failure = ex; }
            finally { window.Close(); }
        };
        Application.Run(window);
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        if (!passed || !window.IsDisposed) throw new InvalidOperationException("Window check did not complete");
        Console.WriteLine("PASS WGC covered and borderless crops, PID rejection, foreground loss, pre- and mid-capture cancellation");

        static void CheckGrid(RgbaSquare frame, Color topLeft, Color topRight, Color bottomLeft, Color bottomRight)
        {
            if (frame.Edge != size || frame.Pixels.Length != size * size * 4)
                throw new InvalidOperationException("Unexpected WGC capture dimensions");
            foreach (int y in new[] { 12, 47, 48, 84 })
            foreach (int x in new[] { 12, 47, 48, 84 })
            {
                var color = y < 48 ? x < 48 ? topLeft : topRight : x < 48 ? bottomLeft : bottomRight;
                int i = frame.Offset + frame.Stride * y + 4 * x;
                if (Math.Abs(frame.Pixels[i] - color.R) > 30 || Math.Abs(frame.Pixels[i + 1] - color.G) > 30 ||
                    Math.Abs(frame.Pixels[i + 2] - color.B) > 30 || frame.Pixels[i + 3] != 255)
                    throw new InvalidOperationException($"Unexpected WGC client pixel at ({x},{y})");
            }
        }
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Invalid WGC bounds were accepted");
    }

    [DllImport("user32")] private static extern nint WindowFromPoint(Point point);
}
