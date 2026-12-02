using EdgeRebuild.Controls;
using EdgeRebuild.Core;
using EdgeRebuild.Services;
using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Navigation;

namespace EdgeRebuild.Metro
{
    /// <summary>
    /// Metro IE 风格窗口：底部只有标签条 + 地址栏，其余功能收进底部命令栏（Windows 8.1 AppBar
    /// 形态，平时隐藏、右键唤出）；网页空白处右键同样唤出命令栏，链接/图片/选区/输入框右键
    /// 弹出与主窗口一致的完整网页菜单。色板固定（MetroColorPalette），与主窗口皮肤完全隔离；
    /// 快捷键自处理。
    /// </summary>
    public sealed partial class MetroPage : Page
    {
        private EngineType _defaultEngine;
        private object? _appWindow;   // AppWindow（18362+）；object 避免 17763 类型解析失败
        private TabManager _tabManager = null!;
        private TabContextMenuManager _contextMenuManager = null!;
        private int _sessionSlot;
        private bool _webView2MissingNoticePending;
        private bool _gridOpen;
        private bool _commandBarOpen;
        private bool _settingsOpen;
        private bool _favoritesOpen;
        private bool _tabsPanelOpen;
        private Flyout? _tabsPanelFlyout;
        private MetroTabsPanelControl? _tabsPanel;
        private bool _sweptPaneOpen;
        private Flyout? _sweptPaneFlyout;
        private SweptTabsPane? _sweptPane;
        private bool _isFullscreen;
        private bool _isReadingAloud;
        private double _zoomFactor = 1.0;
        private uint? _edgeSwipePointerId;   // A3 底缘上滑手势跟踪
        private double _edgeSwipeStartY;
        private bool _bottomBarHidden;
        private bool _alwaysShowChrome = true;
        private bool _showCircleButtons = true;
        private bool _compactSuggestions;
        private double _bottomBarFullHeight = 90;   // 40px 标签条 + 50px 地址栏
        private readonly Dictionary<IBrowserTab, string> _readerModeUrls = new Dictionary<IBrowserTab, string>();
        private readonly Dictionary<IBrowserTab, string> _readerAvailableUrls = new Dictionary<IBrowserTab, string>();
        private int _readerProbeGeneration;
        private readonly DispatcherTimer _stripRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };

        // EdgeHTML 页面右键 marker 轮询（与 MainPage 同机制：UWP WebView 无控件级右键事件，
        // 页面脚本写入 window.__edgCtxMarker，宿主定时读取；WebView2 走 ContextMenuRequested）
        private readonly DispatcherTimer _ctxPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };

        private bool _shutdownDone;   // 关闭清理幂等标志

        // 修饰键状态：不信任 CoreWindow.GetKeyState（WebView 曾持有焦点时可能读成无修饰键），
        // 由页面 KeyDown/KeyUp 自行维护；焦点在网页内时快捷键走页面桥，不经过这里。
        private bool _ctrlDown;
        private bool _shiftDown;

        // ---- 宿主级触摸板回退（与主窗口一致；页面桥仍是主路径） ----
        private readonly TouchpadSwipeDetector _hostSwipeDetector = new TouchpadSwipeDetector();
        private bool _hostSwipeDiagLogged;
        private bool _hostSwipeDeferLogged;
        private bool _hostSwipeProbeBusy;
        private IBrowserTab? _hostSwipeTab;

        /// <summary>
        /// 显式关闭清理：AppWindow.Closed 时由 WindowManager 直接调用
        /// （窗口销毁后 Unloaded 不一定触发，不能依赖事件）。
        /// </summary>
        public void Shutdown()
        {
            if (_shutdownDone) return;
            _shutdownDone = true;
            Services.Diagnostics.Log("[Metro] Shutdown 执行");
            RunShutdownCore();
        }

        private void RunShutdownCore()
        {
            void Safe(string name, Action action)
            {
                try { action(); }
                catch (Exception ex)
                {
                    Services.Diagnostics.Log($"[Metro关闭] {name} 清理异常: {ex.GetType().Name}: {ex.Message}");
                }
            }
            Safe("轮询定时器", () => { _stripRefreshTimer.Stop(); _ctxPollTimer.Stop(); });
            Safe("宿主滑动事件", () => ContentPanel.PointerWheelChanged -= OnContentPointerWheelChanged);
            Safe("设置事件", () => SettingsManager.SettingChanged -= OnSettingChanged);
            Safe("标签释放", () => _tabManager?.DisposeAll());
        }

        public MetroPage()
        {
            InitializeComponent();
            ContentPanel.PointerWheelChanged += OnContentPointerWheelChanged;
            SettingsManager.SettingChanged += OnSettingChanged;
            CreateTabsPanel();
            CreateSweptPane();

            // AppWindow（同线程）没有 Activated 事件：焦点变化时上报槽位，
            // 让跳转菜单等全局激活能路由到最近使用的 Metro 窗口。
            this.GotFocus += (s, e) => WindowManager.ReportSlotFocus(_sessionSlot);

            // 窗口失活时清除修饰键追踪，防止 Alt+Tab 期间 KeyUp 丢失导致状态错位
            if (Window.Current?.CoreWindow is { } coreWindow)
            {
                coreWindow.Activated += (s, e) =>
                {
                    if (e.WindowActivationState == Windows.UI.Core.CoreWindowActivationState.Deactivated)
                        _ctrlDown = _shiftDown = false;
                };
            }

            _ = LoadChromeSettingAsync();
            // 兜底：若 Unloaded 事件仍会触发（部分销毁路径），幂等标志保证清理只跑一次；
            // 主路径是 WindowManager.Closed → Shutdown()（窗口销毁后 Unloaded 不可靠）
            this.Unloaded += (s, e) => Shutdown();
            _stripRefreshTimer.Tick += (s, e) =>
            {
                _stripRefreshTimer.Stop();
                TabStrip.Refresh(_tabManager.Tabs, FindViewItem(_tabManager.CurrentTab));
            };
            _ctxPollTimer.Tick += CtxPollTimer_Tick;   // R2-2：启停由 SyncCtxPolling 随活动引擎治理
            // AppWindow 模式：标题随标签切换经 _appWindow.Title 同步（见 OnTabChanged）
            Loaded += (s, e) =>
            {
                // 原生视图路径在 Navigate 之后才 Activate，这里补一次标题栏配色
                ApplyTitleBarChrome();
                // FindBar 底边距 = 底部组合条实际高度（避免与布局常量硬编码耦合）
                FindBar.Margin = new Thickness(0, 0, 0, BottomBar.ActualHeight);
                _bottomBarFullHeight = BottomBar.ActualHeight;
                // 高度动画期间裁剪子元素（Grid 默认不裁剪，收缩时标签条会溢出到内容区上）
                BottomBar.SizeChanged += (s2, e2) =>
                    BottomBar.Clip = new Windows.UI.Xaml.Media.RectangleGeometry
                    {
                        Rect = new Rect(0, 0, e2.NewSize.Width, e2.NewSize.Height)
                    };
                // 启动时已回退 EdgeHTML；等窗口可见后再弹 WebView2 安装提示，
                // 避免在 OnNavigatedTo/Activate 之前弹 MessageDialog。
                if (_webView2MissingNoticePending)
                {
                    _webView2MissingNoticePending = false;
                    // 本窗口启动时显式要求 WebView2：即使本次会话已提示过，也再提示一次
                    WebView2Runtime.NotifyMissing(force: true);
                }
            };
        }

        /// <summary>
        /// 底部 Tabs 面板由 Flyout 承载：弹层在独立视觉树中，可以覆盖在 EdgeHTML WebView 上方，
        /// 同时地址栏/标签条仍留在底部。
        /// </summary>
        private void CreateTabsPanel()
        {
            _tabsPanel = new MetroTabsPanelControl { Height = 210 };
            _tabsPanel.TabSelected += TabsPanel_TabSelected;
            _tabsPanel.TabCloseRequested += TabsPanel_TabCloseRequested;
            _tabsPanel.NewTabRequested += TabsPanel_NewTabRequested;
            _tabsPanel.ExpandRequested += TabsPanel_ExpandRequested;
            _tabsPanel.CloseAllRequested += TabsPanel_CloseAllRequested;
            _tabsPanel.DismissRequested += TabsPanel_DismissRequested;
            _tabsPanel.TabContextMenuRequested += TabsPanel_TabContextMenuRequested;

            _tabsPanelFlyout = new Flyout
            {
                Placement = FlyoutPlacementMode.Top,
                FlyoutPresenterStyle = CreatePanelFlyoutStyle(),
                Content = _tabsPanel
            };
            _tabsPanelFlyout.Closed += (s, e) => _tabsPanelOpen = false;
        }

        private static Style CreatePanelFlyoutStyle()
        {
            var style = new Style(typeof(FlyoutPresenter));
            style.Setters.Add(new Setter(FlyoutPresenter.PaddingProperty, new Thickness(0)));
            style.Setters.Add(new Setter(FlyoutPresenter.CornerRadiusProperty, new CornerRadius(0)));
            style.Setters.Add(new Setter(FlyoutPresenter.BackgroundProperty,
                new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x0F, 0x0F, 0x0F))));
            style.Setters.Add(new Setter(FlyoutPresenter.BorderBrushProperty,
                new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x3A, 0x3A, 0x3A))));
            style.Setters.Add(new Setter(FlyoutPresenter.BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 10000d));
            style.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, 10000d));
            return style;
        }

        /// <summary>
        /// Tab Sweep 抽屉：复用主窗口的 SweptTabsPane，仅替换为 Metro 色板；
        /// 用 Flyout 承载以覆盖 EdgeHTML WebView，并保留底部标签条/地址栏。
        /// </summary>
        private void CreateSweptPane()
        {
            _sweptPane = new SweptTabsPane { Width = 640, Height = 430 };
            _sweptPane.CloseRequested += CloseSweptPane;
            _sweptPane.SweepOtherRequested += () => _ = SweepOtherTabsAsync();
            _sweptPane.ApplyColors(MetroColorPalette.GetSkinColors());

            _sweptPaneFlyout = new Flyout
            {
                Placement = FlyoutPlacementMode.Top,
                FlyoutPresenterStyle = CreatePanelFlyoutStyle(),
                Content = _sweptPane
            };
            _sweptPaneFlyout.Closed += (s, e) => _sweptPaneOpen = false;
        }

        /// <summary>
        /// 应用运行中从任务栏/开始菜单跳转列表激活：在 Metro 窗口内打开目标。
        /// target 为空 = 新建 Metro 窗口；“inprivate:” = 新建 InPrivate 窗口；其余为 URL。
        /// </summary>
        public async Task HandleJumpListActivationAsync(string target)
        {
            if (string.IsNullOrEmpty(target))
            {
                if (!await WindowManager.OpenMetroWindowAsync(_defaultEngine, "about:blank"))
                    NotificationService.ShowToast("无法新建窗口", "窗口创建失败");
                return;
            }

            if (string.Equals(target, "inprivate:", StringComparison.OrdinalIgnoreCase))
            {
                await OpenInPrivateWindowAsync();
                return;
            }

            if (_tabManager == null) return;
            await _tabManager.CreateTabAsync(_defaultEngine, target);
        }

        // 标签条内容变化（标题/图标/URL/加载态）防抖刷新，避免高频事件刷屏重建
        private void RefreshStripSoon()
        {
            _stripRefreshTimer.Stop();
            _stripRefreshTimer.Start();
        }

        // IE11「始终显示地址栏和标签」：启动时读取；面板内切换时由事件即时更新
        private async Task LoadChromeSettingAsync()
        {
            try
            {
                string? value = await SettingsManager.GetAsync("MetroAlwaysShowChrome");
                _alwaysShowChrome = value != "False";
            }
            catch { _alwaysShowChrome = true; }

            try
            {
                string? circles = await SettingsManager.GetAsync("MetroCircleButtons");
                _showCircleButtons = circles != "False";
            }
            catch { _showCircleButtons = true; }

            try
            {
                string? compact = await SettingsManager.GetAsync("MetroCompactSuggestions");
                _compactSuggestions = compact == "True";
            }
            catch { _compactSuggestions = false; }

            ApplyCircleButtonStyle();
            AddressBar.SetCompactSuggestionsEnabled(_compactSuggestions);
        }

        private void ApplyCircleButtonStyle()
        {
            AddressBar.SetCircleButtonsVisible(_showCircleButtons);
            TabStrip.SetCircleButtonsVisible(_showCircleButtons);
        }

        /// <summary>
        /// Metro 窗口使用系统标题栏：黑色底 + 白色按钮，不再在页面内自绘标题条。
        /// AppWindow 路径设置 AppWindowTitleBar；原生视图/1809 路径回退 ApplicationViewTitleBar。
        /// </summary>
        private void ApplyTitleBarChrome()
        {
            try
            {
                var metroBg = Windows.UI.Color.FromArgb(0xFF, 0x00, 0x00, 0x00);
                if (_appWindow != null && PlatformCompat.HasAppWindow)
                {
                    AppWindowCompat.SetTitle(_appWindow, "Metro IE");
                    AppWindowCompat.ApplyTitleBarColors(
                        _appWindow,
                        extendContentIntoTitleBar: false,
                        background: metroBg,
                        inactiveBackground: metroBg,
                        foreground: Windows.UI.Colors.White,
                        buttonBackground: metroBg,
                        buttonHoverBackground: Windows.UI.Color.FromArgb(0xFF, 0x33, 0x33, 0x33),
                        buttonPressedBackground: Windows.UI.Color.FromArgb(0xFF, 0x55, 0x55, 0x55));
                }
                else
                {
                    var tb = Windows.UI.ViewManagement.ApplicationView.GetForCurrentView().TitleBar;
                    var inactiveFg = Windows.UI.Color.FromArgb(0xFF, 0x99, 0x99, 0x99);
                    tb.BackgroundColor = metroBg;
                    tb.InactiveBackgroundColor = metroBg;
                    tb.ForegroundColor = Windows.UI.Colors.White;
                    tb.InactiveForegroundColor = inactiveFg;
                    tb.ButtonBackgroundColor = metroBg;
                    tb.ButtonInactiveBackgroundColor = metroBg;
                    tb.ButtonForegroundColor = Windows.UI.Colors.White;
                    tb.ButtonInactiveForegroundColor = inactiveFg;
                    tb.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(0xFF, 0x33, 0x33, 0x33);
                    tb.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(0xFF, 0x55, 0x55, 0x55);
                }
            }
            catch { }
        }

        private void AttachStripRefresh(TabViewItem viewItem)
        {
            var tab = viewItem.Tab;
            tab.TitleChanged += _ => RefreshStripSoon();
            tab.FaviconChanged += _ => RefreshStripSoon();
            tab.UrlChanged += _ => RefreshStripSoon();
            tab.LoadingChanged += loading =>
            {
                RefreshStripSoon();
                if (tab != _tabManager?.CurrentTab) return;
                if (loading)
                {
                    // 新页面开始加载：作废进行中的检测，并收起上一页的阅读按钮
                    //（阅读视图自身除外）
                    _readerProbeGeneration++;
                    AddressBar.SetReaderState(false, _readerModeUrls.ContainsKey(tab));
                }
                else
                {
                    // 页面加载完成后检测是否像文章页，决定地址栏阅读按钮是否出现
                    _ = UpdateReaderButtonAsync(tab);
                }
            };
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            var args = e.Parameter as NewWindowArgs;
            EngineType requestedEngine = args?.Engine ?? EngineType.WebView2;
            if (requestedEngine == EngineType.WebView2 && !WebView2Runtime.IsAvailable)
            {
                requestedEngine = EngineType.EdgeHtml;
                _webView2MissingNoticePending = true;
            }
            _defaultEngine = requestedEngine;
            _appWindow = args?.AppWindow;
            _sessionSlot = args?.SessionSlot ?? 0;
            string url = args?.Url ?? "about:blank";
            _tabManager = new TabManager(() => MetroColorPalette.GetSkinColors());
            _tabManager.IsInPrivateWindow = args?.IsInPrivate == true;
            _tabManager.SessionSlot = _sessionSlot;      // 仅用于搁置组来源诊断；Metro 不写会话
            _tabManager.ParticipatesInSession = false;   // Metro 独立窗口不写共享会话，避免覆盖主窗口恢复快照
            _tabManager.Initialize(null, ContentPanel);
            _sweptPane?.Initialize(_tabManager);
            _contextMenuManager = new TabContextMenuManager(
                _tabManager,
                _defaultEngine,
                () => _tabManager.CurrentTab?.Engine ?? _defaultEngine,
                PrintCurrentTabAsync,
                ViewSourceAsync,
                onShareRequested: ShareCurrentTabAsync,
                applyTheme: ApplyMetroMenuTheme,
                getDefaultEngine: () => _defaultEngine);
            _tabManager.TabCreated += AttachStripRefresh;
            _tabManager.TabClosed += viewItem =>
            {
                _readerModeUrls.Remove(viewItem.Tab);
                _readerAvailableUrls.Remove(viewItem.Tab);
            };
            _tabManager.TabCountChanged += count =>
            {
                RefreshStripSoon();
                if (_commandBarOpen) CommandBar.UpdateTabCount(count);
                // Metro IE 不允许无标签窗口：最后一个标签关闭后自动新建
                if (count == 0)
                    _ = _tabManager.CreateTabAsync(_defaultEngine, "about:blank", false, true);
            };
            _tabManager.TabChanged += viewItem => OnTabChanged(viewItem);
            _tabManager.TabCanGoBackChanged += OnTabCanGoBackChanged;
            _tabManager.TabCanGoForwardChanged += OnTabCanGoForwardChanged;
            _tabManager.TabUrlChanged += (tab, tabUrl) =>
            {
                if (tab == _tabManager.CurrentTab)
                {
                    AddressBar.SetUrl(tabUrl);
                    AddressBar.UpdateNavButtons(tab.CanGoBack, tab.CanGoForward);
                    UpdateFavoriteState();
                }
            };
            _tabManager.ContextMenuRequested += OnTabContextMenuRequested;
            _tabManager.NtpSearchRequested += OnNtpSearchRequested;   // 经典 NTP 搜索（WebView2 postMessage 通道）
            _tabManager.PageKeyPressed += key => OnMetroPageKey(key); // 焦点在网页内容内的快捷键（WebView2 消息桥）
            _tabManager.TabScrolled += OnTabScrolled;                 // 滚动感知底栏自动隐藏（IE11 Modern 行为）
            SyncCtxPolling();   // R2-2：初始状态同步（首个标签可能就是 EdgeHTML）

            // AppWindow 模式（18362+）：使用系统标题栏，黑色底 + 白色按钮
            ApplyTitleBarChrome();

            _ = _tabManager.CreateTabAsync(_defaultEngine, url, false, true);
        }

        // R2-2：仅活动标签为 EdgeHTML 时运行 marker 轮询，切换标签/清空时停表
        private void SyncCtxPolling()
        {
            bool need = _tabManager?.CurrentTab is EdgeHtmlTab;
            if (need && !_ctxPollTimer.IsEnabled) _ctxPollTimer.Start();
            else if (!need && _ctxPollTimer.IsEnabled) _ctxPollTimer.Stop();
        }

        private void OnTabChanged(TabViewItem viewItem)
        {
            var tab = viewItem?.Tab;
            if (tab == null) return;
            SyncCtxPolling();   // R2-2：活动引擎变化 → 轮询启停
            AddressBar.SetUrl(tab.CurrentUrl);
            AddressBar.UpdateNavButtons(tab.CanGoBack, tab.CanGoForward);
            UpdateFavoriteState();
            _ = UpdateReaderButtonAsync(tab);
            if (!_isFullscreen) ShowBottomBar();   // 切标签恢复底栏；全屏保持无 chrome
            UpdateWindowTitle();
            TabStrip.Refresh(_tabManager.Tabs, FindViewItem(_tabManager.CurrentTab));
            RefreshGridIfOpen();
            RefreshTabsPanelIfOpen();
            FadeContentIn();
        }

        private void UpdateWindowTitle()
        {
            string title = _tabManager?.CurrentTab?.Title ?? "";
            if (string.IsNullOrWhiteSpace(title)) title = "Metro IE";
            if (_tabManager?.IsInPrivateWindow == true) title = "InPrivate - " + title;

            if (_appWindow != null && PlatformCompat.HasAppWindow)
            {
                AppWindowCompat.SetTitle(_appWindow, title);
            }
            else
            {
                try
                {
                    Windows.UI.ViewManagement.ApplicationView.GetForCurrentView().Title = title;
                }
                catch { }
            }
        }

        // 前进/后退可用状态跟随实际历史记录变化（导航完成、后退/前进、脚本改历史都会触发）
        private void OnTabCanGoBackChanged(IBrowserTab tab, bool canGoBack)
        {
            if (tab == _tabManager?.CurrentTab)
                AddressBar.UpdateNavButtons(canGoBack, tab.CanGoForward);
        }

        private void OnTabCanGoForwardChanged(IBrowserTab tab, bool canGoForward)
        {
            if (tab == _tabManager?.CurrentTab)
                AddressBar.UpdateNavButtons(tab.CanGoBack, canGoForward);
        }

        // ---- 全屏（18362+ AppWindowPresenter；17763 回退 ApplicationView 全屏） ----
        private void ToggleFullscreen()
        {
            try
            {
                bool ok;
                if (_appWindow != null && PlatformCompat.HasAppWindow)
                {
                    ok = AppWindowCompat.TrySetFullScreen(_appWindow, !_isFullscreen);
                }
                else
                {
                    // 17763：原生视图有自己的 ApplicationView，按当前 UI 线程取即可
                    var view = Windows.UI.ViewManagement.ApplicationView.GetForCurrentView();
                    if (_isFullscreen)
                    {
                        view.ExitFullScreenMode();
                        ok = true;
                    }
                    else
                    {
                        ok = view.TryEnterFullScreenMode();
                    }
                }

                if (!ok)
                {
                    NotificationService.ShowToast("Metro IE", "当前系统不支持全屏模式");
                    return;
                }
                _isFullscreen = !_isFullscreen;
                if (_isFullscreen)
                {
                    // IE11 全屏没有任何 chrome：先收起所有面板与命令栏，再隐藏底栏。
                    if (_settingsOpen) CloseSettingsPanel();
                    if (_favoritesOpen) CloseFavoritesPanel();
                    if (_tabsPanelOpen) CloseTabsPanel();
                    if (_gridOpen) CloseGrid();
                    if (_commandBarOpen) CloseCommandBar();
                    if (_sweptPaneOpen) CloseSweptPane();
                    HideBottomBar();
                }
                else
                {
                    // 退出全屏恢复到常显底栏，避免窗口化后无 chrome 可操作
                    ShowBottomBar();
                }
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[Metro] 全屏切换失败: {ex.Message}");
                NotificationService.ShowToast("Metro IE", "全屏切换失败");
            }
        }

        // ---- 底部命令栏（Windows 8.1 AppBar：平时隐藏，右键/命令唤出，滑入动画） ----
        private void OpenCommandBar()
        {
            if (_commandBarOpen) return;
            if (_tabsPanelOpen) CloseTabsPanel();
            if (_sweptPaneOpen) CloseSweptPane();
            _commandBarOpen = true;
            ShowBottomBar();
            CommandBar.UpdateTabCount(_tabManager.Tabs.Count);
            CommandBar.Visibility = Visibility.Visible;
            CommandBar.RenderTransform = new TranslateTransform { Y = 48 };
            var sb = new Storyboard();
            var slide = new DoubleAnimation
            {
                From = 48,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(160),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(slide, CommandBar);
            Storyboard.SetTargetProperty(slide, "(UIElement.RenderTransform).(TranslateTransform.Y)");
            sb.Children.Add(slide);
            sb.Begin();
        }

        private void CloseCommandBar()
        {
            if (!_commandBarOpen) return;
            _commandBarOpen = false;
            var sb = new Storyboard();
            var slide = new DoubleAnimation { From = 0, To = 48, Duration = TimeSpan.FromMilliseconds(120) };
            Storyboard.SetTarget(slide, CommandBar);
            Storyboard.SetTargetProperty(slide, "(UIElement.RenderTransform).(TranslateTransform.Y)");
            sb.Children.Add(slide);
            sb.Completed += (s, e) => { if (!_commandBarOpen) CommandBar.Visibility = Visibility.Collapsed; };
            sb.Begin();
        }

        private void ToggleCommandBar()
        {
            if (_commandBarOpen) CloseCommandBar();
            else OpenCommandBar();
        }

        // ---- 设置面板（Windows 8 形态：从右侧滑入，点外部/Esc/关闭按钮收起） ----
        private void OpenSettingsPanel()
        {
            if (_settingsOpen) return;
            if (_favoritesOpen) CloseFavoritesPanel();
            if (_tabsPanelOpen) CloseTabsPanel();
            if (_sweptPaneOpen) CloseSweptPane();
            _settingsOpen = true;
            ShowBottomBar();
            SettingsPanel.UpdateZoomPercent((int)Math.Round(_zoomFactor * 100));
            SettingsPanel.SetInPrivateState(_tabManager.IsInPrivateWindow);
            SettingsPanel.Visibility = Visibility.Visible;
            SettingsPanel.RenderTransform = new TranslateTransform { X = 346 };
            var sb = new Storyboard();
            var slide = new DoubleAnimation
            {
                From = 346,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(160),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(slide, SettingsPanel);
            Storyboard.SetTargetProperty(slide, "(UIElement.RenderTransform).(TranslateTransform.X)");
            sb.Children.Add(slide);
            sb.Begin();
        }

        private void CloseSettingsPanel()
        {
            if (!_settingsOpen) return;
            _settingsOpen = false;

            // 面板关闭时按开关实际状态补一次应用，避免开关事件在
            // 慢速 SQLite 写入或模板未展开时漏掉视觉更新。
            _showCircleButtons = SettingsPanel.CircleButtonsEnabled;
            ApplyCircleButtonStyle();

            var sb = new Storyboard();
            var slide = new DoubleAnimation { From = 0, To = 346, Duration = TimeSpan.FromMilliseconds(120) };
            Storyboard.SetTarget(slide, SettingsPanel);
            Storyboard.SetTargetProperty(slide, "(UIElement.RenderTransform).(TranslateTransform.X)");
            sb.Children.Add(slide);
            sb.Completed += (s, e) => { if (!_settingsOpen) SettingsPanel.Visibility = Visibility.Collapsed; };
            sb.Begin();
        }

        // 缩放（与主窗口同机制：双引擎 document.body.style.zoom 注入；Culture 无关格式防 JS 解析失败）
        private void ApplyZoom(double factor)
        {
            _zoomFactor = Math.Max(0.25, Math.Min(5.0, factor));
            var tab = _tabManager?.CurrentTab;
            if (tab is EdgeHtmlTab edgeTab)
                _ = edgeTab.ExecuteScriptAsync($"document.body.style.zoom = '{_zoomFactor.ToString(CultureInfo.InvariantCulture)}';");
            else if (tab is WebView2Tab wv2)
                _ = wv2.ExecuteScriptAsync($"document.body.style.zoom = '{_zoomFactor.ToString(CultureInfo.InvariantCulture)}';");
            if (_settingsOpen) SettingsPanel.UpdateZoomPercent((int)Math.Round(_zoomFactor * 100));
        }

        private void SettingsPanel_CloseRequested() => CloseSettingsPanel();
        private void SettingsPanel_ZoomChanged(double factor) => ApplyZoom(factor);

        // ---- 收藏夹面板 ----
        private void ToggleFavoritesPanel()
        {
            if (_favoritesOpen) CloseFavoritesPanel();
            else OpenFavoritesPanel();
        }

        private void OpenFavoritesPanel()
        {
            if (_favoritesOpen) return;
            if (_settingsOpen) CloseSettingsPanel();
            if (_tabsPanelOpen) CloseTabsPanel();
            if (_sweptPaneOpen) CloseSweptPane();
            _favoritesOpen = true;
            ShowBottomBar();
            // 面板停在地址栏上方，星标与地址栏保持可见（可再次点星标收起）
            FavoritesPanel.Margin = new Thickness(0, 0, 0, _bottomBarFullHeight);
            FavoritesPanel.ResetToRoot();
            UpdateFavoriteState();
            FavoritesPanel.Refresh();
            FavoritesPanel.Visibility = Visibility.Visible;
        }

        private void CloseFavoritesPanel()
        {
            if (!_favoritesOpen) return;
            _favoritesOpen = false;
            FavoritesPanel.Visibility = Visibility.Collapsed;
        }

        private void FavoritesPanel_CloseRequested() => CloseFavoritesPanel();
        private void FavoritesPanel_AddCurrentRequested() => AddCurrentToFavorites();

        private void FavoritesPanel_FavoriteSelected(string url)
        {
            CloseFavoritesPanel();
            ShowBottomBar();
            if (!string.IsNullOrWhiteSpace(url))
                _ = _tabManager.CurrentTab?.NavigateAsync(url);
        }

        /// <summary>同步星标实心状态与面板「添加当前页」可用性。</summary>
        private void UpdateFavoriteState()
        {
            var tab = _tabManager?.CurrentTab;
            bool hasPage = tab != null
                && !string.IsNullOrEmpty(tab.CurrentUrl)
                && tab.CurrentUrl != "about:blank";
            bool exists = hasPage && tab != null
                && FavoritesManager.Instance.ContainsUrl(tab.CurrentUrl);

            AddressBar.SetFavoriteState(exists);
            if (_favoritesOpen)
                FavoritesPanel.SetAddEnabled(hasPage && !exists);
        }

        private void SettingsPanel_AlwaysShowChromeChanged(bool on)
        {
            _alwaysShowChrome = on;
            if (on) ShowBottomBar();
        }

        private void SettingsPanel_CircleButtonsChanged(bool on)
        {
            _showCircleButtons = on;
            ApplyCircleButtonStyle();
        }

        private void SettingsPanel_CompactSuggestionsChanged(bool on)
        {
            _compactSuggestions = on;
            AddressBar.SetCompactSuggestionsEnabled(on);
        }

        // P2-13：Metro 窗口 InPrivate——TabManager.IsInPrivateWindow 驱动
        // （新标签 SetInPrivate：不写历史、隐身主页；会话本就不参与）
        private void SettingsPanel_InPrivateToggled(bool on) => ApplyInPrivateMode(on, false);

        /// <summary>新建一个 Metro InPrivate 窗口（独立窗口；当前窗口状态不变）。</summary>
        private async Task OpenInPrivateWindowAsync()
        {
            if (!await WindowManager.OpenMetroInPrivateWindowAsync(_defaultEngine, "about:blank"))
                NotificationService.ShowToast("无法打开 InPrivate 窗口", "窗口创建失败");
        }

        private void ToggleInPrivateMode()
        {
            if (_tabManager == null) return;
            ApplyInPrivateMode(!_tabManager.IsInPrivateWindow, true);
        }

        private void ApplyInPrivateMode(bool on, bool syncSettingsPanel)
        {
            if (_tabManager == null || _tabManager.IsInPrivateWindow == on) return;
            _tabManager.IsInPrivateWindow = on;
            if (syncSettingsPanel) SettingsPanel.SetInPrivateState(on);
            if (on && _sweptPaneOpen) CloseSweptPane();   // 搁置数据落盘，InPrivate 下不提供入口
            UpdateWindowTitle();
            NotificationService.ShowToast(
                "InPrivate",
                on ? "已进入 InPrivate 模式：新标签不写历史" : "已退出 InPrivate 模式");
        }

        // ---- 渲染引擎切换（只影响本 Metro 窗口：当前标签重建 + 后续新标签默认） ----
        private async Task SwitchEngineAsync(EngineType newEngine)
        {
            if (_tabManager == null) return;
            if (newEngine == EngineType.WebView2 && !WebView2Runtime.IsAvailable)
            {
                // 显式切换引擎：每次都给出安装提示，避免用户以为点击没反应
                WebView2Runtime.NotifyMissing(force: true);
                NotificationService.ShowToast("无法切换引擎", "WebView2 运行时未安装");
                return;
            }

            var current = _tabManager.CurrentTab;
            if (current == null || current.Engine == newEngine)
            {
                _defaultEngine = newEngine;
                return;
            }

            var viewItem = _tabManager.Tabs.FirstOrDefault(v => v.Tab == current);
            if (viewItem == null) return;

            string currentUrl = !string.IsNullOrEmpty(current.CurrentUrl)
                ? current.CurrentUrl
                : (viewItem.FallbackUrl ?? "");
            bool wasMetroHome = ToolbarControl.IsNtpUrl(currentUrl);
            if (wasMetroHome) currentUrl = "about:blank";

            try
            {
                // 先建新标签再关旧标签：避免关闭唯一标签时触发 TabCountChanged 自动补标签。
                var newItem = await _tabManager.CreateTabAsync(
                    newEngine, currentUrl, viewItem.IsPinned, wasMetroHome);
                if (newItem == null) return;

                _defaultEngine = newEngine;
                await _tabManager.SwitchToTabAsync(newItem);
                await _tabManager.CloseTabAsync(viewItem, false);
                RefreshTabsPanelIfOpen();
                RefreshGridIfOpen();
                FocusCurrentTabContent();
                NotificationService.ShowToast(
                    "渲染引擎",
                    newItem.Tab.Engine == EngineType.WebView2 ? "已切换到 WebView2" : "已切换到 EdgeHTML");
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[Metro] 引擎切换失败: {ex}");
                NotificationService.ShowToast("引擎切换失败", ex.Message);
            }
        }

        private async void SettingsPanel_ClearHistoryRequested()
        {
            // 与主窗口「清除浏览数据」同范围：历史 + Cookie + 已完成下载 + 关闭的标签
            await HistoryManager.ClearAsync();
            _tabManager.ClearClosedTabs();
            await SweptTabManager.ClearAllAsync();
            DownloadManager.ClearCompleted();
            foreach (var item in _tabManager.Tabs)
            {
                if (item.Tab is WebView2Tab wv2 && wv2.CoreWebView2 != null)
                    wv2.CoreWebView2.Profile.CookieManager.DeleteAllCookies();
            }
            NotificationService.ShowToast("设置", "已清除浏览历史、Cookie 与已完成的下载");
        }

        // ---- 地址栏 ----
        private void AddressBar_BackRequested() => _ = _tabManager.CurrentTab?.GoBackAsync();
        private void AddressBar_ForwardRequested() => _ = _tabManager.CurrentTab?.GoForwardAsync();
        private void AddressBar_RefreshRequested() => _ = _tabManager.CurrentTab?.RefreshAsync();
        private void AddressBar_ReaderRequested() => ToggleReaderMode();
        private void AddressBar_FavoriteRequested() => ToggleFavoritesPanel();
        private void AddressBar_MoreRequested()
        {
            var menu = BuildMoreMenu();
            menu.Placement = FlyoutPlacementMode.Top;   // 从“…”按钮向上展开，明确来源
            menu.ShowAt(AddressBar.MoreAnchor);
        }
        private async void AddressBar_UrlSubmitted(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return;
            // 网页/搜索二合一 + 中文域名 Punycode：无点号单词 → 搜索；www。cn 全角点也可当网址
            string searchEngine = "Google";
            try { searchEngine = await SettingsManager.GetAsync("SearchEngine") ?? "Google"; } catch { }
            string? url = UrlInputResolver.Resolve(input, searchEngine);
            if (string.IsNullOrEmpty(url)) return;
            // 地址栏提交导航当前标签（与 IE11 Metro 一致）；只有没有活动标签时才新建，
            // 新标签入口仍保留在底栏 + 和 Ctrl+T。
            var current = _tabManager?.CurrentTab;
            if (current != null)
                _ = current.NavigateAsync(url);
            else if (_tabManager != null)
                _ = _tabManager.CreateTabAsync(_defaultEngine, url, false, true);
            FocusCurrentTabContent();   // 焦点还给页面，地址栏不再滞留
        }

        // 把焦点移出地址栏：优先聚焦当前标签的 WebView 控件（Grid 等 Panel 不可聚焦）
        private void FocusCurrentTabContent()
        {
            var view = _tabManager?.CurrentTab?.ViewElement;
            if (view is Control c)
                c.Focus(FocusState.Programmatic);
            else
                FocusManager.TryMoveFocus(FocusNavigationDirection.Next);
        }

        private void AddressBar_ContentAreaFocusRequested() => FocusCurrentTabContent();

        // ---- 底部标签条 ----
        private void TabStrip_TabSelected(TabViewItem viewItem) => _ = _tabManager.SwitchToTabAsync(viewItem);
        private void TabStrip_TabCloseRequested(TabViewItem viewItem) => _ = _tabManager.CloseTabAsync(viewItem);
        private void TabStrip_NewTabRequested() => _ = _tabManager.CreateTabAsync(_defaultEngine, "about:blank", false, true);

        // ---- 标签右键菜单（标签条 / 底部面板 / 全屏网格共用） ----
        private void TabStrip_TabContextMenuRequested(object? sender, MetroTabMenuEventArgs e)
            => ShowTabContextMenu(e.Item, e.Anchor);

        private void TabsPanel_TabContextMenuRequested(object? sender, MetroTabMenuEventArgs e)
            => ShowTabContextMenu(e.Item, e.Anchor);

        private void TabGrid_TabContextMenuRequested(object? sender, MetroTabMenuEventArgs e)
            => ShowTabContextMenu(e.Item, e.Anchor);

        private void ShowTabContextMenu(TabViewItem item, FrameworkElement anchor)
        {
            if (item == null || anchor == null || _tabManager == null) return;

            var menu = new MenuFlyout();

            var newTabItem = new MenuFlyoutItem
            {
                Text = "新建标签页",
                Icon = new FontIcon { Glyph = "\xE710", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            newTabItem.Click += (s, a) =>
                _ = _tabManager.CreateTabAsync(_defaultEngine, "about:blank", false, true);
            menu.Items.Add(newTabItem);

            var reloadItem = new MenuFlyoutItem
            {
                Text = "重新加载",
                Icon = new FontIcon { Glyph = "\xE72C", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            reloadItem.Click += (s, a) => _ = _tabManager.ReloadTabAsync(item);
            menu.Items.Add(reloadItem);

            var copyItem = new MenuFlyoutItem
            {
                Text = "复制网址",
                Icon = new FontIcon { Glyph = "\xE8C8", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            copyItem.Click += (s, a) =>
            {
                string? url = !string.IsNullOrEmpty(item.Tab?.CurrentUrl)
                    ? item.Tab.CurrentUrl : item.FallbackUrl;
                if (string.IsNullOrEmpty(url) || url == "about:blank")
                    NotificationService.ShowToast("复制网址", "当前标签页没有可复制的网址");
                else
                    CopyText(url);
            };
            menu.Items.Add(copyItem);
            menu.Items.Add(new MenuFlyoutSeparator());

            var sweepItem = new MenuFlyoutItem
            {
                Text = "搁置此标签页",
                Icon = CreateSweepIcon(),
                IsEnabled = !_tabManager.IsInPrivateWindow
                    && !item.IsPinned
                    && _tabManager.Tabs.Count > 1
            };
            sweepItem.Click += (s, a) => _ = SweepTabsAsync(new[] { item });
            menu.Items.Add(sweepItem);

            menu.Items.Add(new MenuFlyoutSeparator());

            var closeItem = new MenuFlyoutItem
            {
                Text = "关闭标签页",
                Icon = new FontIcon { Glyph = "\xE711", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            closeItem.Click += (s, a) => _ = CloseTabItemsAsync(new[] { item });
            menu.Items.Add(closeItem);

            var closeOthersItem = new MenuFlyoutItem
            {
                Text = "关闭其他标签页",
                IsEnabled = _tabManager.Tabs.Count > 1
            };
            closeOthersItem.Click += (s, a) =>
                _ = CloseTabItemsAsync(_tabManager.Tabs.Where(t => t != item).ToList());
            menu.Items.Add(closeOthersItem);

            int index = _tabManager.GetTabIndex(item);
            var closeRightItem = new MenuFlyoutItem
            {
                Text = "关闭右侧标签页",
                IsEnabled = index >= 0 && index < _tabManager.Tabs.Count - 1
            };
            closeRightItem.Click += (s, a) =>
            {
                // 菜单打开后标签可能已被页面/脚本关闭，点击时重新取索引。
                int currentIndex = _tabManager.GetTabIndex(item);
                if (currentIndex >= 0)
                    _ = CloseTabItemsAsync(_tabManager.Tabs.Skip(currentIndex + 1).ToList());
            };
            menu.Items.Add(closeRightItem);

            // 标签都贴在窗口底部：统一向上展开，让菜单明确从被右击的标签长出，
            // 而不是被系统挤到窗口中间。
            menu.Placement = FlyoutPlacementMode.Top;
            menu.ShowAt(anchor);
        }

        private async Task CloseTabItemsAsync(IReadOnlyList<TabViewItem> items)
        {
            foreach (var item in items.ToList())
                await _tabManager.CloseTabAsync(item);
            RefreshTabsPanelIfOpen();
            RefreshGridIfOpen();
        }

        // ---- Tab Sweep（Metro 版：复用主窗口抽屉，Flyout 承载） ----
        private static FontIcon CreateSweepIcon() => new FontIcon
        {
            Glyph = "\xED50",
            FontFamily = (FontFamily)Application.Current.Resources["BrowserMdlFontFamily"]
        };

        private async Task OpenSweptPaneAsync()
        {
            if (_sweptPaneOpen || _sweptPane == null || _sweptPaneFlyout == null) return;
            if (_tabManager == null || _tabManager.IsInPrivateWindow)
            {
                NotificationService.ShowToast("标签页", "InPrivate 窗口不支持搁置标签页");
                return;
            }

            if (_settingsOpen) CloseSettingsPanel();
            if (_favoritesOpen) CloseFavoritesPanel();
            if (_tabsPanelOpen) CloseTabsPanel();
            if (_gridOpen) CloseGrid();
            if (_commandBarOpen) CloseCommandBar();
            ShowBottomBar();

            _sweptPane.Width = Math.Max(280, Math.Min(640, ActualWidth - 24));
            _sweptPane.Height = Math.Max(240, Math.Min(430, ActualHeight - _bottomBarFullHeight - 40));
            _sweptPane.ApplyColors(MetroColorPalette.GetSkinColors());

            _sweptPaneOpen = true;
            _sweptPaneFlyout.ShowAt(BottomBar);
            await _sweptPane.RefreshAsync();
            if (_sweptPaneOpen)
                _sweptPane.FocusPane();
        }

        private void CloseSweptPane()
        {
            if (!_sweptPaneOpen) return;
            _sweptPaneOpen = false;
            _sweptPaneFlyout?.Hide();
        }

        private async Task SweepOtherTabsAsync()
        {
            if (_tabManager == null || _tabManager.IsInPrivateWindow) return;
            var current = _tabManager.CurrentTab;
            var others = _tabManager.Tabs
                .Where(t => t != current && !t.IsPinned)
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
            if (_tabManager == null || _tabManager.IsInPrivateWindow || tabs == null) return;

            var sweep = tabs
                .Where(t => t != null && _tabManager.Tabs.Contains(t) && !t.IsPinned)
                .ToList();
            if (sweep.Count == 0 || _tabManager.Tabs.Count - sweep.Count < 1)
            {
                NotificationService.ShowToast("标签页", "没有可搁置的标签页");
                return;
            }

            var group = await SweptTabManager.SweepAsync(_tabManager, sweep, _tabManager.SessionSlot);
            if (group == null)
            {
                NotificationService.ShowToast("标签页", "搁置失败，请稍后重试");
                return;
            }

            NotificationService.ShowToast("标签页", $"已搁置 {group.Tabs.Count} 个标签页");
            RefreshTabsPanelIfOpen();
            RefreshGridIfOpen();
            if (_sweptPaneOpen && _sweptPane != null)
                await _sweptPane.RefreshAsync();
        }

        // 标签条右端“…”：只放标签/窗口操作，浏览器级命令归地址栏“…”菜单
        private void TabStrip_MoreRequested()
        {
            var menu = new MenuFlyout();

            var tabsItem = new MenuFlyoutItem
            {
                Text = "标签视图",
                Icon = new FontIcon { Glyph = "\xE78C", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            tabsItem.Click += (s, a) => ToggleTabsPanel();
            menu.Items.Add(tabsItem);

            var sweptItem = new MenuFlyoutItem
            {
                Text = "已搁置的标签页",
                Icon = CreateSweepIcon()
            };
            sweptItem.Click += (s, a) => _ = OpenSweptPaneAsync();
            menu.Items.Add(sweptItem);

            var closeAllItem = new MenuFlyoutItem
            {
                Text = "关闭所有标签",
                Icon = new FontIcon { Glyph = "\xE711", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            closeAllItem.Click += async (s, a) => await CloseAllTabsAsync();
            menu.Items.Add(closeAllItem);

            var newWindowItem = new MenuFlyoutItem
            {
                Text = "新建窗口",
                Icon = new FontIcon { Glyph = "\xE8A7", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            newWindowItem.Click += (s, a) => _ = WindowManager.OpenMetroWindowAsync(_defaultEngine, "about:blank");
            menu.Items.Add(newWindowItem);

            var inPrivateWindowItem = new MenuFlyoutItem
            {
                Text = "新建 InPrivate 窗口",
                Icon = new FontIcon { Glyph = "\xE72E", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            inPrivateWindowItem.Click += (s, a) => _ = OpenInPrivateWindowAsync();
            menu.Items.Add(inPrivateWindowItem);

            menu.Placement = FlyoutPlacementMode.Top;   // 从标签条“…”向上展开
            menu.ShowAt(TabStrip.MoreAnchor);
        }

        private async Task CloseAllTabsAsync()
        {
            if (_tabManager == null || _tabManager.Tabs.Count == 0) return;

            // 一次关闭全部标签不可撤销，先确认；关闭后 TabCountChanged 会自动补一个空白标签页。
            var dialog = new ContentDialog
            {
                Title = "关闭所有标签页？",
                Content = $"将关闭当前窗口的 {_tabManager.Tabs.Count} 个标签页。",
                PrimaryButtonText = "关闭全部",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            PlatformCompat.SetDialogRoot(dialog, this);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var items = new List<TabViewItem>(_tabManager.Tabs);
            foreach (var item in items)
                await _tabManager.CloseTabAsync(item, addToClosed: false);
        }

        // ---- 命令栏按钮 ----
        private void CommandBar_NewTabClicked()
        {
            CloseCommandBar();
            _ = _tabManager.CreateTabAsync(_defaultEngine, "about:blank", false, true);
        }
        private void CommandBar_TabsClicked()
        {
            CloseCommandBar();
            ToggleTabsPanel();
        }
        // ---- 「更多」菜单：主界面功能补全（阅读模式/朗读/打印/收藏/复制网址） ----
        private void CommandBar_MoreClicked()
        {
            // 菜单锚定命令栏“更多”按钮；先保留命令栏，等菜单关闭再收起，
            // 避免锚点被 Collapsed 后菜单跳到窗口中间或直接消失。
            var menu = BuildMoreMenu();
            menu.Placement = FlyoutPlacementMode.Top;
            menu.Closed += (s, e) => CloseCommandBar();
            menu.ShowAt(CommandBar.MoreAnchor);
        }

        private MenuFlyout BuildMoreMenu()
        {
            var menu = new MenuFlyout();
            var tab = _tabManager?.CurrentTab;

            var readerItem = new MenuFlyoutItem
            {
                Text = (tab != null && _readerModeUrls.ContainsKey(tab)) ? "退出阅读模式" : "阅读模式",
                Icon = new FontIcon { Glyph = "\xE8A5", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            readerItem.Click += (s, a) => ToggleReaderMode();
            menu.Items.Add(readerItem);

            var ttsItem = new MenuFlyoutItem
            {
                Text = _isReadingAloud ? "停止朗读" : "朗读此页",
                Icon = new FontIcon { Glyph = "\xE744", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            ttsItem.Click += (s, a) => ToggleReadAloud();
            menu.Items.Add(ttsItem);

            var printItem = new MenuFlyoutItem
            {
                Text = "打印",
                Icon = new FontIcon { Glyph = "\xE749", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            printItem.Click += (s, a) => _ = PrintCurrentTabAsync();
            menu.Items.Add(printItem);

            var findItem = new MenuFlyoutItem
            {
                Text = "在页面中查找",
                Icon = new FontIcon { Glyph = "\xE721", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            findItem.Click += (s, a) =>
            {
                ShowBottomBar();
                FindBar.Show();
            };
            menu.Items.Add(findItem);

            var shareItem = new MenuFlyoutItem
            {
                Text = "分享",
                Icon = new FontIcon { Glyph = "\xE72D", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            shareItem.Click += (s, a) => _ = ShareCurrentTabAsync();
            menu.Items.Add(shareItem);

            menu.Items.Add(new MenuFlyoutSeparator());

            var favItem = new MenuFlyoutItem
            {
                Text = "添加到收藏夹",
                Icon = new FontIcon { Glyph = "\xE734", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            favItem.Click += (s, a) => AddCurrentToFavorites();
            menu.Items.Add(favItem);

            var favoritesItem = new MenuFlyoutItem
            {
                Text = "收藏夹",
                Icon = new FontIcon { Glyph = "\xE735", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            favoritesItem.Click += (s, a) => OpenFavoritesPanel();
            menu.Items.Add(favoritesItem);

            var readLaterItem = new MenuFlyoutItem
            {
                Text = "添加到稍后读",
                Icon = new FontIcon { Glyph = "\xE8A5", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            readLaterItem.Click += (s, a) => AddCurrentToReadingList();
            menu.Items.Add(readLaterItem);

            var addColItem = new MenuFlyoutItem
            {
                Text = "添加到集锦",
                Icon = new FontIcon { Glyph = "\xE8B9", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            addColItem.Click += (s, a) => AddCurrentToCollection();
            menu.Items.Add(addColItem);

            var copyItem = new MenuFlyoutItem
            {
                Text = "复制网址",
                Icon = new FontIcon { Glyph = "\xE8C8", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            copyItem.Click += (s, a) => CopyCurrentUrl();
            menu.Items.Add(copyItem);

            menu.Items.Add(new MenuFlyoutSeparator());

            var homeItem = new MenuFlyoutItem
            {
                Text = "主页",
                Icon = new FontIcon { Glyph = "\xE80F", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            homeItem.Click += (s, a) => { _ = _tabManager?.CreateTabAsync(_defaultEngine, "about:blank", false, true); };
            menu.Items.Add(homeItem);

            var restoreItem = new MenuFlyoutItem
            {
                Text = "恢复关闭的标签页",
                Icon = new FontIcon { Glyph = "\xE7A7", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            restoreItem.Click += (s, a) => RestoreClosedTab();
            menu.Items.Add(restoreItem);

            menu.Items.Add(new MenuFlyoutSeparator());

            var engineSub = new MenuFlyoutSubItem { Text = "渲染引擎" };
            var currentEngine = tab?.Engine ?? _defaultEngine;
            var edgeHtmlItem = new MenuFlyoutItem { Text = "EdgeHTML" };
            if (currentEngine == EngineType.EdgeHtml)
            {
                edgeHtmlItem.Icon = new FontIcon
                {
                    Glyph = "\xE73E",
                    FontFamily = new FontFamily("Segoe MDL2 Assets")
                };
            }
            edgeHtmlItem.Click += (s, a) => _ = SwitchEngineAsync(EngineType.EdgeHtml);
            engineSub.Items.Add(edgeHtmlItem);

            var webView2Item = new MenuFlyoutItem { Text = "WebView2" };
            if (currentEngine == EngineType.WebView2)
            {
                webView2Item.Icon = new FontIcon
                {
                    Glyph = "\xE73E",
                    FontFamily = new FontFamily("Segoe MDL2 Assets")
                };
            }
            webView2Item.Click += (s, a) => _ = SwitchEngineAsync(EngineType.WebView2);
            engineSub.Items.Add(webView2Item);
            menu.Items.Add(engineSub);

            var inPrivateWindowItem = new MenuFlyoutItem
            {
                Text = "新建 InPrivate 窗口",
                Icon = new FontIcon { Glyph = "\xE72E", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            inPrivateWindowItem.Click += (s, a) => _ = OpenInPrivateWindowAsync();
            menu.Items.Add(inPrivateWindowItem);

            bool inPrivate = _tabManager?.IsInPrivateWindow == true;
            var inPrivateItem = new MenuFlyoutItem
            {
                Text = inPrivate ? "退出 InPrivate 模式" : "进入 InPrivate 模式",
                Icon = new FontIcon { Glyph = "\xE72E", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            inPrivateItem.Click += (s, a) => ToggleInPrivateMode();
            menu.Items.Add(inPrivateItem);

            menu.Items.Add(new MenuFlyoutSeparator());

            var fullscreenItem = new MenuFlyoutItem
            {
                Text = _isFullscreen ? "退出全屏" : "全屏",
                Icon = new FontIcon { Glyph = "\xE740", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            fullscreenItem.Click += (s, a) => ToggleFullscreen();
            menu.Items.Add(fullscreenItem);

            menu.Items.Add(new MenuFlyoutSeparator());

            // 设置归入地址栏“…”：标签条“…”只保留标签/窗口操作，职责更清晰。
            var settingsItem = new MenuFlyoutItem
            {
                Text = "设置",
                Icon = new FontIcon { Glyph = "\xE713", FontFamily = new FontFamily("Segoe MDL2 Assets") }
            };
            settingsItem.Click += (s, a) => OpenSettingsPanel();
            menu.Items.Add(settingsItem);

            return menu;
        }

        // ---- 阅读模式（与主窗口同机制：ReaderService 注入阅读视图，可再点退出） ----
        private async Task UpdateReaderButtonAsync(IBrowserTab tab)
        {
            if (tab == null) return;
            int gen = ++_readerProbeGeneration;

            if (_readerModeUrls.ContainsKey(tab))
            {
                AddressBar.SetReaderState(true, true);
                return;
            }

            string url = tab.CurrentUrl ?? "";
            if (string.IsNullOrEmpty(url) || url == "about:blank")
            {
                AddressBar.SetReaderState(false, false);
                return;
            }

            if (_readerAvailableUrls.TryGetValue(tab, out var cached) && cached == url)
            {
                AddressBar.SetReaderState(true, false);
                return;
            }

            bool available = await ReaderService.IsArticleLikelyAsync(tab);
            if (gen != _readerProbeGeneration || tab != _tabManager?.CurrentTab) return;
            if (tab.CurrentUrl != url) return;   // 检测期间又导航了，交给下一次加载完成

            if (available) _readerAvailableUrls[tab] = url;
            else _readerAvailableUrls.Remove(tab);
            AddressBar.SetReaderState(available, false);
        }

        private async void ToggleReaderMode()
        {
            var tab = _tabManager?.CurrentTab;
            if (tab == null) return;

            if (_readerModeUrls.TryGetValue(tab, out var originalUrl))
            {
                _readerModeUrls.Remove(tab);
                AddressBar.SetReaderState(false, false);
                if (!string.IsNullOrEmpty(originalUrl))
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
                AddressBar.SetReaderState(true, true);
            }
            else
            {
                NotificationService.ShowToast("无法使用阅读模式", "此页面没有可提取的正文内容");
            }
        }

        // ---- 朗读（与主窗口同机制：ReaderService 提取 + ReadAloudService 播放） ----
        private void ToggleReadAloud()
        {
            var tab = _tabManager?.CurrentTab;
            if (tab == null) return;
            if (_isReadingAloud)
            {
                ReadAloudService.Stop();
                _isReadingAloud = false;
                return;
            }
            _ = StartReadAloudAsync(tab);
        }

        private async Task StartReadAloudAsync(IBrowserTab tab)
        {
            string? text = null;
            string? title = null;
            try
            {
                var article = await ReaderService.ExtractTextForTtsAsync(tab);
                if (article != null)
                {
                    text = article.Text;
                    if (!string.IsNullOrWhiteSpace(article.Title)) title = article.Title;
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
            _isReadingAloud = true;
            ReadAloudService.Start(text!, title);
        }

        // ---- 打印（双引擎：WebView2 系统打印 UI / EdgeHTML window.print） ----
        private async Task PrintCurrentTabAsync()
        {
            var tab = _tabManager?.CurrentTab;
            if (tab is WebView2Tab wv2 && wv2.CoreWebView2 != null)
                wv2.CoreWebView2.ShowPrintUI(CoreWebView2PrintDialogKind.Browser);
            else if (tab is EdgeHtmlTab edgeTab)
                await edgeTab.ExecuteScriptAsync("window.print();");
        }

        // ---- 查看页面源代码（双引擎，与主窗口一致） ----
        private async Task ViewSourceAsync()
        {
            var tab = _tabManager?.CurrentTab;
            if (tab == null) return;
            try
            {
                string html = (await tab.ExecuteScriptAsync("document.documentElement.outerHTML;")) ?? "";
                html = html.Trim('"').Replace("\\\"", "\"").Replace("\\n", "\n").Replace("\\t", "\t");
                var dialog = new ContentDialog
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
                PlatformCompat.SetDialogRoot(dialog, this);
                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                var dialog = new ContentDialog
                {
                    Title = "错误",
                    Content = $"获取源代码失败：{ex.Message}",
                    CloseButtonText = "确定"
                };
                PlatformCompat.SetDialogRoot(dialog, this);
                await dialog.ShowAsync();
            }
        }

        // ---- 收藏 / 复制网址 ----
        private async void AddCurrentToFavorites()
        {
            var tab = _tabManager?.CurrentTab;
            if (tab == null) return;
            string url = tab.CurrentUrl;
            if (string.IsNullOrEmpty(url) || url == "about:blank")
            {
                NotificationService.ShowToast("添加到收藏夹", "当前页面不可收藏");
                return;
            }
            if (FavoritesManager.Instance.ContainsUrl(url))
            {
                NotificationService.ShowToast("添加到收藏夹", "该网址已在收藏夹中");
                UpdateFavoriteState();
                return;
            }
            await FavoritesManager.Instance.AddAsync(tab.Title ?? url, url, null, tab.FaviconUri);
            NotificationService.ShowToast("已添加到收藏夹", tab.Title ?? url);
            UpdateFavoriteState();
            if (_favoritesOpen) FavoritesPanel.Refresh();
        }

        private void CopyCurrentUrl()
        {
            var tab = _tabManager?.CurrentTab;
            if (tab == null) return;
            string url = tab.CurrentUrl;
            if (string.IsNullOrEmpty(url) || url == "about:blank") return;
            var dp = new DataPackage();
            dp.SetText(url);
            Clipboard.SetContent(dp);
            NotificationService.ShowToast("已复制", "网址已复制到剪贴板");
        }

        // ---- 系统分享（Share contract；AppWindow 环境不支持时降级提示） ----
        private async Task ShareCurrentTabAsync()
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
                        s.DataRequested -= handler;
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

        // 稍后读（旧版 Edge 阅读列表）：与收藏分离的一次性阅读队列
        private async void AddCurrentToReadingList()
        {
            var tab = _tabManager?.CurrentTab;
            if (tab == null) return;
            string url = tab.CurrentUrl;
            if (string.IsNullOrEmpty(url) || url == "about:blank")
            {
                NotificationService.ShowToast("稍后读", "当前页面不可添加");
                return;
            }
            await ReadingListManager.Instance.AddAsync(tab.Title ?? url, url);
            NotificationService.ShowToast("已加入稍后读", tab.Title ?? url);
        }

        private async void AddCurrentToCollection()
        {
            var tab = _tabManager?.CurrentTab;
            if (tab == null) return;
            string url = tab.CurrentUrl;
            if (string.IsNullOrEmpty(url) || url == "about:blank")
            {
                NotificationService.ShowToast("集锦", "当前页面不可添加");
                return;
            }
            var groups = CollectionManager.Instance.Groups;
            if (groups.Count == 0)
            {
                // 无分组 → 快速新建
                var dialog = new ContentDialog
                {
                    Title = "新建集锦分组",
                    PrimaryButtonText = "创建",
                    SecondaryButtonText = "取消"
                };
                PlatformCompat.SetDialogRoot(dialog, this);
                var tb = new TextBox { PlaceholderText = "分组名称", Margin = new Thickness(0, 8, 0, 0) };
                dialog.Content = tb;
                if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(tb.Text))
                {
                    var g = await CollectionManager.Instance.AddGroupAsync(tb.Text);
                    await CollectionManager.Instance.AddItemAsync(
                        tab.Title ?? url, url, Core.CollectionItemType.Link, g.Id);
                    NotificationService.ShowToast("已加入集锦", $"{tab.Title ?? url} → {g.Name}");
                }
                return;
            }
            // 有分组 → flyout 选择
            var flyout = new MenuFlyout();
            foreach (var group in groups)
            {
                var g = group;
                var item = new MenuFlyoutItem { Text = g.Name };
                item.Click += async (s, a) =>
                {
                    await CollectionManager.Instance.AddItemAsync(
                        tab.Title ?? url, url, Core.CollectionItemType.Link, g.Id);
                    NotificationService.ShowToast("已加入集锦", $"{tab.Title ?? url} → {g.Name}");
                };
                flyout.Items.Add(item);
            }
            flyout.ShowAt(this, new Point(ActualWidth / 2, ActualHeight - 40));
        }

        // ---- 页内查找（Ctrl+F，双引擎经 FindService 注入；Esc 关闭） ----
        private void FindBar_CloseRequested()
        {
            _ = RunFindAsync("", "new");   // 清空页面高亮
            FindBar.Visibility = Visibility.Collapsed;
        }

        private void FindBar_FindRequested(string query, string mode) => _ = RunFindAsync(query ?? "", mode);

        private async Task RunFindAsync(string query, string mode)
        {
            var tab = _tabManager?.CurrentTab;
            if (tab == null) return;
            try
            {
                string result = await tab.ExecuteScriptAsync(FindService.BuildFindScript(query ?? "", mode));
                var info = FindService.ParseFindResult(result);
                if (info != null)
                    FindBar.SetCount(info.Index, info.Count);
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[查找] 异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ---- 底栏自动隐藏（IE11 Modern 行为：下滚收起，上滚/近顶/切标签/开面板恢复） ----
        private void OnTabScrolled(IBrowserTab tab, string info)
        {
            if (tab != _tabManager?.CurrentTab) return;
            // 全屏时忽略“始终显示”设置：进入即隐藏，滚动/手势可临时唤出
            if (_alwaysShowChrome && !_isFullscreen)
            {
                ShowBottomBar();
                return;
            }
            var parts = (info ?? "").Split('|');
            string dir = parts.Length > 0 ? parts[0] : "";
            double y = (parts.Length > 1 && double.TryParse(parts[1], out double v)) ? v : 0;

            if (_settingsOpen || _commandBarOpen || _gridOpen || FindBar.Visibility == Visibility.Visible)
            {
                ShowBottomBar();
                return;
            }
            if (dir == "down" && !_bottomBarHidden && y > 120)
                HideBottomBar();
            else if ((dir == "up" || y < 80) && _bottomBarHidden)
                ShowBottomBar();
        }

        private void HideBottomBar()
        {
            if (_bottomBarHidden) return;
            _bottomBarHidden = true;
            AnimateBottomBarHeight(BottomBar.ActualHeight, 0);
        }

        private void ShowBottomBar()
        {
            if (!_bottomBarHidden) return;
            _bottomBarHidden = false;
            AnimateBottomBarHeight(BottomBar.ActualHeight, _bottomBarFullHeight);
        }

        private void AnimateBottomBarHeight(double from, double to)
        {
            var sb = new Storyboard();
            var anim = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = TimeSpan.FromMilliseconds(180),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(anim, BottomBar);
            Storyboard.SetTargetProperty(anim, "Height");
            sb.Children.Add(anim);
            sb.Begin();
        }

        // ---- 右键：全屏先唤回底栏；设置面板/网格开着则先收面板，否则切换命令栏 ----
        private void Root_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if (_isFullscreen && _bottomBarHidden)
            {
                ShowBottomBar();
                e.Handled = true;
                return;
            }
            if (_favoritesOpen) CloseFavoritesPanel();
            else if (_settingsOpen) CloseSettingsPanel();
            else if (_tabsPanelOpen) CloseTabsPanel();
            else if (!_gridOpen) ToggleCommandBar();   // 网格覆盖全屏，命令栏开在其下不可见
            e.Handled = true;
        }

        // 鼠标左键在面板外点击 → 逐层收起（设置面板 → 命令栏；WebView2 内容区为独立
        // HWND 不进 XAML，仅 EdgeHTML 内容与 Chrome 区可触发，与真实 Metro 行为一致）
        private void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            // A3：触摸自窗口底缘 24px 内起步 → 开始跟踪，上滑超阈值唤出命令栏
            if (e.Pointer.PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Touch)
            {
                Point pos = e.GetCurrentPoint(this).Position;
                if (pos.Y >= ActualHeight - 24)
                {
                    _edgeSwipePointerId = e.Pointer.PointerId;
                    _edgeSwipeStartY = pos.Y;
                }
                else
                {
                    _edgeSwipePointerId = null;
                }
                return;   // 触摸不参与 light-dismiss（避免误收面板）
            }

            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if (_settingsOpen && !IsWithinElement(e.OriginalSource as DependencyObject, SettingsPanel))
            {
                CloseSettingsPanel();
                return;
            }
            if (_commandBarOpen && !IsWithinElement(e.OriginalSource as DependencyObject, CommandBar))
                CloseCommandBar();
        }

        private void Root_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            // A3：底缘上滑手势（替代 Win8 边缘滑入；仅覆盖 XAML 可达区域）
            if (_edgeSwipePointerId == null || _edgeSwipePointerId != e.Pointer.PointerId) return;
            double dy = e.GetCurrentPoint(this).Position.Y - _edgeSwipeStartY;
            if (dy < -40)
            {
                _edgeSwipePointerId = null;
                // IE11 语义：底栏隐藏时，第一次上滑先把底栏叫出来；底栏已显示再上滑才开命令栏。
                if (_bottomBarHidden) ShowBottomBar();
                else OpenCommandBar();
            }
        }

        private void Root_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_edgeSwipePointerId == e.Pointer.PointerId)
                _edgeSwipePointerId = null;
        }

        // 宿主级触摸板回退（页面桥仍是主路径）：仅当前标签内容区内的横向轮参与，
        // 与页面桥共用 SwipeGestureGate，避免同一次手势后退两次。
        private void OnContentPointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            if (!IsSwipeNavigationEnabled()) return;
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

            var point = e.GetCurrentPoint(ContentPanel);
            var props = point.Properties;
            if (!props.IsHorizontalMouseWheel) return;
            if (!IsPointOverView(point.Position, view, ContentPanel)) return;

            if (!_hostSwipeDiagLogged)
            {
                _hostSwipeDiagLogged = true;
                Services.Diagnostics.Log($"[Gesture] Metro 宿主横向轮 delta={props.MouseWheelDelta} engine={tab.Engine}");
            }

            var key = _hostSwipeDetector.Add(props.MouseWheelDelta, NowMs());
            if (key == null) return;
            e.Handled = true;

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
                    if (!_hostSwipeDeferLogged)
                    {
                        _hostSwipeDeferLogged = true;
                        Services.Diagnostics.Log($"[Gesture] Metro 宿主兜底放行 verdict={verdict} engine={tab.Engine}");
                    }
                    _hostSwipeDetector.Reset();
                    return;
                }
                if (!ReferenceEquals(_tabManager?.CurrentTab, tab)) return;
                OnMetroPageKey(key, "host");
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

        private static bool IsSwipeNavigationEnabled()
            => PageGestureBridge.IsEnabledSetting(SettingsManager.GetCached("SwipeNavigationEnabled"));

        /// <summary>设置面板/主窗口切换后同步到 Metro 已打开的页面，避免残留指示器。</summary>
        private void OnSettingChanged(string key, string newValue)
        {
            if (key != "SwipeNavigationEnabled") return;
            bool enabled = newValue == "True" || newValue == "true";
            _hostSwipeDetector.Reset();
            foreach (var item in _tabManager.Tabs)
            {
                if (item.Tab != null)
                    _ = item.Tab.ExecuteScriptAsync(
                        PageGestureBridge.BuildSwipeEnabledScript(enabled));
            }
        }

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

        private static bool IsWithinElement(DependencyObject? src, DependencyObject target)
        {
            DependencyObject? cur = src;
            while (cur != null)
            {
                if (cur == target) return true;
                cur = VisualTreeHelper.GetParent(cur);
            }
            return false;
        }

        // ---- 网页右键：空白 → 命令栏；链接/图片/选区/可编辑区域 → 完整网页菜单 ----
        private void OnTabContextMenuRequested(TabContextMenuEventArgs args)
        {
            // Metro IE 的空白处右键仍是 AppBar；但输入框、选区、链接、图片
            // 需要与主窗口一致的复制/粘贴/搜索/标记等操作，不能再一律唤命令栏。
            if (args.MenuType == ContextMenuType.Page && !args.IsEditable && !args.HasSelection)
            {
                OpenCommandBar();
                return;
            }
            _contextMenuManager?.ShowWebContextMenu(args, this);
        }

        private async void CtxPollTimer_Tick(object? sender, object e)
        {
            if (_tabManager?.CurrentTab is EdgeHtmlTab edge)
            {
                // EdgeHTML 无消息通道，快捷键/搜索/右键都走 marker 轮询；每轮只处理一个
                // marker，避免串音
                string pageKey = await edge.PollPageKeyAsync();
                if (!string.IsNullOrEmpty(pageKey))
                {
                    var parsed = PageKeyMarkers.Parse(pageKey);
                    if (parsed != null)
                    {
                        OnMetroPageKey(parsed.Value);
                        return;
                    }
                }

                string ntpQuery = await edge.PollNtpSearchAsync();
                if (!string.IsNullOrEmpty(ntpQuery))
                {
                    OnNtpSearchRequested(ntpQuery);
                    return;
                }

                string raw = await edge.PollContextMenuAsync();
                if (!string.IsNullOrEmpty(raw))
                    ShowEdgeHtmlContextMenu(raw);
            }
        }

        // 焦点在网页内容内时的快捷键（WebView2 走事件桥、EdgeHTML 走上方轮询；
        // 焦点在 Chrome 区时由 Page_KeyDown 处理，两条路径不会重叠）
        private void OnMetroPageKey(PageShortcutKey key, string source = "page")
        {
            switch (key)
            {
                case PageShortcutKey.Find:
                    ShowBottomBar();
                    FindBar.Show();
                    break;
                case PageShortcutKey.FindNext:
                    if (FindBar.Visibility == Visibility.Visible)
                        _ = RunFindAsync(FindBar.Query, "next");
                    break;
                case PageShortcutKey.FindPrevious:
                    if (FindBar.Visibility == Visibility.Visible)
                        _ = RunFindAsync(FindBar.Query, "prev");
                    break;
                case PageShortcutKey.CloseFind:
                    if (FindBar.Visibility == Visibility.Visible)
                        FindBar_CloseRequested();
                    break;
                case PageShortcutKey.NewTab:
                    _ = _tabManager.CreateTabAsync(_defaultEngine, "about:blank", false, true);
                    break;
                case PageShortcutKey.RestoreClosedTab:
                    RestoreClosedTab();
                    break;
                case PageShortcutKey.NewInPrivateWindow:
                    _ = OpenInPrivateWindowAsync();
                    break;
                case PageShortcutKey.CloseTab:
                    var currentItem = FindViewItem(_tabManager.CurrentTab);
                    if (currentItem != null)
                        _ = _tabManager.CloseTabAsync(currentItem);
                    break;
                case PageShortcutKey.FocusUrl:
                    ShowBottomBar();
                    AddressBar.FocusUrl();
                    break;
                case PageShortcutKey.ToggleFullscreen:
                    ToggleFullscreen();
                    break;
                case PageShortcutKey.ReaderMode:
                    ToggleReaderMode();
                    break;
                case PageShortcutKey.SwipeBack:
                    {
                        if (!IsSwipeNavigationEnabled()) break;
                        _hostSwipeDetector.Reset();   // 页面桥已导航，清掉并行的宿主累计
                        var backTab = _tabManager?.CurrentTab;
                        if (backTab == null || !backTab.CanGoBack)
                        {
                            Services.Diagnostics.Log($"[Gesture] Metro 滑动后退跳过 source={source} canGoBack=false");
                            break;
                        }
                        if (!SwipeGestureGate.TryAccept(1000))
                        {
                            Services.Diagnostics.Log($"[Gesture] Metro 滑动后退去重忽略 source={source}");
                            break;
                        }
                        Services.Diagnostics.Log($"[Gesture] Metro 滑动后退 source={source}");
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
                            Services.Diagnostics.Log($"[Gesture] Metro 滑动前进跳过 source={source} canGoForward=false");
                            break;
                        }
                        if (!SwipeGestureGate.TryAccept(1000))
                        {
                            Services.Diagnostics.Log($"[Gesture] Metro 滑动前进去重忽略 source={source}");
                            break;
                        }
                        Services.Diagnostics.Log($"[Gesture] Metro 滑动前进 source={source}");
                        _ = forwardTab.GoForwardAsync();
                        break;
                    }
            }
        }

        // 经典 NTP 页提交搜索词 → 当前标签导航到搜索引擎（与主窗口行为一致）
        private async void OnNtpSearchRequested(string query)
        {
            var tab = _tabManager?.CurrentTab;
            if (tab == null || string.IsNullOrWhiteSpace(query)) return;
            string searchEngine = "Google";
            try { searchEngine = await SettingsManager.GetAsync("SearchEngine") ?? "Google"; } catch { }
            await tab.NavigateAsync(UrlInputResolver.BuildSearchUrl(query, searchEngine));
        }

        private void ShowEdgeHtmlContextMenu(string raw)
        {
            // marker 格式：kind|x|y|encodeURIComponent(值)|editable|hasSelection
            var parts = raw.Split('|');
            if (parts.Length < 3) return;
            string kind = parts[0];
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
                return;
            string val = parts.Length > 3 ? Uri.UnescapeDataString(parts[3]) : "";

            var edge = _tabManager?.CurrentTab as EdgeHtmlTab;
            var args = new TabContextMenuEventArgs
            {
                CanGoBack = edge?.CanGoBack ?? false,
                CanGoForward = edge?.CanGoForward ?? false,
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

            OnTabContextMenuRequested(args);
        }

        private static void CopyText(string text)
        {
            try
            {
                var dp = new DataPackage();
                dp.SetText(text);
                Clipboard.SetContent(dp);
            }
            catch { }
        }

        // 网页右键菜单固定使用 Metro 深色色板，与主窗口皮肤隔离。
        private static void ApplyMetroMenuTheme(MenuFlyout flyout)
        {
            var style = new Style(typeof(MenuFlyoutPresenter));
            style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, ElementTheme.Dark));
            style.Setters.Add(new Setter(MenuFlyoutPresenter.BackgroundProperty, MetroColorPalette.PanelBrush));
            style.Setters.Add(new Setter(MenuFlyoutPresenter.ForegroundProperty, MetroColorPalette.ForegroundBrush));
            style.Setters.Add(new Setter(MenuFlyoutPresenter.BorderBrushProperty, MetroColorPalette.BorderBrush));
            style.Setters.Add(new Setter(MenuFlyoutPresenter.BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(MenuFlyoutPresenter.CornerRadiusProperty, new CornerRadius(0)));
            flyout.MenuFlyoutPresenterStyle = style;
        }

        // ---- 缩略图网格（淡入动画） ----
        // 诊断输出：VS 输出窗口即时可见 + crash.log 落盘（含完整堆栈）
        private static void MetroDebug(string msg)
        {
            System.Diagnostics.Debug.WriteLine("[Metro] " + msg);
            Services.Diagnostics.Log("[Metro] " + msg);
        }

        // ---- 底部 Tabs 面板（IE11 形态；Flyout 承载以覆盖 WebView） ----
        private void ToggleTabsPanel()
        {
            if (_tabsPanelOpen) CloseTabsPanel();
            else OpenTabsPanel();
        }

        private void OpenTabsPanel()
        {
            if (_tabsPanelOpen || _tabsPanel == null || _tabsPanelFlyout == null) return;
            if (_tabsPanelOpen) return;
            if (_settingsOpen) CloseSettingsPanel();
            if (_favoritesOpen) CloseFavoritesPanel();
            if (_gridOpen) CloseGrid();
            if (_commandBarOpen) CloseCommandBar();
            if (_sweptPaneOpen) CloseSweptPane();
            ShowBottomBar();

            _tabsPanelOpen = true;
            _tabsPanel.Width = Math.Max(ActualWidth - 2, 480);
            _tabsPanel.Refresh(_tabManager.Tabs, FindViewItem(_tabManager.CurrentTab));
            _tabsPanelFlyout.ShowAt(BottomBar);
        }

        private void CloseTabsPanel()
        {
            if (!_tabsPanelOpen) return;
            _tabsPanelOpen = false;
            _tabsPanelFlyout?.Hide();
        }

        private void TabsPanel_TabSelected(TabViewItem viewItem)
        {
            CloseTabsPanel();
            _ = _tabManager.SwitchToTabAsync(viewItem);
            FocusCurrentTabContent();
        }

        private async void TabsPanel_TabCloseRequested(TabViewItem viewItem)
        {
            await _tabManager.CloseTabAsync(viewItem);
            if (!_tabsPanelOpen) return;
            if (_tabManager.Tabs.Count == 0)
            {
                CloseTabsPanel();
                return;
            }
            _tabsPanel?.Refresh(_tabManager.Tabs, FindViewItem(_tabManager.CurrentTab));
        }

        private void TabsPanel_NewTabRequested()
        {
            CloseTabsPanel();
            _ = _tabManager.CreateTabAsync(_defaultEngine, "about:blank", false, true);
        }

        private void TabsPanel_ExpandRequested()
        {
            CloseTabsPanel();
            OpenGrid();
        }

        private async void TabsPanel_CloseAllRequested()
        {
            CloseTabsPanel();
            await CloseAllTabsAsync();
        }

        private void TabsPanel_DismissRequested() => CloseTabsPanel();

        private void ToggleGrid()
        {
            MetroDebug($"ToggleGrid: 当前状态={(_gridOpen ? "开" : "关")}");
            if (_gridOpen) CloseGrid();
            else OpenGrid();
        }

        private void OpenGrid()
        {
            MetroDebug($"OpenGrid: 标签数={_tabManager.Tabs.Count} 当前={(_tabManager.CurrentTab == null ? "null" : _tabManager.CurrentTab.Title)}");
            if (_favoritesOpen) CloseFavoritesPanel();
            if (_tabsPanelOpen) CloseTabsPanel();
            if (_settingsOpen) CloseSettingsPanel();
            if (_sweptPaneOpen) CloseSweptPane();
            _gridOpen = true;
            ShowBottomBar();   // 网格覆盖全屏时保持 chrome 一致
            // 覆盖层始终 Visible(构造即可见,窗口显示时完成首次布局——延迟可见化的
            // ScrollViewer 首次真实布局会冻结本 AppWindow 的 UI 线程),这里只恢复
            // 命中与透明度。打开期间收起网页容器,避免 EdgeHTML WebView 气泡区遮挡。
            SetWebContentVisible(false);
            TabGridOverlay.IsHitTestVisible = true;
            MetroDebug($"OpenGrid 可见后: Overlay Actual={TabGridOverlay.ActualWidth}x{TabGridOverlay.ActualHeight}");
            try
            {
                TabGridOverlay.Refresh(_tabManager.Tabs, FindViewItem(_tabManager.CurrentTab));
            }
            catch (Exception ex)
            {
                MetroDebug($"标签网格刷新异常: {ex}");
            }
            var sb = new Storyboard();
            var fade = new DoubleAnimation { From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(160) };
            Storyboard.SetTarget(fade, TabGridOverlay);
            Storyboard.SetTargetProperty(fade, "Opacity");
            sb.Children.Add(fade);
            sb.Completed += (s, e) => MetroDebug("标签视图淡入完成");
            sb.Begin();
            MetroDebug("OpenGrid 完成");
        }

        private void CloseGrid()
        {
            _gridOpen = false;
            var sb = new Storyboard();
            var fade = new DoubleAnimation { From = 1, To = 0, Duration = TimeSpan.FromMilliseconds(120) };
            Storyboard.SetTarget(fade, TabGridOverlay);
            Storyboard.SetTargetProperty(fade, "Opacity");
            sb.Completed += (s, e) =>
            {
                // 淡出完成后恢复网页容器并取消命中(控件保持 Visible,避免触发延迟布局)
                SetWebContentVisible(true);
                TabGridOverlay.IsHitTestVisible = false;
                TabGridOverlay.Opacity = 0;
            };
            sb.Begin();
        }

        private void RefreshGridIfOpen()
        {
            if (_gridOpen)
            {
                MetroDebug("RefreshGridIfOpen: 重建网格");
                TabGridOverlay.Refresh(_tabManager.Tabs, FindViewItem(_tabManager.CurrentTab));
            }
        }

        private void RefreshTabsPanelIfOpen()
        {
            if (_tabsPanelOpen)
                _tabsPanel?.Refresh(_tabManager.Tabs, FindViewItem(_tabManager.CurrentTab));
        }

        // 标签视图开启期间收起全部网页容器(当前标签也收起,由 TabManager 的切换语义恢复),
        // 避免 EdgeHTML WebView 气泡区问题影响覆盖层渲染;关闭时仅恢复当前标签可见
        private void SetWebContentVisible(bool show)
        {
            try
            {
                foreach (var item in _tabManager.Tabs)
                {
                    var c = item.ContentContainer;
                    if (c == null) continue;
                    c.Visibility = show
                        ? (item == FindViewItem(_tabManager.CurrentTab) ? Visibility.Visible : Visibility.Collapsed)
                        : Visibility.Collapsed;
                }
                MetroDebug($"SetWebContentVisible({show}): 已切 {_tabManager.Tabs.Count} 个网页容器");
            }
            catch (Exception ex)
            {
                MetroDebug($"SetWebContentVisible 异常: {ex}");
            }
        }

        private void FadeContentIn()
        {
            ContentPanel.Opacity = 0.55;
            var sb = new Storyboard();
            var fade = new DoubleAnimation { From = 0.55, To = 1, Duration = TimeSpan.FromMilliseconds(130) };
            Storyboard.SetTarget(fade, ContentPanel);
            Storyboard.SetTargetProperty(fade, "Opacity");
            sb.Children.Add(fade);
            sb.Begin();
        }

        private TabViewItem? FindViewItem(IBrowserTab? tab)
        {
            if (tab == null) return null;
            foreach (var item in _tabManager.Tabs)
                if (item.Tab == tab) return item;
            return null;
        }

        private void TabGrid_TabSelected(TabViewItem viewItem)
        {
            MetroDebug($"网格选择标签: {viewItem.Tab.Title}");
            CloseGrid();
            _ = _tabManager.SwitchToTabAsync(viewItem);
        }

        private void TabGrid_TabCloseRequested(TabViewItem viewItem)
        {
            MetroDebug($"网格关闭标签: {viewItem.Tab.Title}");
            _ = _tabManager.CloseTabAsync(viewItem);
            RefreshGridIfOpen();
        }

        private void TabGrid_NewTabRequested()
        {
            MetroDebug("网格新建标签");
            CloseGrid();
            _ = _tabManager.CreateTabAsync(_defaultEngine, "about:blank", false, true);
        }

        private void TabGrid_DismissRequested() => CloseGrid();

        // ---- 键盘（Metro 窗口独立快捷键，不经过全局 ShortcutManager） ----
        private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Control) _ctrlDown = true;
            else if (e.Key == VirtualKey.Shift) _shiftDown = true;

            var ctrl = _ctrlDown;
            var shift = _shiftDown;

            if (ctrl)
            {
                if (TryHandleCtrlNumber(e.Key)) { e.Handled = true; return; }
                switch (e.Key)
                {
                    case VirtualKey.Tab:
                        e.Handled = true;
                        CycleTab(shift ? -1 : 1);
                        break;
                    case VirtualKey.T:
                        e.Handled = true;
                        if (shift) RestoreClosedTab();
                        else _ = _tabManager.CreateTabAsync(_defaultEngine, "about:blank", false, true);
                        break;
                    case VirtualKey.W:
                        e.Handled = true;
                        var wTarget = FindViewItem(_tabManager.CurrentTab);
                        if (wTarget != null)
                            _ = _tabManager.CloseTabAsync(wTarget);
                        break;
                    case VirtualKey.L:
                        e.Handled = true;
                        AddressBar.FocusUrl();
                        break;
                    case VirtualKey.N:
                        e.Handled = true;
                        if (shift) _ = OpenInPrivateWindowAsync();   // Ctrl+Shift+N：新建 InPrivate 窗口
                        else _ = _tabManager.CreateTabAsync(_defaultEngine, "about:blank", false, true);
                        break;
                    case VirtualKey.R:
                        e.Handled = true;
                        if (shift) ToggleReaderMode();   // Ctrl+Shift+R：进入/退出阅读模式
                        else _ = _tabManager.CurrentTab?.RefreshAsync();
                        break;
                    case VirtualKey.F:
                        e.Handled = true;
                        ShowBottomBar();
                        FindBar.Show();
                        break;
                }
            }
            else if (e.Key == VirtualKey.F5)
            {
                e.Handled = true;
                _ = _tabManager.CurrentTab?.RefreshAsync();
            }
            else if (e.Key == VirtualKey.F11)
            {
                e.Handled = true;
                ToggleFullscreen();
            }
            else if (e.Key == VirtualKey.Escape)
            {
                // Esc 逐层收起：查找栏 → 设置面板 → 收藏夹 → 标签面板 → 命令栏 → 缩略图网格 → 全屏
                if (FindBar.Visibility == Visibility.Visible)
                {
                    e.Handled = true;
                    FindBar_CloseRequested();
                }
                else if (_settingsOpen)
                {
                    e.Handled = true;
                    CloseSettingsPanel();
                }
                else if (_favoritesOpen)
                {
                    e.Handled = true;
                    CloseFavoritesPanel();
                }
                else if (_tabsPanelOpen)
                {
                    e.Handled = true;
                    CloseTabsPanel();
                }
                else if (_commandBarOpen)
                {
                    e.Handled = true;
                    CloseCommandBar();
                }
                else if (_gridOpen)
                {
                    e.Handled = true;
                    CloseGrid();
                }
                else if (_tabManager?.CurrentTab is IBrowserTab readerTab && _readerModeUrls.ContainsKey(readerTab))
                {
                    e.Handled = true;
                    ToggleReaderMode();
                }
                else if (_isFullscreen && !_bottomBarHidden)
                {
                    // 全屏下 Esc 先收起临时唤出的底栏，再按一次才退出全屏
                    e.Handled = true;
                    HideBottomBar();
                }
                else if (_isFullscreen)
                {
                    e.Handled = true;
                    ToggleFullscreen();
                }
            }
        }

        private void RestoreClosedTab()
        {
            if (_tabManager.TryReopenClosedTab(out EngineType engine, out string url, out _))
                _ = _tabManager.CreateTabAsync(engine, url, false, true);
            else
                NotificationService.ShowToast("恢复标签", "没有可恢复的标签");
        }

        // Ctrl+Tab / Ctrl+Shift+Tab → 循环切换标签（与主窗口 ShortcutManager 一致）
        private void CycleTab(int delta)
        {
            var list = _tabManager.Tabs;
            if (list.Count == 0) return;
            var currentItem = FindViewItem(_tabManager.CurrentTab);
            int idx = currentItem != null ? _tabManager.GetTabIndex(currentItem) : 0;
            if (idx < 0) idx = 0;
            else idx = (idx + delta + list.Count) % list.Count;
            _ = _tabManager.SwitchToTabAsync(list[idx]);
        }

        // Ctrl+1..8 → 第 N 个标签；Ctrl+9 → 最后一个标签
        private bool TryHandleCtrlNumber(VirtualKey key)
        {
            int target = -1;
            switch (key)
            {
                case VirtualKey.Number1: target = 0; break;
                case VirtualKey.Number2: target = 1; break;
                case VirtualKey.Number3: target = 2; break;
                case VirtualKey.Number4: target = 3; break;
                case VirtualKey.Number5: target = 4; break;
                case VirtualKey.Number6: target = 5; break;
                case VirtualKey.Number7: target = 6; break;
                case VirtualKey.Number8: target = 7; break;
                case VirtualKey.Number9: target = -2; break;   // -2 = 最后一个
            }
            if (target == -1) return false;
            if (target == -2)
            {
                if (_tabManager.Tabs.Count == 0) return true;
                target = _tabManager.Tabs.Count - 1;
            }
            if (target >= _tabManager.Tabs.Count) return true;
            _ = _tabManager.SwitchToTabAsync(_tabManager.Tabs[target]);
            return true;
        }

        private void Page_KeyUp(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Control) _ctrlDown = false;
            else if (e.Key == VirtualKey.Shift) _shiftDown = false;
        }
    }
}
