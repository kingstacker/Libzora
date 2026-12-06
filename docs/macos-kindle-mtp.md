# macOS Kindle MTP development and recovery

## Debug dependencies

A normal macOS Debug build now prepares the MTP libraries automatically:

```bash
dotnet build src/Libzora.Desktop.MacOS/Libzora.Desktop.MacOS.csproj -nodeReuse:false
```

The build target runs `scripts/prepare-macos-mtp-debug.sh`. It builds the pinned,
checksum-verified libmtp/libusb sources into `artifacts/macos-deps/<architecture>`,
applies the session-cleanup patch, copies architecture-matched dylibs next to the
Debug executable and signs those copies ad hoc. Debug publishing also copies the
dylibs. No binaries are checked into the repository. A populated source/build
cache avoids network access and recompilation on later builds.

The first build needs macOS Command Line Tools and access to the upstream source
archives. To supply the original archives without downloads, put
`libmtp-1.1.21.tar.gz` and `libusb-1.0.27.tar.bz2` in a directory and use:

```bash
LIBZORA_MTP_SOURCE_DIR=/path/to/source-archives \
  dotnet build src/Libzora.Desktop.MacOS/Libzora.Desktop.MacOS.csproj
```

To prepare another local output directory explicitly:

```bash
bash scripts/prepare-macos-mtp-debug.sh /path/to/output osx-arm64
# Use osx-x64 for Intel or an x64 .NET process.
```

`-p:PrepareMacOSMtpDependencies=false` is an explicit development opt-out, not the
default. If the native libraries are unavailable or cannot load, the application
logs the running architecture and searched paths, and the device page reports an
MTP component error instead of silently claiming no device is attached. A usable
mounted-volume reader remains available even when MTP is unavailable.

For replacement and LGPL corresponding-source requirements, see
[macOS MTP corresponding source](macos-mtp-corresponding-source.md).

## Why `libusb_claim_interface() = -3` can persist

On Darwin, libusb 1.0.27 maps IOKit's `kIOReturnExclusiveAccess` to
`LIBUSB_ERROR_ACCESS` (`-3`). This does not by itself mean filesystem permissions
or a need to run the app with sudo. Another process, a kernel driver, **or a
leaked handle in the same process** can own the interface.

The Kindle Scribe tested here exposes `1949:9981`, with a vendor-specific `MTP`
interface 0 and three endpoints. IORegistry showed no mass-storage driver beneath
that interface. An independent libusb probe returned `open=0`,
`kernel_driver_active=0`, `claim=0` and `release=0`. Chrome's device-level USB user
client was present, but did not prevent claiming the MTP interface.

The initial application failure was **GetDeviceInfo failing after the interface
and PTP session had already opened**. In upstream libmtp 1.1.21,
`LIBMTP_Open_Raw_Device_Uncached` freed only its C structs in that failure path,
without releasing the USB interface or handle. Later attempts in the same process
therefore received `-3` until unplugging or process exit. The bundled
`libmtp-session-cleanup.patch` uses the normal `LIBMTP_Release_Device` path there
and closes handles in the related USB/session-initialization failure branches.
The exact patch, its checksum and the build script are included with release
corresponding-source materials.

The service already serializes detection, scanning and transfers with one static
process-wide semaphore, and rechecks the cache after acquiring it. It does not
issue simultaneous native sessions. Failed probes are now cached for three
seconds, preserving the error instead of immediately retrying the same busy
interface. USB change notifications clear this backoff immediately. Successful
results retain the existing ten-second cache; early empty USB snapshots retain
the short 200 ms lifetime so a waking reader is not hidden for ten seconds.
Desktop launches use the existing single-instance guard; a second launch
activates the primary instance instead of creating another MTP session. Separate
external MTP applications can still contend, and receive an actionable unlock /
close-other-transfer-apps / reconnect hint rather than an empty device list.

## Unknown Scribe product ID

libmtp 1.1.21's device table does not contain `1949:9981`, but its generic
three-endpoint/interface-name probe recognizes this reader as MTP and enumerates
its storage and files successfully. The `UNKNOWN` line is informational, not a
rejection. No unproven Android quirks, kernel-driver detachment, PID spoofing or
PTP fallback are added. MTP already uses PTP transactions underneath; a camera/PTP
fallback would not resolve a claimed-interface leak. Driver detachment on macOS
can require elevated capture privileges and is unnecessary for the tested device.

## Deterministic real-device regression

Connect and unlock exactly one Kindle and close other MTP transfer apps. The
following opt-in native test reads storage but does not write device files:

```bash
bash tests/Libzora.Platform.Common.Tests/MtpNativeProbe/run-tests.sh \
  artifacts/macos-deps/x86_64/prefix
```

On Apple Silicon use the matching `arm64/prefix`. The fixture injects one timeout
for the first GetDeviceInfo write, before any bytes are sent to USB. It then opens
the same device two more times in the **same process** and reads storage.

| Library | First open (injected failure) | Second open | Third open |
| --- | --- | --- | --- |
| Original 1.1.21 | GetDeviceInfo failed | `claim_interface=-3` | `claim_interface=-3` |
| Bundled cleanup patch | GetDeviceInfo failed | success | success |

The managed concurrency/backoff/path regression suite is:

```bash
dotnet test tests/Libzora.Platform.Common.Tests/Libzora.Platform.Common.Tests.csproj \
  -nodeReuse:false
```

The native test is deliberately opt-in: the normal test suite does not access
USB hardware. Keep personal serial numbers, device book titles, app data and
screenshots outside committed test sources and logs.

To check that the built dylibs do not depend on the build machine, including a
negative fixture with a Homebrew dependency, run:

```bash
bash tests/Libzora.Platform.Common.Tests/MtpNativeProbe/test-portable-dependencies.sh \
  artifacts/macos-deps/x86_64/prefix
```

Use the matching `arm64/prefix` on Apple Silicon.
