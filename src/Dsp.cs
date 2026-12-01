// Pure signal math (no Windows, no UI): ducking curves, smoothing, loudness profiles, latency model.
using System;
using System.Collections.Generic;
using System.Linq;

namespace SoundBalancer
{
    struct TimedValue
    {
        public double T, V;
        public TimedValue(double t, double v) { T = t; V = v; }
    }

    /// <summary>Fixed-capacity queue (Python's deque(maxlen=n)).</summary>
    class Ring : List<TimedValue>
    {
        readonly int cap;
        public Ring(int cap) : base(cap + 1) { this.cap = cap; }
        public void Push(double t, double v)
        {
            Add(new TimedValue(t, v));
            if (Count > cap) RemoveAt(0);
        }
        public TimedValue Last { get { return this[Count - 1]; } }
    }

    static class Dsp
    {
        public const double MaxGrDb = 60.0;
        public const double LimiterAbove = 10.0;   // a ratio above this is a limiter (shown as ∞)
        public const double LimiterRatio = 20.0;   // how ∞ is saved (the top of the allowed range)

        /// <summary>Gain reduction (positive dB) of a compressor with a soft knee of width kneeDb.
        /// A ratio above LimiterAbove is a limiter: nothing passes above the threshold.</summary>
        public static double KneeGainReduction(double levelDb, double thresholdDb, double ratio, double kneeDb)
        {
            double slope = ratio > LimiterAbove ? 1.0 : 1.0 - 1.0 / Math.Max(1.0, ratio);
            double over = levelDb - thresholdDb;
            double half = kneeDb / 2.0;
            double reduction;
            if (kneeDb <= 0 || over >= half) reduction = over > 0 ? over * slope : 0.0;
            else if (over <= -half) reduction = 0.0;
            else reduction = slope * (over + half) * (over + half) / (2.0 * kneeDb);
            return Math.Min(MaxGrDb, Math.Max(0.0, reduction));
        }

        public static double GrFromFactor(double factor)
        {
            return factor <= 0.001 ? MaxGrDb : Math.Min(MaxGrDb, -20.0 * Math.Log10(factor));
        }

        /// <summary>Ramp shape: progress 0…1 in, eased 0…1 out.</summary>
        public static double Ease(double progress, string curve)
        {
            double p = Math.Min(1.0, Math.Max(0.0, progress));
            switch (curve)
            {
                case "fast": return 1.0 - (1.0 - p) * (1.0 - p);
                case "slow": return p * p;
                case "smooth": return p * p * (3.0 - 2.0 * p);
                default: return p;
            }
        }

        /// <summary>One-pole smoothing towards target: attack time when rising, release time when falling.</summary>
        public static double Smooth(double current, double target, double dt, double attackS, double releaseS)
        {
            double tau = target > current ? attackS : releaseS;
            double value = current + (target - current) * (1.0 - Math.Exp(-dt / Math.Max(0.001, tau)));
            return target == 0.0 && value < 0.02 ? 0.0 : value;
        }

        /// <summary>Gain (dB) in force at time t; history is a step function in time order.</summary>
        public static double GainAt(IList<TimedValue> history, double t)
        {
            // before the first record the app was not adjusted at all (0 dB). Using the first record instead made
            // the very first duck read the app as loud as the duck was deep, and grab it 50 dB down at once.
            if (history.Count == 0) return 0.0;
            double gain = 0.0;
            for (int i = 0; i < history.Count; i++)
            {
                if (history[i].T <= t) gain = history[i].V;
                else break;
            }
            return gain;
        }

        /// <summary>Gain a level meter sees at time t when it averages power over windowS and lags by lagS.</summary>
        /// <summary>How much the applied gain moved during the stretch of sound the meter is showing now (plus a
        /// margin for latency error and volume glides). A reading taken while the gain was moving a lot cannot be
        /// corrected reliably: a few ms of timing error turn a fast change into a false loud (or quiet) reading.</summary>
        public static double GainSpread(IList<TimedValue> history, double t, double lagS, double windowS, double marginS)
        {
            if (history.Count == 0) return 0.0;
            double start = t - lagS - windowS - marginS, end = t - lagS + marginS;
            double lo = GainAt(history, start), hi = lo;
            for (int i = 0; i < history.Count; i++)
            {
                var p = history[i];
                if (p.T <= start) continue;
                if (p.T > end) break;
                if (p.V < lo) lo = p.V;
                if (p.V > hi) hi = p.V;
            }
            return hi - lo;
        }

        public static double WindowedGain(IList<TimedValue> history, double t, double lagS, double windowS)
        {
            if (history.Count == 0) return 0.0;
            double end = t - lagS;
            if (windowS <= 0) return GainAt(history, end);
            double start = end - windowS;
            double total = 0.0;
            double segStart = start, segGain = GainAt(history, start);
            for (int i = 0; i < history.Count; i++)
            {
                double when = history[i].T;
                if (when <= start) continue;
                if (when >= end) break;
                total += (when - segStart) * Math.Pow(10, segGain / 10.0);
                segStart = when;
                segGain = history[i].V;
            }
            total += (end - segStart) * Math.Pow(10, segGain / 10.0);
            return 10.0 * Math.Log10(Math.Max(1e-12, total / windowS));
        }
    }

    /// <summary>Learns how long a volume change takes to show up in the level meter, from natural volume steps.</summary>
    class LatencyEstimator
    {
        static readonly double[] Candidates = Enumerable.Range(0, 26).Select(i => i / 100.0).ToArray();   // 0 … 250 ms
        public double WindowS;
        readonly Queue<double> values = new Queue<double>();
        readonly int keep;
        public double LatencyS;
        public int Learned;

        public LatencyEstimator(double windowS, double initialS, int samples = 0, int keep = 15)
        {
            WindowS = windowS;
            this.keep = keep;
            LatencyS = initialS;
            Learned = samples;
            for (int i = 0; i < Math.Min(samples, 3); i++) values.Enqueue(initialS);   // a saved value can be outvoted
        }

        public static double PVariance(List<double> xs)
        {
            double mean = xs.Average();
            return xs.Sum(x => (x - mean) * (x - mean)) / xs.Count;
        }

        public double? Analyze(List<TimedValue> trace, IList<TimedValue> history)
        {
            if (trace.Count < 10) return null;
            var gains = trace.Select(p => Dsp.GainAt(history, p.T)).ToList();
            if (gains.Max() - gains.Min() < 3.0) return null;
            double bestCost = double.MaxValue, bestLag = 0, worstCost = double.MinValue;
            foreach (double lag in Candidates)
            {
                var residual = trace.Select(p => p.V - Dsp.WindowedGain(history, p.T, lag, WindowS)).ToList();
                double cost = PVariance(residual);
                if (cost < bestCost || (cost == bestCost && lag < bestLag)) { bestCost = cost; bestLag = lag; }
                worstCost = Math.Max(worstCost, cost);
            }
            if (bestCost > 2.25 || worstCost < 4.0 * Math.Max(bestCost, 0.05)) return null;
            return bestLag;
        }

        public double Add(double lagS)
        {
            values.Enqueue(lagS);
            while (values.Count > keep) values.Dequeue();
            Learned++;
            var sorted = values.OrderBy(v => v).ToList();
            int n = sorted.Count;
            LatencyS = n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0;
            return LatencyS;
        }
    }
}
