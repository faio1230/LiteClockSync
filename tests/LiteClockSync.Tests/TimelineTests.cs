using LiteClockSync.Timeline;

internal static class TimelineTests
{
    static int passed;

    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static void Test(string name, Action test) { test(); Console.WriteLine("PASS " + name); passed++; }

    public static Task<int> RunAsync()
    {
        passed = 0;

        Test("timecode format and parse", () =>
        {
            Check(Timecode.Format(0, FrameRate.Fps30) == "00:00:00:00", "zero");
            Check(Timecode.Format(108000, FrameRate.Fps30) == "01:00:00:00", "1h at 30");
            Check(Timecode.Format(86400, FrameRate.Fps24) == "01:00:00:00", "1h at 24");
            Check(Timecode.Format(1799, FrameRate.Fps2997Drop) == "00:00:59;29", "df before drop");
            Check(Timecode.Format(1800, FrameRate.Fps2997Drop) == "00:01:00;02", "df first drop");
            Check(Timecode.Format(17982, FrameRate.Fps2997Drop) == "00:10:00;00", "df 10 min");
            Check(Timecode.Format(107892, FrameRate.Fps2997Drop) == "01:00:00;00", "df 1h");
            foreach (var rate in new[] { FrameRate.Fps24, FrameRate.Fps25, FrameRate.Fps30, FrameRate.Fps60, FrameRate.Fps2997Drop })
                foreach (long f in new long[] { 0, 1, 1799, 1800, 17982, 107892, 2000000 })
                    Check(Timecode.TryParse(Timecode.Format(f, rate), rate, out long back) && back == f, "round trip");
        });

        Test("timecode invalid input and wrap", () =>
        {
            Check(Timecode.Format(2592000, FrameRate.Fps30) == "00:00:00:00", "24h wrap at 30");
            Check(Timecode.Format(2589408, FrameRate.Fps2997Drop) == "00:00:00;00", "24h wrap df");
            Check(Timecode.Format(-1, FrameRate.Fps30) == "23:59:59:29", "negative wraps");
            foreach (var bad in new string?[] { null, "", "abc", "25:00:00:00", "00:60:00:00", "00:00:00:30", "1:2:3" })
                Check(!Timecode.TryParse(bad, FrameRate.Fps30, out _), "rejects " + bad);
            Check(!Timecode.TryParse("00:01:00;00", FrameRate.Fps2997Drop, out _), "dropped number");
            Check(!Timecode.TryParse("00:00:00;00", FrameRate.Fps30, out _), "df separator on non-df rate");
            try { new FrameRate(0, 1); throw new Exception("accepted zero rate"); } catch (ArgumentOutOfRangeException) { }
            try { new FrameRate(25, 1, true); throw new Exception("accepted 25 df"); } catch (ArgumentOutOfRangeException) { }
            try { new FrameRate(1, 3); throw new Exception("accepted nominal 0 fps"); } catch (ArgumentOutOfRangeException) { }
            Check(new FrameRate(1, 1).NominalFramesPerSecond == 1, "1 fps accepted");
            Check(default(FrameRate).NominalFramesPerSecond == 0 && default(FrameRate).FramesPerSecond == 0, "default rate is 0 fps");
            try { Timecode.Format(0, default); throw new Exception("Format accepted default rate"); } catch (ArgumentException) { }
            try { Timecode.TryParse("00:00:00:00", default, out _); throw new Exception("TryParse accepted default rate"); } catch (ArgumentException) { }
        });

        return Task.FromResult(passed);
    }
}
