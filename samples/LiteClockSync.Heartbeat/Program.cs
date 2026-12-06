using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using LiteClockSync.Heartbeat;

// send: one machine announces that it is running. watch: another shows Alive / Stalled / Lost for each sender.
// measure: times the send interval and the CPU it costs. The demo only shows states; it never switches anything.
int defaultPort = HeartbeatSender.DefaultPort;
string usage = "send <target[,target...]> [intervalMs=8] [fps=60] [channel=0]\n" +
    "watch [listen-ip=0.0.0.0] [lostMs=100] [stallMs=100] [expected-ip,...]   stallMs 0 turns Stalled off\n" +
    "measure <target> [intervalMs=8] [seconds=10]\n" +
    $"A target or listen address is IP or IP:port (default port {defaultPort}, UDP).\n" +
    "send keys: S pauses/resumes Tick (the watcher then shows Stalled), Q or Ctrl+C quits. watch and measure: Ctrl+C quits.";

if (args.Length == 0)
{
    Console.WriteLine(usage);
    return 1;
}
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
// Times in the output are seconds since the start of this program.
var started = Stopwatch.StartNew();
try
{
    switch (args[0])
    {
        case "send":
            if (args.Length < 2 || args.Length > 5) throw new ArgumentException("send takes <target[,target...]> [intervalMs] [fps] [channel].");
            await RunSend(args[1].Split(',').Select(ParseEndpoint).ToArray(),
                ParseInt(Arg(2, "8"), "intervalMs", 1, 1000), ParseFps(Arg(3, "60")), (ushort)ParseInt(Arg(4, "0"), "channel", 0, ushort.MaxValue));
            break;
        case "watch":
            if (args.Length > 5) throw new ArgumentException("watch takes at most 4 arguments: [listen-ip] [lostMs] [stallMs] [expected-ip,...].");
            await RunWatch(ParseEndpoint(Arg(1, "0.0.0.0")), ParseInt(Arg(2, "100"), "lostMs", 3, 60000), ParseStallMs(Arg(3, "100")),
                args.Length > 4 ? args[4].Split(',').Select(ParseIp).ToArray() : Array.Empty<IPAddress>());
            break;
        case "measure":
            if (args.Length < 2 || args.Length > 4) throw new ArgumentException("measure takes <target> [intervalMs] [seconds].");
            await RunMeasure(ParseEndpoint(args[1]), ParseInt(Arg(2, "8"), "intervalMs", 1, 1000), ParseInt(Arg(3, "10"), "seconds", 1, 3600));
            break;
        default:
            throw new ArgumentException($"Unknown mode '{args[0]}'. Use send, watch or measure.");
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

string Arg(int index, string fallback) => args.Length > index ? args[index] : fallback;

async Task RunSend(IPEndPoint[] targets, int intervalMs, double fps, ushort channel)
{
    var sender = HeartbeatSender.Start(targets, new HeartbeatSenderOptions { Interval = TimeSpan.FromMilliseconds(intervalMs), Channel = channel });
    var ticker = new Ticker(sender, fps);
    try
    {
        Console.WriteLine($"Heartbeat sender: {string.Join(", ", targets.Select(t => t.ToString()))}, interval {intervalMs} ms, Tick at {fps:0.##} fps, channel {channel}");
        bool readKeys = !Console.IsInputRedirected;
        if (readKeys) Console.WriteLine("S pause/resume Tick, Q quit.");
        long line = 1;
        while (!cancel.IsCancellationRequested)
        {
            if (sender.Completion.IsCompleted) await sender.Completion;
            if (readKeys && HandleSendKeys(ticker)) break;
            if (started.Elapsed >= TimeSpan.FromSeconds(line))
            {
                Console.WriteLine($"{Stamp()}  sent {sender.PacketsSent}  counter {sender.Counter}  {(ticker.Paused ? "Tick paused" : "ticking")}");
                // A missed second is skipped, not caught up.
                line = Math.Max(line + 1, (long)started.Elapsed.TotalSeconds + 1);
            }
            await Pause(TimeSpan.FromMilliseconds(50));
        }
    }
    finally
    {
        ticker.Stop();
        sender.Dispose();
        await sender.Completion;
    }
}

// Returns true when the user asked to quit.
bool HandleSendKeys(Ticker ticker)
{
    while (Console.KeyAvailable)
    {
        switch (Console.ReadKey(intercept: true).Key)
        {
            case ConsoleKey.S:
                ticker.Paused = !ticker.Paused;
                Console.WriteLine(ticker.Paused
                    ? $"{Stamp()}  Tick paused: packets still go out, the counter stops (the watcher shows Stalled)."
                    : $"{Stamp()}  Tick resumed.");
                break;
            case ConsoleKey.Q:
                return true;
        }
    }
    return false;
}

async Task RunWatch(IPEndPoint listen, int lostMs, int stallMs, IPAddress[] expected)
{
    var options = new HeartbeatMonitorOptions
    {
        LostAfter = TimeSpan.FromMilliseconds(lostMs),
        StallAfter = stallMs == 0 ? null : TimeSpan.FromMilliseconds(stallMs),
    };
    var monitor = HeartbeatMonitor.Start(listen, options);
    try
    {
        monitor.PeerChanged += (_, e) =>
            Console.WriteLine($"{Stamp()}  {Name(e.Peer)}  {e.Previous} -> {e.Current}{(e.Restarted ? "  (sender restarted)" : "")}");
        foreach (var address in expected) monitor.Expect(address);
        Console.WriteLine($"Heartbeat watch: listening on {monitor.LocalEndpoint}, Lost after {lostMs} ms, " +
            $"{(stallMs == 0 ? "Stalled off" : $"Stalled after {stallMs} ms")} (each stretched to at least 3 x the sender's interval)");
        Console.WriteLine("Note: this demo only shows states; it does not switch anything.");
        bool hinted = false;
        long line = 1;
        while (!cancel.IsCancellationRequested)
        {
            // Task.Delay can end slightly early, so wait until the second has really passed.
            while (!cancel.IsCancellationRequested && started.Elapsed < TimeSpan.FromSeconds(line))
                await Pause(TimeSpan.FromSeconds(line) - started.Elapsed + TimeSpan.FromMilliseconds(1));
            if (cancel.IsCancellationRequested) break;
            if (monitor.Completion.IsCompleted) await monitor.Completion;
            var peers = monitor.Peers;
            if (peers.Count == 0) Console.WriteLine($"{Stamp()}  no peers yet");
            foreach (var peer in peers) Console.WriteLine($"{Stamp()}  {Name(peer)}  {Describe(peer)}");
            if (!hinted && started.Elapsed >= TimeSpan.FromSeconds(5) && !peers.Any(p => p.Seen))
            {
                hinted = true;
                int port = monitor.LocalEndpoint.Port;
                Console.Error.WriteLine($"Hint: no heartbeat has been received yet on UDP port {port}. " +
                    $"Check that the sender targets this PC's IP and port {port}, and that this PC's firewall allows inbound UDP on port {port}.");
            }
            line = Math.Max(line + 1, (long)started.Elapsed.TotalSeconds + 1);
        }
    }
    finally
    {
        monitor.Dispose();
        await monitor.Completion;
    }
}

async Task RunMeasure(IPEndPoint target, int intervalMs, int seconds)
{
    // A loopback target is received here. For any other target each packet is also sent to a loopback socket here,
    // so the numbers are the send-side intervals; how the packets arrive at the target is not measured.
    bool loopback = IPAddress.IsLoopback(target.Address);
    var loopbackAddress = target.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
    using var socket = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
    socket.Bind(loopback ? target : new IPEndPoint(loopbackAddress, 0));
    socket.ReceiveTimeout = 100;
    var local = (IPEndPoint)socket.LocalEndPoint!;
    var targets = loopback ? new[] { local } : new[] { target, local };
    Console.WriteLine(loopback
        ? $"Heartbeat measure: sending to and receiving on {local}, interval {intervalMs} ms, {seconds} s"
        : $"Heartbeat measure: sending to {target} and a loopback copy to {local}, interval {intervalMs} ms, {seconds} s");

    var recorder = new ArrivalRecorder(socket, seconds * 1000 / intervalMs + 1000);
    HeartbeatSender sender;
    TimeSpan cpu;
    double wallSeconds;
    try
    {
        var cpuStart = Process.GetCurrentProcess().TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        sender = HeartbeatSender.Start(targets, new HeartbeatSenderOptions { Interval = TimeSpan.FromMilliseconds(intervalMs) });
        recorder.Instance = sender.Instance;
        try
        {
            await Pause(TimeSpan.FromSeconds(seconds));
            if (sender.Completion.IsCompleted) await sender.Completion;
        }
        finally
        {
            sender.Dispose();
            await sender.Completion;
        }
        cpu = Process.GetCurrentProcess().TotalProcessorTime - cpuStart;
        wallSeconds = wall.Elapsed.TotalSeconds;
    }
    finally
    {
        // Stop the receive thread before the socket is disposed, also on an error path.
        recorder.Stop();
    }

    var arrivals = recorder.Arrivals;
    var intervals = new double[Math.Max(0, arrivals.Length - 1)];
    for (int i = 1; i < arrivals.Length; i++) intervals[i - 1] = (arrivals[i] - arrivals[i - 1]) * 1000.0 / Stopwatch.Frequency;
    Array.Sort(intervals);
    Console.WriteLine($"packets sent {sender.PacketsSent} ({targets.Length} target{(targets.Length == 1 ? "" : "s")}), timed {arrivals.Length}");
    string label = loopback ? "receive intervals" : "send intervals (timed on the loopback copy)";
    if (intervals.Length == 0) Console.WriteLine($"{label}: none (fewer than 2 packets timed)");
    else Console.WriteLine($"{label}: n={intervals.Length} mean={intervals.Average():F3} ms p50={Percentile(intervals, 0.50):F3} ms " +
        $"p99={Percentile(intervals, 0.99):F3} ms max={intervals[^1]:F3} ms");
    Console.WriteLine($"CPU: {cpu.TotalSeconds / wallSeconds * 100:F2}% of one core (whole process: sender, receiver, this program; {Environment.ProcessorCount} logical cores)");
    if (!loopback) Console.WriteLine("Note: arrival at the target is not measured here; run watch there to see its state.");
}

string Stamp() => $"{started.Elapsed.TotalSeconds,9:F3}s";

async Task Pause(TimeSpan wait)
{
    if (wait <= TimeSpan.Zero) return;
    try { await Task.Delay(wait, cancel.Token); }
    catch (OperationCanceledException) { }
}

static string Name(PeerStatus peer) => $"{peer.Address} ch{peer.Channel}";

static string Describe(PeerStatus peer) => peer.Seen
    ? $"{peer.State,-7}  counter {peer.Counter}  seq {peer.Sequence}  lost {peer.LostPackets}  interval {peer.IntervalMilliseconds} ms  " +
      $"last packet {peer.SecondsSinceLastPacket * 1000:F1} ms ago  status {peer.Status}"
    : $"{peer.State,-7}  (no packet yet)";

// Nearest-rank percentile of sorted values.
static double Percentile(double[] sorted, double q) => sorted[Math.Max(0, (int)Math.Ceiling(q * sorted.Length) - 1)];

static IPAddress ParseIp(string text) =>
    IPAddress.TryParse(text.Trim(), out var ip) ? ip : throw new ArgumentException($"Invalid IP address '{text}'.");

// IP or IP:port ([IPv6]:port). Without a port, or with port 0, the default port is used.
static IPEndPoint ParseEndpoint(string text)
{
    if (!IPEndPoint.TryParse(text.Trim(), out var endpoint)) throw new ArgumentException($"Invalid address '{text}'. Use IP or IP:port.");
    if (endpoint.Port == 0) endpoint.Port = HeartbeatSender.DefaultPort;
    return endpoint;
}

static int ParseInt(string text, string name, int min, int max) =>
    int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= min && value <= max
        ? value
        : throw new ArgumentException($"Invalid {name} '{text}'. Use a whole number from {min} to {max}.");

static int ParseStallMs(string text) => text == "0" ? 0 : ParseInt(text, "stallMs", 3, 60000);

static double ParseFps(string text) =>
    double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double fps) && fps >= 1 && fps <= 1000
        ? fps
        : throw new ArgumentException($"Invalid fps '{text}'. Use a number from 1 to 1000.");

// Calls Tick() at the frame rate from its own thread, the way a render loop calls it once per frame.
// Paused stops the calls, so packets keep going out with a counter that no longer moves.
sealed class Ticker
{
    private readonly HeartbeatSender sender;
    private readonly long period;
    private readonly ManualResetEventSlim stop = new ManualResetEventSlim(false);
    private readonly Thread thread;
    private volatile bool paused;

    public Ticker(HeartbeatSender sender, double fps)
    {
        this.sender = sender;
        period = Math.Max(1, (long)Math.Round(Stopwatch.Frequency / fps));
        thread = new Thread(Run) { IsBackground = true, Name = "Tick" };
        thread.Start();
    }

    public bool Paused { get => paused; set => paused = value; }

    public void Stop()
    {
        stop.Set();
        thread.Join();
    }

    private void Run()
    {
        long due = Stopwatch.GetTimestamp();
        while (true)
        {
            if (!paused) sender.Tick();
            due += period;
            long now = Stopwatch.GetTimestamp();
            if (due <= now) due = now + period;   // late: skip the missed frames instead of catching up
            if (stop.Wait((int)((due - now) * 1000 / Stopwatch.Frequency))) return;
        }
    }
}

// Receives heartbeat packets from one sender and stores the Stopwatch time each one arrived.
sealed class ArrivalRecorder
{
    private const int PacketSize = 40;
    private const uint Magic = 0x4C435348; // "LCSH"

    private readonly Socket socket;
    private readonly long[] arrivals;
    private readonly Thread thread;
    private volatile bool stop;
    private long instance;   // 0 until the sender is known; packets from other senders are ignored
    private int count;

    public ArrivalRecorder(Socket socket, int capacity)
    {
        this.socket = socket;
        arrivals = new long[capacity];
        thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Receive" };
        thread.Start();
    }

    public ulong Instance { set => Interlocked.Exchange(ref instance, unchecked((long)value)); }

    /// <summary>The arrival times. Read after <see cref="Stop"/>.</summary>
    public long[] Arrivals => arrivals[..count];

    public void Stop()
    {
        stop = true;
        thread.Join();
    }

    private void Run()
    {
        var buffer = new byte[64];
        while (!stop)
        {
            int length;
            try { length = socket.Receive(buffer); }
            catch (SocketException ex)
            {
                // A timeout only lets the loop check stop; other errors are skipped after a short wait.
                if (ex.SocketErrorCode != SocketError.TimedOut) Thread.Sleep(1);
                continue;
            }
            long now = Stopwatch.GetTimestamp();
            if (length != PacketSize || BinaryPrimitives.ReadUInt32BigEndian(buffer) != Magic) continue;
            if (unchecked((long)BinaryPrimitives.ReadUInt64BigEndian(buffer.AsSpan(8))) != Interlocked.Read(ref instance)) continue;
            if (count < arrivals.Length) arrivals[count++] = now;
        }
    }
}
