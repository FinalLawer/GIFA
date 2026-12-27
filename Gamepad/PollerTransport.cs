using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Gifa.Gamepad;

internal enum PollerStatus { Connecting, Listening, Restarting, Missing, Unavailable, Failed }

internal static class PollerTransport
{
    private const int MaxLineBytes = 512;
    private const int RestartLimit = 3;
    private static readonly TimeSpan StopGrace = TimeSpan.FromMilliseconds(800);

    internal static async Task RunAsync(string executable, Func<GamepadReport, CancellationToken, Task> receive,
        Func<PollerStatus, CancellationToken, Task> status, CancellationToken stop)
    {
        try
        {
            if (!File.Exists(executable))
            {
                await status(PollerStatus.Missing, stop).ConfigureAwait(false);
                return;
            }
            for (var attempt = 0; attempt <= RestartLimit; attempt++)
            {
                stop.ThrowIfCancellationRequested();
                if (attempt > 0)
                    await Task.Delay(TimeSpan.FromSeconds(1), stop).ConfigureAwait(false);
                var unavailable = false;
                try { unavailable = await PumpAsync(executable, receive, status, stop).ConfigureAwait(false); }
                catch (IOException) { }
                catch (Win32Exception) { }
                catch (InvalidOperationException) { }
                catch (UnauthorizedAccessException) { }

                stop.ThrowIfCancellationRequested();
                await receive(new(GamepadReportKind.Reset), stop).ConfigureAwait(false);
                if (unavailable)
                {
                    await status(PollerStatus.Unavailable, stop).ConfigureAwait(false);
                    return;
                }
                await status(attempt == RestartLimit ? PollerStatus.Failed : PollerStatus.Restarting, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static async Task<bool> PumpAsync(string executable, Func<GamepadReport, CancellationToken, Task> receive,
        Func<PollerStatus, CancellationToken, Task> status, CancellationToken stop)
    {
        using var process = Process.Start(new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        }) ?? throw new IOException("Could not start the gamepad helper.");
        using var input = stop.UnsafeRegister(static state => CloseInput((Process)state!), process);
        using var stopReading = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var diagnostics = DrainErrorAsync(process.StandardError.BaseStream, stopReading.Token);
        Task<bool>? frames = null;
        try
        {
            await status(PollerStatus.Listening, stop).ConfigureAwait(false);
            frames = ReadReportsAsync(process.StandardOutput.BaseStream, receive, stopReading.Token);
            return await frames.WaitAsync(stop).ConfigureAwait(false);
        }
        finally
        {
            input.Dispose();
            CloseInput(process);
            if (!await WaitForExitAsync(process).ConfigureAwait(false))
            {
                TryTerminate(process);
                await WaitForExitAsync(process).ConfigureAwait(false);
            }
            stopReading.Cancel();
            await ObserveAsync(diagnostics).ConfigureAwait(false);
            if (frames is not null) await ObserveAsync(frames).ConfigureAwait(false);
        }
    }

    internal static async Task<bool> ReadReportsAsync(Stream stream, Func<GamepadReport, CancellationToken, Task> receive,
        CancellationToken stop)
    {
        var chunk = new byte[2048];
        var line = new byte[MaxLineBytes];
        var length = 0;
        var discarding = false;
        while (true)
        {
            var count = await stream.ReadAsync(chunk.AsMemory(), stop).ConfigureAwait(false);
            if (count == 0) return false;
            for (var index = 0; index < count; index++)
            {
                var next = chunk[index];
                if (next != '\n')
                {
                    if (length == line.Length) discarding = true;
                    if (!discarding) line[length++] = next;
                    continue;
                }
                var valid = !discarding && length > 0;
                var payload = line.AsMemory(0, length);
                length = 0;
                discarding = false;
                if (!valid || !TryParseReport(payload, out var report)) continue;
                if (report.Kind == GamepadReportKind.Unavailable) return true;
                await receive(report, stop).ConfigureAwait(false);
            }
        }
    }

    internal static bool TryParseReport(ReadOnlyMemory<byte> encoded, out GamepadReport report)
    {
        report = default;
        if (encoded.Length is <= 0 or > MaxLineBytes) return false;
        try
        {
            using var json = JsonDocument.Parse(encoded, new JsonDocumentOptions { MaxDepth = 8 });
            var record = json.RootElement;
            if (record.ValueKind != JsonValueKind.Object) return false;
            if (record.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String &&
                (error.ValueEquals("gamepad-backends-unavailable") || error.ValueEquals("xinput-missing")))
            {
                report = new(GamepadReportKind.Unavailable);
                return true;
            }

            var hasSlot = record.TryGetProperty("slot", out var slotField);
            var validSlot = hasSlot && slotField.ValueKind == JsonValueKind.Number && slotField.TryGetInt32(out var foundSlot) && foundSlot >= 0;
            var slot = validSlot ? slotField.GetInt32() : -1;
            if (TryNumber(record, "none", out var none) && none == 1)
            {
                if (hasSlot && !validSlot) return false;
                report = new(hasSlot ? GamepadReportKind.Disconnect : GamepadReportKind.Reset, slot);
                return true;
            }
            if (!validSlot || !TryNumber(record, "b", out var buttons) || buttons is < 0 or > ushort.MaxValue ||
                !TryNumber(record, "rx", out var x) || x is < short.MinValue or > short.MaxValue ||
                !TryNumber(record, "ry", out var y) || y is < short.MinValue or > short.MaxValue ||
                !TryModel(record, slot, out var model)) return false;

            report = new(GamepadReportKind.Input, slot, model, (buttons & 0x0040) != 0, Axis(x), -Axis(y));
            return true;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool TryModel(JsonElement record, int slot, out GamepadModel model)
    {
        model = GamepadModel.XInput;
        if (!record.TryGetProperty("model", out var value)) return slot < 4;
        if (value.ValueKind != JsonValueKind.String) return false;
        if (slot < 4) return value.ValueEquals("xinput");
        if (value.ValueEquals("dualshock4")) model = GamepadModel.DualShock4;
        else if (value.ValueEquals("dualsense")) model = GamepadModel.DualSense;
        else if (value.ValueEquals("dualsense-edge")) model = GamepadModel.DualSenseEdge;
        else return false;
        return true;
    }

    private static bool TryNumber(JsonElement record, string key, out int number)
    {
        number = 0;
        return record.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number);
    }

    private static double Axis(int value) => Math.Clamp(value / 32767d, -1, 1);

    private static async Task DrainErrorAsync(Stream stream, CancellationToken stop)
    {
        var buffer = new byte[1024];
        try { while (await stream.ReadAsync(buffer.AsMemory(), stop).ConfigureAwait(false) > 0) { } }
        catch (IOException) { }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static void CloseInput(Process process)
    {
        try { process.StandardInput.Close(); }
        catch (IOException) { }
        catch (InvalidOperationException) { }
    }

    private static async Task<bool> WaitForExitAsync(Process process)
    {
        using var limit = new CancellationTokenSource(StopGrace);
        try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) when (limit.IsCancellationRequested) { return false; }
        catch (InvalidOperationException) { return true; }
    }

    private static void TryTerminate(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Win32Exception) { }
        catch (InvalidOperationException) { }
    }

    private static async Task ObserveAsync(Task task)
    {
        try { await task.WaitAsync(StopGrace).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (InvalidOperationException) { }
        catch (TimeoutException)
        {
            _ = task.ContinueWith(static finished => _ = finished.Exception, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }
}
