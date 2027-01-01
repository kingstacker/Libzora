# Libzora

[![Release](https://github.com/kingstacker/Libzora/actions/workflows/release.yml/badge.svg)](https://github.com/kingstacker/Libzora/actions/workflows/release.yml) [![Latest release](https://img.shields.io/github/v/release/kingstacker/Libzora)](https://github.com/kingstacker/Libzora/releases/latest)

[Official website](https://libzora.org)

[简体中文](README.zh-CN.md) · **English**

Libzora is an open-source ebook reader and Kindle manager. Organize your local library, read and annotate books, and sync with a Kindle over USB on your computer. You can also read and listen on iPhone and iPad.

![Libzora library on macOS with six public-domain books](website/assets/library-en.webp?v=20261116-public-domain)

<p align="center">
  <img src="docs/images/mobile/ios-preview-en.webp" width="668" alt="Libzora on iOS: reader, library, and reading companion" />
  <br />
  <sub>Some iOS screens are mockups. The beta may look different.</sub>
</p>

## Download and install

Choose a desktop package on the [download page](https://libzora.org/#downloads). [GitHub Releases](https://github.com/kingstacker/Libzora/releases) also lists release notes and checksums.

| Platform | Which build to choose |
| --- | --- |
| Windows | Windows 11 x64. Choose the installer (`.exe`) or portable package (`.zip`). Both include the runtime. |
| macOS | macOS 12 or later. Check **About This Mac** and choose the Apple Silicon or Intel DMG. |
| Linux | Use `.deb` on Debian or Ubuntu, or `.tar.gz` on other distributions. For 64-bit Intel/AMD, choose `amd64` (`.deb`) or `x64` (`.tar.gz`). For 64-bit ARM, choose `arm64`. |
| iPhone / iPad | Beta via TestFlight. No public download on the website yet. |
| Android | No public download yet. |

Local reading does not require Calibre. For formats that need it, choose the optional converter download in Settings or select your existing `ebook-convert` executable. KFX Input is included and can be installed locally. For problems with reading, conversion, or device connections, start with **Settings → Integrations & diagnostics → Runtime environment checks**.

## Features

This list describes the development branch. Check the release notes for the features in your installed version.

- **Library** — Import EPUB, PDF, MOBI, AZW3 and TXT. Organize covers, tags, collections and reading status. TXT import detects encoding and chapter headings. Add another format to an existing title, keep it separate, or skip it. Restore a book or a single format from the trash.
- **Reading in Zora Reader** — Turn pages or scroll, navigate by chapter or bookmark, and search across a book. Open DRM-free MOBI and AZW3 files directly. On desktop, choose Smart, Original or Clean typography. On desktop and iOS, attach colored page tabs to selections or existing annotations. Tabs sync across devices and are included in encrypted library backups. Choose how to display them on each device.
- **Comics and webtoons** — Detect comic EPUBs automatically or switch modes manually. Use smart two-page spreads or scroll through vertical strips. When you switch modes or reopen a book, Libzora resumes at the same position within the original image.
- **PDF** — Read single pages, spreads or a continuous scroll, and fit a page or its width to the screen. Highlight text and take notes across pages, or pin a note anywhere on a page. Scans support page notes but not OCR.
- **Read-aloud and storage** — Follow highlighted text while listening. Online voices send the text to be read and your voice settings to the speech provider. On desktop and iOS, choose a reading cache mode under **Storage**. Clearing the general cache leaves offline audio intact.
- **AI assistant** — Ask about the current book, get a chapter summary or book overview, or explain a selection. On desktop, fetch the model list, choose a model and test the connection to DeepSeek, OpenAI or a compatible provider. Online requests send your question, relevant conversation history, book excerpts and any attached images to the selected provider.
- **Kindle** — Detect USB/WPD/MTP devices; sync books, bookmarks, highlights, and notes in both directions between your computer and Kindle over USB. Preview differences before syncing, merge without automatically deleting either side's content, and roll back automatic Kindle annotation backups if needed. Also manage fonts and dictionaries and import `My Clippings.txt`.

## Cross-device sync and backups

Sync books, reading progress, bookmarks and annotations with your own S3 or WebDAV storage. Apple devices also support iCloud. If your app offers Libzora cloud storage, follow the prompts to set it up. Switching providers does not migrate your remote data.

On desktop, choose **S3** or **WebDAV** in **Settings → Data & backup → Cloud sync**, enter your own connection details, and select **Save settings**. Books and snapshots transfer directly between the client and your storage. Both providers retain their own addresses and credentials. Manual, startup, exit, and scheduled sync use the saved selection.

On iPhone, iPad, or Mac, sign in to Libzora and set your sync encryption key. Then choose **iCloud** and turn on sync. Use the same Apple Account, Libzora account and region, and encryption key on each device. No path prefix is needed. See [iCloud sync](docs/icloud-sync.md).

For WebDAV, enter the URL of an existing directory, such as `https://dav.example.com/dav/`, and credentials if required. Some services require an app password. Libzora creates a sync subdirectory named `libzora` by default; change it in Advanced options. The connection test verifies read/write access and removes its test file. The server must support standard PROPFIND, MKCOL, GET, PUT, MOVE, and DELETE operations. Completed uploads are published with MOVE so interrupted transfers do not replace existing snapshots.

Use the same key on all devices syncing the same directory within a region. Choose a new directory when changing the key for your own storage. **Connection profiles can contain plaintext credentials.** Keep `.libzora-s3.json` and `.libzora-webdav.json` private and out of diagnostic reports.

Download all book files before exporting a full backup. A local catalog with on-demand titles is not enough to create a complete backup.

Every `.libzora` data backup is encrypted with the locally configured sync key, including books, reading records, and library metadata. Import and export first prompt you to set that key if it is missing, even when cloud sync is disabled. To restore on another device, configure the original key before importing. Backups exclude passwords, session credentials, and the key itself. The key is never uploaded or recovered by the server; forgetting it makes existing encrypted data unreadable. Older plaintext backup files are rejected. See [encrypted backup details](docs/backup-encryption.md).

## Kindle USB two-way sync

Connect and unlock your Kindle with a USB data cable, wait for the device's book scan to finish, then choose **Sync Kindle books, positions, bookmarks, highlights and notes both ways; import reading time** in the device page toolbar. Review the differences and confirm before syncing.

- **Books** — Copy supported books missing from either library to the other: send computer books to Kindle and import Kindle books into the computer library. Sync merges both libraries without automatically deleting books from either side.
- **Reading positions** — An AZW3 book with a compatible Kindle reading record can exchange its last reading position with a matching desktop edition, including EPUB. For a new book, open it on Kindle, read and exit first.
- **Choosing a position** — Libzora compares both positions with the last successful sync. If only one changed, that position wins, even if you moved back to reread. If the positions differ on the first sync or both changed to different places, choose Kindle or computer for each book or in bulk. Conflicts are skipped by default without blocking verified reading-time imports. Uncertain locations are never written.
- **Reading time and words** — Cumulative time and words are imported from Kindle only. Reconnecting does not count the same time twice. Undated time counts toward the total, not the day you connect. Desktop and iOS reading statistics show total words and reading speed weighted by measured time. The time-left display uses that speed to estimate how long the current book will take to finish.
- **Bookmarks, highlights, and notes** — Merge reading records in both directions for books that can be matched unambiguously and whose text positions can be verified. Records that cannot be safely matched or have unresolved conflicts are left unchanged.
- **Backup and rollback** — Kindle annotation data is backed up automatically before writing to the device. Use **Roll back Kindle annotation backup** in the device page toolbar to restore a backup if needed; the current Kindle annotation data is backed up before rollback too.
- **Compatibility** — Bookmark and annotation sync requires a supported Kindle annotation database; importing positions and reading time does not require that database.
- **Native MOBI** — Compatible MOBI6 reading positions, bookmarks, highlights and notes sync both ways. Reading time and word counts are imported from Kindle only. No position is written without a verified book identity and text match. Books converted to AZW3 before USB transfer use AZW3 position sync.
- **PDF** — Files transfer both ways. When the PDFs are identical (up to 512 MiB) and the device has compatible reading records, import the current page, bookmarks and text notes from Kindle. Notes are attached to their page. Only highlights with a unique, verifiable quotation are imported. To send your computer position to Kindle, the destination page must have a verifiable native Kindle bookmark. Otherwise both positions are kept. PDF bookmarks and notes are not written back. Handwriting and PDF reading time are not imported.

Keep Kindle unlocked and do not use it or disconnect the cable during syncing or rollback. If new bookmarks or annotations do not appear on Kindle after syncing, disconnect it and restart Kindle. This local USB sync is separate from S3 / WebDAV / iCloud cross-device sync.

## Public-domain test books

The [公版书](公版书/README.md) folder contains the six EPUBs shown in the screenshots. Download and import them to test the library, reading, annotations, and Kindle transfers. Sources and SHA-256 checksums are included.

## Run from source

Requires the exact [.NET SDK 10.0.405](https://dotnet.microsoft.com/download/dotnet/10.0) and matching workload set pinned by `global.json`.

Windows (PowerShell):

```powershell
dotnet workload restore Libzora.sln
dotnet restore Libzora.sln -p:Platform=x64
dotnet build Libzora.sln -p:Platform=x64
dotnet test Libzora.sln --no-build -p:Platform=x64
# Run the slow regression suite explicitly before a release
dotnet test Libzora.sln --no-build -p:Platform=x64 -p:RunSlowTests=true
dotnet run --project src\Libzora.Desktop.Windows\Libzora.Desktop.Windows.csproj -p:Platform=x64
```

macOS:

```bash
dotnet workload restore Libzora.sln
dotnet build src/Libzora.Desktop.MacOS/Libzora.Desktop.MacOS.csproj
dotnet test tests/Libzora.Tests/Libzora.Tests.csproj
dotnet run --project src/Libzora.Desktop.MacOS/Libzora.Desktop.MacOS.csproj
```

For Linux, replace `Libzora.Desktop.MacOS` with `Libzora.Desktop.Linux` in the macOS commands. Install WPE WebKit 2.0 or WebKitGTK 4.1, and make sure Secret Service and `secret-tool` are available. For audio playback, install mpv, ffplay, VLC or GStreamer. See the [desktop platform guide](docs/cross-platform.md) for dependencies and packaging and the [iOS guide](docs/ios-native-frontend.md) for simulator builds.

## Referenced technologies

- **Feature references and tools** — [Calibre](https://github.com/kovidgoyal/calibre) and [KFX Input](https://www.mobileread.com/forums/showthread.php?t=291290).
- **Runtime** — [Avalonia](https://github.com/AvaloniaUI/Avalonia), [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet), [Microsoft.Data.Sqlite](https://learn.microsoft.com/dotnet/standard/data/sqlite/), [PDFium](https://pdfium.googlesource.com/pdfium/), and [PdfPig](https://github.com/UglyToad/PdfPig).
- **Testing** — [xUnit](https://github.com/xunit/xunit) and [VSTest](https://github.com/microsoft/vstest).

## Code contributors

Thank you to the developers who have submitted code and improvements to Libzora:

- sonianmu (Mutro)

## Acknowledgments

- Community: [LINUX DO](https://linux.do/?tl=en)
- Public-service site: any

## Contact

- **Telegram Group** — [@LibzoraCommunity](https://t.me/LibzoraCommunity)
- **QQ Group** — 1109898894
- **Email support** — [support@libzora.org](mailto:support@libzora.org)
- **GitHub Issues** — [github.com/kingstacker/Libzora/issues](https://github.com/kingstacker/Libzora/issues)

## License

[GPL-3.0 License](LICENSE). Third-party components and bundled fonts retain their own licenses.

See [third-party notices](THIRD-PARTY-NOTICES.md) and the
[license/source distribution maintenance guide](docs/third-party-licenses.md).

## Star History

<a href="https://www.star-history.com/?repos=kingstacker%2FLibzora&type=date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=kingstacker/Libzora&type=date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=kingstacker/Libzora&type=date" />
    <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=kingstacker/Libzora&type=date" />
  </picture>
</a>
