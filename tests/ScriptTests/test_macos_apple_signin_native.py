#!/usr/bin/env python3
"""Offline macOS bridge callback tests; no Apple sheet, profile or account."""
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
DRIVER = r'''
#import "LibzoraAppleSignIn.m"
#include <assert.h>
#include <stdlib.h>
#include <string.h>

static int calls;
static int lastStatus;
static int stateCalls;
static int lastState;
static void completed(int64_t request, int status, const char *user, const char *token, const char *code, const char *email, const char *name) {
    assert(request == 42);
    ++calls;
    lastStatus = status;
    if (status == 0) {
        assert(strcmp(user, "000123.fictional.user") == 0);
        assert(strcmp(token, "fictional.token") == 0);
        assert(strcmp(code, "fictional.code") == 0);
        assert(strcmp(email, "reader@example.invalid") == 0);
        assert(strcmp(name, "Reader") == 0);
    }
}
static void stateCompleted(int64_t request, int state) {
    assert(request == 44);
    ++stateCalls;
    lastState = state;
}
static LibzoraAppleRequest *fixture(void) {
    LibzoraAppleRequest *request = [LibzoraAppleRequest new];
    request.requestID = 42;
    request.callback = completed;
    return request;
}
static void unavailable(int64_t request, int status, const char *user, const char *token, const char *code, const char *email, const char *name) {
    assert(request == 43 && status == 3);
    assert(!user && !token && !code && !email && !name);
    assert(calls == 5);
    assert(stateCalls == 1 && lastState == 4);
    exit(0);
}
int main(void) {
    @autoreleasepool {
        // This test executable has no app entitlement. Native availability fails closed.
        assert(libzora_apple_signin_supported() == 0);
        ASAuthorizationController *controller = (ASAuthorizationController *)[NSObject new];
        LibzoraAppleRequest *request = fixture();
        requests = [NSMutableDictionary new];
        requests[@42] = request;
        [request finish:0 user:@"000123.fictional.user" token:@"fictional.token" code:@"fictional.code" email:@"reader@example.invalid" name:@"Reader"];
        assert(calls == 1 && lastStatus == 0 && requests.count == 0);
        [request finish:2 user:nil token:nil code:nil email:nil name:nil];
        assert(calls == 1); // Duplicate/late completion cannot send a second callback.

        request = fixture();
        [request authorizationController:controller didCompleteWithError:[NSError errorWithDomain:ASAuthorizationErrorDomain code:ASAuthorizationErrorCanceled userInfo:nil]];
        assert(calls == 2 && lastStatus == 1);
        [request authorizationController:controller didCompleteWithError:[NSError errorWithDomain:ASAuthorizationErrorDomain code:ASAuthorizationErrorFailed userInfo:nil]];
        assert(calls == 2);

        request = fixture();
        [request authorizationController:controller didCompleteWithError:[NSError errorWithDomain:ASAuthorizationErrorDomain code:ASAuthorizationErrorFailed userInfo:nil]];
        assert(calls == 3 && lastStatus == 2);
        request = fixture();
        [request authorizationController:controller didCompleteWithError:[NSError errorWithDomain:@"fictional.other.error" code:ASAuthorizationErrorCanceled userInfo:nil]];
        assert(calls == 4 && lastStatus == 2); // Only Apple's canceled error means cancellation.

        request = fixture();
        requests[@42] = request;
        libzora_apple_signin_cancel(42);
        libzora_apple_signin_cancel(42); // Duplicate cancellation is harmless.
        libzora_apple_observe_revocation(NULL);
        libzora_apple_credential_state(44, "000123.fictional.user", stateCompleted);
        libzora_apple_signin_start(43, "0123456789012345678901234567890123456789012345678901234567890123", unavailable);
        dispatch_main();
    }
}
'''


@unittest.skipUnless(sys.platform == "darwin" and shutil.which("xcrun"), "macOS and Xcode required")
class MacOSAppleSignInNativeTests(unittest.TestCase):
    def test_callback_cleanup_cancellation_and_missing_entitlement(self):
        with tempfile.TemporaryDirectory(prefix="libzora-apple-callback-tests-") as directory:
            directory = Path(directory)
            source = directory / "callbacks.m"
            executable = directory / "callbacks"
            source.write_text(DRIVER, encoding="utf-8")
            result = subprocess.run([
                "xcrun", "--sdk", "macosx", "clang", "-fobjc-arc", "-fblocks", "-Wall", "-Wextra", "-Werror",
                "-mmacosx-version-min=12.0", "-I", str(ROOT / "src/Libzora.Platform.MacOS/Apple"),
                str(source), "-framework", "AppKit", "-framework", "AuthenticationServices", "-framework", "Security",
                "-o", str(executable),
            ], text=True, capture_output=True, timeout=60)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            result = subprocess.run([str(executable)], text=True, capture_output=True, timeout=15)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
