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

1. **Overall Score (1–10)** — Be **ruthlessly strict** (calibrated directly to the user's real ears — NEVER inflate scores!):
   - **Human Ground-Truth Calibration Anchors:**
     - Tonally clean, harmonically matched blend that cues into an awkward/late section of Track B (`Mwaki -> One Kiss @151s`) = **`6.0 / 10`** (NOT 7+).
     - Harmonically key-matched club stem mashup with clean breakdown/drop structure (`Its That Time x Memories` `-3st` inst), but too long (~57s) and slightly off-phrase/mid-bar chop at edges = **`5.5 / 10`** (good foundation, needs bar/phrase tightening).
     - Beatmatched blend with noticeable energy mismatch during fade (`Move -> One Kiss`) = **`4.5–5.0 / 10`** (NOT 7–8!).
     - Out-of-key (`4A` vs `8B` unshifted) or wrong-section ONNX acapella mashup with mid-sentence vocal chop (`mashup_01` *God's Plan × Love Me*) = **`2.0–3.0 / 10`** (NEVER 6.0 — wrong key or wrong musical section is an immediate fail!).
     - Off-by-bars cue or broken wordplay (`Vossi Bop -> In Da Club`) = **`1.5–2.5 / 10`**.
   - **Scale:**
     - `8.5–10`: Indistinguishable from a real pro DJ set — seamless energy, zero stem/bleed artifacts, natural phrasing, genuine musical magic.
     - `7.0–8.0`: Truly club-ready and natural — smooth energy curve, zero awkward seams.
     - `5.0–6.5`: Listenable / decent idea, minor flaws only.
     - `3.0–4.5`: Sounds like a rough bootleg, pasted stems, energy mismatch, or abrupt cut.
     - `1.0–2.5`: Broken trainwreck, vocal collision, or wrong cue point.
2. **Beatmatching & Phase-Lock:** Are kicks/snares locked on the beat grid or flamming/drifting? Does a tempo ramp drift while both tracks' drums are still playing?
3. **Phrasing & Musicality (8/16-Bar Structure):** Does Track A exit after a *completed* musical phrase/chorus (not mid-hook)? Does Track B enter on a real musical downbeat (not mid-verse or a music-video skit)?
4. **Vocal Clash & Stem Quality:** Any vocal-on-vocal clash, mid-word chop, or audible ONNX stem artifacts/bleed?
5. **3-Band EQ, Bass-Swap & Energy/Loudness Match (LUFS):** Clean low-end handoff without bass mud, AND does the **energy/density** match smoothly across the fade (no sudden energy mismatch, thin gap, or abrupt drop)?
6. **Creative DJ Craft (Instrumental Loop Runway, Wordplay & Interplay):** Does the transition use a clean instrumental loop/pocket to let the new beat breathe before vocals enter, or create genuine call-and-response/wordplay? Penalize transitions that force vocals to collide instead of looping Track B's instrumental first.
7. **Musical Fit & Pairing Sanity (Does This Pair Actually Make Sense?):** Even if beatmatched, do these two songs *musically belong together* in a real DJ set (genre, vibe, instrumentation, energy, and direction `A → B` vs `B → A`)? Call out forced or backwards pairings (e.g., quiet ballad verse over heavy tech-house, or exiting Track A after 7 seconds), and always suggest **1–2 concrete better song pairings** — either from the existing `AIDJ/MusicLibrary/` or real-world tracks outside the library (with BPM/vibe fit) that would make the transition shine.
8. **Top 1–2 Concrete Fixes:** Tie each flaw to the exact code/data lever (`TransitionPlanning.cs`, `BeatGridAnalyzer.cs`, `StemService.cs`, `TransitionRenderer.cs`, `TransitionService.cs`, `GeminiTransitionPlanner.cs`, or bad MP3 source).

### 5. Synthesize the Report

Combine all subagent critiques into:
1. A concise **Scoreboard Table** (`#`, `Overgang`, `Score`, `Før/Efter` if comparing, and 1-line honest verdict).
2. **Top 3–4 Root-Cause Engineering Fixes** ranked by highest audible impact.
3. Ask the user which fix (or target transition) to iterate on next.
