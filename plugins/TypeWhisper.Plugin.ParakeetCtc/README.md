# Parakeet CTC vocabulary add-on

A regular bundled TypeWhisper Linux plugin, discovered by `PluginLoader` from its own top-level plugin directory. Activation prepares the required acoustic model and tokenizer automatically: in the background when the app starts, so a missing model never holds up other plugins, and before the plugin counts as on when the user switches it on. The host's `VocabularyRescoringService` invokes it after local Parakeet transcriptions when the Dictionary's **Enable acoustic dictionary boosting** setting is on. It uses enabled vocabulary terms and the main recognizer's token timings.

## Automatic model setup

Download `sherpa-onnx-nemo-parakeet_tdt_ctc_110m-en-36000-int8.tar.bz2` from the official `k2-fsa/sherpa-onnx` GitHub release `asr-models`. Verify the archive SHA-256:

`17f945007b52ccd8b7200ffc7c5652e9e8e961dfdf479cefcabd06cf5703630b`

The installer fetches the archive from `https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet_tdt_ctc_110m-en-36000-int8.tar.bz2` and the tokenizer from `https://huggingface.co/FluidInference/parakeet-ctc-110m-coreml/resolve/main/tokenizer.json`. The tokenizer SHA-256 is `9f7c517c0bf644b1b690ab037bab4d4c53aecd38e047e7154d011013ab9160db`. Both hashes must match before publication. Every tokenizer vocabulary ID is validated against `tokens.txt`.

Setup uses the plugin-managed `.ctc-staging-current` directory beside `PluginAssetDirectory/model`. Each download can take up to two hours. The download stops if no data arrives for 60 seconds while reading the response. After a timeout or broken connection, the next setup resumes the partial file if the server supports it. A completed archive is verified again before reuse. Cancelling setup removes the staged files. Startup also clears abandoned extraction files and recognizable staging folders left by older versions, even if the installed model is already valid.

The archive download is limited to 512 MiB and the tokenizer to 16 MiB. Setup extracts only the two expected archive files, limits their size and rejects traversal and links. A receipt records the source and installed file hashes so a verified installation can start offline. Downloaded assets remain on disk after deactivation and package uninstall. Existing unmanaged files are retained in a sibling backup when verified assets are published.

An explicit `ModelDirectory` remains a read-only asset override. Supply `model.int8.onnx`, `tokens.txt` and `tokenizer.json` yourself. Automatic setup never rewrites that directory. Missing or mismatched files keep vocabulary rescoring unavailable. The host may redirect the plugin asset directory to custom model storage. A failed setup is written to the error log. If it failed at app start, the plugin stays on, and the next app start tries again. If it failed while the plugin was being switched on, the plugin stays off and is not retried at the next app start. To retry setup yourself, switch the **Parakeet CTC Vocabulary** plugin off and on in **Plugins**.

## Boundaries

- This 110M model is **English-trained**. See [When a word is replaced](#when-a-word-is-replaced) for what happens in other languages.
- Managed NeMo-style features are independently implemented; numeric CoreML/ONNX frontend parity remains unverified. Tokenization now uses the original BPE merge ranks with lowercase/NFKC and boundary variants, following FluidAudio 0.15.5. Unknown characters fail closed rather than using unknown-token evidence.
- Scoring uses per-token CTC scores. It does not implement every FluidAudio candidate/rescue heuristic.
- At most 256 hints, 64 acoustically evaluated candidates and three-word spans per request; emission windows are bounded to 30 seconds. Missing/unalignable token timings leave the text unchanged.
- Native inference drains before unload. Cancellation rejects stale results; disabling this optional stage preserves the original dictation.

## When a word is replaced

One to three neighboring words become a candidate when their letters are at least 60 % like the term's, or the value of the term's **Boost** setting. The model then scores how well the audio fits the recognized words and how well it fits the term, as an average per token. The candidate is replaced when:

- at least four letters match and the term scores less than 3 points below the recognized words, or
- fewer letters match and the term scores more than 0.5 points above them. "The" is one letter away from "Theo", so such short look-alikes get no help.

The plugin also scores all recognized words in the evaluated audio. Below an average of -2.5 the model can't follow the speech, usually because it isn't English. Then a candidate also needs at least five matching letters and 75 % similarity. This needs no language setting, so it works with automatic detection too.

The numbers were chosen on one half of the recordings below and checked on the other half (other speakers or sentences, other terms). A correction brings the text closer to the reference, damage takes it further away. Every recording was run with seven or eight term packs (a different set in each half), a list of common names and the names Parakeet had misheard in that half; the synthetic ones with the terms spoken in them.

| Other half, Parakeet Ultra | Before: corrected / damaged | Now: corrected / damaged |
|---|---|---|
| 600 English recordings (LibriSpeech, FLEURS) | 38 / 418 | 32 / 39 |
| 550 synthetic English recordings with a term in each | 112 / 47 | 74 / 5 |
| 150 German recordings (FLEURS) | 32 / 622 | 25 / 7 |
| 60 synthetic German recordings with an English product name in each | 20 / 30 | 11 / 0 |
| 180 French, Spanish, Italian, Dutch, Polish and Russian recordings (FLEURS) | 1 / 611 | 0 / 5 |

All with the default **Boost: Auto**. The price is fewer corrections: most lost ones are short names, and terms misheard in other languages.

Remaining damage is mostly words that contain the term or differ from it by an ending, such as "expression" and "Express". **Boost: Precise** (80 %) prevents most of it, but also about a third of the corrections. In these recordings **Boost: Strong** (50 %) found about a tenth more terms in English, with over twice the damage, and no more in other languages. For a term that is always misheard the same way, a dictionary correction ("Superbase" to "Supabase") is reliable in every language.

## Fork differences

- Select overlapping proposals by text similarity first, using the acoustic score margin only to break ties. This avoids swallowing neighboring words.
- Skip candidate windows that already contain the vocabulary term as a whole word.
- Use a default minimum similarity of **0.60** for every term count. Per-term `MinimumSimilarity` overrides still take precedence.
- Decide with the rules above instead of FluidAudio's bonus of 4.5 per token, which replaced many correctly recognized words.

## Verification

`tests/TypeWhisper.PluginSystem.Tests` covers CTC repeated-label/blank transitions, bounded scoring, acoustic preference, cancellation, tokenizer normalization, asset integrity and repair, selection policy, lifecycle contracts and native ONNX Runtime coexistence. These tests require no downloaded model. Real microphone/token alignment and non-English accuracy still require validation; these checks are not performance benchmarks.
