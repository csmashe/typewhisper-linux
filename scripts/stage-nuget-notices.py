"""Copy notices from the exact packages restored for the Linux build."""

import json
import shutil
import sys
from pathlib import Path


def stage(project: str, package: str, files: dict[str, str], destination: Path) -> None:
    assets_path = Path(__file__).resolve().parents[1] / project / "obj/project.assets.json"
    assets = json.loads(assets_path.read_text(encoding="utf-8-sig"))
    (relative_path,) = [
        info["path"]
        for name, info in assets["libraries"].items()
        if name.split("/")[0] == package
    ]
    for root in assets["packageFolders"]:
        source = Path(root) / relative_path
        if source.is_dir():
            for name, target in files.items():
                output = destination / target
                shutil.copyfile(source / name, output)
                output.chmod(0o644)
            return
    raise FileNotFoundError(f"Missing restored package {relative_path}")


if __name__ == "__main__":
    output_dir = Path(sys.argv[1])
    stage("src/TypeWhisper.Linux", "SkiaSharp.NativeAssets.Linux", {
        "LICENSE.txt": "SkiaSharp.txt",
        "THIRD-PARTY-NOTICES.txt": "SkiaSharp-ThirdPartyNotices.txt",
    }, output_dir)
    stage("src/TypeWhisper.Linux", "Microsoft.ML.OnnxRuntime", {
        "ThirdPartyNotices.txt": "ONNXRuntime-ThirdPartyNotices.txt",
    }, output_dir)
    stage("plugins/TypeWhisper.Plugin.WhisperCpp", "Whisper.net", {
        "LICENSE": "Whisper.net.txt",
    }, output_dir)
