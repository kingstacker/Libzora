# iCloud 同步（CloudKit V2）

## 使用

iPhone、iPad 和 macOS 提供 **iCloud** 同步。Windows、Linux 继续使用 S3 或 WebDAV，不会连接 CloudKit 私有库。

1. 在设备的系统设置中登入 Apple 账户，在 Libzora 登录同一区域的账号。请确认构建支持 iCloud，且当前设备通过[同步校验](account-server.md)。
2. 在「备份与恢复」设置同步加密密钥。其他设备使用同一 Apple 账户、同一 Libzora 账号及区域、同一个密钥。
3. 在「同步」选择 **iCloud** 并打开开关。不需要输入目录前缀、服务器地址或 Apple 密码。不开启“同步时下载书籍文件”时，先同步书目，打开书籍时再下载正文；iOS 长按已同步书籍菜单可通过「移除本机下载」校验云端副本后仅释放本机空间。

iCloud 使用自己的 Apple 存储空间。关闭同步、试用到期或系统账户切换不会删除本地书库或云端数据。

## 储存、回收站与彻底清理

iOS、iPadOS 和 macOS 共同使用 Apple 私有 CloudKit 数据库中的 **V2 独立私有自定义原子区域**（`lz-sync-v2-<hash>`，按容器、Libzora 账号、服务地址与区域派生）。密钥不上传、不进入连接参数或普通备份；书籍/封面对象和设备快照沿用端侧加密与 HMAC 混淆路径协议，不同密钥不能写入另一设备已有的加密快照。

- **同区原子清单（`ctrl-v2`）**：每次上传或删除均在同一个支持 `CKRecordZoneCapabilityAtomic` 的自定义区域内，以 `CKRecordSaveIfServerRecordUnchanged` 条件事务同时提交对象变更与加密空间内的 `ctrl-v2` 清单记录，不依赖延迟的 CloudKit 查询，也不存在半写入或残留清单。
- **快照发布与回收互斥**：发布设备快照前，读取并保留该设备记录的 `recordChangeTag`；新建快照只允许目标尚不存在。每次写入及清单冲突重试都要在同一清单版本下确认每份必需正文至少有一个可用的对象名。目标已变化或引用已被清理时中止本次发布，下一轮重新合并、补传。旧版对象只接受已列出的名称。
- **云同步回收站与不可逆彻底删除**：
  - 将书籍移入回收站后，回收站条目随快照同步到其他设备与冷重装设备，且受引用的书籍正文与封面对象在云端完整保留，随时可从云端恢复并按需下载。
  - 在回收站执行永久删除 / 清空回收站时，本地同一事务写入不可逆终态栅栏（`TerminalBookPurges`）并随快照同步；离线旧设备即使之后修改该书目并同步，也不会让已彻底清理的书籍复活。
  - 下一次同步时，同步引擎重新汇总全部活跃书籍、阅读资料与回收站条目，仅对已无任何引用的候选对象在同区原子事务内执行批量物理删除（`DeleteBatchAsync`），并在删除后逐条复核确认云端记录已不存在（`CKErrorUnknownItem`）后才标记已释放。与其他未删除书籍共享同一正文/封面 SHA-256 的对象会完整保留。

## Apple 配置

- 在同一 Apple Developer Team 下，将同一业务环境的 iOS 和 macOS 应用关联到对应的 CloudKit 容器，使用带相应能力的描述文件。Beta 与生产容器分离。开发直装默认使用 Beta 容器的 Development 数据库，TestFlight 使用该容器的 Production 数据库，两者不能互测。详见[通道与签名](ios-testflight.md)。
- CloudKit schema 为 `LibzoraObject`（`spaceKey`、`objectKey`: String，`payload`: Asset）。在 Development 验证记录和字段后，经发布确认再部署 schema；部署并不会把测试账号的数据带到 Production。[Apple：部署 CloudKit schema](https://developer.apple.com/documentation/cloudkit/deploying-an-icloud-container-s-schema)
- iOS 真机签名及小组件权限参考 [iOS 开发](ios-development.md)；macOS Developer ID、公证和嵌入描述文件参考 [macOS 签名与公证](macos-notarization.md)。

## 验证

使用获准的隔离测试账号、合成书籍和两台签名设备。先核对容器和 CloudKit 数据库环境；模拟器、模拟传输层和无描述文件的 Mac 构建不能代替真机验收。

1. 双向同步书籍、阅读位置和批注，验证仅同步书目时能按需下载。
2. 将测试书移入回收站，在另一端核对条目、正文可用性及恢复结果。
3. 在隔离测试库确认永久删除后同步，核对无引用对象的回收结果及共享文件仍可读。
4. 让保留旧书目的离线设备重新同步，确认已彻底清理的书籍不会重新出现。
5. 覆盖账号切换、错密钥、断网、大文件和取消，确认不会跨账号写入或错误覆盖远端快照。
