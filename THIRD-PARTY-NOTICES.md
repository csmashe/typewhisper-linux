# Third-Party Notices

## SVGL Plugin Logos

The Windows plugin logo PNGs in `src/TypeWhisper.Windows/Resources/PluginLogos/` were generated from selected SVG files provided by the SVGL project:

- https://svgl.app/
- https://github.com/pheralb/svgl

SVGL is distributed under the MIT License. The included brand logos remain trademarks or registered trademarks of their respective owners. TypeWhisper uses them only to identify the corresponding plugin provider in the local app UI.

## VarCon English Spelling Variants

The English spelling maps in `src/TypeWhisper.Core/Resources/EnglishSpelling/`
are derived from VarCon 2020.12.07 as distributed by the `crate-ci/typos`
project at commit `5e38bf262baaf477ca9f241b3a7cd3d277fd7df8`:

- https://github.com/crate-ci/typos/tree/5e38bf262baaf477ca9f241b3a7cd3d277fd7df8/crates/varcon/assets
- https://wordlist.aspell.net/

Copyright 2000-2019 by Kevin Atkinson

Permission to use, copy, modify, distribute and sell this array, the associated
software, and its documentation for any purpose is hereby granted without fee,
provided that the above copyright notice appears in all copies and that both
that copyright notice and this permission notice appear in supporting
documentation. Kevin Atkinson makes no representations about the suitability of
this array for any purpose. It is provided "as is" without express or implied
warranty.

Copyright 2016 by Benjamin Titze

Permission to use, copy, modify, distribute and sell this array, the associated
software, and its documentation for any purpose is hereby granted without fee,
provided that the above copyright notice appears in all copies and that both
that copyright notice and this permission notice appear in supporting
documentation. Benjamin Titze makes no representations about the suitability of
this array for any purpose. It is provided "as is" without express or implied
warranty.

Since the original word lists come from the Ispell distribution:

Copyright 1993, Geoff Kuenning, Granada Hills, CA
All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.
3. All modifications to the source code must be clearly marked as such. Binary
   redistributions based on modified source code must be clearly marked as
   modified versions in the documentation and/or other materials provided with
   the distribution.
(clause 4 removed with permission from Geoff Kuenning)

5. The name of Geoff Kuenning may not be used to endorse or promote products
   derived from this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY GEOFF KUENNING AND CONTRIBUTORS "AS IS" AND ANY
EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL GEOFF KUENNING OR CONTRIBUTORS BE LIABLE FOR ANY
DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

## Linux packages

The Linux packages include the following texts in the application's `Licenses`
directory. The package build copies the SkiaSharp, ONNX Runtime and Whisper.net
texts from the restored NuGet packages.

| Component | Included files and sources |
| --- | --- |
| [Avalonia](https://github.com/AvaloniaUI/Avalonia/blob/2d79ba55fae1b1e71c69f93a668080c9029e6a31/licence.md) | `Avalonia.txt` |
| [SkiaSharp](https://github.com/mono/SkiaSharp) | `SkiaSharp.txt`, `SkiaSharp-ThirdPartyNotices.txt` |
| [SharpHook](https://github.com/TolikPylypchuk/SharpHook/blob/b5757df39441e0f102236c8adcd545016d91b190/LICENSE) and [libuiohook](https://github.com/TolikPylypchuk/libuiohook/tree/961ed5aca62229d6fe38fd33f731dac75b3d6639) | `SharpHook.txt`, `libuiohook-LGPL.md` and the GPL version 3 in the application directory |
| [PortAudio](https://github.com/PortAudio/portaudio/blob/v19.7.0/LICENSE.txt) and [PortAudioSharp2](https://github.com/csukuangfj/PortAudioSharp2/blob/v1.0.1/LICENSE.txt) | `PortAudio.txt`, `PortAudioSharp2.txt` |
| [Whisper.net](https://github.com/sandrohanea/whisper.net/tree/b36b61db21ed682c19ae96102318f6c815b00d2d) and [whisper.cpp](https://github.com/ggml-org/whisper.cpp/blob/6e7629b14680e6c958fef96cdea602306c0f7433/LICENSE) | `Whisper.net.txt`, `whisper.cpp.txt` |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) | `ONNXRuntime-ThirdPartyNotices.txt` and `Plugins/com.typewhisper.gigaam/Licenses/ONNXRuntime-LICENSE.txt` in the application directory |
