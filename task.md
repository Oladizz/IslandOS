# IslandOS Roadmap (`task.md`)

## Lola Personal Voice — Next-Gen Offline Stack (Beat Windows Voice Access)

### Phase 1 — Personal Brain, Fuzzy Matching & Active-Window Context ✅ (Shipped)
- **Post-transcription personal corrections & custom aliases** (`voice_profile.json`, 100% offline, ~0 extra RAM).
- **Multi-step macros:** Built-in `"study mode"` and `"recording mode"`.
- **Fuzzy & phonetic command matching** with safe confidence guardrails (destructive commands like delete/clear/lock require confirmation).
- **Polite filler-word stripping** (*"please"*, *"can you"*, *"could you"*, *"just"*).
- **Active-window context commands:** *"record this"*, *"allow this"*, *"block this"*.
- **Personalize drawer** inside **Lola** to teach/remove custom rules & aliases.
- **Hotwords export helper** (`VoicePersonalizer.BuildHotwordsList`) ready for `sherpa-onnx`.

### Phase 2 — `sherpa-onnx` Engine + Live In-Decoder Hotwords
- Integrate **`sherpa-onnx` C API** inside `IslandOS.Core` (lazy-loaded & idle-unloaded for 8 GB RAM).
- Add user-selectable offline CPU models:
  - **TinyASR** (~34 MB, default, 75 languages, smallest footprint)
  - **Streaming Zipformer (int8)** with **live hotwords contextual biasing** (auto-fed from installed apps, commands, aliases, and corrections)
  - **NVIDIA Parakeet TDT 0.6B (int8)** (~6.91% English WER, fast CPU)
  - **Moonshine v2 Small/Medium Streaming** (123 MB / 245 MB, MIT, 148–258 ms response latency)
- **15-second mic & pause calibration** (room noise floor + speaking volume → tune RNNoise VAD gate & silence timeout dynamically).

### Phase 3 — Speaker Verification & Windows UI Automation
- **NeMo TitaNet speaker voiceprint** (via `sherpa-onnx`) so Lola responds only to your voice and ignores background TV/videos/others.
- **Native Windows UI Automation control** (*"click [button]"*, *"show numbers"* overlay on any Windows app) to match & surpass Windows Voice Access.

### Phase 4 — Opt-In Extras
- Always-listening **`"Hey Lola"`** wake word (`openWakeWord`, OFF by default for battery).
- Optional smart Q&A fallback (user API key or local `llama.cpp` / Ollama on higher-RAM PCs).
- Voice output / TTS (deferred for later).
