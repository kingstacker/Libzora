# 客户端发版

打开 **GitHub Actions → [Release](../.github/workflows/release.yml) → Run workflow**。一次选择分支、部署环境、版本和操作。以下版本仅作示例，必须高于当前稳定版，且标签和 Release 均未使用。

| 分支 | `deployment` | `version` | `mode` | `confirmation` | 结果 |
| --- | --- | --- | --- | --- | --- |
| `dev` | `beta` | `1.1.10-dev.1` | `dry-run`（默认） | 留空 | 只读预检 |
| `dev` | `beta` | `1.1.10-dev.1` | `package` 或 `publish` | 留空 | 仅打包或发布 GitHub 预发行版 |
| `master` | `stable-beta` | `1.1.10` | `dry-run` | 留空 | 桌面稳定版，国际区 Beta 账号，预检 |
| `master` | `stable-beta` | `1.1.10` | `package` | `PACKAGE BETA-ACCOUNTS 1.1.10` | 只打包，使用 Beta iCloud 描述文件 |
| `master` | `stable-beta` | `1.1.10` | `publish` | `PUBLISH BETA-ACCOUNTS 1.1.10` | 公开稳定版，仍须所有者审批 |
| `master` | `production` | `1.1.10` | `dry-run` | 留空 | 只读预检 |
| `master` | `production` | `1.1.10` | `package` | `PACKAGE 1.1.10` | 仅打包 |
| `master` | `production` | `1.1.10` | `publish` | `PUBLISH 1.1.10` | 打包后等待仓库所有者手动批准 |

- **1.1.10 桌面稳定版使用 `stable-beta`。** 它是发行组合，不是新的服务环境。`master`、中英文更新日志、稳定版标签、下载清单、回滚和 `client-production` 审批不变。三端主程序及 MCP 使用 `full-beta`，macOS 签名使用 Beta 描述文件；不切换到正式账号，不启用中国区。`ios_build` 必须留空，TestFlight 单独走受邀外测流程。`production` 仍只用于正式账号。
- `dry-run` 核对分支、工作流与源码 SHA、版本、现有标签与 Release、回滚版本、固定 API、上传域名、R2 摘要和 Apple 配置。它不访问签名凭据、不打包、不公证、不写标签。正式版预检会提示缺失的日志章节或无法确认的审批规则，实际发布时强制检查。真实证书、描述文件和公证权限在打包时检查。
- `package` 和 `publish` 都会签名并提交 macOS 公证，生成 Windows x64、Linux x64/arm64、macOS Intel/Apple Silicon 共八个文件，保留 14 天。`package` 只留 Actions 产物和摘要。`publish` 在同一次运行中完成构建与分发，重新触发会重新构建。Windows 沿用现有安装包与便携包流程，未验证 Authenticode。
- **发布前**按[签名指南](macos-notarization.md)配置 Developer ID、公证及分环境描述文件。将 `client-production` 限定到 `master`，将仓库所有者设为唯一必审人，允许本人审批自己发起的发布，禁止管理员绕过。`client-beta` 限定到 `dev`。保护这两个分支和工作流变更。仅在稳定版准备分支维护中英文变更日志，通过 PR 合入 `dev`，再由维护者合入 `master`。Beta 不检查也不生成变更说明。
- **正式审批**在 macOS 公证完成后开始。核对 Summary 中的提交、回滚版本、计划摘要与八个文件的 SHA-256，在 45 分钟内打开本次 Actions 运行，点击 **Review deployments**，勾选 `client-production`，再点 **Approve and deploy**。发起和审批可以是同一个人，填写确认词不能代替这一步。发布前重新核对计划、文件、分支和版本。已有标签、已有 Release、并发冲突或分支前移都会停止。若标签已创建但上传失败，人工核查对应提交和草稿，不自动覆盖或移动标签。`Development Build` 仅保留预览，Windows 打包由两个流程共用。

## 公开下载 Beta，账号仅限受邀者

`website/index.html` 的 `#beta` 将两个平台的开放状态分开管理。两项默认留空（待开放），审核和验收前不要填写。它们只控制官网入口，不能授予账号或改变客户端环境。

- 桌面：在 `dev` 完成 Beta 发布、核对签名、校验和与沙盒路由后，把已批准的完整 `vX.Y.Z-dev.N` 标签填入 `data-desktop-tag`。仅当 `/update-manifest-dev.json` 返回该版本且安装包和地址校验通过才展示下载。开发清单改版后须重新验收并更新标签；不得回退到稳定包或自动接受其它开发包。
- iOS：按[首轮受邀公测](ios-testflight.md#首轮受邀公测)完成外测审核和账号准入验收后，用 App Store Connect 确认的公开加入链接填写 `data-testflight-url`。不使用内部专用构建或个人邀请链接。
- 发布前运行 `node --test scripts/test-public-updates.mjs scripts/test-website-downloads.mjs`，确认稳定版入口不受影响。要暂停官网分发，清空对应属性并更新静态站点。已分享链接须在对应发布平台另行管理；关闭注册或撤销资格是独立的服务端操作。

## 可选格式转换组件

桌面应用和 Calibre 分别发版。`scripts/calibre-components.lock.json` 锁定最终成品，`scripts/calibre-bundles.lock.json` 锁定制作输入，两者不能混用。现有 **9.21.0-r1** 直接复用 [v1.1.11-dev.1](https://github.com/kingstacker/Libzora-components/releases/tag/v1.1.11-dev.1) 的 11 个附件：保留原标签、预发行标记、签名和下载地址，不复制、不改名、不清理。此标签仅代表这批组件的存放位置，不决定客户端发布渠道。

- 平时只运行 `Release` 或 `Development Build`。桌面包写入锁定的组件标签、文件名、大小、SHA-256，附带 KFX Input 和许可证，不下载或生成转换器和源码包。正式发布前后两次核验同一个组件 Release 的 ID、状态、地址及全部附件摘要，纳入审批摘要。若不匹配，先排查，不能直接改用 latest、重建或覆盖旧标签。客户端自身的签名、公证和发布审批不变。
- 用户主动安装时，先取 `https://dl.libzora.org/calibre/<转换器版本>/<最终压缩包 SHA-256>/<文件名>`，不可用时回退到 `Libzora-components` 中锁定的组件标签。相同摘要复用每用户已有的安装目录；本机安装、启动、导入、普通阅读不发起下载。1.1.10 仍使用历史地址，不移动原资产。

### 已安装转换器的独立更新

支持此功能的桌面版本可在 Calibre 设置中手动检查更新。仅应用管理的转换器显示入口，手动指定的外部安装不受影响。检查仅请求固定的 [公开签名清单](https://raw.githubusercontent.com/kingstacker/Libzora-components/main/calibre-manifest.json)，不带书籍或账号信息。客户端以内置公钥核验 ECDSA P-256 / SHA-256 签名后，再检查版本、最低兼容版本、平台和存档摘要；不接受远程指定的下载地址。用户确认后才下载，启动、导入和阅读不触发更新。新旧组件独立存放，通过启动探测才切换路径，可离线恢复仍在本机的原版。尚无此功能的旧客户端须先升级一次。

### 仅在更换组件时

1. 仅当 Calibre 升级、裁剪规则、签名或安全修复需要新成品时，按[构建输入指南](cross-platform.md#calibre-build-inputs)审核输入。版本不变则增加修订号（如 `v9.21.0-r2`），升级版本从 `-r1` 开始。先核对下载域名防刷规则是否允许新版本路径及两个架构的正式签名档，不用预签名包替代。不得将密钥或二进制提交到源码库。
2. 所有者在已审核的 `dev` 上手动运行 [Calibre component revision](../.github/workflows/calibre-components.yml)，填写组件标签，填写最低兼容客户端版本（例如 `1.1.11`），确认栏填写 `PUBLISH ` 加完整标签。只有这条工作流创建组件发行版；不发布桌面应用。`client-beta` 的 `COMPONENTS_RELEASE_TOKEN` 仅允许写入 `kingstacker/Libzora-components` 的 Contents，Metadata 只读，到期前轮换。macOS 使用临时 Developer ID 和公证凭据，不导入 iCloud 描述文件。
3. 工作流先复核五对转换器和对应源码，再发布 11 个附件，导出 `Reviewed-component-lock` 供维护者审核。确认 R2 和 GitHub 可读、签名、公证、安装、离线复用和源码完整性后，将候选锁通过 PR 加入 `scripts/calibre-components.lock.json`。合并锁只用于更新后续客户端的首次安装基线，不是已安装用户独立升级的前提。不要重新发布已有标签；镜像失败只补镜像。
4. `component-signing` 环境只允许 `dev`，要求所有者审批，不允许管理员跳过。核对组件、来源提交、最低兼容版本和摘要后再审批。密钥 `CALIBRE_FEED_SIGNING_KEY` 只进入签名步骤，私钥不得归档。签名步骤和写入组件仓库的步骤分别复核候选清单及公开发行记录。更新 `main/calibre-manifest.json` 时检查旧签名、版本单调递增和文件 SHA；不允许覆盖同版或降级。后续更换签名公钥需先发布信任新公钥的客户端。

## 桌面下载双源（按需启用）

### 官网与更新清单的边缘部署

官网使用 Cloudflare Pages，`libzora.org` 指向 Pages 项目，`www` 指向根域并由 Worker 做 301。公开更新清单由 [public-updates.mjs](../scripts/public-updates.mjs) 单独托管，**不在 VPS 上刷新**。安装包仍按下文流程上传到独立公开下载桶并保留 GitHub 备用源。官网静态部署不得覆盖更新 Worker 或改动 `sandbox` 回源。

- Worker 只绑定公共 KV `MANIFESTS`。首次切换先导入已校验的 `stable`、`dev` 两条完整 JSON，禁止混入账号或私有桶凭据。定时触发器 `*/5 * * * *` 从 GitHub 官方发布元数据更新；检查 `refresh-status` 中的 `at`、`stable` 和 `dev`，不能只看清单 HTTP 200。失败时保留上一份有效记录，不降低版本号。新版本的镜像未就绪时先用 GitHub 单源，待完成标记和全部分片请求通过再切双源。
- Worker 路由：根域的 `/update-manifest.json*`、`/update-manifest-dev.json*`、`/release.json*`、`/_release.json*`、`/dl/*`、`/manual*`，以及 `www` 的 `/*`。所有清单禁用缓存。每次切换检查稳定版别名、开发版隔离、旧 `/dl/` 307、无效下载 410、16 个安装包 Range 与文件总长；首次发布仍须完成完整 SHA-256 验证。
- 离线回归：`node --test scripts/test-public-updates.mjs`。旧 VPS 的脚本和 Nginx 映射仅作为历史部署和紧急恢复参考，切勿与 Worker 同时作为权威清单发布者。

GitHub Releases 是永久归档。原始 `update-manifest.json` 只写 GitHub，不依赖镜像是否在线。`publish` 真正创建 Release 后才运行 [download-mirror.py](../scripts/download-mirror.py)，不改变签名、审批、标签或 GitHub 产物；默认关闭，`package`、`dry-run`、PR 和 Development Build 都不上传。镜像失败会在 Actions Summary 单独警告，不要重新发版。

### 1. 独立下载桶和发布权限

- 新建**只存公开桌面安装包及其公开构建依赖**的 R2 Standard 桶，绝不复用用户云存储桶或凭据。通过 R2 Custom Domains 绑定 `dl.libzora.org`，关闭 `r2.dev`。启用 HTTPS，支持原始字节 Range；禁止内容转换、压缩和交互式浏览器挑战。对带版本号的成功响应启用缓存（包含 `.deb`，30 天），404 等失败响应 TTL 设为 0，避免上传前的探测造成负缓存。根域三个清单 URL 绕过缓存。不需要 Worker。
- 在受保护的 `client-production` 和 `client-beta` 环境分别配置专用 S3 凭据，仅能对下载桶列举、读、写和删除对象。环境 Secrets：`DOWNLOAD_R2_ACCOUNT_ID`、`DOWNLOAD_R2_BUCKET`、`DOWNLOAD_R2_ACCESS_KEY_ID`、`DOWNLOAD_R2_SECRET_ACCESS_KEY`。环境变量 `DOWNLOAD_R2_BUCKET_SHA256` 为桶名原始 UTF-8 字节的 SHA-256 小写十六进制（无换行、无前缀）。不要把真实桶名或密钥提交到仓库、打印到日志或传给 VPS。两个环境均可写此公开桶，须保护两个分支和工作流，禁止不受信任的代码使用发布环境。
- 发布端需要 Python 3.9+ 和支持 `s3api put-object --if-none-match` 的 AWS CLI v2。上传前对照 GitHub Release API 的 `digest`、大小和 `SHA256SUMS.txt` 核实八个安装包；只补缺失对象，同名不覆盖。用公开域名流式复核 SHA-256，检查 `bytes=0-0` 返回 206、正确总长和范围；全部通过后才上传 `SHA256SUMS.txt` 作为完成标记。历史版本缺少 GitHub SHA-256 元数据时不绕过校验。

[Calibre 预制包](cross-platform.md#calibre-build-inputs)使用独立的 `calibre/` 前缀。只有独立组件工作流在启用 `DOWNLOAD_R2_ENABLED` 时同步五个已发布的成品，按摘要复用已有对象。桌面版不重新上传组件，版本清理不处理此前缀。组件镜像修复：在可信发布机备齐该批 11 个原始附件后执行 `python3 -I scripts/download-mirror.py mirror-components --tag "$COMPONENT_TAG" --directory "$COMPONENTS"`，只补缺失对象并校验完整下载，不创建标签或清理其他版本。`publish --components` 仅适用于历史同标签布局。

### 2. 历史方案：VPS 刷新（Pages 方案不启用）

将脚本安装到 `/opt/libzora/download-mirror.py`，由普通服务账号运行，只有该账号可写 `/var/lib/libzora-downloads`，Nginx 只读。脚本只访问公开 GitHub API 和下载域名，无需 SSH 部署凭据或 GitHub Token。先各运行一次以下命令，确认文件可读；每个通道使用独立锁。建议用户 crontab 每四分钟刷新，错开两个通道（共约 30 次 GitHub API 请求/小时）：

```cron
*/4 * * * * flock -n /var/lib/libzora-downloads/stable.lock python3 -I /opt/libzora/download-mirror.py refresh --channel stable --directory /var/lib/libzora-downloads
2-59/4 * * * * flock -n /var/lib/libzora-downloads/dev.lock python3 -I /opt/libzora/download-mirror.py refresh --channel dev --directory /var/lib/libzora-downloads
```

稳定版读取 GitHub latest，开发版从最近 100 条中按版本号选择最新 `-dev.N`。GitHub 不可用或资产缺失时保留原文件；新版本镜像未就绪时先提供 GitHub 单源，不阻塞更新。完成标记与 GitHub 摘要相符、所有安装包分段探测通过后，原子替换同一份清单。安装包和校验文件的 `browser_download_url` 指向下载域名，`mirror_urls` 为对应 GitHub 文件。开发版不带日志。已切换的相同版本不反复探测大文件。

在官网 HTTPS `server` 中合并以下示例（替换冲突的旧规则，不要盲目追加）。稳定版地址映射同一文件，静态站重新部署不会覆盖它。若站点还提供 `/release.json`，与 `/_release.json` 一样映射，并将清单和 `/dl/` 路径排除在 CDN 缓存之外。只有 Libzora 包和发布元数据的历史直链用 307 到永久归档，避免历史版本在 R2 清理后失效；不生成旧品牌别名或校验行，其他 `/dl/` 路径返回 410。下载任务只刷新版本信息，不拉取或重写网页，静态站单独部署。

```nginx
location = /_release.json {
    alias /var/lib/libzora-downloads/update-manifest.json;
    default_type application/json;
    add_header Cache-Control "no-store" always;
}
location = /update-manifest.json {
    root /var/lib/libzora-downloads;
    default_type application/json;
    add_header Cache-Control "no-store" always;
}
location = /update-manifest-dev.json {
    root /var/lib/libzora-downloads;
    default_type application/json;
    add_header Cache-Control "no-store" always;
}
location ~ ^/dl/(v[0-9]+\.[0-9]+\.[0-9]+(?:-dev\.[0-9]+)?)/((?:Libzora-|libzora_)[A-Za-z0-9_.-]+|SHA256SUMS\.txt|update-manifest\.json)$ {
    return 307 https://github.com/kingstacker/Libzora/releases/download/$1/$2;
}
location /dl/ { return 410; }
```

### 3. 历史 VPS 方案的迁移、检查和回退

1. 在可信发布机上，从 GitHub 对应的已发布标签准备八个原包和 `SHA256SUMS.txt` 到单独的新目录，不在下载目录里执行脚本。使用安全凭据注入，与 Actions 同名设置账号、桶和摘要，访问密钥映射到 `AWS_ACCESS_KEY_ID`、`AWS_SECRET_ACCESS_KEY`。从受信任的仓库运行 `python3 -I scripts/download-mirror.py publish --tag "$TAG" --packages "$PACKAGES"`（标签含 `v`）。可先补当前正式版、开发版，再按需补历史版；首次不加 `--prune`。失败重试同一命令，无需重发 GitHub Release。校验不符时停止，先调查原包、对象和缓存，不自动覆盖。
2. 部署新版官网、运行刷新，核对两个通道清单、官网 `_release.json`、旧链接 307、下载域名 206 和完整文件 SHA-256，确认自动更新、断点续传及 GitHub 备用下载；检查三网速度和 CDN 命中。确认配置与现有安全响应头兼容，`nginx -t` 通过后再平滑切换。停用旧安装包同步及基于日志的每日下载配额任务；验证完成、备份可恢复后另行确认清理 VPS 旧文件。
3. 最后在相应发布环境将 `DOWNLOAD_R2_ENABLED` 设为 `true`。以后 Actions 带 `--prune`，等待官网和客户端公开清单均指向该版双源后，只清理当前通道的过期镜像，保留最近 3 个正式版、1 个开发版；未切换不清理，不删除 GitHub 归档。若检查超时，确认 VPS 刷新后可在上述重试命令中追加 `--prune`。清理桶内对象不会立即清除边缘缓存，紧急撤回时还须清缓存。
4. 回退：关闭 `DOWNLOAD_R2_ENABLED`，暂停自动刷新，分别给上述 `refresh` 命令追加 `--github-only` 并核对线上三个地址。GitHub API 不通时恢复事先备份的 GitHub 单源清单。修复后重新启用刷新即可。无需改客户端地址。

## 本机离线预检

```sh
python3 -I scripts/release-preflight.py --deployment beta --version 1.1.9-dev.1 --ref refs/heads/dev
python3 -I scripts/release-preflight.py --deployment stable-beta --version 1.1.9 --ref refs/heads/master
```

`--ref` 仅模拟目标分支，省略时检查当前分支。本机不查询 GitHub、Apple 或业务服务。两套环境共用源码，国际区 Full Beta 仅向 `https://sandbox.libzora.org` 的账号和云控制接口发送 `X-Libzora-Full-Beta: 1` 与 `X-Libzora-Region: international`。握手失败或响应缺少标记时停止。正式账号模式固定 `https://api.libzora.org`，不带 Beta 标记。上传 Worker 不带账号路由头。中国区规则保持不变。

## iOS 本机签名与审核

填可选的 `ios_build` 后，Summary 提供绑定当前提交的 `scripts/package-ios.py` 命令。仅做 iOS 交接时选 `dry-run`。在签名 Mac 上使用对应干净分支和相同提交，按 [iOS 指南](ios-testflight.md)准备主应用和小组件分发描述文件、Apple Distribution 身份、Apple 登录、iCloud 和出口合规配置，先执行该命令核对参数。请单独在 App Store Connect 核实构建号未被使用。

- 导出时追加 `--out` 和仓库外的新目录。Beta 还要在确认专用容器的 Production schema 后追加 `--beta-schema-confirmed`，交接命令只导出内部 TestFlight 包。受邀外测须使用 [独立手动入口](ios-testflight.md#首轮受邀公测)。正式包会要求在终端确认独立计划摘要。两个渠道保留原包标识与 App Group，不能并排安装。当前未启用 APNs，意外的推送权限会阻止导出。
- 逐一核对 IPA、签名和 SHA-256 后，再单独选择上传、内测、提审或公开发布。Apple 决定审核结果。正式版单独构建，不晋级 Full Beta 包。即便同一正式构建先经 TestFlight，交易仍以 StoreKit 验证过的实际环境和服务端验单为准，生产端拒收沙盒交易。不得通过客户端开关替换收据环境。
- 打包不改动已安装应用、账号、书库或同步配置。两个渠道保留已有的会话和缓存范围。macOS 继续共用原有钥匙串保护密钥，禁止删除或轮换。回滚时使用上一版已验签桌面包，iOS 通常需要新构建与审核，不迁移环境数据。

## Local development and manual plan inspection

Build directly from the checkout, including local edits for development. The client needs no external Beta bindings. Run `python3 -I scripts/check-beta-config.py` to check the account origins, Worker hosts, R2 digests and Apple configuration offline. Desktop packaging defaults to Beta for prereleases and production accounts for X.Y.Z. For stable distribution with Beta accounts, select `stable-beta` on `master`; the workflow explicitly passes `full-beta` to all desktop packagers. Raw desktop builds default to Beta even in Release unless explicitly compiled with `LibzoraProductionAccounts=true`.

Prepare Beta first. Beta and production are the only deployment environments. This command only generates a local plan:

```sh
python3 -I scripts/client-release.py plan --out "${TMPDIR:-/tmp}"/libzora-sandbox-plan.json
```

- Use [the iOS Beta recipe](ios-testflight.md) for Debug device builds and
  TestFlight. Both use the same Beta account service, private Beta R2 bucket,
  Apple sandbox purchases, and the explicit Beta CloudKit container. Direct
  development uses its Development database; TestFlight uses its Production
  database. They do not share CloudKit data. The handoff defaults to internal-only TestFlight. An explicit local
  invited export is eligible for external review; access remains server-controlled.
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
