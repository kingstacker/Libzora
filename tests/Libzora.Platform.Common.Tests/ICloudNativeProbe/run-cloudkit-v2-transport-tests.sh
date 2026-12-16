#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
work="$(mktemp -d)"
trap 'rm -f "$work/CloudKitV2TransportFakeTests"; rmdir "$work"' EXIT
source=../../../src/Libzora.Platform.Common/Apple/CloudKitV2AtomicTransport.swift
writer=../../../src/Libzora.Platform.Common/Apple/CloudKitV2BookWriter.swift
outbox=../../../src/Libzora.Platform.Common/Apple/CloudKitV2ImportOutbox.swift
staged=../../../src/Libzora.Platform.Common/Apple/CloudKitV2StagedImport.swift
enrollment=../../../src/Libzora.Platform.Common/Apple/CloudKitV2Enrollment.swift
xcrun --sdk macosx swiftc "$source" "$writer" "$outbox" "$staged" "$enrollment" CloudKitV2TransportFakeTests.swift -o "$work/CloudKitV2TransportFakeTests"
"$work/CloudKitV2TransportFakeTests"
sdk="$(xcrun --sdk iphoneos --show-sdk-path)"
xcrun --sdk iphoneos swiftc -sdk "$sdk" -target arm64-apple-ios16.0 -typecheck "$source" "$writer" "$outbox" "$staged" "$enrollment"
