#nullable enable
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

[assembly: InternalsVisibleTo("LiteClockSync.Tests")]

namespace LiteClockSync
{
    internal sealed class MonotonicTime
    {
        private readonly long origin = Stopwatch.GetTimestamp();
        public double Seconds => (Stopwatch.GetTimestamp() - origin) / (double)Stopwatch.Frequency;
        public long Nanoseconds => (long)(Seconds * 1_000_000_000.0);
    }

    internal readonly struct Packet
    {
        public const int Size = 48;
        // 応答の6バイト目。bit 0 は応答したホストが Following、bit 1 は「副」に設定されている。要求では0。
        public const byte FlagFollowing = 0x01, FlagSecondary = 0x02;
        public readonly byte Type;
        public readonly ulong Sequence, Session;
        public readonly long T1, T2, T3;
        public readonly byte Flags;

        public Packet(byte type, ulong sequence, ulong session, long t1, long t2 = 0, long t3 = 0, byte flags = 0)
        { Type = type; Sequence = sequence; Session = session; T1 = t1; T2 = t2; T3 = t3; Flags = flags; }

        public byte[] Encode()
        {
            var b = new byte[Size];
            b[0] = (byte)'L'; b[1] = (byte)'C'; b[2] = (byte)'S'; b[3] = (byte)'P';
            b[4] = 1; b[5] = Type; b[6] = Flags;
            BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(8), Sequence);
            BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(16), Session);
            BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(24), T1);
            BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(32), T2);
            BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(40), T3);
            return b;
        }

        public static bool TryDecode(byte[] b, out Packet p)
        {
            p = default;
            if (b.Length != Size || b[0] != 'L' || b[1] != 'C' || b[2] != 'S' || b[3] != 'P'
                || b[4] != 1 || (b[5] != 1 && b[5] != 2) || b[7] != 0) return false;
            // 要求のflagsは0。応答は定義した2ビットだけを許す。
            if (b[5] == 1 ? b[6] != 0 : (b[6] & ~(FlagFollowing | FlagSecondary)) != 0) return false;
            p = new Packet(b[5], BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(8)),
                BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(16)),
                BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(24)),
                BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(32)),
                BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(40)), b[6]);
            return p.T1 >= 0 && p.T2 >= 0 && p.T3 >= p.T2 &&
                (p.Type == 1 ? p.Session == 0 && p.T2 == 0 && p.T3 == 0 : p.Session != 0);
        }

        public static ulong NewId()
        {
            using (var rng = RandomNumberGenerator.Create())
            {
                var bytes = new byte[8];
                ulong id;
                do { rng.GetBytes(bytes); id = BinaryPrimitives.ReadUInt64BigEndian(bytes); } while (id == 0);
                return id;
            }
        }
    }
}
