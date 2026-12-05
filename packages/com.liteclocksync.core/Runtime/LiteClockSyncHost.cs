#nullable enable
using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LiteClockSync
{
    /// <summary>One process-lifetime clock served over UDP to a trusted LAN.</summary>
    public sealed class LiteClockSyncHost : IDisposable
    {
        public const int DefaultPort = 45880;
        private readonly MonotonicTime time = new MonotonicTime();
        private readonly UdpClient socket;
        private int disposed;
        private long responsesSent;
        public ulong SessionId { get; } = Packet.NewId();
        public double Now => time.Seconds;
        public IPEndPoint LocalEndpoint { get; }
        public Task Completion { get; }
        public long ResponsesSent => Interlocked.Read(ref responsesSent);

        private LiteClockSyncHost(IPEndPoint endpoint)
        {
            socket = new UdpClient(endpoint);
            LocalEndpoint = (IPEndPoint)socket.Client.LocalEndPoint!;
            socket.Client.ReceiveTimeout = 100;
            Completion = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        public static LiteClockSyncHost Start(IPEndPoint endpoint) => new LiteClockSyncHost(endpoint ?? throw new ArgumentNullException(nameof(endpoint)));

        private void Run()
        {
            try
            {
                while (Volatile.Read(ref disposed) == 0)
                {
                    try
                    {
                        var remote = new IPEndPoint(LocalEndpoint.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
                        byte[] bytes = socket.Receive(ref remote);
                        long t2 = time.Nanoseconds;
                        if (!Packet.TryDecode(bytes, out var request) || request.Type != 1) continue;
                        byte[] reply = new Packet(2, request.Sequence, SessionId, request.T1, t2, t2).Encode();
                        BinaryPrimitives.WriteInt64BigEndian(reply.AsSpan(40), time.Nanoseconds);
                        socket.Send(reply, reply.Length, remote);
                        Interlocked.Increment(ref responsesSent);
                    }
                    catch (SocketException ex) when (Transient(ex)) { }
                }
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
            catch (SocketException) when (Volatile.Read(ref disposed) != 0) { }
            finally { socket.Dispose(); }
        }

        internal static bool Transient(SocketException ex) => ex.SocketErrorCode == SocketError.TimedOut ||
            ex.SocketErrorCode == SocketError.WouldBlock || ex.SocketErrorCode == SocketError.ConnectionReset ||
            ex.SocketErrorCode == SocketError.ConnectionRefused || ex.SocketErrorCode == SocketError.MessageSize;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) socket.Dispose();
        }
    }
}
