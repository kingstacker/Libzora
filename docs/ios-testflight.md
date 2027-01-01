# iOS TestFlight 打包与验证指南（非国区优先）

维护入口只对应两组业务资源。测试构建不能切到正式账号或正式云空间。脚本只在本机打包、验签，不安装、上传或提交审核。

| 用途 | 账号与 R2 | CloudKit 容器和库 | 签名 |
| --- | --- | --- | --- |
| 开发直装 Debug | Beta | 维护者配置的专用 Beta 容器的 Development | Apple Development |
| TestFlight Release（内部及受邀外部测试） | Beta | 同一个 Beta 容器的 Production | Apple Distribution |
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

从 [Release](client-release.md) 填写 `ios_build` 可生成绑定提交的 `scripts/package-ios.py` 本机命令。默认只预检，追加 `--out` 才打包。正式版使用独立的交互确认，要求开启 Apple 登录、iCloud 和小组件。

先按 [iOS 开发指南](ios-development.md#构建前恢复锁定的工具链) 恢复工具链。以下命令均不打包。前两条分别校验开发直装和 TestFlight 的构建策略，第三条检查构建通道组合。版本号和构建号仅为示例。

```bash
python3 -I scripts/build-ios-full-beta.py --version 1.1.8 --build 29 --debug-device
python3 -I scripts/build-ios-full-beta.py --version 1.1.8 --build 29
python3 -I scripts/test-ios-beta-modes.py
```

直接在客户端仓库运行上述命令。Beta 账号、上传域名和 CloudKit 容器已固定，R2 桶名只保存 SHA-256 摘要。`python3 -I scripts/check-beta-config.py` 可离线核对客户端与签名配置。签名证书、密钥和描述文件继续在仓库外管理。

- **开发直装**：设置 `APPLE_IOS_DEVELOPMENT_SIGNING_IDENTITY`、`APPLE_IOS_DEVELOPMENT_PROVISIONING_PROFILE` 和 `APPLE_IOS_DEVELOPMENT_WIDGET_PROVISIONING_PROFILE`。主应用及组件必须授权同一设备。第一条命令追加 `--out /path/to/new-device-folder` 得到本地签名的 .app。不打 IPA。
- **TestFlight 内测**：设置 `APPLE_IOS_SIGNING_IDENTITY`、`APPLE_IOS_PROVISIONING_PROFILE` 和 `APPLE_IOS_WIDGET_PROVISIONING_PROFILE`，使用分发证书及 App Store 描述文件。第二条命令追加 `--audit-archive-only --out /path/to/new-audit-folder` 只生成验签归档。核实 Beta 容器 Production schema 后，改用 `--archive-internal-only --beta-schema-confirmed --out /path/to/new-export-folder`，仅导出带 Xcode 内测标记的 IPA。先实测 Beta 服务与私有库读写，再决定是否上传。
- 上面两组描述文件均须已安装，可提供文件路径或 UUID。输出目录须在仓库外且尚不存在。旧 QA 仅保留为独立诊断夹具，不是新的发布渠道。
- **受邀公测**：仅本机显式使用 `--archive-invited-beta --beta-schema-confirmed --out /path/to/new-invited-folder`，仍须指定 `--version` 和未占用的 `--build`。沿用同一 Full Beta 服务、分发证书、专用容器和验签流程，只改变 Xcode 导出受众；输出 `InvitedBeta`，不得用内测专用 IPA 或正式包替代。不自动上传、提审、发信或开放注册。
- **正式包**：仅在确认正式发布计划后，按 [发布流程](client-release.md) 使用 `scripts/build-ios-testflight.sh --app-store`。该脚本仅用于 App Store 正式包。

### 首轮受邀公测

1. 仅国际区 Beta。先核实保留的内测账号，按独立服务端公测手册完成备份、迁移、受邀注册及并发限额验收。仅开启精确邮箱名单，不开放自由注册。每个受邀账号主动领取后为 5 GB（十进制密文字节），下载不设总流量上限，安全限流不变。新领配置为 30 天，试用结束后 7 天只读导出；已有期限不重置。
2. 在隔离测试账号上验证：非受邀邮箱、未受邀历史账号和未获邀 Apple 隐藏邮箱不能建号或登录；受邀用户用登记邮箱验证，首次领取前不分配空间，领取后验证上传、下载、超额拒绝和加密导出。没有账号也能本地阅读。审核所需的专用账号应提前登记，不给内部购买权限。
3. 核对 IPA 摘要和 Beta 服务后单独确认上传，创建 TestFlight 外部测试组、填写测试说明及审核资料，单独确认提交 Beta 审核。审核通过并完成准入验收后，经发布负责人确认才为这个组开启公开链接。官网只展示经核实的外测链接；尚未开放或已暂停时不提供安装入口。TestFlight 的安装人数限制独立于账号人数，不能用它代替服务端准入。
4. 从公开链接安装后分别验收游客和受邀用户：游客无需登录即可导入、离线阅读，登录被拒后能回到书库。受邀者建议先用登记邮箱验证，再绑定 Apple；Apple 隐藏邮箱必须与名单精确匹配。50 个名额按服务端累计登记的受邀账号计，保留的内部 ID 另计，普通受邀审核账号占一席。邮箱清单和审核凭据不入库。
5. 关闭新注册但保留名单时，已登记者应能重新登录。移除已登记的受邀邮箱前先确认导出安排；移除后核验所有旧设备的下一次在线校验均被拒绝，重新加入也须再次登录。验证期间不删除本地书库。暂停分发、关闭新注册、撤销已登记账号资格是三项不同操作。

### 外测资料草稿（不自动发送）

- **测试说明**：Libzora 是一款可离线使用的电子书阅读器。可导入自己的 EPUB、PDF，使用系统语音听书、记录批注并管理书库。无需注册即可体验本地阅读；官方云仅面向受邀测试账号。
- **测试重点**：请验证导入与排版、后台听书与控制中心、离线章节缓存，以及换设备后的同步。遇到异常请通过 TestFlight 反馈，附设备型号、系统版本和复现步骤，遮盖个人信息。请勿发送书籍正文、密码或同步密钥。
- **审核说明**：Local reading works without signing in. Import a non-sensitive EPUB or PDF from Files. For account features, use the supplied review account; general sign-up is invitation-only. Cloud storage is part of the time-limited beta, not a purchase. Use sample data only and retain your own sync key. Please do not reset the shared review account.
- **提交前另行填写**：审核联系人及电话、专用审核账号，仅在 App Store Connect 的对应私密字段填写。反馈邮箱和隐私链接核实后可沿用官网支持地址与隐私政策。不要在公开测试说明中放入账号信息。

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
- 核实线上和应用内的[隐私政策](../website/privacy.html)与[协议](../website/terms.html)一致。隐私政策网址为 `https://libzora.org/privacy.html`，支持邮箱为 `support@libzora.org`。TestFlight 测试信息与 App Store 产品页的 App 隐私问卷独立维护；上传清单不会代填或发布问卷。

### App 隐私核对表

按 [Apple 数据收集口径](https://developer.apple.com/app-store/app-privacy-details/)逐项核对实际版本、启用的第三方服务及其保留行为。当前主应用清单按「与用户关联、用于 App 功能、不用于追踪」列出以下项目，不要选择“未收集数据”：

| 类型 | 需要核对的用途 |
| --- | --- |
| 电子邮件地址、用户 ID | 验证码、受邀邮箱、Apple 绑定、账号及权益核验 |
| 设备 ID | 安装标识、设备会话、访问限制与防滥用 |
| 购买记录 | 交易校验、恢复购买与退款处理，不收集银行卡资料 |
| 产品交互 | 按账号记录的官方云操作类型、次数、时间及资源用量 |
| 其他用户内容 | 用户自行保存到账号的阅读伙伴昵称等资料 |
| 其他数据类型 | 安全防护所需的来源 IP、设备和请求元数据 |

- 小组件只读本机共享内容，不继承主应用的收集清单。不要把只在本机处理的书库或开发者无法解密的密文直接等同于可访问的正文。若 AI、在线朗读或反馈服务保留可关联内容，提交前需依实际处理方式补充第三方用途。不得宣称获 Apple 审核认可。
- 用隔离账号在手机和 iPad 验证“用户账号 → 注销账号”显示当前期限、二次确认及重新验证；关闭进度表单后在同一设备的登录页重新查询。人工核验或受保护的历史记录阻断清理时不得显示已删除。验证驳回后新登录不会被注销、Apple 撤销成功后才完成删除。不要在真实测试者账号上执行破坏性验收。
