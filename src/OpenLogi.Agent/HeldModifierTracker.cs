using OpenLogi.Core.Actions;
using OpenLogi.Core.Config;
using OpenLogi.Core.Logging;

namespace OpenLogi.Agent;

/// <summary>
/// Identifies the physical button currently holding a standalone modifier key.
/// OS-hook buttons are global (<see cref="IsOsHook"/> = true); HID++-diverted
/// buttons are scoped to their device's <see cref="DeviceKey"/>.
/// </summary>
public readonly record struct ModifierOwner(bool IsOsHook, string DeviceKey, ButtonId Button)
{
    public static ModifierOwner OsHook(ButtonId button) => new(true, "", button);
    public static ModifierOwner Diverted(string? configKey, ButtonId button) => new(false, configKey ?? "", button);
}

/// <summary>
/// Tracks currently held standalone modifier keys with per-button ownership and
/// per-modifier reference counting so:
/// <list type="bullet">
///   <item>releasing a button always lifts the exact modifier it pressed (even after a profile or binding change);</item>
///   <item>two buttons holding the same modifier keep it down until both release;</item>
///   <item>duplicate/re-entrant presses never double-count;</item>
///   <item>disconnect, binding change, profile switch, hook stop, or shutdown releases every held key cleanly.</item>
/// </list>
/// </summary>
public sealed class HeldModifierTracker
{
    private readonly object _gate = new();
    private readonly Action<ModifierKey, bool> _sendModifier;
    private readonly Dictionary<ModifierOwner, ModifierKey> _owners = [];
    private readonly Dictionary<ModifierKey, int> _refCounts = [];
    private bool _closed;

    public HeldModifierTracker(Action<ModifierKey, bool> sendModifier)
    {
        _sendModifier = sendModifier;
    }

    /// <summary>Whether <paramref name="owner"/> currently holds a modifier key.</summary>
    public bool IsHeld(ModifierOwner owner)
    {
        lock (_gate) return _owners.ContainsKey(owner);
    }

    /// <summary>Currently held modifier keys (snapshot for diagnostics/tests).</summary>
    public IReadOnlyCollection<ModifierKey> ActiveModifiers
    {
        get { lock (_gate) return [.. _refCounts.Keys]; }
    }

    /// <summary>
    /// Press and hold <paramref name="modifier"/> on behalf of <paramref name="owner"/>.
    /// Re-entrant presses for the same modifier are idempotent; pressing a different
    /// modifier replaces and releases the previous one first. Returns <c>false</c> if
    /// the tracker has been closed for shutdown.
    /// </summary>
    public bool Hold(ModifierOwner owner, ModifierKey modifier)
    {
        lock (_gate)
        {
            if (_closed) return false;

            if (_owners.TryGetValue(owner, out var existing))
            {
                if (existing == modifier) return true;
                DecrementAndReleaseIfZeroLocked(existing);
            }

            _owners[owner] = modifier;
            var count = _refCounts.GetValueOrDefault(modifier);
            _refCounts[modifier] = count + 1;
            if (count == 0)
                SendSafe(modifier, pressed: true);
            return true;
        }
    }

    /// <summary>Release whatever modifier <paramref name="owner"/> is currently holding, if any.</summary>
    public bool Release(ModifierOwner owner)
    {
        lock (_gate)
        {
            if (!_owners.Remove(owner, out var mod)) return false;
            DecrementAndReleaseIfZeroLocked(mod);
            return true;
        }
    }

    /// <summary>Release every modifier held by owners matching <paramref name="predicate"/>.</summary>
    public int ReleaseWhere(Func<ModifierOwner, ModifierKey, bool> predicate)
    {
        lock (_gate)
        {
            List<ModifierOwner>? toRemove = null;
            foreach (var (owner, mod) in _owners)
            {
                if (!predicate(owner, mod)) continue;
                toRemove ??= [];
                toRemove.Add(owner);
            }
            if (toRemove is null) return 0;

            foreach (var owner in toRemove)
            {
                if (_owners.Remove(owner, out var mod))
                    DecrementAndReleaseIfZeroLocked(mod);
            }
            return toRemove.Count;
        }
    }

    /// <summary>Release every currently held modifier key.</summary>
    public void ReleaseAll()
    {
        lock (_gate) ReleaseAllLocked();
    }

    /// <summary>
    /// Release every currently held modifier key and prevent any future presses
    /// (called during shutdown so late queued work can never press a key after exit).
    /// </summary>
    public void ReleaseAllAndClose()
    {
        lock (_gate)
        {
            _closed = true;
            ReleaseAllLocked();
        }
    }

    private void ReleaseAllLocked()
    {
        if (_owners.Count == 0 && _refCounts.Count == 0) return;
        _owners.Clear();
        var mods = _refCounts.Keys.ToArray();
        _refCounts.Clear();
        foreach (var mod in mods)
            SendSafe(mod, pressed: false);
    }

    private void DecrementAndReleaseIfZeroLocked(ModifierKey modifier)
    {
        if (!_refCounts.TryGetValue(modifier, out var count)) return;
        if (count <= 1)
        {
            _refCounts.Remove(modifier);
            SendSafe(modifier, pressed: false);
        }
        else
        {
            _refCounts[modifier] = count - 1;
        }
    }

    private void SendSafe(ModifierKey modifier, bool pressed)
    {
        try { _sendModifier(modifier, pressed); }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("agent", $"modifier {(pressed ? "press" : "release")} ({modifier}) failed: {ex.Message}");
        }
    }
}
