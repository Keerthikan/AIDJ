using System;
using System.Linq;
using System.Text;
using AIDJ.Core.Services;

namespace AIDJ
{
    public static class ConsoleVisualizer
    {
        public static void HandleInput(DjEngine engine, double posSeconds)
        {
            if (engine == null || Console.IsInputRedirected) return;

            if (!Console.KeyAvailable) return;

            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.J)
            {
                // Jump to 10 seconds before the planned structural Mix Start on the current track
                engine.JumpToPreMixOut(10.0);
            }
            else if (key.Key == ConsoleKey.C)
            {
                // CDJ CUE Button: tap NextTrack's signature hook/cue point live in tempo over CurrentTrack!
                engine.TriggerLiveCueStab();
            }
            else if (key.Key == ConsoleKey.L)
            {
                // Hvis L trykkes lige efter en overgang (f.eks. inden for 40s inde i den nye sang, eller på sidste sang hvor NextTrack er null),
                // logger vi overgangen der LIGE skete (LastOutgoing -> LastIncoming), ellers den kommende (Current -> Next)!
                if (engine.LastOutgoingTrack != null && (engine.NextTrack == null || posSeconds < 45.0))
                {
                    TransitionLogger.Log(engine.LastOutgoingTrack, engine.LastIncomingTrack, posSeconds);
                }
                else
                {
                    TransitionLogger.Log(engine.CurrentTrack, engine.NextTrack, posSeconds);
                }
            }
        }

        public static void Render(TrackData current, TrackData next, double pos, float[] bands, TransitionSpec planned = null)
        {
            double fadeDurationSec = planned?.DurationSeconds ?? (next != null ? TrackAnalysisService.CalculateIntuitiveFade(current, next) / 1000.0 : 0);
            double mixStartA = planned?.StartOffsetA ?? current.MixOutPoint;
            double exitAnchorA = planned?.ExitAnchorA ?? current.MixOutPoint;
            string exitReason = planned?.ExitReasonA ?? "MixOut";
            string entryReason = planned?.EntryReasonB ?? "N/A";
            float compatibility = next != null ? TrackAnalysisService.CalculateCompatibility(current, next) : 0;
            bool isHarmonic = next != null && TrackAnalysisService.IsHarmonicNeighbor(current.Key, next.Key);

            // Draw VU meters (3-band view)
            string bassBar = new string('█', Math.Min(25, (int)(bands[0] * 350))).PadRight(25);
            string midBar  = new string('█', Math.Min(25, (int)(bands[1] * 700))).PadRight(25);
            string highBar = new string('█', Math.Min(25, (int)(bands[2] * 1000))).PadRight(25);

            // Current section & timeline
            var activeSection = current.Sections?.FirstOrDefault(s => pos >= s.Start && pos < s.End);
            string sectionLabel = activeSection != null
                ? $"{activeSection.Label} ({activeSection.Start:F0}s-{activeSection.End:F0}s)"
                : "Analyzing...";

            string timeline = BuildStructureTimeline(current, pos, exitAnchorA);

            // Current & upcoming lyric lines
            var activeLyric = current.Lyrics?.FirstOrDefault(l => pos >= l.Start - 0.15 && pos <= l.End + 0.35);
            var nextLyric = current.Lyrics?.FirstOrDefault(l => l.Start > pos + 0.2);

            string lyricNowText = activeLyric != null
                ? $"{(activeLyric.IsHook ? "[HOOK] " : "")}\"{Truncate(activeLyric.Text, 50)}\""
                : "(instrumental / no vocal)";
            string lyricNextText = nextLyric != null
                ? $"@{nextLyric.Start:F1}s: \"{Truncate(nextLyric.Text, 46)}\""
                : "-";

            const string RST = "\x1b[0m";
            const string CLR = "\x1b[K";
            const string YEL = "\x1b[33m";
            const string MAG = "\x1b[35m";
            const string RED = "\x1b[31m";
            const string GRN = "\x1b[32m";
            const string CYN = "\x1b[36m";

            var sb = new StringBuilder(1024);
            if (!Console.IsOutputRedirected)
            {
                Console.CursorVisible = false;
                sb.Append("\x1b[H"); // Top-left (row 1, col 1) so it never scrolls
            }

            sb.AppendLine($"==================== AI DJ STRUCTURE & LYRIC MONITOR ===================={CLR}");
            sb.AppendLine($">> NOW:  {Truncate(current.Title, 34).PadRight(34)} [{current.Key ?? "???"}] {current.Bpm:F1} BPM{CLR}");
            sb.AppendLine($">> NEXT: {Truncate(next?.Title ?? "None", 34).PadRight(34)} [{next?.Key ?? "???"}] {(next?.Bpm ?? 0):F1} BPM{CLR}");
            sb.AppendLine($"-------------------------------------------------------------------------{CLR}");

            sb.AppendLine($"{YEL}SECTION:   {sectionLabel.PadRight(58)}{RST}{CLR}");
            sb.AppendLine($"STRUCTURE: {timeline}{CLR}");

            sb.AppendLine($"{MAG}LYRIC NOW: {lyricNowText.PadRight(60)}{RST}{CLR}");
            sb.AppendLine($"UPCOMING:  {lyricNextText.PadRight(60)}{CLR}");
            sb.AppendLine($"-------------------------------------------------------------------------{CLR}");

            sb.AppendLine($"{RED}BASS: [{bassBar}] {(bands[0] * 100):F0}%{RST}{CLR}");
            sb.AppendLine($"{GRN}MIDS: [{midBar}] {(bands[1] * 100):F0}%{RST}{CLR}");
            sb.AppendLine($"{CYN}HIGH: [{highBar}] {(bands[2] * 100):F0}%{RST}{CLR}");

            sb.AppendLine($"-------------------------------------------------------------------------{CLR}");
            sb.AppendLine($"PROGRESS:  {pos:F1}s / MixStart: {mixStartA:F1}s -> Exit: {exitAnchorA:F1}s ({Truncate(exitReason, 28)}){CLR}");
            sb.AppendLine($"NEXT PLAN: {Truncate(entryReason, 42)} | Fade: {fadeDurationSec:F1}s{CLR}");

            if (next == null)
            {
                sb.AppendLine($"MIX CONFIDENCE: N/A{CLR}");
            }
            else
            {
                string confColor = compatibility > 0.8 ? GRN : YEL;
                sb.AppendLine($"MIX CONFIDENCE: {confColor}{(compatibility * 100):F0}% ({(isHarmonic ? "Harmonic Match" : "Phrase/Drop Aligned")}){RST}{CLR}");
            }
            sb.AppendLine($"CONTROLS:  [J] Jump to Mix  |  [C] CDJ CUE Stab  |  [L] Log Transition{CLR}");
            sb.Append($"========================================================================={CLR}\x1b[J");

            Console.Write(sb.ToString());
        }

        private static string BuildStructureTimeline(TrackData track, double pos, double exitAnchor)
        {
            if (track?.Sections == null || track.Sections.Count == 0)
                return "[No sections]";

            var sb = new StringBuilder();
            foreach (var s in track.Sections)
            {
                bool isCurrent = pos >= s.Start && pos < s.End;
                bool hasExit = exitAnchor >= s.Start + 0.1 && exitAnchor <= s.End + 0.5;
                string shortName = ShortSectionTag(s);
                if (hasExit) shortName += "*";

                if (isCurrent)
                    sb.Append($"[>{shortName}<] ");
                else
                    sb.Append($"[{shortName}] ");
            }
            return Truncate(sb.ToString().Trim(), 62);
        }

        private static string ShortSectionTag(TrackSection s)
        {
            return s.Type switch
            {
                TrackSectionType.Intro => "INTRO",
                TrackSectionType.Chorus => s.Label.Replace("Chorus ", "CHOR"),
                TrackSectionType.Drop => s.Label.Replace("Drop ", "DROP"),
                TrackSectionType.Verse => s.Label.Replace("Verse ", "VERS"),
                TrackSectionType.Breakdown => "BRK",
                TrackSectionType.Bridge => "BRDG",
                TrackSectionType.Outro => "OUTRO",
                _ => s.Label
            };
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= max ? s : s.Substring(0, max - 1) + "…";
        }
    }
}
