#!/usr/bin/env python3
"""HensieyeQuant 开发构建脚本（由 dev.cmd 调用）。

默认：
  · 只改动 C# 方法体/私有实现时，走快速增量构建：跳过 WinUI XAML 编译器，
    只执行一次 C# 编译（约 9-13 秒，原来完整构建约 65 秒）。
  · 首次构建，或 XAML / csproj / 依赖 / 资源 / C# 成员声明有变化时，
    自动执行完整构建（重新生成 XBF / XamlTypeInfo / PRI / 合并清单）。

用法：
  dev.cmd            智能增量构建（推荐日常使用）
  dev.cmd -Full      强制完整构建（怀疑生成文件过期、改过 XAML 后想强制重编时）
"""

from __future__ import annotations

import hashlib
import json
import os
import re
import subprocess
import sys
import time
from pathlib import Path

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

ROOT = Path(__file__).resolve().parent.parent
CSPROJ = ROOT / "HensieyeQuant.csproj"
# 与日常约定一致：统一 Release（见 .cursor/rules/release-build.mdc）
BUILD_CONFIGURATION = "Release"
OUT_TFM = "net8.0-windows10.0.19041.0"
OUT_RID = "win-x64"
INTERMEDIATE = ROOT / "obj" / BUILD_CONFIGURATION / OUT_TFM / OUT_RID
BIN = ROOT / "bin" / BUILD_CONFIGURATION / OUT_TFM / OUT_RID
STATE_FILE = ROOT / "obj" / "dev-build-state.json"

EXCLUDED_DIRS = {
    "obj",
    "bin",
    ".vs",
    ".git",
    "tools",
    "verify_out",
    "design",
    "generated-images",
    ".playwright-cli",
}

# C# 成员/类型声明行：方法体内部的普通语句不会匹配；
# 一旦公共/私有字段、属性、方法签名或类型声明变化，就触发完整构建重新校验 XAML。
DECL_RE = re.compile(
    r"^\s*(?:public|protected|private|internal)\b"
    r"|^\s*(?:\[[^\]]+\]\s*)?(?:public\s+|internal\s+)?(?:partial\s+|sealed\s+|abstract\s+|static\s+)?"
    r"(?:class|struct|record|interface|enum)\b"
)
X_CLASS_RE = re.compile(r'\bx:Class\s*=\s*"[^"]+"')


def hash_file(h: hashlib._Hash, path: Path) -> None:
    h.update(path.relative_to(ROOT).as_posix().encode("utf-8"))
    h.update(b"\0")
    h.update(path.read_bytes())
    h.update(b"\0")


def iter_files(start: Path, suffix: str | None = None) -> list[Path]:
    """递归列出文件，但在进入 obj / bin 等目录前直接剪枝（obj 里有几 GB 历史构建产物）。"""
    result: list[Path] = []
    start = start.resolve()
    for dirpath, dirnames, filenames in os.walk(start):
        dirnames[:] = sorted(d for d in dirnames if d not in EXCLUDED_DIRS)
        for name in sorted(filenames):
            if suffix is not None and not name.lower().endswith(suffix):
                continue
            result.append(Path(dirpath) / name)
    return result


def source_cs_files() -> list[Path]:
    return iter_files(ROOT, ".cs")


def xaml_files() -> list[Path]:
    return iter_files(ROOT, ".xaml")


def compute_signature() -> dict[str, str]:
    """计算与构建方式相关的分类指纹。"""
    cats: dict[str, str] = {}

    # 1) XAML 文件内容
    h = hashlib.sha256()
    xaml = xaml_files()
    for path in xaml:
        hash_file(h, path)
    cats["xaml"] = h.hexdigest()

    # 2) 项目/构建配置/依赖
    h = hashlib.sha256()
    for name in ("HensieyeQuant.csproj", "Directory.Build.targets", "app.manifest"):
        path = ROOT / name
        if path.exists():
            hash_file(h, path)
        else:
            h.update(name.encode("utf-8") + b":missing\0")
    assets_file = ROOT / "obj" / "project.assets.json"
    if assets_file.exists():
        h.update(b"project.assets.json\0")
        h.update(assets_file.read_bytes())
    else:
        h.update(b"project.assets.json:missing\0")
    cats["project"] = h.hexdigest()

    # 3) 跟随程序输出的资源文件（图标/图片/视频/多语言）
    h = hashlib.sha256()
    for folder in ("assets", "Strings"):
        for path in iter_files(ROOT / folder):
            hash_file(h, path)
    cats["resources"] = h.hexdigest()

    # 4) C# 文件列表 + 成员声明（用于判断是否需要重新跑 XAML 编译）
    src = source_cs_files()
    h_files = hashlib.sha256()
    h_api = hashlib.sha256()
    for path in src:
        rel = path.relative_to(ROOT).as_posix()
        h_files.update(rel.encode("utf-8") + b"\0")
        h_api.update(rel.encode("utf-8") + b"\0")
        try:
            text = path.read_text(encoding="utf-8-sig", errors="replace")
        except OSError:
            continue
        for line in text.splitlines():
            stripped = line.strip()
            if stripped and DECL_RE.match(line):
                h_api.update(stripped.encode("utf-8") + b"\n")
    cats["cs_files"] = h_files.hexdigest()
    cats["api"] = h_api.hexdigest()
    return cats


def artifacts_ready() -> list[str]:
    """返回缺失的关键产物；空列表表示可以走快速构建。"""
    missing: list[str] = []
    required = [
        INTERMEDIATE / "XamlTypeInfo.g.cs",
        INTERMEDIATE / "Manifests" / "app.manifest",
        INTERMEDIATE / "HensieyeQuant.csproj.FileListAbsolute.txt",
        BIN / "HensieyeQuant.exe",
        BIN / "HensieyeQuant.dll",
        BIN / "HensieyeQuant.pri",
    ]
    for path in required:
        if not path.exists():
            missing.append(str(path.relative_to(ROOT)))

    for xaml in xaml_files():
        rel = xaml.relative_to(ROOT)
        obj_xbf = INTERMEDIATE / rel.with_suffix(".xbf")
        bin_xbf = BIN / rel.with_suffix(".xbf")
        if not obj_xbf.exists():
            missing.append(str(obj_xbf.relative_to(ROOT)))
        if not bin_xbf.exists():
            missing.append(str(bin_xbf.relative_to(ROOT)))
        try:
            xaml_text = xaml.read_text(encoding="utf-8-sig", errors="replace")
        except OSError:
            xaml_text = ""
        if X_CLASS_RE.search(xaml_text):
            for suffix in (".g.cs", ".g.i.cs"):
                code = INTERMEDIATE / rel.with_suffix(suffix)
                if not code.exists():
                    missing.append(str(code.relative_to(ROOT)))
    return missing


def load_state() -> dict | None:
    try:
        data = json.loads(STATE_FILE.read_text(encoding="utf-8"))
        if isinstance(data, dict) and data.get("version") == 1:
            return data
    except Exception:
        pass
    return None


def save_state(cats: dict[str, str], mode: str) -> None:
    STATE_FILE.parent.mkdir(parents=True, exist_ok=True)
    payload = {
        "version": 1,
        "mode": mode,
        "signature": cats,
        "updated_at": time.strftime("%Y-%m-%d %H:%M:%S"),
    }
    STATE_FILE.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")


def run_dotnet(fast: bool) -> int:
    cmd = ["dotnet", "build", "HensieyeQuant.csproj", "-c", BUILD_CONFIGURATION]
    if fast:
        cmd += ["--no-restore", "-p:HyFastBuild=true"]
    cmd += ["-nodeReuse:false", "-v:minimal"]

    env = os.environ.copy()
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    env["DOTNET_NOLOGO"] = "1"

    print(f"> {' '.join(cmd)}", flush=True)
    try:
        return subprocess.run(cmd, cwd=str(ROOT), env=env).returncode
    except FileNotFoundError:
        print("找不到 dotnet，请确认已安装 .NET SDK 并在 PATH 中。", file=sys.stderr)
        return 127


def explain_full_reason(state: dict | None, cats: dict[str, str], missing: list[str], force: bool) -> str:
    if force:
        return "指定了 -Full，强制完整构建"
    if state is None:
        return "首次运行（或状态文件不存在），执行完整构建"
    old = state.get("signature", {})
    reasons: list[str] = []
    if old.get("xaml") != cats["xaml"]:
        reasons.append("XAML 有改动")
    if old.get("project") != cats["project"]:
        reasons.append("csproj / 依赖 / 构建配置有改动")
    if old.get("resources") != cats["resources"]:
        reasons.append("资源文件或词条有改动")
    if old.get("cs_files") != cats["cs_files"]:
        reasons.append("C# 文件增删")
    if old.get("api") != cats["api"]:
        reasons.append("C# 类型/成员声明有改动")
    if reasons:
        return "检测到" + "、".join(reasons) + "，重新完整构建 XAML/资源"
    if missing:
        sample = "、".join(missing[:3])
        more = " 等" if len(missing) > 3 else ""
        return f"关键生成产物缺失（{sample}{more}），执行完整构建"
    return "执行完整构建"


def main(argv: list[str]) -> int:
    force_full = False
    for arg in argv:
        low = arg.lower()
        if low in ("-full", "--full", "-f"):
            force_full = True
        elif low in ("-h", "--help", "/?"):
            print(__doc__)
            return 0
        else:
            print(f"未知参数：{arg}\n", file=sys.stderr)
            print(__doc__, file=sys.stderr)
            return 2

    if not CSPROJ.exists():
        print(f"找不到工程文件：{CSPROJ}", file=sys.stderr)
        return 2

    cats = compute_signature()
    state = load_state()
    missing = artifacts_ready()

    can_fast = (
        not force_full
        and state is not None
        and state.get("signature") == cats
        and not missing
    )

    if can_fast:
        print("开发构建：检测到只有 C# 实现改动（或无改动），走快速增量构建。")
        rc = run_dotnet(fast=True)
        if rc != 0:
            print("快速构建失败。如确认是 XAML 生成文件过期导致，请运行：dev.cmd -Full", file=sys.stderr)
        return rc

    print(f"开发构建：{explain_full_reason(state, cats, missing, force_full)}。")
    rc = run_dotnet(fast=False)
    if rc == 0:
        # 完整构建可能刷新了 project.assets.json / 生成文件，构建后重新取指纹
        save_state(compute_signature(), "full")
        print("完整构建完成，已记录状态；之后只改 C# 实现会自动走快速增量构建。")
    return rc


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
