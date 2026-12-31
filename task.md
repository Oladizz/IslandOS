# IslandOS Backlog (`task.md`)

## Lola Personal Voice Roadmap (Phases 1–4)

### Phase 1 — Instant Accuracy Boost (~0 extra RAM)
- **Fuzzy & phonetic command matching:** Handle small mishearings (e.g., *"take a screen shut"*, *"alow crome"*, *"start focuz 25"*) safely without breaking exact matches.
- **Confidence guardrails:**
  - High confidence / exact match → execute immediately.
  - Medium confidence fuzzy match → run for safe/reversible actions, or show a quick *"Did you mean…?"* confirmation for destructive actions (delete/clear/lock).
- **Personal correction memory:** Tiny local JSON map (`raw → intended`) updated when the user corrects a misheard word/app/command. Applied strictly as a post-processing step after transcription (the model stays frozen).
- **Custom voice aliases & multi-step macros:** e.g., *"Study mode"* → enable Data Guard + start 25-min Focus timer + lower volume.
- **Active-window context commands:** *"Record this"* (records active window), *"Allow this"* / *"Block this"* (updates active app in Data Guard).

### Phase 2 — Better Audio & Model Options
- **15-second mic & pause calibration:** Measure room noise floor and normal speaking volume to tune RNNoise VAD gate threshold + end-of-speech silence timeout automatically (instead of hardcoded `0.15` / `1800ms`).
- **Auto-gain + smart silence handling:** Stay reliable when sitting farther from the mic or when fan noise rises.
- **User-selectable offline speech-to-text models (lazy-loaded & idle-unloaded for 8 GB RAM):**
  - **TinyASR** (~34 MB, default, fastest & smallest, 75 languages)
  - **Moonshine v2 Small Streaming** (~123 MB, MIT, ~7.84% Open ASR English WER, live CPU streaming)
  - **Moonshine v2 Medium Streaming** (~245 MB, MIT, ~6.65% Open ASR English WER, beats Whisper Large v3 in English on CPU)

### Phase 3 — Lola Talks Back (Offline Voice Output)
- **Zero-download baseline:** Built-in Windows voices (0 MB download, instant, minimal RAM) for short confirmations (*"Done — screenshot saved"*, *"Chrome allowed"*).
- **Optional natural voice:** Add **Piper** or **Kokoro-82M** as an opt-in download for a more natural offline voice.

### Phase 4 — Opt-In Extras
- **Always-listening `"Hey Lola"` wake word:** Tiny opt-in engine (e.g., `openWakeWord`) that stays OFF by default to protect battery and CPU.
- **Optional smart Q&A fallback:** Keep the fast offline parser for commands, with an opt-in hook (user API key or local `llama.cpp` / Ollama on stronger PCs) for open-ended questions.
