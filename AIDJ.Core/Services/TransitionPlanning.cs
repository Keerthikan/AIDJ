using System;
using System.Collections.Generic;
using System.Linq;

namespace AIDJ.Core.Services
{
    public class TransitionSpec
    {
        public double DurationSeconds { get; set; }
        public double StartOffsetA { get; set; }
        public double ExitAnchorA { get; set; }
        public string ExitReasonA { get; set; }
        public double StartOffsetB { get; set; }
        public double DropAnchorB { get; set; }
        public string EntryReasonB { get; set; }
        public List<TransitionPoint> Points { get; set; } = new();
    }

    public class TransitionPoint
    {
        public double TimeSeconds { get; set; }
        public float VolumeA { get; set; }
        public float VolumeB { get; set; }
        public float FilterCutoffA { get; set; }
        public float FilterCutoffB { get; set; }
        public float TempoPercentB { get; set; }
    }

    public class TransitionContext
    {
        public TrackData Current { get; set; }
        public TrackData Next { get; set; }

        public float CurrentEnergy { get; set; }
        public float TargetEnergy { get; set; }

        public float Intensity { get; set; }
        public double PreferredDurationSeconds { get; set; }
    }

    public interface ITransitionPlanner
    {
        TransitionSpec Plan(TransitionContext context);
    }

    public class HeuristicTransitionPlanner : ITransitionPlanner
    {
        public static int LastPatternBeats { get; private set; } = 0;

        public class DebugInfo
        {
            public double BaseFadeSeconds { get; set; }
            public double PreferredSeconds { get; set; }
            public double FinalDurationSeconds { get; set; }
            public bool HarmonicMerge { get; set; }
            public double StartOffsetA { get; set; }
            public double ExitAnchorA { get; set; }
            public string ExitReasonA { get; set; }
            public double StartOffsetB { get; set; }
            public double DropAnchorB { get; set; }
            public double EntryPosB { get; set; }
            public double WindowSeconds { get; set; }
            public double DesiredEnergyDelta { get; set; }
        }

        public static DebugInfo LastDebug { get; private set; }

        public TransitionSpec Plan(TransitionContext ctx)
        {
            var current = ctx.Current;
            var next = ctx.Next;

            float effectiveBpmDiff = TrackAnalysisService.CalculateEffectiveBpmDiff(current.Bpm, next.Bpm);
            bool harmonicMerge = current.Key != null && next.Key != null &&
                                 TrackAnalysisService.IsHarmonicNeighbor(current.Key, next.Key) &&
                                 effectiveBpmDiff <= 10.0f;

            // 1. Phrase-quantized transition duration (in whole bars of B so B's drop hits cleanly on the 1-beat!)
            double barLenB = next.Bpm > 30 ? (60.0 / next.Bpm) * 4.0 : 2.0;
            int mixBars = harmonicMerge ? 8 : 4; // 8 bars (~13-16s) for harmonic blends, 4 bars (~6.5-8.5s) for surgical/rap transitions
            double duration = Math.Clamp(mixBars * barLenB, 5.0, 16.0);

            // 2. Choose structural Exit Anchor on Track A (e.g. End of Chorus 3 before Outro, NEVER waiting for dead tail!)
            var chosenExit = ChooseStructuralExit(current);
            double exitAnchorA = chosenExit.Time;
            string exitReasonA = chosenExit.Reason;

            // 3. Choose structural Drop Anchor on Track B (e.g. start of Chorus 1 / Drop 1)
            var dropCandidateB = next.EntryCandidates?.FirstOrDefault() ??
                                 new MixCandidatePoint { Time = next.MixInPoint, Reason = "MixInPoint", Score = 0.8f };
            double dropAnchorB = dropCandidateB.Time;

            // Align B's drop with A's structural exit!
            // If B's intro before drop is shorter than duration, shrink duration to match available intro so we don't start < 0s
            double startOffsetB;
            string entryReasonB;

            if (dropAnchorB >= 3.5)
            {
                if (duration > dropAnchorB)
                    duration = Math.Max(3.5, dropAnchorB);

                startOffsetB = Math.Max(0.0, dropAnchorB - duration);
                entryReasonB = $"Intro lead-in -> {dropCandidateB.Reason} @{dropAnchorB:F1}s";
                LastPatternBeats = mixBars * 4;
            }
            else
            {
                // Track B drops immediately at 0s -> find best bar-aligned intro entry via spectral groove match
                double desiredDelta = ctx.TargetEnergy - ctx.CurrentEnergy;
                startOffsetB = FindBestSpectralEntry(current, next, exitAnchorA, duration, desiredDelta, out int beatsUsed);
                dropAnchorB = startOffsetB;
                entryReasonB = $"Groove-matched entry @{startOffsetB:F1}s";
                LastPatternBeats = beatsUsed;
            }

            // 4. Compute StartOffsetA so the transition FINISHES right at exitAnchorA (or avoids vocal-on-vocal clash!)
            double startOffsetA = Math.Max(0.0, exitAnchorA - duration);

            // Vocal-clash protection: check if B already has vocals during the overlap while A ALSO has dense vocals.
            // If both tracks sing/rap simultaneously for >2.5s, tighten the vocal handoff!
            double vocalOverlap = ComputeVocalClashSeconds(current.Lyrics, startOffsetA, exitAnchorA, next.Lyrics, startOffsetB, startOffsetB + duration);
            bool tightVocalHandoff = vocalOverlap > 2.0 && !harmonicMerge;

            double entryPos = next.Duration.TotalSeconds > 0
                ? startOffsetB / next.Duration.TotalSeconds
                : 0.0;

            var spec = new TransitionSpec
            {
                DurationSeconds = duration,
                StartOffsetA = startOffsetA,
                ExitAnchorA = exitAnchorA,
                ExitReasonA = exitReasonA,
                StartOffsetB = startOffsetB,
                DropAnchorB = dropAnchorB,
                EntryReasonB = entryReasonB
            };

            LastDebug = new DebugInfo
            {
                BaseFadeSeconds = duration,
                PreferredSeconds = ctx.PreferredDurationSeconds,
                FinalDurationSeconds = duration,
                HarmonicMerge = harmonicMerge,
                StartOffsetA = startOffsetA,
                ExitAnchorA = exitAnchorA,
                ExitReasonA = exitReasonA,
                StartOffsetB = startOffsetB,
                DropAnchorB = dropAnchorB,
                EntryPosB = entryPos,
                WindowSeconds = duration,
                DesiredEnergyDelta = ctx.TargetEnergy - ctx.CurrentEnergy
            };

            // 5. Build Equal-Power Volume, Filter & Tempo curves
            // Equal-power (cos/sin) keeps total perceived loudness constant at 100% throughout the transition (never "dips under")!
            int steps = Math.Max(8, (int)(duration * 15));
            for (int i = 0; i <= steps; i++)
            {
                double t = i * (duration / steps);
                double progress = duration > 0 ? t / duration : 0.0; // 0..1

                float volA;
                float volB;

                if (harmonicMerge)
                {
                    // Smooth equal-power harmonic blend
                    volA = (float)Math.Cos(progress * Math.PI * 0.5);
                    volB = (float)Math.Sin(progress * Math.PI * 0.5);
                }
                else if (tightVocalHandoff)
                {
                    // Keep A strong during B's instrumental pickup (0..65%), then crisp DJ slam/swap right before B's vocal/drop hits!
                    if (progress < 0.65)
                    {
                        double p1 = progress / 0.65;
                        volA = (float)(1.0 - 0.15 * p1);
                        volB = (float)(0.55 * p1);
                    }
                    else
                    {
                        double p2 = (progress - 0.65) / 0.35;
                        volA = (float)(0.85 * Math.Cos(p2 * Math.PI * 0.5));
                        volB = (float)(0.55 + 0.45 * Math.Sin(p2 * Math.PI * 0.5));
                    }
                }
                else
                {
                    // Equal-power DJ crossfade: A holds body while B sneaks in, B reaches 1.0 right at dropAnchorB / exitAnchorA!
                    volA = (float)Math.Cos(progress * Math.PI * 0.5);
                    volB = (float)Math.Sin(progress * Math.PI * 0.5);
                }

                // Bass-swap EQ filtering:
                // A keeps its bass for the first 40% of the mix so energy never drops, then sweeps HighPass up (40 -> 2400 Hz)
                float hpProgress = progress < 0.35 ? 0f : (float)((progress - 0.35) / 0.65);
                float cutoffA = 35f + hpProgress * 2400f;

                // B starts warm/clear (2200 Hz, NOT muffled 600 Hz!) and opens completely to 18 kHz right before the drop!
                float cutoffB = 2200f + (float)(Math.Min(1.0, progress * 1.2) * 15800f);

                // Gentle, bounded tempo glide (±8% max)
                float bpmRatio = 1f;
                if (current.Bpm > 0 && next.Bpm > 0)
                {
                    float r1 = current.Bpm / next.Bpm;
                    float rHalf = (current.Bpm * 2f) / next.Bpm;
                    float rDouble = (current.Bpm * 0.5f) / next.Bpm;

                    bpmRatio = r1;
                    if (Math.Abs(rHalf - 1f) < Math.Abs(bpmRatio - 1f)) bpmRatio = rHalf;
                    if (Math.Abs(rDouble - 1f) < Math.Abs(bpmRatio - 1f)) bpmRatio = rDouble;

                    bpmRatio = Math.Clamp(bpmRatio, 0.92f, 1.08f);
                }

                float startTempoB = bpmRatio * 100f;
                float tempoB = startTempoB + (float)(progress * (100f - startTempoB));

                spec.Points.Add(new TransitionPoint
                {
                    TimeSeconds = t,
                    VolumeA = volA,
                    VolumeB = volB,
                    FilterCutoffA = cutoffA,
                    FilterCutoffB = cutoffB,
                    TempoPercentB = tempoB
                });
            }

            return spec;
        }

        private static MixCandidatePoint ChooseStructuralExit(TrackData current)
        {
            if (current.ExitCandidates != null && current.ExitCandidates.Count > 0)
            {
                return current.ExitCandidates
                    .OrderByDescending(c => c.Score)
                    .First();
            }

            return new MixCandidatePoint
            {
                Time = current.MixOutPoint,
                Reason = "Beat-aware MixOut",
                Score = 0.5f
            };
        }

        private static double ComputeVocalClashSeconds(
            List<LyricLine> lyricsA, double a0, double a1,
            List<LyricLine> lyricsB, double b0, double b1)
        {
            if (lyricsA == null || lyricsB == null || lyricsA.Count == 0 || lyricsB.Count == 0)
                return 0.0;

            double duration = Math.Min(a1 - a0, b1 - b0);
            if (duration <= 0) return 0.0;

            double clash = 0.0;
            double step = 0.2;
            for (double dt = 0; dt < duration; dt += step)
            {
                double ta = a0 + dt;
                double tb = b0 + dt;
                bool vocA = lyricsA.Any(l => ta >= l.Start && ta <= l.End);
                bool vocB = lyricsB.Any(l => tb >= l.Start && tb <= l.End);
                if (vocA && vocB)
                    clash += step;
            }
            return clash;
        }

        private static double FindBestSpectralEntry(
            TrackData current, TrackData next, double aEnd, double windowSeconds, double desiredEnergyDelta, out int beatsUsed)
        {
            beatsUsed = 0;
            var mapA = current.SpectralMap;
            var mapB = next.SpectralMap;
            if (mapA == null || mapB == null || mapA.Count == 0 || mapB.Count == 0)
                return next.MixInPoint;

            double aStart = Math.Max(0, aEnd - windowSeconds);
            var aFrames = mapA.Where(f => f[3] >= aStart && f[3] <= aEnd).ToList();
            if (aFrames.Count == 0) return next.MixInPoint;

            float[] aSpec = { aFrames.Average(f => f[0]), aFrames.Average(f => f[1]), aFrames.Average(f => f[2]) };
            double beatLenB = next.Bpm > 0 ? 60.0 / next.Bpm : 0.5;
            double step = beatLenB * 4.0;
            double maxStart = Math.Min(next.Duration.TotalSeconds * 0.20, next.Duration.TotalSeconds - windowSeconds - 5.0);
            if (maxStart <= 0) return 0.0;

            double bestT = 0.0;
            double bestScore = double.NegativeInfinity;
            beatsUsed = 16;

            for (double t = 0; t <= maxStart; t += step)
            {
                var bFrames = mapB.Where(f => f[3] >= t && f[3] <= t + windowSeconds).ToList();
                if (bFrames.Count == 0) continue;

                float b0 = bFrames.Average(f => f[0]);
                float b1 = bFrames.Average(f => f[1]);
                float b2 = bFrames.Average(f => f[2]);
                if (b0 + b1 + b2 < 0.005f) continue;

                double dist = Math.Sqrt(Math.Pow(aSpec[0] - b0, 2) + Math.Pow(aSpec[1] - b1, 2) + Math.Pow(aSpec[2] - b2, 2));
                double score = -dist;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestT = t;
                }
            }

            return bestT;
        }
    }
}
