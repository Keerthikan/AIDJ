using System;
using System.Collections.Generic;
using System.Linq;

namespace AIDJ.Core.Services
{
    /// <summary>
    /// Combines beat/bar-aligned spectral energy (bass/mids/highs) with timestamped lyrics
    /// to reconstruct the full musical anatomy of a track (Intro, Chorus/Drop, Verse, Breakdown, Outro)
    /// and rank true DJ Entry & Exit points inside the song structure.
    /// </summary>
    public static class TrackStructureAnalyzer
    {
        private class BarInfo
        {
            public int Index;
            public double Start;
            public double End;
            public float Bass;
            public float Mids;
            public float Highs;
            public float Energy => Bass + Mids + Highs;
            public bool HasVocals;
            public bool HasHookVocals;
            public TrackSectionType RawType;
        }

        public static (List<TrackSection> Sections, List<MixCandidatePoint> Entries, List<MixCandidatePoint> Exits)
            AnalyzeStructure(List<float[]> spectralMap, float bpm, double durationSeconds, List<LyricLine> lyrics)
        {
            var sections = new List<TrackSection>();
            var entries = new List<MixCandidatePoint>();
            var exits = new List<MixCandidatePoint>();

            if (spectralMap == null || spectralMap.Count == 0 || durationSeconds <= 0)
                return (sections, entries, exits);

            double effectiveBpm = bpm > 30 ? bpm : 120.0;
            double beatLen = 60.0 / effectiveBpm;
            double barLen = beatLen * 4.0; // 1 bar = 4 beats
            int totalBars = Math.Max(1, (int)Math.Ceiling(durationSeconds / barLen));

            // 1. Aggregate spectral energy and lyric state per musical bar
            var bars = new List<BarInfo>(totalBars);
            for (int b = 0; b < totalBars; b++)
            {
                double t0 = b * barLen;
                double t1 = Math.Min(durationSeconds, t0 + barLen);
                if (t1 - t0 < 0.3) break;

                var frames = spectralMap.Where(f => f[3] >= t0 && f[3] < t1).ToList();
                float bass = frames.Count > 0 ? frames.Average(f => f[0]) : 0f;
                float mids = frames.Count > 0 ? frames.Average(f => f[1]) : 0f;
                float highs = frames.Count > 0 ? frames.Average(f => f[2]) : 0f;

                var overlappingLyrics = lyrics?.Where(l => l.End > t0 + 0.15 && l.Start < t1 - 0.15).ToList();
                bool hasVocals = overlappingLyrics != null && overlappingLyrics.Count > 0;
                bool hasHook = overlappingLyrics != null && overlappingLyrics.Any(l => l.IsHook);

                bars.Add(new BarInfo
                {
                    Index = b,
                    Start = t0,
                    End = t1,
                    Bass = bass,
                    Mids = mids,
                    Highs = highs,
                    HasVocals = hasVocals,
                    HasHookVocals = hasHook
                });
            }

            if (bars.Count == 0)
                return (sections, entries, exits);

            // 2. Compute robust dynamic thresholds for this track
            var activeBars = bars.Where(b => b.Energy > 0.01f).ToList();
            if (activeBars.Count == 0) activeBars = bars;

            var sortedBass = activeBars.Select(b => b.Bass).OrderBy(x => x).ToList();
            var sortedEnergy = activeBars.Select(b => b.Energy).OrderBy(x => x).ToList();

            float p75Bass = Percentile(sortedBass, 0.75f);
            float medianBass = Percentile(sortedBass, 0.50f);
            float p70Energy = Percentile(sortedEnergy, 0.70f);
            float medianEnergy = Percentile(sortedEnergy, 0.50f);

            float fullBeatBassThresh = Math.Max(medianBass * 0.65f, p75Bass * 0.48f);
            float peakDropBassThresh = Math.Max(medianBass * 0.90f, p75Bass * 0.72f);
            float lowBreakBassThresh = Math.Min(medianBass * 0.48f, p75Bass * 0.35f);

            // Identify first bar where the main beat/drop kicks in
            int firstFullBeatBar = bars.FindIndex(b => b.Start >= 1.5 && b.Bass >= fullBeatBassThresh);
            if (firstFullBeatBar < 0) firstFullBeatBar = 0;

            // Identify last bar with strong main-body energy (before beat-switch outro or fade-out)
            int lastStrongGrooveBar = bars.FindLastIndex(b => b.Bass >= fullBeatBassThresh);
            if (lastStrongGrooveBar < 0) lastStrongGrooveBar = bars.Count - 1;

            // 3. Classify each bar
            for (int i = 0; i < bars.Count; i++)
            {
                var bar = bars[i];

                if (i < firstFullBeatBar)
                {
                    bar.RawType = TrackSectionType.Intro;
                }
                else if (i > lastStrongGrooveBar && bar.Start > durationSeconds * 0.65)
                {
                    bar.RawType = TrackSectionType.Outro;
                }
                else if (bar.HasHookVocals)
                {
                    bar.RawType = bar.Bass >= lowBreakBassThresh
                        ? TrackSectionType.Chorus
                        : TrackSectionType.Bridge;
                }
                else if (bar.Bass < lowBreakBassThresh)
                {
                    // After 70% of the song, if bass permanently drops to half/low level (like a beat-switch outro),
                    // check if peak bass ever comes back!
                    bool peakReturnsLater = bars.Skip(i + 1).Any(later => later.Bass >= peakDropBassThresh);
                    bar.RawType = (!peakReturnsLater && bar.Start > durationSeconds * 0.65)
                        ? TrackSectionType.Outro
                        : TrackSectionType.Breakdown;
                }
                else if (!bar.HasVocals && bar.Bass >= peakDropBassThresh && bar.Energy >= p70Energy)
                {
                    bar.RawType = TrackSectionType.Drop;
                }
                else if (bar.Bass >= peakDropBassThresh && (lyrics == null || lyrics.Count == 0))
                {
                    bar.RawType = TrackSectionType.Drop;
                }
                else
                {
                    // Check for beat-switch downshift in the final third (e.g. peak bass was 0.14 in body, now 0.06 for the rest of track)
                    bool peakExistedBefore = bars.Take(i).Count(prev => prev.Bass >= peakDropBassThresh) >= 6;
                    bool peakNeverReturns = !bars.Skip(i).Any(later => later.Bass >= peakDropBassThresh * 0.85f);
                    if (peakExistedBefore && peakNeverReturns && bar.Bass < p75Bass * 0.55f && bar.Start > durationSeconds * 0.62)
                    {
                        bar.RawType = TrackSectionType.Outro;
                    }
                    else
                    {
                        bar.RawType = TrackSectionType.Verse;
                    }
                }
            }

            // 4. Smooth isolated 1-bar glitches (musical sections are at least 2 bars unless at track edges)
            for (int i = 1; i < bars.Count - 1; i++)
            {
                if (bars[i].RawType != bars[i - 1].RawType &&
                    bars[i].RawType != bars[i + 1].RawType &&
                    bars[i - 1].RawType == bars[i + 1].RawType)
                {
                    bars[i].RawType = bars[i - 1].RawType;
                }
            }

            // 5. Merge consecutive bars of the same type into TrackSections and number them (Chorus 1, Verse 1, ...)
            var counters = new Dictionary<TrackSectionType, int>();
            int idx = 0;
            while (idx < bars.Count)
            {
                var type = bars[idx].RawType;
                int endIdx = idx;
                while (endIdx + 1 < bars.Count && bars[endIdx + 1].RawType == type)
                    endIdx++;

                var slice = bars.GetRange(idx, endIdx - idx + 1);
                double secStart = slice.First().Start;
                double secEnd = slice.Last().End;

                // Snap section start/end to exact lyric hook start if within 1.5s for surgical precision
                if (type == TrackSectionType.Chorus && lyrics != null && lyrics.Count > 0)
                {
                    var firstHookLine = lyrics.FirstOrDefault(l => l.IsHook && Math.Abs(l.Start - secStart) <= barLen * 0.8);
                    if (firstHookLine != null && sections.Count > 0)
                    {
                        secStart = firstHookLine.Start;
                        sections.Last().End = secStart;
                    }
                }

                string label;
                if (type == TrackSectionType.Intro || type == TrackSectionType.Outro)
                {
                    label = type.ToString();
                }
                else
                {
                    counters.TryGetValue(type, out int c);
                    c++;
                    counters[type] = c;
                    label = $"{type} {c}";
                }

                sections.Add(new TrackSection
                {
                    Type = type,
                    Label = label,
                    Start = Math.Round(secStart, 2),
                    End = Math.Round(secEnd, 2),
                    AvgEnergy = slice.Average(b => b.Energy),
                    AvgBass = slice.Average(b => b.Bass),
                    HasVocals = slice.Any(b => b.HasVocals)
                });

                idx = endIdx + 1;
            }

            // 6. Build intelligent DJ Entry & Exit candidates from the song structure!
            entries = BuildEntryCandidates(sections, lyrics, barLen, durationSeconds);
            exits = BuildExitCandidates(sections, lyrics, barLen, durationSeconds);

            return (sections, entries, exits);
        }

        private static List<MixCandidatePoint> BuildEntryCandidates(
            List<TrackSection> sections,
            List<LyricLine> lyrics,
            double barLen,
            double durationSeconds)
        {
            var candidates = new List<MixCandidatePoint>();

            // Find the primary drop / first Chorus or first high-energy Verse
            var firstMain = sections.FirstOrDefault(s =>
                s.Type == TrackSectionType.Chorus ||
                s.Type == TrackSectionType.Drop ||
                s.Type == TrackSectionType.Verse);

            if (firstMain != null)
            {
                // Candidate 1: The exact moment the first Chorus/Drop hits (anchor for drop-aligned mixes!)
                candidates.Add(new MixCandidatePoint
                {
                    Time = Math.Round(firstMain.Start, 2),
                    Reason = $"Drop into {firstMain.Label}",
                    Score = 1.0f
                });

                // Candidate 2: 4 bars before first Chorus/Drop (ideal intro blend lead-in)
                double leadIn4Bars = firstMain.Start - barLen * 4.0;
                if (leadIn4Bars >= 0.5)
                {
                    candidates.Add(new MixCandidatePoint
                    {
                        Time = Math.Round(leadIn4Bars, 2),
                        Reason = $"4-bar intro lead-in to {firstMain.Label}",
                        Score = 0.95f
                    });
                }

                // Candidate 3: 2 bars before first Chorus/Drop (tight hip-hop/rap blend lead-in)
                double leadIn2Bars = firstMain.Start - barLen * 2.0;
                if (leadIn2Bars >= 0.5)
                {
                    candidates.Add(new MixCandidatePoint
                    {
                        Time = Math.Round(leadIn2Bars, 2),
                        Reason = $"2-bar intro pickup to {firstMain.Label}",
                        Score = 0.90f
                    });
                }
            }

            if (candidates.Count == 0)
            {
                candidates.Add(new MixCandidatePoint { Time = 0.0, Reason = "Track start", Score = 0.5f });
            }

            return candidates.OrderByDescending(c => c.Score).ToList();
        }

        private static List<MixCandidatePoint> BuildExitCandidates(
            List<TrackSection> sections,
            List<LyricLine> lyrics,
            double barLen,
            double durationSeconds)
        {
            var candidates = new List<MixCandidatePoint>();

            // A DJ wants to play enough of the song to feel satisfying (typically >= 45% or >= 75s),
            // and exit cleanly AT THE END OF A CHORUS / DROP — BEFORE the track dies out into an Outro!
            double minPlayTime = Math.Min(durationSeconds * 0.42, 70.0);

            for (int i = 0; i < sections.Count; i++)
            {
                var sec = sections[i];
                if (sec.End < minPlayTime) continue;
                if (sec.Type == TrackSectionType.Intro || sec.Type == TrackSectionType.Outro) continue;

                double exitTime = SnapExitToLyricBoundary(sec.End, lyrics, barLen);
                bool nextIsOutro = i + 1 < sections.Count && sections[i + 1].Type == TrackSectionType.Outro;
                bool nextIsBreakdown = i + 1 < sections.Count && sections[i + 1].Type == TrackSectionType.Breakdown;
                bool isChorusOrDrop = sec.Type == TrackSectionType.Chorus || sec.Type == TrackSectionType.Drop;

                float score = 0.5f;

                if (isChorusOrDrop && nextIsOutro)
                {
                    // GOLD STANDARD DJ EXIT: End of the final high-energy Chorus/Drop right before the Outro/Beat-switch!
                    score = 1.00f;
                }
                else if (isChorusOrDrop && nextIsBreakdown)
                {
                    // End of Chorus/Drop right into a Breakdown!
                    score = 0.94f;
                }
                else if (isChorusOrDrop && sec.End >= durationSeconds * 0.55)
                {
                    // End of 2nd or 3rd Chorus inside the second half of the track
                    score = 0.90f;
                }
                else if (sec.Type == TrackSectionType.Verse && nextIsOutro)
                {
                    // End of last active Verse before Outro (only if no Chorus was right before Outro)
                    score = 0.78f;
                }
                else if (sec.Type == TrackSectionType.Breakdown && sec.Start >= durationSeconds * 0.50)
                {
                    // Mixing out at the start of a late breakdown
                    exitTime = SnapExitToLyricBoundary(sec.Start, lyrics, barLen);
                    score = 0.85f;
                }
                else
                {
                    continue;
                }

                // Slight bonus for landing in the sweet spot (55%..85% of track duration) rather than 96% dead end
                double posFrac = exitTime / durationSeconds;
                if (posFrac >= 0.55 && posFrac <= 0.85)
                    score += 0.05f;
                else if (posFrac > 0.92)
                    score -= 0.15f;

                candidates.Add(new MixCandidatePoint
                {
                    Time = Math.Round(Math.Clamp(exitTime, minPlayTime, Math.Max(minPlayTime, durationSeconds - 4.0)), 2),
                    Reason = nextIsOutro
                        ? $"End of {sec.Label} (before Outro)"
                        : $"End of {sec.Label}",
                    Score = score
                });
            }

            // Deduplicate candidates within 3 seconds of each other (keep highest score)
            var deduped = new List<MixCandidatePoint>();
            foreach (var c in candidates.OrderByDescending(x => x.Score))
            {
                if (!deduped.Any(d => Math.Abs(d.Time - c.Time) < 3.0))
                    deduped.Add(c);
            }

            if (deduped.Count == 0)
            {
                // Fallback: before Outro section if one exists, else 80% of track
                var outro = sections.LastOrDefault(s => s.Type == TrackSectionType.Outro);
                double fallbackTime = outro != null && outro.Start >= minPlayTime
                    ? outro.Start
                    : Math.Max(0, durationSeconds * 0.82);

                deduped.Add(new MixCandidatePoint
                {
                    Time = Math.Round(fallbackTime, 2),
                    Reason = outro != null ? "Before Outro" : "Fallback structural exit",
                    Score = 0.4f
                });
            }

            return deduped.OrderByDescending(c => c.Score).ToList();
        }

        /// <summary>
        /// Ensures an exit point doesn't cut a vocal sentence in half!
        /// If a lyric line is actively being sung across rawTime, snap to the end of that line (if close) or start of next pause.
        /// </summary>
        private static double SnapExitToLyricBoundary(double rawTime, List<LyricLine> lyrics, double barLen)
        {
            if (lyrics == null || lyrics.Count == 0)
                return rawTime;

            var activeLine = lyrics.FirstOrDefault(l => l.Start < rawTime - 0.25 && l.End > rawTime + 0.25);
            if (activeLine != null)
            {
                // Prefer finishing the line if it ends within 1 bar!
                if (activeLine.End - rawTime <= barLen)
                    return activeLine.End;
                if (rawTime - activeLine.Start <= barLen * 0.5)
                    return activeLine.Start;
            }

            return rawTime;
        }

        private static float Percentile(List<float> sorted, float p)
        {
            if (sorted == null || sorted.Count == 0) return 0f;
            int idx = Math.Clamp((int)Math.Round(p * (sorted.Count - 1)), 0, sorted.Count - 1);
            return sorted[idx];
        }
    }
}
