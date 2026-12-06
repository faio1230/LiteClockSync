#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteClockSync
{
    public enum SyncState { Acquiring, Synchronized, Holdover, Stopped }

    /// <summary>An immutable observation; RTT and sample count are not accuracy guarantees.</summary>
    public sealed class ClockStatus
    {
        public SyncState State { get; }
        public ulong SessionId { get; }
        public int SampleCount { get; }
        public double RoundTripSeconds { get; }
        public double SampleAgeSeconds { get; }
        public double FrequencyCorrectionPpm { get; }
        public double PhaseCorrectionSeconds { get; }
        public long AcceptedSamples { get; }
        public long RejectedSamples { get; }
        internal ClockStatus(SyncState state, ulong session, int samples, double rtt, double age, double ppm, double phase, long accepted, long rejected)
        { State = state; SessionId = session; SampleCount = samples; RoundTripSeconds = rtt; SampleAgeSeconds = age; FrequencyCorrectionPpm = ppm;
            PhaseCorrectionSeconds = phase; AcceptedSamples = accepted; RejectedSamples = rejected; }
    }

    /// <summary>Host-relative seconds. Now throws until acquired, then extrapolates during holdover.</summary>
    public sealed class SynchronizedClock
    {
        private readonly object gate = new object();
        private readonly MonotonicTime time;
        private readonly ClockModel model;
        private readonly double staleAfter;
        private bool stopped;
        internal SynchronizedClock(MonotonicTime time, int minimumSamples, double staleAfter)
        { this.time = time; this.staleAfter = staleAfter; model = new ClockModel(minimumSamples); }

        public double Now
        {
            get
            {
                lock (gate)
                {
                    if (stopped) throw new ObjectDisposedException(nameof(SynchronizedClock));
                    return model.Read(time.Seconds);
                }
            }
        }

        public ClockStatus Status
        {
            get
            {
                lock (gate) { return GetStatus(time.Seconds); }
            }
        }

        /// <summary>Read time and session/state atomically. False until acquired or after stop.</summary>
        public bool TryRead(out double seconds, out ClockStatus status)
        {
            lock (gate)
            {
                double local = time.Seconds;
                status = GetStatus(local);
                seconds = !stopped && model.Ready ? model.Read(local) : 0;
                return !stopped && model.Ready;
            }
        }

        private ClockStatus GetStatus(double local)
        {
            // 測定の窓だけを捨てた（Ready のまま測定が0個の）間は、最後の測定からの経過で判定する。
            var age = model.Count == 0 && !model.Ready ? double.PositiveInfinity : Math.Max(0, local - model.LastSample);
            var state = stopped ? SyncState.Stopped : !model.Ready ? SyncState.Acquiring :
                age > staleAfter ? SyncState.Holdover : SyncState.Synchronized;
            return new ClockStatus(state, model.Session, model.Count, model.LastRtt, age, model.Drift * 1e6,
                model.PhaseCorrection, model.Accepted, model.Rejected);
        }

        internal void Add(ulong session, double t1, double t2, double t3, double t4)
        { lock (gate) { model.Add(session, t1, t2, t3, t4); } }
        internal void Stop() { lock (gate) { stopped = true; } }
        /// <summary>モデルのセッションID。測定をまだ受けていなければ0。</summary>
        internal ulong Session { get { lock (gate) { return model.Session; } } }
        /// <summary>測定の窓だけを捨てる。読みと速度は続く（同じセッションIDのホストへ移ったとき）。</summary>
        internal void DropWindow() { lock (gate) { model.DropWindow(); } }
    }

    internal sealed class ClockModel
    {
        private readonly int minimumSamples;
        private readonly List<Sample> samples = new List<Sample>();
        private double anchorLocal, anchorHost, rate = 1, phaseRate, phaseDuration, lastRead = double.NegativeInfinity;
        public ulong Session { get; private set; }
        public int Count => samples.Count;
        public bool Ready { get; private set; }
        public double LastSample { get; private set; }
        public double LastRtt { get; private set; }
        public double Drift { get; private set; }
        public double PhaseCorrection { get; private set; }
        public long Accepted { get; private set; }
        public long Rejected { get; private set; }
        internal ClockModel(int minimumSamples) { this.minimumSamples = minimumSamples; }
        public double Read(double local)
        {
            if (!Ready) throw new InvalidOperationException("The host clock has not synchronized yet.");
            lastRead = Math.Max(lastRead, Project(local));
            return lastRead;
        }
        private double Project(double local)
        {
            double elapsed = local - anchorLocal;
            // Finish the pending phase correction, then hold over at frequency correction only.
            return anchorHost + elapsed * rate + Math.Min(Math.Max(elapsed, 0), phaseDuration) * phaseRate;
        }

        /// <summary>測定なしで、local の時点で host を読み、速度1で進む時計にする。Ready になり、測定の窓は空になる。</summary>
        public void Seed(ulong session, double local, double host)
        {
            Session = session; samples.Clear(); Drift = 0; PhaseCorrection = 0;
            anchorLocal = local; anchorHost = host;
            rate = 1; phaseRate = 0; phaseDuration = 0; lastRead = double.NegativeInfinity;
            Ready = true;
        }

        /// <summary>
        /// 測定の窓だけを捨てる。読み、速度、進行中の位相補正は続く。
        /// 次に十分な測定が集まった時点で、今の読みから位相補正の経路で寄せる。
        /// </summary>
        public void DropWindow() => samples.Clear();

        public bool Add(ulong session, double t1, double t2, double t3, double t4)
        {
            if (session == 0 || !Finite(t1) || !Finite(t2) || !Finite(t3) || !Finite(t4) ||
                t1 < 0 || t2 < 0 || t3 < t2 || t4 < t1) { Rejected++; return false; }
            double rtt = (t4 - t1) - (t3 - t2);
            if (rtt < 0 || rtt > 0.25) { Rejected++; return false; }
            if (Session != session)
            {
                Session = session; samples.Clear(); Ready = false; Drift = 0; PhaseCorrection = 0;
                rate = 1; phaseRate = 0; phaseDuration = 0; lastRead = double.NegativeInfinity;
            }
            // Old samples must not steer a newly resumed connection indefinitely.
            if (samples.Count > 0 && t4 - LastSample > 10) { samples.Clear(); Drift = 0; }
            if (samples.Count > 0 && rtt > samples.Min(s => s.Rtt) + 0.010) { Rejected++; return false; }
            double midpoint = (t1 + t4) / 2;
            double offset = ((t2 - t1) + (t3 - t4)) / 2;
            samples.Add(new Sample(midpoint, offset, rtt));
            Accepted++;
            if (samples.Count > 64) samples.RemoveAt(0);
            LastSample = t4; LastRtt = rtt;
            if (samples.Count < minimumSamples) return true;

            // Prefer low-delay observations; regress offset against centered local time.
            double minRtt = samples.Min(s => s.Rtt);
            var selected = samples.Where(s => s.Rtt <= minRtt + 0.001).ToArray();
            double meanX = selected.Average(s => s.Local);
            double meanY = selected.Average(s => s.Offset);
            if (selected.Length >= 4 && selected.Max(s => s.Local) - selected.Min(s => s.Local) >= 5)
            {
                double numerator = 0, denominator = 0;
                foreach (var s in selected)
                { double dx = s.Local - meanX; numerator += dx * (s.Offset - meanY); denominator += dx * dx; }
                Drift = Clamp(numerator / denominator, -0.001, 0.001);
            }
            double target = t4 + meanY + Drift * (t4 - meanX);
            double current = Ready ? Project(t4) : target;
            PhaseCorrection = target - current;
            anchorLocal = t4; anchorHost = current;
            // Correct phase gradually (at most 1% speed change); never step within a session.
            rate = 1 + Drift;
            phaseRate = Clamp(PhaseCorrection / 5, -0.01, 0.01);
            phaseDuration = phaseRate == 0 ? 0 : PhaseCorrection / phaseRate;
            Ready = true;
            return true;
        }

        private static bool Finite(double x) => !double.IsNaN(x) && !double.IsInfinity(x);
        private static double Clamp(double x, double min, double max) => Math.Max(min, Math.Min(max, x));
        private readonly struct Sample
        {
            public readonly double Local, Offset, Rtt;
            public Sample(double local, double offset, double rtt) { Local = local; Offset = offset; Rtt = rtt; }
        }
    }
}
