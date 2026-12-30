using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ManagedBass;
using ManagedBass.Fx;
using Whisper.net;
using Whisper.net.Ggml;

namespace AIDJ.Core.Services
{
    public class LyricsService
    {
        private static readonly HttpClient Http = CreateHttpClient();
        private static readonly Regex LrcRegex = new(@"\[(\d{1,2}):(\d{2}(?:\.\d{1,3})?)\]\s*(.*)", RegexOptions.Compiled);
        private static readonly Regex NoiseTagRegex = new(
            @"(\(.*?(official|video|audio|lyric|hq|hd|4k|upscale|hiphopkit|ministry of sound|ft\.?|feat\.?).*?\)|\[.*?(official|video|audio|lyric|hq|hd|4k|upscale|hiphopkit).*?\]|\b(ft\.?|feat\.?)\b.*$)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AIDJ-SpectralEngine/2.0");
            return client;
        }

        public List<LyricLine> ExtractAndSyncLyrics(
            string filePath,
            string rawArtist,
            string rawTitle,
            double durationSeconds,
            List<float[]> spectralMap)
        {
            var (artist, title, queries) = CleanSearchMetadata(filePath, rawArtist, rawTitle);

            List<LyricLine> lines = new();
            string plainLyricsForPrompt = null;

            // 1. Try LRCLIB online lookup (fast, free, timestamped LRC or plain text)
            var lrcMatch = TryFetchLrclib(queries, durationSeconds, out plainLyricsForPrompt);
            if (lrcMatch != null && lrcMatch.Count > 0)
            {
                // Calibrate exact audio-to-LRC offset using a fast Whisper probe on the first vocal section
                if (TryCalibrateLrclibOffsetWithWhisper(filePath, lrcMatch, durationSeconds, out double whisperOffset, out int matchCount))
                {
                    if (Math.Abs(whisperOffset) >= 0.20)
                    {
                        foreach (var l in lrcMatch)
                        {
                            l.Start = Math.Max(0, l.Start + whisperOffset);
                            l.End = Math.Max(l.Start + 0.4, l.End + whisperOffset);
                            l.Source = $"LRCLIB+Sync({whisperOffset:+0.0;-0.0}s)";
                        }
                    }
                    else
                    {
                        foreach (var l in lrcMatch)
                            l.Source = "LRCLIB+Verified";
                    }
                    lines.AddRange(lrcMatch);
                }
                else
                {
                    // Fallback to spectral offset heuristic if Whisper probe couldn't run
                    double offset = EstimateAudioOffset(lrcMatch, durationSeconds, spectralMap);
                    if (Math.Abs(offset) >= 0.4)
                    {
                        foreach (var l in lrcMatch)
                        {
                            l.Start = Math.Max(0, l.Start + offset);
                            l.End = Math.Max(l.Start + 0.5, l.End + offset);
                            l.Source = "LRCLIB+Aligned";
                        }
                    }
                    lines.AddRange(lrcMatch);
                }
            }

            // 2. Check if there is an uncovered vocal section (or no synced lyrics at all)
            //    e.g., plain lyrics only -> align via Whisper; or second half beat-switch not in LRC -> transcribe tail!
            double lastLyricEnd = lines.Count > 0 ? lines.Max(l => l.End) : 0.0;
            bool hasUncoveredTailVocals = lines.Count > 0 &&
                                          durationSeconds - lastLyricEnd > 22.0 &&
                                          HasSustainedVocalActivity(spectralMap, lastLyricEnd + 3.0, durationSeconds - 5.0);

            if (lines.Count == 0)
            {
                var whisperLines = TranscribeOrAlignWithWhisper(filePath, 0.0, durationSeconds, plainLyricsForPrompt);
                if (whisperLines.Count > 0)
                {
                    lines.AddRange(whisperLines);
                }
            }
            else if (hasUncoveredTailVocals)
            {
                var tailLines = TranscribeOrAlignWithWhisper(filePath, lastLyricEnd + 1.0, durationSeconds, null);
                if (tailLines.Count > 0)
                {
                    lines.AddRange(tailLines);
                }
            }

            // 3. Sort, fix overlapping End times, and detect repeated Chorus/Hook lines
            lines = FinalizeAndTagHooks(lines, durationSeconds);
            return lines;
        }

        private static (string Artist, string Title, List<string> Queries) CleanSearchMetadata(string filePath, string rawArtist, string rawTitle)
        {
            string fileStem = Path.GetFileNameWithoutExtension(filePath) ?? "";
            if (!fileStem.Contains(' ') && fileStem.Count(c => c == '-') >= 3)
            {
                fileStem = fileStem.Replace('-', ' ');
            }

            string cleanedStem = NoiseTagRegex.Replace(fileStem, " ");
            cleanedStem = Regex.Replace(cleanedStem, @"[|_]+", " ");
            cleanedStem = Regex.Replace(cleanedStem, @"\s+", " ").Trim(' ', '-', '_');

            string artist = (rawArtist ?? "").Trim();
            string title = (rawTitle ?? "").Split('|')[0].Trim();
            title = NoiseTagRegex.Replace(title, " ").Trim(' ', '-', '_');

            // Many MP3s embed "Artist1 x Artist2 - Song Title" inside the ID3 Title tag itself!
            if (title.Contains(" - "))
            {
                var tParts = title.Split(" - ", 2, StringSplitOptions.TrimEntries);
                if (string.IsNullOrWhiteSpace(artist) || artist.Contains("HipHopKit", StringComparison.OrdinalIgnoreCase))
                    artist = tParts[0];
                title = tParts[1];
            }

            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
            {
                var parts = fileStem.Split(" - ", 2, StringSplitOptions.TrimEntries);
                if (parts.Length == 2)
                {
                    if (string.IsNullOrWhiteSpace(artist))
                        artist = parts[0];
                    if (string.IsNullOrWhiteSpace(title))
                        title = NoiseTagRegex.Replace(parts[1], " ").Trim();
                }
            }

            if (artist.Contains("HipHopKit", StringComparison.OrdinalIgnoreCase)) artist = "";
            if (title.Contains("HipHopKit", StringComparison.OrdinalIgnoreCase))
                title = title.Replace("HipHopKit.com", "", StringComparison.OrdinalIgnoreCase).Trim(' ', '-', '|');

            // Extract primary artist (strip collaborations like ", Max B", " x Max B", " & Kaskade", " feat. ...")
            string primaryArtist = Regex.Split(artist, @"\s*(?:,|;|&|\bx\b|\bft\.?\b|\bfeat\.?\b|/)\s*", RegexOptions.IgnoreCase)[0].Trim();

            var queries = new List<string>();
            void AddQuery(string q)
            {
                string norm = Regex.Replace(q ?? "", @"\s+", " ").Trim();
                if (!string.IsNullOrWhiteSpace(norm) && !queries.Contains(norm, StringComparer.OrdinalIgnoreCase))
                    queries.Add(norm);
            }

            if (!string.IsNullOrWhiteSpace(primaryArtist) && !string.IsNullOrWhiteSpace(title))
                AddQuery($"{primaryArtist} {title}");
            if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(title))
                AddQuery($"{artist} {title}");
            AddQuery(cleanedStem);
            if (!string.IsNullOrWhiteSpace(title))
                AddQuery(title);

            return (primaryArtist, title, queries);
        }

        private static List<LyricLine> TryFetchLrclib(
            List<string> queries,
            double durationSeconds,
            out string bestPlainLyrics)
        {
            bestPlainLyrics = null;

            foreach (var q in queries)
            {
                try
                {
                    string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(q)}";
                    string json = Http.GetStringAsync(url).GetAwaiter().GetResult();
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                        continue;

                    JsonElement? bestSynced = null;
                    double bestSyncedScore = double.NegativeInfinity;

                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        double itemDur = item.TryGetProperty("duration", out var durProp) && durProp.ValueKind == JsonValueKind.Number
                            ? durProp.GetDouble()
                            : 0.0;

                        string synced = item.TryGetProperty("syncedLyrics", out var sProp) && sProp.ValueKind == JsonValueKind.String
                            ? sProp.GetString()
                            : null;

                        string plain = item.TryGetProperty("plainLyrics", out var pProp) && pProp.ValueKind == JsonValueKind.String
                            ? pProp.GetString()
                            : null;

                        if (bestPlainLyrics == null && !string.IsNullOrWhiteSpace(plain))
                            bestPlainLyrics = plain;

                        if (!string.IsNullOrWhiteSpace(synced))
                        {
                            double durDiff = durationSeconds > 0 && itemDur > 0
                                ? Math.Abs(durationSeconds - itemDur)
                                : 10.0;

                            // Strongly prefer exact duration match (within 2s), allow up to ~45s diff for radio/video edits
                            double score = -durDiff;
                            if (durDiff < 1.5) score += 50.0;
                            else if (durDiff < 8.0) score += 20.0;

                            if (score > bestSyncedScore)
                            {
                                bestSyncedScore = score;
                                bestSynced = item;
                            }
                        }
                    }

                    if (bestSynced.HasValue)
                    {
                        string lrcText = bestSynced.Value.GetProperty("syncedLyrics").GetString();
                        var parsed = ParseLrc(lrcText, durationSeconds);
                        if (parsed.Count >= 4)
                            return parsed;
                    }
                }
                catch
                {
                    // Network unavailable or timeout -> gracefully fall back to local Whisper AI
                }
            }

            return null;
        }

        public static List<LyricLine> ParseLrc(string lrcText, double trackDuration)
        {
            var result = new List<LyricLine>();
            if (string.IsNullOrWhiteSpace(lrcText)) return result;

            var raw = new List<(double Time, string Text)>();
            foreach (var rawLine in lrcText.Split('\n'))
            {
                var m = LrcRegex.Match(rawLine.Trim());
                if (!m.Success) continue;

                int mins = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                double secs = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                string text = m.Groups[3].Value.Trim();

                raw.Add((mins * 60.0 + secs, text));
            }

            raw = raw.OrderBy(r => r.Time).ToList();
            for (int i = 0; i < raw.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(raw[i].Text))
                    continue;

                double start = raw[i].Time;
                double nextStart = i + 1 < raw.Count ? raw[i + 1].Time : Math.Min(trackDuration, start + 3.5);
                double end = Math.Min(nextStart, start + 5.5);
                if (end <= start) end = start + 2.0;

                result.Add(new LyricLine
                {
                    Start = start,
                    End = end,
                    Text = raw[i].Text,
                    Source = "LRCLIB"
                });
            }

            return result;
        }

        /// <summary>
        /// Public preprocess entry point to verify and re-sync existing LRCLIB lyrics against clean ONNX vocal stems
        /// without re-fetching from the network. Returns true if lyrics were verified or shifted.
        /// </summary>
        public bool VerifyAndResyncExistingLyrics(
            string filePath,
            List<LyricLine> existingLines,
            double durationSeconds,
            out double appliedOffset,
            out string status)
        {
            appliedOffset = 0.0;
            status = "unchanged";

            if (existingLines == null || existingLines.Count < 3 || durationSeconds <= 0)
            {
                status = "insufficient_lyrics";
                return false;
            }

            // 1. Primary: ONNX Vocal-Envelope Cross-Correlation (fast, language-agnostic, works on singing/reverb!)
            double envStart = Math.Max(0.0, existingLines[0].Start - 8.0);
            double envEnd = Math.Min(durationSeconds, existingLines[0].Start + 26.0);
            if (envEnd - envStart < 15.0) envEnd = Math.Min(durationSeconds, envStart + 26.0);

            var envStems = StemService.GetOrCreateWindowStems(filePath, envStart, envEnd - envStart);
            if (envStems.IsAvailable &&
                StemService.TryEstimateOffsetFromVocalEnvelope(envStems.VocalsWavPath, envStart, existingLines, out double envOffset, out double envConf))
            {
                appliedOffset = envOffset;
                if (Math.Abs(envOffset) >= 0.25 && Math.Abs(envOffset) <= 15.0)
                {
                    foreach (var line in existingLines)
                    {
                        line.Start = Math.Max(0.0, line.Start + envOffset);
                        line.End = Math.Min(durationSeconds, Math.Max(line.Start + 0.5, line.End + envOffset));
                        line.Source = $"LRCLIB+VocEnvSync({envOffset:+0.0;-0.0}s)";
                    }
                    status = $"vocal-env shifted {envOffset:+0.00;-0.00}s (conf={envConf:F2})";
                }
                else
                {
                    foreach (var line in existingLines)
                    {
                        line.Source = "LRCLIB+VocEnvVerified";
                    }
                    status = $"vocal-env verified ({envOffset:+0.00;-0.00}s, conf={envConf:F2})";
                }
                return true;
            }

            // 2. Fallback: Whisper word-matching on clean ONNX vocal stem
            if (TryCalibrateLrclibOffsetWithWhisper(filePath, existingLines, durationSeconds, out double offset, out int matches, useVocalStem: true))
            {
                appliedOffset = offset;
                if (Math.Abs(offset) >= 0.25 && Math.Abs(offset) <= 20.0)
                {
                    foreach (var line in existingLines)
                    {
                        line.Start = Math.Max(0.0, line.Start + offset);
                        line.End = Math.Min(durationSeconds, Math.Max(line.Start + 0.5, line.End + offset));
                        line.Source = $"LRCLIB+StemSync({offset:+0.0;-0.0}s)";
                    }
                    status = $"shifted {offset:+0.00;-0.00}s ({matches} stem-vocal matches)";
                }
                else
                {
                    foreach (var line in existingLines)
                    {
                        line.Source = "LRCLIB+StemVerified";
                    }
                    status = $"verified exact ({offset:+0.00;-0.00}s, {matches} stem-vocal matches)";
                }
                return true;
            }

            status = "no_match";
            return false;
        }

        /// <summary>
        /// Runs a fast Whisper probe (~30-35s) — optionally on a clean ONNX vocal stem (Kim_Vocal_2) —
        /// to measure the exact time offset between LRCLIB timestamps and the actual audio file.
        /// Falls back to a mid-track dense vocal window if the intro has sparse ad-libs.
        /// </summary>
        private static bool TryCalibrateLrclibOffsetWithWhisper(
            string audioPath,
            List<LyricLine> lrcLines,
            double durationSeconds,
            out double calibratedOffset,
            out int matchCount,
            bool useVocalStem = true)
        {
            calibratedOffset = 0.0;
            matchCount = 0;

            if (lrcLines == null || lrcLines.Count < 3 || durationSeconds <= 0)
                return false;

            // Probe 1: around first LRC lines
            double firstLrc = lrcLines[0].Start;
            double p1Start = Math.Max(0.0, firstLrc - 8.0);
            double p1End = Math.Min(durationSeconds, firstLrc + 26.0);

            if (TryProbeWindow(audioPath, lrcLines, p1Start, p1End, useVocalStem, out calibratedOffset, out matchCount))
                return true;

            // Probe 2: mid-track dense chorus/verse window (around 35% of track, where vocals are clearest)
            double midAnchor = durationSeconds * 0.35;
            var midLine = lrcLines.FirstOrDefault(l => l.Start >= midAnchor - 10.0) ?? lrcLines[lrcLines.Count / 3];
            double p2Start = Math.Max(0.0, midLine.Start - 6.0);
            double p2End = Math.Min(durationSeconds, p2Start + 28.0);

            if (Math.Abs(p2Start - p1Start) > 12.0 &&
                TryProbeWindow(audioPath, lrcLines, p2Start, p2End, useVocalStem, out calibratedOffset, out matchCount))
                return true;

            return false;
        }

        private static bool TryProbeWindow(
            string audioPath,
            List<LyricLine> lrcLines,
            double probeStart,
            double probeEnd,
            bool useVocalStem,
            out double calibratedOffset,
            out int matchCount)
        {
            calibratedOffset = 0.0;
            matchCount = 0;

            double probeDur = probeEnd - probeStart;
            if (probeDur < 10.0)
                return false;

            // Build prompt from nearby LRC lines in this window
            var nearbyLrc = lrcLines.Where(l => l.Start >= probeStart - 10.0 && l.Start <= probeEnd + 10.0).Take(12).ToList();
            string promptText = string.Join(" ", (nearbyLrc.Count > 0 ? nearbyLrc : lrcLines.Take(10)).Select(l => l.Text));

            List<LyricLine> probeSegments = null;

            // Run Whisper on clean ONNX vocal stem when available (10x clearer without drums/bass!)
            if (useVocalStem)
            {
                var stems = StemService.GetOrCreateWindowStems(audioPath, probeStart, probeDur);
                if (stems.IsAvailable)
                {
                    probeSegments = TranscribeOrAlignWithWhisper(stems.VocalsWavPath, 0.0, probeDur, null, promptText);
                    if (probeSegments != null)
                    {
                        foreach (var seg in probeSegments)
                        {
                            seg.Start += probeStart;
                            seg.End += probeStart;
                        }
                    }
                }
            }

            if (probeSegments == null || probeSegments.Count == 0)
            {
                probeSegments = TranscribeOrAlignWithWhisper(audioPath, probeStart, probeEnd, null, promptText);
            }

            if (probeSegments == null || probeSegments.Count == 0)
                return false;

            // Match each Whisper segment against nearby LRC lines (within ±18s)
            var deltas = new List<double>();
            foreach (var seg in probeSegments)
            {
                string normSeg = NormalizeForMatch(seg.Text);
                if (normSeg.Length < 5) continue;

                double bestSim = 0.28;
                double bestDelta = 0.0;
                bool found = false;

                foreach (var lrc in lrcLines)
                {
                    double dt = seg.Start - lrc.Start;
                    if (Math.Abs(dt) > 18.0) continue;

                    double sim = WordOverlapSimilarity(normSeg, NormalizeForMatch(lrc.Text));
                    if (sim > bestSim)
                    {
                        bestSim = sim;
                        bestDelta = dt;
                        found = true;
                    }
                }

                if (found)
                {
                    deltas.Add(bestDelta);
                }
            }

            if (deltas.Count < 2)
                return false;

            deltas.Sort();
            double median = deltas[deltas.Count / 2];

            // Keep inliers within ±2.0s of the median and average them for sub-second precision
            var inliers = deltas.Where(d => Math.Abs(d - median) <= 2.0).ToList();
            if (inliers.Count < 2)
                return false;

            calibratedOffset = Math.Round(inliers.Average(), 2);
            matchCount = inliers.Count;
            return true;
        }

        /// <summary>
        /// Aligns LRC timestamps to the actual audio file when there is leading silence or video intro padding.
        /// </summary>
        private static double EstimateAudioOffset(List<LyricLine> lines, double trackDuration, List<float[]> spectralMap)
        {
            if (lines == null || lines.Count == 0 || spectralMap == null || spectralMap.Count == 0)
                return 0.0;

            // Find first non-silent vocal/mid activity in the audio
            double maxMid = spectralMap.Max(f => f[1]);
            if (maxMid <= 0) return 0.0;

            double vocalFloor = maxMid * 0.16;
            double firstAudioVocal = 0.0;
            for (int i = 0; i < spectralMap.Count; i++)
            {
                if (spectralMap[i][1] >= vocalFloor)
                {
                    firstAudioVocal = spectralMap[i][3];
                    break;
                }
            }

            // Only shift when LRC starts almost immediately (<2.5s) while audio has leading silence (>2.5s)
            double firstLrc = lines[0].Start;
            if (firstLrc < 2.5 && firstAudioVocal > firstLrc + 1.2 && firstAudioVocal < 15.0)
            {
                return firstAudioVocal - firstLrc;
            }

            return 0.0;
        }

        private static bool HasSustainedVocalActivity(List<float[]> spectralMap, double tStart, double tEnd)
        {
            if (spectralMap == null || spectralMap.Count == 0 || tEnd <= tStart)
                return false;

            double overallMid = spectralMap.Average(f => f[1]);
            var slice = spectralMap.Where(f => f[3] >= tStart && f[3] <= tEnd).ToList();
            if (slice.Count < 30) return false;

            double sliceMid = slice.Average(f => f[1]);
            return sliceMid > overallMid * 0.75;
        }

        private static string GetWhisperModelPath()
        {
            string cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".cache", "aidj", "models");
            Directory.CreateDirectory(cacheDir);
            return Path.Combine(cacheDir, "ggml-base.bin");
        }

        private static List<LyricLine> TranscribeOrAlignWithWhisper(
            string audioPath,
            double startSec,
            double endSec,
            string plainLyricsReference,
            string promptOverride = null)
        {
            var results = new List<LyricLine>();
            try
            {
                string modelPath = GetWhisperModelPath();
                if (!File.Exists(modelPath))
                {
                    Console.Write("[Downloading Whisper AI model (base)...] ");
                    using var modelStream = WhisperGgmlDownloader.Default
                        .GetGgmlModelAsync(GgmlType.Base)
                        .GetAwaiter().GetResult();
                    using var fileWriter = File.OpenWrite(modelPath);
                    modelStream.CopyTo(fileWriter);
                }

                float[] samples16k = DecodeMono16kHzSamples(audioPath, startSec, endSec);
                if (samples16k == null || samples16k.Length < 16000)
                    return results;

                using var factory = WhisperFactory.FromPath(modelPath);
                var builder = factory.CreateBuilder()
                    .WithLanguage("auto")
                    .WithThreads(Math.Clamp(Environment.ProcessorCount, 2, 8))
                    .WithMaxSegmentLength(48);

                string promptSource = !string.IsNullOrWhiteSpace(promptOverride)
                    ? promptOverride
                    : plainLyricsReference;
                if (!string.IsNullOrWhiteSpace(promptSource))
                {
                    string promptSnippet = promptSource.Length > 220
                        ? promptSource.Substring(0, 220)
                        : promptSource;
                    builder = builder.WithPrompt(promptSnippet);
                }

                using var processor = builder.Build();
                var whisperSegments = new List<LyricLine>();

                foreach (var seg in processor.ProcessAsync(samples16k).ToBlockingEnumerable())
                {
                    string text = (seg.Text ?? "").Trim();
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    // Filter out common Whisper silence hallucinations
                    if (text.StartsWith("[") && text.EndsWith("]")) continue;
                    if (text.StartsWith("(") && text.EndsWith(")")) continue;
                    if (text.Contains("♪")) continue;

                    double s = startSec + seg.Start.TotalSeconds;
                    double e = startSec + seg.End.TotalSeconds;
                    if (e <= s) e = s + 1.5;

                    whisperSegments.Add(new LyricLine
                    {
                        Start = s,
                        End = e,
                        Text = text,
                        Source = "Whisper"
                    });
                }

                // If we had reference plain lyrics (from e.g. Genius / LRCLIB plain), align reference lines to Whisper timestamps!
                if (!string.IsNullOrWhiteSpace(plainLyricsReference) && whisperSegments.Count > 0)
                {
                    return AlignPlainLyricsToSegments(plainLyricsReference, whisperSegments);
                }

                return whisperSegments;
            }
            catch (Exception ex)
            {
                Console.Write($"[Whisper skipped: {ex.Message}] ");
                return results;
            }
        }

        /// <summary>
        /// Decode any audio slice into 16kHz mono float32 PCM samples using BASS (16-bit PCM -> float32).
        /// </summary>
        private static float[] DecodeMono16kHzSamples(string filePath, double startSec, double endSec)
        {
            int src = Bass.CreateStream(filePath, 0, 0, BassFlags.Decode);
            if (src == 0) return Array.Empty<float>();

            try
            {
                if (startSec > 0)
                {
                    long startBytes = Bass.ChannelSeconds2Bytes(src, startSec);
                    Bass.ChannelSetPosition(src, startBytes);
                }

                Bass.ChannelGetInfo(src, out var info);
                int channels = Math.Max(1, info.Channels);
                int srcRate = info.Frequency > 0 ? info.Frequency : 44100;

                double maxDuration = endSec > startSec ? (endSec - startSec) : 300.0;
                int expectedOutSamples = (int)Math.Ceiling(maxDuration * 16000) + 16000;
                var mono16k = new List<float>(expectedOutSamples);

                short[] buf = new short[4096 * channels];
                double ratio = (double)srcRate / 16000.0;
                double srcCursor = 0.0;
                var monoSrc = new List<float>(srcRate * (int)Math.Ceiling(maxDuration));

                long maxBytesToRead = Bass.ChannelSeconds2Bytes(src, maxDuration);
                long totalReadBytes = 0;

                while (Bass.ChannelIsActive(src) == PlaybackState.Playing && totalReadBytes < maxBytesToRead)
                {
                    int bytesRead = Bass.ChannelGetData(src, buf, buf.Length * sizeof(short));
                    if (bytesRead <= 0) break;
                    totalReadBytes += bytesRead;

                    int shortsRead = bytesRead / sizeof(short);
                    int frames = shortsRead / channels;
                    for (int f = 0; f < frames; f++)
                    {
                        float sum = 0f;
                        for (int c = 0; c < channels; c++)
                            sum += buf[f * channels + c] / 32768f;
                        monoSrc.Add(sum / channels);
                    }
                }

                // Linear downsample to 16000 Hz
                while ((int)srcCursor + 1 < monoSrc.Count)
                {
                    int idx = (int)srcCursor;
                    float frac = (float)(srcCursor - idx);
                    float sample = monoSrc[idx] * (1f - frac) + monoSrc[idx + 1] * frac;
                    mono16k.Add(sample);
                    srcCursor += ratio;
                }

                return mono16k.ToArray();
            }
            finally
            {
                Bass.StreamFree(src);
            }
        }

        private static List<LyricLine> AlignPlainLyricsToSegments(string plainLyrics, List<LyricLine> whisperSegments)
        {
            var refLines = plainLyrics
                .Split('\n')
                .Select(l => l.Trim())
                .Where(l => !string.IsNullOrWhiteSpace(l) && !(l.StartsWith("[") && l.EndsWith("]")))
                .ToList();

            if (refLines.Count == 0) return whisperSegments;

            double tMin = whisperSegments.First().Start;
            double tMax = whisperSegments.Last().End;
            double span = Math.Max(1.0, tMax - tMin);

            var aligned = new List<LyricLine>();
            int searchFrom = 0;

            for (int i = 0; i < refLines.Count; i++)
            {
                string normRef = NormalizeForMatch(refLines[i]);
                int bestIdx = -1;
                double bestSim = 0.35;

                int searchTo = Math.Min(whisperSegments.Count - 1, searchFrom + 8);
                for (int j = searchFrom; j <= searchTo; j++)
                {
                    double sim = WordOverlapSimilarity(normRef, NormalizeForMatch(whisperSegments[j].Text));
                    if (sim > bestSim)
                    {
                        bestSim = sim;
                        bestIdx = j;
                    }
                }

                if (bestIdx >= 0)
                {
                    aligned.Add(new LyricLine
                    {
                        Start = whisperSegments[bestIdx].Start,
                        End = whisperSegments[bestIdx].End,
                        Text = refLines[i],
                        Source = "Plain+WhisperAligned"
                    });
                    searchFrom = bestIdx;
                }
                else
                {
                    double estStart = aligned.Count > 0
                        ? aligned.Last().End
                        : tMin + (span * i / refLines.Count);
                    aligned.Add(new LyricLine
                    {
                        Start = estStart,
                        End = estStart + 2.5,
                        Text = refLines[i],
                        Source = "Plain+Interpolated"
                    });
                }
            }

            return aligned;
        }

        private static List<LyricLine> FinalizeAndTagHooks(List<LyricLine> lines, double durationSeconds)
        {
            if (lines == null || lines.Count == 0) return new List<LyricLine>();

            var sorted = lines
                .Where(l => !string.IsNullOrWhiteSpace(l.Text) && l.Start < durationSeconds)
                .OrderBy(l => l.Start)
                .ToList();

            for (int i = 0; i < sorted.Count; i++)
            {
                if (i + 1 < sorted.Count && sorted[i].End > sorted[i + 1].Start)
                    sorted[i].End = Math.Max(sorted[i].Start + 0.4, sorted[i + 1].Start);
                sorted[i].End = Math.Min(durationSeconds, sorted[i].End);
            }

            // Detect repeated lines -> Chorus / Hook lines!
            // A line whose normalized text occurs >= 2 times separated by at least 18 seconds is part of a Hook/Chorus.
            var groups = new Dictionary<string, List<int>>();
            for (int i = 0; i < sorted.Count; i++)
            {
                string norm = NormalizeForMatch(sorted[i].Text);
                if (norm.Length < 8) continue;
                if (!groups.TryGetValue(norm, out var list))
                {
                    list = new List<int>();
                    groups[norm] = list;
                }
                list.Add(i);
            }

            foreach (var kv in groups)
            {
                var idxs = kv.Value;
                if (idxs.Count >= 2 && (sorted[idxs.Last()].Start - sorted[idxs.First()].Start) >= 18.0)
                {
                    foreach (int idx in idxs)
                        sorted[idx].IsHook = true;
                }
            }

            // Smooth hook islands: if a line is sandwiched between two Hook lines within 4s, it's also part of the Chorus
            for (int i = 1; i < sorted.Count - 1; i++)
            {
                if (!sorted[i].IsHook && sorted[i - 1].IsHook && sorted[i + 1].IsHook &&
                    (sorted[i + 1].Start - sorted[i - 1].End) < 8.0)
                {
                    sorted[i].IsHook = true;
                }
            }

            return sorted;
        }

        internal static string NormalizeForMatch(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            // Strip parenthetical ad-libs like "(Fancy)" for core hook matching, or keep alphanumerics
            string noParens = Regex.Replace(text.ToLowerInvariant(), @"\([^)]*\)", " ");
            string clean = Regex.Replace(noParens, @"[^a-z0-9\s]", "");
            return Regex.Replace(clean, @"\s+", " ").Trim();
        }

        private static double WordOverlapSimilarity(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
            var setA = a.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            var setB = b.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            if (setA.Count == 0 || setB.Count == 0) return 0;
            int inter = setA.Count(w => setB.Contains(w));
            return (double)inter / Math.Max(setA.Count, setB.Count);
        }
    }
}
