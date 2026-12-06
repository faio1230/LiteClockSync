#nullable enable
using System;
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

        private readonly LiteClockSyncHost clock;
        private readonly UdpClient socket;
        private readonly object gate = new object();
        private TimelineState state;
        private double reportToleranceFrames = 0.5;
        private int disposed;

        public IPEndPoint LocalEndpoint { get; }
        public Task Completion { get; }

        private TimelineHost(LiteClockSyncHost clock, IPEndPoint endpoint, FrameRate rate, long startFrame)
        {
            this.clock = clock;
            state = new TimelineState(clock.SessionId, NewInstanceId(), 1, false, rate, startFrame, ToNanoseconds(clock.Now));
            socket = new UdpClient(endpoint);
            LocalEndpoint = (IPEndPoint)socket.Client.LocalEndPoint!;
            socket.Client.ReceiveTimeout = 100;
            Completion = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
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

        internal TimelineState State { get { lock (gate) return state; } }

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

        /// <summary>受信を止めてソケットを閉じる。時計のホストは破棄しない。</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) socket.Dispose();
        }

        // 新しい状態を採用する唯一の場所。改訂番号を1増やす。gate を持った状態で呼ぶ。
        private void Adopt(bool playing, FrameRate rate, long anchorFrame, double anchorHostSeconds)
        {
            state = new TimelineState(state.ClockSession, state.Instance, state.Revision + 1, playing, rate,
                anchorFrame, ToNanoseconds(anchorHostSeconds));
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
                        if (!TimelinePacket.TryDecode(bytes, out var request) || request.Type != TimelinePacket.Query) continue;
                        byte[] reply = TimelinePacket.NewState(request.Sequence, State).Encode();
                        socket.Send(reply, reply.Length, remote);
                    }
                    catch (SocketException ex) when (Transient(ex)) { }
                }
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
            catch (SocketException) when (Volatile.Read(ref disposed) != 0) { }
            finally { socket.Dispose(); }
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
