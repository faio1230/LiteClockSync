#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace LiteClockSync.Timeline
{
    /// <summary>
    /// タイムラインの正本を持ち、UDPで問い合わせに答えるホスト。時刻は <see cref="LiteClockSyncHost.Now"/> を使う。
    /// 相手のTimelineのホストを渡して起動すると、Clockのホストが <see cref="HostRole.Reference"/> の間だけ書き込め、
    /// それ以外は相手の状態を写して配る。すべての公開メンバーは複数スレッドから呼べる。
    /// </summary>
    public sealed class TimelineHost : IDisposable
    {
        public const int DefaultPort = 45881;

        // 問い合わせてきた相手を覚えておく時間と件数の上限。
        private const double ClientLifetimeSeconds = 3.0;
        private const int MaxClients = 256;
        // 状態を採用してから通知を送る時点（秒）。最初は即時、その後は再送。
        private static readonly double[] PushOffsets = { 0, 0.010, 0.030 };
        // 相手へ問い合わせる間隔（秒）と、Clockの読みを渡す間隔の上限（Poll の待ち時間）。
        private const double PeerPollSeconds = 0.25;
        private const int TickMilliseconds = 10;

        private readonly LiteClockSyncHost clock;
        private readonly UdpClient socket;
        // UdpClient.Dispose は Client を null にするので、通信スレッドはこちらを使う。破棄後は ObjectDisposedException になる。
        private readonly Socket raw;
        // 相手を渡して起動したときだけ使う。相手に接続したソケットと、配る状態と書き込めるかどうかを決める規則（gate で守る）。
        private readonly UdpClient? peerSocket;
        private readonly Socket? peerRaw;
        private readonly TimelineRedundancy? redundancy;
        private readonly object gate = new object();
        private TimelineState state;
        private double reportToleranceFrames = 0.5;
        private int disposed;
        // 受信スレッドが終わったら1。通知スレッドもそれに合わせて終わる。
        private int receiveEnded;

        // clientsGate で守る。相手ごとの最後の問い合わせの時刻（LocalSeconds）。
        private readonly object clientsGate = new object();
        private readonly Dictionary<EndPoint, double> clients = new Dictionary<EndPoint, double>();

        // pushGate で守る。状態を採用したら true にして通知スレッドを起こす。
        private readonly object pushGate = new object();
        private bool changed;

        public IPEndPoint LocalEndpoint { get; }
        public Task Completion { get; }

        private TimelineHost(LiteClockSyncHost clock, IPEndPoint endpoint, IPEndPoint? peer, FrameRate rate, long startFrame)
        {
            this.clock = clock;
            if (peer == null) state = new TimelineState(clock.SessionId, NewInstanceId(), 1, false, rate, startFrame, ToNanoseconds(clock.Now));
            else
            {
                // Clockがすでに Reference なら、Start から戻った時点で書き込めるようにする。
                redundancy = new TimelineRedundancy(rate, startFrame, NewInstanceId);
                bool ready = clock.TryRead(out double now, out ulong session, out HostRole role);
                redundancy.OnClock(ready, role, session, now);
                state = redundancy.State;
            }
            socket = new UdpClient(endpoint);
            raw = socket.Client;
            LocalEndpoint = (IPEndPoint)raw.LocalEndPoint!;
            raw.ReceiveTimeout = 100;
            if (peer != null)
            {
                try
                {
                    peerSocket = new UdpClient(peer.AddressFamily);
                    peerSocket.Connect(peer);
                    peerRaw = peerSocket.Client;
                }
                catch { peerSocket?.Dispose(); socket.Dispose(); throw; }
            }
            var receive = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var push = Task.Factory.StartNew(PushLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (peer == null) { Completion = Task.WhenAll(receive, push); return; }
            var poll = Task.Factory.StartNew(PeerLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Completion = Task.WhenAll(receive, push, poll);
        }

        /// <summary>停止中・<paramref name="startFrame"/> の状態で起動する。相手を設定したClockのホストには使えない。</summary>
        public static TimelineHost Start(LiteClockSyncHost clock, IPEndPoint endpoint, FrameRate rate, long startFrame = 0)
        {
            if (clock == null) throw new ArgumentNullException(nameof(clock));
            if (endpoint == null) throw new ArgumentNullException(nameof(endpoint));
            if (clock.Peer != null) throw new ArgumentException("The clock host has a peer. Pass the peer timeline host as well.", nameof(clock));
            RequireValid(rate);
            return new TimelineHost(clock, endpoint, null, rate, startFrame);
        }

        /// <summary>
        /// 相手のTimelineのホスト <paramref name="peer"/> と組んで起動する。すぐに返る。<paramref name="clock"/> には相手を設定したClockのホストを渡す。
        /// Clockが <see cref="HostRole.Reference"/> の間だけ書き込める。それ以外の間は相手の状態を写して配り、写す状態を受けるまでは問い合わせに応答しない。
        /// Clockが写す状態なしで <see cref="HostRole.Reference"/> になったときは、停止中・<paramref name="startFrame"/> の状態で始める。
        /// </summary>
        public static TimelineHost Start(LiteClockSyncHost clock, IPEndPoint endpoint, IPEndPoint peer, FrameRate rate, long startFrame = 0)
        {
            if (clock == null) throw new ArgumentNullException(nameof(clock));
            if (endpoint == null) throw new ArgumentNullException(nameof(endpoint));
            if (peer == null) throw new ArgumentNullException(nameof(peer));
            if (clock.Peer == null) throw new ArgumentException("The clock host has no peer. Start it with HostOptions.Peer, or start the timeline host without a peer.", nameof(clock));
            RequireValid(rate);
            return new TimelineHost(clock, endpoint, peer, rate, startFrame);
        }

        /// <summary>
        /// 書き込めるか。相手なしで起動したホストは常に true。相手と組んだホストは、Clockが <see cref="HostRole.Reference"/> の間だけ true。
        /// false の間は <see cref="Play"/>・<see cref="Stop"/>・<see cref="Locate"/>・<see cref="SetFrameRate"/> が
        /// <see cref="InvalidOperationException"/> を投げ、<see cref="Report"/> は何もしない。
        /// </summary>
        public bool IsWritable
        {
            get
            {
                if (redundancy == null) return true;
                lock (gate) return redundancy.IsWritable;
            }
        }

        /// <summary><see cref="IsWritable"/> が変わったときに、通信スレッドから出る。引数は新しい値。</summary>
        public event EventHandler<bool>? WritableChanged;

        /// <summary><see cref="Report"/> が無視するずれの上限（フレーム）。既定は0.5。</summary>
        public double ReportToleranceFrames
        {
            get { lock (gate) return reportToleranceFrames; }
            set
            {
                if (!(value >= 0) || double.IsInfinity(value)) throw new ArgumentOutOfRangeException(nameof(value));
                lock (gate) reportToleranceFrames = value;
            }
        }

        // 次の4つは、相手と組んだホストが配る状態をまだ持たない間は InvalidOperationException を投げる。
        // CurrentFrame と Position は、Clockがセッションを切り替えてから状態が追いつくまでの間（10msほど）も投げる。
        public bool Playing => State.Playing;
        public FrameRate FrameRate => State.Rate;
        public long CurrentFrame => Positioned(out double now).FrameAt(now);
        /// <summary>いまの位置。状態と時刻を1回ずつ読むので、フレーム、レート、再生中かどうか、端数つきの位置が食い違わない。</summary>
        public TimelinePosition Position => Positioned(out double now).ToPosition(now);

        /// <summary>
        /// いまの位置を読む。相手と組んだホストが配る状態をまだ持たない間は false。
        /// Clockがセッションを切り替えてから状態が追いつくまでの間（10msほど）も、別の系列の時刻と状態を混ぜないよう false。
        /// </summary>
        public bool TryRead(out TimelinePosition position)
        {
            if (!TryGetPositionState(out var current, out double now)) { position = default; return false; }
            position = current.ToPosition(now);
            return true;
        }

        private TimelineState Positioned(out double now)
        {
            if (!TryGetPositionState(out var current, out now)) throw new InvalidOperationException("The timeline host has no state to serve yet.");
            return current;
        }

        // 状態と、その状態と同じClockのセッションの時刻を読む。セッションが食い違えば false。
        private bool TryGetPositionState(out TimelineState current, out double now)
        {
            if (!TryGetState(out current) || !clock.TryRead(out now, out ulong session, out _) || session != current.ClockSession)
            {
                now = 0;
                return false;
            }
            return true;
        }

        internal TimelineState State
        {
            get
            {
                if (!TryGetState(out var current)) throw new InvalidOperationException("The timeline host has no state to serve yet.");
                return current;
            }
        }

        private bool TryGetState(out TimelineState current)
        {
            lock (gate)
            {
                current = state;
                return redundancy == null || redundancy.HasState;
            }
        }

        /// <summary>直近3秒以内に問い合わせてきた相手の数。状態が変わると、この相手たちへすぐに知らせる。</summary>
        public int ClientCount
        {
            get
            {
                double now = LocalSeconds();
                lock (clientsGate)
                {
                    int count = 0;
                    foreach (double seen in clients.Values) if (now - seen < ClientLifetimeSeconds) count++;
                    return count;
                }
            }
        }

        /// <summary>いまのフレームから再生する。再生中なら何もしない。</summary>
        public void Play()
        {
            lock (gate)
            {
                ThrowIfDisposed();
                RequireWritable();
                if (state.Playing) return;
                double now = clock.Now;
                Adopt(true, state.Rate, state.FrameAt(now), now);
            }
        }

        /// <summary>いまのフレームで止める。停止中なら何もしない。</summary>
        public void Stop()
        {
            lock (gate)
            {
                ThrowIfDisposed();
                RequireWritable();
                if (!state.Playing) return;
                double now = clock.Now;
                Adopt(false, state.Rate, state.FrameAt(now), now);
            }
        }

        /// <summary>再生中か停止中かは変えずに <paramref name="frame"/> へ移る。</summary>
        public void Locate(long frame)
        {
            lock (gate)
            {
                ThrowIfDisposed();
                RequireWritable();
                Adopt(state.Playing, state.Rate, frame, clock.Now);
            }
        }

        /// <summary>いまのフレーム番号を保ったままフレームレートを変える。同じレートなら何もしない。</summary>
        public void SetFrameRate(FrameRate rate)
        {
            RequireValid(rate);
            lock (gate)
            {
                ThrowIfDisposed();
                RequireWritable();
                if (state.Rate.Equals(rate)) return;
                double now = clock.Now;
                Adopt(state.Playing, rate, state.FrameAt(now), now);
            }
        }

        /// <summary>
        /// 外部の再生系の位置を知らせる。共通時刻 <paramref name="hostSecondsAtFrameStart"/> に <paramref name="frame"/> が始まった、という意味。
        /// 再生中かどうかが同じで、ずれが <see cref="ReportToleranceFrames"/> 以内なら何もしない。書き込めない間も何もしない。
        /// </summary>
        public void Report(bool playing, long frame, double hostSecondsAtFrameStart)
        {
            double t = hostSecondsAtFrameStart;
            if (!(t >= 0) || double.IsInfinity(t)) throw new ArgumentOutOfRangeException(nameof(hostSecondsAtFrameStart));
            lock (gate)
            {
                ThrowIfDisposed();
                if (redundancy != null && !redundancy.IsWritable) return;
                if (playing == state.Playing && Math.Abs(frame - state.PositionAt(t)) <= reportToleranceFrames) return;
                Adopt(playing, state.Rate, frame, t);
            }
        }

        /// <summary>受信と通知を止めてソケットを閉じる。時計のホストは破棄しない。</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            socket.Dispose();
            peerSocket?.Dispose();
            lock (pushGate) Monitor.PulseAll(pushGate);
        }

        // 書き込みで新しい状態を採用する唯一の場所。改訂番号を1増やし、通知スレッドを起こす。gate を持った状態で呼ぶ。
        private void Adopt(bool playing, FrameRate rate, long anchorFrame, double anchorHostSeconds)
        {
            if (redundancy != null)
            {
                redundancy.Write(playing, rate, anchorFrame, anchorHostSeconds);
                state = redundancy.State;
            }
            else state = new TimelineState(state.ClockSession, state.Instance, state.Revision + 1, playing, rate,
                anchorFrame, ToNanoseconds(anchorHostSeconds));
            SignalPush();
        }

        private void SignalPush()
        {
            lock (pushGate) { changed = true; Monitor.PulseAll(pushGate); }
        }

        private bool Closing => Volatile.Read(ref disposed) != 0 || Volatile.Read(ref receiveEnded) != 0;

        private void Run()
        {
            var buffer = new byte[TimelinePacket.Size + 1];
            try
            {
                while (Volatile.Read(ref disposed) == 0)
                {
                    try
                    {
                        EndPoint remote = new IPEndPoint(LocalEndpoint.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
                        // 64バイトより長いデータグラムは MessageSize（一時的なエラー）か長さ違いで捨てる。
                        int length = raw.ReceiveFrom(buffer, ref remote);
                        if (length != TimelinePacket.Size) continue;
                        if (!TimelinePacket.TryDecode(buffer.AsSpan(0, length).ToArray(), out var request) || request.Type != TimelinePacket.Query) continue;
                        // 配る状態がまだなくても相手は覚え、状態ができたときに通知が届くようにする。
                        Remember(remote);
                        if (TryGetState(out var current)) SendTo(TimelinePacket.NewState(request.Sequence, current).Encode(), remote);
                    }
                    catch (SocketException ex) when (Transient(ex)) { }
                }
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
            catch (SocketException) when (Volatile.Read(ref disposed) != 0) { }
            finally
            {
                // 先に印を付けてから閉じる。通知スレッドは閉じたソケットの例外を終了として扱う。
                Interlocked.Exchange(ref receiveEnded, 1);
                socket.Dispose();
                lock (pushGate) Monitor.PulseAll(pushGate);
            }
        }

        // 問い合わせの送信元を覚える。上限に達していれば、期限切れを捨ててから空きがあるときだけ加える。
        private void Remember(EndPoint remote)
        {
            double now = LocalSeconds();
            lock (clientsGate)
            {
                if (!clients.ContainsKey(remote) && clients.Count >= MaxClients)
                {
                    Forget(now);
                    if (clients.Count >= MaxClients) return;
                }
                clients[remote] = now;
            }
        }

        // 期限切れの相手を捨てる。clientsGate を持った状態で呼ぶ。
        private void Forget(double now)
        {
            List<EndPoint>? expired = null;
            foreach (var pair in clients)
                if (now - pair.Value >= ClientLifetimeSeconds) (expired ??= new List<EndPoint>()).Add(pair.Key);
            if (expired != null) foreach (var key in expired) clients.Remove(key);
        }

        // 状態を採用するたびに、覚えている相手へ PushOffsets の各時点で最新の状態を送る。
        // 再送の途中で状態がまた変わったら、その時点から数え直す。
        private void PushLoop()
        {
            try
            {
                double changedAt = 0;
                int next = PushOffsets.Length;
                while (true)
                {
                    lock (pushGate)
                    {
                        if (Closing) return;
                        if (changed) { changed = false; changedAt = LocalSeconds(); next = 0; }
                        else if (next >= PushOffsets.Length) { Monitor.Wait(pushGate); continue; }
                        else
                        {
                            double wait = changedAt + PushOffsets[next] - LocalSeconds();
                            if (wait > 0) { Monitor.Wait(pushGate, Math.Max(1, (int)Math.Ceiling(wait * 1000))); continue; }
                        }
                    }
                    next++;
                    if (TryGetState(out var current)) Push(TimelinePacket.NewState(0, current).Encode());
                }
            }
            catch (ObjectDisposedException) when (Closing) { }
            catch (SocketException) when (Closing) { }
        }

        private void Push(byte[] packet)
        {
            var targets = new List<EndPoint>();
            double now = LocalSeconds();
            lock (clientsGate)
            {
                Forget(now);
                targets.AddRange(clients.Keys);
            }
            foreach (var target in targets) SendTo(packet, target);
        }

        // 相手のTimelineのホストへ PeerPollSeconds ごとに問い合わせ、届いた状態（応答と即時通知）を規則に渡す。
        // 応答は Sequence が0でなく、即時通知は0。書き込める間は応答でだけ追い越す（TimelineRedundancy.OnPeerState）。
        // Clockの読みは TickMilliseconds ほどの間隔で渡す（相手と通信できなくても昇格を見逃さない）。
        private void PeerLoop()
        {
            // UdpClient.Dispose は Client を null にするので、取っておいた Socket を使う。
            var peer = peerRaw!;
            // 64バイトより長いデータグラムを区別できるよう1バイト多く受ける。
            byte[] buffer = new byte[TimelinePacket.Size + 1], packet = new byte[TimelinePacket.Size];
            ulong sequence = 0;
            double nextQuery = double.NegativeInfinity;
            try
            {
                while (!Closing)
                {
                    bool failed = false;
                    try
                    {
                        double now = LocalSeconds();
                        if (now >= nextQuery)
                        {
                            // 送信が失敗しても次の問い合わせは PeerPollSeconds 後。
                            nextQuery = now + PeerPollSeconds;
                            peer.Send(TimelinePacket.NewQuery(unchecked(++sequence)).Encode());
                        }
                        if (peer.Poll(TickMilliseconds * 1000, SelectMode.SelectRead))
                        {
                            int length = peer.Receive(buffer);
                            if (length == TimelinePacket.Size)
                            {
                                Buffer.BlockCopy(buffer, 0, packet, 0, TimelinePacket.Size);
                                if (TimelinePacket.TryDecode(packet, out var received) && received.Type == TimelinePacket.State)
                                    MirrorPeer(received.Body, received.Sequence != 0);
                            }
                        }
                    }
                    // 相手のソケットの失敗は、種類を問わず一時的なものとして捨てる（相手が止まっていると、Windows では
                    // 接続したUDPソケットが ConnectionReset を返す）。失敗が続いても空回りしないよう、少し待つ。
                    catch (SocketException) when (!Closing) { failed = true; }
                    ReadClock();
                    if (failed) Thread.Sleep(TickMilliseconds);
                }
            }
            catch (ObjectDisposedException) when (Closing) { }
            catch (SocketException) when (Closing) { }
            finally { peerSocket!.Dispose(); }
        }

        private void MirrorPeer(TimelineState peer, bool reply)
        {
            bool changedState;
            lock (gate)
            {
                changedState = redundancy!.OnPeerState(peer, reply);
                if (changedState) state = redundancy.State;
            }
            if (changedState) SignalPush();
        }

        // Clockの役割とセッションIDを規則に渡す。書き込めるかどうかが変わったら、ロックの外で WritableChanged を出す。
        private void ReadClock()
        {
            bool ready = clock.TryRead(out double now, out ulong session, out HostRole role);
            bool changedState, wasWritable, writable;
            lock (gate)
            {
                wasWritable = redundancy!.IsWritable;
                changedState = redundancy.OnClock(ready, role, session, now);
                writable = redundancy.IsWritable;
                if (changedState) state = redundancy.State;
            }
            if (changedState) SignalPush();
            if (writable == wasWritable || Volatile.Read(ref disposed) != 0) return;
            try { WritableChanged?.Invoke(this, writable); }
            catch (Exception) { }
        }

        // 1つの相手への送信の失敗（HostUnreachable など）は捨て、ほかの相手への応答と通知を続ける。
        private void SendTo(byte[] packet, EndPoint remote)
        {
            try { raw.SendTo(packet, remote); }
            catch (SocketException) when (!Closing) { }
        }

        // コアの LiteClockSyncHost と同じ一時的なエラーの集合。TimelineClient も使う。
        internal static bool Transient(SocketException ex) => ex.SocketErrorCode == SocketError.TimedOut ||
            ex.SocketErrorCode == SocketError.WouldBlock || ex.SocketErrorCode == SocketError.ConnectionReset ||
            ex.SocketErrorCode == SocketError.ConnectionRefused || ex.SocketErrorCode == SocketError.MessageSize;

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(TimelineHost));
        }

        // gate を持った状態で呼ぶ。
        private void RequireWritable()
        {
            if (redundancy != null && !redundancy.IsWritable)
                throw new InvalidOperationException("The timeline host is mirroring its peer and cannot be written to.");
        }

        // 未初期化のレートを載せた状態は TryDecode で拒まれるので、ここで止める。
        private static void RequireValid(FrameRate rate)
        {
            if (rate.Denominator == 0 || rate.NominalFramesPerSecond < 1)
                throw new ArgumentException("Frame rate is not initialized.", nameof(rate));
        }

        // 0以上の有限の秒をナノ秒にする。long に収まらない値は long.MaxValue に丸める。
        internal static long ToNanoseconds(double seconds)
        {
            double ns = Math.Round(seconds * 1e9);
            return ns >= long.MaxValue ? long.MaxValue : (long)ns;
        }

        private static double LocalSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        private static ulong NewInstanceId()
        {
            var bytes = new byte[8];
            using (var rng = RandomNumberGenerator.Create())
            {
                ulong id;
                do { rng.GetBytes(bytes); id = BitConverter.ToUInt64(bytes, 0); } while (id == 0);
                return id;
            }
        }
    }
}
