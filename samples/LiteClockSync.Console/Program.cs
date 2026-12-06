using System.Net;
using LiteClockSync;

// Double-clicking the portable demo starts a LAN test host.
if (args.Length == 0) args = new[] { "host", "0.0.0.0" };
if (args.Length < 1 || (args[0] != "host" && args[0] != "client"))
{
    Console.WriteLine("host [bind-ip=127.0.0.1] [port=45880] [lifetime-seconds]\nclient <host-ip> [port=45880]\nCtrl+C to stop. Bind host to a LAN IP or 0.0.0.0 for LAN clients.");
    return 1;
}
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
try
{
    if (args[0] == "client" && args.Length < 2) throw new ArgumentException("client requires a host IP address.");
    var ip = IPAddress.Parse(args.Length > 1 ? args[1] : "127.0.0.1");
    int port = args.Length > 2 ? int.Parse(args[2]) : LiteClockSyncHost.DefaultPort;
    var endpoint = new IPEndPoint(ip, port);
    if (args[0] == "host" && args.Length > 3)
    {
        double lifetime = double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
        if (!double.IsFinite(lifetime) || lifetime < 1 || lifetime > 86400) throw new ArgumentOutOfRangeException(nameof(lifetime));
        cancel.CancelAfter(TimeSpan.FromSeconds(lifetime));
    }
    if (args[0] == "host")
    {
        using var host = LiteClockSyncHost.Start(endpoint);
        Console.WriteLine($"Lite Clock Sync host {host.LocalEndpoint}, session={host.SessionId:x16}");
        Console.WriteLine("Keep this window open. Ctrl+C stops the host. No administrator rights required by the app.");
        foreach (var address in Dns.GetHostAddresses(Dns.GetHostName()).Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
            Console.WriteLine($"  IPv4: {address}:{port}");
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                if (host.Completion.IsCompleted) await host.Completion;
                Console.WriteLine($"host={host.Now:F6}s responses={host.ResponsesSent}");
                await Task.Delay(1000, cancel.Token);
            }
        }
        finally { host.Dispose(); await host.Completion; }
    }
    else
    {
        using var client = LiteClockSyncClient.Connect(endpoint);
        Console.WriteLine($"Connecting to {endpoint}...");
        var since = System.Diagnostics.Stopwatch.StartNew();
        bool synchronized = false, hinted = false;
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                if (client.Completion.IsCompleted) await client.Completion;
                var s = client.Clock.Status;
                synchronized |= s.State == SyncState.Synchronized;
                if (!synchronized && !hinted && since.Elapsed >= TimeSpan.FromSeconds(5))
                {
                    // Counted replies tell "nothing arrives" apart from "replies arrive but no sync yet".
                    hinted = true;
                    Console.Error.WriteLine(s.AcceptedSamples + s.RejectedSamples == 0
                        ? $"Hint: no response has been received from the host {ip} yet on UDP port {port}. Check the host IP and port, and that the host's firewall allows inbound UDP on port {port}."
                        : $"Hint: the host is answering, but the clock has not synchronized after 5 s (accepted={s.AcceptedSamples} rejected={s.RejectedSamples}). This can happen on a slow or congested network.");
                }
                string now;
                // A host restart can invalidate the clock between Status and Now.
                try { now = client.Clock.Now.ToString("F6") + "s"; }
                catch (InvalidOperationException) { now = "acquiring"; }
                Console.WriteLine($"{s.State} host={now} session={s.SessionId:x16} rtt={s.RoundTripSeconds * 1000:F3}ms age={s.SampleAgeSeconds:F2}s drift={s.FrequencyCorrectionPpm:F1}ppm");
                await Task.Delay(1000, cancel.Token);
            }
        }
        finally { client.Dispose(); await client.Completion; }
    }
    return 0;
}
catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return 0; }
catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
