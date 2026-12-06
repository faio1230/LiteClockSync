using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LiteClockSync.Heartbeat;

internal static class HeartbeatTests
{
    static int passed;

    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static void Test(string name, Action test) { test(); Console.WriteLine("PASS " + name); passed++; }
    static void Throws<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception(message);
    }

    // ループバックで受けるUDPソケット。受信待ちは200msで切る。
    static Socket Receiver()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        s.ReceiveTimeout = 200;
        return s;
    }

    // 誰も待ち受けていないループバックのポート。
    static IPEndPoint DeadEndpoint()
    {
        using var s = Receiver();
        return (IPEndPoint)s.LocalEndPoint!;
    }

    // 正しい形式のパケットを1つ受ける。期限までに来なければ null。
    static HeartbeatPacket? ReceiveOne(Socket socket, Stopwatch watch, int deadlineMilliseconds)
    {
        var buffer = new byte[64];
        while (watch.ElapsedMilliseconds < deadlineMilliseconds)
        {
            try
            {
                int length = socket.Receive(buffer);
                if (HeartbeatPacket.TryRead(buffer, length, out var packet)) return packet;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { }
        }
        return null;
    }

    // 条件に合うパケットが来るまで受ける。
    static HeartbeatPacket Await(Socket socket, Func<HeartbeatPacket, bool> condition, string message, int milliseconds = 1000)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var packet = ReceiveOne(socket, watch, milliseconds);
            Check(packet != null, message);
            if (condition(packet!.Value)) return packet.Value;
        }
    }

    public static Task<int> RunAsync()
    {
        passed = 0;

        Test("heartbeat wire golden vector and validation", () =>
        {
            var p = new HeartbeatPacket(0x0102, 0x1112131415161718, 9, 10, 0x0A0B0C0D, 8);
            var b = new byte[40]; p.Write(b);
            Check(Convert.ToHexString(b) == "4C4353480101010211121314151617180000000000000009000000000000000A0A0B0C0D00080000", "wire vector");
            Check(HeartbeatPacket.TryRead(b, 40, out var d) && d.Channel == 0x0102 && d.Instance == 0x1112131415161718 && d.Sequence == 9 && d.Counter == 10 && d.Status == 0x0A0B0C0D && d.IntervalMilliseconds == 8, "decode");
            foreach (var length in new[] { 0, 39, 41 }) Check(!HeartbeatPacket.TryRead(new byte[64], length, out _), "length");
            foreach (var index in new[] { 0, 3, 4, 5, 38, 39 }) { var bad = (byte[])b.Clone(); bad[index] = 99; Check(!HeartbeatPacket.TryRead(bad, 40, out _), "header " + index); }
            void Zero(int offset, int count, string what) { var bad = (byte[])b.Clone(); Array.Clear(bad, offset, count); Check(!HeartbeatPacket.TryRead(bad, 40, out _), what); }
            Zero(8, 8, "instance 0"); Zero(16, 8, "sequence 0"); Zero(36, 2, "interval 0");
            Check(HeartbeatPacket.NewId() != 0, "id");
        });

        Test("heartbeat sender options and arguments", () =>
        {
            var one = new[] { DeadEndpoint() };
            foreach (var ms in new[] { 0.5, 2000 })
                Throws<ArgumentOutOfRangeException>(() => HeartbeatSender.Start(one, new HeartbeatSenderOptions { Interval = TimeSpan.FromMilliseconds(ms) }).Dispose(), "interval " + ms);
            Throws<ArgumentException>(() => HeartbeatSender.Start(Array.Empty<IPEndPoint>()).Dispose(), "empty targets");
            Throws<ArgumentException>(() => HeartbeatSender.Start(null!).Dispose(), "null targets");
            Throws<ArgumentException>(() => HeartbeatSender.Start(new[] { new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.IPv6Loopback, 1) }).Dispose(), "mixed families");
            Check(HeartbeatSender.DefaultPort == 45882, "default port");
        });

        Test("heartbeat sender sends to every target and survives a dead one", () =>
        {
            using var a = Receiver();
            using var b = Receiver();
            // 落ちている宛先を2つ目に置く。WindowsではICMPの到達不能が返り、その後の送信が ConnectionReset で失敗しうる。
            var targets = new[] { (IPEndPoint)a.LocalEndPoint!, DeadEndpoint(), (IPEndPoint)b.LocalEndPoint! };
            var sender = HeartbeatSender.Start(targets, new HeartbeatSenderOptions { Interval = TimeSpan.FromMilliseconds(8), Channel = 7 });
            try
            {
                Check(sender.Instance != 0, "instance");
                // A と B に同じsequenceが届くこと。
                var watch = Stopwatch.StartNew();
                var seenA = new HashSet<ulong>();
                var seenB = new HashSet<ulong>();
                bool common = false;
                while (!common)
                {
                    var pa = ReceiveOne(a, watch, 1000);
                    var pb = ReceiveOne(b, watch, 1000);
                    Check(pa != null && pb != null, "both targets receive within 1s");
                    foreach (var p in new[] { pa!.Value, pb!.Value })
                    {
                        Check(p.Channel == 7, "channel");
                        Check(p.Instance == sender.Instance, "instance on wire");
                        Check(p.IntervalMilliseconds == 8, "interval on wire");
                    }
                    seenA.Add(pa.Value.Sequence); seenB.Add(pb.Value.Sequence);
                    common = seenA.Overlaps(seenB);
                }
                Check(sender.Counter == 0, "counter starts at 0");
                sender.Tick(); sender.Tick(); sender.Tick();
                Check(sender.Counter == 3, "counter property");
                Await(a, p => p.Counter == 3, "counter 3 reaches A");
                Await(b, p => p.Counter == 3, "counter 3 reaches B");
                sender.SetStatus(5);
                Await(a, p => p.Status == 5, "status 5 reaches A");
                // 落ちた宛先を挟んでも送り続けていること。
                long before = sender.PacketsSent;
                Await(b, p => p.Status == 5, "status 5 reaches B");
                Await(b, p => true, "B keeps receiving");
                Check(sender.PacketsSent > before, "packets keep going out");
            }
            finally
            {
                sender.Dispose();
                sender.Dispose();
            }
            Check(sender.Completion.Wait(2000), "completion finishes");
            Check(sender.Completion.Status == TaskStatus.RanToCompletion, "completion succeeded");
        });

        Test("heartbeat sender starts and keeps sending when one target cannot be connected", () =>
        {
            // 経路のない文書用アドレス（RFC 3849）。接続で SocketException になる環境でだけ意味がある。
            var unroutable = new IPEndPoint(IPAddress.Parse("2001:db8::1"), HeartbeatSender.DefaultPort);
            string? skip = null;
            if (!Socket.OSSupportsIPv6) skip = "IPv6 is unavailable";
            else
            {
                using var probe = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                try { probe.Connect(unroutable); skip = "Connect to [2001:db8::1] succeeded here"; }
                catch (SocketException) { }
            }
            if (skip != null) { Console.WriteLine("SKIP-NOTE unroutable target: " + skip + " (checks below are vacuous)"); return; }

            Socket ReceiverV6()
            {
                var s = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                s.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
                s.ReceiveTimeout = 200;
                return s;
            }
            using var a = ReceiverV6();
            using var b = ReceiverV6();
            var targets = new[] { (IPEndPoint)a.LocalEndPoint!, unroutable, (IPEndPoint)b.LocalEndPoint! };
            using var sender = HeartbeatSender.Start(targets, new HeartbeatSenderOptions { Interval = TimeSpan.FromMilliseconds(8) });
            var watch = Stopwatch.StartNew();
            var seenA = new HashSet<ulong>();
            var seenB = new HashSet<ulong>();
            while (!seenA.Overlaps(seenB))
            {
                var pa = ReceiveOne(a, watch, 1000);
                var pb = ReceiveOne(b, watch, 1000);
                Check(pa != null && pb != null, "both reachable targets receive within 1s");
                seenA.Add(pa!.Value.Sequence); seenB.Add(pb!.Value.Sequence);
            }
            // 接続できない宛先は1秒に1回まで試し直す。2.5秒で、A・B・初回の3回に、再試行がおよそ2回加わる。
            Thread.Sleep(Math.Max(0, 2500 - (int)watch.ElapsedMilliseconds));
            int attempts = sender.ConnectAttempts;
            Check(attempts >= 4 && attempts <= 6, $"connect attempts {attempts}");
            Await(b, p => true, "B still receives");
        });

        Test("heartbeat sender does not allocate per packet", () =>
        {
            using var a = Receiver();
            using var b = Receiver();
            // 送信スレッドがほとんど送らないよう1秒間隔にし、ループと同じ送信の呼び出しをこのスレッドで測る。
            using var sender = HeartbeatSender.Start(new[] { (IPEndPoint)a.LocalEndPoint!, (IPEndPoint)b.LocalEndPoint! }, new HeartbeatSenderOptions { Interval = TimeSpan.FromSeconds(1) });
            var buffer = new byte[HeartbeatPacket.Size];
            new HeartbeatPacket(1, 1, 1, 0, 0, 1000).Write(buffer);
            for (int i = 0; i < 20; i++) sender.SendAll(buffer);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++) sender.SendAll(buffer);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(allocated == 0, $"allocated {allocated} bytes for 400 packets");
        });

        Test("heartbeat sender keeps its interval", () =>
        {
            using var a = Receiver();
            using var sender = HeartbeatSender.Start(new[] { (IPEndPoint)a.LocalEndPoint! }, new HeartbeatSenderOptions { Interval = TimeSpan.FromMilliseconds(8) });
            var watch = Stopwatch.StartNew();
            var times = new List<long>();
            while (watch.ElapsedMilliseconds < 2000)
                if (ReceiveOne(a, watch, 2000) != null) times.Add(Stopwatch.GetTimestamp());
            Check(times.Count >= 2, "received packets");
            double meanMs = (times[^1] - times[0]) * 1000.0 / Stopwatch.Frequency / (times.Count - 1);
            Check(meanMs >= 4 && meanMs <= 16, $"mean interval {meanMs:F2} ms");
        });

        Test("heartbeat tracker lost and recovery", () =>
        {
            var tracker = new PeerTracker(0.1, null);
            var changes = new List<PeerChangedEventArgs>();
            for (int i = 0; i < 10; i++) tracker.Receive(PeerA, Packet(0, 1, (ulong)i + 1, 0, 8), i * 0.008);
            tracker.Evaluate(0.08, changes);
            Check(changes.Count == 1 && Is(changes[0], PeerState.Lost, PeerState.Alive) && !changes[0].Restarted, "first packets make the peer Alive");
            Check(changes[0].Peer.Address.Equals(PeerA) && changes[0].Peer.Seen && changes[0].Peer.Sequence == 10, "event snapshot");
            changes.Clear();
            tracker.Evaluate(0.17, changes);
            Check(changes.Count == 0, "still Alive 98 ms after the last packet");
            tracker.Evaluate(0.18, changes);
            Check(changes.Count == 1 && Is(changes[0], PeerState.Alive, PeerState.Lost), "Lost 108 ms after the last packet");
            changes.Clear();
            tracker.Receive(PeerA, Packet(0, 1, 11, 0, 8), 0.5);
            tracker.Evaluate(0.5, changes);
            Check(changes.Count == 1 && Is(changes[0], PeerState.Lost, PeerState.Alive) && !changes[0].Restarted, "recovers on the next packet");
        });

        Test("heartbeat tracker stalled and recovery", () =>
        {
            var tracker = new PeerTracker(0.1, 0.05);
            var changes = new List<PeerChangedEventArgs>();
            var seen = new List<(PeerState from, PeerState to, int ms)>();
            ulong counter = 0;
            for (int i = 0; i * 8 <= 400; i++)
            {
                int ms = i * 8;
                // 0〜96ms は counter が進み、104〜200ms は止まり、208ms で1つ進み、そのあとパケットも止まる。
                if (ms <= 208)
                {
                    if (ms <= 96 || ms == 208) counter++;
                    tracker.Receive(PeerA, Packet(0, 1, (ulong)i + 1, counter, 8), ms / 1000.0);
                }
                tracker.Evaluate(ms / 1000.0, changes);
                foreach (var c in changes) seen.Add((c.Previous, c.Current, ms));
                changes.Clear();
            }
            var expected = new[]
            {
                (PeerState.Lost, PeerState.Alive, 0),
                (PeerState.Alive, PeerState.Stalled, 152),   // counter は96msに止まった。144msは48ms、152msは56ms
                (PeerState.Stalled, PeerState.Alive, 208),
                (PeerState.Alive, PeerState.Stalled, 264),
                (PeerState.Stalled, PeerState.Lost, 312),    // 最後のパケットは208ms。Lost が Stalled より優先する
            };
            Check(seen.SequenceEqual(expected), "transitions " + string.Join(", ", seen));
        });

        Test("heartbeat tracker tolerates loss and counts it", () =>
        {
            var tracker = new PeerTracker(0.1, 0.1);
            var changes = new List<PeerChangedEventArgs>();
            for (int i = 0; i < 20; i++)
            {
                // sequence 4〜8 の5個（40ms）を抜く。
                if (i < 3 || i >= 8) tracker.Receive(PeerA, Packet(0, 1, (ulong)i + 1, (ulong)i, 8), i * 0.008);
                tracker.Evaluate(i * 0.008, changes);
            }
            Check(changes.Count == 1 && Is(changes[0], PeerState.Lost, PeerState.Alive), "no state change across the gap");
            var peer = tracker.Snapshot(0.16).Single();
            Check(peer.LostPackets == 5 && peer.Sequence == 20, $"lost packets {peer.LostPackets}");
        });

        Test("heartbeat tracker restart, expected peers, reordering and channels", () =>
        {
            var tracker = new PeerTracker(0.1, 0.1);
            var changes = new List<PeerChangedEventArgs>();
            tracker.Expect(PeerA, 0);
            var expected = tracker.Snapshot(0).Single();
            Check(expected.State == PeerState.Lost && !expected.Seen && expected.Instance == 0 && double.IsPositiveInfinity(expected.SecondsSinceLastPacket), "expected peer before any packet");
            tracker.Evaluate(0, changes);
            Check(changes.Count == 0, "Expect raises no event");

            // IPv4にマップしたIPv6のアドレスも同じ相手として扱う。
            tracker.Receive(PeerA.MapToIPv6(), Packet(0, 1, 1, 1, 8), 0.01);
            tracker.Receive(PeerA, Packet(0, 1, 2, 2, 8), 0.02);
            tracker.Evaluate(0.02, changes);
            Check(changes.Count == 1 && Is(changes[0], PeerState.Lost, PeerState.Alive) && !changes[0].Restarted, "expected peer becomes Alive");
            Check(tracker.Snapshot(0.02).Length == 1, "mapped address is the same peer");
            changes.Clear();

            tracker.Receive(PeerA, Packet(0, 1, 1, 9, 8), 0.03);
            tracker.Receive(PeerA, Packet(0, 1, 2, 9, 8), 0.03);
            Check(tracker.Snapshot(0.03).Single().Sequence == 2 && tracker.Snapshot(0.03).Single().Counter == 2, "old and duplicate sequences are ignored");
            tracker.Receive(PeerA, Packet(0, 1, 4, 3, 8), 0.04);
            Check(tracker.Snapshot(0.04).Single().LostPackets == 1, "one packet skipped");

            tracker.Receive(PeerA, Packet(0, 2, 1, 0, 8), 0.05);
            tracker.Evaluate(0.05, changes);
            Check(changes.Count == 1 && changes[0].Restarted && Is(changes[0], PeerState.Alive, PeerState.Alive), "restart raises one event without a state change");
            var restarted = tracker.Snapshot(0.05).Single();
            Check(restarted.Instance == 2 && restarted.Sequence == 1 && restarted.LostPackets == 0, "restart re-bases the peer");
            changes.Clear();
            tracker.Evaluate(0.051, changes);
            Check(changes.Count == 0, "restart is reported once");

            for (int i = 1; i <= 3; i++)
            {
                tracker.Receive(PeerA, Packet(1, 10, (ulong)i, (ulong)i, 8), 0.05 + i * 0.008);
                tracker.Receive(PeerA, Packet(2, 20, (ulong)i, (ulong)i, 8), 0.05 + i * 0.008);
                tracker.Receive(PeerA, Packet(0, 2, (ulong)i + 1, (ulong)i, 8), 0.05 + i * 0.008);
                tracker.Evaluate(0.05 + i * 0.008, changes);
            }
            Check(changes.Count == 2 && changes.All(c => !c.Restarted && Is(c, PeerState.Lost, PeerState.Alive)), "two channels are two peers");
            Check(changes.Select(c => c.Peer.Channel).OrderBy(c => c).SequenceEqual(new ushort[] { 1, 2 }), "channels");
            Check(tracker.Snapshot(0.08).Length == 3, "three peers");

            var crowded = new PeerTracker(0.1, null);
            for (int i = 0; i < 300; i++) crowded.Receive(new IPAddress(new byte[] { 198, 18, (byte)(i / 256), (byte)(i % 256) }), Packet(0, 1, 1, 0, 8), 0);
            crowded.Expect(PeerA, 0);
            Check(crowded.Snapshot(0).Length == 256, "at most 256 peers");
        });

        Test("heartbeat tracker returns to Alive after a pause of the whole sender", () =>
        {
            var tracker = new PeerTracker(0.1, 0.1);
            var changes = new List<PeerChangedEventArgs>();
            var seen = new List<(PeerState from, PeerState to, int ms)>();
            ulong sequence = 0, counter = 0;
            for (int ms = 0; ms <= 700; ms += 8)
            {
                // 0〜96ms は送り、104〜496ms は送り手のプロセスごと止まる。止まっている間は counter も進まないので、
                // 504ms の最初のパケットは止まる前と同じ counter を運ぶ。そのあとは counter が進む。
                if (ms <= 96 || ms >= 504)
                {
                    if (ms <= 96 || ms > 504) counter++;
                    tracker.Receive(PeerA, Packet(0, 1, ++sequence, counter, 8), ms / 1000.0);
                }
                tracker.Evaluate(ms / 1000.0, changes);
                foreach (var c in changes) seen.Add((c.Previous, c.Current, ms));
                changes.Clear();
            }
            var expected = new[] { (PeerState.Lost, PeerState.Alive, 0), (PeerState.Alive, PeerState.Lost, 200), (PeerState.Lost, PeerState.Alive, 504) };
            Check(seen.SequenceEqual(expected), "transitions " + string.Join(", ", seen));
        });

        Test("heartbeat tracker extends thresholds for slow senders", () =>
        {
            var tracker = new PeerTracker(0.1, null);
            var changes = new List<PeerChangedEventArgs>();
            for (int i = 0; i <= 5; i++)
            {
                tracker.Receive(PeerA, Packet(0, 1, (ulong)i + 1, 0, 1000), i);
                tracker.Evaluate(i, changes);
                tracker.Evaluate(i + 0.5, changes);
            }
            Check(changes.Count == 1 && Is(changes[0], PeerState.Lost, PeerState.Alive), "Alive between packets 1 s apart");
            changes.Clear();
            tracker.Evaluate(5 + 2.9, changes);
            Check(changes.Count == 0, "still Alive 2.9 s after the last packet");
            tracker.Evaluate(5 + 3.1, changes);
            Check(changes.Count == 1 && Is(changes[0], PeerState.Alive, PeerState.Lost), "Lost 3.1 s after the last packet");
        });

        Test("heartbeat tracker extends the stall threshold for slow senders", () =>
        {
            var tracker = new PeerTracker(0.1, 0.1);
            var changes = new List<PeerChangedEventArgs>();
            var seen = new List<(PeerState from, PeerState to, int tenths)>();
            // 1秒ごとのパケット。0〜5秒は counter が毎回進み、6〜12秒は止まる。0.1秒ごとに判定する。
            for (int tenths = 0; tenths <= 120; tenths++)
            {
                if (tenths % 10 == 0)
                {
                    int second = tenths / 10;
                    tracker.Receive(PeerA, Packet(0, 1, (ulong)second + 1, (ulong)Math.Min(second, 5), 1000), tenths / 10.0);
                }
                tracker.Evaluate(tenths / 10.0, changes);
                foreach (var c in changes) seen.Add((c.Previous, c.Current, tenths));
                changes.Clear();
            }
            // counter は5秒に止まった。8.0秒はちょうど3秒で、まだ Stalled にしない。
            var expected = new[] { (PeerState.Lost, PeerState.Alive, 0), (PeerState.Alive, PeerState.Stalled, 81) };
            Check(seen.SequenceEqual(expected), "transitions " + string.Join(", ", seen));
        });

        Test("heartbeat monitor options", () =>
        {
            Throws<ArgumentOutOfRangeException>(() => new HeartbeatMonitorOptions { LostAfter = TimeSpan.FromMilliseconds(1) }, "LostAfter 1 ms");
            Throws<ArgumentOutOfRangeException>(() => new HeartbeatMonitorOptions { LostAfter = TimeSpan.FromMinutes(2) }, "LostAfter 2 min");
            Throws<ArgumentOutOfRangeException>(() => new HeartbeatMonitorOptions { StallAfter = TimeSpan.FromMilliseconds(1) }, "StallAfter 1 ms");
            Throws<ArgumentOutOfRangeException>(() => new HeartbeatMonitorOptions { StallAfter = TimeSpan.FromMinutes(2) }, "StallAfter 2 min");
            var defaults = new HeartbeatMonitorOptions { StallAfter = null };
            Check(defaults.StallAfter == null && defaults.LostAfter == TimeSpan.FromMilliseconds(100), "defaults and disabled stall");
            var sixty = HeartbeatMonitorOptions.ForFrameRate(60);
            Check(Math.Abs(sixty.LostAfter.TotalMilliseconds - 50) <= 0.01 && Math.Abs(sixty.StallAfter!.Value.TotalMilliseconds - 50) <= 0.01, "60 fps");
            var thirty = HeartbeatMonitorOptions.ForFrameRate(30);
            Check(thirty.LostAfter == TimeSpan.FromMilliseconds(100) && thirty.StallAfter == TimeSpan.FromMilliseconds(100), "30 fps");
            Throws<ArgumentOutOfRangeException>(() => HeartbeatMonitorOptions.ForFrameRate(0), "0 fps");
            Throws<ArgumentOutOfRangeException>(() => HeartbeatMonitorOptions.ForFrameRate(double.NaN), "NaN fps");
            Throws<ArgumentOutOfRangeException>(() => HeartbeatMonitorOptions.ForFrameRate(60, frames: 0), "0 frames");
        });

        Test("heartbeat monitor does not allocate per received packet", () =>
        {
            using var monitor = HeartbeatMonitor.Start(new IPEndPoint(IPAddress.Loopback, 0));
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(monitor.LocalEndpoint);
            var buffer = new byte[HeartbeatPacket.Size];
            ulong sequence = 0;
            void SendBurst(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    sequence++;
                    // 間隔を1秒と書き、間を置いても Lost・Stalled にならない（イベントで確保しない）ようにする。
                    new HeartbeatPacket(0, 1, sequence, sequence, 0, 1000).Write(buffer);
                    socket.Send(buffer, 0, HeartbeatPacket.Size, SocketFlags.None);
                    // 受信バッファーがあふれないよう、ときどき間を置く。
                    if (i % 50 == 49) Thread.Sleep(1);
                }
                Thread.Sleep(200);
            }
            // 相手の追加と Lost -> Alive のイベントは最初だけ確保するので、測る前に済ませる。
            SendBurst(50);
            const int Count = 1000;
            // 受信は別スレッドなので、プロセス全体の確保量で測る。判定スレッドは状態が変わらない間は確保しない。
            // ほかのスレッド（実行環境）がたまに確保するので、3回測って最小の回で判定する。パケットごとの確保なら毎回出る。
            var rounds = new long[3];
            for (int round = 0; round < rounds.Length; round++)
            {
                long before = GC.GetTotalAllocatedBytes(precise: true);
                SendBurst(Count);
                rounds[round] = GC.GetTotalAllocatedBytes(precise: true) - before;
            }
            var peer = monitor.Peers.Single();
            Check(peer.Sequence == sequence && peer.LostPackets == 0, $"received all packets (sequence {peer.Sequence}, lost {peer.LostPackets})");
            long allocated = rounds.Min();
            Console.WriteLine($"INFO monitor receive allocated {string.Join(" / ", rounds)} bytes for {Count} packets per round (min {allocated / (double)Count:F2} B/packet)");
            // .NET 8 での実測は1000パケットで数十バイト。1パケットあたり2バイトまでを許す（直す前は約145バイト）。
            Check(allocated <= Count * 2, $"allocated {allocated} bytes for {Count} packets");
        });

        Test("heartbeat monitor follows a sender over loopback", () =>
        {
            var monitor = HeartbeatMonitor.Start(new IPEndPoint(IPAddress.Loopback, 0),
                new HeartbeatMonitorOptions { LostAfter = TimeSpan.FromMilliseconds(150), StallAfter = TimeSpan.FromMilliseconds(150) });
            var events = new List<(PeerChangedEventArgs change, long at)>();
            monitor.PeerChanged += (_, _) => throw new InvalidOperationException("a failing handler must not stop the monitor");
            monitor.PeerChanged += (_, e) => { lock (events) events.Add((e, Stopwatch.GetTimestamp())); };
            int next = 0;
            (PeerChangedEventArgs change, long at) Next(string message)
            {
                var watch = Stopwatch.StartNew();
                while (true)
                {
                    lock (events) if (events.Count > next) return events[next++];
                    Check(watch.ElapsedMilliseconds < 1000, message);
                    Thread.Sleep(1);
                }
            }

            var senderOptions = new HeartbeatSenderOptions { Interval = TimeSpan.FromMilliseconds(8), Channel = 3 };
            var sender = HeartbeatSender.Start(new[] { monitor.LocalEndpoint }, senderOptions);
            bool ticking = true, running = true;
            var ticker = new Thread(() =>
            {
                while (Volatile.Read(ref running))
                {
                    if (Volatile.Read(ref ticking)) Volatile.Read(ref sender).Tick();
                    Thread.Sleep(5);
                }
            }) { IsBackground = true };
            ticker.Start();
            try
            {
                var first = Next("Alive within 1 s").change;
                Check(Is(first, PeerState.Lost, PeerState.Alive) && !first.Restarted, "Lost -> Alive");
                Check(first.Peer.Address.Equals(IPAddress.Loopback) && first.Peer.Channel == 3 && first.Peer.Instance == sender.Instance, "peer identity");

                Volatile.Write(ref ticking, false);
                Check(Is(Next("Stalled within 1 s").change, PeerState.Alive, PeerState.Stalled), "Alive -> Stalled");
                Volatile.Write(ref ticking, true);
                Check(Is(Next("Alive again within 1 s").change, PeerState.Stalled, PeerState.Alive), "Stalled -> Alive");

                long disposedAt = Stopwatch.GetTimestamp();
                sender.Dispose();
                var lost = Next("Lost within 1 s");
                // counterが最後に変わったのは最後のパケットより前なので、Lostの直前にStalledを経ることがある。
                if (Is(lost.change, PeerState.Alive, PeerState.Stalled)) lost = Next("Lost after Stalled within 1 s");
                double lostMs = (lost.at - disposedAt) * 1000.0 / Stopwatch.Frequency;
                Check(lost.change.Current == PeerState.Lost && lost.change.Previous != PeerState.Lost, $"{lost.change.Previous} -> {lost.change.Current}, expected -> Lost");
                Check(lostMs >= 130 && lostMs <= 400, $"Lost {lostMs:F1} ms after the sender stopped");

                Volatile.Write(ref sender, HeartbeatSender.Start(new[] { monitor.LocalEndpoint }, senderOptions));
                var back = Next("Alive after restart within 1 s").change;
                Check(Is(back, PeerState.Lost, PeerState.Alive) && back.Restarted && back.Peer.Instance == sender.Instance, "Lost -> Alive with Restarted");

                Thread.Sleep(100);
                var peers = monitor.Peers;
                Check(peers.Count == 1 && peers[0].State == PeerState.Alive, "one Alive peer");
                ulong counter = peers[0].Counter;
                Thread.Sleep(100);
                Check(monitor.Peers[0].Counter > counter, "counter advances");
                lock (events) Check(events.Count == next, "no unexpected events: " + string.Join(", ", events.Skip(next).Select(e => $"{e.change.Previous}->{e.change.Current}")));
            }
            finally
            {
                Volatile.Write(ref running, false);
                ticker.Join();
                sender.Dispose();
                monitor.Dispose();
                monitor.Dispose();
            }
            Check(monitor.Completion.Wait(2000), "completion finishes");
            Check(monitor.Completion.Status == TaskStatus.RanToCompletion, "completion succeeded");
            Check(monitor.Peers.Count == 1, "Peers keeps the last snapshot after Dispose");
        });

        return Task.FromResult(passed);
    }

    // 文書用のアドレス（RFC 5737）。
    static readonly IPAddress PeerA = IPAddress.Parse("192.0.2.10");

    static HeartbeatPacket Packet(ushort channel, ulong instance, ulong sequence, ulong counter, ushort intervalMilliseconds)
        => new HeartbeatPacket(channel, instance, sequence, counter, 0, intervalMilliseconds);

    static bool Is(PeerChangedEventArgs change, PeerState previous, PeerState current)
        => change.Previous == previous && change.Current == current;
}
