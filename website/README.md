# Libzora 官网

静态站点，可直接预览。以下命令均在仓库根目录执行。

## 本地预览

```bash
python3 -m http.server --bind 127.0.0.1 -d website 8765
# http://127.0.0.1:8765/
```

## 独立托管

现网站点由 Cloudflare Pages 提供，不依赖账号或 Beta 服务器。保留域名验证文件、插件、404 页面、响应安全头与可回退的公开版本快照。构建到全新目录并核对资产后，再更新已有 Pages 项目。不要把仓库根目录、私有配置、旧安装包目录或开发预览页面作为上传目录。稳定版与开发版的四个公开清单路径及旧下载重定向由[独立更新 Worker](../docs/client-release.md#官网与更新清单的边缘部署)处理，不随静态站发布改变。

## 发布构建

```bash
bash scripts/build_website.sh artifacts/website
```

省略参数时默认输出到 `artifacts/website`。已有目录不会先清空，发布前请使用新目录。脚本还会更新 `website/` 中的源文件；只想查看页面时不必运行构建。

脚本会：

1. 尝试从 GitHub 刷新 `website/_release.json`。`--allow-stale` 允许沿用旧快照，发布前须核对版本；
2. 只把公开稳定版快照对应的更新日志写入 `website/index.html`，不提前嵌入开发版本日志；
3. 更新站点地图，复制可部署文件（排除 `dev/` 和 `README.md`），并在输出的首页注入无 JavaScript 下载列表。

静态部署保留随站点构建的 `_release.json` 和无 JavaScript 的 GitHub 直链。启用[桌面双源下载](../docs/client-release.md#桌面下载双源按需启用)后，线上 `/_release.json` 由独立 Worker 映射至已验证的稳定版清单，不覆盖构建产物。页面先显示同源快照，再向 GitHub 复核最新稳定版；同版本保留镜像和每个安装包的 GitHub 备用链接，更新版本尚未镜像时直链 GitHub。GitHub API 被限流或暂时不可用时保留快照并显示提示。源码归档和原版清单仍取自 GitHub。macOS 分别提供 Apple Silicon（ARM64）与 Intel（x64）的 DMG；Linux 仅展示 Debian / Ubuntu 的 `.deb` 安装包，区分 amd64（Intel / AMD x64）和 ARM64。

## 图片资源

```bash
python3 -m pip install Pillow==11.3.0
python3 -I scripts/optimize_website_assets.py
python3 -I scripts/test_optimize_website_assets.py
```

生成各截图的完整 WebP、响应式变体（640w / 1024w）及 1200×630 分享图。`library.png` 与 `library-grid.png` 是两个独立来源，不会再用固定侧栏宽度裁剪并覆盖第二张图；共享品牌图标及 Apple Touch Icon 由 `scripts/generate_app_icons.py` 统一管理。

桌面书库、批注和 AI 阅读助手截图由隔离的 macOS 调试版界面渲染。演示库包含 15 本公版 EPUB，三组双册书籍以丛书方式叠放；批注和 AI 对话为离线示例。Kindle 设备书库沿用连接 Kindle Scribe 后的实拍。iOS 书库为模拟器实拍；阅读页与阅读伙伴为标注过的示意图（单独维护的 `ios-reader*.webp` 和 `ios-companion*.webp`）。截图不得含真实用户数据、凭据或私有路径。

## 目录

- `index.html` — 首页（Windows、macOS、Linux 下载入口与移动端状态）
- `i18n/<语言>.json` — 每种语言一个文案文件，`app.js` 按当前语言加载；法律页的 `<article data-legal="<语言>">` 也按语言分块
- `assets/` — 截图与优化后的图片变体
- `privacy.html` / `terms.html` — 隐私政策与用户协议（10 种语言同页，`legal.js` 切换语言；应用打包时从这两个文件读取对应语言的正文，供“关于”页离线展示）
- `dev/` — 本地检查用页面（`noindex`，构建产物中排除）
- `styles.css` / `app.js` — 样式、导航、语言和下载交互
- `gallery.js` / `theme.js` — 截图切换与缩放、首页及法律页共用的外观偏好

## 下载入口回归

```bash
node --test scripts/test-website-downloads.mjs
```

覆盖官网展示的安装包与源码归档、macOS DMG 与 Linux 架构区分、GitHub 最新版本复核、限流时保留快照，以及无 JavaScript 构建的 GitHub 直链。

首页优先显示当前桌面平台的下载按钮，其他系统收在「其他平台」中；移动端和窄屏通过「下载桌面版」选择系统。展开平台菜单可选择安装包或架构；“版本与源码”提供版本日期、Release、校验值、更新清单和源码归档。菜单使用原生 details，关闭 JavaScript 仍可选包下载。
