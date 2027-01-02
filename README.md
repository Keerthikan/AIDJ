# AIDJ — AI-Powered DJ Engine

**AIDJ** is a local, .NET-based DJ engine that listens to your music library, understands song structure, beats, keys, and lyrics — and automatically mixes tracks together like a real DJ, from smooth club blends to full key-matched stem mashups.

Drop a folder of `.mp3` or `.m4a` files into `AIDJ/MusicLibrary/`, hit run, and AIDJ handles track selection, beatmatching, vocal separation, EQ bass-swaps, and mashups automatically.

---

### 🎧 Listen: 100% Engine-Generated Mashup Example

Rendered automatically with `dotnet run --project AIDJ -- --mashup-demo`:

https://github.com/user-attachments/assets/88ed802f-2760-45ad-891b-20af77cb4085

- **Download MP3:** [mashup_02_Its_That_Time_x_Memories.mp3](examples/mashup_02_Its_That_Time_x_Memories.mp3)
  - **Tracks:** *It's That Time (FISHER Remix)* (Vocal, `130 BPM`, `7A`) × *Kid Cudi feat. David Guetta – Memories* (Instrumental, `130 BPM`, pitch-matched `4A → 7A`)
  - **What AIDJ did:** Separated vocals & instrumentals locally with neural stems (`Kim_Vocal_2.onnx`), matched keys (`-3st`), kept the vocal continuous across a 4-bar piano breakdown into an 8-bar Beat-1 drop, carved a `-4 dB @ 2 kHz` vocal pocket, and handed off cleanly to *Memories*' own vocal.
  - **AI Audio Critic (`dj-critic`) Score:** **8.5 / 10** *(pro club-edit quality — zero vocal overlap, glued vocal pocket)*

---

## How It Works

When you add songs to your library, AIDJ runs a 4-stage pipeline so every transition is musical instead of a blind crossfade:

```mermaid
flowchart LR
    A["1. Analyze Tracks\n(BPM, Beat-Grid, Key,\nLyrics, Sections)"] --> B["2. Choose Best Pair\n& Transition Plan\n(Non-Greedy Scorer)"]
    B --> C["3. Separate Stems\n& Pre-Flight Guardrail\n(Local DSP Checks)"]
    C --> D["4. Mix & Render\n(3-Band EQ, Loops,\nKey-Match, Limiter)"]
```

### 1. Understanding Every Song
Before mixing, AIDJ analyzes each track once and caches the result in a lightweight `.json` sidecar:
- **Exact Beat-Grid & Downbeats (`BeatGridAnalyzer`):** Finds the true BPM and Beat 1 of every bar (not just a rough tempo guess).
- **Musical Key & Energy:** Detects the Camelot key (e.g. `7A`, `8B`) and tracks how bass, mids, and highs evolve over time.
- **Song Structure & Synced Lyrics:** Maps out `Intro`, `Verse`, `Chorus`, `Drop`, `Breakdown`, and `Outro`, synced with timestamped lyrics (via LRCLIB, vocal-stem alignment, and Whisper fallback).

### 2. Smart, Non-Greedy DJ Planning & Global Set Order
Instead of greedily picking one track at a time (which leads to dead-end BPM cliffs), AIDJ optimizes the **entire pool at once**:
- **2-Opt Global Set-Order Optimizer (`BuildOptimalSetOrder`):** Finds a smooth tempo & harmonic journey across every track in your library, eliminating harsh BPM jumps.
- **Library Health Gate (`LibraryHealthService`):** Scores your library (`0–100%`) at startup, automatically filters isolated "orphan" tracks with no compatible partner, and suggests exact BPM + Camelot Key bridge tracks.
- **Non-Greedy Candidate Pair Scorer:** Evaluates multiple `(Exit A, Entry B)` combinations (`Intro`, `Drop`, `Chorus`, `Verse Beat 1`) for vocal clash, phrase boundaries, and energy continuity.
- **Auto-discovered Mashups:** Automatically scans the library to find the best `(Vocal A × Instrumental B)` mashup pairs.

### 3. Neural Stems & Local Pre-Flight Guardrails
Using a local CPU stem model (`Kim_Vocal_2.onnx`), AIDJ splits vocals from instrumentals on the fly — enabling real DJ moves:
- **4-Bar Instrumental Loop Runways:** Automatically loops a click-free 2-bar instrumental slice of the incoming track underneath the outgoing track so the new beat locks in before vocals enter.
- **Automatic Vocal-Level Balancing (RMS):** Measures vocal loudness vs. instrumental loudness so quiet and loud recordings sit naturally *inside* the mix.
- **Pre-Flight DJ Guardrail:** Automatically catches mid-sentence vocal cuts, inserts instrumental runways when vocals would clash, and switches to clean `EchoOut` on large BPM jumps.

### 4. Creative DJ Styles & Audio Polish
- **`HarmonicBlend` / `StandardBlend`:** Phase-locked 4–8 bar blends with 3-band DJ EQ (`LowShelf` bass-swap @ 180 Hz + `PeakingEQ` mid carve) and smooth post-exit tempo glide.
- **`MashupBlend`:** Pitch-matched acapella-over-beat mashups (including 12-bar continuous-vocal breakdown → drop arcs) with stereo room reverb mix-glue.
- **`DropSwap`, `SampleBridge` & DJ FX:** High-pass filter build-ups into an incoming drop (`--dropswap-demo`), open-format vocal-sample genre bridges (`--bridge-demo`), local C# DSP DJ FX (`--fx-demo`: CDJ Beat-Roll, Vinyl Brake, Baby Scratch), and lyric-bridged transitions (`--wordplay-demo`).
- **Live CDJ Controls:** Real-time terminal visualizer with `C` (CDJ CUE stab), `J` (jump near mix-out), and `L` (log transition).
- **Optional Multimodal AI Planner & Audio Critic:** Use `--ai-planner` to let Gemini listen to candidate windows directly, or use the included `dj-critic` skill (`.agents/skills/dj-critic/SKILL.md`) to audit rendered WAVs with human-calibrated DJ scoring.

---

## Quick Start

Requires **.NET 10 SDK**. Native BASS audio libraries are bundled under `AIDJ/runtimes/` for Linux (`x64`, `arm64`), macOS, and Windows.

1. **Add your music:** Drop `.mp3` or `.m4a` files into `AIDJ/MusicLibrary/` *(audio files, stems, and rendered WAVs are `.gitignore`d)*.
2. **Play live:**
   ```bash
   dotnet run --project AIDJ
   ```
3. **Simulate a full set & check Library Health:**
   ```bash
   dotnet run --project AIDJ -- --simulate
   ```
4. **Render transitions to WAV for listening:**
   ```bash
   # Render the full set to AIDJ/RenderedTransitions/*.wav
   dotnet run --project AIDJ -- --render-transitions

   # Render specific transitions only (fast iteration)
   dotnet run --project AIDJ -- --render-transitions --only=2,7,11

   # Auto-discover & render the best mashups in your library
   dotnet run --project AIDJ -- --mashup-demo
   ```
5. **Other creative demos & tools:**
   ```bash
   dotnet run --project AIDJ -- --dropswap-demo     # Build-up -> Drop swaps
   dotnet run --project AIDJ -- --bridge-demo       # Pop-vocal -> House/Techno sample bridge
   dotnet run --project AIDJ -- --fx-demo           # Local DSP Beat-Roll, Baby Scratch & Vinyl Brake
   dotnet run --project AIDJ -- --wordplay-demo     # Lyric wordplay bridges
   dotnet run --project AIDJ -- --sync-lyrics       # Verify/re-sync lyrics against vocals
   dotnet run --project AIDJ -- --render-transitions --ai-planner --only=2,7
   ```
6. **Optional: Enable local ONNX 2-stem separation** *(for mashups, vocal muting & instrumental loops)*:
   ```bash
   python3 -m venv .venv
   .venv/bin/pip install onnxruntime numpy
   mkdir -p AIDJ/Models/stems
   curl -fL "https://github.com/TRvlvr/model_repo/releases/download/all_public_uvr_models/Kim_Vocal_2.onnx" \
     -o AIDJ/Models/stems/Kim_Vocal_2.onnx
   ```

---

## Project Structure

```text
AIDJ.sln                        # .NET 10 solution
examples/                       # Generated MP3 audio examples
.agents/skills/dj-critic/       # Human-calibrated AI Audio Critic skill

AIDJ.Core/                      # Pure C# analysis, planning & audio engine
  Models/                       # TrackData, AnalysisContainer, TrackStructureModels
  Services/
    TrackAnalysisService.cs     # Spectral bands, chroma key, compatibility
    BeatGridAnalyzer.cs         # Onset + autocorrelation BPM & downbeat grid
    TrackStructureAnalyzer.cs   # Section detection (Intro/Verse/Chorus/Drop/Breakdown)
    LyricsService.cs            # LRCLIB + vocal-stem sync + Whisper fallback
    StemService.cs              # Cached ONNX 2-stem separation (Kim_Vocal_2)
    LibraryHealthService.cs     # Library health gate (0-100%), orphan filter & bridge advisor
    TrackSelection.cs           # 2-opt global set optimizer + auto mashup pair discovery
    TransitionPlanning.cs       # Non-greedy candidate scorer, Guardrails, Mashup/DropSwap
    TransitionRenderer.cs       # Offline WAV renderer (stems, auto-loops, RMS glue, limiter)
    TransitionService.cs        # Live BASS playback with 3-band EQ & tempo glide
    GeminiTransitionPlanner.cs  # Optional multimodal Gemini AI planner
    WordplayMatcher.cs          # Cross-library lyric wordplay matcher

AIDJ/                           # Console app, ANSI visualizer & CLI flags
  Program.cs                    # Live mode + --simulate / --render-transitions / demos
  ConsoleVisualizer.cs          # Flicker-free terminal DJ deck UI
  Scripts/separate_stems.py     # Pure NumPy + ONNX Runtime vocal/instrumental separator
```

---

## Roadmap

- **Live stem deck playback:** Bring ONNX vocal muting, 2-bar instrumental loops, and `MashupBlend` from offline WAV rendering into real-time playback (`TransitionService.cs`).
- **Richer reverb/echo exit tails:** Smooth 1/4-beat echo throws on vocal exits and drop-swaps.
- **Genre & vibe filtering:** Prevent acoustic ballads from being paired with high-energy club vocals in auto-mashup discovery.
