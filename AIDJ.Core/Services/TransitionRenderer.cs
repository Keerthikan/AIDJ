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

            int srcA = stemsA.IsAvailable
                ? Bass.CreateStream(stemsA.InstrumentalWavPath, 0, 0, BassFlags.Decode | BassFlags.Float)
                : Bass.CreateStream(trackA.Path, 0, 0, BassFlags.Decode | BassFlags.Float);
            int srcAVoc = stemsA.IsAvailable
                ? Bass.CreateStream(stemsA.VocalsWavPath, 0, 0, BassFlags.Decode | BassFlags.Float)
                : 0;
            int srcBDecode = Bass.CreateStream(trackB.Path, 0, 0, BassFlags.Decode | BassFlags.Float);
            if (srcA == 0 || srcBDecode == 0)
            {
                if (srcA != 0) Bass.StreamFree(srcA);
                if (srcAVoc != 0) Bass.StreamFree(srcAVoc);
                if (srcBDecode != 0) Bass.StreamFree(srcBDecode);
                return false;
            }

            int srcB = BassFx.TempoCreate(srcBDecode, BassFlags.Decode | BassFlags.FxFreeSource);
            if (srcB == 0)
            {
                // Fallback without tempo if TempoCreate fails
                srcB = srcBDecode;
            }

            try
            {
                if (!stemsA.IsAvailable)
                {
                    Bass.ChannelSetPosition(srcA, Bass.ChannelSeconds2Bytes(srcA, startA));
                }
                if (spec.StartOffsetB > 0)
                {
                    Bass.ChannelSetPosition(srcB, Bass.ChannelSeconds2Bytes(srcB, spec.StartOffsetB));
                }

                // Set up 3-band DJ EQ filters (LowShelf bass-swap @180Hz + PeakingEQ mid carve @1000Hz)
                int fxLowA = 0, fxMidA = 0, fxLowB = 0, fxMidB = 0;
                BQFParameters lowA = null, midA = null, lowB = null, midB = null;
                bool transitionStarted = false;
                bool transitionEnded = false;

                Bass.ChannelGetInfo(srcA, out var infoA);
                ChannelInfo infoAVoc = default;
                if (srcAVoc != 0) Bass.ChannelGetInfo(srcAVoc, out infoAVoc);
                Bass.ChannelGetInfo(srcB, out var infoB);

                int chunkFrames = (int)(SampleRate * ChunkSeconds);
                int chunkSamples = chunkFrames * Channels;

                using var pcmStream = new MemoryStream();
                using var writer = new BinaryWriter(pcmStream);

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
                            midB = new BQFParameters { lFilter = BQFType.PeakingEQ, fCenter = 1000f, fGain = pt.MidGainDbB, fBandwidth = 1.5f };

                            if (fxLowA != 0) Bass.FXSetParameters(fxLowA, lowA);
                            if (fxMidA != 0) Bass.FXSetParameters(fxMidA, midA);
                            if (fxLowB != 0) Bass.FXSetParameters(fxLowB, lowB);
                            if (fxMidB != 0) Bass.FXSetParameters(fxMidB, midB);
                        }
                        else
                        {
                            if (fxLowA != 0 && lowA != null) { lowA.fGain = pt.LowGainDbA; Bass.FXSetParameters(fxLowA, lowA); }
                            if (fxMidA != 0 && midA != null) { midA.fGain = pt.MidGainDbA; Bass.FXSetParameters(fxMidA, midA); }
                            if (fxLowB != 0 && lowB != null) { lowB.fGain = pt.LowGainDbB; Bass.FXSetParameters(fxLowB, lowB); }
                            if (fxMidB != 0 && midB != null) { midB.fGain = pt.MidGainDbB; Bass.FXSetParameters(fxMidB, midB); }
                        }

                        Bass.ChannelSetAttribute(srcB, ChannelAttribute.Tempo, pt.TempoPercentB - 100f);
                        volA = pt.VolumeA;
                        if (stemsA.IsAvailable && spec.UseVocalStemMuteA)
                        {
                            const double muteFade = 0.40;
                            if (relT >= audioSnappedMuteRelT + muteFade)
                                vocalVolA = 0.0f;
                            else if (relT > audioSnappedMuteRelT)
                                vocalVolA = (float)Math.Cos(((relT - audioSnappedMuteRelT) / muteFade) * Math.PI * 0.5);
                            else
                                vocalVolA = 1.0f;
                        }
                        else
                        {
                            vocalVolA = pt.VocalVolA;
                        }
                        volB = pt.VolumeB;
                    }
                    else if (inLeadOut)
                    {
                        if (!transitionEnded)
                        {
                            transitionEnded = true;
                            if (fxLowB != 0) { Bass.ChannelRemoveFX(srcB, fxLowB); fxLowB = 0; }
                            if (fxMidB != 0) { Bass.ChannelRemoveFX(srcB, fxMidB); fxMidB = 0; }
                            Bass.ChannelSetAttribute(srcB, ChannelAttribute.Tempo, 0f);
                        }
                        volA = 0.0f;
                        vocalVolA = 0.0f;
                        volB = 1.0f;
                    }

                    float[] bufA = (inLeadIn || inTransition)
                        ? ReadResampledStereoChunk(srcA, infoA, chunkFrames)
                        : null;
                    float[] bufAVoc = (srcAVoc != 0 && (inLeadIn || inTransition))
                        ? ReadResampledStereoChunk(srcAVoc, infoAVoc, chunkFrames)
                        : null;
                    float[] bufB = (inTransition || inLeadOut)
                        ? ReadResampledStereoChunk(srcB, infoB, chunkFrames)
                        : null;

                    for (int i = 0; i < chunkSamples; i++)
                    {
                        float sampleA = (bufA != null && i < bufA.Length) ? bufA[i] : 0f;
                        float sampleAVoc = (bufAVoc != null && i < bufAVoc.Length) ? bufAVoc[i] : 0f;
                        float sampleB = (bufB != null && i < bufB.Length) ? bufB[i] : 0f;

                        float s = (sampleA * volA) + (sampleAVoc * volA * vocalVolA) + (sampleB * volB);

                        // Soft clip / clamp to [-1, 1]
                        s = Math.Clamp(s, -1f, 1f);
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
