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

Releases are produced from `master` by `.github/workflows/release.yml` (on a
push to `master` or a `v*` tag). Changes merged directly into `master` skip
integration testing and can trigger a release, so `master` is protected.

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

## Build and test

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

User-facing strings live in the resource files used by
`src/Libzora.App`. If you add a string, add it for every supported language
rather than hard-coding text in a view.

## Changelog

Record user-visible changes in both `CHANGELOG.md` (`未发布`) and
`CHANGELOG.en.md` (`Unreleased`). Development releases display cumulative notes
since the latest published stable release, including any prepared versioned
sections. When preparing a stable release, move the entries to the matching
version sections in both files and clear the unreleased sections.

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
- `master` 是受保护的发布分支，只由维护者在发版时从 `dev` 合并；直接向 `master` 推送会
  触发发布工作流。
- PR 请保持改动聚焦，行为变化要补测试；本地运行相关构建和测试。纯文档改动无需构建应用。
- 需要适配时，维护者会直接向你的 PR 分支补提交（请保持 **Allow edits by
  maintainers** 开启），然后通过 GitHub 合并，保留作者署名和 PR 关联。
- 提交信息使用英文、Conventional Commits 风格，例如
  `fix(reader): ...`、`feat(macos): ...`。
