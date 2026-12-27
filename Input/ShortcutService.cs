using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using static Gifa.Input.ShortcutNative;

namespace Gifa.Input;

public sealed class ShortcutService : IDisposable
{
    private readonly record struct Registration(int Id, ParsedShortcut Shortcut);

    private readonly Action<PlayerAction, InputPhase> _dispatch;
    private readonly Func<bool> _suppress;
    private readonly Func<PlayerAction, bool>? _canRecover;
    private bool _gameOnly;
    private readonly Dispatcher _dispatcher;
    private readonly HwndSource _source;
    private readonly DispatcherTimer _holdWatchdog;
    private readonly LowLevelHook _keyboardProc;
    private readonly LowLevelHook _mouseProc;
    private readonly bool _receivesSessionChanges;
    private readonly PassiveShortcutState _passive = new();
    private readonly Func<uint, bool> _isDown = IsDown;
    private Dictionary<ShortcutPattern, Registration> _registered = new();
    private Dictionary<int, Registration> _registeredById = new();
    private PreparedShortcuts _plan = ShortcutBindingParser.Prepare(new Dictionary<string, string>());
    private IReadOnlyDictionary<string, string> _activeBindings = EmptyBindings;
    private nint _keyboardHook, _mouseHook;
    private int _lastId;
    private long _generation, _holdGeneration, _deliveredHold;
    private bool _enabled, _disposed, _sessionUnavailable, _systemSuspended;

    private static readonly IReadOnlyDictionary<string, string> EmptyBindings =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(new Dictionary<string, string>());

    public ShortcutService(Action<PlayerAction, InputPhase> dispatch, Func<bool> suppress,
        Func<PlayerAction, bool>? canRecover = null)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        ArgumentNullException.ThrowIfNull(suppress);
        _dispatch = dispatch;
        _suppress = suppress;
        _canRecover = canRecover;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _keyboardProc = KeyboardHook;
        _mouseProc = MouseHook;
        _holdWatchdog = new(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromMilliseconds(150) };
        _holdWatchdog.Tick += CheckPhysicalHold;
        _source = new HwndSource(new HwndSourceParameters("GIFA global shortcuts")
        {
            WindowStyle = unchecked((int)0x80000000),
            ExtendedWindowStyle = 0x08000080,
            Width = 0,
            Height = 0
        });
        _source.AddHook(WindowProc);
        _receivesSessionChanges = WTSRegisterSessionNotification(_source.Handle, 0);
        _dispatcher.ShutdownStarted += OnDispatcherShutdown;
    }

    public static IReadOnlyDictionary<string, string> Defaults => ShortcutBindingParser.Defaults;
    public IReadOnlyDictionary<string, string> Bindings => _plan.Bindings;
    public IReadOnlyDictionary<string, string> ActiveBindings => _activeBindings;
    public bool Enabled => _enabled;

    public static ShortcutBindingValidation ValidateBindings(IReadOnlyDictionary<string, string> overrides)
    {
        var plan = ShortcutBindingParser.Prepare(overrides);
        return new(plan.Bindings, plan.Conflicts);
    }

    public ShortcutBindingResult SetBindings(IReadOnlyDictionary<string, string> overrides) =>
        SetBindings(overrides, allowPartial: true);

    public ShortcutBindingResult SetBindings(IReadOnlyDictionary<string, string> overrides, bool allowPartial) =>
        SetBindings(overrides, allowPartial, _gameOnly);

    public ShortcutBindingResult SetBindings(IReadOnlyDictionary<string, string> overrides, bool allowPartial, bool gameOnly)
    {
        VerifyAccess();
        return Apply(ShortcutBindingParser.Prepare(overrides, gameOnly), _enabled, allowPartial, gameOnly);
    }

    public ShortcutBindingResult SetEnabled(bool enabled) => SetEnabled(enabled, allowPartial: true);

    public ShortcutBindingResult SetEnabled(bool enabled, bool allowPartial)
    {
        VerifyAccess();
        return Apply(_plan, enabled, allowPartial, _gameOnly);
    }

    public void CancelHolds()
    {
        VerifyAccess();
        if (ClearHold()) Dispatch(PlayerAction.HoldRate, InputPhase.Released);
    }

    private ShortcutBindingResult Apply(PreparedShortcuts plan, bool enabled, bool allowPartial, bool gameOnly)
    {
        var conflicts = plan.Conflicts.ToList();
        if (!allowPartial && conflicts.Count != 0) return Describe(false, conflicts);

        var candidates = enabled ? plan.Shortcuts : Array.Empty<ParsedShortcut>();
        var keyboardHandle = _keyboardHook;
        var mouseHandle = _mouseHook;
        var registrations = new Dictionary<ShortcutPattern, Registration>();
        foreach (var binding in candidates.Where(binding => binding.IsRegistered))
        {
            var pattern = binding.Pattern;
            if (_registered.TryGetValue(pattern, out var existing))
            {
                registrations.Add(pattern, new(existing.Id, binding));
                continue;
            }

            var id = NextRegistrationId();
            if (RegisterHotKey(_source.Handle, id, (uint)pattern.Modifiers | ModNoRepeat, pattern.Code))
            {
                registrations.Add(pattern, new(id, binding));
            }
            else
            {
                var error = Marshal.GetLastPInvokeError();
                conflicts.Add(new(binding.ActionId, binding.Name, ShortcutBindingIssueKind.RegistrationFailed,
                    $"Windows could not register {binding.Name} (error {error}).", Win32Error: error));
            }
        }

        var passive = candidates.Where(binding => !binding.IsRegistered).ToArray();
        if (keyboardHandle == 0 && passive.Any(binding => binding.NeedsKeyboardHook))
            keyboardHandle = InstallHook(WhKeyboardLl, _keyboardProc, passive.Where(binding => binding.NeedsKeyboardHook),
                ShortcutBindingIssueKind.KeyboardHookFailed, "keyboard", conflicts);
        if (mouseHandle == 0 && passive.Any(binding => binding.NeedsMouseHook &&
            (keyboardHandle != 0 || !binding.NeedsKeyboardHook)))
            mouseHandle = InstallHook(WhMouseLl, _mouseProc, passive.Where(binding => binding.NeedsMouseHook &&
                (keyboardHandle != 0 || !binding.NeedsKeyboardHook)), ShortcutBindingIssueKind.MouseHookFailed, "mouse", conflicts);

        if (!allowPartial && conflicts.Count != 0)
        {
            UnregisterRemoved(registrations, _registered);
            UnhookIfDifferent(keyboardHandle, _keyboardHook);
            UnhookIfDifferent(mouseHandle, _mouseHook);
            return Describe(false, conflicts);
        }

        var activePassive = passive.Where(binding => (keyboardHandle != 0 || !binding.NeedsKeyboardHook) &&
            (mouseHandle != 0 || !binding.NeedsMouseHook)).ToArray();
        var keepKeyboard = activePassive.Any(binding => binding.NeedsKeyboardHook) ? keyboardHandle : 0;
        var keepMouse = activePassive.Any(binding => binding.NeedsMouseHook) ? mouseHandle : 0;
        var release = ClearHold();
        _generation++;
        _enabled = enabled;
        _gameOnly = gameOnly;
        UnregisterRemoved(_registered, registrations);
        _registered = registrations;
        _registeredById = registrations.Values.ToDictionary(registration => registration.Id);
        UnhookIfDifferent(keyboardHandle, keepKeyboard);
        UnhookIfDifferent(mouseHandle, keepMouse);
        _keyboardHook = keepKeyboard;
        _mouseHook = keepMouse;
        _passive.Configure(activePassive, keepKeyboard != 0, _isDown);
        _plan = plan with { Conflicts = Array.Empty<ShortcutBindingIssue>() };
        _activeBindings = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(registrations.Values
            .Select(registration => registration.Shortcut).Concat(activePassive)
            .ToDictionary(binding => binding.ActionId, binding => binding.Name, StringComparer.Ordinal));

        var result = Describe(true, conflicts);
        if (release) Dispatch(PlayerAction.HoldRate, InputPhase.Released);
        return result;
    }

    private static nint InstallHook(int hookType, LowLevelHook handler, IEnumerable<ParsedShortcut> bindings,
        ShortcutBindingIssueKind kind, string name, List<ShortcutBindingIssue> conflicts)
    {
        var module = GetModuleHandleW(null);
        var hook = module != 0 ? SetWindowsHookExW(hookType, handler, module, 0) : 0;
        if (hook != 0) return hook;
        var error = Marshal.GetLastPInvokeError();
        foreach (var binding in bindings)
            conflicts.Add(new(binding.ActionId, binding.Name, kind,
                $"Windows could not start passive {name} listening (error {error}).", Win32Error: error));
        return 0;
    }

    private void UnregisterRemoved(Dictionary<ShortcutPattern, Registration> from,
        Dictionary<ShortcutPattern, Registration> keep)
    {
        foreach (var (pattern, registration) in from)
            if (!keep.ContainsKey(pattern)) UnregisterHotKey(_source.Handle, registration.Id);
    }

    private static void UnhookIfDifferent(nint from, nint keep)
    {
        if (from != 0 && from != keep) UnhookWindowsHookEx(from);
    }

    private int NextRegistrationId()
    {
        do { _lastId = _lastId == 0xBFFF ? 1 : _lastId + 1; }
        while (_registeredById.ContainsKey(_lastId));
        return _lastId;
    }

    private ShortcutBindingResult Describe(bool applied, List<ShortcutBindingIssue> conflicts) =>
        new(applied, _plan.Bindings, _activeBindings, conflicts.AsReadOnly());

    private bool CanProcessPress => _enabled && !_disposed && !_sessionUnavailable && !_systemSuspended;

    private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (_disposed) return 0;
        if (message == WmHotkey && _registeredById.TryGetValue((int)wParam, out var registration))
        {
            var payload = unchecked((uint)(nuint)lParam);
            var pattern = registration.Shortcut.Pattern;
            if ((payload >> 16) != pattern.Code || (payload & 0x0F) != (uint)pattern.Modifiers) return 0;
            handled = true;
            if (CanProcessPress) QueueEdge(new(registration.Shortcut.Action, InputPhase.Pressed));
        }
        else if (message == WmWtsSessionChange)
        {
            if ((int)wParam is WtsSessionLock or WtsConsoleDisconnect or WtsRemoteDisconnect)
                SetUnavailable(ref _sessionUnavailable, true);
            else if ((int)wParam is WtsSessionUnlock or WtsConsoleConnect or WtsRemoteConnect)
                SetUnavailable(ref _sessionUnavailable, false);
        }
        else if (message == WmPowerBroadcast)
        {
            if ((int)wParam == PbtSuspend) SetUnavailable(ref _systemSuspended, true);
            else if ((int)wParam is PbtResumeSuspend or PbtResumeAutomatic) SetUnavailable(ref _systemSuspended, false);
        }
        return 0;
    }

    private void SetUnavailable(ref bool state, bool unavailable)
    {
        if (state == unavailable) return;
        state = unavailable;
        _generation++;
        _passive.Reset(_isDown);
        if (ClearHold()) Dispatch(PlayerAction.HoldRate, InputPhase.Released);
    }

    private nint KeyboardHook(int code, nint wParam, nint lParam)
    {
        if (code == 0 && _keyboardHook != 0 && !_disposed)
        {
            try
            {
                var message = (int)wParam;
                if (message is WmKeyDown or WmSysKeyDown or WmKeyUp or WmSysKeyUp)
                {
                    var data = Marshal.PtrToStructure<KeyboardEvent>(lParam);
                    if ((data.Flags & KeyboardInjected) == 0)
                    {
                        var key = ShortcutKeys.PhysicalCode(data.VirtualKey, data.ScanCode, (data.Flags & KeyboardExtended) != 0);
                        var edge = _passive.Keyboard(key, message is WmKeyDown or WmSysKeyDown, CanProcessPress);
                        if (edge is { } input) QueueEdge(input);
                    }
                }
            }
            catch (Exception error) { Trace.TraceError("GIFA keyboard listener: {0}", error); }
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    private nint MouseHook(int code, nint wParam, nint lParam)
    {
        var message = (int)wParam;
        if (code == 0 && _mouseHook != 0 && !_disposed && (message is WmXDown or WmXUp ||
            (_passive.WatchesRightButton && message is WmRightDown or WmRightUp)))
        {
            try
            {
                var data = Marshal.PtrToStructure<MouseEvent>(lParam);
                if ((data.Flags & MouseInjected) == 0)
                {
                    var button = message is WmRightDown or WmRightUp ? ShortcutKeys.RightMouse : (data.Data >> 16) switch
                    {
                        1 => ShortcutKeys.Mouse4,
                        2 => ShortcutKeys.Mouse5,
                        _ => 0u
                    };
                    var edge = _passive.Mouse(button, message is WmRightDown or WmXDown, CanProcessPress, _isDown);
                    if (edge is { } input) QueueEdge(input);
                }
            }
            catch (Exception error) { Trace.TraceError("GIFA mouse listener: {0}", error); }
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    private void QueueEdge(ShortcutEdge edge)
    {
        var generation = _generation;
        var holdGeneration = _holdGeneration;
        // Capture only the HWND in the hook. Resolve its process off the hook and reject stale presses.
        var window = _gameOnly && edge.Phase == InputPhase.Pressed ? GameForeground.GetForegroundWindow() : 0;
        _dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => Deliver(edge, generation, holdGeneration, window)));
    }

    private void Deliver(ShortcutEdge edge, long generation, long holdGeneration, nint window)
    {
        bool IsCurrent() => !_disposed && generation == _generation &&
            (edge.HoldId == 0 || holdGeneration == _holdGeneration);
        if (!IsCurrent()) return;
        if (edge.Phase == InputPhase.Released)
        {
            if (edge.HoldId != _deliveredHold) return;
            _deliveredHold = 0;
            _holdWatchdog.Stop();
        }
        else
        {
            if (!CanProcessPress || IsSuppressed(edge.Action, window) || !IsCurrent()) return;
            if (edge.HoldId != 0)
            {
                _deliveredHold = edge.HoldId;
                _holdWatchdog.Start();
            }
        }
        Dispatch(edge.Action, edge.Phase);
    }

    private bool ClearHold()
    {
        _holdGeneration++;
        _passive.CancelHold();
        _holdWatchdog.Stop();
        var wasDelivered = _deliveredHold != 0;
        _deliveredHold = 0;
        return wasDelivered;
    }

    private void CheckPhysicalHold(object? sender, EventArgs args)
    {
        if (_deliveredHold == 0) return;
        if ((_gameOnly && !GameForeground.IsActive()) || _passive.HoldWasLost(_deliveredHold, _isDown))
        {
            _passive.Reset(_isDown);
            CancelHolds();
        }
    }

    private bool IsSuppressed(PlayerAction action, nint window)
    {
        try
        {
            return _suppress() || (_gameOnly && !GameForeground.AllowsPress(GameForeground.IsActive(window), action, _canRecover));
        }
        catch (Exception error)
        {
            Trace.TraceError("GIFA shortcut suppression callback: {0}", error);
            return true;
        }
    }

    private void Dispatch(PlayerAction action, InputPhase phase)
    {
        try { _dispatch(action, phase); }
        catch (Exception error) { Trace.TraceError("GIFA shortcut dispatch callback: {0}", error); }
    }

    private void VerifyAccess()
    {
        _dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void OnDispatcherShutdown(object? sender, EventArgs args) => Dispose();

    public void Dispose()
    {
        _dispatcher.VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        _enabled = false;
        _generation++;
        var release = ClearHold();
        _dispatcher.ShutdownStarted -= OnDispatcherShutdown;
        _holdWatchdog.Tick -= CheckPhysicalHold;
        foreach (var registration in _registered.Values) UnregisterHotKey(_source.Handle, registration.Id);
        _registered.Clear();
        _registeredById.Clear();
        UnhookIfDifferent(_keyboardHook, 0);
        UnhookIfDifferent(_mouseHook, 0);
        _keyboardHook = _mouseHook = 0;
        _activeBindings = EmptyBindings;
        if (_receivesSessionChanges) WTSUnRegisterSessionNotification(_source.Handle);
        _source.RemoveHook(WindowProc);
        _source.Dispose();
        if (release) Dispatch(PlayerAction.HoldRate, InputPhase.Released);
    }
}
