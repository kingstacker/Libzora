# iCloud 同步

## 使用

iPhone、iPad 和 macOS 提供 **iCloud** 同步。Windows、Linux 继续使用 S3 或 WebDAV，不会连接 CloudKit 私有库。

1. 在设备的系统设置中登入 Apple 账户，在 Libzora 登入具有同步权益的账号。有效的 7 天试用与永久会员均可使用同步。
2. 在「备份与恢复」设置同步加密密钥。其他设备使用同一 Apple 账户、同一 Libzora 账号及区域、同一个密钥。
3. 在「同步」选择 **iCloud** 并打开开关。不需要输入目录前缀、服务器地址或 Apple 密码。不开启“同步时下载书籍文件”时，先同步书目，打开书籍时再下载正文。

iCloud 使用自己的 Apple 存储空间。关闭同步、试用到期或系统账户切换不会删除本地书库或云端数据。旧版 iCloud Drive 连接不会自动开启 CloudKit；原云盘文件保持不动，也不会自动复制。若原先另一台设备只有云端正文，在升级前先从旧版下载到本地并备份，再用资料最完整的设备开启 CloudKit。不要在仍需旧云端数据时删除旧连接或旧文件。

## 储存和安全

iOS、iPadOS 和 macOS 共同使用 Apple 私有 CloudKit 数据库的默认区域。记录命名空间由 Libzora 账号、服务和区域自动确定，独立于设备、旧前缀和密钥。密钥不上传、不进入连接参数或普通备份。书籍/封面对象和设备快照延用现有端侧加密协议；不同密钥不能写入另一设备已有的加密快照。数据库同步不是复制正在运行的 SQLite 文件。

CloudKit 读取设备快照和附件不依赖本地云盘占位文件。出错、超时、系统账户变更及配额不足不会当成已经同步。设备快照用该命名空间下的独立索引直接读取，不依赖可能延迟的记录查询。只有 CloudKit 明确返回该索引不存在，才允许视作新空间；新增设备使用版本检查更新索引。首版保留保守的远端清理策略，不启用远端快照回收或附件垃圾回收。S3 和 WebDAV 仍沿用原来的地址、目录和凭据配置。

## Apple 配置

- 在同一个 Apple Developer team，将 iOS App ID 及 macOS App ID 关联同一个 iCloud 容器，启用 CloudKit，使用带该能力的描述文件。保留现有 CloudDocuments 权限以兼容旧版本和签名配置；新同步不访问旧目录。
- CloudKit Development 验证 iPhone / macOS 同一测试账号往返，以及换账号、错密钥、断网、大文件及取消。模拟器、模拟传输层和无描述文件的 Mac 构建不能代替签名真机测试。
- CloudKit schema 为 `LibzoraObject`（`spaceKey`、`objectKey`: String，`payload`: Asset，`snapshotKeys`: String List）。在 Development 验证记录和字段后，经发布确认再部署 schema；部署并不会把测试账号的数据带到 Production。[Apple：部署 CloudKit schema](https://developer.apple.com/documentation/cloudkit/deploying-an-icloud-container-s-schema)
- iOS 真机签名及小组件权限参考 [iOS 开发](ios-development.md)；macOS Developer ID、公证和嵌入描述文件参考 [macOS 签名与公证](macos-notarization.md)。
