using System.Collections.ObjectModel;
using System.Globalization;

namespace Gifa.Input;

public enum PlayerAction
{
    TogglePlay, SeekBack, SeekForward, PreviousPart, NextPart, ToggleVisible,
    TogglePassThrough, ToggleOpacity, ToggleImmersion, CycleRate, HoldRate, ToggleDualScreen, ToggleBearing, FindRewind, ConfirmRewind
}

public enum InputPhase { Pressed, Released }

public enum ShortcutBindingIssueKind
{
    UnknownAction, DuplicateAction, InvalidAccelerator, DuplicateAccelerator,
    RegistrationFailed, KeyboardHookFailed, MouseHookFailed
}

public sealed record ShortcutBindingIssue(
    string ActionId,
    string Accelerator,
    ShortcutBindingIssueKind Kind,
    string Message,
    string? ConflictingActionId = null,
    int? Win32Error = null);

public sealed record ShortcutBindingValidation(
    IReadOnlyDictionary<string, string> Bindings,
    IReadOnlyList<ShortcutBindingIssue> Conflicts)
{
    public bool Success => Conflicts.Count == 0;
}

public sealed record ShortcutBindingResult(
    bool Applied,
    IReadOnlyDictionary<string, string> Bindings,
    IReadOnlyDictionary<string, string> ActiveBindings,
    IReadOnlyList<ShortcutBindingIssue> Conflicts)
{
    public bool Success => Conflicts.Count == 0;
}

[Flags]
internal enum ShortcutModifiers : uint
{
    None = 0, Alt = 1, Ctrl = 2, Shift = 4, Super = 8
}

internal enum ShortcutDevice { Keyboard, Mouse }

internal readonly record struct ShortcutPattern(
    ShortcutDevice Device, uint Code, ShortcutModifiers Modifiers, bool RightButton = false);

internal readonly record struct ParsedShortcut(PlayerAction Action, string Name, ShortcutPattern Pattern)
{
    public string ActionId => Action.ToString();
    public bool GameOnly { get; init; }
    public bool IsRegistered => !GameOnly && Pattern.Device == ShortcutDevice.Keyboard &&
        Pattern.Modifiers != ShortcutModifiers.None &&
        ShortcutKeys.ModifierOf(Pattern.Code) == ShortcutModifiers.None &&
        Action is not (PlayerAction.HoldRate or PlayerAction.CycleRate);
    public bool NeedsMouseHook => Pattern.Device == ShortcutDevice.Mouse;
    public bool NeedsKeyboardHook => !IsRegistered && (Pattern.Device == ShortcutDevice.Keyboard ||
        (Action == PlayerAction.HoldRate && Pattern.Modifiers != ShortcutModifiers.None));
}

internal sealed record PreparedShortcuts(
    IReadOnlyDictionary<string, string> Bindings, IReadOnlyList<ParsedShortcut> Shortcuts,
    IReadOnlyList<ShortcutBindingIssue> Conflicts);

internal static class ShortcutKeys
{
    public const uint RightMouse = 0x02, Mouse4 = 0x05, Mouse5 = 0x06;
    public const uint Shift = 0x10, Ctrl = 0x11, Alt = 0x12, LeftSuper = 0x5B, RightSuper = 0x5C;
    public const uint LeftShift = 0xA0, RightShift = 0xA1, LeftCtrl = 0xA2, RightCtrl = 0xA3;
    public const uint LeftAlt = 0xA4, RightAlt = 0xA5;

    public static ShortcutModifiers ModifierOf(uint code) => code switch
    {
        Shift or LeftShift or RightShift => ShortcutModifiers.Shift,
        Ctrl or LeftCtrl or RightCtrl => ShortcutModifiers.Ctrl,
        Alt or LeftAlt or RightAlt => ShortcutModifiers.Alt,
        LeftSuper or RightSuper => ShortcutModifiers.Super,
        _ => ShortcutModifiers.None
    };

    public static uint LogicalCode(uint code) => ModifierOf(code) switch
    {
        ShortcutModifiers.Shift => Shift,
        ShortcutModifiers.Ctrl => Ctrl,
        ShortcutModifiers.Alt => Alt,
        ShortcutModifiers.Super => LeftSuper,
        _ => code
    };

    public static uint PhysicalCode(uint code, uint scanCode, bool extended) => code switch
    {
        Shift => scanCode == 0x36 ? RightShift : LeftShift,
        Ctrl => extended ? RightCtrl : LeftCtrl,
        Alt => extended ? RightAlt : LeftAlt,
        _ => code
    };

    public static ShortcutModifiers ReadModifiers(Func<uint, bool> isDown) =>
        ((isDown(LeftCtrl) || isDown(RightCtrl)) ? ShortcutModifiers.Ctrl : ShortcutModifiers.None) |
        ((isDown(LeftAlt) || isDown(RightAlt)) ? ShortcutModifiers.Alt : ShortcutModifiers.None) |
        ((isDown(LeftShift) || isDown(RightShift)) ? ShortcutModifiers.Shift : ShortcutModifiers.None) |
        ((isDown(LeftSuper) || isDown(RightSuper)) ? ShortcutModifiers.Super : ShortcutModifiers.None);

    public static ReadOnlySpan<uint> PhysicalModifiers =>
        [LeftShift, RightShift, LeftCtrl, RightCtrl, LeftAlt, RightAlt, LeftSuper, RightSuper];
}

internal static class ShortcutBindingParser
{
    private static readonly PlayerAction[] Actions = Enum.GetValues<PlayerAction>();
    private static readonly Dictionary<string, PlayerAction> ActionIds =
        Actions.ToDictionary(action => action.ToString(), StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (uint Code, string Name)> Keys = CreateKeyMap();
    private static readonly Dictionary<string, ShortcutModifiers> Modifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ctrl"] = ShortcutModifiers.Ctrl, ["Control"] = ShortcutModifiers.Ctrl,
        ["CmdOrCtrl"] = ShortcutModifiers.Ctrl, ["CommandOrControl"] = ShortcutModifiers.Ctrl,
        ["Alt"] = ShortcutModifiers.Alt, ["Option"] = ShortcutModifiers.Alt,
        ["Shift"] = ShortcutModifiers.Shift,
        ["Super"] = ShortcutModifiers.Super, ["Win"] = ShortcutModifiers.Super,
        ["Windows"] = ShortcutModifiers.Super, ["Meta"] = ShortcutModifiers.Super,
        ["Cmd"] = ShortcutModifiers.Super, ["Command"] = ShortcutModifiers.Super
    };
    private static readonly (ShortcutModifiers Flag, string Name, uint Code)[] ModifierOrder =
    [
        (ShortcutModifiers.Ctrl, "Ctrl", ShortcutKeys.Ctrl),
        (ShortcutModifiers.Alt, "Alt", ShortcutKeys.Alt),
        (ShortcutModifiers.Shift, "Shift", ShortcutKeys.Shift),
        (ShortcutModifiers.Super, "Super", ShortcutKeys.LeftSuper)
    ];

    public static IReadOnlyDictionary<string, string> Defaults { get; } = new ReadOnlyDictionary<string, string>(
        Actions.ToDictionary(action => action.ToString(), action => action switch
        {
            PlayerAction.TogglePlay => "Ctrl+Shift+F9",
            PlayerAction.ToggleVisible => "Ctrl+Shift+F10",
            PlayerAction.TogglePassThrough => "Ctrl+Shift+F11",
            PlayerAction.HoldRate => "F8",
            _ => ""
        }, StringComparer.Ordinal));

    internal static Dictionary<string, string> GamePreset(IReadOnlyDictionary<string, string> current) =>
        new(current, StringComparer.Ordinal)
        {
            [nameof(PlayerAction.TogglePlay)] = "Mouse4",
            [nameof(PlayerAction.SeekBack)] = "Left",
            [nameof(PlayerAction.SeekForward)] = "Right",
            [nameof(PlayerAction.HoldRate)] = "Mouse5"
        };

    public static PreparedShortcuts Prepare(IReadOnlyDictionary<string, string> overrides, bool gameOnly = false)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        var conflicts = new List<ShortcutBindingIssue>();
        var requested = new Dictionary<PlayerAction, string?>();
        var duplicateActions = new HashSet<PlayerAction>();
        foreach (var (actionId, value) in overrides)
        {
            if (!ActionIds.TryGetValue(actionId, out var action))
            {
                conflicts.Add(new(actionId, value ?? "", ShortcutBindingIssueKind.UnknownAction,
                    "Unknown shortcut action."));
            }
            else if (!requested.TryAdd(action, value) && duplicateActions.Add(action))
            {
                conflicts.Add(new(action.ToString(), value ?? "", ShortcutBindingIssueKind.DuplicateAction,
                    "More than one override has the same action ID."));
            }
        }

        var bindings = Actions.ToDictionary(action => action.ToString(), _ => "", StringComparer.Ordinal);
        var occupied = new Dictionary<ShortcutPattern, ParsedShortcut>();
        foreach (var action in Actions.OrderByDescending(requested.ContainsKey))
        {
            if (duplicateActions.Contains(action)) continue;
            var actionId = action.ToString();
            var value = requested.TryGetValue(action, out var saved) ? saved : Defaults[actionId];
            if (value is not null && value.AsSpan().Trim().IsEmpty) continue;
            if (!TryParse(action, value, out var parsed))
            {
                conflicts.Add(new(actionId, value ?? "", ShortcutBindingIssueKind.InvalidAccelerator,
                    "Use one supported key or side button, optionally with modifiers."));
                continue;
            }
            if (!occupied.TryAdd(parsed.Pattern, parsed with { GameOnly = gameOnly }))
            {
                var other = occupied[parsed.Pattern].ActionId;
                conflicts.Add(new(actionId, parsed.Name, ShortcutBindingIssueKind.DuplicateAccelerator,
                    $"{parsed.Name} is already bound to {other}.", other));
                continue;
            }
            bindings[actionId] = parsed.Name;
        }

        return new(new ReadOnlyDictionary<string, string>(bindings), occupied.Values.ToArray(), conflicts.AsReadOnly());
    }

    internal static bool TryParse(PlayerAction action, string? value, out ParsedShortcut shortcut)
    {
        shortcut = default;
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return false;
        var parts = text == "+" ? ["Plus"] : text.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length >= 3 && parts[^1].Length == 0 && parts[^2].Length == 0)
        {
            Array.Resize(ref parts, parts.Length - 1);
            parts[^1] = "Plus";
        }
        var modifiers = ShortcutModifiers.None;
        string? primary = null;
        var rightButton = false;
        foreach (var part in parts)
        {
            if (part.Length == 0) return false;
            if (Modifiers.TryGetValue(part, out var modifier))
            {
                if ((modifiers & modifier) != 0) return false;
                modifiers |= modifier;
            }
            else if (part.Equals("RMB", StringComparison.OrdinalIgnoreCase))
            {
                if (rightButton) return false;
                rightButton = true;
            }
            else
            {
                if (primary is not null) return false;
                primary = part;
            }
        }

        if (primary is null)
        {
            if (rightButton || parts.Length != 1) return false;
            foreach (var (flag, name, code) in ModifierOrder)
            {
                if (flag != modifiers) continue;
                shortcut = new(action, name, new(ShortcutDevice.Keyboard, code, modifiers));
                return true;
            }
            return false;
        }

        if (primary.Equals("Mouse4", StringComparison.OrdinalIgnoreCase) ||
            primary.Equals("XButton1", StringComparison.OrdinalIgnoreCase) ||
            primary.Equals("Mouse5", StringComparison.OrdinalIgnoreCase) ||
            primary.Equals("XButton2", StringComparison.OrdinalIgnoreCase))
        {
            if (rightButton && modifiers != ShortcutModifiers.None) return false;
            var code = primary[^1] is '4' or '1' ? ShortcutKeys.Mouse4 : ShortcutKeys.Mouse5;
            var name = code == ShortcutKeys.Mouse4 ? "Mouse4" : "Mouse5";
            shortcut = new(action, rightButton ? $"RMB+{name}" : NameOf(modifiers, name),
                new(ShortcutDevice.Mouse, code, modifiers, rightButton));
            return true;
        }
        if (rightButton || !TryKey(primary, out var key)) return false;
        shortcut = new(action, NameOf(modifiers, key.Name), new(ShortcutDevice.Keyboard, key.Code, modifiers));
        return true;
    }

    private static string NameOf(ShortcutModifiers modifiers, string primary) => string.Join('+',
        ModifierOrder.Where(entry => (entry.Flag & modifiers) != 0).Select(entry => entry.Name).Append(primary));

    private static bool TryKey(string value, out (uint Code, string Name) key)
    {
        if (Keys.TryGetValue(value, out key)) return true;
        if (value.Length == 2 && value[0] is 'D' or 'd' && char.IsAsciiDigit(value[1])) value = value[1..];
        if (value.Length == 1)
        {
            var character = char.ToUpperInvariant(value[0]);
            if (character is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                key = (character, character.ToString());
                return true;
            }
        }
        if (value.Length is 2 or 3 && value[0] is 'F' or 'f' &&
            uint.TryParse(value.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
            number is >= 1 and <= 24)
        {
            key = (0x6F + number, "F" + number.ToString(CultureInfo.InvariantCulture));
            return true;
        }
        if ((value.Length == 7 && value.StartsWith("NumPad", StringComparison.OrdinalIgnoreCase) ||
             value.Length == 4 && value.StartsWith("Num", StringComparison.OrdinalIgnoreCase)) &&
            char.IsAsciiDigit(value[^1]))
        {
            key = (0x60 + (uint)(value[^1] - '0'), "NumPad" + value[^1]);
            return true;
        }
        return false;
    }

    private static Dictionary<string, (uint Code, string Name)> CreateKeyMap()
    {
        var keys = new Dictionary<string, (uint Code, string Name)>(StringComparer.OrdinalIgnoreCase);
        void Add(uint code, string name, params string[] aliases)
        {
            keys.Add(name, (code, name));
            foreach (var alias in aliases) keys.Add(alias, (code, name));
        }

        Add(0x08, "Backspace", "Back");
        Add(0x09, "Tab");
        Add(0x0D, "Enter", "Return");
        Add(0x14, "CapsLock", "Capital");
        Add(0x1B, "Esc", "Escape");
        Add(0x20, "Space", "Spacebar");
        Add(0x21, "PageUp", "Prior");
        Add(0x22, "PageDown", "Next");
        Add(0x23, "End");
        Add(0x24, "Home");
        Add(0x25, "Left", "ArrowLeft");
        Add(0x26, "Up", "ArrowUp");
        Add(0x27, "Right", "ArrowRight");
        Add(0x28, "Down", "ArrowDown");
        Add(0x2C, "PrintScreen", "Snapshot");
        Add(0x2D, "Insert", "Ins");
        Add(0x2E, "Delete", "Del");
        Add(0x6A, "NumPadMultiply", "Multiply", "NumMult");
        Add(0x6B, "NumPadAdd", "Add", "NumAdd");
        Add(0x6D, "NumPadSubtract", "Subtract", "NumSub");
        Add(0x6E, "NumPadDecimal", "Decimal", "NumDec");
        Add(0x6F, "NumPadDivide", "Divide", "NumDiv");
        Add(0x90, "NumLock");
        Add(0x91, "ScrollLock", "Scroll");
        Add(0xBA, "Semicolon", ";", "Oem1", "OemSemicolon");
        Add(0xBB, "Plus", "=", "Equal", "OemPlus");
        Add(0xBC, "Comma", ",", "OemComma");
        Add(0xBD, "Minus", "-", "OemMinus");
        Add(0xBE, "Period", ".", "OemPeriod");
        Add(0xBF, "Slash", "/", "Oem2", "OemQuestion");
        Add(0xC0, "Backquote", "`", "Oem3", "OemTilde");
        Add(0xDB, "BracketLeft", "[", "Oem4", "OemOpenBrackets");
        Add(0xDC, "Backslash", "\\", "Oem5", "OemPipe");
        Add(0xDD, "BracketRight", "]", "Oem6", "OemCloseBrackets");
        Add(0xDE, "Quote", "'", "Oem7", "OemQuotes");
        return keys;
    }
}
