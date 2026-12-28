using System.Threading.Channels;
using OpenLogi.Core.Actions;
using OpenLogi.Core.Config;
using OpenLogi.Core.Gestures;
using OpenLogi.Core.Logging;
using OpenLogi.Input;

namespace OpenLogi.Agent;

/// <summary>
/// Wires the OS mouse hook and HID++-diverted buttons to the binding configuration:
/// resolves each press/release against the effective bindings (with the foreground
/// app's per-app overlay) and injects the bound action — including press-and-hold
/// standalone modifiers (<see cref="ActionKind.HoldModifier"/>) with safety release
/// across disconnects, binding/profile changes, hook stops, and shutdown.
///
/// HARDWARE-UNVERIFIED: the live remap path needs an interactive session + mouse.
/// <see cref="ButtonDispatch"/>, <see cref="BindingMaps"/>, <see cref="HeldModifierTracker"/>,
/// and <see cref="HandleMouseEvent"/> are pure + tested.
/// </summary>
public sealed class AgentRuntime : IDisposable
{
    private readonly Config _config;
    private readonly object _gate = new();
    private readonly Action<MouseAction> _executeAction;
    private readonly Func<string?> _foregroundAppKey;
    private readonly HeldModifierTracker _heldModifiers;
    private readonly bool _synchronousDispatch;
    private readonly HashSet<ButtonId> _osHookHeldButtons = [];
    private string? _selectedConfigKey;
    private MouseHook? _hook;

    // Shake-to-locate. Constructed either way (it costs nothing idle) and only fed
    // while the setting is on, which is read per event so the Settings toggle takes
    // effect immediately.
    private readonly CursorLocator _cursorLocator = new();

    // Buttons currently held, as a bitmask of ButtonId. Read and written only on the
    // hook thread. Injected events never reach the hook, so downs and ups stay paired.
    private int _buttonsDown;

    // Actions are injected from a single background consumer so a slow SendInput or
    // foreground-app lookup can never stall the callers — the HID++ event pumps
    // (a stalled pump queues gesture events and replays them, stale, in a burst
    // later) or the low-level mouse hook (which Windows removes if it blocks too
    // long). Bounded + DropOldest: if injection wedges anyway, stale gestures are
    // discarded rather than replayed.
    private readonly Channel<System.Action> _injections = Channel.CreateBounded<System.Action>(
        new BoundedChannelOptions(32) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });

    public AgentRuntime(Config config)
        : this(
            config,
            ActionInjector.Execute,
            static (modifier, pressed) =>
            {
                if (pressed) ActionInjector.PressModifier(modifier);
                else ActionInjector.ReleaseModifier(modifier);
            },
            ForegroundApp.FrontmostAppKey,
            synchronousDispatch: false)
    {
    }

    internal AgentRuntime(
        Config config,
        Action<MouseAction> executeAction,
        Action<ModifierKey, bool> sendModifier,
        Func<string?> foregroundAppKey,
        bool synchronousDispatch = true)
    {
        _config = config;
        _executeAction = executeAction;
        _foregroundAppKey = foregroundAppKey;
        _heldModifiers = new HeldModifierTracker(sendModifier);
        _synchronousDispatch = synchronousDispatch;
        if (!_synchronousDispatch)
            _ = InjectionPumpAsync();
    }

    internal IReadOnlyCollection<ModifierKey> ActiveHeldModifiers => _heldModifiers.ActiveModifiers;

    private void Enqueue(System.Action work)
    {
        if (_synchronousDispatch)
        {
            work();
            return;
        }
        _injections.Writer.TryWrite(work);
    }

    private async Task InjectionPumpAsync()
    {
        await foreach (var work in _injections.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { work(); }
            catch (Exception ex) { DiagnosticLog.Warn("agent", $"action injection failed: {ex.Message}"); }
        }
    }

    /// <summary>The device whose bindings are active (the carousel selection).</summary>
    public void SetSelectedDevice(string? configKey)
    {
        bool changed;
        lock (_gate)
        {
            changed = !string.Equals(_selectedConfigKey, configKey, StringComparison.Ordinal);
            _selectedConfigKey = configKey;
        }
        if (changed)
            _heldModifiers.ReleaseWhere((owner, _) => owner.IsOsHook);
    }

    /// <summary>Install the hook and begin dispatching remapped buttons.</summary>
    public void Start()
    {
        lock (_gate)
        {
            _hook ??= MouseHook.Start(HandleMouseEvent);
        }
    }

    /// <summary>Stop the OS mouse hook and release any currently held modifier keys.</summary>
    public void Stop()
    {
        MouseHook? hook;
        lock (_gate)
        {
            hook = _hook;
            _hook = null;
            _osHookHeldButtons.Clear();
        }
        hook?.Dispose();
        _heldModifiers.ReleaseAll();
    }

    internal EventDisposition HandleMouseEvent(MouseEvent ev)
    {
        if (ev is MouseEvent.Move move)
        {
            // Movement is only ever observed, never suppressed: it feeds shake-to-locate.
            // A wiggle with a button held is a drag — scrubbing a slider, panning a map,
            // sketching — not someone looking for the pointer, so it is not fed at all.
            if (_config.AppSettings.ShakeToLocate && _buttonsDown == 0) _cursorLocator.PointerMoved(move.X, move.Y);
            else _cursorLocator.Reset();
            return EventDisposition.PassThrough;
        }

        if (ev is not MouseEvent.Button button)
            return EventDisposition.PassThrough; // scroll / interrupt pass through

        var bit = 1 << (int)button.Id;
        if (button.Pressed) _buttonsDown |= bit;
        else _buttonsDown &= ~bit;

        string? configKey;
        bool wasHolding;
        lock (_gate)
        {
            configKey = _selectedConfigKey;
            wasHolding = !button.Pressed && _osHookHeldButtons.Remove(button.Id);
        }

        var appKey = _foregroundAppKey();
        if (wasHolding)
        {
            // Always suppress the release edge for a button whose press started a hold,
            // even if the foreground app changed to a profile where this button is native.
            Enqueue(() => _heldModifiers.Release(ModifierOwner.OsHook(button.Id)));
            return EventDisposition.Suppress;
        }

        var bindings = BindingMaps.BindingsFor(_config, configKey, appKey);
        var (disposition, inject) = ButtonDispatch.Resolve(button.Id, button.Pressed, bindings);
        // The disposition must be decided synchronously (it suppresses the native
        // click), but the injection itself must not run inside the hook callback.
        if (inject is { Kind: ActionKind.HoldModifier, Modifier: { } mod })
        {
            lock (_gate) _osHookHeldButtons.Add(button.Id);
            Enqueue(() => _heldModifiers.Hold(ModifierOwner.OsHook(button.Id), mod));
        }
        else if (inject is { } action)
        {
            Enqueue(() => _executeAction(action));
        }
        return disposition;
    }

    /// <summary>
    /// Dispatch a HID++-diverted button press or release (e.g. the DPI/ModeShift button
    /// or non-gesture thumb button) on the device identified by <paramref name="configKey"/>.
    /// <see cref="ActionKind.HoldModifier"/> bindings hold the modifier key down on press
    /// and release it on physical release; all other actions fire once on press.
    /// </summary>
    public void DispatchDivertedButton(string? configKey, ButtonId button, bool pressed = true) =>
        Enqueue(() =>
        {
            var owner = ModifierOwner.Diverted(configKey, button);
            if (!pressed)
            {
                _heldModifiers.Release(owner);
                return;
            }
            var appKey = _foregroundAppKey();
            var bindings = BindingMaps.BindingsFor(_config, configKey, appKey);
            if (!bindings.TryGetValue(button, out var action)) return;
            if (action is { Kind: ActionKind.HoldModifier, Modifier: { } mod })
            {
                _heldModifiers.Hold(owner, mod);
            }
            else
            {
                _heldModifiers.Release(owner);
                _executeAction(action);
            }
        });

    /// <summary>
    /// Handle the physical press/release edges of a gesture-captured HID++ button
    /// (such as <see cref="ButtonId.GestureButton"/>). When the button's effective
    /// <see cref="GestureDirection.Click"/> action is <see cref="ActionKind.HoldModifier"/>,
    /// the modifier is pressed immediately on physical press and released on physical
    /// release (or earlier if a non-None swipe commits).
    /// </summary>
    public void DispatchGestureHold(string? configKey, ButtonId button, bool pressed) =>
        Enqueue(() =>
        {
            var owner = ModifierOwner.Diverted(configKey, button);
            if (!pressed)
            {
                _heldModifiers.Release(owner);
                return;
            }
            var appKey = _foregroundAppKey();
            var bindings = BindingMaps.GestureBindingsFor(_config, configKey, button, appKey);
            if (bindings.TryGetValue(GestureDirection.Click, out var action)
                && action is { Kind: ActionKind.HoldModifier, Modifier: { } mod })
            {
                _heldModifiers.Hold(owner, mod);
            }
        });

    /// <summary>
    /// Fire the action bound to a committed gesture <paramref name="direction"/> on
    /// <paramref name="button"/> of the device identified by <paramref name="configKey"/>.
    /// Resolves that button's per-direction gesture map (empty unless it has gestures
    /// configured, so a stray call is a no-op) and injects the bound action. Like the
    /// diverted DPI button, the gesture is already captured at the device, so there
    /// is no native input to suppress.
    /// </summary>
    public void DispatchGesture(string? configKey, ButtonId button, GestureDirection direction) =>
        Enqueue(() =>
        {
            var owner = ModifierOwner.Diverted(configKey, button);
            // If physical press already pressed a HoldModifier for Click, do not tap it
            // again on Click settlement — DispatchGestureHold(false) releases it cleanly.
            if (direction == GestureDirection.Click && _heldModifiers.IsHeld(owner))
                return;

            // The foreground app at the moment the gesture fires picks the profile.
            var appKey = _foregroundAppKey();
            var bindings = BindingMaps.GestureBindingsFor(_config, configKey, button, appKey);
            if (!bindings.TryGetValue(direction, out var action) || action.Kind == ActionKind.None)
                return;

            // A real swipe fired while a Click HoldModifier was active: lift the modifier first.
            if (direction != GestureDirection.Click)
                _heldModifiers.Release(owner);

            _executeAction(action);
        });

    /// <summary>
    /// Release any held modifiers owned by <paramref name="configKey"/> (called on device
    /// disconnect, session fault, capture teardown, or whole-profile changes).
    /// </summary>
    public void ReleaseHeldModifiers(string? configKey)
    {
        var key = configKey ?? "";
        bool matchesSelected;
        lock (_gate) matchesSelected = string.Equals(_selectedConfigKey, configKey, StringComparison.Ordinal);
        _heldModifiers.ReleaseWhere((owner, _) =>
            (!owner.IsOsHook && string.Equals(owner.DeviceKey, key, StringComparison.Ordinal))
            || (matchesSelected && owner.IsOsHook));
    }

    /// <summary>
    /// Release any held modifier owned by <paramref name="button"/> on <paramref name="configKey"/>
    /// (called when a button's binding changes).
    /// </summary>
    public void ReleaseHeldModifiers(string? configKey, ButtonId button)
    {
        var key = configKey ?? "";
        bool matchesSelected;
        lock (_gate) matchesSelected = string.Equals(_selectedConfigKey, configKey, StringComparison.Ordinal);
        _heldModifiers.ReleaseWhere((owner, _) =>
            owner.Button == button
            && ((!owner.IsOsHook && string.Equals(owner.DeviceKey, key, StringComparison.Ordinal))
                || (matchesSelected && owner.IsOsHook)));
    }

    /// <summary>Release every currently held modifier key (e.g. system suspend or emergency reset).</summary>
    public void ReleaseAllHeldModifiers() => _heldModifiers.ReleaseAll();

    /// <summary>
    /// Reconcile currently held modifiers against <paramref name="appKey"/>'s active profile:
    /// if a held button no longer resolves to the same <see cref="ActionKind.HoldModifier"/>
    /// in the new profile, release its modifier immediately so a profile switch cannot leave
    /// a modifier stuck down.
    /// </summary>
    public void SyncActiveProfile(string? appKey)
    {
        string? selectedKey;
        lock (_gate) selectedKey = _selectedConfigKey;

        _heldModifiers.ReleaseWhere((owner, heldMod) =>
        {
            var deviceKey = owner.IsOsHook
                ? selectedKey
                : (owner.DeviceKey.Length > 0 ? owner.DeviceKey : null);
            var effective = deviceKey is null
                ? Bindings.DefaultBinding(owner.Button)
                : _config.EffectiveAction(deviceKey, appKey, owner.Button, GestureDirection.Click);
            return !(effective.Kind == ActionKind.HoldModifier && effective.Modifier == heldMod);
        });
    }

    /// <summary>
    /// Fire the action bound to the thumb wheel's rotation on the device identified
    /// by <paramref name="configKey"/>, once per step: positive <paramref name="steps"/>
    /// are <see cref="ButtonId.ThumbwheelScrollUp"/>, negative
    /// <see cref="ButtonId.ThumbwheelScrollDown"/>. The wheel is diverted at the
    /// device, so there is no native scroll to suppress — a direction still bound to
    /// horizontal scroll is re-injected here like any other action.
    /// </summary>
    public void DispatchThumbwheel(string? configKey, int steps)
    {
        if (steps == 0) return;
        Enqueue(() =>
        {
            var appKey = _foregroundAppKey();
            var bindings = BindingMaps.BindingsFor(_config, configKey, appKey);
            if (!bindings.TryGetValue(ThumbwheelButton(steps), out var action)) return;
            for (var i = Math.Abs(steps); i > 0; i--)
                _executeAction(action);
        });
    }

    /// <summary>The rotation binding a signed step count belongs to.</summary>
    public static ButtonId ThumbwheelButton(int steps) =>
        steps > 0 ? ButtonId.ThumbwheelScrollUp : ButtonId.ThumbwheelScrollDown;

    /// <summary>
    /// Re-inject diverted hi-res wheel motion as OS scrolling. <paramref name="wheelData"/>
    /// is raw Windows wheel data (±120 = one physical notch; smaller values are the
    /// smooth sub-notch steps). The wheel is already diverted at the device, so
    /// there is no native scroll to suppress.
    /// </summary>
    public void DispatchSmoothScroll(int wheelData) => ActionInjector.PostVerticalScroll(wheelData);

    public void Dispose()
    {
        MouseHook? hook;
        lock (_gate)
        {
            hook = _hook;
            _hook = null;
            _osHookHeldButtons.Clear();
        }
        hook?.Dispose();
        _injections.Writer.TryComplete();
        // Release all held modifiers synchronously and block any late queued presses.
        _heldModifiers.ReleaseAllAndClose();
        _cursorLocator.Dispose();
    }
}
