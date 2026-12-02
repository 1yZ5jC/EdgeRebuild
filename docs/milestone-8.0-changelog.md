# EdgeRebuild Milestone 8.0 更新日志

> 版本：**8.0 · Metro IE 打磨**
> 日期：2026-12-02
> 范围：`c841144`（Pre1）… `a6e9ed1`（Pre14），以及 17763 Hub / 设置兼容修复
> 最低平台：Windows 10 1809（10.0.17763）

## 概览

Milestone 8.0 用 14 个预览版，把 Metro IE 窗口从“可用的磁贴主页”推进到
“接近 IE11 形态、同时保留现代浏览器能力”的完整界面。重点不是简单换皮，而是把
底部面板、触控手势、双引擎、InPrivate、Tab Sweep 等能力重新组织进 Metro 的交互语言。

本里程碑主要完成：

- **视觉签名**：黑色 chrome、活动标签描边、圆形地址栏按钮、边框 URL 框、白色系统设置面板。
- **结构面板**：三列建议、右侧收藏夹、底部 Tabs 面板 + 全屏标签网格、Metro 色板 Tab Sweep。
- **标签操作**：右键菜单、中键关闭、滚轮横滚、关闭全部确认、菜单锚点与命令栏去重。
- **阅读与沉浸**：地址栏阅读按钮、Ctrl+Shift+R、全屏隐藏底栏、右键 / 底缘上滑唤出。
- **页面手势**：主窗口与 Metro 共用触摸 / 触摸板左右滑动，带网页优先与边缘判定。
- **现代能力**：渲染引擎切换、InPrivate 窗口 / 模式、WebView2 缺失提示、网页右键菜单、跳转列表。
- **1809 兼容**：修复 17763 上 Hub / 设置分区点击后内容不切换、设置面板打开空白。

---

## 新功能

### 1. Metro 视觉与底栏

- 黑色 chrome（`#000000`）、活动标签深色底（`#333333`）+ 2px Metro 蓝描边（`#0078D7`），
  面板层级使用 `#1F1F1F`，与主窗口皮肤 / `ThemeManager` 隔离，Metro 固定深色。
- 标签条 40px、地址栏 50px；标签宽 160–240px，右端固定 `+` / `…`，活动标签自动滚入视野。
- 地址栏圆形按钮（36×36、细白描边），URL 框为 40px 边框输入框；聚焦时白底黑字，
  显示清除 X 与“前往”按钮，失焦恢复深色。
- 设置面板重做为 346px 白色系统面板：灰色扁平按钮、矩形开关、分段缩放条、浅色下拉框，
  与黑色 IE 面板区分。
- “按钮圆圈”开关：关闭后地址栏 / 标签条按钮只显示图标，不画外围圆圈。
- 新增 / 调整的按钮补齐 `AutomationProperties.Name`，Tab 顺序按视觉顺序排列。

### 2. 地址栏与建议

- 前进 / 后退按钮实时跟随标签历史状态，导航完成、后退 / 前进、脚本改历史都会刷新。
- 默认三列建议面板：**常用**（收藏）、**搜索**（当前引擎优先的三家查询链接）、
  **网页**（历史匹配 + 剩余收藏，按 URL 去重）。
- 输入即出、不抢焦点；↑↓ 在列内循环、←→ 切换非空列、Enter 打开选中项、
  Esc 关闭；输入法组词期间方向键 / 回车交还 IME。
- 设置 → 调试 → “旧版单列建议”可回退旧版紧凑 Flyout，便于对比 / 排查。
- 地址栏提交网址、搜索词或选择建议时导航**当前标签**，不再强制新建；
  只有没有活动标签时才回退新建。底栏 `+` 与 Ctrl+T 仍用于新建。
- 阅读按钮位于刷新与收藏之间，仅在文章页或阅读模式中显示，状态与“更多”菜单、
  Ctrl+Shift+R 同步。

### 3. Metro 收藏夹面板

- 星标按钮打开右侧全高黑色收藏面板，带半透明遮罩；点击遮罩或关闭按钮收起。
- 文件夹逐级进入 / 返回，收藏与文件夹同列表展示；选择收藏直接导航当前标签。
- “添加当前页”默认加入根目录；同一 URL 全局唯一，已收藏时按钮禁用。
- 面板复用 `FavoritesManager` 数据路径，与主窗口 Hub 的收藏管理保持一致。

### 4. Tabs 面板与标签操作

- 新增 `MetroTabsPanelControl`：地址栏上方的底部面板（高约 210px），
  标题“标签页”，右上 `+` / `…` / 关闭；横向缩略图列表，活动项蓝框。
- 当前标签显示实时缩略图；后台标签使用 favicon + 标题卡片，避免临时显示后台 WebView
  造成 airspace 闪烁；选中后切换并收起，关闭标签会刷新面板。
- `…` 内保留“全屏标签视图”（原三列网格）与“关闭所有标签”；关闭全部先确认，
  关闭后由 `TabCountChanged` 自动补一个空白标签页。
- 标签条、底部 Tabs 面板、全屏标签网格共用同一套右键菜单：
  新建标签页、重新加载、复制网址、关闭标签页、关闭其他标签页、关闭右侧标签页、
  搁置此标签页；三处均支持中键关闭。
- 标签条支持鼠标滚轮横向滚动（纵向轮映射为左右），标签很多时不必先找滚动条。
- 命令栏收敛为“新建标签 / 标签视图 / 更多”；刷新保留在地址栏，全屏与设置收进
  地址栏“…”菜单，标签条“…”只保留标签 / 窗口操作。
- 地址栏“…”、标签条“…”、Tabs 面板“…”菜单锚定各自按钮并向上展开；
  命令栏“更多”菜单关闭后才收起命令栏，避免锚点消失。
- 标签按钮模板显式消费 `Padding`，恢复 favicon 左侧 8px 留白。

### 5. Metro Tab Sweep

- 标签右键新增“搁置此标签页”；固定标签、最后一个标签、InPrivate 下禁用。
- 标签条“…”新增“已搁置的标签页”，用 Flyout 承载主窗口同款 `SweptTabsPane`，
  通过 `ApplyColors` 注入 Metro 固定色板。
- 面板内可整组 / 单页还原、删除、搁置其他标签页；时间桶与空状态沿用主窗口。
- 仍使用全局 `SweptTabManager`，与 `SessionTabs` 隔离；InPrivate 不提供入口。
- Metro 不为搁置额外截图，卡片统一显示占位骨架，避免跨窗口共享预览缓存。

### 6. 阅读模式与全屏沉浸

- 阅读按钮按标签 + URL 缓存文章检测结果；页面加载开始先收起旧状态。
- Ctrl+Shift+R 进入 / 退出阅读模式；Esc 优先退出阅读模式，再逐层收起面板。
- 进入全屏先收起设置 / 收藏 / 标签面板与命令栏，再隐藏底栏；
  右键或底缘上滑临时唤出底栏，Esc 先收底栏、再按一次退出全屏。
- 全屏下忽略“始终显示地址栏和标签”的常显设置；退出全屏恢复常显。

### 7. 页面内左右滑动与历史

- 新增 `PageGestureBridge`：WebView2 走 `postMessage`，EdgeHTML 走 marker 轮询，
  主窗口与 Metro 共用 `SwipeBack` / `SwipeForward` 处理。
- 触摸：水平 ≥120px、垂直 ≤40px、900ms 内；右滑后退、左滑前进。
- 触摸板：同时监听 `wheel` 与旧式 `mousewheel`，`deltaMode` 归一为像素；
  累计 ≥96px、至少 2 次事件（单次 ≥240px 可立即触发），600ms 窗口、1000ms 冷却。
- 宿主 XAML 横向轮兜底与页面桥共用 `SwipeGestureGate`，避免同一次手势双触发；
  左右 24px 边缘不接管，跳过输入框、canvas / video。
- 网页优先：手势起手或指针位置命中横向可滚动祖先 / 页面横向溢出时，
  只要还能朝手势方向滚动就交给网页；只有到达对应边缘才允许翻页。
- 页面桥触发后延迟 80ms 复查 `scrollLeft`；宿主兜底导航前用
  `BuildHorizontalScrollProbeScript` 按方向探测，探测失败 / 无响应一律放行。
- 页面内绘制固定指示器（`pointer-events:none`），显示方向、阈值与“松开即返回 / 前进”状态。
- 设置 → 常规与 Metro 浏览器设置新增“页面内左右滑动”总开关
  （`SwipeNavigationEnabled`，默认开）；关闭后页面脚本、宿主兜底与指示器同时停用。
- 新增 `BrowserHistoryTracker`：宿主侧记录每个标签的顶层 URL 栈与当前索引，
  随会话写入 `SessionTabs.HistoryUrls/HistoryIndex`；恢复时在懒标签首次加载前装回。
  旧会话没有历史列时退化为当前 URL 单条；恢复后的首次重定向只修正当前条目，
  保留前进分支。

### 8. 引擎、InPrivate 与 WebView2

- 地址栏“…”与命令栏“更多”新增“渲染引擎”子菜单（EdgeHTML / WebView2，当前项打勾）。
- 切换引擎时先建新标签再关旧标签，保留当前页 URL 与固定状态；
  Metro 主页按新引擎重新打开，本窗口后续新标签使用新默认引擎。
- 新增“新建 InPrivate 窗口”和“进入 / 退出 InPrivate 模式”；标签条“…”也提供
  “新建 InPrivate 窗口”。
- Metro InPrivate 窗口启动时设置 `TabManager.IsInPrivateWindow`，不写历史、不保存会话、
  不提供 Tab Sweep；标题带 `InPrivate -` 前缀。
- Metro 界面获得焦点时 Ctrl+Shift+N 新建 InPrivate 窗口；网页内容内同样生效，
  经 WebView2 / EdgeHTML 页面快捷键桥新增 `csn` marker 回传。主窗口页面内也支持。
- 新增 `WebView2Runtime` 探测：未安装 Evergreen Runtime 时自动回退 EdgeHTML，
  并弹出带“下载 WebView2 Runtime”入口的提示。
- 自动回退路径只提示一次，避免每个新标签都弹窗；用户显式切换到 WebView2 时每次提示。
  覆盖 Metro 启动、主窗口引擎切换、WebView2 标签初始化三条路径。

### 9. Metro 网页右键菜单

- 空白处右键仍唤出 Metro 命令栏，保留 IE 的 AppBar 语义。
- 输入框、选区、链接、图片改用与主窗口一致的完整网页菜单：
  复制、粘贴、全选、搜索选中内容、标记高亮、稍后读、集锦、打印、查看页面源代码、
  前进 / 后退等。
- WebView2 与 EdgeHTML 均回传 `IsEditable` / `HasSelection`；粘贴优先 `insertText`，
  input / textarea 用选区替换兜底，失败时提示 Ctrl+V。
- 菜单固定 Metro 深色色板；“网页捕获”等仅主窗口提供的能力在 Metro 菜单中隐藏，
  不显示死菜单项。

### 10. 跳转列表与快捷键

- 新增 `JumpListService`：任务栏 / 开始菜单跳转列表提供“新建 InPrivate 窗口”、
  “新建窗口”，以及最多 8 条“最近关闭的标签页”。
- 最近关闭项只把短 ID 放进系统参数，URL 存在 `LocalSettings`；支持冷启动与运行中激活，
  1.5 秒内去重，避免 `OnLaunched` / `OnActivated` 双路执行两次。
- InPrivate 窗口的关闭标签不进入跳转菜单；清除关闭标签时同步清空。
- Metro 快捷键：Ctrl+T / W / L / N / Shift+N / R / Shift+R / F、Ctrl+Tab、
  Ctrl+Shift+Tab、Ctrl+1–9、F5、F11、Esc 逐层收起。

---

## 修复

### 17763 Hub / 设置分区切换

1809 的 `NavigationView` 在点击导航项时可能只更新选中态，不触发 `SelectionChanged`。
此前 Hub 只在 `SelectionChanged` 中切换面板，所以左侧“下载”已出现蓝色选中条，
右侧仍停留在收藏夹；设置面板也因构造阶段设置 `SelectedItem` 不触发事件而内容空白。

修复内容：

- `HubPane` / `SettingsPane` 改用 `ItemInvoked` 作为主切换路径，`SelectionChanged` 仅作补充。
- 新增 `NavigationViewTagHelper`，按
  `InvokedItem.Tag` → 容器 `Tag` → 容器 `Content` 的 `Tag` → `MenuItems` 对象引用 /
  Content 文本 的顺序解析分区。
- 设置面板构造时直接填充默认“常规”分区，打开即有内容。
- Hub 用 `_appliedSectionTag` 去重 `ItemInvoked` / `SelectionChanged`，避免重复刷新数据源。
- `ShowHistory` / `ShowDownloads` 先直接切面板，再同步 `SelectedItem`。
- 增加低频诊断日志：`[Hub] 分区=...`、`[设置] 分区=...`；
  事件参数无法识别时输出 `item=... container=...`。

2026-12-02 用户在真实 17763 上复测通过。

### 其他修复

- **Ctrl+Shift+N 在网页内不生效**：页面快捷键桥新增 `csn`；Metro 改用 KeyDown / KeyUp
  自行追踪 Ctrl / Shift，窗口失活时清零；主窗口页面内同样支持新建 InPrivate 窗口。
- **WebView2 缺失提示过频**：自动回退只提示一次；用户显式切换引擎、Metro 显式请求
  WebView2 时每次提示。
- **Hub 选中态与内容不一致**：分区切换不再依赖单一 `SelectionChanged`。
- **设置面板打开空白**：默认分区在构造阶段直接填充。
- **标签 favicon 贴边**：标签模板显式消费 `Padding`，恢复 8px 左留白。
- **菜单飘到窗口中间**：各“…”菜单锚定按钮向上展开；命令栏“更多”延迟收起。
- **命令栏职责重叠**：刷新 / 全屏 / 设置从命令栏移入地址栏“…”菜单。
- **Tab Sweep 色板不统一**：复用主窗口面板时注入 Metro 固定色板。

---

## 兼容性

- `TargetPlatformMinVersion` 保持 `10.0.17763.0`；未固定 NativeAOT ILCompiler，
  未设置 `RuntimeFrameworkVersion`。
- 17763 没有 `AppWindow` / `XamlRoot`，继续走 `PlatformCompat` 的 NativeView 窗口路径；
  Metro / InPrivate 子窗口创建链已在 17763 日志中确认成功。
- 17763 的 `NavigationView.ItemInvoked` 与 `InvokedItemContainer` 可用；
  本次按运行时实际类型 `NavigationViewItemBase` 做兼容解析。
- EdgeHTML 与 WebView2 双引擎均覆盖地址栏、前进后退、缩放、查找、阅读模式与右键菜单。
- WebView2 未安装时自动回退 EdgeHTML；安装 Runtime 后下次新建 WebView2 标签即可恢复，
  无需重启应用。

---

## 验收状态

| 项目 | 状态 |
|---|---|
| R6-1 导航 / 建议交互 | 已实机通过 |
| R6-2 三列建议面板 | 已实机通过（用户确认效果） |
| R6-3 底部 Tabs 面板 + 底缘上滑 | 代码完成，待完整实机回归 |
| R6-4 阅读按钮 + 全屏沉浸 | 代码完成，待完整实机回归 |
| R6-5 页面内左右滑动 | 代码完成，触摸 / 触摸板待实机复验 |
| R6-6 地址栏提交导航当前标签 | 代码完成，待明确实机验收 |
| R6-7 标签操作打磨 | 已实机通过 |
| R6-8 菜单锚点与标签留白 | 已实机通过 |
| R6-9 命令栏去重 | 已实机通过 |
| R6-10 Metro Tab Sweep | 已实机通过 |
| R6-11 后台标签缩略图 | 候选，未实现 |
| R6-12 引擎 / InPrivate / WebView2 提示 | 代码完成；WebView2 缺失提示已实测，整体继续复验 |
| R6-13 网页右键菜单 | 已实机通过 |
| 17763 Hub / 设置分区切换 | 2026-12-02 用户复测通过 |

---

## 已知限制

- EdgeHTML 不支持滚动位置回报，Metro 底栏“滚动自动隐藏”仍只对 WebView2 生效。
- Metro Tab Sweep 不生成缩略图，卡片统一显示占位骨架。
- 底部 Tabs 面板的后台标签只显示 favicon + 标题；实时缩略图留作 R6-11 候选。
- PDF 始终使用 WebView2；未安装 Runtime 时无法查看 PDF。
- WebView2 未安装时自动回退 EdgeHTML，部分现代网站可能不兼容。
- 页面内左右滑动在网页横向滚动区域采用“网页优先”，必须到达边缘才翻页；
  与特定站点手势冲突时可在设置中关闭总开关。
- 双击标签条空白处新建标签尚未实现。
- 真实 Windows 10 1809 的完整回归仍在按
  `docs/win10-1809-regression-checklist.md` 执行。

---

## 升级说明

- 新增设置键：`MetroAlwaysShowChrome`、`MetroCircleButtons`、
  `MetroCompactSuggestions`、`SwipeNavigationEnabled`；默认值均保持升级前的可见行为。
- `SessionTabs` 新增 `HistoryUrls` / `HistoryIndex` 字段，SQLite 自动加列；
  旧会话没有历史记录时退化为当前 URL 单条，不影响启动。
- 跳转列表使用 `LocalSettings` 保存最近关闭项；清除关闭标签或清除浏览数据时同步清空。
- WebView2 缺失提示改为“自动回退只提示一次，显式切换每次提示”。

---

## 相关文档

- [`docs/metro-ie-original-vs-current.md`](metro-ie-original-vs-current.md)：Metro IE 原版对照与逐项实现说明。
- [`docs/win10-1809-regression-checklist.md`](win10-1809-regression-checklist.md)：17763 实机回归清单。
- [`docs/roadmap.md`](roadmap.md)：R6 路线图与后续计划。
- [`README.md`](../README.md)：项目概览与构建说明。
