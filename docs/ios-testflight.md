# iOS TestFlight 打包与验证指南（非国区优先）

本文说明在已开通 Apple Developer Program 会员后，如何在本机构建、校验并上传
`Libzora.Mobile.iOS` 到 TestFlight 进行真机测试（暂不涉及中国大陆区上架与 App ICP 备案）。

本文的 TestFlight 上传使用本机登录钥匙串中的 Apple Distribution 私钥。
macOS 自动发布另行使用 GitHub Actions Secrets 保管签名和公证凭据。
禁止将 `.p12`、`.p8`、`.key`、私钥 PEM、密码及其加密或 Base64 内容提交到仓库。
禁止将真实凭据内容写入 Markdown、源码、Issue、PR、智能体消息、日志、截图或构建产物。
每次提交和推送前按项目贡献规范审查完整差异与待推送提交。详见 [CONTRIBUTING.md](../CONTRIBUTING.md#security-review-before-committing-and-pushing)。

## 1. Apple Developer 后台资产准备

以下项目需在**同一个 Apple Developer Team** 下创建：

| 类型 | 标识符 / 名称 | 所需能力 / 用途 |
| --- | --- | --- |
| Container | `iCloud.com.kingstacker.libzora` | iCloud Documents 共享容器 |
| App Group | `group.com.kingstacker.libzora` | iOS 主应用与小组件共享快照 |
| App ID（主应用） | `com.kingstacker.libzora` | 勾选 **iCloud Documents**（关联上述容器）与 **App Groups**（关联上述 Group）；如需开启 Apple 登录，同时勾选 **Sign in with Apple** |
| App ID（小组件） | `com.kingstacker.libzora.widgets` | 勾选 **App Groups**（关联 `group.com.kingstacker.libzora`） |
| Certificate | `Apple Distribution` | 导出并导入本机登录钥匙串，供 `.ipa` 正式签名 |
| Provisioning Profile（主应用） | **App Store Connect** 分发描述文件 | 绑定 `com.kingstacker.libzora`；包含 `beta-reports-active = true` |
| Provisioning Profile（小组件） | **App Store Connect** 分发描述文件 | 绑定 `com.kingstacker.libzora.widgets`；包含 `beta-reports-active = true` |
| App Store Connect | App 记录 | App 绑定 `com.kingstacker.libzora`；使用 Xcode 登录上传，或用 Team API Key（`.p8` + Key ID + Issuer ID，Developer 权限）通过脚本上传 |

> 注意：不要用 **Ad Hoc** 或 **Apple Development** 描述文件打 TestFlight 包，它们缺少 `beta-reports-active` 权限，上传会被 App Store Connect 拒绝。

## 2. 一键打包与打包前静态校验

仓库脚本 `scripts/build-ios-testflight.sh` 会自动完成：
1. 调用 `scripts/prepare-ios-testflight-signing.py` 校验主应用与小组件的 App Store 分发描述文件（过期时间、`beta-reports-active`、Team ID 一致性、iCloud 与 App Group 授权）。开启 iCloud 时，发行包签名指定 `Production` 环境。
2. 清理 `ios-arm64` Release 缓存，重新 `restore` 并以静态 Registrar + LLVM 优化模式构建 `.ipa`（将 `libpdfium.dylib` 包装为 `Frameworks/libpdfium.framework`、将原生框架 `Info.plist` 规范化为 `iPhoneOS`、嵌入主应用及小组件的 `PrivacyInfo.xcprivacy`）。
3. 调用 `scripts/verify-ios-ipa.py` 检查 `.ipa` 内部结构、版本号一致性和 TestFlight 签名权限，并运行 `scripts/verify-third-party.cs` 校验第三方许可资源。

本地打包（仅生成并校验 `.ipa`，不上传）：

```bash
APPLE_IOS_PROVISIONING_PROFILE="/path/to/Libzora_AppStore.mobileprovision" \
APPLE_IOS_WIDGET_PROVISIONING_PROFILE="/path/to/Libzora_Widgets_AppStore.mobileprovision" \
  bash scripts/build-ios-testflight.sh 1.1.8 16 artifacts/ios-testflight
```

使用 Xcode 上传内部测试构建时，在上述命令中同时传入 `ArchiveOnBuild=true`。
在 Xcode Organizer 打开生成的 Archive，选择 **Distribute App → TestFlight Internal Only**。
构建处理完成并填写出口合规信息后，在 App Store Connect 的 TestFlight 页创建内部测试组，添加自己的 Apple 账户和构建版本。

打包后直接上传 TestFlight：

```bash
APPLE_IOS_PROVISIONING_PROFILE="/path/to/Libzora_AppStore.mobileprovision" \
APPLE_IOS_WIDGET_PROVISIONING_PROFILE="/path/to/Libzora_Widgets_AppStore.mobileprovision" \
UPLOAD_TO_TESTFLIGHT=1 \
APPLE_NOTARY_KEY_ID="<KEY_ID>" \
APPLE_NOTARY_ISSUER="<ISSUER_ID>" \
APPLE_NOTARY_KEY_PATH="/path/to/AuthKey_<KEY_ID>.p8" \
  bash scripts/build-ios-testflight.sh 1.1.8 16 artifacts/ios-testflight
```

环境变量补充说明：
- `APPLE_IOS_SIGNING_IDENTITY`：可选；未指定时自动选取钥匙串中首个 `Apple Distribution:` 证书。
- `APPLE_IOS_PROVISIONING_PROFILE` / `APPLE_IOS_WIDGET_PROVISIONING_PROFILE`：可传入 `.mobileprovision` 文件路径，也可直接传入 UUID（将从 `~/Library/Developer/Xcode/UserData/Provisioning Profiles` 查找）。
- `ENABLE_ACCOUNT_UI`：Release 构建默认为 `false`（隐藏尚未部署公网服务的登录/注册入口，保留 iCloud / S3 / WebDAV 云同步入口）；Debug 构建默认为 `true`。
- `ENABLE_APPLE_SIGNIN`：默认为 `false`；启用账号系统并在 Apple Developer 后台给 `com.kingstacker.libzora` 勾选 Sign in with Apple（重新生成分发描述文件）后设为 `true`。
- `ENABLE_REGISTRATION`：默认为 `false`；供内测启用注册表单时设为 `true`。
- `IOS_TESTFLIGHT_USE_LLVM`：默认为 `true`。本地内部测试可设为 `false` 以缩短 Intel Mac 上的打包时间，Release 构建仍使用 AOT 编译。

内测账号系统与 Apple 登录示例命令（同时需部署 `Libzora_server` 并配置 HTTPS 域名与 `Server__Apple__Audiences__0=com.kingstacker.libzora`；若需在注销/解绑时吊销 Apple 令牌，还需在服务端配置 Sign in with Apple 的 Key ID、Team ID 与 `.p8` 私钥路径，并在 Apple Developer 后台配置 Email Communication 域名以支持隐藏邮件地址转发）：

```bash
ENABLE_ACCOUNT_UI=true \
ENABLE_APPLE_SIGNIN=true \
ENABLE_REGISTRATION=true \
APPLE_IOS_PROVISIONING_PROFILE="/path/to/Libzora_AppStore.mobileprovision" \
APPLE_IOS_WIDGET_PROVISIONING_PROFILE="/path/to/Libzora_Widgets_AppStore.mobileprovision" \
  bash scripts/build-ios-testflight.sh 1.1.8 16 artifacts/ios-testflight
```

## 3. 首次上传的出口加密合规提示（Export Compliance）

Libzora 的加密用途包括 HTTPS、AES-GCM 端到端同步和备份，以及导入 MDX 词典时对 Salsa20/8 和词典格式自带 XOR 混淆的解码。包内也包含 `BouncyCastle.Cryptography`。首次上传后，在 **App Store Connect → TestFlight → 对应构建版本的“缺少合规性声明”** 中按该构建实际包含的功能申报。需要提交材料时，以 [Apple 的出口加密文档要求](https://developer.apple.com/help/app-store-connect/reference/app-information/export-compliance-documentation-for-encryption/) 为准。

## 4. TestFlight 安装后的重点真机验证项

1. **PDF / EPUB / 排版与朗读**：用真实书籍打开、缩放、划词批注与后台语音朗读（验证 `libpdfium.framework`、`libSkiaSharp.framework`、`libHarfBuzzSharp.framework` 与后台音频）。
2. **桌面小组件**：添加“继续阅读”“阅读数据”“阅读之树”，确认跳转 `libzora://` 与“京华老宋”字体加载正常。
3. **双端真实 iCloud 同步**：按 [iCloud 同步说明](icloud-sync.md#验证) 在 TestFlight 真机与已签名 macOS 端完成 5 项回归检查。

## 5. 后续提交 App Store 正式审核前需再确认的事项

- 若后续在 App Store 公开发行：准备 **iPhone（6.9"）与 iPad（13"）** 截图（Universal 应用必须同时提供两者），并在真机/模拟器实测 iPad 横竖屏与分屏布局。
- 评估随包分发的第三方 GPL 代码（`KindleUnpack` 与 `MdxParser/encrypt/MiniLZO.cs`，见 [第三方许可说明](third-party-licenses.md)）在 App Store 条款下的处理方式。
- 可按需在 [官网隐私政策](../website/privacy.html) 中补充直接联系邮箱作为 Support URL / 隐私联系人。
