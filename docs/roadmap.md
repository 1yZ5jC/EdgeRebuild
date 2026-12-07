# EdgeRebuild 改进路线图

来源：旧版 Edge（EdgeHTML/Spartan）与 Metro IE（Win8/8.1）设计对标分析。
状态标记：[ ] 待办 / [x] 完成 / [-] 暂缓（含原因）

## 下一阶段开发计划（2026-08-24 制定）
### R1 稳定化收尾（当前批次）
- [ ] R1-1 多窗口回归清单执行：主/副/Metro/InPrivate 开关、槽位恢复、快捷键路由、关闭链日志全绿
      （2026-11-05 已完成 17763 兼容模式下的主/副/Metro/InPrivate/槽位恢复/Ctrl+T/W 路由验证，
       修复副窗口快捷键跨线程 0x8001010E；标准模式补齐 Ctrl+L/F/G/H/J/D/Tab/1/2/Shift+T/R/F5 矩阵，
       修复 Ctrl+J 选中“稍后读”的索引缺陷与退出 InPrivate 残留两个标签的问题；
       修复标签悬停预览 DataWriter 流释放导致截图空白，新标签页不再跳过 NTP，
       Metro 网格恢复 EdgeHTML 标签缩略图（用户实测普通网页/NTP/Metro 均正常）；
       待真实 1809、Ctrl+Tab 内容焦点 accelerator 改造、Ctrl+P 与 Ctrl+Shift+M/S 手动确认）
- [ ] R1-2 关闭链观察期：收集 `[窗口关闭]` 异例行一周，确认 WebView2 销毁竞态已绝迹
- [x] R1-3 存量警告清零：FindViewItem 返回类型改 `TabViewItem?`（连带 4 处调用点判空）、
      HistoryTemplateSelector 加 partial、ReaderService.ParseResult/DownloadDocToCacheAsync 返回类型可空化；
      全仓可空注解存量债（CS8618 等）另行专项，不在本项范围
- [x] R1-4 下载目录回退可视化：落入应用私有目录时 toast 告知用户一次（含真实路径指引）

### R2 工程健康
- [x] R2-1 核心服务单元测试：Tests/EdgeRebuild.CoreTests（xUnit，源码链接方式共享纯逻辑文件），
      UrlInputResolver 全矩阵 25 用例通过；运行方式 `dotnet test Tests/EdgeRebuild.CoreTests`
- [x] R2-2 轮询定时器治理：pageKeyTimer / ctxPollTimer 仅在活动标签为 EdgeHTML 时运行，
      随 TabChanged / 清空启停（SyncPageKeyPolling / SyncCtxPolling）
- [x] R2-3 [-] WinUI 3 迁移：**因项目设计原因永久排除**（不评估、不规划）
- [x] R2-4 NativeAOT 版本策略根治：移除显式 `Microsoft.DotNet.ILCompiler` 固定与 `RuntimeFrameworkVersion`，
      运行时包与 ILCompiler 全部交给 SDK bundled 版本成套解析（SDK 10.0.403 → 均为 9.0.22）；
      修复 `Overriding System.Private.CoreLib.dll with a newer version is not supported`，
      以后升级 .NET 9 补丁只需升级 SDK，不再需要手工同步两个版本号

### R3 功能演进（原 P2 遗留 + 新增）
- [x] R3-1 集锦 Collections：CollectionGroup/CollectionItem 双表 + CollectionManager 单例 + Hub 第五区
      （分组列表→条目列表→右键添加→导出 Markdown/HTML）+ TabContextMenuManager/MetroPage 右键入口
- [x] R3-2 垂直标签试验：RootGrid 双列 + VerticalTabSidebar（200px）+ 菜单切换，标签在水平/垂直面板间迁移
- [x] R3-3 命令栏窄窗自适应：ToolbarControl VisualStateManager（≥720 全显 / 540-719 隐藏引擎选择器 /
      <540 再隐藏收藏+捕获按钮），SizeChanged 触发状态切换
- [x] R3-4 EdgeHTML 能力对齐再评估：结论——EdgeHTML 引用 21 文件（EdgeHtmlTab 412 行 vs WebView2Tab 895 行），
      维护面可控；Metro IE 强依赖 EdgeHTML（ms-appx-web 协议），不裁剪

### R4 旧版 Edge 设计对标（2026-11-07 记录，详见 `docs/edge-legacy-design-analysis.md`）
- [x] R4-1 快速收益：Hub 五区空状态（复用 `HubEmptyState`：线框图标 + 一句说明 + 一个主行动，
      搜索无结果切“清除搜索”）、菜单快捷键标注（Ctrl+P/F/Shift+S/H/Shift+T，只标真实注册项）+
      “缩放 N%”标题、PDF 适合页面/适合宽度两态、历史条目域名色块（首字母 + 同域名稳定配色，
      标题/域名双行 + 右侧时间）
      （2026-11-08 完成；用户实测功能已实现，待真实 1809 环境复验）
- [x] R4-2 标志性功能：标签页中心 + Tab Sweep MVP（2026-11-14）：
      独立 `SweptTabGroups` / `SweptTabs` 表，绝不写入 `SessionTabs`；一次搁置生成一组，
      组头显示数量/时间并提供“还原全部”“删除”（确认）；卡片 142×120，单击还原单页，
      右键可删除单页；时间桶为刚搁置（1 小时内）/今天/昨天/更早；固定标签、最后一个标签、
      InPrivate 不参与搁置；全局抽屉不按窗口隔离，还原按原顺序追加到当前窗口并保留引擎；
      缩略图只复用悬停预览缓存，未命中显示骨架，重启后仍为骨架；入口为标签右键
      “搁置此标签页”+面板“搁置其他标签页”，左侧覆盖层宽 clamp(内容区宽×55.6%, 320, 667)，
      与 Hub/设置/预览带互斥；清除浏览数据连带清空搁置组。入口图标采用旧版 Edge 的
      堆叠窗口字形（`BrowserMDL.ttf` U+ED50），字体随包分发。同时把原生 UI 中的 emoji
      按钮换成 Segoe MDL2 字形：Hub `E728`、站点安全 `E72E`/`E774`、挂起标签 `E708`；
      网页（NTP 等）内的 emoji 保持原样。
      Debug|x86 构建与数据层单测通过，UI 待用户实测。
- [x] R4-3a 阅读器视觉对齐 + 活动标签提示条（2026-11-12）：
      EPUB 阅读器与 PDF 阅读器统一为 40px 阅读栏 / 36×32 按钮 / 200px 侧栏 `#F7F7F7` /
      24px 状态栏 / 2px 进度线 / 章节圆点并入状态栏；EdgeHTML 下改用 `ms-local-stream`
      同源加载 reader 资源与虚拟 `book.epub`，规避 ms-appdata XHR 封锁；修复搜索
      （`book.resolve`）、书签面板入口（“添加当前页书签”）；活动标签水平 2px 顶部、
      垂直 3px 左侧强调条，亮/暗/ModernIE 均验证；恢复标签栏与工具栏之间整窗宽淡灰分割线，
      地址栏保持 40px 满高。Release|x86 NativeAOT 发布通过。
- [x] R4-3b 打磨收尾（2026-11-13）：
      标签预览带移到标签栏下方独立一行（高 120），展开时工具栏与网页整体下推；卡片宽度
      逐列跟随标签实际列宽，缩略图 Uniform 居中；预览带与 TabScrollViewer 等宽同偏移单向
      同步滚动，每次打开偏移归零，关闭按钮仅悬停显示。捕获并发限制为 2、解码宽 320px、
      PNG 先缩到 480px、关闭时释放位图，修复展开预览带触发的 0xc00001ad
      （STATUS_FATAL_MEMORY_EXHAUSTION，私有内存约 478MB → 103MB）。LayoutManager.Recalculate
      改为排队执行并读取最新 ActualWidth，修复连续缩放后标签条停在旧宽度。Hub 窄窗按实际
      可达宽度适配（窗口最窄约 516×900、面板 476）：OpenPaneLength 取 min(520, available-24)，
      收藏夹新建文件夹/导入/导出/管理在 <540 收进“更多”，导航栏 <480 切 LeftCompact。PDF 单双页/
      连续滚动、工具栏锁定/自动隐藏、紫色批注强调已实现，样本 PDF 渲染正常。
      注：真实 1809 环境复验待后续；UWP 内容区最小宽度受系统限制约 500px。
- [x] R4-3c 本地文档打开 + 阅读器会话恢复（2026-11-12）：
      新增 `DocumentOpenService` 统一识别网络/本地 PDF·EPUB，先下载或复制到
      `LocalState\contentcache`（按来源哈希命名，避免互相覆盖），再交给 EdgeHTML EPUB 阅读器
      或 WebView2 PDF/EPUB 查看器；PDF 始终强制 WebView2（EdgeHTML 无法运行 pdf.js）。
      阅读器标签恢复解析 `src`/`cache`/`file` 后重建缓存与查看器地址，不再直接 Navigate
      旧的 `ms-local-stream` / `pdfviewer.local` 地址。
      入口：菜单“打开本地文件…”（FileOpenPicker）、拖放到窗口非网页区域、地址栏
      `file:///` 与 Windows 路径（含空格、UNC）；网页内容区保留给页面自身拖放（如上传）。
      已验证本地 EPUB/PDF 打开、重启恢复、拖放（非网页区域）；单元测试 31 项通过；
      Release|x86 NativeAOT 发布通过（约 11.3 MB）。
- [x] R4-3d 标签预览带动画 + 箭头状态（2026-11-13）：
      预览带 `Height` 0↔120 Storyboard（展开 180ms、收起 140ms，CubicEase.EaseOut，
      EnableDependentAnimation），展开时工具栏与网页平滑下推；收起动画结束后再释放卡片位图。
      快速连点以当前 ActualHeight 为新基准并校验 Completed 引用；尊重系统“显示动画”设置。
      两个预览按钮改为状态箭头：收起 `E70D`、展开 `E70E`，ToolTip/UIA Name 同步切换。
      Debug|x86 构建通过，UI 效果由用户实测确认；实现与退路记录见
      `docs/preview-strip-animation-research.md`。
- [x] R4-3e EPUB 双页跨章拼页 + 满宽阅读区 + EdgeHTML 修复（2026-12-07，用户实测通过）：
      双页模式把相邻 section 的 view 追加/前置到同一滚动容器，裁掉 `forceEvenPages`
      补出的章末空白页并用内容页数对齐，最多保留 6 个 view，章节间可连续前后翻。
      EdgeHTML 下显式 `view.show()` 显示新追加的 iframe；改用文本节点 `Range` 定位真实
      内容页数，避免 `textWidth()` 把空白列计入后把下一章推出视口；view 坐标改用
      `getBoundingClientRect()` 计算。`Ctrl+Shift+D` 可在状态栏显示拼页诊断。
      移除 `#viewer` 的 `max-width` 与 `#stage` 的居中布局，单页/双页书页铺满整个阅读区，
      不再在两侧留灰边；保留 EPUB 自身内边距与版心。已验证 Chromium 100%/200%、1200/1600
      宽新开与运行中拉伸、单页模式、设置面板开合及 `many.epub` 160% 字号 20 章往返；
      `Debug|x86` 构建通过，单测 93/93；EdgeHTML 由用户实测通过。
- [x] R4-3f 旧版 Edge 下载提示条（2026-12-07，用户实测通过）：
      新增 `Controls/DownloadBar`：底部居中、最大 960px、高 62px，顶部 2px 强调色 + 底部 2px
      进度线；显示文件名、`已接收 / 总大小 - 百分比`，按状态提供暂停/继续、取消、重试、打开、
      查看下载；关闭只收起提示条，不取消下载，新下载会重新弹出。多窗口只在下载发起时的前台
      窗口显示；Hub/设置面板打开时向左让位，朗读浮层在下载条出现时上移避让。
      `DownloadManager` 增加 `DownloadStarted` 事件，暂停/继续/取消补发状态变更通知，
      WebViewOperation 挂载后立即刷新一次 UI。`Debug|x86` 构建通过，单测 93/93。
- [-] R4-4 暂缓：PDF 朗读、Sweep 重命名/共享整组/首次引导动画、经典皮肤、扩展体系/独立 PDF 进程
      （原因：成本/收益不匹配，或与现有 WebView2/pdf.js 架构冲突）
- [x] R4-5 Tab Sweep 决策（2026-11-14）：选择产品化“已搁置”抽屉，不做当前标签列表；
      固定标签排除；InPrivate 禁用；多窗口共享全局抽屉、还原到当前窗口。
- [x] R4-6 收藏夹文件夹（2026-11-15）：新增 `FavoriteFolders` 表与 `FavoriteItem.FolderId/SortOrder`，
      支持无限层级；Hub 收藏夹改为扁平树行（缩进/折叠、新建子文件夹、重命名、移动到文件夹、
      递归删除），搜索时平铺结果并显示文件夹路径；收藏栏根级文件夹显示为按钮 + 递归
      `MenuFlyout` 子菜单；导入/导出按 Netscape 书签格式递归处理 `<H3><DL>`，保留层级并合并
      同名文件夹；同一 URL 仍全局唯一，星标判断不变，新收藏默认进根目录。窄窗下“新建文件夹”
      与导入/导出/管理一并收进“更多”。数据层单测 50 项通过，Debug|x86 构建通过，UI 待用户实测。
- [x] R4-7 收藏编辑面板（2026-11-15）：点击地址栏星标或按 Ctrl+D，在收藏按钮下方弹出小面板，
      可修改名称并选择根目录或任意层级文件夹；面板内可直接新建文件夹（建在当前选中位置下并自动
      选中）；已收藏时预填名称/位置并提供“删除收藏”，未收藏时直接添加。保存/删除经
      `FavoritesManager.Changed` 联动星标、收藏栏与 Hub。Debug|x86 构建通过，数据层单测 50 项
      通过，UI 待用户实测。
- [x] R4-8 收藏夹体验增强（2026-11-15）：文件夹“打开全部/在新窗口打开全部”（收藏栏菜单与 Hub
      右键均支持，递归包含子文件夹，超过 10 项弹确认；新窗口通过 `NewWindowArgs.Urls` 启动时批量
      建标签）；收藏栏溢出左右滚动按钮；收藏栏右键补齐重命名/移动到文件夹/复制链接/新标签打开/
      上移/下移；Hub 管理模式增加“移动到…”，支持书签与文件夹混合批量移动；收藏项上移/下移排序
      会把同级 `SortOrder` 规范化为 0..n-1，兼容旧数据全 0；`FavoriteItem.FaviconUrl` 接通收藏栏
      与 Hub 图标显示，加载失败回退星形/文件夹图标。未引入拖拽排序。Debug|x86 构建通过，数据层
      单测 50 项通过，UI 待用户实测。2026-11-18 修复管理模式批量删除/移动收藏后的崩溃
      （0x8000FFFF）：先退出管理模式并清空选择，再修改数据源；`RefreshFavorites` 重建列表前
      也会退出管理模式，避免 `SelectedItems` 引用已移除项。
- [x] R4-9 启动性能清理 + 首批动画（2026-11-16）：
      设置改为启动时一次性读入内存（`SettingsManager.InitializeAsync/GetCached`），主题初始化不再
      阻塞 `.Result`；`DownloadManager` 缓存下载目录解析结果并增加 `EnsureLoadedAsync`，去掉
      App/MainPage 重复加载；Hub 隐藏面板不再预读历史/稍后读/下载，打开时只刷新当前分区，
      设置面板首次打开才加载；
      收藏栏重复构建移除；`crash.log` 增加 `[启动计时]`（DB/设置缓存/数据/主题/MainPage 导航/
      激活完成/会话标签恢复）。动画：Hub 与设置分区切换淡入 + 上移 8px、收藏夹栏高度 0↔44 + 淡入、
      星标 0.8→1.15→1.0 轻弹、新建标签淡入缩放 120ms；启动与会话恢复阶段不播放，尊重系统
      “显示动画”设置。Debug|x86 构建通过，数据层单测 50 项通过；2026-11-16 用户实测动画与
      启动表现正常（设置分区动画为后续补加，待实测）。
- [x] R4-10 会话标签懒加载（2026-11-17）：`SessionTabs` 增加 `Title` 列；启动恢复只构建标签条与
      内容宿主，引擎初始化/页面导航推迟到首次激活（`CreateTabAsync(deferNavigation, pendingTitle)`、
      `TabViewItem.LazyUrl/FallbackUrl/FallbackTitle`），恢复期间不逐标签切换、不逐标签写会话，
      完成后统一选中并保存一次；标签条先用上次标题/URL 占位，激活时按普通/阅读器/PDF·EPUB 统一
      文档流程加载。会话保存、关闭标签恢复列表、地址栏/导航状态、收藏星标、复制网址、刷新（含右键
      “重新加载”）、引擎切换、拖出新建窗口、全部标签加收藏、添加到集锦、Tab Sweep、悬停预览标题
      均接入兜底 URL/标题，避免懒标签被当成空白页。未激活的后台懒标签不生成缩略图，
      悬停预览/预览带显示占位图，首次激活后恢复正常。`DoNotTrack` 移至
      `WebView2Tab.EnsureInitializedAsync` 统一应用，运行时开关只更新已初始化标签，
      不再为设置 DNT 提前初始化 WebView2。Debug|x86 构建通过，数据层单测 50 项通过；
      2026-11-17 用户实测通过（启动耗时、懒标签首次激活、重启后会话保留、固定标签、Tab Sweep、
      拖出新建窗口、全部标签加收藏等）。
- [x] R4-11 标签前进/后退历史跨会话保存（2026-11-26）：新增 `Core/BrowserHistoryTracker`
      维护每个标签的顶层 URL 栈与当前索引，`SessionTabRecord` 增加 `HistoryUrls`/`HistoryIndex`
      两列；会话保存时写入，恢复时在懒标签首次加载前装回。恢复出多条历史的标签以宿主历史为准，
      前进/后退通过重新导航目标 URL 实现；同会话内仍优先使用引擎原生历史，保持瞬时体验。
      首次恢复导航若被站点重定向，只原地修正当前条目，不丢前进分支；同文档后退等不产生
      导航完成事件的场景由 `ObserveNavigationStart` 清掉失效步骤，避免后续普通导航被误判。
      旧会话记录没有历史列时退化为当前 URL 单条。临时输出 `Debug|x86` 构建通过，单测 91/91。

## 后续候选（2026-11-15 记录）
- [x] R5-1 标签页快速切换（2026-11-17）：Ctrl+Shift+A 弹出居中搜索面板（`Popup` 承载，避开
      EdgeHTML WebView 的 airspace 覆盖问题），按标题/URL 实时过滤当前窗口标签，↑↓ 循环选择、
      Enter 切换、Esc 或点击面板外关闭；当前标签标注“（当前）”，懒恢复标签用兜底标题/URL 显示，
      选中后按首次激活流程加载。焦点在网页内时经页面快捷键桥新增 `qa` marker 回传（WebView2 消息 /
      EdgeHTML 轮询），地址栏/工具栏焦点走 `ShortcutManager`。面板主题随皮肤更新，入场淡入 +
      从上方滑入 6px（120ms，尊重系统“显示动画”）；输入法组词期间方向键/回车交还 IME，打开时
      收起 Hub/设置面板，无匹配项时回车不关闭；未并入最近关闭标签。Debug|x86 构建通过，
      数据层单测 50 项通过；2026-11-17 用户实测通过（工具栏 / 地址栏 / 网页内触发、过滤、
      键盘与鼠标选择、主题、动画等）。
- [-] R5-2 Hub 全局搜索（2026-11-15 决定不做）：一个搜索框跨收藏/历史/稍后读/下载/集锦，结果按
      分区分组；现有分区搜索保留。
- [-] R5-3 收藏夹自动备份/恢复（2026-11-15 决定不做）：变更后防抖导出 Netscape HTML/JSON 到
      `LocalState\Backups`，保留最近 N 份，设置页提供恢复入口。
- [ ] R5-4 质量项（代码部分 2026-11-18 完成，真实 1809 复验待执行）：
      图标按钮 / 地址栏 / 搜索框已补 `AutomationProperties.Name`（含代码创建的标签关闭、预览关闭、
      收藏栏、Hub 图标与集锦分组、Metro 新建标签）；Hub 打开后焦点落到当前分区，Tab / 方向键
      导航，Esc 关闭并把焦点还给页面；页面级 Esc 先关 Hub / 设置覆盖层。nullable 存量警告
      从 598 清到 0（Debug|x86 构建 0 警告 0 错误），数据层单测 50 项通过。真实 Windows 10 1809
      回归按 `docs/win10-1809-regression-checklist.md` 执行，结果回填后再勾选本项。

### R6 Metro IE 打磨（2026-11-21）
- [x] R6-1 导航/建议交互修正（2026-11-21）：Metro 前进/后退订阅标签历史状态事件，
      并在当前标签 URL 变化时同步，不再只在切换标签时刷新；Metro 与主窗口地址栏建议
      Flyout 均启用 `ShowMode="Transient"` + `AllowFocusOnInteraction="False"`，边输入边弹
      建议不再抢焦点；Metro 建议面板放大（最小宽 360、最大高 400、行高 54、标题 15px）。
      临时输出 `Debug|x86` 构建通过，单测 50/50；用户实测焦点问题基本解决。
- [x] R6-2 底部全宽三列建议面板（C3，2026-11-22 完成，用户已确认效果）：
      三列面板为默认形态——“常用”（收藏）、“搜索”（当前引擎优先的三家查询链接）、
      “网页”（历史匹配 + 剩余收藏匹配，按 URL 去重并排除常用列）；仍由 Flyout 承载以规避
      EdgeHTML airspace；默认点击建议打开；键盘 ↑↓ 在列内循环、←→ 切换非空列、Enter 打开
      选中项（无选中时按输入内容解析）、Esc 关闭；不接在线搜索联想。设置页“调试 → 旧版单列建议”
      （`MetroCompactSuggestions`，默认关）可恢复旧版单列 Flyout 用于对比/排查。
      临时输出 `Debug|x86` 构建通过，单测 50/50。
- [ ] R6-3 底部 Tabs 面板（C1）+ 底缘上滑分层（B1，代码完成 2026-11-22，待用户实测）：
      新增 `MetroTabsPanelControl`，命令栏/标签条“…”的“标签视图”默认打开地址栏上方底部面板
      （Flyout 承载，标题栏 `+` / `…` / 关闭，横向缩略图，活动项蓝框；`…` 内保留“全屏标签视图”
      与“关闭所有标签”）。当前标签实时缩略图，后台标签用 favicon + 标题，避免临时显示后台
      WebView 造成 airspace 闪烁；选中/关闭标签会刷新面板，Esc 逐层收起。底缘上滑在底栏隐藏时
      先唤出底栏，再上滑才开命令栏。临时输出 `Debug|x86` 构建通过，单测 50/50。
- [ ] R6-4 阅读按钮 + 全屏沉浸（B3/B4，代码完成 2026-11-23，待用户实测）：
      地址栏刷新与收藏之间新增阅读按钮，`ReaderService.IsArticleLikelyAsync` 轻量检测文章页，
      可用或阅读中才显示；点击与“更多”/Ctrl+Shift+R 共用 `ToggleReaderMode`，阅读中图标高亮。
      检测按标签 + URL 缓存可用结果，加载开始先收起。全屏进入时收起面板/命令栏并隐藏底栏，
      右键/底缘上滑临时唤出，Esc 先收底栏再退全屏，退出恢复常显；全屏下忽略“始终显示”常显设置。
      临时输出 `Debug|x86` 构建通过，单测 50/50。
- [ ] R6-5 页面内左右滑动前进/后退（B2，代码完成 2026-11-24，触摸板兼容增强 2026-11-25，
      阈值上调 2026-11-26，边缘翻页与总开关 2026-11-28，横向滚动误触修复 2026-11-29，待实机）：
      新增 `PageGestureBridge`，WebView2 走 postMessage、EdgeHTML 写 marker 轮询，主窗口与 Metro
      共用 `SwipeBack`/`SwipeForward` 处理。触摸：120px 水平 / 40px 垂直容差、900ms 内；
      触摸板：标准 wheel + 旧式 mousewheel，deltaMode 归一为像素，累计 ≥96px 且 ≥2 次事件
      （单次 ≥240px 可立即触发），600ms 窗口、1000ms 冷却，负 deltaX 后退；
      宿主 XAML 横向轮兜底与页面桥共用 `TouchpadSwipeDetector`/`SwipeGestureGate`，避免双触发；
      左右 24px 边缘不接管；跳过输入框、canvas/video；触摸与触摸板统一按“网页优先”处理：
      起手/指针位置命中横向可滚动祖先或页面横向溢出时，只要还能朝手势方向继续滚动就交给网页；
      只有已到对应边缘（后退=左边缘、前进=右边缘）才允许翻页，避免中途误翻页。
      宿主兜底导航前用 `BuildHorizontalScrollProbeScript` 按方向探测指针下是否还能横向滚动、
      阅读器与 HTML 全屏，探测失败/无响应一律放行；页面桥触发阈值后延迟 80ms 复查
      `scrollLeft`，网页实际滚动了就取消导航。触摸板检测忽略纵向/零横向事件、允许小幅反向
      抖动，降低连续横滑被拆散导致“概率性无响应”。设置页“常规”与 Metro 浏览器设置新增
      “页面内左右滑动”总开关（`SwipeNavigationEnabled`，默认开），关闭后页面脚本与宿主
      兜底同时停用并隐藏指示器；
      本地 EPUB/PDF 阅读器与 HTML 全屏不接管；WebView2 原生滑动导航关闭避免双触发。
      每页首次带横向分量的轮事件记 `swa:`、首次横向占优事件记 `swd:` 到 crash.log 便于实机定位。
      页面内绘制固定指示器（`pointer-events:none`，避开 WebView airspace）：触摸横移 ≥24px 或
      触摸板累计 ≥24px 时显示左/右箭头与“继续滑动可返回/前进”；触摸达 120px 显示
      “松开即返回/前进”，触摸板达 96px 阈值高亮“正在返回/前进”，停止 700ms 或结束后自动隐藏。
      临时输出 `Debug|x86` 构建通过（无新增编译警告），单测 92/92。
      **已知问题（2026-11-28 实机复现，2026-11-29 修复待复验）**：部分页面横向滚动时
      仍会误触发前进/后退（复现页：必应图片搜索结果，EdgeHTML）。修复：① 一次触摸板/
      触摸手势只要网页曾横向滚动，整段手势都交给网页，即使滚到边缘也不再翻页，
      必须在边缘重新起手；② 横向轮到达页面时写入 `__edgWheelSeenAt`，宿主兜底探测到
      页面桥已接管就直接放行，避免两条路径对同一次手势归属判断不一致；③ 页面桥改为
      同时检查 `scrollingElement`/`documentElement`/`body` 三个视口候选，并监听捕获阶段
      `scroll` 事件，发生横向滚动即取消导航；④ 页面桥导航后清空宿主并行累计。
      临时规避仍为在设置中关闭“页面内左右滑动”。复验时保留 crash.log 中
      `[Gesture] 页面轮 swa/swd`、`[Gesture] 宿主兜底放行`、`[Gesture] 滑动后退/前进`
      行，用于确认是页面桥还是宿主兜底触发，以及当时的 delta 与 source。
- [ ] R6-6 Metro 地址栏提交导航当前标签（2026-11-24 修复，待实测）：
      地址栏输入网址/搜索词或选择建议后调用当前标签 `NavigateAsync`，不再强制 `CreateTabAsync`；
      仅在无活动标签时回退新建。底栏 `+` 与 Ctrl+T 仍用于新建标签。
- [x] R6-7 Metro 标签操作打磨（2026-11-29，用户实测通过）：
      标签条、底部 Tabs 面板与全屏标签网格统一支持右键菜单（新建标签页、重新加载、复制网址、
      关闭标签页、关闭其他标签页、关闭右侧标签页）与中键关闭；标签条支持鼠标滚轮横向滚动
      （纵向轮映射为左右，标签很多时不必先找滚动条）；Tabs 面板标题显示标签数量；
      “关闭所有标签”增加确认对话框（关闭后由 `TabCountChanged` 自动补一个空白标签页）；
      “更多”菜单新增“在页面中查找”（与 Ctrl+F 一致）和“恢复关闭的标签页”（Ctrl+Shift+T）。
      临时输出 `Debug|x86` 构建通过（无新增编译警告）。
- [x] R6-8 Metro 菜单锚点与标签留白修正（2026-11-29，用户实测通过）：
      标签按钮模板此前未消费 `Padding`，favicon 紧贴标签左边缘；改为显式套一层
      `Padding` 边框，恢复 8px 左留白。地址栏“…”、标签条“…”与 Tabs 面板“…”菜单改为
      锚定各自按钮、向上展开，不再落到窗口中间；命令栏“更多”菜单在关闭后才收起命令栏，
      避免锚点消失。标签右键菜单统一向上展开，明确从被右击的标签长出。
- [x] R6-9 Metro 命令栏去重（2026-11-30，用户实测通过）：
      命令栏收敛为“新建标签 / 标签视图 / 更多”，移除与地址栏重复的刷新/全屏/设置按钮；
      刷新继续由地址栏圆形按钮提供，全屏与设置收进地址栏“…”菜单（命令栏“更多”共用同一菜单）。
      标签条“…”更名为纯标签/窗口操作（标签视图、关闭所有标签、新建窗口），
      设置从该菜单移到地址栏“…”菜单，避免两个“…”菜单职责重叠。
- [x] R6-10 Metro 接入 Tab Sweep（2026-12-01，用户实测通过）：
      标签右键菜单新增“搁置此标签页”（固定标签、最后一个标签、InPrivate 时禁用）；
      标签条“…”新增“已搁置的标签页”，用 Flyout 承载主窗口同款 `SweptTabsPane`，
      仅覆盖 Metro 色板；面板内可整组/单页还原、删除、搁置其他标签页。
      复用 `SweptTabManager` 全局抽屉，仍与 `SessionTabs` 隔离；InPrivate 下不提供入口。
- [ ] R6-11 Tabs 面板后台标签缩略图（候选）：
      当前面板只显示 favicon + 标题；可评估为后台标签补缩略图，但需控制 WebView2 捕获
      开销，优先只对最近使用的前若干个标签生成。
- [ ] R6-12 Metro 引擎/InPrivate 入口与 WebView2 缺失提示（2026-12-01 实现，2026-12-02 继续实机复验）：
      地址栏“…”与命令栏“更多”加入“渲染引擎”子菜单（EdgeHTML/WebView2，当前项打勾）、
      “新建 InPrivate 窗口”和“进入/退出 InPrivate 模式”；标签条“…”也加入“新建 InPrivate 窗口”，
      Metro 界面获得焦点时 Ctrl+Shift+N 可直接新建（地址栏与网页内容内均经快捷键桥生效）。
      Metro InPrivate 窗口不写历史/会话，标题带 InPrivate 前缀；
      切换引擎时重建当前标签（保留固定状态），并更新本窗口后续新标签默认。
      新增 WebView2 Runtime 探测：未安装时自动回退 EdgeHTML，App 弹带下载入口的提示；
      自动回退路径只提示一次，用户显式切换到 WebView2 时每次都给提示；
      覆盖 Metro 启动、主窗口引擎切换与标签初始化路径。
- [x] R6-13 Metro 网页右键菜单按上下文区分（2026-12-01，用户实测通过）：
      空白处右键仍唤出命令栏；输入框、选区、链接、图片改用与主窗口一致的完整网页菜单，
      补齐复制、粘贴、全选、搜索选中内容、标记高亮、打印、查看源代码等常用操作。
      WebView2 与 EdgeHTML 均回传 `IsEditable`/`HasSelection`，粘贴优先 `insertText`，
      input/textarea 用选区替换兜底；菜单固定 Metro 深色色板。
- [x] R6-14 17763 Hub / 设置分区切换修复（2026-12-02，用户复测通过）：
      1809 的 `NavigationView` 点击导航项可能只更新选中态、不触发 `SelectionChanged`。
      Hub / 设置改用 `ItemInvoked` 主路径 + `SelectionChanged` 兜底；新增
      `NavigationViewTagHelper`，从 `InvokedItem`、容器、容器 `Content`、`MenuItems`
      多级解析分区 Tag；设置面板构造时直接填充“常规”，Hub 用 `_appliedSectionTag`
      去重重复事件，`ShowHistory`/`ShowDownloads` 直接切面板。
      诊断日志：`[Hub] 分区=...`、`[设置] 分区=...`。

## P0 — 高价值低成本
- [x] P0-4 多主窗口会话覆盖隐患：`SessionTabs` 单快照表，两个主窗口互踩（D1 同款）。方案：副窗口 `ParticipatesInSession=false`
- [x] P0-1 阅读列表（旧版 Edge Reading List）：Hub 第四区 + `ReadingListManager`（复刻 FavoritesManager 模式）+ Metro「更多→稍后读」
- [x] P0-2 选中文本→搜索引擎：TabContextMenuManager Selection 组加「用 {引擎} 搜索」
- [x] P0-3 主窗口标签悬停缩略图预览：300ms 防抖 + WebCaptureService 捕获 + 按标签缓存
- [x] P0-5 阅读视图字号/间距可调（ReaderService 注入参数化 CSS）

## P1 — 中成本高还原度
- [x] P1-6 Metro 底栏滚动感知自动隐藏（WebView2 滚动桥 150ms 节流回报；下滚收起、上滚/近顶/切标签/开面板恢复；EdgeHTML 不支持已注明）
- [x] P1-7 磁贴主页 ↔ 收藏夹联动：设置→常规「磁贴主页数据源=来自收藏夹」时，ntpmetro 每次加载注入前 8 个收藏覆盖磁贴（NtpTileSeeder，双引擎挂钩；镜像语义，页内编辑下次加载被覆盖）
- [x] P1-8 系统分享 DataTransferManager.ShowShareUI（主窗口网页右键「分享页面」+ Metro「更多→分享」；AppWindow 不支持时降级 toast）
- [x] P1-9 后台播放音频的标签显示喇叭指示（WebView2 音频桥；仅主窗口标签条；EdgeHTML 无消息通道不做，已知限制）
- [x] P1-10 标签挂起显性化：设置→性能加挂起排除名单（URL 关键词）；tooltip 注明收益与自动恢复

## P2 — 战略级
- [x] P2-11 集锦 Collections → 已合并至 R3-1（新表 + Hub 第五区 + 右键菜单 + 导出）
- [x] P2-12 垂直标签试验 → 已合并至 R3-2（RootGrid 双列 + VerticalTabSidebar + 菜单切换）
- [x] P2-13 Metro 窗口 InPrivate 开关（设置面板→隐私；IsInPrivateWindow 驱动，新标签生效、不持久化）

## AppBar 与 Win8.1 差异对齐
- [x] A1 布局：由六等分平铺改为「左侧全局命令 / 右侧上下文命令」分组（真 8.1 规范）
- [x] A2 按钮形态：图标+文字横排 → 8.1 式「图标上、标签下」垂直组合
- [x] A3 底缘上滑手势唤出（根网格触点跟踪，起点在窗口底缘 24px 内上滑 >40px）
- [x] A4 [-] Win+Z 键盘唤出：**放弃**——Win11 中 Win+Z 被系统抢占为贴靠布局，无法可靠拦截
- [x] A5 [-] 超时自动隐藏：**不加**——真实 8.1 为 light-dismiss（点外即收），我们已一致

## 多窗口稳定性（AppWindow 模型 + 会话槽位化）
- [x] MW0 **真·多视图 CreateNewView 已打通（2026-10-08，分支 `feature/multi-window-rewrite`）**：
      此前判定「UWP 多视图在此机器不可用、须迁 WinUI 3」的结论**作废**——当时被两个 bug 假阻塞：
      ① `viewId` 用 `-1` 哨兵而 `ApplicationView.Id` 是负数，`TryShowAsStandaloneAsync` 从未执行；
      ② `CreateNewView` 线程无 `SynchronizationContext`，`await` 续体掉线程池碰 XAML 即
      `RPC_E_WRONG_THREAD` 静默崩溃。修复后原生多视图窗口上屏、关闭、清理全链路验证通过。
      详细问题清单（15 条：现象/根因/修复/回归验证 + 反向集成 review 清单）见
      **`docs/multiview-solved-issues.md`**。当前 `PreferNativeView = true`，
      AppWindow 同线程方案保留为回退分支。

- [x] MW1 快捷键焦点守卫：AppWindow 同线程模式采用「GotFocus 上报槽位 + WindowManager
      广播 + IsFocusedWindow 双重判定」（失活窗口焦点元素残留问题）
- [x] MW2 关闭副窗口禁用全局快捷键：核查后**非缺陷**——ShortcutManager.Enable/Disable 为引用计数
- [x] MW3 标签预览 Popup 锚定本页 XamlRoot（AppWindow 共享主 UI 层时必需）
- [x] MW4 会话槽位化：SessionTabRecord 加 Slot 列，每窗口独立快照；启动主窗恢复 Slot 0 后
      WindowManager.RestoreSecondaryWindowsAsync 按槽位重建副主窗口；关闭即清槽位防幽灵恢复
- [x] MW5 WindowManager 注册表：AppWindow TryCreateAsync + Closed 联动清槽位；
      槽位最小未用分配/回收
- [x] MW6 MetroPage 窗口关闭不释放 WebView：Unloaded 时 DisposeAll + 停轮询定时器

## 多窗口 Demo 功能恢复（2026-10-08 起，分支 `feature/multi-window-rewrite`）

计划与逐条问题记录见 **`docs/multiview-solved-issues.md`**（E/C/G/I 各节）。

- [x] Phase 0 文档：`docs/multiview-solved-issues.md` 新建 + MW0 改写为「已打通」（Test8）
- [x] Phase 1 Tier1 标签条：`LayoutManager` + `TabDragManager` + `TabContextMenuManager` 接回；
      标签条行改 4 列 `Auto/Auto/Auto/*` + 溢出左右滚动按钮 + `DragCanvas` + 垫底 `TitleBarDragArea`；
      真实鼠标验证通过（新建/右键 7 项/拖拽排序/拖出/标题栏拖拽），详见 I 节
- [x] Phase 2 数据源加载：还原 `App.xaml.cs:114-125` 注释（5 项各自 try/catch 降级；启动日志无「加载失败」）
- [x] Phase 2.5 启动页改 `MainPage`（`App.xaml.cs:131`）+ 主菜单加「打开多窗口测试页」进 Demo；
      重启后 `RestoreSecondaryWindowsAsync` 生效（启动页是 Demo 时该路径从不执行）。验证见 F 节
- [ ] Phase 3 悬停缩略图预览 + Pin 固定标签（`MainPage.xaml.cs:1367-1451`、`TogglePinTabAsync`）
- [ ] Phase 4 收藏夹栏（→5 行布局）+ 快捷键（`ShortcutManager` 按页 KeyDown）
- [ ] Phase 5 垂直标签侧栏（`VerticalTabSidebar` + `ApplyVerticalTabs`）
- [ ] Phase 6 Hub 面板 / 网页捕获 / 查找栏

**已知阻塞 G2 — 已解除（2026-10-09）**：MainPage 副原生视图 `MeasureOverride` 抛 `0x8001010E` 崩溃。
根因是 **WinUI 2（`muxc:`）控件不支持多 UI 线程**（首个使用线程独占），已把 `HubPane`/`SettingsPane` 的
`muxc:NavigationView` 换成 UWP 自带 `NavigationView` 并验证 3 个副窗口 + Hub 面板均正常。
详见 `multiview-solved-issues.md` G2 节。

> **硬约束**：`MainPage`/`HubPane`/`SettingsPane`（及任何会进副窗口的页面）**不得新增 `muxc:` 元素**，
> 否则多开一个 MainPage 窗口即重现 G2 崩溃；`App.xaml` 里的 `muxc:XamlControlsResources` 只作资源字典保留。
