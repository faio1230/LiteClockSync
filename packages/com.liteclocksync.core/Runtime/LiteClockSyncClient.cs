#nullable enable
using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LiteClockSync
{
    public sealed class ClientOptions
    {
        public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);
        public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromMilliseconds(500);
        public TimeSpan StaleAfter { get; set; } = TimeSpan.FromSeconds(3);
        public int MinimumSamples { get; set; } = 4;
        internal void Validate()
        {
            if (PollInterval < TimeSpan.FromMilliseconds(10) || PollInterval > TimeSpan.FromMinutes(1))
                throw new ArgumentOutOfRangeException(nameof(PollInterval));
            if (ResponseTimeout < TimeSpan.FromMilliseconds(10) || ResponseTimeout > TimeSpan.FromSeconds(10))
                throw new ArgumentOutOfRangeException(nameof(ResponseTimeout));
            if (StaleAfter <= PollInterval + ResponseTimeout || StaleAfter > TimeSpan.FromHours(1))
                throw new ArgumentOutOfRangeException(nameof(StaleAfter));
            if (MinimumSamples < 2 || MinimumSamples > 64) throw new ArgumentOutOfRangeException(nameof(MinimumSamples));
        }
    }

    public sealed class LiteClockSyncClient : IDisposable
    {
        private readonly MonotonicTime time = new MonotonicTime();
        private readonly UdpClient socket;
        private readonly double timeout;
        private readonly TimeSpan interval;
        private readonly ManualResetEventSlim stop = new ManualResetEventSlim();
        private readonly object lifecycle = new object();
        private bool disposed;
        private ulong sequence = Packet.NewId();
        public SynchronizedClock Clock { get; }
        public Task Completion { get; }

        private LiteClockSyncClient(IPEndPoint host, ClientOptions options)
        {
            options.Validate();
            interval = options.PollInterval; timeout = options.ResponseTimeout.TotalSeconds;
            Clock = new SynchronizedClock(time, options.MinimumSamples, options.StaleAfter.TotalSeconds);
            socket = new UdpClient(host.AddressFamily);
            try { socket.Connect(host); socket.Client.ReceiveTimeout = 100; }
            catch { socket.Dispose(); stop.Dispose(); throw; }
            Completion = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public static LiteClockSyncClient Connect(IPEndPoint host, ClientOptions? options = null) =>
            new LiteClockSyncClient(host ?? throw new ArgumentNullException(nameof(host)), options ?? new ClientOptions());

        public async Task WaitForSyncAsync(CancellationToken cancellationToken = default)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Completion.IsCompleted)
                {
                    await Completion.ConfigureAwait(false);
                    throw new ObjectDisposedException(nameof(LiteClockSyncClient));
                }
                if (Clock.Status.State == SyncState.Synchronized) return;
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }
        }

        private void Run()
        {
            try
            {
                while (!stop.IsSet)
                {
                    try { Exchange(); }
                    catch (SocketException ex) when (LiteClockSyncHost.Transient(ex) || ex.SocketErrorCode == SocketError.NetworkUnreachable ||
                        ex.SocketErrorCode == SocketError.HostUnreachable) { }
                    if (stop.Wait(interval)) break;
                }
            }
            catch (ObjectDisposedException) when (stop.IsSet) { }
            catch (SocketException) when (stop.IsSet) { }
            finally
            {
                lock (lifecycle)
                {
                    disposed = true; socket.Dispose(); Clock.Stop(); stop.Dispose();
                }
            }
        }

        private void Exchange()
        {
            ulong id = unchecked(++sequence);
            byte[] request = new Packet(1, id, 0, 0).Encode();
            long t1 = time.Nanoseconds;
            BinaryPrimitives.WriteInt64BigEndian(request.AsSpan(24), t1);
            socket.Send(request, request.Length);
            double deadline = time.Seconds + timeout;
            while (!stop.IsSet && time.Seconds < deadline)
            {
                try
                {
                    var remote = new IPEndPoint(socket.Client.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
                    byte[] bytes = socket.Receive(ref remote);
                    double t4 = time.Seconds;
                    if (t4 > deadline) return;
                    if (!Packet.TryDecode(bytes, out var reply) || reply.Type != 2 || reply.Sequence != id || reply.T1 != t1) continue;
                    Clock.Add(reply.Session, t1 / 1e9, reply.T2 / 1e9, reply.T3 / 1e9, t4);
                    return;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut || ex.SocketErrorCode == SocketError.WouldBlock ||
                    ex.SocketErrorCode == SocketError.MessageSize) { }
            }
        }

        public void Dispose()
        {
            lock (lifecycle)
            {
                if (disposed) return;
                disposed = true; stop.Set(); socket.Dispose(); Clock.Stop();
            }
        }
    }
}
