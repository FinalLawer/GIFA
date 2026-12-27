using System;
using Gifa.Bearing;
using Gifa.Core;
using Gifa.Gamepad;
using Gifa.Input;

namespace Gifa.Tests;

internal static class DeviceChecks
{
    internal static void Run(string temp)
    {
        static void Check(bool condition, string reason)
        {
            if (!condition) throw new InvalidOperationException(reason);
        }

        var settings = new AppSettings { EnableBearing = true, EnableViewBearing = true };
        using var layer = new BearingLayer(temp, settings, () => { }, error => throw new InvalidOperationException(error));
        layer.SetHidden(true); // Exercise the actual direction source without opening a WPF window.
        layer.SetLanMode(host: false, client: true);
        layer.SetRemoteDirections(0, 359.75);
        layer.Update(null, null);
        layer.SetLanMode(false, true);
        Check(layer.ReadDirections() == (0d, 359.75), "A client without a player lost the remote bearings");
        settings.EnableBearing = false;
        layer.OptionsChanged();
        Check(layer.ReadDirections() is { Arrow: null, View: 359.75 }, "The arrow switch also affected the view");
        settings.EnableViewBearing = false;
        settings.EnableBearing = true;
        layer.OptionsChanged();
        Check(layer.ReadDirections() is { Arrow: 0, View: null }, "The client lost its paused arrow");
        settings.EnableViewBearing = true;
        layer.OptionsChanged();
        layer.SetRemoteDirections(null, 90);
        Check(layer.ReadDirections() is { Arrow: null, View: 90 }, "An unavailable arrow was retained");
        layer.SetRemoteDirections(180, double.NaN);
        Check(layer.ReadDirections() is { Arrow: 180, View: null }, "An invalid view angle affected the arrow");
        layer.SetRemoteDirections(-1, 360);
        Check(layer.ReadDirections() is { Arrow: null, View: null }, "Out-of-range angles were accepted");
        layer.SetRemoteDirections(15, 30);
        layer.SetRemoteDirections(null, null);
        Check(layer.ReadDirections() is { Arrow: null, View: null }, "Expired directions were retained");
        layer.SetRemoteDirections(15, 30);
        layer.SetLanMode(true, false);
        layer.SetRemoteDirections(90, 120);
        Check(layer.ReadDirections() is { Arrow: null, View: null }, "The host echoed a client's readings");
        layer.SetLanMode(false, false);
        layer.SetRemoteDirections(45, 80);
        layer.SetLanMode(false, true);
        Check(layer.ReadDirections() is { Arrow: null, View: null }, "Readings survived a role change");

        Check(GamepadLayer.DiscAnchor(0, true, 77) == 77 && GamepadLayer.DiscAnchor(0, false, 77) == 0 &&
              GamepadLayer.DiscAnchor(42, false, 77) == 42 && GamepadLayer.DiscAnchor(42, true, 0) == 0,
              "The gamepad disc targeted the wrong window");
        var controls = new GamepadControls();
        var bindings = GamepadBindings.Defaults().With(0, PlayerAction.HoldRate);
        GamepadSelection? Input(bool pressed, double x = 0, bool available = true) =>
            controls.Update(new GamepadReport(GamepadReportKind.Input, 0, L3: pressed, StickX: x), bindings,
                GamepadLayer.DiscAnchor(0, available, 77) != 0).Selection;
        Input(false);
        Input(true);
        Check(Input(true, 1)?.Press == PlayerAction.HoldRate, "Remote hold did not start");
        Check(Input(true, 1, false)?.Release == PlayerAction.HoldRate && !controls.IsActive,
            "Remote hold was not released on loss of the target");
        Check(Input(true, 1) == null && Input(false) == null, "Reconnection replayed an old press");
        Input(true);
        Input(true, 1);
        Check(controls.Cancel().Release == PlayerAction.HoldRate && controls.Cancel().Release == null,
            "Cancelling an active gamepad hold must release it once");
        Input(false);
        Input(true);
        Input(true, -1);
        Check(Input(true)?.Fire == PlayerAction.SeekBack && Input(true)?.Fire == null,
            "Remote seek did not fire exactly once on stick return");
        Console.WriteLine("PASS LAN bearings and gamepad controls");
    }
}
