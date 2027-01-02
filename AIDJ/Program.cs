using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ManagedBass;
using AIDJ.Core.Services;

namespace AIDJ
{
    class Program
    {
        static TransitionService transitionService = new TransitionService();
        static ITransitionPlanner transitionPlanner = new HeuristicTransitionPlanner();

        static async Task Main(string[] args)
        {
            bool simulate = args != null && args.Any(a => a.Equals("--simulate", StringComparison.OrdinalIgnoreCase));
            bool renderTransitions = args != null && args.Any(a => a.Equals("--render-transitions", StringComparison.OrdinalIgnoreCase));
            bool syncLyrics = args != null && args.Any(a => a.Equals("--sync-lyrics", StringComparison.OrdinalIgnoreCase));
            bool wordplayDemo = args != null && args.Any(a => a.Equals("--wordplay-demo", StringComparison.OrdinalIgnoreCase));
            bool mashupDemo = args != null && args.Any(a => a.Equals("--mashup-demo", StringComparison.OrdinalIgnoreCase));
            bool dropSwapDemo = args != null && args.Any(a => a.Equals("--dropswap-demo", StringComparison.OrdinalIgnoreCase));
            bool fxDemo = args != null && args.Any(a => a.Equals("--fx-demo", StringComparison.OrdinalIgnoreCase));
            bool bridgeDemo = args != null && args.Any(a => a.Equals("--bridge-demo", StringComparison.OrdinalIgnoreCase));
            bool useAiPlanner = args != null && args.Any(a => a.Equals("--ai-planner", StringComparison.OrdinalIgnoreCase));
            bool headless = simulate || renderTransitions || syncLyrics || wordplayDemo || mashupDemo || dropSwapDemo || fxDemo || bridgeDemo;
            var pathArgs = args?.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray() ?? Array.Empty<string>();

            if (!headless && !Console.IsOutputRedirected)
            {
                Console.Clear();
            }
            Console.WriteLine(syncLyrics
                ? "--- AI DJ LYRICS STEM-SYNC PREPROCESS (ONNX + Whisper) ---"
                : renderTransitions
                    ? "--- AI DJ OFFLINE TRANSITION RENDERER (WAV Export) ---"
                    : simulate
                        ? "--- AI DJ SIMULATION (Dry-Run Transition Audit) ---"
                        : "--- AI DJ CONSOLE (Spectral Sync Mode) ---");

            // Cross-platform native BASS / BASS_FX library resolver (Linux, macOS, Windows)
            NativeBassResolver.Register();

            int bassDevice = headless ? 0 : -1; // 0 = No Sound device for headless simulation/rendering
            if (!Bass.Init(bassDevice, 44100, DeviceInitFlags.Default))
            {
                Console.WriteLine($"Bass Init Failed: {Bass.LastError}");
                return;
            }

            NativeBassResolver.LoadOptionalPlugins();

            try
            {
                var analysisService = new TrackAnalysisService();
                string libraryPath = ResolveLibraryPath(pathArgs);

                if (syncLyrics)
                {
                    Console.WriteLine($"Syncing unverified lyrics in: {libraryPath}");
                    analysisService.SyncUnverifiedLyricsInLibrary(libraryPath);
                    return;
                }

                var libraryService = new MusicLibraryService(analysisService);

                Console.WriteLine($"Loading library from: {libraryPath}");
                var library = libraryService.LoadLibrary(libraryPath);

                if (library.Count == 0)
                {
                    Console.WriteLine("No tracks found.");
                    return;
                }

                // Evaluate Library Health upfront (filters orphan tracks & warns if pool isn't ready for smooth playback)
                var health = LibraryHealthService.Evaluate(library);
                if (!headless)
                {
                    LibraryHealthService.PrintSummary(health);
                    if (!health.IsReadyForPlayback)
                    {
                        Console.WriteLine("\nLibrary health is too low for a smooth DJ set. Add compatible bridge tracks and try again.");
                        return;
                    }
                    library = health.PlayableTracks;
                }

                if (headless)
                {
                    if (dropSwapDemo)
                    {
                        string dDir = Path.Combine(Path.GetDirectoryName(libraryPath) ?? Directory.GetCurrentDirectory(), "RenderedTransitions");
                        RunDropSwapDemo(library, dDir);
                        return;
                    }
                    if (fxDemo)
                    {
                        string fxDir = Path.Combine(Path.GetDirectoryName(libraryPath) ?? Directory.GetCurrentDirectory(), "RenderedTransitions");
                        RunDjFxDemo(library, fxDir);
                        return;
                    }
                    if (bridgeDemo)
                    {
                        string brDir = Path.Combine(Path.GetDirectoryName(libraryPath) ?? Directory.GetCurrentDirectory(), "RenderedTransitions");
                        RunSampleBridgeDemo(library, brDir);
                        return;
                    }
                    if (mashupDemo)
                    {
                        string mDir = Path.Combine(Path.GetDirectoryName(libraryPath) ?? Directory.GetCurrentDirectory(), "RenderedTransitions");
                        RunMashupDemo(library, mDir);
                        return;
                    }
                    if (wordplayDemo)
                    {
                        string wpDir = Path.Combine(Path.GetDirectoryName(libraryPath) ?? Directory.GetCurrentDirectory(), "RenderedTransitions");
                        RunWordplayDemo(library, wpDir);
                        return;
                    }
                    string renderDir = renderTransitions
                        ? Path.Combine(Path.GetDirectoryName(libraryPath) ?? Directory.GetCurrentDirectory(), "RenderedTransitions")
                        : null;
                    HashSet<int> onlySteps = ParseOnlySteps(args);
                    RunSimulation(library, renderDir, onlySteps, useAiPlanner);
                    return;
                }

                // Create the DJ engine to control playback and track state
                var engine = new DjEngine(library, transitionService, transitionPlanner);

                if (!engine.InitializeFirstTrack())
                {
                    Console.WriteLine("Failed to start first track.");
                    return;
                }

                while (engine.CurrentTrack != null)
                {
                    var currentTrack = engine.CurrentTrack;

                    // Find the next track using multi-factor smart selection
                    engine.SelectNextTrack();
                    var nextTrack = engine.NextTrack;

                    // Background studio pre-render: while Track A plays, pre-render the exact stem/loop/mashup transition WAV
                    // so live playback gets 100% of the offline studio engine quality with zero real-time CPU dropouts!
                    Task<string> preRenderTask = null;
                    if (nextTrack != null && engine.PlannedTransition != null)
                    {
                        var planSnap = engine.PlannedTransition;
                        string liveTmpPath = Path.Combine(Path.GetTempPath(), $"aidj_live_trans_{Guid.NewGuid():N}.wav");
                        preRenderTask = Task.Run(() =>
                            TransitionRenderer.RenderToWav(currentTrack, nextTrack, planSnap, liveTmpPath, leadInSec: 0.0, leadOutSec: 0.0)
                                ? liveTmpPath
                                : null);
                    }

                    bool transitioned = false;

                    // Monitoring loop
                    while (Bass.ChannelIsActive(engine.CurrentHandle) == PlaybackState.Playing)
                    {
                        double pos = Bass.ChannelBytes2Seconds(engine.CurrentHandle, Bass.ChannelGetPosition(engine.CurrentHandle));

                        // Handle console input (e.g. jump 10 seconds before mix-out or log with 'L')
                        ConsoleVisualizer.HandleInput(engine, pos);

                        // Find the corresponding time slice in the spectral map (last element in snapshot is time)
                        var currentSnapshot = currentTrack.SpectralMap?
                            .FirstOrDefault(s => s[s.Length - 1] >= (float)pos);

                        if (currentSnapshot != null)
                        {
                            ConsoleVisualizer.Render(currentTrack, nextTrack, pos, currentSnapshot, engine.PlannedTransition);
                        }

                        // Transition logic: start præcis på det planlagte StartOffsetA (før MixOutPoint), ikke først ved MixOutPoint!
                        double triggerTime = engine.PlannedTransition?.StartOffsetA ?? currentTrack.MixOutPoint;
                        if (pos >= triggerTime && !transitioned && nextTrack != null)
                        {
                            transitioned = true;

                            // Prepare transition (create stream for the next track and execute the plan)
                            var spec = engine.PrepareTransition();
                            if (spec != null)
                            {
                                string readyWav = (preRenderTask != null && preRenderTask.IsCompletedSuccessfully) ? preRenderTask.Result : null;
                                if (!string.IsNullOrEmpty(readyWav) && File.Exists(readyWav))
                                {
                                    await transitionService.PlayPreRenderedTransition(engine.CurrentHandle, engine.NextHandle, spec, readyWav);
                                    try { File.Delete(readyWav); } catch { }
                                }
                                else
                                {
                                    await transitionService.PlayPlannedTransition(engine.CurrentHandle, engine.NextHandle, spec);
                                }
                            }

                            break;
                        }

                        await Task.Delay(50); // CPU-venlig opdateringshastighed
                    }

                    // Shift track focus via the engine
                    engine.AdvanceAfterTransition();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"\nCritical Error: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
            finally
            {
                Bass.Free();
            }
        }

        private static void RunSampleBridgeDemo(List<TrackData> library, string renderOutputDir)
        {
            Console.WriteLine("\n================ SAMPLE-BRIDGE DEMO (Pop Vocal Sample -> Techno/House Drum Bridge) ================");
            Directory.CreateDirectory(renderOutputDir);

            var popTrack = library.FirstOrDefault(t => t.Title.Contains("Titanium", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(t.Path).Contains("Titanium", StringComparison.OrdinalIgnoreCase));
            var houseTrack = library.FirstOrDefault(t => t.Title.Contains("Rhyme Dust", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(t.Path).Contains("Rhyme Dust", StringComparison.OrdinalIgnoreCase));
            if (popTrack == null || houseTrack == null)
            {
                Console.WriteLine("Could not find Titanium and Rhyme Dust in MusicLibrary.");
                return;
            }

            var spec = HeuristicTransitionPlanner.PlanSampleBridge(popTrack, houseTrack);
            Console.WriteLine($"  Track A (Pop Vocal Sample): {popTrack.Title} ({popTrack.Bpm:F0} BPM) @ StartA={spec.StartOffsetA:F2}s -> ExitA={spec.ExitAnchorA:F2}s");
            Console.WriteLine($"  Track B (House Drum Bridge): {houseTrack.Title} ({houseTrack.Bpm:F0} BPM) @ StartB={spec.StartOffsetB:F2}s | Dur={spec.DurationSeconds:F2}s");
            string wavPath = Path.Combine(renderOutputDir, "bridge_01_Titanium_to_Rhyme_Dust.wav");
            bool ok = TransitionRenderer.RenderToWav(popTrack, houseTrack, spec, wavPath, leadInSec: 4.0, leadOutSec: 6.0);
            Console.WriteLine(ok ? $"  🎵 Rendered WAV: {wavPath}" : $"  ❌ Failed: {wavPath}");
        }

        private static void RunDjFxDemo(List<TrackData> library, string renderOutputDir)
        {
            Console.WriteLine("\n================ SCENARIO-DRIVEN DJ FX DEMO (Beat-Roll / Baby Scratch / Vinyl Brake) ================");
            Directory.CreateDirectory(renderOutputDir);

            void RenderFx(TrackData a, TrackData b, string mode, string fileName)
            {
                if (a == null || b == null) return;
                var spec = HeuristicTransitionPlanner.PlanDjFxTransition(a, b, forcedMode: mode);
                Console.WriteLine($"\n--- FX [{spec.Style}]: {a.Title} ({a.Bpm:F0} BPM) --> {b.Title} ({b.Bpm:F0} BPM) ---");
                Console.WriteLine($"  StartA={spec.StartOffsetA:F2}s -> ExitA={spec.ExitAnchorA:F2}s | StartB={spec.StartOffsetB:F2}s | Dur={spec.DurationSeconds:F2}s");
                string wavPath = Path.Combine(renderOutputDir, fileName);
                bool ok = TransitionRenderer.RenderToWav(a, b, spec, wavPath, leadInSec: 4.0, leadOutSec: 6.0);
                Console.WriteLine(ok ? $"  🎵 Rendered WAV: {wavPath}" : $"  ❌ Failed: {wavPath}");
            }

            // 1) Club/House Beat-Roll (Loop-Halving) -> Drop: pick two high-energy >=120 BPM harmonic tracks
            var houseA = library.FirstOrDefault(t => t.Bpm >= 124 && t.Bpm <= 132 && t.Title.Contains("S&M", StringComparison.OrdinalIgnoreCase))
                         ?? library.FirstOrDefault(t => t.Bpm >= 120);
            var houseB = library.FirstOrDefault(t => t != houseA && t.Bpm >= 124 && t.Bpm <= 132 && TrackAnalysisService.IsHarmonicNeighbor(houseA?.Key, t.Key))
                         ?? library.FirstOrDefault(t => t != houseA && t.Bpm >= 120);
            RenderFx(houseA, houseB, "BeatRollDrop", "fx_01_BeatRoll_LoopHalving.wav");

            // 2) Hip-Hop Baby Scratch -> Drop: pick two <112 BPM tracks
            var hipA = library.FirstOrDefault(t => t.Bpm >= 85 && t.Bpm <= 105 && t.Title.Contains("Vossi", StringComparison.OrdinalIgnoreCase))
                       ?? library.FirstOrDefault(t => t.Bpm >= 80 && t.Bpm <= 108);
            var hipB = library.FirstOrDefault(t => t != hipA && t.Bpm >= 85 && t.Bpm <= 105 && t.Title.Contains("In Da Club", StringComparison.OrdinalIgnoreCase))
                       ?? library.FirstOrDefault(t => t != hipA && t.Bpm >= 80 && t.Bpm <= 108);
            RenderFx(hipA, hipB, "BabyScratchDrop", "fx_02_BabyScratch_Drop.wav");

            // 3) Large BPM-Jump Vinyl Brake -> Drop: pick a >20 BPM jump pair (e.g. Hip-Hop -> House)
            var slowA = hipB ?? library.OrderBy(t => t.Bpm).FirstOrDefault();
            var fastB = library.FirstOrDefault(t => t != slowA && TrackAnalysisService.CalculateEffectiveBpmDiff(slowA.Bpm, t.Bpm) >= 20f);
            RenderFx(slowA, fastB, "VinylBrakeDrop", "fx_03_VinylBrake_BpmJump.wav");
        }

        private static void RunDropSwapDemo(List<TrackData> library, string renderOutputDir)
        {
            Console.WriteLine("\n================ DROP-SWAP DEMO (Build-Up A -> Drop B) ================");
            var memories = library.FirstOrDefault(t => t.Title.Contains("Memor", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(t.Path).Contains("Memor", StringComparison.OrdinalIgnoreCase));
            var itsThatTime = library.FirstOrDefault(t => t.Title.Contains("That Time", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(t.Path).Contains("That_Time", StringComparison.OrdinalIgnoreCase));

            if (memories == null || itsThatTime == null)
            {
                Console.WriteLine("Could not find 'Memories' and 'It's That Time' in MusicLibrary.");
                return;
            }

            Directory.CreateDirectory(renderOutputDir);
            var spec = HeuristicTransitionPlanner.PlanDropSwap(memories, itsThatTime);
            Console.WriteLine($"  Track A (Build-Up): {memories.Title} (BPM={memories.Bpm:F1}) @ StartA={spec.StartOffsetA:F2}s -> ExitA={spec.ExitAnchorA:F2}s");
            Console.WriteLine($"  Track B (Drop 1):   {itsThatTime.Title} (BPM={itsThatTime.Bpm:F1}) @ StartB={spec.StartOffsetB:F2}s ({spec.EntryReasonB})");
            Console.WriteLine($"  Duration: {spec.DurationSeconds:F2}s");

            string wavPath = Path.Combine(renderOutputDir, "dropswap_01_Memories_to_Its_That_Time.wav");
            bool ok = TransitionRenderer.RenderToWav(memories, itsThatTime, spec, wavPath, leadInSec: 4.0, leadOutSec: 8.0);
            Console.WriteLine(ok ? $"  🎵 Rendered WAV: {wavPath}" : $"  ❌ Failed: {wavPath}");
        }

        private static void RunMashupDemo(List<TrackData> library, string renderOutputDir)
        {
            Console.WriteLine("\n================ AUTO-DISCOVERED KEY-MATCHED MASHUP DEMO ================");
            Directory.CreateDirectory(renderOutputDir);

            var topPairs = TrackSelector.FindTopMashupPairs(library, maxResults: 3);
            if (topPairs.Count == 0)
            {
                Console.WriteLine("No compatible mashup pairs found in MusicLibrary (need <= 6 BPM diff + vocal hook).");
                return;
            }

            int idx = 1;
            foreach (var pair in topPairs)
            {
                var trackA = pair.VocalTrackA;
                var trackB = pair.InstrumentalTrackB;
                var spec = HeuristicTransitionPlanner.PlanMashupBlend(trackA, trackB);
                Console.WriteLine($"\n--- Auto-Mashup #{idx} (Score={pair.Score:F2} | {pair.Reason}) ---");
                Console.WriteLine($"  Track A (Vocal):        {trackA.Title} (BPM={trackA.Bpm:F1}, Key={trackA.Key}) @ StartA={spec.StartOffsetA:F2}s | PitchA={spec.VocalPitchShiftSemitonesA:+0;-0;0}st");
                Console.WriteLine($"  Track B (Instrumental): {trackB.Title} (BPM={trackB.Bpm:F1}, Key={trackB.Key}) @ StartB={spec.StartOffsetB:F2}s | PitchB={spec.PitchShiftSemitonesB:+0;-0;0}st");
                Console.WriteLine($"  Plan: Dur={spec.DurationSeconds:F2}s | {spec.EntryReasonB}");
                if (spec.VocalDuckStartSeconds >= 0 && spec.VocalDuckEndSeconds > spec.VocalDuckStartSeconds)
                    Console.WriteLine($"  Breakdown Duck: Vocal A pulls out [{spec.VocalDuckStartSeconds:F1}s..{spec.VocalDuckEndSeconds:F1}s] -> returns on Drop!");

                string safeA = SanitizeFileName(trackA.Title);
                string safeB = SanitizeFileName(trackB.Title);
                string wavPath = Path.Combine(renderOutputDir, $"auto_mashup_{idx:D2}_{safeA}_x_{safeB}.wav");
                bool ok = TransitionRenderer.RenderToWav(trackA, trackB, spec, wavPath, leadInSec: 4.0, leadOutSec: 6.0);
                Console.WriteLine(ok ? $"  🎵 Rendered WAV: {wavPath}" : $"  ❌ Failed: {wavPath}");
                idx++;
            }
        }

        private static void RunWordplayDemo(List<TrackData> library, string renderOutputDir)
        {
            Console.WriteLine("\n================ WORDPLAY & CALL-AND-RESPONSE DJ DEMO ================");
            var bridges = WordplayMatcher.FindTopLibraryBridges(library, maxResults: 3);
            if (bridges.Count == 0)
            {
                Console.WriteLine("No strong wordplay bridges found in library.");
                return;
            }

            Directory.CreateDirectory(renderOutputDir);
            int idx = 1;
            foreach (var bridge in bridges)
            {
                var spec = HeuristicTransitionPlanner.PlanWordplayInterplay(bridge);
                Console.WriteLine($"\n--- Wordplay #{idx}: {bridge.TrackA.Title}  -->  {bridge.TrackB.Title} ---");
                Console.WriteLine($"  Bridge Phrase: \"{bridge.SharedPhrase}\" (Score={bridge.Score:F2})");
                Console.WriteLine($"  BPM: {bridge.TrackA.Bpm:F1} -> {bridge.TrackB.Bpm:F1} | Key: {bridge.TrackA.Key} -> {bridge.TrackB.Key}");
                Console.WriteLine($"  Call   (A @{bridge.LineA.Start:F1}-{bridge.LineA.End:F1}s): \"{bridge.LineA.Text}\"");
                Console.WriteLine($"  Answer (B @{bridge.LineB.Start:F1}-{bridge.LineB.End:F1}s): \"{bridge.LineB.Text}\"");
                Console.WriteLine($"  Plan: StartA={spec.StartOffsetA:F2}s | StartB={spec.StartOffsetB:F2}s | Dur={spec.DurationSeconds:F2}s | MuteA=@{spec.VocalMuteOffsetSeconds:F2}s | UnmuteB=@{spec.VocalUnmuteOffsetBSeconds:F2}s");

                string safeA = SanitizeFileName(bridge.TrackA.Title);
                string safeB = SanitizeFileName(bridge.TrackB.Title);
                string wavPath = Path.Combine(renderOutputDir, $"wordplay_{idx:D2}_{safeA}_to_{safeB}.wav");
                bool ok = TransitionRenderer.RenderToWav(bridge.TrackA, bridge.TrackB, spec, wavPath, leadInSec: 4.0, leadOutSec: 5.0);
                Console.WriteLine(ok ? $"  🎵 Rendered WAV: {wavPath}" : $"  ❌ Failed: {wavPath}");
                idx++;
            }
        }

        private static HashSet<int> ParseOnlySteps(string[] args)
        {
            if (args == null) return null;
            var arg = args.FirstOrDefault(a => a.StartsWith("--only=", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(arg)) return null;
            var set = new HashSet<int>();
            foreach (var part in arg.Substring("--only=".Length).Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(part.Trim(), out int n)) set.Add(n);
            }
            return set.Count > 0 ? set : null;
        }

        private static void RunSimulation(List<TrackData> library, string renderOutputDir = null, HashSet<int> onlySteps = null, bool useAiPlanner = false)
        {
            var geminiPlanner = useAiPlanner ? new GeminiTransitionPlanner() : null;
            Console.WriteLine($"\n================ LIBRARY ANALYSIS ({library.Count} tracks) ================");
            foreach (var t in library.OrderBy(x => x.Bpm))
            {
                string lyricSrc = t.Lyrics != null && t.Lyrics.Count > 0
                    ? $"{t.Lyrics.Count} lines ({string.Join(",", t.Lyrics.Select(l => l.Source).Distinct())}, {t.Lyrics.Count(l => l.IsHook)} hooks)"
                    : "NONE";

                Console.WriteLine($"\n[TRACK] {t.Title} ({Path.GetFileName(t.Path)})");
                Console.WriteLine($"  BPM: {t.Bpm:F1} | Key: {t.Key ?? "?"} | Energy: {t.Energy:F2} | Dur: {t.Duration.TotalSeconds:F1}s | Lyrics: {lyricSrc}");
                if (t.Sections != null && t.Sections.Count > 0)
                {
                    Console.WriteLine("  Sections: " + string.Join(" | ",
                        t.Sections.Select(s => $"{s.Label} [{s.Start:F1}-{s.End:F1}s{(s.HasVocals ? ",V" : "")}]")));
                }
                if (t.EntryCandidates != null && t.EntryCandidates.Count > 0)
                {
                    Console.WriteLine("  Entries:  " + string.Join(" ; ",
                        t.EntryCandidates.Take(3).Select(c => $"{c.Time:F1}s ({c.Score:F2}: {c.Reason})")));
                }
                if (t.ExitCandidates != null && t.ExitCandidates.Count > 0)
                {
                    Console.WriteLine("  Exits:    " + string.Join(" ; ",
                        t.ExitCandidates.Take(3).Select(c => $"{c.Time:F1}s ({c.Score:F2}: {c.Reason})")));
                }
            }

            if (!string.IsNullOrEmpty(renderOutputDir))
            {
                Directory.CreateDirectory(renderOutputDir);
                if (onlySteps == null)
                {
                    foreach (var oldWav in Directory.GetFiles(renderOutputDir, "*.wav"))
                    {
                        try { File.Delete(oldWav); } catch { }
                    }
                }
            }

            var simHealth = LibraryHealthService.Evaluate(library);
            LibraryHealthService.PrintSummary(simHealth);

            Console.WriteLine("\n================ SIMULATED DJ SET & TRANSITIONS (2-Opt Global Set Order) ================");
            var setOrder = simHealth.PlayableTracks.Count >= 2 ? simHealth.PlayableTracks : TrackSelector.BuildOptimalSetOrder(library);
            int step = 1;
            int totalTransitions = 0;
            int smoothTransitions = 0;
            var gapSuggestions = new List<string>();
            for (int idx = 0; idx < setOrder.Count - 1; idx++)
            {
                var current = setOrder[idx];
                var next = setOrder[idx + 1];

                var tCtx = new TransitionContext
                {
                    Current = current,
                    Next = next,
                    CurrentEnergy = current.Energy,
                    TargetEnergy = next.Energy,
                    Intensity = 0.7f,
                    PreferredDurationSeconds = 8.0
                };
                bool shouldUseGemini = geminiPlanner != null && (onlySteps == null || onlySteps.Contains(step));
                var spec = shouldUseGemini ? geminiPlanner.Plan(tCtx) : transitionPlanner.Plan(tCtx);
                var dbg = HeuristicTransitionPlanner.LastDebug;

                float effBpmDiff = TrackAnalysisService.CalculateEffectiveBpmDiff(current.Bpm, next.Bpm);
                bool harmonic = current.Key != null && next.Key != null &&
                                TrackAnalysisService.IsHarmonicNeighbor(current.Key, next.Key);
                float tempoStart = spec.Points.FirstOrDefault()?.TempoPercentB ?? 0f;
                float tempoEnd = spec.Points.LastOrDefault()?.TempoPercentB ?? 0f;

                var vocalsA = current.Lyrics?
                    .Where(l => l.End > spec.StartOffsetA && l.Start < spec.StartOffsetA + spec.DurationSeconds)
                    .ToList() ?? new List<LyricLine>();
                var vocalsB = next.Lyrics?
                    .Where(l => l.End > spec.StartOffsetB && l.Start < spec.StartOffsetB + spec.DurationSeconds)
                    .ToList() ?? new List<LyricLine>();

                Console.WriteLine($"\n--- Transition #{step}: {current.Title}  -->  {next.Title} ---");
                Console.WriteLine($"  BPM: {current.Bpm:F1} -> {next.Bpm:F1} (effDiff={effBpmDiff:F1}, TempoB: {tempoStart:+0.0;-0.0;0.0}% -> {tempoEnd:+0.0;-0.0;0.0}%)");
                Console.WriteLine($"  Key: {current.Key ?? "?"} -> {next.Key ?? "?"} (HarmonicNeighbor={harmonic}, HarmonicMerge={dbg?.HarmonicMerge}) | Energy: {current.Energy:F2} -> {next.Energy:F2}");
                Console.WriteLine($"  Style: {spec.Style} | Duration: {spec.DurationSeconds:F2}s | VocalStemMuteA: {(spec.UseVocalStemMuteA ? $"@{spec.VocalMuteOffsetSeconds:F2}s" : "Off")} | CUE Taps: {spec.CueTriggersB?.Count ?? 0}");
                if (spec.CueTriggersB != null && spec.CueTriggersB.Count > 0)
                {
                    Console.WriteLine($"  CDJ CUE Tease: srcB={spec.CueTriggersB[0].CueOffsetBSeconds:F1}s ({(spec.CueTriggersB[0].UseVocalStemOnly ? "VocalStem" : "Full")}) @ " +
                                      string.Join(", ", spec.CueTriggersB.Select(c => $"{c.TriggerAtSeconds:F2}s({c.HoldDurationSeconds:F2}s)")));
                }
                Console.WriteLine($"  Track A (Out): StartOffsetA={spec.StartOffsetA:F2}s -> ExitAnchorA={spec.ExitAnchorA:F2}s / {current.Duration.TotalSeconds:F1}s ({spec.ExitReasonA})");
                Console.WriteLine($"  Track B (In):  StartOffsetB={spec.StartOffsetB:F2}s -> DropAnchorB={spec.DropAnchorB:F2}s / {next.Duration.TotalSeconds:F1}s ({spec.EntryReasonB})");
                Console.WriteLine($"  BeatGrid:      A(beat1={current.FirstBeatSeconds:F3}s, bar1={current.FirstDownbeatSeconds:F3}s) | B(beat1={next.FirstBeatSeconds:F3}s, bar1={next.FirstDownbeatSeconds:F3}s)");
                Console.WriteLine($"  Vocals during overlap: A={vocalsA.Count} lines, B={vocalsB.Count} lines {(vocalsA.Count > 0 && vocalsB.Count > 0 ? "⚠️ POTENTIAL VOCAL CLASH" : "✅ CLEAN")}");

                totalTransitions++;
                bool bpmGap = effBpmDiff > 12.0f;
                bool keyGap = !harmonic;
                if (!bpmGap && !keyGap)
                    smoothTransitions++;
                if (bpmGap)
                {
                    float targetBpm = (current.Bpm + next.Bpm) * 0.5f;
                    string msg = $"BPM GAP ({current.Bpm:F0} -> {next.Bpm:F0} BPM mellem '{current.Title}' og '{next.Title}'): Tilføj bridge-track på ~{targetBpm:F0} BPM";
                    Console.WriteLine($"  ⚠️ {msg}");
                    gapSuggestions.Add(msg);
                }
                if (keyGap)
                {
                    string msg = $"KEY GAP ({current.Key ?? "?"} -> {next.Key ?? "?"} mellem '{current.Title}' og '{next.Title}'): Mangler harmonisk bridge-track";
                    Console.WriteLine($"  ⚠️ {msg}");
                    if (!bpmGap) gapSuggestions.Add(msg);
                }
                if (vocalsA.Count > 0)
                    Console.WriteLine($"    A vocals: " + string.Join(" / ", vocalsA.Take(3).Select(l => $"[{l.Start:F1}-{l.End:F1}s] \"{l.Text}\"")));
                if (vocalsB.Count > 0)
                    Console.WriteLine($"    B vocals: " + string.Join(" / ", vocalsB.Take(3).Select(l => $"[{l.Start:F1}-{l.End:F1}s] \"{l.Text}\"")));

                if (!string.IsNullOrEmpty(renderOutputDir) && (onlySteps == null || onlySteps.Contains(step)))
                {
                    string safeA = SanitizeFileName(current.Title);
                    string safeB = SanitizeFileName(next.Title);
                    string wavPath = Path.Combine(renderOutputDir, $"{step:D2}_{safeA}_to_{safeB}.wav");
                    bool ok = TransitionRenderer.RenderToWav(current, next, spec, wavPath, leadInSec: 4.0, leadOutSec: 5.0);
                    Console.WriteLine(ok
                        ? $"  🎵 Rendered WAV: {wavPath}"
                        : $"  ❌ Failed to render WAV: {wavPath}");
                }

                step++;
            }

            Console.WriteLine("\n================ LIBRARY HEALTH & BRIDGE-TRACK ADVISOR ================");
            double mixabilityPct = totalTransitions > 0 ? (100.0 * smoothTransitions / totalTransitions) : 0.0;
            Console.WriteLine($"  Tracks: {library.Count} | Smooth harmonic+BPM transitions: {smoothTransitions}/{totalTransitions} ({mixabilityPct:F0}%)");
            if (library.Count < 10)
            {
                Console.WriteLine($"  ⚠️ SHORT LIBRARY: Kun {library.Count} tracks — tilføj flere sange for bedre mix-valg sidst i sættet.");
            }
            if (gapSuggestions.Count == 0)
            {
                Console.WriteLine("  ✅ Ingen større BPM- eller Key-huller fundet i dette sæt!");
            }
            else
            {
                Console.WriteLine("  Anbefalede bridge-tracks at tilføje:");
                foreach (var s in gapSuggestions.Take(5))
                    Console.WriteLine($"   - {s}");
            }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "track";
            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = new string(name.Select(c => invalid.Contains(c) || c == ' ' || c == '|' ? '_' : c).ToArray());
            while (cleaned.Contains("__")) cleaned = cleaned.Replace("__", "_");
            cleaned = cleaned.Trim('_');
            return cleaned.Length > 28 ? cleaned.Substring(0, 28) : cleaned;
        }

        private static string ResolveLibraryPath(string[] args)
        {
            if (args != null && args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
            {
                return Path.GetFullPath(args[0]);
            }

            string envPath = Environment.GetEnvironmentVariable("AIDJ_MUSIC_LIBRARY");
            if (!string.IsNullOrWhiteSpace(envPath))
            {
                return Path.GetFullPath(envPath);
            }

            string[] candidates =
            {
                Path.Combine(Directory.GetCurrentDirectory(), "MusicLibrary"),
                Path.Combine(Directory.GetCurrentDirectory(), "AIDJ", "MusicLibrary"),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "MusicLibrary")),
                Path.Combine(AppContext.BaseDirectory, "MusicLibrary")
            };

            foreach (var candidate in candidates)
            {
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            return candidates[0];
        }
    }
}