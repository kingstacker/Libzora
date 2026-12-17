# iOS TestFlight 打包与验证指南（非国区优先）

维护入口只对应两组业务资源。测试构建不能切到正式账号或正式云空间。脚本只在本机打包、验签，不安装、上传或提交审核。

| 用途 | 账号与 R2 | CloudKit 容器和库 | 签名 |
| --- | --- | --- | --- |
| 开发直装 Debug | Beta | 维护者配置的专用 Beta 容器的 Development | Apple Development |
| TestFlight Release（含将来的受邀公测） | Beta | 同一个 Beta 容器的 Production | Apple Distribution |
| App Store 正式 Release | 生产 | `iCloud.com.kingstacker.libzora` 的 Production | Apple Distribution |

**同容器不代表同一份 CloudKit 数据。** 开发直装和 TestFlight 默认使用两套 Apple 数据库，不能互相验收。两者使用相同的 Beta 业务服务、私有 R2 桶和 Apple 沙盒内购。正式包另行构建，不从 Beta 升格；同一个 Bundle ID 不支持并排安装。所有替换、上传和提审均需要另行确认。

禁止将 `.p12`、`.p8`、`.key`、私钥 PEM、密码及其加密或 Base64 内容提交到仓库。
禁止将真实凭据内容写入 Markdown、源码、Issue、PR、智能体消息、日志、截图或构建产物。
每次提交和推送前按项目贡献规范审查完整差异与待推送提交。详见 [CONTRIBUTING.md](../CONTRIBUTING.md#security-review-before-committing-and-pushing)。

## 1. Apple Developer 后台资产准备

以下项目需在**同一个 Apple Developer Team** 下创建：

| 类型 | 标识符 / 名称 | 所需能力 / 用途 |
| --- | --- | --- |
| Container | 维护者配置的独立容器 | Beta 专用 CloudKit 私有库，另行核验 schema |
| App Group | `group.com.kingstacker.libzora` | iOS 主应用与小组件共享快照 |
| App ID（主应用） | `com.kingstacker.libzora` | 勾选 **CloudKit 与 iCloud Documents**（关联上述容器）与 **App Groups**（关联上述 Group）；同时勾选 **Sign in with Apple** |
| App ID（小组件） | `com.kingstacker.libzora.widgets` | 勾选 **App Groups**（关联 `group.com.kingstacker.libzora`） |
| Certificate | `Apple Distribution` | 导出并导入本机登录钥匙串，供 `.ipa` 正式签名 |
| Provisioning Profile（主应用） | **App Store Connect** 分发描述文件 | 绑定 `com.kingstacker.libzora`；包含 `beta-reports-active = true` |
| Provisioning Profile（小组件） | **App Store Connect** 分发描述文件 | 绑定 `com.kingstacker.libzora.widgets`；包含 `beta-reports-active = true` |
| App Store Connect | App 记录 | App 绑定 `com.kingstacker.libzora`；不自动上传 |

> 注意：不要用 **Ad Hoc** 或 **Apple Development** 描述文件打 TestFlight 包，它们缺少 `beta-reports-active` 权限，上传会被 App Store Connect 拒绝。

## 2. 一键打包与打包前静态校验

以下两条命令只校验构建策略，不打包。版本号仅为示例：

```bash
python3 -I scripts/build-ios-full-beta.py --version 1.1.8 --build 29 --debug-device
python3 -I scripts/build-ios-full-beta.py --version 1.1.8 --build 29
python3 -I scripts/test-ios-beta-modes.py
```

真实 Beta 账号服务、Worker、R2 桶与 CloudKit 容器不在仓库中。普通源码只含保留域示例，不能直接签名或发行 Beta。维护者在仓库外准备本机私密 JSON，只需 Beta 的四个键 `account_host`、`worker_host`、`icloud_container`、`r2_bucket`。主机只填 DNS 名称，不含协议、路径、端口或凭据；Beta 与生产资源必须隔离。不再创建或选择第三个 QA 环境，旧配置中的 legacy 两项只作输入兼容且不会注入构建。使用已核对、已提交的代码生成不含 Git 的一次性签名副本：

```bash
stage_root="$(mktemp -d)"
python3 -I scripts/prepare-private-beta.py prepare \
  --config "$HOME/.config/libzora/private-beta.json" --out "$stage_root/source"
cd "$stage_root/source"
```

从该目录运行签名入口。该工具不会上传、安装、提交代码或写入原仓库。不要把这个构建副本、配置文件或产生的签名包再贴回公共 GitHub。正式 Release 必须从普通源码树构建。

- **开发直装**：设置 `APPLE_IOS_DEVELOPMENT_SIGNING_IDENTITY`、`APPLE_IOS_DEVELOPMENT_PROVISIONING_PROFILE` 和 `APPLE_IOS_DEVELOPMENT_WIDGET_PROVISIONING_PROFILE`。主应用及组件必须授权同一设备。第一条命令追加 `--out /path/to/new-device-folder` 得到本地签名的 .app。不打 IPA。
- **TestFlight 内测**：设置 `APPLE_IOS_SIGNING_IDENTITY`、`APPLE_IOS_PROVISIONING_PROFILE` 和 `APPLE_IOS_WIDGET_PROVISIONING_PROFILE`，使用分发证书及 App Store 描述文件。第二条命令追加 `--audit-archive-only --out /path/to/new-audit-folder` 只生成验签归档。核实 Beta 容器 Production schema 后，改用 `--archive-internal-only --beta-schema-confirmed --out /path/to/new-export-folder`，仅导出带 Xcode 内测标记的 IPA。先实测 Beta 服务与私有库读写，再决定是否上传。
- 上面两组描述文件均须已安装，可提供文件路径或 UUID。输出目录须在仓库外且尚不存在。旧 QA 仅保留为独立诊断夹具，不是新的发布渠道。
- **受邀公测**：当前没有对外分发入口。公测权益由 Beta 服务端邀请及期限决定，不能把仅限内测的 IPA 用于外部测试。
- **正式包**：仅在确认正式发布计划后，按 [发布流程](client-release.md) 使用历史脚本名加显式 `--app-store` 参数。它不是 TestFlight 的入口。

## 3. 出口加密合规（Export Compliance）

iOS 主应用在 `Info.plist` 中声明 `ITSAppUsesNonExemptEncryption` 为布尔值 `true`。在签名构建环境中安全设置 `LIBZORA_IOS_EXPORT_COMPLIANCE_CODE`，使用 Apple 批准且与当前加密用途一致的值。App Store 与内部 TestFlight 打包在缺值时停止；源代码、提交和文档都不要包含实际批准码。`scripts/verify-ios-ipa.py` 使用同一配置核对打包后的主应用 plist 类型和值，不读取小组件的声明。已有构建继续按 App Store Connect 的关联文稿管理。

批准代码仅适用于原应用及相同的加密配置。若更换 App ID，或更改 HTTPS、同步与备份 AES-GCM、MDX 词典解码、PDFium 等涉及加密的实现，发布前应按[Apple 的出口加密文档要求](https://developer.apple.com/help/app-store-connect/reference/app-information/export-compliance-documentation-for-encryption/)重新核对适用范围，必要时更新声明和打包校验值。

## 4. TestFlight 安装后的重点真机验证项

1. **PDF / EPUB / 排版与朗读**：用真实书籍打开、缩放、划词批注与后台语音朗读（验证 `libpdfium.framework`、`libSkiaSharp.framework`、`libHarfBuzzSharp.framework` 与后台音频）。
2. **桌面小组件**：添加“继续阅读”“阅读数据”“阅读之树”，确认跳转 `libzora://` 与“京华老宋”字体加载正常。
3. **双端真实 iCloud 同步**：按 [iCloud 同步说明](icloud-sync.md#验证) 在 TestFlight 真机与同 Beta 容器、同 Apple 环境且已签名的 macOS 端完成 5 项回归检查。

## 5. 后续提交 App Store 正式审核前需再确认的事项

- 若后续在 App Store 公开发行：准备 **iPhone（6.9"）与 iPad（13"）** 截图（Universal 应用必须同时提供两者），并在真机/模拟器实测 iPad 横竖屏与分屏布局。
- 评估随包分发的第三方 GPL 代码（`KindleUnpack` 与 `MdxParser/encrypt/MiniLZO.cs`，见 [第三方许可说明](third-party-licenses.md)）在 App Store 条款下的处理方式。
- 可按需在 [官网隐私政策](../website/privacy.html) 中补充直接联系邮箱作为 Support URL / 隐私联系人。
