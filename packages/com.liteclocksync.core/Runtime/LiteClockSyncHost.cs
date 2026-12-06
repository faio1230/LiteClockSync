#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LiteClockSync
{
    /// <summary>
    /// One process-lifetime clock served over UDP to a trusted LAN.
    /// 相手（<see cref="HostOptions.Peer"/>）を設定すると、相手に同期して同じセッションIDで配り、相手が止まれば基準に昇格する。
    /// </summary>
    public sealed class LiteClockSyncHost : IDisposable
    {
        public const int DefaultPort = 45880;
        // 相手を設定したホストが相手の測定を採用するのに要る数。クライアントの既定と同じ。
        private const int PeerMinimumSamples = 4;
        // Tick を呼ぶ間隔の上限（20ms）より短く待つ。
        private const int TickMicroseconds = 10_000;
        private readonly MonotonicTime time = new MonotonicTime();
        private readonly UdpClient socket;
        private readonly ulong sessionId;
        private int disposed;
        private long responsesSent;

        // 相手を設定したときだけ使う。redundancy は gate で守る。
        private readonly UdpClient? peerSocket;
        private readonly HostRedundancy? redundancy;
        private readonly object gate = new object();
        private readonly TimeSpan pollInterval;
        private readonly List<(HostEventKind kind, HostRoleChangedEventArgs? role)> pendingEvents = new List<(HostEventKind, HostRoleChangedEventArgs?)>();

        /// <summary>配っているセッションID。相手を設定したホストでは、準備ができる前は0。</summary>
        public ulong SessionId
        {
            get
            {
                if (redundancy == null) return sessionId;
                lock (gate) { return redundancy.Session; }
            }
        }

        /// <summary>配っている時刻（秒）。相手を設定したホストでは、準備ができる前は <see cref="InvalidOperationException"/>。</summary>
        public double Now
        {
            get
            {
                if (redundancy == null) return time.Seconds;
                lock (gate) { return redundancy.Read(time.Seconds); }
            }
        }

        public IPEndPoint LocalEndpoint { get; }
        /// <summary>受信のスレッドと、相手があれば相手へ問い合わせるスレッドの両方が終わると完了する。</summary>
        public Task Completion { get; }
        public long ResponsesSent => Interlocked.Read(ref responsesSent);
        /// <summary>互いに予備となる相手のホスト。設定していなければ null。</summary>
        public IPEndPoint? Peer { get; }
        /// <summary>衝突したときに譲る側（「副」）に設定されているか。</summary>
        public bool Secondary { get; }

        /// <summary>いまの役割。相手を設定していなければ常に <see cref="HostRole.Reference"/>。準備ができる前は <see cref="HostRole.Following"/>。</summary>
        public HostRole Role
        {
            get
            {
                if (redundancy == null) return HostRole.Reference;
                lock (gate) { return redundancy.Role; }
            }
        }

        /// <summary>役割が決まり、時刻を配れるか。相手を設定していなければ常に true。</summary>
        public bool IsReady
        {
            get
            {
                if (redundancy == null) return true;
                lock (gate) { return redundancy.Ready; }
            }
        }

        /// <summary>役割かセッションIDが変わったときに、通信スレッドから出る。</summary>
        public event EventHandler<HostRoleChangedEventArgs>? RoleChanged;
        /// <summary>相手と「副」の設定が同じとき、通信スレッドから出る。設定の誤りなので自動では解消しない。</summary>
        public event EventHandler? PeerConflict;

        private LiteClockSyncHost(IPEndPoint endpoint, HostOptions? options)
        {
            var peer = options?.Peer;
            if (options != null && peer != null)
            {
                Peer = peer; Secondary = options.Secondary; pollInterval = options.PollInterval;
                redundancy = new HostRedundancy(options.Secondary, options.ProbeTime.TotalSeconds, options.PromoteAfter.TotalSeconds,
                    PeerMinimumSamples, Packet.NewId);
            }
            else sessionId = Packet.NewId();

            socket = new UdpClient(endpoint);
            try
            {
                LocalEndpoint = (IPEndPoint)socket.Client.LocalEndPoint!;
                socket.Client.ReceiveTimeout = 100;
                if (peer != null)
                {
                    peerSocket = new UdpClient(peer.AddressFamily);
                    peerSocket.Connect(peer);
                }
            }
            catch { peerSocket?.Dispose(); socket.Dispose(); throw; }

            var serve = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (redundancy == null) { Completion = serve; return; }
            lock (gate) { redundancy.Start(time.Seconds); }
            var poll = Task.Factory.StartNew(PollPeer, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Completion = Task.WhenAll(serve, poll);
        }

        public static LiteClockSyncHost Start(IPEndPoint endpoint) => new LiteClockSyncHost(endpoint ?? throw new ArgumentNullException(nameof(endpoint)), null);

        /// <summary>
        /// 設定を付けて起動する。すぐに返る。<see cref="HostOptions.Peer"/> が null なら <see cref="Start(IPEndPoint)"/> と同じ。
        /// 相手を設定したときは、役割が決まるまで <see cref="IsReady"/> が false で、要求に応答しない。
        /// </summary>
        public static LiteClockSyncHost Start(IPEndPoint endpoint, HostOptions options)
        {
            if (endpoint == null) throw new ArgumentNullException(nameof(endpoint));
            if (options == null) throw new ArgumentNullException(nameof(options));
            options.Validate();
            return new LiteClockSyncHost(endpoint, options);
        }

        /// <summary>役割が決まるまで待つ。破棄されたら <see cref="ObjectDisposedException"/>。</summary>
        public async Task WaitForReadyAsync(CancellationToken cancellationToken = default)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsReady) return;
                if (Completion.IsCompleted)
                {
                    await Completion.ConfigureAwait(false);
                    throw new ObjectDisposedException(nameof(LiteClockSyncHost));
                }
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>時刻・セッションID・役割を1回で読む。準備ができる前は false。</summary>
        public bool TryRead(out double seconds, out ulong sessionId, out HostRole role)
        {
            if (redundancy == null)
            {
                seconds = time.Seconds; sessionId = this.sessionId; role = HostRole.Reference;
                return true;
            }
            lock (gate)
            {
                role = redundancy.Role;
                sessionId = redundancy.Session;
                seconds = redundancy.Ready ? redundancy.Read(time.Seconds) : 0;
                return redundancy.Ready;
            }
        }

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
                        if (redundancy != null) { Answer(bytes, remote, time.Seconds); continue; }
                        long t2 = time.Nanoseconds;
                        if (!Packet.TryDecode(bytes, out var request) || request.Type != 1) continue;
                        byte[] reply = new Packet(2, request.Sequence, sessionId, request.T1, t2, t2).Encode();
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

        // 相手を設定したホストの応答。Serving の間だけ、HostRedundancy の時刻・セッションID・flagsで答える。
        private void Answer(byte[] bytes, IPEndPoint remote, double received)
        {
            if (!Packet.TryDecode(bytes, out var request) || request.Type != 1) return;
            ulong session;
            long t2;
            lock (gate)
            {
                if (!redundancy!.Serving) return;
                t2 = Nanoseconds(redundancy.Read(received));
                session = redundancy.Session;
            }
            byte[] reply = new Packet(2, request.Sequence, session, request.T1, t2, t2).Encode();
            lock (gate)
            {
                // 受けてから送るまでにセッションIDが変わったら答えない（T3 >= T2 は同じ系列の中でだけ保てる）。
                if (!redundancy.Serving || redundancy.Session != session) return;
                reply[6] = redundancy.Flags;
                BinaryPrimitives.WriteInt64BigEndian(reply.AsSpan(40), Nanoseconds(redundancy.Read(time.Seconds)));
            }
            socket.Send(reply, reply.Length, remote);
            Interlocked.Increment(ref responsesSent);
        }

        // 相手へ PollInterval ごとに問い合わせ、応答を HostRedundancy に渡す。Tick は20ms以内の間隔で呼ぶ。
        private void PollPeer()
        {
            var peer = peerSocket!;
            // 破棄のあとに UdpClient.Client を読まないよう、先に取っておく。
            Socket peerClient = peer.Client;
            double interval = pollInterval.TotalSeconds;
            ulong sequence = Packet.NewId(), pendingId = 0;
            long pendingT1 = 0;
            double deadline = double.NegativeInfinity, nextSend = double.NegativeInfinity;
            try
            {
                while (Volatile.Read(ref disposed) == 0)
                {
                    try
                    {
                        double now = time.Seconds;
                        if (now >= nextSend)
                        {
                            nextSend = now + interval;
                            deadline = now + interval;
                            pendingId = unchecked(++sequence);
                            pendingT1 = time.Nanoseconds;
                            byte[] request = new Packet(1, pendingId, 0, pendingT1).Encode();
                            peer.Send(request, request.Length);
                        }
                        if (peerClient.Poll(TickMicroseconds, SelectMode.SelectRead))
                        {
                            var remote = new IPEndPoint(peerClient.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
                            byte[] bytes = peer.Receive(ref remote);
                            double t4 = time.Seconds;
                            if (t4 <= deadline && Packet.TryDecode(bytes, out var reply) && reply.Type == 2 &&
                                reply.Sequence == pendingId && reply.T1 == pendingT1)
                            {
                                pendingId = 0;
                                lock (gate) { redundancy!.OnPeerReply(reply.Session, reply.Flags, pendingT1 / 1e9, reply.T2 / 1e9, reply.T3 / 1e9, t4); }
                            }
                        }
                    }
                    catch (SocketException ex) when (PeerTransient(ex)) { }
                    lock (gate)
                    {
                        redundancy!.Tick(time.Seconds);
                        while (redundancy.TryDequeue(out var kind, out var role)) pendingEvents.Add((kind, role));
                    }
                    RaisePendingEvents();
                }
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
            catch (SocketException) when (Volatile.Read(ref disposed) != 0) { }
            finally { peer.Dispose(); }
        }

        // ロックの外で出す。購読側の例外は握りつぶし、スレッドを止めない。
        private void RaisePendingEvents()
        {
            if (pendingEvents.Count == 0) return;
            foreach (var (kind, role) in pendingEvents)
            {
                if (Volatile.Read(ref disposed) != 0) break;
                try
                {
                    if (kind == HostEventKind.RoleChanged) RoleChanged?.Invoke(this, role!);
                    else PeerConflict?.Invoke(this, EventArgs.Empty);
                }
                catch (Exception) { }
            }
            pendingEvents.Clear();
        }

        private static long Nanoseconds(double seconds) => (long)(seconds * 1_000_000_000.0);

        internal static bool Transient(SocketException ex) => ex.SocketErrorCode == SocketError.TimedOut ||
            ex.SocketErrorCode == SocketError.WouldBlock || ex.SocketErrorCode == SocketError.ConnectionReset ||
            ex.SocketErrorCode == SocketError.ConnectionRefused || ex.SocketErrorCode == SocketError.MessageSize;

        // 相手のソケットの一時的な失敗。相手が止まっている間も問い合わせを続ける。
        private static bool PeerTransient(SocketException ex) => ex.SocketErrorCode == SocketError.ConnectionReset ||
            ex.SocketErrorCode == SocketError.ConnectionRefused || ex.SocketErrorCode == SocketError.HostUnreachable ||
            ex.SocketErrorCode == SocketError.NetworkUnreachable || ex.SocketErrorCode == SocketError.TimedOut;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) { socket.Dispose(); peerSocket?.Dispose(); }
        }
    }
}
