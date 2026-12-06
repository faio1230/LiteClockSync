using System.Net;
using System.Net.Sockets;
using LiteClockSync;
using LiteClockSync.Timeline;

internal static class TimelineTests
{
    static int passed;

    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static void Near(double actual, double expected, double tolerance, string message) => Check(Math.Abs(actual - expected) <= tolerance, $"{message}: expected {expected}, got {actual}");
    static void Test(string name, Action test) { test(); Console.WriteLine("PASS " + name); passed++; }
    static async Task AsyncTest(string name, Func<Task> test) { await test(); Console.WriteLine("PASS " + name); passed++; }
    static IPEndPoint Loopback0 => new IPEndPoint(IPAddress.Loopback, 0);

    public static async Task<int> RunAsync()
    {
        passed = 0;

        Test("timecode format and parse", () =>
        {
            Check(Timecode.Format(0, FrameRate.Fps30) == "00:00:00:00", "zero");
            Check(Timecode.Format(108000, FrameRate.Fps30) == "01:00:00:00", "1h at 30");
            Check(Timecode.Format(86400, FrameRate.Fps24) == "01:00:00:00", "1h at 24");
            Check(Timecode.Format(1799, FrameRate.Fps2997Drop) == "00:00:59;29", "df before drop");
            Check(Timecode.Format(1800, FrameRate.Fps2997Drop) == "00:01:00;02", "df first drop");
            Check(Timecode.Format(17982, FrameRate.Fps2997Drop) == "00:10:00;00", "df 10 min");
            Check(Timecode.Format(107892, FrameRate.Fps2997Drop) == "01:00:00;00", "df 1h");
            foreach (var rate in new[] { FrameRate.Fps24, FrameRate.Fps25, FrameRate.Fps30, FrameRate.Fps60, FrameRate.Fps2997Drop })
                foreach (long f in new long[] { 0, 1, 1799, 1800, 17982, 107892, 2000000 })
                    Check(Timecode.TryParse(Timecode.Format(f, rate), rate, out long back) && back == f, "round trip");
        });

        Test("timecode invalid input and wrap", () =>
        {
            Check(Timecode.Format(2592000, FrameRate.Fps30) == "00:00:00:00", "24h wrap at 30");
            Check(Timecode.Format(2589408, FrameRate.Fps2997Drop) == "00:00:00;00", "24h wrap df");
            Check(Timecode.Format(-1, FrameRate.Fps30) == "23:59:59:29", "negative wraps");
            foreach (var bad in new string?[] { null, "", "abc", "25:00:00:00", "00:60:00:00", "00:00:00:30", "1:2:3" })
                Check(!Timecode.TryParse(bad, FrameRate.Fps30, out _), "rejects " + bad);
            Check(!Timecode.TryParse("00:01:00;00", FrameRate.Fps2997Drop, out _), "dropped number");
            Check(!Timecode.TryParse("00:00:00;00", FrameRate.Fps30, out _), "df separator on non-df rate");
            try { new FrameRate(0, 1); throw new Exception("accepted zero rate"); } catch (ArgumentOutOfRangeException) { }
            try { new FrameRate(25, 1, true); throw new Exception("accepted 25 df"); } catch (ArgumentOutOfRangeException) { }
            try { new FrameRate(1, 3); throw new Exception("accepted nominal 0 fps"); } catch (ArgumentOutOfRangeException) { }
            Check(new FrameRate(1, 1).NominalFramesPerSecond == 1, "1 fps accepted");
            Check(default(FrameRate).NominalFramesPerSecond == 0 && default(FrameRate).FramesPerSecond == 0, "default rate is 0 fps");
            try { Timecode.Format(0, default); throw new Exception("Format accepted default rate"); } catch (ArgumentException) { }
            try { Timecode.TryParse("00:00:00:00", default, out _); throw new Exception("TryParse accepted default rate"); } catch (ArgumentException) { }
        });

        Test("timeline position math", () =>
        {
            var s = new TimelineState(9, 10, 11, true, FrameRate.Fps30, 108000, 5_000_000_000);
            Check(s.FrameAt(5.0) == 108000, "anchor");
            Check(s.FrameAt(5.0 + 1.0 / 30 - 1e-6) == 108000, "just before next frame");
            Check(s.FrameAt(5.0 + 1.0 / 30 + 1e-6) == 108001, "next frame");
            Check(s.FrameAt(4.99) == 107999, "before anchor steps back, no throw");
            var stopped = new TimelineState(9, 10, 12, false, FrameRate.Fps30, 108000, 5_000_000_000);
            Check(stopped.FrameAt(500) == 108000, "stopped does not advance");
            var df = new TimelineState(9, 10, 1, true, FrameRate.Fps2997Drop, 0, 0);
            Check(df.FrameAt(3600 * 1.001) == 107999 || df.FrameAt(3600 * 1.001) == 108000, "29.97 after 108000 frames");
            Check(df.FrameAt(1001.0 * 3 + 1e-6) == 90000, "29.97 exact: 3003 s = 90000 frames");
            var fast = new TimelineState(9, 10, 1, true, new FrameRate(60000, 1001), 0, 0);
            long days30 = fast.FrameAt(30 * 86400.0);
            Check(days30 > 155_000_000 && days30 < 156_000_000, "30 days at 59.94 does not overflow");
            Near(s.PositionAt(5.05), 108001.5, 1e-6, "fractional position");
        });

        Test("timeline wire golden vector and validation", () =>
        {
            var p = TimelinePacket.NewState(0x0102030405060708,
                new TimelineState(9, 10, 11, true, FrameRate.Fps2997Drop, 107892, 12));
            var b = p.Encode();
            Check(Convert.ToHexString(b) ==
                "4C435354010203000102030405060708" + "0000000000000009" + "000000000000000A" + "000000000000000B" +
                "00007530000003E9" + "000000000001A574" + "000000000000000C", "state vector");
            Check(TimelinePacket.TryDecode(b, out var d) && d.Type == TimelinePacket.State && d.Body.AnchorFrame == 107892
                && d.Body.Playing && d.Body.Rate.Equals(FrameRate.Fps2997Drop) && d.Sequence == 0x0102030405060708, "decode");
            var q = TimelinePacket.NewQuery(7).Encode();
            Check(q.Length == 64 && TimelinePacket.TryDecode(q, out var dq) && dq.Type == TimelinePacket.Query && dq.Sequence == 7, "query");
            foreach (var length in new[] { 0, 48, 63, 65, 1024 }) Check(!TimelinePacket.TryDecode(new byte[length], out _), "length");
            foreach (var index in new[] { 0, 4, 5, 7 }) { var bad = (byte[])b.Clone(); bad[index] = 99; Check(!TimelinePacket.TryDecode(bad, out _), "header " + index); }
            { var bad = (byte[])b.Clone(); bad[6] = 0x04; Check(!TimelinePacket.TryDecode(bad, out _), "unknown flag"); }
            foreach (var zeroAt in new[] { 16, 24, 32, 40, 44 }) { var bad = (byte[])b.Clone(); Array.Clear(bad, zeroAt, zeroAt >= 40 ? 4 : 8); Check(!TimelinePacket.TryDecode(bad, out _), "zero field " + zeroAt); }
            foreach (var (num, den, flags) in new[] { (30, 1, 0x03), (-1, 1, 0x01), (1001, 1, 0x01), (1, 3, 0x01) })
            {
                var bad = (byte[])b.Clone(); bad[6] = (byte)flags;
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bad.AsSpan(40), num);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bad.AsSpan(44), den);
                Check(!TimelinePacket.TryDecode(bad, out _), $"invalid rate {num}/{den} flags {flags}");
            }
            { var bad = (byte[])b.Clone(); bad[56] = 0x80; Check(!TimelinePacket.TryDecode(bad, out _), "negative anchor time"); }
            { var bad = (byte[])q.Clone(); bad[20] = 1; Check(!TimelinePacket.TryDecode(bad, out _), "query with payload"); }
        });

        await AsyncTest("timeline host transport operations", async () =>
        {
            using var clock = LiteClockSyncHost.Start(Loopback0);
            var tl = TimelineHost.Start(clock, Loopback0, FrameRate.Fps30, 108000);
            Check(!tl.Playing && tl.CurrentFrame == 108000 && tl.State.Revision == 1, "initial");
            Check(tl.State.ClockSession == clock.SessionId && tl.State.Instance != 0, "ids");
            tl.Stop(); Check(tl.State.Revision == 1, "stop while stopped is a no-op");
            tl.Play(); Check(tl.Playing && tl.State.Revision == 2, "play");
            tl.Play(); Check(tl.State.Revision == 2, "play while playing is a no-op");
            await Task.Delay(200); Check(tl.CurrentFrame >= 108004 && tl.CurrentFrame <= 108012, "advances at 30 fps");
            tl.Locate(0); Check(tl.Playing && tl.CurrentFrame <= 2 && tl.State.Revision == 3, "locate keeps playing");
            tl.Stop(); long held = tl.CurrentFrame; await Task.Delay(100); Check(tl.CurrentFrame == held, "stopped holds");
            tl.SetFrameRate(FrameRate.Fps30); Check(tl.State.Revision == 4, "same rate is a no-op");
            tl.SetFrameRate(FrameRate.Fps25); Check(tl.CurrentFrame == held && tl.FrameRate.Equals(FrameRate.Fps25) && tl.State.Revision == 5, "rate change keeps frame");
            tl.Dispose(); await tl.Completion.WaitAsync(TimeSpan.FromSeconds(2));
            try { tl.Play(); throw new Exception("usable after dispose"); } catch (ObjectDisposedException) { }
            Check(clock.Now > 0, "clock host still alive");
        });

        Test("timeline host report tolerance", () =>
        {
            using var clock = LiteClockSyncHost.Start(Loopback0);
            using var tl = TimelineHost.Start(clock, Loopback0, FrameRate.Fps30);
            double t0 = clock.Now;
            tl.Report(true, 1000, t0); ulong rev = tl.State.Revision;
            var random = new Random(1588);
            for (int i = 1; i <= 300; i++)   // 10 秒分、±10 ms の揺らぎ（0.3 フレーム）
                tl.Report(true, 1000 + i, t0 + i / 30.0 + (random.NextDouble() - 0.5) * 0.02);
            Check(tl.State.Revision == rev, "jittery reports within tolerance do not change state");
            tl.Report(true, 1000 + 300 + 2, t0 + 10); Check(tl.State.Revision == rev + 1, "two-frame jump is adopted");
            tl.Report(false, 5000, t0 + 11); Check(!tl.Playing && tl.CurrentFrame == 5000, "stop report");
            ulong r2 = tl.State.Revision; tl.Report(false, 5000, t0 + 12); Check(tl.State.Revision == r2, "repeated stop report is a no-op");
            tl.ReportToleranceFrames = 0; tl.Report(true, 0, t0 + 13); ulong r3 = tl.State.Revision;
            tl.Report(true, 30, t0 + 14.001); Check(tl.State.Revision == r3 + 1, "zero tolerance adopts small offsets");
            foreach (var bad in new[] { double.NaN, double.PositiveInfinity, -1.0 })
                try { tl.Report(true, 0, bad); throw new Exception("accepted bad time"); } catch (ArgumentOutOfRangeException) { }
            try { tl.ReportToleranceFrames = -1; throw new Exception("accepted negative tolerance"); } catch (ArgumentOutOfRangeException) { }
        });

        await AsyncTest("timeline host answers queries and ignores malformed", async () =>
        {
            using var clock = LiteClockSyncHost.Start(Loopback0);
            using var tl = TimelineHost.Start(clock, Loopback0, FrameRate.Fps30);
            using var raw = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            raw.Client.ReceiveTimeout = 500;
            await raw.SendAsync(new byte[500], 500, tl.LocalEndpoint);
            await raw.SendAsync(TimelinePacket.NewState(1, tl.State).Encode(), 64, tl.LocalEndpoint);   // 状態パケットには答えない
            var query = TimelinePacket.NewQuery(42).Encode();
            await raw.SendAsync(query, query.Length, tl.LocalEndpoint);
            IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
            var reply = raw.Receive(ref from);
            Check(TimelinePacket.TryDecode(reply, out var rp) && rp.Type == TimelinePacket.State && rp.Sequence == 42
                && rp.Body.Revision == tl.State.Revision && rp.Body.Instance == tl.State.Instance, "reply carries current state");
            try { raw.Receive(ref from); throw new Exception("unexpected second datagram"); }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { }
        });

        return passed;
    }
}
