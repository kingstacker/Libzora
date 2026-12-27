#!/usr/bin/env python3
"""Offline Beta contract check against an explicitly supplied server checkout; no secrets or network."""
import argparse
import hashlib
import json
from pathlib import Path
import re

ROOT = Path(__file__).resolve().parents[1]


def extract(root, path, pattern):
    match = re.search(pattern, (root / path).read_text(encoding="utf-8"))
    if not match:
        raise ValueError(f"Missing contract in {path}")
    return match.group(1)


def check(client, server, bindings=None):
    account = extract(client, "src/Libzora.Core/AccountServerEndpoints.cs",
                      r'AppleStoreKitSandboxServerUrl = "https://([^"/]+)"')
    host = extract(server, "src/Libzora.Server/OfficialCloud/OfficialCloudStorageOptions.cs",
                   r'SandboxHost = "([^"]+)"')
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
                     r'BetaR2BucketSha256 = "([^"]+)"')
    server_bucket = extract(server, "src/Libzora.Server/FullBetaProfile.cs", r'Bucket = "([^"]+)"')
    edge_worker, edge_account = mode[1], mode[2]
    if bindings is not None:
        # Only resolve known server template values. Never replace a conflicting deployed value.
        def resolve(value, template, key):
            if value != template:
                return value
            if not isinstance(bindings, dict) or not isinstance(bindings.get(key), str):
                raise ValueError(f"Missing server binding for {key}")
            return bindings[key]
        host, edge_account = (resolve(v, "sandbox.example.invalid", "account_host") for v in (host, edge_account))
        server_worker, edge_worker = (resolve(v, "uploads-beta.example.invalid", "worker_host")
                                      for v in (server_worker, edge_worker))
        server_bucket = resolve(server_bucket, "example-r2-direct-beta", "r2_bucket")
    errors = []
    if len({account, host, native, native_buyout, edge_account}) != 1:
        errors.append("Beta account origins disagree")
    if len({worker, server_worker, edge_worker}) != 1:
        errors.append("Beta upload origins disagree")
    if bucket.lower() != hashlib.sha256(server_bucket.encode("utf-8")).hexdigest():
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
    parser.add_argument("--server-bindings", type=Path, help="Resolve placeholders in an unconfigured server checkout offline")
    args = parser.parse_args()
    try:
        bindings = json.loads(args.server_bindings.read_text(encoding="utf-8")) if args.server_bindings else None
        errors = check(ROOT, args.server_root, bindings)
    except (json.JSONDecodeError, UnicodeError):
        print("Invalid server bindings or checkout encoding")
        return 1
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
