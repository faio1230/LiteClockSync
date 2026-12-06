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
    /// すべての公開メンバーは複数スレッドから呼べる。
    /// </summary>
    public sealed class TimelineHost : IDisposable
    {
        public const int DefaultPort = 45881;

        // 問い合わせてきた相手を覚えておく時間と件数の上限。
        private const double ClientLifetimeSeconds = 3.0;
        private const int MaxClients = 256;
        // 状態を採用してから通知を送る時点（秒）。最初は即時、その後は再送。
        private static readonly double[] PushOffsets = { 0, 0.010, 0.030 };

        private readonly LiteClockSyncHost clock;
        private readonly UdpClient socket;
        // UdpClient.Dispose は Client を null にするので、通信スレッドはこちらを使う。破棄後は ObjectDisposedException になる。
        private readonly Socket raw;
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

        private TimelineHost(LiteClockSyncHost clock, IPEndPoint endpoint, FrameRate rate, long startFrame)
        {
            this.clock = clock;
            state = new TimelineState(clock.SessionId, NewInstanceId(), 1, false, rate, startFrame, ToNanoseconds(clock.Now));
            socket = new UdpClient(endpoint);
            raw = socket.Client;
            LocalEndpoint = (IPEndPoint)raw.LocalEndPoint!;
            raw.ReceiveTimeout = 100;
            var receive = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var push = Task.Factory.StartNew(PushLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Completion = Task.WhenAll(receive, push);
        }

        /// <summary>停止中・<paramref name="startFrame"/> の状態で起動する。</summary>
        public static TimelineHost Start(LiteClockSyncHost clock, IPEndPoint endpoint, FrameRate rate, long startFrame = 0)
        {
            if (clock == null) throw new ArgumentNullException(nameof(clock));
            if (endpoint == null) throw new ArgumentNullException(nameof(endpoint));
            RequireValid(rate);
            return new TimelineHost(clock, endpoint, rate, startFrame);
        }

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

        public bool Playing => State.Playing;
        public FrameRate FrameRate => State.Rate;
        public long CurrentFrame => State.FrameAt(clock.Now);
        /// <summary>いまの位置。状態と時刻を1回ずつ読むので、フレーム、レート、再生中かどうか、端数つきの位置が食い違わない。</summary>
        public TimelinePosition Position => State.ToPosition(clock.Now);

        internal TimelineState State { get { lock (gate) return state; } }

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
                if (state.Rate.Equals(rate)) return;
                double now = clock.Now;
                Adopt(state.Playing, rate, state.FrameAt(now), now);
            }
        }

        /// <summary>
        /// 外部の再生系の位置を知らせる。共通時刻 <paramref name="hostSecondsAtFrameStart"/> に <paramref name="frame"/> が始まった、という意味。
        /// 再生中かどうかが同じで、ずれが <see cref="ReportToleranceFrames"/> 以内なら何もしない。
        /// </summary>
        public void Report(bool playing, long frame, double hostSecondsAtFrameStart)
        {
            double t = hostSecondsAtFrameStart;
            if (!(t >= 0) || double.IsInfinity(t)) throw new ArgumentOutOfRangeException(nameof(hostSecondsAtFrameStart));
            lock (gate)
            {
                ThrowIfDisposed();
                if (playing == state.Playing && Math.Abs(frame - state.PositionAt(t)) <= reportToleranceFrames) return;
                Adopt(playing, state.Rate, frame, t);
            }
        }

        /// <summary>受信と通知を止めてソケットを閉じる。時計のホストは破棄しない。</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            socket.Dispose();
            lock (pushGate) Monitor.PulseAll(pushGate);
        }

        // 新しい状態を採用する唯一の場所。改訂番号を1増やし、通知スレッドを起こす。gate を持った状態で呼ぶ。
        private void Adopt(bool playing, FrameRate rate, long anchorFrame, double anchorHostSeconds)
        {
            state = new TimelineState(state.ClockSession, state.Instance, state.Revision + 1, playing, rate,
                anchorFrame, ToNanoseconds(anchorHostSeconds));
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
                        Remember(remote);
                        SendTo(TimelinePacket.NewState(request.Sequence, State).Encode(), remote);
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
                    Push(TimelinePacket.NewState(0, State).Encode());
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

        // 未初期化のレートを載せた状態は TryDecode で拒まれるので、ここで止める。
        private static void RequireValid(FrameRate rate)
        {
            if (rate.Denominator == 0 || rate.NominalFramesPerSecond < 1)
                throw new ArgumentException("Frame rate is not initialized.", nameof(rate));
        }

        // 0以上の有限の秒をナノ秒にする。long に収まらない値は long.MaxValue に丸める。
        private static long ToNanoseconds(double seconds)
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
