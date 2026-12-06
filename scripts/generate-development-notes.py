#!/usr/bin/env python3
"""Generate bilingual development notes since the latest published stable release."""

import argparse
from pathlib import Path
import re


UNRELEASED = re.compile(r"^##\s+\[?(?:Unreleased|未发布)\]?\s*$", re.IGNORECASE)
VERSION = re.compile(r"^##\s+\[?v?(\d+\.\d+\.\d+)\]?(?:\s|$)")
NEXT_HEADING = re.compile(r"^##\s+")
EMPTY_LINE = re.compile(r"^\s*(?:#{1,6}(?:\s+.*)?|<!--.*-->)?\s*$")
STABLE_TAG = re.compile(r"^v?(\d+\.\d+\.\d+)$")


def sections_since_stable(path: Path, stable_version: str) -> list[tuple[str, str]]:
    lines = path.read_text(encoding="utf-8").splitlines()
    unreleased = [index for index, line in enumerate(lines) if UNRELEASED.fullmatch(line)]
    if len(unreleased) != 1:
        raise ValueError(f"Expected exactly one unreleased heading in {path}")
    start = unreleased[0]
    sections = []
    seen_versions = set()
    current = start
    while current < len(lines):
        heading = lines[current]
        version_match = VERSION.match(heading)
        if version_match:
            version = version_match.group(1)
            if version in seen_versions:
                raise ValueError(f"Duplicate version {version} in {path}")
            seen_versions.add(version)
            if version == stable_version:
                return sections
        elif current != start:
            raise ValueError(f"Unexpected changelog heading before stable version in {path}: {heading}")
        else:
            version = "unreleased"
        end = next((index for index in range(current + 1, len(lines))
                    if NEXT_HEADING.match(lines[index])), len(lines))
        content_lines = lines[current + 1:end]
        content = "\n".join(content_lines).strip()
        if not any(not EMPTY_LINE.fullmatch(line) for line in content_lines):
            content = ""
        sections.append((version, content))
        current = end
    raise ValueError(f"Latest stable version {stable_version} is missing after the unreleased section in {path}")


def generate(chinese_path: Path, english_path: Path, output_dir: Path, stable_tag: str) -> None:
    match = STABLE_TAG.fullmatch(stable_tag)
    if not match:
        raise ValueError(f"Invalid stable release tag: {stable_tag}")
    chinese_sections = sections_since_stable(chinese_path, match.group(1))
    english_sections = sections_since_stable(english_path, match.group(1))
    if [version for version, _ in chinese_sections] != [version for version, _ in english_sections]:
        raise ValueError("Chinese and English changelog versions do not match")

    chinese_parts = []
    english_parts = []
    for (version, chinese), (_, english) in zip(chinese_sections, english_sections):
        if bool(chinese) != bool(english):
            raise ValueError(f"Release notes for {version} must be present in both languages or neither")
        if not chinese:
            continue
        title = "" if version == "unreleased" else f"## {version}\n\n"
        chinese_parts.append(title + chinese)
        english_parts.append(title + english)
    chinese = "\n\n".join(chinese_parts) or "本次开发版暂未提供更新说明。"
    english = "\n\n".join(english_parts) or "No release notes are available for this development build."

    combined = (
        "<!-- libzora-release-notes:zh-CN -->\n## 中文\n"
        f"{chinese}\n\n"
        "<!-- libzora-release-notes:en-US -->\n## English\n"
        f"{english}\n"
    )
    output_dir.mkdir(parents=True, exist_ok=True)
    for name, content in (
        ("libzora-development-release-notes.zh.md", chinese),
        ("libzora-development-release-notes.en.md", english),
        ("libzora-development-release-notes.md", combined),
    ):
        (output_dir / name).write_text(content.rstrip() + "\n", encoding="utf-8")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--chinese", type=Path, default=Path("CHANGELOG.md"))
    parser.add_argument("--english", type=Path, default=Path("CHANGELOG.en.md"))
    parser.add_argument("--stable-tag", required=True)
    parser.add_argument("--output-dir", type=Path, required=True)
    args = parser.parse_args()
    generate(args.chinese, args.english, args.output_dir, args.stable_tag)


if __name__ == "__main__":
    main()
