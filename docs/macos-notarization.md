# macOS 签名与 Apple 公证

Libzora 的 macOS DMG 支持 Developer ID 签名、Apple 公证和公证票据附加。
签名可以在维护者的 Mac 完成，也可以由配置了发布凭据的 CI 完成。

## GitHub Actions 构建，在本机签名

在 GitHub Actions 的 **Development Build** 工作流选择 `platform=macos`，
等待两个架构的构建成功。Developer ID Application 私钥留在本机登录钥匙串中。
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
`artifacts/macos-signed/<开发版版本>/`。发布时使用该目录里的文件。
需要核对提交时可设置 `LIBZORA_EXPECTED_COMMIT` 为完整 commit SHA。
`--check` 可单独验证两个原始构建包。使用公证配置前先在本机完成账户验证。

命令默认从 `~/Library/Application Support/Libzora/macOS Signing/` 读取
`Libzora_DeveloperID.provisionprofile`，将主应用的 iCloud 授权带入最终包。
可通过 `APPLE_ICLOUD_PROVISIONING_PROFILE` 指定其他文件，或设置
`APPLE_REQUIRE_ICLOUD=1` 要求该文件必须存在。描述文件须为 macOS Developer ID 类型，
授权 `io.github.kingstacker.libzora` 和 `iCloud.com.kingstacker.libzora`。

带有 `LibzoraWidgetAppGroup` 元数据的新构建会在本机签名时写入团队前缀的共享组名。
历史构建保留编译时的 `group.com.kingstacker.libzora`，并使用同一目录中的
`Libzora_Widgets_DeveloperID.provisionprofile` 授权小组件访问该组。
`APPLE_WIDGET_PROVISIONING_PROFILE` 可覆盖该路径。小组件描述文件须授权
`io.github.kingstacker.libzora.widgets` 和使用的共享组。

Actions 下载遵循当前终端的代理配置。完整下载通过摘要校验后缓存到
`~/Library/Caches/Libzora/macOS Actions/<RUN_ID>/`，重试时会再次核对摘要并复用缓存。
需要重复生成同一版本时，将另一个输出目录作为第二个参数传入。
应用、安装器和最终 DMG 会依次提交 Apple 公证，每一步通过后都附加并验证票据。
GitHub 发布步骤使用最终输出目录中的 DMG 和校验文件。

换电脑时，签名私钥需要从旧 Mac 的钥匙串导出为加密 `.p12` 并转移到新 Mac。
Apple 网站提供证书公钥和描述文件下载，原私钥的恢复依赖本机备份。

## GitHub Actions 自动签名

以下章节说明在受控的发布作业内配置签名时需要的 Apple 资产和 secrets。

## 1. 前提

- 加入 [Apple Developer Program](https://developer.apple.com/programs/)（个人或公司账号）。
- 在开发者账号的 **Certificates, Identifiers & Profiles** 中确认 App ID
  `io.github.kingstacker.libzora`（或你自定义的 Bundle ID）已存在。
- 公证需要能联网访问 Apple 服务，CI runner 必须能访问
  `appstoreconnect.apple.com` 和 `notarytool` 端点。

## 2. 创建 Developer ID Application 证书

在 Mac 上：

1. 打开“钥匙串访问” → 证书助理 → 从证书颁发机构请求证书，生成 CSR。
2. 登录 [developer.apple.com](https://developer.apple.com/account/resources/certificates/list)，
   新建 **Developer ID Application** 证书并上传 CSR。
3. 下载 `.cer`，双击导入钥匙串，确认证书和私钥都在“登录”钥匙串中。
4. 在钥匙串中右键该证书 → 导出，格式选 `.p12`，设置一个密码。

检查证书名称：

```sh
security find-identity -v -p codesigning
# 应看到 "Developer ID Application: Your Name (TEAMID)"
```

## 3. 创建公证凭据（推荐 App Store Connect API Key）

1. 登录 [App Store Connect](https://appstoreconnect.apple.com) →
   **Users and Access** → **Integrations**（部分账号在 **Keys** 页）。
2. 创建 Team Key，权限至少为 **Developer**。
3. 记下 **Key ID** 和 **Issuer ID**，下载 `AuthKey_<KEYID>.p8`。
   `.p8` 只能下载一次。

也可以使用 Apple ID + App 专用密码 + Team ID，通过
`xcrun notarytool store-credentials` 在本机保存一个 profile；CI 更推荐 API Key。

## 4. 配置 GitHub Actions secrets

在仓库 **Settings → Secrets and variables → Actions** 添加：

| Secret | 内容 |
| --- | --- |
| `APPLE_CERTIFICATE_P12_BASE64` | `.p12` 文件的 Base64 |
| `APPLE_CERTIFICATE_PASSWORD` | 导出 `.p12` 时设置的密码 |
| `APPLE_NOTARY_KEY_BASE64` | `AuthKey_<KEYID>.p8` 的 Base64 |
| `APPLE_NOTARY_KEY_ID` | API Key 的 Key ID |
| `APPLE_NOTARY_ISSUER` | App Store Connect 的 Issuer ID |
| `APPLE_ICLOUD_PROVISIONING_PROFILE_BASE64` | Developer ID 描述文件的 Base64；须授权 `io.github.kingstacker.libzora`、共享容器 `iCloud.com.kingstacker.libzora` 和 CloudDocuments |
| `APPLE_SIGNING_IDENTITY` | 可选，例如 `Developer ID Application: Your Name (TEAMID)`；不填则自动从证书中查找 |
| `APPLE_KEYCHAIN_PASSWORD` | 可选，临时 keychain 密码；不填则自动生成 |

在 macOS 上生成 Base64：

```sh
base64 -i certificate.p12 | tr -d '\n' | gh secret set APPLE_CERTIFICATE_P12_BASE64
base64 -i AuthKey_XXXXXXXXXX.p8 | tr -d '\n' | gh secret set APPLE_NOTARY_KEY_BASE64
gh secret set APPLE_NOTARY_KEY_ID
gh secret set APPLE_NOTARY_ISSUER
gh secret set APPLE_CERTIFICATE_PASSWORD
```

### Secrets 安全与 PR 审核规则

公开仓库允许任何人 clone、fork 和提交 PR，因此维护者在合并代码前须遵守以下审核规则：

1. **区分保密凭据与公开元数据**：
   - `.p12` 私钥、导出密码、`.p8` API Key 仅存在 GitHub Actions Secrets 中，不进入 Git 仓库，也不会随 clone/fork 泄露。
   - 签名后的 `.app` / `.dmg` 会公开包含证书名称（个人账号通常显示实名拼音，公司账号显示公司名）和 Team ID；`Contents/embedded.provisionprofile` 仅包含 App ID、Team ID、权限声明及证书公钥，不含私钥。
2. **严禁对不可信 PR 暴露 Secrets**：
   - 外部 PR 只允许触发普通 `pull_request` 工作流（如 `.github/workflows/cross-platform.yml`），**禁止**新增会向 fork PR 注入 Secrets 的 `pull_request_target` 触发器。
   - `.github/workflows/release.yml` 仅允许在受保护的 `master` / `v*` 标签或维护者手动 `workflow_dispatch` 时读取 `APPLE_*` Secrets；所有外部 PR 目标分支必须是 `dev`，禁止直接合入 `master`。
3. **合入 `dev` / `master` 前必查敏感路径与恶意代码**：
   - **恶意代码与供应链审查**：审查 PR 全部 Diff（含应用源码、测试、安装器、依赖与构建配置如 `.csproj`、`Directory.Build.*`、`nuget.config`、MSBuild 构建事件、第三方包变更），确认不存在隐蔽命令执行、混淆/加密载荷、可疑二进制、未授权网络外联，或窃取用户本地书库、同步密钥、配置文件及环境变量的代码。
   - **CI 与打包脚本审查**：逐行检查 `.github/workflows/`、`scripts/`（特别是 `scripts/build-macos-release.sh`、`scripts/prepare-macos-icloud-signing.py`）的改动，确认没有打印环境变量、发起外部网络请求、或将 `$RUNNER_TEMP` 中的 `.p12` / `.p8` / `.provisionprofile` 打包进 Release 产物或 workflow artifacts 的行为。
4. **本地与权限加固建议**：
   - 生成 Base64 时保持单行无换行（`tr -d '\n'`），配置完及时清理本地导出的临时凭据，严禁提交到 Git。
   - 如仓库有其他协作者，可将 `APPLE_*` Secrets 放入受人工审批保护的 GitHub **Environment**（如 `release`）并开启 **Required reviewers**。

## 5. 本地手动验证

本机也要先有 Developer ID 证书和公证 profile：

```sh
xcrun notarytool store-credentials "libzora-notary" \
  --apple-id "you@example.com" \
  --team-id "TEAMID" \
  --password "app-specific-password"

APPLE_SIGNING_IDENTITY="Developer ID Application: Your Name (TEAMID)" \
APPLE_NOTARY_PROFILE=libzora-notary \
APPLE_ICLOUD_PROVISIONING_PROFILE="/absolute/path/Libzora.provisionprofile" \
APPLE_REQUIRE_ICLOUD=1 \
  bash scripts/build-macos-release.sh 1.1.3 artifacts/macos osx-arm64
```

脚本会：

1. 用 hardened runtime + entitlements 签名所有 Mach-O；
2. 生成并签名 `Libzora.app`；
3. 公证并 staple `Libzora.app`；
4. 构建并签名内嵌 `Libzora.app` 的单图标安装器 `Install Libzora.app`，并公证、staple 它；
5. 生成只包含居中 `Install Libzora.app` 图标的 DMG；
6. 签名、公证并 staple DMG；
7. 对外层与内嵌 app 执行 `codesign --verify --deep --strict`。

## 6. 验证结果

```sh
spctl -a -vvv -t exec /Applications/Libzora.app
# accepted
# source=Notarized Developer ID

spctl -a -vvv -t open --context context:primary-signature Libzora-1.1.3-osx-arm64.dmg
xcrun stapler validate Libzora-1.1.3-osx-arm64.dmg
```

在未安装过 Libzora 的干净 Mac 上首次双击 DMG 并双击中间的安装图标自动安装到“应用程序”，应该不再出现
“无法验证开发者”的提示。

## 7. 常见失败原因

- **The signature of the binary is invalid**：有嵌套 Mach-O 没有签名，或签名后又修改了文件。
- **The executable does not have the hardened runtime enabled**：漏了
  `--options runtime`。
- **The executable requests the com.apple.security.get-task-allow entitlement**：
  使用 Debug 构建或带调试 entitlement 的证书发布；Release 构建不应包含它。
- **Invalid Bundle Identifier**：`CFBundleIdentifier` 与证书/描述文件不匹配。
- **Package Invalid** 但日志没有细节：用
  `xcrun notarytool log <submission-id> --key ...` 下载具体日志。
- CI 中 `security import` 后 codesign 找不到钥匙：检查
  `security set-key-partition-list` 是否执行，以及 `APPLE_KEYCHAIN_PASSWORD` 是否一致。

Ad-hoc 构建（未配置上述 secrets）不会公证，仍需要
[macos-adhoc-install.md](macos-adhoc-install.md) 中的手动放行步骤。
