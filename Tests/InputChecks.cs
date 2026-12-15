using System;
using System.Collections.Generic;
using System.Linq;
using Gifa.Input;

namespace Gifa;

internal static class InputChecks
{
    public static void Run()
    {
        static void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException(reason);
        }

        Check(GameForeground.IsGameImage(@"D:\Game\YuanShen.exe") &&
              GameForeground.IsGameImage("GENSHINIMPACT.EXE"), "Both game executables must match");
        foreach (var name in new[] { "", "GenshinImpactLauncher.exe", "YuanShen.exe.bak", @"D:\YuanShen.exe\other.exe" })
            Check(!GameForeground.IsGameImage(name), $"Incorrect game match for {name}");

        foreach (var action in Enum.GetValues<PlayerAction>())
        {
            Check(GameForeground.AllowsPress(true, action, null), "In-game action blocked");
            Check(!GameForeground.AllowsPress(false, action, _ => false), "Inactive recovery target accepted");
            var recovery = action is PlayerAction.ToggleVisible or PlayerAction.TogglePassThrough or PlayerAction.ToggleImmersion;
            Check(GameForeground.AllowsPress(false, action, _ => true) == recovery, $"Incorrect recovery scope for {action}");
        }

        var saved = new Dictionary<string, string> { ["ToggleBearing"] = "F2", ["ToggleDualScreen"] = "Ctrl+F3" };
        var global = ShortcutBindingParser.Prepare(saved);
        Check(global.Conflicts.Count == 0 && global.Bindings["HoldRate"] == "F8" &&
              global.Shortcuts.Single(s => s.Action == PlayerAction.TogglePlay).IsRegistered, "Legacy bindings changed");
        var preset = ShortcutBindingParser.GamePreset(saved);
        var scoped = ShortcutBindingParser.Prepare(preset, gameOnly: true);
        Check(saved.Count == 2 && scoped.Bindings["ToggleBearing"] == "F2" &&
              scoped.Bindings["ToggleDualScreen"] == "Ctrl+F3", "Preset replaced unrelated bindings");
        Check(scoped.Conflicts.Count == 0 && scoped.Shortcuts.All(s => !s.IsRegistered) &&
              scoped.Shortcuts.Where(s => s.Pattern.Device == ShortcutDevice.Keyboard).All(s => s.NeedsKeyboardHook),
              "Game-only mode reserved or lost a chord");
        var collision = ShortcutBindingParser.GamePreset(new Dictionary<string, string> { ["TogglePassThrough"] = "Mouse5" });
        Check(!ShortcutService.ValidateBindings(collision).Success, "Preset overwrote recovery binding");

        var state = new PassiveShortcutState();
        state.Configure(scoped.Shortcuts, true, _ => false);
        state.Keyboard(ShortcutKeys.LeftCtrl, true, true);
        Check(state.Keyboard(0x72, true, true)?.Action == PlayerAction.ToggleDualScreen &&
              state.Keyboard(0x72, true, true) == null, "Chord ignored or repeated");
        state.Reset(_ => false);
        Check(state.Mouse(ShortcutKeys.Mouse4, true, true, _ => false)?.Action == PlayerAction.TogglePlay &&
              state.Keyboard(0x25, true, true)?.Action == PlayerAction.SeekBack &&
              state.Keyboard(0x27, true, true)?.Action == PlayerAction.SeekForward, "Wrong preset actions");

        var press = state.Mouse(ShortcutKeys.Mouse5, true, true, _ => false);
        Check(press is { Action: PlayerAction.HoldRate, Phase: InputPhase.Pressed, HoldId: > 0 }, "Hold not started");
        state.Reset(button => button == ShortcutKeys.Mouse5);
        state.CancelHold();
        Check(state.Mouse(ShortcutKeys.Mouse5, true, true, _ => false) is null &&
              state.Mouse(ShortcutKeys.Mouse5, false, true, _ => false) is null, "Cancelled hold repeated or released twice");
        var next = state.Mouse(ShortcutKeys.Mouse5, true, true, _ => false);
        var release = state.Mouse(ShortcutKeys.Mouse5, false, false, _ => false);
        Check(next?.HoldId > press?.HoldId && release?.HoldId == next?.HoldId && release?.Phase == InputPhase.Released,
              "Fresh hold must release even when presses are suppressed");
    }
}
