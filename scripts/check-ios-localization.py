#!/usr/bin/env python3
"""Check iOS UI translation coverage and positional formatting contracts."""
from __future__ import annotations

import argparse
from collections import Counter
from dataclasses import dataclass
import json
from pathlib import Path
import re
import xml.etree.ElementTree as ET

HAN = re.compile(r"[㐀-鿿]")
PLACEHOLDER = re.compile(r"(?<!\{)\{([0-9]+)(?:,[+-]?[0-9]+)?(?::[^{}]+)?\}(?!\})")
# These are content/data identifiers, not interface labels. Language options
# deliberately use their own names so they can be found in either language.
VERBATIM = {"京华老宋体", "简体中文", "繁體中文", "日本語"}
TARGET_LANGUAGES = ("en-US", "zh-Hant", "ja-JP", "de-DE", "fr-FR", "ko-KR", "es-ES", "it-IT", "pt-BR")
# AGENTS.md: maintain zh-CN source, English and Traditional Chinese during development.
# New languages are strict until explicitly deferred. Existing translations are always checked.
DEFERRED_LANGUAGES = {"ja-JP", "de-DE", "fr-FR", "ko-KR", "es-ES", "it-IT", "pt-BR"}
ALLOW_HAN_LANGUAGES = {"zh-Hant", "ja-JP"}


@dataclass
class SwiftString:
    start: int
    end: int
    source: str
    arguments: list[str]
    localized: bool


def swift_strings(text: str) -> list[SwiftString]:
    """Read strings without mistaking comments or nested interpolations for UI."""
    result: list[SwiftString] = []

    def comment(index: int) -> int:
        if text.startswith("//", index):
            end = text.find("\n", index)
            return len(text) if end < 0 else end
        if text.startswith("/*", index):
            depth = 1
            index += 2
            while index < len(text) and depth:
                if text.startswith("/*", index):
                    depth += 1
                    index += 2
                elif text.startswith("*/", index):
                    depth -= 1
                    index += 2
                else:
                    index += 1
            return index
        return index

    def expression(index: int) -> tuple[str, int]:
        start, depth = index, 1
        while index < len(text):
            skipped = comment(index)
            if skipped != index:
                index = skipped
                continue
            if text[index] == '"':
                value, index = string(index)
                # A string inside an interpolation is only interface text when
                # it is an argument to L(), for example "\(L("代码"))". Keep it
                # here so nested localization cannot hide from the check.
                if value.localized:
                    result.append(value)
                continue
            if text[index] == "(":
                depth += 1
            elif text[index] == ")":
                depth -= 1
                if depth == 0:
                    return text[start:index], index + 1
            index += 1
        raise ValueError("Unterminated Swift interpolation")

    def string(start: int) -> tuple[SwiftString, int]:
        delimiter = '"""' if text.startswith('"""', start) else '"'
        index = start + len(delimiter)
        parts: list[str] = []
        arguments: list[str] = []
        while index < len(text):
            if text.startswith(delimiter, index):
                end = index + len(delimiter)
                raw = "".join(parts)
                # Keep source spelling for keys; decode Swift's ordinary escapes.
                source = re.sub(r"\\([\\\"nrt])", lambda match: {
                    "\\": "\\", '"': '"', "n": "\n", "r": "\r", "t": "\t"
                }[match[1]], raw)
                localized = re.search(r"\bL\(\s*$", text[max(0, start - 20):start]) is not None
                return SwiftString(start, end, source, arguments, localized), end
            if text.startswith("\\(", index):
                value, index = expression(index + 2)
                parts.append("{" + str(len(arguments)) + "}")
                arguments.append(value)
            elif text[index] == "\\" and index + 1 < len(text):
                parts.append(text[index:index + 2])
                index += 2
            else:
                parts.append(text[index])
                index += 1
        raise ValueError("Unterminated Swift string")

    index = 0
    while index < len(text):
        skipped = comment(index)
        if skipped != index:
            index = skipped
        elif text[index] == '"':
            value, index = string(index)
            result.append(value)
        else:
            index += 1
    return result


def valid_placeholders(source: str, translated: str) -> bool:
    for text in (source, translated):
        remainder = PLACEHOLDER.sub("", text).replace("{{", "").replace("}}", "")
        if "{" in remainder or "}" in remainder:
            return False
    return Counter(PLACEHOLDER.findall(source)) == Counter(PLACEHOLDER.findall(translated))


def mobile_catalog(path: Path, language: str) -> dict[str, str]:
    """Validate each file before merging: a later override must not hide broken data."""
    def unique(pairs: list[tuple[str, str]]) -> dict[str, str]:
        entries = dict(pairs)
        if len(entries) != len(pairs):
            raise ValueError("duplicate catalog key")
        return entries

    entries = json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=unique)
    if not isinstance(entries, dict) or not entries:
        raise ValueError("expected a non-empty catalog object")
    for source, value in entries.items():
        if not source.strip() or not isinstance(value, str) or not value.strip():
            raise ValueError(f"empty or invalid entry: {source!r}")
        if not valid_placeholders(source, value):
            raise ValueError(f"formatting arguments differ: {source!r}")
        if language not in ALLOW_HAN_LANGUAGES and HAN.search(value) and source not in VERBATIM:
            raise ValueError(f"translation still contains Han characters: {source!r}")
    return entries


def catalogs(root: Path) -> dict[str, dict[str, str]]:
    namespace = "{http://schemas.microsoft.com/winfx/2006/xaml}"

    def shared(language: str) -> dict[str, str]:
        path = root / "src/Libzora.App/Resources" / ("Strings." + language + ".axaml")
        return {element.attrib[namespace + "Key"]: element.text or ""
                for element in ET.parse(path).getroot().findall(namespace + "String")}

    chinese, english = shared("zh-CN"), shared("en-US")
    shared_english: dict[str, str] = {}
    for key in sorted(chinese):
        if key in english:
            shared_english.setdefault(chinese[key], english[key])

    localization_dir = root / "src/Libzora.Mobile/Localization"
    result: dict[str, dict[str, str]] = {}
    for language in TARGET_LANGUAGES:
        values: dict[str, str] = dict(shared_english) if language == "en-US" else {}
        primary = localization_dir / f"Strings.{language}.json"
        if not primary.is_file():
            raise ValueError(f"missing catalog: {primary.name}")
        for path in sorted(localization_dir.glob(f"*.{language}.json")):
            try:
                values.update(mobile_catalog(path, language))
            except ValueError as error:
                raise ValueError(f"{path.name}: {error}") from error
        result[language] = values
    return result


def check(root: Path, strict: bool = False) -> int:
    try:
        by_language = catalogs(root)
    except (OSError, ValueError, ET.ParseError) as error:
        print(f"Invalid localization catalog: {error}")
        return 1
    fallbacks: Counter[str] = Counter()
    english = by_language["en-US"]
    failures: list[str] = []
    keys: set[str] = set()
    count = 0
    for path in sorted((root / "src/Libzora.Mobile.iOS/NativeUI").glob("*.swift")):
        text = path.read_text(encoding="utf-8")
        for value in swift_strings(text):
            if (not HAN.search(value.source) or value.source in VERBATIM
                    # Existing reader automation IDs are stable data keys,
                    # even when their historical suffix is Chinese.
                    or value.source.startswith("reader.")):
                continue
            line = text.count("\n", 0, value.start) + 1
            location = f"{path.relative_to(root)}:{line}"
            if not value.localized:
                failures.append(f"{location}: UI string is not localized: {value.source!r}")
                continue
            keys.add(value.source)
            count += 1
            if value.source not in english:
                failures.append(f"{location}: missing English translation: {value.source!r}")
    backend_count = 0
    backend_paths = list((root / "src/Libzora.Mobile.iOS").glob("IOSNativeFrontend*.cs"))
    backend_paths += list((root / "src/Libzora.Mobile/Views").glob("ReaderPage*.cs"))
    backend_paths += list((root / "src/Libzora.Mobile/Views").glob("AccountPage*.cs"))
    backend_paths += list((root / "src/Libzora.Mobile/Views").glob("SyncSettingsPage*.cs"))
    for path in sorted(backend_paths):
        text = path.read_text(encoding="utf-8")
        for match in re.finditer(r'\bUiText\.Get\(\s*("(?:[^"\\]|\\.)*")', text):
            source = json.loads(match[1])
            if not HAN.search(source):
                continue
            keys.add(source)
            backend_count += 1
            if source not in english:
                line = text.count("\n", 0, match.start()) + 1
                failures.append(f"{path.relative_to(root)}:{line}: missing backend translation: {source!r}")
    for source in sorted(keys):
        # NativeLocalization.text and MobileUiTextCatalog.Translate both fall back
        # to English. Never fall back to the Chinese source for an absent English key.
        fallback = english.get(source, "")
        can_fallback = (bool(fallback.strip()) and valid_placeholders(source, fallback)
                        and (source in VERBATIM or not HAN.search(fallback)))
        for language in TARGET_LANGUAGES:
            values = by_language[language]
            if source not in values:
                if not strict and language in DEFERRED_LANGUAGES and can_fallback:
                    fallbacks[language] += 1
                    continue
                failures.append(f"[{language}] missing translation: {source!r}")
                continue
            translated = values[source]
            if not translated.strip():
                failures.append(f"[{language}] empty translation: {source!r}")
            if language not in ALLOW_HAN_LANGUAGES and HAN.search(translated) and source not in VERBATIM:
                failures.append(f"[{language}] translation still contains Han characters: {source!r}: {translated!r}")
            if not valid_placeholders(source, translated):
                failures.append(f"[{language}] formatting arguments differ: {source!r}: {translated!r}")
    for language, count_missing in sorted(fallbacks.items()):
        print(f"[{language}] {count_missing} missing translations using English fallback (run --strict for details)")
    for failure in failures:
        print(failure)
    print(f"iOS UI localization ({len(TARGET_LANGUAGES)} target languages): {count} native and {backend_count} backend occurrences, {len(keys)} source keys; {len(failures)} errors")
    return int(bool(failures))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[1])
    parser.add_argument("--strict", action="store_true", help="require all translations for stable release validation")
    args = parser.parse_args()
    return check(args.root.resolve(), args.strict)


if __name__ == "__main__":
    raise SystemExit(main())
