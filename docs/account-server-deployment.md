# 账号与功能权益：本机验证与正式部署配置

本文只列配置入口，不执行公网部署，也不提供任何真实凭据。两区数据库、账号、功能权益、
会话和本地书库必须独立；自备 S3 / WebDAV 使用各自区域前缀，不能用切换域名把中国区回退到国际区。

客户端按地区和构建通道选择服务，实际开放范围由独立服务端决定。国际区登录入口可用；新注册还受服务端 `closed`、`allowlist`、`open` 模式约束。中国区账号入口未开放。不要修改全局开关或替换域名来绕过区域或环境检查。各同步方式的差异见[账号与同步](account-server.md)。

## 1. 客户端环境选择

桌面 Debug 和预发布包使用 Beta。正式打包脚本通过 `Release` 和 `LibzoraProductionAccounts=true` 选择生产。iOS 真机调试及 TestFlight 走 [Beta 构建入口](ios-testflight.md)，App Store 独立构建。

国际区账号地址由 `src/Libzora.Core/AccountServerEndpoints.cs` 固定。Beta 使用 `https://sandbox.libzora.org`，生产使用 `https://api.libzora.org`。两个通道都忽略账号地址环境变量，分别保存会话，禁止跨环境复用令牌。中国区仍仅提供本地功能。只在显式桌面 Debug 测试模式 `-p:LibzoraDesktopFixture=true` 下使用本机测试服务和独立数据目录。

发布校验与离线测试见 [客户端发布指南](client-release.md)。

## 2. 独立服务端：部署字段

Docker Compose 的入口是服务端项目的 `.env.example` 和 `compose.yaml`。将示例复制到
被忽略的 `.env` 后由部署环境填入真实值，不把 `.env`、连接串或任何凭据提交到仓库。
`CHINA_` 与 `INTERNATIONAL_` 字段必须分别填写；域名字段仅填主机名，不含 `https://`。

| Compose `.env` 字段 | 对应作用 |
| --- | --- |
| `CHINA_HOST` / `INTERNATIONAL_HOST` | 各区 HTTPS 网关域名，同时用于 `AllowedHosts`；须与客户端基址对应 |
| `CHINA_DB_PASSWORD` / `INTERNATIONAL_DB_PASSWORD` | 各自 PostgreSQL 账号密码；不得共用数据库或凭据 |
| `*_REGISTRATIONS_PER_IP_PER_DAY` / `*_REGISTRATIONS_PER_IP_PER_30_DAYS` | 各区注册限制，默认 3 / 10 |

不使用 Compose 时，以下是 .NET 的实际环境变量名称；双下划线表示配置层级：

| 服务进程环境变量 | 说明 |
| --- | --- |
| `Server__Region` | `China` 或 `International`，与数据库、数据目录及网关固定绑定 |
| `ConnectionStrings__Accounts` | 当前区域 PostgreSQL 连接串，由私有部署环境提供 |
| `Server__DataDirectory` | 当前区域独立、持久化的数据根目录 |
| `ASPNETCORE_URLS` | 内部 HTTP 监听地址；对外由 HTTPS 网关代理，不等同于客户端基址 |
| `AllowedHosts` | 当前区域允许的公开主机名，不使用任意主机通配符代替正式配置 |
| `Server__KnownProxies__0` | 确实可信的反向代理 IP；更多地址依次使用 `__1` 等 |
| `Server__LocalDevelopment` | 只供 `Development` 环境下的回环本机验证；生产不得启用 |

Compose 的可信代理 IP 与其独立网络绑定；换网关或网络后应同步调整，不能信任用户随意传来的 `X-Forwarded-For` / `X-Forwarded-Proto`。TLS、数据库备份、管理员认证、CSRF 和日志脱敏仍按服务端 README 执行，运行用户与目录须遵守最小权限。

旧 `/api/sync/`、`/sync-blobs/`、激活码和反馈上传接口已退役。当前官方云使用独立的 `/api/cloud-sync` 控制接口，不能把旧路径转发到新接口。仅在国际区配套服务可用时，密文经指定 Worker 分片上传，下载使用短时签名链接。业务令牌不得随下载请求转发。官方云不使用用户的 S3 / WebDAV 凭据。

## 3. 联调验收

1. 对照[发布指南](client-release.md)检查构建通道、固定地址和签名能力。用隔离账号核对区域与环境错误时拒绝访问，不自动回退、迁移或启用同步。
2. 分别验证关闭、受邀、开放注册，检查发起注册只返回待验证状态，确认成功才建号。核验设备上限、踢出、改密、停用、删除申请和会话过期；不得将停用误报为删除完成。
3. 按服务端返回天数展示试用，核验主动领取、天数改变需重新确认、重复领取不延长、到期后本地数据保留。分别测试设备功能授权和云空间资格。购买与恢复须走独立的 [StoreKit 验收流程](ios-storekit-sync.md)。
4. 自备存储与 [iCloud](icloud-sync.md) 按 [v6 快照协议](s3-snapshot-compatibility.md)验证；[官方云 v7](official-cloud-delta.md) 独立验证。覆盖错密钥、两端合并、离线重试、按需下载和加密备份恢复。只在明确授权的隔离存储上测试，不拿真实用户数据演练。
5. 保留 `X-Libzora-Server-Time` 等协议响应头。检查网关和应用日志不记录正文、认证头、验证码、签名 URL 或对象路径。密钥不得上传、写入日志或进入备份。

## 4. 国际版注册与邮件安全接入

正式 PostgreSQL 服务的迁移、Cloudflare Managed widget 配置、Resend 发送密钥、账期与预留额度，以独立服务端仓库的邮件安全手册为准。这里的 SQLite 测试服务不接入生产邮件；请勿公开部署它。

- 桌面、Android 与原生 iOS 沿用现有账号页。服务端要求人机验证时才加载同一账号服务器的受控 `/account-challenge`，在短期内用新的 Token 重试一次，不向验证页传邮箱、密码或会话。Token 不持久化。区域、会话或待注册范围已变更时不会重试原操作。
- 新客户端兼容不要求验证的旧服务；启用生产防护后，旧客户端无法完成需要人机验证的操作，正常登录、现有会话与同步不变。应先发放支持新版的客户端，再开注册（无需改动同步权限开关）。未开放的绑定邮箱修改和官网注册不在此次新增范围。
- 上线前用验收域名测试桌面、iOS 和 Android 的真实 Turnstile 组件、网络/证书、取消/过期、重发倒计时和邮箱送达。仅复用 `/api/accounts` 路由且代理未转发 `/account-challenge` 时，原生客户端无法完成验证。日志不要记录 `X-Libzora-Captcha` 或含验证码/Token 的请求正文。

## 5. 问题反馈与日志边界

账号服务不接收问题反馈或截图。问题可通过 [GitHub Issues](https://github.com/kingstacker/Libzora/issues) 反馈；用户自行检查并决定是否分享脱敏日志或截图，不承诺自动附加上传。

反向代理及应用日志不记录请求体、Authorization 头、密码或邮箱验证码。退役旧反馈接口或停用账号不等于销毁历史记录。
