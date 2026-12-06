#nullable enable
using System;
using System.Collections.Generic;
using System.Net;

namespace LiteClockSync.Heartbeat
{
    /// <summary>相手の状態。</summary>
    public enum PeerState
    {
        /// <summary>パケットが届き、counter も進んでいる。</summary>
        Alive,
        /// <summary>パケットは届いているが、counter が止まっている。</summary>
        Stalled,
        /// <summary>パケットが届いていない（登録だけでまだ1つも受けていない相手を含む）。</summary>
        Lost,
    }

    /// <summary>ある時点での相手の状態の、変わらないスナップショット。</summary>
    public sealed class PeerStatus
    {
        internal PeerStatus(IPAddress address, ushort channel, PeerState state, bool seen, ulong instance, ulong sequence, ulong counter,
            uint status, int intervalMilliseconds, long lostPackets, double secondsSinceLastPacket)
        {
            Address = address; Channel = channel; State = state; Seen = seen; Instance = instance; Sequence = sequence;
            Counter = counter; Status = status; IntervalMilliseconds = intervalMilliseconds; LostPackets = lostPackets;
            SecondsSinceLastPacket = secondsSinceLastPacket;
        }

        /// <summary>送信元のIPアドレス（IPv4にマップしたIPv6はIPv4に直す）。</summary>
        public IPAddress Address { get; }
        /// <summary>送り手の channel。</summary>
        public ushort Channel { get; }
        /// <summary>判定スレッドが最後に決めた状態。</summary>
        public PeerState State { get; }
        /// <summary>パケットを1つでも受けたか。登録しただけの相手は false。</summary>
        public bool Seen { get; }
        /// <summary>送り手の instance。未受信は0。</summary>
        public ulong Instance { get; }
        /// <summary>最後に受けた sequence。</summary>
        public ulong Sequence { get; }
        /// <summary>最後に受けた counter。</summary>
        public ulong Counter { get; }
        /// <summary>最後に受けた status。</summary>
        public uint Status { get; }
        /// <summary>送り手がパケットに載せた送信間隔（ミリ秒）。</summary>
        public int IntervalMilliseconds { get; }
        /// <summary>同じ instance の中で sequence が飛んだ数の合計。instance が変わると0に戻る。</summary>
        public long LostPackets { get; }
        /// <summary>最後のパケットからの秒数。未受信は <see cref="double.PositiveInfinity"/>。</summary>
        public double SecondsSinceLastPacket { get; }
    }

    /// <summary><see cref="HeartbeatMonitor.PeerChanged"/> の引数。</summary>
    public sealed class PeerChangedEventArgs : EventArgs
    {
        internal PeerChangedEventArgs(PeerStatus peer, PeerState previous, PeerState current, bool restarted)
        {
            Peer = peer; Previous = previous; Current = current; Restarted = restarted;
        }

        /// <summary>変化を見つけた時点の相手のスナップショット。</summary>
        public PeerStatus Peer { get; }
        /// <summary>前の状態。</summary>
        public PeerState Previous { get; }
        /// <summary>新しい状態。<see cref="Restarted"/> のときは <see cref="Previous"/> と同じことがある。</summary>
        public PeerState Current { get; }
        /// <summary>相手の instance が変わった（送り手が起動し直した）。</summary>
        public bool Restarted { get; }
    }

    /// <summary>
    /// 受けたパケットから相手ごとの状態を決める。時刻は秒で引数として受ける。スレッドセーフではない（呼び出し側がロックする）。
    /// </summary>
    internal sealed class PeerTracker
    {
        public const int MaxPeers = 256;

        private sealed class Peer
        {
            public Peer(IPAddress address, ushort channel) { Address = address; Channel = channel; }
            public readonly IPAddress Address;
            public readonly ushort Channel;
            public PeerState State = PeerState.Lost;   // 最後の Evaluate で決めた状態
            public bool Seen, RestartPending;
            public ulong Instance, Sequence, Counter;
            public uint Status;
            public int IntervalMilliseconds;
            public long LostPackets;
            public double LastPacketAt, CounterChangedAt;
        }

        private readonly double lostAfter;
        private readonly double? stallAfter;
        private readonly Dictionary<(IPAddress, ushort), Peer> peers = new Dictionary<(IPAddress, ushort), Peer>();
        // 加わった順。スナップショットと Evaluate はこの順で並ぶ。
        private readonly List<Peer> order = new List<Peer>();

        public PeerTracker(double lostAfterSeconds, double? stallAfterSeconds)
        {
            lostAfter = lostAfterSeconds;
            stallAfter = stallAfterSeconds;
        }

        /// <summary>相手を登録する。未受信の間は <see cref="PeerState.Lost"/> で、イベントは出さない。</summary>
        public void Expect(IPAddress source, ushort channel) => Find(source, channel);

        /// <summary>正しい形式のパケットを1つ受ける。<paramref name="now"/> は受けた時刻（秒）。</summary>
        public void Receive(IPAddress source, in HeartbeatPacket packet, double now)
        {
            var peer = Find(source, packet.Channel);
            if (peer == null) return;
            if (peer.Seen && packet.Instance == peer.Instance)
            {
                if (packet.Sequence <= peer.Sequence) return;   // 古いか重複
                ulong skipped = packet.Sequence - peer.Sequence - 1;
                if (skipped > 0) peer.LostPackets = skipped >= (ulong)(long.MaxValue - peer.LostPackets) ? long.MaxValue : peer.LostPackets + (long)skipped;
                // Lost になるほど間が空いたら、counter の起点も取り直す。送り手のプロセスごと止まっていた場合、
                // 戻って最初のパケットは止まる前と同じ counter を運ぶが、それで Stalled にはしない。
                if (packet.Counter != peer.Counter || now - peer.LastPacketAt > LostThreshold(peer)) peer.CounterChangedAt = now;
            }
            else
            {
                // 最初のパケットか、送り手の起動し直し。sequence と counter の起点を取り直す。
                if (peer.Seen) peer.RestartPending = true;
                peer.Seen = true;
                peer.Instance = packet.Instance;
                peer.LostPackets = 0;
                peer.CounterChangedAt = now;
            }
            peer.Sequence = packet.Sequence;
            peer.Counter = packet.Counter;
            peer.Status = packet.Status;
            peer.IntervalMilliseconds = packet.IntervalMilliseconds;
            peer.LastPacketAt = now;
        }

        /// <summary>時刻 <paramref name="now"/> での状態を決め、変化（と起動し直し）を1つずつ <paramref name="changes"/> に足す。</summary>
        public void Evaluate(double now, List<PeerChangedEventArgs> changes)
        {
            foreach (var peer in order)
            {
                var current = Judge(peer, now);
                if (current == peer.State && !peer.RestartPending) continue;
                var previous = peer.State;
                bool restarted = peer.RestartPending;
                peer.State = current;
                peer.RestartPending = false;
                changes.Add(new PeerChangedEventArgs(ToStatus(peer, now), previous, current, restarted));
            }
        }

        /// <summary>全相手のスナップショット。状態は最後の <see cref="Evaluate"/> で決めたもの。</summary>
        public PeerStatus[] Snapshot(double now)
        {
            var result = new PeerStatus[order.Count];
            for (int i = 0; i < result.Length; i++) result[i] = ToStatus(order[i], now);
            return result;
        }

        private PeerState Judge(Peer peer, double now)
        {
            if (!peer.Seen) return PeerState.Lost;
            if (now - peer.LastPacketAt > LostThreshold(peer)) return PeerState.Lost;
            if (stallAfter.HasValue && now - peer.CounterChangedAt > Math.Max(stallAfter.Value, ThreePeriods(peer))) return PeerState.Stalled;
            return PeerState.Alive;
        }

        // 間隔の長い送り手は、3周期分を待ってから Lost・Stalled にする（counter の変化もパケットごとにしか見えないため）。
        private static double ThreePeriods(Peer peer) => peer.IntervalMilliseconds * 3 / 1000.0;

        private double LostThreshold(Peer peer) => Math.Max(lostAfter, ThreePeriods(peer));

        private static PeerStatus ToStatus(Peer peer, double now) => new PeerStatus(
            peer.Address, peer.Channel, peer.State, peer.Seen, peer.Instance, peer.Sequence, peer.Counter, peer.Status,
            peer.IntervalMilliseconds, peer.LostPackets, peer.Seen ? Math.Max(0, now - peer.LastPacketAt) : double.PositiveInfinity);

        // 相手を探し、なければ加える。上限に達していれば null。
        private Peer? Find(IPAddress source, ushort channel)
        {
            if (source.IsIPv4MappedToIPv6) source = source.MapToIPv4();
            var key = (source, channel);
            if (peers.TryGetValue(key, out var peer)) return peer;
            if (order.Count >= MaxPeers) return null;
            peer = new Peer(source, channel);
            peers.Add(key, peer);
            order.Add(peer);
            return peer;
        }
    }
}
