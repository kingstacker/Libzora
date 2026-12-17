#!/usr/bin/env python3
"""Offline Beta contract check against an explicitly supplied server checkout; no secrets or network."""
import argparse
from pathlib import Path
import re

ROOT = Path(__file__).resolve().parents[1]


def extract(root, path, pattern):
    match = re.search(pattern, (root / path).read_text(encoding="utf-8"))
    if not match:
        raise ValueError(f"Missing contract in {path}")
    return match.group(1)


def check(client, server):
    account = extract(client, "src/Libzora.Core/AccountServerEndpoints.cs",
                      r'AppleStoreKitSandboxServerUrl = "https://([^"/]+)"')
    host = extract(server, "src/Libzora.Server/OfficialCloud/OfficialCloudStorageOptions.cs",
                   r'SandboxHost = "([^"]+)"')
    control = extract(client, "src/Libzora.Infrastructure/OfficialCloudEndpoints.cs",
                      r'Control\(bool sandbox\).*?sandbox \? "https://([^"/]+)"')
    native = extract(client, "src/Libzora.Mobile.iOS/NativeUI/NativeCloudStoreKitPolicy.swift",
                     r'scope.serverUrl == "https://([^"/]+)"')
    native_buyout = extract(client, "src/Libzora.Mobile.iOS/NativeUI/NativeStoreKitPolicy.swift",
                            r'case "https://([^"/]+)": return environment == "sandbox"')
    worker = extract(client, "src/Libzora.Infrastructure/OfficialCloudEndpoints.cs",
                     r'Worker\(bool sandbox\).*?sandbox \? "([^"]+)"')
    server_worker = extract(server, "src/Libzora.Server/FullBetaProfile.cs",
                            r'Worker = "https://([^"/]+)/v1/parts"')
    edge = (server / "workers/official-cloud-ingress/index.mjs").read_text(encoding="utf-8")
    mode = re.search(r'beta: Object.freeze\(\{ upload: "https://([^"/]+)", control: "https://([^"/]+)"', edge)
    if not mode:
        raise ValueError("Missing Beta Worker deployment contract")
    bucket = extract(client, "src/Libzora.Infrastructure/OfficialCloudEndpoints.cs",
                     r'SandboxR2Bucket = "([^"]+)"')
    server_bucket = extract(server, "src/Libzora.Server/FullBetaProfile.cs", r'Bucket = "([^"]+)"')
    errors = []
    if len({account, host, control, native, native_buyout, mode[2]}) != 1:
        errors.append("Beta account origins disagree")
    if len({worker, server_worker, mode[1]}) != 1:
        errors.append("Beta upload origins disagree")
    if bucket != server_bucket:
        errors.append("Beta read bucket disagrees with server")
    headers = {"X-Libzora-StoreKit-Transaction-Id", "X-Libzora-StoreKit-Transaction-State"}
    for root, path in [(client, "src/Libzora.Infrastructure/AccountService.StoreKit.cs"),
                       (server, "src/Libzora.Server/StoreKit.cs")]:
        text = (root / path).read_text(encoding="utf-8")
        if not all('"' + name + '"' in text for name in headers):
            errors.append(f"Missing authenticated receipt headers in {path}")
    return errors


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server-root", required=True, type=Path)
    args = parser.parse_args()
    try:
        errors = check(ROOT, args.server_root)
    except (OSError, ValueError) as error:
        # Never echo supplied paths or endpoint/private binding values.
        print(str(error) if isinstance(error, ValueError) else "Could not read the explicit contract checkouts")
        return 1
    for error in errors:
        print(error)
    print(f"Beta purchase/cloud contracts: {len(errors)} errors; production Worker is not checked")
    return int(bool(errors))


if __name__ == "__main__":
    raise SystemExit(main())
