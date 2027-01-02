using System;
using System.Collections.Generic;
using System.Linq;

namespace AIDJ.Core.Services
{
    public class CueTrigger
    {
        /// <summary>Seconds into the transition when the DJ taps the CUE button.</summary>
        public double TriggerAtSeconds { get; set; }
        /// <summary>Position inside Track B (seconds) where the CUE point is set.</summary>
        public double CueOffsetBSeconds { get; set; }
        /// <summary>How long the CUE button is held down (seconds) before releasing.</summary>
        public double HoldDurationSeconds { get; set; }
        /// <summary>Gain of the cue stab (0..1).</summary>
        public float Gain { get; set; } = 0.85f;
        /// <summary>If true, plays only Track B's isolated ONNX vocal stem (clean acapella stab without kick clash).</summary>
        public bool UseVocalStemOnly { get; set; }
    }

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
        public bool UseVocalStemGateB { get; set; }
        public double VocalUnmuteOffsetBSeconds { get; set; }
        public string WordplayPhrase { get; set; }
        /// <summary>Optional CDJ-style Instrumental Loop on Track B before releasing into full Track B playback.</summary>
        public double LoopLengthBSeconds { get; set; }
        public int LoopRepeatCountB { get; set; }
        /// <summary>Semitone pitch shift applied to Track A's isolated vocal stem (capped to ±1st to avoid chipmunking).</summary>
        public float VocalPitchShiftSemitonesA { get; set; }
        /// <summary>Semitone pitch shift applied to Track B's instrumental/vocal during MashupBlend (instruments tolerate ±3st cleanly without vocal formant chipmunking!).</summary>
        public float PitchShiftSemitonesB { get; set; }
        /// <summary>Optional relative window [Start..End] where Track A's vocal ducks out cleanly during Track B's breakdown before returning on Track B's drop.</summary>
        public double VocalDuckStartSeconds { get; set; } = -1.0;
        public double VocalDuckEndSeconds { get; set; } = -1.0;
        /// <summary>Turntable Vinyl Brake / spin-down on Track A's final 2 beats (ideal for large BPM jumps).</summary>
        public bool UseVinylBrakeA { get; set; }
        /// <summary>CDJ Loop-Halving / Beat-Roll (1 bar -> 1/2 -> 1/4 -> 1/8) buildup on Track A into Track B's drop.</summary>
        public bool UseBeatRollA { get; set; }
        /// <summary>Rhythmic 1-bar Baby Scratch (forward/reverse resampling) on Track B's Beat 1 before dropping in.</summary>
        public bool UseBabyScratchB { get; set; }
        /// <summary>Bar length in seconds used for FX quantization (Beat-Roll / Vinyl Brake / Baby Scratch).</summary>
        public double FxBarLengthSeconds { get; set; }
        public List<CueTrigger> CueTriggersB { get; set; } = new();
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
        public float VocalVolB { get; set; } = 1.0f;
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

            // Data-driven Style Selection: only consider MashupBlend when both tracks' ACTUAL local windows
            // match in energy/density (prevents pairing a quiet ballad verse with a heavy tech-house beat)
            // AND Track A has played through its main body (>= 40% duration)!
            bool hasVocalA = (current.Sections != null && current.Sections.Any(s => s.Type == TrackSectionType.Chorus && s.Start >= current.Duration.TotalSeconds * 0.35))
                             || (current.Lyrics != null && current.Lyrics.Count >= 10);
            var breakdownB = next.Sections?.FirstOrDefault(s => s.Type == TrackSectionType.Breakdown && s.Start >= 15.0 && (s.End - s.Start) >= 6.0);
            var dropAfterBreakdownB = breakdownB != null
                ? next.Sections.FirstOrDefault(s => (s.Type == TrackSectionType.Drop || s.Type == TrackSectionType.Chorus) && s.Start >= breakdownB.End - 1.5 && s.Start <= breakdownB.End + 4.0)
                : null;
            if (isHarmonic && effectiveBpmDiff <= 4.0f && hasVocalA && dropAfterBreakdownB != null)
            {
                var mashupCandidate = PlanMashupBlend(current, next);
                double localEnergyA = ComputeWindowAverageEnergy(current, mashupCandidate.StartOffsetA, mashupCandidate.ExitAnchorA);
                double localEnergyB = ComputeWindowAverageEnergy(next, dropAfterBreakdownB.Start, Math.Min(next.Duration.TotalSeconds, dropAfterBreakdownB.Start + 12.0));
                bool playedEnoughA = mashupCandidate.StartOffsetA >= current.Duration.TotalSeconds * 0.35;
                bool localEnergyMatches = localEnergyA >= 0.08 && localEnergyB >= 0.08 && Math.Abs(localEnergyA - localEnergyB) <= 0.04;
                if (playedEnoughA && localEnergyMatches)
                    return mashupCandidate;
            }

            // Automatic Genre-Bridge Selection: when two tracks are close in BPM (<= 8) but non-harmonic
            // (different keys/vibes, e.g. Pop -> Tech-House) and Track A has a vocal chorus, use SampleBridge
            // to strip Track A's instrumentation and float the vocal into Track B's filtered drum bridge!
            if (!isHarmonic && effectiveBpmDiff <= 8.0f && hasVocalA && current.Bpm >= 115f && next.Bpm >= 115f)
            {
                return PlanSampleBridge(current, next);
            }

            // 1. Phrase-quantized base transition duration (in whole bars of B)
            double barLenB = next.Bpm > 30 ? (60.0 / next.Bpm) * 4.0 : 2.0;
            // True 8-bar (~15-16s) runway for tight harmonic blends (e.g. house/Afro-house); 4 bars for standard mixes
            int mixBars = (harmonicMerge && effectiveBpmDiff <= 6.0f) ? 8 : (harmonicMerge ? 6 : 4);
            double duration = Math.Clamp(mixBars * barLenB, 4.5, 16.5);

            // 2 & 3. Non-Greedy Candidate Pair Scorer: evaluate ALL (ExitA, EntryB) combinations across
            // Track A's structural exits and Track B's structural entries (Intro, Drop, Chorus, Verse Beat 1)
            // using a unified 0-token DJ objective function (phrase quality + vocal clash + energy continuity).
            var bestPair = SelectBestCandidatePair(current, next, duration);
            double exitAnchorA = RefineExitAnchorA(bestPair.ExitA.Time, current.Lyrics);
            string exitReasonA = $"{bestPair.ExitA.Reason} [Score={bestPair.Score:F2}]";

            var dropCandidateB = bestPair.EntryB;
            double dropAnchorB = dropCandidateB.Time;
            double firstLyricB = GetFirstLyricStart(next.Lyrics);

            double startOffsetB;
            string entryReasonB;
            string style = harmonicMerge ? "HarmonicBlend" : "StandardBlend";
            bool useEchoOutA = false; // Clean 3-band DJ EQ swap instead of echo-out
            double loopLengthB = 0.0;
            int loopRepeatsB = 0;

            // Case A: Track B starts with vocals almost immediately (< 3.0s) AND has no better full-track instrumental pocket
            if (firstLyricB >= 0 && firstLyricB < 3.0 && effectiveBpmDiff > 10.0f)
            {
                style = "VocalImmediateCut";
                duration = Math.Clamp(firstLyricB > 0.8 ? firstLyricB + 0.3 : barLenB * 0.5, 0.8, 1.8);
                startOffsetB = 0.0;
                dropAnchorB = 0.0;
                entryReasonB = $"Clean drop-in @0.0s (avoids mid-vocal start; first vocal @{firstLyricB:F1}s)";
                LastPatternBeats = 4;
            }
            else if (effectiveBpmDiff <= 10.0f)
            {
                // Use the globally highest-scoring Entry B from the candidate scorer + 2-bar instrumental loop runway!
                startOffsetB = dropCandidateB.Time;
                dropAnchorB = dropCandidateB.Time;
                entryReasonB = $"{dropCandidateB.Reason} (2-bar Inst Loop x2)";

                // Loop a clean 2-bar instrumental slice of Track B 2x (= 4 bars) underneath Track A's closing bars
                // until beat, drums & energy are 100% locked — then release cleanly into full Track B!
                loopLengthB = Math.Clamp(barLenB * 2.0, 2.8, 5.5);
                loopRepeatsB = 2;
                style = harmonicMerge ? "HarmonicBlend" : "StandardBlend";
                LastPatternBeats = 32;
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

            // 4. Detect beatless / sparse intro on Track B (only when NOT using an energy-matched full-track loop pocket!)
            bool beatlessIntroB = loopRepeatsB == 0 && IsBeatlessWindow(next, startOffsetB, startOffsetB + duration);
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

            // Compute tempo match ratio (keep B phase-locked to A during the blend when within ±12%!)
            float lockedTempoB = 100f;
            float bpmRatio = 1.0f;
            bool isBeatmatched = false;
            if (!beatlessIntroB && style != "VocalImmediateCut" && current.Bpm > 30 && next.Bpm > 30)
            {
                float r1 = current.Bpm / next.Bpm;
                float rHalf = (current.Bpm * 2f) / next.Bpm;
                float rDouble = (current.Bpm * 0.5f) / next.Bpm;

                bpmRatio = r1;
                if (Math.Abs(rHalf - 1f) < Math.Abs(bpmRatio - 1f)) bpmRatio = rHalf;
                if (Math.Abs(rDouble - 1f) < Math.Abs(bpmRatio - 1f)) bpmRatio = rDouble;

                if (bpmRatio >= 0.88f && bpmRatio <= 1.12f)
                {
                    bpmRatio = Math.Clamp(bpmRatio, 0.90f, 1.10f);
                    lockedTempoB = bpmRatio * 100f;
                    isBeatmatched = true;
                }
            }

            // Keep duration aligned to Track B's 2-bar instrumental loop + 4-bar handover when looping,
            // or an exact even multiple of Track A's bars otherwise!
            double loopReleaseRelT = 0.0;
            if (loopRepeatsB > 0 && loopLengthB > 0.5)
            {
                loopReleaseRelT = (loopLengthB * loopRepeatsB) / Math.Max(0.5, bpmRatio);
                double barLenA = current.Bpm > 30 ? (60.0 / current.Bpm) * 4.0 : 2.0;
                double postLoopDur = Math.Clamp(barLenA * 4.0, 6.0, 9.0);
                duration = loopReleaseRelT + postLoopDur;
                startOffsetA = SnapToBeatGrid(Math.Max(0.0, exitAnchorA - loopReleaseRelT), current.FirstBeatSeconds, current.FirstDownbeatSeconds, current.Bpm, preferDownbeat: true);
                exitAnchorA = startOffsetA + duration;
            }
            else if (style != "VocalImmediateCut" && current.Bpm > 30)
            {
                double barLenA = (60.0 / current.Bpm) * 4.0;
                int bars = Math.Max(2, (int)Math.Round(duration / barLenA));
                if (bars > 2 && bars % 2 == 1) bars++;
                duration = Math.Clamp(bars * barLenA, 3.2, 16.5);
                exitAnchorA = startOffsetA + duration;
            }

            // === PRE-FLIGHT DJ GUARDRAIL (0-token universal self-check on every transition) ===
            // 1) Never chop Track A mid-lyric: if ExitAnchorA lands inside an active vocal line, push it cleanly past line end!
            if (current.Lyrics != null && current.Lyrics.Count > 0)
            {
                var straddlingLineA = current.Lyrics.FirstOrDefault(l =>
                    l.Start < exitAnchorA - 0.15 && l.End > exitAnchorA + 0.15 && (l.End - l.Start) <= 8.0);
                if (straddlingLineA != null && straddlingLineA.End + 0.20 < current.Duration.TotalSeconds - 1.0)
                {
                    double shift = (straddlingLineA.End + 0.15) - exitAnchorA;
                    exitAnchorA += shift;
                    startOffsetA = Math.Max(0.0, startOffsetA + shift);
                    exitReasonA += " [Guardrail: finished vocal line]";
                }
            }

            // 2) Check remaining vocal clash: if both tracks' vocals overlap > 0.5s, auto-insert a 4-bar instrumental loop runway on B!
            double vocalOverlap = ComputeVocalClashSeconds(current.Lyrics, startOffsetA, startOffsetA + duration, next.Lyrics, startOffsetB, startOffsetB + duration);
            if (vocalOverlap > 0.5 && loopRepeatsB == 0 && style != "VocalImmediateCut" && next.Bpm > 30)
            {
                loopLengthB = barLenB * 2.0;
                loopRepeatsB = 2; // 4-bar click-free instrumental runway before Track B's vocal enters
                loopReleaseRelT = (loopLengthB * loopRepeatsB) / Math.Max(0.5, bpmRatio);
                double barLenA = current.Bpm > 30 ? (60.0 / current.Bpm) * 4.0 : 2.0;
                double postLoopDur = Math.Clamp(barLenA * 2.0, 3.0, 5.0);
                duration = loopReleaseRelT + postLoopDur;
                startOffsetA = Math.Max(0.0, exitAnchorA - loopReleaseRelT);
                exitAnchorA = startOffsetA + duration;
                entryReasonB += " [Guardrail: 4-bar inst runway]";
            }

            // 3) Large BPM-gap protection: never chipmunk-stretch across > 12 BPM gaps; use clean EchoOut instead!
            if (effectiveBpmDiff > 12.0f && !isBeatmatched)
            {
                lockedTempoB = 100f;
                useEchoOutA = true;
            }

            bool tightVocalHandoff = vocalOverlap > 1.5 && style != "VocalImmediateCut";

            double aVocalSecs = ComputeActiveVocalSeconds(current.Lyrics, startOffsetA, startOffsetA + duration);
            bool useVocalStemMuteA = style != "VocalImmediateCut" && (aVocalSecs > 0.5 || loopRepeatsB > 0);
            double barLenAForMute = current.Bpm > 30 ? (60.0 / current.Bpm) * 4.0 : 2.0;
            double vocalMuteAtT = ChooseDataDrivenVocalHandoff(
                current, next, startOffsetA, startOffsetB,
                loopRepeatsB > 0 ? loopReleaseRelT : duration,
                barLenAForMute, bpmRatio);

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
                VocalMuteOffsetSeconds = vocalMuteAtT,
                UseVocalStemGateB = loopRepeatsB > 0,
                VocalUnmuteOffsetBSeconds = loopReleaseRelT,
                LoopLengthBSeconds = loopLengthB,
                LoopRepeatCountB = loopRepeatsB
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

                // Track B vocal stays 100% muted during the 2-bar instrumental loop, then opens cleanly on loop release!
                float vocalVolB = 1.0f;
                if (loopRepeatsB > 0)
                {
                    if (t < loopReleaseRelT) vocalVolB = 0.0f;
                    else if (t < loopReleaseRelT + 0.15) vocalVolB = (float)((t - loopReleaseRelT) / 0.15);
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
                    VocalVolB = vocalVolB,
                    TempoPercentB = tempoB
                });
            }

            return spec;
        }

        /// <summary>
        /// Scans structural sections & downbeats across the iconic early part of Track B (0%..42%, max 75s)
        /// so we never jump awkwardly into a late bridge/breakdown @2:30 (like One Kiss @151s!),
        /// while still freely skipping dead-air intros/skits to cue straight onto Drop 1, Chorus 1, or Verse 1.
        /// </summary>
        private static MixCandidatePoint FindBestFullTrackEntryB(TrackData current, TrackData next, double exitAnchorA, double windowSec)
        {
            double durB = next.Duration.TotalSeconds;
            double maxEntryB = Math.Min(Math.Max(15.0, durB * 0.42), 75.0);
            double barLenB = next.Bpm > 30 ? (60.0 / next.Bpm) * 4.0 : 2.0;

            // Measure Track A's outgoing bass & total energy over the 8s leading into exitAnchorA
            var aFrames = current.SpectralMap?
                .Where(f => f[3] >= Math.Max(0.0, exitAnchorA - 8.0) && f[3] <= exitAnchorA)
                .ToList();
            float targetBassA = (aFrames != null && aFrames.Count > 0) ? aFrames.Average(f => f[0]) : current.Energy * 0.4f;
            float targetEnergyA = (aFrames != null && aFrames.Count > 0) ? aFrames.Average(f => f[0] + f[1] + f[2]) : current.Energy;

            // Gather candidate cue points across the ENTIRE first 72% of Track B:
            // all section starts (Drop, Chorus, Verse, Bridge) + EntryCandidates + every 8-bar downbeat!
            var candidates = new List<(double Time, string Label, float StructuralBonus)>();
            if (next.Sections != null)
            {
                foreach (var s in next.Sections)
                {
                    if (s.Start > maxEntryB || s.End - s.Start < barLenB * 2.0) continue;
                    float bonus = s.Type switch
                    {
                        TrackSectionType.Drop => 0.35f,
                        TrackSectionType.Chorus => 0.30f,
                        TrackSectionType.Verse => 0.22f,
                        TrackSectionType.Intro => 0.10f,
                        _ => 0.05f
                    };
                    candidates.Add((s.Start, s.Label, bonus));
                }
            }
            if (next.EntryCandidates != null)
            {
                foreach (var ec in next.EntryCandidates)
                {
                    if (ec.Time <= maxEntryB)
                        candidates.Add((ec.Time, ec.Reason, 0.20f));
                }
            }

            if (candidates.Count == 0)
                return new MixCandidatePoint { Time = next.MixInPoint, Reason = "Fallback MixIn", Score = 0.5f };

            double bestTime = candidates[0].Time;
            string bestReason = candidates[0].Label;
            double bestScore = double.NegativeInfinity;

            foreach (var (rawT, label, structBonus) in candidates)
            {
                double t = SnapToBeatGrid(rawT, next.FirstBeatSeconds, next.FirstDownbeatSeconds, next.Bpm, preferDownbeat: true);
                if (t > maxEntryB) continue;

                var bFrames = next.SpectralMap?
                    .Where(f => f[3] >= t && f[3] <= t + Math.Max(4.0, barLenB * 2.0))
                    .ToList();
                if (bFrames == null || bFrames.Count < 5) continue;

                float bassB = bFrames.Average(f => f[0]);
                float energyB = bFrames.Average(f => f[0] + f[1] + f[2]);

                // Reject dead silence / music-video skits (very low bass & energy)
                if (energyB < 0.012f || bassB < 0.004f) continue;

                // Score closeness in bass & total energy (prevents energy cliffs!)
                double bassDiff = Math.Abs(bassB - targetBassA) / Math.Max(0.01, targetBassA);
                double energyDiff = Math.Abs(energyB - targetEnergyA) / Math.Max(0.02, targetEnergyA);
                double energyMatchScore = 1.0 - Math.Min(1.5, 0.6 * bassDiff + 0.4 * energyDiff);

                // Mild preference for earlier sections when energy matches equally well, while still allowing Chorus 2 / Drop 2!
                double posBonus = t < durB * 0.45 ? 0.12 : 0.0;

                double score = energyMatchScore + structBonus + posBonus;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestTime = t;
                    bestReason = $"FullTrack Cue [{label}] @{t:F1}s (2-bar Inst Loop x2)";
                }
            }

            return new MixCandidatePoint
            {
                Time = bestTime,
                Reason = bestReason,
                Score = (float)Math.Clamp(bestScore, 0.0, 1.0)
            };
        }

        /// <summary>
        /// Builds a creative 3-phase Wordplay / Call-and-Response DJ transition using both Track A and Track B ONNX stems:
        ///  1. Call (0..handoff): Track A sings its setup line while Track B's vocal-muted instrumental beat builds underneath.
        ///  2. Answer (handoff): Track A's vocal mutes cleanly on VAD pause, Track B's answering vocal unmutes on LineB,
        ///     and the 3-band EQ Bass-Swap hits on the downbeat!
        ///  3. Interplay & Handover (handoff..end): Track B owns bass & vocals while Track A's instrumental grooves out for 4 bars.
        /// </summary>
        public static TransitionSpec PlanWordplayInterplay(WordplayBridge bridge)
        {
            var current = bridge.TrackA;
            var next = bridge.TrackB;

            double beatLenA = current.Bpm > 30 ? 60.0 / current.Bpm : 0.5;
            double barLenA = beatLenA * 4.0;

            // Compute exact tempo lock ratio so Track B's instrumental & vocal stay 100% locked to Track A
            float bpmRatio = 1.0f;
            if (current.Bpm > 30 && next.Bpm > 30)
            {
                float r1 = current.Bpm / next.Bpm;
                float rHalf = (current.Bpm * 2f) / next.Bpm;
                float rDouble = (current.Bpm * 0.5f) / next.Bpm;
                bpmRatio = r1;
                if (Math.Abs(rHalf - 1f) < Math.Abs(bpmRatio - 1f)) bpmRatio = rHalf;
                if (Math.Abs(rDouble - 1f) < Math.Abs(bpmRatio - 1f)) bpmRatio = rDouble;
                bpmRatio = Math.Clamp(bpmRatio, 0.90f, 1.10f);
            }
            float lockedTempoB = bpmRatio * 100f;

            // Phase 1 (Call + Track B Instrumental Loop Runway):
            // Loop a clean 2-bar instrumental slice of Track B 2x (= 4 bars!) under Track A's closing bars
            // with ZERO Track B vocals, then release the loop straight into Track B's answering vocal line!
            double beatLenB = next.Bpm > 30 ? 60.0 / next.Bpm : 0.5;
            double barLenB = beatLenB * 4.0;
            double loopLenB = Math.Clamp(barLenB * 2.0, 2.5, 5.5); // 2-bar instrumental loop in Track B's native time
            int loopRepeats = 2; // 2 repeats = 4-bar runway!
            double loopTotalInAClock = (loopLenB * loopRepeats) / bpmRatio;

            double postDur = Math.Clamp(barLenA * 4.0, 6.0, 10.0);
            double handoffA = bridge.LineA.End + 0.08;
            double rawStartA = Math.Max(0.0, handoffA - loopTotalInAClock);
            double startOffsetA = SnapToBeatGrid(rawStartA, current.FirstBeatSeconds, current.FirstDownbeatSeconds, current.Bpm, preferDownbeat: false);
            double handoffRelT = loopTotalInAClock;
            double duration = handoffRelT + postDur;

            // Start Track B right at bridge.LineB.Start (snapped to nearest beat so loop release lands cleanly on LineB!)
            double startOffsetB = SnapToBeatGrid(Math.Max(0.0, bridge.LineB.Start - 0.05), next.FirstBeatSeconds, next.FirstDownbeatSeconds, next.Bpm, preferDownbeat: false);
            double vocalMuteA = Math.Clamp(handoffRelT - 0.10, 1.0, duration - 1.0);
            double vocalUnmuteB = handoffRelT; // Track B vocals stay 100% silent during the 2x instrumental loop, then release!

            var spec = new TransitionSpec
            {
                DurationSeconds = duration,
                StartOffsetA = startOffsetA,
                ExitAnchorA = startOffsetA + duration,
                ExitReasonA = $"Wordplay '{bridge.SharedPhrase}' (\"{bridge.LineA.Text}\")",
                StartOffsetB = startOffsetB,
                DropAnchorB = bridge.LineB.Start,
                EntryReasonB = $"2-bar Inst Loop x{loopRepeats} -> Answer '{bridge.SharedPhrase}' (\"{bridge.LineB.Text}\")",
                Style = "WordplayInterplay",
                UseEchoOutA = false,
                UseVocalStemMuteA = true,
                VocalMuteOffsetSeconds = vocalMuteA,
                UseVocalStemGateB = true,
                VocalUnmuteOffsetBSeconds = vocalUnmuteB,
                LoopLengthBSeconds = loopLenB,
                LoopRepeatCountB = loopRepeats,
                WordplayPhrase = bridge.SharedPhrase
            };

            int steps = Math.Max(20, (int)(duration * 25));
            double swapCenter = vocalUnmuteB;
            double swapHalf = Math.Max(0.25, beatLenA * 0.5);

            for (int i = 0; i <= steps; i++)
            {
                double t = i * (duration / steps);
                float volA, volB, lowA, midA, lowB, midB;

                if (t < swapCenter - swapHalf)
                {
                    // Phase 1 (Call): A plays full call line, B's instrumental sneaks in with bass killed & vocals muted
                    double p = swapCenter > 0.1 ? Math.Clamp(t / (swapCenter - swapHalf), 0.0, 1.0) : 1.0;
                    volA = 1.0f;
                    volB = (float)(0.25 + 0.55 * p);
                    lowA = 0f;
                    midA = 0f;
                    lowB = -24f;
                    midB = -4f;
                }
                else if (t <= swapCenter + swapHalf)
                {
                    // Phase 2 (Answer + Bass Swap right on the answering word!)
                    double p = (t - (swapCenter - swapHalf)) / (2.0 * swapHalf);
                    volA = (float)(1.0 - 0.15 * p);
                    volB = (float)(0.80 + 0.20 * p);
                    lowA = (float)(-24.0 * p);
                    lowB = (float)(-24.0 * (1.0 - p));
                    midA = (float)(-4.0 * p);
                    midB = (float)(-4.0 * (1.0 - p));
                }
                else
                {
                    // Phase 3 (Back-and-Forth Instrumental Interplay -> Smooth Handover to B!)
                    double p = Math.Clamp((t - (swapCenter + swapHalf)) / Math.Max(0.5, duration - (swapCenter + swapHalf)), 0.0, 1.0);
                    volA = (float)(0.85 * Math.Cos(p * Math.PI * 0.5));
                    volB = 1.0f;
                    lowA = -24f;
                    lowB = 0f;
                    midA = (float)(-4.0 - 6.0 * p);
                    midB = 0f;
                }

                // Track A vocal mutes cleanly right after Call line
                float vocalVolA = 1.0f;
                const double fade = 0.35;
                if (t >= vocalMuteA + fade) vocalVolA = 0.0f;
                else if (t > vocalMuteA) vocalVolA = (float)Math.Cos(((t - vocalMuteA) / fade) * Math.PI * 0.5);

                // Track B vocal stays 100% silent during Call, then opens cleanly right on Answer line!
                float vocalVolB = 0.0f;
                if (t >= vocalUnmuteB + 0.18) vocalVolB = 1.0f;
                else if (t > vocalUnmuteB) vocalVolB = (float)Math.Sin(((t - vocalUnmuteB) / 0.18) * Math.PI * 0.5);

                spec.Points.Add(new TransitionPoint
                {
                    TimeSeconds = t,
                    VolumeA = volA,
                    VolumeB = volB,
                    FilterCutoffA = 30f,
                    FilterCutoffB = 18000f,
                    LowGainDbA = lowA,
                    MidGainDbA = midA,
                    LowGainDbB = lowB,
                    MidGainDbB = midB,
                    VocalVolA = vocalVolA,
                    VocalVolB = vocalVolB,
                    TempoPercentB = lockedTempoB
                });
            }

            return spec;
        }

        /// <summary>
        /// Builds a club "Fake-Drop / Drop-Swap" transition (inspired by "It's That Time x Memories"):
        /// Rides Track A's 4-bar vocal/energy build-up with a rising low-end tension sweep,
        /// then cuts Track A cleanly RIGHT ON BEAT 1 and slams straight into Track B's iconic Drop 1 / Chorus 1!
        /// </summary>
        public static TransitionSpec PlanDropSwap(TrackData current, TrackData next)
        {
            double beatLenA = current.Bpm > 30 ? 60.0 / current.Bpm : 0.5;
            double barLenA = beatLenA * 4.0;

            // Tempo-lock Track B to Track A if within ±12%
            float bpmRatio = 1.0f;
            bool beatmatched = false;
            if (current.Bpm > 30 && next.Bpm > 30)
            {
                float r1 = current.Bpm / next.Bpm;
                float rHalf = (current.Bpm * 2f) / next.Bpm;
                float rDouble = (current.Bpm * 0.5f) / next.Bpm;
                bpmRatio = r1;
                if (Math.Abs(rHalf - 1f) < Math.Abs(bpmRatio - 1f)) bpmRatio = rHalf;
                if (Math.Abs(rDouble - 1f) < Math.Abs(bpmRatio - 1f)) bpmRatio = rDouble;
                if (bpmRatio >= 0.88f && bpmRatio <= 1.12f)
                {
                    bpmRatio = Math.Clamp(bpmRatio, 0.90f, 1.10f);
                    beatmatched = true;
                }
            }
            float lockedTempoB = beatmatched ? bpmRatio * 100f : 100f;

            // Track B: land straight on the ACTUAL high-bass Drop 1 (first 45% of Track B)
            // Find the exact first high-bass frame inside the strongest Drop so we never land 2 bars early on a pre-drop fill!
            double maxDropB = Math.Min(Math.Max(20.0, next.Duration.TotalSeconds * 0.45), 95.0);
            var dropSecB = next.Sections?
                .Where(s => s.Start <= maxDropB && (s.Type == TrackSectionType.Drop || s.Type == TrackSectionType.Chorus))
                .OrderByDescending(s => s.AvgBass + s.AvgEnergy)
                .FirstOrDefault();
            double rawDropB = dropSecB != null ? dropSecB.Start : next.MixInPoint;
            if (next.SpectralMap != null && dropSecB != null)
            {
                // Refine rawDropB to the exact moment bass actually kicks in (>= 75% of section max bass)
                var secFrames = next.SpectralMap.Where(f => f[3] >= dropSecB.Start && f[3] <= dropSecB.End).ToList();
                if (secFrames.Count > 5)
                {
                    float peakBass = secFrames.Max(f => f[0]);
                    var bassHit = secFrames.FirstOrDefault(f => f[0] >= peakBass * 0.70f);
                    if (bassHit != null) rawDropB = bassHit[3];
                }
            }
            double dropDownbeatB = SnapToBeatGrid(rawDropB, next.FirstBeatSeconds, next.FirstDownbeatSeconds, next.Bpm, preferDownbeat: true);

            // Start Track B 2 bars BEFORE dropDownbeatB so any pre-drop hype vocal/riser (e.g. "Move that body... HEY!")
            // layers cleanly over Track A's rising HPF tension sweep, and BOTH slam right onto Beat 1 of the Drop!
            double barLenB = next.Bpm > 30 ? (60.0 / next.Bpm) * 4.0 : 2.0;
            double preDropBarsB = Math.Min(barLenB * 2.0, dropDownbeatB);
            double startOffsetB = SnapToBeatGrid(Math.Max(0.0, dropDownbeatB - preDropBarsB), next.FirstBeatSeconds, next.FirstDownbeatSeconds, next.Bpm, preferDownbeat: true);
            double preDropDurA = (dropDownbeatB - startOffsetB) / Math.Max(0.5, bpmRatio);

            // Track A: finish at the end of a rising Chorus/Breakdown/Bridge, extending by preDropDurA so the HPF sweep + B pre-drop land on Beat 1!
            var exitCand = ChooseStructuralExit(current);
            double exitA = RefineExitAnchorA(exitCand.Time, current.Lyrics);
            double totalDur = Math.Clamp(Math.Max(barLenA * 4.0, preDropDurA + barLenA * 2.0), 6.0, 11.0);
            double startOffsetA = SnapToBeatGrid(Math.Max(0.0, exitA - (totalDur - preDropDurA)), current.FirstBeatSeconds, current.FirstDownbeatSeconds, current.Bpm, preferDownbeat: true);
            double duration = totalDur;
            double preDropStartRelT = Math.Max(0.0, duration - preDropDurA);

            var spec = new TransitionSpec
            {
                DurationSeconds = duration,
                StartOffsetA = startOffsetA,
                ExitAnchorA = startOffsetA + duration,
                ExitReasonA = $"DropSwap HPF Build-Up ({exitCand.Reason})",
                StartOffsetB = startOffsetB,
                DropAnchorB = dropDownbeatB,
                EntryReasonB = $"DropSwap pre-drop @{startOffsetB:F1}s -> SLAM [{dropSecB?.Label ?? "Drop"}] @{dropDownbeatB:F1}s",
                Style = "DropSwap",
                UseEchoOutA = false,
                UseVocalStemMuteA = false
            };

            // 0 .. preDropStartRelT: Track A plays full energy.
            // preDropStartRelT .. 97%: Track A sweeps HighPass (35 -> 1600 Hz) building club tension while Track B's 2-bar pre-drop
            //   vocal/riser (with bass killed -24 dB) layers on top!
            // 97% .. 100% (EXACT BEAT 1 OF DROP!): Track A slams to 0, Track B's bass opens to 0 dB & volume hits 100%!
            int steps = Math.Max(24, (int)(duration * 25));
            for (int i = 0; i <= steps; i++)
            {
                double t = i * (duration / steps);
                double p = duration > 0 ? t / duration : 1.0;

                float volA, volB, lowA, lowB, cutoffA;
                if (t < preDropStartRelT)
                {
                    volA = 1.0f;
                    volB = 0.0f;
                    lowA = 0f;
                    lowB = -24f;
                    cutoffA = 35f;
                }
                else if (p < 0.96)
                {
                    double bp = (t - preDropStartRelT) / Math.Max(0.2, duration * 0.96 - preDropStartRelT);
                    volA = (float)(1.0 - 0.25 * bp);
                    volB = (float)(0.70 + 0.30 * bp);
                    lowA = (float)(-18.0 * bp);
                    lowB = -24f; // keep B's sub killed until exact Beat 1 drop!
                    cutoffA = 35f + (float)(bp * bp * 1550f); // Pioneer DJM exponential HPF tension sweep!
                }
                else
                {
                    double sp = (p - 0.96) / 0.04;
                    volA = (float)(0.75 * Math.Cos(sp * Math.PI * 0.5));
                    volB = 1.0f;
                    lowA = -24f;
                    lowB = (float)(-24.0 * (1.0 - sp)); // SLAM Track B's bass in right on Beat 1!
                    cutoffA = 1600f + (float)(sp * 1400f);
                }

                spec.Points.Add(new TransitionPoint
                {
                    TimeSeconds = t,
                    VolumeA = volA,
                    VolumeB = volB,
                    FilterCutoffA = cutoffA,
                    FilterCutoffB = 18000f,
                    LowGainDbA = lowA,
                    MidGainDbA = 0f,
                    LowGainDbB = lowB,
                    MidGainDbB = 0f,
                    VocalVolA = 1.0f,
                    VocalVolB = 1.0f,
                    TempoPercentB = lockedTempoB
                });
            }

            return spec;
        }

        /// <summary>
        /// Computes the shortest signed semitone shift (-5..+6) to move a Camelot key (e.g. "7A")
        /// into the scale of a target Camelot key (e.g. "4A" -> +3 semitones).
        /// Relative major/minor pairs (e.g. 8A and 8B) share the same pitch-class scale -> 0 semitones.
        /// </summary>
        public static int ComputeCamelotPitchShiftSemitones(string keyFrom, string keyTo)
        {
            if (!TryGetCamelotPitchClass(keyFrom, out int pcFrom) || !TryGetCamelotPitchClass(keyTo, out int pcTo))
                return 0;

            int diff = ((pcTo - pcFrom) % 12 + 12) % 12;
            if (diff > 6) diff -= 12;
            return diff;
        }

        private static bool TryGetCamelotPitchClass(string camelotKey, out int pitchClass)
        {
            pitchClass = 0;
            if (string.IsNullOrWhiteSpace(camelotKey)) return false;
            string s = camelotKey.Trim().ToUpperInvariant();
            if (s.Length < 2) return false;
            char ring = s[^1];
            if (ring != 'A' && ring != 'B') return false;
            if (!int.TryParse(s[..^1], out int num) || num < 1 || num > 12) return false;

            // 1A=G#m(8), 2A=Ebm(3), 3A=Bbm(10), 4A=Fm(5), 5A=Cm(0), 6A=Gm(7), 7A=Dm(2), 8A=Am(9)...
            pitchClass = ((num * 7) + 1) % 12;
            return true;
        }

        /// <summary>
        /// Builds a Key-Matched, Structure-Synced Acapella-over-Instrumental Mashup
        /// (inspired by "It's That Time x Memories" and DJ Artí's "God's Plan x Love Me"):
        /// - Automatically key-matches Track A's isolated ONNX vocal stem to Track B's Camelot key (±1..3 semitones).
        /// - Smoothly transitions Track A's beat into Track B's tempo-locked ONNX instrumental (zero abrupt cliff).
        /// - If Track B has a Breakdown -> Drop arc inside the mashup window, pulls Track A's vocal out during the
        ///   breakdown so Track B builds tension alone, then brings the vocal back right on Track B's peak drop!
        /// </summary>
        public static TransitionSpec PlanMashupBlend(TrackData current, TrackData next)
        {
            double beatLenA = current.Bpm > 30 ? 60.0 / current.Bpm : 0.75;
            double barLenA = beatLenA * 4.0;

            // Tempo-lock Track B to Track A's BPM (within ±12%)
            float bpmRatio = 1.0f;
            if (current.Bpm > 30 && next.Bpm > 30)
            {
                float r1 = current.Bpm / next.Bpm;
                float rHalf = (current.Bpm * 2f) / next.Bpm;
                float rDouble = (current.Bpm * 0.5f) / next.Bpm;
                bpmRatio = r1;
                if (Math.Abs(rHalf - 1f) < Math.Abs(bpmRatio - 1f)) bpmRatio = rHalf;
                if (Math.Abs(rDouble - 1f) < Math.Abs(bpmRatio - 1f)) bpmRatio = rDouble;
                bpmRatio = Math.Clamp(bpmRatio, 0.88f, 1.12f);
            }
            float lockedTempoB = bpmRatio * 100f;

            // Formant-safe Camelot key matching:
            // Human vocals chipmunk quickly when shifted >= +2st without formant preservation, whereas instrumentals
            // tolerate ±3st cleanly! So shift Track B's instrumental to match Track A's vocal key (within ±3st),
            // leaving Track A's human voice 100% natural at 0st!
            int rawKeyShiftAtoB = ComputeCamelotPitchShiftSemitones(current.Key, next.Key);
            float vocalPitchShiftA = 0f;
            float pitchShiftB = Math.Abs(rawKeyShiftAtoB) <= 3 ? -rawKeyShiftAtoB : 0f;

            // Resolve true Beat-1 downbeat phase from each track's sharpest bass Drop/Breakdown onset
            // (prevents Beat-2 / Beat-3 phase-comb ambiguity in BeatGridAnalyzer from shifting tracks by 1-2 beats!)
            double trueDownbeatA = ResolveTrueBarDownbeat(current);
            double trueDownbeatB = ResolveTrueBarDownbeat(next);

            // Choose Track B's instrumental pocket & detect Breakdown -> Drop payoff arc
            double beatLenB = next.Bpm > 30 ? 60.0 / next.Bpm : 0.5;
            double barLenB = beatLenB * 4.0;

            var grooveSecB = next.Sections?
                .FirstOrDefault(s => s.AvgBass >= 0.015f && s.End - s.Start >= 10.0);
            double rawStartB = grooveSecB != null ? grooveSecB.Start : 0.0;
            double startOffsetB = SnapToStrictBar(rawStartB, trueDownbeatB, next.Bpm, barsPerPhrase: 1);

            // Detect if Track B has a Breakdown/Bridge -> Drop/Chorus payoff arc within 60s of startOffsetB
            var breakdownB = next.Sections?
                .FirstOrDefault(s =>
                    (s.Type == TrackSectionType.Breakdown || s.Type == TrackSectionType.Bridge) &&
                    s.Start >= startOffsetB + barLenB * 4.0 &&
                    s.Start <= startOffsetB + 45.0 &&
                    (s.End - s.Start) >= 6.0);

            var dropAfterBreakdownB = breakdownB != null
                ? next.Sections?.FirstOrDefault(s =>
                    (s.Type == TrackSectionType.Drop || s.Type == TrackSectionType.Chorus) &&
                    s.Start >= breakdownB.End - 1.5 &&
                    s.Start <= breakdownB.End + 4.0)
                : null;

            bool hasBreakdownPayoff = breakdownB != null && dropAfterBreakdownB != null;

            double duration;
            double duckStartRel = -1.0;
            double duckEndRel = -1.0;
            double startOffsetA;
            double dropDownbeatB = startOffsetB;

            if (hasBreakdownPayoff)
            {
                // Quantize Drop Beat 1 strictly to Track B's TRUE Beat-1 downbeat (e.g. 44.35s in Memories)
                dropDownbeatB = SnapToStrictBar(dropAfterBreakdownB.Start, trueDownbeatB, next.Bpm, barsPerPhrase: 4);

                // Crisp 12-bar continuous-vocal club DJ arc (~22s at 130 BPM):
                // Track A's beat glides smoothly into Track B's 4-bar breakdown while Track A's vocal KEEPS SINGING
                // continuously over Track B's piano/chords -> Track B's peak Drop explodes right on Beat 1 (Bar 5)
                // -> Track A's vocal finishes its 8-bar drop phrase cleanly into Track B!
                int preBreakdownBars = 0;
                int breakdownBars = 4;
                int dropPayoffBars = 8;

                int barsBeforeDrop = preBreakdownBars + breakdownBars;
                startOffsetB = Math.Max(0.0, dropDownbeatB - barsBeforeDrop * barLenB);
                // Keep vocal CONTINUOUS through the 4-bar breakdown (no awkward stop-and-restart!)
                duckStartRel = -1.0;
                duckEndRel = -1.0;
                duration = ((barsBeforeDrop + dropPayoffBars) * barLenB) / Math.Max(0.5, bpmRatio);

                // Align Track A's peak vocal hook / Chorus (preferring the main body >= 35% of the track so we never exit 7s in!)
                double minHookTimeA = Math.Max(barsBeforeDrop * barLenA + 4.0, current.Duration.TotalSeconds * 0.35);
                var peakChorusA = current.Sections?
                    .FirstOrDefault(s => s.Type == TrackSectionType.Chorus && s.Start >= minHookTimeA)
                    ?? current.Sections?.FirstOrDefault(s => (s.Type == TrackSectionType.Chorus || s.HasVocals) && s.Start >= barsBeforeDrop * barLenA + 4.0);
                double rawHookA = peakChorusA != null
                    ? peakChorusA.Start
                    : (current.Lyrics?.FirstOrDefault(l => l.IsHook && l.Start >= minHookTimeA)?.Start
                       ?? Math.Max(minHookTimeA, current.Duration.TotalSeconds * 0.40));

                // Snap Track A's peak vocal entry strictly to a TRUE 4-bar Beat-1 phrase downbeat, then back-calculate StartOffsetA
                double hookDownbeatA = SnapToStrictBar(rawHookA, trueDownbeatA, current.Bpm, barsPerPhrase: 4);
                startOffsetA = Math.Max(0.0, hookDownbeatA - barsBeforeDrop * barLenA);
            }
            else
            {
                // Standard 8-bar Acapella-over-Beat Mashup
                string titleKeyB = (next.Title ?? "").ToLowerInvariant().Replace("_", " ").Replace("-", " ");
                var themeLineA = current.Lyrics?
                    .Where(l => l.Start >= 25.0 && l.Start <= current.Duration.TotalSeconds - barLenA * 6.0)
                    .FirstOrDefault(l =>
                        (!string.IsNullOrWhiteSpace(titleKeyB) && titleKeyB.Contains("love me") && l.Text.Contains("love me", StringComparison.OrdinalIgnoreCase)) ||
                        (current.Lyrics.Count >= 15 && l.IsHook));

                double rawStartA = themeLineA != null
                    ? Math.Max(4.0, themeLineA.Start - 0.15)
                    : Math.Max(4.0, current.Duration.TotalSeconds * 0.25);

                startOffsetA = SnapToStrictBar(rawStartA, trueDownbeatA, current.Bpm, barsPerPhrase: 1);
                duration = Math.Clamp(barLenA * 8.0, 14.0, 26.0);
            }

            if (startOffsetA + duration > current.Duration.TotalSeconds - 2.0)
                duration = Math.Max(10.0, current.Duration.TotalSeconds - startOffsetA - 2.0);

            // Data-driven vocal handoff: evaluate every bar/half-bar boundary in the final 2 bars using known
            // beat-grid + lyric timing of Track A and Track B (no hardcoded magic offsets!).
            double vocalMuteA = ChooseDataDrivenVocalHandoff(current, next, startOffsetA, startOffsetB, duration, barLenA, bpmRatio);
            double vocalUnmuteB = Math.Min(duration - 0.15, vocalMuteA + 0.25);

            var spec = new TransitionSpec
            {
                DurationSeconds = duration,
                StartOffsetA = startOffsetA,
                ExitAnchorA = startOffsetA + duration,
                ExitReasonA = $"Mashup Vocal A ({current.Key ?? "?"}, natural 0st, from {startOffsetA:F1}s)",
                StartOffsetB = startOffsetB,
                DropAnchorB = hasBreakdownPayoff ? dropDownbeatB : startOffsetB,
                EntryReasonB = hasBreakdownPayoff
                    ? $"12-bar Mashup Inst B @{startOffsetB:F1}s (Pitch {pitchShiftB:+0;-0;0}st -> {current.Key ?? "?"}) -> 4-bar Build -> Drop @{dropDownbeatB:F1}s"
                    : $"Mashup Inst B @{startOffsetB:F1}s (Pitch {pitchShiftB:+0;-0;0}st, tempo-locked {lockedTempoB:F1}%)",
                Style = "MashupBlend",
                UseEchoOutA = false,
                UseVocalStemMuteA = true,
                VocalMuteOffsetSeconds = vocalMuteA,
                UseVocalStemGateB = true,
                VocalUnmuteOffsetBSeconds = vocalUnmuteB,
                VocalPitchShiftSemitonesA = vocalPitchShiftA,
                PitchShiftSemitonesB = pitchShiftB,
                VocalDuckStartSeconds = duckStartRel,
                VocalDuckEndSeconds = duckEndRel
            };

            int steps = Math.Max(40, (int)(duration * 25));
            // Smooth 2-bar beat handover into Track B's breakdown (so Track A's beat glides out organically instead of cutting abruptly!)
            double swapDur = Math.Clamp(barLenA * 2.0, 2.5, 4.5);

            for (int i = 0; i <= steps; i++)
            {
                double t = i * (duration / steps);

                // Smooth 1-bar bass-swap & beat handover: Track A's beat glides out while Track B's instrumental glides in!
                float instVolA = t < swapDur ? (float)Math.Cos((t / swapDur) * Math.PI * 0.5) : 0.0f;
                float instVolB = t < swapDur ? (float)Math.Sin((t / swapDur) * Math.PI * 0.5) : 1.0f;
                float lowA = t < swapDur ? (float)(-24.0 * (t / swapDur)) : -24f;
                float lowB = t < swapDur * 0.5 ? (float)(-18.0 * (1.0 - t / (swapDur * 0.5))) : 0f;

                // Track A's vocal stem envelope: normalized to 1.0 (TransitionRenderer auto-balances RMS against Track B's instrumental!)
                float vocalVolA = 1.0f;
                if (duckStartRel >= 0 && duckEndRel > duckStartRel)
                {
                    double duckIn = Math.Max(0.0, duckStartRel - 0.25);
                    double duckOut = Math.Max(duckIn + 0.5, duckEndRel - 0.08);
                    const double duckFade = 0.25;
                    if (t >= duckIn && t < duckIn + duckFade)
                        vocalVolA = (float)Math.Cos(((t - duckIn) / duckFade) * Math.PI * 0.5);
                    else if (t >= duckIn + duckFade && t < duckOut)
                        vocalVolA = 0.0f;
                    else if (t >= duckOut && t < duckOut + 0.08)
                        vocalVolA = (float)Math.Sin(((t - duckOut) / 0.08) * Math.PI * 0.5);
                }

                const double fadeA = 0.30;
                if (t >= vocalMuteA + fadeA) vocalVolA = 0.0f;
                else if (t > vocalMuteA) vocalVolA *= (float)Math.Cos(((t - vocalMuteA) / fadeA) * Math.PI * 0.5);

                // Track B's vocal stays 100% silent while Track A's vocal owns the mashup, then swells in cleanly after A clears
                float vocalVolB = 0.0f;
                const double fadeB = 0.25;
                if (t >= vocalUnmuteB + fadeB) vocalVolB = 1.0f;
                else if (t > vocalUnmuteB) vocalVolB = (float)Math.Sin(((t - vocalUnmuteB) / fadeB) * Math.PI * 0.5);

                // Vocal pocket carve (-4.0 dB) on Track B's instrumental whenever Track A's vocal is active so lead synths never fight vocals!
                float midB = vocalVolA > 0.2f ? -4.0f : 0.0f;

                spec.Points.Add(new TransitionPoint
                {
                    TimeSeconds = t,
                    VolumeA = instVolA,
                    VolumeB = instVolB,
                    FilterCutoffA = 30f,
                    FilterCutoffB = 18000f,
                    LowGainDbA = lowA,
                    MidGainDbA = 0f,
                    LowGainDbB = lowB,
                    MidGainDbB = midB,
                    VocalVolA = vocalVolA,
                    VocalVolB = vocalVolB,
                    TempoPercentB = lockedTempoB
                });
            }

            return spec;
        }

        /// <summary>
        /// Builds a classic Pioneer CDJ CUE-button rhythm tease on Track A's exact Beat-Grid:
        /// taps Track B's iconic vocal hook (or entry downbeat) on Beat 1 (2 bars before handoff),
        /// Beat 1 (1 bar before), and Beat 3 -> Beat 4 build-up right into Track B's main drop!
        /// </summary>
        public static List<CueTrigger> BuildCdjCueTeasePattern(TrackData current, TrackData next, TransitionSpec spec)
        {
            var triggers = new List<CueTrigger>();
            if (current == null || next == null || spec == null || spec.DurationSeconds < 4.0)
                return triggers;

            double beatLenA = current.Bpm > 30 ? 60.0 / current.Bpm : 0.5;
            double barLenA = beatLenA * 4.0;

            // Find the best signature CUE point in Track B:
            // Prefer the first hook lyric line (recognizable vocal stab!), otherwise Track B's entry downbeat.
            var hookLineB = next.Lyrics?
                .Where(l => l.IsHook && l.Start >= 0.0 && l.Start < Math.Min(45.0, next.Duration.TotalSeconds - 2.0))
                .OrderBy(l => l.Start)
                .FirstOrDefault()
                ?? next.Lyrics?.OrderBy(l => l.Start).FirstOrDefault();

            double cueOffsetB = hookLineB != null ? hookLineB.Start : spec.StartOffsetB;
            bool useVocalStem = hookLineB != null;

            // Place the CUE-tap build-up over the 2 bars leading into the transition midpoint (or 2 bars before exit on BeatlessDrop)
            double dropTargetT = spec.Style == "HarmonicBlend"
                ? spec.DurationSeconds * 0.50
                : Math.Max(barLenA * 2.0, spec.DurationSeconds - barLenA);

            // Quantize dropTargetT to Track A's beat grid
            double beatsToDrop = Math.Max(4.0, Math.Round(dropTargetT / beatLenA));
            double anchorT = beatsToDrop * beatLenA;
            if (anchorT > spec.DurationSeconds - beatLenA)
                anchorT = Math.Floor((spec.DurationSeconds - beatLenA) / beatLenA) * beatLenA;

            // Don't collide with Track A's active vocals if VocalStemMuteA hasn't muted them yet
            double minSafeT = spec.UseVocalStemMuteA ? Math.Max(0.0, spec.VocalMuteOffsetSeconds - 0.1) : 0.0;

            // Classic CDJ CUE-button pattern:
            //  -8 beats (Bar -2, Beat 1): 1.5-beat tease stab
            //  -4 beats (Bar -1, Beat 1): 1.5-beat tease stab
            //  -2 beats (Bar -1, Beat 3): 0.85-beat stab
            //  -1 beat  (Bar -1, Beat 4): 0.85-beat pickup right into the 1-beat drop!
            var pattern = new (double BeatsBefore, double HoldBeats, float Gain)[]
            {
                (8.0, 1.50, 0.72f),
                (4.0, 1.50, 0.82f),
                (2.0, 0.85, 0.88f),
                (1.0, 0.85, 0.94f)
            };

            foreach (var (beatsBefore, holdBeats, gain) in pattern)
            {
                double trigT = anchorT - beatsBefore * beatLenA;
                if (trigT < minSafeT || trigT < 0.0 || trigT >= spec.DurationSeconds - 0.3)
                    continue;

                triggers.Add(new CueTrigger
                {
                    TriggerAtSeconds = Math.Round(trigT, 4),
                    CueOffsetBSeconds = Math.Round(cueOffsetB, 3),
                    HoldDurationSeconds = Math.Round(Math.Min(holdBeats * beatLenA, spec.DurationSeconds - trigT), 4),
                    Gain = gain,
                    UseVocalStemOnly = useVocalStem
                });
            }

            return triggers;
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

        /// <summary>
        /// Resolves a track's true Beat-1 bar downbeat phase by anchoring to its strongest Drop/Breakdown bass transition
        /// on the beat grid (eliminating Beat-2/Beat-3 ambiguity in 4-on-the-floor club tracks).
        /// </summary>
        private static double ResolveTrueBarDownbeat(TrackData track)
        {
            if (track == null || track.Bpm <= 30f)
                return track?.FirstDownbeatSeconds ?? 0.0;

            double beatLen = 60.0 / track.Bpm;
            double barLen = beatLen * 4.0;
            double beatOrigin = track.FirstBeatSeconds;

            // Find the clearest structural Drop or Breakdown boundary (which always occurs on true Beat 1 in 4/4 dance music)
            var anchorSec = track.Sections?
                .Where(s => s.Start >= barLen * 4.0 && (s.Type == TrackSectionType.Drop || s.Type == TrackSectionType.Breakdown || s.Type == TrackSectionType.Bridge))
                .OrderBy(s => s.Start)
                .FirstOrDefault();

            if (anchorSec != null)
            {
                // Snap the structural boundary to the nearest exact beat on FirstBeatSeconds + k * beatLen
                double k = Math.Round((anchorSec.Start - beatOrigin) / beatLen);
                double trueBeat1 = beatOrigin + k * beatLen;
                double phase = ((trueBeat1 % barLen) + barLen) % barLen;
                return Math.Round(phase, 4);
            }

            return track.FirstDownbeatSeconds;
        }

        /// <summary>
        /// Snaps a timestamp strictly to a Beat-1 downbeat (or 4-bar phrase boundary) with zero half-bar fallback.
        /// </summary>
        private static double SnapToStrictBar(double rawTime, double firstDownbeat, float bpm, int barsPerPhrase = 1)
        {
            if (bpm <= 30f || rawTime <= 0.0)
                return Math.Max(0.0, rawTime);

            double barLen = (60.0 / bpm) * 4.0;
            double step = barLen * Math.Max(1, barsPerPhrase);
            double n = Math.Round((rawTime - firstDownbeat) / step);
            double snapped = firstDownbeat + n * step;
            while (snapped < 0.0) snapped += barLen;
            return Math.Round(snapped, 4);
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

        /// <summary>
        /// Data-driven vocal handoff selector: evaluates candidate bar/half-bar boundaries in the closing 2 bars
        /// against Track A and Track B's known lyric/phrase boundaries to pick the exact beat with zero overlap
        /// and zero mid-line chops.
        /// </summary>
        private static double ChooseDataDrivenVocalHandoff(
            TrackData current, TrackData next, double startOffsetA, double startOffsetB,
            double duration, double barLenA, float bpmRatio)
        {
            double step = Math.Max(0.4, barLenA * 0.5); // half-bar grid
            double minT = Math.Max(duration * 0.65, duration - barLenA * 2.0);
            double maxT = Math.Max(minT + 0.2, duration - 0.35);

            double bestT = Math.Max(minT, duration - barLenA * 0.5);
            double bestScore = double.NegativeInfinity;

            for (double candT = minT; candT <= maxT + 0.01; candT += step)
            {
                double absA = startOffsetA + candT;
                double absB = startOffsetB + candT * Math.Max(0.5, bpmRatio);
                double score = 0.0;

                // Prefer completing a lyric line on A right before candT, heavily penalize straddling a line on A
                if (current.Lyrics != null && current.Lyrics.Count > 0)
                {
                    bool straddlingA = current.Lyrics.Any(l => l.Start < absA - 0.10 && l.End > absA + 0.10);
                    if (straddlingA) score -= 1.0;

                    bool finishedCleanlyA = current.Lyrics.Any(l => l.End >= absA - 1.0 && l.End <= absA + 0.05);
                    if (finishedCleanlyA) score += 0.8;

                    // Penalize if a NEW vocal line on A starts right before candT (prevents 1-word bleed like "Sex in the—")
                    bool newLineJustStartedA = current.Lyrics.Any(l => l.Start >= absA - 0.60 && l.Start <= absA);
                    if (newLineJustStartedA) score -= 0.9;
                }

                // Penalize if Track B's vocal is already active at candT (from lyrics OR audio-detected Drop/Chorus hook!)
                if (next.Lyrics != null && next.Lyrics.Count > 0)
                {
                    bool activeB = next.Lyrics.Any(l => l.Start <= absB + 0.15 && l.End >= absB);
                    if (activeB) score -= 0.8;
                }
                if (next.Sections != null && next.Sections.Count > 0)
                {
                    // If Track B enters a new Drop/Chorus hook during the closing window, clear Track A's vocal BEFORE it hits!
                    bool insideNewDropOrChorusB = next.Sections.Any(s =>
                        (s.Type == TrackSectionType.Drop || s.Type == TrackSectionType.Chorus) &&
                        s.Start > startOffsetB + 2.0 &&
                        absB >= s.Start - 0.15);
                    if (insideNewDropOrChorusB) score -= 1.2;
                }

                // Gentle preference for letting Track A ride closer to the full phrase when scores tie
                score += (candT / Math.Max(1.0, duration)) * 0.25;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestT = candT;
                }
            }

            return bestT;
        }

        /// <summary>
        /// Open-Format Sample-Bridge Transition (e.g. Pop -> Techno/House):
        /// Strips away Track A's instrumentation via HPF while keeping Track A's isolated vocal hook floating in reverb,
        /// brings in a 4-bar Low-Pass filtered instrumental drum loop of Track B opening 450Hz -> 18kHz,
        /// then releases dead-on Beat 1 into full Track B!
        /// </summary>
        public static TransitionSpec PlanSampleBridge(TrackData current, TrackData next)
        {
            double barLenA = current.Bpm > 30 ? (60.0 / current.Bpm) * 4.0 : 2.0;
            double barLenB = next.Bpm > 30 ? (60.0 / next.Bpm) * 4.0 : 2.0;

            float bpmRatio = (current.Bpm > 30 && next.Bpm > 30) ? Math.Clamp(current.Bpm / next.Bpm, 0.90f, 1.10f) : 1.0f;
            float lockedTempoB = bpmRatio * 100f;

            // Pick a strong vocal chorus exit in the main body of Track A (>= 35%)
            var bestPair = SelectBestCandidatePair(current, next, barLenA * 6.0);
            double exitAnchorA = RefineExitAnchorA(bestPair.ExitA.Time, current.Lyrics);
            double loopLengthB = Math.Clamp(barLenB * 2.0, 3.0, 5.0);
            int loopRepeatsB = 2; // 4-bar filtered drum bridge
            double loopTotalRelT = (loopLengthB * loopRepeatsB) / Math.Max(0.5, bpmRatio);

            double duration = barLenA * 2.0 + loopTotalRelT; // 2-bar pop strip + 4-bar filtered drum bridge = 6 bars
            double startOffsetA = SnapToBeatGrid(Math.Max(0.0, exitAnchorA - duration), current.FirstBeatSeconds, current.FirstDownbeatSeconds, current.Bpm, preferDownbeat: true);
            exitAnchorA = startOffsetA + duration;

            double startOffsetB = SnapToBeatGrid(bestPair.EntryB.Time, next.FirstBeatSeconds, next.FirstDownbeatSeconds, next.Bpm, preferDownbeat: true);
            // Data-driven vocal handoff: cut cleanly at a completed vocal phrase boundary so the reverb tail carries into Track B's drop!
            double vocalMuteA = ChooseDataDrivenVocalHandoff(current, next, startOffsetA, startOffsetB, duration - barLenA * 0.5, barLenA, bpmRatio);

            var spec = new TransitionSpec
            {
                DurationSeconds = duration,
                StartOffsetA = startOffsetA,
                ExitAnchorA = exitAnchorA,
                ExitReasonA = $"{bestPair.ExitA.Reason} [SampleBridge]",
                StartOffsetB = startOffsetB,
                DropAnchorB = startOffsetB,
                EntryReasonB = $"{bestPair.EntryB.Reason} [SampleBridge 4-bar LPF Drum Bridge]",
                Style = "SampleBridge",
                UseVocalStemMuteA = true,
                VocalMuteOffsetSeconds = vocalMuteA,
                UseVocalStemGateB = true,
                VocalUnmuteOffsetBSeconds = duration - 0.15,
                LoopLengthBSeconds = loopLengthB,
                LoopRepeatCountB = loopRepeatsB
            };

            int steps = Math.Max(30, (int)(duration * 25));
            double stripEnd = barLenA * 2.0;
            for (int i = 0; i <= steps; i++)
            {
                double t = i * (duration / steps);
                // Bars 1-2: strip Track A's pop instrumental smoothly via HPF + volume fade
                float instVolA = t < stripEnd ? (float)Math.Cos((t / stripEnd) * Math.PI * 0.5) : 0.0f;
                float hpA = t < stripEnd ? (float)(30.0 + (t / stripEnd) * 2400.0) : 2500f;
                float lowA = t < stripEnd ? (float)(-24.0 * (t / stripEnd)) : -24f;

                // Bars 3-6: Track B's instrumental drum bridge rises with LPF opening 450 Hz -> 18 kHz
                double bridgeP = t <= stripEnd ? 0.0 : Math.Clamp((t - stripEnd) / Math.Max(0.5, duration - stripEnd), 0.0, 1.0);
                float instVolB = t <= stripEnd ? 0.0f : (float)(0.45 + 0.55 * bridgeP);
                float lpB = (float)(450.0 * Math.Pow(18000.0 / 450.0, bridgeP)); // exponential filter sweep

                // Track A's isolated vocal floats cleanly until vocalMuteA, then fades into reverb tail
                float vocalVolA = 0.85f;
                const double vocFade = 0.50;
                if (t >= vocalMuteA + vocFade) vocalVolA = 0.0f;
                else if (t > vocalMuteA) vocalVolA = 0.85f * (float)Math.Cos(((t - vocalMuteA) / vocFade) * Math.PI * 0.5);

                spec.Points.Add(new TransitionPoint
                {
                    TimeSeconds = t,
                    VolumeA = instVolA,
                    VolumeB = instVolB,
                    FilterCutoffA = hpA,
                    FilterCutoffB = lpB,
                    LowGainDbA = lowA,
                    MidGainDbA = 0f,
                    LowGainDbB = (float)(-12.0 * (1.0 - bridgeP)),
                    MidGainDbB = vocalVolA > 0.2f ? -3.0f : 0f,
                    VocalVolA = vocalVolA,
                    VocalVolB = t >= duration - 0.15 ? 1.0f : 0.0f,
                    TempoPercentB = lockedTempoB
                });
            }

            return spec;
        }

        /// <summary>
        /// Scenario-driven DJ FX planner: automatically chooses between VinylBrakeDrop (large BPM jump),
        /// BabyScratchDrop (Hip-Hop / R&B < 112 BPM), and BeatRollDrop (high-energy Club/House >= 115 BPM)
        /// using general musical heuristics.
        /// </summary>
        public static TransitionSpec PlanDjFxTransition(TrackData current, TrackData next, string forcedMode = null)
        {
            float effBpmDiff = TrackAnalysisService.CalculateEffectiveBpmDiff(current.Bpm, next.Bpm);
            string mode = forcedMode;
            if (string.IsNullOrEmpty(mode))
            {
                if (effBpmDiff > 12.0f) mode = "VinylBrakeDrop";
                else if (next.Bpm < 112.0f) mode = "BabyScratchDrop";
                else mode = "BeatRollDrop";
            }

            double barLenA = current.Bpm > 30 ? (60.0 / current.Bpm) * 4.0 : 2.0;
            double barLenB = next.Bpm > 30 ? (60.0 / next.Bpm) * 4.0 : 2.0;

            var bestPair = SelectBestCandidatePair(current, next, barLenA * 2.0);
            double exitAnchorA = RefineExitAnchorA(bestPair.ExitA.Time, current.Lyrics);
            double startOffsetB = SnapToBeatGrid(bestPair.EntryB.Time, next.FirstBeatSeconds, next.FirstDownbeatSeconds, next.Bpm, preferDownbeat: true);

            double duration = mode == "BeatRollDrop"
                ? Math.Clamp(barLenA * 2.0, 3.0, 4.5)   // 2-bar loop-halving buildup -> Drop B
                : mode == "BabyScratchDrop"
                    ? Math.Clamp(barLenA * 1.0, 1.8, 3.2) // 1-bar rhythmic baby scratch -> Drop B
                    : Math.Clamp(barLenA * 0.5, 0.8, 1.4); // 2-beat turntable brake -> Drop B

            double startOffsetA = SnapToBeatGrid(Math.Max(0.0, exitAnchorA - duration), current.FirstBeatSeconds, current.FirstDownbeatSeconds, current.Bpm, preferDownbeat: true);
            exitAnchorA = startOffsetA + duration;

            var spec = new TransitionSpec
            {
                DurationSeconds = duration,
                StartOffsetA = startOffsetA,
                ExitAnchorA = exitAnchorA,
                ExitReasonA = $"{bestPair.ExitA.Reason} [{mode}]",
                StartOffsetB = startOffsetB,
                DropAnchorB = startOffsetB,
                EntryReasonB = $"{bestPair.EntryB.Reason} [{mode}]",
                Style = mode,
                UseVinylBrakeA = mode == "VinylBrakeDrop",
                UseBeatRollA = mode == "BeatRollDrop",
                UseBabyScratchB = mode == "BabyScratchDrop",
                FxBarLengthSeconds = barLenA
            };

            int steps = Math.Max(20, (int)(duration * 25));
            for (int i = 0; i <= steps; i++)
            {
                double t = i * (duration / steps);
                bool atDrop = t >= duration - 0.04;
                spec.Points.Add(new TransitionPoint
                {
                    TimeSeconds = t,
                    VolumeA = atDrop ? 0.0f : 1.0f,
                    VolumeB = atDrop ? 1.0f : 0.0f,
                    FilterCutoffA = mode == "BeatRollDrop" ? (float)(30.0 + (t / duration) * 600.0) : 30f,
                    FilterCutoffB = 18000f,
                    LowGainDbA = mode == "BeatRollDrop" ? (float)(-12.0 * (t / duration)) : 0f,
                    MidGainDbA = 0f,
                    LowGainDbB = 0f,
                    MidGainDbB = 0f,
                    VocalVolA = atDrop ? 0.0f : 1.0f,
                    VocalVolB = atDrop ? 1.0f : 0.0f,
                    TempoPercentB = 100f
                });
            }

            return spec;
        }

        private static (MixCandidatePoint ExitA, MixCandidatePoint EntryB, double Score) SelectBestCandidatePair(
            TrackData current, TrackData next, double duration)
        {
            // Gather top structural Exit candidates on Track A
            var exitsA = new List<MixCandidatePoint>();
            if (current.ExitCandidates != null)
                exitsA.AddRange(current.ExitCandidates.Take(5));
            if (exitsA.Count == 0)
                exitsA.Add(ChooseStructuralExit(current));

            // Gather top structural Entry candidates on Track B (Intro, Drop, Chorus, Verse Beat 1 — nothing hard-banned!)
            var entriesB = new List<MixCandidatePoint>();
            entriesB.Add(new MixCandidatePoint { Time = 0.0, Reason = "Clean Intro @0.0s", Score = 0.90f });
            if (next.EntryCandidates != null)
                entriesB.AddRange(next.EntryCandidates.Take(4));
            if (next.Sections != null)
            {
                foreach (var sec in next.Sections
                    .Where(s => s.Start >= 0 && s.Start <= next.Duration.TotalSeconds * 0.65)
                    .Where(s => s.Type == TrackSectionType.Drop || s.Type == TrackSectionType.Chorus || s.Type == TrackSectionType.Verse)
                    .Take(5))
                {
                    if (!entriesB.Any(e => Math.Abs(e.Time - sec.Start) < 2.0))
                    {
                        float baseScore = (sec.Type == TrackSectionType.Drop || sec.Type == TrackSectionType.Chorus) ? 0.95f : 0.72f;
                        entriesB.Add(new MixCandidatePoint { Time = sec.Start, Reason = $"{sec.Type} Beat 1 @{sec.Start:F1}s", Score = baseScore });
                    }
                }
            }

            MixCandidatePoint bestExit = exitsA[0];
            MixCandidatePoint bestEntry = entriesB[0];
            double bestScore = double.NegativeInfinity;

            foreach (var ex in exitsA)
            {
                double startA = Math.Max(0.0, ex.Time - duration);
                bool midLyricA = current.Lyrics != null && current.Lyrics.Any(l =>
                    l.Start < ex.Time - 0.15 && l.End > ex.Time + 0.15 && (l.End - l.Start) <= 8.0);
                double energyA = ComputeWindowAverageEnergy(current, startA, ex.Time);

                foreach (var en in entriesB)
                {
                    double startB = en.Time;
                    double endB = Math.Min(next.Duration.TotalSeconds, startB + duration);
                    if (endB - startB < 4.0) continue;

                    // 1) Structural quality of Exit A + Entry B
                    double score = ex.Score * 0.30 + en.Score * 0.35;
                    if (midLyricA) score -= 0.40;

                    // Soft penalty if Entry B lands mid-lyric (not at a clean phrase/section boundary)
                    bool midLyricB = next.Lyrics != null && next.Lyrics.Any(l =>
                        l.Start < startB - 0.15 && l.End > startB + 0.15);
                    if (midLyricB) score -= 0.35;

                    // 2) Vocal clash penalty across the overlap window
                    double clashSec = ComputeVocalClashSeconds(current.Lyrics, startA, ex.Time, next.Lyrics, startB, endB);
                    if (clashSec < 0.3) score += 0.30;
                    else score -= Math.Min(0.55, clashSec * 0.12);

                    // 3) Energy continuity (avoid sudden energy cliffs)
                    double energyB = ComputeWindowAverageEnergy(next, startB, endB);
                    double energyDiff = Math.Abs(energyA - energyB);
                    score += Math.Max(0.0, 0.25 - energyDiff * 1.5);

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestExit = ex;
                        bestEntry = en;
                    }
                }
            }

            return (bestExit, bestEntry, bestScore);
        }

        private static double ComputeWindowAverageEnergy(TrackData track, double startSec, double endSec)
        {
            if (track?.SpectralMap == null || track.SpectralMap.Count == 0) return track?.Energy ?? 0.1;
            double sum = 0;
            int count = 0;
            foreach (var f in track.SpectralMap)
            {
                if (f.Length >= 4 && f[3] >= startSec && f[3] <= endSec)
                {
                    sum += (f[0] + f[1] + f[2]) / 3.0;
                    count++;
                }
            }
            return count > 0 ? sum / count : track.Energy;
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
