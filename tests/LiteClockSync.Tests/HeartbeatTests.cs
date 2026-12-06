using LiteClockSync.Heartbeat;

internal static class HeartbeatTests
{
    static int passed;

    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static void Test(string name, Action test) { test(); Console.WriteLine("PASS " + name); passed++; }

    public static Task<int> RunAsync()
    {
        passed = 0;

        Test("heartbeat wire golden vector and validation", () =>
        {
            var p = new HeartbeatPacket(0x0102, 0x1112131415161718, 9, 10, 0x0A0B0C0D, 8);
            var b = new byte[40]; p.Write(b);
            Check(Convert.ToHexString(b) == "4C4353480101010211121314151617180000000000000009000000000000000A0A0B0C0D00080000", "wire vector");
            Check(HeartbeatPacket.TryRead(b, 40, out var d) && d.Channel == 0x0102 && d.Instance == 0x1112131415161718 && d.Sequence == 9 && d.Counter == 10 && d.Status == 0x0A0B0C0D && d.IntervalMilliseconds == 8, "decode");
            foreach (var length in new[] { 0, 39, 41 }) Check(!HeartbeatPacket.TryRead(new byte[64], length, out _), "length");
            foreach (var index in new[] { 0, 3, 4, 5, 38, 39 }) { var bad = (byte[])b.Clone(); bad[index] = 99; Check(!HeartbeatPacket.TryRead(bad, 40, out _), "header " + index); }
            void Zero(int offset, int count, string what) { var bad = (byte[])b.Clone(); Array.Clear(bad, offset, count); Check(!HeartbeatPacket.TryRead(bad, 40, out _), what); }
            Zero(8, 8, "instance 0"); Zero(16, 8, "sequence 0"); Zero(36, 2, "interval 0");
            Check(HeartbeatPacket.NewId() != 0, "id");
        });

        return Task.FromResult(passed);
    }
}
