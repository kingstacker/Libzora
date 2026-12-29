# macOS 签名与 Apple 公证

Libzora 的 macOS DMG 支持 Developer ID 签名、Apple 公证和公证票据附加。
GitHub Actions 可以自动完成构建、签名、公证、票据附加和发布。
维护者也可以在本机登录钥匙串中完成签名和公证。

## GitHub Actions 签名与发布

在仓库 Settings → Secrets and variables → Actions 中配置以下 Secrets。
文档仅记录名称和用途，凭据内容须通过 Secrets 设置页面或 GitHub CLI 的标准输入写入。

| Secret | 内容 |
| --- | --- |
| `APPLE_CERTIFICATE_P12_BASE64` | 仅包含 Developer ID Application 证书及对应私钥的加密 `.p12` 文件，转为 Base64 |
| `APPLE_CERTIFICATE_PASSWORD` | 导出该 `.p12` 时设置的密码 |
| `APPLE_NOTARY_KEY_BASE64` | Developer 职能的 App Store Connect Team Key `.p8` 文件，转为 Base64 |
| `APPLE_NOTARY_KEY_ID` | 该 Team Key 的 Key ID |
| `APPLE_NOTARY_ISSUER` | 该团队的 Issuer ID |
| `APPLE_ICLOUD_PROVISIONING_PROFILE_BASE64` | 主应用 macOS Developer ID 描述文件，转为 Base64，须授权 iCloud 容器和团队前缀 App Group |
| `APPLE_SIGNING_IDENTITY` | 可选，用证书 SHA-1 或完整 Developer ID 身份名称指定证书，默认要求导入文件中恰好有一个有效 Developer ID 身份 |

从本机钥匙串导出 `.p12` 时只选择 Developer ID Application 身份。
原始私钥继续保留在本机钥匙串，CI 使用 Secrets 中的副本。
App Store Connect Team Key 在 Users and Access → Integrations 中创建，职能选择 Developer。
下载 `.p8` 后妥善保留本机或离线备份，Apple 只提供一次下载。

开发版在 **Development Build** 中选择 `dev` 分支和 `platform=all`。
一次启动后，工作流自动构建 Windows、Linux 和两个 macOS 架构，完成 Apple 公证后发布
GitHub pre-release。选择 `platform=macos` 会生成已签名公证的两个 DMG 构建产物。
`master` 分支的 Development Build 同样签名公证，其他分支用于 ad-hoc 构建预览。
正式版按照贡献规范从 `dev` 合入 `master`，合并或推送标签本身不会触发发布。维护者须按[发布指南](client-release.md)核对生产计划与摘要，再手动触发 **Release**。
重打已有标签时，应用源码使用标签提交，凭据处理脚本使用固定的工作流提交。

macOS runner 从 Secrets 建立临时私有钥匙串，验证公证 API 凭据并完成应用、安装器和 DMG
签名。Calibre 转换器在压缩前单独公证并附加票据。脚本提交最终 DMG 后立即记录
submission ID，等待 Apple 返回 `Accepted`，再为 DMG 附加并验证票据。
最终 DMG 通过 Gatekeeper 检查后进入发布产物。
缺少凭据、签名失败或公证未通过会阻止发布。

每个 macOS job 的时限为六小时。Apple 长时间排队或服务错误导致工作流失败时，
运行页面会保留公证 submission ID 和公开响应 JSON，保留十四天，供查询和排查。
该工作流在同一次运行内等待公证，重新运行会重新构建和提交。
临时钥匙串和私钥文件在构建完成、失败或取消后的清理步骤中移除，临时目录只用于凭据，
产物上传路径只包含最终 DMG 或公开公证响应。

GitHub 托管 runner 可以直接访问 Apple。维护者本机下载使用已配置的终端代理。

## GitHub Actions 构建，在本机签名

在 GitHub Actions 的 **Development Build** 工作流选择需要的分支和 `platform=macos`，
等待两个架构的构建成功。本机签名使用登录钥匙串中的 Developer ID Application 私钥。
用 Apple 账户的 App 专用密码设置本机公证凭据，命令会交互式读取密码。

```sh
xcrun notarytool store-credentials libzora-notary --apple-id 'your-apple-id' --team-id 'YOURTEAMID'
```

复制 Actions 运行页面 URL 中的数字编号，在已登录 GitHub CLI 的 Mac 上运行：

```sh
bash scripts/sign-macos-build.sh RUN_ID
```

命令核对运行来源、提交和下载产物的 SHA-256，然后对原 DMG 中的应用和安装器重新签名，
生成新 DMG 并完成 Apple 公证。最终的两个 DMG 和 `SHA256SUMS.txt` 位于
`artifacts/macos-signed/<开发版版本>/`。重签不会解压并重新公证内嵌的 Calibre 转换器。
如需分发，请确认原构建已在压缩前完成转换器公证。
需要核对提交时可设置 `LIBZORA_EXPECTED_COMMIT` 为完整 commit SHA。
`--check` 可单独验证两个原始构建包。使用公证配置前先在本机完成账户验证。

命令默认从 `~/Library/Application Support/Libzora/macOS Signing/` 读取
`Libzora_DeveloperID.provisionprofile`，将主应用的 iCloud 授权带入最终包。
可通过 `APPLE_ICLOUD_PROVISIONING_PROFILE` 指定其他文件，或设置
`APPLE_REQUIRE_ICLOUD=1` 要求该文件必须存在。描述文件须为 macOS Developer ID 类型，
授权 `io.github.kingstacker.libzora` 和与构建通道一致的容器。预发布包使用 `iCloud.com.kingstacker.libzora.beta`，正式包使用 `iCloud.com.kingstacker.libzora`，不得混用。

带有 `LibzoraWidgetAppGroup` 元数据的新构建会在本机签名时写入团队前缀的共享组名。
历史构建保留编译时的 `group.com.kingstacker.libzora`，并使用同一目录中的
`Libzora_Widgets_DeveloperID.provisionprofile` 授权小组件访问该组。
`APPLE_WIDGET_PROVISIONING_PROFILE` 可覆盖该路径。小组件描述文件须授权
`io.github.kingstacker.libzora.widgets` 和使用的共享组。

Actions 下载遵循当前终端的代理配置。完整下载通过摘要校验后缓存到
`~/Library/Caches/Libzora/macOS Actions/<RUN_ID>/`，重试时会再次核对摘要并复用缓存。
需要重复生成同一版本时，将另一个输出目录作为第二个参数传入。
每个架构先分别完成 `Libzora.app`、安装器和最终 DMG 的签名，再将两个最终 DMG
依次提交到 Apple，并行等待公证结果，公证通过后附加并验证票据。Apple 公证 DMG 时会递归校验内嵌的
安装器、主应用和小组件。脚本在本机生成 DMG 和校验文件，不会上传到 GitHub。

换电脑时，签名私钥需要从旧 Mac 的钥匙串导出为加密 `.p12` 并转移到新 Mac。
Apple 网站提供证书公钥和描述文件下载，原私钥的恢复依赖本机备份。

## Apple 私钥和凭据保管规则

维护者授权的 CI 自动发布允许将签名和公证凭据存入 GitHub Actions Secrets。
本机原件和离线备份须妥善保管。禁止将 `.p12`、`.p8`、`.key`、私钥 PEM、密码及其
加密或 Base64 内容提交到仓库。
禁止将真实凭据内容写入 Markdown、源码、Issue、PR、智能体消息、日志、截图或构建产物。
文档中的命令使用占位符。CI 凭据仅通过 Secrets 注入受信任的发布工作流，
本机签名通过登录钥匙串或受保护的 API Key 文件完成认证。

Apple 证书服务接收 CSR，公证和 TestFlight 服务接收已签名的软件包。正式签名的软件包
包含证书公钥、Team ID 和所需权限描述。换机用的加密 `.p12` 备份由维护者通过本地或
离线介质保管和转移。

## 提交与推送 GitHub 前的严格审查

1. 每次提交前检查完整暂存差异和文件清单，覆盖新增、修改、删除、重命名及二进制文件，
   排查真实凭据、签名资产、个人路径、设备标识和用户数据。
2. 每次推送前检查所有待推送提交的完整差异，逐项审查 `.github/workflows/`、`scripts/`、
   依赖与包源配置、MSBuild 构建事件、应用及测试代码、打包和上传路径，排查异常命令执行、
   混淆载荷、未授权外联及凭据、同步密钥、环境变量或书库数据外传。
3. 检查日志和产物范围，禁止打印或打包临时私钥与密码，禁止向不可信 fork PR 暴露凭据，
   禁止引入暴露 Secrets 的 `pull_request_target` 工作流。开发 PR 的目标为 `dev`。
4. 审查发现的问题必须在提交或推送前处理。跳过编译和测试时仍须执行安全审查，合并进
   `dev` 或 `master` 前再次审查完整 PR。详见项目贡献规范。

[CONTRIBUTING.md](../CONTRIBUTING.md#security-review-before-committing-and-pushing)

## 1. 前提

- 加入 [Apple Developer Program](https://developer.apple.com/programs/)（个人或公司账号）。
- 在开发者账号的 **Certificates, Identifiers & Profiles** 中确认 App ID
  `io.github.kingstacker.libzora`（或你自定义的 Bundle ID）已存在。
- 公证需要能联网访问 Apple 服务，签名用的 Mac 必须能访问
  `appstoreconnect.apple.com` 和 `notarytool` 端点。

## 2. 创建 Developer ID Application 证书

在 Mac 上创建证书。

1. 打开“钥匙串访问” → 证书助理 → 从证书颁发机构请求证书，生成 CSR。
2. 登录 [developer.apple.com](https://developer.apple.com/account/resources/certificates/list)，
   新建 **Developer ID Application** 证书并上传 CSR。
3. 下载 `.cer`，双击导入钥匙串，确认证书和私钥都在“登录”钥匙串中。
4. 需要本地或离线备份时，在钥匙串中导出加密 `.p12`，由维护者保管。

检查证书名称：

```sh
security find-identity -v -p codesigning
# 应看到 "Developer ID Application: Your Name (TEAMID)"
```

## 3. 本机公证凭据

使用 Apple ID、App 专用密码和 Team ID，通过 `xcrun notarytool store-credentials`
在本机保存 `libzora-notary` profile。命令交互式读取密码。

使用本机 App Store Connect API Key 时，在 Apple 后台完成以下步骤。

1. 登录 [App Store Connect](https://appstoreconnect.apple.com) →
   **Users and Access** → **Integrations**（部分账号在 **Keys** 页）。
2. 创建 Team Key，权限至少为 **Developer**。
3. 记下 **Key ID** 和 **Issuer ID**，下载 `AuthKey_<KEYID>.p8`。
   `.p8` 只能下载一次。

下载的 `.p8` 按上述凭据规则保管，本机签名或上传通过文件路径使用它，CI 通过 Secrets 使用。

## 4. 本地手动验证

本机先准备 Developer ID 证书和公证 profile。下方使用预发布版本和匹配的 Beta 描述文件；不要用纯数字版本做开发预览。实际提交 Apple 公证前须取得授权。

```sh
xcrun notarytool store-credentials "libzora-notary" \
  --apple-id "you@example.com" \
  --team-id "TEAMID"

output="$(mktemp -d)"
APPLE_SIGNING_IDENTITY="Developer ID Application: Your Name (TEAMID)" \
APPLE_NOTARY_PROFILE=libzora-notary \
APPLE_REQUIRE_NOTARIZATION=1 \
APPLE_ICLOUD_PROVISIONING_PROFILE="/absolute/path/Libzora.provisionprofile" \
APPLE_REQUIRE_ICLOUD=1 \
  bash scripts/build-macos-release.sh 1.1.9-dev.1 "$output" osx-arm64
```

脚本按以下步骤完成签名和公证。

1. 在压缩前对 Calibre 转换器单独签名、公证并附加票据。
2. 启用 hardened runtime，按各可执行文件所需权限签名小组件、嵌套代码和 `Libzora.app`。
3. 构建并签名内嵌 `Libzora.app` 的安装器，对安装器和主应用执行 `codesign --verify --deep --strict`。
4. 生成并签名 DMG。安装器目录名为 ` .app`，显示名称为 `Install Libzora` 或 `安装 Libzora`。
5. 提交最终 DMG 供 Apple 公证，检查范围包括安装器、主应用和小组件。
6. 为 DMG 附加并验证票据，再执行 Gatekeeper 检查。

## 5. 验证结果

```sh
dmg="$output/Libzora-1.1.9-dev.1-osx-arm64.dmg"
spctl -a -vvv -t open --context context:primary-signature "$dmg"
xcrun stapler validate "$dmg"
```

在未安装过 Libzora 的干净 Mac 上首次双击 DMG 并双击中间的安装图标自动安装到“应用程序”，应该不再出现
“无法验证开发者”的提示。

## 6. 常见失败原因

- **The signature of the binary is invalid**：有嵌套 Mach-O 没有签名，或签名后又修改了文件。
- **The executable does not have the hardened runtime enabled**：漏了
  `--options runtime`。
- **The executable requests the com.apple.security.get-task-allow entitlement**：
  使用 Debug 构建或带调试 entitlement 的证书发布；Release 构建不应包含它。
- **Invalid Bundle Identifier**：`CFBundleIdentifier` 与证书/描述文件不匹配。
- **Package Invalid** 但日志没有细节：用
  `xcrun notarytool log <submission-id> --key ...` 下载具体日志。
- codesign 找不到签名身份时，用 `security find-identity -v -p codesigning` 检查本机
  Developer ID 证书和对应私钥是否可用。

Ad-hoc 构建的手动放行步骤见 [macos-adhoc-install.md](macos-adhoc-install.md)。
