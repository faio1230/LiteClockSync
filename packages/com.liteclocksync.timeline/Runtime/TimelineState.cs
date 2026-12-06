#nullable enable
using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("LiteClockSync.Tests")]

namespace LiteClockSync.Timeline
{
    /// <summary>タイムラインの状態。基準フレームが始まる共通時刻と再生中かどうかから、任意の時刻の位置を求める。</summary>
    internal readonly struct TimelineState
    {
        public readonly ulong ClockSession, Instance, Revision;
        public readonly bool Playing;
        public readonly FrameRate Rate;
        /// <summary>基準フレーム。</summary>
        public readonly long AnchorFrame;
        /// <summary>基準フレームが始まる共通時刻（ナノ秒）。</summary>
        public readonly long AnchorHostNanoseconds;

        public TimelineState(ulong clockSession, ulong instance, ulong revision, bool playing,
            FrameRate rate, long anchorFrame, long anchorHostNanoseconds)
        {
            ClockSession = clockSession; Instance = instance; Revision = revision; Playing = playing;
            Rate = rate; AnchorFrame = anchorFrame; AnchorHostNanoseconds = anchorHostNanoseconds;
        }

        /// <summary>共通時刻 <paramref name="hostSeconds"/> に表示しているフレーム。停止中は <see cref="AnchorFrame"/>。</summary>
        public long FrameAt(double hostSeconds)
        {
            if (!Advances(hostSeconds)) return AnchorFrame;
            return Saturate(AnchorFrame + Math.Floor(FramesSinceAnchor(hostSeconds)));
        }

        /// <summary>共通時刻 <paramref name="hostSeconds"/> での端数つきのフレーム位置。停止中は <see cref="AnchorFrame"/>。</summary>
        public double PositionAt(double hostSeconds)
        {
            if (!Advances(hostSeconds)) return AnchorFrame;
            return (double)(AnchorFrame + FramesSinceAnchor(hostSeconds));
        }

        /// <summary>
        /// 共通時刻 <paramref name="hostSeconds"/> での位置。フレーム番号と端数つきの位置を同じ計算から求めるので、
        /// 端数つきの位置の小数点以下を切り捨てるとフレーム番号になる。
        /// </summary>
        public TimelinePosition ToPosition(double hostSeconds)
        {
            if (!Advances(hostSeconds)) return new TimelinePosition(AnchorFrame, AnchorFrame, Rate, Playing);
            decimal position = AnchorFrame + FramesSinceAnchor(hostSeconds);
            long frame = Saturate(Math.Floor(position));
            double exact = (double)position;
            // double への丸めでフレームの外に出たら、フレームの中へ戻す。
            if (exact < frame) exact = frame;
            else if (exact >= frame + 1.0) exact = Below(frame + 1.0);
            return new TimelinePosition(frame, exact, Rate, Playing);
        }

        // value より小さい最大の double。
        static double Below(double value) =>
            value > 0 ? BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(value) - 1) :
            value < 0 ? BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(value) + 1) : -double.Epsilon;

        bool Advances(double hostSeconds) => Playing && Rate.Denominator > 0 && !double.IsNaN(hostSeconds);

        // long のナノ秒に収まる範囲（約±292年）に丸めてから decimal で計算する。
        // 差は最大で約1.8e19、分子は最大で約2.1e9なので、積は decimal の上限（約7.9e28）に収まる。
        const double MaxHostSeconds = 9.2e9;

        decimal FramesSinceAnchor(double hostSeconds)
        {
            double clamped = Math.Max(-MaxHostSeconds, Math.Min(MaxHostSeconds, hostSeconds));
            decimal elapsedNs = (decimal)clamped * 1_000_000_000m - AnchorHostNanoseconds;
            return elapsedNs * Rate.Numerator / (Rate.Denominator * 1_000_000_000m);
        }

        static long Saturate(decimal value) =>
            value >= long.MaxValue ? long.MaxValue : value <= long.MinValue ? long.MinValue : (long)value;
    }

    /// <summary>タイムラインの通信パケット。64バイト固定、ビッグエンディアン、先頭は <c>LCST</c>。</summary>
    internal readonly struct TimelinePacket
    {
        public const int Size = 64;
        public const byte Query = 1, State = 2;
        const byte Version = 1;
        const byte FlagPlaying = 0x01, FlagDropFrame = 0x02;

        public readonly byte Type;
        public readonly ulong Sequence;
        /// <summary>状態。問い合わせでは <c>default</c>。</summary>
        public readonly TimelineState Body;

        TimelinePacket(byte type, ulong sequence, TimelineState body) { Type = type; Sequence = sequence; Body = body; }

        public static TimelinePacket NewQuery(ulong sequence) => new TimelinePacket(Query, sequence, default);
        public static TimelinePacket NewState(ulong sequence, TimelineState state) => new TimelinePacket(State, sequence, state);

        public byte[] Encode()
        {
            var b = new byte[Size];
            b[0] = (byte)'L'; b[1] = (byte)'C'; b[2] = (byte)'S'; b[3] = (byte)'T';
            b[4] = Version; b[5] = Type;
            BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(8), Sequence);
            if (Type != State) return b;

            b[6] = (byte)((Body.Playing ? FlagPlaying : 0) | (Body.Rate.DropFrame ? FlagDropFrame : 0));
            BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(16), Body.ClockSession);
            BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(24), Body.Instance);
            BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(32), Body.Revision);
            BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(40), Body.Rate.Numerator);
            BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(44), Body.Rate.Denominator);
            BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(48), Body.AnchorFrame);
            BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(56), Body.AnchorHostNanoseconds);
            return b;
        }

        /// <summary>受け取ったバイト列を読む。形式や値が正しくなければ false を返し、例外は出さない。</summary>
        public static bool TryDecode(byte[] bytes, out TimelinePacket packet)
        {
            packet = default;
            var b = bytes;
            if (b == null || b.Length != Size || b[0] != 'L' || b[1] != 'C' || b[2] != 'S' || b[3] != 'T'
                || b[4] != Version || b[7] != 0) return false;
            ulong sequence = BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(8));

            if (b[5] == Query)
            {
                if (b[6] != 0) return false;
                for (int i = 16; i < Size; i++) if (b[i] != 0) return false;
                packet = NewQuery(sequence);
                return true;
            }
            if (b[5] != State) return false;

            byte flags = b[6];
            if ((flags & ~(FlagPlaying | FlagDropFrame)) != 0) return false;
            ulong session = BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(16));
            ulong instance = BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(24));
            ulong revision = BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(32));
            int numerator = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(40));
            int denominator = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(44));
            long anchorFrame = BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(48));
            long anchorNs = BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(56));
            if (session == 0 || instance == 0 || revision == 0 || anchorNs < 0) return false;

            FrameRate rate;
            try { rate = new FrameRate(numerator, denominator, (flags & FlagDropFrame) != 0); }
            catch (ArgumentOutOfRangeException) { return false; }

            packet = NewState(sequence, new TimelineState(session, instance, revision,
                (flags & FlagPlaying) != 0, rate, anchorFrame, anchorNs));
            return true;
        }
    }
}
