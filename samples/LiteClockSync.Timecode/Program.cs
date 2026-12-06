using System.Diagnostics;
using System.Globalization;
using System.Net;
using LiteClockSync;
using LiteClockSync.Timeline;

// The host plays a pseudo timecode; clients on the LAN show the same timecode from the shared clock.
string usage = "host [bind-ip=0.0.0.0] [start=01:00:00:00] [fps=30]   fps: 24, 25, 30, 60, 29.97df\n" +
    "client <host-ip>\n" +
    "Host keys: Space play/stop, R back to start, Q or Ctrl+C quit. Client: Ctrl+C quits.\n" +
    "Ports: clock " + LiteClockSyncHost.DefaultPort + ", timeline " + TimelineHost.DefaultPort + " (UDP).";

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
try
{
    if (args[0] == "host")
    {
        if (args.Length > 4) throw new ArgumentException("host takes at most 3 arguments: [bind-ip] [start] [fps].");
        var ip = ParseIp(args.Length > 1 ? args[1] : "0.0.0.0");
        var rate = ParseRate(args.Length > 3 ? args[3] : "30");
        long startFrame = ParseStart(args.Length > 2 ? args[2] : "01:00:00:00", rate);
        await RunHost(ip, rate, startFrame);
    }
    else if (args[0] == "client")
    {
        if (args.Length != 2) throw new ArgumentException("client requires exactly one argument: <host-ip>.");
        await RunClient(ParseIp(args[1]));
    }
    else throw new ArgumentException($"Unknown mode '{args[0]}'. Use host or client.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

async Task RunHost(IPAddress ip, FrameRate rate, long startFrame)
{
    var clock = LiteClockSyncHost.Start(new IPEndPoint(ip, LiteClockSyncHost.DefaultPort));
    TimelineHost? timeline = null;
    try
    {
        timeline = TimelineHost.Start(clock, new IPEndPoint(ip, TimelineHost.DefaultPort), rate, startFrame);
        Console.WriteLine($"Timecode host: clock {clock.LocalEndpoint}, timeline {timeline.LocalEndpoint}");
        PrintNotice();
        bool readKeys = !Console.IsInputRedirected;
        if (readKeys) Console.WriteLine("Space play/stop, R back to start, Q quit.");
        else timeline.Play();
        while (!cancel.IsCancellationRequested)
        {
            if (clock.Completion.IsCompleted) await clock.Completion;
            if (timeline.Completion.IsCompleted) await timeline.Completion;
            if (readKeys && HandleKeys(timeline, startFrame)) break;
            string line = $"{Timecode.Format(timeline.CurrentFrame, rate)}  {(timeline.Playing ? "PLAY" : "STOP")}  {Label(rate)}  clients {timeline.ClientCount}";
            Show(line);
            await Delay();
        }
    }
    finally
    {
        if (rewriteLine) Console.WriteLine();
        if (timeline != null) { timeline.Dispose(); await timeline.Completion; }
        clock.Dispose(); await clock.Completion;
    }
}

async Task RunClient(IPAddress ip)
{
    var clock = LiteClockSyncClient.Connect(new IPEndPoint(ip, LiteClockSyncHost.DefaultPort));
    TimelineClient? timeline = null;
    try
    {
        timeline = TimelineClient.Connect(clock, new IPEndPoint(ip, TimelineHost.DefaultPort));
        Console.WriteLine($"Timecode client: host {ip}, clock port {LiteClockSyncHost.DefaultPort}, timeline port {TimelineHost.DefaultPort}");
        PrintNotice();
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
            if (!synchronized && !hinted && since.Elapsed >= TimeSpan.FromSeconds(5))
            {
                hinted = true;
                Hint(NoSyncHint(ip, clock.Clock.Status, status));
            }
            Show(line);
            await Delay();
        }
    }
    finally
    {
        if (rewriteLine) Console.WriteLine();
        if (timeline != null) { timeline.Dispose(); await timeline.Completion; }
        clock.Dispose(); await clock.Completion;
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
                if (timeline.Playing) timeline.Stop(); else timeline.Play();
                break;
            case ConsoleKey.R:
                timeline.Locate(startFrame);
                break;
            case ConsoleKey.Q:
                return true;
        }
    }
    return false;
}

// The loop runs once per interval, so redirected output gets one line per pass.
// The padding covers the longest line of either mode: host "01:00:00;00  PLAY  29.97fps DF  clients 256" (43),
// client "01:00:00;00  PLAY  Freewheel  29.97fps DF" (41).
void Show(string line)
{
    if (rewriteLine) Console.Write("\r" + line.PadRight(48));
    else Console.WriteLine(line);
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
static string NoSyncHint(IPAddress ip, ClockStatus clock, TimelineStatus timeline)
{
    int clockPort = LiteClockSyncHost.DefaultPort, timelinePort = TimelineHost.DefaultPort;
    bool clockReplied = clock.AcceptedSamples + clock.RejectedSamples > 0;
    bool timelineReplied = !double.IsPositiveInfinity(timeline.SecondsSinceHost);
    string silent = !clockReplied && !timelineReplied ? $"port {clockPort} (clock) or {timelinePort} (timeline)"
        : !clockReplied ? $"port {clockPort} (clock)"
        : !timelineReplied ? $"port {timelinePort} (timeline)"
        : "";
    if (silent.Length > 0)
        return $"Hint: no response has been received from the host {ip} yet on UDP {silent}. " +
            $"Check the host IP, and that the host's firewall allows inbound UDP on ports {clockPort} and {timelinePort}.";
    return $"Hint: the host is answering, but the timecode has not synchronized after 5 s " +
        $"(clock {clock.State}, accepted={clock.AcceptedSamples} rejected={clock.RejectedSamples}). This can happen on a slow or congested network.";
}

void PrintNotice() =>
    Console.WriteLine("Note: this demo shows the shared timecode; it does not measure synchronization accuracy.");

static string Label(FrameRate rate) => rate.DropFrame
    ? rate.FramesPerSecond.ToString("0.##", CultureInfo.InvariantCulture) + "fps DF"
    : rate.NominalFramesPerSecond + "fps";

static IPAddress ParseIp(string text) =>
    IPAddress.TryParse(text, out var ip) ? ip : throw new ArgumentException($"Invalid IP address '{text}'.");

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
