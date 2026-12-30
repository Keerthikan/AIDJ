using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ManagedBass;

namespace AIDJ.Core.Services
{
    /// <summary>
    /// Multimodal AI DJ Planner powered by Gemini API (with direct audio listening).
    /// Sends compact 16kHz WAV previews of Track A's outgoing section and Track B's intro section
    /// alongside Beat-Grid + Lyrics metadata so Gemini can hear musical phrasing, rhyming chorus endings,
    /// non-musical video skits, and drum drops — then snaps Gemini's cue points onto the exact Beat-Grid
    /// and generates a phase-locked 3-band EQ + ONNX Vocal-Stem TransitionSpec.
    /// </summary>
    public class GeminiTransitionPlanner : ITransitionPlanner
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        private readonly HeuristicTransitionPlanner _fallback = new HeuristicTransitionPlanner();

        public string LastReasoning { get; private set; }
        public bool LastUsedGemini { get; private set; }

        private class GeminiDjDecision
        {
            [JsonPropertyName("startOffsetA_sec")] public double StartOffsetA { get; set; }
            [JsonPropertyName("exitAnchorA_sec")] public double ExitAnchorA { get; set; }
            [JsonPropertyName("startOffsetB_sec")] public double StartOffsetB { get; set; }
            [JsonPropertyName("vocalMuteA_offset_sec")] public double VocalMuteOffsetA { get; set; }
            [JsonPropertyName("durationBars")] public int DurationBars { get; set; }
            [JsonPropertyName("style")] public string Style { get; set; }
            [JsonPropertyName("useVocalStemMuteA")] public bool UseVocalStemMuteA { get; set; }
            [JsonPropertyName("reasoning")] public string Reasoning { get; set; }
        }

        public TransitionSpec Plan(TransitionContext ctx)
        {
            LastUsedGemini = false;
            LastReasoning = null;

            var baseline = _fallback.Plan(ctx);
            string apiKey = ResolveApiKey();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                Console.WriteLine("  [GeminiPlanner] No GEMINI_API_KEY found -> using heuristic fallback.");
                return baseline;
            }

            var decision = GetOrRequestDecision(ctx.Current, ctx.Next, baseline, apiKey);
            if (decision == null)
            {
                return baseline;
            }

            LastUsedGemini = true;
            LastReasoning = decision.Reasoning;
            return BuildSpecFromDecision(ctx.Current, ctx.Next, baseline, decision);
        }

        private static string ResolveApiKey()
        {
            string envKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
            if (!string.IsNullOrWhiteSpace(envKey))
                return envKey.Trim();

            string root = FindRepoRoot();
            string dotEnv = Path.Combine(root, ".env");
            if (File.Exists(dotEnv))
            {
                foreach (var raw in File.ReadAllLines(dotEnv))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("GEMINI_API_KEY=", StringComparison.OrdinalIgnoreCase))
                        return line.Substring("GEMINI_API_KEY=".Length).Trim().Trim('"');
                }
            }
            return null;
        }

        private static string ResolveModelName()
        {
            string envModel = Environment.GetEnvironmentVariable("GEMINI_MODEL");
            if (!string.IsNullOrWhiteSpace(envModel))
                return envModel.Trim();
            return "gemini-flash-latest";
        }

        private static string FindRepoRoot()
        {
            string[] starts = { Directory.GetCurrentDirectory(), AppContext.BaseDirectory };
            foreach (var start in starts)
            {
                var dir = new DirectoryInfo(start);
                while (dir != null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "AIDJ.sln")))
                        return dir.FullName;
                    dir = dir.Parent;
                }
            }
            return Directory.GetCurrentDirectory();
        }

        private static GeminiDjDecision GetOrRequestDecision(TrackData a, TrackData b, TransitionSpec baseline, string apiKey)
        {
            string root = FindRepoRoot();
            string cacheDir = Path.Combine(root, "AIDJ", "MusicLibrary", "GeminiPlans");
            Directory.CreateDirectory(cacheDir);

            string cacheKey = ComputeCacheKey(a, b);
            string cachePath = Path.Combine(cacheDir, $"{cacheKey}.json");

            if (File.Exists(cachePath))
            {
                try
                {
                    var cached = JsonSerializer.Deserialize<GeminiDjDecision>(File.ReadAllText(cachePath));
                    if (cached != null && cached.ExitAnchorA > 0)
                        return cached;
                }
                catch { }
            }

            // Prepare compact 16kHz mono WAV previews for Track A outgoing region and Track B incoming intro
            double durA = a.Duration.TotalSeconds;
            double durB = b.Duration.TotalSeconds;

            double winStartA = Math.Max(0.0, baseline.ExitAnchorA - 28.0);
            double winEndA = Math.Min(durA, baseline.ExitAnchorA + 18.0);
            if (winEndA - winStartA < 15.0) winStartA = Math.Max(0.0, durA - 40.0);

            double winStartB = 0.0;
            double winEndB = Math.Min(durB, 38.0);

            byte[] wavA = EncodeMono16kWavBytes(a.Path, winStartA, winEndA - winStartA);
            byte[] wavB = EncodeMono16kWavBytes(b.Path, winStartB, winEndB - winStartB);
            if (wavA == null || wavB == null)
            {
                Console.WriteLine("  [GeminiPlanner] Failed to extract audio previews -> fallback.");
                return null;
            }

            string prompt = BuildDjPrompt(a, b, baseline, winStartA, winEndA, winStartB, winEndB);

            string[] models = { ResolveModelName(), "gemini-3.5-flash-lite" };
            foreach (var model in models.Distinct())
            {
                var decision = CallGeminiAudioApi(apiKey, model, prompt, wavA, wavB);
                if (decision != null)
                {
                    File.WriteAllText(cachePath, JsonSerializer.Serialize(decision, new JsonSerializerOptions { WriteIndented = true }));
                    return decision;
                }
            }

            return null;
        }

        private static string BuildDjPrompt(
            TrackData a, TrackData b, TransitionSpec baseline,
            double winStartA, double winEndA, double winStartB, double winEndB)
        {
            var sb = new StringBuilder();
            sb.AppendLine("You are a world-class club DJ and music producer planning a seamless transition from Track A to Track B.");
            sb.AppendLine("You are given TWO audio clips:");
            sb.AppendLine($"- AUDIO CLIP 1 is Track A ('{a.Title}') from ABSOLUTE track time {winStartA:F1}s to {winEndA:F1}s. (So 0.0s in Clip 1 = {winStartA:F1}s in Track A!)");
            sb.AppendLine($"- AUDIO CLIP 2 is Track B ('{b.Title}') from ABSOLUTE track time {winStartB:F1}s to {winEndB:F1}s. (So 0.0s in Clip 2 = {winStartB:F1}s in Track B!)");
            sb.AppendLine();
            sb.AppendLine("TRACK METADATA:");
            sb.AppendLine($"Track A: '{a.Title}' | BPM={a.Bpm:F1} | Key={a.Key ?? "?"} | Duration={a.Duration.TotalSeconds:F1}s | FirstDownbeat={a.FirstDownbeatSeconds:F3}s");
            sb.AppendLine($"Track B: '{b.Title}' | BPM={b.Bpm:F1} | Key={b.Key ?? "?"} | Duration={b.Duration.TotalSeconds:F1}s | FirstDownbeat={b.FirstDownbeatSeconds:F3}s");
            sb.AppendLine();

            var lyricsA = a.Lyrics?.Where(l => l.End >= winStartA && l.Start <= winEndA).ToList();
            if (lyricsA != null && lyricsA.Count > 0)
            {
                sb.AppendLine("Track A lyrics in Clip 1 (ABSOLUTE seconds):");
                foreach (var l in lyricsA.Take(16))
                    sb.AppendLine($"  [{l.Start:F1}-{l.End:F1}s] {l.Text}");
            }

            var lyricsB = b.Lyrics?.Where(l => l.End >= winStartB && l.Start <= winEndB).ToList();
            if (lyricsB != null && lyricsB.Count > 0)
            {
                sb.AppendLine("Track B lyrics in Clip 2 (ABSOLUTE seconds):");
                foreach (var l in lyricsB.Take(12))
                    sb.AppendLine($"  [{l.Start:F1}-{l.End:F1}s] {l.Text}");
            }

            sb.AppendLine();
            sb.AppendLine("STRICT DJ RULES (LISTEN CAREFULLY TO BOTH AUDIO CLIPS):");
            sb.AppendLine("1. NEVER exit Track A or mute its vocals in the middle of a famous chorus/hook! Let the final rhyming payoff line finish completely (e.g., finish 'I look like all you need', not 'Possibilities').");
            sb.AppendLine("2. NEVER cue Track B into a music-video skit, car engine, or dead silence — cue onto a real musical bar or drum/percussion entry.");
            sb.AppendLine("3. NEVER create a dead-air energy gap! If Track B has a quiet/beatless intro, either overlap Track A's instrumental beat underneath it OR cue Track B closer to where its drums/groove actually drop.");
            sb.AppendLine("4. Use style='HarmonicBlend' (durationBars=8) when grooves/BPMs are close (<= 8 BPM diff), 'StandardBlend' (durationBars=4) for moderate blends, 'BeatlessDrop' (durationBars=4) when Track B enters on a lush beatless intro, or 'VocalImmediateCut' (durationBars=1 or 2) when Track B starts rapping/singing immediately at 0.0s.");
            sb.AppendLine("5. If Track A has vocals during the overlap, set useVocalStemMuteA=true and set vocalMuteA_offset_sec (seconds AFTER startOffsetA_sec) to the exact pause RIGHT AFTER Track A's completed hook/phrase finishes (before Track B's vocals start!).");
            sb.AppendLine();
            sb.AppendLine("Return ONLY valid JSON with these exact fields (all timestamps in ABSOLUTE track seconds, except vocalMuteA_offset_sec which is relative to startOffsetA_sec):");
            sb.AppendLine("{");
            sb.AppendLine($"  \"startOffsetA_sec\": <number within {winStartA:F1}..{winEndA - 4:F1}>,");
            sb.AppendLine($"  \"exitAnchorA_sec\": <number > startOffsetA_sec and <= {winEndA:F1}>,");
            sb.AppendLine($"  \"startOffsetB_sec\": <number within {winStartB:F1}..{winEndB - 4:F1}>,");
            sb.AppendLine("  \"vocalMuteA_offset_sec\": <number >= 0>,");
            sb.AppendLine("  \"durationBars\": <integer: 1, 2, 4, or 8>,");
            sb.AppendLine("  \"style\": \"HarmonicBlend\" | \"StandardBlend\" | \"BeatlessDrop\" | \"VocalImmediateCut\",");
            sb.AppendLine("  \"useVocalStemMuteA\": <boolean>,");
            sb.AppendLine("  \"reasoning\": \"<concise 1-2 sentence DJ explanation>\"");
            sb.AppendLine("}");

            return sb.ToString();
        }

        private static GeminiDjDecision CallGeminiAudioApi(string apiKey, string model, string prompt, byte[] wavA, byte[] wavB)
        {
            try
            {
                string url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={apiKey}";

                var payload = new
                {
                    contents = new[]
                    {
                        new
                        {
                            role = "user",
                            parts = new object[]
                            {
                                new { text = prompt },
                                new { inline_data = new { mime_type = "audio/wav", data = Convert.ToBase64String(wavA) } },
                                new { inline_data = new { mime_type = "audio/wav", data = Convert.ToBase64String(wavB) } }
                            }
                        }
                    },
                    generationConfig = new
                    {
                        temperature = 0.2,
                        responseMimeType = "application/json"
                    }
                };

                string jsonBody = JsonSerializer.Serialize(payload);
                using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                using var resp = Http.PostAsync(url, content).GetAwaiter().GetResult();
                string respText = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                if (!resp.IsSuccessStatusCode)
                {
                    Console.WriteLine($"  [GeminiPlanner] {model} HTTP {(int)resp.StatusCode}: {respText.Substring(0, Math.Min(220, respText.Length))}");
                    return null;
                }

                using var doc = JsonDocument.Parse(respText);
                var candidates = doc.RootElement.GetProperty("candidates");
                if (candidates.GetArrayLength() == 0) return null;

                var parts = candidates[0].GetProperty("content").GetProperty("parts");
                string text = "";
                foreach (var p in parts.EnumerateArray())
                {
                    if (p.TryGetProperty("text", out var tProp))
                    {
                        text = tProp.GetString();
                        break;
                    }
                }

                if (string.IsNullOrWhiteSpace(text)) return null;

                // Strip optional markdown code fences if present
                text = text.Trim();
                if (text.StartsWith("```"))
                {
                    int nl = text.IndexOf('\n');
                    if (nl >= 0) text = text.Substring(nl + 1);
                    if (text.EndsWith("```")) text = text.Substring(0, text.Length - 3);
                    text = text.Trim();
                }

                return JsonSerializer.Deserialize<GeminiDjDecision>(text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [GeminiPlanner] {model} error: {ex.Message}");
                return null;
            }
        }

        private static TransitionSpec BuildSpecFromDecision(TrackData current, TrackData next, TransitionSpec baseline, GeminiDjDecision d)
        {
            string style = string.IsNullOrWhiteSpace(d.Style) ? "StandardBlend" : d.Style;
            if (style != "HarmonicBlend" && style != "StandardBlend" && style != "BeatlessDrop" && style != "VocalImmediateCut")
                style = "StandardBlend";

            double barLenA = current.Bpm > 30 ? (60.0 / current.Bpm) * 4.0 : 2.0;
            int bars = d.DurationBars switch
            {
                <= 1 => 1,
                2 => 2,
                <= 4 => 4,
                _ => 8
            };

            double duration = style == "VocalImmediateCut"
                ? Math.Clamp(barLenA * 0.75, 1.0, 2.2)
                : Math.Clamp(bars * barLenA, 3.5, 17.0);

            // Clamp and phase-lock StartOffsetA & StartOffsetB onto the exact Beat-Grid!
            double rawStartA = Math.Clamp(d.StartOffsetA, 0.0, Math.Max(0.0, current.Duration.TotalSeconds - duration - 1.0));
            double startOffsetA = SnapToBeatGrid(rawStartA, current.FirstBeatSeconds, current.FirstDownbeatSeconds, current.Bpm);
            double exitAnchorA = startOffsetA + duration;

            double rawStartB = Math.Clamp(d.StartOffsetB, 0.0, Math.Max(0.0, next.Duration.TotalSeconds - duration - 5.0));
            double startOffsetB = (style == "VocalImmediateCut" && rawStartB < 0.5)
                ? 0.0
                : SnapToBeatGrid(rawStartB, next.FirstBeatSeconds, next.FirstDownbeatSeconds, next.Bpm);

            // Full-overlap tempo lock when within ±12%
            float lockedTempoB = 100f;
            bool isBeatmatched = false;
            if (style != "BeatlessDrop" && style != "VocalImmediateCut" && current.Bpm > 30 && next.Bpm > 30)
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

            double vocalMuteOffset = Math.Clamp(d.VocalMuteOffsetA, 0.0, Math.Max(0.0, duration - 0.4));
            bool useVocalMuteA = d.UseVocalStemMuteA && style != "VocalImmediateCut";

            // Hard vocal-clash guardrail: if Track A and Track B both have lyrics inside the overlap window,
            // force VocalStemMuteA=true and clamp vocalMuteOffset to finish BEFORE Track B's first vocal enters!
            bool aHasVocals = current.Lyrics != null &&
                              current.Lyrics.Any(l => l.End > startOffsetA && l.Start < startOffsetA + duration);
            var firstVocalB = next.Lyrics?
                .Where(l => l.End > startOffsetB && l.Start < startOffsetB + duration)
                .OrderBy(l => l.Start)
                .FirstOrDefault();

            if (aHasVocals && firstVocalB != null && style != "VocalImmediateCut")
            {
                useVocalMuteA = true;
                double relB = Math.Max(0.0, firstVocalB.Start - startOffsetB);
                double maxSafeMute = Math.Max(0.0, relB - 0.35);
                if (vocalMuteOffset > maxSafeMute)
                    vocalMuteOffset = maxSafeMute;
            }

            var spec = new TransitionSpec
            {
                DurationSeconds = duration,
                StartOffsetA = startOffsetA,
                ExitAnchorA = exitAnchorA,
                ExitReasonA = $"Gemini AI ({d.Reasoning})",
                StartOffsetB = startOffsetB,
                DropAnchorB = startOffsetB + duration * 0.5,
                EntryReasonB = $"Gemini AI {style} @{startOffsetB:F1}s ({bars} bars)",
                Style = style,
                UseEchoOutA = false,
                UseVocalStemMuteA = useVocalMuteA,
                VocalMuteOffsetSeconds = vocalMuteOffset
            };

            int steps = Math.Max(12, (int)(duration * 20));
            for (int i = 0; i <= steps; i++)
            {
                double t = i * (duration / steps);
                double progress = duration > 0 ? t / duration : 0.0;

                float volA, volB, lowA = 0f, midA = 0f, lowB = 0f, midB = 0f;

                if (style == "VocalImmediateCut")
                {
                    volA = (float)Math.Cos(progress * Math.PI * 0.5);
                    volB = (float)Math.Min(1.0, 0.85 + 0.15 * (progress / 0.15));
                    lowA = -24f * (float)Math.Min(1.0, progress * 3.0);
                    midA = -10f * (float)progress;
                }
                else if (style == "BeatlessDrop")
                {
                    volA = (float)Math.Cos(progress * Math.PI * 0.5);
                    volB = (float)Math.Min(1.0, 0.40 + 0.60 * Math.Sin(progress * Math.PI * 0.5));
                    lowA = progress < 0.35 ? 0f : -22f * (float)((progress - 0.35) / 0.65);
                    midA = progress < 0.50 ? 0f : -6f * (float)((progress - 0.50) / 0.50);
                }
                else
                {
                    // 3-Band DJ EQ Bass-Swap Blend
                    if (progress < 0.45)
                    {
                        double p = progress / 0.45;
                        volA = 1.0f;
                        volB = (float)(0.25 + 0.65 * p);
                        lowA = 0f; midA = 0f;
                        lowB = -24f; midB = (float)(-5.0 + 3.0 * p);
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
                        lowA = -24f; lowB = 0f;
                        midA = (float)(-3.0 - 7.0 * p); midB = 0f;
                    }
                }

                float vocalVolA = 1.0f;
                if (spec.UseVocalStemMuteA)
                {
                    const double muteFade = 0.45;
                    if (t >= vocalMuteOffset + muteFade) vocalVolA = 0.0f;
                    else if (t > vocalMuteOffset) vocalVolA = (float)Math.Cos(((t - vocalMuteOffset) / muteFade) * Math.PI * 0.5);
                }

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
                    TempoPercentB = isBeatmatched ? lockedTempoB : 100f
                });
            }

            return spec;
        }

        private static double SnapToBeatGrid(double rawTime, double firstBeat, double firstDownbeat, float bpm)
        {
            if (bpm <= 30f || rawTime <= 0.0) return Math.Max(0.0, rawTime);
            double beatLen = 60.0 / bpm;
            double barLen = beatLen * 4.0;
            double n = Math.Round((rawTime - firstDownbeat) / barLen);
            double snapped = firstDownbeat + n * barLen;
            if (Math.Abs(snapped - rawTime) > Math.Min(1.5, beatLen * 1.5))
            {
                double nb = Math.Round((rawTime - firstBeat) / beatLen);
                snapped = firstBeat + nb * beatLen;
            }
            return Math.Max(0.0, Math.Round(snapped, 4));
        }

        private static string ComputeCacheKey(TrackData a, TrackData b)
        {
            string raw = $"{Path.GetFileName(a.Path)}->{Path.GetFileName(b.Path)}|{a.Bpm:F1}->{b.Bpm:F1}|v1";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).Substring(0, 12).ToLowerInvariant();
        }

        private static byte[] EncodeMono16kWavBytes(string filePath, double startSec, double durationSec)
        {
            const int targetRate = 16000;
            int src = Bass.CreateStream(filePath, 0, 0, BassFlags.Decode | BassFlags.Float);
            if (src == 0) return null;

            try
            {
                Bass.ChannelGetInfo(src, out var info);
                int srcRate = info.Frequency > 0 ? info.Frequency : 44100;
                int srcCh = Math.Max(1, info.Channels);

                if (startSec > 0)
                    Bass.ChannelSetPosition(src, Bass.ChannelSeconds2Bytes(src, startSec));

                int totalOutFrames = Math.Max(1, (int)Math.Ceiling(durationSec * targetRate));
                int chunkOutFrames = 3200; // 200ms

                using var pcm = new MemoryStream(totalOutFrames * 2);
                using var bw = new BinaryWriter(pcm);
                int remaining = totalOutFrames;

                while (remaining > 0)
                {
                    int outFrames = Math.Min(chunkOutFrames, remaining);
                    int srcFrames = Math.Max(1, (int)Math.Round(outFrames * ((double)srcRate / targetRate)));
                    float[] raw = new float[srcFrames * srcCh];
                    int bytesRead = Bass.ChannelGetData(src, raw, (raw.Length * sizeof(float)) | (int)DataFlags.Float);
                    int framesRead = bytesRead > 0 ? (bytesRead / sizeof(float)) / srcCh : 0;
                    double ratio = (double)srcRate / targetRate;

                    for (int f = 0; f < outFrames; f++)
                    {
                        float mono = 0f;
                        if (framesRead > 0)
                        {
                            int idx = Math.Min(framesRead - 1, (int)(f * ratio));
                            mono = raw[idx * srcCh];
                            if (srcCh >= 2) mono = 0.5f * (mono + raw[idx * srcCh + 1]);
                        }
                        bw.Write((short)(Math.Clamp(mono, -1f, 1f) * 32767f));
                    }
                    remaining -= outFrames;
                }

                byte[] pcmBytes = pcm.ToArray();
                using var wav = new MemoryStream(44 + pcmBytes.Length);
                using var w = new BinaryWriter(wav);
                w.Write(new[] { 'R', 'I', 'F', 'F' });
                w.Write(36 + pcmBytes.Length);
                w.Write(new[] { 'W', 'A', 'V', 'E' });
                w.Write(new[] { 'f', 'm', 't', ' ' });
                w.Write(16);
                w.Write((short)1);
                w.Write((short)1); // mono
                w.Write(targetRate);
                w.Write(targetRate * 2);
                w.Write((short)2);
                w.Write((short)16);
                w.Write(new[] { 'd', 'a', 't', 'a' });
                w.Write(pcmBytes.Length);
                w.Write(pcmBytes);
                return wav.ToArray();
            }
            finally
            {
                Bass.StreamFree(src);
            }
        }
    }
}
