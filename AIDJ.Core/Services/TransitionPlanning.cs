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
        public string Style { get; set; } = "Blend";
        public bool UseEchoOutA { get; set; }
        public bool UseVocalStemMuteA { get; set; }
        public double VocalMuteOffsetSeconds { get; set; }
        public List<TransitionPoint> Points { get; set; } = new();
    }

    public class TransitionPoint
    {
        public double TimeSeconds { get; set; }
        public float VolumeA { get; set; }
        public float VolumeB { get; set; }
        public float FilterCutoffA { get; set; }
        public float FilterCutoffB { get; set; }
        public float LowGainDbA { get; set; }
        public float MidGainDbA { get; set; }
        public float LowGainDbB { get; set; }
        public float MidGainDbB { get; set; }
        public float VocalVolA { get; set; } = 1.0f;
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
            bool isHarmonic = current.Key != null && next.Key != null &&
                              TrackAnalysisService.IsHarmonicNeighbor(current.Key, next.Key);
            bool harmonicMerge = isHarmonic && effectiveBpmDiff <= 10.0f;

            // 1. Phrase-quantized base transition duration (in whole bars of B)
            double barLenB = next.Bpm > 30 ? (60.0 / next.Bpm) * 4.0 : 2.0;
            // True 8-bar (~15-16s) runway for tight harmonic blends (e.g. house/Afro-house); 4 bars for standard mixes
            int mixBars = (harmonicMerge && effectiveBpmDiff <= 6.0f) ? 8 : (harmonicMerge ? 6 : 4);
            double duration = Math.Clamp(mixBars * barLenB, 4.5, 16.5);

            // 2. Choose structural Exit Anchor on Track A and refine it against lyric boundaries
            var chosenExit = ChooseStructuralExit(current);
            double exitAnchorA = RefineExitAnchorA(chosenExit.Time, current.Lyrics);
            string exitReasonA = chosenExit.Reason;

            // 3. Choose structural Entry Anchor on Track B, avoiding vocal-on-vocal clashes and mid-verse starts
            var dropCandidateB = next.EntryCandidates?.FirstOrDefault() ??
                                 new MixCandidatePoint { Time = next.MixInPoint, Reason = "MixInPoint", Score = 0.8f };
            double dropAnchorB = dropCandidateB.Time;
            double firstLyricB = GetFirstLyricStart(next.Lyrics);

            double startOffsetB;
            string entryReasonB;
            string style = harmonicMerge ? "HarmonicBlend" : "StandardBlend";
            bool useEchoOutA = false; // Clean 3-band DJ EQ swap instead of echo-out

            // Case A: Track B starts with vocals almost immediately (< 3.0s, e.g., Doja @0.0s, What's My Name @1.4s).
            // Never jump into the middle of Track B's opening verse/hook — do a crisp DJ beat-synced drop from 0.0s!
            if (firstLyricB >= 0 && firstLyricB < 3.0)
            {
                style = "VocalImmediateCut";
                duration = Math.Clamp(firstLyricB > 0.8 ? firstLyricB + 0.3 : barLenB * 0.5, 0.8, 1.8);
                startOffsetB = 0.0;
                dropAnchorB = 0.0;
                entryReasonB = $"Clean drop-in @0.0s (avoids mid-vocal start; first vocal @{firstLyricB:F1}s)";
                LastPatternBeats = 4;
            }
            else if (dropAnchorB >= 3.5)
            {
                // Check if aligning to dropAnchorB would overlap Track B's intro vocals with Track A
                double candidateStartB = Math.Max(0.0, dropAnchorB - duration);
                double bVocalSecsInIntro = ComputeActiveVocalSeconds(next.Lyrics, candidateStartB, dropAnchorB);

                // If Track B has heavy intro vocals (> 2.2s) BEFORE dropAnchorB, but has a clean vocal-free intro
                // before firstLyricB (e.g. Mwaki 0..8.1s, French Montana 0..15.0s):
                if (bVocalSecsInIntro > 2.2 && firstLyricB >= 3.5)
                {
                    if (harmonicMerge && effectiveBpmDiff <= 6.0f && firstLyricB >= 6.5)
                    {
                        // Pro 8-bar DJ HarmonicBlend:
                        // First half (0..firstLyricB): Track A finishes its full chorus over Track B's vocal-free intro.
                        // Midpoint (firstLyricB): Vocal-Stem Mute on A + 3-Band EQ Bass-Swap!
                        // Second half: Track B's groove & vocals own the mix while Track A's instrumental feathers out!
                        duration = Math.Clamp(barLenB * 8.0, firstLyricB + 4.0, 16.5);
                        startOffsetB = 0.0;
                        dropAnchorB = firstLyricB;
                        entryReasonB = $"8-bar HarmonicBlend (vocal-free intro 0..{firstLyricB:F1}s -> bass-swap @vocals)";
                        style = "HarmonicBlend";
                        LastPatternBeats = 32;
                    }
                    else
                    {
                        dropAnchorB = firstLyricB;
                        if (duration > dropAnchorB)
                            duration = Math.Max(3.5, dropAnchorB);

                        // Cap overlap to 4 bars so dense mids/vocals don't linger too long
                        duration = Math.Min(duration, Math.Clamp(barLenB * 4.0, 4.0, 9.0));
                        startOffsetB = Math.Max(0.0, dropAnchorB - duration);
                        entryReasonB = $"Vocal-free intro -> first vocal @{dropAnchorB:F1}s";
                        style = harmonicMerge ? "HarmonicBlend" : "VocalSafeBlend";
                        LastPatternBeats = (int)Math.Round(duration / (barLenB / 4.0));
                    }
                }
                else
                {
                    if (duration > dropAnchorB)
                        duration = Math.Max(3.5, dropAnchorB);

                    // If BPM gap is large (> 15 BPM) or non-harmonic with competing grooves, tighten to 2-4 bars
                    if (effectiveBpmDiff > 15.0f && !harmonicMerge)
                        duration = Math.Min(duration, Math.Clamp(barLenB * 3.0, 4.0, 6.5));

                    startOffsetB = Math.Max(0.0, dropAnchorB - duration);
                    entryReasonB = $"Intro lead-in -> {dropCandidateB.Reason} @{dropAnchorB:F1}s";
                    LastPatternBeats = mixBars * 4;
                }
            }
            else
            {
                // Track B has a short/beatless intro (e.g. Flashing Lights @2.8s)
                if (firstLyricB >= 8.0)
                {
                    // Start cleanly at 0.0s (or first audible frame) inside the long vocal-free intro!
                    duration = Math.Clamp(barLenB * 2.5, 4.0, 6.0);
                    startOffsetB = 0.0;
                    dropAnchorB = duration;
                    entryReasonB = $"Clean vocal-free intro @0.0s (vocals @{firstLyricB:F1}s)";
                    LastPatternBeats = 8;
                }
                else
                {
                    double desiredDelta = ctx.TargetEnergy - ctx.CurrentEnergy;
                    startOffsetB = FindBestSpectralEntry(current, next, exitAnchorA, duration, desiredDelta, out int beatsUsed);
                    dropAnchorB = startOffsetB;
                    entryReasonB = $"Groove-matched entry @{startOffsetB:F1}s";
                    LastPatternBeats = beatsUsed;
                }
            }

            // 4. Detect beatless / sparse intro on Track B (e.g. guitar or strings with low bass)
            bool beatlessIntroB = IsBeatlessWindow(next, startOffsetB, startOffsetB + duration);
            if (beatlessIntroB && style != "VocalImmediateCut")
            {
                style = "BeatlessDrop";
            }

            // 5. Compute StartOffsetA and Phase-Lock BOTH StartOffsetA and StartOffsetB onto their exact Beat-Grids!
            double rawStartOffsetA = style == "VocalImmediateCut"
                ? Math.Max(0.0, exitAnchorA - 0.15)
                : Math.Max(0.0, exitAnchorA - duration);

            double startOffsetA = SnapToBeatGrid(rawStartOffsetA, current.FirstBeatSeconds, current.FirstDownbeatSeconds, current.Bpm, preferDownbeat: true);
            if (style != "VocalImmediateCut" && startOffsetB > 0.5)
            {
                startOffsetB = SnapToBeatGrid(startOffsetB, next.FirstBeatSeconds, next.FirstDownbeatSeconds, next.Bpm, preferDownbeat: true);
            }
            // Keep duration an exact multiple of Track A's beats/bars when beatmatching so the bass-swap lands on a downbeat!
            if (style != "VocalImmediateCut" && current.Bpm > 30)
            {
                double barLenA = (60.0 / current.Bpm) * 4.0;
                int bars = Math.Max(2, (int)Math.Round(duration / barLenA));
                // Prefer even bar counts (2, 4, 6, 8) for natural 4/4 phrasing
                if (bars > 2 && bars % 2 == 1) bars++;
                duration = Math.Clamp(bars * barLenA, 3.2, 16.5);
                exitAnchorA = startOffsetA + duration;
            }

            // Check remaining vocal clash & compute phrase-safe Vocal Stem Mute point on Track A
            double vocalOverlap = ComputeVocalClashSeconds(current.Lyrics, startOffsetA, startOffsetA + duration, next.Lyrics, startOffsetB, startOffsetB + duration);
            bool tightVocalHandoff = vocalOverlap > 1.5 && style != "VocalImmediateCut";

            double aVocalSecs = ComputeActiveVocalSeconds(current.Lyrics, startOffsetA, startOffsetA + duration);
            bool useVocalStemMuteA = style != "VocalImmediateCut" && aVocalSecs > 0.5;
            double vocalMuteAtT = ComputeVocalMuteOffset(current.Lyrics, startOffsetA, next.Lyrics, startOffsetB, duration);

            // Compute tempo match ratio (keep B phase-locked to A during the blend when within ±12%!)
            float lockedTempoB = 100f;
            bool isBeatmatched = false;
            if (!beatlessIntroB && style != "VocalImmediateCut" && current.Bpm > 30 && next.Bpm > 30)
            {
                float r1 = current.Bpm / next.Bpm;
                float rHalf = (current.Bpm * 2f) / next.Bpm;
                float rDouble = (current.Bpm * 0.5f) / next.Bpm;

                float bpmRatio = r1;
                if (Math.Abs(rHalf - 1f) < Math.Abs(bpmRatio - 1f)) bpmRatio = rHalf;
                if (Math.Abs(rDouble - 1f) < Math.Abs(bpmRatio - 1f)) bpmRatio = rDouble;

                if (bpmRatio >= 0.88f && bpmRatio <= 1.12f)
                {
                    lockedTempoB = Math.Clamp(bpmRatio, 0.90f, 1.10f) * 100f;
                    isBeatmatched = true;
                }
            }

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
                EntryReasonB = entryReasonB,
                Style = style,
                UseEchoOutA = useEchoOutA,
                UseVocalStemMuteA = useVocalStemMuteA,
                VocalMuteOffsetSeconds = vocalMuteAtT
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

            // 6. Build 3-Band DJ EQ Swap + Equal-Power Volume + Phase-Locked Tempo curves
            int steps = Math.Max(12, (int)(duration * 20));
            for (int i = 0; i <= steps; i++)
            {
                double t = i * (duration / steps);
                double progress = duration > 0 ? t / duration : 0.0; // 0..1

                float volA;
                float volB;
                float lowA = 0f;
                float midA = 0f;
                float lowB = 0f;
                float midB = 0f;
                float cutoffA = 30f;
                float cutoffB = 18000f;

                if (style == "VocalImmediateCut")
                {
                    // Crisp DJ drop-cut: B drops in immediately at full clarity, A fades cleanly out over 1-2 beats
                    volA = (float)Math.Cos(progress * Math.PI * 0.5);
                    volB = (float)Math.Min(1.0, 0.85 + 0.15 * (progress / 0.15));
                    lowA = -24f * (float)Math.Min(1.0, progress * 3.0);
                    midA = -10f * (float)progress;
                }
                else if (style == "BeatlessDrop")
                {
                    // Track B is a sparse/melodic intro (strings/guitar): bring B up early so it's audible before A exits
                    volA = (float)Math.Cos(progress * Math.PI * 0.5);
                    volB = (float)Math.Min(1.0, 0.35 + 0.65 * Math.Sin(progress * Math.PI * 0.5));
                    lowA = progress < 0.35 ? 0f : -22f * (float)((progress - 0.35) / 0.65);
                    midA = progress < 0.50 ? 0f : -6f * (float)((progress - 0.50) / 0.50);
                }
                else
                {
                    // True Club DJ 3-Band EQ Bass-Swap Blend!
                    // 0%..45%: A owns the bass (0dB), B enters with bass killed (-24dB) and subtle mid carve (-4dB)
                    // 45%..55%: Crisp BASS SWAP on the midpoint downbeat! (A bass -> -24dB, B bass -> 0dB)
                    // 55%..100%: B owns the groove at 100%, A's mids & volume glide cleanly out!
                    if (progress < 0.45)
                    {
                        double p = progress / 0.45;
                        volA = 1.0f;
                        volB = (float)(0.25 + 0.65 * p);
                        lowA = 0f;
                        midA = 0f;
                        lowB = -24f;
                        midB = (float)(-5.0 + 3.0 * p);
                    }
                    else if (progress < 0.55)
                    {
                        double p = (progress - 0.45) / 0.10;
                        volA = (float)(1.0 - 0.10 * p);
                        volB = (float)(0.90 + 0.10 * p);
                        lowA = (float)(-24.0 * p);
                        lowB = (float)(-24.0 * (1.0 - p));
                        midA = (float)(-3.0 * p);
                        midB = (float)(-2.0 * (1.0 - p));
                    }
                    else
                    {
                        double p = (progress - 0.55) / 0.45;
                        volA = (float)(0.90 * Math.Cos(p * Math.PI * 0.5));
                        volB = 1.0f;
                        lowA = -24f;
                        lowB = 0f;
                        midA = (float)(-3.0 - 7.0 * p);
                        midB = 0f;
                    }

                    if (tightVocalHandoff && progress >= 0.55)
                    {
                        // Extra mid carve on A if both tracks have active vocals
                        midA -= 4f;
                    }
                }

                // Keep B 100% phase-locked to A's BPM for the ENTIRE transition overlap (0..100%)!
                // Never drift off-grid while Track A is still audible — TransitionRenderer & TransitionService
                // smoothly glide B back to 100% native BPM during lead-out AFTER Track A is 100% muted!
                float tempoB = isBeatmatched ? lockedTempoB : 100f;

                // Smooth phrase-safe Vocal Stem mute curve on Track A (0.45s fade right after last clean vocal line!)
                float vocalVolA = 1.0f;
                if (useVocalStemMuteA)
                {
                    const double muteFade = 0.45;
                    if (t >= vocalMuteAtT + muteFade)
                        vocalVolA = 0.0f;
                    else if (t > vocalMuteAtT)
                        vocalVolA = (float)Math.Cos(((t - vocalMuteAtT) / muteFade) * Math.PI * 0.5);
                }

                spec.Points.Add(new TransitionPoint
                {
                    TimeSeconds = t,
                    VolumeA = volA,
                    VolumeB = volB,
                    FilterCutoffA = cutoffA,
                    FilterCutoffB = cutoffB,
                    LowGainDbA = lowA,
                    MidGainDbA = midA,
                    LowGainDbB = lowB,
                    MidGainDbB = midB,
                    VocalVolA = vocalVolA,
                    TempoPercentB = tempoB
                });
            }

            return spec;
        }

        /// <summary>
        /// Finds the cleanest phrase boundary inside [0..duration] to mute Track A's vocal stem so
        /// Track A finishes its lyric line cleanly BEFORE Track B's vocals enter (or before the 65% mark),
        /// letting Track A's instrumental beat continue cleanly through the 3-band EQ bass-swap!
        /// </summary>
        private static double ComputeVocalMuteOffset(
            List<LyricLine> lyricsA, double startOffsetA,
            List<LyricLine> lyricsB, double startOffsetB,
            double duration)
        {
            if (lyricsA == null || lyricsA.Count == 0 || duration <= 0)
                return duration * 0.5;

            // Latest moment Track A's vocals should be muted: either 0.25s before Track B's first vocal in the overlap,
            // or at 65% of the transition (whichever comes first).
            double deadlineT = duration * 0.65;
            if (lyricsB != null && lyricsB.Count > 0)
            {
                var firstB = lyricsB
                    .Where(l => l.End > startOffsetB && l.Start < startOffsetB + duration)
                    .OrderBy(l => l.Start)
                    .FirstOrDefault();
                if (firstB != null)
                {
                    double relB = Math.Max(0.0, firstB.Start - startOffsetB);
                    deadlineT = Math.Min(deadlineT, Math.Max(0.0, relB - 0.25));
                }
            }

            // Prefer muting right after the last Track A lyric line that finishes before deadlineT
            var finishingLine = lyricsA
                .Where(l => l.End >= startOffsetA + 0.2 && l.End <= startOffsetA + deadlineT + 0.35)
                .OrderByDescending(l => l.End)
                .FirstOrDefault();

            if (finishingLine != null)
            {
                return Math.Clamp((finishingLine.End - startOffsetA) + 0.08, 0.0, Math.Max(0.0, duration - 0.5));
            }

            // Otherwise, if Track B sings right away or Track A is mid-line, mute early so A runs purely instrumental
            return Math.Clamp(deadlineT * 0.5, 0.0, Math.Max(0.0, duration - 0.5));
        }

        private static double SnapToBeatGrid(double rawTime, double firstBeat, double firstDownbeat, float bpm, bool preferDownbeat)
        {
            if (bpm <= 30f || rawTime <= 0.0)
                return Math.Max(0.0, rawTime);

            double beatLen = 60.0 / bpm;
            double gridStep = preferDownbeat ? beatLen * 4.0 : beatLen;
            double origin = preferDownbeat ? firstDownbeat : firstBeat;

            double n = Math.Round((rawTime - origin) / gridStep);
            double snapped = origin + n * gridStep;

            // If snapping to a 4-beat bar moves too far (> 1.5s), snap to nearest single beat instead
            if (preferDownbeat && Math.Abs(snapped - rawTime) > Math.Min(1.5, beatLen * 1.5))
            {
                double nb = Math.Round((rawTime - firstBeat) / beatLen);
                snapped = firstBeat + nb * beatLen;
            }

            return Math.Max(0.0, Math.Round(snapped, 4));
        }

        /// <summary>
        /// Refines Track A's exit anchor so we never chop a vocal line mid-word or start a new vocal sentence
        /// right at the tail of the transition (e.g. Rihanna's "Baby, you got me" 1s before exit).
        /// </summary>
        private static double RefineExitAnchorA(double rawExit, List<LyricLine> lyrics)
        {
            if (lyrics == null || lyrics.Count == 0)
                return rawExit;

            // 1. If a brand-new lyric line starts within the last 1.8s before rawExit, pull exit back BEFORE it starts
            var trailingStart = lyrics.FirstOrDefault(l => l.Start >= rawExit - 1.8 && l.Start < rawExit - 0.1);
            if (trailingStart != null)
            {
                return Math.Max(0.0, trailingStart.Start - 0.15);
            }

            // 2. If a lyric line is still actively finishing across rawExit, let it finish cleanly (+0.35s breath)
            var activeLine = lyrics.FirstOrDefault(l => l.Start < rawExit - 0.3 && l.End > rawExit - 0.15 && l.End <= rawExit + 1.5);
            if (activeLine != null)
            {
                return activeLine.End + 0.35;
            }

            return rawExit;
        }

        private static double GetFirstLyricStart(List<LyricLine> lyrics)
        {
            if (lyrics == null || lyrics.Count == 0)
                return -1.0;
            return lyrics.OrderBy(l => l.Start).First().Start;
        }

        private static double ComputeActiveVocalSeconds(List<LyricLine> lyrics, double start, double end)
        {
            if (lyrics == null || lyrics.Count == 0 || end <= start)
                return 0.0;

            double total = 0.0;
            double step = 0.2;
            for (double t = start; t < end; t += step)
            {
                if (lyrics.Any(l => t >= l.Start && t <= l.End))
                    total += step;
            }
            return total;
        }

        /// <summary>
        /// Detects whether a window of a track is beatless/sparse (e.g. ambient strings or solo guitar intro)
        /// by comparing its average bass energy against the track's overall median/mean bass energy.
        /// </summary>
        private static bool IsBeatlessWindow(TrackData track, double start, double end)
        {
            var map = track?.SpectralMap;
            if (map == null || map.Count == 0 || end <= start)
                return false;

            float overallBass = map.Average(f => f[0]);
            if (overallBass <= 1e-5f)
                return false;

            var windowFrames = map.Where(f => f[3] >= start && f[3] <= end).ToList();
            if (windowFrames.Count == 0)
                return false;

            float windowBass = windowFrames.Average(f => f[0]);
            return windowBass < overallBass * 0.42f;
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
