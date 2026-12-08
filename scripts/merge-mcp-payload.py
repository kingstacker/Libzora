#!/usr/bin/env python3
"""Merge Libzora.McpServer publish output into the desktop payload directory."""

import filecmp
import json
import os
from pathlib import Path
import shutil
import sys

ALLOWED_APP_PRECEDENCE_FILES = frozenset({
    "Microsoft.ML.OnnxRuntime.dll",
    "Microsoft.ML.OnnxRuntime.pdb",
    "Microsoft.ML.OnnxRuntime.xml",
    "libonnxruntime.dylib",
    "libonnxruntime.so",
    "onnxruntime.dll",
})
ALLOWED_VERSION_DIFFERENCE_PACKAGES = frozenset({
    "Microsoft.ML.OnnxRuntime",
    "Microsoft.ML.OnnxRuntime.Managed",
})
SKIPPED_TOP_LEVEL_DIRS = frozenset({"ThirdParty"})
SKIPPED_FILES = frozenset({"LICENSE", "THIRD-PARTY-NOTICES.md"})


def _extract_deps_versions(deps_path: Path) -> dict[str, str]:
    data = json.loads(deps_path.read_text(encoding="utf-8"))
    versions: dict[str, str] = {}
    for target_libs in data.get("targets", {}).values():
        if not isinstance(target_libs, dict):
            continue
        for key in target_libs:
            if "/" not in key:
                continue
            name, version = key.split("/", 1)
            versions[name] = version
    return versions


def _validate_deps_compatibility(app_payload: Path, mcp_publish: Path) -> None:
    app_deps = app_payload / "Libzora.deps.json"
    mcp_deps = mcp_publish / "Libzora.McpServer.deps.json"
    if not (app_deps.is_file() and mcp_deps.is_file()):
        return
    app_versions = _extract_deps_versions(app_deps)
    mcp_versions = _extract_deps_versions(mcp_deps)
    for name in sorted(set(app_versions) & set(mcp_versions)):
        if app_versions[name] != mcp_versions[name] and name not in ALLOWED_VERSION_DIFFERENCE_PACKAGES:
            raise ValueError(
                f"Conflicting dependency version for {name}: "
                f"app={app_versions[name]}, mcp={mcp_versions[name]}"
            )


def _same_entry(src: Path, target: Path) -> bool:
    if src.is_symlink() or target.is_symlink():
        return src.is_symlink() and target.is_symlink() and os.readlink(src) == os.readlink(target)
    if src.is_file() and target.is_file():
        return filecmp.cmp(src, target, shallow=False)
    return False


def merge_mcp_payload(app_payload_dir: Path, mcp_publish_dir: Path) -> dict[str, int]:
    """Merge unique MCP files into app_payload_dir and keep mcp/Libzora.McpServer symlink."""
    app_payload = Path(app_payload_dir)
    mcp_publish = Path(mcp_publish_dir)
    if not app_payload.is_dir():
        raise ValueError(f"Desktop payload directory does not exist: {app_payload}")
    if not (mcp_publish / "Libzora.McpServer").is_file():
        raise ValueError(f"Published MCP output does not contain Libzora.McpServer: {mcp_publish}")

    _validate_deps_compatibility(app_payload, mcp_publish)

    added_files = 0
    deduplicated_files = 0
    deduplicated_bytes = 0

    for root, dirnames, filenames in os.walk(mcp_publish):
        dirnames[:] = sorted(d for d in dirnames if d not in SKIPPED_TOP_LEVEL_DIRS)
        root_path = Path(root)
        rel_dir = root_path.relative_to(mcp_publish)
        for filename in sorted(filenames):
            if filename in SKIPPED_FILES:
                continue
            src = root_path / filename
            rel = (rel_dir / filename).as_posix() if rel_dir != Path(".") else filename
            target = app_payload / rel
            if not target.exists() and not target.is_symlink():
                target.parent.mkdir(parents=True, exist_ok=True)
                if src.is_symlink():
                    os.symlink(os.readlink(src), target)
                else:
                    shutil.copy2(src, target)
                added_files += 1
            elif _same_entry(src, target) or rel in ALLOWED_APP_PRECEDENCE_FILES:
                deduplicated_files += 1
                if not src.is_symlink():
                    deduplicated_bytes += src.stat().st_size
            else:
                raise ValueError(f"Conflicting file between desktop and MCP payloads: {rel}")

    mcp_executable = app_payload / "Libzora.McpServer"
    if not mcp_executable.is_file():
        raise ValueError(f"Merged payload does not contain Libzora.McpServer: {app_payload}")
    mcp_executable.chmod(0o755)

    compat_dir = app_payload / "mcp"
    if compat_dir.is_symlink() or compat_dir.is_file():
        compat_dir.unlink()
    elif compat_dir.is_dir():
        shutil.rmtree(compat_dir)
    compat_dir.mkdir(parents=True, exist_ok=True)
    os.symlink("../Libzora.McpServer", compat_dir / "Libzora.McpServer")

    return {
        "added_files": added_files,
        "deduplicated_files": deduplicated_files,
        "deduplicated_bytes": deduplicated_bytes,
    }


def main(argv: list[str]) -> int:
    if len(argv) != 3:
        sys.stderr.write("Usage: merge-mcp-payload.py APP_PAYLOAD_DIR MCP_PUBLISH_DIR\n")
        return 2
    app_payload = Path(argv[1])
    mcp_publish = Path(argv[2])
    stats = merge_mcp_payload(app_payload, mcp_publish)
    saved_mb = stats["deduplicated_bytes"] / (1024 * 1024)
    print(
        f"Merged MCP server into {app_payload}: "
        f"added {stats['added_files']} files, "
        f"deduplicated {stats['deduplicated_files']} files ({saved_mb:.1f} MB saved)."
    )
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main(sys.argv))
    except (OSError, ValueError) as error:
        sys.exit(f"MCP payload merge: {error}")
