using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LiteClockSync;
using LiteClockSync.Timeline;

internal static class RedundancyTests
{
    static int passed;

    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static void Near(double actual, double expected, double tolerance, string message) => Check(Math.Abs(actual - expected) <= tolerance, $"{message}: expected {expected}, got {actual}");
    static void Test(string name, Action test) { test(); Console.WriteLine("PASS " + name); passed++; }
    static async Task AsyncTest(string name, Func<Task> test) { await test(); Console.WriteLine("PASS " + name); passed++; }
    static void Throws<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception(message);
    }
    static async Task Until(Func<bool> condition, int milliseconds = 5000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition()) { Check(watch.ElapsedMilliseconds < milliseconds, "wait timed out"); await Task.Delay(20); }
    }

    // probeTime 3秒、promoteAfter 1秒、minimumSamples 2。新しいセッションIDは常に session。
    static HostRedundancy New(bool secondary, ulong session) => new HostRedundancy(secondary, 3, 1, 2, () => session);

    // 往復1msの相手の応答を渡す。相手の時刻は、自分が受けた時点（local）で local + peerOffset。
    static void Reply(HostRedundancy r, double local, double peerOffset, ulong session, byte flags)
    {
        double peer = local - 0.0005 + peerOffset;
        r.OnPeerReply(session, flags, local - 0.001, peer, peer, local);
    }

    // 積まれたイベントをすべて取り出す。
    static List<(HostEventKind kind, HostRoleChangedEventArgs? role)> Drain(HostRedundancy r)
    {
        var events = new List<(HostEventKind, HostRoleChangedEventArgs?)>();
        while (r.TryDequeue(out var kind, out var role)) events.Add((kind, role));
        return events;
    }

    static bool IsRole(HostRoleChangedEventArgs? e, HostRole previous, HostRole current, ulong previousSession, ulong session, bool first = false)
        => e != null && e.Previous == previous && e.Current == current && e.PreviousSessionId == previousSession && e.SessionId == session && e.IsFirst == first;

    // セッションIDの系列で Following になるまで、相手（時刻 local + peerOffset）の応答を0.25秒と0.5秒に渡す。
    static HostRedundancy Following(bool secondary, double peerOffset, ulong session)
    {
        var r = New(secondary, 99);
        r.Start(0);
        Reply(r, 0.25, peerOffset, session, 0); r.Tick(0.25);
        Reply(r, 0.5, peerOffset, session, 0); r.Tick(0.5);
        Check(r.Ready && r.Role == HostRole.Following && r.Session == session, "setup: Following");
        return r;
    }

    // 応答なしで local + 3秒に、新しいセッションIDの Reference になる。
    static HostRedundancy Reference(bool secondary, ulong session, double start)
    {
        var r = New(secondary, session);
        r.Start(start);
        r.Tick(start + 3);
        Check(r.Ready && r.Role == HostRole.Reference && r.Session == session, "setup: Reference");
        Drain(r);
        return r;
    }

    // ループバックのテスト用の短い設定。
    static HostOptions FastHost(IPEndPoint? peer, bool secondary) => new HostOptions
    {
        Peer = peer, Secondary = secondary,
        ProbeTime = TimeSpan.FromMilliseconds(300), PromoteAfter = TimeSpan.FromMilliseconds(300), PollInterval = TimeSpan.FromMilliseconds(40),
    };

    // 要求を1つ送り、応答の48バイトを返す。1秒で応答がなければ null。
    static byte[]? RawReply(IPEndPoint endpoint)
    {
        using var udp = new UdpClient(endpoint.AddressFamily);
        udp.Connect(endpoint);
        udp.Client.ReceiveTimeout = 1000;
        var request = new Packet(1, 1, 0, 1).Encode();
        udp.Send(request, request.Length);
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 1000)
        {
            try
            {
                var remote = new IPEndPoint(IPAddress.Any, 0);
                var bytes = udp.Receive(ref remote);
                if (bytes.Length == Packet.Size) return bytes;
            }
            catch (SocketException) { return null; }
        }
        return null;
    }

    static ulong ReplySession(byte[] reply)
    {
        Check(Packet.TryDecode(reply, out var p) && p.Type == 2, "valid reply");
        return p.Session;
    }

    // ループバックの空きポートを確保して閉じる。
    static IPEndPoint[] FreeEndpoints(int count)
    {
        var sockets = Enumerable.Range(0, count).Select(_ => new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))).ToArray();
        var endpoints = sockets.Select(s => (IPEndPoint)s.Client.LocalEndPoint!).ToArray();
        foreach (var s in sockets) s.Dispose();
        return endpoints;
    }

    static async Task Within(Task task, int milliseconds, string message)
    {
        Check(await Task.WhenAny(task, Task.Delay(milliseconds)) == task, message);
        await task;
    }

    static Task WaitReady(LiteClockSyncHost host, int milliseconds = 3000) => Within(host.WaitForReadyAsync(), milliseconds, "WaitForReadyAsync timed out");

    // 候補を切り替えるクライアントのループバック用の短い設定。
    static ClientOptions FastFailover() => new ClientOptions
    {
        PollInterval = TimeSpan.FromMilliseconds(40), ResponseTimeout = TimeSpan.FromMilliseconds(150), MinimumSamples = 2,
        FailoverAfter = TimeSpan.FromMilliseconds(300), StandbyPollInterval = TimeSpan.FromMilliseconds(100),
    };

    static Task WaitSync(LiteClockSyncClient client, int milliseconds = 3000) => Within(client.WaitForSyncAsync(), milliseconds, "WaitForSyncAsync timed out");

    static async Task Close(LiteClockSyncClient client)
    {
        client.Dispose();
        await Within(client.Completion, 2000, "client Completion after Dispose");
    }

    // 停止中・30fpsのタイムラインの状態。
    static TimelineState S(ulong session, ulong instance, ulong revision, long frame) =>
        new TimelineState(session, instance, revision, false, FrameRate.Fps30, frame, 0);

    static bool SameContent(TimelineState a, TimelineState b) => a.Playing == b.Playing && a.Rate.Equals(b.Rate) &&
        a.AnchorFrame == b.AnchorFrame && a.AnchorHostNanoseconds == b.AnchorHostNanoseconds;

    // セッション7の Following で、インスタンス3・改訂番号6・フレーム300の状態を写している個体。
    static TimelineRedundancy Mirroring(ulong newInstance = 42)
    {
        var r = new TimelineRedundancy(FrameRate.Fps30, 0, () => newInstance);
        r.OnClock(true, HostRole.Following, 7, 10);
        r.OnPeerState(S(7, 3, 5, 100), true);
        r.OnPeerState(S(7, 3, 6, 300), true);
        Check(r.HasState && !r.IsWritable && r.State.Revision == 6, "setup: mirroring");
        return r;
    }

    static ClientOptions FastClock() => new ClientOptions
    { PollInterval = TimeSpan.FromMilliseconds(40), ResponseTimeout = TimeSpan.FromMilliseconds(150), MinimumSamples = 2 };

    // 即時通知の試験用。問い合わせは2秒ごとなので、それより速く届いたものは通知による。
    static TimelineClientOptions SlowPoll() => new TimelineClientOptions
    { PollInterval = TimeSpan.FromSeconds(2), FreewheelAfter = TimeSpan.FromSeconds(10) };

    // タイムラインの問い合わせを送り、Sequence が sequence の状態パケットを待つ。来なければ null。
    static TimelinePacket? TimelineReply(UdpClient udp, IPEndPoint host, ulong sequence, int milliseconds)
    {
        var query = TimelinePacket.NewQuery(sequence).Encode();
        udp.Send(query, query.Length, host);
        return ReceiveState(udp, p => p.Sequence == sequence, milliseconds);
    }

    // 条件に合う状態パケットを待つ。来なければ null。
    static TimelinePacket? ReceiveState(UdpClient udp, Func<TimelinePacket, bool> match, int milliseconds)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            int left = milliseconds - (int)watch.ElapsedMilliseconds;
            if (left <= 0) return null;
            udp.Client.ReceiveTimeout = left;
            try
            {
                var remote = new IPEndPoint(IPAddress.Any, 0);
                var bytes = udp.Receive(ref remote);
                if (TimelinePacket.TryDecode(bytes, out var p) && p.Type == TimelinePacket.State && match(p)) return p;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { return null; }
            catch (SocketException) { }
        }
    }

    static TimelineClientOptions Poll(int milliseconds) => new TimelineClientOptions { PollInterval = TimeSpan.FromMilliseconds(milliseconds) };

    // 主と予備のClockとTimeline、候補2つのClockとTimelineのクライアント。
    // Ports は 0: 主のClock、1: 予備のClock、2: 主のTimeline、3: 予備のTimeline。
    sealed class TimelinePair : IDisposable
    {
        public IPEndPoint[] Ports = FreeEndpoints(4);
        public LiteClockSyncHost? PrimaryClock, StandbyClock;
        public TimelineHost? PrimaryTimeline, StandbyTimeline;
        public LiteClockSyncClient? ClockClient;
        public TimelineClient? Client;

        public void Dispose()
        {
            Client?.Dispose(); ClockClient?.Dispose();
            StandbyTimeline?.Dispose(); PrimaryTimeline?.Dispose();
            StandbyClock?.Dispose(); PrimaryClock?.Dispose();
        }
    }

    static async Task<TimelinePair> Pair()
    {
        var pair = new TimelinePair();
        var ports = pair.Ports;
        try
        {
            pair.PrimaryClock = LiteClockSyncHost.Start(ports[0], FastHost(ports[1], false));
            await WaitReady(pair.PrimaryClock);
            pair.PrimaryTimeline = TimelineHost.Start(pair.PrimaryClock, ports[2], ports[3], FrameRate.Fps30);
            pair.StandbyClock = LiteClockSyncHost.Start(ports[1], FastHost(ports[0], true));
            await WaitReady(pair.StandbyClock);
            pair.StandbyTimeline = TimelineHost.Start(pair.StandbyClock, ports[3], ports[2], FrameRate.Fps30);
            pair.ClockClient = LiteClockSyncClient.Connect(new[] { ports[0], ports[1] }, FastFailover());
            pair.Client = TimelineClient.Connect(pair.ClockClient, new[] { ports[2], ports[3] }, Poll(40));
            return pair;
        }
        catch { pair.Dispose(); throw; }
    }

    public static async Task<int> RunAsync()
    {
        passed = 0;

        Test("LCSP flags: responses carry role bits, requests and unknown bits are rejected", () =>
        {
            // flags 0 の応答は既存のバイト列と同じ
            Check(Convert.ToHexString(new Packet(2, 0x0102030405060708, 9, 10, 11, 12).Encode()) ==
                "4C4353500102000001020304050607080000000000000009000000000000000A000000000000000B000000000000000C", "unchanged bytes");
            foreach (byte f in new byte[] { 1, 2, 3 })
            {
                var b = new Packet(2, 1, 9, 10, 11, 12, f).Encode();
                Check(b[6] == f && b[7] == 0, "flags byte");
                Check(Packet.TryDecode(b, out var p) && p.Flags == f, "decode flags");
            }
            var bad = new Packet(2, 1, 9, 10, 11, 12).Encode(); bad[6] = 4; Check(!Packet.TryDecode(bad, out _), "unknown bit");
            bad[6] = 0; bad[7] = 1; Check(!Packet.TryDecode(bad, out _), "byte 7");
            var request = new Packet(1, 1, 0, 10).Encode(); request[6] = 1; Check(!Packet.TryDecode(request, out _), "request flags");
        });

        Test("clock model: seed and window drop keep the reading continuous", () =>
        {
            var m = new ClockModel(2);
            m.Seed(7, 10, 500);
            Check(m.Ready && m.Session == 7 && m.Count == 0, "seeded state");
            Near(m.Read(10), 500, 1e-9, "seed reading");
            Near(m.Read(11), 501, 1e-9, "seed rate");
            double previousLocal = 11, previous = m.Read(11);
            for (int i = 1; i <= 240; i++)
            {
                double local = 11 + i * 0.25;
                // 相手の時刻は、自分の読み（local + 490）より0.3秒進んでいる。
                double peer = local - 0.0005 + 490.3;
                Check(m.Add(7, local - 0.001, peer, peer, local), "sample rejected");
                if (i == 120)
                {
                    double before = m.Read(local);
                    m.DropWindow();
                    Check(m.Ready && m.Session == 7 && m.Count == 0, "window dropped, clock kept");
                    Near(m.Read(local), before, 1e-9, "no step at DropWindow");
                }
                double now = m.Read(local);
                Check(now >= previous, $"went backward at {local}");
                Check((now - previous) / (local - previousLocal) <= 1.0101, $"rate {(now - previous) / (local - previousLocal)} at {local}");
                previous = now; previousLocal = local;
            }
            Check(previous - (previousLocal + 490) > 0.25, $"steered toward the peer: {previous - (previousLocal + 490)}");
        });

        Test("host role: follows a Reference peer and inherits its session", () =>
        {
            foreach (var secondary in new[] { false, true })
            {
                var r = New(secondary, 99);
                r.Start(0);
                Check(!r.Ready && !r.Serving && r.Session == 0 && r.Role == HostRole.Following, "before any reply");
                Throws<InvalidOperationException>(() => r.Read(0), "Read before Ready");
                Reply(r, 0.25, 50, 7, 0); r.Tick(0.25);
                Reply(r, 0.5, 50, 7, 0); r.Tick(0.5);
                Check(r.Ready && r.Role == HostRole.Following && r.Session == 7 && r.Serving, "Following session 7");
                Check(r.Flags == (secondary ? 0x03 : 0x01), $"flags {r.Flags}");
                Near(r.Read(0.5), 50.5, 1e-6, "peer time");
                var events = Drain(r);
                Check(events.Count == 1 && events[0].kind == HostEventKind.RoleChanged &&
                    IsRole(events[0].role, HostRole.Following, HostRole.Following, 0, 7, first: true), "one first RoleChanged");
            }
        });

        Test("host role: becomes Reference alone after ProbeTime, and waits longer for a Following peer", () =>
        {
            foreach (var secondary in new[] { false, true })
            {
                var r = New(secondary, 5);
                r.Start(0);
                for (int i = 1; i <= 11; i++) r.Tick(i * 0.25);
                r.Tick(2.9);
                Check(!r.Ready && !r.Serving, "undecided at 2.9 s");
                r.Tick(3.0);
                Check(r.Ready && r.Serving && r.Role == HostRole.Reference && r.Session != 0 && r.Session == 5, "Reference at 3.0 s");
                Check(r.Flags == (secondary ? 0x02 : 0x00), $"flags {r.Flags}");
                Near(r.Read(3.0), 3.0, 1e-9, "own time");
                var events = Drain(r);
                Check(events.Count == 1 && IsRole(events[0].role, HostRole.Following, HostRole.Reference, 0, 5, first: true), "one first RoleChanged");
            }

            var w = New(false, 5);
            w.Start(0);
            for (int i = 1; i <= 19; i++) { Reply(w, i * 0.25, 10, 7, Packet.FlagFollowing); w.Tick(i * 0.25); }
            w.Tick(4.9);
            Check(!w.Ready, "still waiting at 4.9 s for a Following peer");
            w.Tick(5.0);
            Check(w.Ready && w.Role == HostRole.Reference && w.Session == 5, "Reference at 5.0 s");
        });

        Test("host role: promotes after PromoteAfter without a valid reply and keeps session and time", () =>
        {
            var r = Following(false, 50, 7);
            Drain(r);
            // 最後の有効な応答は0.5秒。そのあとは有効でない応答だけを渡し、10msごとに読む。
            double previous = r.Read(0.5);
            for (int ms = 510; ms <= 2500; ms += 10)
            {
                double local = ms / 1000.0;
                if (ms % 250 == 0 && ms < 1500) { Reply(r, local, 50, 7, Packet.FlagFollowing); Reply(r, local, 50, 8, 0); }
                r.Tick(local);
                if (ms == 1400) Check(r.Role == HostRole.Following, "Following 0.9 s after the last valid reply");
                if (ms == 1500) Check(r.Role == HostRole.Reference && r.Session == 7 && r.Serving, "Reference 1.0 s after the last valid reply");
                double now = r.Read(local);
                Check(now - previous >= 0.009 && now - previous <= 0.011, $"step {now - previous} at {local}");
                previous = now;
            }
            var events = Drain(r);
            Check(events.Count == 1 && IsRole(events[0].role, HostRole.Following, HostRole.Reference, 7, 7), "one RoleChanged");
        });

        Test("host role: sessions differ by a second or more, the younger series yields", () =>
        {
            // 自分はセッション5・時刻100。相手はセッション7・時刻500。
            var r = Reference(false, 5, 97);
            Near(r.Read(100), 100, 1e-9, "own time");
            Reply(r, 100.25, 400, 7, 0); r.Tick(100.25);
            Check(r.Role == HostRole.Following && !r.Serving && r.Session == 5, "yields and stops serving");
            Near(r.Read(100.25), 100.25, 1e-9, "old series continues while reacquiring");
            Reply(r, 100.5, 400, 7, 0); r.Tick(100.5);
            Check(r.Role == HostRole.Following && r.Serving && r.Session == 7, "reacquired session 7");
            Near(r.Read(100.5), 500.5, 0.001, "peer time");
            var events = Drain(r);
            Check(events.Count == 2 && IsRole(events[0].role, HostRole.Reference, HostRole.Following, 5, 5) &&
                IsRole(events[1].role, HostRole.Following, HostRole.Following, 5, 7), "RoleChanged for the role and for the session");

            // 自分が時刻500、相手が時刻100なら何も変わらない。
            var o = Reference(false, 5, 497);
            for (int i = 1; i <= 8; i++) { Reply(o, 500 + i * 0.25, -400, 7, 0); o.Tick(500 + i * 0.25); }
            Check(o.Role == HostRole.Reference && o.Serving && o.Session == 5, "older series keeps Reference");
            Check(Drain(o).Count == 0, "no events");

            // 再取得の途中で応答が1秒止まると、元のセッションIDの Reference に戻る。
            var s = Reference(false, 5, 97);
            Reply(s, 100.25, 400, 7, 0); s.Tick(100.25);
            s.Tick(101.2);
            Check(s.Role == HostRole.Following && !s.Serving, "still reacquiring after 0.95 s");
            s.Tick(101.25);
            Check(s.Role == HostRole.Reference && s.Serving && s.Session == 5, "back to Reference session 5");
            Near(s.Read(101.25), 101.25, 1e-9, "original series");
            events = Drain(s);
            Check(events.Count == 2 && IsRole(events[1].role, HostRole.Following, HostRole.Reference, 5, 5), "RoleChanged back to Reference");
        });

        Test("host role: same session, the secondary yields without stepping time", () =>
        {
            var r = Following(true, 50, 7);
            r.Tick(1.5);
            Check(r.Role == HostRole.Reference && r.Session == 7, "secondary promoted");
            Drain(r);
            // 相手は0.2秒進んでいる。
            Reply(r, 2.0, 50.2, 7, 0); r.Tick(2.0);
            Check(r.Role == HostRole.Following && r.Serving && r.Session == 7, "yields at once and keeps serving");
            var events = Drain(r);
            Check(events.Count == 1 && IsRole(events[0].role, HostRole.Reference, HostRole.Following, 7, 7), "one RoleChanged");
            double previousLocal = 2.0, previous = r.Read(2.0);
            double? convergedAt = null;
            for (int i = 1; i <= 160; i++)
            {
                double local = 2.0 + i * 0.25;
                Reply(r, local, 50.2, 7, 0); r.Tick(local);
                Check(r.Role == HostRole.Following && r.Serving && r.Session == 7, "stays Following");
                double now = r.Read(local);
                Check(now >= previous, $"went backward at {local}");
                Check((now - previous) / (local - previousLocal) <= 1.0101, $"rate {(now - previous) / (local - previousLocal)} at {local}");
                if (convergedAt == null && Math.Abs(now - (local + 50.2)) < 0.001) convergedAt = local;
                previous = now; previousLocal = local;
            }
            // 既存の位相補正は、残りが0.05秒になるまで1%で寄せ（15秒）、そのあとは測定のたびに残りの1/5を毎秒の速さにするので
            // 時定数5秒で縮む（1msまで約20秒）。0.2秒の差が1ms未満になるまで約35秒かかる。
            Check(convergedAt != null && convergedAt.Value - 2.0 <= 40, $"converged {convergedAt - 2.0} s after yielding");
            Console.WriteLine($"  same-session yield: 0.2 s gap closed to < 1 ms in {convergedAt - 2.0} s");

            // 「副」でない側は、「副」の相手の同じセッションの応答を受けても Reference のまま。
            var p = Reference(false, 7, 0);
            Reply(p, 3.25, 0.2, 7, Packet.FlagSecondary); p.Tick(3.25);
            Check(p.Role == HostRole.Reference && p.Serving && p.Session == 7, "primary keeps Reference");
            Check(Drain(p).Count == 0, "no events on the primary");

            // セッションが違い、差が1秒未満でも「副」が譲る。
            var d = Reference(true, 5, 0);
            Reply(d, 3.25, 0.5, 7, 0); d.Tick(3.25);
            Check(d.Role == HostRole.Following && !d.Serving && d.Session == 5, "secondary yields to another session");
            Reply(d, 3.5, 0.5, 7, 0); d.Tick(3.5);
            Check(d.Role == HostRole.Following && d.Serving && d.Session == 7, "secondary reacquired");
        });

        Test("host role: equal Secondary settings raise PeerConflict once and do not yield", () =>
        {
            foreach (var secondary in new[] { false, true })
            {
                var r = Reference(secondary, 7, 0);
                byte flags = secondary ? Packet.FlagSecondary : (byte)0;
                int conflicts = 0;
                for (int i = 1; i <= 20; i++)
                {
                    Reply(r, 3 + i * 0.25, 0.1, 7, flags); r.Tick(3 + i * 0.25);
                    foreach (var e in Drain(r))
                    {
                        Check(e.kind == HostEventKind.PeerConflict, "no RoleChanged");
                        conflicts++;
                    }
                }
                Check(conflicts == 1, $"{conflicts} PeerConflict events");
                Check(r.Role == HostRole.Reference && r.Serving && r.Session == 7, "keeps Reference");
            }
        });

        Test("host role: rejected replies while reacquiring do not delay the fallback to Reference", () =>
        {
            // 自分はセッション5・時刻100。相手（セッション7・時刻500）へ移り始める。
            var r = Reference(false, 5, 97);
            Reply(r, 100.25, 400, 7, 0); r.Tick(100.25);
            Check(r.Role == HostRole.Following && !r.Serving, "reacquiring");
            // そのあとの移り先の応答は、往復0.3秒で測定として捨てられる。
            for (int i = 2; i <= 4; i++)
            {
                double local = 100 + i * 0.25;
                double peer = local - 0.15 + 400;
                r.OnPeerReply(7, 0, local - 0.3, peer, peer, local);
                r.Tick(local);
            }
            r.Tick(101.2);
            Check(r.Role == HostRole.Following && !r.Serving, "still reacquiring 0.95 s after the last accepted reply");
            r.Tick(101.25);
            Check(r.Role == HostRole.Reference && r.Serving && r.Session == 5, "back to Reference session 5");
            Near(r.Read(101.25), 101.25, 1e-9, "original series");
        });

        await AsyncTest("host without a peer answers exactly as before", async () =>
        {
            var any = new IPEndPoint(IPAddress.Loopback, 0);
            foreach (var start in new Func<LiteClockSyncHost>[] { () => LiteClockSyncHost.Start(any), () => LiteClockSyncHost.Start(any, new HostOptions()) })
            {
                using var host = start();
                Check(host.IsReady && host.Role == HostRole.Reference && host.Peer == null && !host.Secondary, "ready Reference");
                Check(host.TryRead(out var seconds, out var session, out var role) && session == host.SessionId && role == HostRole.Reference && seconds >= 0, "TryRead");
                await Within(host.WaitForReadyAsync(), 100, "already ready");
                var reply = RawReply(host.LocalEndpoint);
                Check(reply != null && reply[6] == 0 && reply[7] == 0, "flags 0");
                Check(ReplySession(reply!) == host.SessionId, "session");
            }
            Throws<ArgumentException>(() => LiteClockSyncHost.Start(any, new HostOptions { Secondary = true }), "Secondary without a Peer");
        });

        await AsyncTest("host with an absent peer becomes Reference after ProbeTime and keeps polling", async () =>
        {
            var peer = FreeEndpoints(1)[0];
            // RawReply は1秒で諦める。遅い実行環境でも要求が準備の前に処理されるよう、ProbeTime をそれより長くする。
            var options = FastHost(peer, false);
            options.ProbeTime = TimeSpan.FromMilliseconds(1500);
            using var host = LiteClockSyncHost.Start(new IPEndPoint(IPAddress.Loopback, 0), options);
            Check(!host.IsReady && host.SessionId == 0 && host.Role == HostRole.Following, "not ready at start");
            Throws<InvalidOperationException>(() => _ = host.Now, "Now before ready");
            Check(!host.TryRead(out _, out _, out _), "TryRead before ready");
            Check(RawReply(host.LocalEndpoint) == null, "no reply before ready");
            await WaitReady(host, 2000);
            Check(host.Role == HostRole.Reference && host.SessionId != 0, "Reference");
            var reply = RawReply(host.LocalEndpoint);
            Check(reply != null && reply[6] == 0 && ReplySession(reply) == host.SessionId, "Reference reply with flags 0");
            await Task.Delay(1000);
            Check(!host.Completion.IsCompleted, "still running");
        });

        // 次の2項目で共有する主と予備。
        var ports = FreeEndpoints(2);
        LiteClockSyncHost? primary = null, standby = null;
        try
        {
            await AsyncTest("standby follows the primary with the same session and the Following flag", async () =>
            {
                primary = LiteClockSyncHost.Start(ports[0], FastHost(ports[1], false));
                await WaitReady(primary);
                standby = LiteClockSyncHost.Start(ports[1], FastHost(ports[0], true));
                await WaitReady(standby);
                Check(primary.Role == HostRole.Reference && standby.Role == HostRole.Following, "roles");
                Check(standby.SessionId == primary.SessionId && standby.SessionId != 0, "same session");
                var s = RawReply(standby.LocalEndpoint);
                var p = RawReply(primary.LocalEndpoint);
                Check(s != null && s[6] == 0x03 && ReplySession(s) == primary.SessionId, "standby flags 0x03");
                Check(p != null && p[6] == 0x00, "primary flags 0x00");
                // スケジューリングの遅れを避けるため数回まで測り直す。
                double gap = double.PositiveInfinity;
                for (int i = 0; i < 5 && gap >= 0.02; i++) gap = Math.Abs(standby.Now - primary.Now);
                Check(gap < 0.02, $"standby is {gap} s from the primary");
            });

            await AsyncTest("standby promotes when the primary stops, and the restarted primary follows it", async () =>
            {
                Check(primary != null && standby != null, "setup");
                ulong session = standby!.SessionId;
                var changes = new ConcurrentQueue<HostRoleChangedEventArgs>();
                standby.RoleChanged += (_, e) => changes.Enqueue(e);
                int reading = 1;
                string? backward = null;
                var reader = Task.Run(() =>
                {
                    double previous = standby.Now;
                    while (Volatile.Read(ref reading) == 1)
                    {
                        Thread.Sleep(10);
                        double now = standby.Now;
                        if (now < previous) backward ??= $"went backward by {previous - now} s";
                        previous = now;
                    }
                });
                await Task.Delay(100);
                primary!.Dispose();
                await Until(() => standby.Role == HostRole.Reference, 2000);
                await Task.Delay(200);
                Volatile.Write(ref reading, 0);
                await reader;
                Check(backward == null, backward ?? "");
                Check(standby.SessionId == session, "session kept");
                var list = changes.ToArray();
                Check(list.Length == 1 && list[0].Previous == HostRole.Following && list[0].Current == HostRole.Reference &&
                    list[0].SessionId == session && list[0].PreviousSessionId == session, $"{list.Length} RoleChanged events");

                primary = LiteClockSyncHost.Start(ports[0], FastHost(ports[1], false));
                await WaitReady(primary);
                Check(primary.Role == HostRole.Following && primary.SessionId == session, "restarted primary follows");
                await Task.Delay(500);
                Check(primary.Role == HostRole.Following && standby.Role == HostRole.Reference, "roles kept");
            });
        }
        finally { primary?.Dispose(); standby?.Dispose(); }

        await AsyncTest("two hosts started together settle on one Reference and one session", async () =>
        {
            var pair = FreeEndpoints(2);
            using var a = LiteClockSyncHost.Start(pair[0], FastHost(pair[1], false));
            using var b = LiteClockSyncHost.Start(pair[1], FastHost(pair[0], true));
            await Until(() => a.TryRead(out _, out var sa, out var ra) && b.TryRead(out _, out var sb, out var rb) &&
                ra != rb && sa == sb, 5000);
            Check(a.Role == HostRole.Reference && b.Role == HostRole.Following, "the host that is not Secondary is Reference");
        });

        await AsyncTest("host survives a throwing RoleChanged handler and Dispose from inside a handler", async () =>
        {
            var pair = FreeEndpoints(2);
            using (var p = LiteClockSyncHost.Start(pair[0], FastHost(pair[1], false)))
            {
                await WaitReady(p);
                using var s = LiteClockSyncHost.Start(pair[1], FastHost(pair[0], true));
                int calls = 0;
                s.RoleChanged += (_, e) => { Interlocked.Increment(ref calls); throw new InvalidOperationException("handler"); };
                await WaitReady(s);
                Check(s.Role == HostRole.Following, "standby Following");
                p.Dispose();
                await Until(() => s.Role == HostRole.Reference, 2000);
                await Until(() => Volatile.Read(ref calls) == 2, 1000);
                Check(RawReply(s.LocalEndpoint) != null, "still answering");
                Check(!s.Completion.IsCompleted, "still running");
            }

            using var alone = LiteClockSyncHost.Start(new IPEndPoint(IPAddress.Loopback, 0), FastHost(FreeEndpoints(1)[0], false));
            alone.RoleChanged += (sender, _) => ((LiteClockSyncHost)sender!).Dispose();
            await Within(alone.Completion, 2000, "Completion after Dispose in a handler");
        });

        Test("host selector: fails over to a responding candidate and never returns on its own", () =>
        {
            var ep0 = new IPEndPoint(IPAddress.Loopback, 1); var ep1 = new IPEndPoint(IPAddress.Loopback, 2);
            var s = new HostSelector(2, 1, 1);
            s.Start(0);
            var before = s.Status(1, ep1, 0);
            Check(before.EndPoint == ep1 && !before.IsCurrent && !before.Responding && before.SessionId == 0 &&
                double.IsPositiveInfinity(before.SecondsSinceReply), "status before any reply");
            int previous;
            for (int i = 1; i <= 8; i++)
            {
                double t = i * 0.25;
                s.OnReply(0, t, 7, 0); s.OnReply(1, t, 7, Packet.FlagFollowing | Packet.FlagSecondary);
                Check(!s.Tick(t, 7, out _) && s.Current == 0, $"stays on 0 while it answers ({t})");
            }
            var st0 = s.Status(0, ep0, 2.0); var st1 = s.Status(1, ep1, 2.1);
            Check(st0.IsCurrent && st0.Responding && st0.Role == HostRole.Reference && !st0.Secondary && st0.SessionId == 7, "status of 0");
            Check(!st1.IsCurrent && st1.Responding && st1.Role == HostRole.Following && st1.Secondary && st1.SessionId == 7, "status of 1");
            Near(st1.SecondsSinceReply, 0.1, 1e-9, "seconds since reply");
            // 0番の最後の応答は2.0秒。1番は応答を続ける。
            Check(!s.CurrentOverdue(2.4) && s.CurrentOverdue(2.51), "overdue after half of failoverAfter");
            s.OnReply(1, 2.5, 7, Packet.FlagFollowing);
            s.OnReply(1, 2.75, 7, Packet.FlagFollowing);
            Check(!s.Tick(2.9, 7, out _) && s.Current == 0, "0.9 s after the last reply");
            Check(s.Tick(3.01, 7, out previous) && s.Current == 1 && previous == 0, "moves after 1.0 s");
            Check(s.Status(1, ep1, 3.01).IsCurrent && !s.Status(0, ep0, 3.01).IsCurrent, "IsCurrent moved");
            for (int i = 1; i <= 20; i++)
            {
                double t = 3 + i * 0.25;
                s.OnReply(0, t, 7, 0); s.OnReply(1, t, 7, 0);
                Check(!s.Tick(t, 7, out _) && s.Current == 1, $"does not return to 0 ({t})");
            }

            // 1番が一度も応答しなければ、何秒たっても動かない。
            var n = new HostSelector(2, 1, 1);
            n.Start(0); n.OnReply(0, 0.5, 7, 0);
            Check(!n.Tick(100, 7, out _) && n.Current == 0, "no responding candidate");
            // 1番の応答が古すぎても動かない。
            var o = new HostSelector(2, 1, 1);
            o.Start(0); o.OnReply(0, 0.5, 7, 0); o.OnReply(1, 0.5, 7, 0);
            Check(!o.Tick(3.6, 7, out _) && o.Current == 0, "stale candidate");
            Check(!o.Tick(1000, 7, out _) && o.Current == 0, "still no responding candidate");
            // 1番の応答が failoverAfter の半分より古ければ、表示の上で応答していても移らない。
            var h = new HostSelector(2, 1, 1);
            h.Start(0); h.OnReply(0, 1.0, 7, 0); h.OnReply(1, 1.4, 7, 0);
            Check(h.Status(1, ep1, 2.01).Responding, "displayed as responding");
            Check(!h.Tick(2.01, 7, out _) && h.Current == 0, "too old to fail over to");

            // 両方が時刻2まで応答し、そのあと何も応答しなければ、10秒の間どこへも動かない。
            var all = new HostSelector(2, 1, 1);
            all.Start(0);
            for (int i = 1; i <= 8; i++) { all.OnReply(0, i * 0.25, 7, 0); all.OnReply(1, i * 0.25, 7, 0); }
            for (int ms = 2010; ms <= 12000; ms += 10)
                Check(!all.Tick(ms / 1000.0, 7, out _) && all.Current == 0, $"moved at {ms / 1000.0} s after every host stopped");
        });

        Test("host selector: prefers a candidate on the same session", () =>
        {
            var s = new HostSelector(3, 1, 1);
            s.Start(0);
            s.OnReply(0, 0.5, 7, 0);
            s.OnReply(1, 1.4, 8, 0); s.OnReply(2, 1.4, 7, Packet.FlagFollowing);
            Check(s.Tick(1.6, 7, out var previous) && s.Current == 2 && previous == 0, "moves to 2, the same session");

            var t = new HostSelector(3, 1, 1);
            t.Start(0);
            t.OnReply(0, 0.5, 7, 0);
            t.OnReply(1, 1.4, 8, 0);
            Check(t.Tick(1.6, 7, out previous) && t.Current == 1 && previous == 0, "moves to 1 when 2 is silent");
        });

        Test("host selector: starts at the first candidate and moves on if it never answers", () =>
        {
            var s = new HostSelector(2, 1, 1);
            s.Start(0);
            Check(s.Current == 0, "starts at 0");
            s.OnReply(1, 0.5, 7, 0); s.OnReply(1, 0.9, 7, 0);
            Check(!s.Tick(0.9, 0, out _) && s.Current == 0, "waits FailoverAfter from Start");
            Check(s.Tick(1.01, 0, out var previous) && s.Current == 1 && previous == 0, "moves to 1");
        });

        await AsyncTest("client moves to the standby with the same session and no step in time", async () =>
        {
            var pair = FreeEndpoints(2);
            LiteClockSyncHost? p = LiteClockSyncHost.Start(pair[0], FastHost(pair[1], false));
            LiteClockSyncHost? s = null;
            LiteClockSyncClient? client = null;
            try
            {
                await WaitReady(p);
                s = LiteClockSyncHost.Start(pair[1], FastHost(pair[0], true));
                await WaitReady(s);
                client = LiteClockSyncClient.Connect(new[] { pair[0], pair[1] }, FastFailover());
                await WaitSync(client);
                await Until(() => client.Hosts[1].Responding && client.Hosts[1].Role == HostRole.Following, 2000);
                Check(client.Hosts[0].IsCurrent && client.CurrentHostIndex == 0 && client.CurrentHost.Equals(pair[0]), "current is the primary");
                ulong session = client.Clock.Status.SessionId;
                Check(session == p.SessionId && session == s.SessionId, "session");

                var changes = new ConcurrentQueue<CurrentHostChangedEventArgs>();
                client.CurrentHostChanged += (_, e) => changes.Enqueue(e);
                var c = client;
                int reading = 1;
                var points = new List<(double clock, double watch)>();
                string? notSynchronized = null;
                var reader = Task.Run(() =>
                {
                    var watch = Stopwatch.StartNew();
                    while (Volatile.Read(ref reading) == 1)
                    {
                        // 読みの前後の Stopwatch が1ms以上離れたら（スレッドが止められたら）その点は捨てる。
                        double a = watch.Elapsed.TotalSeconds;
                        double now = c.Clock.Now;
                        double b = watch.Elapsed.TotalSeconds;
                        if (b - a < 0.001) points.Add((now, (a + b) / 2));
                        var state = c.Clock.Status.State;
                        if (state != SyncState.Synchronized) notSynchronized ??= $"{state} at {b}";
                        Thread.Sleep(5);
                    }
                });
                await Task.Delay(100);
                p.Dispose();
                await Until(() => c.CurrentHostIndex == 1, 3000);
                await Task.Delay(1000);
                Volatile.Write(ref reading, 0);
                await reader;

                Check(notSynchronized == null, notSynchronized ?? "");
                var list = changes.ToArray();
                Check(list.Length == 1 && list[0].SameSession && list[0].Previous.Equals(pair[0]) && list[0].Current.Equals(pair[1]),
                    $"{list.Length} CurrentHostChanged events");
                Check(client.CurrentHostIndex == 1 && client.CurrentHost.Equals(pair[1]) && client.Hosts[1].IsCurrent, "current is the standby");
                Check(client.Clock.Status.SessionId == session, "session kept");
                Check(points.Count > 50, $"{points.Count} points");
                double worst = 0;
                for (int i = 1; i < points.Count; i++)
                {
                    double dc = points[i].clock - points[i - 1].clock, dw = points[i].watch - points[i - 1].watch;
                    Check(dc >= 0, $"went backward by {-dc} s");
                    worst = Math.Max(worst, Math.Abs(dc - dw));
                }
                Check(worst < 0.005, $"step {worst} s");
                Console.WriteLine($"  failover: largest difference from the Stopwatch between readings {worst * 1000:F3} ms");

                p = LiteClockSyncHost.Start(pair[0], FastHost(pair[1], false));
                await WaitReady(p);
                await Task.Delay(1000);
                Check(client.CurrentHostIndex == 1, "does not return to the primary");
                await Until(() => client.Hosts[0].Responding, 2000);
                Check(changes.Count == 1, "no more CurrentHostChanged");
            }
            finally
            {
                if (client != null) await Close(client);
                p?.Dispose(); s?.Dispose();
            }
        });

        await AsyncTest("client with one candidate behaves as before, and waits in Holdover when nothing answers", async () =>
        {
            using (var host = LiteClockSyncHost.Start(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                foreach (var connect in new Func<LiteClockSyncClient>[]
                {
                    () => LiteClockSyncClient.Connect(new[] { host.LocalEndpoint }, FastFailover()),
                    () => LiteClockSyncClient.Connect(host.LocalEndpoint, FastFailover()),
                })
                {
                    var client = connect();
                    try
                    {
                        await WaitSync(client);
                        Check(client.Hosts.Count == 1 && client.CurrentHostIndex == 0 && client.Hosts[0].IsCurrent && client.Hosts[0].Responding, "one candidate");
                        Check(client.Clock.Status.SessionId == host.SessionId && client.Hosts[0].SessionId == host.SessionId, "session");
                    }
                    finally { await Close(client); }
                }
            }

            var a = LiteClockSyncHost.Start(new IPEndPoint(IPAddress.Loopback, 0));
            var b = LiteClockSyncHost.Start(new IPEndPoint(IPAddress.Loopback, 0));
            var options = FastFailover();
            options.StaleAfter = TimeSpan.FromMilliseconds(600);
            var two = LiteClockSyncClient.Connect(new[] { a.LocalEndpoint, b.LocalEndpoint }, options);
            try
            {
                int changes = 0;
                two.CurrentHostChanged += (_, e) => Interlocked.Increment(ref changes);
                await WaitSync(two);
                await Until(() => two.Hosts[1].Responding, 2000);
                // 両方を同時に止める。どちらも応答していないので、どこへも移らない。
                a.Dispose(); b.Dispose();
                await Until(() => two.Clock.Status.State == SyncState.Holdover, 3000);
                // 全候補の応答が FailoverAfter の数倍古くなるまで待っても移らない。
                await Task.Delay(1000);
                Check(two.CurrentHostIndex == 0 && Volatile.Read(ref changes) == 0, "stays on the current host");
                Check(!two.Hosts[0].Responding && !two.Hosts[1].Responding, "nothing responding");
                double previous = two.Clock.Now;
                await Task.Delay(50);
                Check(two.Clock.Now > previous, "holdover keeps running");
                Check(!two.Completion.IsCompleted, "still running");
            }
            finally { await Close(two); a.Dispose(); b.Dispose(); }

            var slow = new ClientOptions { PollInterval = TimeSpan.FromSeconds(5), StaleAfter = TimeSpan.FromSeconds(30) };
            var any = new IPEndPoint(IPAddress.Loopback, 9);
            var other = new IPEndPoint(IPAddress.Loopback, 10);
            var single = LiteClockSyncClient.Connect(any, slow);
            await Close(single);

            // 候補が1つで、応答しない相手の応答を待っている間も、Dispose ですぐ止まる。
            using (var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                var waiting = LiteClockSyncClient.Connect((IPEndPoint)sink.Client.LocalEndPoint!, new ClientOptions
                { ResponseTimeout = TimeSpan.FromSeconds(10), StaleAfter = TimeSpan.FromSeconds(20) });
                await Task.Delay(200);
                var watch = Stopwatch.StartNew();
                await Close(waiting);
                Check(watch.ElapsedMilliseconds < 500, $"stopped {watch.ElapsedMilliseconds} ms after Dispose");
            }
            Throws<ArgumentOutOfRangeException>(() => LiteClockSyncClient.Connect(new[] { any, other }, slow).Dispose(), "FailoverAfter shorter than PollInterval x2");
            Throws<ArgumentOutOfRangeException>(() => LiteClockSyncClient.Connect(new[] { any, other }, new ClientOptions { StandbyPollInterval = TimeSpan.FromMilliseconds(5) }).Dispose(), "StandbyPollInterval");
            Throws<ArgumentException>(() => LiteClockSyncClient.Connect(Array.Empty<IPEndPoint>()).Dispose(), "empty");
            Throws<ArgumentException>(() => LiteClockSyncClient.Connect(new IPEndPoint[] { any, null! }).Dispose(), "null element");
            Throws<ArgumentException>(() => LiteClockSyncClient.Connect(new[] { any, new IPEndPoint(IPAddress.Loopback, 9) }).Dispose(), "duplicate");
            Throws<ArgumentException>(() => LiteClockSyncClient.Connect(new[] { any, new IPEndPoint(IPAddress.IPv6Loopback, 10) }).Dispose(), "mixed families");
            Throws<ArgumentNullException>(() => LiteClockSyncClient.Connect((IEnumerable<IPEndPoint>)null!).Dispose(), "null list");
        });

        await AsyncTest("a dead standby does not slow sampling of the current host", async () =>
        {
            using var host = LiteClockSyncHost.Start(new IPEndPoint(IPAddress.Loopback, 0));
            var dead = FreeEndpoints(1)[0];
            var client = LiteClockSyncClient.Connect(new[] { host.LocalEndpoint, dead }, FastFailover());
            try
            {
                await Task.Delay(1500);
                long accepted = client.Clock.Status.AcceptedSamples;
                Console.WriteLine($"  dead standby: {accepted} samples accepted in 1.5 s");
                Check(accepted >= 25, $"{accepted} samples");
                Check(client.CurrentHostIndex == 0 && !client.Hosts[1].Responding, "stays on the live host");
            }
            finally { await Close(client); }
        });

        Test("timeline redundancy: mirrors the peer state and refuses writes", () =>
        {
            var r = new TimelineRedundancy(FrameRate.Fps30, 0, () => 42);
            r.OnClock(true, HostRole.Following, 7, 10);
            Check(!r.HasState && !r.IsWritable, "nothing to serve before a peer state");
            Throws<InvalidOperationException>(() => r.Write(true, FrameRate.Fps30, 0, 10), "Write while Following");
            Check(r.OnPeerState(S(7, 3, 5, 100), true), "first peer state adopted");
            Check(r.HasState && !r.IsWritable && r.State.Instance == 3 && r.State.Revision == 5 && r.State.AnchorFrame == 100 &&
                r.State.ClockSession == 7, "mirrored state");
            Check(!r.OnPeerState(S(7, 3, 4, 200), true) && r.State.Revision == 5 && r.State.AnchorFrame == 100, "older revision ignored");
            Check(r.OnPeerState(S(7, 3, 6, 300), true) && r.State.Revision == 6 && r.State.AnchorFrame == 300, "newer revision adopted");
            Check(!r.OnPeerState(S(8, 3, 7, 400), true) && r.State.Revision == 6 && r.State.ClockSession == 7, "other clock session ignored");
            Check(r.OnPeerState(S(7, 4, 1, 500), true) && r.State.Instance == 4 && r.State.Revision == 1, "another instance adopted");
            Throws<InvalidOperationException>(() => r.Write(true, FrameRate.Fps30, 0, 10), "Write while mirroring");
        });

        Test("timeline redundancy: promotion keeps the instance and jumps the revision", () =>
        {
            var r = Mirroring();
            var mirrored = r.State;
            Check(r.OnClock(true, HostRole.Reference, 7, 11), "promotion reported");
            Check(r.IsWritable && r.HasState && r.State.Instance == 3 && r.State.Revision == 1_000_006 && r.State.ClockSession == 7, "promoted state");
            Check(SameContent(r.State, mirrored), "content kept");
            Check(r.Write(true, FrameRate.Fps30, 300, 11), "Write reported");
            Check(r.State.Revision == 1_000_007 && r.State.Instance == 3 && r.State.Playing, "written state");

            var n = new TimelineRedundancy(FrameRate.Fps30, 42, () => 99);
            Check(!n.OnClock(false, HostRole.Following, 0, 0) && !n.HasState && !n.IsWritable, "not ready");
            Check(n.OnClock(true, HostRole.Reference, 7, 11), "fresh start reported");
            Check(n.IsWritable && n.HasState && n.State.ClockSession == 7 && n.State.Instance == 99 && n.State.Revision == 1 &&
                !n.State.Playing && n.State.AnchorFrame == 42 && n.State.AnchorHostNanoseconds == 11_000_000_000 &&
                n.State.Rate.Equals(FrameRate.Fps30), "fresh state");
        });

        Test("timeline redundancy: revisions never go back after both hosts were writable", () =>
        {
            var a = Mirroring(); var b = Mirroring();
            a.OnClock(true, HostRole.Reference, 7, 11); b.OnClock(true, HostRole.Reference, 7, 11);
            for (int i = 1; i <= 2; i++) a.Write(true, FrameRate.Fps30, 1000 + i, 12);
            var served = new List<ulong> { b.State.Revision };
            for (int i = 1; i <= 5; i++) { b.Write(false, FrameRate.Fps30, 2000 + i, 12); served.Add(b.State.Revision); }
            var aOld = a.State;
            Check(aOld.Revision == 1_000_008 && b.State.Revision == 1_000_011, $"revisions {aOld.Revision} and {b.State.Revision}");

            Check(a.OnPeerState(b.State, true), "A overtakes B");
            Check(a.State.Revision == b.State.Revision + 1_000_000 && a.State.Instance == 3 && SameContent(a.State, aOld), "A keeps its content");
            Check(!a.OnPeerState(b.State, true) && a.State.Revision == b.State.Revision + 1_000_000, "a lower revision does not move A");
            // B が写して送り返した A 自身の状態（同じ改訂番号・同じ内容）では追い越さない。内容が違えば追い越す。
            var echo = a.State;
            Check(!a.OnPeerState(echo, true) && a.State.Revision == echo.Revision, "A's own state echoed back does not move A");
            var clash = new TimelineState(7, 3, echo.Revision, true, FrameRate.Fps30, 9999, 0);
            Check(a.OnPeerState(clash, true) && a.State.Revision == echo.Revision + 1_000_000 && SameContent(a.State, aOld), "same revision, other content");

            var bLast = b.State;
            Check(b.OnClock(true, HostRole.Following, 7, 13), "B no longer writable");
            Check(!b.IsWritable && b.HasState && b.State.Revision == bLast.Revision && SameContent(b.State, bLast), "B keeps serving its last state");
            served.Add(b.State.Revision);
            Check(!b.OnPeerState(aOld, true) && b.State.Revision == bLast.Revision && SameContent(b.State, bLast), "A's old state is not served");
            served.Add(b.State.Revision);
            Check(b.OnPeerState(a.State, true) && b.State.Revision == a.State.Revision && SameContent(b.State, aOld), "B serves A's new state");
            served.Add(b.State.Revision);
            Throws<InvalidOperationException>(() => b.Write(true, FrameRate.Fps30, 0, 13), "B refuses writes");
            a.Write(false, FrameRate.Fps30, 3000, 14);
            Check(b.OnPeerState(a.State, true) && b.State.Revision == a.State.Revision && b.State.AnchorFrame == 3000, "B follows A's write");
            served.Add(b.State.Revision);
            for (int i = 1; i < served.Count; i++) Check(served[i] >= served[i - 1], $"B's served revision went back: {string.Join(", ", served)}");
        });

        Test("timeline redundancy: a writable host overtakes only on replies to its own query", () =>
        {
            var a = Mirroring();
            a.OnClock(true, HostRole.Reference, 7, 11);
            var mine = a.State;
            var peer = new TimelineState(7, 3, mine.Revision + 5, true, FrameRate.Fps30, 9999, 0);
            Check(!a.OnPeerState(peer, false) && a.State.Revision == mine.Revision && SameContent(a.State, mine), "a push does not move a writable host");
            Check(a.OnPeerState(peer, true) && a.State.Revision == peer.Revision + 1_000_000 && SameContent(a.State, mine), "a query reply overtakes");

            var m = Mirroring();
            Check(m.OnPeerState(S(7, 3, 7, 400), false) && m.State.Revision == 7 && m.State.AnchorFrame == 400, "a mirror adopts a push");
            Check(m.OnPeerState(S(7, 3, 8, 500), true) && m.State.Revision == 8 && m.State.AnchorFrame == 500, "a mirror adopts a reply");
        });

        Test("timeline redundancy: a new clock session drops the state", () =>
        {
            var r = Mirroring();
            Check(r.OnClock(true, HostRole.Following, 9, 20), "drop reported");
            Check(!r.HasState && !r.IsWritable, "state dropped");
            Check(!r.OnPeerState(S(7, 3, 7, 100), true) && !r.HasState, "the old session is not mirrored");
            Check(r.OnPeerState(S(9, 5, 2, 100), true) && r.State.ClockSession == 9 && r.State.Instance == 5, "the new session is mirrored");

            var w = Mirroring(77);
            w.OnClock(true, HostRole.Reference, 7, 11);
            Check(w.OnClock(true, HostRole.Reference, 9, 20), "new session while Reference");
            Check(w.IsWritable && w.State.ClockSession == 9 && w.State.Instance == 77 && w.State.Revision == 1 && w.State.AnchorFrame == 0, "fresh state on the new session");
        });

        await AsyncTest("standby timeline mirrors the primary, relays pushes and refuses writes", async () =>
        {
            // 0: 主のClock、1: 予備のClock、2: 主のTimeline、3: 予備のTimeline
            var ports = FreeEndpoints(4);
            LiteClockSyncHost? primaryClock = null, standbyClock = null;
            TimelineHost? primaryTimeline = null, standbyTimeline = null;
            LiteClockSyncClient? clockClient = null;
            TimelineClient? client = null;
            try
            {
                primaryClock = LiteClockSyncHost.Start(ports[0], FastHost(ports[1], false));
                await WaitReady(primaryClock);
                primaryTimeline = TimelineHost.Start(primaryClock, ports[2], ports[3], FrameRate.Fps30);
                standbyClock = LiteClockSyncHost.Start(ports[1], FastHost(ports[0], true));
                await WaitReady(standbyClock);
                standbyTimeline = TimelineHost.Start(standbyClock, ports[3], ports[2], FrameRate.Fps30);
                var p = primaryTimeline; var s = standbyTimeline;
                Check(p.IsWritable, "primary is writable");
                p.Locate(500);
                p.Play();
                await Until(() => s.TryRead(out var position) && position.Playing && position.Frame >= 500, 3000);
                Check(!s.IsWritable, "standby is not writable");
                Check(s.State.Instance == p.State.Instance && s.State.Revision == p.State.Revision, "standby mirrors the primary");
                Throws<InvalidOperationException>(() => s.Play(), "Play on the standby");
                Throws<InvalidOperationException>(() => s.Locate(0), "Locate on the standby");
                var before = s.State;
                s.Report(true, 0, 0);
                Check(s.State.Revision == before.Revision && s.State.AnchorFrame == before.AnchorFrame, "Report does nothing");

                clockClient = LiteClockSyncClient.Connect(ports[1], FastClock());
                client = TimelineClient.Connect(clockClient, ports[3], SlowPoll());
                var c = client;
                await Until(() => c.Status.State == TimelineSyncState.Locked, 5000);
                ulong steady = p.State.Revision;
                await Task.Delay(300);   // 問い合わせの直後を避ける
                // 予備が写して送り返す状態で、主の改訂番号が進まない。
                Check(p.State.Revision == steady && s.State.Revision == steady, $"revisions moved: primary {steady} -> {p.State.Revision}, standby {s.State.Revision}");
                int changes = 0;
                c.TimelineChanged += (_, __) => Interlocked.Increment(ref changes);
                var watch = Stopwatch.StartNew();
                p.Stop();
                await Until(() => Volatile.Read(ref changes) > 0, 1000);
                Check(watch.ElapsedMilliseconds < 500, $"stop reached the standby's client in {watch.ElapsedMilliseconds} ms");
                await Until(() => c.TryRead(out var position, out _) && !position.Playing, 500);
                Check(c.Status.Revision == p.State.Revision, $"client revision {c.Status.Revision}, primary {p.State.Revision}");
            }
            finally
            {
                client?.Dispose(); clockClient?.Dispose();
                standbyTimeline?.Dispose(); primaryTimeline?.Dispose();
                standbyClock?.Dispose(); primaryClock?.Dispose();
            }
        });

        await AsyncTest("standby timeline answers nothing until it has mirrored a state", async () =>
        {
            // 0: 予備のClock、1: いない主のClock、2: 予備のTimeline、3: いない主のTimeline
            var ports = FreeEndpoints(4);
            var options = FastHost(ports[1], true);
            // 応答がないことを確かめる時間を取るため、ProbeTime を長くする。
            options.ProbeTime = TimeSpan.FromMilliseconds(1500);
            using var clock = LiteClockSyncHost.Start(ports[0], options);
            using var host = TimelineHost.Start(clock, ports[2], ports[3], FrameRate.Fps30);
            int becameWritable = 0, becameReadOnly = 0;
            host.WritableChanged += (_, writable) => { if (writable) Interlocked.Increment(ref becameWritable); else Interlocked.Increment(ref becameReadOnly); };
            Check(!host.IsWritable && !host.TryRead(out _), "nothing to serve");
            Throws<InvalidOperationException>(() => _ = host.Position, "Position without a state");
            Throws<InvalidOperationException>(() => _ = host.Playing, "Playing without a state");
            host.Report(true, 0, 0);

            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Check(TimelineReply(udp, ports[2], 1, 400) == null, "no reply before the clock is Reference");
            Check(!clock.IsReady, "the clock was not ready during the check");
            await WaitReady(clock, 3000);
            Check(clock.Role == HostRole.Reference, "clock is Reference");
            await Until(() => host.IsWritable, 1000);
            // 最初の問い合わせで覚えられているので、状態ができたときの通知が届く。
            var push = ReceiveState(udp, p => p.Sequence == 0, 1000);
            Check(push != null && push.Value.Body.ClockSession == clock.SessionId && push.Value.Body.Revision == 1, "push after the state was created");
            var reply = TimelineReply(udp, ports[2], 2, 1000);
            Check(reply != null && reply.Value.Body.ClockSession == clock.SessionId && reply.Value.Body.Revision == 1, "reply once Reference");
            Check(host.TryRead(out var position) && !position.Playing && position.Frame == 0, "TryRead");
            await Until(() => Volatile.Read(ref becameWritable) == 1, 1000);
            await Task.Delay(100);
            Check(Volatile.Read(ref becameWritable) == 1 && Volatile.Read(ref becameReadOnly) == 0, $"WritableChanged true {becameWritable}, false {becameReadOnly}");
        });

        await AsyncTest("two writable timeline hosts overtake each other at most once per peer query", async () =>
        {
            // 0: PのClock、1: BのClock、2: PのTimeline、3: BのTimeline、4: BのClockがPへ問い合わせる中継。
            // 中継を切ると、Bは同じセッションのまま Reference になり、2台とも書き込める（「副」の設定が同じなので PeerConflict）。
            var ports = FreeEndpoints(5);
            var relay = new UdpClient(ports[4]);
            int relaying = 1;
            var relayTask = Task.Run(() =>
            {
                IPEndPoint? standby = null;
                relay.Client.ReceiveTimeout = 100;
                while (true)
                {
                    try
                    {
                        var remote = new IPEndPoint(IPAddress.Any, 0);
                        var bytes = relay.Receive(ref remote);
                        if (Volatile.Read(ref relaying) == 0) continue;
                        if (remote.Equals(ports[0])) { if (standby != null) relay.Send(bytes, bytes.Length, standby); }
                        else { standby = remote; relay.Send(bytes, bytes.Length, ports[0]); }
                    }
                    catch (SocketException) { }
                    catch (ObjectDisposedException) { return; }
                }
            });
            LiteClockSyncHost? p = null, b = null;
            TimelineHost? pt = null, bt = null;
            LiteClockSyncClient? clockClient = null;
            TimelineClient? client = null;
            try
            {
                p = LiteClockSyncHost.Start(ports[0], FastHost(ports[1], false));
                await WaitReady(p);
                pt = TimelineHost.Start(p, ports[2], ports[3], FrameRate.Fps30);
                b = LiteClockSyncHost.Start(ports[1], FastHost(ports[4], false));
                await WaitReady(b);
                Check(b.Role == HostRole.Following && b.SessionId == p.SessionId, "B follows P");
                bt = TimelineHost.Start(b, ports[3], ports[2], FrameRate.Fps30);
                var bt1 = bt;
                await Until(() => bt1.TryRead(out _), 3000);
                clockClient = LiteClockSyncClient.Connect(ports[0], FastClock());
                client = TimelineClient.Connect(clockClient, ports[2], Poll(40));
                var c = client;
                await Until(() => c.Status.State == TimelineSyncState.Locked, 5000);

                Volatile.Write(ref relaying, 0);
                var bc = b;
                await Until(() => bc.Role == HostRole.Reference && bt1.IsWritable, 3000);
                Check(b.SessionId == p.SessionId && p.Role == HostRole.Reference && pt.IsWritable, "both writable on one session");
                pt.Locate(100);
                bt.Locate(200);

                int changes = 0;
                c.TimelineChanged += (_, __) => Interlocked.Increment(ref changes);
                ulong start = Math.Max(pt.State.Revision, bt.State.Revision);
                var watch = Stopwatch.StartNew();
                await Task.Delay(1500);
                double elapsed = watch.Elapsed.TotalSeconds;
                ulong end = Math.Max(pt.State.Revision, bt.State.Revision);
                int seen = Volatile.Read(ref changes);
                Check(pt.IsWritable && bt.IsWritable, "still both writable");
                // 1台あたり問い合わせ1回に1度まで追い越す。遅いCIのために3倍の余裕を見る。
                double perHost = elapsed / 0.25 + 2;
                double steps = (end - start) / (double)TimelineRedundancy.RevisionStep;
                Console.WriteLine($"  two writable hosts: revision grew by {steps:F1} steps and the client saw {seen} changes in {elapsed:F2} s");
                Check(steps <= 3 * 2 * perHost, $"revision grew by {steps:F1} steps in {elapsed:F2} s");
                Check(seen <= 3 * 2 * perHost, $"client saw {seen} changes in {elapsed:F2} s");
            }
            finally
            {
                client?.Dispose(); clockClient?.Dispose();
                bt?.Dispose(); pt?.Dispose();
                b?.Dispose(); p?.Dispose();
                relay.Dispose();
                await relayTask;
            }
        });

        await AsyncTest("timeline host rejects a mismatched clock", async () =>
        {
            var any = new IPEndPoint(IPAddress.Loopback, 0);
            using (var alone = LiteClockSyncHost.Start(any))
                Throws<ArgumentException>(() => TimelineHost.Start(alone, any, FreeEndpoints(1)[0], FrameRate.Fps30).Dispose(), "peer for a clock without a peer");
            using (var paired = LiteClockSyncHost.Start(any, FastHost(FreeEndpoints(1)[0], false)))
                Throws<ArgumentException>(() => TimelineHost.Start(paired, any, FrameRate.Fps30).Dispose(), "no peer for a clock with a peer");
            await Task.CompletedTask;
        });

        // 次の3項目で共有する主と予備。
        TimelinePair? shared = null;
        try
        {
            await AsyncTest("timeline client keeps its position within a frame when the primary stops", async () =>
            {
                var pair = shared = await Pair();
                var p = pair.PrimaryTimeline!; var s = pair.StandbyTimeline!;
                var clock = pair.ClockClient!; var c = pair.Client!;
                p.Locate(1000);
                p.Play();
                await Until(() => c.Status.State == TimelineSyncState.Locked && c.TryRead(out var position, out _) && position.Playing, 5000);
                // 予備が最新の状態を写し、Clockのクライアントが予備の応答を受けているのを待つ。
                await Until(() => s.TryRead(out var position) && position.Playing && s.State.Revision == p.State.Revision, 3000);
                await Until(() => clock.Hosts[1].Responding, 2000);
                Check(clock.CurrentHostIndex == 0, "current is the primary");

                int firsts = 0;
                c.TimelineChanged += (_, e) => { if (e.IsFirst) Interlocked.Increment(ref firsts); };
                var points = new List<(double frame, double clock, double watch)>();
                string? notRead = null;
                var watch = Stopwatch.StartNew();
                // 切り替えの時刻。記録の窓の中で起きたことを確かめ、連続性の確認が切り替えをまたぐようにする。
                long switchedAtTicks = -1;
                clock.CurrentHostChanged += (_, __) => Interlocked.CompareExchange(ref switchedAtTicks, watch.Elapsed.Ticks, -1);
                var reader = Task.Run(() =>
                {
                    while (watch.Elapsed.TotalSeconds < 2)
                    {
                        // 読みの前後の Stopwatch が1ms以上離れたら（スレッドが止められたら）その点は捨てる。
                        double a = watch.Elapsed.TotalSeconds;
                        bool ok = c.TryRead(out var position, out var status);
                        double now = clock.Clock.Now;
                        double b = watch.Elapsed.TotalSeconds;
                        if (!ok) notRead ??= $"TryRead false ({status.State}) at {b}";
                        else if (b - a < 0.001) points.Add((position.ExactFrame, now, (a + b) / 2));
                        Thread.Sleep(10);
                    }
                });
                await Task.Delay(100);
                p.Dispose(); pair.PrimaryClock!.Dispose();
                await reader;

                Check(notRead == null, notRead ?? "");
                Check(points.Count > 50, $"{points.Count} points");
                double worstFrame = 0, worstClock = 0;
                for (int i = 0; i < points.Count; i++)
                {
                    double expected = points[0].frame + (points[i].watch - points[0].watch) * 30;
                    worstFrame = Math.Max(worstFrame, Math.Abs(points[i].frame - expected));
                    if (i == 0) continue;
                    Check(points[i].frame >= points[i - 1].frame, $"position went back by {points[i - 1].frame - points[i].frame} frames");
                    double dc = points[i].clock - points[i - 1].clock, dw = points[i].watch - points[i - 1].watch;
                    worstClock = Math.Max(worstClock, Math.Abs(dc - dw));
                }
                Console.WriteLine($"  timeline failover: largest deviation {worstFrame:F3} frames, largest clock step {worstClock * 1000:F3} ms");
                Check(worstFrame < 1, $"position deviated by {worstFrame} frames");
                long switched = Interlocked.Read(ref switchedAtTicks);
                double switchedAt = switched < 0 ? double.PositiveInfinity : TimeSpan.FromTicks(switched).TotalSeconds;
                Console.WriteLine($"  timeline failover: clock client switched {switchedAt:F3} s into the 2 s window");
                // 切り替えのあとにも0.2秒以上の点があること。
                Check(switchedAt < points[points.Count - 1].watch - 0.2, $"switch at {switchedAt} s is not inside the recording window");
                Check(clock.CurrentHostIndex == 1, "current is the standby");
                await Until(() => c.Status.State == TimelineSyncState.Locked, 1000);
                Check(Volatile.Read(ref firsts) == 0, $"{firsts} TimelineChanged with IsFirst");
            });

            await AsyncTest("a promoted standby accepts operations and the client adopts them", async () =>
            {
                Check(shared?.Client != null, "setup");
                var s = shared!.StandbyTimeline!; var c = shared.Client!;
                await Until(() => s.IsWritable, 3000);
                s.Locate(5000);
                await Until(() => c.TryRead(out var position, out var status) && position.Frame >= 5000 && position.Frame < 5060 &&
                    status.Revision > 1_000_000, 1000);
            });

            await AsyncTest("a restarted primary mirrors the standby and the client never jumps to the start frame", async () =>
            {
                Check(shared?.Client != null, "setup");
                var pair = shared!;
                var ports = pair.Ports;
                var s = pair.StandbyTimeline!; var c = pair.Client!; var clock = pair.ClockClient!;
                int reading = 1;
                string? problem = null;
                var reader = Task.Run(() =>
                {
                    while (Volatile.Read(ref reading) == 1)
                    {
                        if (c.TryRead(out var position, out _) && position.Frame < 4000) problem ??= $"position {position.Frame}";
                        if (clock.CurrentHostIndex != 1) problem ??= "clock client moved back to the primary";
                        Thread.Sleep(10);
                    }
                });
                try
                {
                    pair.PrimaryClock = LiteClockSyncHost.Start(ports[0], FastHost(ports[1], false));
                    await WaitReady(pair.PrimaryClock);
                    var p = pair.PrimaryTimeline = TimelineHost.Start(pair.PrimaryClock, ports[2], ports[3], FrameRate.Fps30, 0);
                    await Until(() => p.TryRead(out _), 3000);
                    Check(!p.IsWritable, "restarted primary is not writable");
                    Check(p.State.Instance == s.State.Instance && p.State.Revision == s.State.Revision,
                        $"primary revision {p.State.Revision}, standby {s.State.Revision}");
                    await Task.Delay(300);
                }
                finally
                {
                    Volatile.Write(ref reading, 0);
                    await reader;
                }
                Check(problem == null, problem ?? "");
            });
        }
        finally { shared?.Dispose(); }

        await AsyncTest("timeline client ignores states from the candidate that is not current", async () =>
        {
            // 0: 0番のClock、1: 1番のClock、2: 0番のTimeline、3: 1番のTimeline。相手なしの別々のセッション。
            var ports = FreeEndpoints(4);
            using var clock0 = LiteClockSyncHost.Start(ports[0]);
            using var clock1 = LiteClockSyncHost.Start(ports[1]);
            using var timeline1 = TimelineHost.Start(clock1, ports[3], FrameRate.Fps30, 9000);
            TimelineHost? timeline0 = null;
            var clockClient = LiteClockSyncClient.Connect(new[] { ports[0], ports[1] }, FastFailover());
            var client = TimelineClient.Connect(clockClient, new[] { ports[2], ports[3] }, Poll(40));
            try
            {
                await WaitSync(clockClient);
                await Until(() => clockClient.Hosts[1].Responding, 2000);
                // 0番のTimelineがまだない間は、1番の状態を採用しない。
                await Task.Delay(300);
                Check(client.Status.State == TimelineSyncState.Acquiring && client.Status.Revision == 0, $"adopted {client.Status.ClockSessionId}");
                timeline0 = TimelineHost.Start(clock0, ports[2], FrameRate.Fps30, 100);
                await Until(() => client.Status.State == TimelineSyncState.Locked, 2000);
                for (int i = 0; i < 5; i++)
                {
                    timeline1.Locate(9000 + i);
                    await Task.Delay(60);
                    Check(client.TryRead(out var position, out var status) && position.Frame == 100 && status.ClockSessionId == clock0.SessionId,
                        $"position {position.Frame}, session {status.ClockSessionId}");
                }
                Check(clockClient.CurrentHostIndex == 0, "current is 0");
            }
            finally
            {
                client.Dispose(); clockClient.Dispose();
                timeline0?.Dispose();
            }
        });

        await AsyncTest("timeline client rejects a candidate list that does not match the clock", async () =>
        {
            var a = new IPEndPoint(IPAddress.Loopback, 9); var b = new IPEndPoint(IPAddress.Loopback, 10);
            using var two = LiteClockSyncClient.Connect(new[] { a, b }, FastFailover());
            using var one = LiteClockSyncClient.Connect(new[] { a }, FastFailover());
            Throws<ArgumentException>(() => TimelineClient.Connect(two, new[] { a }).Dispose(), "one candidate for two clock candidates");
            Throws<ArgumentException>(() => TimelineClient.Connect(one, new[] { a, b }).Dispose(), "two candidates for one clock candidate");
            Throws<ArgumentException>(() => TimelineClient.Connect(two, Array.Empty<IPEndPoint>()).Dispose(), "empty");
            Throws<ArgumentException>(() => TimelineClient.Connect(two, new IPEndPoint[] { a, null! }).Dispose(), "null element");
            Throws<ArgumentException>(() => TimelineClient.Connect(two, new[] { a, new IPEndPoint(IPAddress.IPv6Loopback, 10) }).Dispose(), "mixed families");
            Throws<ArgumentException>(() => TimelineClient.Connect(two, a).Dispose(), "single host for two clock candidates");
            TimelineClient.Connect(one, a).Dispose();
            await Task.CompletedTask;
        });

        return passed;
    }
}
