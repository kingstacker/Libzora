# iOS 原生前端

从 2026-11-07 起，iOS 项目默认使用 **Swift + SwiftUI** 界面。
`UseSwiftUIFrontend=true` 由 `Libzora.Mobile.iOS.csproj` 设置。
Android 继续使用共享的 Avalonia 界面。

## 界面与业务的分工

SwiftUI 负责四个标签页、导航、列表/网格、滚动、输入框、按钮、开关、分段选择器、
滑块和弹窗。系统文件选择器、分享面板、确认框由 UIKit 显示。
`IOSNativeSceneDelegate` 在窗口显示前创建 SwiftUI 根页面。
UIKit 恢复旧版 Avalonia 的场景会话时，`AppDelegate` 会在激活时补建原生窗口，
不删除书库或设置、不要求卸载重装。

SwiftUI 接管根界面时，不再额外构建隐藏的 Avalonia 书库和欢迎页；首次使用仍须在原生界面确认。
冷启动时先显示 Libzora 图标页，获取真实书库快照并在后台规划阅读预缓存。进入书库才预备首屏封面，
不等待固定的图标展示时间或炫彩取色；
就绪后图标页原地淡出，露出主界面、上次阅读的正文或小组件目标页；空库正常进入导入入口；
首次加载失败或请求超时会显示可重试的错误；来自小组件的请求在重试成功后继续，以最新目标为准。
启动恢复阅读和 `--libzora-disable-restore` 仍沿用原有行为；减少动态效果和省电模式会禁用页面转场。

`NativeTheme.swift` 复用原有 `MobileTokens.axaml` / `MobileTheme.axaml` 的视觉规则：
京华老宋界面字体、24 点页边距、轻灰按钮、6 点封面圆角和 16 点浮动工具栏。
普通文本、导航栏标题与按钮、分段控件标题和底部标签都使用该字体；系统确认框保持系统字体。
四个标签页的抬头共用 `NativeTheme.pageTitleFont`，字号和字形保持一致；
书库、阅读资料、阅读数据、我的不再各自设置标题大小。
`NativeBookshelf.swift` 保留紧凑的书库标题、自适应书架、细进度条和收藏夹封面卡片；
“收藏夹视图”与网格视图、列表视图放在同一组，均可通过显示菜单切换。
详情页使用居中封面和底部固定的阅读按钮。“我的”和阅读资料保持自定义页面布局。
“我的”中的外观与语言支持整行点击，右侧显示当前值与细箭头。菜单从设置行右侧弹出，
当前选项显示勾选。选中后立即应用。
书库封面下不显示单书阅读进度条，标题与封面保持紧凑间距。
书库和收藏夹中的封面或列表行轻点直接阅读；长按书卡或列表文字时，应用自己的预览层
把整张书卡（封面、书名和作者）以书卡中心为缩放中心放大约 1.1 倍，书名、作者与封面
保持原有换行和相对大小。预览只有书卡内容，不画系统预览的白色底板、圆角卡片或遮罩弧形，
原位置书卡在预览打开期间隐藏。预览层位于底部标签栏之上，靠近底栏的书卡也不会被标签栏
盖住；点按预览外的区域收起预览。操作菜单为 iOS 26 液态玻璃面板（旧系统回退到半透明
材质），不画分隔线，距放大后的书卡约 6 点。优先下弹，下方空间不足时上弹，两侧均不足时在空间更大的一侧滚动显示选项。“书籍详情”进入详情及编辑页面。
显示选项提供网格视图、列表视图、收藏夹视图和排序；画廊模式在“我的”中的书库设置里启用。
画廊模式在网格和收藏夹中隐藏标题、作者与进度并收紧行距；书库设置还可开启书籍同步状态图标。
同步图标默认关闭。开启后，封面右下角按本机同步基线显示待上传或待下载的云朵，系列册数和展开按钮位于左下角。
传输中的书显示方向、环形进度和单书百分比，上传字节发完但还未确认时最多显示 99%，确认后立即隐藏。
折叠的系列优先显示正在传输的分册，展开后各册独立显示。列表最右侧为同步标记，与阅读进度分开。
无需额外查询云端状态；偏好会随其他界面设置一起保存。
「我的 → 外观」在跟随系统、浅色、深色选项下方单独提供炫彩模式开关，默认关闭，不改变明暗主题。开启后，按封面色相合并明暗色块，结合面积与色差选择主色，降低纸色、暗部、边框和小角标的影响。黑白封面只留下很淡的底色。
可见封面按三列三行的屏幕区域分组，九个固定渐变位置优先使用附近且露出较多的封面颜色。渐变横纵半径分别随屏幕宽高变化，避免竖屏时相邻列相互遮盖。
滚动、搜索和筛选时更新区域配色，快速滚动中跳过短暂露出的书籍。初次使用最近更新书籍的配色回退。
阅读资料、阅读数据和我的共用这套配色。书籍详情页只用当前封面的主色和足够明显的第二种颜色，在封面周围着色，向简介和书籍信息逐渐淡出；无可用封面时使用普通背景。
阅读纸张选择“跟随”时，跟随应用明暗和炫彩，正文、上下留白与底部进度栏使用同一连续叠层；
手动选择白、米、绿、黑纸张时，统一使用所选纯色，不叠加炫彩。
书库浮动标题栏使用向下延伸的分段渐隐遮罩，回到顶部时与相同尺寸的原位标题栏衔接，
回滑接近顶部时不会在距离顶部 64 点处提前关闭；遮罩透明度随接近顶部逐渐降低。
继续向后浏览书籍时，浮动栏按滚动方向自动收起，搜索状态也不会强制固定工具栏。
滚动方向仅按内容高度与视口限定的有效偏移计算，顶部和底部越界回弹不会触发标题栏。
选中文字工具栏跟随选区位置，上方空间不足时显示在下方；选区铺满页面时优先放在顶部。
选区浮栏固定为复制、划线、笔记、词典或翻译、更多。短词和短语优先查词，含句末标点、换行或较长的选区优先翻译。另一项与 AI 助手、搜索、朗读、正文页边贴在更多菜单中。只在本机判断，点击前不会发起查询。长按划线仍打开调色板。
目录采用紧凑普通列表，移除顶部默认分组留白；右上角的单个系统玻璃按钮切换
全部子目录的展开和收起，并保留父章节旁的独立折叠箭头。点击章节标题仍直接跳转阅读。
目录列表、导航栏和弹层底色统一使用当前阅读纸张；“跟随”模式继续使用阅读器的炫彩配色。
原生交互不需要改成系统大标题或分组设置页的默认外观。
高级筛选使用独立的卡片式页面：顶部返回、标题和右上角“清除”，阅读状态与格式为胶囊选项，
作者、标签和分类进入可搜索的选择页；底部“查看 N 本书”按当前草稿、快捷筛选和搜索
计算数量，关闭或返回不会改动书库，只有确认后才应用并重新请求筛选结果。
iOS 26 起筛选卡片和按钮使用系统玻璃材质，导航按钮使用系统工具栏；旧系统使用回退样式。

展开收藏夹后使用与书库相同的 `NativeBookShelf`、封面尺寸、书名/作者字体和进度条，
两处也共用网格/列表偏好与排序。收藏夹添加、长按移出、清空、合并和解散继续走原有业务。
阅读页的搜索复用书库的 `NativeSearchField`。输入停顿约 250 毫秒后，结果会出现在工具栏下方。
点选结果会收起键盘和列表，并定位到正文中的匹配处。用上一条和下一条按钮浏览匹配，
点击计数可重开列表。翻页、切章或拖动阅读进度会结束条目导航，保留搜索词和结果。

正文阅读设置首页显示字号、纸张、正文字体、排版、阅读方式（翻页/滚动）、自动滚动（含滚动速度）、翻页动画、排版方向（自动/横排/竖排）、iPad 横屏双栏及「高级排版」入口；正文与漫画模式切换按钮位于阅读设置标题栏。
首页「紧凑 / 舒适 / 宽松」提供行高（1.5 / 1.75 / 2.1）、段间距（0 / 0.5 / 1）和页边距（16 / 24 / 36 点）的默认值。
高级排版的行距、段间距和页边距可分别选择「跟随排版」或固定值。手动选择优先，即使它与当前预设相同；切换档位、重启或修改其他设置都不会覆盖它。支持智能排版和原书排版（旧版纯净排版回退为智能排版），以及缩进、对齐、英文字体、断词、中西间距、孤行保护、底部进度、页边贴与省电模式。自动方向跟随原书竖排声明，自动缩进根据语言判断，手动选项优先。滚动时使用单栏；在翻页模式下点击自动滚动会自动切换到滚动模式并开始平滑滚动。
顶部保留返回、搜索和书签，底部依次为目录、听书、AI、排版（PDF 为显示）。打开底部工具时不主动收起已显示的书名栏，弹层仍由系统遮挡并接管输入。
漫画显示设置首页提供阅读方向（左开/右开/条漫）、条漫自动滚动与滚动速度（分页模式为画面适配）、自动裁边与纯黑背景；PDF 显示设置首页提供阅读方式（单页/滚动/iPad 双页）、画面适配、自动裁边与顺时针旋转 90°。高级排版按格式显示缩放、图片间距、双页规则、对比度、锐化等进阶项，跳转历史仍在顶部工具栏。
孤行保护默认关闭，显式开启后跨页保留段首和段尾两行；智能横排收紧题记署名后的冗余空行，原书模式不变。阅读设置开关复用「我的」的系统开关。
竖排点击左侧前进、右侧返回，右滑前进、左滑返回，翻页动画方向同步反转。

iOS 主图标使用独立的 `scripts/ios/Libzora.icon` 极简黑白 Icon Composer 图层：
白色底板、黑色书页轮廓和克制的系统层次。两页各为一个深度组，
每组的页片和描边均为独立 SVG。阴影、高光和半透明由系统渲染，
不画入素材。ACTool 生成 `Libzora` 图标栈及默认、深色、透明和着色外观，旧系统使用同源生成的
平面回退图标。macOS 主图标在 `scripts/macos/Libzora.icon` 中使用同一套极简分层图标
（松散 Debug 图标同步到 `src/Libzora.App/Assets/Icons/libzora-dock.png`），
`generate_app_icons.py` 不会覆盖 iOS/macOS 分层图标资源。结构回归见 `scripts/test_ios_layered_icon.py`。
各平台“关于”均已移除咖啡支持入口及二维码弹层。

C# 的 `ApplicationModules` 继续负责书库、SQLite、阅读记录、同步、AI、词典、
Kindle 邮箱和备份。数据目录、书籍文件、同步协议和已有设置文件保持兼容。
Swift 与 C# 通过同一进程内的 C ABI 传递 JSON 请求、结果和状态事件，不运行本地服务器。
`IOSNativeJsonContext` 提供显式生成的 JSON 元数据，桥接序列化不依赖运行时反射。

阅读正文继续使用现有的 EPUB 排版器和 PDFium。`ReaderPage.UseNativeFrontend()`
隐藏 Avalonia 的阅读工具栏、弹窗、选择菜单等界面，只向 SwiftUI 输出状态和操作。
单独的 `AvaloniaView` 作为 SwiftUI 阅读页的子控制器显示；它不承担窗口导航。
长按选字、翻页、进度保存和内容定位仍由共享阅读器处理。
只有从书库（包括书库收藏夹、系列和详情）或阅读数据打开的阅读会话，进入和退出才使用 3D 书籍动画。
3D 打开等到当前视口的首帧绘制就绪再翻开封面。纸张底色与炫彩叠层覆盖整张页面，正文首帧与封面一起交接。
阅读资料、小组件、外部文件及启动恢复不套用书库 3D 动画；关闭时保留会话的真实入口。
阅读资料等普通入口沿用页面滑动、淡入或关闭动画设置；热启动时小组件跳转采用约 0.2 秒的快速页面滑动，
旧页面向左、新页面从右进入。阅读之树与阅读数据小组件指向阅读数据页，已经在对应页时不重复转场。
减少动态效果及省电模式仍禁用转场。

普通阅读入口在原生阅读面保持最终尺寸并完成目标位置绘制、当前视口确认和原生显示提交之后，
才交接到正文；准备期间保留原页面的内存快照，慢加载显示稳定的等待界面并提供返回。
桌面图标或小组件触发的冷启动，以及启动时恢复上次阅读，均先显示应用图标页。
目标页面提交首帧后，图标页在原位淡出约 0.18 秒；不移动目标页、不额外截屏，也不先露出书库。
热启动小组件仍直接从当前界面左滑；连续链接以最后一次目标为准，同页链接也会取消旧目标。
从阅读器跳往标签页时先完成视觉交接，再继续后台保存与销毁；完成保存后刷新相关阅读数据。
首帧信号与内容 Ready 分离，
布局版本及会话标识阻止旧页面回调揭开新的阅读器；弹出页以本次会话而非书籍 ID 作为身份，
同一本书关闭后重开不会复用旧的视口或外观请求。错误和取消都会释放遮挡。
页面滑动由 UIKit / Core Animation 合成两张临时快照，不逐帧重建 SwiftUI 页面或重排正文，
阅读快照将排版器生成的正文像素与原生界面合成，避免系统快照漏掉 GPU 正文；
快照仅在内存中使用并在交接后释放。iPhone 开启高刷新率支持，实际刷新率由系统按屏幕、
低电量及动态效果设置调度，不固定锁在 60Hz；120Hz 手感需要真机验证。

正文图片仅在完整点击后打开全屏查看器，滑动、翻页或移出后返回原点不会触发打开。
图片与表格查看器支持双指缩放、双击放大和横屏；iPhone 关闭查看器后恢复竖屏，
保留阅读位置，iPad 继续支持原有四个方向。

这一边界可以避免将 UIKit 按钮叠在整棵 Avalonia 场景之上时，按钮位置、滚动裁剪、
弹窗遮挡和键盘焦点需要分别同步的问题。所有可操作控件现在处于原生页面层级中。

## 已接入的页面和操作

- 书库：网格/列表、搜索、筛选、排序、继续阅读、文件导入和 TXT 规则预览。
- 书籍：详情、编辑信息/封面、修改书名、收藏、加入收藏夹、手动阅读状态、选择阅读格式、导出原书、回收站和发送到 Kindle。
  普通轻点仍直接阅读；有多个格式时继续最近阅读的有效文件，批注跳转始终使用批注所属文件。
  书库设置可开启“导入 TXT 时预览并调整规则”，默认关闭，关闭时继续自动识别导入。
- 收藏夹：创建、重命名、添加/移出书籍、清空、合并和解散。
- 阅读资料与统计：书签/划线/笔记、按位置打开、导出、阅读时长、每日数据和勋章。阅读数据按 UTC 日期统计，周视图从周一开始，月视图按实际天数显示，年视图按 12 个月汇总。切换周期不改变累计时长。
- 我的：外观、同步与存储、参数导入/导出、AI、邮箱、备份、回收站、词典、关于和问题反馈。
- 阅读器：原生工具栏、进度、目录、正文搜索、排版/PDF 缩放、朗读、批注、词典、翻译和 AI。

同步继续使用 `MobileSync` 的并发控制和删除确认流程；备份/恢复继续使用
`MobileDataCoordinator` 的数据操作屏障。恢复完成后会阻止继续操作并提示重启。
用户账号与同步设置的登录、退出、保存和立即同步按钮位于列表内容末尾，随页面滚动，
不再固定在底部安全区；登录状态切换后账号页回到顶部，显示用户名和会员状态。
可选目标包括自备 S3 / WebDAV、[iCloud](icloud-sync.md) 和按环境开放的[官方云](official-cloud-delta.md)。登录不自动开启同步。iOS 在传输前核验账号、设备及连接归属；本地阅读和加密备份不依赖云连接。官方云容量和只读导出期限按服务端状态显示，不能从本地购买记录推断。

同步未完成时，缺失的书籍正文和封面分开提示。同步页仅用当前账号会话返回的书籍 ID 在本机书库匹配受影响书名，点按“查看缺失文件的书籍”展开，不把书名写入缺失告警。官方云有副本且已启用同步下载时，按原有校验流程尝试补回缺失正文；否则提示按需下载或从保留原件的设备、备份恢复。没有确认副本时不发布不完整快照。
历史快照下拉刷新，成功后显示胶囊；同步并保存快照时在该行右侧显示进度。每条快照只提供“回退”，确认目标时间后整体恢复本机和云端书库。其他设备已回退时，只显示“应用云端版本”。只有收到当前代次有效的空列表才显示“暂无历史快照”；请求失败不保留可操作的旧列表，服务响应异常与网络问题分开提示。
“备份与恢复”可分别查看本次输入的两份同步密钥草稿，离开前台自动遮蔽，不读取已保存的密钥。确认重置后按账号验证、云端重置、本机更新三个步骤展示进度，成功并关闭弹窗后显示胶囊。这里的完成不代表后台物理清理已经结束。

“我的 → 问题反馈”可复制支持邮箱、打开 GitHub Issues、预览和分享本机诊断日志。无需登录，不会自动附加或上传内容。

国际区按服务端策略开放注册，邮箱注册确认成功才登录。新验证码为 6 位，已投递的旧 8 位码在原有效期内兼容。账号页提供资料、安全与设备管理。试用须主动领取，天数以服务端返回为准。切换账号或区域后不得沿用旧权限。详见[账号与设备](account-server.md)及 [StoreKit 验证](ios-storekit-sync.md)。

### 阅读位置与批注

- iOS 16.4 起，页边贴添加和编辑弹层使用系统背景样式满铺炫彩渐变，表单与键盘的安全区不参与渐变尺寸计算。
- 文字书可从选区或已有批注添加页边贴。贴纸按全书原文顺序常驻阅读区边缘，沿边缘上下滑动浏览，轻点跳到对应原文，长按可编辑或移除。高级排版可选智能、展开、色条或隐藏。智能模式下，标题空闲 4 秒后收成色条；页边距不足 30 点时缩短至 1.5 秒。收边后，显示或隐藏工具栏、翻页、滑动贴纸都不会展开。轻点色条只展开标题，再点标题才跳转；固定色条模式仍可直接跳转。色条和当前页尖角一起适配窄边距，触控范围不变。页边贴附近起手的横向滑动不翻页。切换显示不重新分页。贴纸按区域和书籍文件保存，和批注一样支持跨端同步与 `.libzora` 加密备份。各设备单独设置显示方式。漫画与 PDF 不显示该入口。
- 漫画 EPUB 支持智能双页和条漫滚动。切换布局或恢复阅读时，用原图出现序号和图内比例定位，而不是使用屏幕切片序号。通过「目录 → 批注 → 添加页面批注」点按图片创建笔记，点击标记编辑，点击列表条目跳回原图位置。
- PDF 支持缩略图、批注列表、跳转历史与页码校正。跨页选区按页保存，在一个事务内写入，笔记正文只保留在首段。点击编辑器外部收起键盘但保留草稿；删除需二次确认。

书签的 `BookFileId`、章节路径、fragment 和 `ReaderContentPosition` 会完整传过原生桥接层，
按位置打开时优先使用对应文件，不会把 PDF 的位置应用到 EPUB。跳转原注前会强制保存正文
返回点；足注浏览仍累计阅读时间，但不把注释章节写为正文进度。零秒保存也会更新书库进度。
关闭阅读会取消当前阅读会话的搜索、AI、翻译及朗读准备请求。
界面偏好在点击时立即更新，再异步保存；请求版本检查避免旧回复覆盖新的选择。
原生保存只提交用户本次改动的字段，阅读器内部更新的 PDF 缩放因此不会被旧的界面副本写回；
保存失败时回落到最后一次成功持久化的值，而不是尚未保存的乐观状态。C# 侧偏好更新会主动推送到 Swift。
加密 API Key、SMTP 密码和同步密钥的主密钥存放在不参与 iCloud 备份、不迁移到其他设备的 Keychain 条目中；
旧版沙盒密钥文件在设备存储确认保存同一份密钥后才会删除。
原生开关的 Accessibility 标识位于开关自身，滚动后不会把标签所在的整行当成开关点击区。
更改搜索词或关闭阅读器会取消过期请求。每次查询使用独立标识，旧结果不会回写当前搜索。EPUB 先展示当前可见页的匹配，再在后台搜索当前章，随后每 10 章
推进后续章节及书中前面的章节。缺失索引按章保存，取消后保留已完成章节；下次查询继续建立。
结果边搜边显示并可直接跳转，同段多次出现分别列出，重叠索引片段按实际位置去重，最多显示
200 条。扫描和数据库访问不占用阅读导航锁，后台任务持有数据操作租约直至退出。
目录的层级关系和可见条目仅在加载或折叠状态变化时重建，避免滚动时反复遍历整个目录。

阅读页四周的 SwiftUI 留白使用与 `ReaderPalette` 相同的纸张颜色（跟随、白、米、绿、黑），
正文上下不出现色带。选中文字后点击正文只取消选择，不翻页，也不打开工具栏。
目录打开时标记并滚动到当前章节，面板标题显示书名；插图等没有独立目录项的页面
归属前一个目录项。
阅读资料中的 EPUB 划线和笔记显示日期，导出仍写入章节路径或页码。
阅读页的提示显示在当前工具栏上方，不遮挡选择工具栏。

高级排版可选择页码、章节、剩余时间或关闭底部进度。点按可见的底部进度区域唤出阅读工具栏。
章节按目录条目计数（与目录面板一致），开启底栏时名称和
全书百分比仍显示在底部。多个目录条目共用一个 EPUB 文件时，底栏名称、目录当前项和
进度都按文件内的章节锚点定位；只存放脚注的附页不参与进度、不计页数，也不会被翻页
打开。页码是整本书的
页码：当前章节使用实际分页数，其余章节先按章节文件大小估算，约两秒后由后台
精确分页替换，打开大部头不会阻塞首屏。大章节优先排到恢复位置之后约 8000 字，再后台补全；
补全前以文本位置显示进度，依赖完整分页的跳转、跨章回翻和朗读会等待目标章排版完成。
无文本位置的旧阅读记录仍先完整排版，以保留原有恢复精度。剩余时间用该书累计阅读时长与进度学习
阅读速度，至少积累 2 分钟且进度超过 1% 后才显示时间，学习期间显示「阅读速度
估计中」。PDF 没有目录时，章节模式显示页码。朗读中、暂停或切章时，收起播放器直接显示右侧波形浮标，
点按浮标直接展开完整播放器，不改变播放状态。停止朗读后收起不再显示浮标。
启用系统媒体控制后，锁屏副标题显示当前段 / 总段数。播放音频文件时，进度条对应当前音频段；
实时朗读没有确定时长，只报告分段进度，不估算全章时间。
离线听书选中章节后才显示底部操作区，取消全部选择即收起。
缓存任务创建成功后，离线听书面板自动切换到「缓存列表」，本批章节置顶。多彩模式沿用书籍详情页的当前封面取色。
手动关闭面板不会中止缓存，任务由当前书籍的阅读会话管理，单独缓存不会弹出播放器。
播放器缓存环和列表总进度按本批已就绪的音频片段比例更新，缓存清单发布前最多显示 99%。成功后静默恢复缓存按钮，仅失败时提示。取消、换书或更换语音配置后不会误报。退出书籍会取消任务，系统挂起期间不保证继续执行。
重新打开离线听书时，进行中的任务自动进入「缓存列表」，可查看进度或取消。列表展示已完成及本次阅读会话的任务状态，
缓存过程中按章显示已缓存段落数、总段落数和百分比。完成状态以当前语音配置的有效缓存清单为准。

横排滚动正文在按住拖动时按手指位移 1:1 跟随，识别拖动后补齐起始阈值内的移动，
细小移动不丢弃；速度和距离仅在松手后的惯性阶段放大，减速按实际经过时间计算。
按下立即停止惯性，停住手指再松手不继续漂移；漫画保持原有惯性曲线。
书籍打开、翻页和切换的既有动画时长不变。底部百分比使用真实滚动位置，起点为 0%，
跨章与反向滚动保持连续，进度条定位使用同一套百分比映射。注释预览不因页码或章节标题
的异步刷新自动关闭；浏览辅助注释章节不改变正文进度或给全书增加额外页数。
普通章节解析使用有界内存缓存，重开书籍和邻章切换可复用解析结果；已经排好的正文页可直接翻到，
仅在越过已排版范围时等待剩余章节。展开脚注的内容不进入普通章节缓存，全书页数统计也不会
挤掉当前阅读内容的缓存。字体、视口和版式变化仍正常重新排版。
iOS 左右分页另有阅读会话内的双向排版窗口：当前章就绪后，先准备下一正文章的开头分页，
再准备上一正文章的完整分页以取得准确末页；跨章后复用刚离开的布局以支持立即回翻。
窗口最多保留两个邻章，智能、低占用、高性能的估算保留预算分别为 10、6、16 MiB，不缓存页图或阅读进度；字号、字体、视口、
目录锚点及源文件变化时失效，关闭阅读释放。前台可接管相同目标的在途预热，不等待无关邻章。
渐进解包完成前及超预算的章节使用原有前台加载；回翻的缓存未命中直接完整排版，避免先排前缀再重排全章。
从当前章首页立即回翻也不再等待当前大章补全，目标上一章的末页仍必须准确完整。
动画时长与跨章松手触发的手势行为不变。Debug 可设 `LIBZORA_READER_PAGE_METRICS=1`，
输出章节就绪、末页定位与动画就绪阶段的耗时及方向，不输出书名、路径或正文；排版命中不等于真机帧率已验证。
开启「导入后预缓存」时，空闲时只考虑近 30 天阅读或近 7 天导入的未读完本地书籍，
预热恢复章和一个邻章，并提前发现系统中西文字体。单纯更新阅读进度不会重复解包。
「存储占用」中的智能、低占用、高性能分别最多预热 4、1、6 本，阅读磁盘缓存清理目标分别为
150 MiB / 5 本、75 MiB / 2 本、300 MiB / 8 本。手动清理保留听书音频、封面和导入暂存。
进入后台或收到内存警告时回收可重建的位图、图片和预排版结果，不取消前台导航或朗读。
开始阅读、切后台和清缓存/恢复数据时暂停后台工作，
不存在的本地文件不会为预热而自动下载。缓存未完成的大书、首次格式转换和复杂图片书
仍可能需要额外准备时间；3D 动画时长不因书籍大小改变，仍等待当前视口实际首帧。
滚动模式的初始视口与最终视口使用相同顶部边界，避免首次打开额外重排。

横排正文按语言采用不同节奏：以英文等拉丁字母为主的普通段落使用适度两端对齐，
先收紧中文字体偏宽的英文空格，再只微调词间距以收齐右边，不拉散字母；词间距最多
0.65 em，较短行只作有限扩张，段落末行与显式换行仍左对齐。标准行距 1.75 在英文正文中按 1.55 排版，
紧凑和宽松仍保持由紧到松。无首行缩进的英文段落保留至少 0.35 em 的轻微段间距，
更大的预设段距继续生效。中文正文与竖排保持原有行距；中文混排两端对齐时，英文单词
作为完整单位，不伸长内部字母。拉丁单词中的弯撇号若带中文字体的全角字框，只收去尾部
多余空白，保留原字形；已有连字符处可换行，重音和组合字符留在同一拼写单元。
超过实际正文列宽的长词按完整字素应急换行，搜索、划线与阅读位置仍使用原文偏移。
这些规则属于移动端运行时排版策略，不重置或改写已选择的字体、字号、纸张与排版档位。

「排版 → 正文字体」列出内置京华老宋体、CoreText 提供的系统字体（苹方、宋体、
楷体等，只保留包含常用简体汉字的字面）和可下载字体（思源宋体、霞鹜文楷、
朱雀仿宋、思源黑体，均为 SIL OFL 1.1）。系统字体的字节由
`SKTypeface.OpenStream()` 在内存中交给 HarfBuzz，不读取系统字体目录。下载目录
定义在 `ReaderFontCatalog`，iOS 仅随包携带许可文件，不附带可选字体或样张。字体列表不显示预览按钮和示例行。
浏览列表、已安装字体切换和删除均不联网。每日额度由国际区服务端管理，不向客户端展示。
`reader.fontDownload` 先向当前环境的账号服务
申请短时下载票，再通过独立字体 Worker 下载。进度和取消按请求区分，同一进程内短时重试
可续传。客户端按目录校验长度、SHA-256 及字体可用性后才安装。未开放时仍可使用本地字体。
偏好只保存稳定键（`system:<Family>` 或 `catalog:<id>`）；iOS 更新会改变应用容器
路径，所以绝对路径只存在于内存注册表，每次启动由 `FontLibraryService` 从清单重建。
切换字体会在新布局安装完成后释放上一款系统字体占用的内存（苹方 TTC 约 59 MB）；
如果后台排版或表格预览仍在合成，则等合成结束后释放，切换回来时再按需重新加载。

阅读状态、批注弹窗和 AI 流式文本由独立的 `NativeReaderSession` 发布，只有阅读页观察它。
翻页、朗读进度和 AI 输出不会让书库等标签页重新计算。书库刷新时只替换有变化的数据，
书库和阅读资料每次渲染只做一次筛选、排序或分组。

## iPad 与可调整窗口

原生前端支持 iPad 横竖屏与分屏，布局以当前窗口的实际宽度为准，不以设备型号或
`UIScreen` 的完整屏幕宽度推断。四个标签页继续保留各自的导航与页面状态；宽窗口
使用 iPadOS 的顶部标签栏，紧凑窗口由系统调整导航位置。

- 书库和收藏夹按可用宽度增减列数；紧凑窗口允许一至两列，不强行压缩为三列。
  封面预加载与实际书架共用尺寸策略，收藏夹卡片不会随横屏拉成半屏宽。
- 书库、阅读资料、阅读数据与「我的」复用同一页头：26 点标题、44 点标题行、
  16 点顶部留白和 24 点页面左右边界。列表、资料、设置表单与书籍详情随窗口铺满，
  不对整页居中限宽；六张统计卡在宽窗口中排成一行，窄窗口按三列、两列或一列显示。
  日期柱按至少 44 点宽分配点击区；空间不足时可横向滚动，旋转后保留选中日期。
- 书籍详情在横向窗口宽度不少于 760 点时将封面与简介、信息并排展示；其余窗口恢复
  纵向布局，简介与书籍信息仍与书库边界对齐，底部阅读按钮最大宽度为 420 点。
- EPUB 单栏最大宽度为 840 点，横屏双栏最大宽度为 1240 点，阅读工具栏最大宽度为
  720 点，笔记卡最大宽度为 560 点；PDF 的缩放与适页继续使用整个窗口。视口变更时
  重排并保留阅读位置，不改写用户的偏好。开书期间改变窗口也会在加载完成时核对布局；
  PDF 双页 520 点、正文及漫画双栏 760 点的阈值按实际尺寸判断，不取整。
- 搜索结果避让停靠键盘，窄栏批注样式和色块分行。阅读区域变化会取消旧脚注预览，
  不沿用重排前的锚点。
- 长按与设置选项菜单按实际安全区和标签栏位置约束。旋转或调整窗口时收起已过期
  的锚点菜单，不重建页面；系列面板限制在可用高度内，并允许滚动查看全部内容。
  笔记键盘避让使用所属窗口中的键盘交集，浮动键盘不产生整条底部留白。

共享尺寸策略的无界面回归在 `tests/Libzora.Mobile.iOS.LogicTests`；真实 iPad 的
横竖屏书库、收藏夹、设置、详情、阅读与 PDF 检查在 `NativeTabletLayoutTests`。
运行后者时显式选择 iPad 模拟器，使用该模拟器里的独立预览副本，不重置 iPhone 17
上的已有书库。准备好该 iPad 的预览书库后，使用尚不存在的结果目录运行：

```bash
python3 -I tests/Libzora.Mobile.iOS.UITests/run-tests.py \
  --simulator "<iPad simulator UUID>" --results /tmp/libzora-ipad-ui-results \
  --suite NativeTabletLayoutTests \
  --only testLibraryAndCollectionsReflowAcrossRotation \
  --only testProfileAndBookDetailsRetainNavigationAcrossRotation \
  --only testReaderReflowsWithoutResettingProgress \
  --only testPdfRetainsFullLandscapeViewport \
  --only testLiveSearchLeavesRoomForTheDockedKeyboard \
  --only testReaderSurvivesMultitaskingAppSwitch \
  --only testReadingDataPagesUseShelfBoundaries \
  --only testTopLevelPagesUseShelfHeadersAndEdges
```

## 构建

需要 macOS、Xcode 命令行工具、仓库指定的 .NET SDK 和 iOS workload。
MSBuild 自动调用 `NativeUI/build-native-ui.sh`，按目标架构编译并链接 Swift 静态库。
最低系统版本为 iOS 15；iOS 26 的控件材质由系统提供。

Intel 模拟器 Debug（在仓库根目录执行）：

```bash
dotnet workload restore Libzora.sln
dotnet workload restore Libzora.Mobile.sln
dotnet build src/Libzora.Mobile.iOS/Libzora.Mobile.iOS.csproj \
  -c Debug -r iossimulator-x64 -p:UseSharedCompilation=false
```

Apple Silicon 将 RID 改成 `iossimulator-arm64`。

模拟器产物：

```text
src/Libzora.Mobile.iOS/bin/Debug/net10.0-ios/iossimulator-x64/Libzora.Mobile.iOS.app
```

真机使用 `ios-arm64`。开发直装和 TestFlight 按 [Beta 构建指南](ios-testflight.md) 打包，安装和启动见 [iOS 开发指南](ios-development.md#安装启动和查看日志)。模拟器通过不能代替真机验证。

必要时可以显式构建原有界面：

```bash
dotnet build src/Libzora.Mobile.iOS/Libzora.Mobile.iOS.csproj \
  -c Debug -r iossimulator-x64 -p:UseSwiftUIFrontend=false -p:Registrar=static \
  -p:IntermediateOutputPath=obj/Debug/ios-legacy-verify/ \
  -p:OutputPath=bin/Debug/ios-legacy-verify/
```

这个开关用于兼容性排查。旧前端产物位于
`src/Libzora.Mobile.iOS/bin/Debug/ios-legacy-verify/Libzora.Mobile.iOS.app`。
使用独立中间目录和输出目录，避免两个前端混用 Registrar 和构建缓存。

默认构建还会嵌入 `LibzoraWidgets.appex`，在 iOS 17 及以上提供「继续阅读」「阅读数据」「阅读之树」三个[小组件](widgets.md)。主应用和扩展通过 App Group `group.com.kingstacker.libzora` 共享数据，真机签名要求两份描述文件都包含该组。

iCloud 同步默认启用编译支持。真机描述文件需匹配当前构建的 CloudKit 和 iCloud Documents 权限。Beta 与正式版使用独立容器，只有同容器、同数据库环境的 iOS 和 macOS 构建才能互测，见[通道对照表](ios-testflight.md)。
模拟器诊断构建可用 `-p:EnableICloud=false` 或 `-p:EnableWidgets=false` 分别关闭对应能力。Full Beta 真机构建要求同时启用 SwiftUI、小组件和 iCloud，主应用使用 `Entitlements.FullBeta.plist`。
容器、签名和双设备验证步骤见 [iCloud 同步](icloud-sync.md)。

## 回归测试

正文跟手、惯性和多书开书使用独立的 `com.kingstacker.libzora.readerscrollcheck`，
不会清空真实书库。按住拖动测试会在手指尚未松开时输出截图检查点；图像校验脚本
按实际窗口宽度换算像素，检查 170 点手指位移和停住再松手的正文漂移。

```bash
python3 -I tests/Libzora.Mobile.iOS.UITests/prepare-reader-scroll-preview.py --app "$APP" --simulator "$SIMULATOR_ID"
python3 -I tests/Libzora.Mobile.iOS.UITests/run-tests.py --simulator "$SIMULATOR_ID" --results /tmp/libzora-reader-follow-results \
  --suite WidgetHomeScreenTests --only testHeldDragKeepsTheTouchedTextAtTheFinger \
  --only testEqualDistanceFlicksHaveDistinctSlowMediumFastRunways \
  --only testContinuousScrollTracksFingerAndCrossesChaptersBothWays \
  --only testLongChapterScrollKeepsChromeResponsive \
  --only testDifferentBooksOpenWithTheSameThreeDimensionalFlight
```

验证页边贴时，在上述隔离滚动夹具准备命令末尾加 `--with-page-tabs`，再单独运行
`WidgetHomeScreenTests/testPersistentPageTabsScrollJumpAndEdit`。该夹具在“双向跨章”中倒序写入 18 条测试贴，
用于检查按书序显示、独立滚动、跨章跳转和长按编辑。

Debug 中显式传入 `--libzora-test-reader-open-metrics` 可通过系统日志分别测量
请求到当前视口首帧、3D 动画开始和结束；日志不包含书籍标识、书名、路径或正文。
UI 测试另测正文操作可用时间，不能把自动化点击/查询开销误算成纯加载耗时。
正文和 PDF 底部进度区可点按唤出阅读工具栏；漫画没有页脚，轻点图片中央唤出工具栏。
慢/中/快等距拖动的回归显式使用 `--libzora-test-reader-scroll-metrics` 输出未取整的
Accessibility 进度值，不用页脚整数百分比判断微小距离差；正式版本不提供该诊断值。

全量用户提供书籍使用另一个独立的 `com.kingstacker.libzora.actualbookscheck`。
`ActualBookImportHarness` 复用正式导入管线生成元数据、封面与书库文件；各书源先放入
独立暂存目录，已解包 EPUB 在暂存副本中重打包，源文件不改写。来源清单、导入失败和
重复 SHA 文件映射只保存到外部结果目录，测试代码只使用编号。受保护的 MOBI 只校验
PalmDOC 加密标记与正常拒绝提示，不移除 DRM。构建导入工具后运行
`prepare-actual-books-preview.py --app "$APP" --simulator "$SIMULATOR_ID" --books-root "$BOOKS_ROOT" \
--group "<source folder>" --results "<new result directory>"`（`--group` 可重复）。
导入清单中的不同书籍数量通过 `TEST_RUNNER_LIBZORA_ACTUAL_BOOK_COUNT` 环境变量传给
`ActualBookOpenTests/testEveryProvidedBookOpensScrollsAndRestores`；被验证的保护标记编号通过
`TEST_RUNNER_LIBZORA_ACTUAL_PROTECTED_INDICES` 传入，只有这些文件可作为预期的 DRM 拒绝处理；逐本点击书卡进行首开、
短拖/快滑、关闭和恢复重开，保留每本截图及首帧/3D 计时，遇到失败继续后续书籍。


数据安全和书籍操作使用独立的 `com.kingstacker.libzora.iossafetycheck`，不会清空已有预览书库：

```bash
python3 -I tests/Libzora.Mobile.iOS.UITests/prepare-ios-safety-preview.py --app "$APP" --simulator "$SIMULATOR_ID"
python3 -I tests/Libzora.Mobile.iOS.UITests/run-tests.py --simulator "$SIMULATOR_ID" --results /tmp/libzora-ios-safety-results \
  --suite NativeDataSafetyUITests --only testRestoreButtonRespondsToOrdinaryTouch \
  --only testFailedReflectionLoadCannotOverwriteAndCanRetry --only testMaterialsDeleteCancellationAndFailureKeepTheRecord \
  --only testManualStatusUpdatesBookDetailLabel --only testChooseReadingFormatOpensTheSelectedFile \
  --only testExportBookOpensTheSystemShareSheet --only testTxtRulesPreviewAndCancellation
```

故障注入和 TXT 夹具链接仅用于 Debug 隔离测试；Release 不提供这些入口。

共享移动端测试包括原生 JSON 字段/枚举、设置默认值、精确阅读位置，以及打开失败时
不显示 Avalonia 控件、不覆盖已有进度的检查：

```bash
dotnet test tests/Libzora.Mobile.Tests/Libzora.Mobile.Tests.csproj -c Debug
```

系列归组与同步密钥确认另有不依赖 UIKit 的 Swift 逻辑回归，直接编译生产模型与策略，
不启动模拟器、不访问书库或网络。覆盖跨作者系列、成员增减与排序、同名推断的歧义，
以及“保存”和“立即同步”的密钥双输入与确认规则：

```bash
bash tests/Libzora.Mobile.iOS.LogicTests/run-tests.sh
```

### 模拟器书库与词典

装进模拟器给维护者查看的版本必须带真实书库和词典：`$HOME/Developer/books` 下的书籍
和 `$HOME/Developer/词典` 下的词典都要出现在 App 里。安装最新构建后运行：

```bash
python3 scripts/prepare-simulator-library.py \
  --simulator "<booted simulator UUID>" \
  --app "src/Libzora.Mobile.iOS/bin/Debug/net10.0-ios/iossimulator-x64/Libzora.Mobile.iOS.app"
```

脚本先结束 App，再通过 App 自身的导入管线补入缺失的书籍和词典：内容相同的书按
SHA-256 跳过，同名词典保留现有条目，已有书库和设置不会被清空；完成后重新打开 App。
只补齐已安装的构建用 `--no-install`，多台模拟器重复传 `--simulator`。

实际触摸测试位于 `tests/Libzora.Mobile.iOS.UITests`。测试启动独立的
`com.kingstacker.libzora.nativepreview`，使用真实 App 二进制和单独的数据容器。
准备脚本只复制数据库、书籍、封面和字体，排除连接设置、密钥和真实界面偏好。
它会在副本中把一本 EPUB/PDF 标记为 `Native UI EPUB` / `Native UI PDF`，
并重置已有 preview 容器中的测试数据。不要在源 App 正在写数据库时复制数据；
使用已停止 App 的本机数据快照。

```bash
SIMULATOR_ID="<booted simulator UUID>"
APP="src/Libzora.Mobile.iOS/bin/Debug/net10.0-ios/iossimulator-x64/Libzora.Mobile.iOS.app"
SEED="<local snapshot>/Libzora"

python3 tests/Libzora.Mobile.iOS.UITests/prepare-preview.py \
  --app "$APP" --simulator "$SIMULATOR_ID" --seed "$SEED"

python3 tests/Libzora.Mobile.iOS.UITests/run-tests.py \
  --simulator "$SIMULATOR_ID" --results /tmp/libzora-native-uitest-results
```

图片滑动与旋转使用另一个独立 Bundle `com.kingstacker.libzora.readermediapreview`，
准备脚本生成真实含图片 EPUB，不复制用户书库；重复准备时仅重置这本测试书的阅读位置。
测试检查首个可访问书库已准备完成、图片上拖动不展开、点击展开、缩放、实际横屏几何，
以及设备仍横向时关闭后恢复竖屏并保留页码。默认套件跳过此类，按以下方式单独运行：

```bash
python3 -I tests/Libzora.Mobile.iOS.UITests/prepare-reader-media-preview.py \
  --app "$APP" --simulator "$SIMULATOR_ID"
python3 -I tests/Libzora.Mobile.iOS.UITests/run-tests.py \
  --simulator "$SIMULATOR_ID" --results /tmp/libzora-reader-media-results \
  --suite ReaderMediaTests --only testDragDoesNotOpenImageAndViewerRotates
```

脚注兼容性使用独立的 `com.kingstacker.libzora.readerfootnotepreview`，不复制或重置现有书库。
准备脚本生成五本带真实公版书封面的 EPUB，覆盖以 CSS 上标与旧式锚点开头的正文容器、
依赖跨文件目标语义识别的多段注释、空 `alt` 图片的数据属性、图表浮窗、纯文本注释及普通章节链接。
图表浮窗以阅读列的正文页边距同时限制宽度和横向位置；在宽屏上达到 460 点宽度上限后仍可跟随引用位置。
交互测试还检查定位原注和返回原文后的阅读位置：

```bash
python3 -I tests/Libzora.Mobile.iOS.UITests/prepare-reader-footnote-preview.py \
  --app "$APP" --simulator "$SIMULATOR_ID"
python3 -I tests/Libzora.Mobile.iOS.UITests/run-tests.py \
  --simulator "$SIMULATOR_ID" --results /tmp/libzora-reader-footnote-results \
  --suite ReaderFootnoteTests \
  --only testLegacyCssFootnoteOpensWithoutChangingPosition \
  --only testCrossFileNoteKeepsAllParagraphsAndReturnsToSource \
  --only testImagePayloadUsesDataAttributeWhenAltIsEmpty \
  --only testFigureCardMatchesBodyMarginsAndCentersPreview \
  --only testChapterLinkNavigatesWithoutOpeningFootnote
```

排版兼容性使用独立的 `com.kingstacker.libzora.readerlayoutpreview`，同样不复制用户书库。
四本真实封面的样例覆盖发布方排版：隐藏属性的内联覆盖、重新可见的后代、隐藏表格行及分组、
无标记列表项的计数、有序/无序列表与悬挂缩进、目录列表不生成编号，以及 CSS 下划线/删除线、
下标、字距、大小写转换和小型大写。截图用于人工核对实际字形与版式：

```bash
python3 -I tests/Libzora.Mobile.iOS.UITests/prepare-reader-layout-preview.py \
  --app "$APP" --simulator "$SIMULATOR_ID"
python3 -I tests/Libzora.Mobile.iOS.UITests/run-tests.py \
  --simulator "$SIMULATOR_ID" --results /tmp/libzora-reader-layout-results \
  --suite ReaderLayoutTests \
  --only testFirstBatchLayoutRenders \
  --only testTocListDoesNotGainGeneratedNumbers \
  --only testHiddenCssOverridesAndTableRowsRender \
  --only testMarkerlessItemsKeepNumbering \
  --only testEnglishHyphenationBreaksLongWords
```

连续滚动验证使用独立的 `com.kingstacker.libzora.readerscrollcheck`，不复制或重置用户书库。
三本真实封面的短章节样例用于检查 50 点短拖、170 点长拖、快速惯性滑动，以及双向跨章时的正文衔接；
滚动正文不叠加上下渐隐遮罩。`WidgetHomeScreenTests/testMediumContinueWidgetOpensBooks` 则需要在桌面准备
主预览 App 的中号「继续阅读」小组件，实际点击两本不同书籍并检查阅读工具栏仍可显示状态栏；
iOS 26 的状态栏不在 App 的可访问树中，切换期间的闪烁需配合 CoreSimulator 录屏逐帧检查。

```bash
python3 -I tests/Libzora.Mobile.iOS.UITests/prepare-reader-scroll-preview.py \
  --app "$APP" --simulator "$SIMULATOR_ID"
python3 -I tests/Libzora.Mobile.iOS.UITests/run-tests.py \
  --simulator "$SIMULATOR_ID" --results /tmp/libzora-reader-scroll-results \
  --suite WidgetHomeScreenTests --only testContinuousScrollTracksFingerAndCrossesChaptersBothWays
```

`--results` 必须使用尚不存在的路径。运行器使用独立构建目录并对测试宿主做 ad-hoc 签名，
避免模拟器复用旧的未签名测试代码。测试覆盖标签页、连续打开输入弹窗、系统确认框取消/重开、键盘收起/重新聚焦、排版滚动和持久化、PDF 显示设置，
以及原生工具栏周围的正文触摸/翻页。结果包含 `.xcresult`、构建日志和 `screenshots/`。
截图通过 CoreSimulator 导出，在 XCTest 截图因显卡驱动返回黑图的机器上也可核对实际显示。
这些测试不会点击真实云端同步、发送邮箱或恢复备份。
`--only` 可重复指定，用于一次运行多个相关用例；阅读设置/PDF 用例还检查面板
位于屏幕下半部，并验证滚动后的开关和字体、纸张、方向持久化。
书库长列表滚动用例需要在隔离副本中准备足够多的书籍，再通过 `--only` 单独运行。
另有收藏夹/书库网格和列表尺寸一致、添加与长按移出、工具栏搜索框向左展开、
无结果/有结果搜索及正文跳转、段间距三档切换与持久化的用例。
纸张留白用例由运行器截图后逐列取色核对；选择用例检查点击正文只取消选择；
目录用例检查当前章节可见；阅读资料用例先载入资料页，再划线并确认新条目显示日期。
账号与会员用例需要隔离的本地中国区和国际区权益验证服务，用 `--only` 单独运行；
验证新账号不会自动领取试用，用户确认的天数须与服务端一致。把试用、永久授权和官方云容量分开验证；不能用旧的固定天数夹具推断线上资格。
`testAccountMembershipDevicesAndRightsRefresh` 检查 Free 账号刷新后不会自行获得永久权益、
无激活码或订单入口，以及设备会话撤销；默认套件仍跳过会创建临时账号的用例。

问题反馈页面显示支持邮箱和 GitHub Issues 链接，不显示桌面端的 QQ 群。`testDiagnosticPreviewCancelAndClear` 覆盖日志预览、取消分享与确认清空。
`testAboutShowsFeedbackGuideWithoutSignInOrUploadControls` 检查邮箱和现有渠道可见且无正文、截图、日志上传控件，
不会打开外部链接或真实提交内容。旧反馈上传用例及桥接命令已退役，详见[问题反馈与本地日志](feedback.md)。

覆盖升级验证使用第二个独立 Bundle `com.kingstacker.libzora.nativeupgradepreview`。
先用 `--upgrade-preview` 安装并启动旧前端，再用相同参数加 `--preserve-data`
覆盖安装原生前端。脚本为该容器写入人工偏好（浅色、米色纸、125% 字号和首行缩进），
升级测试检查已有 EPUB 与这些设置是否保留：

```bash
python3 tests/Libzora.Mobile.iOS.UITests/run-tests.py \
  --simulator "$SIMULATOR_ID" --results /tmp/libzora-native-upgrade-results \
  --only testLegacyUpgradePreservesLibraryAndPreferences
```

常规运行器运行十四项交互用例，覆盖升级用例需要完成上述安装顺序后单独执行。

本机日常预览默认使用现有 iPhone 17（`4A14BDC2-FC9E-4C58-8112-50834D1BC74E`）
和已有书库的 `com.kingstacker.libzora.nativepreview`，覆盖安装时加 `--preserve-data`，
保留该 Bundle、书库、设置和场景会话。上述不带此参数的准备命令仅用于首次建立测试副本。

```bash
python3 -I tests/Libzora.Mobile.iOS.UITests/prepare-preview.py \
  --app "$APP" --simulator "$SIMULATOR_ID" --seed "$SEED" --preserve-data
```

验证结束后可清理本次新建、仅含人工测试书的图片副本：

```bash
xcrun simctl uninstall "$SIMULATOR_ID" com.kingstacker.libzora.readermediapreview
```

CoreSimulator 覆盖安装时可能迁移数据目录，验证数据保留应比较文件内容，不依赖容器路径不变。

## 历史验证范围

下列结果仅对应各段注明的构建与设备，不代表当前分支或其他平台已通过相同验证。

2026-11-15，1.1.3（Build 12）最终把长按预览改为应用自己的覆盖层：只放大封面、书名和作者，
不再经过系统 context menu，因此没有系统预览的白色底板、圆角卡片和边缘弧形。预览以原书卡
中心为锚点、约 1.1 倍，绘制在底部标签栏之上；操作菜单为 iOS 26 液态玻璃面板，不画分隔线，
在书卡下方展开，空间不足时移到上方。
网格正常位置、靠近底栏和列表文字长按三个 XCTest 在 iPhone 17 模拟器上实际长按并通过，
截图见 `artifacts/ios-longpress-menu/ui-overlay-grid.png`、`ui-overlay-tabbar.png`、
`ui-overlay-list.png`。

2026-11-15，1.1.3（Build 12）将长按抬升从封面快照改为实时渲染的整张书卡：封面、书名和
作者一起浮到菜单遮罩和底部标签栏之上并同步放大，原位置书卡在菜单打开期间隐藏，避免留下
重影。预览宽度限定为栏宽，不再叠加额外缩放，只保留系统抬升自带的约 1.12 倍放大，与相邻
书籍仍保留约 9 点间距，不会碰到旁边的书。独立 XCTest 在模拟器上实际长按并截图通过
（`artifacts/ios-longpress-menu/ui-tile3`）。iPhone 16 已覆盖安装，CoreDevice 确认版本
1.1.3、Build 12；手机处于锁屏状态，自动启动被系统拒绝。

2026-11-15，1.1.3（Build 11）修复长按书籍时封面被菜单和底部标签栏遮挡：长按预览改为
封面快照，由系统与菜单一起抬升到菜单遮罩和标签栏之上，菜单在封面下方展开；原先在书架
内放大抬升的做法已移除，列表视图只截取封面区域。独立 XCTest 在 Build 10 与 Build 11
上实际长按并截图通过（`artifacts/ios-longpress-menu/ui-1`、`ui-2`）。iPhone 16 已覆盖安装，
CoreDevice 确认版本 1.1.3、Build 11；手机处于锁屏状态，自动启动被系统拒绝。

2026-11-15，1.1.3（Build 10）将普通启动的等待从 1 秒调整为 2 秒，保留 Libzora、宣传语
和并行书库预加载；恢复阅读仍跳过品牌动画和等待。模拟器与真机构建通过，实际模拟器录像
确认品牌与宣传语正常显示；nativepreview 保数据更新前后 753 个文件 SHA-256 一致。
iPhone 16 已覆盖安装，CoreDevice 确认版本 1.1.3、Build 10；自动启动被手机锁屏状态拒绝，
本次未完成真机打开验证。验证产物位于 `artifacts/ios-launch-build10/`。

2026-11-15，1.1.3（Build 9）增加约 1 秒的 Libzora / 宣传语淡入动画，书库预加载与动画
并行；启动时检测到上次未关闭的阅读会话，会跳过品牌内容和 1 秒等待，直接恢复原书原页。
独立 XCTest 的退出阅读、终止进程、冷启动恢复和页码保持检查通过，普通启动与恢复启动
均已录制实际画面。iPhone 17 的 nativepreview 保数据更新前后 755 个文件 SHA-256 一致；
iPhone 16 已覆盖安装并成功启动，CoreDevice 确认版本 1.1.3、Build 9。
验证产物位于 `artifacts/ios-launch-build9/`。

2026-11-15，1.1.3（Build 8）的模拟器与真机 Debug 包均完成构建，签名、`Assets.car`、
回退图标及真机小组件描述文件检查通过。图片手势 7 个场景通过（含长按后拖动和返回原点），
原有打开失败保留进度回归通过；独立 XCTest 实际验证了滑动不展开、点击展开、双指缩放、
横屏窗口及视口变宽、设备仍横向时关闭后恢复竖屏并保持页码，以及再次打开和横向翻页。
启动录像确认宣传语先于已载入封面的 34 本书库出现。现有 iPhone 17 的 nativepreview
已保数据覆盖更新，最终安装前后的 753 个书库和设置文件 SHA-256 全部一致。
产物与截图位于 `artifacts/ios-reader-media-build8/`。首次安装尝试时 iPhone 16 离线；
随后设备恢复连接，已完成保数据覆盖安装。CoreDevice 确认手机上的版本为 1.1.3、Build 8，
并成功启动正式 Bundle `com.kingstacker.libzora`。上述功能交互回归在模拟器上执行，
本轮真机检查涵盖覆盖安装、版本确认及启动。

本次迁移的共享移动端测试已通过 15 项。iOS 模拟器 Debug 已完成构建。
外观恢复后的标签页、连续输入弹窗、系统确认框、同步设置键盘、阅读正文触摸和 PDF
设置用例已通过；缩小阅读设置面板后的 EPUB、PDF、标签页三项回归也已通过。
进一步压低到 220 点后的 PDF 面板单项复测通过。
EPUB 用例验证开关滚动后可点击，纸张、字号、缩进和方向在关闭重开后保留，
并检查设置面板留出至少上半屏正文。
增加段间距并复用工具栏搜索框后，收藏夹样式/管理、工具栏搜索与正文跳转、段间距保存、
阅读设置滚动、正文触摸/翻页、PDF 显示设置、标签页导航和系统确认框共八项用例同轮通过。
共享移动端测试重新通过 15 项；横排/竖排排版和设置归一化测试通过 88 项，包含
段间距不改变段内行距/文字偏移、增大间距重新分页且不丢失文字的检查。
最终 `Assets.car` 已检查包含浅色、深色、着色的三个 `Libzora` 图标栈及 Page/Spine 图层，
并包含旧系统需要的图标 PNG。iOS 模拟器和 macOS Debug 构建通过，
`ios-arm64` 的 Swift 模块交叉编译通过；后者不等于完整真机安装验证。
旧版到原生版的保数据覆盖升级已在独立模拟器容器中通过：启动日志确认恢复了旧场景会话，
UI 测试确认旧书库、浅色外观、米色纸、125% 字号和首行缩进保留。
2026-11-08 已完成 `ios-arm64` Debug 完整签名构建，并覆盖安装到 iPhone 16（iOS 27.2）。
正式 Bundle 为 `com.kingstacker.libzora`，显示名为 `Libzora`。覆盖安装前已备份应用数据，
安装后、首次启动前的 317 个数据文件与备份逐文件 SHA-256 一致，共 70,742,621 字节，
原有书库、收藏夹、阅读进度、批注、书签和设置保留。普通启动成功，设备进程检查确认
新安装路径中的应用持续运行。本机验证记录位于 `artifacts/ios-device-review-20261108/`。
模拟器上的原生交互测试结果应以本次 `.xcresult` 为准；旧版真机测试记录不适用于新前端。
上述真机检查涵盖构建、覆盖安装、数据保留和启动，完整真机交互回归尚未执行。
2026-11-19 已完成 `ios-arm64` Release 优化包验证：C# 优化、LLVM 和 Swift `-O` 开启，
调试运行与调试符号关闭；5 个 Mach-O（含 PDFium 和小组件）逐一签名校验通过。
已用正式 Bundle 保数据覆盖安装到 iPhone 16（iOS 27.2.1），主程序与小组件进程均成功运行；
手机原有 15 个书库文件的路径与大小清单不变，原有界面与阅读偏好未改写。
上述仍是开发签名的真机安装/启动检查；App Store 发行签名包与完整真机交互回归尚未验证。
云端同步、实际邮件发送、设备语音和备份恢复仍需使用测试账号/数据在真机上验收。

2026-11-08 审查修复后，共享移动端测试 15 项通过，iOS 模拟器 Debug 构建通过，
常规 UI 回归 14 项在 iPhone 17（iOS 26.5）模拟器上同轮通过。
米色、黑色、白色纸张截图的页面边缘从顶到底各为单一颜色。

2026-11-12 增加 iOS“我的 → 关于 → 问题反馈”：未登录时显示登录门槛，登录后可选择
反馈类型、填写描述和联系方式，并通过系统照片选择器添加最多三张截图。
共享移动端契约测试 39 项通过；SQLite 协议服务测试 49 项通过（1 项实时 PostgreSQL
用例按环境跳过）；iOS 模拟器 Debug 构建通过。iPhone 17（iOS 26.5）模拟器上，
“关于页反馈入口/登录门槛”和“注册 → 选择功能建议 → 填写 → 添加照片 → 提交”的
端到端用例通过，服务端确认收到 736×1600、约 116 KB 的 JPEG 截图和反馈编号。

2026-11-13 修复小组件深链与上次阅读恢复的冲突：点击「阅读数据」小组件时清除
待恢复的阅读会话、取消正在打开的阅读器并关闭阅读页，目标标签不再被正文页覆盖。
在 iPhone 17（iOS 26.5）模拟器上用预置桌面小组件验证：冷启动和阅读中退到桌面
两种场景均进入「阅读数据」且不显示正文；「继续阅读」小组件仍正常打开书籍。
共享移动端测试 46 项通过，iOS 模拟器 Debug 构建通过。

2026-11-13 阅读页底部信息与启动体验：页码改为整本书页码；底部进度移除「本章
剩余」，「全书剩余」按用户自身阅读速度学习估算，学习期间显示「阅读速度估计中」。
继续阅读中号小组件列出最近在读的四本书，点哪本进入哪本；启动恢复阅读时先显示
封面加载页，不再先闪一下书库。翻页动画在切换正文前等待一帧，避免快照尚未合成
时先露出新页的闪烁。iPhone 17（iOS 26.5）模拟器验证：页码从本章模式切换为
「273 / 383」，全书剩余显示「全书剩余约 15 分钟」；冷启动录屏中没有书库画面；
中号小组件第二行直接打开《Native UI EPUB》。共享移动端测试 46 项通过，
iOS 模拟器 Debug 构建通过。

阅读正文的渲染没有改写为 Swift。后续若要更换正文渲染器，应先验证跨平台内容定位、
批注、搜索和阅读统计，再替换该独立的显示层。
