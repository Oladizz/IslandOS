# IslandOS Backlog (`task.md`)

## Future Tasks

### Lola Voice Model Options (User-Selectable)
- Keep **TinyASR (34 MB)** as the default lightweight, multilingual (75 languages) offline speech-to-text engine.
- Add an optional model selector inside **Lola** so users on higher-accuracy English setups can switch/download:
  - **TinyASR** (~34 MB, fastest & smallest, 75 languages, default)
  - **Moonshine v2 Small Streaming** (~123 MB, MIT, ~7.84% Open ASR English WER, live CPU streaming)
  - **Moonshine v2 Medium Streaming** (~245 MB, MIT, ~6.65% Open ASR English WER, beats Whisper Large v3 in English on CPU)
- Keep native weights lazy-loaded and unloadable when idle to preserve 8 GB RAM performance.

### Lola Voice Calibration & Personalization (Optional Follow-Up)
- Short guided mic & noise-floor calibration (speaking volume + pause/end-of-speech timing tailored to the user's room & mic).
- Lightweight local correction dictionary / custom voice aliases (e.g., *"open my code"* → VS Code).
