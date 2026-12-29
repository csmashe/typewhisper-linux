# Third-party notices

The full license texts are in `Licenses/`.

## Bundled

- ONNX Runtime 1.24.1 (NuGet `Microsoft.ML.OnnxRuntime`): Microsoft Corporation, MIT. https://github.com/microsoft/onnxruntime. License: `Licenses/ONNXRuntime-LICENSE.txt`.
- The log-mel front end ports Transformers' `NemotronAsrStreamingFeatureExtractor`, and the streaming speaker cache ports `Nemotron3DiarizationSpeakerCache` (https://github.com/huggingface/transformers, Apache License 2.0), by way of upstream TypeWhisper (typewhisper-win #793). License: `Licenses/Apache-2.0.txt`.

## Downloaded on first use

The model is not bundled. The plugin downloads the fp32 ONNX export [onnx-community/Nemotron-3-Diarization-ONNX](https://huggingface.co/onnx-community/Nemotron-3-Diarization-ONNX) (`onnx/model.onnx`, `onnx/model.onnx_data`) of [NVIDIA Nemotron 3 Diarization](https://huggingface.co/nvidia/Nemotron-3-Diarization), pinned to revision `353b6f8ad2cac3580e982d7fbdf0a010786b0406` and to the SHA-256 of both files. The model is licensed under the OpenMDW License Agreement 1.1 (https://openmdw.ai/license/1-1/). License: `Licenses/OpenMDW-1.1.txt`. NVIDIA and Nemotron are trademarks of NVIDIA Corporation.
