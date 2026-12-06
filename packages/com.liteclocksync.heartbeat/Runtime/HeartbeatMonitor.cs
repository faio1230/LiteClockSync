#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LiteClockSync.Heartbeat
{
    /// <summary><see cref="HeartbeatMonitor"/> の設定。</summary>
    public sealed class HeartbeatMonitorOptions
    {
        private static readonly TimeSpan MinThreshold = TimeSpan.FromMilliseconds(3);
        private static readonly TimeSpan MaxThreshold = TimeSpan.FromMinutes(1);
        private TimeSpan lostAfter = TimeSpan.FromMilliseconds(100);
        private TimeSpan? stallAfter = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// 最後のパケットからこれを超えたら <see cref="PeerState.Lost"/>。3ms以上1分以下。既定は100ms。
        /// 相手の送信間隔の3倍のほうが長ければ、そちらを使う。
        /// </summary>
        public TimeSpan LostAfter
        {
            get => lostAfter;
            set { Validate(value); lostAfter = value; }
        }

        /// <summary>
        /// counter が最後に変わってからこれを超えたら <see cref="PeerState.Stalled"/>。null で無効。設定するなら3ms以上1分以下。既定は100ms。
        /// 相手の送信間隔の3倍のほうが長ければ、そちらを使う。
        /// </summary>
        public TimeSpan? StallAfter
        {
            get => stallAfter;
            set { if (value.HasValue) Validate(value.Value); stallAfter = value; }
        }

        /// <summary>
        /// <see cref="LostAfter"/> と <see cref="StallAfter"/> を、どちらも <paramref name="frames"/> フレーム分（<paramref name="frames"/> / <paramref name="framesPerSecond"/> 秒）にする。
        /// <paramref name="framesPerSecond"/> は1〜1000、<paramref name="frames"/> は1〜1000。結果が3ms〜1分に入らなければ例外。
        /// </summary>
        public static HeartbeatMonitorOptions ForFrameRate(double framesPerSecond, int frames = 3)
        {
            if (!(framesPerSecond >= 1 && framesPerSecond <= 1000)) throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
            if (frames < 1 || frames > 1000) throw new ArgumentOutOfRangeException(nameof(frames));
            // TimeSpan.FromSeconds はミリ秒に丸める実行環境があるため、Ticks で作る。
            var threshold = TimeSpan.FromTicks((long)Math.Round(frames * (double)TimeSpan.TicksPerSecond / framesPerSecond));
            return new HeartbeatMonitorOptions { LostAfter = threshold, StallAfter = threshold };
        }

        private static void Validate(TimeSpan value)
        {
            if (value < MinThreshold || value > MaxThreshold) throw new ArgumentOutOfRangeException(nameof(value));
        }
    }

    /// <summary>
    /// Heartbeatのパケットを受けて、相手ごとに <see cref="PeerState.Alive"/>・<see cref="PeerState.Stalled"/>・<see cref="PeerState.Lost"/> を判定する受け手。
    /// 検知してイベントを出すだけで、切り替えはしない。すべての公開メンバーは複数スレッドから呼べる。
    /// </summary>
    public sealed class HeartbeatMonitor : IDisposable
    {
        private const int StopCheckMilliseconds = 100;
        private const int ReceiveBufferSize = 2048;
        private static readonly long EvaluatePeriod = Stopwatch.Frequency * 2 / 1000;

        private readonly Socket socket;
        private readonly PeerTracker tracker;
        private readonly object gate = new object();
        private readonly long origin = Stopwatch.GetTimestamp();
        private readonly ManualResetEventSlim stop = new ManualResetEventSlim(false);
        private readonly TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private int runningThreads = 2;
        private Exception? failure;
        private double stoppedAt;   // gate の中で、stop と一緒に決める
        private int disposed;

        /// <summary>受信しているローカルのエンドポイント（ポート0で始めたときは実際のポート）。</summary>
        public IPEndPoint LocalEndpoint { get; }

        /// <summary>
        /// 相手の状態が変わったとき、または相手が起動し直したときに、判定スレッドから呼ばれる。
        /// ハンドラーが投げた例外は捨て、判定は続ける。ハンドラーが長く止まると、その間の判定が遅れる。
        /// <see cref="Dispose"/> は判定スレッドの終わりを待たないので、<see cref="Dispose"/> の直後にいくつか届くことがある。
        /// </summary>
        public event EventHandler<PeerChangedEventArgs>? PeerChanged;

        /// <summary>受信スレッドと判定スレッドの両方が終わると完了する。</summary>
        public Task Completion => completion.Task;

        private HeartbeatMonitor(Socket socket, HeartbeatMonitorOptions options)
        {
            this.socket = socket;
            LocalEndpoint = (IPEndPoint)socket.LocalEndPoint;
            tracker = new PeerTracker(options.LostAfter.TotalSeconds, options.StallAfter?.TotalSeconds);
            var receiver = new Thread(ReceiveLoop) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "LiteClockSync Heartbeat receiver" };
            var evaluator = new Thread(EvaluateLoop) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "LiteClockSync Heartbeat evaluator" };
            try
            {
                receiver.Start();
                evaluator.Start();
            }
            catch
            {
                stop.Set();
                throw;
            }
        }

        /// <summary><paramref name="listen"/> で受け始める。<paramref name="options"/> の値は開始時に写し取る。</summary>
        public static HeartbeatMonitor Start(IPEndPoint listen, HeartbeatMonitorOptions? options = null)
        {
            if (listen == null) throw new ArgumentNullException(nameof(listen));
            var socket = new Socket(listen.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Bind(listen);
                return new HeartbeatMonitor(socket, options ?? new HeartbeatMonitorOptions());
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 相手を前もって登録する。パケットを受けるまでは <see cref="PeerState.Lost"/>・<see cref="PeerStatus.Seen"/> が false で一覧に載り、イベントは出さない。
        /// 相手は最大256件で、超えた分は無視する。
        /// </summary>
        public void Expect(IPAddress source, ushort channel = 0)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            lock (gate) tracker.Expect(source, channel);
        }

        /// <summary>
        /// 全相手のスナップショット（加わった順）。状態は判定スレッドが最後に決めたもの。
        /// 破棄した後は、破棄した時点のスナップショットを返す（経過時間も破棄した時点で止まる）。
        /// </summary>
        public IReadOnlyList<PeerStatus> Peers
        {
            get { lock (gate) return tracker.Snapshot(stop.IsSet ? stoppedAt : Now()); }
        }

        /// <summary>受信と判定を止め、ソケットを閉じる。待たずに戻る。何度呼んでもよい。</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (gate)
            {
                stoppedAt = Now();
                stop.Set();
            }
            socket.Dispose();   // 受信の待ちを解く
        }

        private double Now() => (Stopwatch.GetTimestamp() - origin) / (double)Stopwatch.Frequency;

        private void ReceiveLoop()
        {
            // パケットごとに確保しないよう、受信は1つの SocketAsyncEventArgs を使い回す（同期の ReceiveFrom は送信元の EndPoint を毎回作る）。
            // バッファーは40バイトより十分大きく取り、ふつうの長さのパケットで MessageSize にならないようにする。長さは TryRead が確かめる。
            var received = new ManualResetEventSlim(false);
            var args = new SocketAsyncEventArgs();
            args.SetBuffer(new byte[ReceiveBufferSize], 0, ReceiveBufferSize);
            args.RemoteEndPoint = new IPEndPoint(LocalEndpoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
            args.Completed += (sender, e) => received.Set();
            bool pending = false;
            try
            {
                while (!stop.IsSet)
                {
                    received.Reset();
                    try
                    {
                        pending = socket.ReceiveFromAsync(args);
                    }
                    catch (ObjectDisposedException) when (stop.IsSet)
                    {
                        break;
                    }
                    if (pending)
                    {
                        // Dispose がソケットを閉じると、待っている受信は OperationAborted で終わる。念のため stop も一定間隔で確かめる。
                        while (!received.Wait(StopCheckMilliseconds))
                            if (stop.IsSet) return;
                        pending = false;
                    }
                    if (args.SocketError != SocketError.Success)
                    {
                        if (stop.IsSet) break;
                        // エラー（ConnectionReset など）は捨てるが、続くときに空回りしないよう少し待つ。
                        // 長すぎるパケット（MessageSize）は次の受信に影響しないので待たない。
                        if (args.SocketError != SocketError.MessageSize) stop.Wait(1);
                        continue;
                    }
                    if (!HeartbeatPacket.TryRead(args.Buffer!, args.BytesTransferred, out var packet)) continue;
                    var address = ((IPEndPoint)args.RemoteEndPoint!).Address;
                    lock (gate)
                    {
                        if (stop.IsSet) break;
                        tracker.Receive(address, packet, Now());
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                socket.Dispose();
                // 受信が終わっていないうちは、args を破棄しない（終わったときに使われる）。
                if (!pending) args.Dispose();
                ThreadFinished();
            }
        }

        private void EvaluateLoop()
        {
            var changes = new List<PeerChangedEventArgs>();
            try
            {
                long due = Stopwatch.GetTimestamp();
                while (true)
                {
                    due += EvaluatePeriod;
                    // 判定に1ms未満の精度はいらないので、スピンしない待ちを使う。
                    PreciseWait.UntilCoarse(due, stop);
                    long woke = Stopwatch.GetTimestamp();
                    // 遅れたら詰めて回さず、起きた時刻から取り直す。
                    if (due + EvaluatePeriod <= woke) due = woke;
                    lock (gate)
                    {
                        if (stop.IsSet) break;
                        tracker.Evaluate(Now(), changes);
                    }
                    // ハンドラーはロックの外で呼ぶ。
                    foreach (var change in changes) Raise(change);
                    changes.Clear();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                PreciseWait.ReleaseCurrentThread();
                ThreadFinished();
            }
        }

        // ハンドラーを1つずつ呼び、投げた例外は捨てる（ほかのハンドラーと判定を止めない）。
        private void Raise(PeerChangedEventArgs change)
        {
            var handlers = PeerChanged;
            if (handlers == null) return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try { ((EventHandler<PeerChangedEventArgs>)handler)(this, change); }
                catch (Exception) { }
            }
        }

        private void ThreadFinished()
        {
            if (Interlocked.Decrement(ref runningThreads) != 0) return;
            var ex = Volatile.Read(ref failure);
            if (ex != null) completion.TrySetException(ex);
            else completion.TrySetResult(true);
        }
    }
}
