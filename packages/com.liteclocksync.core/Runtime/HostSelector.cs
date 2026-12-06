#nullable enable
using System;
using System.Net;

namespace LiteClockSync
{
    /// <summary>クライアントのホストの候補1つの状態。読んだ時点の写しで、あとから変わらない。</summary>
    public sealed class HostCandidateStatus
    {
        public IPEndPoint EndPoint { get; }
        /// <summary>いまモデルに測定を入れている候補か。</summary>
        public bool IsCurrent { get; }
        /// <summary>
        /// 応答しているか。最後の応答から <see cref="ClientOptions.StandbyPollInterval"/> の3倍以内
        /// （現在のホストは <see cref="ClientOptions.FailoverAfter"/> 以内）。
        /// </summary>
        public bool Responding { get; }
        /// <summary>最後の応答のセッションID。応答を受けていなければ0。</summary>
        public ulong SessionId { get; }
        /// <summary>最後の応答の flags から読んだ役割。応答を受けていなければ <see cref="HostRole.Reference"/>。</summary>
        public HostRole Role { get; }
        /// <summary>最後の応答の flags で「副」に設定されていたか。</summary>
        public bool Secondary { get; }
        /// <summary>最後の応答からの秒数。応答を受けていなければ正の無限大。</summary>
        public double SecondsSinceReply { get; }

        internal HostCandidateStatus(IPEndPoint endPoint, bool isCurrent, bool responding, ulong sessionId, HostRole role, bool secondary, double secondsSinceReply)
        {
            EndPoint = endPoint; IsCurrent = isCurrent; Responding = responding; SessionId = sessionId; Role = role;
            Secondary = secondary; SecondsSinceReply = secondsSinceReply;
        }
    }

    /// <summary>現在のホストが変わったときの通知。</summary>
    public sealed class CurrentHostChangedEventArgs : EventArgs
    {
        public IPEndPoint Previous { get; }
        public IPEndPoint Current { get; }
        /// <summary>移った先のセッションIDが時計と同じで、時刻の読みを段差なしで続けたか。</summary>
        public bool SameSession { get; }
        internal CurrentHostChangedEventArgs(IPEndPoint previous, IPEndPoint current, bool sameSession)
        { Previous = previous; Current = current; SameSession = sameSession; }
    }

    /// <summary>
    /// クライアントがどの候補をホストとして使うかを決める規則。通信はせず、時刻（秒）はすべて引数で受ける。スレッドセーフではない。
    /// </summary>
    internal sealed class HostSelector
    {
        private readonly double failoverAfter, standbyWindow;
        private readonly double[] lastReply;
        private readonly ulong[] sessions;
        private readonly byte[] flags;
        // 現在のホストを決めた時刻（Start か切り替え）。応答がまだなければ、ここから failoverAfter を数える。
        private double currentSince;

        public HostSelector(int count, double failoverAfter, double standbyPollInterval)
        {
            if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
            this.failoverAfter = failoverAfter; standbyWindow = standbyPollInterval * 3;
            lastReply = new double[count]; sessions = new ulong[count]; flags = new byte[count];
            for (int i = 0; i < count; i++) lastReply[i] = double.NegativeInfinity;
        }

        public int Current { get; private set; }

        public void Start(double local) { Current = 0; currentSince = local; }

        public void OnReply(int index, double local, ulong session, byte flags)
        {
            lastReply[index] = Math.Max(lastReply[index], local);
            sessions[index] = session; this.flags[index] = flags;
        }

        // 現在のホストの最後の応答（なければ現在のホストに決めた時刻）からの秒数。
        private double CurrentSilence(double local) => local - Math.Max(lastReply[Current], currentSince);

        /// <summary>
        /// 現在のホストの沈黙が failoverAfter の半分を超えたか。超えている間、クライアントはほかの候補へも PollInterval ごとに問い合わせ、
        /// 生きている候補が切り替えの時点で failoverAfter の半分より新しい応答を持つようにする。
        /// </summary>
        public bool CurrentOverdue(double local) => CurrentSilence(local) > failoverAfter / 2;

        /// <summary>
        /// 現在のホストの沈黙が failoverAfter を超え、最後の応答が failoverAfter の半分より新しい候補があれば移る。
        /// 移る先は、そのうちセッションIDが modelSession と同じ候補の番号の小さいもの、なければ番号の小さいもの。
        /// 全ホストが同時に止まった場合は、どの候補の応答もその時点で failoverAfter の半分より古いので動かない。
        /// </summary>
        public bool Tick(double local, ulong modelSession, out int previous)
        {
            previous = Current;
            if (CurrentSilence(local) <= failoverAfter) return false;
            int sameSession = -1, any = -1;
            for (int i = 0; i < lastReply.Length; i++)
            {
                if (i == Current || !(lastReply[i] > local - failoverAfter / 2)) continue;
                if (any < 0) any = i;
                if (sameSession < 0 && modelSession != 0 && sessions[i] == modelSession) sameSession = i;
            }
            int next = sameSession >= 0 ? sameSession : any;
            if (next < 0) return false;
            Current = next; currentSince = local;
            return true;
        }

        /// <summary>index の候補の最後に応答したセッションID。応答を受けていなければ0。</summary>
        public ulong SessionOf(int index) => sessions[index];

        public HostCandidateStatus Status(int index, IPEndPoint endPoint, double local)
        {
            bool replied = !double.IsNegativeInfinity(lastReply[index]);
            double since = replied ? Math.Max(0, local - lastReply[index]) : double.PositiveInfinity;
            bool current = index == Current;
            bool responding = replied && since <= (current ? failoverAfter : standbyWindow);
            return new HostCandidateStatus(endPoint, current, responding, sessions[index],
                (flags[index] & Packet.FlagFollowing) != 0 ? HostRole.Following : HostRole.Reference,
                (flags[index] & Packet.FlagSecondary) != 0, since);
        }
    }
}
