#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LiteClockSync.Timeline
{
    public enum TimelineSyncState { Acquiring, Locked, Freewheel, NoSignal, Closed }

    public sealed class TimelineClientOptions
    {
        /// <summary>問い合わせの間隔。10ミリ秒から1分まで。</summary>
        public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);
        /// <summary>最後に状態を受けてからこの時間を超えると <see cref="TimelineSyncState.Freewheel"/>。<see cref="PollInterval"/> より大きくする。</summary>
        public TimeSpan FreewheelAfter { get; set; } = TimeSpan.FromSeconds(3);
        /// <summary>最後に状態を受けてからこの時間を超えると <see cref="TimelineSyncState.NoSignal"/>。null は上限なし。指定するなら <see cref="FreewheelAfter"/> 以上。</summary>
        public TimeSpan? FreewheelLimit { get; set; }

        internal void Validate()
        {
            if (PollInterval < TimeSpan.FromMilliseconds(10) || PollInterval > TimeSpan.FromMinutes(1))
                throw new ArgumentOutOfRangeException(nameof(PollInterval));
            if (FreewheelAfter <= PollInterval) throw new ArgumentOutOfRangeException(nameof(FreewheelAfter));
            if (FreewheelLimit.HasValue && FreewheelLimit.Value < FreewheelAfter) throw new ArgumentOutOfRangeException(nameof(FreewheelLimit));
        }
    }

    /// <summary>ある時点のタイムラインの位置。</summary>
    public readonly struct TimelinePosition
    {
        public long Frame { get; }
        /// <summary>フレームの中の端数を含む位置（フレーム単位）。小数点以下を切り捨てると <see cref="Frame"/>。停止中は <see cref="Frame"/> と同じ。</summary>
        public double ExactFrame { get; }
        public FrameRate Rate { get; }
        public bool Playing { get; }

        internal TimelinePosition(long frame, double exactFrame, FrameRate rate, bool playing)
        { Frame = frame; ExactFrame = exactFrame; Rate = rate; Playing = playing; }

        /// <summary><see cref="Timecode.Format"/> の形式。<c>default(TimelinePosition)</c> では空文字列。</summary>
        public override string ToString() => Rate.Denominator == 0 ? string.Empty : Timecode.Format(Frame, Rate);
    }

    /// <summary>ある時点のクライアントの状態。変更されない。</summary>
    public sealed class TimelineStatus
    {
        public TimelineSyncState State { get; }
        /// <summary>採用中のタイムライン状態の時計セッションID。なければ0。</summary>
        public ulong ClockSessionId { get; }
        /// <summary>採用中のタイムライン状態の改訂番号。なければ0。</summary>
        public ulong Revision { get; }
        /// <summary>最後に有効な状態パケットを受けてからの秒。まだ受けていなければ正の無限大。</summary>
        public double SecondsSinceHost { get; }

        internal TimelineStatus(TimelineSyncState state, ulong clockSessionId, ulong revision, double secondsSinceHost)
        { State = state; ClockSessionId = clockSessionId; Revision = revision; SecondsSinceHost = secondsSinceHost; }
    }

    public sealed class TimelineChangedEventArgs : EventArgs
    {
        /// <summary>このセッションとインスタンスで最初の状態なら true。</summary>
        public bool IsFirst { get; }
        /// <summary>直前の状態で再生中だったか。直前の状態がなければ false。</summary>
        public bool WasPlaying { get; }
        public bool Playing { get; }
        /// <summary>直前の状態のフレームレート。直前の状態がなければ <see cref="Rate"/> と同じ。</summary>
        public FrameRate PreviousRate { get; }
        public FrameRate Rate { get; }
        /// <summary>新しい状態の位置から、古い状態が同じ時刻に示した位置を引いたもの。<see cref="IsFirst"/> なら0。</summary>
        public long FrameDelta { get; }

        internal TimelineChangedEventArgs(bool isFirst, bool wasPlaying, bool playing, FrameRate previousRate, FrameRate rate, long frameDelta)
        { IsFirst = isFirst; WasPlaying = wasPlaying; Playing = playing; PreviousRate = previousRate; Rate = rate; FrameDelta = frameDelta; }
    }

    /// <summary>
    /// <see cref="TimelineHost"/> に問い合わせてタイムラインの状態を受け取り、共通時計の時刻から位置を求めるクライアント。
    /// 公開メンバーは複数スレッドから呼べる。イベントは通信スレッドから発生する。
    /// </summary>
    public sealed class TimelineClient : IDisposable
    {
        // 受信を待つ最長の時間。状態の評価と StateChanged はこの間隔より遅れない。
        private const int TickMilliseconds = 20;

        private readonly LiteClockSyncClient clock;
        // 候補ごとの接続済みのソケット。Clockのクライアントの候補と同じ順。
        private readonly UdpClient[] sockets;
        // UdpClient.Dispose は Client を null にするので、通信スレッドはこちらを使う。破棄後は ObjectDisposedException になる。
        private readonly Socket[] raws;
        private readonly double pollInterval, freewheelAfter, freewheelLimit;
        private readonly ManualResetEventSlim stop = new ManualResetEventSlim();
        private readonly object lifecycle = new object();
        private readonly object gate = new object();
        private bool disposed;
        private volatile bool closed;
        private ulong sequence;

        // gate で守る。
        private bool hasState;
        private TimelineState current;
        private double lastReceived = double.NegativeInfinity;

        public Task Completion { get; }

        public event EventHandler<TimelineChangedEventArgs>? TimelineChanged;
        public event EventHandler<TimelineSyncState>? StateChanged;

        private TimelineClient(LiteClockSyncClient clock, IPEndPoint[] hosts, TimelineClientOptions options)
        {
            this.clock = clock;
            pollInterval = options.PollInterval.TotalSeconds;
            freewheelAfter = options.FreewheelAfter.TotalSeconds;
            freewheelLimit = options.FreewheelLimit?.TotalSeconds ?? double.PositiveInfinity;
            sockets = new UdpClient[hosts.Length];
            raws = new Socket[hosts.Length];
            try
            {
                for (int i = 0; i < hosts.Length; i++)
                {
                    sockets[i] = new UdpClient(hosts[i].AddressFamily);
                    raws[i] = sockets[i].Client;
                    sockets[i].Connect(hosts[i]);
                }
            }
            catch
            {
                foreach (var s in sockets) s?.Dispose();
                stop.Dispose();
                throw;
            }
            Completion = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        /// <summary>
        /// <paramref name="host"/> の <see cref="TimelineHost"/> に接続する。時刻は <paramref name="clock"/> の共通時計を使う。
        /// <paramref name="clock"/> の候補が1つでなければ <see cref="ArgumentException"/>。
        /// </summary>
        public static TimelineClient Connect(LiteClockSyncClient clock, IPEndPoint host, TimelineClientOptions? options = null)
        {
            if (clock == null) throw new ArgumentNullException(nameof(clock));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (clock.Hosts.Count != 1)
                throw new ArgumentException("Pass one timeline host for each host candidate of the clock, in the same order.", nameof(host));
            options = options ?? new TimelineClientOptions();
            options.Validate();
            return new TimelineClient(clock, new[] { host }, options);
        }

        /// <summary>
        /// <paramref name="clock"/> の候補（<see cref="LiteClockSyncClient.Hosts"/>）と同じ順で、それぞれと対になる <see cref="TimelineHost"/> を渡して接続する。
        /// 全候補に問い合わせ続けるが、採用するのは受けた時点の <see cref="LiteClockSyncClient.CurrentHostIndex"/> と同じ番号の候補の状態だけ。
        /// 候補の数が <paramref name="clock"/> と違う、空、null の要素、アドレスファミリーの混在は <see cref="ArgumentException"/>。
        /// </summary>
        public static TimelineClient Connect(LiteClockSyncClient clock, IEnumerable<IPEndPoint> hosts, TimelineClientOptions? options = null)
        {
            if (clock == null) throw new ArgumentNullException(nameof(clock));
            if (hosts == null) throw new ArgumentNullException(nameof(hosts));
            var list = hosts.ToArray();
            if (list.Length == 0) throw new ArgumentException("At least one host is required.", nameof(hosts));
            for (int i = 0; i < list.Length; i++)
            {
                if (list[i] == null) throw new ArgumentException("A host is null.", nameof(hosts));
                if (list[i].AddressFamily != list[0].AddressFamily) throw new ArgumentException("Hosts must share one address family.", nameof(hosts));
            }
            if (list.Length != clock.Hosts.Count)
                throw new ArgumentException("Pass one timeline host for each host candidate of the clock, in the same order.", nameof(hosts));
            options = options ?? new TimelineClientOptions();
            options.Validate();
            return new TimelineClient(clock, list, options);
        }

        public TimelineStatus Status
        {
            get { Read(out _, out var status); return status; }
        }

        /// <summary>
        /// いまの位置と状態を読む。<see cref="TimelineSyncState.Locked"/> と <see cref="TimelineSyncState.Freewheel"/> のときだけ true。例外は出さない。
        /// </summary>
        public bool TryRead(out TimelinePosition position, out TimelineStatus status) => Read(out position, out status);

        /// <summary>受信を止めてソケットを閉じる。時計のクライアントは破棄しない。</summary>
        public void Dispose()
        {
            lock (lifecycle)
            {
                if (disposed) return;
                disposed = true; closed = true; stop.Set();
                foreach (var s in sockets) s.Dispose();
            }
        }

        private bool Read(out TimelinePosition position, out TimelineStatus status)
        {
            position = default;
            bool clockReady = clock.Clock.TryRead(out double hostSeconds, out ClockStatus clockStatus);
            lock (gate)
            {
                double since = hasState ? Math.Max(0, LocalSeconds() - lastReceived) : double.PositiveInfinity;
                TimelineSyncState state =
                    closed ? TimelineSyncState.Closed :
                    !clockReady || !hasState || current.ClockSession != clockStatus.SessionId ? TimelineSyncState.Acquiring :
                    since > freewheelLimit ? TimelineSyncState.NoSignal :
                    since > freewheelAfter ? TimelineSyncState.Freewheel : TimelineSyncState.Locked;
                status = new TimelineStatus(state, hasState ? current.ClockSession : 0, hasState ? current.Revision : 0, since);
                if (state != TimelineSyncState.Locked && state != TimelineSyncState.Freewheel) return false;
                position = current.ToPosition(hostSeconds);
                return true;
            }
        }

        private void Run()
        {
            var reported = TimelineSyncState.Acquiring;
            var buffer = new byte[TimelinePacket.Size + 1];
            var readable = new List<Socket>(raws.Length);
            try
            {
                double nextPoll = 0;
                while (!stop.IsSet)
                {
                    if (raws.Length == 1) PollOne(ref nextPoll, buffer);
                    else PollMany(ref nextPoll, buffer, readable);
                    reported = ReportState(reported);
                }
            }
            catch (ObjectDisposedException) when (stop.IsSet) { }
            catch (SocketException) when (stop.IsSet) { }
            finally
            {
                lock (lifecycle)
                {
                    disposed = true; closed = true;
                    foreach (var s in sockets) s.Dispose();
                    stop.Dispose();
                }
                ReportState(reported);
            }
        }

        // 候補が1つのとき。複数の候補に対応する前と同じ動き。
        private void PollOne(ref double nextPoll, byte[] buffer)
        {
            var raw = raws[0];
            try
            {
                double now = LocalSeconds();
                if (now >= nextPoll)
                {
                    byte[] query = TimelinePacket.NewQuery(unchecked(++sequence)).Encode();
                    nextPoll = now + pollInterval;
                    raw.Send(query);
                }
                int waitMicroseconds = WaitMicroseconds(nextPoll);
                if (raw.Poll(waitMicroseconds, SelectMode.SelectRead))
                {
                    // 64バイトより長いデータグラムは MessageSize（一時的なエラー）か長さ違いで捨てる。
                    int length = raw.Receive(buffer);
                    if (length == TimelinePacket.Size) Receive(buffer.AsSpan(0, length).ToArray(), 0);
                }
            }
            catch (SocketException ex) when (TimelineHost.Transient(ex) || ex.SocketErrorCode == SocketError.NetworkUnreachable ||
                ex.SocketErrorCode == SocketError.HostUnreachable) { }
        }

        // 候補が2つ以上のとき。全候補に PollInterval ごとに問い合わせ、届いたものをすべて受ける。
        // ある候補のソケットの失敗（Windows では、応答のないポートへの送信の後の ConnectionReset など）は
        // その候補の失敗として捨て、ほかの候補の送受信を止めない。
        private void PollMany(ref double nextPoll, byte[] buffer, List<Socket> readable)
        {
            double now = LocalSeconds();
            if (now >= nextPoll)
            {
                byte[] query = TimelinePacket.NewQuery(unchecked(++sequence)).Encode();
                nextPoll = now + pollInterval;
                foreach (var raw in raws)
                {
                    try { raw.Send(query); }
                    catch (SocketException) when (!stop.IsSet) { }
                }
            }
            readable.Clear();
            readable.AddRange(raws);
            // Select 自体が失敗し続けても回り続けないよう、1刻みだけ待つ。
            try { Socket.Select(readable, null, null, WaitMicroseconds(nextPoll)); }
            catch (SocketException) when (!stop.IsSet) { readable.Clear(); stop.Wait(TickMilliseconds); }
            foreach (var raw in readable)
            {
                try
                {
                    int length = raw.Receive(buffer);
                    if (length == TimelinePacket.Size) Receive(buffer.AsSpan(0, length).ToArray(), Array.IndexOf(raws, raw));
                }
                catch (SocketException) when (!stop.IsSet) { }
            }
        }

        // 次の問い合わせまでの待ち。TickMilliseconds を超えない。
        private static int WaitMicroseconds(double nextPoll) =>
            (int)Math.Ceiling(Math.Min(TickMilliseconds / 1000.0, Math.Max(0, nextPoll - LocalSeconds())) * 1e6);

        // 採用規則に従って状態パケットを処理する。採用したら TimelineChanged を発生させる。
        // 候補が2つ以上なら、受けた時点で Clock のクライアントの現在のホストと対になる候補の状態だけを使う。
        // ほかの候補の状態は捨て、最後に受けた時刻も更新しない。
        private void Receive(byte[] bytes, int candidate)
        {
            if (raws.Length > 1 && candidate != clock.CurrentHostIndex) return;
            if (!TimelinePacket.TryDecode(bytes, out var packet) || packet.Type != TimelinePacket.State) return;
            var incoming = packet.Body;
            ulong clockSession = clock.Clock.Status.SessionId;
            bool hadState;
            TimelineState previous;
            lock (gate)
            {
                hadState = hasState; previous = current;
                bool sameSession = hasState && incoming.ClockSession == current.ClockSession;
                bool sameInstance = sameSession && incoming.Instance == current.Instance;
                bool adopt =
                    !hasState ||                                                 // 1
                    (sameInstance && incoming.Revision > current.Revision) ||   // 2
                    (sameSession && !sameInstance) ||                           // 3
                    (!sameSession && incoming.ClockSession == clockSession);    // 4
                if (adopt || (sameInstance && incoming.Revision == current.Revision)) lastReceived = LocalSeconds();
                if (!adopt) return;
                hasState = true; current = incoming;
            }

            bool isFirst = !hadState || previous.ClockSession != incoming.ClockSession || previous.Instance != incoming.Instance;
            long delta = 0;
            if (!isFirst)
            {
                // 同じ時刻での位置の差。時計が読めなければ新しい状態の基準時刻で比べる。
                double t = clock.Clock.TryRead(out double hostSeconds, out _) ? hostSeconds : incoming.AnchorHostNanoseconds / 1e9;
                delta = incoming.FrameAt(t) - previous.FrameAt(t);
            }
            var args = hadState
                ? new TimelineChangedEventArgs(isFirst, previous.Playing, incoming.Playing, previous.Rate, incoming.Rate, delta)
                : new TimelineChangedEventArgs(true, false, incoming.Playing, incoming.Rate, incoming.Rate, 0);
            Raise(TimelineChanged, args);
        }

        // 状態が前回知らせたものと違えば StateChanged を発生させ、いまの状態を返す。
        private TimelineSyncState ReportState(TimelineSyncState reported)
        {
            Read(out _, out var status);
            if (status.State == reported) return reported;
            Raise(StateChanged, status.State);
            return status.State;
        }

        // 購読側の例外は握りつぶし、通信スレッドを止めない。
        private void Raise<T>(EventHandler<T>? handler, T args)
        {
            if (handler == null) return;
            foreach (EventHandler<T> h in handler.GetInvocationList())
            {
                try { h(this, args); }
                catch (Exception) { }
            }
        }

        private static double LocalSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    }
}
