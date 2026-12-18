# Libzora

[![Release](https://github.com/kingstacker/Libzora/actions/workflows/release.yml/badge.svg)](https://github.com/kingstacker/Libzora/actions/workflows/release.yml) [![最新版本](https://img.shields.io/github/v/release/kingstacker/Libzora)](https://github.com/kingstacker/Libzora/releases/latest)

[官方网站](https://libzora.org)

**简体中文** · [English](README.md)

Libzora 是一款基于 Avalonia 的跨平台电子书与 Kindle 管理器。它将本地书库、阅读、批注、AI 助手、格式转换和 Kindle USB 双向同步集中在一个简洁的桌面应用中。

![Libzora macOS 公版书库预览](website/assets/library.webp?v=20261116-public-domain)

上图截取自 macOS 应用，展示本地公版书目录中的六本公版书；中英文 README 分别使用对应语言的软件界面截图。

## 平台开发状态

| 平台 | 状态 | 说明 |
| --- | --- | --- |
| Windows | ✅ 已释出 | 测试与 Bug 修复中 |
| macOS | ✅ 已释出 | 测试与 Bug 修复中 |
| iOS | 🧪 TestFlight | 通过 TestFlight 测试 |
| Android | 🚧 开发中 | 初始版本开发中 |
| Linux | ⏳ 待测试 | 尚未进行完整测试 |

## 主要功能

- **书库管理**：导入 EPUB、PDF、MOBI、AZW3、TXT；TXT 自动识别 UTF-8、带 BOM 的 Unicode 或 GB18030 编码，识别章节及分卷目录并转换为 EPUB，无需 Calibre。管理元数据、封面、标签、分类、搜索和阅读状态；同名版本导入时可选择添加格式、独立保存或跳过，删除内容会先进入可恢复回收站。
- **Kreader 阅读器**：EPUB、PDF 和无 DRM 的 AZW3 可直接在应用内阅读；AZW3 使用内置 KF8 解析，无需安装 Calibre。支持分页/滚动阅读、目录、书签、查找、批注、排版设置、阅读进度，以及 Windows/Linux/macOS 听书（Linux 需安装 mpv、ffplay、VLC 或 GStreamer；macOS 使用系统自带的 afplay）。
- **PDF 阅读**：书库自动使用第一页作为封面，支持连续滚动、单页和双页阅读，以及适合宽度/整页、清晰缩放和 90° 旋转。支持选择文字、六种划线/标记样式、批注编辑，以及通过页注图标或右键在 PDF 任意位置添加页面批注。打开时先显示当前页，全文搜索在后台准备；可见区域按屏幕像素密度重绘。搜索、书签和阅读进度沿用 EPUB 的本地保存逻辑。扫描版可显示原页并添加页面笔记，暂不提供 OCR。
- **AI 阅读助手**：围绕当前书籍提问、章节总结、选文解释和全书概览；支持自动获取模型、模型选择、连通性检测以及 DeepSeek、OpenAI 兼容接口。只发送相关本地片段。
- **Kindle 管理**：识别 USB/WPD/MTP 设备，通过 USB 在电脑与 Kindle 之间双向同步书籍、书签、划线和批注。同步前可预览差异，双向合并不会自动删除任一端内容；写入 Kindle 前自动备份批注数据，需要时可回退。还支持管理字体和词典，导入 `My Clippings.txt`。
- **工具与同步**：Calibre 格式转换、加密本地备份、凭据保护，支持自备 S3 / WebDAV 跨端同步；iPhone、iPad 和 macOS 还可使用 iCloud。

## 下载

通过[官网下载页](https://libzora.org/#downloads)获取 Windows、Linux 或 macOS 安装包；页面会自动选择最新稳定版。

备用下载：[GitHub Releases](https://github.com/kingstacker/Libzora/releases)。

格式转换需要另行安装 Calibre。GitHub 官方 Release 提供 Windows、Linux 和 macOS 包。macOS 包支持 macOS 12+ 的 Intel 与 Apple Silicon；未配置 Apple 发布凭据时使用临时签名，首次启动需要按 [docs/macos-adhoc-install.md](docs/macos-adhoc-install.md) 放行。

设置中的“诊断”页面会检查数据目录、PDF 解析器、WebView、Calibre、TTS 和 Kindle 服务；跨平台问题可先从这里确认。书库设置中的“回收站”支持恢复误删的整本书或单个格式，也可在确认后永久清理。回收站内容会随本地备份一起保存。

## 跨端同步

使用自备 S3 / WebDAV 存储同步书籍、阅读进度、书签和批注；iPhone、iPad 和 macOS 也可选择 iCloud。

在“设置 → 数据与同步 → 云端同步”中选择 **S3** 或 **WebDAV**，填写自己的连接信息后点击“保存设置”。书籍和快照直接在客户端与自备存储间传输。两种方式的地址和凭据分别保留；立即同步、启动/退出时同步和定时同步均使用当前保存的方式。

在 iPhone、iPad 或 Mac 登录 Libzora 并设置同步加密密钥，然后选择 **iCloud** 并打开同步。各设备使用同一 Apple 账户、同一 Libzora 账号及区域、同一个密钥，无需填写目录前缀。详见 [iCloud 同步](docs/icloud-sync.md)。

WebDAV 服务地址应指向已存在的目录，例如 `https://dav.example.com/dav/`。需要认证时填写用户名和密码（部分服务使用应用密码）。程序会自动创建同步子目录，默认名为 `libzora`，可在高级选项中修改；测试连接会验证读写能力并清理测试文件。支持标准 WebDAV 的 PROPFIND、MKCOL、GET、PUT、MOVE、DELETE 操作；文件上传完毕后通过 MOVE 发布，避免中断上传覆盖已有快照。

同一区域内，各同步方式共用同步子目录、加密密钥、同步间隔和传输选项。跨设备同步同一目录时应使用相同的加密密钥；更换密钥请使用新的同步子目录。独立连接参数文件只导出所选方式的凭据，兼容原来的 `.libzora-s3.json`，WebDAV 使用 `.libzora-webdav.json`。

**所有 `.libzora` 数据备份都使用本机的同步密钥加密**，覆盖书籍、阅读记录和书库信息。未设置密钥时，导入、导出会先提示设置，即使未启用云同步也必须设置。换设备恢复时，先设置原来的密钥，再导入备份。备份不包含密码、会话凭据或密钥本身。**密钥由用户自行牢记，不上传服务器，不提供找回；遗忘后无法解密已有数据，设置新密钥也不能解开旧备份。** 旧版明文备份不再允许导入。详见[加密备份说明](docs/backup-encryption.md)。

## Kindle USB 双向同步

使用 USB 数据线连接并解锁 Kindle，等待设备书籍扫描完成后，在设备页工具栏选择 **双向同步 Kindle（书籍、书签、划线、批注）**。先查看差异，再确认开始同步。

- **书籍**：将任一端独有且格式受支持的书籍复制到另一端，既可把电脑书籍发送到 Kindle，也可把 Kindle 书籍导入电脑书库。双向合并不会自动删除任一端书籍。
- **书签、划线和批注**：对能够明确匹配书籍、确认文本位置的阅读记录进行双向合并；无法安全匹配或存在未解决冲突的记录保持原样。
- **备份与回退**：写入 Kindle 前自动备份设备批注数据；需要时，可从设备页工具栏选择 **回退 Kindle 批注备份** 恢复备份。回退前也会先备份 Kindle 当前批注数据。
- **兼容范围**：书签与批注同步需要设备上存在受支持的 Kindle 批注数据库，否则仅同步书籍。PDF 书籍本身可以双向传输，但 PDF 书签与批注暂不支持 USB 同步。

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

构建 macOS 应用包：

```bash
# Apple Silicon
bash scripts/build-macos-release.sh 1.1.3 artifacts/macos osx-arm64
# Intel
bash scripts/build-macos-release.sh 1.1.3 artifacts/macos osx-x64
# 通用版（一个包同时支持两种架构）
bash scripts/build-macos-release.sh 1.1.3 artifacts/macos osx-universal
```

这些命令在任一架构的 Mac 上都能执行：随包分发的 libmtp 和 libusb 会按目标架构从源码构建（与主机架构不同时用 macOS SDK 交叉编译），所以 Intel Mac 也能打出 arm64 包，反之亦然。CI 的 Apple Silicon 使用 `macos-26`，Intel 使用 `macos-15-intel`，两者固定 Xcode 26.3；ARM64 主机环境也需要与 Icon Composer 工具链兼容。

`osx-universal` 生成的单个 `Libzora.app` 可以在 Intel 和 Apple Silicon 上原生启动。.NET 自包含发布包含按架构编译的原生库和 ReadyToRun 程序集，无法合并成同一套文件，因此包里同时携带两份完整负载（`Contents/MacOS/x86_64` 与 `Contents/MacOS/arm64`），由通用启动器选择对应架构。体积约为单架构包的 2 倍。

默认测试会跳过耗时的 UI/渲染/GC 压力用例，只保留核心、平台、设备和少量 UI 冒烟回归；这些用例仍保留在仓库中，可用 `RunSlowTests=true` 手动开启。

Linux 还需要 WebKitGTK 和 Secret Service。平台打包和签名细节见[跨平台说明](docs/cross-platform.md)。移动端位于 `Libzora.Mobile.sln`，工作负载和模拟器命令见[移动端说明](docs/mobile-skeleton.md)。

## 技术参考

- **功能参考与工具**：[Calibre](https://github.com/kovidgoyal/calibre)、[KFX Input](https://www.mobileread.com/forums/showthread.php?t=291290)。
- **运行依赖**：[Avalonia](https://github.com/AvaloniaUI/Avalonia)、[CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet)、[EF Core](https://github.com/dotnet/efcore)、[PdfPig](https://github.com/UglyToad/PdfPig)。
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

本项目采用 [GPL-3.0 License](LICENSE) 开源；第三方组件和随应用分发的字体遵循各自许可证。

## Star History

<a href="https://www.star-history.com/?repos=kingstacker%2FLibzora&type=date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=kingstacker/Libzora&type=date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=kingstacker/Libzora&type=date" />
    <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=kingstacker/Libzora&type=date" />
  </picture>
</a>
