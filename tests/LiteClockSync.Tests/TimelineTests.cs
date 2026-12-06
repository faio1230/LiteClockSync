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
    static ClientOptions FastClock() => new ClientOptions
    { PollInterval = TimeSpan.FromMilliseconds(40), ResponseTimeout = TimeSpan.FromMilliseconds(150), MinimumSamples = 2 };
    static TimelineClientOptions Poll(int milliseconds) => new TimelineClientOptions { PollInterval = TimeSpan.FromMilliseconds(milliseconds) };
    // 即時通知の試験用。問い合わせは2秒ごとなので、それより速く届いたものは通知による。
    static TimelineClientOptions SlowPoll() => new TimelineClientOptions
    { PollInterval = TimeSpan.FromSeconds(2), FreewheelAfter = TimeSpan.FromSeconds(10) };

    static async Task Until(Func<bool> condition, int milliseconds = 5000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition()) { Check(watch.ElapsedMilliseconds < milliseconds, "wait timed out"); await Task.Delay(20); }
    }

    // 渡した順に破棄し、すべての Completion を最大2秒待つ。null は飛ばす。
    static async Task CloseAll(params object?[] items)
    {
        var completions = new List<Task>();
        foreach (var item in items)
        {
            switch (item)
            {
                case TimelineClient c: c.Dispose(); completions.Add(c.Completion); break;
                case LiteClockSyncClient c: c.Dispose(); completions.Add(c.Completion); break;
                case TimelineHost h: h.Dispose(); completions.Add(h.Completion); break;
                case LiteClockSyncHost h: h.Dispose(); completions.Add(h.Completion); break;
                case FakeTimelineHost f: f.Dispose(); completions.Add(f.Completion); break;
            }
        }
        await Task.WhenAll(completions).WaitAsync(TimeSpan.FromSeconds(2));
    }

    /// <summary>受けた問い合わせに、テストが決めた状態を返す偽のタイムラインホスト。</summary>
    sealed class FakeTimelineHost : IDisposable
    {
        readonly UdpClient socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly object gate = new object();
        TimelineState? state;
        bool replying = true;

        public FakeTimelineHost() { Endpoint = (IPEndPoint)socket.Client.LocalEndPoint!; Completion = Task.Run(RunAsync); }
        public IPEndPoint Endpoint { get; }
        public Task Completion { get; }
        public void Reply(TimelineState s) { lock (gate) { state = s; replying = true; } }
        public void StopReplying() { lock (gate) replying = false; }
        public void ResumeReplying() { lock (gate) replying = true; }

        async Task RunAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var request = await socket.ReceiveAsync(stop.Token);
                    if (!TimelinePacket.TryDecode(request.Buffer, out var query) || query.Type != TimelinePacket.Query) continue;
                    TimelineState? s;
                    lock (gate) s = replying ? state : null;
                    if (s == null) continue;
                    await socket.SendAsync(TimelinePacket.NewState(query.Sequence, s.Value).Encode(), request.RemoteEndPoint, stop.Token);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (SocketException) { }   // 相手が閉じた後の ConnectionReset など
            }
        }

        public void Dispose() { stop.Cancel(); socket.Dispose(); }
    }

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
            var df5994 = new FrameRate(60000, 1001, true);
            Check(Timecode.Format(3596, df5994) == "00:00:59;56", "59.94 df before drop");
            Check(Timecode.Format(3600, df5994) == "00:01:00;04", "59.94 df first drop");
            Check(Timecode.TryParse("00:00:59;56", df5994, out long f5994a) && f5994a == 3596, "59.94 df parse before drop");
            Check(Timecode.TryParse("00:01:00;04", df5994, out long f5994b) && f5994b == 3600, "59.94 df parse first drop");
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
            Check(!Timecode.TryParse("00:00:00:00", FrameRate.Fps2997Drop, out _), "non-df separator on df rate");
            try { new FrameRate(0, 1); throw new Exception("accepted zero rate"); } catch (ArgumentOutOfRangeException) { }
            try { new FrameRate(25, 1, true); throw new Exception("accepted 25 df"); } catch (ArgumentOutOfRangeException) { }
            try { new FrameRate(1, 3); throw new Exception("accepted nominal 0 fps"); } catch (ArgumentOutOfRangeException) { }
            try { new FrameRate(1001, 1); throw new Exception("accepted above 1000 fps"); } catch (ArgumentOutOfRangeException) { }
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
            var at = s.ToPosition(5.05);
            Check(at.Frame == 108001 && Math.Abs(at.ExactFrame - 108001.5) <= 1e-6, "ToPosition frame and fraction");
            foreach (double t in new[] { 5.0, 5.0 + 1.0 / 30, 4.99, 1234.5678, 0.0 })
            {
                var q = s.ToPosition(t);
                Check(q.Frame == s.FrameAt(t) && Math.Floor(q.ExactFrame) == q.Frame, $"ToPosition consistent at {t}");
            }
            var held = stopped.ToPosition(500);
            Check(held.Frame == 108000 && held.ExactFrame == 108000 && !held.Playing, "stopped ExactFrame equals Frame");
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
            {
                var p = tl.Position;
                Check(p.Frame == tl.CurrentFrame && p.ExactFrame == p.Frame && p.Rate.Equals(tl.FrameRate) && p.Playing == tl.Playing
                    && p.ToString() == "01:00:00:00", "Position agrees when stopped");
            }
            Check(tl.State.ClockSession == clock.SessionId && tl.State.Instance != 0, "ids");
            tl.Stop(); Check(tl.State.Revision == 1, "stop while stopped is a no-op");
            tl.Play(); Check(tl.Playing && tl.State.Revision == 2, "play");
            tl.Play(); Check(tl.State.Revision == 2, "play while playing is a no-op");
            await Task.Delay(200); Check(tl.CurrentFrame >= 108004 && tl.CurrentFrame <= 108030, "advances at 30 fps");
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

        await AsyncTest("timeline client follows host over loopback", async () =>
        {
            var clockHost = LiteClockSyncHost.Start(Loopback0);
            var host = TimelineHost.Start(clockHost, Loopback0, FrameRate.Fps30, 108000);
            var clockEndpoint = clockHost.LocalEndpoint;
            var timelineEndpoint = host.LocalEndpoint;
            var clockClient = LiteClockSyncClient.Connect(clockEndpoint, FastClock());
            var client = TimelineClient.Connect(clockClient, timelineEndpoint, Poll(50));
            LiteClockSyncClient? lateClock = null;
            TimelineClient? late = null;
            bool restarting = false, sawAcquiringAfterRestart = false;
            client.StateChanged += (_, s) => { if (restarting && s == TimelineSyncState.Acquiring) sawAcquiringAfterRestart = true; };
            try
            {
                await Until(() => client.TryRead(out _, out var st) && st.State == TimelineSyncState.Locked);
                Check(client.TryRead(out var pos, out var status) && pos.Frame == 108000 && !pos.Playing && pos.ToString() == "01:00:00:00", "stopped position");
                Check(status.ClockSessionId == clockHost.SessionId && status.Revision == 1, "status ids");
                host.Play();
                await Until(() => client.TryRead(out var p1, out _) && p1.Playing);
                for (int i = 0; i < 100; i++)
                {
                    long before = host.CurrentFrame; Check(client.TryRead(out var p2, out _), "readable"); long after = host.CurrentFrame;
                    Check(p2.Frame >= before - 1 && p2.Frame <= after + 1, $"frame {p2.Frame} outside [{before - 1}, {after + 1}]");
                    Check(Math.Floor(p2.ExactFrame) == p2.Frame && p2.ExactFrame >= p2.Frame && p2.ExactFrame < p2.Frame + 1, $"client ExactFrame {p2.ExactFrame} vs Frame {p2.Frame}");
                    var hp = host.Position;
                    Check(hp.Playing && Math.Floor(hp.ExactFrame) == hp.Frame && hp.ExactFrame < hp.Frame + 1, $"host ExactFrame {hp.ExactFrame} vs Frame {hp.Frame}");
                    await Task.Delay(5);
                }

                // 途中参加
                lateClock = LiteClockSyncClient.Connect(clockEndpoint, FastClock());
                late = TimelineClient.Connect(lateClock, timelineEndpoint, Poll(50));
                await Until(() => late.TryRead(out var p3, out var s3) && s3.State == TimelineSyncState.Locked && p3.Playing);
                {
                    long before = host.CurrentFrame; bool ok = late.TryRead(out var p4, out _); long after = host.CurrentFrame;
                    Check(ok && p4.Frame >= before - 1 && p4.Frame <= after + 1, "late joiner agrees");
                }

                // ホスト再起動: 両方を破棄し、同じエンドポイントで作り直す
                restarting = true;
                host.Dispose(); clockHost.Dispose();
                await Task.WhenAll(host.Completion, clockHost.Completion).WaitAsync(TimeSpan.FromSeconds(2));
                clockHost = LiteClockSyncHost.Start(clockEndpoint);
                host = TimelineHost.Start(clockHost, timelineEndpoint, FrameRate.Fps30, 0);
                var newClockHost = clockHost;
                await Until(() => client.TryRead(out var p5, out var s5) && s5.ClockSessionId == newClockHost.SessionId && p5.Frame < 30);
                Check(sawAcquiringAfterRestart, "client reported Acquiring between sessions");
            }
            finally { await CloseAll(late, lateClock, client, clockClient, host, clockHost); }
        });

        await AsyncTest("timeline client acceptance rules", async () =>
        {
            var clockHost = LiteClockSyncHost.Start(Loopback0);
            var fake = new FakeTimelineHost();
            var clockClient = LiteClockSyncClient.Connect(clockHost.LocalEndpoint, FastClock());
            var client = TimelineClient.Connect(clockClient, fake.Endpoint, Poll(40));
            TimelineChangedEventArgs? lastChange = null;
            int changes = 0;
            client.TimelineChanged += (_, e) => { lastChange = e; Interlocked.Increment(ref changes); };
            try
            {
                ulong session = clockHost.SessionId;
                fake.Reply(new TimelineState(session, 7, 5, false, FrameRate.Fps30, 100, 0));
                await Until(() => client.TryRead(out var a, out _) && a.Frame == 100);
                await Until(() => Volatile.Read(ref changes) == 1);
                Check(lastChange != null && lastChange.IsFirst && lastChange.FrameDelta == 0, "first state");
                fake.Reply(new TimelineState(session, 7, 4, false, FrameRate.Fps30, 200, 0)); await Task.Delay(150);
                Check(client.TryRead(out var b, out _) && b.Frame == 100, "older revision ignored");
                fake.Reply(new TimelineState(session, 7, 6, false, FrameRate.Fps30, 300, 0));
                await Until(() => client.TryRead(out var c, out _) && c.Frame == 300);
                await Until(() => Volatile.Read(ref changes) == 2);   // 位置の公開とイベントの間の競合を待つ
                Check(lastChange != null && lastChange.FrameDelta == 200 && !lastChange.IsFirst, "change event carries the jump");
                fake.Reply(new TimelineState(session, 8, 1, false, FrameRate.Fps25, 400, 0));
                await Until(() => client.TryRead(out var d, out _) && d.Frame == 400 && d.Rate.Equals(FrameRate.Fps25));
                await Until(() => Volatile.Read(ref changes) == 3);
                Check(lastChange != null && lastChange.IsFirst && lastChange.FrameDelta == 0
                    && lastChange.PreviousRate.Equals(FrameRate.Fps30) && lastChange.Rate.Equals(FrameRate.Fps25), "new instance is adopted as first");
                fake.Reply(new TimelineState(session + 1, 9, 99, false, FrameRate.Fps30, 500, 0)); await Task.Delay(150);
                Check(client.TryRead(out var e, out _) && e.Frame == 400, "state for another clock session ignored");
                Check(Volatile.Read(ref changes) == 3, "ignored states raise no event");
            }
            finally { await CloseAll(client, clockClient, fake, clockHost); }
        });

        await AsyncTest("timeline client freewheel, limit and recovery", async () =>
        {
            var clockHost = LiteClockSyncHost.Start(Loopback0);
            var fake = new FakeTimelineHost();
            var clockClient = LiteClockSyncClient.Connect(clockHost.LocalEndpoint, FastClock());
            var client = TimelineClient.Connect(clockClient, fake.Endpoint, new TimelineClientOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(40),
                FreewheelAfter = TimeSpan.FromMilliseconds(300),
                FreewheelLimit = TimeSpan.FromMilliseconds(900),
            });
            var states = new List<TimelineSyncState>();
            client.StateChanged += (_, s) => { lock (states) states.Add(s); };
            try
            {
                ulong session = clockHost.SessionId;
                fake.Reply(new TimelineState(session, 7, 1, true, FrameRate.Fps30, 0, 0));
                await Until(() => client.Status.State == TimelineSyncState.Locked);
                fake.StopReplying();
                await Until(() => client.Status.State == TimelineSyncState.Freewheel);
                Check(client.TryRead(out var f1, out _), "freewheel still readable"); await Task.Delay(100);
                Check(client.TryRead(out var f2, out var fs) && f2.Frame > f1.Frame && fs.SecondsSinceHost > 0.3, "freewheel advances");
                await Until(() => client.Status.State == TimelineSyncState.NoSignal);
                Check(!client.TryRead(out _, out var ns) && ns.State == TimelineSyncState.NoSignal, "no position after limit");
                fake.ResumeReplying();
                await Until(() => client.Status.State == TimelineSyncState.Locked);
                await Until(() => { lock (states) return states.Count > 0 && states[states.Count - 1] == TimelineSyncState.Locked; });
                lock (states) Check(states.Contains(TimelineSyncState.Freewheel) && states.Contains(TimelineSyncState.NoSignal), "StateChanged saw both");

                var invalid = new[]
                {
                    new TimelineClientOptions { FreewheelAfter = TimeSpan.FromMilliseconds(100) },   // PollInterval 250 ms 以下
                    new TimelineClientOptions { PollInterval = TimeSpan.FromMilliseconds(5) },
                    new TimelineClientOptions { PollInterval = TimeSpan.FromMinutes(2), FreewheelAfter = TimeSpan.FromMinutes(3) },
                    new TimelineClientOptions { FreewheelLimit = TimeSpan.FromSeconds(2) },          // FreewheelAfter 3 s 未満
                };
                foreach (var options in invalid)
                {
                    try { TimelineClient.Connect(clockClient, fake.Endpoint, options).Dispose(); throw new Exception("accepted invalid options"); }
                    catch (ArgumentOutOfRangeException) { }
                }
            }
            finally { await CloseAll(client, clockClient, fake, clockHost); }
        });

        await AsyncTest("timeline client survives clock disposal and throwing handlers", async () =>
        {
            var clockHost = LiteClockSyncHost.Start(Loopback0);
            var host = TimelineHost.Start(clockHost, Loopback0, FrameRate.Fps30);
            var clockClient = LiteClockSyncClient.Connect(clockHost.LocalEndpoint, FastClock());
            var client = TimelineClient.Connect(clockClient, host.LocalEndpoint, Poll(40));
            try
            {
                client.TimelineChanged += (_, __) => throw new InvalidOperationException("handler bug");
                client.StateChanged += (_, __) => throw new InvalidOperationException("handler bug");
                await Until(() => client.TryRead(out _, out _));
                host.Play(); await Until(() => client.TryRead(out var g, out _) && g.Playing);
                host.Stop(); await Until(() => client.TryRead(out var h, out _) && !h.Playing);
                Check(!client.Completion.IsCompleted, "throwing handlers did not stop the client");
                clockClient.Dispose(); await clockClient.Completion.WaitAsync(TimeSpan.FromSeconds(2));
                Check(!client.TryRead(out _, out var afterClock) && afterClock.State == TimelineSyncState.Acquiring, "no position without a clock, no throw");
                client.Dispose(); client.Dispose(); await client.Completion.WaitAsync(TimeSpan.FromSeconds(2));
                Check(!client.Completion.IsFaulted && client.Status.State == TimelineSyncState.Closed, "closed cleanly");
                Check(!client.TryRead(out _, out var closed) && closed.State == TimelineSyncState.Closed, "TryRead after dispose");
            }
            finally { await CloseAll(client, clockClient, host, clockHost); }
        });

        await AsyncTest("timeline push reaches clients before next poll", async () =>
        {
            var clockHost = LiteClockSyncHost.Start(Loopback0);
            var host = TimelineHost.Start(clockHost, Loopback0, FrameRate.Fps30);
            var clockClient = LiteClockSyncClient.Connect(clockHost.LocalEndpoint, FastClock());
            var client = TimelineClient.Connect(clockClient, host.LocalEndpoint, SlowPoll());
            try
            {
                await Until(() => client.Status.State == TimelineSyncState.Locked);
                await Until(() => host.ClientCount == 1);
                await Task.Delay(300);   // 問い合わせの直後を避ける
                var watch = System.Diagnostics.Stopwatch.StartNew();
                host.Play();
                await Until(() => client.TryRead(out var p, out _) && p.Playing, 1000);
                Check(watch.ElapsedMilliseconds < 500, $"play took {watch.ElapsedMilliseconds} ms with a 2 s poll");
                watch.Restart(); host.Stop();
                await Until(() => client.TryRead(out var p, out _) && !p.Playing, 1000);
                Check(watch.ElapsedMilliseconds < 500, "stop arrived by push");
            }
            finally { await CloseAll(client, clockClient, host, clockHost); }
        });

        await AsyncTest("timeline host forgets silent clients", async () =>
        {
            var clockHost = LiteClockSyncHost.Start(Loopback0);
            var host = TimelineHost.Start(clockHost, Loopback0, FrameRate.Fps30);
            var clockClient = LiteClockSyncClient.Connect(clockHost.LocalEndpoint, FastClock());
            var client = TimelineClient.Connect(clockClient, host.LocalEndpoint, SlowPoll());
            var raw = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var crowd = new List<UdpClient>();
            try
            {
                await Until(() => host.ClientCount == 1);
                var query = TimelinePacket.NewQuery(1).Encode();
                await raw.SendAsync(query, query.Length, host.LocalEndpoint);
                await Until(() => host.ClientCount == 2);
                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                host.Locate(123);
                int pushes = 0; raw.Client.ReceiveTimeout = 200;
                try { while (true) { var bytes = raw.Receive(ref from); if (TimelinePacket.TryDecode(bytes, out var pk) && pk.Sequence == 0 && pk.Body.AnchorFrame == 123) pushes++; } }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { }
                Check(pushes == 3, $"expected 3 pushes, got {pushes}");
                await Task.Delay(3300);
                Check(host.ClientCount == 1, "silent client forgotten after 3 s");
                host.Locate(456); raw.Client.ReceiveTimeout = 300;
                try { raw.Receive(ref from); throw new Exception("push sent to a forgotten client"); }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { }

                // 上限256件。超えた相手は覚えないが、応答は返す。
                for (int i = 0; i < 260; i++)
                {
                    var c = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); crowd.Add(c);
                    await c.SendAsync(query, query.Length, host.LocalEndpoint);
                }
                await Until(() => host.ClientCount == 256);
                var last = crowd[crowd.Count - 1]; last.Client.ReceiveTimeout = 500;
                Check(TimelinePacket.TryDecode(last.Receive(ref from), out var lr) && lr.Sequence == 1, "client over the limit still gets a reply");
                await Task.Delay(200);
                Check(host.ClientCount == 256, $"limit is 256, got {host.ClientCount}");
            }
            finally
            {
                raw.Dispose(); foreach (var c in crowd) c.Dispose();
                await CloseAll(client, clockClient, host, clockHost);
            }
        });

        return passed;
    }
}
