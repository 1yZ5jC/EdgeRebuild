using EdgeRebuild.Controls;
using EdgeRebuild.Core;
using EdgeRebuild.Services;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;
using TabViewItem = EdgeRebuild.Core.TabViewItem;
using ProgressRing = Windows.UI.Xaml.Controls.ProgressRing;

namespace EdgeRebuild
{
    public sealed partial class MainPage : Page
    {
        // ---- 字段 ----
        private bool _isLoaded;
        private string? _pendingUrl;
        private List<string>? _pendingUrls;
        private EngineType? _pendingEngine;
        private EngineType _defaultEngine = EngineType.EdgeHtml;
        private double _zoomFactor = 1.0;
        private bool _isEngineSwitching = false;
        // ---- 管理器 ----
        private TabManager _tabManager = null!;
        private LayoutManager _layoutManager = null!;
        private TabDragManager _dragManager = null!;
        private TabContextMenuManager _contextMenuManager = null!;
        private DownloadCoordinator _downloadCoordinator = null!;
        private AppMenuManager _menuManager = null!;

        // ---- 拖拽状态 ----
        private bool _isDragging;
        private bool _isNewWindow;
        private bool _isInPrivate;

        // ---- 收藏夹栏状态 ----
        private bool _favoritesBarVisible;
        private Storyboard? _favoritesBarStoryboard;
        private bool _suppressFavoritesBarAnimation = true;   // 启动时不播放展开动画

        // ---- 阅读模式：tab -> 原始 URL ----
        private readonly Dictionary<IBrowserTab, string> _readerModeUrls = new Dictionary<IBrowserTab, string>();

        // ---- 辅助窗口引用（AppWindow 同线程模型；主窗口为 null）----
        // 类型为 object：17763 没有 AppWindow，避免字段类型解析失败；操作统一走 AppWindowCompat。
        private object? _appWindow;
        private IDisposable? _sizeChangedSubscription;

        // ---- 多窗口焦点守卫 ----
        // AppWindow 同线程模式：Window.Current 恒指主窗口，失活窗口的 XamlRoot 内
        // 焦点元素残留 → 守卫 = WindowManager 槽位前台标记 && 本 XamlRoot 有焦点元素。
        private bool _windowActive;
        private readonly int _uiThreadId = Environment.CurrentManagedThreadId;   // 本页所属视图的 UI 线程
        private int _pendingSessionSlot;   // OnNavigatedTo 暂存，OnLoaded 使用
        private int _sessionSlot;    // 本窗口会话槽位（0=主窗口；副窗由 WindowManager 分配）
        private int _restoreSlot = -1;   // >=1：本窗口是启动恢复重建的槽位窗口
        private bool _isRestoringSession;   // 会话懒恢复中：不自动切换标签、不抢焦点

        private void OnSlotActivated(int slot) => _windowActive = (slot == _sessionSlot);

        // ---- 快捷键处理器引用（用于跨窗口守卫和反注册） ----
        private Action _shortcutNewTab = null!, _shortcutCloseTab = null!, _shortcutReopenTab = null!, _shortcutFocusAddressBar = null!,
            _shortcutRefresh = null!, _shortcutAddFavorite = null!, _shortcutShowHistory = null!, _shortcutShowDownloads = null!,
            _shortcutFind = null!, _shortcutFindNext = null!, _shortcutFindPrevious = null!, _shortcutCloseFind = null!,
            _shortcutPrint = null!, _shortcutNextTab = null!, _shortcutPreviousTab = null!, _shortcutHighlightMark = null!, _shortcutWebCapture = null!,
            _shortcutQuickSwitch = null!;
        private Action<int> _shortcutSwitchToTab = null!;
        private Action<PageShortcutKey> _shortcutPageKey = null!;

        // ---- EdgeHTML 页面内快捷键轮询（ScriptNotify 受白名单限制，改用 marker 轮询） ----
        private DispatcherTimer? _pageKeyTimer;
        private bool _pageKeyPolling;

        // ---- 宿主级触摸板回退：页面 wheel 未到达时，XAML 可达区域仍能捕获横向轮 ----
        private readonly TouchpadSwipeDetector _hostSwipeDetector = new TouchpadSwipeDetector();
        private bool _hostSwipeDiagLogged;
        private bool _hostSwipeDeferLogged;
        private bool _hostSwipeProbeBusy;
        private IBrowserTab? _hostSwipeTab;

        public MainPage()
        {
            this.InitializeComponent();
            RootGrid.PointerWheelChanged += OnRootPointerWheelChanged;
            // 本地 EPUB/PDF 拖放：统一挂在根布局上；handledEventsToo=true 以接收
            // WebView/标签条等子元素已处理的拖放事件。
            RootGrid.AllowDrop = true;
            RootGrid.AddHandler(UIElement.DragOverEvent, new DragEventHandler(RootGrid_DragOver), true);
            RootGrid.AddHandler(UIElement.DropEvent, new DragEventHandler(RootGrid_Drop), true);
            this.Loaded += OnLoaded;
            this.Unloaded += OnUnloaded;
        }

        /// <summary>
        /// 应用运行中从任务栏/开始菜单跳转列表激活：在当前窗口打开目标。
        /// target 为空 = 新建窗口；“inprivate:” = 新建 InPrivate 窗口；其余为 URL。
        /// </summary>
        public async Task HandleJumpListActivationAsync(string target)
        {
            if (string.IsNullOrEmpty(target))
            {
                if (!await WindowManager.OpenNewWindowAsync(_defaultEngine, "about:blank"))
                    NotificationService.ShowToast("无法新建窗口", "窗口创建失败");
                return;
            }

            if (string.Equals(target, "inprivate:", StringComparison.OrdinalIgnoreCase))
            {
                if (!await WindowManager.OpenInPrivateWindowAsync(_defaultEngine, "about:blank"))
                    NotificationService.ShowToast("无法打开 InPrivate 窗口", "窗口创建失败");
                return;
            }

            if (_tabManager == null)
            {
                _pendingUrl = target;   // 页面尚未完成加载：退化为启动后打开
                return;
            }
            await _tabManager.CreateTabAsync(_defaultEngine, target);
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            CleanupStaticEvents();
        }

        private bool _shutdownDone;   // 关闭清理幂等标志

        /// <summary>
        /// 显式关闭清理：AppWindow.Closed 时由 WindowManager 直接调用。
        /// 实测窗口销毁后 frame.Content=null 不一定触发 Unloaded，
        /// 因此不能依赖 Unloaded 事件执行释放链路。
        /// </summary>
        public void Shutdown() => RunShutdownCore();

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (_isNewWindow && !_shutdownDone)
                Services.Diagnostics.Log("[窗口] OnUnloaded 触发（窗口被关闭）");
            RunShutdownCore();
        }

        private void RunShutdownCore()
        {
            if (_shutdownDone) return;
            _shutdownDone = true;
            Services.Diagnostics.Log("[窗口] 关闭清理开始");
            // 窗口销毁竞态下任何清理步骤都可能抛（WebView2 Close / XAML 卸载 /
            // 组合动画中止）——逐步设防 + 落日志，既定位异常源，又保证
            // 某一步失败不跳过后续释放（否则 WebView 进程泄漏）。
            void Safe(string name, Action action)
            {
                try { action(); }
                catch (Exception ex)
                {
                    Services.Diagnostics.Log($"[窗口关闭] {name} 清理异常: {ex.GetType().Name}: {ex.Message}");
                }
            }

            Safe("静态事件", CleanupStaticEvents);
            Safe("会话Flush", () => _ = SessionManager.FlushAsync());
            Safe("下载协调器", () => _downloadCoordinator?.CleanupAll());
            Safe("悬停预览", () =>
            {
                _hoverTimer?.Stop();
                _previewCloseTimer?.Stop();
                if (_tabPreviewPopup != null) _tabPreviewPopup.IsOpen = false;
            });
            Safe("窗口尺寸事件", () =>
            {
                _sizeChangedSubscription?.Dispose();
                _sizeChangedSubscription = null;
            });
            Safe("快捷键Disable", () => ShortcutManager.Disable());
            Safe("槽位广播解绑", () => WindowManager.SlotActivated -= OnSlotActivated);
            Safe("主题事件", () => ThemeManager.ThemeChanged -= OnThemeChanged);
            Safe("布局管理器", () => _layoutManager?.Dispose());
            Safe("标签释放", () => _tabManager?.DisposeAll());
            Safe("拖拽管理器", () => _dragManager?.Dispose());
            if (_appWindow != null)
            {
                Safe("键盘解绑", () =>
                {
                    this.KeyDown -= OnWindowKeyDown;
                    this.KeyUp -= OnWindowKeyUp;
                });
            }
            Services.Diagnostics.Log("[窗口关闭] 清理完成");
        }

        private void CleanupStaticEvents()
        {
            DownloadManager.DownloadStarted -= OnDownloadStarted;
            DownloadManager.DownloadProgressChanged -= OnDownloadProgress;
            DownloadManager.DownloadStatusChanged -= OnDownloadStatusChanged;
            DownloadManager.RetryDownloadRequested -= OnRetryDownloadRequested;
            DownloadManager.Downloads.CollectionChanged -= OnDownloadsCollectionChanged;
            EdgeHtmlTab.DownloadRequested -= OnEdgeHtmlDownloadRequested;
            SettingsManager.SettingChanged -= OnSettingChanged;
            FavoritesManager.Instance.Changed -= OnFavoritesChanged;

            ShortcutManager.OnNewTab -= _shortcutNewTab;
            ShortcutManager.OnCloseTab -= _shortcutCloseTab;
            ShortcutManager.OnReopenTab -= _shortcutReopenTab;
            ShortcutManager.OnFocusAddressBar -= _shortcutFocusAddressBar;
            ShortcutManager.OnRefresh -= _shortcutRefresh;
            ShortcutManager.OnAddFavorite -= _shortcutAddFavorite;
            ShortcutManager.OnShowHistory -= _shortcutShowHistory;
            ShortcutManager.OnShowDownloads -= _shortcutShowDownloads;
            ShortcutManager.OnFind -= _shortcutFind;
            ShortcutManager.OnFindNext -= _shortcutFindNext;
            ShortcutManager.OnFindPrevious -= _shortcutFindPrevious;
            ShortcutManager.OnCloseFind -= _shortcutCloseFind;
            ShortcutManager.OnPrint -= _shortcutPrint;
            ShortcutManager.OnNextTab -= _shortcutNextTab;
            ShortcutManager.OnPreviousTab -= _shortcutPreviousTab;
            ShortcutManager.OnSwitchToTab -= _shortcutSwitchToTab;
            if (_tabManager != null)
            {
                _tabManager.PageKeyPressed -= _shortcutPageKey;
                _tabManager.PageMarkActionRequested -= OnPageMarkActionRequested;
                _tabManager.TtsTextRequested -= OnTtsTextRequested;
                _tabManager.NtpSearchRequested -= OnNtpSearchRequested;
                _tabManager.TabHoverStarted -= OnTabHoverStarted;
                _tabManager.TabHoverEnded -= OnTabHoverEnded;
                _tabManager.TabUrlChanged -= OnPreviewCacheInvalidate;
                ReadAloudService.StateChanged -= OnReadAloudStateChanged;
            }
            _hoverTimer?.Stop();
            _previewCloseTimer?.Stop();
            _previewStripRefreshTimer?.Stop();
            _previewStripRefreshQueue.Clear();
            if (_tabPreviewPopup != null) _tabPreviewPopup.IsOpen = false;
            _isQuickSwitchOpen = false;
            if (_quickSwitchPopup != null) _quickSwitchPopup.IsOpen = false;
            ShortcutManager.OnHighlightMark -= _shortcutHighlightMark;
            ShortcutManager.OnWebCapture -= _shortcutWebCapture;
            ShortcutManager.OnQuickSwitchTabs -= _shortcutQuickSwitch;
            WindowManager.SlotActivated -= OnSlotActivated;
            this.KeyDown -= OnWindowKeyDown;
            this.KeyUp -= OnWindowKeyUp;
            _pageKeyTimer?.Stop();
            _pageKeyTimer = null;
            RootGrid.PointerWheelChanged -= OnRootPointerWheelChanged;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = true;
            if (_isNewWindow) Services.Diagnostics.Log($"[窗口] OnLoaded 开始 thread={Environment.CurrentManagedThreadId}");

            // 多窗口：激活态由 WindowManager 槽位广播维护（页面 GotFocus 上报 +
            // TryShow/Closed 时的槽位通知）。原生视图副窗口没有 _appWindow，
            // 必须按 _isNewWindow 判定，否则会误走主窗口分支（_windowActive=true、
            // ReportSlotFocus(0)），并且不订阅槽位广播/不接管键盘。
            _sessionSlot = _pendingSessionSlot;
            if (_isNewWindow)
            {
                _windowActive = false;   // 副窗口等首次前台标记
                WindowManager.SlotActivated += OnSlotActivated;
                this.GotFocus += (s2, e2) => WindowManager.ReportSlotFocus(_sessionSlot);
                this.KeyDown += OnWindowKeyDown;
                this.KeyUp += OnWindowKeyUp;
                OnSlotActivated(WindowManager.ActiveSlot);   // 订阅前可能已广播过，补同步一次
            }
            else
            {
                _windowActive = true;   // 主窗口启动即默认激活
                this.GotFocus += (s2, e2) => WindowManager.ReportSlotFocus(0);
            }

            try
            {
                // ---- 布局管理器 ----
                _layoutManager = new LayoutManager(
                    TabBarBorder,
                    TabScrollViewer,
                    TabBarPanel,
                    RightSidePanel,
                    ScrollLeftBtn,
                    ScrollRightBtn
                );
                _layoutManager.LayoutUpdated += OnLayoutUpdated;
                // 标签条位置/宽度变化（滚动按钮出现、窗口缩放、标签增删）后重新对齐预览带
                TabScrollViewer.LayoutUpdated += OnTabScrollViewerLayoutUpdated;

                // ---- 标签管理器 ----
                // 多窗口会话：每个 MainPage 窗口持独立 Slot（0=主窗），互不覆盖；
                // InPrivate 不持久化；MetroPage ParticipatesInSession=false
                // （_sessionSlot 已在上面的激活态分支里赋值）
                _tabManager = new TabManager
                {
                    IsInPrivateWindow = _isInPrivate,
                    ParticipatesInSession = !_isInPrivate,
                    SessionSlot = _sessionSlot
                };
                _tabManager.Initialize(TabBarPanel, ContentContainer);
                sweptTabsPane.Initialize(_tabManager);
                if (_isInPrivate)
                {
                    InPrivateBadge.Visibility = Visibility.Visible;
                    toolbarControl.InPrivateMode = true;
                    hubPane.SuppressHistory = true;
                    Services.Diagnostics.Log("[InPrivate] InPrivate 窗口已启用（不写历史、不存会话）");
                }
                UpdateSweptTabsAvailability();
                _tabManager.TabOrderChanged += OnTabOrderChanged;
                _tabManager.TabCreated += OnTabManagerTabCreated;
                _tabManager.TabChanged += OnTabManagerTabChanged;
                _tabManager.TabCountChanged += OnTabManagerTabCountChanged;
                _tabManager.TabClosed += OnTabManagerTabClosedCleanup;
                _tabManager.TabUrlChanged += OnTabManagerTabUrlChanged;
                _tabManager.TabCanGoBackChanged += OnTabManagerCanGoBackChanged;
                _tabManager.TabCanGoForwardChanged += OnTabManagerCanGoForwardChanged;
                _tabManager.TabSuspendedChanged += OnTabManagerTabSuspendedChanged;
                _tabManager.NewWindowRequested += OnTabManagerNewWindowRequested;
                _tabManager.TabHoverStarted += OnTabHoverStarted;      // 标签悬停缩略图预览（旧版 Edge 交互）
                _tabManager.TabHoverEnded += OnTabHoverEnded;
                _tabManager.TabUrlChanged += OnPreviewCacheInvalidate;
                _tabManager.ContextMenuRequested += OnTabManagerContextMenuRequested;

                // ---- 拖拽管理器 ----
                _dragManager = new TabDragManager(_tabManager, TabBarPanel, DragCanvas, _layoutManager);
                _dragManager.SortRequested += OnDragSortRequested;
                _dragManager.DetachRequested += OnDragDetachRequested;
                _dragManager.DragStarted += () => { _isDragging = true; Services.Diagnostics.Log("[拖拽] DragStarted 事件"); };
                _dragManager.DragCompleted += () => { _isDragging = false; UpdateTabLayout(); Services.Diagnostics.Log("[拖拽] DragCompleted 事件"); };
                _dragManager.TabRightTapped += (border, viewItem) =>
                {
                    _contextMenuManager?.ShowTabRightClickMenu(border, viewItem);
                };

                // ---- 上下文菜单管理器 ----
                _contextMenuManager = new TabContextMenuManager(
                    _tabManager,
                    _defaultEngine,
                    () => _tabManager.CurrentTab?.Engine ?? _defaultEngine,
                    PrintCurrentPageAsync,
                    ViewSourceAsync,
                    (viewItem) => _ = _tabManager.TogglePinTabAsync(viewItem),
                    WebCaptureCurrentAsync,
                    ShareCurrentPageAsync,
                    SweepSingleTab
                );

                // ---- 下载协调器 ----
                _downloadCoordinator = new DownloadCoordinator(RootGrid);
                await _downloadCoordinator.InitializeAsync();

                // ---- 应用菜单管理器 ----
                _menuManager = new AppMenuManager(
                    _tabManager,
                    _defaultEngine,
                    () => _tabManager.CurrentTab?.Engine ?? _defaultEngine,
                    PrintCurrentPageAsync,
                    ViewSourceAsync,
                    WebCaptureCurrentAsync,
                    () => { SetTabPreviewStripOpen(false); HubSplitView.IsPaneOpen = true; hubPane.ShowHistory(); },
                    () => { SetTabPreviewStripOpen(false); SettingsSplitView.IsPaneOpen = !SettingsSplitView.IsPaneOpen; },
                    ClearBrowsingDataAsync,
                    BookmarkAllTabs,
                    ShowAboutDialog,
                    async () => { if (!await WindowManager.OpenNewWindowAsync(_defaultEngine, "about:blank")) NotificationService.ShowToast("无法打开新窗口", "创建窗口失败"); },
                    async () => { if (!await WindowManager.OpenInPrivateWindowAsync(_defaultEngine, "about:blank")) NotificationService.ShowToast("无法打开 InPrivate 窗口", "创建窗口失败"); },
                    ToggleInPrivateMode,
                    () => _isInPrivate,
                    async () => { if (!await WindowManager.OpenMetroWindowAsync(_defaultEngine, "about:blank")) NotificationService.ShowToast("无法打开 Metro IE 窗口", "创建窗口失败"); },
                    AdjustZoom,
                    ResetZoom,
                    () => (int)Math.Round(_zoomFactor * 100),
                    FindOnPage,
                    OpenDevTools,
                    ToolbarControl_EngineSwitched,
                    async () => { if (_tabManager.TryReopenClosedTab(out EngineType engine, out string url, out _)) await _tabManager.CreateTabAsync(engine, url); },
                    async () => await _tabManager.CreateTabAsync(_defaultEngine, "about:blank"),
                    () => _tabManager.ClearClosedTabs(),
                    () => _tabManager.TryReopenClosedTab(out _, out _, out _),
                    CopyCurrentUrl,
                    () => _tabManager.CurrentTab != null && _readerModeUrls.ContainsKey(_tabManager.CurrentTab),
                    ToggleReaderMode,
                    () => ReadAloudService.IsActive
                        ? (ReadAloudService.IsPaused ? "继续朗读" : "停止朗读")
                        : "大声朗读",
                    ToggleReadAloud,
                    () => { _ = WindowManager.OpenDemoWindowAsync(); },
                    () => _ = OpenLocalFilePickerAsync()
                );

                // ---- 为所有标签附加拖拽事件 ----
                foreach (var tab in _tabManager.Tabs)
                {
                    _dragManager.AttachEvents(tab);
                }
                _tabManager.TabCreated += viewItem => _dragManager.AttachEvents(viewItem);

                // ---- 窗口设置 ----
                if (_appWindow != null)
                {
                    // 副窗口（AppWindow，18362+）：默认扩展标题栏（系统拖拽区）；
                    // 用户可在设置→外观中开启「新窗口显示系统标题栏」，此时不扩展内容进标题栏
                    if (PlatformCompat.HasAppWindow)
                        AppWindowCompat.SetTitle(_appWindow, "EdgeRebuild");
                    string titleBarSetting = await SettingsManager.GetAsync("ShowSystemTitleBar") ?? "False";
                    bool showSystemTitleBar = (titleBarSetting == "True" || titleBarSetting == "true");
                    if (!showSystemTitleBar)
                    {
                        if (PlatformCompat.HasAppWindow)
                            AppWindowCompat.ApplyChrome(_appWindow, ThemeManager.IsDarkTheme);
                        NewTabButton.Visibility = Visibility.Collapsed;
                        // 垂直侧边栏按钮下移到系统拖拽区下方（32px），保持可用
                        VerticalButtonsHost.Margin = new Thickness(0, 32, 0, 0);
                    }
                    this.KeyDown += OnWindowKeyDown;
                    this.KeyUp += OnWindowKeyUp;
                }
                else
                {
                    // 主窗口 / 原生副窗口：17763 可用的标题栏方案
                    // （ExtendViewIntoTitleBar + Window.SetTitleBar + ApplicationViewTitleBar）
                    ApplyTitleBarDragArea();
                }

                SubscribeWindowSizeChanged();

                ThemeManager.ThemeChanged += OnThemeChanged;
                ApplyTheme();
                UpdateDownloadBarInsets();

                // ---- 加载设置 ----
                string? askSetting = await SettingsManager.GetAsync("AskBeforeDownload");
                _downloadCoordinator.UpdateAskSetting(askSetting == "True" || askSetting == "true");

                string? engineSetting = await SettingsManager.GetAsync("DefaultEngine");
                if (_pendingEngine == null)
                    _defaultEngine = (engineSetting == "WebView2") ? EngineType.WebView2 : EngineType.EdgeHtml;

                string? downloadPath = await SettingsManager.GetAsync("DownloadFolder");
                string? downloadToken = await SettingsManager.GetAsync("DownloadFolderToken");
                if (!string.IsNullOrEmpty(downloadPath))
                {
                    DownloadManager.SetCustomDownloadPath(downloadPath, downloadToken);
                }

                // 自定义路径可能刚变更：先刷新系统目录探测结果，再确保下载记录已加载。
                await DownloadManager.UpdateSystemDownloadFolderAccessAsync();
                await DownloadManager.EnsureLoadedAsync();

                DownloadManager.DownloadStarted += OnDownloadStarted;
                DownloadManager.DownloadProgressChanged += OnDownloadProgress;
                DownloadManager.DownloadStatusChanged += OnDownloadStatusChanged;
                DownloadManager.RetryDownloadRequested += OnRetryDownloadRequested;
                DownloadManager.Downloads.CollectionChanged += OnDownloadsCollectionChanged;
                EdgeHtmlTab.DownloadRequested += OnEdgeHtmlDownloadRequested;
                SettingsManager.SettingChanged += OnSettingChanged;

                // ---- 收藏夹栏(参考规范 §6.1:工具栏下方常驻行)----
                string favBarSetting = await SettingsManager.GetAsync("ShowFavoritesBar") ?? "False";
                ShowFavoritesBar(favBarSetting == "True" || favBarSetting == "true");
                _suppressFavoritesBarAnimation = false;
                FavoritesManager.Instance.Changed += OnFavoritesChanged;
                // 收藏栏内容已由 ApplyTheme() 中的 RefreshFavoritesBar() 建好，这里不再重复构建。

                // ---- 创建首页标签 / 恢复会话 ----
                var restoreSw = System.Diagnostics.Stopwatch.StartNew();
                string homeUrl = await SettingsManager.GetAsync("HomePage") ?? "about:blank";
                if (_tabManager.TabCount == 0)
                {
                    if (_restoreSlot >= 1)
                    {
                        // 启动恢复重建的副窗口：读取本槽位记录，不落主页兜底
                        var slotTabs = await SessionManager.LoadTabsAsync(_restoreSlot);
                        await RestoreSessionTabsAsync(slotTabs);
                        if (_tabManager.TabCount == 0)
                            await _tabManager.CreateTabAsync(_defaultEngine, homeUrl);   // 空槽兜底
                    }
                    else if (_pendingUrls != null && _pendingUrls.Count > 0)
                    {
                        foreach (var url in _pendingUrls)
                            await _tabManager.CreateTabAsync(_defaultEngine, url);
                        _pendingUrls = null;
                        _pendingUrl = null;
                    }
                    else if (!string.IsNullOrEmpty(_pendingUrl))
                    {
                        await _tabManager.CreateTabAsync(_defaultEngine, _pendingUrl);
                        _pendingUrl = null;
                    }
                    else
                    {
                        string restoreSetting = _isInPrivate ? "False"
                            : await SettingsManager.GetAsync("RestoreSession") ?? "True";
                        bool restoreSession = (restoreSetting == "True" || restoreSetting == "true");
                        var sessionTabs = _isInPrivate ? new List<SessionTabRecord>() : await SessionManager.LoadTabsAsync(0);

                        if (restoreSession && sessionTabs.Count > 0)
                            await RestoreSessionTabsAsync(sessionTabs);

                        if (_tabManager.TabCount == 0)
                            await _tabManager.CreateTabAsync(_defaultEngine, homeUrl);

                        // 主窗口标签恢复完毕 → 按持久化槽位重建上次的副主窗口
                        if (!_isInPrivate && restoreSession && !_isNewWindow)
                            _ = WindowManager.RestoreSecondaryWindowsAsync();
                    }
                }
                Services.Diagnostics.Log(
                    $"[启动计时] 会话标签恢复 slot={_sessionSlot} 标签数={_tabManager.TabCount} 耗时={restoreSw.ElapsedMilliseconds}ms");

                // ---- 恢复垂直标签栏状态 ----
                try
                {
                    string? vtSetting = await SettingsManager.GetAsync("VerticalTabs");
                    if (vtSetting == "True" || vtSetting == "true")
                    {
                        _isVerticalTabs = true;
                        ApplyVerticalTabs();
                        ApplyTheme(); // 刷新垂直模式背景（ApplyTheme 在设置恢复前已执行）
                    }
                }
                catch { }

                // ---- 快捷键 ----
                ShortcutManager.Enable();

                _shortcutNewTab = () =>
                {
                    if (!IsFocusedWindow()) return;
                    _ = CreateNewTabAndFocusAsync();
                };
                _shortcutCloseTab = () =>
                {
                    if (!IsFocusedWindow()) return;
                    if (_tabManager.CurrentTab != null)
                    {
                        var tabItem = _tabManager.Tabs.FirstOrDefault(v => v.Tab == _tabManager.CurrentTab);
                        if (tabItem != null)
                            _ = _tabManager.CloseTabAsync(tabItem);
                    }
                };
                _shortcutReopenTab = async () =>
                {
                    if (!IsFocusedWindow()) return;
                    if (_tabManager.TryReopenClosedTab(out EngineType engine, out string url, out _))
                        await _tabManager.CreateTabAsync(engine, url);
                };
                _shortcutFocusAddressBar = () =>
                {
                    if (!IsFocusedWindow()) return;
                    toolbarControl.FocusAddressBarAndClear();
                };
                _shortcutRefresh = () =>
                {
                    if (!IsFocusedWindow()) return;
                    _ = ReloadCurrentTabAsync();
                };
                _shortcutAddFavorite = () =>
                {
                    if (!IsFocusedWindow()) return;
                    ToolbarControl_AddFavoriteClicked();
                };
                _shortcutShowHistory = () =>
                {
                    if (!IsFocusedWindow()) return;
                    HubSplitView.IsPaneOpen = true;
                    hubPane.ShowHistory();
                };
                _shortcutShowDownloads = () =>
                {
                    if (!IsFocusedWindow()) return;
                    HubSplitView.IsPaneOpen = true;
                    hubPane.ShowDownloads();
                };
                _shortcutFind = () =>
                {
                    if (!IsFocusedWindow()) return;
                    FindOnPage();
                };
                _shortcutFindNext = () =>
                {
                    if (!IsFocusedWindow()) return;
                    if (FindBar.Visibility == Visibility.Visible)
                        _ = RunFindAsync(FindBox.Text, "next");
                    else
                        FindOnPage();
                };
                _shortcutFindPrevious = () =>
                {
                    if (!IsFocusedWindow()) return;
                    if (FindBar.Visibility == Visibility.Visible)
                        _ = RunFindAsync(FindBox.Text, "prev");
                    else
                        FindOnPage();
                };
                _shortcutCloseFind = () =>
                {
                    if (!IsFocusedWindow()) return;
                    if (TryCloseOverlay()) return;
                    if (FindBar.Visibility == Visibility.Visible)
                        CloseFindBar();
                };
                _shortcutPrint = () =>
                {
                    if (!IsFocusedWindow()) return;
                    _ = PrintCurrentPageAsync();
                };
                _shortcutHighlightMark = () =>
                {
                    if (!IsFocusedWindow()) return;
                    _ = MarkSelectionDefaultAsync();
                };
                _shortcutWebCapture = () =>
                {
                    if (!IsFocusedWindow()) return;
                    _ = WebCaptureCurrentAsync();
                };
                _shortcutQuickSwitch = () =>
                {
                    if (!IsFocusedWindow()) return;
                    OpenQuickSwitch();
                };
                _shortcutNextTab = () =>
                {
                    if (!IsFocusedWindow()) return;
                    SwitchToNextTab();
                    SetFocusToCurrentTabContent();
                };
                _shortcutPreviousTab = () =>
                {
                    if (!IsFocusedWindow()) return;
                    SwitchToPreviousTab();
                    SetFocusToCurrentTabContent();
                };
                _shortcutSwitchToTab = (index) =>
                {
                    if (!IsFocusedWindow()) return;
                    SwitchToTabByIndex(index);
                    SetFocusToCurrentTabContent();
                };

                ShortcutManager.OnNewTab += _shortcutNewTab;
                ShortcutManager.OnCloseTab += _shortcutCloseTab;
                ShortcutManager.OnReopenTab += _shortcutReopenTab;
                ShortcutManager.OnFocusAddressBar += _shortcutFocusAddressBar;
                ShortcutManager.OnRefresh += _shortcutRefresh;
                ShortcutManager.OnAddFavorite += _shortcutAddFavorite;
                ShortcutManager.OnShowHistory += _shortcutShowHistory;
                ShortcutManager.OnShowDownloads += _shortcutShowDownloads;
                ShortcutManager.OnFind += _shortcutFind;
                ShortcutManager.OnFindNext += _shortcutFindNext;
                ShortcutManager.OnFindPrevious += _shortcutFindPrevious;
                ShortcutManager.OnCloseFind += _shortcutCloseFind;
                ShortcutManager.OnPrint += _shortcutPrint;
                ShortcutManager.OnHighlightMark += _shortcutHighlightMark;
                ShortcutManager.OnWebCapture += _shortcutWebCapture;
                ShortcutManager.OnQuickSwitchTabs += _shortcutQuickSwitch;
                ShortcutManager.OnNextTab += _shortcutNextTab;
                ShortcutManager.OnPreviousTab += _shortcutPreviousTab;
                ShortcutManager.OnSwitchToTab += _shortcutSwitchToTab;

                // 页面内快捷键（焦点在网页内容内时，键击被引擎吞掉、CoreWindow 收不到，
                // 由页面注入脚本经消息通道回传）——与上方 _shortcutFind 系列逻辑一致。
                _shortcutPageKey = (key) =>
                {
                    if (!IsFocusedWindow()) return;
                    HandlePageKey(key);
                };
                _tabManager.PageKeyPressed += _shortcutPageKey;
                _tabManager.PageMarkActionRequested += OnPageMarkActionRequested;

                // ---- 大声朗读（TTS）：网页正文提取 + EPUB 章节经消息通道回传 ----
                ReadAloudService.Initialize(TtsPlayer);
                ReadAloudService.StateChanged += OnReadAloudStateChanged;
                _tabManager.TtsTextRequested += OnTtsTextRequested;
                _tabManager.NtpSearchRequested += OnNtpSearchRequested;

                // ---- EdgeHTML 页面内快捷键：marker 轮询（见 EdgeHtmlTab.PageKeyBridgeJs 注释）----
                // R2-2：仅当活动标签为 EdgeHTML 时运行（SyncPageKeyPolling 随标签切换启停）
                _pageKeyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                _pageKeyTimer.Tick += OnPageKeyTimerTick;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[OnLoaded] 异常: {ex}");
                if (_isNewWindow) Services.Diagnostics.Log($"[窗口] OnLoaded 异常: {ex}");
                var errorDialog = new ContentDialog
                {
                    Title = "界面初始化失败",
                    Content = ex.ToString(),
                    CloseButtonText = "确定"
                };
                PlatformCompat.SetDialogRoot(errorDialog, this);
                await errorDialog.ShowAsync();
            }
            UpdatePaneWidths();
            if (_isNewWindow) Services.Diagnostics.Log("[窗口] OnLoaded 完成");
        }

        /// <summary>
        /// 会话标签懒恢复：先只建标签条，页面在首次激活时才加载。
        /// 恢复期间不自动切换、不逐次写会话；完成后统一选中最后创建的标签并保存一次。
        /// </summary>
        private async Task RestoreSessionTabsAsync(IReadOnlyList<SessionTabRecord> records)
        {
            if (records == null || records.Count == 0) return;

            _isRestoringSession = true;
            _tabManager.SuppressCreationAnimation = true;
            _tabManager.SuppressAutoSwitch = true;
            _tabManager.SuppressSessionSave = true;
            TabViewItem? lastCreated = null;
            try
            {
                foreach (var rec in records)
                {
                    if (string.IsNullOrEmpty(rec.Url)) continue;
                    EngineType engine = (rec.Engine == "WebView2") ? EngineType.WebView2 : EngineType.EdgeHtml;
                    lastCreated = await _tabManager.CreateTabAsync(
                        engine, rec.Url, rec.IsPinned, deferNavigation: true, pendingTitle: rec.Title);
                    if (lastCreated != null)
                    {
                        var history = SessionManager.GetHistory(rec);
                        lastCreated.Tab.RestoreHistory(history.Urls, history.Index);
                    }
                }
            }
            finally
            {
                _isRestoringSession = false;
                _tabManager.SuppressCreationAnimation = false;
                _tabManager.SuppressAutoSwitch = false;
                _tabManager.SuppressSessionSave = false;
            }

            if (lastCreated != null)
            {
                await _tabManager.SwitchToTabAsync(lastCreated);
                UpdateTabLayout();
                _tabManager.ScheduleSessionSave();
            }
        }

        private async Task OpenInPrivateWindowFromPageKeyAsync()
        {
            if (!await WindowManager.OpenInPrivateWindowAsync(_defaultEngine, "about:blank"))
                NotificationService.ShowToast("无法打开 InPrivate 窗口", "窗口创建失败");
        }

        // ---- 页面内快捷键的统一处理（CoreWindow 钩子、WebView2 消息、EdgeHTML marker 轮询共用） ----
        private void HandlePageKey(PageShortcutKey key, string source = "page")
        {
            switch (key)
            {
                case PageShortcutKey.Find:
                    FindOnPage();
                    break;
                case PageShortcutKey.FindNext:
                    if (FindBar.Visibility == Visibility.Visible)
                        _ = RunFindAsync(FindBox.Text, "next");
                    else
                        FindOnPage();
                    break;
                case PageShortcutKey.FindPrevious:
                    if (FindBar.Visibility == Visibility.Visible)
                        _ = RunFindAsync(FindBox.Text, "prev");
                    else
                        FindOnPage();
                    break;
                case PageShortcutKey.CloseFind:
                    if (TryCloseOverlay()) break;
                    if (FindBar.Visibility == Visibility.Visible)
                        CloseFindBar();
                    break;
                case PageShortcutKey.HighlightMark:
                    _ = MarkSelectionDefaultAsync();
                    break;
                case PageShortcutKey.WebCapture:
                    _ = WebCaptureCurrentAsync();
                    break;
                case PageShortcutKey.NewTab:
                    _ = CreateNewTabAndFocusAsync();
                    break;
                case PageShortcutKey.CloseTab:
                    {
                        var viewItem = _tabManager.Tabs.FirstOrDefault(v => v.Tab == _tabManager.CurrentTab);
                        if (viewItem != null) _ = _tabManager.CloseTabAsync(viewItem);
                        break;
                    }
                case PageShortcutKey.FocusUrl:
                    toolbarControl.FocusAddressBarAndClear();
                    break;
                case PageShortcutKey.QuickSwitch:
                    OpenQuickSwitch();
                    break;
                case PageShortcutKey.ReaderMode:
                    ToggleReaderMode();
                    break;
                case PageShortcutKey.RestoreClosedTab:
                    if (_tabManager.TryReopenClosedTab(out EngineType reopenEngine, out string reopenUrl, out _))
                        _ = _tabManager.CreateTabAsync(reopenEngine, reopenUrl);
                    break;
                case PageShortcutKey.NewInPrivateWindow:
                    _ = OpenInPrivateWindowFromPageKeyAsync();
                    break;
                // 主窗口无全屏模式，忽略 ToggleFullscreen
                case PageShortcutKey.SwipeBack:
                    {
                        if (!IsSwipeNavigationEnabled()) break;
                        _hostSwipeDetector.Reset();   // 页面桥已导航，清掉并行的宿主累计
                        var backTab = _tabManager?.CurrentTab;
                        if (backTab == null || !backTab.CanGoBack)
                        {
                            Services.Diagnostics.Log($"[Gesture] 滑动后退跳过 source={source} canGoBack=false");
                            break;
                        }
                        if (!SwipeGestureGate.TryAccept(1000))
                        {
                            Services.Diagnostics.Log($"[Gesture] 滑动后退去重忽略 source={source}");
                            break;
                        }
                        Services.Diagnostics.Log($"[Gesture] 滑动后退 source={source}");
                        _ = backTab.GoBackAsync();
                        break;
                    }
                case PageShortcutKey.SwipeForward:
                    {
                        if (!IsSwipeNavigationEnabled()) break;
                        _hostSwipeDetector.Reset();   // 页面桥已导航，清掉并行的宿主累计
                        var forwardTab = _tabManager?.CurrentTab;
                        if (forwardTab == null || !forwardTab.CanGoForward)
                        {
                            Services.Diagnostics.Log($"[Gesture] 滑动前进跳过 source={source} canGoForward=false");
                            break;
                        }
                        if (!SwipeGestureGate.TryAccept(1000))
                        {
                            Services.Diagnostics.Log($"[Gesture] 滑动前进去重忽略 source={source}");
                            break;
                        }
                        Services.Diagnostics.Log($"[Gesture] 滑动前进 source={source}");
                        _ = forwardTab.GoForwardAsync();
                        break;
                    }
            }
        }

        /// <summary>
        /// 宿主级触摸板回退：WebView 内容区通常不向 XAML 冒泡指针事件，
        /// 但部分环境（窗口边缘、XAML 覆盖层、WebView2 组合输入）仍能收到横向轮。
        /// 与页面桥共用 SwipeGestureGate，避免同一手势后退两次。
        /// </summary>
        private void OnRootPointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            if (!_windowActive || !IsSwipeNavigationEnabled()) return;
            var tab = _tabManager?.CurrentTab;
            var view = tab?.ViewElement;
            if (tab == null || view == null || view.ActualWidth <= 0 || view.ActualHeight <= 0) return;

            if (!ReferenceEquals(_hostSwipeTab, tab))
            {
                _hostSwipeTab = tab;
                _hostSwipeDetector.Reset();
                _hostSwipeDiagLogged = false;
                _hostSwipeDeferLogged = false;
            }

            var point = e.GetCurrentPoint(RootGrid);
            var props = point.Properties;
            if (!props.IsHorizontalMouseWheel) return;
            if (!IsPointOverView(point.Position, view, RootGrid)) return;

            if (!_hostSwipeDiagLogged)
            {
                _hostSwipeDiagLogged = true;
                Services.Diagnostics.Log($"[Gesture] 宿主横向轮 delta={props.MouseWheelDelta} engine={tab.Engine}");
            }

            var key = _hostSwipeDetector.Add(props.MouseWheelDelta, NowMs());
            if (key == null) return;
            e.Handled = true;

            // 兜底路径先问页面：指针下有横向滚动内容 / 阅读器 / HTML 全屏时放行，
            // 不把网页自身的左右滚动劫持成前进后退。
            if (_hostSwipeProbeBusy)
            {
                _hostSwipeDetector.Reset();
                return;
            }
            var pagePoint = e.GetCurrentPoint(view).Position;
            _ = HandleHostSwipeAsync(tab, key.Value, pagePoint);
        }

        private async Task HandleHostSwipeAsync(IBrowserTab tab, PageShortcutKey key, Point point)
        {
            _hostSwipeProbeBusy = true;
            try
            {
                // 只有网页已朝手势方向滚到边缘时才允许翻页；还能滚动就放行。
                int dir = key == PageShortcutKey.SwipeBack ? -1 : 1;
                string probe = PageGestureBridge.BuildHorizontalScrollProbeScript(point.X, point.Y, dir);
                string result = await tab.ExecuteScriptAsync(probe);
                string verdict = (result ?? "").Trim().Trim('"');
                if (verdict != "0")
                {
                    // 探测失败、页面桥已接管或网页还能横向滚动：宁可放弃兜底，也不误导航。
                    if (!_hostSwipeDeferLogged)
                    {
                        _hostSwipeDeferLogged = true;
                        Services.Diagnostics.Log($"[Gesture] 宿主兜底放行 verdict={verdict} engine={tab.Engine}");
                    }
                    _hostSwipeDetector.Reset();
                    return;
                }
                if (!ReferenceEquals(_tabManager?.CurrentTab, tab)) return;
                HandlePageKey(key, "host");
            }
            catch
            {
                _hostSwipeDetector.Reset();
            }
            finally
            {
                _hostSwipeProbeBusy = false;
            }
        }

        private static long NowMs() => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

        /// <summary>页面内左右滑动总开关；触摸与触摸板、主窗口与 Metro 共用。</summary>
        private static bool IsSwipeNavigationEnabled()
            => PageGestureBridge.IsEnabledSetting(SettingsManager.GetCached("SwipeNavigationEnabled"));

        private static bool IsPointOverView(Point pt, FrameworkElement view, FrameworkElement root)
        {
            try
            {
                Rect bounds = view.TransformToVisual(root).TransformBounds(
                    new Rect(0, 0, view.ActualWidth, view.ActualHeight));
                return bounds.Contains(pt);
            }
            catch
            {
                return false;
            }
        }

        // R2-2：轮询启停治理——仅活动标签为 EdgeHTML 时运行，切换标签/清空时停表
        private void SyncPageKeyPolling()
        {
            if (_pageKeyTimer == null) return;
            bool need = _tabManager?.CurrentTab is EdgeHtmlTab;
            if (need && !_pageKeyTimer.IsEnabled) _pageKeyTimer.Start();
            else if (!need && _pageKeyTimer.IsEnabled) _pageKeyTimer.Stop();
        }

        // EdgeHTML 引擎无可靠的按键回传通道（ScriptNotify 需白名单、WebView 无输入事件、
        private async void OnPageKeyTimerTick(object? sender, object e)
        {
            if (!IsFocusedWindow()) return;
            if (_pageKeyPolling) return;
            if (!(_tabManager?.CurrentTab is EdgeHtmlTab edgeTab)) return;
            _pageKeyPolling = true;
            try
            {
                // EPUB 朗读（EdgeHTML 无 postMessage 通道，走 marker 轮询）
                string tts = await edgeTab.PollTtsAsync();
                if (tts.StartsWith("tts:", StringComparison.Ordinal))
                {
                    OnTtsTextRequested(tts.Substring("tts:".Length));
                    return;
                }
                // NTP 搜索词（EdgeHTML 无 postMessage 通道，走 marker 轮询，与 WebView2 统一）
                string ntp = await edgeTab.PollNtpSearchAsync();
                if (!string.IsNullOrEmpty(ntp))
                {
                    OnNtpSearchRequested(ntp);
                    return;
                }
                // 页面右键（EdgeHTML 无控件级右键事件，走 marker 轮询，菜单与 WebView2 一致）
                string ctx = await edgeTab.PollContextMenuAsync();
                if (!string.IsNullOrEmpty(ctx) && ctx != "{}")
                {
                    ShowEdgeHtmlContextMenu(edgeTab, ctx);
                    return;
                }
                string key = await edgeTab.PollPageKeyAsync();
                if (string.IsNullOrEmpty(key)) return;
                var parsedKey = PageKeyMarkers.Parse(key);
                if (parsedKey != null)
                {
                    HandlePageKey(parsedKey.Value);
                    return;
                }
                if (key.StartsWith("mark:remove:", StringComparison.Ordinal)
                    && int.TryParse(key.Substring("mark:remove:".Length), out int markId))
                    _ = HandleMarkRemovedAsync(markId);
            }
            catch { }
            finally { _pageKeyPolling = false; }
        }

        /// <summary>
        /// 把页面右键 marker（"kind|x|y|encodeURIComponent(值)"）转成菜单参数并弹出，
        /// 与 WebView2 的右键菜单共用 TabContextMenuManager.ShowWebContextMenu。
        /// </summary>
        private void ShowEdgeHtmlContextMenu(EdgeHtmlTab edgeTab, string raw)
        {
            try
            {
                var parts = raw.Split('|');
                if (parts.Length < 4) return;
                string kind = parts[0];
                double x = 0, y = 0;
                double.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out x);
                double.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out y);
                string val = Uri.UnescapeDataString(parts[3]);

                var args = new TabContextMenuEventArgs
                {
                    CanGoBack = edgeTab.CanGoBack,
                    CanGoForward = edgeTab.CanGoForward,
                    Location = new Point(x, y),
                    MenuType = kind switch
                    {
                        "link" => ContextMenuType.Link,
                        "image" => ContextMenuType.Image,
                        "selection" => ContextMenuType.Selection,
                        _ => ContextMenuType.Page
                    }
                };
                if (args.MenuType == ContextMenuType.Link)
                    args.LinkUrl = val;
                else if (args.MenuType == ContextMenuType.Image)
                    args.ImageUrl = val;
                else if (args.MenuType == ContextMenuType.Selection)
                {
                    args.SelectionText = val;
                    args.HasSelection = !string.IsNullOrEmpty(val);
                }

                // 新 marker 追加 editable|hasSelection；旧页面脚本没有这两段时按默认值处理。
                if (parts.Length >= 6)
                {
                    args.IsEditable = parts[4] == "1";
                    if (parts[5] == "1") args.HasSelection = true;
                }
                _contextMenuManager?.ShowWebContextMenu(args);
            }
            catch { }
        }

        // ---- 网页文本标记（高亮） ----
        private static async Task RestoreMarksDelayedAsync(IBrowserTab tab)
        {
            await Task.Delay(800);   // 等待页面加载完成
            await PageMarkManager.RestoreAsync(tab);
        }

        private async Task MarkSelectionDefaultAsync()
        {
            var tab = _tabManager?.CurrentTab;
            if (tab == null) return;
            var mark = await PageMarkManager.MarkSelectionAsync(tab, PageMarkManager.DefaultColor);
            if (mark == null)
                NotificationService.ShowToast("标记高亮", "请先选中网页中的文字");
            else
                NotificationService.ShowToast("已标记", "点击高亮文字可移除");
        }

        private async void OnPageMarkActionRequested(string payload)
        {
            if (payload?.StartsWith("remove:", StringComparison.Ordinal) == true
                && int.TryParse(payload.Substring("remove:".Length), out int id))
                await HandleMarkRemovedAsync(id);
        }

        private async Task HandleMarkRemovedAsync(int id)
        {
            await PageMarkManager.RemoveMarkAsync(id);
            NotificationService.ShowToast("已移除标记", "");
        }

        // ---- 大声朗读 ----
        private void OnTtsTextRequested(string text)
        {
            if (!IsFocusedWindow()) return;
            var tab = _tabManager?.CurrentTab;
            if (string.IsNullOrWhiteSpace(text)) return;
            ReadAloudService.Start(text, tab?.Title ?? "电子书");
        }

        // ---- 朗读控制浮层 ----
        // 真多视图：事件在播放器（主视图）线程上触发，副视图 UI 更新须封送回本视图线程
        private void OnReadAloudStateChanged()
        {
            var dispatcher = this.Dispatcher;
            var ignored = dispatcher.RunAsync(CoreDispatcherPriority.Normal, ApplyReadAloudUi);
        }

        private void ApplyReadAloudUi()
        {
            if (ReadAloudBar == null) return;
            if (ReadAloudService.IsActive)
            {
                ReadAloudBar.Visibility = Visibility.Visible;
                ReadAloudLabel.Text = "朗读：" + (ReadAloudService.CurrentLabel ?? "网页");
                ReadAloudPauseBtn.Content = ReadAloudService.IsPaused ? "\uE768" : "\uE769";
                ToolTipService.SetToolTip(ReadAloudPauseBtn,
                    ReadAloudService.IsPaused ? "继续" : "暂停");
            }
            else
            {
                ReadAloudBar.Visibility = Visibility.Collapsed;
            }
        }

        private void ReadAloudPauseBtn_Click(object sender, RoutedEventArgs e)
            => ReadAloudService.TogglePause();

        private void ReadAloudStopBtn_Click(object sender, RoutedEventArgs e)
            => ReadAloudService.Stop();

        private void ReadAloudCloseBtn_Click(object sender, RoutedEventArgs e)
        {
            // 仅隐藏控制面板，朗读继续
            ReadAloudBar.Visibility = Visibility.Collapsed;
        }

        // ---- 新标签页搜索（NTP 页面提交搜索词，走当前默认引擎） ----
        private async void OnNtpSearchRequested(string query)
        {
            if (!IsFocusedWindow()) return;
            var tab = _tabManager?.CurrentTab;
            if (tab == null || string.IsNullOrWhiteSpace(query)) return;
            string engine = "Google";
            try { engine = await SettingsManager.GetAsync("SearchEngine") ?? "Google"; } catch { }
            string url = engine switch
            {
                "Bing" => $"https://www.bing.com/search?q={Uri.EscapeDataString(query)}",
                "DuckDuckGo" => $"https://duckduckgo.com/?q={Uri.EscapeDataString(query)}",
                _ => $"https://www.google.com/search?q={Uri.EscapeDataString(query)}"
            };
            await tab.NavigateAsync(url);
        }

        /// <summary>
        /// 朗读开关：未朗读时提取正文开始朗读；朗读中再点→停止；暂停中点→继续。
        /// </summary>
        private async void ToggleReadAloud()
        {
            if (!IsFocusedWindow()) return;
            var tab = _tabManager.CurrentTab;
            if (tab == null) return;

            if (ReadAloudService.IsActive)
            {
                if (ReadAloudService.IsPaused) ReadAloudService.TogglePause();
                else ReadAloudService.Stop();
                return;
            }

            string title = tab.Title ?? "网页";
            string? text = null;
            try
            {
                if (_readerModeUrls.ContainsKey(tab))
                {
                    // 阅读模式中：直接读阅读视图正文
                    text = await tab.ExecuteScriptAsync(
                        "(function(){var c=document.querySelector('.reader-content');return c?c.innerText:'';})()");
                }
                else
                {
                    var article = await ReaderService.ExtractTextForTtsAsync(tab);
                    if (article != null)
                    {
                        text = article.Text;
                        if (!string.IsNullOrWhiteSpace(article.Title)) title = article.Title;
                    }
                }
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[朗读] 提取异常: {ex}");
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                NotificationService.ShowToast("无法朗读", "未提取到可朗读的正文内容");
                return;
            }
            ReadAloudService.Start(text, title);
        }

        // ---- 网页捕获（截图 + 画笔批注） ----
        private async Task WebCaptureCurrentAsync()
        {
            var tab = _tabManager?.CurrentTab;
            if (tab == null) return;
            byte[]? png = await WebCaptureService.CapturePagePngAsync(tab);
            if (png == null || png.Length == 0)
            {
                NotificationService.ShowToast("网页捕获", "截图失败");
                return;
            }
            var bmp = new BitmapImage();
            using (var ms = new MemoryStream(png))
            {
                await bmp.SetSourceAsync(ms.AsRandomAccessStream());
            }
            ShowCaptureOverlay(bmp);
        }

        private void ShowCaptureOverlay(BitmapImage bmp)
        {
            CaptureInkToolbar.TargetInkCanvas = CaptureInk;
            CaptureBorder.Background = ThemeManager.GetToolbarBackground();
            CaptureTitle.Foreground = ThemeManager.GetForegroundBrush();
            _cropMode = false;
            ClearCrop();
            CaptureCropBtn.Content = "裁剪";
            CaptureInk.InkPresenter.IsInputEnabled = true;
            double dispW = 900, dispH = 560;
            if (bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
            {
                double scale = Math.Min(dispW / bmp.PixelWidth, dispH / bmp.PixelHeight);
                if (scale > 1) scale = 1;   // 小图不放大
                dispW = bmp.PixelWidth * scale;
                dispH = bmp.PixelHeight * scale;
            }
            CaptureImage.Source = bmp;
            CaptureImageGrid.Width = dispW;
            CaptureImageGrid.Height = dispH;
            CaptureInk.InkPresenter.StrokeContainer.Clear();
            CaptureInk.InkPresenter.InputDeviceTypes =
                CoreInputDeviceTypes.Mouse | CoreInputDeviceTypes.Pen | CoreInputDeviceTypes.Touch;
            CaptureOverlay.Visibility = Visibility.Visible;
        }

        private void CloseCapture() => CaptureOverlay.Visibility = Visibility.Collapsed;

        private void CaptureOverlay_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (ReferenceEquals(e.OriginalSource, CaptureOverlay)) CloseCapture();
        }

        // ---- 区域裁剪：裁剪模式下拖动框选，保存/复制仅输出框内合成图 ----
        private bool _cropMode = false;
        private bool _hasCrop = false;
        private Windows.Foundation.Point _cropStart;
        private Windows.Foundation.Rect _cropRect;

        private void CaptureCropBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_cropMode) return;
            // 进入裁剪模式（有旧框先清除重画）
            _cropMode = true;
            ClearCrop();
            CaptureInk.InkPresenter.IsInputEnabled = false;
            CaptureCropBtn.Content = "裁剪中…";
            CaptureTitle.Text = "拖动框选要保留的区域，松开鼠标即确认";
        }

        private void ClearCrop()
        {
            _hasCrop = false;
            CaptureCropRect.Visibility = Visibility.Collapsed;
            CaptureCropSize.Visibility = Visibility.Collapsed;
        }

        private void CaptureImageGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!_cropMode) return;
            _cropStart = e.GetCurrentPoint(CaptureImageGrid).Position;
            _hasCrop = false;
            CaptureCropRect.Visibility = Visibility.Visible;
            CaptureCropSize.Visibility = Visibility.Visible;
            CaptureCropRect.Width = 0;
            CaptureCropRect.Height = 0;
            Canvas.SetLeft(CaptureCropRect, _cropStart.X);
            Canvas.SetTop(CaptureCropRect, _cropStart.Y);
            Canvas.SetLeft(CaptureCropSize, _cropStart.X + 4);
            Canvas.SetTop(CaptureCropSize, _cropStart.Y + 4);
            CaptureImageGrid.CapturePointer(e.Pointer);
        }

        private void CaptureImageGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_cropMode || CaptureCropRect.Visibility != Visibility.Visible) return;
            var pos = e.GetCurrentPoint(CaptureImageGrid).Position;
            double x = Math.Min(_cropStart.X, pos.X);
            double y = Math.Min(_cropStart.Y, pos.Y);
            double w = Math.Abs(pos.X - _cropStart.X);
            double h = Math.Abs(pos.Y - _cropStart.Y);
            Canvas.SetLeft(CaptureCropRect, x);
            Canvas.SetTop(CaptureCropRect, y);
            CaptureCropRect.Width = w;
            CaptureCropRect.Height = h;
            Canvas.SetLeft(CaptureCropSize, x + 4);
            Canvas.SetTop(CaptureCropSize, y + 4);
            CaptureCropSize.Text = Math.Round(w) + "×" + Math.Round(h);
        }

        private void CaptureImageGrid_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_cropMode || CaptureCropRect.Visibility != Visibility.Visible) return;
            var pos = e.GetCurrentPoint(CaptureImageGrid).Position;
            double x = Math.Min(_cropStart.X, pos.X);
            double y = Math.Min(_cropStart.Y, pos.Y);
            double w = Math.Abs(pos.X - _cropStart.X);
            double h = Math.Abs(pos.Y - _cropStart.Y);
            CaptureImageGrid.ReleasePointerCapture(e.Pointer);
            if (w <= 8 || h <= 8)
            {
                ClearCrop();
                ExitCropMode(false);
                return;
            }
            // 松开鼠标即确认选区
            _cropRect = new Windows.Foundation.Rect(x, y, w, h);
            _hasCrop = true;
            ExitCropMode(true);
        }

        private void ExitCropMode(bool hasCrop)
        {
            _cropMode = false;
            CaptureInk.InkPresenter.IsInputEnabled = true;
            CaptureCropBtn.Content = hasCrop ? "重新裁剪" : "裁剪";
            CaptureTitle.Text = hasCrop
                ? "已框选区域（" + Math.Round(_cropRect.Width) + "×" + Math.Round(_cropRect.Height)
                    + "），保存/复制将输出所选区域"
                : "网页捕获 - 在图上批注，然后保存或复制";
        }

        private async Task<byte[]> RenderCaptureCompositeAsync()
        {
            // 渲染前隐藏裁剪选框/尺寸文字，避免被“烤”进导出图（还原 UI 状态见下方）
            var cropLayerVisibility = CaptureCropLayer.Visibility;
            CaptureCropLayer.Visibility = Visibility.Collapsed;
            CaptureImageGrid.UpdateLayout();

            var rtb = new RenderTargetBitmap();
            await rtb.RenderAsync(CaptureImageGrid);

            CaptureCropLayer.Visibility = cropLayerVisibility;   // 还原裁剪框显示状态

            var pixels = await rtb.GetPixelsAsync();
            var ras = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ras);
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                (uint)rtb.PixelWidth,
                (uint)rtb.PixelHeight,
                96, 96,
                pixels.ToArray());
            await encoder.FlushAsync();

            if (!_hasCrop || CaptureImageGrid.ActualWidth <= 0 || CaptureImageGrid.ActualHeight <= 0)
            {
                using (var full = new MemoryStream())
                {
                    await ras.AsStreamForRead().CopyToAsync(full);
                    return full.ToArray();
                }
            }

            // 裁剪：显示坐标 → 渲染像素
            double kx = rtb.PixelWidth / CaptureImageGrid.ActualWidth;
            double ky = rtb.PixelHeight / CaptureImageGrid.ActualHeight;
            uint cropX = (uint)Math.Max(0, _cropRect.X * kx);
            uint cropY = (uint)Math.Max(0, _cropRect.Y * ky);
            uint cropW = (uint)Math.Max(1, Math.Min(rtb.PixelWidth - cropX, _cropRect.Width * kx));
            uint cropH = (uint)Math.Max(1, Math.Min(rtb.PixelHeight - cropY, _cropRect.Height * ky));
            var decoder = await BitmapDecoder.CreateAsync(ras);
            var transform = new BitmapTransform
            {
                Bounds = new BitmapBounds { X = cropX, Y = cropY, Width = cropW, Height = cropH }
            };
            var cropped = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);
            var outRas = new InMemoryRandomAccessStream();
            var enc2 = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outRas);
            enc2.SetSoftwareBitmap(cropped);
            await enc2.FlushAsync();
            using (var ms = new MemoryStream())
            {
                await outRas.AsStreamForRead().CopyToAsync(ms);
                return ms.ToArray();
            }
        }

        private async void CaptureSaveBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                byte[] bytes = await RenderCaptureCompositeAsync();
                var picker = new FileSavePicker
                {
                    SuggestedStartLocation = PickerLocationId.Downloads,
                    SuggestedFileName = $"网页捕获{(_hasCrop ? "-裁剪" : "")} {DateTime.Now:yyyyMMdd-HHmmss}"
                };
                picker.FileTypeChoices.Add("PNG 图片", new List<string> { ".png" });
                var file = await picker.PickSaveFileAsync();
                if (file == null) return;   // 用户取消：保留批注继续编辑
                await FileIO.WriteBytesAsync(file, bytes);
                NotificationService.ShowToast("已保存", $"已保存到：{file.Path}");
            }
            catch (Exception ex)
            {
                NotificationService.ShowToast("保存失败", ex.Message);
            }
            CloseCapture();
        }

        private async void CaptureCopyBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                byte[] bytes = await RenderCaptureCompositeAsync();
                var ras = new InMemoryRandomAccessStream();
                await ras.WriteAsync(bytes.AsBuffer());
                ras.Seek(0);
                var dp = new DataPackage();
                dp.SetBitmap(RandomAccessStreamReference.CreateFromStream(ras));
                Clipboard.SetContent(dp);
                NotificationService.ShowToast("已复制", "图片已复制到剪贴板");
            }
            catch (Exception ex)
            {
                NotificationService.ShowToast("复制失败", ex.Message);
            }
            CloseCapture();
        }

        private void CaptureCloseBtn_Click(object sender, RoutedEventArgs e) => CloseCapture();

        // ---- TabManager 事件处理 ----
        private void OnTabOrderChanged()
        {
            SyncTabPanelOrder();
            SyncPreviewStripOrder();
        }

        // ---- 核心修复：新建标签后自动激活并焦点到地址栏 ----
        private async void OnTabManagerTabCreated(TabViewItem viewItem)
        {
            // 预览带展开时增量加入新卡片，保持与标签顺序一致
            if (_isPreviewStripOpen && !_previewStripCards.ContainsKey(viewItem))
            {
                AddTabPreviewCard(viewItem);
                SyncPreviewStripOrder();
            }
            // 垂直标签模式：新建标签被 TabManager 加到水平面板，需迁移到垂直面板
            if (_isVerticalTabs && viewItem.Container != null)
            {
                var border = viewItem.Container;
                if (border.Parent == TabBarPanel)
                {
                    TabBarPanel.Children.Remove(border);
                    ApplyVerticalTabStyle(border);
                    VerticalTabPanel.Children.Add(border);
                }
            }
            // 会话懒恢复：只建标签条，不切换、不抢焦点；恢复完统一选中最后一个标签
            if (_isRestoringSession) return;
            // 切换到新标签
            await _tabManager.SwitchToTabAsync(viewItem);
            UpdateTabLayout();
            toolbarControl.FocusAddressBarAndClear();
        }

        private void OnTabManagerTabChanged(TabViewItem viewItem)
        {
            // 快速切换面板打开期间若因快捷键切换了标签（如 Ctrl+Tab），关闭面板避免列表过期
            if (_isQuickSwitchOpen) CloseQuickSwitch(focusContent: false);
            var tab = viewItem.Tab;
            // 懒恢复标签在首次导航前还没有真实 URL，先用会话兜底地址更新地址栏
            string currentUrl = !string.IsNullOrEmpty(tab.CurrentUrl)
                ? tab.CurrentUrl
                : (viewItem.FallbackUrl ?? "");
            SyncPageKeyPolling();   // R2-2：活动引擎变化 → 轮询启停
            toolbarControl.SetEngine(tab.Engine);
            toolbarControl.UpdateNavState(tab.CanGoBack, tab.CanGoForward, currentUrl);
            UpdateStarButton();

            if (FindBar.Visibility == Visibility.Visible)
                CloseFindBar();

            bool isSecure = currentUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            string host = GetHostName(GetSiteUrl(currentUrl));
            toolbarControl.UpdateSiteInfo(isSecure, host, ToolbarControl.IsNtpUrl(currentUrl));

            // 副窗口（AppWindow）用 AppWindow.Title 同步标题；主窗口标题随系统
            if (_appWindow != null && PlatformCompat.HasAppWindow)
            {
                AppWindowCompat.SetTitle(_appWindow, tab.Title ?? viewItem.FallbackTitle ?? "新标签页");
            }

            if (_isPreviewStripOpen)
            {
                UpdatePreviewStripSelection();
                if (_previewStripCards.TryGetValue(viewItem, out var previewCard))
                    _ = CaptureStripCardAsync(previewCard);
            }

            SetFocusToCurrentTabContent();
        }

        private static string GetHostName(string url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "";
        }

        private void OnTabManagerTabCountChanged(int count)
        {
            UpdateTabLayout();
            SyncPageKeyPolling();   // R2-2：最后一个标签关闭 → 停轮询
            if (count == 0 && !_isEngineSwitching)
                _ = _tabManager.CreateTabAsync(_defaultEngine, "about:blank");
        }

        private void OnTabManagerTabUrlChanged(IBrowserTab tab, string url)
        {
            // 导航完成后恢复该页面的文本标记（后台标签页也恢复）
            _ = RestoreMarksDelayedAsync(tab);

            if (_tabManager.CurrentTab == tab)
            {
                if (FindBar.Visibility == Visibility.Visible)
                    CloseFindBar();

                string safeUrl = url ?? "";
                toolbarControl.UpdateNavState(tab.CanGoBack, tab.CanGoForward, safeUrl);
                UpdateStarButton();

                // 阅读器场景下站点信息显示来源网站（src 参数），非阅读器场景用当前地址
                bool isSecure = safeUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                string host = GetHostName(GetSiteUrl(safeUrl));
                toolbarControl.UpdateSiteInfo(isSecure, host, ToolbarControl.IsNtpUrl(safeUrl));
            }
        }

        /// <summary>
        /// 本地阅读器 URL 返回其 src 参数（来源网址），否则原样返回。
        /// </summary>
        private static string GetSiteUrl(string url)
        {
            string? src = ExtractQueryParam(url, "src");
            return !string.IsNullOrEmpty(src) ? src : url;
        }

        private static string? ExtractQueryParam(string url, string name)
        {
            // 用 TryCreate 而非 new Uri：新建副窗时本方法会在导航完成前收到空/畸形
            // CurrentUrl，抛出的 UriFormatException 即便被吞也会触发调试器首轮中断
            if (string.IsNullOrEmpty(url) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var parsed))
                return null;
            var query = parsed.Query;
            if (string.IsNullOrEmpty(query)) return null;
            foreach (var part in query.TrimStart('?').Split('&'))
            {
                var kv = part.Split('=');
                if (kv.Length == 2 && kv[0] == name)
                    return Uri.UnescapeDataString(kv[1]);
            }
            return null;
        }

        private void OnTabManagerCanGoBackChanged(IBrowserTab tab, bool canGoBack)
        {
            if (_tabManager.CurrentTab == tab)
                toolbarControl.UpdateNavState(canGoBack, tab.CanGoForward, tab.CurrentUrl);
        }

        private void OnTabManagerCanGoForwardChanged(IBrowserTab tab, bool canGoForward)
        {
            if (_tabManager.CurrentTab == tab)
                toolbarControl.UpdateNavState(tab.CanGoBack, canGoForward, tab.CurrentUrl);
        }

        private void OnTabManagerTabSuspendedChanged(IBrowserTab tab, bool suspended)
        {
            _tabManager.UpdateSuspendedState(tab, suspended);
        }

        private void OnTabManagerTabClosedCleanup(TabViewItem viewItem)
        {
            _readerModeUrls.Remove(viewItem.Tab);
            _previewCache.Remove(viewItem.Tab);
            _previewStripRefreshQueue.Remove(viewItem);

            if (_previewStripCards.TryGetValue(viewItem, out var card))
            {
                TabPreviewPanel.Children.Remove(card.Root);
                _previewStripCards.Remove(viewItem);
                UpdatePreviewStripSelection();
            }
        }

        private void OnTabManagerNewWindowRequested(string url)
        {
            _ = _tabManager.CreateTabAsync(_defaultEngine, url);
        }

        private void OnTabManagerContextMenuRequested(TabContextMenuEventArgs args)
        {
            _contextMenuManager.ShowWebContextMenu(args);
        }

        // ---- 拖拽管理器事件 ----
        private void OnDragSortRequested(int fromIndex, int toIndex)
        {
            if (fromIndex >= 0 && toIndex >= 0)
            {
                _tabManager.ReorderTab(fromIndex, toIndex);
            }
            else
            {
                SyncTabPanelOrder();
            }
        }

        private async void OnDragDetachRequested(TabViewItem item)
        {
            // 保留原标签的 URL（空白标签直接传 about:blank，与应用新建标签约定一致，不替换为搜索引擎）
            string url = !string.IsNullOrEmpty(item.Tab.CurrentUrl)
                ? item.Tab.CurrentUrl
                : (item.FallbackUrl ?? "");
            EngineType engine = item.Tab.Engine;

            Services.Diagnostics.Log($"[拖拽] 脱离请求 url={url} engine={engine}");
            bool shown = await WindowManager.OpenNewWindowAsync(engine, url);
            Services.Diagnostics.Log($"[拖拽] 新窗口显示结果={shown}");
            if (shown)
            {
                await _tabManager.CloseTabAsync(item);
                Services.Diagnostics.Log($"[拖拽] 原窗口标签已关闭，剩余标签数={_tabManager.TabCount}");
            }
            else
            {
                NotificationService.ShowToast("无法打开新窗口", "拖出标签页失败");
                Services.Diagnostics.Log("[拖拽] 新窗口打开失败，标签保留在原窗口");
            }
        }

        // ---- 焦点控制 ----
        private void SetFocusToCurrentTabContent()
        {
            if (_tabManager.CurrentTab == null) return;

            var element = _tabManager.CurrentTab.ViewElement;
            if (element == null) return;

            if (element is WebView2 wv2)
            {
                wv2.Focus(FocusState.Programmatic);
                return;
            }

            if (element is Control control)
            {
                control.Focus(FocusState.Programmatic);
            }
        }

        // ---- 标签悬停缩略图预览（旧版 Edge 交互：悬停 250ms 出预览卡） ----
        private Windows.UI.Xaml.Controls.Primitives.Popup _tabPreviewPopup = null!;
        private Border _tabPreviewCard = null!;
        private Image _tabPreviewImage = null!;
        private TextBlock _tabPreviewTitle = null!;
        private Windows.UI.Xaml.Controls.ProgressRing _tabPreviewRing = null!;
        private TabViewItem? _tabPreviewTarget;
        private readonly Dictionary<IBrowserTab, byte[]?> _previewCache = new Dictionary<IBrowserTab, byte[]?>();
        private readonly Dictionary<IBrowserTab, Task<byte[]?>> _previewCaptureTasks = new Dictionary<IBrowserTab, Task<byte[]?>>();
        // 预览带一次最多同时捕获 2 个标签，避免 x86 进程瞬间分配多张全尺寸位图
        private readonly SemaphoreSlim _previewStripCaptureGate = new SemaphoreSlim(2);

        // ---- 标签页快速切换（Ctrl+Shift+A）----
        private Windows.UI.Xaml.Controls.Primitives.Popup _quickSwitchPopup = null!;
        private Grid _quickSwitchOverlay = null!;
        private Border _quickSwitchPanel = null!;
        private TextBox _quickSwitchBox = null!;
        private ListView _quickSwitchList = null!;
        private TextBlock _quickSwitchHint = null!;
        private TextBlock _quickSwitchEmpty = null!;
        private FontIcon _quickSwitchGlyph = null!;
        private Border _quickSwitchSeparator = null!;
        private bool _isQuickSwitchOpen;
        private bool _quickSwitchComposing;   // 输入法组词期间不拦截方向键/回车
        private readonly List<TabViewItem> _quickSwitchMatches = new List<TabViewItem>();

        // ---- 标签预览带（常驻展开的缩略图行） ----
        private const double PreviewStripHeight = 120;
        private bool _isPreviewStripOpen;
        private bool _isSweptPaneOpen;
        private Storyboard? _previewStripStoryboard;
        private readonly UISettings _uiSettings = new UISettings();
        private readonly Dictionary<TabViewItem, TabPreviewStripCard> _previewStripCards =
            new Dictionary<TabViewItem, TabPreviewStripCard>();
        private DispatcherTimer? _previewStripRefreshTimer;
        private readonly HashSet<TabViewItem> _previewStripRefreshQueue = new HashSet<TabViewItem>();

        private sealed class TabPreviewStripCard
        {
            public TabViewItem Item { get; set; } = null!;
            public Border Root { get; set; } = null!;
            public Border Frame { get; set; } = null!;
            public Grid ThumbHost { get; set; } = null!;
            public Image Image { get; set; } = null!;
            public ProgressRing Ring { get; set; } = null!;
            public FontIcon Placeholder { get; set; } = null!;
            public Button CloseButton { get; set; } = null!;
            public string? CaptureUrl { get; set; }
        }

        private DispatcherTimer? _hoverTimer;
        private DispatcherTimer? _previewCloseTimer;   // 鼠标离开标签后延迟关闭预览卡
        private bool _isPreviewHovered;               // 鼠标是否在预览卡内
        private const double PreviewW = 240, PreviewH = 150;
        private const int PreviewCloseDelayMs = 300;  // 鼠标离开后 300ms 再关闭

        private void BuildTabPreviewPopup()
        {
            _tabPreviewImage = new Image { Width = PreviewW - 2, Height = PreviewH - 2, Stretch = Stretch.Uniform };
            _tabPreviewRing = new Windows.UI.Xaml.Controls.ProgressRing { IsActive = true, Width = 28, Height = 28 };
            var thumbHost = new Grid { Width = PreviewW - 2, Height = PreviewH - 2, Background = ThemeManager.GetToolbarBackground() };
            thumbHost.Children.Add(_tabPreviewImage);
            thumbHost.Children.Add(_tabPreviewRing);
            _tabPreviewTitle = new TextBlock
            {
                FontSize = 11,
                Margin = new Thickness(8, 5, 8, 7),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            var stack = new StackPanel { Orientation = Orientation.Vertical };
            stack.Children.Add(thumbHost);
            stack.Children.Add(_tabPreviewTitle);
            _tabPreviewCard = new Border
            {
                Child = stack,
                Background = ThemeManager.GetToolbarBackground(),
                BorderBrush = ThemeManager.GetSeparatorBrush(),
                BorderThickness = new Thickness(1),
                Width = PreviewW
            };
            // 鼠标移入预览卡 → 取消关闭定时器，保持预览显示
            _tabPreviewCard.PointerEntered += (s, e) =>
            {
                _isPreviewHovered = true;
                _previewCloseTimer?.Stop();
            };
            // 鼠标移出预览卡 → 启动延迟关闭
            _tabPreviewCard.PointerExited += (s, e) =>
            {
                _isPreviewHovered = false;
                SchedulePreviewClose();
            };
            _tabPreviewPopup = new Windows.UI.Xaml.Controls.Primitives.Popup
            {
                IsLightDismissEnabled = false,
                Child = _tabPreviewCard
            };
            PlatformCompat.SetPopupRoot(_tabPreviewPopup, this);
            _hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _hoverTimer.Tick += async (s, e) => { _hoverTimer.Stop(); await ShowTabPreviewAsync(); };
            _previewCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PreviewCloseDelayMs) };
            _previewCloseTimer.Tick += (s, e) =>
            {
                _previewCloseTimer.Stop();
                if (!_isPreviewHovered)
                {
                    _tabPreviewTarget = null;
                    _tabPreviewPopup.IsOpen = false;
                }
            };
        }

        private void SchedulePreviewClose()
        {
            if (_previewCloseTimer != null && !_isPreviewHovered)
                _previewCloseTimer.Start();
        }

        private void OnTabHoverStarted(TabViewItem viewItem)
        {
            if (_isInPrivate || viewItem == null) return;   // 隐身窗口不预览
            if (_tabPreviewPopup == null) BuildTabPreviewPopup();
            _tabPreviewTarget = viewItem;
            _hoverTimer?.Stop();
            _hoverTimer?.Start();
        }

        private void OnTabHoverEnded(TabViewItem viewItem)
        {
            if (_tabPreviewTarget != null && _tabPreviewTarget == viewItem)
            {
                _hoverTimer?.Stop();
                // 不再立即关闭：如果鼠标在预览卡内，等 PointerExited 再关
                if (!_isPreviewHovered)
                    SchedulePreviewClose();
            }
        }

        // 导航后旧缩略图作废；预览带中的卡片同步回占位图并延迟重捕
        private void OnPreviewCacheInvalidate(IBrowserTab tab, string url)
        {
            _previewCache.Remove(tab);
            if (!_isPreviewStripOpen) return;

            var item = _tabManager.Tabs.FirstOrDefault(v => v.Tab == tab);
            if (item == null || !_previewStripCards.TryGetValue(item, out var card)) return;

            card.CaptureUrl = null;
            card.Image.Source = null;
            card.Image.Opacity = 0;
            card.Placeholder.Visibility = Visibility.Visible;
            card.Ring.Visibility = Visibility.Collapsed;
            SchedulePreviewStripRefresh(item);
        }

        private async Task ShowTabPreviewAsync()
        {
            // 快速切换面板打开时不再弹出悬停预览，避免预览卡盖住搜索面板
            if (_isQuickSwitchOpen) return;

            var target = _tabPreviewTarget;
            if (target == null || target.Container == null || !_tabManager.Tabs.Contains(target)) return;
            PlatformCompat.SetPopupRoot(_tabPreviewPopup, this);

            // 定位：水平模式→标签上方居中；垂直模式→侧边栏右侧、与标签顶部对齐
            try
            {
                var topLeft = target.Container.TransformToVisual(null).TransformPoint(new Point(0, 0));
                var windowSize = PlatformCompat.GetWindowSize(this);
                double maxW = windowSize.Width;
                double maxH = windowSize.Height;
                if (_isVerticalTabs)
                {
                    // 垂直模式：显示在侧边栏右侧，与标签顶部对齐
                    double sidebarRight = VerticalTabSidebar.ActualWidth;
                    _tabPreviewPopup.HorizontalOffset = Math.Min(sidebarRight + 4, maxW - PreviewW - 8);
                    _tabPreviewPopup.VerticalOffset = Math.Max(8,
                        Math.Min(topLeft.Y, maxH - PreviewH - 40));
                }
                else
                {
                    // 水平模式：标签上方居中（标签栏高 32px，上方需留 34px 间距）
                    double aboveY = topLeft.Y - PreviewH - 6;
                    double belowY = topLeft.Y + target.Container.ActualHeight + 6;
                    // 优先上方；空间不足则放下方
                    _tabPreviewPopup.VerticalOffset = (aboveY >= 0) ? aboveY : belowY;
                    _tabPreviewPopup.HorizontalOffset = Math.Max(8,
                        Math.Min(topLeft.X + target.Container.ActualWidth / 2 - PreviewW / 2, maxW - PreviewW - 8));
                }
            }
            catch { }
            _tabPreviewTitle.Text = !string.IsNullOrEmpty(target.Tab.Title)
                ? target.Tab.Title
                : (target.FallbackTitle ?? "");
            _tabPreviewRing.Visibility = Visibility.Visible;
            _tabPreviewImage.Source = null;
            _tabPreviewPopup.IsOpen = true;

            string url = target.Tab.CurrentUrl;
            if (string.IsNullOrEmpty(url) || url == "about:blank")
            {
                _tabPreviewRing.Visibility = Visibility.Collapsed;   // 真空白页无内容可截
                return;
            }

            try
            {
                byte[]? png = await GetTabPreviewPngAsync(target.Tab);
                if (_tabPreviewTarget != target || target.Tab.CurrentUrl != url
                    || png == null || png.Length == 0) return;

                // 悬停预览最大 240×150，按 2 倍 DPI 解码即可，避免全尺寸位图常驻
                var bmp = new BitmapImage { DecodePixelWidth = 480 };
                using (var ms = new MemoryStream(png))
                {
                    await bmp.SetSourceAsync(ms.AsRandomAccessStream());
                }
                if (_tabPreviewTarget != target) return;
                _tabPreviewImage.Source = bmp;
                _tabPreviewRing.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[标签预览] 捕获失败: {ex.Message}");
                if (_tabPreviewTarget == target) _tabPreviewRing.Visibility = Visibility.Collapsed;
            }
        }

        // ---- 缩略图捕获：悬停预览与预览带共用，按标签去重并缓存 ----
        private Task<byte[]?> GetTabPreviewPngAsync(IBrowserTab tab)
        {
            if (_previewCache.TryGetValue(tab, out var cached) && cached != null && cached.Length > 0)
                return Task.FromResult<byte[]?>(cached);
            if (_previewCaptureTasks.TryGetValue(tab, out var pending))
                return pending;
            return CaptureAndCacheTabPreviewAsync(tab);
        }

        private async Task<byte[]?> CaptureAndCacheTabPreviewAsync(IBrowserTab tab)
        {
            Task<byte[]?> task = CaptureTabPreviewCoreAsync(tab);
            _previewCaptureTasks[tab] = task;
            try
            {
                byte[]? png = await task;
                // 标签可能在捕获期间被关闭，避免把已释放标签留在缓存里
                if (png != null && png.Length > 0 && _tabManager.Tabs.Any(v => v.Tab == tab))
                    _previewCache[tab] = png;
                return png!;
            }
            finally
            {
                _previewCaptureTasks.Remove(tab);
            }
        }

        private async Task<byte[]?> CaptureTabPreviewCoreAsync(IBrowserTab tab)
        {
            // 后台标签容器 Collapsed → 捕获前临时置可见；期间切到该标签则不还原
            var item = _tabManager.Tabs.FirstOrDefault(v => v.Tab == tab);
            var container = item?.ContentContainer;
            bool restore = container != null && container.Visibility != Visibility.Visible;
            if (restore && container != null) container.Visibility = Visibility.Visible;
            try { return await WebCaptureService.CapturePagePngAsync(tab, 480); }
            finally
            {
                if (restore && container != null && _tabManager.CurrentTab != tab)
                    container.Visibility = Visibility.Collapsed;
            }
        }

        // ---- 标签预览带 ----
        private void TabPreviewToggleBtn_Click(object sender, RoutedEventArgs e)
            => SetTabPreviewStripOpen(!_isPreviewStripOpen);

        private void SetTabPreviewStripOpen(bool open)
        {
            if (open == _isPreviewStripOpen) return;
            _isPreviewStripOpen = open;
            UpdatePreviewToggleVisualState();

            if (open)
            {
                // 预览带与 Hub/设置面板都是覆盖层，同时打开会互相遮挡
                HubSplitView.IsPaneOpen = false;
                SettingsSplitView.IsPaneOpen = false;
                CloseSweptTabsPane(false);

                // 标签保持默认自适应宽度，卡片按每个标签的实际列宽逐列对齐
                RebuildTabPreviewStrip();

                // 每次打开都从第一张卡开始；标签条与预览带一起归零，避免沿用上次偏移
                TabScrollViewer.ChangeView(0, null, null, true);
                TabPreviewScrollViewer.ChangeView(0, null, null, true);
                _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () =>
                {
                    if (!_isPreviewStripOpen) return;
                    AlignPreviewStripToTabs();
                    TabScrollViewer.ChangeView(0, null, null, true);
                    TabPreviewScrollViewer.ChangeView(0, null, null, true);
                });
                ApplyPreviewStripTheme();
                UpdatePreviewStripSelection();

                var currentItem = _tabManager.Tabs.FirstOrDefault(v => v.Tab == _tabManager.CurrentTab);
                if (currentItem != null && _previewStripCards.TryGetValue(currentItem, out var card))
                    _ = CaptureStripCardAsync(card);

                // 从 0（或收起动画的当前高度）展开到 120
                AnimatePreviewStrip(true);
                Services.Diagnostics.Log("[标签预览带] 已展开");
            }
            else
            {
                // 捕获任务会因 _isPreviewStripOpen=false 自行退出；
                // 卡片/位图延迟到收起动画结束再释放，避免收起时内容突然消失。
                _previewStripRefreshTimer?.Stop();
                _previewStripRefreshQueue.Clear();
                AnimatePreviewStrip(false);
                Services.Diagnostics.Log("[标签预览带] 已收起");
            }
        }

        /// <summary>
        /// 预览带高度动画：打开 0→120，收起 120→0。
        /// 快速连续点击时先以当前实际高度为新基准，再停旧动画，避免跳回旧值。
        /// </summary>
        private void AnimatePreviewStrip(bool open)
        {
            bool wasVisible = TabPreviewStrip.Visibility == Visibility.Visible;
            double current = wasVisible ? TabPreviewStrip.ActualHeight : 0;

            // 把当前实际高度固化为基准值，Stop() 时不会跳回旧值
            TabPreviewStrip.Height = current;
            var previousStoryboard = _previewStripStoryboard;
            _previewStripStoryboard = null;
            previousStoryboard?.Stop();

            if (open && !wasVisible)
            {
                TabPreviewStrip.Visibility = Visibility.Visible;
                TabPreviewStrip.Height = 0;
                current = 0;
            }

            double target = open ? PreviewStripHeight : 0;

            // 系统关闭“显示动画”时直接到位
            if (!_uiSettings.AnimationsEnabled || Math.Abs(current - target) < 0.5)
            {
                FinishPreviewStripAnimation(open);
                return;
            }

            var sb = new Storyboard();
            var anim = new DoubleAnimation
            {
                From = current,
                To = target,
                Duration = TimeSpan.FromMilliseconds(open ? 180 : 140),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(anim, TabPreviewStrip);
            Storyboard.SetTargetProperty(anim, "Height");
            sb.Children.Add(anim);
            sb.Completed += (s, e) =>
            {
                // 旧动画的 Completed 不能把新动画的状态收掉
                if (!ReferenceEquals(_previewStripStoryboard, sb)) return;
                FinishPreviewStripAnimation(open);
            };
            _previewStripStoryboard = sb;

            try
            {
                sb.Begin();
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[标签预览带] 动画启动失败，直接切换: {ex.Message}");
                FinishPreviewStripAnimation(open);
            }
        }

        private void FinishPreviewStripAnimation(bool open)
        {
            TabPreviewStrip.Height = open ? PreviewStripHeight : 0;
            var storyboard = _previewStripStoryboard;
            _previewStripStoryboard = null;
            storyboard?.Stop();

            if (open) return;

            TabPreviewStrip.Visibility = Visibility.Collapsed;
            TeardownPreviewStripCards();
        }

        /// <summary>收起动画结束后再断开位图引用并清空卡片。</summary>
        private void TeardownPreviewStripCards()
        {
            _previewStripRefreshTimer?.Stop();
            _previewStripRefreshQueue.Clear();
            foreach (var card in _previewStripCards.Values)
                card.Image.Source = null;
            TabPreviewPanel.Children.Clear();
            _previewStripCards.Clear();
            ApplyPreviewStripTheme();
        }

        /// <summary>按钮在“展开/收起”两态间切换箭头、提示与无障碍名称。</summary>
        private void UpdatePreviewToggleVisualState()
        {
            string glyph = _isPreviewStripOpen ? "\uE70E" : "\uE70D";
            string tip = _isPreviewStripOpen ? "收起标签预览" : "展开标签预览";

            TabPreviewToggleBtn.Content = glyph;
            VerticalPreviewBtn.Content = glyph;
            ToolTipService.SetToolTip(TabPreviewToggleBtn, tip);
            ToolTipService.SetToolTip(VerticalPreviewBtn, tip);
            AutomationProperties.SetName(TabPreviewToggleBtn, tip);
            AutomationProperties.SetName(VerticalPreviewBtn, tip);
        }

        // ---- 已搁置的标签页（Tab Sweep 抽屉） ----
        private void TabCenterBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_isSweptPaneOpen)
                CloseSweptTabsPane();
            else
                _ = OpenSweptTabsPaneAsync();
        }

        private async Task OpenSweptTabsPaneAsync()
        {
            if (_isSweptPaneOpen) return;
            if (_isInPrivate)
            {
                NotificationService.ShowToast("标签页", "InPrivate 窗口不支持搁置标签页");
                return;
            }

            // 抽屉与预览带、Hub、设置都是覆盖层，互斥
            SetTabPreviewStripOpen(false);
            HubSplitView.IsPaneOpen = false;
            SettingsSplitView.IsPaneOpen = false;

            _isSweptPaneOpen = true;
            UpdateSweptPaneWidth();
            sweptTabsPane.ApplyTheme();
            SweptPaneHost.Visibility = Visibility.Visible;
            await sweptTabsPane.RefreshAsync();
            if (_isSweptPaneOpen)
                sweptTabsPane.FocusPane();
        }

        private void CloseSweptTabsPane(bool restoreFocus = true)
        {
            if (!_isSweptPaneOpen) return;
            _isSweptPaneOpen = false;
            SweptPaneHost.Visibility = Visibility.Collapsed;

            if (restoreFocus)
            {
                var focusTarget = _isVerticalTabs ? (Control)VerticalSweptTabsBtn : TabCenterBtn;
                focusTarget.Focus(FocusState.Programmatic);
            }
        }

        private void SweptTabsPane_CloseRequested() => CloseSweptTabsPane();

        private void SweptTabsPane_SweepOtherRequested() => _ = SweepOtherTabsAsync();

        private void SweptPaneDismissLayer_Tapped(object sender, TappedRoutedEventArgs e)
            => CloseSweptTabsPane();

        private void HubSplitView_PaneOpening(object sender, object args)
        {
            CloseSweptTabsPane(false);
            // 面板打开后把焦点移入 Hub，键盘用户可直接用方向键切换分区、Esc 关闭。
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => hubPane.FocusInitial());
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => UpdateDownloadBarInsets());
        }

        private void HubSplitView_PaneOpened(object sender, object args) => UpdateDownloadBarInsets();

        private void HubSplitView_PaneClosed(object sender, object args) => UpdateDownloadBarInsets();

        private void SettingsSplitView_PaneOpening(object sender, object args)
        {
            CloseSweptTabsPane(false);
            // 设置面板首次打开时才读设置（启动时隐藏，避免约 20 次查询与下载目录探测）。
            _ = SettingsPaneControl.EnsureLoadedAsync();
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => UpdateDownloadBarInsets());
        }

        private void SettingsSplitView_PaneOpened(object sender, object args) => UpdateDownloadBarInsets();

        private void SettingsSplitView_PaneClosed(object sender, object args) => UpdateDownloadBarInsets();

        private void ContentHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateSweptPaneWidth();
            if (_isQuickSwitchOpen) PositionQuickSwitchOverlay();
        }

        private void UpdateSweptPaneWidth()
        {
            double available = ContentHost.ActualWidth;
            if (available <= 0) return;

            double width = Math.Clamp(available * 0.556, 320, 667);
            if (available < 320) width = available;
            SweptPaneFrame.Width = width;
        }

        private void UpdateSweptTabsAvailability()
        {
            // InPrivate 不提供搁置入口：直接隐藏水平/垂直标签栏上的按钮
            bool visible = !_isInPrivate;
            TabCenterBtn.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            VerticalSweptTabsBtn.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            TabCenterBtn.IsEnabled = visible;
            VerticalSweptTabsBtn.IsEnabled = visible;

            if (!visible)
                CloseSweptTabsPane(false);
        }

        private void SweepSingleTab(TabViewItem viewItem)
        {
            if (viewItem == null || _isInPrivate || viewItem.IsPinned) return;
            if (_tabManager == null || _tabManager.Tabs.Count <= 1) return;
            _ = SweepTabsAsync(new[] { viewItem });
        }

        private async Task SweepOtherTabsAsync()
        {
            if (_isInPrivate || _tabManager == null) return;

            var current = _tabManager.CurrentTab;
            if (current == null && _tabManager.Tabs.Count > 0)
                current = _tabManager.Tabs[0].Tab;

            var others = _tabManager.Tabs
                .Where(t => t.Tab != current && !t.IsPinned)
                .ToList();
            if (others.Count == 0)
            {
                NotificationService.ShowToast("标签页", "没有可搁置的其他标签页");
                return;
            }
            await SweepTabsAsync(others);
        }

        private async Task SweepTabsAsync(IReadOnlyList<TabViewItem> tabs)
        {
            if (_isInPrivate || _tabManager == null || tabs == null) return;

            var sweep = tabs
                .Where(t => t != null && !t.IsPinned && _tabManager.Tabs.Contains(t))
                .ToList();
            if (sweep.Count == 0 || _tabManager.Tabs.Count - sweep.Count < 1)
            {
                NotificationService.ShowToast("标签页", "没有可搁置的标签页");
                return;
            }

            // 只复用已有预览缓存；没有缓存的卡片显示骨架，不为搁置额外截图
            var thumbs = new List<byte[]?>();
            foreach (var item in sweep)
            {
                byte[]? png = null;
                if (item.Tab != null)
                    _previewCache.TryGetValue(item.Tab, out png);
                thumbs.Add(png);
            }

            var group = await SweptTabManager.SweepAsync(_tabManager, sweep, _tabManager.SessionSlot);
            if (group == null)
            {
                NotificationService.ShowToast("标签页", "搁置失败，请稍后重试");
                return;
            }

            if (group.Tabs.Count == sweep.Count)
                sweptTabsPane.StoreThumbnails(group, thumbs);

            if (_isSweptPaneOpen)
                await sweptTabsPane.RefreshAsync();

            NotificationService.ShowToast("标签页", $"已搁置 {group.Tabs.Count} 个标签页");
        }

        private void RebuildTabPreviewStrip()
        {
            TabPreviewPanel.Children.Clear();
            _previewStripCards.Clear();
            foreach (var item in _tabManager.Tabs)
                AddTabPreviewCard(item);
        }

        private void AddTabPreviewCard(TabViewItem item)
        {
            if (item?.Tab == null || _previewStripCards.ContainsKey(item)) return;
            var colors = ThemeManager.Colors;

            // 卡片宽度跟随标签的实际列宽（自适应/固定标签都一致），高 120；
            // 左右各留 1px + 1px 边框，缩略图完整居中显示，空白处用卡片背景填充。
            double cardWidth = GetPreviewCardWidth(item);

            var image = new Image
            {
                // Uniform 会完整显示截图并在卡片内居中，多余部分由卡片背景填充
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Opacity = 0,
                IsHitTestVisible = false
            };
            var placeholder = new FontIcon
            {
                Glyph = "\uE8A5",
                FontSize = 30,
                Opacity = 0.35,
                Foreground = colors.MutedForegroundBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            var ring = new ProgressRing
            {
                IsActive = true,
                Width = 24,
                Height = 24,
                Visibility = Visibility.Collapsed,
                Foreground = colors.AccentBrush,
                IsHitTestVisible = false
            };
            var thumbHost = new Grid
            {
                Background = colors.TabActiveBackground
            };
            thumbHost.Children.Add(placeholder);
            thumbHost.Children.Add(image);
            thumbHost.Children.Add(ring);

            // 关闭按钮只在悬停时出现，避免破坏旧版“纯缩略图”观感
            var closeBtn = new Button
            {
                Content = "\uE711",
                Style = Resources["TabPreviewCloseButtonStyle"] as Style,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 4, 0),
                Visibility = Visibility.Collapsed
            };
            closeBtn.Click += async (s, e) => await _tabManager.CloseTabAsync(item);
            AutomationProperties.SetName(closeBtn, $"关闭标签页：{item.Tab.Title ?? "新标签页"}");
            // 关闭按钮的 Tapped 不再冒泡到卡片，避免“先切换再关闭”抢走当前标签
            closeBtn.Tapped += (s, e) => e.Handled = true;
            thumbHost.Children.Add(closeBtn);

            // 1px 边框包住缩略图；活动标签时换成 2px 强调色
            var frame = new Border
            {
                Background = colors.TabActiveBackground,
                BorderBrush = colors.SeparatorBrush,
                BorderThickness = new Thickness(1),
                Child = thumbHost
            };
            var root = new Border
            {
                Width = cardWidth,
                Height = 120,
                Padding = new Thickness(1, 0, 1, 0),
                Background = new SolidColorBrush(Colors.Transparent),
                Child = frame
            };

            var card = new TabPreviewStripCard
            {
                Item = item,
                Root = root,
                Frame = frame,
                ThumbHost = thumbHost,
                Image = image,
                Ring = ring,
                Placeholder = placeholder,
                CloseButton = closeBtn
            };
            _previewStripCards[item] = card;
            TabPreviewPanel.Children.Add(root);

            root.PointerEntered += (s, e) => closeBtn.Visibility = Visibility.Visible;
            root.PointerExited += (s, e) => closeBtn.Visibility = Visibility.Collapsed;
            root.Tapped += async (s, e) =>
            {
                e.Handled = true;
                if (_tabManager.Tabs.Contains(item))
                    await _tabManager.SwitchToTabAsync(item);
            };
            // 卡片进入视口才捕获，标签多时不会一次性截全部后台页
            root.EffectiveViewportChanged += (s, e) =>
            {
                if (e.EffectiveViewport.Width > 0 && e.EffectiveViewport.Height > 0)
                    _ = CaptureStripCardAsync(card);
            };
        }

        private double GetPreviewCardWidth(TabViewItem item)
        {
            if (item == null) return LayoutManager.MaxTabWidth;
            if (item.IsPinned) return TabManager.PinnedTabWidth;

            var container = item.Container;
            if (container != null)
            {
                if (container.ActualWidth > 0) return container.ActualWidth;
                if (!double.IsNaN(container.Width) && container.Width > 0) return container.Width;
            }
            return _isVerticalTabs
                ? 220
                : (_layoutManager != null && _layoutManager.TabWidth > 0
                    ? _layoutManager.TabWidth
                    : LayoutManager.MaxTabWidth);
        }

        /// <summary>预览卡宽度始终等于对应标签列宽，保证左边缘和分隔线逐列对齐。</summary>
        private void UpdatePreviewStripCardWidths()
        {
            if (!_isPreviewStripOpen) return;
            foreach (var pair in _previewStripCards)
            {
                double width = GetPreviewCardWidth(pair.Key);
                if (width > 0 && Math.Abs(pair.Value.Root.Width - width) > 0.5)
                    pair.Value.Root.Width = width;
            }
        }

        private async Task CaptureStripCardAsync(TabPreviewStripCard card)
        {
            if (!_isPreviewStripOpen || card == null || !_previewStripCards.ContainsKey(card.Item)) return;
            var tab = card.Item.Tab;
            if (tab == null) return;

            string url = tab.CurrentUrl;
            if (string.IsNullOrEmpty(url) || url == "about:blank")
            {
                card.CaptureUrl = null;
                card.Image.Source = null;
                card.Image.Opacity = 0;
                card.Placeholder.Visibility = Visibility.Visible;
                card.Ring.Visibility = Visibility.Collapsed;
                return;
            }
            if (card.CaptureUrl == url && card.Image.Source != null) return;

            card.CaptureUrl = url;
            card.Ring.Visibility = Visibility.Visible;
            card.Placeholder.Visibility = Visibility.Collapsed;
            try
            {
                await _previewStripCaptureGate.WaitAsync();
                byte[]? png;
                try
                {
                    // 排队期间预览带可能已收起，别再做无用的全页捕获
                    if (!_isPreviewStripOpen || !_previewStripCards.ContainsKey(card.Item))
                        return;
                    png = await GetTabPreviewPngAsync(tab);
                }
                finally { _previewStripCaptureGate.Release(); }
                if (!_isPreviewStripOpen
                    || !_previewStripCards.TryGetValue(card.Item, out var current) || current != card
                    || tab.CurrentUrl != url)
                    return;
                if (png == null || png.Length == 0)
                {
                    card.Ring.Visibility = Visibility.Collapsed;
                    card.Placeholder.Visibility = Visibility.Visible;
                    return;
                }

                // 卡片最大宽度 160，按 2 倍 DPI 解码到 320 物理像素即可；
                // 避免每张缩略图都按 1920×1176 全尺寸解码，x86 进程内存会迅速耗尽。
                var bmp = new BitmapImage { DecodePixelWidth = 320 };
                using (var ms = new MemoryStream(png))
                    await bmp.SetSourceAsync(ms.AsRandomAccessStream());
                if (!_isPreviewStripOpen || !_previewStripCards.ContainsKey(card.Item) || tab.CurrentUrl != url)
                    return;

                card.Image.Source = bmp;
                card.Image.Opacity = 1;
                card.Placeholder.Visibility = Visibility.Collapsed;
                card.Ring.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[标签预览带] 捕获失败: {ex.Message}");
                if (_previewStripCards.ContainsKey(card.Item))
                {
                    card.Ring.Visibility = Visibility.Collapsed;
                    card.Placeholder.Visibility = Visibility.Visible;
                }
            }
        }

        private void SchedulePreviewStripRefresh(TabViewItem item, int delayMs = 700)
        {
            if (!_isPreviewStripOpen || item == null) return;
            _previewStripRefreshQueue.Add(item);

            if (_previewStripRefreshTimer == null)
            {
                _previewStripRefreshTimer = new DispatcherTimer();
                _previewStripRefreshTimer.Tick += (s, e) =>
                {
                    _previewStripRefreshTimer.Stop();
                    var batch = _previewStripRefreshQueue.ToList();
                    _previewStripRefreshQueue.Clear();
                    foreach (var viewItem in batch)
                        if (_previewStripCards.TryGetValue(viewItem, out var card))
                            _ = CaptureStripCardAsync(card);
                };
            }
            _previewStripRefreshTimer.Stop();
            _previewStripRefreshTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
            _previewStripRefreshTimer.Start();
        }

        private void SyncPreviewStripOrder()
        {
            if (!_isPreviewStripOpen) return;
            TabPreviewPanel.Children.Clear();
            foreach (var item in _tabManager.Tabs)
                if (_previewStripCards.TryGetValue(item, out var card))
                    TabPreviewPanel.Children.Add(card.Root);
            UpdatePreviewStripSelection();
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, AlignPreviewStripToTabs);
        }

        private void UpdatePreviewStripSelection()
        {
            if (!_isPreviewStripOpen) return;
            var colors = ThemeManager.Colors;
            if (colors == null) return;
            foreach (var card in _previewStripCards.Values)
            {
                bool current = card.Item.Tab == _tabManager.CurrentTab;
                card.Frame.BorderBrush = current ? colors.AccentBrush : colors.SeparatorBrush;
                card.Frame.BorderThickness = new Thickness(current ? 2 : 1);
            }
        }

        private void ApplyPreviewStripTheme()
        {
            var colors = ThemeManager.Colors;
            if (colors == null) return;

            TabPreviewStrip.Background = colors.ToolbarBackground;
            TabPreviewStrip.BorderBrush = colors.SeparatorBrush;
            var toggleBrush = _isPreviewStripOpen ? colors.AccentBrush : colors.ForegroundBrush;
            TabPreviewToggleBtn.Foreground = toggleBrush;
            VerticalPreviewBtn.Foreground = toggleBrush;

            foreach (var card in _previewStripCards.Values)
            {
                card.Frame.Background = colors.TabActiveBackground;
                card.ThumbHost.Background = colors.TabActiveBackground;
                card.Placeholder.Foreground = colors.MutedForegroundBrush;
                card.Ring.Foreground = colors.AccentBrush;
                bool current = card.Item.Tab == _tabManager.CurrentTab;
                card.Frame.BorderBrush = current ? colors.AccentBrush : colors.SeparatorBrush;
                card.Frame.BorderThickness = new Thickness(current ? 2 : 1);
            }
        }

        private void TabPreviewScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            int delta = e.GetCurrentPoint(TabPreviewScrollViewer).Properties.MouseWheelDelta;
            if (delta == 0) return;

            // 以标签条为主滚动源，预览带通过 ViewChanged 跟随，避免两边偏移分叉
            double max = Math.Max(0, TabScrollViewer.ScrollableWidth);
            double target = Math.Max(0, Math.Min(max, TabScrollViewer.HorizontalOffset - delta));
            TabScrollViewer.ChangeView(target, null, null, true);
            e.Handled = true;
        }

        // ---- 系统分享（Share contract：标题 + URL 交给系统分享面板） ----
        private async Task ShareCurrentPageAsync()
        {
            var tab = _tabManager?.CurrentTab;
            if (tab == null)
            {
                NotificationService.ShowToast("分享", "当前页面不可分享");
                return;
            }
            string? url = tab.CurrentUrl;
            if (string.IsNullOrEmpty(url) || url == "about:blank")
            {
                NotificationService.ShowToast("分享", "当前页面不可分享");
                return;
            }
            try
            {
                var dtm = Windows.ApplicationModel.DataTransfer.DataTransferManager.GetForCurrentView();
                Windows.Foundation.TypedEventHandler<
                    Windows.ApplicationModel.DataTransfer.DataTransferManager,
                    Windows.ApplicationModel.DataTransfer.DataRequestedEventArgs> handler = null!;
                handler = (s, args) =>
                {
                    try
                    {
                        var data = args.Request.Data;
                        data.Properties.Title = string.IsNullOrEmpty(tab.Title) ? url : tab.Title;
                        data.SetWebLink(new Uri(url));
                    }
                    finally
                    {
                        s.DataRequested -= handler;   // 一次性挂接，防重复叠加
                    }
                };
                dtm.DataRequested += handler;
                Windows.ApplicationModel.DataTransfer.DataTransferManager.ShowShareUI();
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[分享] 失败: {ex.Message}");
                NotificationService.ShowToast("分享", "当前环境不支持系统分享");
            }
        }

        // ---- 阅读模式 ----
        private async void ToggleReaderMode()
        {
            var tab = _tabManager.CurrentTab;
            if (tab == null) return;

            if (_readerModeUrls.TryGetValue(tab, out var originalUrl))
            {
                _readerModeUrls.Remove(tab);
                await tab.NavigateAsync(originalUrl);
                return;
            }

            string currentUrl = tab.CurrentUrl;
            if (string.IsNullOrEmpty(currentUrl) || currentUrl == "about:blank")
            {
                NotificationService.ShowToast("无法使用阅读模式", "当前页面没有可阅读的内容");
                return;
            }

            bool entered = await ReaderService.EnterReaderModeAsync(tab);
            if (entered)
            {
                _readerModeUrls[tab] = currentUrl;
            }
            else
            {
                NotificationService.ShowToast("无法使用阅读模式", "此页面没有可提取的正文内容");
            }
        }

        // ---- 复制当前网址 ----
        private void CopyCurrentUrl()
        {
            if (_tabManager.CurrentTab != null)
            {
                var viewItem = _tabManager.Tabs.FirstOrDefault(v => v.Tab == _tabManager.CurrentTab);
                var url = !string.IsNullOrEmpty(_tabManager.CurrentTab.CurrentUrl)
                    ? _tabManager.CurrentTab.CurrentUrl
                    : (viewItem?.FallbackUrl ?? "");
                if (!string.IsNullOrEmpty(url) && url != "about:blank")
                {
                    var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    dp.SetText(url);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                    NotificationService.ShowToast("已复制", "网址已复制到剪贴板");
                }
            }
        }

        // ---- 导航辅助 ----
        private void SwitchToNextTab()
        {
            var tabs = _tabManager.Tabs;
            if (tabs.Count <= 1) return;
            int index = tabs.ToList().IndexOf(tabs.First(v => v.Tab == _tabManager.CurrentTab));
            int nextIndex = (index + 1) % tabs.Count;
            _ = _tabManager.SwitchToTabAsync(tabs[nextIndex]);
        }

        private void SwitchToPreviousTab()
        {
            var tabs = _tabManager.Tabs;
            if (tabs.Count <= 1) return;
            int index = tabs.ToList().IndexOf(tabs.First(v => v.Tab == _tabManager.CurrentTab));
            int prevIndex = (index - 1 + tabs.Count) % tabs.Count;
            _ = _tabManager.SwitchToTabAsync(tabs[prevIndex]);
        }

        private void SwitchToTabByIndex(int index)
        {
            var tabs = _tabManager.Tabs;
            if (index >= 0 && index < tabs.Count)
                _ = _tabManager.SwitchToTabAsync(tabs[index]);
        }

        // ---- 标签页快速切换（Ctrl+Shift+A）----
        /// <summary>
        /// 弹出居中的搜索面板：按标题/URL 过滤当前窗口标签，↑↓ 选择、Enter 切换、Esc 关闭。
        /// 使用 Popup 承载，避免 EdgeHTML WebView 的 airspace 覆盖层问题；不新增常驻标签栏 UI。
        /// </summary>
        private void OpenQuickSwitch()
        {
            if (_tabManager == null || _tabManager.TabCount == 0) return;
            if (_quickSwitchPopup == null) BuildQuickSwitchPopup();

            if (_isQuickSwitchOpen)
            {
                _quickSwitchBox.Focus(FocusState.Programmatic);
                _quickSwitchBox.SelectAll();
                return;
            }

            // 关闭会与弹出层争抢视觉焦点的临时浮层；Hub/设置面板也会挡住切换结果
            if (_tabPreviewPopup != null) _tabPreviewPopup.IsOpen = false;
            if (_isSweptPaneOpen) CloseSweptTabsPane();
            HubSplitView.IsPaneOpen = false;
            SettingsSplitView.IsPaneOpen = false;

            _isQuickSwitchOpen = true;
            _quickSwitchComposing = false;
            PositionQuickSwitchOverlay();
            _quickSwitchBox.Text = string.Empty;
            RebuildQuickSwitchList(string.Empty);
            PlatformCompat.SetPopupRoot(_quickSwitchPopup!, this);
            _quickSwitchPopup!.IsOpen = true;
            AnimateQuickSwitchEntrance();

            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
            {
                if (!_isQuickSwitchOpen) return;
                _quickSwitchBox.Focus(FocusState.Programmatic);
                _quickSwitchBox.SelectAll();
                // 初始选中项可能在列表可视区外（当前标签靠后），打开后补一次滚动
                if (_quickSwitchList.SelectedItem != null)
                    _quickSwitchList.ScrollIntoView(_quickSwitchList.SelectedItem);
            });
        }

        private void CloseQuickSwitch(bool focusContent = true)
        {
            if (!_isQuickSwitchOpen) return;
            _isQuickSwitchOpen = false;
            _quickSwitchComposing = false;
            if (_quickSwitchPopup != null) _quickSwitchPopup.IsOpen = false;
            if (focusContent) SetFocusToCurrentTabContent();
        }

        private void BuildQuickSwitchPopup()
        {
            var colors = ThemeManager.Colors;

            _quickSwitchOverlay = new Grid
            {
                Background = new SolidColorBrush(Color.FromArgb(
                    ThemeManager.IsDarkTheme ? (byte)0x50 : (byte)0x1E, 0, 0, 0))
            };
            var dismissLayer = new Windows.UI.Xaml.Shapes.Rectangle
            {
                Fill = new SolidColorBrush(Colors.Transparent)
            };
            dismissLayer.Tapped += (s, e) =>
            {
                CloseQuickSwitch();
                e.Handled = true;
            };
            _quickSwitchOverlay.Children.Add(dismissLayer);

            _quickSwitchPanel = new Border
            {
                Width = 560,
                MaxHeight = 440,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 96, 0, 0),
                Background = colors?.ToolbarBackground ?? new SolidColorBrush(Colors.White),
                BorderBrush = colors?.MutedForegroundBrush ?? new SolidColorBrush(Colors.Gray),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(0, 4, 0, 4)
            };

            var stack = new StackPanel();

            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _quickSwitchGlyph = new FontIcon
            {
                Glyph = "\uE721",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(14, 0, 6, 0),
                Foreground = colors?.MutedForegroundBrush ?? new SolidColorBrush(Colors.Gray)
            };
            Grid.SetColumn(_quickSwitchGlyph, 0);
            header.Children.Add(_quickSwitchGlyph);

            _quickSwitchBox = new TextBox
            {
                PlaceholderText = "搜索标签页（标题或网址）",
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                FontSize = 15,
                Height = 40,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            _quickSwitchBox.TextChanged += QuickSwitchBox_TextChanged;
            _quickSwitchBox.KeyDown += QuickSwitchBox_KeyDown;
            _quickSwitchBox.TextCompositionStarted += (s, e) => _quickSwitchComposing = true;
            _quickSwitchBox.TextCompositionEnded += (s, e) => _quickSwitchComposing = false;
            AutomationProperties.SetName(_quickSwitchBox, "搜索标签页");
            Grid.SetColumn(_quickSwitchBox, 1);
            header.Children.Add(_quickSwitchBox);
            stack.Children.Add(header);

            _quickSwitchSeparator = new Border
            {
                Height = 1,
                Background = colors?.SeparatorBrush ?? new SolidColorBrush(Colors.LightGray)
            };
            stack.Children.Add(_quickSwitchSeparator);

            _quickSwitchList = new ListView
            {
                SelectionMode = ListViewSelectionMode.Single,
                IsItemClickEnabled = true,
                MaxHeight = 320,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Margin = new Thickness(0, 2, 0, 0)
            };
            var itemStyle = new Style(typeof(ListViewItem));
            itemStyle.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 46.0));
            itemStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0)));
            itemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 2, 10, 2)));
            itemStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            _quickSwitchList.ItemContainerStyle = itemStyle;
            _quickSwitchList.ItemClick += QuickSwitchList_ItemClick;
            _quickSwitchList.KeyDown += QuickSwitchList_KeyDown;
            AutomationProperties.SetName(_quickSwitchList, "标签页搜索结果");
            stack.Children.Add(_quickSwitchList);

            _quickSwitchEmpty = new TextBlock
            {
                Text = "没有匹配的标签页",
                FontSize = 12,
                Margin = new Thickness(14, 14, 14, 14),
                Foreground = colors?.MutedForegroundBrush ?? new SolidColorBrush(Colors.Gray),
                Visibility = Visibility.Collapsed
            };
            stack.Children.Add(_quickSwitchEmpty);

            _quickSwitchHint = new TextBlock
            {
                Text = "↑↓ 选择 · Enter 切换 · Esc 关闭",
                FontSize = 11,
                Margin = new Thickness(14, 6, 14, 6),
                Foreground = colors?.MutedForegroundBrush ?? new SolidColorBrush(Colors.Gray)
            };
            stack.Children.Add(_quickSwitchHint);

            _quickSwitchPanel.Child = stack;
            _quickSwitchOverlay.Children.Add(_quickSwitchPanel);

            _quickSwitchPopup = new Windows.UI.Xaml.Controls.Primitives.Popup
            {
                IsLightDismissEnabled = false,
                Child = _quickSwitchOverlay
            };
            PlatformCompat.SetPopupRoot(_quickSwitchPopup, this);
        }

        private void PositionQuickSwitchOverlay()
        {
            if (_quickSwitchOverlay == null || _quickSwitchPanel == null) return;
            var size = PlatformCompat.GetWindowSize(this);
            _quickSwitchOverlay.Width = Math.Max(320, size.Width);
            _quickSwitchOverlay.Height = Math.Max(240, size.Height);
            _quickSwitchPanel.Width = Math.Min(560, Math.Max(300, size.Width - 80));
        }

        private void AnimateQuickSwitchEntrance()
        {
            if (_quickSwitchPanel == null) return;
            if (!_uiSettings.AnimationsEnabled)
            {
                _quickSwitchPanel.Opacity = 1;
                return;
            }
            var transform = _quickSwitchPanel.RenderTransform as CompositeTransform;
            if (transform == null)
            {
                transform = new CompositeTransform();
                _quickSwitchPanel.RenderTransform = transform;
            }
            _quickSwitchPanel.Opacity = 0;
            transform.TranslateY = -6;

            var sb = new Storyboard();
            var fade = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(120),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(fade, _quickSwitchPanel);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var slide = new DoubleAnimation
            {
                From = -6,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(120),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(slide, transform);
            Storyboard.SetTargetProperty(slide, "TranslateY");

            sb.Children.Add(fade);
            sb.Children.Add(slide);
            sb.Begin();
        }

        private void QuickSwitchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isQuickSwitchOpen) return;
            RebuildQuickSwitchList(_quickSwitchBox.Text);
        }

        private void QuickSwitchBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            // 输入法组词时方向键用于选择候选、回车用于上屏，交给 IME 处理
            if (_quickSwitchComposing) return;

            switch (e.Key)
            {
                case VirtualKey.Escape:
                    CloseQuickSwitch();
                    e.Handled = true;
                    break;
                case VirtualKey.Up:
                    MoveQuickSwitchSelection(-1);
                    e.Handled = true;
                    break;
                case VirtualKey.Down:
                    MoveQuickSwitchSelection(1);
                    e.Handled = true;
                    break;
                case VirtualKey.Enter:
                    _ = ActivateQuickSwitchSelectionAsync();
                    e.Handled = true;
                    break;
            }
        }

        private void QuickSwitchList_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                CloseQuickSwitch();
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Enter)
            {
                _ = ActivateQuickSwitchSelectionAsync();
                e.Handled = true;
            }
        }

        private void QuickSwitchList_ItemClick(object sender, ItemClickEventArgs e)
        {
            var target = (e.ClickedItem as Grid)?.Tag as TabViewItem;
            if (target != null) _ = ActivateQuickSwitchTabAsync(target);
        }

        private void MoveQuickSwitchSelection(int delta)
        {
            var list = _quickSwitchList!;
            int count = list.Items.Count;
            if (count == 0) return;
            int index = list.SelectedIndex;
            index = index < 0 ? 0 : (index + delta + count) % count;
            list.SelectedIndex = index;
            list.ScrollIntoView(list.Items[index]);
        }

        private Task ActivateQuickSwitchSelectionAsync()
        {
            var target = (_quickSwitchList?.SelectedItem as Grid)?.Tag as TabViewItem;
            if (target == null && _quickSwitchMatches.Count > 0)
                target = _quickSwitchMatches[0];
            // 无匹配项时回车不关闭面板，避免用户误以为切换成功
            if (target == null) return Task.CompletedTask;
            return ActivateQuickSwitchTabAsync(target);
        }

        private async Task ActivateQuickSwitchTabAsync(TabViewItem target)
        {
            CloseQuickSwitch(focusContent: false);
            if (target == null || _tabManager == null || !_tabManager.Tabs.Contains(target)) return;
            await _tabManager.SwitchToTabAsync(target);
            UpdateTabLayout();
            SetFocusToCurrentTabContent();
        }

        private void RebuildQuickSwitchList(string query)
        {
            if (_quickSwitchList == null || _tabManager == null) return;

            query = (query ?? string.Empty).Trim();
            var colors = ThemeManager.Colors;
            var foreground = colors?.ForegroundBrush ?? new SolidColorBrush(Colors.Black);
            var muted = colors?.MutedForegroundBrush ?? new SolidColorBrush(Colors.Gray);

            _quickSwitchMatches.Clear();
            _quickSwitchList.Items.Clear();

            foreach (var item in _tabManager.Tabs)
            {
                string url = !string.IsNullOrEmpty(item.Tab.CurrentUrl)
                    ? item.Tab.CurrentUrl
                    : (item.FallbackUrl ?? "");
                string title = !string.IsNullOrEmpty(item.Tab.Title)
                    ? item.Tab.Title
                    : (!string.IsNullOrEmpty(item.FallbackTitle)
                        ? item.FallbackTitle
                        : (string.IsNullOrEmpty(url) ? "新标签页" : url));

                if (query.Length > 0
                    && title.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0
                    && url.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                bool isCurrent = item.Tab == _tabManager.CurrentTab;
                var row = new Grid
                {
                    Padding = new Thickness(4, 3, 4, 3),
                    Tag = item
                };
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var titleBlock = new TextBlock
                {
                    Text = isCurrent ? title + "（当前）" : title,
                    FontSize = 14,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = foreground
                };
                var urlBlock = new TextBlock
                {
                    Text = url,
                    FontSize = 11,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = muted,
                    Margin = new Thickness(0, 1, 0, 0)
                };
                Grid.SetRow(urlBlock, 1);
                row.Children.Add(titleBlock);
                row.Children.Add(urlBlock);

                _quickSwitchMatches.Add(item);
                _quickSwitchList.Items.Add(row);
            }

            bool empty = _quickSwitchMatches.Count == 0;
            _quickSwitchList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            if (_quickSwitchEmpty != null)
                _quickSwitchEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;

            if (empty)
            {
                _quickSwitchList.SelectedIndex = -1;
                return;
            }

            int currentIndex = _quickSwitchMatches.FindIndex(t => t.Tab == _tabManager.CurrentTab);
            _quickSwitchList.SelectedIndex = currentIndex >= 0 ? currentIndex : 0;
            _quickSwitchList.ScrollIntoView(_quickSwitchList.Items[_quickSwitchList.SelectedIndex]);
        }

        // ---- 布局更新 ----
        private void OnLayoutUpdated()
        {
            // 垂直标签模式：LayoutManager 不干预宽度，由 ApplyVerticalTabStyle 统一管理
            if (_isVerticalTabs) return;
            double tabWidth = _layoutManager.TabWidth;
            foreach (var item in _tabManager.Tabs)
            {
                if (item.Container == null || item.IsPinned) continue;
                item.Container.Width = tabWidth;
                item.Container.MinWidth = LayoutManager.MinTabWidth;
                item.Container.MaxWidth = LayoutManager.MaxTabWidth;
            }
        }

        private void UpdateTabLayout()
        {
            if (!_isLoaded || _tabManager.TabCount == 0 || _isDragging) return;
            // 垂直标签模式：不调用 LayoutManager.Recalculate，避免干预标签宽度
            if (_isVerticalTabs) return;
            int pinnedCount = _tabManager.GetPinnedTabCount();
            _layoutManager.Recalculate(TabBarBorder.ActualWidth, _tabManager.TabCount, pinnedCount);
            if (_isPreviewStripOpen)
                _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, AlignPreviewStripToTabs);
        }

        private void SyncTabPanelOrder()
        {
            // 垂直模式：同步到 VerticalTabPanel；水平模式：同步到 TabBarPanel
            var targetPanel = _isVerticalTabs ? VerticalTabPanel as Panel : TabBarPanel as Panel;
            if (targetPanel == null) return;
            targetPanel.Children.Clear();
            foreach (var item in _tabManager.Tabs)
            {
                if (item.Container != null)
                    targetPanel.Children.Add(item.Container);
            }
        }

        private void SubscribeWindowSizeChanged()
        {
            if (_sizeChangedSubscription != null) return;
            // 18362+：XamlRoot.Changed（含 AppWindow 同线程副窗）；
            // 17763：每个原生视图有自己的 Window.Current，用 SizeChanged 等价替代。
            _sizeChangedSubscription = PlatformCompat.SubscribeSizeChanged(
                this,
                () => { if (!_isDragging) UpdateTabLayout(); UpdatePaneWidths(); });
        }

        /// <summary>
        /// Hub/设置覆盖面板不超出内容区：窄窗时按可用宽度收缩，避免固定 520px 溢出。
        /// </summary>
        private void UpdatePaneWidths()
        {
            if (HubSplitView == null) return;
            double available = HubSplitView.ActualWidth;
            if (available <= 0)
            {
                try { available = PlatformCompat.GetWindowSize(this).Width; }
                catch { return; }
            }
            if (available <= 0) return;

            // XamlRoot.Changed 触发时 ActualWidth 可能还是旧窗口宽度，取窗口宽度作为上限，
            // 否则会把 OpenPaneLength 固定在旧值，反过来限制窗口最小宽度。
            try
            {
                double windowWidth = PlatformCompat.GetWindowSize(this).Width;
                if (windowWidth > 0 && available > windowWidth)
                    available = windowWidth;
            }
            catch { }

            // 覆盖面板比内容区略窄，避免 SplitView 的 OpenPaneLength 反过来把窗口最小宽度钉死
            double paneWidth = Math.Max(240, Math.Min(520, available - 24));
            if (Math.Abs(HubSplitView.OpenPaneLength - paneWidth) > 0.5)
            {
                HubSplitView.OpenPaneLength = paneWidth;
                Services.Diagnostics.Log($"[Hub] available={available:F0} pane={paneWidth:F0}");
            }
            if (Math.Abs(SettingsSplitView.OpenPaneLength - paneWidth) > 0.5)
                SettingsSplitView.OpenPaneLength = paneWidth;

            if (HubSplitView.IsPaneOpen || SettingsSplitView.IsPaneOpen)
                UpdateDownloadBarInsets();
        }

        // 真·多视图：每个窗口拥有独立 CoreWindow/XamlRoot。
        // 守卫 = 本窗口处于激活态（本视图 CoreWindow.Activated 维护） && 本窗口有焦点元素。
        private bool IsFocusedWindow()
        {
            // ShortcutManager 的事件是进程级静态事件：副窗口按键会在副窗口 UI 线程
            // 同步调用所有窗口注册的处理器。17763 下 GetFocusedElement 是线程级 API，
            // 无法按元素区分视图，因此必须先确认当前线程就是本页的 UI 线程；
            // 否则会跨线程操作本窗口 UI，抛 RPC_E_WRONG_THREAD (0x8001010E)。
            if (Environment.CurrentManagedThreadId != _uiThreadId) return false;
            if (!_windowActive) return false;
            try { return PlatformCompat.GetFocusedElement(this) != null; }
            catch { return false; }
        }

        // ---- 副视图键盘快捷键（XAML 路由；副视图不挂 CoreWindow 全局钩子） ----
        private void OnWindowKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape && TryCloseOverlay())
            {
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.Escape && _isSweptPaneOpen)
            {
                CloseSweptTabsPane();
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.Escape && _isPreviewStripOpen)
            {
                SetTabPreviewStripOpen(false);
                e.Handled = true;
                return;
            }
            ShortcutManager.UpdateModifiers(e.Key, true);
            if (ShortcutManager.TryHandle(e.Key))
                e.Handled = true;
        }

        private void OnWindowKeyUp(object sender, KeyRoutedEventArgs e)
        {
            ShortcutManager.UpdateModifiers(e.Key, false);
        }

        private void TabBarBorder_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!_isDragging)
                UpdateTabLayout();
        }

        private void ScrollLeftBtn_Click(object sender, RoutedEventArgs e) => _layoutManager?.ScrollToLeft();
        private void ScrollRightBtn_Click(object sender, RoutedEventArgs e) => _layoutManager?.ScrollToRight();

        // ---- 预览带与标签条对齐/同步滚动 ----
        private bool _alignPreviewQueued;
        private bool _aligningPreviewStrip;
        private double _lastPreviewViewportWidth = -1;
        private double _lastPreviewOriginX = double.NaN;

        private void OnTabScrollViewerLayoutUpdated(object? sender, object e)
        {
            if (!_isPreviewStripOpen || _isVerticalTabs || _alignPreviewQueued) return;
            double viewport = TabScrollViewer.ActualWidth;
            if (viewport <= 0) return;
            // 只有视口宽度或标签条相对预览带的位置真的变了才排队，避免每次布局都改 Margin 形成回环
            double originX;
            try
            {
                originX = TabScrollViewer.TransformToVisual(TabPreviewStrip)
                    .TransformPoint(new Point(0, 0)).X;
            }
            catch { return; }
            if (Math.Abs(viewport - _lastPreviewViewportWidth) < 0.5
                && Math.Abs(originX - _lastPreviewOriginX) < 0.5)
                return;

            // LayoutUpdated 处于布局栈内：此处只排队，真正改 Margin/ChangeView 放到下一轮
            _alignPreviewQueued = true;
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () =>
            {
                _alignPreviewQueued = false;
                AlignPreviewStripToTabs();
            });
        }

        /// <summary>
        /// 预览带视口与标签滚动视口等宽、等左边缘；两者内容宽度一致，
        /// 因此横向偏移可以直接 1:1 同步，卡片始终落在对应标签列下方。
        /// </summary>
        private void AlignPreviewStripToTabs()
        {
            if (!_isPreviewStripOpen || _isVerticalTabs) return;
            if (TabPreviewStrip.Visibility != Visibility.Visible) return;
            if (_aligningPreviewStrip) return;

            // 标签宽度可能因窗口缩放/标签增删而变，卡片宽度先跟随实际列宽
            UpdatePreviewStripCardWidths();

            double viewport = TabScrollViewer.ActualWidth;
            if (viewport <= 0 || TabPreviewStrip.ActualWidth <= 0) return;

            _aligningPreviewStrip = true;
            try
            {
                var origin = TabScrollViewer.TransformToVisual(TabPreviewStrip)
                    .TransformPoint(new Point(0, 0));
                double left = Math.Max(0, origin.X);
                double right = Math.Max(0, TabPreviewStrip.ActualWidth - left - viewport);
                _lastPreviewViewportWidth = viewport;
                _lastPreviewOriginX = origin.X;
                if (Math.Abs(TabPreviewScrollViewer.Margin.Left - left) > 0.5
                    || Math.Abs(TabPreviewScrollViewer.Margin.Right - right) > 0.5)
                {
                    TabPreviewScrollViewer.Margin = new Thickness(left, 0, right, 0);
                }
            }
            catch { }
            finally
            {
                _aligningPreviewStrip = false;
            }

            SyncPreviewScrollTo(TabScrollViewer.HorizontalOffset);
        }

        private void TabScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
            => SyncPreviewScrollTo(TabScrollViewer.HorizontalOffset);

        /// <summary>单向同步：标签条是唯一滚动源，预览带只跟随，避免双向 ChangeView 形成回环。</summary>
        private void SyncPreviewScrollTo(double offset)
        {
            if (!_isPreviewStripOpen || _aligningPreviewStrip) return;
            if (Math.Abs(TabPreviewScrollViewer.HorizontalOffset - offset) < 0.5) return;
            TabPreviewScrollViewer.ChangeView(offset, null, null, true);
        }

        // ---- 主题 ----
        private void OnThemeChanged(SkinManager.SkinColors colors, bool isDark)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => ApplyTheme());
        }

        private void ApplyTheme()
        {
            var colors = ThemeManager.Colors;
            if (colors == null) return;

            bool isDark = ThemeManager.IsDarkTheme;

            // 同步 Page 级 XAML 资源（主题字典被 Page.Resources 遮蔽）
            this.Resources["ForegroundBrush"] = colors.ForegroundBrush;
            this.Resources["MutedForegroundBrush"] = colors.MutedForegroundBrush;
            this.Resources["SeparatorBrush"] = colors.SeparatorBrush;
            this.Resources["TabActiveBackgroundBrush"] = colors.TabActiveBackground;
            this.Resources["TabInactiveBackgroundBrush"] = colors.TabInactiveBackground;
            this.Resources["TabHoverBackgroundBrush"] = colors.TabHoverBackground;

            // 标签条背景由下层 TitleBarHost 提供，TabBarBorder 不设 Brush，避免整行
            // 参与命中测试；窗口拖拽由标签栏内部右侧的 TitleBarDragArea 负责。
            TabBarBorder.Background = null;
            VerticalTabSidebar.Background = _isVerticalTabs
                ? new SolidColorBrush(Colors.Transparent)
                : colors.ToolbarBackground;
            if (_isVerticalTabs)
            {
                var sidebarGrid = VerticalTabSidebar.Child as Grid;
                if (sidebarGrid != null) sidebarGrid.Background = colors.ToolbarBackground;
            }
            TitleBarHost.Background = colors.ToolbarBackground;
            toolbarControl.ApplySkin(colors, isDark);

            // 垂直侧边栏标题 + 按钮前景色
            VerticalTabTitle.Foreground = colors.ForegroundBrush;
            VerticalNewTabBtn.Foreground = colors.ForegroundBrush;
            VerticalSweptTabsBtn.Foreground = colors.ForegroundBrush;
            VerticalTabToggleBtn.Foreground = colors.ForegroundBrush;
            VerticalTabEmptyText.Foreground = colors.MutedForegroundBrush;
            TabCenterBtn.Foreground = colors.ForegroundBrush;
            HubSplitView.PaneBackground = colors.ToolbarBackground;
            SettingsSplitView.PaneBackground = colors.ToolbarBackground;
            SweptPaneFrame.Background = colors.ToolbarBackground;
            SweptPaneFrame.BorderBrush = colors.SeparatorBrush;
            sweptTabsPane.ApplyTheme();
            FavoritesBar.Background = colors.ToolbarBackground;
            FavoritesBarEmpty.Foreground = colors.MutedForegroundBrush;
            RefreshFavoritesBar();

            hubPane.ApplySkinColors(colors.ForegroundBrush, colors.MutedForegroundBrush, isDark);
            SettingsPaneControl.ApplySkinColors(colors.ToolbarBackground);

            ContentContainer.Background = isDark
                ? new SolidColorBrush(Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B))
                : new SolidColorBrush(Colors.White);

            FindBar.Background = colors.ToolbarBackground;
            FindBar.BorderBrush = colors.MutedForegroundBrush;
            FindResultText.Foreground = colors.MutedForegroundBrush;
            FindPrevBtn.Foreground = colors.ForegroundBrush;
            FindNextBtn.Foreground = colors.ForegroundBrush;
            FindCloseBtn.Foreground = colors.ForegroundBrush;

            // 标签页快速切换浮层：与工具栏/查找栏同主题；打开时重建列表以应用新文字色
            if (_quickSwitchPanel != null)
            {
                _quickSwitchPanel.Background = colors.ToolbarBackground;
                _quickSwitchPanel.BorderBrush = colors.MutedForegroundBrush;
                _quickSwitchOverlay.Background = new SolidColorBrush(Color.FromArgb(
                    isDark ? (byte)0x50 : (byte)0x1E, 0, 0, 0));
                _quickSwitchGlyph.Foreground = colors.MutedForegroundBrush;
                _quickSwitchBox.Foreground = colors.ForegroundBrush;
                _quickSwitchSeparator.Background = colors.SeparatorBrush;
                _quickSwitchHint.Foreground = colors.MutedForegroundBrush;
                _quickSwitchEmpty.Foreground = colors.MutedForegroundBrush;
                if (_isQuickSwitchOpen)
                    RebuildQuickSwitchList(_quickSwitchBox.Text);
            }

            ApplyPreviewStripTheme();

            // 朗读控制浮层：亚克力背景 + 主题配色（与工具栏一致）
            ReadAloudBar.Background = colors.ToolbarBackground;
            ReadAloudBar.BorderBrush = colors.MutedForegroundBrush;
            ReadAloudIcon.Foreground = colors.MutedForegroundBrush;
            ReadAloudLabel.Foreground = colors.ForegroundBrush;
            ReadAloudPauseBtn.Foreground = colors.ForegroundBrush;
            ReadAloudStopBtn.Foreground = colors.ForegroundBrush;
            ReadAloudCloseBtn.Foreground = colors.ForegroundBrush;

            downloadBarControl.ApplyTheme(colors.ToolbarBackground, colors.ForegroundBrush,
                colors.MutedForegroundBrush, colors.AccentBrush, isDark);

            _tabManager?.UpdateTheme(colors);

            ThemeManager.UpdateTitleBarColors();
            if (_appWindow != null && PlatformCompat.HasAppWindow)
                AppWindowCompat.ApplyChrome(_appWindow, isDark, extendContentIntoTitleBar: false);
            UpdateTabLayout();
        }

        // ---- 工具栏事件 ----
        private async void ToolbarControl_UrlSubmitted(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;

            // 本地 EPUB/PDF：地址栏输入 file:/// 或 Windows 路径时直接进入阅读器，
            // 不能交给引擎当普通网址导航（EdgeHTML 会拼成 https://，WebView2 无阅读器）。
            if (DocumentOpenService.IsLocalDocumentSource(url))
            {
                await OpenLocalDocumentAsync(url);
                return;
            }

            if (_tabManager.CurrentTab != null)
            {
                // 历史由 TabManager.UrlChanged 统一记录（占位标题 + TitleChanged 修正），此处不重复添加
                await _tabManager.CurrentTab.NavigateAsync(url);
                SetFocusToCurrentTabContent();
            }
        }

        private async void ToolbarControl_BackRequested() { if (_tabManager.CurrentTab?.CanGoBack == true) { await _tabManager.CurrentTab.GoBackAsync(); SetFocusToCurrentTabContent(); } }
        private async void ToolbarControl_ForwardRequested() { if (_tabManager.CurrentTab?.CanGoForward == true) { await _tabManager.CurrentTab.GoForwardAsync(); SetFocusToCurrentTabContent(); } }
        private async void ToolbarControl_RefreshRequested() { await ReloadCurrentTabAsync(); SetFocusToCurrentTabContent(); }

        /// <summary>刷新当前标签；懒恢复标签尚未导航时直接加载其会话地址。</summary>
        private async Task ReloadCurrentTabAsync()
        {
            var current = _tabManager.CurrentTab;
            if (current == null) return;
            var viewItem = _tabManager.Tabs.FirstOrDefault(v => v.Tab == current);
            if (viewItem != null) await _tabManager.ReloadTabAsync(viewItem);
            else await current.RefreshAsync();
        }

        private void ToolbarControl_AddFavoriteClicked()
        {
            if (_tabManager.CurrentTab == null || string.IsNullOrEmpty(_tabManager.CurrentTab.CurrentUrl)) return;
            toolbarControl.ShowFavoriteEditor(
                _tabManager.CurrentTab.Title,
                _tabManager.CurrentTab.CurrentUrl,
                _tabManager.CurrentTab.FaviconUri);
        }

        private async void ToolbarControl_CaptureClicked()
        {
            if (!IsFocusedWindow()) return;
            await WebCaptureCurrentAsync();
        }

        private void ToolbarControl_HubClicked()
        {
            SetTabPreviewStripOpen(false);
            HubSplitView.IsPaneOpen = !HubSplitView.IsPaneOpen;
            if (HubSplitView.IsPaneOpen) hubPane.RefreshCurrentSection();
        }

        private void ToolbarControl_MenuClicked()
        {
            var menu = _menuManager.BuildMenu();

            // 垂直标签栏切换（实验功能）
            menu.Items.Add(new MenuFlyoutSeparator());
            var verticalTabItem = new MenuFlyoutItem
            {
                Text = VerticalTabSidebar.Visibility == Visibility.Visible ? "切换到水平标签栏" : "切换到垂直标签栏",
                Icon = new FontIcon { Glyph = "\xE8A0", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            verticalTabItem.Click += (_, _) => ToggleVerticalTabs();
            menu.Items.Add(verticalTabItem);

            toolbarControl.ShowMenu(menu);
        }

        private bool _isVerticalTabs;

        /// <summary>
        /// 主窗口/CoreWindow 原生窗口没有 AppWindow，需要显式注册 Window.SetTitleBar 拖拽区。
        /// 水平标签模式只注册标签栏右侧空白，避免系统把标签本体当成标题栏而抢占标签拖出；
        /// 垂直标签模式标签栏隐藏，改用顶部背景层的拖拽区。
        /// </summary>
        private void ApplyTitleBarDragArea()
        {
            if (_appWindow != null) return;   // AppWindow 副窗口使用系统标题栏拖拽
            var dragArea = _isVerticalTabs ? TitleBarHostDragArea : TitleBarDragArea;
            WindowChrome.ApplyLegacy(dragArea, ThemeManager.IsDarkTheme);
        }

        private async void ToggleVerticalTabs()
        {
            _isVerticalTabs = !_isVerticalTabs;
            await Services.SettingsManager.SetAsync("VerticalTabs", _isVerticalTabs.ToString());
            ApplyVerticalTabs();
            ApplyTheme(); // 刷新垂直/水平模式的背景配色
        }

        private void ApplyVerticalTabs()
        {
            if (_isVerticalTabs)
            {
                TabBarBorder.Visibility = Visibility.Collapsed;
                VerticalTabSidebar.Visibility = Visibility.Visible;
                while (TabBarPanel.Children.Count > 0)
                {
                    var child = TabBarPanel.Children[0] as Border;
                    TabBarPanel.Children.RemoveAt(0);
                    if (child != null) ApplyVerticalTabStyle(child);
                    VerticalTabPanel.Children.Add(child);
                }
                _dragManager?.SetTargetPanel(VerticalTabPanel);
                _dragManager!.IsVertical = true;
                if (_isPreviewStripOpen)
                {
                    // 垂直模式没有横向标签条可对齐，预览卡按侧边栏宽度重建
                    TabPreviewScrollViewer.Margin = new Thickness(0);
                    RebuildTabPreviewStrip();
                }
            }
            else
            {
                VerticalTabSidebar.Visibility = Visibility.Collapsed;
                TabBarBorder.Visibility = Visibility.Visible;
                while (VerticalTabPanel.Children.Count > 0)
                {
                    var child = VerticalTabPanel.Children[0] as Border;
                    VerticalTabPanel.Children.RemoveAt(0);
                    if (child != null) ApplyHorizontalTabStyle(child);
                    TabBarPanel.Children.Add(child);
                }
                _dragManager?.SetTargetPanel(TabBarPanel);
                _dragManager!.IsVertical = false;
                UpdateTabLayout();
                if (_isPreviewStripOpen)
                {
                    RebuildTabPreviewStrip();
                    _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, AlignPreviewStripToTabs);
                }
            }
            if (_isLoaded) ApplyTitleBarDragArea();
            UpdatePaneWidths();
        }

        /// <summary>将标签 Border 从水平样式调整为垂直样式：宽填满、高固定 36px、底部分隔线、左侧 3px 活动强调条</summary>
        private static void ApplyVerticalTabStyle(Border border)
        {
            border.Width = Double.NaN;          // 清除固定宽度，允许拉伸
            border.MinWidth = 0;
            border.MaxWidth = Double.PositiveInfinity;
            border.Height = 36;
            border.HorizontalAlignment = HorizontalAlignment.Stretch;
            border.VerticalAlignment = VerticalAlignment.Top;
            border.BorderThickness = new Thickness(0, 0, 0, 1);  // 底部分隔线替代右侧
            border.Margin = new Thickness(0);

            var accent = GetTabAccentBar(border);
            if (accent != null)
            {
                accent.Width = 3;
                accent.Height = Double.NaN;
                accent.HorizontalAlignment = HorizontalAlignment.Left;
                accent.VerticalAlignment = VerticalAlignment.Stretch;
            }
        }

        /// <summary>将标签 Border 恢复为水平样式：固定宽度 160px（由 LayoutManager 重算）、高 32px、右侧分隔线、顶部 2px 强调条</summary>
        private static void ApplyHorizontalTabStyle(Border border)
        {
            border.Width = LayoutManager.MaxTabWidth;
            border.MinWidth = LayoutManager.MinTabWidth;
            border.MaxWidth = LayoutManager.MaxTabWidth;
            border.Height = 32;
            border.HorizontalAlignment = HorizontalAlignment.Left;
            border.VerticalAlignment = VerticalAlignment.Stretch;
            border.BorderThickness = new Thickness(0, 0, 1, 0);  // 右侧分隔线
            border.Margin = new Thickness(0);

            var accent = GetTabAccentBar(border);
            if (accent != null)
            {
                accent.Width = Double.NaN;
                accent.Height = 2;
                accent.HorizontalAlignment = HorizontalAlignment.Stretch;
                accent.VerticalAlignment = VerticalAlignment.Top;
            }
        }

        /// <summary>标签根 Grid 的最后一个子元素是活动强调条（见 TabManager.BuildTabUI）</summary>
        private static Border? GetTabAccentBar(Border border)
        {
            var root = border.Child as Grid;
            if (root == null || root.Children.Count == 0) return null;
            return root.Children[root.Children.Count - 1] as Border;
        }

        private void VerticalTabToggleBtn_Click(object sender, RoutedEventArgs e)
        {
            ToggleVerticalTabs();
        }

        private async void VerticalNewTabBtn_Click(object sender, RoutedEventArgs e)
        {
            await _tabManager.CreateTabAsync(_defaultEngine, "about:blank");
        }

        private void UpdateStarButton() => UpdateStarButton(false);

        /// <summary>
        /// allowPop 仅在收藏集合发生变化时传 true：导航到已收藏页面只更新星标，
        /// 不应播放“收藏成功”的弹跳。
        /// </summary>
        private void UpdateStarButton(bool allowPop)
        {
            if (_tabManager.CurrentTab != null)
            {
                var viewItem = _tabManager.Tabs.FirstOrDefault(v => v.Tab == _tabManager.CurrentTab);
                string url = !string.IsNullOrEmpty(_tabManager.CurrentTab.CurrentUrl)
                    ? _tabManager.CurrentTab.CurrentUrl
                    : (viewItem?.FallbackUrl ?? "");
                toolbarControl.UpdateFavoriteButton(FavoritesManager.Instance.ContainsUrl(url), allowPop);
            }
        }

        // ---- 引擎切换 ----
        private async void ToolbarControl_EngineSwitched(EngineType newEngine)
        {
            if (newEngine == EngineType.WebView2 && !WebView2Runtime.IsAvailable)
            {
                // 显式切换引擎：每次都给出安装提示，避免用户以为点击没反应
                WebView2Runtime.NotifyMissing(force: true);
                toolbarControl.SetEngine(EngineType.EdgeHtml);
                NotificationService.ShowToast("无法切换引擎", "WebView2 运行时未安装");
                return;
            }

            try
            {
                if (_tabManager.CurrentTab == null || _tabManager.CurrentTab.Engine == newEngine) return;

                var viewItem = _tabManager.Tabs.FirstOrDefault(v => v.Tab == _tabManager.CurrentTab);
                if (viewItem == null) return;

                string currentUrl = !string.IsNullOrEmpty(_tabManager.CurrentTab.CurrentUrl)
                    ? _tabManager.CurrentTab.CurrentUrl
                    : (viewItem.FallbackUrl ?? "");

                // 新标签页地址是引擎特有的（EdgeHTML 用 ms-appx-web，WebView2 用
                // contentcache.local）：切换引擎时重置为 about:blank，由新引擎加载自己的主页
                if (ToolbarControl.IsNtpUrl(currentUrl))
                    currentUrl = "about:blank";

                _isEngineSwitching = true;

                await _tabManager.CloseTabAsync(viewItem, false);

                await _tabManager.CreateTabAsync(newEngine, currentUrl);

                SetFocusToCurrentTabContent();

                Debug.WriteLine($"[EngineSwitch] 切换到 {newEngine} 成功");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"引擎切换失败: {ex}");
                var switchErrorDialog = new ContentDialog
                {
                    Title = "引擎切换失败",
                    Content = ex.Message,
                    CloseButtonText = "确定"
                };
                PlatformCompat.SetDialogRoot(switchErrorDialog, this);
                await switchErrorDialog.ShowAsync();
            }
            finally
            {
                _isEngineSwitching = false;
            }
        }

        // ---- 设置变化 ----
        private async void OnSettingChanged(string key, string newValue)
        {
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                switch (key)
                {
                    case "AskBeforeDownload":
                        _downloadCoordinator?.UpdateAskSetting(newValue == "True" || newValue == "true");
                        break;
                    case "DefaultEngine":
                        _defaultEngine = (newValue == "WebView2") ? EngineType.WebView2 : EngineType.EdgeHtml;
                        break;
                    case "DownloadFolder":
                    case "DownloadFolderToken":
                        // 路径和 FAL token 分开保存；任一变化都按缓存中的完整组合重建，
                        // 否则只带路径会把浏览选择得到的目录访问权限清掉。
                        DownloadManager.SetCustomDownloadPath(
                            SettingsManager.GetCached("DownloadFolder") ?? "",
                            SettingsManager.GetCached("DownloadFolderToken"));
                        break;
                    case "ShowFavoritesBar":
                        ShowFavoritesBar(newValue == "True" || newValue == "true");
                        break;
                    case "SwipeNavigationEnabled":
                        {
                            bool enabled = newValue == "True" || newValue == "true";
                            _hostSwipeDetector.Reset();
                            foreach (var item in _tabManager.Tabs)
                            {
                                if (item.Tab != null)
                                    _ = item.Tab.ExecuteScriptAsync(
                                        PageGestureBridge.BuildSwipeEnabledScript(enabled));
                            }
                        }
                        break;
                    case "DoNotTrack":
                        {
                            bool dnt = newValue == "True" || newValue == "true";
                            // 只更新已初始化的 WebView2；懒恢复标签保持未初始化，
                            // 首次激活时 EnsureInitializedAsync 会读取当前设置。
                            foreach (var item in _tabManager.Tabs)
                            {
                                if (item.Tab is WebView2Tab wv2)
                                    wv2.SetDoNotTrack(dnt);
                            }
                        }
                        break;
                }
            });
        }

        // ---- 收藏夹栏(参考规范 §6.1)----
        private void OnFavoritesChanged(object? sender, EventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                RefreshFavoritesBar();
                UpdateStarButton(true);
                if (HubSplitView.IsPaneOpen) hubPane.RefreshFavorites();
            });
        }

        private void ShowFavoritesBar(bool visible)
        {
            _favoritesBarVisible = visible;
            if (FavoritesBar == null) return;

            // 启动阶段直接到位；之后用户切换设置时播放高度 + 淡入淡出。
            if (_suppressFavoritesBarAnimation)
            {
                FavoritesBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                FavoritesBar.Height = 44;
                FavoritesBar.Opacity = 1;
                return;
            }
            AnimateFavoritesBar(visible);
        }

        /// <summary>
        /// 收藏夹栏展开/收起：高度 0↔44 + 透明度，180ms。
        /// 快速连点时以当前实际高度为新基准，避免跳回旧值。
        /// </summary>
        private void AnimateFavoritesBar(bool show)
        {
            bool wasVisible = FavoritesBar.Visibility == Visibility.Visible;
            double current = wasVisible ? FavoritesBar.ActualHeight : 0;
            double currentOpacity = wasVisible ? FavoritesBar.Opacity : 0;

            FavoritesBar.Height = current;
            var previous = _favoritesBarStoryboard;
            _favoritesBarStoryboard = null;
            previous?.Stop();

            if (show && !wasVisible)
            {
                FavoritesBar.Visibility = Visibility.Visible;
                FavoritesBar.Height = 0;
                current = 0;
                currentOpacity = 0;
            }

            double target = show ? 44 : 0;
            if (!_uiSettings.AnimationsEnabled || Math.Abs(current - target) < 0.5)
            {
                FinishFavoritesBarAnimation(show);
                return;
            }

            var sb = new Storyboard();
            var height = new DoubleAnimation
            {
                From = current,
                To = target,
                Duration = TimeSpan.FromMilliseconds(show ? 180 : 140),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(height, FavoritesBar);
            Storyboard.SetTargetProperty(height, "Height");

            var fade = new DoubleAnimation
            {
                From = currentOpacity,
                To = show ? 1 : 0,
                Duration = TimeSpan.FromMilliseconds(show ? 180 : 120),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(fade, FavoritesBar);
            Storyboard.SetTargetProperty(fade, "Opacity");

            sb.Children.Add(height);
            sb.Children.Add(fade);
            sb.Completed += (s, e) =>
            {
                // 旧动画的 Completed 不能把新动画的状态收掉
                if (!ReferenceEquals(_favoritesBarStoryboard, sb)) return;
                FinishFavoritesBarAnimation(show);
            };
            _favoritesBarStoryboard = sb;

            try { sb.Begin(); }
            catch { FinishFavoritesBarAnimation(show); }
        }

        private void FinishFavoritesBarAnimation(bool show)
        {
            _favoritesBarStoryboard = null;
            FavoritesBar.Height = 44;
            FavoritesBar.Opacity = 1;
            FavoritesBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshFavoritesBar()
        {
            if (FavoritesBarPanel == null) return;
            FavoritesBarPanel.Children.Clear();

            var manager = FavoritesManager.Instance;
            var rootFolders = manager.GetFolders(null).ToList();
            var rootItems = manager.GetItems(null).ToList();

            foreach (var folder in rootFolders)
                FavoritesBarPanel.Children.Add(CreateFavoriteFolderBarButton(folder));
            foreach (var fav in rootItems)
                FavoritesBarPanel.Children.Add(CreateFavoriteBarButton(fav));

            FavoritesBarEmpty.Visibility = rootFolders.Count == 0 && rootItems.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            UpdateFavoritesBarScrollButtons();
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Low, UpdateFavoritesBarScrollButtons);
        }

        private Button CreateFavoriteBarButton(FavoriteItem fav)
        {
            var iconHost = new Grid
            {
                Width = 16,
                Height = 16,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var star = new FontIcon
            {
                Glyph = "\uE734",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 12,
                Foreground = new SolidColorBrush(Colors.Gold),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var favicon = new Image
            {
                Width = 16,
                Height = 16,
                Stretch = Stretch.UniformToFill,
                Visibility = Visibility.Collapsed
            };
            favicon.ImageFailed += (s, args) =>
            {
                favicon.Visibility = Visibility.Collapsed;
                star.Visibility = Visibility.Visible;
            };
            iconHost.Children.Add(star);
            iconHost.Children.Add(favicon);
            ApplyFavicon(fav.FaviconUrl, star, favicon);

            var title = new TextBlock
            {
                Text = fav.Title ?? fav.Url,
                FontSize = 13,
                MaxWidth = 110,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = ThemeManager.Colors.ForegroundBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(iconHost);
            stack.Children.Add(title);
            var btn = new Button
            {
                Content = stack,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(0, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            btn.Click += (s, args) => NavigateFromFavoritesBar(fav.Url);
            AutomationProperties.SetName(btn, $"打开收藏：{fav.Title ?? fav.Url}");
            btn.RightTapped += (s, args) =>
            {
                var menu = new MenuFlyout();

                var openItem = new MenuFlyoutItem { Text = "打开" };
                openItem.Click += (_, _) => NavigateFromFavoritesBar(fav.Url);
                menu.Items.Add(openItem);

                var openNewTabItem = new MenuFlyoutItem { Text = "在新标签页中打开" };
                openNewTabItem.Click += (_, _) => _ = _tabManager.CreateTabAsync(_defaultEngine, fav.Url);
                menu.Items.Add(openNewTabItem);

                var copyItem = new MenuFlyoutItem { Text = "复制链接" };
                copyItem.Click += (_, _) => CopyFavoriteLink(fav.Url);
                menu.Items.Add(copyItem);

                menu.Items.Add(new MenuFlyoutSeparator());

                var renameItem = new MenuFlyoutItem { Text = "重命名" };
                renameItem.Click += async (_, _) =>
                {
                    string? name = await PromptFavoriteTextAsync("重命名书签", "名称", fav.Title);
                    if (name != null) await FavoritesManager.Instance.RenameAsync(fav, name);
                };
                menu.Items.Add(renameItem);

                var moveMenu = new MenuFlyoutSubItem { Text = "移动到文件夹" };
                PopulateFavoriteMoveMenu(moveMenu, folderId => _ = FavoritesManager.Instance.MoveItemAsync(fav, folderId));
                menu.Items.Add(moveMenu);

                menu.Items.Add(new MenuFlyoutSeparator());

                var manager = FavoritesManager.Instance;
                var moveUp = new MenuFlyoutItem { Text = "上移", IsEnabled = manager.CanReorderItem(fav, -1) };
                moveUp.Click += async (_, _) => await manager.ReorderItemAsync(fav, -1);
                menu.Items.Add(moveUp);

                var moveDown = new MenuFlyoutItem { Text = "下移", IsEnabled = manager.CanReorderItem(fav, 1) };
                moveDown.Click += async (_, _) => await manager.ReorderItemAsync(fav, 1);
                menu.Items.Add(moveDown);

                menu.Items.Add(new MenuFlyoutSeparator());

                var removeItem = new MenuFlyoutItem { Text = "从收藏夹移除" };
                removeItem.Click += (_, _) => _ = FavoritesManager.Instance.RemoveAsync(fav);
                menu.Items.Add(removeItem);

                menu.ShowAt(btn, args.GetPosition(btn));
                args.Handled = true;
            };
            return btn;
        }

        private static void ApplyFavicon(string? faviconUrl, FontIcon fallback, Image target)
        {
            if (string.IsNullOrWhiteSpace(faviconUrl)) return;
            try
            {
                target.Source = new BitmapImage(new Uri(faviconUrl));
                target.Visibility = Visibility.Visible;
                fallback.Visibility = Visibility.Collapsed;
            }
            catch
            {
                target.Visibility = Visibility.Collapsed;
                fallback.Visibility = Visibility.Visible;
            }
        }

        private static void CopyFavoriteLink(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            var dataPackage = new DataPackage();
            dataPackage.SetText(url);
            Clipboard.SetContent(dataPackage);
        }

        private async Task<string?> PromptFavoriteTextAsync(string title, string label, string? initial)
        {
            var box = new TextBox { Text = initial ?? "", Header = label };
            var dialog = new ContentDialog
            {
                Title = title,
                Content = box,
                PrimaryButtonText = "确定",
                CloseButtonText = "取消"
            };
            PlatformCompat.SetDialogRoot(dialog, this);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
            string? text = box.Text?.Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        private void PopulateFavoriteMoveMenu(MenuFlyoutSubItem moveMenu, Action<int?> onMove,
            FavoriteFolder? movingFolder = null)
        {
            var manager = FavoritesManager.Instance;
            var rootItem = new MenuFlyoutItem { Text = "收藏夹（根目录）" };
            rootItem.Click += (_, _) => onMove(null);
            moveMenu.Items.Add(rootItem);

            var folders = manager.Folders
                .Where(f => movingFolder == null || manager.CanMoveFolder(movingFolder, f.Id))
                .OrderBy(f => manager.GetFolderPath(f.Id), StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            if (folders.Count == 0) return;

            moveMenu.Items.Add(new MenuFlyoutSeparator());
            foreach (var folder in folders)
            {
                int id = folder.Id;
                string path = manager.GetFolderPath(id);
                var item = new MenuFlyoutItem { Text = string.IsNullOrEmpty(path) ? folder.Name : path };
                item.Click += (_, _) => onMove(id);
                moveMenu.Items.Add(item);
            }
        }

        private Button CreateFavoriteFolderBarButton(FavoriteFolder folder)
        {
            var icon = new FontIcon
            {
                Glyph = "\uE8B7",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 12,
                Foreground = ThemeManager.Colors.ForegroundBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            var title = new TextBlock
            {
                Text = folder.Name ?? "",
                FontSize = 13,
                MaxWidth = 110,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = ThemeManager.Colors.ForegroundBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            var chevron = new FontIcon
            {
                Glyph = "\uE70D",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 8,
                Foreground = ThemeManager.Colors.MutedForegroundBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0)
            };
            var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(icon);
            stack.Children.Add(title);
            stack.Children.Add(chevron);

            var btn = new Button
            {
                Content = stack,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(0, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            var flyout = new MenuFlyout();
            AddFavoriteFolderOpenAllItems(flyout.Items, folder.Id);
            flyout.Items.Add(new MenuFlyoutSeparator());
            PopulateFavoriteFolderFlyout(flyout.Items, folder.Id);
            AutomationProperties.SetName(btn, $"收藏夹文件夹：{folder.Name ?? "未命名文件夹"}");
            btn.Flyout = flyout;

            btn.RightTapped += async (s, args) =>
            {
                var menu = new MenuFlyout();
                AddFavoriteFolderOpenAllItems(menu.Items, folder.Id);
                menu.Items.Add(new MenuFlyoutSeparator());

                var renameItem = new MenuFlyoutItem { Text = "重命名" };
                renameItem.Click += async (_, _) =>
                {
                    string? name = await PromptFavoriteTextAsync("重命名文件夹", "名称", folder.Name);
                    if (name != null) await FavoritesManager.Instance.RenameFolderAsync(folder, name);
                };
                menu.Items.Add(renameItem);

                var moveMenu = new MenuFlyoutSubItem { Text = "移动到文件夹" };
                PopulateFavoriteMoveMenu(moveMenu,
                    parentId => _ = FavoritesManager.Instance.MoveFolderAsync(folder, parentId), folder);
                menu.Items.Add(moveMenu);

                var manager = FavoritesManager.Instance;
                var moveUp = new MenuFlyoutItem { Text = "上移", IsEnabled = manager.CanReorderFolder(folder, -1) };
                moveUp.Click += async (_, _) => await manager.ReorderFolderAsync(folder, -1);
                menu.Items.Add(moveUp);

                var moveDown = new MenuFlyoutItem { Text = "下移", IsEnabled = manager.CanReorderFolder(folder, 1) };
                moveDown.Click += async (_, _) => await manager.ReorderFolderAsync(folder, 1);
                menu.Items.Add(moveDown);

                menu.Items.Add(new MenuFlyoutSeparator());

                var deleteItem = new MenuFlyoutItem { Text = "删除文件夹" };
                deleteItem.Click += async (_, _) =>
                {
                    var dialog = new ContentDialog
                    {
                        Title = "删除文件夹",
                        Content = $"将删除“{folder.Name}”及其中的所有子文件夹和书签，是否继续？",
                        PrimaryButtonText = "删除",
                        CloseButtonText = "取消"
                    };
                    PlatformCompat.SetDialogRoot(dialog, this);
                    if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                        await FavoritesManager.Instance.DeleteFolderAsync(folder);
                };
                menu.Items.Add(deleteItem);

                menu.ShowAt(btn, args.GetPosition(btn));
                args.Handled = true;
            };

            return btn;
        }

        private void AddFavoriteFolderOpenAllItems(IList<MenuFlyoutItemBase> items, int folderId)
        {
            var openAll = new MenuFlyoutItem { Text = "打开全部" };
            openAll.Click += async (_, _) => await OpenFavoriteFolderInTabsAsync(folderId);
            items.Add(openAll);

            var openAllNew = new MenuFlyoutItem { Text = "在新窗口打开全部" };
            openAllNew.Click += async (_, _) => await OpenFavoriteFolderInNewWindowAsync(folderId);
            items.Add(openAllNew);
        }

        private void PopulateFavoriteFolderFlyout(IList<MenuFlyoutItemBase> items, int? parentId)
        {
            var manager = FavoritesManager.Instance;
            var folders = manager.GetFolders(parentId).ToList();
            var favs = manager.GetItems(parentId).ToList();

            if (folders.Count == 0 && favs.Count == 0)
            {
                items.Add(new MenuFlyoutItem { Text = "（空文件夹）", IsEnabled = false });
                return;
            }

            foreach (var sub in folders)
            {
                var subItem = new MenuFlyoutSubItem { Text = sub.Name };
                AddFavoriteFolderOpenAllItems(subItem.Items, sub.Id);
                subItem.Items.Add(new MenuFlyoutSeparator());
                PopulateFavoriteFolderFlyout(subItem.Items, sub.Id);
                items.Add(subItem);
            }
            foreach (var fav in favs)
            {
                var item = new MenuFlyoutItem { Text = fav.Title ?? fav.Url };
                item.Click += (_, _) => NavigateFromFavoritesBar(fav.Url);
                items.Add(item);
            }
        }

        private List<string> GetFavoriteFolderUrls(int folderId)
            => FavoritesManager.Instance.GetItemsRecursive(folderId)
                .Select(f => f.Url)
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .ToList();

        private Task OpenFavoriteFolderInTabsAsync(int folderId)
            => OpenUrlsInTabsAsync(GetFavoriteFolderUrls(folderId));

        private Task OpenFavoriteFolderInNewWindowAsync(int folderId)
            => OpenUrlsInNewWindowAsync(GetFavoriteFolderUrls(folderId));

        private async Task OpenUrlsInTabsAsync(IList<string> urls)
        {
            if (urls == null || urls.Count == 0)
            {
                NotificationService.ShowToast("打开全部", "该文件夹中没有可打开的网页");
                return;
            }
            if (!await ConfirmOpenManyAsync(urls.Count)) return;

            HubSplitView.IsPaneOpen = false;
            foreach (var url in urls)
                await _tabManager.CreateTabAsync(_defaultEngine, url);
        }

        private async Task OpenUrlsInNewWindowAsync(IList<string> urls)
        {
            if (urls == null || urls.Count == 0)
            {
                NotificationService.ShowToast("打开全部", "该文件夹中没有可打开的网页");
                return;
            }
            if (!await ConfirmOpenManyAsync(urls.Count)) return;

            HubSplitView.IsPaneOpen = false;
            bool opened = await WindowManager.OpenNewWindowWithUrlsAsync(_defaultEngine, urls);
            if (!opened)
                NotificationService.ShowToast("打开全部", "无法创建新窗口");
        }

        private async Task<bool> ConfirmOpenManyAsync(int count)
        {
            if (count <= 10) return true;
            var dialog = new ContentDialog
            {
                Title = "打开全部",
                Content = $"将打开 {count} 个标签页，是否继续？",
                PrimaryButtonText = "打开",
                CloseButtonText = "取消"
            };
            PlatformCompat.SetDialogRoot(dialog, this);
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }

        // ---- 收藏栏溢出滚动 ----

        private void FavoritesBarScrollLeftBtn_Click(object sender, RoutedEventArgs e)
            => ScrollFavoritesBar(-1);

        private void FavoritesBarScrollRightBtn_Click(object sender, RoutedEventArgs e)
            => ScrollFavoritesBar(1);

        private void ScrollFavoritesBar(int direction)
        {
            if (FavoritesBarScrollViewer == null) return;
            double step = Math.Max(160, FavoritesBarScrollViewer.ViewportWidth * 0.75);
            double target = FavoritesBarScrollViewer.HorizontalOffset + direction * step;
            FavoritesBarScrollViewer.ChangeView(target, null, null, false);
        }

        private void FavoritesBarScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
            => UpdateFavoritesBarScrollButtons();

        private void FavoritesBarScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
            => UpdateFavoritesBarScrollButtons();

        private void FavoritesBarPanel_SizeChanged(object sender, SizeChangedEventArgs e)
            => UpdateFavoritesBarScrollButtons();

        private void UpdateFavoritesBarScrollButtons()
        {
            if (FavoritesBarScrollViewer == null ||
                FavoritesBarScrollLeftBtn == null || FavoritesBarScrollRightBtn == null)
                return;

            double scrollable = FavoritesBarScrollViewer.ScrollableWidth;
            double offset = FavoritesBarScrollViewer.HorizontalOffset;
            bool hasOverflow = scrollable > 1;

            FavoritesBarScrollLeftBtn.Visibility = hasOverflow && offset > 1
                ? Visibility.Visible : Visibility.Collapsed;
            FavoritesBarScrollRightBtn.Visibility = hasOverflow && offset < scrollable - 1
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void NavigateFromFavoritesBar(string url)
        {
            if (FavoritesBar != null)
                _ = _tabManager.CurrentTab?.NavigateAsync(url);
        }

        // ---- 下载事件 ----
        private void OnDownloadStarted(DownloadItem item)
        {
            // 多窗口：让下载发起时处于前台的窗口显示提示条，避免每个窗口都弹一条。
            if (WindowManager.ActiveSlot != _sessionSlot) return;
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                downloadBarControl.ShowFor(item);
                UpdateReadAloudBarPosition();
            });
        }

        private void OnDownloadProgress(DownloadItem item) =>
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                hubPane.UpdateDownloadItem(item);
                downloadBarControl.UpdateDownload(item);
            });

        private void OnDownloadStatusChanged(DownloadItem item) =>
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                hubPane.UpdateDownloadItem(item);
                downloadBarControl.UpdateDownload(item);
            });

        private void OnDownloadsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset)
                {
                    downloadBarControl.Reset();
                    UpdateReadAloudBarPosition();
                    return;
                }

                if (e.OldItems == null) return;
                foreach (object oldItem in e.OldItems)
                {
                    if (oldItem is DownloadItem item)
                        downloadBarControl.HideFor(item);
                }
                UpdateReadAloudBarPosition();
            });
        }

        private void DownloadBar_DisplayedChanged(object sender, EventArgs e)
            => UpdateReadAloudBarPosition();

        private void DownloadBar_ItemStateChanged(object sender, EventArgs e)
        {
            if (downloadBarControl.CurrentItem is DownloadItem item)
                hubPane.UpdateDownloadItem(item);
        }

        private void DownloadBar_ViewDownloadsRequested(object sender, EventArgs e)
        {
            SetTabPreviewStripOpen(false);
            HubSplitView.IsPaneOpen = true;
            hubPane.ShowDownloads();
        }

        private void UpdateReadAloudBarPosition()
        {
            // 朗读控制浮层原本距底 20px；下载条出现时上移，避免两层叠在一起。
            ReadAloudBar.Margin = new Thickness(0, 0, 0,
                downloadBarControl.IsDisplayed ? 92 : 20);
        }

        private void UpdateDownloadBarInsets()
        {
            // Hub/设置面板从右侧覆盖内容时，下载条整体左移，保持完整可见。
            double paneWidth = 0;
            if (HubSplitView.IsPaneOpen)
                paneWidth = Math.Max(paneWidth, HubSplitView.OpenPaneLength);
            if (SettingsSplitView.IsPaneOpen)
                paneWidth = Math.Max(paneWidth, SettingsSplitView.OpenPaneLength);

            DownloadBarHost.Margin = new Thickness(0, 0, paneWidth, 12);
        }

        private async void OnRetryDownloadRequested(DownloadItem item)
        {
            // 静态事件会被每个窗口订阅；只让当前窗口执行重试，避免多窗口重复下载。
            if (WindowManager.ActiveSlot != _sessionSlot) return;
            await _downloadCoordinator.RetryDownload(item);
        }

        private async void OnEdgeHtmlDownloadRequested(string url)
        {
            // PDF：EdgeHTML 引擎无法运行 pdf.js 4.x（现代 JS 语法），转开 WebView2 标签由本地查看器渲染。
            // EPUB：epub.min.js/reader.js 均为 ES5，EdgeHTML 可直接内嵌阅读器（ms-appx-web + ms-appdata）。
            if (url?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) == true)
            {
                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal,
                    async () => await _tabManager.CreateTabAsync(EngineType.WebView2, url));
                return;
            }
            if (url?.EndsWith(".epub", StringComparison.OrdinalIgnoreCase) == true)
            {
                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
                {
                    if (!(_tabManager?.CurrentTab is EdgeHtmlTab edgeTab)) return;
                    string filePath = await DocumentOpenService.DownloadAsync(DocumentKind.Epub, url);
                    if (string.IsNullOrEmpty(filePath)) return;
                    await edgeTab.NavigateToEpubReaderAsync(filePath, url, Path.GetFileName(filePath));
                });
                return;
            }
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () => await _downloadCoordinator.HandleEdgeHtmlDownloadRequested(url!));
        }

        // ---- 本地 EPUB/PDF 打开（文件选择器 / 拖放 / 地址栏 file://） ----

        private async Task OpenLocalFilePickerAsync()
        {
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.Downloads,
                    ViewMode = PickerViewMode.List
                };
                picker.FileTypeFilter.Add(".epub");
                picker.FileTypeFilter.Add(".pdf");

                var file = await picker.PickSingleFileAsync();
                if (file == null) return;
                await OpenLocalDocumentAsync(file.Path, file);
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[本地文件] 文件选择器失败: {ex.Message}");
                NotificationService.ShowToast("无法打开文件", ex.Message);
            }
        }

        /// <summary>
        /// 本地文档统一入口：空白/NTP 标签复用当前标签，否则新建标签；
        /// PDF 强制 WebView2（EdgeHTML 无法运行 pdf.js）。
        /// </summary>
        private async Task OpenLocalDocumentAsync(string source, StorageFile? file = null)
        {
            DocumentKind kind = file != null && DocumentOpenService.TryGetDocumentKind(file.Name, out var fileKind)
                ? fileKind
                : (DocumentOpenService.TryGetDocumentKind(source, out var sourceKind) ? sourceKind : DocumentKind.Epub);

            var current = _tabManager?.CurrentTab;
            bool currentIsBlank = current != null
                && (string.IsNullOrEmpty(current.CurrentUrl)
                    || current.CurrentUrl == "about:blank"
                    || ToolbarControl.IsNtpUrl(current.CurrentUrl));
            bool currentEngineOk = kind != DocumentKind.Pdf || current is WebView2Tab;

            if (currentIsBlank && currentEngineOk && current != null)
            {
                bool opened = file != null
                    ? await DocumentOpenService.OpenLocalFileAsync(current, file)
                    : await DocumentOpenService.OpenDocumentAsync(current, source);
                if (!opened) ShowLocalOpenError(string.IsNullOrEmpty(source) ? (file?.Name ?? "") : source);
                else SetFocusToCurrentTabContent();
                return;
            }

            EngineType engine = kind == DocumentKind.Pdf ? EngineType.WebView2 : _defaultEngine;
            var created = await _tabManager!.CreateTabAsync(engine, null);
            bool ok = file != null
                ? await DocumentOpenService.OpenLocalFileAsync(created.Tab, file)
                : await DocumentOpenService.OpenDocumentAsync(created.Tab, source);
            if (!ok) ShowLocalOpenError(string.IsNullOrEmpty(source) ? (file?.Name ?? "") : source);
            else SetFocusToCurrentTabContent();
        }

        private void ShowLocalOpenError(string source)
        {
            Services.Diagnostics.Log($"[本地文件] 打开失败: {source}");
            NotificationService.ShowToast("无法打开文件",
                "请用“打开本地文件…”选择文件，或在系统设置→隐私→文件系统中允许 EdgeRebuild 访问文件。");
        }

        private void RootGrid_DragOver(object sender, DragEventArgs e)
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                e.AcceptedOperation = DataPackageOperation.Copy;
                try
                {
                    e.DragUIOverride.Caption = "打开 EPUB / PDF";
                    e.DragUIOverride.IsCaptionVisible = true;
                    e.DragUIOverride.IsGlyphVisible = true;
                }
                catch { }
            }
        }

        private async void RootGrid_Drop(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            try
            {
                var items = await e.DataView.GetStorageItemsAsync();
                var files = items.OfType<StorageFile>()
                    .Where(f => f.Name.EndsWith(".epub", StringComparison.OrdinalIgnoreCase)
                             || f.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (files.Count == 0)
                {
                    NotificationService.ShowToast("无法打开文件", "仅支持 EPUB 和 PDF");
                    return;
                }
                foreach (var file in files)
                    await OpenLocalDocumentAsync(file.Path, file);
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[本地文件] 拖放打开失败: {ex.Message}");
                NotificationService.ShowToast("无法打开文件", ex.Message);
            }
        }

        // ---- 其他功能方法 ----
        private async Task PrintCurrentPageAsync()
        {
            if (_tabManager.CurrentTab is WebView2Tab wv2 && wv2.CoreWebView2 != null)
                wv2.CoreWebView2.ShowPrintUI(CoreWebView2PrintDialogKind.Browser);
            else if (_tabManager.CurrentTab is EdgeHtmlTab edgeTab)
                await edgeTab.ExecuteScriptAsync("window.print();");
        }

        private void FindOnPage()
        {
            FindBar.Visibility = Visibility.Visible;
            FindBox.Focus(FocusState.Programmatic);
            FindBox.SelectAll();
            _ = RunFindAsync(FindBox.Text, "new");
        }

        // ---- 页内查找（双引擎注入，带高亮/计数/上一下一）----
        private int _findGeneration;

        private async void FindBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _findGeneration++;
            int gen = _findGeneration;
            await Task.Delay(150);
            if (gen != _findGeneration || FindBar.Visibility != Visibility.Visible)
                return;
            _ = RunFindAsync(FindBox.Text, "new");
        }

        private void FindBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            bool shift = CoreWindow.GetForCurrentThread().GetKeyState(VirtualKey.Shift) == CoreVirtualKeyStates.Down;
            if (e.Key == VirtualKey.Enter || e.Key == VirtualKey.Down)
            {
                _ = RunFindAsync(FindBox.Text, shift ? "prev" : "next");
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Up)
            {
                _ = RunFindAsync(FindBox.Text, "prev");
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Escape)
            {
                CloseFindBar();
                e.Handled = true;
            }
        }

        private void FindPrevBtn_Click(object sender, RoutedEventArgs e) => _ = RunFindAsync(FindBox.Text, "prev");

        private void FindNextBtn_Click(object sender, RoutedEventArgs e) => _ = RunFindAsync(FindBox.Text, "next");

        private void FindCloseBtn_Click(object sender, RoutedEventArgs e) => CloseFindBar();

        private async void CloseFindBar()
        {
            FindBar.Visibility = Visibility.Collapsed;
            await RunFindAsync("", "new");
        }

        private async Task RunFindAsync(string query, string mode)
        {
            var tab = _tabManager.CurrentTab;
            if (tab == null) return;
            try
            {
                string result = await tab.ExecuteScriptAsync(BuildFindScript(query ?? "", mode));
                var info = ParseFindResult(result);
                Services.Diagnostics.Log($"[查找] query='{query}' mode={mode} engine={tab.Engine} " +
                    $"result=({(result?.Length ?? -1)}字符) raw={(result == null ? "null" : result.Length > 120 ? result.Substring(0, 120) : result)} " +
                    $"parsed={(info != null ? $"{info.Count}/{info.Index}" : "null")}");
                if (FindBar.Visibility != Visibility.Visible)
                    return;
                FindResultText.Text = (info != null && info.Count > 0) ? $"{info.Index + 1}/{info.Count}" : "0/0";
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[查找] 异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static FindResult? ParseFindResult(string raw) => Services.FindService.ParseFindResult(raw);

        private static string BuildFindScript(string query, string mode) => Services.FindService.BuildFindScript(query, mode);

        private async Task ViewSourceAsync()
        {
            if (_tabManager.CurrentTab is WebView2Tab wv2 && wv2.CoreWebView2 != null)
            {
                try
                {
                    var html = await wv2.CoreWebView2.ExecuteScriptAsync("document.documentElement.outerHTML;");
                    html = html?.Trim('"').Replace("\\\"", "\"").Replace("\\n", "\n").Replace("\\t", "\t");
                    var sourceDialog = new ContentDialog
                    {
                        Title = "页面源代码",
                        Content = new ScrollViewer
                        {
                            Content = new TextBlock
                            {
                                Text = html,
                                FontSize = 10,
                                IsTextSelectionEnabled = true
                            }
                        },
                        PrimaryButtonText = "关闭"
                    };
                    PlatformCompat.SetDialogRoot(sourceDialog, this);
                    await sourceDialog.ShowAsync();
                }
                catch (Exception ex)
                {
                    var sourceErrorDialog = new ContentDialog
                    {
                        Title = "错误",
                        Content = $"获取源代码失败：{ex.Message}",
                        CloseButtonText = "确定"
                    };
                    PlatformCompat.SetDialogRoot(sourceErrorDialog, this);
                    await sourceErrorDialog.ShowAsync();
                }
            }
            else if (_tabManager.CurrentTab is EdgeHtmlTab edge)
            {
                try
                {
                    var html = await edge.ExecuteScriptAsync("document.documentElement.outerHTML;");
                    html = html?.Trim('"').Replace("\\\"", "\"").Replace("\\n", "\n").Replace("\\t", "\t");
                    var sourceDialog = new ContentDialog
                    {
                        Title = "页面源代码",
                        Content = new ScrollViewer
                        {
                            Content = new TextBlock
                            {
                                Text = html,
                                FontSize = 10,
                                IsTextSelectionEnabled = true
                            }
                        },
                        PrimaryButtonText = "关闭"
                    };
                    PlatformCompat.SetDialogRoot(sourceDialog, this);
                    await sourceDialog.ShowAsync();
                }
                catch (Exception ex)
                {
                    var sourceErrorDialog = new ContentDialog
                    {
                        Title = "错误",
                        Content = $"获取源代码失败：{ex.Message}",
                        CloseButtonText = "确定"
                    };
                    PlatformCompat.SetDialogRoot(sourceErrorDialog, this);
                    await sourceErrorDialog.ShowAsync();
                }
            }
            else
            {
                ShowNotImplementedDialog("查看源代码（请切换到 WebView2）");
            }
        }

        private void OpenDevTools()
        {
            if (_tabManager.CurrentTab is WebView2Tab wv2 && wv2.CoreWebView2 != null)
                wv2.CoreWebView2.OpenDevToolsWindow();
            else
                ShowNotImplementedDialog("开发者工具（请切换到 WebView2）");
        }

        private void AdjustZoom(double delta)
        {
            _zoomFactor = Math.Max(0.25, Math.Min(5.0, _zoomFactor + delta));
            // InvariantCulture：zh-CN 环境下浮点会输出 "1,25"，CSS zoom 解析失败
            string z = _zoomFactor.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (_tabManager.CurrentTab is EdgeHtmlTab edgeTab)
                _ = edgeTab.ExecuteScriptAsync($"document.body.style.zoom = '{z}';");
            else if (_tabManager.CurrentTab is WebView2Tab wv2)
                _ = wv2.ExecuteScriptAsync($"document.body.style.zoom = '{z}';");
        }

        private void ResetZoom()
        {
            if (_tabManager.CurrentTab is EdgeHtmlTab edgeTab)
                _ = edgeTab.ExecuteScriptAsync("document.body.style.zoom = '1';");
            else if (_tabManager.CurrentTab is WebView2Tab wv2)
                _ = wv2.ExecuteScriptAsync("document.body.style.zoom = '1';");
            _zoomFactor = 1.0;
        }

        private async void BookmarkAllTabs()
        {
            int count = 0;
            foreach (var item in _tabManager.Tabs)
            {
                string url = !string.IsNullOrEmpty(item.Tab.CurrentUrl)
                    ? item.Tab.CurrentUrl
                    : (item.FallbackUrl ?? "");
                if (!string.IsNullOrEmpty(url) && url != "about:blank" && !FavoritesManager.Instance.ContainsUrl(url))
                {
                    string title = !string.IsNullOrEmpty(item.Tab.Title)
                        ? item.Tab.Title
                        : (!string.IsNullOrEmpty(item.FallbackTitle) ? item.FallbackTitle : url);
                    await FavoritesManager.Instance.AddAsync(title, url, null, item.Tab.FaviconUri);
                    count++;
                }
            }
            UpdateStarButton();
            if (HubSplitView.IsPaneOpen)
                hubPane.RefreshFavorites();
            var bookmarkAllDialog = new ContentDialog
            {
                Title = "完成",
                Content = $"已将 {count} 个标签页加入收藏。",
                CloseButtonText = "确定"
            };
            PlatformCompat.SetDialogRoot(bookmarkAllDialog, this);
            await bookmarkAllDialog.ShowAsync();
        }

        private async Task ClearBrowsingDataAsync()
        {
            await HistoryManager.ClearAsync();
            DownloadManager.ClearCompleted();
            _tabManager.ClearClosedTabs();   // 与 Metro 设置面板语义一致
            await SweptTabManager.ClearAllAsync();
            sweptTabsPane.ClearThumbnailCache();
            if (_isSweptPaneOpen)
                await sweptTabsPane.RefreshAsync();
            if (HubSplitView.IsPaneOpen)
                hubPane.RefreshAll();
            await ClearAllCookiesInternalAsync();
            var clearedDialog = new ContentDialog
            {
                Title = "已清除",
                Content = "浏览数据已清除。",
                CloseButtonText = "确定"
            };
            PlatformCompat.SetDialogRoot(clearedDialog, this);
            await clearedDialog.ShowAsync();
        }

        public async Task ClearAllCookiesInternalAsync()
        {
            foreach (var item in _tabManager.Tabs)
            {
                if (item.Tab is WebView2Tab wv2 && wv2.CoreWebView2 != null)
                {
                    wv2.CoreWebView2.Profile.CookieManager.DeleteAllCookies();
                }
            }
        }

        private void ShowAboutDialog()
        {
            var dialog = new ContentDialog
            {
                Title = "Edge Rebuild",
                Content = "版本 0.2 Alpha\n基于 UWP 的双内核浏览器外壳。",
                CloseButtonText = "确定"
            };
            PlatformCompat.SetDialogRoot(dialog, this);
            _ = dialog.ShowAsync();
        }

        private async void ShowNotImplementedDialog(string feature)
        {
            var dialog = new ContentDialog
            {
                Title = "即将推出",
                Content = $"功能“{feature}”尚未实现。",
                CloseButtonText = "确定"
            };
            PlatformCompat.SetDialogRoot(dialog, this);
            await dialog.ShowAsync();
        }

        private void HubPane_NavigateRequested(string url)
        {
            if (_tabManager.CurrentTab != null)
                _ = _tabManager.CurrentTab.NavigateAsync(url);
            HubSplitView.IsPaneOpen = false;
        }

        private async void HubPane_OpenAllRequested(IList<string> urls)
            => await OpenUrlsInTabsAsync(urls);

        private async void HubPane_OpenAllInNewWindowRequested(IList<string> urls)
            => await OpenUrlsInNewWindowAsync(urls);

        private void HubPane_CloseRequested()
        {
            HubSplitView.IsPaneOpen = false;
            toolbarControl.FocusAddressBarAndClear();
        }

        /// <summary>Esc 关闭当前覆盖层（Hub / 设置），返回是否处理了本次按键。</summary>
        private bool TryCloseOverlay()
        {
            if (HubSplitView.IsPaneOpen)
            {
                HubSplitView.IsPaneOpen = false;
                SetFocusToCurrentTabContent();
                return true;
            }
            if (SettingsSplitView.IsPaneOpen)
            {
                SettingsSplitView.IsPaneOpen = false;
                SetFocusToCurrentTabContent();
                return true;
            }
            return false;
        }

        private void NewTabBtn_Click(object sender, RoutedEventArgs e) => _ = _tabManager.CreateTabAsync(_defaultEngine, "about:blank");

        private void SettingsPane_CloseRequested(object sender, EventArgs e) => SettingsSplitView.IsPaneOpen = false;

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            if (e.Parameter is NewWindowArgs args)
            {
                _pendingUrl = args.Url;
                _pendingUrls = args.Urls;
                _pendingEngine = args.Engine;
                _defaultEngine = args.Engine;
                _appWindow = args.AppWindow;
                _isNewWindow = true;
                _isInPrivate = args.IsInPrivate;
                _pendingSessionSlot = Math.Max(0, args.SessionSlot);
                _restoreSlot = args.RestoreSlot;
                Services.Diagnostics.Log($"[窗口] OnNavigatedTo window=secondary url={args.Url} slot={_pendingSessionSlot} restore={_restoreSlot} thread={Environment.CurrentManagedThreadId} presentation={args.Presentation}");
            }
            else if (e.Parameter is string url)
            {
                // 跳转菜单“新建 InPrivate 窗口”：主窗口以 InPrivate 状态启动，
                // 不恢复会话；普通字符串仍按待打开 URL 处理。
                if (string.Equals(url, "inprivate:", StringComparison.OrdinalIgnoreCase))
                    _isInPrivate = true;
                else
                    _pendingUrl = url;
            }
        }

        private async Task CreateNewTabAndFocusAsync()
        {
            await _tabManager.CreateTabAsync(_defaultEngine, "about:blank");
            toolbarControl.FocusAddressBarAndClear();
        }

        /// 进入/退出 InPrivate 模式（当前窗口内切换，不依赖 AppWindow 子窗口）：
        /// 进入——不写历史、不存会话、新标签页为隐身主页；退出——关闭全部标签，
        /// 相当于结束一次隐身会话。
        private void ToggleInPrivateMode()
        {
            _isInPrivate = !_isInPrivate;
            _tabManager.IsInPrivateWindow = _isInPrivate;
            toolbarControl.InPrivateMode = _isInPrivate;
            hubPane.SuppressHistory = _isInPrivate;
            InPrivateBadge.Visibility = _isInPrivate ? Visibility.Visible : Visibility.Collapsed;
            UpdateSweptTabsAvailability();

            if (_isInPrivate)
            {
                Services.Diagnostics.Log("[InPrivate] 已进入 InPrivate 模式");
            }
            else
            {
                Services.Diagnostics.Log("[InPrivate] 已退出 InPrivate 模式，清除会话标签");
                _tabManager.ClearClosedTabs(notifyJumpList: false);
                _ = ClearInPrivateTabsAsync();
            }
        }

        private async Task ClearInPrivateTabsAsync()
        {
            foreach (var viewItem in _tabManager.Tabs.ToList())
                await _tabManager.CloseTabAsync(viewItem, false);
            // 关闭最后一个标签时 OnTabManagerTabCountChanged(0) 会自动补建一个 about:blank，
            // 这里不要再建，否则退出 InPrivate 后会留下两个标签。
        }
    }

    public class FindResult
    {
        public int Count { get; set; }
        public int Index { get; set; }
    }
}