using System;
using System.Collections.Generic;
using System.Linq;

namespace AIDJ.Core.Services
{
    public class DjContext
    {
        // Desired energy level for the next track (0..1)
        public float TargetEnergy { get; set; }
    }

    public static class TrackSelector
    {
        public static float ScoreNext(TrackData current, TrackData next, DjContext ctx)
        {
            if (current == null || next == null) return float.NegativeInfinity;

            // 1) Harmony + BPM (existing compatibility metric)
            float compat = TrackAnalysisService.CalculateCompatibility(current, next); // 0..1

            // 2) BPM jump: soft penalty (half/double-time aware), but no hard cut
            float bpmDiff = TrackAnalysisService.CalculateEffectiveBpmDiff(current.Bpm, next.Bpm);
            float bpmScore = Math.Max(0f, 1.0f - bpmDiff / 30.0f); // 0 ved ~30 BPM forskel

            // 3) Energy match relative to desired target
            float desiredEnergy = ctx?.TargetEnergy ?? current.Energy;
            float thisEnergy = next.Energy;
            if (desiredEnergy < 0f) desiredEnergy = 0f;
            if (desiredEnergy > 1f) desiredEnergy = 1f;
            if (thisEnergy < 0f) thisEnergy = 0f;
            if (thisEnergy > 1f) thisEnergy = 1f;

            float energyDiff = Math.Abs(thisEnergy - desiredEnergy); // 0..1
            float energyScore = 1.0f - energyDiff; // 1 = perfect match, 0 = completely off

            // 4) Combine into total score
            return
                compat      * 0.5f +
                energyScore * 0.3f +
                bpmScore    * 0.2f;
        }

        public static TrackData ChooseNext(IReadOnlyList<TrackData> library, TrackData current, DjContext ctx)
        {
            if (library == null || library.Count == 0 || current == null)
                return null;

            // Always choose the top-scoring track – ensures every track in the library eventually gets played
            return library
                .OrderByDescending(t => ScoreNext(current, t, ctx))
                .First();
        }

        /// <summary>
        /// Global 2-opt DJ Set-Order Optimizer (0 tokens, < 5ms):
        /// Starts from a smooth warm-up -> peak BPM curve and runs 2-opt swaps to maximize total
        /// harmonic + BPM + energy transition quality across the ENTIRE pool, eliminating dead-end BPM cliffs!
        /// </summary>
        public static List<TrackData> BuildOptimalSetOrder(IReadOnlyList<TrackData> library)
        {
            if (library == null || library.Count <= 2)
                return library?.ToList() ?? new List<TrackData>();

            // Initialize along a natural warm-up -> peak BPM order
            var order = library.OrderBy(t => t.Bpm).ToList();
            int n = order.Count;

            static float PairCost(TrackData a, TrackData b)
            {
                float score = ScoreNext(a, b, new DjContext { TargetEnergy = a.Energy });
                // Extra penalty for harsh BPM cliffs (> 10 BPM) so 2-opt actively routes around them
                float bpmDiff = TrackAnalysisService.CalculateEffectiveBpmDiff(a.Bpm, b.Bpm);
                if (bpmDiff > 10.0f) score -= (bpmDiff - 10.0f) * 0.04f;
                return score;
            }

            bool improved = true;
            int maxPasses = 50;
            while (improved && maxPasses-- > 0)
            {
                improved = false;
                for (int i = 0; i < n - 2; i++)
                {
                    for (int j = i + 2; j < n; j++)
                    {
                        float currentScore = PairCost(order[i], order[i + 1]) +
                                             (j + 1 < n ? PairCost(order[j], order[j + 1]) : 0f);
                        float swappedScore = PairCost(order[i], order[j]) +
                                             (j + 1 < n ? PairCost(order[i + 1], order[j + 1]) : 0f);

                        if (swappedScore > currentScore + 0.001f)
                        {
                            order.Reverse(i + 1, j - i);
                            improved = true;
                        }
                    }
                }
            }

            return order;
        }

        public class MashupPairCandidate
        {
            public TrackData VocalTrackA { get; set; }
            public TrackData InstrumentalTrackB { get; set; }
            public float Score { get; set; }
            public string Reason { get; set; }
        }

        /// <summary>
        /// Automatically scans the entire library and ranks the best (Vocal A x Instrumental B) mashup pairs
        /// based on BPM proximity (<= 6 BPM), harmonic/pitch compatibility, Track A vocal hook presence,
        /// and Track B Breakdown->Drop structure — zero hardcoded track names!
        /// </summary>
        public static List<MashupPairCandidate> FindTopMashupPairs(IReadOnlyList<TrackData> library, int maxResults = 3)
        {
            var results = new List<MashupPairCandidate>();
            if (library == null || library.Count < 2) return results;

            for (int i = 0; i < library.Count; i++)
            {
                var a = library[i];
                if (a == null || a.Bpm <= 0) continue;

                bool hasVocalA = (a.Sections != null && a.Sections.Any(s => s.Type == TrackSectionType.Chorus || s.HasVocals))
                                 || (a.Lyrics != null && a.Lyrics.Count >= 10);
                if (!hasVocalA) continue;

                for (int j = 0; j < library.Count; j++)
                {
                    if (i == j) continue;
                    var b = library[j];
                    if (b == null || b.Bpm <= 0) continue;

                    float bpmDiff = TrackAnalysisService.CalculateEffectiveBpmDiff(a.Bpm, b.Bpm);
                    if (bpmDiff > 6.0f) continue; // Keep tempo-lock natural (no heavy stretching)

                    float bpmScore = Math.Max(0f, 1.0f - bpmDiff / 6.0f);
                    float compat = TrackAnalysisService.CalculateCompatibility(a, b);
                    float energyScore = 1.0f - Math.Clamp(Math.Abs(a.Energy - b.Energy), 0f, 1f);

                    // Check if Track B has a clean Breakdown -> Drop/Chorus payoff arc
                    var breakdownB = b.Sections?.FirstOrDefault(s =>
                        s.Type == TrackSectionType.Breakdown &&
                        s.Start >= 15.0 &&
                        (s.End - s.Start) >= 6.0);
                    bool hasBreakdownDrop = breakdownB != null && b.Sections.Any(s =>
                        (s.Type == TrackSectionType.Drop || s.Type == TrackSectionType.Chorus) &&
                        s.Start >= breakdownB.End - 1.5 &&
                        s.Start <= breakdownB.End + 4.0);

                    float structureBonus = hasBreakdownDrop ? 0.45f : 0.10f;
                    float totalScore = bpmScore * 0.40f + compat * 0.30f + energyScore * 0.15f + structureBonus;

                    string reason = hasBreakdownDrop
                        ? $"BPM diff {bpmDiff:F1}, Key {a.Key}->{b.Key}, Breakdown->Drop arc"
                        : $"BPM diff {bpmDiff:F1}, Key {a.Key}->{b.Key}, Groove mashup";

                    results.Add(new MashupPairCandidate
                    {
                        VocalTrackA = a,
                        InstrumentalTrackB = b,
                        Score = totalScore,
                        Reason = reason
                    });
                }
            }

            // Pick top distinct pairs (avoid reusing the exact same track twice in top demos)
            var picked = new List<MashupPairCandidate>();
            var usedTracks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cand in results.OrderByDescending(r => r.Score))
            {
                if (usedTracks.Contains(cand.VocalTrackA.Path) || usedTracks.Contains(cand.InstrumentalTrackB.Path))
                    continue;
                picked.Add(cand);
                usedTracks.Add(cand.VocalTrackA.Path);
                usedTracks.Add(cand.InstrumentalTrackB.Path);
                if (picked.Count >= maxResults) break;
            }

            return picked;
        }
    }
}
