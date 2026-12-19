# Third-party notices

Nothing third-party ships with the plugin. Everything below downloads on first use, pinned to its size and SHA-256, and is not modified.

## CrispASR runtime

CrispASR 0.8.57 (https://github.com/CrispStrobe/CrispASR), MIT, built on ggml (MIT). The plugin downloads the release archive for the device in use: `crispasr-linux-x86_64.tar.gz` (CPU), `crispasr-linux-x86_64-cpu-legacy.tar.gz` (CPUs without AVX2), `crispasr-linux-x86_64-cuda.tar.gz` (NVIDIA CUDA) or `crispasr-linux-x86_64-vulkan.tar.gz` (Vulkan). Each archive carries its own `LICENSE` and `THIRD_PARTY_NOTICES.txt` (ggml, OpenBLAS, the GCC runtime libraries and others), which stay next to the runtime in the plugin's `Runtimes/CrispASR` folder.

The CUDA build links the NVIDIA CUDA 12 runtime and cuBLAS. When the system has none, the shared CUDA provisioner that whisper.cpp also uses downloads them from NVIDIA's pip wheels.

## Models

- Cohere Transcribe 2 and 2 Nano (Q5_K, Q8_0 and Nano Q8_0 GGUF): https://huggingface.co/cstr/cohere-transcribe-2.0-GGUF and https://huggingface.co/cstr/cohere-transcribe-2.0-nano-GGUF, conversions of https://huggingface.co/CohereLabs/cohere-transcribe-2.0, Apache-2.0.
- Cohere Transcribe 03-2026 (Q4_K, Q5_0, Q6_K and Q8_0 GGUF): https://huggingface.co/cstr/cohere-transcribe-03-2026-GGUF, a conversion of https://huggingface.co/CohereLabs/cohere-transcribe-03-2026, Apache-2.0.
- For 03-2026 only: Silero VAD v6.2.0 (`ggml-silero-v6.2.0.bin`, https://huggingface.co/ggml-org/whisper-vad, MIT) and the ECAPA language-ID model (`ecapa-lid-107-f16.gguf`, https://huggingface.co/cstr/ecapa-lid-107-GGUF, from speechbrain/lang-id-voxlingua107-ecapa, Apache-2.0).

The plugin is ported from upstream TypeWhisper (typewhisper-win #847 and #855).
