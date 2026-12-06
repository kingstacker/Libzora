import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).with_name("generate-development-notes.py")


class DevelopmentNotesTests(unittest.TestCase):
    def run_generator(self, chinese: str, english: str):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        (root / "zh.md").write_text(chinese, encoding="utf-8")
        (root / "en.md").write_text(english, encoding="utf-8")
        output = root / "output"
        result = subprocess.run(
            [sys.executable, "-I", str(SCRIPT), "--chinese", str(root / "zh.md"),
             "--english", str(root / "en.md"), "--stable-tag", "v1.1.8", "--output-dir", str(output)],
            capture_output=True, text=True, check=False,
        )
        return result, output

    def test_cumulative_bilingual_notes_stop_before_stable_release(self):
        result, output = self.run_generator(
            "# 日志\n## 未发布\n\n### 修复\n\n- Kindle 连接\n- 其他修复\n\n## 1.1.8\n\n- 旧版内容\n",
            "# Log\n## Unreleased\n\n### Fixed\n\n- Kindle connection\n- Another fix\n\n## 1.1.8\n\n- Old release\n",
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        chinese = (output / "libzora-development-release-notes.zh.md").read_text(encoding="utf-8")
        english = (output / "libzora-development-release-notes.en.md").read_text(encoding="utf-8")
        combined = (output / "libzora-development-release-notes.md").read_text(encoding="utf-8")
        self.assertIn("Kindle 连接", chinese)
        self.assertIn("其他修复", chinese)
        self.assertNotIn("旧版内容", chinese)
        self.assertIn("Kindle connection", english)
        self.assertNotIn("Old release", english)
        self.assertIn("<!-- libzora-release-notes:zh-CN -->\n## 中文\n" + chinese.strip(), combined)
        self.assertIn("<!-- libzora-release-notes:en-US -->\n## English\n" + english.strip(), combined)

    def test_includes_version_prepared_but_not_yet_published(self):
        result, output = self.run_generator(
            "## 未发布\n- 新修复\n## 1.1.9 (2026-12-06)\n### 新增\n- 新功能\n## 1.1.8\n- 已发布\n",
            "## Unreleased\n- New fix\n## 1.1.9 (2026-12-06)\n### Added\n- New feature\n## 1.1.8\n- Published\n",
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        chinese = (output / "libzora-development-release-notes.zh.md").read_text(encoding="utf-8")
        english = (output / "libzora-development-release-notes.en.md").read_text(encoding="utf-8")
        self.assertIn("新修复", chinese)
        self.assertIn("新功能", chinese)
        self.assertNotIn("已发布", chinese)
        self.assertIn("New feature", english)
        self.assertNotIn("Published", english)

    def test_empty_sections_use_localized_fallback(self):
        result, output = self.run_generator("## 未发布\n\n## 1.1.8\n", "## Unreleased\n\n## 1.1.8\n")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("暂未提供更新说明", (output / "libzora-development-release-notes.zh.md").read_text(encoding="utf-8"))
        self.assertIn("No release notes", (output / "libzora-development-release-notes.en.md").read_text(encoding="utf-8"))

    def test_missing_or_one_sided_notes_fail_before_publishing(self):
        for chinese, english in (
            ("## 未发布\n- 修复\n## 1.1.8\n", "## Unreleased\n## 1.1.8\n"),
            ("## 1.1.8\n- 旧版\n", "## Unreleased\n- Fixed\n## 1.1.8\n"),
            ("## 未发布\n- 修复\n## 未发布\n- 其他\n## 1.1.8\n", "## Unreleased\n- Fixed\n## 1.1.8\n"),
            ("## 未发布\n- 修复\n## 1.1.9\n- 新功能\n## 1.1.8\n", "## Unreleased\n- Fixed\n## 1.1.8\n"),
            ("## 未发布\n- 修复\n## 1.0.0\n", "## Unreleased\n- Fixed\n## 1.0.0\n"),
        ):
            with self.subTest(chinese=chinese):
                result, output = self.run_generator(chinese, english)
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(output.exists())


if __name__ == "__main__":
    unittest.main()
