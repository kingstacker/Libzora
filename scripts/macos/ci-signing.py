#!/usr/bin/env python3
"""Configure and remove ephemeral Apple signing credentials on an Actions runner."""

import base64
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import subprocess
import sys

REQUIRED_SECRETS = (
    "APPLE_CERTIFICATE_P12_BASE64",
    "APPLE_CERTIFICATE_PASSWORD",
    "APPLE_NOTARY_KEY_BASE64",
    "APPLE_NOTARY_KEY_ID",
    "APPLE_NOTARY_ISSUER",
)
PROFILE_SECRET = "APPLE_ICLOUD_PROVISIONING_PROFILE_BASE64"


def run_security(*arguments):
    result = subprocess.run(["security", *arguments], capture_output=True, text=True)
    if result.returncode:
        raise ValueError(f"security {arguments[0]} failed with exit code {result.returncode}.")
    return result.stdout


def cleanup(directory):
    errors = []
    saved_list = directory / "keychain-list.json"
    if saved_list.exists():
        try:
            run_security("list-keychains", "-d", "user", "-s", *json.loads(saved_list.read_text()))
        except (OSError, ValueError) as error:
            errors.append(str(error))
    keychain = directory / "signing.keychain-db"
    if keychain.exists():
        try:
            run_security("delete-keychain", str(keychain))
        except (OSError, ValueError) as error:
            errors.append(str(error))
    if directory.exists():
        shutil.rmtree(directory)
    if errors:
        raise ValueError("Credential cleanup failed: " + ", ".join(errors))


def configure(directory, *, components=False):
    if os.environ.get("GITHUB_EVENT_NAME") not in ("push", "workflow_dispatch"):
        raise ValueError("Apple signing is restricted to maintainer release events.")
    ref = os.environ.get("GITHUB_REF", "")
    if ref not in ("refs/heads/dev", "refs/heads/master") and not re.fullmatch(r"refs/tags/v\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", ref):
        raise ValueError("Run signed releases from dev, master, or a version tag.")
    if components and (ref != 'refs/heads/dev' or os.environ.get('GITHUB_EVENT_NAME') != 'workflow_dispatch'):
        raise ValueError('Component signing requires an explicit dev dispatch.')
    required = REQUIRED_SECRETS if components else (*REQUIRED_SECRETS, PROFILE_SECRET)
    missing = [name for name in required if not os.environ.get(name)]
    if missing:
        raise ValueError("Missing Apple Actions Secrets: " + ", ".join(missing))
    key_id = os.environ["APPLE_NOTARY_KEY_ID"]
    issuer = os.environ["APPLE_NOTARY_ISSUER"]
    if not re.fullmatch(r"[A-Z0-9]{10}", key_id) or not re.fullmatch(r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", issuer):
        raise ValueError("Invalid App Store Connect Key ID or Issuer ID.")

    directory.mkdir(mode=0o700)
    original_keychains = shlex.split(run_security("list-keychains", "-d", "user"))
    (directory / "keychain-list.json").write_text(json.dumps(original_keychains))
    certificate = directory / "certificate.p12"
    notary_key = directory / f"AuthKey_{key_id}.p8"
    profile = directory / "icloud.provisionprofile"
    for name, path in (
        ("APPLE_CERTIFICATE_P12_BASE64", certificate),
        ("APPLE_NOTARY_KEY_BASE64", notary_key),
        (PROFILE_SECRET, profile),
    ):
        if components and name == PROFILE_SECRET:
            continue
        try:
            payload = base64.b64decode("".join(os.environ[name].split()), validate=True)
        except ValueError:
            raise ValueError(f"{name} must contain valid Base64.") from None
        path.write_bytes(payload)
        path.chmod(0o600)

    keychain = directory / "signing.keychain-db"
    password = os.urandom(24).hex()
    run_security("create-keychain", "-p", password, str(keychain))
    run_security("set-keychain-settings", "-lut", "21600", str(keychain))
    run_security("unlock-keychain", "-p", password, str(keychain))
    run_security("import", str(certificate), "-k", str(keychain),
                 "-P", os.environ["APPLE_CERTIFICATE_PASSWORD"],
                 "-T", "/usr/bin/codesign", "-T", "/usr/bin/security")
    certificate.unlink()
    run_security("list-keychains", "-d", "user", "-s", str(keychain), *original_keychains)
    run_security("set-key-partition-list", "-S", "apple-tool:,apple:,codesign:",
                 "-s", "-k", password, str(keychain))
    identities = run_security("find-identity", "-v", "-p", "codesigning", str(keychain))
    selection = subprocess.run(
        [sys.executable, "-I", str(Path(__file__).with_name("actions-build.py")),
         "identity", os.environ.get("APPLE_SIGNING_IDENTITY", "")],
        input=identities, capture_output=True, text=True,
    )
    if selection.returncode:
        raise ValueError("Select one valid Developer ID Application identity in the uploaded certificate.")
    identity, display_name = selection.stdout.strip().split(" ", 1)
    team = re.search(r"\(([A-Z0-9]{10})\)$", display_name)
    if not team:
        raise ValueError("The Developer ID identity has no valid Team ID.")

    authentication = subprocess.run(
        ["xcrun", "notarytool", "history", "--key", str(notary_key),
         "--key-id", key_id, "--issuer", issuer, "--output-format", "json"],
        capture_output=True, text=True,
    )
    if authentication.returncode:
        raise ValueError("Apple notarization authentication failed. Check the API key and its Developer role.")

    environment = {
        "APPLE_SIGNING_IDENTITY": identity,
        "APPLE_SIGNING_KEYCHAIN": str(keychain),
        "APPLE_TEAM_ID": team[1],
        "APPLE_NOTARY_KEY_PATH": str(notary_key),
        "APPLE_NOTARY_KEY_ID": key_id,
        "APPLE_NOTARY_ISSUER": issuer,
        "APPLE_REQUIRE_NOTARIZATION": "1",
        "APPLE_NOTARY_RESULTS_DIR": str(Path(os.environ["RUNNER_TEMP"]) / "libzora-notary-results"),
    }
    if not components:
        environment.update(APPLE_ICLOUD_PROVISIONING_PROFILE=str(profile), APPLE_REQUIRE_ICLOUD="1")
    with Path(os.environ["GITHUB_ENV"]).open("a") as stream:
        for name, value in environment.items():
            if "\n" in value or "\r" in value:
                raise ValueError("Invalid line break in Actions environment value.")
            stream.write(f"{name}={value}\n")
    print("Configured Developer ID signing and Apple notarization.")


def main():
    if sys.platform != "darwin" or not os.environ.get("RUNNER_TEMP"):
        raise ValueError("This command requires a macOS Actions runner.")
    directory = Path(os.environ["RUNNER_TEMP"]) / "libzora-apple-signing"
    if sys.argv[1:] == ["cleanup"]:
        cleanup(directory)
        return
    if sys.argv[1:] not in ([], ["components"]):
        raise ValueError("Usage: ci-signing.py [components|cleanup]")
    os.umask(0o077)
    try:
        configure(directory, components=sys.argv[1:] == ["components"])
    except Exception:
        cleanup(directory)
        raise


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError) as error:
        sys.exit(f"Apple CI signing: {error}")
