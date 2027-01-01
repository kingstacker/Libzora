#!/usr/bin/env python3
"""Check the native iOS frontend's Swift arguments without Xcode or signing."""
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[2] / "src/Libzora.Mobile.iOS/NativeUI/build-native-ui.sh"
CAPTURE_SWIFTC = '''
xcrun() {
    case "$3" in
        --show-sdk-path) print -r -- "/SDK/$2" ;;
        swiftc) print -rl -- "$@" ;;
        *) return 1 ;;
    esac
}
source "$@"
'''


@unittest.skipUnless(shutil.which("zsh"), "Native UI build requires zsh")
class IOSNativeUIBuildTests(unittest.TestCase):
    def test_swift_optimization_by_configuration(self):
        cases = (
            ("Release", "-Osize", "ios-arm64", "iphoneos", "arm64-apple-ios15.0"),
            ("Debug", "-Onone", "iossimulator-arm64", "iphonesimulator", "arm64-apple-ios15.0-simulator"),
            ("Custom", "-O", "iossimulator-x64", "iphonesimulator", "x86_64-apple-ios15.0-simulator"),
        )
        for configuration, optimization, rid, sdk, target in cases:
            with self.subTest(configuration=configuration), tempfile.TemporaryDirectory() as output:
                result = subprocess.run(
                    ["zsh", "-fc", CAPTURE_SWIFTC, "zsh", str(SCRIPT), rid, output,
                     configuration, "true", "true"],
                    check=True, text=True, stdout=subprocess.PIPE,
                )
                args = result.stdout.splitlines()
                self.assertEqual([optimization], [arg for arg in args if arg.startswith("-O")])
                self.assertEqual(target, args[args.index("-target") + 1])
                self.assertEqual(f"/SDK/{sdk}", args[args.index("-sdk") + 1])
                self.assertIn("-static", args)
                defines = [args[i + 1] for i, arg in enumerate(args) if arg == "-D"]
                self.assertIn("LIBZORA_ENABLE_ACCOUNT_UI", defines)
                self.assertIn("LIBZORA_ENABLE_APPLE_SIGNIN", defines)
                self.assertEqual(configuration == "Debug", "DEBUG" in defines)
                if configuration == "Debug":
                    self.assertIn("-g", args)


if __name__ == "__main__":
    unittest.main()
