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

        return Task.FromResult(passed);
    }
}
