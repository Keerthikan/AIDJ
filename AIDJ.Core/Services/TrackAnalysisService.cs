using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ManagedBass;
using ManagedBass.Fx;

namespace AIDJ.Core.Services
{
    public class TrackAnalysisService
    {
        private readonly LyricsService _lyricsService = new LyricsService();

        public TrackAnalysisService() { }

        public TrackData AnalyzeTrack(string filePath)
        {
            string mapPath = filePath + ".json";
            string title = Path.GetFileNameWithoutExtension(filePath);
            string artist = "";
            double durationSecs = 0.0;

            try
            {
                var tfile = TagLib.File.Create(filePath);
                if (!string.IsNullOrWhiteSpace(tfile.Tag.Title))
                    title = tfile.Tag.Title;
                artist = tfile.Tag.FirstPerformer ?? "";
                durationSecs = tfile.Properties.Duration.TotalSeconds;
            }
            catch
            {
                // Raw ADTS AAC files saved with .mp3 extension fail TagLib's strict MPEG sync parser;
                // fall back to filename + exact BASS stream duration below!
            }

            // 1. Hvis JSON ikke findes, kør fuld analyse
            if (!File.Exists(mapPath))
            {
                GenerateFullAnalysis(filePath, artist, title, durationSecs);
            }

            // 2. Læs den samlede analyse fra JSON (opgrader automatisk hvis gammelt SchemaVersion < 2)
            AnalysisContainer container = null;
            try
            {
                container = JsonSerializer.Deserialize<AnalysisContainer>(File.ReadAllText(mapPath));
            }
            catch
            {
                container = null;
            }

            if (container == null || container.Map == null || container.SchemaVersion < 3 || container.Sections == null || container.Sections.Count == 0)
            {
                GenerateFullAnalysis(filePath, artist, title, durationSecs, container);
                container = JsonSerializer.Deserialize<AnalysisContainer>(File.ReadAllText(mapPath));
            }

            // Simple energy measurement: average sum of bass/mid/high over the active body
            float energy = 0f;
            if (container.Map != null && container.Map.Count > 0)
            {
                energy = container.Map.Average(f => f[0] + f[1] + f[2]);
                if (energy < 0f) energy = 0f;
                if (energy > 1f) energy = 1f;
            }

            // Brug altid BASS's faktiske dekodede tidslinje som sandhed for varighed (TagLib gætter forkert på rå ADTS AAC-filer!)
            if (container.Map != null && container.Map.Count > 0)
            {
                double decodedDuration = container.Map.Last()[3];
                if (durationSecs <= 0 || Math.Abs(durationSecs - decodedDuration) > 3.0)
                {
                    durationSecs = decodedDuration;
                }
            }

            // Brug strukturelle DJ Entry/Exit-punkter som primær MixIn / MixOut (med beat-aware fallback)
            double mixIn = container.EntryCandidates != null && container.EntryCandidates.Count > 0
                ? container.EntryCandidates[0].Time
                : FindMixInPointBeatAware(container.Map, container.Bpm);

            double mixOut = container.ExitCandidates != null && container.ExitCandidates.Count > 0
                ? container.ExitCandidates[0].Time
                : FindMixOutPointBeatAware(container.Map, container.Bpm, durationSecs);

            double verifiedDownbeat = ResolveTrueBarDownbeat(
                container.FirstBeatSeconds,
                container.FirstDownbeatSeconds,
                container.Bpm,
                container.Sections);

            return new TrackData
            {
                Title = title,
                Artist = artist,
                Bpm = container.Bpm,
                FirstBeatSeconds = container.FirstBeatSeconds,
                FirstDownbeatSeconds = verifiedDownbeat,
                Key = container.Key,
                Path = filePath,
                Duration = TimeSpan.FromSeconds(durationSecs),
                Energy = energy,
                SpectralMap = container.Map,
                MixInPoint = mixIn,
                MixOutPoint = mixOut,
                Lyrics = container.Lyrics ?? new List<LyricLine>(),
                Sections = container.Sections ?? new List<TrackSection>(),
                ExitCandidates = container.ExitCandidates ?? new List<MixCandidatePoint>(),
                EntryCandidates = container.EntryCandidates ?? new List<MixCandidatePoint>()
            };
        }

        /// <summary>
        /// Cross-checks FirstDownbeatSeconds against the track's own structural Drop/Breakdown boundaries
        /// on the exact beat grid (FirstBeatSeconds + k * beatLen) so Beat-2/Beat-3 ambiguity in 4-on-the-floor
        /// tracks never shifts transitions off Beat 1.
        /// </summary>
        public static double ResolveTrueBarDownbeat(double firstBeatSeconds, double firstDownbeatSeconds, float bpm, List<TrackSection> sections)
        {
            if (bpm <= 30f || sections == null || sections.Count == 0)
                return firstDownbeatSeconds;

            double beatLen = 60.0 / bpm;
            double barLen = beatLen * 4.0;

            var anchorSec = sections
                .Where(s => s.Start >= barLen * 4.0 &&
                            (s.Type == TrackSectionType.Drop || s.Type == TrackSectionType.Breakdown || s.Type == TrackSectionType.Bridge))
                .OrderBy(s => s.Start)
                .FirstOrDefault();

            if (anchorSec == null)
                return firstDownbeatSeconds;

            double k = Math.Round((anchorSec.Start - firstBeatSeconds) / beatLen);
            double trueBeat1 = firstBeatSeconds + k * beatLen;
            double phase = ((trueBeat1 % barLen) + barLen) % barLen;
            return Math.Round(phase, 4);
        }

        private void GenerateFullAnalysis(string filePath, string artist, string title, double durationSeconds, AnalysisContainer existing = null)
        {
            string mapPath = filePath + ".json";

            List<float[]> spectralMap = existing?.Map;
            float bpm = existing?.Bpm ?? 0f;
            string detectedKey = existing?.Key;

            // Kør kun BASS FFT/BPM-dekodning hvis vi ikke allerede har spektralmappet
            if (spectralMap == null || spectralMap.Count == 0 || bpm <= 0 || string.IsNullOrEmpty(detectedKey))
            {
                int decodeStream = Bass.CreateStream(filePath, 0, 0, BassFlags.Decode);
                if (decodeStream == 0) return;

                Bass.ChannelGetInfo(decodeStream, out var channelInfo);
                double sampleRate = channelInfo.Frequency > 0 ? channelInfo.Frequency : 44100.0;
                long totalBytes = Bass.ChannelGetLength(decodeStream);
                double totalSeconds = totalBytes > 0 ? Bass.ChannelBytes2Seconds(decodeStream, totalBytes) : durationSeconds;

                // Find BPM i sangens krop (20%..80%, op til 60s vindue) så stille intros ikke giver falsk lav BPM
                double bpmStart = totalSeconds > 40 ? totalSeconds * 0.2 : 0.0;
                double bpmEnd = totalSeconds > 40 ? Math.Min(totalSeconds * 0.8, bpmStart + 60.0) : Math.Max(15.0, totalSeconds);
                int minMaxBpm = (180 << 16) | 65; // Min=65, Max=180
                bpm = (float)BassFx.BPMDecodeGet(decodeStream, bpmStart, bpmEnd, minMaxBpm, BassFlags.Default, null, IntPtr.Zero);
                if (bpm <= 0)
                {
                    bpm = (float)BassFx.BPMDecodeGet(decodeStream, 0, Math.Max(15.0, totalSeconds * 0.5), 0, BassFlags.Default, null, IntPtr.Zero);
                }
                if (bpm > 0 && bpm < 65f) bpm *= 2f;
                if (bpm > 180f) bpm /= 2f;

                Bass.ChannelSetPosition(decodeStream, 0);

                spectralMap = new List<float[]>();
                double[] chroma = new double[12];
                float[] fft = new float[1024];

                double snapshotInterval = 0.1;
                double nextSnapshotTime = 0.0;

                while (Bass.ChannelIsActive(decodeStream) == PlaybackState.Playing)
                {
                    long bytePos = Bass.ChannelGetPosition(decodeStream);
                    double currentSeconds = Bass.ChannelBytes2Seconds(decodeStream, bytePos);

                    if (Bass.ChannelGetData(decodeStream, fft, (int)DataFlags.FFT2048) < 0) break;

                    for (int i = 1; i < fft.Length; i++)
                    {
                        float freq = (float)(i * sampleRate / 2048.0);
                        if (freq < 110f || freq > 3500f) continue;

                        double mag = fft[i];
                        if (mag <= 1e-5) continue;

                        double note = 12.0 * Math.Log2(freq / 440.0) + 69.0;
                        int noteIndex = ((int)Math.Round(note) % 12 + 12) % 12;
                        chroma[noteIndex] += mag * Math.Sqrt(freq / 440.0);
                    }

                    if (currentSeconds >= nextSnapshotTime)
                    {
                        float[] dataPoint = new float[4];
                        dataPoint[0] = fft.Take(10).Average();
                        dataPoint[1] = fft.Skip(10).Take(100).Average();
                        dataPoint[2] = fft.Skip(110).Average();
                        dataPoint[3] = (float)currentSeconds;

                        spectralMap.Add(dataPoint);
                        nextSnapshotTime += snapshotInterval;
                    }
                }

                detectedKey = MapChromaToCamelot(chroma);
                Bass.StreamFree(decodeStream);
            }

            // 2. Præcis Onset/Autocorrelation BPM + Beat-Grid (fanger 1-slaget og undgår BassFx 4/3-fejl)
            var beatGrid = BeatGridAnalyzer.Analyze(filePath, fallbackBpm: bpm);
            if (beatGrid.Bpm > 30f)
            {
                bpm = beatGrid.Bpm;
            }

            double effectiveDuration = (spectralMap != null && spectralMap.Count > 0)
                ? spectralMap.Last()[3]
                : durationSeconds;

            // Genbrug eksisterende lyrics ved SchemaVersion-opgradering så Whisper ikke behøver køre igen
            var lyrics = (existing?.Lyrics != null && existing.Lyrics.Count > 0)
                ? existing.Lyrics
                : _lyricsService.ExtractAndSyncLyrics(filePath, artist, title, effectiveDuration, spectralMap);

            // Rekonstruér hele sangens struktur (Intro, Chorus, Verse, Breakdown, Outro) + DJ Entry/Exit punkter
            var (sections, entries, exits) = TrackStructureAnalyzer.AnalyzeStructure(spectralMap, bpm, effectiveDuration, lyrics);

            var container = new AnalysisContainer
            {
                SchemaVersion = 3,
                Key = detectedKey,
                Bpm = bpm,
                FirstBeatSeconds = beatGrid.FirstBeatSeconds,
                FirstDownbeatSeconds = beatGrid.FirstDownbeatSeconds,
                Map = spectralMap,
                Lyrics = lyrics,
                Sections = sections,
                EntryCandidates = entries,
                ExitCandidates = exits
            };

            var options = new JsonSerializerOptions { WriteIndented = false };
            File.WriteAllText(mapPath, JsonSerializer.Serialize(container, options));
        }

        /// <summary>
        /// Preprocess step: re-verifies and syncs all tracks whose LRCLIB lyrics are still unverified
        /// by running Whisper directly on clean ONNX vocal stems (Kim_Vocal_2), then rebuilds Sections/Entries/Exits.
        /// </summary>
        public void SyncUnverifiedLyricsInLibrary(string libraryPath)
        {
            if (string.IsNullOrEmpty(libraryPath) || !Directory.Exists(libraryPath))
                return;

            var mp3Files = Directory.GetFiles(libraryPath, "*.mp3").OrderBy(f => f).ToList();
            int checkedCount = 0;
            int verifiedCount = 0;

            foreach (var mp3 in mp3Files)
            {
                string mapPath = mp3 + ".json";
                if (!File.Exists(mapPath)) continue;

                AnalysisContainer container;
                try
                {
                    container = JsonSerializer.Deserialize<AnalysisContainer>(File.ReadAllText(mapPath));
                }
                catch
                {
                    continue;
                }

                if (container?.Lyrics == null || container.Lyrics.Count == 0) continue;

                bool alreadyVerified = container.Lyrics.Any(l =>
                    !string.IsNullOrEmpty(l.Source) &&
                    (l.Source.Contains("Verified", StringComparison.OrdinalIgnoreCase) ||
                     l.Source.Contains("Sync", StringComparison.OrdinalIgnoreCase) ||
                     l.Source.Equals("Whisper", StringComparison.OrdinalIgnoreCase)));

                if (alreadyVerified)
                {
                    Console.WriteLine($"  [OK]   {Path.GetFileName(mp3)} ({container.Lyrics[0].Source})");
                    continue;
                }

                checkedCount++;
                double duration = (container.Map != null && container.Map.Count > 0) ? container.Map.Last()[3] : 200.0;
                Console.Write($"  [SYNC] {Path.GetFileName(mp3)}... ");

                if (_lyricsService.VerifyAndResyncExistingLyrics(mp3, container.Lyrics, duration, out double offset, out string status))
                {
                    verifiedCount++;
                    var (sections, entries, exits) = TrackStructureAnalyzer.AnalyzeStructure(container.Map, container.Bpm, duration, container.Lyrics);
                    container.Sections = sections;
                    container.EntryCandidates = entries;
                    container.ExitCandidates = exits;

                    var options = new JsonSerializerOptions { WriteIndented = false };
                    File.WriteAllText(mapPath, JsonSerializer.Serialize(container, options));
                    Console.WriteLine($"✅ {status}");
                }
                else
                {
                    Console.WriteLine($"⚠️ {status}");
                }
            }

            Console.WriteLine($"\nLyrics stem-sync complete: {verifiedCount}/{checkedCount} unverified tracks verified/synced.");
        }

        private static string MapChromaToCamelot(double[] chroma)
        {
            // Krumhansl-Schmuckler major/minor toneartsprofiler (langt mere præcis end kun grundtone + terts)
            double[] majorProfile = { 6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88 };
            double[] minorProfile = { 6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17 };

            string[] camelotMinor = { "5A", "12A", "7A", "2A", "9A", "4A", "11A", "6A", "1A", "8A", "3A", "10A" };
            string[] camelotMajor = { "8B", "3B", "10B", "5B", "12B", "7B", "2B", "9B", "4B", "11B", "6B", "1B" };

            double chromaMean = chroma.Average();
            double majorMean = majorProfile.Average();
            double minorMean = minorProfile.Average();

            int bestRoot = 0;
            bool bestIsMinor = false;
            double bestCorr = double.NegativeInfinity;

            for (int root = 0; root < 12; root++)
            {
                double corrMaj = CorrelateProfile(chroma, chromaMean, majorProfile, majorMean, root);
                if (corrMaj > bestCorr)
                {
                    bestCorr = corrMaj;
                    bestRoot = root;
                    bestIsMinor = false;
                }

                double corrMin = CorrelateProfile(chroma, chromaMean, minorProfile, minorMean, root);
                if (corrMin > bestCorr)
                {
                    bestCorr = corrMin;
                    bestRoot = root;
                    bestIsMinor = true;
                }
            }

            return bestIsMinor ? camelotMinor[bestRoot] : camelotMajor[bestRoot];
        }

        private static double CorrelateProfile(double[] chroma, double chromaMean, double[] profile, double profileMean, int root)
        {
            double num = 0, denA = 0, denB = 0;
            for (int i = 0; i < 12; i++)
            {
                double c = chroma[(root + i) % 12] - chromaMean;
                double p = profile[i] - profileMean;
                num += c * p;
                denA += c * c;
                denB += p * p;
            }
            double den = Math.Sqrt(denA * denB);
            return den > 0 ? num / den : 0.0;
        }

        /// <summary>
        /// Compute a simple per-beat energy curve from the spectral map and BPM.
        /// Returns a list of (beatIndex, timeSeconds, energy).
        /// </summary>
        private static List<(int BeatIndex, double Time, double Energy)> BuildBeatEnergyCurve(List<float[]> spectralMap, float bpm)
        {
            var result = new List<(int, double, double)>();
            if (spectralMap == null || spectralMap.Count == 0 || bpm <= 0)
                return result;

            int timeIndex = spectralMap[0].Length - 1;
            double beatLen = 60.0 / bpm;

            double trackSeconds = spectralMap.Last()[timeIndex];
            int totalBeats = Math.Max(1, (int)Math.Ceiling(trackSeconds / beatLen));

            int frameIndex = 0;
            for (int beat = 0; beat < totalBeats; beat++)
            {
                double start = beat * beatLen;
                double end = start + beatLen;

                double sumEnergy = 0.0;
                int count = 0;

                // accumulate frames within this beat window
                while (frameIndex < spectralMap.Count && spectralMap[frameIndex][timeIndex] < start)
                    frameIndex++;

                int j = frameIndex;
                while (j < spectralMap.Count && spectralMap[j][timeIndex] < end)
                {
                    var frame = spectralMap[j];
                    double e = frame[0] + frame[1] + frame[2];
                    sumEnergy += e;
                    count++;
                    j++;
                }

                if (count > 0)
                {
                    double avgEnergy = sumEnergy / count;
                    double midTime = start + beatLen * 0.5;
                    result.Add((beat, midTime, avgEnergy));
                }
            }

            return result;
        }

        /// <summary>
        /// Beat-aware mix-in point using a hybrid of derivative and plateau logic.
        /// 1) Build per-beat energy, 2) find strong positive changes, 3) validate
        /// that they lead into a reasonably stable, high-energy plateau.
        /// </summary>
        public static double FindMixInPointBeatAware(List<float[]> spectralMap, float bpm)
        {
            var beats = BuildBeatEnergyCurve(spectralMap, bpm);
            if (beats.Count == 0)
                return 0.0;

            // Compute robust statistics on the first half of the track
            int half = beats.Count / 2;
            var firstHalf = beats.Take(Math.Max(half, 1)).ToList();
            var firstHalfE = firstHalf.Select(b => b.Energy).OrderBy(x => x).ToList();
            double median = firstHalfE[firstHalfE.Count / 2];

            // Build a smoothed energy curve over beats
            int smoothWindow = 3; // beats
            double[] smoothE = new double[beats.Count];
            for (int i = 0; i < beats.Count; i++)
            {
                int start = Math.Max(0, i - smoothWindow);
                int end = Math.Min(beats.Count - 1, i + smoothWindow);
                int len = end - start + 1;
                double sum = 0.0;
                for (int j = start; j <= end; j++)
                    sum += beats[j].Energy;
                smoothE[i] = sum / len;
            }

            // Derivative of smoothed energy
            double[] dE = new double[beats.Count];
            dE[0] = 0.0;
            for (int i = 1; i < beats.Count; i++)
                dE[i] = smoothE[i] - smoothE[i - 1];

            // Use a relative threshold on positive changes to find candidate "drop in" points
            double absMaxPos = dE.Max(v => Math.Max(0.0, v));
            double riseThresh = absMaxPos * 0.5; // top ~50% of positive changes
            double highLevel = median * 1.3;      // plateau should be clearly above intro median

            int plateauBeats = 8; // ~2 bars

            for (int i = 1; i < beats.Count - plateauBeats; i++)
            {
                // Skip the very beginning to allow clean intros
                if (beats[i].Time < 2.0)
                    continue;

                bool strongRise = dE[i] >= riseThresh;
                if (!strongRise)
                    continue;

                // Validate plateau starting at this beat
                var window = beats.Skip(i).Take(plateauBeats).ToList();
                double minE = window.Min(b => b.Energy);
                double maxE = window.Max(b => b.Energy);

                if (minE > highLevel)
                {
                    // plateau should be relatively stable (no explosive ramp-up inside plateau)
                    if (maxE < minE * 1.3)
                        return beats[i].Time;
                }
            }

            // fallback: first beat time
            return beats[0].Time;
        }

        /// <summary>
        /// Beat-aware mix-out point using derivative + plateau:
        /// find the last stable high-energy plateau that is followed by
        /// a sustained drop in energy.
        /// </summary>
        public static double FindMixOutPointBeatAware(List<float[]> spectralMap, float bpm, double trackDurationSeconds)
        {
            var beats = BuildBeatEnergyCurve(spectralMap, bpm);
            if (beats.Count == 0)
                return Math.Max(0, trackDurationSeconds - 10.0);

            // Work primarily on the last half of the track
            int startIndex = beats.Count / 2;
            var lastHalf = beats.Skip(startIndex).ToList();
            if (lastHalf.Count == 0)
                lastHalf = beats;

            var lastHalfE = lastHalf.Select(b => b.Energy).OrderBy(x => x).ToList();
            double median = lastHalfE[lastHalfE.Count / 2];

            // Smoothed energy for lastHalf
            int smoothWindow = 3;
            double[] smoothE = new double[lastHalf.Count];
            for (int i = 0; i < lastHalf.Count; i++)
            {
                int s = Math.Max(0, i - smoothWindow);
                int e = Math.Min(lastHalf.Count - 1, i + smoothWindow);
                int len = e - s + 1;
                double sum = 0.0;
                for (int j = s; j <= e; j++)
                    sum += lastHalf[j].Energy;
                smoothE[i] = sum / len;
            }

            // Derivative of smoothed energy (within lastHalf)
            double[] dE = new double[lastHalf.Count];
            dE[0] = 0.0;
            for (int i = 1; i < lastHalf.Count; i++)
                dE[i] = smoothE[i] - smoothE[i - 1];

            double absMaxNeg = dE.Min(v => Math.Min(0.0, v)); // most negative value (<=0)
            double dropThresh = absMaxNeg * 0.5;              // half of the strongest negative drop

            double highLevel = median * 1.1;
            double lowLevel = median * 0.6;

            int plateauBeats = 8; // ~2 bars of groove
            int tailBeats = 8;    // ~2 bars of low-energy tail

            // Scan from the end backwards in lastHalf indices
            for (int i = lastHalf.Count - 2; i >= plateauBeats + tailBeats; i--)
            {
                bool strongDrop = dE[i] <= dropThresh;
                if (!strongDrop)
                    continue;

                int plateauStart = i - plateauBeats + 1;
                int tailStart = i + 1;
                if (plateauStart < 0 || tailStart + tailBeats > lastHalf.Count)
                    continue;

                var plateau = lastHalf.Skip(plateauStart).Take(plateauBeats).ToList();
                var tail = lastHalf.Skip(tailStart).Take(tailBeats).ToList();

                double plateauMin = plateau.Min(b => b.Energy);
                double plateauMax = plateau.Max(b => b.Energy);
                double tailMax = tail.Max(b => b.Energy);

                if (plateauMin > highLevel && tailMax < lowLevel)
                {
                    // plateau should be relatively stable
                    if (plateauMax < plateauMin * 1.3)
                    {
                        var beat = plateau.Last();
                        // keep a small safety margin before absolute end
                        return Math.Min(beat.Time, Math.Max(0, trackDurationSeconds - 5.0));
                    }
                }
            }

            // fallback: a bit before the end
            return Math.Max(0, trackDurationSeconds - 10.0);
        }

        public static float CalculateEffectiveBpmDiff(float bpm1, float bpm2)
        {
            if (bpm1 <= 0 || bpm2 <= 0) return 0f;
            float d1 = Math.Abs(bpm1 - bpm2);
            float dHalf = Math.Abs(bpm1 - bpm2 * 0.5f);
            float dDouble = Math.Abs(bpm1 - bpm2 * 2.0f);
            return Math.Min(d1, Math.Min(dHalf, dDouble));
        }

        public static float CalculateCompatibility(TrackData current, TrackData next)
        {
            float bpmDiff = CalculateEffectiveBpmDiff(current.Bpm, next.Bpm);
            float bpmScore = Math.Max(0, 1.0f - (bpmDiff / 15.0f));
            float harmonicScore = 0.5f;

            if (current.Key != null && next.Key != null)
            {
                if (current.Key == next.Key) harmonicScore = 1.0f;
                else if (IsHarmonicNeighbor(current.Key, next.Key)) harmonicScore = 0.8f;
                else harmonicScore = 0.1f;
            }

            return (harmonicScore * 0.6f) + (bpmScore * 0.4f);
        }

        public static bool IsHarmonicNeighbor(string key1, string key2)
        {
            if (string.IsNullOrEmpty(key1) || string.IsNullOrEmpty(key2)) return false;
            if (key1 == key2) return true;

            try
            {
                int num1 = int.Parse(key1[0..^1]);
                char let1 = key1.Last();
                int num2 = int.Parse(key2[0..^1]);
                char let2 = key2.Last();

                if (num1 == num2 && let1 != let2) return true;
                if (let1 == let2)
                {
                    if (Math.Abs(num1 - num2) == 1) return true;
                    if ((num1 == 12 && num2 == 1) || (num1 == 1 && num2 == 12)) return true;
                }
            }
            catch { return false; }
            return false;
        }

        public static double CalculateIntroWindow(TrackData track)
        {
            if (track.SpectralMap == null || track.SpectralMap.Count == 0) return 0;
            int startIndex = (int)(track.MixInPoint * 10);
            int timeIndex = track.SpectralMap[0].Length - 1;

            // Definér energi som sum af alle bånd undtagen tid
            float InitialEnergyAt(int idx)
            {
                float sum = 0;
                for (int b = 0; b < timeIndex; b++) sum += track.SpectralMap[idx][b];
                return sum;
            }

            float initialEnergy = InitialEnergyAt(startIndex);

            for (int i = startIndex + 10; i < startIndex + 300 && i < track.SpectralMap.Count; i++)
            {
                float currentEnergy = InitialEnergyAt(i);
                if (currentEnergy > initialEnergy * 1.5f || currentEnergy > 0.4f)
                    return track.SpectralMap[i][timeIndex] - track.MixInPoint;
            }
            return 8.0;
        }

        public static int CalculateIntuitiveFade(TrackData current, TrackData next)
        {
            double introWindow = CalculateIntroWindow(next);
            double durationSecs = 8.0;

            if (introWindow > 12) durationSecs = 10.0;
            if (introWindow < 5) durationSecs = 4.0;

            if (current.Key != null && next.Key != null)
            {
                if (IsHarmonicNeighbor(current.Key, next.Key)) durationSecs *= 1.4;
                else durationSecs *= 0.6;
            }
            else
            {
                durationSecs = Math.Clamp(durationSecs, 4.0, 8.0);
            }

            return (int)(durationSecs * 1000);
        }
    }
}