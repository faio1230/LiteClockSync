#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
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
        /// <summary>
        /// 現在のホストの応答がこれだけ途絶え、ほかの候補が応答していれば移る。候補が2つ以上のときだけ使う。
        /// <see cref="PollInterval"/> の2倍以上1時間以下。既定は1秒。
        /// </summary>
        public TimeSpan FailoverAfter { get; set; } = TimeSpan.FromSeconds(1);
        /// <summary>
        /// 現在のホスト以外の候補へ問い合わせる間隔。候補が2つ以上のときだけ使う。10ms以上1分以下。既定は1秒。
        /// 現在のホストの応答が <see cref="FailoverAfter"/> の半分を超えて途絶えている間は、<see cref="PollInterval"/> ごとに問い合わせる。
        /// </summary>
        public TimeSpan StandbyPollInterval { get; set; } = TimeSpan.FromSeconds(1);

        internal void Validate() => Validate(1);

        internal void Validate(int candidates)
        {
            if (PollInterval < TimeSpan.FromMilliseconds(10) || PollInterval > TimeSpan.FromMinutes(1))
                throw new ArgumentOutOfRangeException(nameof(PollInterval));
            if (ResponseTimeout < TimeSpan.FromMilliseconds(10) || ResponseTimeout > TimeSpan.FromSeconds(10))
                throw new ArgumentOutOfRangeException(nameof(ResponseTimeout));
            if (StaleAfter <= PollInterval + ResponseTimeout || StaleAfter > TimeSpan.FromHours(1))
                throw new ArgumentOutOfRangeException(nameof(StaleAfter));
            if (MinimumSamples < 2 || MinimumSamples > 64) throw new ArgumentOutOfRangeException(nameof(MinimumSamples));
            // 候補が1つなら今までと同じ設定を受け付ける（長い PollInterval などを例外にしない）。
            if (candidates < 2) return;
            if (FailoverAfter < PollInterval + PollInterval || FailoverAfter > TimeSpan.FromHours(1))
                throw new ArgumentOutOfRangeException(nameof(FailoverAfter));
            if (StandbyPollInterval < TimeSpan.FromMilliseconds(10) || StandbyPollInterval > TimeSpan.FromMinutes(1))
                throw new ArgumentOutOfRangeException(nameof(StandbyPollInterval));
        }
    }

    /// <summary>
    /// ホストの時計に同期する。ホストの候補を順序つきで複数渡すと、現在のホストが止まったときにほかの候補へ移る。
    /// </summary>
    public sealed class LiteClockSyncClient : IDisposable
    {
        // 候補が2つ以上のときの待ちの上限。切り替えの判定と、Dispose に気づくまでの遅れの上限になる。
        private const int MaxWaitMicroseconds = 20_000;
        // 候補が1つで応答を待つ間の上限。今までの受信のタイムアウト（100ms）と同じ。
        private const int SingleWaitMicroseconds = 100_000;
        private readonly MonotonicTime time = new MonotonicTime();
        private readonly IPEndPoint[] endpoints;
        private readonly UdpClient[] sockets;
        // UdpClient は Dispose で内部のソケットを null にするので、送受信は先に取っておいた Socket で行う。
        private readonly Socket[] raws;
        private readonly double timeout, pollInterval, standbyPollInterval;
        private readonly ManualResetEventSlim stop = new ManualResetEventSlim();
        private readonly object lifecycle = new object();
        // selector を守る。
        private readonly object gate = new object();
        private readonly HostSelector selector;
        private bool disposed;
        private ulong sequence = Packet.NewId();
        public SynchronizedClock Clock { get; }
        public Task Completion { get; }

        /// <summary>いまモデルに測定を入れているホスト。</summary>
        public IPEndPoint CurrentHost
        {
            get { lock (gate) { return endpoints[selector.Current]; } }
        }

        /// <summary><see cref="CurrentHost"/> の、渡した候補の中の番号。</summary>
        public int CurrentHostIndex
        {
            get { lock (gate) { return selector.Current; } }
        }

        /// <summary>候補ごとの状態。渡した順。</summary>
        public IReadOnlyList<HostCandidateStatus> Hosts
        {
            get
            {
                lock (gate)
                {
                    double local = time.Seconds;
                    var list = new HostCandidateStatus[endpoints.Length];
                    for (int i = 0; i < list.Length; i++) list[i] = selector.Status(i, endpoints[i], local);
                    return list;
                }
            }
        }

        /// <summary>現在のホストが変わったときに、通信スレッドから出る。</summary>
        public event EventHandler<CurrentHostChangedEventArgs>? CurrentHostChanged;

        private LiteClockSyncClient(IPEndPoint[] hosts, ClientOptions options)
        {
            options.Validate(hosts.Length);
            endpoints = hosts;
            pollInterval = options.PollInterval.TotalSeconds; timeout = options.ResponseTimeout.TotalSeconds;
            standbyPollInterval = options.StandbyPollInterval.TotalSeconds;
            Clock = new SynchronizedClock(time, options.MinimumSamples, options.StaleAfter.TotalSeconds);
            selector = new HostSelector(hosts.Length, options.FailoverAfter.TotalSeconds, standbyPollInterval);
            sockets = new UdpClient[hosts.Length];
            raws = new Socket[hosts.Length];
            try
            {
                for (int i = 0; i < hosts.Length; i++)
                {
                    sockets[i] = new UdpClient(hosts[i].AddressFamily);
                    sockets[i].Connect(hosts[i]);
                    raws[i] = sockets[i].Client;
                }
            }
            catch
            {
                foreach (var s in sockets) s?.Dispose();
                stop.Dispose();
                throw;
            }
            selector.Start(time.Seconds);
            Completion = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public static LiteClockSyncClient Connect(IPEndPoint host, ClientOptions? options = null) =>
            new LiteClockSyncClient(new[] { Copy(host ?? throw new ArgumentNullException(nameof(host))) }, options ?? new ClientOptions());

        /// <summary>
        /// ホストの候補を順序つきで渡して接続する。先頭の候補から始める。
        /// 空、null の要素、重複、アドレスファミリーの混在は <see cref="ArgumentException"/>。
        /// </summary>
        public static LiteClockSyncClient Connect(IEnumerable<IPEndPoint> hosts, ClientOptions? options = null)
        {
            if (hosts == null) throw new ArgumentNullException(nameof(hosts));
            var list = hosts.ToArray();
            if (list.Length == 0) throw new ArgumentException("At least one host is required.", nameof(hosts));
            for (int i = 0; i < list.Length; i++)
            {
                if (list[i] == null) throw new ArgumentException("A host is null.", nameof(hosts));
                if (list[i].AddressFamily != list[0].AddressFamily) throw new ArgumentException("Hosts must share one address family.", nameof(hosts));
                for (int j = 0; j < i; j++)
                    if (list[j].Equals(list[i])) throw new ArgumentException("Hosts must not repeat.", nameof(hosts));
            }
            return new LiteClockSyncClient(list.Select(Copy).ToArray(), options ?? new ClientOptions());
        }

        private static IPEndPoint Copy(IPEndPoint endpoint) => new IPEndPoint(endpoint.Address, endpoint.Port);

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

        // 1つのスレッドで全候補を回す。候補ごとに要求を1つまで待ち、応答か ResponseTimeout で終わったら、
        // 現在のホストなら PollInterval、ほかの候補なら StandbyPollInterval のあとに次を送る。
        // ただし現在のホストの沈黙が FailoverAfter の半分を超えている間は、ほかの候補へも PollInterval ごとに送る。
        // どの候補の応答待ちも、ほかの候補の送受信を止めない。
        private void Run()
        {
            int n = endpoints.Length;
            var waiting = new bool[n];
            var ids = new ulong[n];
            var t1s = new long[n];
            var deadlines = new double[n];
            // 最後のやりとりが終わった時刻（応答、ResponseTimeout、送信の失敗）。次の送信はここから間隔を数える。
            var lastDone = new double[n];
            for (int i = 0; i < n; i++) lastDone[i] = double.NegativeInfinity;
            // 48バイトより長いデータグラムを区別できるよう1バイト多く受ける。
            byte[] buffer = new byte[Packet.Size + 1], packet = new byte[Packet.Size];
            var readable = new List<Socket>(n);
            try
            {
                while (!stop.IsSet)
                {
                    int current;
                    bool overdue;
                    double now = time.Seconds;
                    lock (gate) { current = selector.Current; overdue = selector.CurrentOverdue(now); }
                    double standby = overdue ? pollInterval : standbyPollInterval;
                    double wake = double.PositiveInfinity;
                    for (int i = 0; i < n; i++)
                    {
                        if (waiting[i] && now > deadlines[i]) { waiting[i] = false; lastDone[i] = now; }
                        if (!waiting[i] && now >= lastDone[i] + (i == current ? pollInterval : standby))
                            Send(i, waiting, ids, t1s, deadlines, lastDone);
                        wake = Math.Min(wake, waiting[i] ? deadlines[i] : lastDone[i] + (i == current ? pollInterval : standby));
                    }

                    double wait = Math.Max(0, wake - time.Seconds);
                    // 候補が1つで応答を待っていなければ、受けるものはないので次の送信まで眠る（Dispose ですぐ起きる）。
                    if (n == 1 && !waiting[0])
                    {
                        stop.Wait(TimeSpan.FromSeconds(wait));
                        continue;
                    }
                    // 候補が1つなら、今までの受信の待ち（100ms）と同じ上限で起きる。2つ以上なら切り替えの判定のため20msで起きる。
                    int microseconds = (int)Math.Min(n == 1 ? SingleWaitMicroseconds : MaxWaitMicroseconds, wait * 1e6);
                    readable.Clear();
                    readable.AddRange(raws);
                    try { Socket.Select(readable, null, null, microseconds); }
                    catch (SocketException) when (!stop.IsSet) { readable.Clear(); stop.Wait(10); }

                    foreach (var raw in readable)
                    {
                        int i = Array.IndexOf(raws, raw);
                        // ある候補のソケットの失敗（Windows では、応答のないポートへの送信の後の ConnectionReset など）は、
                        // その候補の失敗として捨て、ほかの候補を止めない。
                        try
                        {
                            int length = raw.Receive(buffer);
                            double t4 = time.Seconds;
                            if (length != Packet.Size || !waiting[i] || t4 > deadlines[i]) continue;
                            Buffer.BlockCopy(buffer, 0, packet, 0, Packet.Size);
                            if (!Packet.TryDecode(packet, out var reply) || reply.Type != 2 || reply.Sequence != ids[i] || reply.T1 != t1s[i]) continue;
                            waiting[i] = false;
                            lock (gate)
                            {
                                selector.OnReply(i, t4, reply.Session, reply.Flags);
                                current = selector.Current;
                            }
                            // モデルに入れるのは現在のホストの応答だけ。
                            if (i == current) Clock.Add(reply.Session, t1s[i] / 1e9, reply.T2 / 1e9, reply.T3 / 1e9, t4);
                            lastDone[i] = t4;
                        }
                        catch (SocketException) when (!stop.IsSet) { }
                    }

                    var change = ApplyFailover(out int next);
                    if (change != null)
                    {
                        // 移った先にはすぐ問い合わせる。
                        if (!waiting[next]) lastDone[next] = double.NegativeInfinity;
                        Raise(change);
                    }
                }
            }
            catch (ObjectDisposedException) when (stop.IsSet) { }
            catch (SocketException) when (stop.IsSet) { }
            finally
            {
                lock (lifecycle)
                {
                    disposed = true;
                    foreach (var s in sockets) s.Dispose();
                    Clock.Stop(); stop.Dispose();
                }
            }
        }

        private void Send(int i, bool[] waiting, ulong[] ids, long[] t1s, double[] deadlines, double[] lastDone)
        {
            ulong id = unchecked(++sequence);
            byte[] request = new Packet(1, id, 0, 0).Encode();
            long t1 = time.Nanoseconds;
            BinaryPrimitives.WriteInt64BigEndian(request.AsSpan(24), t1);
            try
            {
                raws[i].Send(request);
                waiting[i] = true; ids[i] = id; t1s[i] = t1;
                deadlines[i] = time.Seconds + timeout;
            }
            // 送れなければ（回線が落ちている、宛先に届かないなど）、応答がなかったものとして次の間隔を待つ。
            catch (SocketException) when (!stop.IsSet) { waiting[i] = false; lastDone[i] = time.Seconds; }
        }

        // 切り替えの規則を当て、移ったら通知を返す（next は移った先の番号）。移った先のセッションIDが時計と同じなら、測定の窓だけを捨てて読みを続ける。
        // 違えば何もしない（次の測定で、ホストの再起動と同じく再取得になる）。
        private CurrentHostChangedEventArgs? ApplyFailover(out int next)
        {
            // 時計のロックと gate を同時に取らない。時計に測定を入れるのはこのスレッドだけなので、セッションIDはここで変わらない。
            ulong modelSession = Clock.Session;
            int previous;
            bool sameSession;
            lock (gate)
            {
                next = selector.Current;
                if (!selector.Tick(time.Seconds, modelSession, out previous)) return null;
                next = selector.Current;
                sameSession = modelSession != 0 && selector.SessionOf(next) == modelSession;
            }
            if (sameSession) Clock.DropWindow();
            return new CurrentHostChangedEventArgs(endpoints[previous], endpoints[next], sameSession);
        }

        // ロックの外で出す。購読側の例外は握りつぶし、スレッドを止めない。
        private void Raise(CurrentHostChangedEventArgs change)
        {
            if (stop.IsSet) return;
            try { CurrentHostChanged?.Invoke(this, change); }
            catch (Exception) { }
        }

        public void Dispose()
        {
            lock (lifecycle)
            {
                if (disposed) return;
                disposed = true; stop.Set();
                foreach (var s in sockets) s.Dispose();
                Clock.Stop();
            }
        }
    }
}
