# 安装 macOS ad-hoc 版本

仅适用于自行构建或已确认来源的 **ad-hoc 预览包**，不适用于经过 Developer ID 签名与 Apple 公证的正式发行包。如果正式包被拦截，先核对下载来源和校验值；不要绕过系统安全检查。

## 安装步骤

1. 打开下载的 `Libzora-<版本>-osx-<架构>.dmg`，窗口中只有一个居中的 Libzora 安装图标。
2. 按住 Control 点击该图标，选择“打开”，在弹窗中再次确认“打开”；安装器会自动将 `Libzora.app` 安装到“应用程序”并启动。
3. 若安装时提示“无法打开”或仍被阻止，请在“系统设置 > 隐私与安全性”中找到对应提示并选择“仍要打开”。

若仍无法打开，或系统提示应用已损坏、存在恶意软件，请停止安装，改用[官网下载页](https://libzora.org/#downloads)提供的正式版本。不要删除隔离标记或关闭 Gatekeeper。

卸载应用并清理书库、设置和 Keychain 密钥：见
[macos-uninstall.md](macos-uninstall.md)。
