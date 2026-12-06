#nullable enable
using System;
using System.Collections.Generic;
using System.Net;

namespace LiteClockSync
{
    /// <summary>相手を設定したホストの役割。</summary>
    public enum HostRole
    {
        /// <summary>時刻の基準。自分の単調時計で時刻を進める。</summary>
        Reference,
        /// <summary>相手のホストに同期し、その時刻を同じセッションIDで配る。</summary>
        Following,
    }

    /// <summary>Clockのホストの設定。</summary>
    public sealed class HostOptions
    {
        /// <summary>互いに予備となる相手のホスト。null なら常に <see cref="HostRole.Reference"/> で、今までと同じ動きをする。</summary>
        public IPEndPoint? Peer { get; set; }
        /// <summary>衝突したときに譲る側（「副」）か。2台のうち1台だけを true にする。<see cref="Peer"/> が必要。</summary>
        public bool Secondary { get; set; }
        /// <summary>起動時に相手を探す時間。100ms以上60秒以下。既定は3秒。</summary>
        public TimeSpan ProbeTime { get; set; } = TimeSpan.FromSeconds(3);
        /// <summary><see cref="HostRole.Following"/> で相手の有効な応答がこれだけ途絶えたら昇格する。<see cref="PollInterval"/> の2倍以上60秒以下。既定は1秒。</summary>
        public TimeSpan PromoteAfter { get; set; } = TimeSpan.FromSeconds(1);
        /// <summary>相手へ問い合わせる間隔。10ms以上1分以下。既定は250ms。</summary>
        public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

        internal void Validate()
        {
            if (ProbeTime < TimeSpan.FromMilliseconds(100) || ProbeTime > TimeSpan.FromSeconds(60))
                throw new ArgumentOutOfRangeException(nameof(ProbeTime));
            if (PollInterval < TimeSpan.FromMilliseconds(10) || PollInterval > TimeSpan.FromMinutes(1))
                throw new ArgumentOutOfRangeException(nameof(PollInterval));
            if (PromoteAfter < PollInterval + PollInterval || PromoteAfter > TimeSpan.FromSeconds(60))
                throw new ArgumentOutOfRangeException(nameof(PromoteAfter));
            if (Secondary && Peer == null)
                throw new ArgumentException("Secondary requires a Peer.", nameof(Secondary));
        }
    }

    /// <summary>役割かセッションIDが変わったときの通知。</summary>
    public sealed class HostRoleChangedEventArgs : EventArgs
    {
        public HostRole Previous { get; }
        public HostRole Current { get; }
        public ulong PreviousSessionId { get; }
        public ulong SessionId { get; }
        /// <summary>役割が初めて決まったときの通知か。</summary>
        public bool IsFirst { get; }
        internal HostRoleChangedEventArgs(HostRole previous, HostRole current, ulong previousSessionId, ulong sessionId, bool isFirst)
        { Previous = previous; Current = current; PreviousSessionId = previousSessionId; SessionId = sessionId; IsFirst = isFirst; }
    }

    internal enum HostEventKind { RoleChanged, PeerConflict }

    /// <summary>
    /// 相手を設定したホストの役割を決める規則。通信はせず、時刻（秒）はすべて引数で受ける。スレッドセーフではない。
    /// </summary>
    internal sealed class HostRedundancy
    {
        private const double YieldThreshold = 1.0;
        private readonly bool secondary;
        private readonly double probeTime, promoteAfter;
        private readonly int minimumSamples;
        private readonly Func<ulong> newSession;
        private readonly Queue<(HostEventKind kind, HostRoleChangedEventArgs? role)> events = new Queue<(HostEventKind, HostRoleChangedEventArgs?)>();
        // いま配っている系列。Following の間は相手の測定を入れる。
        private ClockModel model;
        // 別のセッションIDへ移る間だけ使う、移り先の系列。
        private ClockModel? target;
        private ulong targetSession;
        private bool started, anyReply, conflictRaised;
        private double startLocal, lastValid;

        public HostRedundancy(bool secondary, double probeTime, double promoteAfter, int minimumSamples, Func<ulong> newSession)
        {
            this.secondary = secondary; this.probeTime = probeTime; this.promoteAfter = promoteAfter;
            this.minimumSamples = minimumSamples; this.newSession = newSession;
            model = new ClockModel(minimumSamples);
        }

        /// <summary>役割が一度でも決まったか。</summary>
        public bool Ready { get; private set; }
        /// <summary>いま要求に応答してよいか。別のセッションIDへ移る間は false。</summary>
        public bool Serving => Ready && target == null;
        /// <summary>Ready の前は Following。</summary>
        public HostRole Role { get; private set; } = HostRole.Following;
        /// <summary>Ready の前は0。別のセッションIDへ移る間は元のセッションID。</summary>
        public ulong Session => Ready ? model.Session : 0;
        /// <summary>応答に載せるflags。</summary>
        public byte Flags => (byte)((Role == HostRole.Following ? Packet.FlagFollowing : 0) | (secondary ? Packet.FlagSecondary : 0));

        public void Start(double local) { started = true; startLocal = local; }

        /// <summary>配る時刻。Ready の前は <see cref="InvalidOperationException"/>。同じセッションIDの中では戻らない。</summary>
        public double Read(double local)
        {
            if (!Ready) throw new InvalidOperationException("The host role has not been decided yet.");
            return model.Read(local);
        }

        /// <summary>相手から受けた応答。t1・t4 は自分の時刻、t2・t3 は相手の時刻（秒）。</summary>
        public void OnPeerReply(ulong session, byte flags, double t1, double t2, double t3, double t4)
        {
            if (!started) return;
            bool peerFollowing = (flags & Packet.FlagFollowing) != 0;
            if (!Ready)
            {
                anyReply = true;
                if (peerFollowing) return;
                model.Add(session, t1, t2, t3, t4);
                if (!model.Ready) return;
                lastValid = t4;
                Ready = true;
                Role = HostRole.Following;
                RaiseRoleChanged(HostRole.Following, 0, isFirst: true);
                return;
            }
            if (target != null)
            {
                // 別のセッションIDへ移る間は、移り先の Reference の応答だけが有効。
                // 移り先のモデルが採用した測定だけを有効とする。捨てられる応答が続くなら promoteAfter で元の系列に戻る。
                if (peerFollowing || session != targetSession || !target.Add(session, t1, t2, t3, t4)) return;
                lastValid = t4;
                if (!target.Ready) return;
                ulong previousSession = model.Session;
                model = target; target = null;
                RaiseRoleChanged(HostRole.Following, previousSession);
                return;
            }
            if (Role == HostRole.Following)
            {
                if (peerFollowing || session != model.Session) return;
                lastValid = t4;
                model.Add(session, t1, t2, t3, t4);
                return;
            }

            // Reference のとき。相手が Following なら衝突していない。
            if (peerFollowing) { conflictRaised = false; return; }
            double peerTime = t3 + ((t4 - t1) - (t3 - t2)) / 2;
            double ownTime = Read(t4);
            bool yields;
            if (session != model.Session && Math.Abs(peerTime - ownTime) >= YieldThreshold)
                yields = ownTime < peerTime;   // あとから始まった系列が譲る。
            else if (((flags & Packet.FlagSecondary) != 0) == secondary)
            {
                // 「副」の設定が2台で同じ。設定の誤りなので自動では解消しない。
                if (!conflictRaised) { conflictRaised = true; events.Enqueue((HostEventKind.PeerConflict, null)); }
                return;
            }
            else yields = secondary;
            conflictRaised = false;
            if (!yields) return;

            Role = HostRole.Following;
            lastValid = t4;
            if (session == model.Session)
            {
                // 同じ系列なので応答を続け、測定の窓だけを捨てて相手へ段差なしで寄せる。
                model.DropWindow();
                model.Add(session, t1, t2, t3, t4);
            }
            else
            {
                // 違う系列へ移る。応答を止め、別のモデルで再取得する。それまでは元の系列で読む。
                target = new ClockModel(minimumSamples);
                targetSession = session;
                target.Add(session, t1, t2, t3, t4);
            }
            RaiseRoleChanged(HostRole.Reference, model.Session);
        }

        /// <summary>時間切れを判定する。</summary>
        public void Tick(double local)
        {
            if (!started) return;
            if (!Ready)
            {
                double limit = anyReply ? probeTime + promoteAfter * 2 : probeTime;
                if (local - startLocal < limit) return;
                model.Seed(newSession(), local, local);
                Ready = true;
                Role = HostRole.Reference;
                RaiseRoleChanged(HostRole.Following, 0, isFirst: true);
                return;
            }
            if (Role != HostRole.Following || local - lastValid < promoteAfter) return;
            // 昇格。移り先の再取得が終わっていなければ捨て、元のセッションIDと読みのまま Reference に戻る。
            target = null;
            Role = HostRole.Reference;
            conflictRaised = false;
            RaiseRoleChanged(HostRole.Following, model.Session);
        }

        public bool TryDequeue(out HostEventKind kind, out HostRoleChangedEventArgs? role)
        {
            if (events.Count == 0) { kind = default; role = null; return false; }
            (kind, role) = events.Dequeue();
            return true;
        }

        private void RaiseRoleChanged(HostRole previous, ulong previousSession, bool isFirst = false)
            => events.Enqueue((HostEventKind.RoleChanged, new HostRoleChangedEventArgs(previous, Role, previousSession, model.Session, isFirst)));
    }
}
