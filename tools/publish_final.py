#!/usr/bin/env python3
"""发布「最终版」目录：Release publish + 复制到 HSQuantSource\\dist\\HensieyeQuant-<Version>。"""
from __future__ import annotations

import re
import shutil
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CSPROJ = ROOT / "HensieyeQuant.csproj"
CONFIG = "Release"
TFM = "net8.0-windows10.0.19041.0"
RID = "win-x64"
BIN = ROOT / "bin" / CONFIG / TFM / RID
PUBLISH = ROOT / "bin" / "publish" / CONFIG / TFM / RID
DIST_ROOT = ROOT.parent / "dist"


def read_version() -> str:
    text = CSPROJ.read_text(encoding="utf-8")
    m = re.search(r"<Version>([^<]+)</Version>", text)
    if not m:
        raise SystemExit("csproj 里找不到 <Version>")
    return m.group(1).strip()


def kill_running() -> None:
    for name in ("HensieyeQuant",):
        subprocess.run(
            ["taskkill", "/IM", f"{name}.exe", "/F"],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )


def main() -> int:
    ver = read_version()
    label = f"HensieyeQuant-{ver}-GeminiShell"
    dest = DIST_ROOT / label

    print(f"== 发布 {label} ==")
    kill_running()

    for ps1 in ("ensure_winlibs.ps1", "build_native.ps1"):
        script = ROOT / "tools" / ps1
        if script.exists():
            subprocess.run(
                ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(script)],
                cwd=str(ROOT),
            )

    rc = subprocess.run(
        ["dotnet", "publish", str(CSPROJ), "-c", CONFIG, "-o", str(PUBLISH)],
        cwd=str(ROOT),
    ).returncode
    if rc != 0:
        return rc

    # 若 publish 因环境问题失败，仍尝试用 bin\Release 产物打包
    source = PUBLISH if (PUBLISH / "HensieyeQuant.exe").exists() else BIN
    if not (source / "HensieyeQuant.exe").exists():
        print("找不到 HensieyeQuant.exe，请先 dotnet build -c Release", file=sys.stderr)
        return 1

    if dest.exists():
        shutil.rmtree(dest)
    dest.parent.mkdir(parents=True, exist_ok=True)
    shutil.copytree(source, dest)
    print(f"已写入: {dest}")
    print(f"运行: {dest / 'HensieyeQuant.exe'}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())