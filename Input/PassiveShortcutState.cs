namespace Gifa.Input;

internal readonly record struct ShortcutEdge(PlayerAction Action, InputPhase Phase, long HoldId = 0);

internal sealed class PassiveShortcutState
{
    private readonly Dictionary<ShortcutPattern, PlayerAction> _bindings = new();
    private readonly HashSet<uint> _watchedKeys = new();
    private readonly HashSet<uint> _watchedButtons = new();
    private readonly HashSet<uint> _downKeys = new();
    private readonly HashSet<uint> _downButtons = new();
    private (ShortcutPattern Pattern, long Id)? _hold;
    private ShortcutModifiers _modifiers;
    private bool _trackKeyboard;
    private long _nextHold;

    public bool WatchesRightButton => _watchedButtons.Contains(ShortcutKeys.RightMouse);

    public void Configure(IEnumerable<ParsedShortcut> bindings, bool trackKeyboard, Func<uint, bool> isDown)
    {
        _bindings.Clear();
        _watchedKeys.Clear();
        _watchedButtons.Clear();
        foreach (var binding in bindings)
        {
            var pattern = binding.Pattern;
            _bindings.Add(pattern, binding.Action);
            if (pattern.Device == ShortcutDevice.Keyboard) _watchedKeys.Add(pattern.Code);
            else _watchedButtons.Add(pattern.Code);
            if (pattern.RightButton) _watchedButtons.Add(ShortcutKeys.RightMouse);
        }
        _trackKeyboard = trackKeyboard;
        Reset(isDown);
    }

    public void Reset(Func<uint, bool> isDown)
    {
        _hold = null;
        _downButtons.Clear();
        _downKeys.Clear();
        if (_trackKeyboard)
        {
            foreach (var code in ShortcutKeys.PhysicalModifiers)
                if (isDown(code)) _downKeys.Add(code);
            foreach (var code in _watchedKeys)
                if (ShortcutKeys.ModifierOf(code) == ShortcutModifiers.None && isDown(code)) _downKeys.Add(code);
        }
        foreach (var code in _watchedButtons)
            if (isDown(code)) _downButtons.Add(code);
        _modifiers = ShortcutKeys.ReadModifiers(_downKeys.Contains);
    }

    public void CancelHold() => _hold = null;

    public bool HoldWasLost(long id, Func<uint, bool> isDown)
    {
        if (_hold is not { } hold || hold.Id != id) return false;
        var pattern = hold.Pattern;
        var bareModifier = pattern.Device == ShortcutDevice.Keyboard &&
            ShortcutKeys.ModifierOf(pattern.Code) != ShortcutModifiers.None;
        return (!bareModifier && !isDown(pattern.Code)) || (pattern.RightButton && !isDown(ShortcutKeys.RightMouse)) ||
            (pattern.Modifiers != ShortcutModifiers.None &&
             (ShortcutKeys.ReadModifiers(isDown) & pattern.Modifiers) != pattern.Modifiers);
    }

    public ShortcutEdge? Keyboard(uint physicalKey, bool down, bool allowPress)
    {
        var key = ShortcutKeys.LogicalCode(physicalKey);
        var modifier = ShortcutKeys.ModifierOf(key);
        if (modifier == ShortcutModifiers.None && !_watchedKeys.Contains(key)) return null;
        if (down)
        {
            if (!_downKeys.Add(physicalKey)) return null;
            var alreadyHeld = (_modifiers & modifier) != 0;
            _modifiers |= modifier;
            return allowPress && !alreadyHeld ? Press(new(ShortcutDevice.Keyboard, key, _modifiers)) : null;
        }

        _downKeys.Remove(physicalKey);
        if (modifier != ShortcutModifiers.None) _modifiers = ShortcutKeys.ReadModifiers(_downKeys.Contains);
        if (_hold is not { } hold || (modifier != ShortcutModifiers.None && (_modifiers & modifier) != 0))
            return null;
        return (hold.Pattern.Device == ShortcutDevice.Keyboard && hold.Pattern.Code == key) ||
            (hold.Pattern.Modifiers & modifier) != 0 ? Release(hold.Id) : null;
    }

    public ShortcutEdge? Mouse(uint button, bool down, bool allowPress, Func<uint, bool> isDown)
    {
        if (!_watchedButtons.Contains(button)) return null;
        if (down)
        {
            if (!_downButtons.Add(button) || button == ShortcutKeys.RightMouse || !allowPress) return null;
            var modifiers = _trackKeyboard ? _modifiers : ShortcutKeys.ReadModifiers(isDown);
            if (_downButtons.Contains(ShortcutKeys.RightMouse) &&
                Press(new(ShortcutDevice.Mouse, button, modifiers, RightButton: true)) is { } edge) return edge;
            return Press(new(ShortcutDevice.Mouse, button, modifiers));
        }

        _downButtons.Remove(button);
        return _hold is { } hold && hold.Pattern.Device == ShortcutDevice.Mouse &&
            (hold.Pattern.Code == button || (hold.Pattern.RightButton && button == ShortcutKeys.RightMouse))
            ? Release(hold.Id) : null;
    }

    private ShortcutEdge? Press(ShortcutPattern pattern)
    {
        if (!_bindings.TryGetValue(pattern, out var action)) return null;
        if (action != PlayerAction.HoldRate) return new(action, InputPhase.Pressed);
        if (_hold is not null) return null;
        var id = ++_nextHold;
        _hold = (pattern, id);
        return new(action, InputPhase.Pressed, id);
    }

    private ShortcutEdge Release(long id)
    {
        _hold = null;
        return new(PlayerAction.HoldRate, InputPhase.Released, id);
    }
}
