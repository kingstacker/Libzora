# Libzora 官网

静态站点，可直接预览。以下命令均在仓库根目录执行。

## 本地预览

```bash
python3 -m http.server --bind 127.0.0.1 -d website 8765
# http://127.0.0.1:8765/
```

## 发布构建

```bash
bash scripts/build_website.sh artifacts/website
```

省略参数时默认输出到 `artifacts/website`。已有目录不会先清空，发布前请使用新目录。脚本还会更新 `website/` 中的源文件；只想查看页面时不必运行构建。

脚本会：

1. 尝试从 GitHub 刷新 `website/_release.json`。`--allow-stale` 允许沿用旧快照，发布前须核对版本；
2. 只把公开稳定版快照对应的更新日志写入 `website/index.html`，不提前嵌入开发版本日志；
3. 更新站点地图，复制可部署文件（排除 `dev/` 和 `README.md`），并在输出的首页注入无 JavaScript 下载列表。

把 `artifacts/website/` 部署到 `libzora.org` 即可。`_release.json` 必须一并部署：页面先显示这份同源快照，再向 GitHub 复核最新稳定版；GitHub API 被限流或暂时不可用时保留快照并显示提示。安装包、校验文件、更新清单和对应标签的源码归档均直链 GitHub，暂不使用本站镜像。macOS 分别提供 Apple Silicon（ARM64）与 Intel（x64）的 DMG；Linux 明确区分 amd64（Intel / AMD x64）和 ARM64。

## 图片资源

```bash
python3 -m pip install Pillow==11.3.0
python3 -I scripts/optimize_website_assets.py
python3 -I scripts/test_optimize_website_assets.py
```

生成各截图的完整 WebP、响应式变体（640w / 1024w）及 1200×630 分享图。`library.png` 与 `library-grid.png` 是两个独立来源，不会再用固定侧栏宽度裁剪并覆盖第二张图；共享品牌图标及 Apple Touch Icon 由 `scripts/generate_app_icons.py` 统一管理。

本次更新的桌面图从 macOS 上实际运行的 Avalonia 应用内容区域直接采集，避开系统窗口边角与阴影合成残留，移动端图截取自 iPhone 17 模拟器；中文页面使用中文界面截图，英文页面使用 `*-en.png` 英文界面截图。截图演示库只包含来自本地 `books/公版书` 目录的六本公版书（The House of the Arrow、The Sign of the Four、The Vultures、The Gold Bag、Hand and Ring、Carmilla）；Kindle 图来自真实连接的 Kindle Scribe，已传入对应 AZW3 文件。演示库不包含账号、连接设置或批注数据；测试用书统一收录于仓库根目录 `公版书/`；临时截图构建不得提交。

## 目录

- `index.html` — 首页（Windows、macOS、Linux 下载入口与移动端状态）
- `i18n/<语言>.json` — 每种语言一个文案文件，`app.js` 按当前语言加载；法律页的 `<article data-legal="<语言>">` 也按语言分块
- `assets/` — 截图与优化后的图片变体
- `privacy.html` / `terms.html` — 隐私政策与用户协议（10 种语言同页，`legal.js` 切换语言；应用打包时从这两个文件读取对应语言的正文，供“关于”页离线展示）
- `dev/` — 本地检查用页面（`noindex`，构建产物中排除）
- `styles.css` / `app.js` — 样式与交互

## 下载入口回归

```bash
node --test scripts/test-website-downloads.mjs
```

覆盖全部发布文件与源码归档、macOS DMG 与 Linux 架构区分、GitHub 最新版本复核、限流时保留快照，以及无 JavaScript 构建的 GitHub 直链。

首页下载入口集中在顶部平台按钮中：展开选择安装包或架构；“版本与源码”提供版本日期、Release、校验值、更新清单和源码归档。菜单使用原生 details，关闭 JavaScript 仍可选包下载。
