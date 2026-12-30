---
name: dj-critic
description: >-
  Audits and critiques rendered AIDJ transitions (.wav) as a brutally honest DJ
  and audio engineer. Use when the user asks to listen to, score, review, or
  compare AIDJ transitions, test mix quality, or run an audio critic pass.
---

# AIDJ Audio Critic (`dj-critic`)

Evaluates rendered DJ transitions from `AIDJ/RenderedTransitions/*.wav` by listening directly to the audio in isolated subagent batches and correlating what is heard with the transition planner's metadata.

## Steps

### 1. Ensure Rendered WAVs Are Up to Date (If Needed)

If the user changed code, added tracks, or `AIDJ/RenderedTransitions/` is empty/stale, build and render first:

```bash
dotnet build AIDJ.sln
dotnet run --project AIDJ --no-build -- --render-transitions AIDJ/MusicLibrary
```

Capture the planner output (BPM, Key, Style, `StartOffsetA`/`ExitAnchorA`, `StartOffsetB`/`DropAnchorB`, `VocalStemMuteA`, and Library Health warnings) so you can cross-check what the planner *thought* it did against what you actually *hear*.

### 2. List Target WAV Files

List the `.wav` files in `AIDJ/RenderedTransitions/` (or use the specific clip numbers the user asked to test, e.g., `#08`, `#11`, `#16`).

### 3. Listen in Parallel Subagent Batches (Max 2–3 WAVs per Subagent)

**CRITICAL:** Never load more than 3 WAV files into a single conversation context (large audio payloads can stall or exceed context limits).

Launch parallel `research` subagents, assigning **2 to 3 WAV files per subagent**, with a prompt instructing each subagent to:
- Call `read_file` on each assigned `.wav` file to listen to the audio.
- Be **brutally honest** (no sugarcoating — the user has real DJ ears).
- Evaluate every clip against the **DJ Rubric** below and return a concise structured critique.

### 4. DJ Rubric (Required for Every Clip)

For each transition, evaluate:

1. **Overall Score (1–10)** — Be strict:
   - `8.5–10`: Genuinely club-ready, natural phrasing, tight lock, no distracting flaws.
   - `7.0–8.0`: Good / usable, minor phrasing, loudness, or tail nitpicks.
   - `5.0–6.5`: Passable idea, but noticeable energy dip, rushed cut, or clutter.
   - `1.0–4.5`: Broken (trainwreck, vocal clash, mid-word chop, music-video skit, or dead drop).
2. **Beatmatching & Phase-Lock:** Are kicks/snares locked on the beat grid or flamming/drifting? Does a tempo ramp drift while both tracks' drums are still playing?
3. **Phrasing & Musicality (8/16-Bar Structure):** Does Track A exit after a *completed* musical phrase/chorus (not mid-hook)? Does Track B enter on a real musical downbeat (not mid-verse or a music-video skit)?
4. **Vocal Clash & Stem Quality:** Any vocal-on-vocal clash, mid-word chop, or audible ONNX stem artifacts/bleed?
5. **3-Band EQ, Bass-Swap & Loudness (LUFS):** Clean low-end handoff without bass mud or an energy/loudness cliff?
6. **Top 1–2 Concrete Fixes:** Tie each flaw to the exact code/data lever (`TransitionPlanning.cs`, `BeatGridAnalyzer.cs`, `StemService.cs`, `TransitionRenderer.cs`, `TransitionService.cs`, or bad MP3 source).

### 5. Synthesize the Report

Combine all subagent critiques into:
1. A concise **Scoreboard Table** (`#`, `Overgang`, `Score`, `Før/Efter` if comparing, and 1-line honest verdict).
2. **Top 3–4 Root-Cause Engineering Fixes** ranked by highest audible impact.
3. Ask the user which fix (or target transition) to iterate on next.
