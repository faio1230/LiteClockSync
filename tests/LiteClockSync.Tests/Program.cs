using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LiteClockSync;

int passed = 0;
void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
void Near(double actual, double expected, double tolerance, string message) => Check(Math.Abs(actual - expected) <= tolerance, $"{message}: {actual} != {expected}");
void Test(string name, Action test) { test(); Console.WriteLine("PASS " + name); passed++; }
async Task AsyncTest(string name, Func<Task> test) { await test(); Console.WriteLine("PASS " + name); passed++; }
void Feed(ClockModel m, ulong session, double local, double offset, double drift = 0, double outbound = .001, double inbound = .001)
{
    double host(double t) => offset + t * (1 + drift);
    Check(m.Add(session, local, host(local + outbound), host(local + outbound + .0002), local + outbound + .0002 + inbound), "sample rejected");
}
async Task Until(Func<bool> condition, int milliseconds = 5000)
{
    var watch = Stopwatch.StartNew();
    while (!condition()) { Check(watch.ElapsedMilliseconds < milliseconds, "wait timed out"); await Task.Delay(20); }
}

Test("wire golden vector, endian and validation", () =>
{
    var p = new Packet(2, 0x0102030405060708, 9, 10, 11, 12);
    var b = p.Encode();
    Check(Convert.ToHexString(b) == "4C4353500102000001020304050607080000000000000009000000000000000A000000000000000B000000000000000C", "wire vector");
    Check(Packet.TryDecode(b, out var decoded) && decoded.Sequence == p.Sequence && decoded.T3 == 12, "decode");
    foreach (var length in new[] { 0, 47, 49, 1024 }) Check(!Packet.TryDecode(new byte[length], out _), "length");
    foreach (var index in new[] { 0, 4, 5, 6, 7 }) { var bad = (byte[])b.Clone(); bad[index] = 99; Check(!Packet.TryDecode(bad, out _), "header"); }
    Check(!Packet.TryDecode(new Packet(1, 1, 9, 1).Encode(), out _), "request session");
    Check(!Packet.TryDecode(new Packet(2, 1, 0, 1).Encode(), out _), "response session");
    Check(!Packet.TryDecode(new Packet(2, 1, 1, 1, 3, 2).Encode(), out _), "backward server time");
});
Test("offset and server processing delay cancellation", () =>
{
    var m = new ClockModel(4);
    Check(!m.Ready, "premature sync");
    for (int i = 0; i < 4; i++) Feed(m, 1, i, 12);
    Near(m.Read(4), 16, 1e-9, "offset");
    Near(m.LastRtt, .002, 1e-9, "network rtt");
});
Test("frequency estimate and long holdover extrapolation", () =>
{
    var m = new ClockModel(4);
    for (int i = 0; i < 120; i++) Feed(m, 1, i, 100, .0001);
    Near(m.Drift, .0001, 1e-9, "100ppm drift");
    Near(m.Read(180), 100 + 180 * 1.0001, .0001, "holdover");
});
Test("outliers, invalid values and path asymmetry", () =>
{
    var m = new ClockModel(2);
    Feed(m, 1, 1, 10); Feed(m, 1, 2, 10);
    Check(!m.Add(1, 3, 13.2, 13.2, 3.201), "queued outlier");
    Check(!m.Add(1, double.NaN, 0, 0, 1), "NaN");
    Check(!m.Add(1, 3, 13, 14, 3.1), "negative RTT");
    var asymmetric = new ClockModel(2);
    Feed(asymmetric, 1, 1, 10, outbound: .003); Feed(asymmetric, 1, 2, 10, outbound: .003);
    Near(asymmetric.Read(3), 13.001, 1e-9, "expected asymmetric bias");
});
Test("phase correction is continuous and host restart reacquires", () =>
{
    var m = new ClockModel(2);
    Feed(m, 1, 1, 10); Feed(m, 1, 2, 10);
    double previous = m.Read(3);
    Feed(m, 1, 3, 9.99);
    Check(m.Read(3.003) >= previous, "clock went backward");
    Feed(m, 2, 4, -3);
    Check(!m.Ready && m.Session == 2, "restart not detected");
    Feed(m, 2, 5, -3);
    Near(m.Read(6), 3, 1e-9, "new session epoch");
});
Test("options validation", () =>
{
    try { new ClientOptions { PollInterval = TimeSpan.Zero }.Validate(); throw new Exception("accepted zero interval"); }
    catch (ArgumentOutOfRangeException) { }
});
Test("holdover does not continue phase slewing forever", () =>
{
    var m = new ClockModel(2);
    Feed(m, 1, 1, 10); Feed(m, 1, 2, 10); Feed(m, 1, 3, 10.003);
    Check(m.PhaseCorrection > 0, "phase correction not exercised");
    double a = m.Read(30), b = m.Read(90);
    Near(b - a, 60, 1e-9, "phase correction leaked into long holdover");
});
Test("Wi-Fi-like jitter and intermittent queue spikes (simulation)", () =>
{
    var random = new Random(1588);
    var m = new ClockModel(4);
    double worst = 0;
    for (int i = 0; i < 400; i++)
    {
        double local = i * .25;
        double outbound = .001 + random.NextDouble() * .003 + (i % 13 == 0 ? .04 : 0);
        double inbound = .001 + random.NextDouble() * .003;
        double host(double t) => 15 + t * 1.00008;
        m.Add(1, local, host(local + outbound), host(local + outbound + .0002), local + outbound + .0002 + inbound);
        if (i > 80) worst = Math.Max(worst, Math.Abs(m.Read(local + .1) - host(local + .1)));
    }
    Check(m.Rejected > 10 && m.Accepted > 250, "queue filtering");
    Check(worst < .005, $"simulated error {worst} >5ms");
    Console.WriteLine($"  synthetic known-truth max error={worst * 1000:F3}ms, accepted={m.Accepted}, rejected={m.Rejected}");
});
await AsyncTest("ignore mismatched sequence, timestamp and sender", async () =>
{
    using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var outsider = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var client = LiteClockSyncClient.Connect((IPEndPoint)server.Client.LocalEndPoint!, new ClientOptions
    { PollInterval = TimeSpan.FromMilliseconds(40), ResponseTimeout = TimeSpan.FromMilliseconds(150), MinimumSamples = 2 });
    using var deadline = new CancellationTokenSource(5000);
    try
    {
        for (int round = 0; round < 2; round++)
        {
            var req = await server.ReceiveAsync(deadline.Token);
            Check(Packet.TryDecode(req.Buffer, out var p), "request decode");
            var badSequence = new Packet(2, p.Sequence + 1, 99, p.T1, 1, 1).Encode();
            var badT1 = new Packet(2, p.Sequence, 99, p.T1 + 1, 1, 1).Encode();
            var good = new Packet(2, p.Sequence, 99, p.T1, 1, 1).Encode();
            await server.SendAsync(badSequence, req.RemoteEndPoint, deadline.Token);
            await server.SendAsync(badT1, req.RemoteEndPoint, deadline.Token);
            await outsider.SendAsync(good, req.RemoteEndPoint, deadline.Token);
            await Task.Delay(30, deadline.Token);
            Check(client.Clock.Status.AcceptedSamples == 0, "unmatched reply accepted");
        }
        for (int round = 0; round < 2; round++)
        {
            var req = await server.ReceiveAsync(deadline.Token);
            Check(Packet.TryDecode(req.Buffer, out var p), "request decode");
            var good = new Packet(2, p.Sequence, 99, p.T1, p.T1, p.T1).Encode();
            await server.SendAsync(good, req.RemoteEndPoint, deadline.Token);
        }
        await client.WaitForSyncAsync(deadline.Token);
        Check(client.Clock.TryRead(out _, out var status) && status.SessionId == 99, "atomic read");
    }
    finally { client.Dispose(); await client.Completion.WaitAsync(TimeSpan.FromSeconds(2)); }
});
await AsyncTest("loopback, malformed traffic, holdover and host restart", async () =>
{
    var host = LiteClockSyncHost.Start(new IPEndPoint(IPAddress.Loopback, 0));
    var endpoint = host.LocalEndpoint;
    using var client = LiteClockSyncClient.Connect(endpoint, new ClientOptions { PollInterval = TimeSpan.FromMilliseconds(40), ResponseTimeout = TimeSpan.FromMilliseconds(150), StaleAfter = TimeSpan.FromMilliseconds(400) });
    try
    {
        using (var noise = new UdpClient()) { var b = new byte[500]; await noise.SendAsync(b, b.Length, endpoint); }
        using var timeout = new CancellationTokenSource(5000);
        await client.WaitForSyncAsync(timeout.Token);
        Check(client.Clock.Status.SessionId == host.SessionId, "session mismatch");
        var errors = new List<double>();
        for (int i = 0; i < 100; i++)
        {
            double before = host.Now, actual = client.Clock.Now, after = host.Now;
            errors.Add(Math.Abs(actual - (before + after) / 2));
            await Task.Delay(5);
        }
        Console.WriteLine($"  loopback median={errors.Order().ElementAt(50) * 1000:F3}ms max={errors.Max() * 1000:F3}ms (same machine only)");
        Check(errors.Max() < .1, "loopback gross error >100ms");
        ulong oldSession = host.SessionId;
        host.Dispose(); await host.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        await Until(() => client.Clock.Status.State == SyncState.Holdover);
        double previous = client.Clock.Now;
        await Task.Delay(20); Check(client.Clock.Now > previous, "holdover stopped");
        host = LiteClockSyncHost.Start(endpoint);
        await Until(() => client.Clock.Status.SessionId != oldSession && client.Clock.Status.State == SyncState.Synchronized);
        Check(client.Clock.Now < 2, "host epoch did not reset");
    }
    finally
    {
        client.Dispose(); host.Dispose();
        await Task.WhenAll(client.Completion, host.Completion).WaitAsync(TimeSpan.FromSeconds(2));
    }
    Check(client.Clock.Status.State == SyncState.Stopped, "stopped status");
});
await AsyncTest("no server, cancellation, repeated disposal", async () =>
{
    using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var client = LiteClockSyncClient.Connect((IPEndPoint)sink.Client.LocalEndPoint!);
    using var timeout = new CancellationTokenSource(200);
    try { await client.WaitForSyncAsync(timeout.Token); throw new Exception("unexpected sync"); }
    catch (OperationCanceledException) { }
    Check(client.Clock.Status.State == SyncState.Acquiring, "no server state");
    client.Dispose(); client.Dispose();
    await client.Completion.WaitAsync(TimeSpan.FromSeconds(2));
    try { _ = client.Clock.Now; throw new Exception("disposed clock readable"); }
    catch (ObjectDisposedException) { }
});
passed += await TimelineTests.RunAsync();
passed += await HeartbeatTests.RunAsync();
passed += await RedundancyTests.RunAsync();
Console.WriteLine($"All {passed} tests passed.");
