#nullable enable
using System;

namespace LiteClockSync.Timeline
{
    /// <summary>
    /// 相手のTimelineのホストと組むときに、配る状態と書き込めるかどうかを決める。
    /// Clockが <see cref="HostRole.Reference"/> の間だけ書き込め、それ以外は相手の状態を写す。スレッドセーフではない。
    /// </summary>
    internal sealed class TimelineRedundancy
    {
        /// <summary>昇格と追い越しで改訂番号に足す値。</summary>
        public const ulong RevisionStep = 1_000_000;

        private readonly FrameRate rate;
        private readonly long startFrame;
        private readonly Func<ulong> newInstance;
        // いま従っているClockのセッションID。準備前は0。
        private ulong session;
        private TimelineState state;

        public TimelineRedundancy(FrameRate rate, long startFrame, Func<ulong> newInstance)
        {
            this.rate = rate;
            this.startFrame = startFrame;
            this.newInstance = newInstance ?? throw new ArgumentNullException(nameof(newInstance));
        }

        /// <summary>クライアントに配る状態があるか。</summary>
        public bool HasState { get; private set; }

        /// <summary>配る状態。<see cref="HasState"/> が false の間は意味を持たない。</summary>
        public TimelineState State => state;

        public bool IsWritable { get; private set; }

        /// <summary>Clockの読みを渡す。配る状態か <see cref="IsWritable"/> が変わったら true。</summary>
        public bool OnClock(bool ready, HostRole role, ulong session, double now)
        {
            var before = Snapshot();
            if (!ready) session = 0;
            if (session != this.session)
            {
                // 状態はClockのセッションに結びついているので、セッションが変われば捨てる。
                this.session = session;
                HasState = false;
                IsWritable = false;
            }

            if (ready && role == HostRole.Reference)
            {
                if (!IsWritable)
                {
                    // 写していた状態（または書き込めた頃の最後の状態）を引き継ぐ。改訂番号を大きく進め、相手の古い書き込みに負けないようにする。
                    state = HasState
                        ? With(state.Revision + RevisionStep)
                        : new TimelineState(session, newInstance(), 1, false, rate, startFrame, ToNanoseconds(now));
                    HasState = true;
                    IsWritable = true;
                }
            }
            // 書き込めなくなっても状態は保つ。相手の改訂番号がそれを超えるまでは、自分の最後の状態を配り続ける。
            else IsWritable = false;

            return Changed(before);
        }

        /// <summary>
        /// 相手から受けた状態を渡す。<paramref name="reply"/> は、自分の問い合わせへの応答なら true、相手からの即時通知なら false。
        /// 配る状態が変わったら true。
        /// </summary>
        public bool OnPeerState(TimelineState peer, bool reply)
        {
            if (session == 0 || peer.ClockSession != session) return false;
            if (IsWritable)
            {
                // 書き込める間は、自分の問い合わせへの応答でだけ追い越す。即時通知でも追い越すと、追い越しのたびに
                // 相手へ通知が飛び、2台が往復の速さで追い越し合う。応答に限れば、追い越しは問い合わせ1回に1度まで。
                if (!reply) return false;
                // 相手も書き込んでいた。自分の内容を保ったまま、改訂番号で相手を追い越す。
                // 同じ改訂番号で内容も同じなら、相手が写した自分の状態なので追い越さない（追い越すと2台の間で改訂番号が増え続ける）。
                if (peer.Instance != state.Instance || peer.Revision < state.Revision) return false;
                if (peer.Revision == state.Revision && SameContent(peer, state)) return false;
                state = With(peer.Revision + RevisionStep);
                return true;
            }
            if (HasState && peer.Instance == state.Instance && peer.Revision <= state.Revision) return false;
            state = peer;
            HasState = true;
            return true;
        }

        /// <summary>新しい状態を書き込む。改訂番号を1進める。書き込めなければ <see cref="InvalidOperationException"/>。</summary>
        public bool Write(bool playing, FrameRate rate, long anchorFrame, double anchorHostSeconds)
        {
            if (!IsWritable) throw new InvalidOperationException("The timeline host is mirroring its peer and cannot be written to.");
            state = new TimelineState(state.ClockSession, state.Instance, state.Revision + 1, playing, rate,
                anchorFrame, ToNanoseconds(anchorHostSeconds));
            return true;
        }

        private static bool SameContent(TimelineState a, TimelineState b) => a.Playing == b.Playing && a.Rate.Equals(b.Rate) &&
            a.AnchorFrame == b.AnchorFrame && a.AnchorHostNanoseconds == b.AnchorHostNanoseconds;

        private TimelineState With(ulong revision) => new TimelineState(state.ClockSession, state.Instance, revision,
            state.Playing, state.Rate, state.AnchorFrame, state.AnchorHostNanoseconds);

        // 改訂番号は内容が変わるたびに変わるので、セッション・インスタンス・改訂番号で状態の変化を見分けられる。
        private (bool has, bool writable, ulong session, ulong instance, ulong revision) Snapshot() =>
            (HasState, IsWritable, state.ClockSession, state.Instance, state.Revision);

        private bool Changed((bool has, bool writable, ulong session, ulong instance, ulong revision) before)
        {
            var after = Snapshot();
            if (before.has != after.has || before.writable != after.writable) return true;
            return after.has && (before.session != after.session || before.instance != after.instance || before.revision != after.revision);
        }

        private static long ToNanoseconds(double seconds) => TimelineHost.ToNanoseconds(seconds);
    }
}
