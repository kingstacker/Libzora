# Libzora

[![Release](https://github.com/kingstacker/Libzora/actions/workflows/release.yml/badge.svg)](https://github.com/kingstacker/Libzora/actions/workflows/release.yml) [![最新版本](https://img.shields.io/github/v/release/kingstacker/Libzora)](https://github.com/kingstacker/Libzora/releases/latest)

[官方网站](https://libzora.org)

**简体中文** · [English](README.md)

Libzora 是一款开源电子书阅读器和 Kindle 管理工具。你可以在电脑上整理本地书库、阅读和批注电子书，通过 USB 与 Kindle 双向同步，也可以在 iPhone 或 iPad 上继续阅读和听书。

![Libzora macOS 公版书库预览](website/assets/library.webp?v=20261116-public-domain)

<p align="center">
  <img src="docs/images/mobile/ios-preview.webp" width="668" alt="Libzora iOS 预览：阅读、书库和阅读伙伴" />
  <br />
  <sub>部分 iOS 画面为示意图，实际界面以测试版为准。</sub>
</p>

## 下载与安装

从[官网下载页](https://libzora.org/#downloads)选择桌面安装包，也可以在 [GitHub Releases](https://github.com/kingstacker/Libzora/releases) 查看版本说明和校验文件。

| 平台 | 如何选择 |
| --- | --- |
| Windows | Windows 11 x64，可选安装版（`.exe`）或便携版（`.zip`），均自带运行时。 |
| macOS | macOS 12 或更高版本。在“关于本机”查看芯片，选择 Apple Silicon 或 Intel 对应的 DMG。 |
| Linux | Debian / Ubuntu 可选 `.deb`，其他发行版可选 `.tar.gz`。Intel / AMD 64 位选 `amd64`（`.deb`）或 `x64`（`.tar.gz`），ARM 64 位选 `arm64`。 |
| iPhone / iPad | 目前通过 TestFlight 测试，官网暂不提供公开下载。 |
| Android | 暂未开放下载。 |

本地阅读无需安装 Calibre。需要额外的格式转换功能时，可在设置中按需下载精简转换器，或指定已有的 `ebook-convert`。KFX Input 插件仍随包提供，可在本地安装。遇到阅读、转换或设备连接问题，可先打开“设置 → 集成与诊断 → 运行环境检查”检查相关组件。

## 主要功能

以下介绍当前开发版。已发布版本的功能以对应的发行说明为准。

- **书库管理**：导入 EPUB、PDF、MOBI、AZW3 和 TXT，整理封面、标签、分类与阅读状态。TXT 会自动识别编码和章节。遇到同名书可添加格式、单独保存或跳过；误删的整本书或单个格式可从回收站恢复。
- **Zora Reader 文字阅读**：分页或滚动阅读，按目录、书签或全文搜索跳转。无 DRM 的 MOBI 和 AZW3 可直接打开。桌面端可切换智能、原书和纯净排版。桌面端和 iOS 都可给选文或已有批注添加彩色页边贴。页边贴支持跨设备同步和加密书库备份，显示方式可在各设备上单独设置。
- **漫画与条漫**：自动识别漫画 EPUB，也可手动切换。横向阅读可用智能双页，竖向长图可连续滚动。切换模式或重新打开时，按原图和图内位置恢复进度。
- **PDF**：支持单页、双页、连续滚动、适宽与整页显示。可以跨页划线和写笔记，也可直接在页面上添加批注。扫描件可看原页、加页注，但不提供 OCR。
- **听书与缓存**：朗读时高亮当前文字。使用在线语音时，待朗读的文字和语音设置会发送给语音服务商。桌面端与 iOS 可在“存储占用”选择阅读缓存策略，清理普通缓存不会删除离线听书内容。
- **AI 阅读助手**：围绕当前书籍提问，获取章节总结、全书概览或选文解释。桌面端可接入 DeepSeek、OpenAI 或兼容服务，获取模型列表、选择模型并测试连接。使用在线模型时，问题、相关对话上下文、书籍片段和附加的图片会发送给所选服务商。
- **Kindle 管理**：识别 USB/WPD/MTP 设备，通过 USB 在电脑与 Kindle 之间双向同步书籍、书签、划线和批注。同步前可预览差异，双向合并不会自动删除任一端内容；写入 Kindle 前自动备份批注数据，需要时可回退。还支持管理字体和词典，导入 `My Clippings.txt`。

## 跨端同步与备份

可使用自备 S3 / WebDAV 同步书籍、进度、书签和批注。Apple 设备还支持 iCloud。若应用显示官方云入口，可按页面提示设置；不同同步方式的数据不会自动互相迁移。

在桌面端的“设置 → 数据与备份 → 云端同步”中选择 **S3** 或 **WebDAV**，填写自己的连接信息后点击“保存设置”。书籍和快照直接在客户端与自备存储间传输。两种方式的地址和凭据分别保留；立即同步、启动/退出时同步和定时同步均使用当前保存的方式。

在 iPhone、iPad 或 Mac 登录 Libzora 并设置同步加密密钥，然后选择 **iCloud** 并打开同步。各设备使用同一 Apple 账户、同一 Libzora 账号及区域、同一个密钥，无需填写目录前缀。详见 [iCloud 同步](docs/icloud-sync.md)。

WebDAV 服务地址应指向已存在的目录，例如 `https://dav.example.com/dav/`。需要认证时填写用户名和密码（部分服务使用应用密码）。程序会自动创建同步子目录，默认名为 `libzora`，可在高级选项中修改；测试连接会验证读写能力并清理测试文件。支持标准 WebDAV 的 PROPFIND、MKCOL、GET、PUT、MOVE、DELETE 操作；文件上传完毕后通过 MOVE 发布，避免中断上传覆盖已有快照。

在同一区域同步同一目录的设备须使用相同密钥。为自备存储更换密钥时，请使用新的同步目录。**连接参数文件可能包含明文凭据**，请妥善保管 `.libzora-s3.json` 和 `.libzora-webdav.json`，不要将其作为诊断附件分享。

导出完整备份前，请先下载所有书籍正文。按需下载的书籍如果只在本机留下书目，导出会失败。

**所有 `.libzora` 数据备份都使用本机的同步密钥加密**，覆盖书籍、阅读记录和书库信息。未设置密钥时，导入、导出会先提示设置，即使未启用云同步也必须设置。换设备恢复时，先设置原来的密钥，再导入备份。备份不包含密码、会话凭据或密钥本身。**密钥由用户自行牢记，不上传服务器，不提供找回；遗忘后无法解密已有数据，设置新密钥也不能解开旧备份。** 旧版明文备份不再允许导入。详见[加密备份说明](docs/backup-encryption.md)。

## Kindle USB 双向同步

使用 USB 数据线连接并解锁 Kindle，等待设备书籍扫描完成后，在设备页工具栏选择 **双向同步 Kindle**。先查看差异，再确认开始同步。

- **书籍**：将任一端独有且格式受支持的书籍复制到另一端，既可把电脑书籍发送到 Kindle，也可把 Kindle 书籍导入电脑书库。双向合并不会自动删除任一端书籍。
- **阅读进度**：Kindle 上的 AZW3 书籍已有兼容的阅读记录时，可与电脑上的对应版本（包括 EPUB）双向同步最后阅读位置。新书请先在 Kindle 上打开、阅读并退出。
- **选择保留的进度**：双向同步时会比较两端和上次同步的位置。只有一端改变时，采用该端的位置，即使是回到前面重读。首次同步时两端位置不同，或两端都改到了不同位置，可以逐本或批量选择保留 Kindle 或电脑进度。默认跳过冲突，仍会导入可确认的阅读时长。无法准确定位时不覆盖。
- **阅读时长和字数**：从 Kindle 单向导入累计计时和字数，重复同步不重复累加。没有日期的历史时长只计入累计值，不计入连接当天。桌面版和 iOS 的阅读数据页显示总字数（1w 字为 1 万字）和按有效阅读时长加权的平均速度。选择显示剩余时间后，阅读器会用已有速度估算本书的剩余阅读时间。
- **书签、划线和批注**：对能够明确匹配书籍、确认文本位置的阅读记录进行双向合并；无法安全匹配或存在未解决冲突的记录保持原样。
- **备份与回退**：写入 Kindle 前自动备份设备批注数据；需要时，可从设备页工具栏选择 **回退 Kindle 批注备份** 恢复备份。回退前也会先备份 Kindle 当前批注数据。
- **兼容范围**：书签与批注同步需要设备上存在受支持的 Kindle 批注数据库；导入阅读进度和时长不依赖此数据库。
- **原生 MOBI**：支持双向同步兼容的 MOBI6 阅读进度、书签、划线和笔记。阅读时长和字数仅从 Kindle 导入。无法确认书籍标识或正文位置时不写回。通过桌面版转换后发送的 AZW3 仍按 AZW3 规则双向同步进度。
- **PDF**：文件可双向传输。两端文件完全相同、不超过 512 MiB，且设备提供兼容的阅读记录时，可以从 Kindle 导入阅读页码、书签和文字笔记。文字笔记按页保存，只有能唯一匹配原文的划线才会导入。要将电脑进度写回 Kindle，目标页需有可验证的 Kindle 原生书签。没有对应书签时保留两端进度。PDF 书签和批注不写回，手写笔迹和 PDF 阅读时长不导入。

同步或回退期间，请保持 Kindle 解锁，不要操作设备或拔出数据线。如果同步后的新书签或批注暂未出现在 Kindle 上，可断开连接后重启 Kindle。这是电脑与 Kindle 之间的本地 USB 同步，与 S3 / WebDAV / iCloud 跨端同步分开使用。

## 公版书测试样本

仓库的 [公版书](公版书/README.md) 文件夹提供六本与截图一致的 EPUB，可下载后导入应用，测试书库、阅读、批注及 Kindle 传书。目录内附来源和文件校验值。

## 从源码运行

需要 `global.json` 锁定的 [.NET SDK 10.0.405](https://dotnet.microsoft.com/download/dotnet/10.0) 及对应 workload set。

Windows（PowerShell）：

```powershell
dotnet workload restore Libzora.sln
dotnet restore Libzora.sln -p:Platform=x64
dotnet build Libzora.sln -p:Platform=x64
dotnet test Libzora.sln --no-build -p:Platform=x64
# 发布前需要完整回归时再显式加入慢测试
dotnet test Libzora.sln --no-build -p:Platform=x64 -p:RunSlowTests=true
dotnet run --project src\Libzora.Desktop.Windows\Libzora.Desktop.Windows.csproj -p:Platform=x64
```

macOS：

```bash
dotnet workload restore Libzora.sln
dotnet build src/Libzora.Desktop.MacOS/Libzora.Desktop.MacOS.csproj
dotnet test tests/Libzora.Tests/Libzora.Tests.csproj
dotnet run --project src/Libzora.Desktop.MacOS/Libzora.Desktop.MacOS.csproj
```

Linux 使用相同命令，把 `Libzora.Desktop.MacOS` 换成 `Libzora.Desktop.Linux`。

Linux 还需安装 WPE WebKit 2.0 或 WebKitGTK 4.1，并确保 Secret Service 和 `secret-tool` 可用。播放听书音频需安装 mpv、ffplay、VLC 或 GStreamer 之一。打包与系统依赖见[桌面平台说明](docs/cross-platform.md)，iOS 构建与模拟器说明见 [iOS 原生前端](docs/ios-native-frontend.md)。

## 技术参考

- **功能参考与工具**：[Calibre](https://github.com/kovidgoyal/calibre)、[KFX Input](https://www.mobileread.com/forums/showthread.php?t=291290)。
- **运行依赖**：[Avalonia](https://github.com/AvaloniaUI/Avalonia)、[CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet)、[Microsoft.Data.Sqlite](https://learn.microsoft.com/dotnet/standard/data/sqlite/)、[PDFium](https://pdfium.googlesource.com/pdfium/)、[PdfPig](https://github.com/UglyToad/PdfPig)。
- **测试工具**：[xUnit](https://github.com/xunit/xunit)、[VSTest](https://github.com/microsoft/vstest)。

## 代码贡献者

感谢以下开发者为 Libzora 提交代码与改进：

- sonianmu（Mutro）

## 致谢

- 社区：[LINUX DO](https://linux.do/?tl=en)
- 公益站：any

## 联系方式

- **Telegram 用户群**：[@LibzoraCommunity](https://t.me/LibzoraCommunity)
- **QQ 用户群**：1109898894
- **支持邮箱**：[support@libzora.org](mailto:support@libzora.org)
- **GitHub Issues**：[github.com/kingstacker/Libzora/issues](https://github.com/kingstacker/Libzora/issues)

## 许可证

本项目采用 [GPL-3.0 License](LICENSE) 开源；第三方组件和随应用分发的字体遵循各自许可证。详见[第三方声明](THIRD-PARTY-NOTICES.md)与[许可和源码分发说明](docs/third-party-licenses.md)。

## Star History

<a href="https://www.star-history.com/?repos=kingstacker%2FLibzora&type=date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=kingstacker/Libzora&type=date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=kingstacker/Libzora&type=date" />
    <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=kingstacker/Libzora&type=date" />
  </picture>
</a>
