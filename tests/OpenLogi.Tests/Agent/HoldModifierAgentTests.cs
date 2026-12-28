using OpenLogi.Agent;
using OpenLogi.Core.Actions;
using OpenLogi.Core.Config;
using OpenLogi.Core.Gestures;
using OpenLogi.Input;

namespace OpenLogi.Tests.Agent;

public class HoldModifierTrackerTests
{
    [Fact]
    public void PressAndReleaseSingleModifier()
    {
        var events = new List<(ModifierKey Mod, bool Down)>();
        var tracker = new HeldModifierTracker((m, d) => events.Add((m, d)));
        var owner = ModifierOwner.Diverted("mx3", ButtonId.DpiToggle);

        Assert.True(tracker.Hold(owner, ModifierKey.RightAlt));
        Assert.Equal([(ModifierKey.RightAlt, true)], events);
        Assert.True(tracker.IsHeld(owner));

        Assert.True(tracker.Release(owner));
        Assert.Equal([(ModifierKey.RightAlt, true), (ModifierKey.RightAlt, false)], events);
        Assert.False(tracker.IsHeld(owner));
        Assert.Empty(tracker.ActiveModifiers);
    }

    [Fact]
    public void MultipleButtonsHoldingSameModifierKeepItDownUntilAllRelease()
    {
        var events = new List<(ModifierKey Mod, bool Down)>();
        var tracker = new HeldModifierTracker((m, d) => events.Add((m, d)));
        var dpi = ModifierOwner.Diverted("mx3", ButtonId.DpiToggle);
        var back = ModifierOwner.OsHook(ButtonId.Back);

        tracker.Hold(dpi, ModifierKey.RightAlt);
        tracker.Hold(back, ModifierKey.RightAlt);
        Assert.Equal([(ModifierKey.RightAlt, true)], events);

        // Releasing the first button leaves RightAlt down because Back still holds it.
        tracker.Release(dpi);
        Assert.Equal([(ModifierKey.RightAlt, true)], events);
        Assert.Contains(ModifierKey.RightAlt, tracker.ActiveModifiers);

        // Releasing the second button lifts RightAlt.
        tracker.Release(back);
        Assert.Equal([(ModifierKey.RightAlt, true), (ModifierKey.RightAlt, false)], events);
        Assert.Empty(tracker.ActiveModifiers);
    }

    [Fact]
    public void ReentrantPressIsIdempotentAndChangingModifierReleasesPreviousFirst()
    {
        var events = new List<(ModifierKey Mod, bool Down)>();
        var tracker = new HeldModifierTracker((m, d) => events.Add((m, d)));
        var owner = ModifierOwner.Diverted("mx3", ButtonId.DpiToggle);

        tracker.Hold(owner, ModifierKey.RightAlt);
        tracker.Hold(owner, ModifierKey.RightAlt); // duplicate press
        Assert.Equal([(ModifierKey.RightAlt, true)], events);

        tracker.Hold(owner, ModifierKey.LeftCtrl); // switches modifier on same button
        Assert.Equal(
            [(ModifierKey.RightAlt, true), (ModifierKey.RightAlt, false), (ModifierKey.LeftCtrl, true)],
            events);

        tracker.Release(owner);
        Assert.Equal(
            [
                (ModifierKey.RightAlt, true),
                (ModifierKey.RightAlt, false),
                (ModifierKey.LeftCtrl, true),
                (ModifierKey.LeftCtrl, false),
            ],
            events);
    }

    [Fact]
    public void ReleaseAllAndCloseLiftsAllAndRejectsLatePresses()
    {
        var events = new List<(ModifierKey Mod, bool Down)>();
        var tracker = new HeldModifierTracker((m, d) => events.Add((m, d)));

        tracker.Hold(ModifierOwner.Diverted("mx3", ButtonId.DpiToggle), ModifierKey.RightAlt);
        tracker.Hold(ModifierOwner.OsHook(ButtonId.Back), ModifierKey.LeftShift);

        tracker.ReleaseAllAndClose();
        Assert.Empty(tracker.ActiveModifiers);
        Assert.Contains((ModifierKey.RightAlt, false), events);
        Assert.Contains((ModifierKey.LeftShift, false), events);

        var countAfterClose = events.Count;
        Assert.False(tracker.Hold(ModifierOwner.Diverted("mx3", ButtonId.DpiToggle), ModifierKey.RightAlt));
        Assert.Equal(countAfterClose, events.Count);
    }
}

public class HoldModifierAgentTests
{
    private const string Dev = "mx3";

    private sealed class Harness : IDisposable
    {
        public Config Config { get; } = new();
        public List<MouseAction> Executed { get; } = [];
        public List<(ModifierKey Mod, bool Down)> Modifiers { get; } = [];
        public string? ForegroundApp { get; set; }
        public AgentRuntime Runtime { get; }

        public Harness()
        {
            Runtime = new AgentRuntime(
                Config,
                a => Executed.Add(a),
                (m, d) => Modifiers.Add((m, d)),
                () => ForegroundApp,
                synchronousDispatch: true);
            Runtime.SetSelectedDevice(Dev);
        }

        public void Dispose() => Runtime.Dispose();
    }

    [Fact]
    public void DivertedDpiToggleHoldsOnPressAndReleasesOnRelease()
    {
        using var h = new Harness();
        h.Config.SetBinding(Dev, ButtonId.DpiToggle, new Binding.Single(MouseAction.HoldModifier(ModifierKey.RightAlt)));

        h.Runtime.DispatchDivertedButton(Dev, ButtonId.DpiToggle, pressed: true);
        Assert.Equal([(ModifierKey.RightAlt, true)], h.Modifiers);
        Assert.Empty(h.Executed); // never fires a tap-only Execute

        h.Runtime.DispatchDivertedButton(Dev, ButtonId.DpiToggle, pressed: false);
        Assert.Equal([(ModifierKey.RightAlt, true), (ModifierKey.RightAlt, false)], h.Modifiers);
        Assert.Empty(h.Executed);
    }

    [Fact]
    public void GestureButtonClickHoldModifierHoldsOnPressAndDoesNotDoubleFireOnClick()
    {
        using var h = new Harness();
        h.Config.SetGestureDirection(Dev, ButtonId.GestureButton, GestureDirection.Click,
            MouseAction.HoldModifier(ModifierKey.RightAlt));
        h.Config.SetGestureDirection(Dev, ButtonId.GestureButton, GestureDirection.Up, MouseAction.TaskView);

        // Plain press + release without swiping
        h.Runtime.DispatchGestureHold(Dev, ButtonId.GestureButton, pressed: true);
        Assert.Equal([(ModifierKey.RightAlt, true)], h.Modifiers);

        // GestureCapture settles Click, then reports release
        h.Runtime.DispatchGesture(Dev, ButtonId.GestureButton, GestureDirection.Click);
        Assert.Empty(h.Executed);
        Assert.Equal([(ModifierKey.RightAlt, true)], h.Modifiers);

        h.Runtime.DispatchGestureHold(Dev, ButtonId.GestureButton, pressed: false);
        Assert.Equal([(ModifierKey.RightAlt, true), (ModifierKey.RightAlt, false)], h.Modifiers);
        Assert.Empty(h.Executed);
    }

    [Fact]
    public void GestureButtonRealSwipeReleasesHeldModifierBeforeExecutingSwipe()
    {
        using var h = new Harness();
        h.Config.SetGestureDirection(Dev, ButtonId.GestureButton, GestureDirection.Click,
            MouseAction.HoldModifier(ModifierKey.RightAlt));
        h.Config.SetGestureDirection(Dev, ButtonId.GestureButton, GestureDirection.Up, MouseAction.TaskView);
        h.Config.SetGestureDirection(Dev, ButtonId.GestureButton, GestureDirection.Down, MouseAction.None);

        h.Runtime.DispatchGestureHold(Dev, ButtonId.GestureButton, pressed: true);
        Assert.Equal([(ModifierKey.RightAlt, true)], h.Modifiers);

        // A None swipe does not cancel the hold.
        h.Runtime.DispatchGesture(Dev, ButtonId.GestureButton, GestureDirection.Down);
        Assert.Equal([(ModifierKey.RightAlt, true)], h.Modifiers);
        Assert.Empty(h.Executed);

        // A real swipe releases the modifier and fires the swipe action.
        h.Runtime.DispatchGesture(Dev, ButtonId.GestureButton, GestureDirection.Up);
        Assert.Equal([(ModifierKey.RightAlt, true), (ModifierKey.RightAlt, false)], h.Modifiers);
        Assert.Equal([MouseAction.TaskView], h.Executed);

        // Final release edge is a clean no-op.
        h.Runtime.DispatchGestureHold(Dev, ButtonId.GestureButton, pressed: false);
        Assert.Equal([(ModifierKey.RightAlt, true), (ModifierKey.RightAlt, false)], h.Modifiers);
    }

    [Theory]
    [InlineData(ButtonId.MiddleClick)]
    [InlineData(ButtonId.Back)]
    [InlineData(ButtonId.Forward)]
    public void OsHookButtonsHoldModifierAndSuppressBothEdges(ButtonId button)
    {
        using var h = new Harness();
        h.Config.SetBinding(Dev, button, new Binding.Single(MouseAction.HoldModifier(ModifierKey.RightCtrl)));

        Assert.Equal(EventDisposition.Suppress, h.Runtime.HandleMouseEvent(new MouseEvent.Button(button, Pressed: true)));
        Assert.Equal([(ModifierKey.RightCtrl, true)], h.Modifiers);

        Assert.Equal(EventDisposition.Suppress, h.Runtime.HandleMouseEvent(new MouseEvent.Button(button, Pressed: false)));
        Assert.Equal([(ModifierKey.RightCtrl, true), (ModifierKey.RightCtrl, false)], h.Modifiers);
        Assert.Empty(h.Executed);
    }

    [Fact]
    public void OsHookReleaseStillSuppressesAndReleasesEvenAfterForegroundProfileBecomesNative()
    {
        using var h = new Harness();
        h.Config.SetBinding(Dev, ButtonId.Back, new Binding.Single(MouseAction.HoldModifier(ModifierKey.RightAlt)));
        h.Config.AddAppProfile(Dev, "chrome.exe", "Chrome", null);
        h.Config.SetAppOverride(Dev, "chrome.exe", ButtonId.Back, GestureDirection.Click, MouseAction.MouseBack);

        h.ForegroundApp = "typeless.exe";
        Assert.Equal(EventDisposition.Suppress,
            h.Runtime.HandleMouseEvent(new MouseEvent.Button(ButtonId.Back, Pressed: true)));
        Assert.Equal([(ModifierKey.RightAlt, true)], h.Modifiers);

        // Foreground switches to Chrome where Back is native MouseBack while physical Back is still held.
        h.ForegroundApp = "chrome.exe";
        Assert.Equal(EventDisposition.Suppress,
            h.Runtime.HandleMouseEvent(new MouseEvent.Button(ButtonId.Back, Pressed: false)));
        Assert.Equal([(ModifierKey.RightAlt, true), (ModifierKey.RightAlt, false)], h.Modifiers);
    }

    [Fact]
    public void SafetyReleaseOnDisconnectBindingChangeProfileSwitchStopAndDispose()
    {
        using var h = new Harness();
        h.Config.SetBinding(Dev, ButtonId.DpiToggle, new Binding.Single(MouseAction.HoldModifier(ModifierKey.RightAlt)));
        h.Config.SetBinding(Dev, ButtonId.Back, new Binding.Single(MouseAction.HoldModifier(ModifierKey.LeftWin)));
        h.Config.AddAppProfile(Dev, "other.exe", "Other", null);
        h.Config.SetAppOverride(Dev, "other.exe", ButtonId.DpiToggle, GestureDirection.Click, MouseAction.Copy);

        // 1. Device disconnect releases held modifier for that device.
        h.Runtime.DispatchDivertedButton(Dev, ButtonId.DpiToggle, pressed: true);
        h.Runtime.ReleaseHeldModifiers(Dev);
        Assert.Equal([(ModifierKey.RightAlt, true), (ModifierKey.RightAlt, false)], h.Modifiers);
        h.Modifiers.Clear();

        // 2. Binding change releases held modifier for that button.
        h.Runtime.DispatchDivertedButton(Dev, ButtonId.DpiToggle, pressed: true);
        h.Runtime.ReleaseHeldModifiers(Dev, ButtonId.DpiToggle);
        Assert.Equal([(ModifierKey.RightAlt, true), (ModifierKey.RightAlt, false)], h.Modifiers);
        h.Modifiers.Clear();

        // 3. Profile switch keeps matching holds, releases holds whose binding changed.
        h.Runtime.DispatchDivertedButton(Dev, ButtonId.DpiToggle, pressed: true);
        h.Runtime.HandleMouseEvent(new MouseEvent.Button(ButtonId.Back, Pressed: true));
        h.Runtime.SyncActiveProfile("other.exe");
        // DpiToggle changed to Copy in other.exe -> released; Back is still LeftWin -> kept.
        Assert.Contains((ModifierKey.RightAlt, false), h.Modifiers);
        Assert.DoesNotContain((ModifierKey.LeftWin, false), h.Modifiers);

        // 4. Hook stop releases remaining held modifiers.
        h.Runtime.Stop();
        Assert.Contains((ModifierKey.LeftWin, false), h.Modifiers);
        Assert.Empty(h.Runtime.ActiveHeldModifiers);
        h.Modifiers.Clear();

        // 5. Selected device switch releases OS-hook held modifier.
        h.Runtime.HandleMouseEvent(new MouseEvent.Button(ButtonId.Back, Pressed: true));
        h.Runtime.SetSelectedDevice("other-mouse");
        Assert.Equal([(ModifierKey.LeftWin, true), (ModifierKey.LeftWin, false)], h.Modifiers);
        h.Modifiers.Clear();

        // 6. Dispose releases all held modifiers synchronously.
        h.Runtime.DispatchDivertedButton(Dev, ButtonId.DpiToggle, pressed: true);
        h.Runtime.Dispose();
        Assert.Equal([(ModifierKey.RightAlt, true), (ModifierKey.RightAlt, false)], h.Modifiers);
        Assert.Empty(h.Runtime.ActiveHeldModifiers);
    }
}
