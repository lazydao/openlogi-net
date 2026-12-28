using System.Buffers.Binary;
using OpenLogi.Core.Config;
using OpenLogi.Hid;
using OpenLogi.HidPP;
using OpenLogi.HidPP.Channel;
using OpenLogi.HidPP.Device;
using OpenLogi.HidPP.Feature;
using OpenLogi.HidPP.Protocol;
using OpenLogi.Tests.HidPP;

namespace OpenLogi.Tests.Hid;

/// <summary>
/// Covers Requirement 2 (clearing stale 0x1b04 divert / raw-XY flags on non-captured
/// controls while preserving actively captured controls) and press/release edge delivery
/// + teardown release for HID++-diverted buttons.
/// </summary>
public class StaleDivertResetTests
{
    private const byte FeatureSetIndex = 1, ReprogIndex = 2;

    private sealed class ControlEntry(ushort cid, CidFlags flags, bool diverted = false, bool rawXy = false, bool persistent = false)
    {
        public ushort Cid { get; } = cid;
        public CidFlags Flags { get; } = flags;
        public bool Diverted { get; set; } = diverted;
        public bool RawXy { get; set; } = rawXy;
        public bool Persistent { get; set; } = persistent;
    }

    private sealed class ScriptedMouse
    {
        public bool HasReprog { get; set; } = true;
        public List<ControlEntry> Controls { get; } = [];
        public List<(ushort Cid, byte FlagsByte)> SetCalls { get; } = [];
    }

    private static MockRawHidChannel BuildChannel(ScriptedMouse m)
    {
        var raw = new MockRawHidChannel { VendorId = 0x046d, ProductId = 0xc52b, Support = (true, true) };
        raw.OnWrite = req =>
        {
            var msg = V20Message.FromHidpp(req);
            var h = msg.Header;
            if (h.DeviceIndex != 0x01) return null;
            var fn = h.FunctionId.ToLo();
            HidppMessage Reply(params byte[] head)
            {
                var p = new byte[16];
                head.CopyTo(p.AsSpan());
                return V20Message.Long(h, p).ToHidpp();
            }

            if (h.FeatureIndex == 0x00 && fn == 0x1) return Reply(0x04, 0x05, msg.ExtendPayload()[2]); // ping → 4.5
            if (h.FeatureIndex == 0x00 && fn == 0x0) return Reply(FeatureSetIndex, 0x00, 0x02);
            if (h.FeatureIndex == FeatureSetIndex)
            {
                if (fn == 0x0) return Reply((byte)(m.HasReprog ? 2 : 1));
                var idx = msg.ExtendPayload()[0];
                var id = idx == 1 ? (ushort)0x0001 : (ushort)0x1b04;
                return Reply((byte)(id >> 8), (byte)id, 0x00, 0x04);
            }
            if (m.HasReprog && h.FeatureIndex == ReprogIndex)
            {
                switch (fn)
                {
                    case 0x0: // getCount
                        return Reply((byte)m.Controls.Count);
                    case 0x1: // getCidInfo(i)
                    {
                        var i = msg.ExtendPayload()[0];
                        var c = m.Controls[i];
                        var rawFlags = c.Flags.Raw();
                        return Reply(
                            (byte)(c.Cid >> 8), (byte)c.Cid,
                            0x00, 0x00,
                            (byte)(rawFlags & 0xff),
                            0x00, 0x00, 0x00,
                            (byte)(rawFlags >> 8));
                    }
                    case 0x2: // getCidReporting(cid)
                    {
                        var cid = BinaryPrimitives.ReadUInt16BigEndian(msg.ExtendPayload());
                        var c = m.Controls.Single(x => x.Cid == cid);
                        byte state = 0;
                        if (c.Diverted) state |= 1 << 0;
                        if (c.Persistent) state |= 1 << 2;
                        if (c.RawXy) state |= 1 << 4;
                        return Reply((byte)(cid >> 8), (byte)cid, state);
                    }
                    case 0x3: // setCidReporting(cid, change)
                    {
                        var payload = msg.ExtendPayload();
                        var cid = BinaryPrimitives.ReadUInt16BigEndian(payload);
                        var flags = payload[2];
                        m.SetCalls.Add((cid, flags));
                        var c = m.Controls.Single(x => x.Cid == cid);
                        if ((flags & (1 << 1)) != 0) c.Diverted = (flags & (1 << 0)) != 0;
                        if ((flags & (1 << 3)) != 0) c.Persistent = (flags & (1 << 2)) != 0;
                        if ((flags & (1 << 5)) != 0) c.RawXy = (flags & (1 << 4)) != 0;
                        return V20Message.Long(h, payload[..16].ToArray()).ToHidpp();
                    }
                }
            }
            return null;
        };
        return raw;
    }

    private static async Task<(DeviceSession Session, HidppChannel Channel, MockRawHidChannel Raw)> OpenAsync(ScriptedMouse m)
    {
        var raw = BuildChannel(m);
        var channel = await HidppChannel.FromRawChannelAsync(raw);
        var device = await HidppDevice.NewAsync(channel, 0x01);
        await device.EnumerateFeaturesAsync();
        return (DeviceSession.Attach(channel, device), channel, raw);
    }

    private static ScriptedMouse CreateMxMaster3WithStaleOptionsPlusDiverts()
    {
        var m = new ScriptedMouse();
        var stdButton = CidFlags.Mouse | CidFlags.Reprogrammable | CidFlags.Divertable | CidFlags.RawXy;
        var specialButton = CidFlags.Reprogrammable | CidFlags.Divertable | CidFlags.RawXy;

        m.Controls.Add(new(0x0050, CidFlags.Mouse));                                            // Left (non-divertable)
        m.Controls.Add(new(0x0051, CidFlags.Mouse));                                            // Right (non-divertable)
        m.Controls.Add(new(0x0052, stdButton, diverted: true, rawXy: true));                    // Middle (stale!)
        m.Controls.Add(new(0x0053, stdButton, diverted: true, rawXy: false));                   // Back (stale!)
        m.Controls.Add(new(0x0056, stdButton, diverted: true, rawXy: true));                    // Forward (stale!)
        m.Controls.Add(new(0x00c3, specialButton, diverted: true, rawXy: true));                // GestureButton (active)
        m.Controls.Add(new(0x00c4, specialButton, diverted: true, rawXy: false));               // DpiToggle (active)
        m.Controls.Add(new(0x00d7, CidFlags.VirtualControl | CidFlags.Divertable, diverted: true)); // Virtual (ignored)
        return m;
    }

    [Fact]
    public async Task ClearsStaleDivertsOnNonCapturedControlsAndPreservesCapturedOnes()
    {
        var m = CreateMxMaster3WithStaleOptionsPlusDiverts();
        var (session, channel, _) = await OpenAsync(m);
        await using var _ = channel;

        var activeCids = new HashSet<ushort> { 0x00c3, 0x00c4 };
        var cleared = await session.ClearStaleDivertsAsync(activeCids);

        Assert.Equal([0x0052, 0x0053, 0x0056], cleared);
        Assert.False(m.Controls.Single(c => c.Cid == 0x0052).Diverted);
        Assert.False(m.Controls.Single(c => c.Cid == 0x0052).RawXy);
        Assert.False(m.Controls.Single(c => c.Cid == 0x0053).Diverted);
        Assert.False(m.Controls.Single(c => c.Cid == 0x0056).Diverted);
        Assert.False(m.Controls.Single(c => c.Cid == 0x0056).RawXy);

        // Actively captured controls keep their divert/raw-XY state untouched.
        Assert.True(m.Controls.Single(c => c.Cid == 0x00c3).Diverted);
        Assert.True(m.Controls.Single(c => c.Cid == 0x00c3).RawXy);
        Assert.True(m.Controls.Single(c => c.Cid == 0x00c4).Diverted);

        // Non-divertable and virtual controls are never written to.
        Assert.DoesNotContain(m.SetCalls, s => s.Cid is 0x0050 or 0x0051 or 0x00c3 or 0x00c4 or 0x00d7);
    }

    [Fact]
    public async Task PreservesGestureEnabledBackButtonWhileClearingForward()
    {
        var m = CreateMxMaster3WithStaleOptionsPlusDiverts();
        var (session, channel, _) = await OpenAsync(m);
        await using var _ = channel;

        // Back (0x0053) is actively captured for gestures alongside DpiToggle (0x00c4).
        var activeCids = new HashSet<ushort> { 0x0053, 0x00c4 };
        var cleared = await session.ClearStaleDivertsAsync(activeCids);

        Assert.Equal([0x0052, 0x0056, 0x00c3], cleared);
        Assert.True(m.Controls.Single(c => c.Cid == 0x0053).Diverted);
        Assert.False(m.Controls.Single(c => c.Cid == 0x0056).Diverted);
    }

    [Fact]
    public async Task CleanDeviceWithNoStaleDivertsSendsNoWrites()
    {
        var m = new ScriptedMouse();
        m.Controls.Add(new(0x0052, CidFlags.Mouse | CidFlags.Divertable, diverted: false));
        m.Controls.Add(new(0x0053, CidFlags.Mouse | CidFlags.Divertable, diverted: false));
        m.Controls.Add(new(0x0056, CidFlags.Mouse | CidFlags.Divertable, diverted: false));
        var (session, channel, _) = await OpenAsync(m);
        await using var _ = channel;

        var cleared = await session.ClearStaleDivertsAsync(new HashSet<ushort>());

        Assert.Empty(cleared);
        Assert.Empty(m.SetCalls);
    }

    [Fact]
    public async Task OnlySetsCapabilitySupportedBitsWhenClearing()
    {
        var m = new ScriptedMouse();
        // Divertable-only (no RawXy flag) even if rawXy bit somehow reported true
        m.Controls.Add(new(0x0053, CidFlags.Mouse | CidFlags.Divertable, diverted: true, rawXy: true));
        var (session, channel, _) = await OpenAsync(m);
        await using var _ = channel;

        var cleared = await session.ClearStaleDivertsAsync();

        Assert.Equal([0x0053], cleared);
        var call = Assert.Single(m.SetCalls);
        Assert.Equal((ushort)0x0053, call.Cid);
        // Only Diverted valid bit (1 << 1) set with value 0; RawXy valid bit (1 << 5) NOT set.
        Assert.Equal((byte)(1 << 1), call.FlagsByte);
    }

    [Fact]
    public async Task DeviceWithoutReprogControlsFeatureReturnsEmptySafely()
    {
        var m = new ScriptedMouse { HasReprog = false };
        var (session, channel, _) = await OpenAsync(m);
        await using var _ = channel;

        var cleared = await session.ClearStaleDivertsAsync();

        Assert.Empty(cleared);
        Assert.Empty(m.SetCalls);
    }

    [Fact]
    public async Task DivertedButtonCaptureDeliversPressReleaseAndReleasesOnDisposeWhileHeld()
    {
        var m = new ScriptedMouse();
        m.Controls.Add(new(0x00c4, CidFlags.Reprogrammable | CidFlags.Divertable | CidFlags.RawXy));
        var (session, channel, raw) = await OpenAsync(m);
        await using var _ = channel;

        var edges = new List<bool>();
        var capture = await session.StartDivertedButtonCaptureAsync(ButtonId.DpiToggle, p => edges.Add(p));
        Assert.NotNull(capture);
        Assert.Equal([(ushort)0x00c4], capture!.DivertedCids);

        HidppMessage DivertedButtonsEvent(params ushort[] cids)
        {
            var p = new byte[16];
            for (var i = 0; i < cids.Length && i < 4; i++)
                BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(i * 2), cids[i]);
            return V20Message.Long(new V20MessageHeader(0x01, ReprogIndex, U4.FromLo(0), U4.FromLo(0)), p).ToHidpp();
        }

        // Physical press → true
        raw.SendIncoming(DivertedButtonsEvent(0x00c4));
        await WaitForAsync(() => edges.Count >= 1);
        Assert.Equal([true], edges);

        // Physical release → false
        raw.SendIncoming(DivertedButtonsEvent());
        await WaitForAsync(() => edges.Count >= 2);
        Assert.Equal([true, false], edges);

        // Press again, then dispose capture while still physically held → must synthesize release (false)
        raw.SendIncoming(DivertedButtonsEvent(0x00c4));
        await WaitForAsync(() => edges.Count >= 3);
        await capture.DisposeAsync();
        Assert.Equal([true, false, true, false], edges);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }
}
