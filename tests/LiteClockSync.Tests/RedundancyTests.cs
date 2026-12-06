using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LiteClockSync;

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

        return passed;
    }
}
