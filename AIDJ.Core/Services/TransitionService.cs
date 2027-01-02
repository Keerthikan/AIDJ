using System;
using System.IO;
using System.Linq;
using ManagedBass;
using ManagedBass.Fx;
using System.Threading.Tasks;
using AIDJ.Core.Services;

namespace AIDJ.Core.Services
{
    public class TransitionService
    {
        // 1. STANDARD CROSSFADE (The Blend)
        public async Task Crossfade(int outgoingHandle, int incomingHandle, int durationMs)
        {
            // 1. Prepare incoming track B with low initial volume
            Bass.ChannelSetAttribute(incomingHandle, ChannelAttribute.Volume, 0);

            // 2. Optional: attenuate bass on track B at the start (e.g. high-pass / EQ)
            //    This would require Bass.ChannelSetFX with an appropriate EQ filter

            Bass.ChannelPlay(incomingHandle);

            // 3. Perform the smooth crossfade
            Bass.ChannelSlideAttribute(outgoingHandle, ChannelAttribute.Volume, 0, durationMs);
            Bass.ChannelSlideAttribute(incomingHandle, ChannelAttribute.Volume, 1, durationMs);

            // 4. "The Sweet Spot" - halfway through the mix
            await Task.Delay(durationMs / 2);

            // This is a potential "intuitive" switch point where track B could take over
            // (for example by removing any EQ filtering on B here).

            await Task.Delay(durationMs / 2 + 500);

            Bass.ChannelStop(outgoingHandle);
            Bass.StreamFree(outgoingHandle);
        }

        // 2. ECHO OUT (The Bail-out)
        public async Task EchoOut(int currentStream, int nextStream)
        {
            // Add Echo effect to current track
            int echo = Bass.ChannelSetFX(currentStream, EffectType.Echo, 1);
            var echoParams = new EchoParameters { fFeedback = 0.7f, fWetMix = 0.5f, fDelay = 0.5f };
            Bass.FXSetParameters(echo, echoParams);

            // Quickly slide volume down but keep echo tail
            Bass.ChannelSlideAttribute(currentStream, ChannelAttribute.Volume, 0, 1000);

            // Smash the next track in immediately
            Bass.ChannelPlay(nextStream);

            await Task.Delay(2000);
            Bass.ChannelStop(currentStream);
        }

        public async Task FilterSweep(int currentStream, int nextStream, int durationMs)
        {
            // Use FXType.BQF instead of EffectType.BiquadFilter
            int fxHandle = Bass.ChannelSetFX(currentStream, EffectType.BQF, 1);

            // Use BQFParameters instead of BiquadFilterParameters
            var filterParams = new BQFParameters
            {
                lFilter = BQFType.HighPass, // HighPass to sweep out the bass
                fCenter = 100f,
                fGain = 0,
                fBandwidth = 1f
            };
            Bass.FXSetParameters(fxHandle, filterParams);
            Bass.ChannelPlay(nextStream);

            // 3. Sweep the frequency
            int steps = 20;
            for (int i = 0; i < steps; i++)
            {
                filterParams.fCenter += (3000f - 100f) / steps;
                Bass.FXSetParameters(fxHandle, filterParams);

                await Task.Delay(durationMs / steps);
            }

            Bass.ChannelStop(currentStream);
        }

        // 3. STUDIO PRE-RENDERED TRANSITION (Live playback with full ONNX stems, auto-loops, MashupBlend & SampleBridge!)
        public async Task PlayPreRenderedTransition(int outgoingHandle, int incomingHandle, TransitionSpec spec, string preRenderedWavPath)
        {
            if (string.IsNullOrEmpty(preRenderedWavPath) || !File.Exists(preRenderedWavPath))
            {
                await PlayPlannedTransition(outgoingHandle, incomingHandle, spec);
                return;
            }

            int transHandle = Bass.CreateStream(preRenderedWavPath, 0, 0, BassFlags.Default);
            if (transHandle == 0)
            {
                await PlayPlannedTransition(outgoingHandle, incomingHandle, spec);
                return;
            }

            try
            {
                // Position incoming Track B right where the transition ends so the handoff is seamless
                double endOffsetB = spec.StartOffsetB + spec.DurationSeconds;
                if (spec.LoopRepeatCountB > 0 && spec.LoopLengthBSeconds > 0.5)
                    endOffsetB = spec.StartOffsetB + Math.Max(0.0, spec.DurationSeconds - spec.LoopLengthBSeconds * spec.LoopRepeatCountB);
                Bass.ChannelSetPosition(incomingHandle, Bass.ChannelSeconds2Bytes(incomingHandle, Math.Max(0.0, endOffsetB)));
                Bass.ChannelSetAttribute(incomingHandle, ChannelAttribute.Volume, 0f);

                // Seamless 40ms handoff from outgoingHandle -> studio pre-rendered transition WAV
                Bass.ChannelSetAttribute(transHandle, ChannelAttribute.Volume, 0f);
                Bass.ChannelPlay(transHandle);
                Bass.ChannelSlideAttribute(transHandle, ChannelAttribute.Volume, 1f, 40);
                Bass.ChannelSlideAttribute(outgoingHandle, ChannelAttribute.Volume, 0f, 40);
                await Task.Delay(50);
                Bass.ChannelStop(outgoingHandle);
                Bass.StreamFree(outgoingHandle);

                // Wait until 50ms before the transition WAV ends
                double transDurSec = Bass.ChannelBytes2Seconds(transHandle, Bass.ChannelGetLength(transHandle));
                int waitMs = Math.Max(0, (int)((transDurSec - 0.05) * 1000.0));
                if (waitMs > 0) await Task.Delay(waitMs);

                // Seamless 40ms handoff from transition WAV -> live incomingHandle
                Bass.ChannelPlay(incomingHandle);
                Bass.ChannelSlideAttribute(incomingHandle, ChannelAttribute.Volume, 1f, 40);
                Bass.ChannelSlideAttribute(transHandle, ChannelAttribute.Volume, 0f, 40);
                await Task.Delay(50);
                Bass.ChannelStop(transHandle);
            }
            finally
            {
                Bass.StreamFree(transHandle);
            }
        }

        // 4. PLANNED TRANSITION (Parametric AI plan)
        public async Task PlayPlannedTransition(int outgoingHandle, int incomingHandle, TransitionSpec spec)
        {
            if (spec == null || spec.Points == null || spec.Points.Count == 0)
                return;

            // Only adjust the start position for the incoming track (outgoing continues from its current position)
            if (spec.StartOffsetB > 0)
            {
                long bytesB = Bass.ChannelSeconds2Bytes(incomingHandle, spec.StartOffsetB);
                Bass.ChannelSetPosition(incomingHandle, bytesB);
            }

            // Set initial volumes & tempo on incoming track B
            var first = spec.Points[0];
            Bass.ChannelSetAttribute(outgoingHandle, ChannelAttribute.Volume, first.VolumeA);
            Bass.ChannelSetAttribute(incomingHandle, ChannelAttribute.Volume, first.VolumeB);
            Bass.ChannelSetAttribute(incomingHandle, ChannelAttribute.Tempo, first.TempoPercentB - 100f);

            // Set up 3-band style DJ EQ (LowShelf bass-swap @180Hz + PeakingEQ mid carve @1000Hz) on both decks
            int fxLowA = Bass.ChannelSetFX(outgoingHandle, EffectType.BQF, 1);
            int fxMidA = Bass.ChannelSetFX(outgoingHandle, EffectType.BQF, 2);
            int fxLowB = Bass.ChannelSetFX(incomingHandle, EffectType.BQF, 1);
            int fxMidB = Bass.ChannelSetFX(incomingHandle, EffectType.BQF, 2);

            var lowA = new BQFParameters { lFilter = BQFType.LowShelf, fCenter = 180f, fGain = first.LowGainDbA, fBandwidth = 1f, fS = 0.8f };
            var midA = new BQFParameters { lFilter = BQFType.PeakingEQ, fCenter = 1000f, fGain = first.MidGainDbA, fBandwidth = 1.5f };
            var lowB = new BQFParameters { lFilter = BQFType.LowShelf, fCenter = 180f, fGain = first.LowGainDbB, fBandwidth = 1f, fS = 0.8f };
            var midB = new BQFParameters { lFilter = BQFType.PeakingEQ, fCenter = 1000f, fGain = first.MidGainDbB, fBandwidth = 1.5f };

            if (fxLowA != 0) Bass.FXSetParameters(fxLowA, lowA);
            if (fxMidA != 0) Bass.FXSetParameters(fxMidA, midA);
            if (fxLowB != 0) Bass.FXSetParameters(fxLowB, lowB);
            if (fxMidB != 0) Bass.FXSetParameters(fxMidB, midB);

            // Start both streams
            Bass.ChannelPlay(outgoingHandle);
            Bass.ChannelPlay(incomingHandle);

            double lastTime = first.TimeSeconds;
            for (int i = 1; i < spec.Points.Count; i++)
            {
                var p = spec.Points[i];
                double dt = p.TimeSeconds - lastTime;
                if (dt < 0) dt = 0;

                // Volume
                Bass.ChannelSetAttribute(outgoingHandle, ChannelAttribute.Volume, p.VolumeA);
                Bass.ChannelSetAttribute(incomingHandle, ChannelAttribute.Volume, p.VolumeB);

                // 3-band DJ EQ (LowShelf bass-swap + Mid carve)
                if (fxLowA != 0) { lowA.fGain = p.LowGainDbA; Bass.FXSetParameters(fxLowA, lowA); }
                if (fxMidA != 0) { midA.fGain = p.MidGainDbA; Bass.FXSetParameters(fxMidA, midA); }
                if (fxLowB != 0) { lowB.fGain = p.LowGainDbB; Bass.FXSetParameters(fxLowB, lowB); }
                if (fxMidB != 0) { midB.fGain = p.MidGainDbB; Bass.FXSetParameters(fxMidB, midB); }

                // Tempo på B (fase-låst til A under blend, glider derefter tilbage til 0%)
                float tempoDelta = p.TempoPercentB - 100f;
                Bass.ChannelSetAttribute(incomingHandle, ChannelAttribute.Tempo, tempoDelta);

                if (dt > 0)
                    await Task.Delay((int)(dt * 1000));

                lastTime = p.TimeSeconds;
            }

            // Fjern EQ-filtrene på B, stop A helt, og lad B's tempo glide roligt tilbage til 0% EFTER A er ude!
            if (fxLowB != 0) Bass.ChannelRemoveFX(incomingHandle, fxLowB);
            if (fxMidB != 0) Bass.ChannelRemoveFX(incomingHandle, fxMidB);
            Bass.ChannelSetAttribute(incomingHandle, ChannelAttribute.Volume, 1f);

            // Finish: fade A completely out and let B continue
            Bass.ChannelSetAttribute(outgoingHandle, ChannelAttribute.Volume, 0);
            Bass.ChannelStop(outgoingHandle);
            Bass.StreamFree(outgoingHandle);

            float finalTempoDelta = spec.Points[spec.Points.Count - 1].TempoPercentB - 100f;
            if (System.Math.Abs(finalTempoDelta) > 0.1f)
            {
                // Non-blocking 4-second transparent tempo glide back to native BPM
                _ = Task.Run(async () =>
                {
                    const int glideSteps = 20;
                    for (int g = 1; g <= glideSteps; g++)
                    {
                        float d = finalTempoDelta * (1f - (float)g / glideSteps);
                        Bass.ChannelSetAttribute(incomingHandle, ChannelAttribute.Tempo, d);
                        await Task.Delay(200);
                    }
                    Bass.ChannelSetAttribute(incomingHandle, ChannelAttribute.Tempo, 0f);
                });
            }
            else
            {
                Bass.ChannelSetAttribute(incomingHandle, ChannelAttribute.Tempo, 0f);
            }
        }
    }
}
