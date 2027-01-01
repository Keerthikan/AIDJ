using System;
using System.Collections.Generic;
using System.Linq;

namespace AIDJ.Core.Services
{
    public class LibraryHealthReport
    {
        public int TotalTracks { get; set; }
        public List<TrackData> PlayableTracks { get; set; } = new();
        public List<(TrackData Track, string Reason)> OrphanTracks { get; set; } = new();
        public int SmoothTransitions { get; set; }
        public int TotalTransitions { get; set; }
        public double HealthScorePercent { get; set; }
        public bool IsReadyForPlayback => HealthScorePercent >= 55.0 && PlayableTracks.Count >= 2;
        public List<string> BridgeSuggestions { get; set; } = new();
    }

    /// <summary>
    /// Evaluates the musical health of a MusicLibrary before playback:
    /// - Detects isolated "orphan" tracks that have no compatible BPM/harmonic partner (preventing trainwrecks)
    /// - Computes an overall 0-100% Library Health Score on the 2-opt optimal set order
    /// - Outputs exact BPM + Camelot Key bridge-track recommendations to fill any gaps.
    /// </summary>
    public static class LibraryHealthService
    {
        public static LibraryHealthReport Evaluate(IReadOnlyList<TrackData> library)
        {
            var report = new LibraryHealthReport { TotalTracks = library?.Count ?? 0 };
            if (library == null || library.Count < 2)
                return report;

            // 1. Identify orphan tracks that have NO compatible partner in the entire library
            foreach (var t in library)
            {
                float bestCompat = 0f;
                float minBpmDiff = float.MaxValue;
                foreach (var other in library)
                {
                    if (ReferenceEquals(t, other)) continue;
                    float bpmDiff = TrackAnalysisService.CalculateEffectiveBpmDiff(t.Bpm, other.Bpm);
                    if (bpmDiff < minBpmDiff) minBpmDiff = bpmDiff;
                    float compat = TrackAnalysisService.CalculateCompatibility(t, other);
                    if (compat > bestCompat) bestCompat = compat;
                }

                if (minBpmDiff > 10.0f)
                {
                    report.OrphanTracks.Add((t, $"No BPM neighbor within 10 BPM (closest diff: {minBpmDiff:F1} BPM)"));
                }
                else if (bestCompat < 0.35f)
                {
                    report.OrphanTracks.Add((t, $"No harmonic/energy partner (best compat: {bestCompat:F2})"));
                }
                else
                {
                    report.PlayableTracks.Add(t);
                }
            }

            if (report.PlayableTracks.Count < 2)
                return report;

            // 2. Evaluate the 2-opt optimal set order across all playable tracks
            var order = TrackSelector.BuildOptimalSetOrder(report.PlayableTracks);
            report.PlayableTracks = order;
            report.TotalTransitions = order.Count - 1;

            double totalQuality = 0.0;
            for (int i = 0; i < order.Count - 1; i++)
            {
                var a = order[i];
                var b = order[i + 1];
                float bpmDiff = TrackAnalysisService.CalculateEffectiveBpmDiff(a.Bpm, b.Bpm);
                bool harmonic = a.Key != null && b.Key != null && TrackAnalysisService.IsHarmonicNeighbor(a.Key, b.Key);

                double stepScore = (bpmDiff <= 6.0f ? 0.55 : bpmDiff <= 10.0f ? 0.35 : 0.0)
                                 + (harmonic ? 0.45 : 0.10);
                totalQuality += stepScore;

                if (bpmDiff <= 8.0f && harmonic)
                    report.SmoothTransitions++;
                else if (bpmDiff > 10.0f)
                    report.BridgeSuggestions.Add($"BPM bridge (~{(a.Bpm + b.Bpm) / 2f:F0} BPM, key {a.Key} or {b.Key}) between '{a.Title}' and '{b.Title}'");
                else if (!harmonic)
                    report.BridgeSuggestions.Add($"Harmonic bridge (~{(a.Bpm + b.Bpm) / 2f:F0} BPM, key {a.Key} -> {b.Key}) between '{a.Title}' and '{b.Title}'");
            }

            report.HealthScorePercent = Math.Clamp((totalQuality / Math.Max(1, report.TotalTransitions)) * 100.0, 0.0, 100.0);
            return report;
        }

        public static void PrintSummary(LibraryHealthReport report)
        {
            string badge = report.HealthScorePercent >= 75.0 ? "✅ READY"
                         : report.HealthScorePercent >= 55.0 ? "⚠️ FAIR"
                         : "❌ POOR (Add more compatible tracks before playing)";

            Console.WriteLine("\n================ LIBRARY HEALTH GATE ================");
            Console.WriteLine($"  Health Score: {report.HealthScorePercent:F0}% {badge} | Playable: {report.PlayableTracks.Count}/{report.TotalTracks} tracks | Smooth harmonic+BPM: {report.SmoothTransitions}/{report.TotalTransitions}");

            if (report.OrphanTracks.Count > 0)
            {
                Console.WriteLine($"  Skipped {report.OrphanTracks.Count} orphan track(s) (no compatible mix partner):");
                foreach (var (track, reason) in report.OrphanTracks)
                    Console.WriteLine($"    - {track.Title} ({track.Bpm:F0} BPM, {track.Key}): {reason}");
            }

            if (report.BridgeSuggestions.Count > 0)
            {
                Console.WriteLine("  Top bridge-track suggestions to raise Library Health:");
                foreach (var s in report.BridgeSuggestions.Take(5))
                    Console.WriteLine($"    - {s}");
            }
        }
    }
}
