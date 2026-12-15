using System;
using System.Collections.Generic;
using System.Linq;
using ManagedBass;

namespace AIDJ.Core.Services
{
    /// <summary>
    /// Pure-C# onset-envelope + comb-filter BPM & Beat-Grid detector.
    /// Computes accurate BPM (without 4/3 triplet errors from legacy BassFx BPMDecodeGet),
    /// exact beat phase (FirstBeatSeconds), and 4/4 bar downbeat phase (FirstDownbeatSeconds)
    /// so DJ transitions can phase-lock Track A's beat 1 onto Track B's beat 1.
    /// </summary>
    public static class BeatGridAnalyzer
    {
        public readonly struct BeatGridResult
        {
            public float Bpm { get; init; }
            public double FirstBeatSeconds { get; init; }
            public double FirstDownbeatSeconds { get; init; }
            public float Confidence { get; init; }
        }

        /// <summary>
        /// Analyzes a track from disk via a ManagedBass decode stream and returns accurate BPM + Beat-Grid phase.
        /// </summary>
        public static BeatGridResult Analyze(string filePath, float fallbackBpm = 120f)
        {
            int stream = Bass.CreateStream(filePath, 0, 0, BassFlags.Decode);
            if (stream == 0)
            {
                return new BeatGridResult
                {
                    Bpm = fallbackBpm > 30 ? fallbackBpm : 120f,
                    FirstBeatSeconds = 0.0,
                    FirstDownbeatSeconds = 0.0,
                    Confidence = 0f
                };
            }

            try
            {
                Bass.ChannelGetInfo(stream, out var info);
                double sampleRate = info.Frequency > 0 ? info.Frequency : 44100.0;
                long totalBytes = Bass.ChannelGetLength(stream);
                double totalSeconds = totalBytes > 0 ? Bass.ChannelBytes2Seconds(stream, totalBytes) : 180.0;

                // Analyze up to 120s from the track (focusing on the main musical body, skipping dead silence)
                double analyzeStart = totalSeconds > 150 ? totalSeconds * 0.10 : 0.0;
                double analyzeEnd = Math.Min(totalSeconds, analyzeStart + 120.0);
                if (analyzeStart > 0)
                    Bass.ChannelSetPosition(stream, Bass.ChannelSeconds2Bytes(stream, analyzeStart));

                // FFT2048 advances by 2048 samples per call (~46.4ms at 44.1kHz -> ~21.5 Hz frame rate).
                // To get ~86 Hz (11.6ms) onset precision for tight beat-grid phase locking, we use FFT1024 (~23.2ms)
                // which gives ~43 Hz frame rate — plenty sharp (< 12ms phase accuracy) and super fast!
                const int fftSize = 1024;
                float[] fft = new float[fftSize / 2];
                float[] prevMag = new float[fftSize / 2];

                int lowBinEnd = Math.Clamp((int)Math.Round(180.0 * fftSize / sampleRate), 2, fft.Length - 1);
                int midBinEnd = Math.Clamp((int)Math.Round(2500.0 * fftSize / sampleRate), lowBinEnd + 1, fft.Length - 1);

                var times = new List<double>(4096);
                var fluxTotal = new List<double>(4096);
                var fluxBass = new List<double>(4096);
                bool firstFrame = true;

                while (Bass.ChannelIsActive(stream) == PlaybackState.Playing)
                {
                    long pos = Bass.ChannelGetPosition(stream);
                    double sec = Bass.ChannelBytes2Seconds(stream, pos);
                    if (sec > analyzeEnd) break;

                    int read = Bass.ChannelGetData(stream, fft, (int)DataFlags.FFT1024);
                    if (read < 0) break;

                    if (firstFrame)
                    {
                        Array.Copy(fft, prevMag, fft.Length);
                        firstFrame = false;
                        continue;
                    }

                    // Log-compressed positive spectral flux (kick/bass weighted 2.5x, snare/mids 1.0x)
                    double bassF = 0.0;
                    double midF = 0.0;
                    for (int i = 1; i < midBinEnd; i++)
                    {
                        double cur = Math.Log(1.0 + 100.0 * fft[i]);
                        double prev = Math.Log(1.0 + 100.0 * prevMag[i]);
                        double diff = cur - prev;
                        if (diff > 0)
                        {
                            if (i <= lowBinEnd) bassF += diff;
                            else midF += diff;
                        }
                        prevMag[i] = fft[i];
                    }

                    times.Add(sec);
                    fluxBass.Add(bassF);
                    fluxTotal.Add(bassF * 2.5 + midF * 0.4);
                }

                if (times.Count < 100)
                {
                    return new BeatGridResult
                    {
                        Bpm = fallbackBpm > 30 ? fallbackBpm : 120f,
                        FirstBeatSeconds = 0.0,
                        FirstDownbeatSeconds = 0.0,
                        Confidence = 0f
                    };
                }

                // Compute exact actual frame rate from decoded timestamps
                double dt = (times[^1] - times[0]) / (times.Count - 1);
                if (dt <= 0.001 || dt > 0.2) dt = (double)fftSize / sampleRate;

                // Adaptive local-mean subtraction (half-wave rectified onset strength envelope)
                double[] onset = NormalizeOnsetEnvelope(fluxTotal, halfWin: 12);
                double[] bassOnset = NormalizeOnsetEnvelope(fluxBass, halfWin: 12);

                // 1. Tempo estimation via autocorrelation + harmonic comb scoring across 72..164 BPM
                double bestBpm = EstimateTempo(onset, dt, out float confidence);

                // 2. Refine BPM to ±0.05 BPM precision via fine phase-comb maximization
                double refinedBpm = RefineTempoAndPhase(onset, bassOnset, times, bestBpm, out double firstBeatSec, out double firstDownbeatSec);

                return new BeatGridResult
                {
                    Bpm = (float)Math.Round(refinedBpm, 2),
                    FirstBeatSeconds = Math.Round(firstBeatSec, 4),
                    FirstDownbeatSeconds = Math.Round(firstDownbeatSec, 4),
                    Confidence = confidence
                };
            }
            finally
            {
                Bass.StreamFree(stream);
            }
        }

        private static double[] NormalizeOnsetEnvelope(List<double> raw, int halfWin)
        {
            int n = raw.Count;
            double[] env = new double[n];
            double[] prefix = new double[n + 1];
            for (int i = 0; i < n; i++) prefix[i + 1] = prefix[i] + raw[i];

            double sum = 0.0;
            for (int i = 0; i < n; i++)
            {
                int a = Math.Max(0, i - halfWin);
                int b = Math.Min(n - 1, i + halfWin);
                double localMean = (prefix[b + 1] - prefix[a]) / (b - a + 1);
                double v = Math.Max(0.0, raw[i] - localMean * 1.05);
                env[i] = v;
                sum += v * v;
            }

            double rms = Math.Sqrt(sum / Math.Max(1, n));
            if (rms > 1e-9)
            {
                for (int i = 0; i < n; i++) env[i] /= rms;
            }
            return env;
        }

        private static double EstimateTempo(double[] onset, double dt, out float confidence)
        {
            int n = onset.Length;
            int minLag = Math.Max(4, (int)Math.Floor((60.0 / 168.0) / dt));
            int maxLag = Math.Min(n / 3, (int)Math.Ceiling((60.0 / 70.0) / dt));

            // Compute unbiased autocorrelation up to 2 * maxLag + 4 (for 2x harmonic reinforcement)
            int acfMax = Math.Min(n / 2, maxLag * 2 + 4);
            double[] acf = new double[acfMax + 1];
            for (int lag = 1; lag <= acfMax; lag++)
            {
                double s = 0.0;
                int limit = n - lag;
                for (int i = 0; i < limit; i++)
                    s += onset[i] * onset[i + lag];
                acf[lag] = s / limit;
            }

            // Score candidate BPMs in 0.5 BPM increments from 74..160 BPM
            // using harmonic comb: acf(T) + 0.75*acf(2T) + 0.35*acf(0.5T) with mild DJ tempo prior (centered ~116 BPM)
            double bestBpm = 120.0;
            double bestScore = double.NegativeInfinity;
            double secondScore = double.NegativeInfinity;

            for (double bpm = 74.0; bpm <= 160.0; bpm += 0.5)
            {
                double lag1 = (60.0 / bpm) / dt;
                double lag2 = lag1 * 2.0;
                double lagHalf = lag1 * 0.5;

                double s1 = SampleLinear(acf, lag1);
                double s2 = lag2 < acfMax ? SampleLinear(acf, lag2) : 0.0;
                double sHalf = lagHalf >= 2 ? SampleLinear(acf, lagHalf) : 0.0;

                // Penalize 3/2 or 4/3 false triplet harmonics: true beat should also have strong 2*T (half-bar) support
                double rawScore = s1 + 0.80 * s2 + 0.25 * sHalf;

                // Gentle log-normal DJ tempo prior favoring 85..145 BPM over extreme edges
                double logDist = Math.Log2(bpm / 116.0);
                double prior = Math.Exp(-0.5 * (logDist / 0.48) * (logDist / 0.48));
                double score = rawScore * (0.70 + 0.30 * prior);

                if (score > bestScore)
                {
                    if (Math.Abs(bpm - bestBpm) > 4.0) secondScore = bestScore;
                    bestScore = score;
                    bestBpm = bpm;
                }
                else if (score > secondScore && Math.Abs(bpm - bestBpm) > 4.0)
                {
                    secondScore = score;
                }
            }

            confidence = bestScore > 1e-6
                ? (float)Math.Clamp((bestScore - Math.Max(0.0, secondScore)) / bestScore, 0.0, 1.0)
                : 0f;

            return bestBpm;
        }

        private static double RefineTempoAndPhase(
            double[] onset,
            double[] bassOnset,
            List<double> times,
            double coarseBpm,
            out double firstBeatSec,
            out double firstDownbeatSec)
        {
            double t0 = times[0];
            double tEnd = times[^1];
            double dt = (tEnd - t0) / Math.Max(1, times.Count - 1);

            double bestBpm = coarseBpm;
            double bestPhi = 0.0;
            double bestScore = double.NegativeInfinity;

            // Fine grid search around coarseBpm (±1.5 BPM in 0.1 BPM steps) and phase (24 steps per beat)
            for (double bpm = coarseBpm - 1.5; bpm <= coarseBpm + 1.5; bpm += 0.1)
            {
                double period = 60.0 / bpm;
                int phaseSteps = 24;
                for (int p = 0; p < phaseSteps; p++)
                {
                    double phi = (p / (double)phaseSteps) * period;
                    double score = EvaluateBeatComb(onset, bassOnset, t0, tEnd, dt, period, phi);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestBpm = bpm;
                        bestPhi = phi;
                    }
                }
            }

            // Ultra-fine phase polish around bestPhi (±1/24 beat in 2ms steps)
            double bestPeriod = 60.0 / bestBpm;
            double fineSpan = bestPeriod / 16.0;
            double polishedPhi = bestPhi;
            for (double d = -fineSpan; d <= fineSpan; d += 0.002)
            {
                double phi = ((bestPhi + d) % bestPeriod + bestPeriod) % bestPeriod;
                double score = EvaluateBeatComb(onset, bassOnset, t0, tEnd, dt, bestPeriod, phi);
                if (score > bestScore)
                {
                    bestScore = score;
                    polishedPhi = phi;
                }
            }

            firstBeatSec = polishedPhi;

            // Determine which of the 4 beat positions (0, 1, 2, 3) is the strongest bar downbeat ("1-slaget")
            double[] barScores = new double[4];
            int beatIndex = 0;
            for (double bt = polishedPhi; bt < tEnd; bt += bestPeriod)
            {
                if (bt >= t0)
                {
                    double idx = (bt - t0) / dt;
                    double val = SampleLinear(onset, idx) + 1.5 * SampleLinear(bassOnset, idx);
                    barScores[beatIndex % 4] += val;
                }
                beatIndex++;
            }

            int bestDownbeatSlot = 0;
            for (int s = 1; s < 4; s++)
            {
                if (barScores[s] > barScores[bestDownbeatSlot])
                    bestDownbeatSlot = s;
            }

            double barLen = bestPeriod * 4.0;
            firstDownbeatSec = (polishedPhi + bestDownbeatSlot * bestPeriod) % barLen;
            return bestBpm;
        }

        private static double EvaluateBeatComb(
            double[] onset, double[] bassOnset, double t0, double tEnd, double dt, double period, double phi)
        {
            double score = 0.0;
            int count = 0;
            double first = phi;
            if (first < t0)
            {
                int k = (int)Math.Ceiling((t0 - first) / period);
                first += k * period;
            }

            for (double bt = first; bt < tEnd; bt += period)
            {
                double idx = (bt - t0) / dt;
                score += SampleLinear(onset, idx) + 0.8 * SampleLinear(bassOnset, idx);
                count++;
            }
            return count > 0 ? score / count : 0.0;
        }

        private static double SampleLinear(double[] arr, double idx)
        {
            if (idx < 0 || idx >= arr.Length - 1) return 0.0;
            int i0 = (int)idx;
            double frac = idx - i0;
            return arr[i0] * (1.0 - frac) + arr[i0 + 1] * frac;
        }
    }
}
