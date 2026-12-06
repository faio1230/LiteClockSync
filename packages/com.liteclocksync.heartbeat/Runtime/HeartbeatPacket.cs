#nullable enable
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

[assembly: InternalsVisibleTo("LiteClockSync.Tests")]

namespace LiteClockSync.Heartbeat
{
    /// <summary>Heartbeatの40バイト固定のパケット（先頭 <c>LCSH</c>、バージョン1、ビッグエンディアン）。</summary>
    internal readonly struct HeartbeatPacket
    {
        public const int Size = 40;
        private const uint Magic = 0x4C435348; // "LCSH"
        private const byte Version = 1, Type = 1;

        public readonly ushort Channel;
        public readonly ulong Instance, Sequence, Counter;
        public readonly uint Status;
        public readonly ushort IntervalMilliseconds;

        public HeartbeatPacket(ushort channel, ulong instance, ulong sequence, ulong counter, uint status, ushort intervalMilliseconds)
        {
            Channel = channel; Instance = instance; Sequence = sequence; Counter = counter;
            Status = status; IntervalMilliseconds = intervalMilliseconds;
        }

        /// <summary>先頭40バイトに書き込む。確保はしない。</summary>
        public void Write(byte[] buffer)
        {
            if (buffer.Length < Size) throw new ArgumentException("buffer is shorter than 40 bytes", nameof(buffer));
            var span = buffer.AsSpan(0, Size);
            BinaryPrimitives.WriteUInt32BigEndian(span, Magic);
            span[4] = Version;
            span[5] = Type;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(6), Channel);
            BinaryPrimitives.WriteUInt64BigEndian(span.Slice(8), Instance);
            BinaryPrimitives.WriteUInt64BigEndian(span.Slice(16), Sequence);
            BinaryPrimitives.WriteUInt64BigEndian(span.Slice(24), Counter);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(32), Status);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(36), IntervalMilliseconds);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(38), 0);
        }

        /// <summary>長さがちょうど40、先頭・版・種別・予約が正しく、instance・sequence・intervalが0でないときだけ受け入れる。</summary>
        public static bool TryRead(byte[] buffer, int length, out HeartbeatPacket packet)
        {
            packet = default;
            if (length != Size || buffer.Length < Size) return false;
            var span = new ReadOnlySpan<byte>(buffer, 0, Size);
            if (BinaryPrimitives.ReadUInt32BigEndian(span) != Magic || span[4] != Version || span[5] != Type) return false;
            if (BinaryPrimitives.ReadUInt16BigEndian(span.Slice(38)) != 0) return false;
            ulong instance = BinaryPrimitives.ReadUInt64BigEndian(span.Slice(8));
            ulong sequence = BinaryPrimitives.ReadUInt64BigEndian(span.Slice(16));
            ushort interval = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(36));
            if (instance == 0 || sequence == 0 || interval == 0) return false;
            packet = new HeartbeatPacket(
                BinaryPrimitives.ReadUInt16BigEndian(span.Slice(6)), instance, sequence,
                BinaryPrimitives.ReadUInt64BigEndian(span.Slice(24)),
                BinaryPrimitives.ReadUInt32BigEndian(span.Slice(32)), interval);
            return true;
        }

        /// <summary>0でない64ビットの乱数。</summary>
        public static ulong NewId()
        {
            var bytes = new byte[8];
            using (var rng = RandomNumberGenerator.Create())
            {
                ulong id;
                do { rng.GetBytes(bytes); id = BinaryPrimitives.ReadUInt64BigEndian(bytes); } while (id == 0);
                return id;
            }
        }
    }

    /// <summary>
    /// Stopwatch の時刻まで、ミリ秒より細かく待つ。残りが0.5msを超える間はOSの待ち、0.5ms以下は Yield とスピンで締める。
    /// Windowsでは高分解能の待機タイマーを使う（<c>Thread.Sleep(1)</c> が約15.6ms刻みになる環境があるため）。
    /// タイマーはスレッドごとに作り、<see cref="ReleaseCurrentThread"/> で閉じる。作れない環境とWindows以外では <c>Thread.Sleep(1)</c> を使う。
    /// </summary>
    internal static class PreciseWait
    {
        private const uint CreateWaitableTimerHighResolution = 0x2;
        private const uint TimerAllAccess = 0x1F0003;
        private const uint Infinite = 0xFFFFFFFF;
        private const uint WaitObject0 = 0;
        // 1回のOSの待ちの上限。stop を確かめる間隔になる。
        private const int MaxOsWaitMilliseconds = 10;

        // Windowsでの実測で、8ms間隔のCPUが2msでは1コアの約23%、0.5msでは約4%、p99はどちらも8.4ms以下だったため0.5msにした。
        private const double SpinWindowMilliseconds = 0.5;

        private static readonly long SpinThreshold = (long)(Stopwatch.Frequency * SpinWindowMilliseconds / 1000);
        private static readonly bool IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        // このスレッドの待機タイマー。0は未作成、TimerUnavailable は作成に失敗した印。
        [ThreadStatic] private static IntPtr timer;
        private static readonly IntPtr TimerUnavailable = new IntPtr(-1);

        /// <summary>Stopwatch の時刻 <paramref name="deadlineTicks"/> まで待つ。<paramref name="stop"/> がセットされたら早く戻る。</summary>
        public static void Until(long deadlineTicks, ManualResetEventSlim stop)
        {
            while (!stop.IsSet)
            {
                long remaining = deadlineTicks - Stopwatch.GetTimestamp();
                if (remaining <= 0) return;
                if (remaining > SpinThreshold)
                {
                    long osTicks = Math.Min(remaining - SpinThreshold, Stopwatch.Frequency * MaxOsWaitMilliseconds / 1000);
                    if (!WaitOnTimer(osTicks)) Thread.Sleep(1);
                }
                else if (!Thread.Yield()) Thread.SpinWait(20);
            }
        }

        /// <summary>
        /// <see cref="Until"/> と同じく <paramref name="deadlineTicks"/> まで待つが、最後のスピンをせずOSの待ちだけを使う。
        /// 期限を少し過ぎて戻ることがある代わりにCPUをほとんど使わない。周期さえ保てばよい処理（判定など）に使う。
        /// </summary>
        public static void UntilCoarse(long deadlineTicks, ManualResetEventSlim stop)
        {
            while (!stop.IsSet)
            {
                long remaining = deadlineTicks - Stopwatch.GetTimestamp();
                if (remaining <= 0) return;
                long osTicks = Math.Min(remaining, Stopwatch.Frequency * MaxOsWaitMilliseconds / 1000);
                if (!WaitOnTimer(osTicks)) stop.Wait(1);
            }
        }

        /// <summary>このスレッドの待機タイマーを閉じる。待ちに使ったスレッドが終わる前に呼ぶ。</summary>
        public static void ReleaseCurrentThread()
        {
            IntPtr handle = timer;
            timer = IntPtr.Zero;
            if (handle != IntPtr.Zero && handle != TimerUnavailable) CloseHandle(handle);
        }

        // 高分解能タイマーで Stopwatch の目盛り <paramref name="ticks"/> だけ待つ。タイマーが使えなければ false。
        private static bool WaitOnTimer(long ticks)
        {
            if (!IsWindows) return false;
            IntPtr handle = timer;
            if (handle == TimerUnavailable) return false;
            try
            {
                if (handle == IntPtr.Zero)
                {
                    handle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, CreateWaitableTimerHighResolution, TimerAllAccess);
                    if (handle == IntPtr.Zero) { timer = TimerUnavailable; return false; }
                    timer = handle;
                }
                // 相対時間は100ナノ秒単位の負の値で渡す。
                long dueTime = -Math.Max(1, ticks * 10_000_000 / Stopwatch.Frequency);
                if (!SetWaitableTimer(handle, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false)) return false;
                return WaitForSingleObject(handle, Infinite) == WaitObject0;
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                timer = TimerUnavailable;
                return false;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateWaitableTimerExW(IntPtr lpTimerAttributes, IntPtr lpTimerName, uint dwFlags, uint dwDesiredAccess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWaitableTimer(IntPtr hTimer, ref long lpDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, [MarshalAs(UnmanagedType.Bool)] bool fResume);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);
    }
}
