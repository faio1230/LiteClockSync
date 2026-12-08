using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using LiteClockSync;
using LiteClockSync.Timeline;

// The host plays a pseudo timecode; clients on the LAN show the same timecode from the shared clock.
string usage = "host [bind-ip=0.0.0.0] [start=01:00:00:00] [fps=30] [peer-ip] [primary|secondary]   fps: 24, 25, 30, 60, 29.97df\n" +
    "client <host-ip> [second-host-ip]\n" +
    "Host keys: Space play/stop, R back to start, Q or Ctrl+C quit. Client: Ctrl+C quits.\n" +
    "Ports: clock " + LiteClockSyncHost.DefaultPort + ", timeline " + TimelineHost.DefaultPort + " (UDP).\n" +
    "Two hosts back each other up when each names the other as peer-ip, for example:\n" +
    "  on 192.168.1.10: host 0.0.0.0 01:00:00:00 30 192.168.1.11 primary\n" +
    "  on 192.168.1.11: host 0.0.0.0 01:00:00:00 30 192.168.1.10 secondary\n" +
    "  clients:         client 192.168.1.10 192.168.1.11\n" +
    "Only the host in the Reference role can be controlled. When the current host stops, clients move to the other one;\n" +
    "they do not move back automatically when the original host returns.";

if (args.Length == 0)
{
    Console.WriteLine(usage);
    return 1;
}
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
// On a terminal the line is rewritten about 30 times a second; redirected output gets one line per second.
bool rewriteLine = !Console.IsOutputRedirected;
var interval = TimeSpan.FromMilliseconds(rewriteLine ? 33 : 1000);
// Redirected output: line N is due N intervals after this point, so the print time does not drift.
var pace = Stopwatch.StartNew();
long lineNumber = 0;
// The status line is padded to this width; two-host runs show more and set it wider.
int lineWidth = 48;
// Library events arrive on library threads. They are queued here and printed by the status loop, between status lines.
var events = new ConcurrentQueue<string>();
try
{
    if (args[0] == "host")
    {
        if (args.Length > 6) throw new ArgumentException("host takes at most 5 arguments: [bind-ip] [start] [fps] [peer-ip] [primary|secondary].");
        if (args.Length > 4 && IsHostRank(args[4])) throw new ArgumentException($"'{args[4]}' needs a peer-ip before it.");
        var ip = ParseIp(args.Length > 1 ? args[1] : "0.0.0.0");
        var rate = ParseRate(args.Length > 3 ? args[3] : "30");
        long startFrame = ParseStart(args.Length > 2 ? args[2] : "01:00:00:00", rate);
        IPAddress? peer = args.Length > 4 ? ParseIp(args[4]) : null;
        bool secondary = args.Length > 5 && ParseRank(args[5]);
        await RunHost(ip, rate, startFrame, peer, secondary);
    }
    else if (args[0] == "client")
    {
        if (args.Length < 2 || args.Length > 3) throw new ArgumentException("client requires <host-ip> and accepts an optional [second-host-ip].");
        await RunClient(args.Skip(1).Select(ParseIp).ToArray());
    }
    else throw new ArgumentException($"Unknown mode '{args[0]}'. Use host or client.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

async Task RunHost(IPAddress ip, FrameRate rate, long startFrame, IPAddress? peer, bool secondary)
{
    var clockEndpoint = new IPEndPoint(ip, LiteClockSyncHost.DefaultPort);
    var clock = peer == null
        ? LiteClockSyncHost.Start(clockEndpoint)
        : LiteClockSyncHost.Start(clockEndpoint, new HostOptions { Peer = new IPEndPoint(peer, LiteClockSyncHost.DefaultPort), Secondary = secondary });
    TimelineHost? timeline = null;
    try
    {
        var timelineEndpoint = new IPEndPoint(ip, TimelineHost.DefaultPort);
        timeline = peer == null
            ? TimelineHost.Start(clock, timelineEndpoint, rate, startFrame)
            : TimelineHost.Start(clock, timelineEndpoint, new IPEndPoint(peer, TimelineHost.DefaultPort), rate, startFrame);
        Console.WriteLine($"Timecode host: clock {clock.LocalEndpoint}, timeline {timeline.LocalEndpoint}");
        if (peer != null)
        {
            lineWidth = 72;
            Console.WriteLine($"Peer host: {peer}. This host is {(secondary ? "secondary" : "primary")}. Looking for the peer before serving.");
            clock.RoleChanged += (_, e) => events.Enqueue(e.IsFirst
                ? $"Role: {e.Current}."
                : e.Previous == e.Current ? $"Role: {e.Current}, clock session changed." : $"Role: {e.Previous} -> {e.Current}.");
            clock.PeerConflict += (_, _) => events.Enqueue("Peer conflict: both hosts have the same primary/secondary setting. Give one of them 'secondary'.");
            timeline.WritableChanged += (_, writable) => events.Enqueue(writable ? "This host can now be controlled." : "This host now mirrors its peer and cannot be controlled.");
        }
        PrintNotice(peer != null);
        bool readKeys = !Console.IsInputRedirected;
        if (readKeys) Console.WriteLine("Space play/stop, R back to start, Q quit.");
        // Without keys the host plays by itself, but only when it starts as the reference: a host that starts by following keeps its peer's state.
        bool autoPlay = !readKeys;
        while (!cancel.IsCancellationRequested)
        {
            if (clock.Completion.IsCompleted) await clock.Completion;
            if (timeline.Completion.IsCompleted) await timeline.Completion;
            if (readKeys && HandleKeys(timeline, startFrame)) break;
            bool ready = clock.TryRead(out _, out _, out var role);
            if (autoPlay && ready)
            {
                if (role != HostRole.Reference) autoPlay = false;
                else if (timeline.IsWritable) { autoPlay = false; TryControl(timeline.Play); }
            }
            string line = timeline.TryRead(out var position)
                ? $"{position}  {(position.Playing ? "PLAY" : "STOP")}  {Label(position.Rate)}  clients {timeline.ClientCount}"
                : $"--:--:--:--  {Label(rate)}  clients {timeline.ClientCount}";
            if (peer != null) line += $"  {(ready ? role.ToString() : "Probing")}  {(timeline.IsWritable ? "writable" : "read-only")}";
            PrintEvents();
            Show(line);
            await Delay();
        }
    }
    finally
    {
        if (rewriteLine) Console.WriteLine();
        if (timeline != null) { timeline.Dispose(); await timeline.Completion; }
        clock.Dispose(); await clock.Completion;
        PrintEvents();
    }
}

async Task RunClient(IPAddress[] ips)
{
    var clock = ips.Length == 1
        ? LiteClockSyncClient.Connect(new IPEndPoint(ips[0], LiteClockSyncHost.DefaultPort))
        : LiteClockSyncClient.Connect(ips.Select(a => new IPEndPoint(a, LiteClockSyncHost.DefaultPort)));
    TimelineClient? timeline = null;
    try
    {
        timeline = ips.Length == 1
            ? TimelineClient.Connect(clock, new IPEndPoint(ips[0], TimelineHost.DefaultPort))
            : TimelineClient.Connect(clock, ips.Select(a => new IPEndPoint(a, TimelineHost.DefaultPort)));
        string hostList = string.Join(" and ", ips.Select(a => a.ToString()));
        Console.WriteLine($"Timecode client: host {hostList}, clock port {LiteClockSyncHost.DefaultPort}, timeline port {TimelineHost.DefaultPort}");
        if (ips.Length > 1)
        {
            lineWidth = 72;
            clock.CurrentHostChanged += (_, e) => events.Enqueue($"Current host: {e.Previous.Address} -> {e.Current.Address}" +
                (e.SameSession ? " (same clock session)." : " (different clock session)."));
        }
        PrintNotice(ips.Length > 1);
        var since = Stopwatch.StartNew();
        bool synchronized = false, hinted = false;
        while (!cancel.IsCancellationRequested)
        {
            if (clock.Completion.IsCompleted) await clock.Completion;
            if (timeline.Completion.IsCompleted) await timeline.Completion;
            bool readable = timeline.TryRead(out var position, out var status);
            synchronized |= readable;
            string line = readable
                ? $"{position}  {(position.Playing ? "PLAY" : "STOP")}  {status.State}  {Label(position.Rate)}"
                : $"--:--:--:--  {status.State}";
            if (ips.Length > 1)
            {
                // "host 1" is the first host given on the command line. The other candidate is polled less often, so it can lag by a second.
                var hosts = clock.Hosts;
                int current = clock.CurrentHostIndex;
                int other = 1 - current;
                line += $"  host {current + 1}  host {other + 1} {(hosts[other].Responding ? "responding" : "not responding")}";
            }
            if (!synchronized && !hinted && since.Elapsed >= TimeSpan.FromSeconds(5))
            {
                hinted = true;
                Hint(NoSyncHint(hostList, clock.Clock.Status, status));
            }
            PrintEvents();
            Show(line);
            await Delay();
        }
    }
    finally
    {
        if (rewriteLine) Console.WriteLine();
        if (timeline != null) { timeline.Dispose(); await timeline.Completion; }
        clock.Dispose(); await clock.Completion;
        PrintEvents();
    }
}

// Returns true when the user asked to quit.
bool HandleKeys(TimelineHost timeline, long startFrame)
{
    while (Console.KeyAvailable)
    {
        switch (Console.ReadKey(intercept: true).Key)
        {
            case ConsoleKey.Spacebar:
                TryControl(() => { if (timeline.Playing) timeline.Stop(); else timeline.Play(); });
                break;
            case ConsoleKey.R:
                TryControl(() => timeline.Locate(startFrame));
                break;
            case ConsoleKey.Q:
                return true;
        }
    }
    return false;
}

// A host that mirrors its peer refuses control; that is reported as one line instead of an error.
void TryControl(Action action)
{
    try { action(); }
    catch (InvalidOperationException) { events.Enqueue("This host cannot be controlled now; control the host in the Reference role."); }
}

// The loop runs once per interval, so redirected output gets one line per pass.
// The padding covers the longest line of either mode: host "01:00:00;00  PLAY  29.97fps DF  clients 256" (43),
// client "01:00:00;00  PLAY  Freewheel  29.97fps DF" (41). Two-host runs add up to 22 (host "  Following  read-only")
// or 30 (client "  host 1  host 2 not responding") characters and use 72.
void Show(string line)
{
    if (rewriteLine) Console.Write("\r" + line.PadRight(lineWidth));
    else Console.WriteLine(line);
}

// Event lines go to stdout between status lines. On a terminal each one overwrites the status line and ends it,
// so the next status line starts below it.
void PrintEvents()
{
    while (events.TryDequeue(out var text))
    {
        if (rewriteLine) Console.WriteLine("\r" + text.PadRight(lineWidth));
        else Console.WriteLine(text);
    }
}

// Hints go to stderr. On a terminal the status line is ended first so the hint is not overwritten.
void Hint(string text)
{
    if (rewriteLine && !Console.IsErrorRedirected) Console.WriteLine();
    Console.Error.WriteLine(text);
}

async Task Delay()
{
    var wait = interval;
    if (!rewriteLine)
    {
        // Wait for the next deadline that is still ahead; a missed one is skipped, not caught up.
        lineNumber = Math.Max(lineNumber + 1, pace.Elapsed.Ticks / interval.Ticks + 1);
        wait = TimeSpan.FromTicks(Math.Max(0, lineNumber * interval.Ticks - pace.Elapsed.Ticks));
    }
    try { await Task.Delay(wait, cancel.Token); }
    catch (OperationCanceledException) { }
}

// Not synchronized after 5 s. Received replies tell "nothing arrives" apart from "replies arrive but no sync yet".
static string NoSyncHint(string hosts, ClockStatus clock, TimelineStatus timeline)
{
    int clockPort = LiteClockSyncHost.DefaultPort, timelinePort = TimelineHost.DefaultPort;
    bool clockReplied = clock.AcceptedSamples + clock.RejectedSamples > 0;
    bool timelineReplied = !double.IsPositiveInfinity(timeline.SecondsSinceHost);
    string silent = !clockReplied && !timelineReplied ? $"port {clockPort} (clock) or {timelinePort} (timeline)"
        : !clockReplied ? $"port {clockPort} (clock)"
        : !timelineReplied ? $"port {timelinePort} (timeline)"
        : "";
    if (silent.Length > 0)
        return $"Hint: no response has been received from the host {hosts} yet on UDP {silent}. " +
            $"Check the host IP, and that the host's firewall allows inbound UDP on ports {clockPort} and {timelinePort}.";
    return $"Hint: the host is answering, but the timecode has not synchronized after 5 s " +
        $"(clock {clock.State}, accepted={clock.AcceptedSamples} rejected={clock.RejectedSamples}). This can happen on a slow or congested network.";
}

void PrintNotice(bool twoHosts)
{
    Console.WriteLine("Note: this demo shows the shared timecode; it does not measure synchronization accuracy.");
    if (!twoHosts) return;
    Console.WriteLine("Note: two hosts: each names the other as peer-ip, one primary and one secondary " +
        "(host 0.0.0.0 01:00:00:00 30 <other-host-ip> primary|secondary), and clients list both (client <host-1-ip> <host-2-ip>).");
    Console.WriteLine("Note: after a failover, clients stay on the other host; they do not switch back automatically when the original host returns.");
}

static string Label(FrameRate rate) => rate.DropFrame
    ? rate.FramesPerSecond.ToString("0.##", CultureInfo.InvariantCulture) + "fps DF"
    : rate.NominalFramesPerSecond + "fps";

static IPAddress ParseIp(string text) =>
    IPAddress.TryParse(text, out var ip) ? ip : throw new ArgumentException($"Invalid IP address '{text}'.");

static bool IsHostRank(string text) => text == "primary" || text == "secondary";

// Returns true for secondary.
static bool ParseRank(string text) =>
    IsHostRank(text) ? text == "secondary" : throw new ArgumentException($"Invalid host rank '{text}'. Use primary or secondary.");

static FrameRate ParseRate(string text) => text switch
{
    "24" => FrameRate.Fps24,
    "25" => FrameRate.Fps25,
    "30" => FrameRate.Fps30,
    "60" => FrameRate.Fps60,
    "29.97df" => FrameRate.Fps2997Drop,
    _ => throw new ArgumentException($"Invalid fps '{text}'. Use 24, 25, 30, 60 or 29.97df."),
};

// Drop frame also accepts ':' before the frames, so the default 01:00:00:00 works at every rate.
static long ParseStart(string text, FrameRate rate)
{
    string normalized = rate.DropFrame && text.Length == 11 && text[8] == ':' ? text.Substring(0, 8) + ";" + text.Substring(9) : text;
    return Timecode.TryParse(normalized, rate, out long frame)
        ? frame
        : throw new ArgumentException($"Invalid start timecode '{text}' for {Label(rate)}. Use HH:MM:SS:FF (HH up to 23).");
}
