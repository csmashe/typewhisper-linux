# TypeWhisper Linux v0.20.0

TypeWhisper Linux 0.20.0 adds a **local Russian engine (GigaAM v3)**, runs
**Parakeet on AMD, Intel and NVIDIA graphics cards through Vulkan**, and
**lets local Whisper hear your dictionary terms** while you dictate. Cloud
transcription now **retries brief provider outages** and **splits uploads a
provider rejects as too large**. Dictations can **fit the text around the
cursor** (spacing, lowercase continuation, final period), a **Preserve
clipboard content** switch can leave dictated text on the clipboard, Wayland
**restores rich (HTML, image) clipboards** after a paste, and a profile can
**press Enter after every dictation**. **Audio ducking** now lowers apps that
start mid-recording, respects volume changes and recovers after a crash.

Providers: **Soniox moves to v6** before v5 retires on 2026-12-15 and gets
dictionary terms and a transcription context; **Voxtral moves to Transcribe
3** with dictionary terms, a current Mistral model list and a reasoning
setting; **AssemblyAI** can return recordings in about a second with its Sync
API; **Reson8** offers Rumble-2-Flash with filler and bias settings;
**ElevenLabs** follows the current Scribe API with sentence-level subtitles;
and **Groq** stops defaulting to retired models.

Also new: **update notices while the app keeps running** (with Later and
Skip this version), **History shows transcription and LLM times** and which
LLM ran, **Dashboard rows open in History**, **searchable long dropdowns**,
**shell tab completion** for `typewhisper-cli`, a **browser extension
integration** for website profiles, and faster dictionary and number
post-processing.

Most of this release was ported and adapted from upstream TypeWhisper.

**Upgrade notes:**

- **Update before 2026-12-15 if you use Soniox** (#338). Soniox removes its
  v5 models that day, and 0.19.x uses them for both live text and
  recordings.
- **Filler Words collapses repeated words by default** (#346). A word said
  three or more times in a row ("I I I") becomes one. Turn off **Collapse
  repeated words** in the Filler Words settings to keep them. Spoken digits
  are exempt.
- **The shortcut recorder no longer accepts a lone typing key** (#336) such
  as Space, a letter, a digit, or an editing or navigation key; it asks for a
  modifier. Function keys and a single modifier still work alone, and
  shortcuts saved before this keep loading.
- **Groq's default cleanup model is now GPT-OSS 120B** (#337). Groq retired
  Llama 3.3 70B, Llama 3.1 8B and Kimi K2 for free and developer accounts. A
  saved model the current list no longer offers falls back to the default
  but stays saved.
- **Voxtral transcription moves to Voxtral Mini Transcribe 3** (#355). Saved
  `voxtral-mini-latest` and `mistral-whisper` selections, in the plugin, the
  app's model settings and profile overrides, move to it. Saved Mistral text
  models that name an alias or a retired model are sent to the listed
  model.
- **ElevenLabs** (#356): a saved retired model such as `scribe_v1` is
  written back as Scribe v2. The language list drops Javanese (`jw`),
  Hawaiian, Volapük and Lingala, which the API rejects.
- **Cloud transcription may send a request again** (#352). A 429, 502, 503,
  504 or network error gets up to two retries, and a recording rejected with
  HTTP 413 is split into parts, each sent separately. Providers that bill per
  remote job (AssemblyAI, Gladia, Soniox, Speechmatics) and Google Cloud STT
  opt out of retries.
- **Lock paste to the initial text field** (#343, #381, #392): in an app
  that exposes no text field, or whose field doesn't report focus (Chromium
  without renderer accessibility), the lock now applies to the window the
  dictation started in instead of a field. On X11 that window is
  re-activated and gets the paste; on Wayland, if it no longer has focus,
  the text stays on the clipboard.
- **Settings written by a newer TypeWhisper are kept** (#344). Going back to
  an older build after this one no longer drops settings it doesn't know
  when it saves.
- AssemblyAI, ElevenLabs, Voxtral and the new GigaAM plugin require this
  version of the app (see [Plugin SDK](#plugin-sdk)).

## New Features

### Local engines

- **GigaAM v3 for Russian (new plugin)** (#366). A local engine built for
  Russian, which made the fewest errors on Russian in upstream's benchmark.
  It runs GigaAM v3 by Sber (end-to-end, with punctuation and
  capitalization) on the CPU in the transcription worker. The four model
  files (about 216 MB) download on first use, checked against pinned SHA-256
  hashes, and move with custom model storage. Recordings over 20 seconds are
  cut at quiet points. The language picker offers automatic or Russian.
  Enabled by default, like the other local plugins.
- **Parakeet on Vulkan** (#371). With **Dictation → Local model
  acceleration → Vulkan**, Parakeet TDT 0.6B and Parakeet Ultra run on AMD,
  Intel and NVIDIA graphics cards through transcribe.cpp 0.3.1. The pinned
  runtime (22 MB) and the model's GGUF (740 MB) download on the first Vulkan
  load. Chunking, quiet-audio normalisation and dictionary boosting work as
  before. Any Vulkan load failure falls back to the CPU for that load and
  says why, and a decode error retries the recording on the CPU. Canary and
  Qwen3-ASR stay on the CPU. NVIDIA CUDA and Auto are unchanged.
- **Dictionary terms for local Whisper** (#339). whisper.cpp now passes your
  dictionary to Whisper as its initial prompt for dictation, live preview,
  retries and file transcription, keeping whole terms in dictionary order
  within Whisper's 224-token window. Before, only the HTTP API sent terms.
  Over silence, a transcript that only echoes the terms, or only holds
  markers such as `[BLANK_AUDIO]`, is decoded again without them.
- **A spoken language for Parakeet** (#340). Models that detect the language
  themselves and list none (Parakeet, Cloudflare's non-Turbo model) now offer
  every language on the Dictation page. The choice drives spoken commands and
  formatting; the model still detects the language.

### Dictation and text insertion

- **Fit dictation to the text around the cursor** (#368). With **Learn
  corrections from other apps** on (the existing accessibility opt-in), an
  auto paste reads up to 256 characters either side of the cursor and fits
  the dictation to them: it adds a missing space between words, continues a
  sentence in lowercase (German nouns keep their capital), and drops the
  final period when text follows. **Strip final period from standalone
  values** removes a period the model added to an email address, URL, number
  or version pasted into an empty field. Both are on by default and sit under
  the correction-learning switch on the Dictation page. Fields that can't be
  read keep today's trailing space; with the accessibility listener off,
  nothing changes.
- **Preserve clipboard content** (#345). **Dictation → Preserve clipboard
  content** (on by default) puts back what was on the clipboard after a
  paste. Turn it off to keep the dictated text on the clipboard, where
  clipboard history can see it.
- **Rich clipboards survive a paste on Wayland** (#388). Auto and Clipboard
  paste used to restore only text on Wayland, losing an HTML or image
  clipboard. TypeWhisper now captures every listed type and serves them back
  through the data-control protocol (`ext_data_control_v1` or wlr
  data-control) until another app takes the clipboard. Compositors without
  data-control (GNOME) keep the old behaviour. The capture has a time budget,
  so a large image can't delay the paste.
- **Press Enter after inserting** (#350). A profile can now choose **When I
  say "press enter"** (the default, as before), **Never** (a spoken "press
  enter" stays as words) or **Always** (Enter follows every dictation that
  inserted text). Always skips Enter after empty text, a failed
  post-processing step, or Medium or High cleanup that fell back to Light,
  so a provider outage can't send uncleaned text into a chat or terminal.
- **Filler Words keeps capitals and guesses the language** (#346). A
  removed sentence-opening filler hands its capital to the next word ("Um,
  hello" becomes "Hello"). Stutters collapse (see the upgrade notes). When a
  dictation reports no language, the filler list for the language the text
  clearly shows is used, so Parakeet on Auto removes fillers again.

### Audio ducking

- **Ducking is reliable across new streams, volume changes and crashes**
  (#364). PipeWire and PulseAudio remember each app's last stream volume, so
  an app whose stream ended while ducked, or any app after a crash
  mid-recording, came back quiet for good. TypeWhisper now journals each
  lowered volume to `audio-ducking.json` in its data folder before lowering
  it, and restores a ducked stream, or that app's next stream, on the next
  start or as soon as it appears. Apps that start playing during a recording
  are lowered too, TypeWhisper's own sounds are left alone, and a volume you
  change while ducked is kept at stop. A failed restore is retried while
  idle.

### Providers

- **Soniox v6, dictionary terms and context** (#338, #365). The plugin reads
  the region's model list and uses the newest real-time and async models
  (falling back to `stt-rt-v6` and `stt-async-v6`). A new **Model** setting
  pins a version, and **Refresh models** reloads the list. Dictionary terms
  and a new **Transcription context** setting go to Soniox for live text and
  recordings. Recordings now report the spoken language.
- **Voxtral Transcribe 3 and a current Mistral lineup** (#355). Voxtral Mini
  Transcribe 3 is the default, with Small Transcribe 3 as a choice, across
  58 languages. Dictionary terms go to Mistral as context bias, so a term
  like "Washington, D.C." stays whole. The text models start from Mistral
  Small 4 (default), Medium 3.5, Large 4 and Ministral 3 14B, 8B and 3B;
  validating the key groups aliases into one entry per model and hides
  retired ones. A new **Reasoning effort** setting offers **Fastest
  (recommended)** or **High**.
- **AssemblyAI Sync API** (#358). Universal-3.5 Pro recordings, files and
  non-streamed dictations try AssemblyAI's Sync API first (about a second)
  and fall back to the async job API. A new **Transcription** setting picks
  **Live**, **Sync** or **Async**; only Live streams.
- **Dictionary terms in streamed dictations** (#342). ElevenLabs realtime
  ignores the prompt and AssemblyAI streams fewer terms than its
  recorded-audio API, so dictionary terms dropped out of streamed
  dictations. These providers now stream for live text only and transcribe
  the complete recording with the dictionary for the final text.
- **Reson8 Rumble-2-Flash** (#354). **Validate** now also loads Reson8's
  model list, so Rumble-2-Flash and the other listed models can be picked
  beside custom models. New **Filler words** (Natural, Clean, Verbatim) and
  **Bias strength** settings. Recordings get sentence-level subtitle
  segments, and errors name Reson8's reason.
- **ElevenLabs Scribe** (#356). File transcription groups word timestamps
  into sentence-sized subtitle cues (at most 30 seconds) instead of one cue
  per word. **Scribe v2 Medical** is offered as a recordings-only model. The
  language list matches what the API accepts, and a rejected key says
  whether its quota is used up or it lacks the Speech to Text permission.
- **Groq** (#337). The fallback list is GPT-OSS 120B (default), GPT-OSS 20B
  and Qwen 3.8 27B. The fetched model list reloads in the background once a
  day.

### App

- **Update notices while TypeWhisper keeps running** (#361, #385). The
  update check now repeats daily instead of only at launch. The banner adds
  **Release notes**, **Later** (hides it for a day) and **Skip this
  version**, and each new version raises one desktop notification for
  tray-only users. The banner wraps its buttons in narrow windows so the
  version stays readable.
- **History shows timings** (#347). An expanded History entry shows
  **Transcription time** (from the end of the recording), and when cleanup,
  a prompt action or translation ran, the **LLM** and **LLM time**. Older
  entries leave out what they didn't record.
- **Dashboard rows open in History** (#351). Clicking a recent-activity row
  opens History on that entry, clearing a filter only when it would hide it.
  A right-click menu offers **Copy** and **Open in History**.
- **Searchable dropdowns** (#348). Dropdowns with ten or more choices, such
  as the spoken language, open with a search field that ignores case and
  accents. Language lists also match codes and English names, so "ger"
  finds Deutsch.
- **Browser extension** (#363, #367, #386). The TypeWhisper browser extension
  for Chrome and Firefox can report the active tab through the local API, so
  website profiles match the page you are on, also on Wayland without
  browser accessibility. **General → Integrations → Browser extension**
  links to the Chrome Web Store and Firefox Add-ons listings. The Profiles
  editor always shows **URL Patterns** now.
- **CLI examples** (#367). Each `typewhisper-cli` and `curl` example on the
  General page has a caption and a Copy button, with new examples for
  `--help`, `--language`, `--json` and piping to `wl-copy` or `xclip`.

### CLI and HTTP API

- **Tab completion** (#362). `typewhisper-cli completions bash|zsh|fish`
  prints a completion script, even when the app isn't running. Commands,
  options and their values complete, and `--engine` and `--model` complete
  live IDs from the running app. The deb and rpm packages install the
  scripts for all three shells. **Install CLI** in Settings writes the bash
  and fish scripts for AppImage and tarball users and shows the line to add
  for zsh.
- **`PUT /v1/browser/context`** (#363) takes the browser extension's
  active-tab report. Chromium and Firefox extension origins may call the API
  with the token; web pages stay blocked. `/v1/status` and
  `/v1/capabilities` report `supports_browser_context`.
- **Clearer errors** (#378, #379). Audio ffmpeg can't decode now returns 400
  `audio_decode_failed` instead of 500. A cloud engine without credentials
  returns 503 `provider_not_configured` naming the provider, instead of
  "Model is not downloaded".

## Fixes

- **wtype deleted characters in Chromium** (#391). wtype gives each new
  character the next key code, and Chromium read some of them as Escape or
  Backspace, so typing "Talk to the meeting. " could delete the "g" while
  History reported it typed. Typing now keeps every character on safe codes.
- **Lock paste to the initial text field always copied to the clipboard**
  in apps with no accessible text field (Zed, Electron without
  accessibility, some terminals) (#343). The lock now targets the window, as
  described in the upgrade notes.
- **A paste could land in a field from a window you left** (#392). With the
  lock on, a dictation started in an app that reports no field focus (such
  as Chromium without renderer accessibility) locked to the last field seen
  elsewhere.
- **Recent Transcriptions picks went only to the clipboard on KWin** (#387)
  with more than one monitor, when closing the palette left no window
  active. The pick now returns to the editor.
- **Local Whisper returned `[BLANK_AUDIO]` as text** (#380) for silence, for
  example through the file API. A transcript of only non-speech markers is
  now empty.
- **Canary failed after a failed language switch** (#353), for example when
  CUDA ran out of memory: the working recognizer was disposed before the
  replacement existed. It is now kept until the new one loads.
- **Worker plugins failed on a later assembly load** (#335) with "An
  operation is not legal in the current state" after a garbage collection
  unloaded their load context.
- **Plugins deactivating at shutdown were cut off** (#367) when a hung plugin
  had used the shared shutdown budget. Each later plugin now gets 250 ms.

## Performance

- **The window stays responsive at launch** (#370). Plugin discovery and
  activation moved off the UI thread, removing a freeze of about 0.3 s.
- **The 131 MB dictionary-boost model is no longer hashed at every launch**
  (#341); a size and timestamp stamp is checked instead.
- **Large dictionaries** (#359, #360): vocabulary boosting with a 2,000-term
  dictionary on a 200-word dictation dropped from about 205 ms and 56 MB to
  51 ms and 0.4 MB, and the CTC dictionary-boost search takes half as long.
  Output is unchanged.
- **Spoken numbers in long dictations** (#349): a 4,000-word dictation
  without punctuation now takes about 9 ms instead of 770 ms.

## Plugin SDK

All additions have defaults, and plugins built against the previous SDK keep
loading.

- `ITranscriptionEngineRole.SupportsStreamingForPrompt(prompt)` (default
  `SupportsStreaming`) and `SupportsStreamingPreviewForPrompt(prompt)`
  (default `false`): an engine whose stream would drop part of the dictation
  prompt can ask the host to stream for live text only and transcribe the
  complete recording for the final text.
- `ITranscriptionEngineRole.SupportsHostRetry` and `SupportsHostSplitting`
  (both default `true`): opt out of the host's retry after a transient
  failure, or of splitting a recording the provider rejected as too large.
- `ILlmProviderRole.ResolveSavedModelId(modelId)` (default `null`): maps a
  saved model ID to the listed model that now replaces it.
- `minHostVersion`: AssemblyAI and ElevenLabs need 0.20.0 for prompt-aware
  streaming, Voxtral for saved model resolution, and GigaAM for its worker
  and model storage. Every other plugin keeps 0.19.0.
- Bundled plugin versions: AssemblyAI, Reson8 and Sherpa-ONNX 1.3.0;
  ElevenLabs, Voxtral and whisper.cpp 1.2.0; Filler Words, Groq and Soniox
  1.1.0; Gladia, Meta and Speechmatics 1.1.3; Google Cloud STT 1.0.3;
  Microsoft AI 1.0.2; Parakeet CTC 0.1.4; GigaAM 1.0.0 (new).

## Under the Hood

- Plugin settings failures (card build, reads, saves, validation, catalog
  refresh, actions, timeouts) are recorded in the opt-in diagnostic log and
  Sentry as content-free data, with the innermost exception's error code
  (#357).
- Each dictation logs how long the microphone took to open, to deliver its
  first frame, and how much exact-zero audio led the recording, to help diagnose
  clipped first words on Bluetooth headsets (#369).
- The ONNX Runtime library resolver moved to `plugins/Shared`, shared by
  Parakeet CTC and GigaAM (#366).
- The package smoke test checks that the installed shell completions match
  what the CLI prints and that removal takes them away (#362).

## Notes

- Not tested against the live service, because the test accounts need a
  paid plan or credits: Cerebras, Fireworks, Meta, Microsoft AI (Azure),
  OpenAI and ChatGPT, OpenAI Vector Memory, OpenRouter paid speech and text,
  Soniox (including dictionary terms and transcription context), Voxtral,
  xAI, and OpenCode Zen in Authenticated CLIs. The Soniox v6 and Voxtral
  Transcribe 3 changes in this release are covered by tests only. These
  providers were ported from the macOS and Windows versions of TypeWhisper,
  so they should work, but if you run into a problem with one, please
  [open an issue](https://github.com/csmashe/typewhisper-linux/issues).
