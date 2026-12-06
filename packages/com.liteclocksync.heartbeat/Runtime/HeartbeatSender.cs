#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace LiteClockSync.Heartbeat
{
    /// <summary><see cref="HeartbeatSender"/> の設定。</summary>
    public sealed class HeartbeatSenderOptions
    {
        private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(1);
        private static readonly TimeSpan MaxInterval = TimeSpan.FromSeconds(1);
        private TimeSpan interval = TimeSpan.FromMilliseconds(8);

        /// <summary>送信の間隔。1ms以上1秒以下。既定は8ms。</summary>
        public TimeSpan Interval
        {
            get => interval;
            set
            {
                if (value < MinInterval || value > MaxInterval) throw new ArgumentOutOfRangeException(nameof(value));
                interval = value;
            }
        }

        /// <summary>同じPCの送り手を見分ける番号。既定は0。</summary>
        public ushort Channel { get; set; }
    }

    /// <summary>
    /// 専用スレッドから一定間隔でHeartbeatのパケットを全宛先へ送る送り手。
    /// すべての公開メンバーは複数スレッドから呼べる。
    /// </summary>
    public sealed class HeartbeatSender : IDisposable
    {
        public const int DefaultPort = 45882;

        // Windowsで、送った先からICMPの到達不能が返っても、後の送信を ConnectionReset で失敗させない設定（SIO_UDP_CONNRESET）。
        private const int SioUdpConnReset = unchecked((int)0x9800000C);

        private readonly IPEndPoint[] targets;
        // 宛先ごとの接続済みソケット。null は未接続で、reconnectAt（Stopwatch の時刻）を過ぎたら送信スレッドが接続し直す。
        private readonly Socket?[] sockets;
        private readonly long[] reconnectAt;
        private static readonly long ReconnectDelay = Stopwatch.Frequency;
        private int connectAttempts;
        private readonly ushort channel;
        private readonly ushort intervalMilliseconds;
        private readonly long intervalTicks;
        private readonly ManualResetEventSlim stop = new ManualResetEventSlim(false);
        private readonly TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private long counter;
        private int status;
        private long packetsSent;
        private int disposed;

        /// <summary>この送り手を起動するたびに変わる、0でない識別子。</summary>
        public ulong Instance { get; }
        /// <summary><see cref="Tick"/> を呼んだ回数。</summary>
        public ulong Counter => (ulong)Interlocked.Read(ref counter);
        /// <summary>送ったパケットの数（全宛先の合計）。</summary>
        public long PacketsSent => Interlocked.Read(ref packetsSent);
        /// <summary>送信スレッドが終わると完了する。</summary>
        public Task Completion => completion.Task;

        private HeartbeatSender(IPEndPoint[] targets, HeartbeatSenderOptions options)
        {
            channel = options.Channel;
            // パケットには間隔をミリ秒に切り上げて載せる（1〜1000）。
            intervalMilliseconds = (ushort)Math.Max(1, (options.Interval.Ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond);
            intervalTicks = Math.Max(1, (long)Math.Round(options.Interval.Ticks * (double)Stopwatch.Frequency / TimeSpan.TicksPerSecond));
            Instance = HeartbeatPacket.NewId();
            // 宛先ごとに接続済みのソケットを持つ。SendTo(EndPoint) は送るたびに確保するが、接続済みの Send は確保しない。
            // 経路がなく接続できない宛先は未接続のまま始め、送信スレッドが1秒に1回まで接続し直す。
            this.targets = targets;
            sockets = new Socket[targets.Length];
            reconnectAt = new long[targets.Length];
            try
            {
                long now = Stopwatch.GetTimestamp();
                for (int i = 0; i < targets.Length; i++) TryConnect(i, now);
                var thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "LiteClockSync Heartbeat sender" };
                thread.Start();
            }
            catch
            {
                CloseSockets();
                throw;
            }
        }

        /// <summary>
        /// <paramref name="targets"/> の全宛先へ送り始める。宛先は1つ以上で、アドレスファミリーがそろっていること。
        /// </summary>
        public static HeartbeatSender Start(IEnumerable<IPEndPoint> targets, HeartbeatSenderOptions? options = null)
        {
            if (targets == null) throw new ArgumentNullException(nameof(targets));
            var list = new List<IPEndPoint>();
            foreach (var target in targets)
            {
                if (target == null) throw new ArgumentException("A target is null.", nameof(targets));
                if (list.Count > 0 && target.AddressFamily != list[0].AddressFamily)
                    throw new ArgumentException("Targets mix address families.", nameof(targets));
                list.Add(target);
            }
            if (list.Count == 0) throw new ArgumentException("At least one target is required.", nameof(targets));
            return new HeartbeatSender(list.ToArray(), options ?? new HeartbeatSenderOptions());
        }

        /// <summary>counter を1増やす。送信も待ちもしない。</summary>
        public void Tick() => Interlocked.Increment(ref counter);

        /// <summary>次のパケットから <paramref name="status"/> を載せる。</summary>
        public void SetStatus(uint status) => Interlocked.Exchange(ref this.status, unchecked((int)status));

        /// <summary>送信を止める。ソケットは送信スレッドが閉じる。何度呼んでもよい。</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            stop.Set();
        }

        private void Run()
        {
            var buffer = new byte[HeartbeatPacket.Size];
            ulong sequence = 0;
            try
            {
                long due = Stopwatch.GetTimestamp();
                while (true)
                {
                    PreciseWait.Until(due, stop);
                    if (stop.IsSet) break;
                    long woke = Stopwatch.GetTimestamp();
                    sequence++;
                    new HeartbeatPacket(channel, Instance, sequence, Counter, unchecked((uint)Volatile.Read(ref status)), intervalMilliseconds).Write(buffer);
                    SendAll(buffer);
                    // 周期は前回の予定時刻から数える。1周期以上遅れたら、詰めて連射せず、起きた時刻から取り直す。
                    due += intervalTicks;
                    if (due <= woke) due = woke + intervalTicks;
                }
                completion.TrySetResult(true);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                PreciseWait.ReleaseCurrentThread();
                CloseSockets();
            }
        }

        /// <summary>接続を試みた回数（テスト用）。</summary>
        internal int ConnectAttempts => Volatile.Read(ref connectAttempts);

        // 1周期分の送信。buffer の先頭40バイトを全宛先へ送る。接続済みの宛先への送信は確保しない（テストが確かめる）。
        // 1つの宛先への失敗（落ちた宛先の ConnectionReset、HostUnreachable など）は捨てて次の宛先へ進み、
        // その宛先は経路やアドレスの変化から戻れるよう、1秒後に新しいソケットで接続し直す。送信スレッドとテストだけが呼ぶ。
        internal void SendAll(byte[] buffer)
        {
            for (int i = 0; i < sockets.Length; i++)
            {
                var socket = sockets[i];
                if (socket == null)
                {
                    long now = Stopwatch.GetTimestamp();
                    if (now < reconnectAt[i]) continue;
                    socket = TryConnect(i, now);
                    if (socket == null) continue;
                }
                try
                {
                    socket.Send(buffer, 0, HeartbeatPacket.Size, SocketFlags.None);
                    Interlocked.Increment(ref packetsSent);
                }
                catch (SocketException)
                {
                    socket.Dispose();
                    sockets[i] = null;
                    reconnectAt[i] = Stopwatch.GetTimestamp() + ReconnectDelay;
                }
            }
        }

        // 宛先 i へ新しいソケットで接続する。SocketException なら未接続にして1秒後に再試行し、null を返す。
        // それ以外の例外は投げる（構築中なら呼び出し側がソケットを閉じる）。
        private Socket? TryConnect(int i, long now)
        {
            Interlocked.Increment(ref connectAttempts);
            Socket? socket = null;
            try
            {
                socket = new Socket(targets[i].AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                IgnoreConnectionReset(socket);
                socket.Connect(targets[i]);
                sockets[i] = socket;
                return socket;
            }
            catch (SocketException)
            {
                socket?.Dispose();
                sockets[i] = null;
                reconnectAt[i] = now + ReconnectDelay;
                return null;
            }
            catch
            {
                socket?.Dispose();
                throw;
            }
        }

        private void CloseSockets()
        {
            foreach (var socket in sockets) socket?.Dispose();
        }

        // Windowsでだけ設定する。対応していない実行環境（一部のUnityなど）では、どんな例外も捨てて Send の catch に任せる。
        private static void IgnoreConnectionReset(Socket socket)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            try { socket.IOControl(SioUdpConnReset, new byte[4], null); }
            catch (Exception) { }
        }
    }
}
