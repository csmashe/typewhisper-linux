# Third-party notices

The full license texts are in `Licenses/`.

## Bundled

- ONNX Runtime 1.24.1 (NuGet `Microsoft.ML.OnnxRuntime`): Microsoft Corporation, MIT. https://github.com/microsoft/onnxruntime. License: `Licenses/ONNXRuntime-LICENSE.txt`; the notices of the components it includes: `Licenses/ONNXRuntime-ThirdPartyNotices.txt`.
- The log-mel front end (`MelFrontend.cs`) ports Transformers' `NemotronAsrStreamingFeatureExtractor`, and the streaming speaker cache (`NemotronStreamingDiarizer.cs`) ports `Nemotron3DiarizationSpeakerCache`: https://github.com/huggingface/transformers, Apache License 2.0. Both came to this plugin through upstream TypeWhisper (typewhisper-win #793). License: `Licenses/Transformers-LICENSE.txt`.

## Downloaded on first use

The model is not bundled. When the user downloads it, the plugin fetches the fp32 ONNX export [onnx-community/Nemotron-3-Diarization-ONNX](https://huggingface.co/onnx-community/Nemotron-3-Diarization-ONNX) (`onnx/model.onnx`, `onnx/model.onnx_data`) of [NVIDIA Nemotron 3 Diarization](https://huggingface.co/nvidia/Nemotron-3-Diarization), pinned to revision `353b6f8ad2cac3580e982d7fbdf0a010786b0406` and to the SHA-256 of both files. The model is licensed under the OpenMDW License Agreement, version 1.1 (`Licenses/OpenMDW-1.1.txt`, https://openmdw.ai/license/1-1/). NVIDIA and Nemotron are trademarks of NVIDIA Corporation.
