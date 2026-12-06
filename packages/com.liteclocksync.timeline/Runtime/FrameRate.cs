#nullable enable
using System;

namespace LiteClockSync.Timeline
{
    /// <summary>フレームレート。分数で持ち、ドロップフレームかどうかを区別する。</summary>
    public readonly struct FrameRate : IEquatable<FrameRate>
    {
        public int Numerator { get; }
        public int Denominator { get; }
        public bool DropFrame { get; }

        public static readonly FrameRate Fps24 = new FrameRate(24, 1);
        public static readonly FrameRate Fps25 = new FrameRate(25, 1);
        public static readonly FrameRate Fps30 = new FrameRate(30, 1);
        public static readonly FrameRate Fps60 = new FrameRate(60, 1);
        public static readonly FrameRate Fps2997Drop = new FrameRate(30000, 1001, true);

        public FrameRate(int numerator, int denominator, bool dropFrame = false)
        {
            if (numerator < 1) throw new ArgumentOutOfRangeException(nameof(numerator));
            if (denominator < 1) throw new ArgumentOutOfRangeException(nameof(denominator));
            if (numerator > 1000L * denominator) throw new ArgumentOutOfRangeException(nameof(numerator), "Frame rate above 1000 fps.");
            if (Nominal(numerator, denominator) < 1) throw new ArgumentOutOfRangeException(nameof(numerator), "Frame rate rounds to below 1 fps.");
            Numerator = numerator;
            Denominator = denominator;
            DropFrame = dropFrame;
            if (dropFrame)
            {
                int nominal = Nominal(numerator, denominator);
                if (denominator != 1001 || (nominal != 30 && nominal != 60))
                    throw new ArgumentOutOfRangeException(nameof(dropFrame), "Drop frame needs denominator 1001 and a rate that rounds to 30 or 60 fps.");
            }
        }

        /// <summary>毎秒フレーム数。<c>default(FrameRate)</c> では0。</summary>
        public double FramesPerSecond => Denominator == 0 ? 0 : Numerator / (double)Denominator;

        /// <summary>四捨五入した毎秒フレーム数。29.97なら30。<c>default(FrameRate)</c> では0。</summary>
        public int NominalFramesPerSecond => Nominal(Numerator, Denominator);

        static int Nominal(int numerator, int denominator) => denominator == 0 ? 0 : (int)Math.Round(numerator / (double)denominator, MidpointRounding.AwayFromZero);

        public bool Equals(FrameRate other) => Numerator == other.Numerator && Denominator == other.Denominator && DropFrame == other.DropFrame;
        public override bool Equals(object? obj) => obj is FrameRate other && Equals(other);
        public override int GetHashCode() => unchecked((Numerator * 397 ^ Denominator) * 397 ^ (DropFrame ? 1 : 0));
        public static bool operator ==(FrameRate a, FrameRate b) => a.Equals(b);
        public static bool operator !=(FrameRate a, FrameRate b) => !a.Equals(b);
        public override string ToString() => DropFrame ? $"{Numerator}/{Denominator} fps (drop frame)" : $"{Numerator}/{Denominator} fps";
    }

    /// <summary>フレーム番号と <c>HH:MM:SS:FF</c> 形式のタイムコードの変換。ドロップフレームは最後の区切りを <c>;</c> にする。</summary>
    public static class Timecode
    {
        public static string Format(long frame, FrameRate rate)
        {
            int nominal = ValidNominal(rate);
            int drop = rate.DropFrame ? nominal / 15 : 0;
            long perMinute = nominal * 60L - drop;
            long perTenMinutes = nominal * 600L - 9 * drop;
            long perDay = rate.DropFrame ? perTenMinutes * 144 : nominal * 86400L;

            long f = frame % perDay;
            if (f < 0) f += perDay;
            if (rate.DropFrame)
            {
                long tens = f / perTenMinutes;
                long rest = f % perTenMinutes;
                f += 9 * drop * tens;
                if (rest >= drop) f += drop * ((rest - drop) / perMinute);
            }

            long ff = f % nominal;
            long total = f / nominal;
            long ss = total % 60;
            long mm = total / 60 % 60;
            long hh = total / 3600;
            return $"{hh:00}:{mm:00}:{ss:00}{(rate.DropFrame ? ';' : ':')}{ff:00}";
        }

        /// <summary>文字列をフレーム番号に変換する。書式が正しくなければ false を返す。<c>default(FrameRate)</c> を渡すと <see cref="ArgumentException"/>。</summary>
        public static bool TryParse(string? text, FrameRate rate, out long frame)
        {
            int nominal = ValidNominal(rate);
            frame = 0;
            if (text == null || text.Length != 11) return false;
            char separator = rate.DropFrame ? ';' : ':';
            if (text[2] != ':' || text[5] != ':' || text[8] != separator) return false;
            if (!TwoDigits(text, 0, out int hh) || !TwoDigits(text, 3, out int mm) || !TwoDigits(text, 6, out int ss) || !TwoDigits(text, 9, out int ff)) return false;
            if (hh > 23 || mm > 59 || ss > 59 || ff >= nominal) return false;

            int drop = rate.DropFrame ? nominal / 15 : 0;
            if (drop > 0 && ss == 0 && mm % 10 != 0 && ff < drop) return false;

            long totalMinutes = hh * 60L + mm;
            frame = nominal * (totalMinutes * 60 + ss) + ff - drop * (totalMinutes - totalMinutes / 10);
            return true;
        }

        /// <summary>未初期化のフレームレート（分母0や毎秒1フレーム未満）を拒む。</summary>
        static int ValidNominal(FrameRate rate)
        {
            int nominal = rate.NominalFramesPerSecond;
            if (rate.Denominator == 0 || nominal < 1) throw new ArgumentException("Frame rate is not initialized.", nameof(rate));
            return nominal;
        }

        static bool TwoDigits(string text, int index, out int value)
        {
            char a = text[index], b = text[index + 1];
            value = 0;
            if (a < '0' || a > '9' || b < '0' || b > '9') return false;
            value = (a - '0') * 10 + (b - '0');
            return true;
        }
    }
}
