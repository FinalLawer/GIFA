# Global shortcut input (`Gifa.Input`)

`ShortcutService` targets Windows 10+ and WPF. Construct, change and dispose it on the WPF UI dispatcher. It owns a hidden native message target; it needs no UI `Window` or window handle from the caller. Construction does not register hotkeys or install hooks. Use `SetEnabled(true)` while a player exists (including paused playback), and `SetEnabled(false)` at player close or when recording/editing shortcuts if the foreground editor needs to receive the registered chords. Dispose at app shutdown.

```csharp
using Gifa.Input;

var shortcuts = new ShortcutService(DispatchPlayerAction, () => isEditingShortcuts);
var initial = shortcuts.SetBindings(savedOverrides);       // Loaded, not registered yet
var enabled = shortcuts.SetEnabled(true);                  // Check for native conflicts
var proposed = ShortcutService.ValidateBindings(editedOverrides);
if (proposed.Success)
{
    var change = shortcuts.SetBindings(editedOverrides, allowPartial: false);
    if (change.Applied) SaveBindings(change.Bindings);
}
```

- `Defaults` and `Bindings` are complete read-only maps keyed by the `PlayerAction` enum names. `SetBindings` takes a new complete set of **overrides**, not a patch of the current map. An omitted action uses its default; an empty or whitespace-only value unsets it explicitly.
- `ValidateBindings` does not use Windows APIs. It returns canonical `Bindings` and any `Conflicts`. Explicit overrides take priority over defaults; if two overrides select the same gesture, enum order decides the winner in partial mode. A duplicate reports both action IDs. To swap two shortcuts, supply both new values in one call.
- By default, `SetBindings` and `SetEnabled` apply the nonconflicting entries even if a hotkey is already reserved or a hook is unavailable. `ShortcutBindingResult.Applied` indicates an applied configuration, not that every binding succeeded. `ActiveBindings` lists only installed, nonempty actions and is empty when disabled. `Conflicts` contains the affected `ActionId`, `Accelerator`, `Kind` and `Message`, and when applicable `ConflictingActionId` or `Win32Error`. `Success` means no conflicts.
- Use `allowPartial: false` to keep the existing configuration and native reservations unchanged on failure. Edits made while disabled cannot check native reservations until `SetEnabled(true)`. To retry a failed native registration, call `SetEnabled(true)` again. Keep an escape route for click-through; for example, only allow it when the corresponding shortcut is in `ActiveBindings` or the main window offers another way back.
- The dispatch callback runs on the UI dispatcher. Normal actions send only `Pressed`; `HoldRate` sends paired `Pressed` and `Released`. `suppress()` ignores new presses (not releases) but does **not** release Windows reservations. `CancelHolds()` ends a hold without firing again until a fresh press. Successful rebinding, disabling, disposal, and received desktop lock/suspend notifications also cancel a hold. A short-lived check for missed release runs only during a delivered hold.

## Game-only mode

`SetBindings(overrides, allowPartial: false, gameOnly: true)` switches all chords to passive input. This releases existing Windows reservations on success. The two-argument overload keeps the current mode. A failed strict edit preserves both the previous bindings and their mode.

A press records the foreground window in the hook. Before dispatch, the window must still be active and its executable must be `YuanShen.exe` or `GenshinImpact.exe`. If the process cannot be identified or the game lost focus, the optional `canRecover` callback can allow showing a hidden player, disabling pass-through, or leaving immersion. Releases bypass these checks. The existing 150 ms hold check also cancels a delivered hold when the game loses focus.

The opt-in preset sets `Mouse4` for play/pause, `Left` and `Right` for seeking, and `Mouse5` for temporary speed. Applying it enables game-only mode and keeps other bindings. The mouse buttons avoid changing Caps Lock state.

## Canonical accelerators

| Action | Default |
| --- | --- |
| `TogglePlay` | `Ctrl+Shift+F9` |
| `ToggleVisible` | `Ctrl+Shift+F10` |
| `TogglePassThrough` | `Ctrl+Shift+F11` |
| `HoldRate` | `F8` |
| `SeekBack`, `SeekForward`, `PreviousPart`, `NextPart`, `ToggleOpacity`, `ToggleImmersion`, `CycleRate`, `ToggleDualScreen`, `ToggleBearing` | Unset |

- Modifier names (in canonical order): `Ctrl`, `Alt`, `Shift`, `Super`. Aliases include `Control`, `Option`, `Win`, and `Meta`. These modifiers can also be used alone; either physical side can satisfy a modifier.
- Keyboard keys: `A`–`Z`, `0`–`9`, `F1`–`F24`, `Left`, `Right`, `Up`, `Down`, `Enter`, `Esc`, `Space`, `Tab`, `Backspace`, `Insert`, `Delete`, `Home`, `End`, `PageUp`, `PageDown`, `CapsLock`, `NumLock`, `ScrollLock`, `PrintScreen`, and `NumPad0`–`NumPad9`/`NumPadAdd`/`NumPadSubtract`/`NumPadMultiply`/`NumPadDivide`/`NumPadDecimal`. Punctuation keys use `Plus`, `Minus`, `Comma`, `Period`, `Slash`, `Semicolon`, `Quote`, `BracketLeft`, `BracketRight`, `Backslash`, and `Backquote`. They represent Windows virtual keys, not layout-independent characters (`=` and `+` refer to the same key; Shift is matched separately).
- Mouse side buttons: `Mouse4` (back) and `Mouse5` (forward), optionally with standard modifiers, or `RMB+Mouse4` / `RMB+Mouse5` (hold right mouse before pressing the side button). The matching RMB variant takes priority over the corresponding plain side button. A hold ends when its primary input or a required modifier/right button is released. Passive shortcuts match the exact modifier set at press time; standalone `F8` does not activate under `Ctrl+F8`.
- In global mode, modified keyboard shortcuts other than `HoldRate` and `CycleRate` are reserved through `RegisterHotKey` without auto-repeat. Bare keys, side buttons and rate controls are passive: foreground input still receives their original events, and no synthetic input is sent. Required passive hooks are installed only while enabled, on the app's current desktop, and removed when no longer needed. The service does not cross secure desktops or change Windows privilege/integrity settings.

For a manual Windows check when launching the app is approved: reserve a default chord with another app and confirm unrelated shortcuts still work; hold and release F8 or an RMB+side binding and verify exactly one press/release, including release when the player closes; bind a bare printable key and verify that it still types in another program. No input simulation is required.
