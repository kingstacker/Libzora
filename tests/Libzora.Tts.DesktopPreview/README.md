# Offline desktop TTS preview

This macOS-only fixture opens the production Libzora App, MainWindow and EPUB
reader in a real native window. Each launch creates a new temporary library and
imports synthetic text. Successful playback uses generated silent WAV files
through the production `MacOSTtsAudioPlayer` (AVFoundation), not a mocked player.
It does not install an application, access the maintainer's library, read real
credentials, or send book text to a service.

```sh
dotnet build tests/Libzora.Tts.DesktopPreview/Libzora.Tts.DesktopPreview.csproj -nodeReuse:false
# Run the apphost directly so macOS UI initialization stays on the main thread.
tests/Libzora.Tts.DesktopPreview/bin/Debug/net10.0/Libzora.Tts.DesktopPreview success zh-CN Classic
tests/Libzora.Tts.DesktopPreview/bin/Debug/net10.0/Libzora.Tts.DesktopPreview missing-key en-US Ink
# Other reader paper themes: Beige and Green.
```

After `READY` appears in stdout, click the reader toolbar's speaker button.
`success` must enter Playing without a settings popup; the highlight and playback
wheel are visible. `missing-key` selects the production Fish Audio engine after
opening the reader, and its local availability check fails on the absent key,
before an HTTP request is created. The bottom-center error capsule appears for
eight seconds, supports the close button, and the speaker button remains idle.
Clicking again retries directly; only the secondary context/MENU settings
entrances open playback settings.

The fixture disables automatic updates, device connection and network access at
startup. The missing-key scenario enables the network permission in memory only
so the provider reports the missing key instead of the earlier network-disabled
check; it never provisions a key or synthesizes remote audio. Do not add a real
key to this fixture. The temporary root and state transitions are printed to
stdout, and data is left in that temporary root for inspection.
