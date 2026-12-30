using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AIDJ.Core.Services
{
    public class WordplayBridge
    {
        public TrackData TrackA { get; set; }
        public TrackData TrackB { get; set; }
        public LyricLine LineA { get; set; }
        public LyricLine LineB { get; set; }
        public string SharedPhrase { get; set; }
        public float Score { get; set; }
    }

    /// <summary>
    /// Scans synced lyrics between tracks to discover DJ wordplay / call-and-response bridges
    /// (e.g. "lost in the way you move" -> "I really like the way you move",
    ///  "All I need is one night" -> "That's why I need a one dance").
    /// </summary>
    public static class WordplayMatcher
    {
        private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "you", "that", "with", "for", "this", "from", "have", "just",
            "like", "your", "what", "when", "they", "know", "want", "make", "dont", "aint",
            "yeah", "all", "got", "out", "but", "not", "are", "was", "can", "too", "get",
            "now", "see", "say", "how", "she", "her", "him", "his", "its", "our", "off",
            "cause", "wanna", "gonna", "gotta", "there", "here", "then", "than", "into"
        };

        private static readonly Regex WordRegex = new(@"[a-z]+", RegexOptions.Compiled);

        public static WordplayBridge FindBestBridge(TrackData a, TrackData b, float maxEffectiveBpmDiff = 10.0f)
        {
            if (a?.Lyrics == null || b?.Lyrics == null || a.Lyrics.Count == 0 || b.Lyrics.Count == 0)
                return null;

            float bpmDiff = TrackAnalysisService.CalculateEffectiveBpmDiff(a.Bpm, b.Bpm);
            if (bpmDiff > maxEffectiveBpmDiff)
                return null;

            double minA = Math.Max(30.0, a.Duration.TotalSeconds * 0.30);
            double maxA = Math.Max(minA + 10.0, a.Duration.TotalSeconds - 15.0);
            double maxB = Math.Min(b.Duration.TotalSeconds - 25.0, Math.Max(65.0, b.Duration.TotalSeconds * 0.65));

            var candA = a.Lyrics.Where(l => l.Start >= minA && l.Start <= maxA).ToList();
            var candB = b.Lyrics.Where(l => l.Start >= 4.0 && l.Start <= maxB).ToList();
            if (candA.Count == 0 || candB.Count == 0)
                return null;

            WordplayBridge best = null;

            foreach (var la in candA)
            {
                var wA = ExtractWords(la.Text);
                if (wA.Count < 2) continue;
                var ng3A = ExtractNgrams(wA, 3);
                var ng2A = ExtractNgrams(wA, 2);

                foreach (var lb in candB)
                {
                    var wB = ExtractWords(lb.Text);
                    if (wB.Count < 2) continue;

                    string matchedPhrase = null;
                    float phraseScore = 0f;

                    var ng3B = ExtractNgrams(wB, 3);
                    foreach (var p in ng3A)
                    {
                        if (ng3B.Contains(p))
                        {
                            matchedPhrase = p;
                            phraseScore = 3.0f;
                            break;
                        }
                    }

                    if (matchedPhrase == null)
                    {
                        var ng2B = ExtractNgrams(wB, 2);
                        foreach (var p in ng2A)
                        {
                            if (ng2B.Contains(p))
                            {
                                matchedPhrase = p;
                                phraseScore = 1.8f;
                                break;
                            }
                        }
                    }

                    if (matchedPhrase == null) continue;

                    // Bonus for hooks, harmonic compatibility, tight BPM, and iconic content words (move/love/need/dance/club/name/dream)
                    float score = phraseScore;
                    if (la.IsHook) score += 0.8f;
                    if (lb.IsHook) score += 1.0f;
                    if (TrackAnalysisService.IsHarmonicNeighbor(a.Key, b.Key)) score += 0.7f;
                    score += Math.Max(0f, (10f - bpmDiff) * 0.12f);

                    // Prefer earlier entry in Track B so the listener enjoys the song from near its start/first chorus
                    if (lb.Start <= 45.0) score += 0.5f;

                    // Penalize generic pronoun-only phrases
                    var pw = matchedPhrase.Split(' ');
                    int contentWords = pw.Count(w => !StopWords.Contains(w) && w.Length >= 3);
                    if (contentWords == 0) continue;
                    score += contentWords * 0.5f;

                    if (best == null || score > best.Score)
                    {
                        best = new WordplayBridge
                        {
                            TrackA = a,
                            TrackB = b,
                            LineA = la,
                            LineB = lb,
                            SharedPhrase = matchedPhrase,
                            Score = score
                        };
                    }
                }
            }

            return best;
        }

        public static List<WordplayBridge> FindTopLibraryBridges(List<TrackData> library, int maxResults = 5)
        {
            var results = new List<WordplayBridge>();
            if (library == null || library.Count < 2) return results;

            for (int i = 0; i < library.Count; i++)
            {
                for (int j = 0; j < library.Count; j++)
                {
                    if (i == j) continue;
                    var bridge = FindBestBridge(library[i], library[j], maxEffectiveBpmDiff: 8.0f);
                    if (bridge != null && bridge.Score >= 3.5f)
                        results.Add(bridge);
                }
            }

            // Keep diverse pairs (avoid returning both A->B and B->A in top results)
            var deduped = new List<WordplayBridge>();
            var usedPairs = new HashSet<string>();
            foreach (var b in results.OrderByDescending(x => x.Score))
            {
                string key1 = $"{b.TrackA.Title}|{b.TrackB.Title}";
                string key2 = $"{b.TrackB.Title}|{b.TrackA.Title}";
                if (usedPairs.Contains(key1) || usedPairs.Contains(key2)) continue;
                usedPairs.Add(key1);
                deduped.Add(b);
                if (deduped.Count >= maxResults) break;
            }
            return deduped;
        }

        private static List<string> ExtractWords(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return new List<string>();
            return WordRegex.Matches(text.ToLowerInvariant())
                .Select(m => m.Value)
                .Where(w => w.Length >= 2)
                .ToList();
        }

        private static HashSet<string> ExtractNgrams(List<string> words, int n)
        {
            var set = new HashSet<string>();
            for (int i = 0; i <= words.Count - n; i++)
            {
                var slice = words.Skip(i).Take(n).ToList();
                // Require at least one non-stopword with length >= 4 (e.g. "move", "need", "find", "club", "love", "dream")
                if (!slice.Any(w => !StopWords.Contains(w) && w.Length >= 4))
                    continue;
                set.Add(string.Join(" ", slice));
            }
            return set;
        }
    }
}
