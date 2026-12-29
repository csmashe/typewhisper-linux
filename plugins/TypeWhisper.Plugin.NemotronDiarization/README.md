# NVIDIA Nemotron Diarization

Local speaker diarization: tells who spoke when in a recording, for up to 8 speakers. It implements
`IAudioDiarizationProvider`, which File Transcription uses for **Label speakers**: each transcript segment gets the
speaker whose turns overlap it most (or, for engines such as Parakeet that return token timings but no segments,
each word does), the transcript is written as one paragraph per speaker, and SRT and VTT exports carry the label
(`Speaker 1: …`, `<v Speaker 1>…`) when the engine returns segments. A segment in which the speaker changes is split
at that point when the engine also times its words, as GigaAM does. Without word timing, a segment in which other
voices speak for a second or more gets no speaker: it is marked `[Several speakers]`, a warning is shown, and a watch
folder keeps the recording. The audio never leaves the computer.

## Model

[NVIDIA Nemotron 3 Diarization](https://huggingface.co/nvidia/Nemotron-3-Diarization) (Streaming Sortformer) in the
fp32 ONNX export [onnx-community/Nemotron-3-Diarization-ONNX](https://huggingface.co/onnx-community/Nemotron-3-Diarization-ONNX),
pinned to revision `353b6f8ad2cac3580e982d7fbdf0a010786b0406`. **Download model** in the plugin settings fetches
`model.onnx` (303,466 bytes) and `model.onnx_data` (398,184,448 bytes) into `Models/nemotron-3-diarization-353b6f8ad2ca/`
under the plugin's asset directory (custom model storage moves it). Downloads resume, and a file only gets its final
name once its SHA-256 matches. The model is licensed under the OpenMDW License Agreement 1.1.

## How it runs

The ONNX graph is one stateless step; the plugin keeps the rest. `MelFrontend` ports Transformers'
`NemotronAsrStreamingFeatureExtractor`, `NemotronStreamingDiarizer` ports the Arrival-Order Speaker Cache and FIFO
queue of `Nemotron3DiarizationSpeakerCache`, and `SpeakerTurns` keeps a speaker active above 0.5 in a 10 ms frame and
drops turns shorter than 0.2 s. **Context** picks the streaming profile: `fast32` (default, 2.56 s chunks with 0.32 s
look-ahead) or `offline` (30.4 s). The model unloads after five idle minutes.

Differences from upstream (typewhisper-win #793): CPU only. Upstream's DirectML path (`DxgiAdapters`,
`OnnxGeluRewrite`, the DirectML packages) is Windows-only and is left out; ONNX Runtime's CUDA build would add several
hundred MB of native libraries to the package for a model that already runs faster than real time on the CPU.

Set `TYPEWHISPER_NEMOTRON_MODEL_DIR` to a folder with `model.onnx` and `model.onnx_data` to run the model-gated tests,
and optionally `TYPEWHISPER_DIARIZATION_AUDIO` to a 16 kHz mono 16-bit WAV file.
