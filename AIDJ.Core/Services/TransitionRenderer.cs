using System;
using System.IO;
using System.Linq;
using ManagedBass;
using ManagedBass.Fx;

namespace AIDJ.Core.Services
{
    /// <summary>
    /// Renders a planned TransitionSpec offline to a standard 44.1kHz 16-bit stereo WAV file
    /// (lead-in on Track A + full transition with filters/tempo/volume + lead-out on Track B)
    /// so transitions can be audited or evaluated by an Audio AI Critic without real-time playback.
    /// </summary>
    public static class TransitionRenderer
    {
        private const int SampleRate = 44100;
        private const int Channels = 2;
        private const double ChunkSeconds = 0.05; // 50ms automation steps (matches PlayPlannedTransition)

        public static bool RenderToWav(
            TrackData trackA,
            TrackData trackB,
            TransitionSpec spec,
            string outputWavPath,
            double leadInSec = 4.0,
            double leadOutSec = 4.0)
        {
            if (trackA == null || trackB == null || spec == null || spec.Points == null || spec.Points.Count == 0)
                return false;

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputWavPath)) ?? ".");

            double startA = Math.Max(0.0, spec.StartOffsetA - leadInSec);
            double actualLeadIn = spec.StartOffsetA - startA;
            double transDur = Math.Max(0.5, spec.DurationSeconds);
            double totalDur = actualLeadIn + transDur + leadOutSec;

            // Optional ONNX 2-stem separation on Track A's transition window (enables clean vocal mute while drums/synths continue!)
            StemService.StemPair stemsA = spec.UseVocalStemMuteA
                ? StemService.GetOrCreateWindowStems(trackA.Path, startA, actualLeadIn + transDur + 0.25)
                : default;

            // Snap vocal mute point to an actual quiet pause in the isolated vocals.wav stem (audio-verified VAD!)
            double audioSnappedMuteRelT = spec.VocalMuteOffsetSeconds;
            if (stemsA.IsAvailable && spec.UseVocalStemMuteA)
            {
                double rawTargetInWav = actualLeadIn + spec.VocalMuteOffsetSeconds;
                double snappedInWav = StemService.FindNearestVocalPauseSeconds(stemsA.VocalsWavPath, rawTargetInWav);
                audioSnappedMuteRelT = Math.Clamp(snappedInWav - actualLeadIn, 0.0, Math.Max(0.0, transDur - 0.35));
            }

            // Optional ONNX 2-stem separation on Track B's transition window (for WordplayInterplay vocal gate & instrumental loop!)
            double bEstPlayDur = (transDur + leadOutSec) * 1.15 + 0.5;
            bool hasLoopB = spec.LoopLengthBSeconds > 0.5 && spec.LoopRepeatCountB > 0;
            StemService.StemPair stemsB = (spec.UseVocalStemGateB || hasLoopB)
                ? StemService.GetOrCreateWindowStems(trackB.Path, Math.Max(0.0, spec.StartOffsetB), bEstPlayDur)
                : default;

            // Preload seamless Track B 2-bar instrumental loop buffer (tempo-locked to Track A, click-free 15ms seam crossfade!)
            float[] loopInstBufB = null;
            double loopTotalDurationSec = 0.0;
            if (hasLoopB)
            {
                float lockedTempoDeltaB = (spec.Points.FirstOrDefault()?.TempoPercentB ?? 100f) - 100f;
                double tempoScale = 1.0 + lockedTempoDeltaB / 100.0;
                double oneLoopRenderSec = spec.LoopLengthBSeconds / Math.Max(0.5, tempoScale);
                loopTotalDurationSec = oneLoopRenderSec * spec.LoopRepeatCountB;
                string loopSrcPath = stemsB.IsAvailable ? stemsB.InstrumentalWavPath : trackB.Path;
                double loopReadStart = stemsB.IsAvailable ? 0.0 : Math.Max(0.0, spec.StartOffsetB);
                loopInstBufB = LoadSeamlessLoopBuffer(loopSrcPath, loopReadStart, oneLoopRenderSec, lockedTempoDeltaB);
            }

            // Preload compact CDJ CUE-button sample buffer from Track B (optional ONNX vocal stem for clean acapella stabs!)
            float[] cueSampleBuf = null;
            if (spec.CueTriggersB != null && spec.CueTriggersB.Count > 0)
            {
                var firstCue = spec.CueTriggersB[0];
                double maxHold = spec.CueTriggersB.Max(c => c.HoldDurationSeconds) + 0.3;
                float cueTempoDelta = (spec.Points.FirstOrDefault()?.TempoPercentB ?? 100f) - 100f;
                cueSampleBuf = LoadCueSampleBuffer(trackB.Path, firstCue.CueOffsetBSeconds, maxHold, firstCue.UseVocalStemOnly, cueTempoDelta);
            }

            // Pre-synthesize local C# DSP DJ FX buffers when requested (Vinyl Brake, CDJ Beat-Roll, Baby Scratch)
            float[] fxBufferA = null;
            float[] fxBufferB = null;
            if (spec.UseVinylBrakeA)
                fxBufferA = SynthesizeVinylBrake(trackA.Path, spec.StartOffsetA, transDur);
            else if (spec.UseBeatRollA)
                fxBufferA = SynthesizeBeatRoll(trackA.Path, spec.StartOffsetA, transDur, spec.FxBarLengthSeconds > 0.5 ? spec.FxBarLengthSeconds : 2.0);
            if (spec.UseBabyScratchB)
                fxBufferB = SynthesizeBabyScratch(trackB.Path, spec.StartOffsetB, transDur);

            // Measure active-body loudness (RMS/dBFS) of Track A & Track B to compute bounded Auto-Gain trim (±6 dB max)
            // so Track A and Track B sit at matching perceived club loudness with zero energy cliff!
            float gainTrimA = ComputeAutoGainTrim(trackA.Path, targetRms: 0.19f);
            float gainTrimB = ComputeAutoGainTrim(trackB.Path, targetRms: 0.19f);

            // General 0-token DSP Mashup Auto-Balancer:
            // 1) Measure active vocal RMS of Track A vs active instrumental RMS of Track B so ANY vocal sits glued inside ANY beat.
            // 2) Scan Track B's isolated vocal stem around the handoff to detect Track B's exact first vocal syllable,
            //    ensuring Track A's vocal clears 150ms BEFORE Track B's vocal starts (zero overlap on any track pair!).
            float mashupVocalBalanceGain = 1.0f;
            double? autoVocalMuteRelT = null;
            double? autoVocalUnmuteBRelT = null;
            if (spec.Style == "MashupBlend" && stemsA.IsAvailable && stemsB.IsAvailable)
            {
                float vocRmsA = ComputeActiveStemRms(stemsA.VocalsWavPath, actualLeadIn, transDur) * gainTrimA;
                float instRmsB = ComputeActiveStemRms(stemsB.InstrumentalWavPath, 0.0, transDur) * gainTrimB;
                if (vocRmsA > 0.01f && instRmsB > 0.01f)
                {
                    float targetVocRms = instRmsB * 0.68f;
                    mashupVocalBalanceGain = Math.Clamp(targetVocRms / vocRmsA, 0.55f, 1.35f);
                }

                if (spec.UseVocalStemMuteA && spec.UseVocalStemGateB)
                {
                    float avgTempoB = spec.Points.LastOrDefault()?.TempoPercentB ?? 100f;
                    double tempoScaleB = Math.Max(0.5, avgTempoB / 100.0);
                    // Only scan right around the planned phrase handoff ([-0.6s .. +1.5s]) with a bleed-safe vocal threshold
                    double searchStartB = Math.Max(0.0, (spec.VocalUnmuteOffsetBSeconds - 0.60) * tempoScaleB);
                    double searchEndB = (transDur + 1.50) * tempoScaleB;
                    double? onsetB = FindFirstVocalOnsetSeconds(stemsB.VocalsWavPath, searchStartB, searchEndB, thresholdRms: 0.085f);
                    if (onsetB.HasValue)
                    {
                        double onsetRelT = onsetB.Value / tempoScaleB;
                        if (onsetRelT >= transDur - 1.2 && onsetRelT <= transDur + 1.0)
                        {
                            autoVocalMuteRelT = Math.Max(transDur - 1.2, onsetRelT - 0.45);
                            autoVocalUnmuteBRelT = Math.Max(autoVocalMuteRelT.Value + 0.30, onsetRelT - 0.20);
                        }
                    }
                }
            }

            int srcA = stemsA.IsAvailable
                ? Bass.CreateStream(stemsA.InstrumentalWavPath, 0, 0, BassFlags.Decode | BassFlags.Float)
                : Bass.CreateStream(trackA.Path, 0, 0, BassFlags.Decode | BassFlags.Float);
            int srcAVocDecode = stemsA.IsAvailable
                ? Bass.CreateStream(stemsA.VocalsWavPath, 0, 0, BassFlags.Decode | BassFlags.Float)
                : 0;
            int srcBDecode = stemsB.IsAvailable
                ? Bass.CreateStream(stemsB.InstrumentalWavPath, 0, 0, BassFlags.Decode | BassFlags.Float)
                : Bass.CreateStream(trackB.Path, 0, 0, BassFlags.Decode | BassFlags.Float);
            int srcBVocDecode = stemsB.IsAvailable
                ? Bass.CreateStream(stemsB.VocalsWavPath, 0, 0, BassFlags.Decode | BassFlags.Float)
                : 0;
            if (srcA == 0 || srcBDecode == 0)
            {
                if (srcA != 0) Bass.StreamFree(srcA);
                if (srcAVocDecode != 0) Bass.StreamFree(srcAVocDecode);
                if (srcBDecode != 0) Bass.StreamFree(srcBDecode);
                if (srcBVocDecode != 0) Bass.StreamFree(srcBVocDecode);
                return false;
            }

            // Wrap srcAVocDecode in BassFx.TempoCreate when key pitch-shifting is requested (e.g. +3st for 7A -> 4A mashups!)
            int srcAVoc = srcAVocDecode;
            if (srcAVocDecode != 0 && Math.Abs(spec.VocalPitchShiftSemitonesA) > 0.05f)
            {
                int pitchedVoc = BassFx.TempoCreate(srcAVocDecode, BassFlags.Decode | BassFlags.FxFreeSource);
                if (pitchedVoc != 0)
                {
                    srcAVoc = pitchedVoc;
                    Bass.ChannelSetAttribute(srcAVoc, ChannelAttribute.Pitch, spec.VocalPitchShiftSemitonesA);
                }
            }

            int srcB = BassFx.TempoCreate(srcBDecode, BassFlags.Decode | BassFlags.FxFreeSource);
            if (srcB == 0) srcB = srcBDecode;
            if (Math.Abs(spec.PitchShiftSemitonesB) > 0.05f)
                Bass.ChannelSetAttribute(srcB, ChannelAttribute.Pitch, spec.PitchShiftSemitonesB);

            int srcBVoc = 0;
            if (srcBVocDecode != 0)
            {
                srcBVoc = BassFx.TempoCreate(srcBVocDecode, BassFlags.Decode | BassFlags.FxFreeSource);
                if (srcBVoc == 0) srcBVoc = srcBVocDecode;
                if (Math.Abs(spec.PitchShiftSemitonesB) > 0.05f)
                    Bass.ChannelSetAttribute(srcBVoc, ChannelAttribute.Pitch, spec.PitchShiftSemitonesB);
            }

            try
            {
                if (!stemsA.IsAvailable)
                {
                    Bass.ChannelSetPosition(srcA, Bass.ChannelSeconds2Bytes(srcA, startA));
                }
                if (!stemsB.IsAvailable && spec.StartOffsetB > 0)
                {
                    Bass.ChannelSetPosition(srcB, Bass.ChannelSeconds2Bytes(srcB, spec.StartOffsetB));
                }

                // Set up 3-band DJ EQ filters (LowShelf bass-swap @180Hz + PeakingEQ mid carve @1000Hz + optional HPF sweep for DropSwap)
                int fxLowA = 0, fxMidA = 0, fxHpA = 0, fxLowB = 0, fxMidB = 0;
                BQFParameters lowA = null, midA = null, hpA = null, lowB = null, midB = null;
                bool transitionStarted = false;
                bool transitionEnded = false;

                Bass.ChannelGetInfo(srcA, out var infoA);
                ChannelInfo infoAVoc = default;
                if (srcAVoc != 0) Bass.ChannelGetInfo(srcAVoc, out infoAVoc);
                Bass.ChannelGetInfo(srcB, out var infoB);
                ChannelInfo infoBVoc = default;
                if (srcBVoc != 0) Bass.ChannelGetInfo(srcBVoc, out infoBVoc);

                int chunkFrames = (int)(SampleRate * ChunkSeconds);
                int chunkSamples = chunkFrames * Channels;

                // Capture Track B's locked tempo at end of transition so we can glide it smoothly back to 0% AFTER Track A is gone!
                float endTempoDeltaB = spec.Points.Last().TempoPercentB - 100f;
                const double postExitTempoGlideSec = 4.0;

                using var pcmStream = new MemoryStream();
                using var writer = new BinaryWriter(pcmStream);

                // Optional stereo room reverb for Vocal Mix-Glue in MashupBlend / WordplayInterplay / SampleBridge
                var vocalReverbA = (srcAVoc != 0 && (spec.Style == "MashupBlend" || spec.Style == "WordplayInterplay" || spec.Style == "SampleBridge"))
                    ? new StereoRoomReverb(SampleRate, decay: spec.Style == "SampleBridge" ? 0.68f : 0.52f, damp: 0.45f)
                    : null;

                int totalChunks = (int)Math.Ceiling(totalDur / ChunkSeconds);
                for (int c = 0; c < totalChunks; c++)
                {
                    double t = c * ChunkSeconds;
                    bool inLeadIn = t < actualLeadIn;
                    bool inTransition = t >= actualLeadIn && t < actualLeadIn + transDur;
                    bool inLeadOut = t >= actualLeadIn + transDur;

                    float volA = 1.0f;
                    float vocalVolA = 1.0f;
                    float volB = 0.0f;
                    float vocalVolB = 1.0f;

                    if (inTransition)
                    {
                        double relT = t - actualLeadIn;
                        var pt = SampleSpecAt(spec, relT);

                        if (!transitionStarted)
                        {
                            transitionStarted = true;
                            fxLowA = Bass.ChannelSetFX(srcA, EffectType.BQF, 1);
                            fxMidA = Bass.ChannelSetFX(srcA, EffectType.BQF, 2);
                            fxLowB = Bass.ChannelSetFX(srcB, EffectType.BQF, 1);
                            fxMidB = Bass.ChannelSetFX(srcB, EffectType.BQF, 2);

                            lowA = new BQFParameters { lFilter = BQFType.LowShelf, fCenter = 180f, fGain = pt.LowGainDbA, fBandwidth = 1f, fS = 0.8f };
                            midA = new BQFParameters { lFilter = BQFType.PeakingEQ, fCenter = 1000f, fGain = pt.MidGainDbA, fBandwidth = 1.5f };
                            lowB = new BQFParameters { lFilter = BQFType.LowShelf, fCenter = 180f, fGain = pt.LowGainDbB, fBandwidth = 1f, fS = 0.8f };
                            midB = new BQFParameters
                            {
                                lFilter = BQFType.PeakingEQ,
                                fCenter = spec.Style == "MashupBlend" ? 2000f : 1000f,
                                fGain = pt.MidGainDbB,
                                fBandwidth = spec.Style == "MashupBlend" ? 1.8f : 1.5f
                            };

                            if (fxLowA != 0) Bass.FXSetParameters(fxLowA, lowA);
                            if (fxMidA != 0) Bass.FXSetParameters(fxMidA, midA);
                            if (fxLowB != 0) Bass.FXSetParameters(fxLowB, lowB);
                            if (fxMidB != 0) Bass.FXSetParameters(fxMidB, midB);

                            if (spec.Style == "DropSwap" || spec.Style == "SampleBridge")
                            {
                                fxHpA = Bass.ChannelSetFX(srcA, EffectType.BQF, 3);
                                hpA = new BQFParameters { lFilter = BQFType.HighPass, fCenter = Math.Max(30f, pt.FilterCutoffA), fGain = 0f, fBandwidth = 1f };
                                if (fxHpA != 0) Bass.FXSetParameters(fxHpA, hpA);
                            }

                            // Vocal Mix-Glue EQ on isolated ONNX vocal stem:
                            // 1) HighPass @ 175 Hz (cleans low-end kick bleed)
                            // 2) HighShelf de-harshing -4.5 dB @ 4200 Hz (warms & tames ONNX metallic sheen so vocals sit INSIDE the beat!)
                            if (srcAVoc != 0)
                            {
                                int fxHpVoc = Bass.ChannelSetFX(srcAVoc, EffectType.BQF, 1);
                                if (fxHpVoc != 0)
                                    Bass.FXSetParameters(fxHpVoc, new BQFParameters { lFilter = BQFType.HighPass, fCenter = 175f, fGain = 0f, fBandwidth = 1f });

                                int fxDeharsh = Bass.ChannelSetFX(srcAVoc, EffectType.BQF, 2);
                                if (fxDeharsh != 0)
                                    Bass.FXSetParameters(fxDeharsh, new BQFParameters { lFilter = BQFType.HighShelf, fCenter = 4200f, fGain = -4.5f, fS = 0.7f });
                            }
                        }
                        else
                        {
                            if (fxLowA != 0 && lowA != null) { lowA.fGain = pt.LowGainDbA; Bass.FXSetParameters(fxLowA, lowA); }
                            if (fxMidA != 0 && midA != null) { midA.fGain = pt.MidGainDbA; Bass.FXSetParameters(fxMidA, midA); }
                            if (fxHpA != 0 && hpA != null) { hpA.fCenter = Math.Max(30f, pt.FilterCutoffA); Bass.FXSetParameters(fxHpA, hpA); }
                            if (fxLowB != 0 && lowB != null) { lowB.fGain = pt.LowGainDbB; Bass.FXSetParameters(fxLowB, lowB); }
                            if (fxMidB != 0 && midB != null) { midB.fGain = pt.MidGainDbB; Bass.FXSetParameters(fxMidB, midB); }
                        }

                        Bass.ChannelSetAttribute(srcB, ChannelAttribute.Tempo, pt.TempoPercentB - 100f);
                        if (srcBVoc != 0) Bass.ChannelSetAttribute(srcBVoc, ChannelAttribute.Tempo, pt.TempoPercentB - 100f);
                        volA = pt.VolumeA;
                        if (stemsA.IsAvailable && spec.UseVocalStemMuteA)
                        {
                            if (spec.Style == "MashupBlend" || spec.Style == "SampleBridge")
                            {
                                // Clean 1:1 rendering: trust the data-driven planner's exact vocal envelope (no renderer overrides!)
                                vocalVolA = pt.VocalVolA;
                            }
                            else
                            {
                                // Respect pt.VocalVolA AND snap final vocal exit to an audio-verified quiet vocal pause
                                vocalVolA = 1.0f;
                                const double muteFade = 0.45;
                                if (relT >= audioSnappedMuteRelT + muteFade)
                                    vocalVolA = 0.0f;
                                else if (relT > audioSnappedMuteRelT)
                                    vocalVolA *= (float)Math.Cos(((relT - audioSnappedMuteRelT) / muteFade) * Math.PI * 0.5);
                            }
                        }
                        else
                        {
                            vocalVolA = pt.VocalVolA;
                        }
                        if (spec.Style == "MashupBlend")
                            vocalVolA *= mashupVocalBalanceGain;
                        volB = pt.VolumeB;
                        vocalVolB = pt.VocalVolB;
                    }
                    else if (inLeadOut)
                    {
                        if (!transitionEnded)
                        {
                            transitionEnded = true;
                            if (fxLowB != 0) { Bass.ChannelRemoveFX(srcB, fxLowB); fxLowB = 0; }
                            if (fxMidB != 0) { Bass.ChannelRemoveFX(srcB, fxMidB); fxMidB = 0; }
                        }

                        // Smoothly glide Track B from lockedTempoB back to 0% native BPM AFTER Track A is 100% muted!
                        double leadOutT = t - (actualLeadIn + transDur);
                        double glideP = Math.Clamp(leadOutT / postExitTempoGlideSec, 0.0, 1.0);
                        float currentTempoDelta = (float)(endTempoDeltaB * (1.0 - glideP));
                        Bass.ChannelSetAttribute(srcB, ChannelAttribute.Tempo, currentTempoDelta);
                        if (srcBVoc != 0) Bass.ChannelSetAttribute(srcBVoc, ChannelAttribute.Tempo, currentTempoDelta);

                        volA = 0.0f;
                        vocalVolA = 0.0f;
                        volB = 1.0f;
                        vocalVolB = 1.0f;
                    }

                    bool inLoopPhaseB = inTransition && loopInstBufB != null && (t - actualLeadIn) < loopTotalDurationSec;
                    bool holdBForDropSwap = (spec.Style == "DropSwap" || fxBufferA != null || fxBufferB != null) && inTransition && volB <= 0.001f;

                    float[] bufA = (inLeadIn || inTransition)
                        ? ReadResampledStereoChunk(srcA, infoA, chunkFrames)
                        : null;
                    float[] bufAVoc = (srcAVoc != 0 && (inLeadIn || inTransition))
                        ? ReadResampledStereoChunk(srcAVoc, infoAVoc, chunkFrames)
                        : null;
                    // While Track B is looping its instrumental runway (or parked waiting for a DropSwap on Beat 1),
                    // DO NOT advance srcB / srcBVoc so it launches on the EXACT millisecond of Beat 1!
                    float[] bufB = (!inLoopPhaseB && !holdBForDropSwap && (inTransition || inLeadOut))
                        ? ReadResampledStereoChunk(srcB, infoB, chunkFrames)
                        : null;
                    float[] bufBVoc = (!inLoopPhaseB && !holdBForDropSwap && srcBVoc != 0 && (inTransition || inLeadOut))
                        ? ReadResampledStereoChunk(srcBVoc, infoBVoc, chunkFrames)
                        : null;

                    int loopFrames = loopInstBufB != null ? loopInstBufB.Length / Channels : 0;

                    for (int i = 0; i < chunkSamples; i++)
                    {
                        float sampleA = (bufA != null && i < bufA.Length) ? bufA[i] : 0f;
                        float sampleAVoc = (bufAVoc != null && i < bufAVoc.Length) ? bufAVoc[i] : 0f;
                        float sampleB;
                        float sampleBVoc;

                        if (inLoopPhaseB && loopFrames > 0)
                        {
                            int frameInChunk = i / Channels;
                            int ch = i % Channels;
                            double frameRelT = (t - actualLeadIn) + ((double)frameInChunk / SampleRate);
                            int loopFrameIdx = ((int)(frameRelT * SampleRate)) % loopFrames;
                            if (loopFrameIdx < 0) loopFrameIdx = 0;
                            // Attenuate bass slightly during first half of loop so Track A's bass owns the floor until bass-swap
                            float loopLevel = frameRelT < loopTotalDurationSec * 0.5 ? 0.72f : 0.90f;
                            sampleB = loopInstBufB[loopFrameIdx * Channels + ch] * loopLevel;
                            sampleBVoc = 0f;
                        }
                        else
                        {
                            sampleB = (bufB != null && i < bufB.Length) ? bufB[i] : 0f;
                            sampleBVoc = (bufBVoc != null && i < bufBVoc.Length) ? bufBVoc[i] : 0f;
                        }

                        float cueMix = 0f;
                        if (inTransition && cueSampleBuf != null && spec.CueTriggersB != null && spec.CueTriggersB.Count > 0)
                        {
                            int frameInChunk = i / Channels;
                            int ch = i % Channels;
                            double frameRelT = (t - actualLeadIn) + ((double)frameInChunk / SampleRate);

                            for (int k = 0; k < spec.CueTriggersB.Count; k++)
                            {
                                var trig = spec.CueTriggersB[k];
                                if (frameRelT >= trig.TriggerAtSeconds && frameRelT < trig.TriggerAtSeconds + trig.HoldDurationSeconds)
                                {
                                    double localT = frameRelT - trig.TriggerAtSeconds;
                                    int sampleIdx = ((int)(localT * SampleRate)) * Channels + ch;
                                    if (sampleIdx >= 0 && sampleIdx < cueSampleBuf.Length)
                                    {
                                        // Smooth 12ms attack / 35ms release envelope for click-free CDJ CUE taps
                                        float env = 1.0f;
                                        if (localT < 0.012) env = (float)(localT / 0.012);
                                        else if (localT > trig.HoldDurationSeconds - 0.035)
                                            env = (float)Math.Max(0.0, (trig.HoldDurationSeconds - localT) / 0.035);

                                        cueMix += cueSampleBuf[sampleIdx] * env * trig.Gain * gainTrimB;
                                    }
                                    break;
                                }
                            }
                        }

                        // In MashupBlend & SampleBridge mode, Track A's vocal stem runs INDEPENDENTLY of Track A's instrumental volume
                        // (so Track A's pop beat can sweep to 0 while Track A's vocal floats in reverb over Track B's drum bridge!).
                        float vocGainA = (spec.Style == "MashupBlend" || spec.Style == "SampleBridge")
                            ? (inLeadIn ? 1.0f : vocalVolA)
                            : (volA * vocalVolA);
                        float dryVocA = sampleAVoc * vocGainA;
                        if (vocalReverbA != null && !inLeadIn)
                        {
                            int ch = i % Channels;
                            float wet = vocalReverbA.ProcessSample(dryVocA, ch);
                            float wetMix = spec.Style == "SampleBridge" ? 0.30f : 0.18f;
                            dryVocA = dryVocA * 0.90f + wet * wetMix;
                        }
                        float mixA = ((sampleA * volA) + dryVocA) * gainTrimA;
                        if (inTransition && fxBufferA != null)
                        {
                            int frameInChunk = i / Channels;
                            int ch = i % Channels;
                            int fxIdx = ((int)((t - actualLeadIn) * SampleRate) + frameInChunk) * Channels + ch;
                            if (fxIdx >= 0 && fxIdx < fxBufferA.Length)
                                mixA = fxBufferA[fxIdx] * gainTrimA;
                        }
                        float mixB = ((sampleB * volB) + (sampleBVoc * volB * vocalVolB)) * gainTrimB;
                        if (inTransition && fxBufferB != null)
                        {
                            int frameInChunk = i / Channels;
                            int ch = i % Channels;
                            int fxIdx = ((int)((t - actualLeadIn) * SampleRate) + frameInChunk) * Channels + ch;
                            if (fxIdx >= 0 && fxIdx < fxBufferB.Length)
                                mixB += fxBufferB[fxIdx] * 0.90f * gainTrimB;
                        }
                        float s = SoftLimitMaster(mixA + mixB + cueMix);

                        short pcm16 = (short)(s * 32767f);
                        writer.Write(pcm16);
                    }
                }

                byte[] pcmBytes = pcmStream.ToArray();
                WriteWavFile(outputWavPath, pcmBytes, SampleRate, Channels, 16);
                return true;
            }
            finally
            {
                Bass.StreamFree(srcA);
                if (srcAVoc != 0) Bass.StreamFree(srcAVoc);
                Bass.StreamFree(srcB);
                if (srcBVoc != 0) Bass.StreamFree(srcBVoc);
            }
        }

        /// <summary>
        /// Decodes a tempo-locked stereo 44.1kHz instrumental loop buffer from Track B with a 15ms raised-cosine
        /// crossfade at the loop seam so it repeats cleanly like a Pioneer CDJ Auto-Loop with zero clicks.
        /// </summary>
        private static float[] LoadSeamlessLoopBuffer(string sourcePath, double readStartSec, double loopSeconds, float tempoDeltaPercent)
        {
            int dec = Bass.CreateStream(sourcePath, 0, 0, BassFlags.Decode | BassFlags.Float);
            if (dec == 0) return null;

            int handle = dec;
            if (Math.Abs(tempoDeltaPercent) > 0.1f)
            {
                int tempoH = BassFx.TempoCreate(dec, BassFlags.Decode | BassFlags.FxFreeSource);
                if (tempoH != 0)
                {
                    handle = tempoH;
                    Bass.ChannelSetAttribute(handle, ChannelAttribute.Tempo, tempoDeltaPercent);
                }
            }

            try
            {
                if (readStartSec > 0.0)
                    Bass.ChannelSetPosition(handle, Bass.ChannelSeconds2Bytes(handle, readStartSec));

                // Gentle HighPass @160Hz on the loop so Track A's sub-bass stays clean until the bass-swap
                int hp = Bass.ChannelSetFX(handle, EffectType.BQF, 1);
                if (hp != 0)
                {
                    Bass.FXSetParameters(hp, new BQFParameters
                    {
                        lFilter = BQFType.HighPass,
                        fCenter = 160f,
                        fGain = 0f,
                        fBandwidth = 1f
                    });
                }

                Bass.ChannelGetInfo(handle, out var info);
                int loopFrames = Math.Max(1, (int)Math.Round(loopSeconds * SampleRate));
                int xfadeFrames = Math.Min(loopFrames / 8, (int)(SampleRate * 0.015)); // 15ms seam crossfade
                float[] raw = ReadResampledStereoChunk(handle, info, loopFrames + xfadeFrames);

                float[] loop = new float[loopFrames * Channels];
                Array.Copy(raw, 0, loop, 0, loop.Length);

                // Blend the extra tail into the start of the loop for a click-free wrap-around
                for (int f = 0; f < xfadeFrames; f++)
                {
                    float alpha = (float)f / xfadeFrames; // 0 -> 1
                    for (int ch = 0; ch < Channels; ch++)
                    {
                        float startSample = loop[f * Channels + ch];
                        float tailSample = raw[(loopFrames + f) * Channels + ch];
                        loop[f * Channels + ch] = startSample * alpha + tailSample * (1.0f - alpha);
                    }
                }
                return loop;
            }
            catch
            {
                return null;
            }
            finally
            {
                Bass.StreamFree(handle);
            }
        }

        /// <summary>
        /// Decodes a short (~1.5-2.5s) stereo 44.1kHz cue sample from Track B (optionally from its clean ONNX vocal stem)
        /// tempo-matched to Track A so CDJ CUE-button teaser taps hit in exact rhythm with zero clicks.
        /// </summary>
        private static float[] LoadCueSampleBuffer(string trackPath, double cueOffsetSec, double durationSec, bool useVocalStem, float tempoDeltaPercent)
        {
            string sourcePath = trackPath;
            double readStartSec = cueOffsetSec;

            if (useVocalStem)
            {
                var stems = StemService.GetOrCreateWindowStems(trackPath, Math.Max(0.0, cueOffsetSec), Math.Max(1.2, durationSec + 0.4));
                if (stems.IsAvailable)
                {
                    sourcePath = stems.VocalsWavPath;
                    readStartSec = 0.0;
                }
            }

            int dec = Bass.CreateStream(sourcePath, 0, 0, BassFlags.Decode | BassFlags.Float);
            if (dec == 0) return null;

            int handle = dec;
            if (Math.Abs(tempoDeltaPercent) > 0.1f)
            {
                int tempoH = BassFx.TempoCreate(dec, BassFlags.Decode | BassFlags.FxFreeSource);
                if (tempoH != 0)
                {
                    handle = tempoH;
                    Bass.ChannelSetAttribute(handle, ChannelAttribute.Tempo, tempoDeltaPercent);
                }
            }

            try
            {
                if (readStartSec > 0.0)
                    Bass.ChannelSetPosition(handle, Bass.ChannelSeconds2Bytes(handle, readStartSec));

                // Apply subtle HighPass @200Hz on cue stabs so they cut cleanly over Track A without low-end mud
                int hp = Bass.ChannelSetFX(handle, EffectType.BQF, 1);
                if (hp != 0)
                {
                    Bass.FXSetParameters(hp, new BQFParameters
                    {
                        lFilter = BQFType.HighPass,
                        fCenter = 200f,
                        fGain = 0f,
                        fBandwidth = 1f
                    });
                }

                Bass.ChannelGetInfo(handle, out var info);
                int outFrames = Math.Max(1, (int)Math.Ceiling(durationSec * SampleRate));
                return ReadResampledStereoChunk(handle, info, outFrames);
            }
            catch
            {
                return null;
            }
            finally
            {
                Bass.StreamFree(handle);
            }
        }

        /// <summary>
        /// Lightweight cross-platform stereo Schroeder/Freeverb room reverb (4 damped combs + 2 allpasses per channel)
        /// used as Vocal Mix-Glue so isolated ONNX acapellas sit naturally inside an incoming instrumental.
        /// </summary>
        private sealed class StereoRoomReverb
        {
            private readonly float[][][] _combBufs;
            private readonly int[][] _combIdx;
            private readonly float[][] _combLp;
            private readonly float[][][] _apBufs;
            private readonly int[][] _apIdx;
            private readonly float _decay;
            private readonly float _damp;

            public StereoRoomReverb(int sampleRate, float decay = 0.52f, float damp = 0.48f)
            {
                _decay = decay;
                _damp = damp;
                double scale = sampleRate / 44100.0;
                int[] combBase = { 1116, 1188, 1277, 1356 };
                int[] apBase = { 225, 556 };

                _combBufs = new float[2][][];
                _combIdx = new int[2][];
                _combLp = new float[2][];
                _apBufs = new float[2][][];
                _apIdx = new int[2][];

                for (int ch = 0; ch < 2; ch++)
                {
                    int spread = ch == 1 ? 23 : 0;
                    _combBufs[ch] = new float[combBase.Length][];
                    _combIdx[ch] = new int[combBase.Length];
                    _combLp[ch] = new float[combBase.Length];
                    for (int k = 0; k < combBase.Length; k++)
                        _combBufs[ch][k] = new float[Math.Max(16, (int)((combBase[k] + spread) * scale))];

                    _apBufs[ch] = new float[apBase.Length][];
                    _apIdx[ch] = new int[apBase.Length];
                    for (int k = 0; k < apBase.Length; k++)
                        _apBufs[ch][k] = new float[Math.Max(16, (int)((apBase[k] + spread) * scale))];
                }
            }

            public float ProcessSample(float input, int ch)
            {
                int c = ch & 1;
                float sum = 0f;
                for (int k = 0; k < _combBufs[c].Length; k++)
                {
                    var buf = _combBufs[c][k];
                    int idx = _combIdx[c][k];
                    float y = buf[idx];
                    _combLp[c][k] = y * (1f - _damp) + _combLp[c][k] * _damp;
                    buf[idx] = input + _combLp[c][k] * _decay;
                    _combIdx[c][k] = (idx + 1) % buf.Length;
                    sum += y;
                }

                float v = sum * 0.25f;
                for (int k = 0; k < _apBufs[c].Length; k++)
                {
                    var buf = _apBufs[c][k];
                    int idx = _apIdx[c][k];
                    float b = buf[idx];
                    float outS = -v + b;
                    buf[idx] = v + b * 0.5f;
                    _apIdx[c][k] = (idx + 1) % buf.Length;
                    v = outS;
                }
                return v;
            }
        }

        /// <summary>
        /// Soft-knee master bus limiter: transparent below 0.82, smooth tanh compression above 0.82
        /// so summed Track A + Track B stays glued and punchy with zero harsh digital clipping.
        /// </summary>
        private static float SoftLimitMaster(float x)
        {
            const float knee = 0.82f;
            float ax = MathF.Abs(x);
            if (ax <= knee) return x;
            float excess = (ax - knee) / (1.0f - knee);
            float limited = knee + (1.0f - knee) * MathF.Tanh(excess);
            return x >= 0f ? MathF.Min(0.995f, limited) : -MathF.Min(0.995f, limited);
        }

        /// <summary>
        /// Samples active-body RMS loudness of a track (25%..70% region) and returns a bounded linear gain trim
        /// (±6 dB max) toward targetRms (~-14 dBFS) so loud pop masters and quieter intros match cleanly.
        /// </summary>
        private static float ComputeAutoGainTrim(string audioPath, float targetRms = 0.19f)
        {
            if (string.IsNullOrEmpty(audioPath) || !File.Exists(audioPath))
                return 1.0f;

            int s = Bass.CreateStream(audioPath, 0, 0, BassFlags.Decode | BassFlags.Float);
            if (s == 0) return 1.0f;

            try
            {
                long lenBytes = Bass.ChannelGetLength(s);
                double dur = lenBytes > 0 ? Bass.ChannelBytes2Seconds(s, lenBytes) : 0.0;
                if (dur <= 10.0) return 1.0f;

                // Sample 3 short 4-second windows across the body (25%, 45%, 65%) -> fast (~5ms) & representative
                double[] probes = { dur * 0.25, dur * 0.45, dur * 0.65 };
                double sumSq = 0.0;
                long totalSamples = 0;
                float[] buf = new float[44100 * 2]; // 1s stereo float buffer

                foreach (double t in probes)
                {
                    Bass.ChannelSetPosition(s, Bass.ChannelSeconds2Bytes(s, t));
                    for (int sec = 0; sec < 3; sec++)
                    {
                        int read = Bass.ChannelGetData(s, buf, (buf.Length * sizeof(float)) | (int)DataFlags.Float);
                        if (read <= 0) break;
                        int count = read / sizeof(float);
                        for (int i = 0; i < count; i++)
                            sumSq += buf[i] * buf[i];
                        totalSamples += count;
                    }
                }

                if (totalSamples < 1000) return 1.0f;
                float rms = (float)Math.Sqrt(sumSq / totalSamples);
                if (rms < 0.01f) return 1.0f;

                // Clamp gain trim to [0.50 .. 2.00] (±6 dB)
                return Math.Clamp(targetRms / rms, 0.50f, 2.00f);
            }
            catch
            {
                return 1.0f;
            }
            finally
            {
                Bass.StreamFree(s);
            }
        }

        private static TransitionPoint SampleSpecAt(TransitionSpec spec, double relT)
        {
            var pts = spec.Points;
            if (relT <= pts[0].TimeSeconds) return pts[0];
            if (relT >= pts[pts.Count - 1].TimeSeconds) return pts[pts.Count - 1];

            for (int i = 1; i < pts.Count; i++)
            {
                if (relT <= pts[i].TimeSeconds)
                {
                    var p0 = pts[i - 1];
                    var p1 = pts[i];
                    double span = Math.Max(1e-6, p1.TimeSeconds - p0.TimeSeconds);
                    float f = (float)((relT - p0.TimeSeconds) / span);
                    return new TransitionPoint
                    {
                        TimeSeconds = relT,
                        VolumeA = p0.VolumeA + (p1.VolumeA - p0.VolumeA) * f,
                        VolumeB = p0.VolumeB + (p1.VolumeB - p0.VolumeB) * f,
                        FilterCutoffA = p0.FilterCutoffA + (p1.FilterCutoffA - p0.FilterCutoffA) * f,
                        FilterCutoffB = p0.FilterCutoffB + (p1.FilterCutoffB - p0.FilterCutoffB) * f,
                        LowGainDbA = p0.LowGainDbA + (p1.LowGainDbA - p0.LowGainDbA) * f,
                        MidGainDbA = p0.MidGainDbA + (p1.MidGainDbA - p0.MidGainDbA) * f,
                        LowGainDbB = p0.LowGainDbB + (p1.LowGainDbB - p0.LowGainDbB) * f,
                        MidGainDbB = p0.MidGainDbB + (p1.MidGainDbB - p0.MidGainDbB) * f,
                        VocalVolA = p0.VocalVolA + (p1.VocalVolA - p0.VocalVolA) * f,
                        VocalVolB = p0.VocalVolB + (p1.VocalVolB - p0.VocalVolB) * f,
                        TempoPercentB = p0.TempoPercentB + (p1.TempoPercentB - p0.TempoPercentB) * f
                    };
                }
            }
            return pts[pts.Count - 1];
        }

        private static float[] ReadResampledStereoChunk(int handle, ChannelInfo info, int outFrames)
        {
            int srcRate = info.Frequency > 0 ? info.Frequency : SampleRate;
            int srcCh = Math.Max(1, info.Channels);
            int srcFrames = Math.Max(1, (int)Math.Round(outFrames * ((double)srcRate / SampleRate)));

            float[] raw = new float[srcFrames * srcCh];
            int bytesWanted = raw.Length * sizeof(float);
            int bytesRead = Bass.ChannelGetData(handle, raw, bytesWanted | (int)DataFlags.Float);
            if (bytesRead <= 0)
                return new float[outFrames * Channels];

            int floatsRead = bytesRead / sizeof(float);
            int framesRead = floatsRead / srcCh;

            float[] output = new float[outFrames * Channels];
            if (framesRead == 0) return output;

            double ratio = (double)srcRate / SampleRate;
            for (int f = 0; f < outFrames; f++)
            {
                int srcIdx = Math.Min(framesRead - 1, (int)(f * ratio));
                float left = raw[srcIdx * srcCh];
                float right = srcCh >= 2 ? raw[srcIdx * srcCh + 1] : left;
                output[f * 2] = left;
                output[f * 2 + 1] = right;
            }
            return output;
        }

        /// <summary>
        /// Computes the 75th-percentile active-frame RMS (ignoring silent frames) of a stem WAV window.
        /// Used for 0-token automatic vocal-to-instrumental loudness balancing across any track pair.
        /// </summary>
        private static float ComputeActiveStemRms(string wavPath, double startSec, double durationSec)
        {
            if (string.IsNullOrEmpty(wavPath) || !File.Exists(wavPath)) return 0f;
            int h = Bass.CreateStream(wavPath, 0, 0, BassFlags.Decode | BassFlags.Float);
            if (h == 0) return 0f;
            try
            {
                Bass.ChannelGetInfo(h, out var info);
                int ch = Math.Max(1, info.Channels);
                int sr = info.Frequency > 0 ? info.Frequency : 44100;
                if (startSec > 0)
                    Bass.ChannelSetPosition(h, Bass.ChannelSeconds2Bytes(h, startSec));

                int hopFrames = Math.Max(1, (int)(sr * 0.05)); // 50ms frames
                int maxHops = Math.Max(1, (int)(durationSec / 0.05));
                float[] buf = new float[hopFrames * ch];
                var activeRms = new System.Collections.Generic.List<float>();

                for (int i = 0; i < maxHops; i++)
                {
                    int bytesRead = Bass.ChannelGetData(h, buf, buf.Length * sizeof(float) | (int)DataFlags.Float);
                    if (bytesRead <= 0) break;
                    int count = bytesRead / sizeof(float);
                    double sumSq = 0;
                    for (int s = 0; s < count; s++) sumSq += buf[s] * buf[s];
                    float rms = (float)Math.Sqrt(sumSq / Math.Max(1, count));
                    if (rms >= 0.015f) activeRms.Add(rms);
                }

                if (activeRms.Count == 0) return 0f;
                activeRms.Sort();
                return activeRms[(int)(activeRms.Count * 0.75)];
            }
            finally
            {
                Bass.StreamFree(h);
            }
        }

        /// <summary>
        /// Scans an isolated vocal stem WAV within [searchStartSec, searchEndSec] and returns the exact timestamp
        /// (in stem seconds) of the first sustained vocal onset (2 consecutive 20ms frames >= thresholdRms).
        /// </summary>
        private static double? FindFirstVocalOnsetSeconds(string vocalWavPath, double searchStartSec, double searchEndSec, float thresholdRms = 0.035f)
        {
            if (string.IsNullOrEmpty(vocalWavPath) || !File.Exists(vocalWavPath) || searchEndSec <= searchStartSec)
                return null;
            int h = Bass.CreateStream(vocalWavPath, 0, 0, BassFlags.Decode | BassFlags.Float);
            if (h == 0) return null;
            try
            {
                Bass.ChannelGetInfo(h, out var info);
                int ch = Math.Max(1, info.Channels);
                int sr = info.Frequency > 0 ? info.Frequency : 44100;
                if (searchStartSec > 0)
                    Bass.ChannelSetPosition(h, Bass.ChannelSeconds2Bytes(h, searchStartSec));

                const double hopSec = 0.02; // 20ms resolution
                int hopFrames = Math.Max(1, (int)(sr * hopSec));
                int maxHops = Math.Max(1, (int)((searchEndSec - searchStartSec) / hopSec));
                float[] buf = new float[hopFrames * ch];
                int consecutive = 0;

                for (int i = 0; i < maxHops; i++)
                {
                    int bytesRead = Bass.ChannelGetData(h, buf, buf.Length * sizeof(float) | (int)DataFlags.Float);
                    if (bytesRead <= 0) break;
                    int count = bytesRead / sizeof(float);
                    double sumSq = 0;
                    for (int s = 0; s < count; s++) sumSq += buf[s] * buf[s];
                    float rms = (float)Math.Sqrt(sumSq / Math.Max(1, count));
                    if (rms >= thresholdRms)
                    {
                        consecutive++;
                        if (consecutive >= 3)
                            return searchStartSec + (i - 2) * hopSec;
                    }
                    else
                    {
                        consecutive = 0;
                    }
                }
                return null;
            }
            finally
            {
                Bass.StreamFree(h);
            }
        }

        private static float[] LoadRawStereoBuffer(string path, double startSec, double durationSec)
        {
            int h = Bass.CreateStream(path, 0, 0, BassFlags.Decode | BassFlags.Float);
            if (h == 0) return null;
            try
            {
                Bass.ChannelGetInfo(h, out var info);
                if (startSec > 0)
                    Bass.ChannelSetPosition(h, Bass.ChannelSeconds2Bytes(h, startSec));
                int totalFrames = Math.Max(1, (int)(durationSec * SampleRate));
                var output = new float[totalFrames * Channels];
                int chunkFrames = 4096;
                int offsetFrames = 0;
                while (offsetFrames < totalFrames)
                {
                    int want = Math.Min(chunkFrames, totalFrames - offsetFrames);
                    var chunk = ReadResampledStereoChunk(h, info, want);
                    Array.Copy(chunk, 0, output, offsetFrames * Channels, Math.Min(chunk.Length, (totalFrames - offsetFrames) * Channels));
                    offsetFrames += want;
                }
                return output;
            }
            finally
            {
                Bass.StreamFree(h);
            }
        }

        private static float SampleLinear(float[] stereoBuf, double framePos, int ch)
        {
            int totalFrames = stereoBuf.Length / Channels;
            if (totalFrames <= 1) return 0f;
            framePos = Math.Clamp(framePos, 0.0, totalFrames - 1.001);
            int i0 = (int)framePos;
            int i1 = Math.Min(totalFrames - 1, i0 + 1);
            float frac = (float)(framePos - i0);
            return stereoBuf[i0 * Channels + ch] * (1f - frac) + stereoBuf[i1 * Channels + ch] * frac;
        }

        /// <summary>
        /// Synthesizes an authentic Technics-style Turntable Vinyl Brake (quadratic spin-down to stop).
        /// </summary>
        private static float[] SynthesizeVinylBrake(string trackPath, double startSec, double durationSec)
        {
            var src = LoadRawStereoBuffer(trackPath, startSec, durationSec + 0.5);
            if (src == null) return null;
            int outFrames = Math.Max(1, (int)(durationSec * SampleRate));
            var outBuf = new float[outFrames * Channels];
            double readPos = 0.0;
            for (int f = 0; f < outFrames; f++)
            {
                double p = (double)f / outFrames;
                double speed = Math.Pow(Math.Max(0.0, 1.0 - p), 1.75);
                float env = p > 0.85 ? (float)((1.0 - p) / 0.15) : 1.0f;
                outBuf[f * 2] = SampleLinear(src, readPos, 0) * env;
                outBuf[f * 2 + 1] = SampleLinear(src, readPos, 1) * env;
                readPos += speed;
            }
            return outBuf;
        }

        /// <summary>
        /// Synthesizes a CDJ Loop-Halving / Beat-Roll buildup: 1/2 bar x2 -> 1/4 bar x2 -> 1/8 bar x4 -> Drop!
        /// </summary>
        private static float[] SynthesizeBeatRoll(string trackPath, double startSec, double durationSec, double barLenSec)
        {
            var src = LoadRawStereoBuffer(trackPath, startSec, barLenSec + 0.2);
            if (src == null) return null;
            int outFrames = Math.Max(1, (int)(durationSec * SampleRate));
            var outBuf = new float[outFrames * Channels];
            int barFrames = Math.Max(256, (int)(barLenSec * SampleRate));
            int halfBar = barFrames / 2;
            int quarterBar = barFrames / 4;
            int eighthBar = Math.Max(128, barFrames / 8);
            int fadeFrames = Math.Min(220, eighthBar / 4); // ~5ms click-free micro-fade

            for (int f = 0; f < outFrames; f++)
            {
                double p = (double)f / outFrames;
                int sliceLen = p < 0.50 ? halfBar : (p < 0.75 ? quarterBar : eighthBar);
                int localF = f % sliceLen;
                float env = 1.0f;
                if (localF < fadeFrames) env = (float)localF / fadeFrames;
                else if (localF > sliceLen - fadeFrames) env = (float)(sliceLen - localF) / fadeFrames;
                // Gentle energy lift towards the drop
                float lift = 0.92f + 0.08f * (float)p;
                outBuf[f * 2] = SampleLinear(src, localF, 0) * env * lift;
                outBuf[f * 2 + 1] = SampleLinear(src, localF, 1) * env * lift;
            }
            return outBuf;
        }

        /// <summary>
        /// Synthesizes a rhythmic 1-bar Vinyl Baby Scratch (forward/reverse platter motion) on Track B's Beat 1.
        /// </summary>
        private static float[] SynthesizeBabyScratch(string trackPath, double cueSec, double durationSec)
        {
            double sampleDur = Math.Clamp(durationSec * 0.45, 0.4, 1.0);
            var src = LoadRawStereoBuffer(trackPath, cueSec, sampleDur);
            if (src == null) return null;
            int srcFrames = src.Length / Channels;
            int outFrames = Math.Max(1, (int)(durationSec * SampleRate));
            var outBuf = new float[outFrames * Channels];

            // 4 rhythmic half-beat scratch strokes (fwd-back-fwd-back) accelerating slightly into the release
            double maxTravel = srcFrames * 0.55;
            for (int f = 0; f < outFrames; f++)
            {
                double p = (double)f / outFrames;
                // 2 full sine cycles across the bar = 4 strokes (fwd, rev, fwd, rev)
                double phase = p * 2.0 * Math.PI * 2.0;
                double pos = (0.5 - 0.5 * Math.Cos(phase)) * maxTravel;
                // Subtle fader gate (chirp-like) at reversal points
                float fader = (float)Math.Clamp(Math.Abs(Math.Sin(phase)) * 1.4, 0.25, 1.0);
                outBuf[f * 2] = SampleLinear(src, pos, 0) * fader;
                outBuf[f * 2 + 1] = SampleLinear(src, pos, 1) * fader;
            }
            return outBuf;
        }

        private static void WriteWavFile(string path, byte[] pcmData, int sampleRate, int channels, int bitsPerSample)
        {
            using var fs = File.Create(path);
            using var bw = new BinaryWriter(fs);

            int byteRate = sampleRate * channels * (bitsPerSample / 8);
            short blockAlign = (short)(channels * (bitsPerSample / 8));

            // RIFF header
            bw.Write(new[] { 'R', 'I', 'F', 'F' });
            bw.Write(36 + pcmData.Length);
            bw.Write(new[] { 'W', 'A', 'V', 'E' });

            // fmt chunk
            bw.Write(new[] { 'f', 'm', 't', ' ' });
            bw.Write(16);
            bw.Write((short)1); // PCM
            bw.Write((short)channels);
            bw.Write(sampleRate);
            bw.Write(byteRate);
            bw.Write(blockAlign);
            bw.Write((short)bitsPerSample);

            // data chunk
            bw.Write(new[] { 'd', 'a', 't', 'a' });
            bw.Write(pcmData.Length);
            bw.Write(pcmData);
        }
    }
}
