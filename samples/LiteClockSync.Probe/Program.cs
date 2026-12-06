using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text;
using LiteClockSync;

if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: LiteClockSync.Probe <host-ip-or-name> [duration-seconds=60] [port=45880] [new-log-file]\nWrites JSON Lines to stdout, or to a new file with console progress. Clock residuals are estimates, NOT independently measured synchronization error.");
    return 1;
}
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
try
{
    var addresses = await Dns.GetHostAddressesAsync(args[0]);
    var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.First();
    double duration = args.Length > 1 ? double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 60;
    if (!double.IsFinite(duration) || duration < 1 || duration > 86400) throw new ArgumentOutOfRangeException(nameof(duration));
    int port = args.Length > 2 ? int.Parse(args[2]) : LiteClockSyncHost.DefaultPort;
    using var log = args.Length > 3
        ? new StreamWriter(new FileStream(args[3], FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true }
        : null;
    void Emit(object value)
    {
        string json = JsonSerializer.Serialize(value);
        if (log != null) log.WriteLine(json);
        else Console.WriteLine(json);
    }
    if (log != null)
    {
        Console.WriteLine($"Lite Clock Sync client: {address}:{port}, duration={duration:F0}s");
        Console.WriteLine($"Log: {Path.GetFullPath(args[3])}");
        Console.WriteLine("Keep this window open. Ctrl+C ends early and writes a summary.");
    }
    using var client = LiteClockSyncClient.Connect(new IPEndPoint(address, port));
    var watch = Stopwatch.StartNew();
    var rtts = new List<double>();
    double? firstSync = null;
    bool hinted = false;
    long accepted = 0;
    int holdoverTransitions = 0, sessionChanges = 0;
    ulong lastSession = 0;
    SyncState previous = SyncState.Acquiring;
    double synchronizedSeconds = 0, holdoverSeconds = 0, lastTick = 0, maxPhaseMs = 0;
    double nextProgress = 0;
    ClockStatus final = client.Clock.Status;
    Emit(new { type = "start", host = args[0], ip = address.ToString(), port, durationSeconds = duration,
        machine = Environment.MachineName, utc = DateTimeOffset.UtcNow, note = "RTT statistics cover accepted samples observed by this probe; phase is model residual, not ground-truth error." });
    try
    {
        while (watch.Elapsed.TotalSeconds < duration && !cancellation.IsCancellationRequested)
        {
            if (client.Completion.IsCompleted) await client.Completion;
            // OS UTC around the clock read, for comparing logs between PCs; not used for synchronization.
            long utcBefore = DateTime.UtcNow.Ticks;
            bool readable = client.Clock.TryRead(out double now, out var s);
            long utcAfter = DateTime.UtcNow.Ticks;
            double elapsed = watch.Elapsed.TotalSeconds;
            if (previous == SyncState.Synchronized) synchronizedSeconds += elapsed - lastTick;
            if (previous == SyncState.Holdover) holdoverSeconds += elapsed - lastTick;
            if (s.State == SyncState.Synchronized && firstSync == null) firstSync = elapsed;
            if (firstSync == null && !hinted && elapsed >= 5)
            {
                // stderr only, so the JSON Lines output stays intact. Counted replies tell "nothing arrives" apart from "no sync yet".
                hinted = true;
                Console.Error.WriteLine(s.AcceptedSamples + s.RejectedSamples == 0
                    ? $"Hint: no response has been received from the host {address} yet on UDP port {port}. Check the host IP and port, and that the host's firewall allows inbound UDP on port {port}."
                    : $"Hint: the host is answering, but the clock has not synchronized after 5 s (accepted={s.AcceptedSamples} rejected={s.RejectedSamples}). This can happen on a slow or congested network.");
            }
            if (s.State == SyncState.Holdover && previous != SyncState.Holdover) holdoverTransitions++;
            if (s.SessionId != 0 && s.SessionId != lastSession)
            { if (lastSession != 0) sessionChanges++; lastSession = s.SessionId; }
            if (s.AcceptedSamples != accepted)
            { rtts.Add(s.RoundTripSeconds * 1000); accepted = s.AcceptedSamples; }
            maxPhaseMs = Math.Max(maxPhaseMs, Math.Abs(s.PhaseCorrectionSeconds * 1000));
            Emit(new { type = "sample", elapsedSeconds = elapsed, state = s.State.ToString(),
                session = s.SessionId.ToString("x16"), hostSeconds = readable ? (double?)now : null,
                acceptedRttMs = s.SampleCount > 0 ? (double?)(s.RoundTripSeconds * 1000) : null,
                ageSeconds = double.IsFinite(s.SampleAgeSeconds) ? (double?)s.SampleAgeSeconds : null,
                driftPpm = s.FrequencyCorrectionPpm, phaseCorrectionMs = s.PhaseCorrectionSeconds * 1000,
                accepted = s.AcceptedSamples, rejected = s.RejectedSamples,
                // decimal keeps exactly 7 (ticks) and 4 decimals; a double cannot hold 7 decimals of a Unix time.
                utcUnixSeconds = (utcBefore + (utcAfter - utcBefore) / 2 - DateTime.UnixEpoch.Ticks) * 0.0000001m,
                utcReadSpanMs = (utcAfter - utcBefore) * 0.0001m });
            if (log != null && elapsed >= nextProgress)
            {
                Console.WriteLine($"{elapsed / 60:F1}/{duration / 60:F1} min | {s.State} | session={s.SessionId:x16} | RTT={s.RoundTripSeconds * 1000:F2}ms | accepted={s.AcceptedSamples} rejected={s.RejectedSamples}");
                nextProgress = elapsed + 5;
            }
            previous = s.State; lastTick = elapsed; final = s;
            await Task.Delay(100, cancellation.Token);
        }
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    finally { client.Dispose(); await client.Completion; }
    double tail = watch.Elapsed.TotalSeconds - lastTick;
    if (previous == SyncState.Synchronized) synchronizedSeconds += tail;
    if (previous == SyncState.Holdover) holdoverSeconds += tail;
    rtts.Sort();
    double? Percentile(double q) => rtts.Count == 0 ? null : rtts[(int)Math.Ceiling(q * (rtts.Count - 1))];
    Emit(new { type = "summary", elapsedSeconds = watch.Elapsed.TotalSeconds, firstSyncSeconds = firstSync,
        synchronizedSeconds, holdoverSeconds, holdoverTransitions, sessionChanges, accepted = final.AcceptedSamples, rejected = final.RejectedSamples,
        observedAcceptedSamples = rtts.Count, acceptedRttP50Ms = Percentile(.5), acceptedRttP95Ms = Percentile(.95), acceptedRttP99Ms = Percentile(.99),
        acceptedRttMaxMs = Percentile(1), maxModelPhaseCorrectionMs = maxPhaseMs, independentlyMeasuredAccuracy = false });
    static string Value(double? value, string unit) => value.HasValue ? value.Value.ToString("F2") + unit : "n/a";
    if (log != null)
        Console.WriteLine($"Finished. First sync={(firstSync.HasValue ? Value(firstSync, "s") : "none")}, RTT p50={Value(Percentile(.5), "ms")} p99={Value(Percentile(.99), "ms")}, holdover={holdoverSeconds:F1}s ({holdoverTransitions} transitions).\nThis is not an independent accuracy measurement.");
    return firstSync.HasValue ? 0 : 2;
}
catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
