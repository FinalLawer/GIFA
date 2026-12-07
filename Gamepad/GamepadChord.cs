using Gifa.Input;

namespace Gifa.Gamepad;

internal enum GamepadModel { XInput, DualShock4, DualSense, DualSenseEdge }
internal enum GamepadReportKind { Input, Disconnect, Reset, Unavailable }

internal readonly record struct GamepadReport(GamepadReportKind Kind, int Slot = -1, GamepadModel Model = default,
    bool L3 = false, double StickX = 0, double StickY = 0);

internal readonly record struct GamepadSelection(bool Active, int? Highlight = null, PlayerAction? Fire = null,
    PlayerAction? Press = null, PlayerAction? Release = null);

internal sealed class GamepadChord
{
    private const double Latch = .55;
    private const double Commit = .35;
    private bool active;
    private bool needsCenter;
    private int? highlight;
    private PlayerAction? hold;

    internal GamepadSelection Step(bool pressed, double stickX, double stickY, GamepadBindings map)
    {
        if (!pressed) return Cancel();
        var amplitude = Math.Sqrt(stickX * stickX + stickY * stickY);
        if (!active)
        {
            active = true;
            needsCenter = amplitude >= Commit;
            return new(true);
        }
        if (needsCenter)
        {
            if (amplitude < Commit) needsCenter = false;
            return new(true);
        }
        if (amplitude >= Latch)
        {
            var eighths = Math.Atan2(stickY, stickX) * 4 / Math.PI;
            highlight = (int)Math.Floor((eighths + 8) % 8 + .5) % 8;
        }

        var action = highlight is { } direction ? map[direction] : null;
        var previousHold = hold;
        if (amplitude < Commit)
        {
            highlight = null;
            hold = null;
            return new(true, Fire: action == PlayerAction.HoldRate ? null : action, Release: previousHold);
        }

        hold = action == PlayerAction.HoldRate ? action : null;
        return new(true, highlight, Press: hold != previousHold ? hold : null,
            Release: hold != previousHold ? previousHold : null);
    }

    internal GamepadSelection Cancel()
    {
        var previousHold = hold;
        active = needsCenter = false;
        highlight = null;
        hold = null;
        return new(false, Release: previousHold);
    }
}

internal readonly record struct ControllerUpdate(GamepadSelection? Selection, bool DeviceListChanged = false);

internal sealed class GamepadControls
{
    private const int MaximumDevices = 20;
    private readonly Dictionary<int, (GamepadModel Model, bool Pressed)> devices = [];
    private readonly GamepadChord chord = new();
    private int? owner;

    internal IEnumerable<GamepadModel> Devices => devices.Values.Select(item => item.Model);
    internal bool IsActive => owner is not null;

    internal ControllerUpdate Update(GamepadReport report, GamepadBindings bindings, bool canStart)
    {
        if (report.Kind == GamepadReportKind.Reset)
        {
            var changed = devices.Count > 0;
            devices.Clear();
            return new(Cancel(), changed);
        }
        if (report.Kind == GamepadReportKind.Disconnect)
        {
            var changed = devices.Remove(report.Slot);
            return new(owner == report.Slot ? Cancel() : null, changed);
        }
        if (report.Kind != GamepadReportKind.Input) return default;

        var known = devices.TryGetValue(report.Slot, out var previous);
        if (!known && devices.Count == MaximumDevices) return default;
        var changedDevice = !known || previous.Model != report.Model;
        devices[report.Slot] = (report.Model, report.L3);

        if (!canStart || (changedDevice && owner == report.Slot))
            return new(owner is not null ? Cancel() : null, changedDevice);
        if (owner is null && !changedDevice && !previous.Pressed && report.L3)
            owner = report.Slot;
        if (owner != report.Slot) return new(null, changedDevice);

        var result = chord.Step(report.L3, report.StickX, report.StickY, bindings);
        if (!result.Active) owner = null;
        return new(result, changedDevice);
    }

    internal GamepadSelection Cancel()
    {
        owner = null;
        return chord.Cancel();
    }
}
