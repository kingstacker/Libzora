# 客户端发版

打开 **GitHub Actions → [Release](../.github/workflows/release.yml) → Run workflow**。一次选择分支、部署环境、版本和操作。以下版本仅作示例，必须高于当前稳定版，且标签和 Release 均未使用。

| 分支 | `deployment` | `version` | `mode` | `confirmation` | 结果 |
| --- | --- | --- | --- | --- | --- |
| `dev` | `beta` | `1.1.9-dev.1` | `dry-run`（默认） | 留空 | 只读预检 |
| `dev` | `beta` | `1.1.9-dev.1` | `package` 或 `publish` | 留空 | 仅打包或发布 GitHub 预发行版 |
| `master` | `production` | `1.1.9` | `dry-run` | 留空 | 只读预检 |
| `master` | `production` | `1.1.9` | `package` | `PACKAGE 1.1.9` | 仅打包 |
| `master` | `production` | `1.1.9` | `publish` | `PUBLISH 1.1.9` | 打包后等待仓库所有者手动批准 |

- `dry-run` 核对分支、工作流与源码 SHA、版本、现有标签与 Release、回滚版本、固定 API、上传域名、R2 摘要和 Apple 配置。它不访问签名凭据、不打包、不公证、不写标签。正式版预检会提示缺失的日志章节或无法确认的审批规则，实际发布时强制检查。真实证书、描述文件和公证权限在打包时检查。
- `package` 和 `publish` 都会签名并提交 macOS 公证，生成 Windows x64、Linux x64/arm64、macOS Intel/Apple Silicon 共八个文件，保留 14 天。`package` 只留 Actions 产物和摘要。`publish` 在同一次运行中完成构建与分发，重新触发会重新构建。Windows 沿用现有安装包与便携包流程，未验证 Authenticode。
- **发布前**按[签名指南](macos-notarization.md)配置 Developer ID、公证及分环境描述文件。将 `client-production` 限定到 `master`，将仓库所有者设为唯一必审人，允许本人审批自己发起的发布，禁止管理员绕过。`client-beta` 限定到 `dev`。保护这两个分支和工作流变更。仅在稳定版准备分支维护中英文变更日志，通过 PR 合入 `dev`，再由维护者合入 `master`。Beta 不检查也不生成变更说明。
- **正式审批**在 macOS 公证完成后开始。核对 Summary 中的提交、回滚版本、计划摘要与八个文件的 SHA-256，在 45 分钟内打开本次 Actions 运行，点击 **Review deployments**，勾选 `client-production`，再点 **Approve and deploy**。发起和审批可以是同一个人，填写确认词不能代替这一步。发布前重新核对计划、文件、分支和版本。已有标签、已有 Release、并发冲突或分支前移都会停止。若标签已创建但上传失败，人工核查对应提交和草稿，不自动覆盖或移动标签。`Development Build` 仅保留预览，Windows 打包由两个流程共用。

## 本机离线预检

```sh
python3 -I scripts/release-preflight.py --deployment beta --version 1.1.9-dev.1 --ref refs/heads/dev
python3 -I scripts/release-preflight.py --deployment production --version 1.1.9 --ref refs/heads/master
```

`--ref` 仅模拟目标分支，省略时检查当前分支。本机不查询 GitHub、Apple 或业务服务。两套环境共用源码，国际区 Full Beta 仅向 `https://sandbox.libzora.org` 的账号和云控制接口发送 `X-Libzora-Full-Beta: 1` 与 `X-Libzora-Region: international`。握手失败或响应缺少标记时停止。正式版固定 `https://api.libzora.org`，不带 Beta 标记。上传 Worker 不带账号路由头。中国区规则保持不变。

## iOS 本机签名与审核

填可选的 `ios_build` 后，Summary 提供绑定当前提交的 `scripts/package-ios.py` 命令。仅做 iOS 交接时选 `dry-run`。在签名 Mac 上使用对应干净分支和相同提交，按 [iOS 指南](ios-testflight.md)准备主应用和小组件分发描述文件、Apple Distribution 身份、Apple 登录、iCloud 和出口合规配置，先执行该命令核对参数。请单独在 App Store Connect 核实构建号未被使用。

- 导出时追加 `--out` 和仓库外的新目录。Beta 还要在确认专用容器的 Production schema 后追加 `--beta-schema-confirmed`，只导出内部 TestFlight 包。正式包会要求在终端确认独立计划摘要。两个渠道保留原包标识与 App Group，不能并排安装。当前未启用 APNs，意外的推送权限会阻止导出。
- 逐一核对 IPA、签名和 SHA-256 后，再单独选择上传、内测、提审或公开发布。Apple 决定审核结果。正式版单独构建，不晋级 Full Beta 包。即便同一正式构建先经 TestFlight，交易仍以 StoreKit 验证过的实际环境和服务端验单为准，生产端拒收沙盒交易。不得通过客户端开关替换收据环境。
- 打包不改动已安装应用、账号、书库或同步配置。两个渠道保留已有的会话和缓存范围。macOS 继续共用原有钥匙串保护密钥，禁止删除或轮换。回滚时使用上一版已验签桌面包，iOS 通常需要新构建与审核，不迁移环境数据。

## Local development and manual plan inspection

Build directly from the checkout, including local edits for development. The client needs no external Beta bindings. Run `python3 -I scripts/check-beta-config.py` to check the account origins, Worker hosts, R2 digests and Apple configuration offline. Desktop packaging selects Beta for prerelease versions and production for X.Y.Z. Raw desktop builds default to Beta even in Release unless explicitly compiled with `LibzoraProductionAccounts=true`.

Prepare Beta first. Beta and production are the only deployment environments. This command only generates a local plan:

```sh
python3 -I scripts/client-release.py plan --out "${TMPDIR:-/tmp}"/libzora-sandbox-plan.json
```

- Use [the iOS Beta recipe](ios-testflight.md) for Debug device builds and
  TestFlight. Both use the same Beta account service, private Beta R2 bucket,
  Apple sandbox purchases, and the explicit Beta CloudKit container. Direct
  development uses its Development database; TestFlight uses its Production
  database. They do not share CloudKit data. TestFlight export is internal
  only; public invitation access is a separate, server-controlled policy.
- Never replace a same-ID installation or migrate data as a side effect of
  packaging. Legacy QA binaries and isolated test fixtures are not release channels.
- Desktop Debug and prerelease packages use Full Beta by default on macOS,
  Windows and Linux. The executable pins the mode before opening any session.
  Normal development launches ignore account URL overrides. Mac Beta needs
  a matching profile for the Beta CloudKit container, which is not provided
  by an unsigned command-line build. A production-only profile cannot be used.
- To run local fixtures explicitly, use Debug with
  `-p:LibzoraDesktopFixture=true` and a separate test data root. It defaults
  to loopback, permits custom test endpoints but refuses the production host,
  and does not register official storage or CloudKit by default. The previous
  Mac QA flags remain available only to these isolated Debug fixtures.
  `python3 -I scripts/test-desktop-beta-modes.py` checks the executable
  policy without starting a GUI or contacting any Libzora service.
- No account backend, Worker, storage bucket, data, key or user session is
  switched by making this plan. Official cloud stays off in mainland China.

## Explicit production request and independent confirmation

Start from the exact reviewed, clean commit, and name the release channels,
including the previous stable desktop version for rollback:

```sh
python3 -I scripts/client-release.py plan --environment production \
  --version 1.2.3 --build 27 --channel desktop-stable \
  --channel ios-app-store-review --rollback 1.2.2 \
  --out "${TMPDIR:-/tmp}"/libzora-production-plan.json

python3 -I scripts/client-release.py confirm production "${TMPDIR:-/tmp}"/libzora-production-plan.json \
  --digest '<full SHA-256 from the plan>' --receipt "${TMPDIR:-/tmp}"/libzora-production-handoff.json
```

Read the plan's source SHA, version/build, fixed account VPS, Worker, storage
fingerprint, signing requirements, channels and rollback summary. The production
plan displays a SHA-256 bucket pin rather than its private name. The second command
requires the full typed phrase for that exact digest in a terminal and
rechecks the source, plan and expiry after the prompt (45 minutes). The
receipt is a local record only; it does not build or publish and is not
accepted as a deployment credential. No environment variable, pasted pipe
or `--yes` is a confirmation.

**Windows/macOS/Linux:** Release creates its own `desktop-stable` plan from the
immutable dispatch revision and latest stable rollback release after packaging.
Review the plan and package checksums in the run summary. The manual commands
above are optional local inspection tools. Only the `client-production` job can publish a stable release. The repository owner must
approve it manually and may also be the person who dispatched the run. Admin bypass stays disabled.
[GitHub environment setup](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments).

**iOS:** After approval and provisioning checks on a Mac, use the existing
`scripts/build-ios-testflight.sh --app-store VERSION BUILD OUTPUT_DIR --official-cloud`
for local production packaging only. The script refuses automatic upload
and pins the formal bundle and sandbox flag. It verifies the existing Apple
signing/profile requirements and statically inspects the actual IPA. The
artifact hash is separate from the source commit and plan hashes. iOS
TestFlight is not a production channel; choose the
approved IPA and App Store Connect action separately. Upload, internal
testing, App Review submission, Apple's approval and public release are not
the same action. No Apple action is performed by the plan tool.

## Before any production release

- Inspect effective release metadata and the exact signed artifact. Use
  `client-release.py scan-production` for unpackable archives. A desktop
  installer/disk image still needs its native signature and effective
  configuration verified after packaging. An archive scan is not signature
  verification, notarization, runtime proof, or approval.
- Stable packaging passes `LibzoraProductionAccounts=true` to compile in
  the fixed International account origin. The marked binary ignores account
  environment overrides and rejects alternate origins before login,
  membership and cloud control traffic. China remains local-only. The
  production session file is separate, signs in fresh, and never reads
  historical same-bundle sandbox credentials. Existing local book roots and
  self-storage settings stay put. An old self-storage profile bound to the
  sandbox remains paused until deliberately configured for the new account.
  Check this policy on the actual signed artifact before distribution.
- Production iOS will not deliver sandbox or Xcode StoreKit transactions to
  the production account verifier. Xcode can be tested only against an
  explicitly configured Debug fixture; dedicated R2 QA does not exchange
  Apple transactions. A TestFlight install is not production StoreKit
  verification. Use separately approved Apple sandbox testing for IAP.
- To suspend an issue, disable the official-cloud capability separately;
  hold on to the last stable signed packages. Desktop may roll back to those
  packages. iOS typically needs a new build and App Review. Never move sandbox
  accounts, keys, libraries or cloud records into production.

There is no production publishing command in this tool. No TestFlight,
tag push, release, account migration, or backend cutover has been performed.
