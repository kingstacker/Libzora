# Contributing to Libzora

Thanks for your interest in improving Libzora. This page describes the branch
model, review flow, and expectations for pull requests.

## Branch model

| Branch | Purpose |
| --- | --- |
| `dev` | Integration and default branch. **Development pull requests target `dev`.** Day-to-day work lands here first. |
| `master` | Protected release branch. Only the maintainer merges `dev` into it when preparing a release. |

`dev` is the repository's default branch, so clones, forks, and new pull
requests point at it automatically. If you opened a development pull request
against `master` by mistake, **switch its base branch to `dev`** before
requesting review.

Merging into `master` or pushing a tag does **not** publish a release. The
maintainer must explicitly dispatch the stable [Release workflow](.github/workflows/release.yml)
with `deployment=production`, `mode=publish`, the exact version and its confirmation.
Review the generated plan and checksums before the repository owner approves in `client-production`. The owner may approve their own dispatch.
See the [release guide](docs/client-release.md). Keep development PRs on `dev`.

## Workflow

Personal, low-risk changes such as copy, comments, small styling changes, or a
single small bug fix may be committed and pushed directly to `dev` by someone
with push access.

Features, larger changes or refactors, any changes to CI workflows, dependencies
(`*.csproj`, `Directory.Build.*`, `nuget.config`, or lockfiles), signing, or
releases, and all agent- or bot-generated changes must use a branch created from
`dev` and a pull request into `dev`. Batch related small requests on one branch
and in one pull request instead of opening a separate pull request for each.

For changes that use a pull request:

1. Fork the repository if needed and create a topic branch from `dev`:

   ```bash
   git fetch origin
   git checkout -b fix/kindle-reconnect origin/dev
   ```

2. Make a focused change. Add or update tests when behavior changes.
3. Build the relevant app and run the relevant tests locally (see below).
   Documentation-only changes do not require an application build.
4. Open a pull request with **`dev` as the base branch**. Fill in the template,
   including what changed and how you verified it.
5. A maintainer reviews the change. If adaptation is needed, the maintainer may
   push follow-up commits directly to your branch, so keep **Allow edits by
   maintainers** enabled. The pull request is then merged through GitHub so
   authorship and history are preserved.

Pull requests are merged with a merge commit or rebase; they are not
copy-pasted and closed. This keeps contributor credit and pull request links
intact.

## Security review before committing and pushing

Apple signing credentials may be stored in GitHub Actions Secrets for the
maintainer-authorized automated release workflow. Protect local originals and
offline backups. Never commit `.p12`, `.p8`, `.key`, private-key PEM data, passwords,
or encrypted/Base64 representations. Credential contents must never appear in
Markdown, source code, issues, PRs, agent messages, logs, screenshots, or build
artifacts. CI uses a temporary private keychain and directory on trusted release
events and reviewed refs, with cleanup on success and failure. Apple receives the
CSR and signed packages through its certificate, notarization, and TestFlight
services.

Before each commit, inspect the entire staged diff and file list, including binary
and renamed files. Before each GitHub push, inspect every outgoing commit and its
complete diff. Review workflows, scripts, dependencies, package sources, MSBuild
events, application code, tests, and archive/upload paths for credentials, local
signing assets, unexpected execution, unauthorized network calls, and exfiltration
of user data or environment variables. Resolve findings before committing or
pushing. Skipping builds or tests still requires security review. Review the full
PR again before merging into `dev` or `master`.

## Build and test

Install the SDK pinned in `global.json`, then run `dotnet workload restore Libzora.sln` before building. For iOS, also run `dotnet workload restore Libzora.Mobile.sln`.

Build the desktop app for your platform:

```bash
# macOS
dotnet build src/Libzora.Desktop.MacOS/Libzora.Desktop.MacOS.csproj

# Windows
dotnet build src/Libzora.Desktop.Windows/Libzora.Desktop.Windows.csproj

# Linux
dotnet build src/Libzora.Desktop.Linux/Libzora.Desktop.Linux.csproj
```

Run the fast test suites:

```bash
dotnet test tests/Libzora.App.Tests/Libzora.App.Tests.csproj
dotnet test tests/Libzora.Tests/Libzora.Tests.csproj
```

Headless UI, rendering, and GC stress tests are tagged `Slow` and excluded by
default. Run them deliberately with:

```bash
dotnet test tests/Libzora.App.Tests/Libzora.App.Tests.csproj -p:RunSlowTests=true
```

## Commit messages

Use short Conventional Commits-style subjects in the imperative mood:

```text
feat(reader): add shelf-to-reader opening transition
fix(macos): finish quitting after closing an open reader
docs: document the contribution workflow
```

Keep one logical change per commit when practical.

## Localization

User-facing strings live in the relevant resource catalogs rather than being
hard-coded in views. During development, maintain only Simplified Chinese
(`zh-CN`), English (`en-US`) and Traditional Chinese (`zh-Hant`). Preserve existing
translations for other languages; complete them after the version is stable.
Missing or outdated translations in those deferred languages do not block
ordinary development. See `AGENTS.md` for the current development scope, including
the temporary deferral of Android-specific work and validation.

## Changelog

Maintain `CHANGELOG.md` and `CHANGELOG.en.md` only when preparing a stable
release. Ordinary feature, bug-fix and other development branches must not change
either file or append `未发布` / `Unreleased` entries. Development builds and
pre-releases do not require, maintain or generate change notes; missing entries
must not block a development release.

On a dedicated stable-release preparation branch based on `dev`, review the
changes actually merged since the previous stable release and summarize them
once in matching version sections in both languages. Preserve release history
and incorporate any existing unreleased entries without losing their content.
Merge that preparation through a pull request into `dev`; the maintainer then
merges `dev` into `master` for the GitHub Actions stable-release workflow, which
reads the prepared version sections for the release and update manifest.
Development releases keep only build identification and download/checksum
instructions, not a changelog.

## License

By contributing, you agree that your contributions are licensed under the
repository's license.

## 简体中文约定

- `dev` 是集成分支和默认分支。有推送权限的人可以将个人低风险小改动（例如文案、注释、
  小样式调整或单个小缺陷修复）直接提交并推送到 `dev`。
- 功能开发、较大改动或重构、涉及 CI 工作流、依赖（`*.csproj`、`Directory.Build.*`、
  `nuget.config`、lockfile）、签名或发布的任何改动，以及所有 agent/bot 产生的改动，
  都必须从 `dev` 拉取分支并通过 PR 合入 `dev`。相关的小需求应放在同一分支和 PR 中，
  不必为每个需求单独开 PR。
- **开发 PR 的目标分支是 `dev`**。如果误开到了 `master`，提交审查前把 base 改为 `dev`。
- `master` 是受保护的发布分支，只由维护者在发版时从 `dev` 合并；合并或推送标签不会自动发版。
  正式发布须按[发布指南](docs/client-release.md)手动触发 Release，选择 `deployment=production`，
  填写版本、`mode=publish` 和对应确认词，核对自动生成的计划及产物摘要，由仓库所有者在 `client-production` 手动批准，允许本人发起并审批。
- PR 请保持改动聚焦，行为变化要补测试；本地运行相关构建和测试。纯文档改动无需构建应用。
- 需要适配时，维护者会直接向你的 PR 分支补提交（请保持 **Allow edits by
  maintainers** 开启），然后通过 GitHub 合并，保留作者署名和 PR 关联。
- 提交信息使用英文、Conventional Commits 风格，例如
  `fix(reader): ...`、`feat(macos): ...`。
- 维护者授权的自动发布流程可将 Apple 签名和公证凭据存入 GitHub Actions Secrets，
  本机原件和离线备份须妥善保管。禁止将 `.p12`、`.p8`、`.key`、私钥 PEM、密码及其
  加密或 Base64 内容提交到仓库，禁止将真实凭据内容写入 Markdown、源码、Issue、PR、
  智能体消息、日志、截图或构建产物。CI 仅在受信任的发布事件和已审查的分支使用凭据，
  导入临时私有钥匙串和目录，成功或失败后都清理。
- 每次提交前审查全部暂存差异与文件清单，每次推送 GitHub 前审查所有待推送提交的完整
  差异，覆盖二进制、重命名文件、工作流、脚本、依赖、包源、MSBuild 构建事件、应用与
  测试代码、打包和上传路径，排查凭据泄露、异常命令、未授权外联及用户数据或环境变量
  外传。发现问题必须先处理，跳过编译或测试时仍须审查；合并前再次审查完整 PR。
- 仅正式发版准备时维护中英文更新日志；普通功能、Bug 和其他开发分支不得修改
  `CHANGELOG.md` / `CHANGELOG.en.md`，也不追加 `未发布` / `Unreleased` 条目。
  开发版不要求、维护或生成更新日志，缺少条目不能阻止开发版构建或发布；保留开发版
  标识及下载、校验说明即可。
- 正式发版准备分支从 `dev` 拉取，按上次正式版之后实际合入的内容，一次汇总到两份日志
  的对应版本节，保留历史并纳入现有未发布条目，不丢失已有内容。准备 PR 合入 `dev`
  后，由维护者将 `dev` 合入 `master`，继续通过 GitHub Actions 读取正式版日志并发布。
