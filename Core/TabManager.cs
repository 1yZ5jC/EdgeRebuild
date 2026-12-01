using EdgeRebuild.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;

namespace EdgeRebuild.Core
{
    public class TabManager
    {
        private readonly List<TabViewItem> _tabs = new List<TabViewItem>();
        private IBrowserTab? _currentTab;
        private readonly Stack<(string url, string title, EngineType engine)> _closedTabs = new Stack<(string, string, EngineType)>();
        private const int MaxClosedTabs = 20;

        private readonly Dictionary<IBrowserTab, DispatcherTimer> _suspendTimers = new Dictionary<IBrowserTab, DispatcherTimer>();
        private const int SuspendDelaySeconds = 120;
        private bool _enableTabSuspend = true;
        private string[] _suspendExclusions = Array.Empty<string>();   // 挂起排除关键词（URL 包含即跳过）
        private readonly UISettings _uiSettings = new UISettings();

        /// <summary>
        /// 会话恢复期间批量建标签时置 true，避免几十个标签同时播放创建动画。
        /// </summary>
        public bool SuppressCreationAnimation { get; set; }

        /// <summary>
        /// 会话懒恢复期间置 true：CreateTabAsync 不自动激活第一个标签，
        /// 由恢复方在标签条建好后统一选中。
        /// </summary>
        public bool SuppressAutoSwitch { get; set; }

        /// <summary>
        /// 会话懒恢复期间置 true：批量建标签/固定标签不逐次写会话，
        /// 避免防抖写入只保存了半截标签列表；恢复完由调用方统一保存一次。
        /// </summary>
        public bool SuppressSessionSave { get; set; }

        private StackPanel? _tabBarPanel;
        private Panel? _contentContainer;
        private readonly Func<SkinManager.SkinColors>? _colorProvider;

        // 无标签条模式（Metro 窗口）：标签 UI 不构建，靠 TabCreated/TabChanged 事件驱动
        private bool IsTabBarlessMode => _tabBarPanel == null;

        public event Action<TabViewItem>? TabCreated;
        public event Action<TabViewItem>? TabChanged;
        public event Action<TabViewItem>? TabTitleChanged;   // 标题变化（不触发 TabChanged，避免抢焦点）
        public event Action<int>? TabCountChanged;
        public event Action<TabViewItem>? TabClosed;
        public event Action<IBrowserTab, bool>? TabSuspendedChanged;
        public event Action<IBrowserTab, string>? TabUrlChanged;
        public event Action<IBrowserTab, bool>? TabCanGoBackChanged;
        public event Action<IBrowserTab, bool>? TabCanGoForwardChanged;
        public event Action<string>? NewWindowRequested;
        public event Action<TabContextMenuEventArgs>? ContextMenuRequested;
        public event Action? TabOrderChanged;
        public event Action<PageShortcutKey>? PageKeyPressed;
        public event Action<string>? PageMarkActionRequested;
        public event Action<string>? TtsTextRequested;
        public event Action<string>? NtpSearchRequested;
        public event Action<TabViewItem>? TabHoverStarted;   // 标签悬停（缩略图预览用）
        public event Action<TabViewItem>? TabHoverEnded;
        public event Action<IBrowserTab, string>? TabScrolled;   // 页面滚动回报（Metro 底栏自动隐藏）

        /// <summary>关闭标签时记录（url, title, engine）；任务栏跳转菜单使用。</summary>
        public static event Action<string, string, EngineType>? ClosedTabRecorded;

        /// <summary>关闭标签列表被清空；跳转菜单同步移除最近关闭项。</summary>
        public static event Action? ClosedTabsCleared;

        public IReadOnlyList<TabViewItem> Tabs => _tabs;
        // 无标签时运行时为 null；保留非可空签名以匹配既有调用约定（调用方先看 TabCount/判空）。
        public IBrowserTab CurrentTab => _currentTab!;
        public int TabCount => _tabs.Count;
        public bool IsTabSuspendEnabled => _enableTabSuspend;

        public const int PinnedTabWidth = 36;

        public TabManager(Func<SkinManager.SkinColors>? colorProvider = null)
        {
            _colorProvider = colorProvider;
            _ = LoadSettingsAsync();
        }

        public void Initialize(StackPanel? tabBarPanel, Panel contentContainer)
        {
            _tabBarPanel = tabBarPanel;
            _contentContainer = contentContainer;
        }

        private SkinManager.SkinColors GetColors() => _colorProvider?.Invoke() ?? ThemeManager.Colors;

        private async Task LoadSettingsAsync()
        {
            var setting = await SettingsManager.GetAsync("EnableTabSuspend") ?? "True";
            _enableTabSuspend = (setting == "True" || setting == "true");
            try
            {
                string list = await SettingsManager.GetAsync("SuspendExcludeList") ?? "";
                _suspendExclusions = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
            catch
            {
                _suspendExclusions = Array.Empty<string>();
            }
        }

        /// InPrivate 窗口：不写历史、不存会话，所有标签使用隐身主页
        public bool IsInPrivateWindow { get; set; }

        /// <summary>
        /// 是否把标签列表写入共享会话（SessionTabs）。Metro IE 独立窗口必须置 false，
        /// 否则两个窗口互相覆盖对方恢复快照（ScheduleSave 是全量替换）。
        /// </summary>
        public bool ParticipatesInSession { get; set; } = true;

        /// <summary>多窗口会话槽位：0=主窗口，1..n=副主窗口（WindowManager 分配）。</summary>
        public int SessionSlot { get; set; }

        private bool CanPersistSession => !IsInPrivateWindow && ParticipatesInSession;

        // 历史标题待修正表：导航瞬间以 URL 占位入库，TitleChanged 后回填真实标题
        private readonly Dictionary<IBrowserTab, (string Url, HistoryItem Item)> _pendingHistoryTitles
            = new Dictionary<IBrowserTab, (string, HistoryItem)>();

        public async Task<TabViewItem> CreateTabAsync(
            EngineType engine, string? url = null, bool isPinned = false, bool isMetroHome = false,
            bool deferNavigation = false, string? pendingTitle = null)
        {
            // PDF 需要 pdf.js（WebView2）：即使调用方指定 EdgeHTML（如地址栏直接输入
            // 本地 PDF 路径），也自动改用 WebView2，避免 EdgeHTML 下载/空白页。
            if (!string.IsNullOrEmpty(url)
                && DocumentOpenService.TryGetDocumentKind(url, out var docKind)
                && docKind == DocumentKind.Pdf)
            {
                engine = EngineType.WebView2;
            }

            // 未安装 WebView2 Evergreen Runtime 时自动回退 EdgeHTML，
            // 并通知 App 显示安装提示；否则 WebView2 标签会停在空白页且没有任何说明。
            if (engine == EngineType.WebView2 && !WebView2Runtime.IsAvailable)
            {
                engine = EngineType.EdgeHtml;
                WebView2Runtime.NotifyMissing();
            }

            IBrowserTab tab = engine == EngineType.WebView2 ? new WebView2Tab() : new EdgeHtmlTab();
            if (isMetroHome) tab.SetMetroHome();
            if (IsInPrivateWindow) tab.SetInPrivate();

            var viewItem = new TabViewItem
            {
                Tab = tab,
                IsSuspended = false,
                IsPinned = false,
                OriginalTitle = null
            };

            // 会话懒恢复：只建标签条与内容宿主，不初始化引擎、不导航；
            // 首次 SwitchToTabAsync 时才真正加载页面。
            bool isLazy = deferNavigation && !string.IsNullOrEmpty(url);
            if (isLazy)
            {
                viewItem.LazyUrl = url;
                viewItem.FallbackUrl = url;
                viewItem.FallbackTitle = pendingTitle;
            }

            BuildTabUI(viewItem);
            BindTabEvents(viewItem);
            if (isLazy) ApplyLazyTabVisual(viewItem, pendingTitle, url);

            _tabs.Add(viewItem);
            TabCreated?.Invoke(viewItem);

            if (!isLazy)
            {
                if (!string.IsNullOrEmpty(url))
                {
                    // 阅读器标签恢复 / 本地 PDF·EPUB / 网络文档：统一走文档打开流程，
                    // 不能把 ms-local-stream / pdfviewer.local 旧地址直接 Navigate。
                    if (!await DocumentOpenService.TryNavigateAsync(tab, url))
                        await tab.NavigateAsync(url);
                }
                else
                {
                    await tab.NavigateAsync("about:blank");
                }
            }

            TabCountChanged?.Invoke(_tabs.Count);

            if (_currentTab == null && !SuppressAutoSwitch)
                await SwitchToTabAsync(viewItem);

            if (isPinned && !viewItem.IsPinned)
                await TogglePinTabAsync(viewItem);

            if (CanPersistSession && !SuppressSessionSave) SessionManager.ScheduleSave(SessionSlot, _tabs);

            return viewItem;
        }

        /// <summary>
        /// 懒标签在页面加载前先显示上次标题（旧会话没有标题时显示 URL）。
        /// </summary>
        private static void ApplyLazyTabVisual(TabViewItem viewItem, string? title, string? url)
        {
            if (viewItem.TitleText == null) return;
            string safeUrl = url ?? "";
            string? display = title;
            if (string.IsNullOrWhiteSpace(display))
            {
                try
                {
                    var uri = new Uri(safeUrl);
                    display = string.IsNullOrEmpty(uri.Host) ? safeUrl : uri.Host + uri.PathAndQuery;
                }
                catch { display = safeUrl; }
            }
            viewItem.TitleText.Text = display;
            ToolTipService.SetToolTip(viewItem.TitleText, safeUrl);
        }

        /// <summary>
        /// 首次激活懒标签：走与普通建标签相同的文档打开流程。
        /// 不阻塞切换（页面在后台继续加载），LoadingChanged 会驱动加载环。
        /// </summary>
        private async Task LoadDeferredTabAsync(TabViewItem viewItem, string url)
        {
            try
            {
                if (!await DocumentOpenService.TryNavigateAsync(viewItem.Tab, url))
                    await viewItem.Tab.NavigateAsync(url);
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[会话恢复] 懒加载失败 url={url}: {ex.Message}");
                // 保留待加载地址：之后再次切回或点刷新可重试，而不是永久空白。
                if (string.IsNullOrEmpty(viewItem.LazyUrl)) viewItem.LazyUrl = url;
                RunOnUiThread(() =>
                {
                    if (viewItem.LoadingRing != null)
                        viewItem.LoadingRing.Visibility = Visibility.Collapsed;
                });
            }
        }

        private void BuildTabUI(TabViewItem viewItem)
        {
            if (_contentContainer == null)
                throw new InvalidOperationException("TabManager not initialized. Call Initialize() first.");

            var tab = viewItem.Tab;
            var colors = GetColors();

            // 无标签条模式（Metro 窗口）：不构建顶部标签 UI，仅内容容器
            if (_tabBarPanel != null && colors != null)
            {
                var tabBorder = new Border
                {
                    Height = 32,
                    Background = colors.TabInactiveBackground,
                    BorderBrush = ThemeManager.GetSeparatorBrush(),
                    BorderThickness = new Thickness(0, 0, 1, 0),
                    Padding = new Thickness(0, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Stretch,
                    Width = LayoutManager.MaxTabWidth
                };

                var tabPanel = new Grid
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 0, 4, 0)
                };
                tabPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                tabPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var engineMark = new TextBlock
                {
                    Text = tab.Engine == EngineType.EdgeHtml ? "E" : "W",
                    Foreground = tab.Engine == EngineType.EdgeHtml
                        ? new SolidColorBrush(Colors.DodgerBlue)
                        : new SolidColorBrush(Colors.MediumSeaGreen),
                    FontSize = 11,
                    FontWeight = Windows.UI.Text.FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 4, 0)
                };
                var faviconPlaceholder = new FontIcon
                {
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    Glyph = "\xE774",
                    FontSize = 12,
                    Foreground = ThemeManager.GetMutedForegroundBrush(),
                    Margin = new Thickness(0, 0, 2, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                var faviconImage = new Image
                {
                    Width = 14,
                    Height = 14,
                    Margin = new Thickness(0, 0, 2, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = Visibility.Collapsed
                };
                var titleText = new TextBlock
                {
                    Text = "新标签页",
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontSize = 10,
                    Foreground = colors.ForegroundBrush,
                    VerticalAlignment = VerticalAlignment.Center
                };
                ToolTipService.SetToolTip(titleText, "新标签页");

                var suspendedIndicator = new TextBlock
                {
                    Text = "\uE708",
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = 10,
                    Foreground = ThemeManager.GetMutedForegroundBrush(),
                    Margin = new Thickness(0, 0, 2, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = Visibility.Collapsed
                };

                var loadingRing = new ProgressRing
                {
                    Width = 20,
                    Height = 20,
                    Margin = new Thickness(0, 0, 2, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = Visibility.Collapsed,
                    IsActive = true,
                    RenderTransform = new ScaleTransform { ScaleX = 0.5, ScaleY = 0.5 },
                    RenderTransformOrigin = new Point(0.5, 0.5)
                };

                var infoPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var audioIndicator = new FontIcon
                {
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    Glyph = "\xE767",   // Volume
                    FontSize = 11,
                    Foreground = ThemeManager.GetMutedForegroundBrush(),
                    Margin = new Thickness(0, 0, 2, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = Visibility.Collapsed
                };
                infoPanel.Children.Add(engineMark);
                infoPanel.Children.Add(faviconPlaceholder);
                infoPanel.Children.Add(faviconImage);
                infoPanel.Children.Add(loadingRing);
                infoPanel.Children.Add(suspendedIndicator);
                infoPanel.Children.Add(titleText);
                infoPanel.Children.Add(audioIndicator);
                Grid.SetColumn(infoPanel, 0);
                tabPanel.Children.Add(infoPanel);

                var closeBtn = new Button
                {
                    Content = "\xE711",
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = 10,
                    Foreground = colors.MutedForegroundBrush,
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(0),
                    Width = 20,
                    Height = 20,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 0, 4, 0)
                };
                Grid.SetColumn(closeBtn, 1);
                tabPanel.Children.Add(closeBtn);
                AutomationProperties.SetName(closeBtn, $"关闭标签页：{tab.Title ?? "新标签页"}");

                // 选中标签顶部强调条（Edge/Fluent 风格，高对比标识当前标签）
                var accentBar = new Border
                {
                    Height = 2,
                    VerticalAlignment = VerticalAlignment.Top,
                    Background = colors.AccentBrush ?? new SolidColorBrush(Colors.DodgerBlue),
                    Visibility = Visibility.Collapsed,
                    IsHitTestVisible = false
                };

                var tabRoot = new Grid();
                tabRoot.Children.Add(tabPanel);
                tabRoot.Children.Add(accentBar);
                tabBorder.Child = tabRoot;

                _tabBarPanel.Children.Add(tabBorder);
                AnimateTabCreation(tabBorder);

                viewItem.Container = tabBorder;
                viewItem.TitleText = titleText;
                viewItem.CloseButton = closeBtn;
                viewItem.FaviconImage = faviconImage;
                viewItem.FaviconPlaceholder = faviconPlaceholder;
                viewItem.EngineMark = engineMark;
                viewItem.SuspendedIndicator = suspendedIndicator;
                viewItem.LoadingRing = loadingRing;
                viewItem.TabAccentBar = accentBar;
                viewItem.AudioIndicator = audioIndicator;
                closeBtn.Click += (s, e) => _ = CloseTabAsync(viewItem);

                // 悬停缩略图预览（旧版 Edge 标签悬停卡片）：宿主决定是否展示
                tabBorder.PointerEntered += (s, e) => TabHoverStarted?.Invoke(viewItem);
                tabBorder.PointerExited += (s, e) => TabHoverEnded?.Invoke(viewItem);
            }

            var contentBorder = new Border
            {
                Child = tab.ViewElement,
                Visibility = Visibility.Collapsed,
                Background = _contentContainer.Background
            };
            _contentContainer.Children.Add(contentBorder);
            viewItem.ContentContainer = contentBorder;
        }

        /// <summary>
        /// 新建标签：淡入 + 轻微缩放（120ms）。会话恢复期间由
        /// SuppressCreationAnimation 关闭，避免批量标签同时动画。
        /// </summary>
        private void AnimateTabCreation(FrameworkElement container)
        {
            if (SuppressCreationAnimation || !_uiSettings.AnimationsEnabled) return;
            try
            {
                container.Opacity = 0;
                var scale = new ScaleTransform { ScaleX = 0.92, ScaleY = 0.92 };
                container.RenderTransform = scale;
                container.RenderTransformOrigin = new Point(0.5, 0.5);

                var sb = new Storyboard();
                var fade = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(120),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(fade, container);
                Storyboard.SetTargetProperty(fade, "Opacity");

                var scaleX = new DoubleAnimation
                {
                    From = 0.92,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(120),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(scaleX, scale);
                Storyboard.SetTargetProperty(scaleX, "ScaleX");

                var scaleY = new DoubleAnimation
                {
                    From = 0.92,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(120),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(scaleY, scale);
                Storyboard.SetTargetProperty(scaleY, "ScaleY");

                sb.Children.Add(fade);
                sb.Children.Add(scaleX);
                sb.Children.Add(scaleY);
                sb.Completed += (s, e) =>
                {
                    if (ReferenceEquals(container.RenderTransform, scale))
                    {
                        container.RenderTransform = null;
                        container.Opacity = 1;
                    }
                };
                sb.Begin();
            }
            catch
            {
                container.Opacity = 1;
                container.RenderTransform = null;
            }
        }

        private static void RunOnUiThread(Action action)
        {
            var dispatcher = CoreWindow.GetForCurrentThread()?.Dispatcher;
            if (dispatcher == null) return;
            _ = dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action());
        }

        // 历史占位入库：标题先记 URL，TitleChanged 后修正（见 BindTabEvents）
        private async Task RecordHistoryPlaceholderAsync(IBrowserTab tab, string url)
        {
            try
            {
                var item = await HistoryManager.AddAsync(url, url);
                _pendingHistoryTitles[tab] = (url, item);
            }
            catch { }
        }

        private void BindTabEvents(TabViewItem viewItem)
        {
            var tab = viewItem.Tab;

            tab.TitleChanged += (title) =>
            {
                RunOnUiThread(() =>
                {
                    if (viewItem.TitleText == null) return;   // 无标签条模式（Metro）没有标题 UI
                    string displayTitle = string.IsNullOrEmpty(title) ? "新标签页" : title;
                    if (tab.IsSuspended) displayTitle = "[已挂起] " + displayTitle;
                    viewItem.TitleText.Text = displayTitle;
                    ToolTipService.SetToolTip(viewItem.TitleText, displayTitle);
                    TabTitleChanged?.Invoke(viewItem);
                });

                // 真实标题到达 → 修正占位历史记录（URL 未再变化才修正）
                if (_pendingHistoryTitles.TryGetValue(tab, out var pending)
                    && !IsInPrivateWindow
                    && !string.IsNullOrEmpty(title)
                    && pending.Url == tab.CurrentUrl)
                {
                    _pendingHistoryTitles.Remove(tab);
                    _ = HistoryManager.UpdateTitleAsync(pending.Item, title);
                }
            };

            tab.UrlChanged += (url) =>
            {
                // 真实 URL 已到达：清掉懒恢复兜底，后续显示/保存都以引擎为准。
                viewItem.FallbackUrl = null;
                viewItem.FallbackTitle = null;
                TabUrlChanged?.Invoke(tab, url);
                if (CanPersistSession) SessionManager.ScheduleSave(SessionSlot, _tabs);
                // 历史统一在此记录（主窗口地址栏提交处不再重复添加）；NTP/磁贴主页不入库
                if (!IsInPrivateWindow && !string.IsNullOrEmpty(url)
                    && url != "about:blank" && !Controls.ToolbarControl.IsNtpUrl(url))
                {
                    _ = RecordHistoryPlaceholderAsync(tab, url);
                }
            };

            tab.CanGoBackChanged += (can) => TabCanGoBackChanged?.Invoke(tab, can);
            tab.CanGoForwardChanged += (can) => TabCanGoForwardChanged?.Invoke(tab, can);

            tab.FaviconChanged += (faviconUrl) => UpdateFavicon(viewItem, faviconUrl);

            // 消息通道事件仅 WebView2Tab 具备（EdgeHTML 由宿主轮询 marker，见 IBrowserTab 注），
            // 中继到 TabManager 级事件供页面订阅
            if (tab is WebView2Tab wv2Tab)
            {
                wv2Tab.PageShortcutKeyPressed += (key) => PageKeyPressed?.Invoke(key);
                wv2Tab.PageMarkActionRequested += (payload) => PageMarkActionRequested?.Invoke(payload);
                wv2Tab.TtsTextRequested += (text) => TtsTextRequested?.Invoke(text);
                wv2Tab.NtpSearchRequested += (query) => NtpSearchRequested?.Invoke(query);
                wv2Tab.ContextMenuRequested += (args) => ContextMenuRequested?.Invoke(args);
                // 后台音频指示：直接点亮/熄灭标签条喇叭（无需页面再订阅）
                wv2Tab.AudioPlayingChanged += (playing) => RunOnUiThread(() =>
                {
                    if (viewItem.AudioIndicator != null)
                        viewItem.AudioIndicator.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
                });
                wv2Tab.Scrolled += (info) => TabScrolled?.Invoke(tab, info);
            }

            tab.NewWindowRequested += (url) => NewWindowRequested?.Invoke(url);

            tab.LoadingChanged += (isLoading) =>
            {
                RunOnUiThread(() =>
                {
                    if (viewItem.LoadingRing != null)
                        viewItem.LoadingRing.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;

                    if (viewItem.FaviconImage != null && viewItem.FaviconPlaceholder != null)
                    {
                        if (isLoading)
                        {
                            viewItem.FaviconImage.Visibility = Visibility.Collapsed;
                            viewItem.FaviconPlaceholder.Visibility = Visibility.Collapsed;
                        }
                        else
                        {
                            if (viewItem.FaviconImage.Source != null)
                                viewItem.FaviconImage.Visibility = Visibility.Visible;
                            else
                                viewItem.FaviconPlaceholder.Visibility = Visibility.Visible;
                        }
                    }
                });
            };
        }

        private void UpdateFavicon(TabViewItem viewItem, string faviconUrl)
        {
            RunOnUiThread(() =>
            {
                if (viewItem.FaviconPlaceholder == null || viewItem.FaviconImage == null) return;   // 无标签条模式（Metro）没有 favicon UI（网格卡片自行加载）
                if (string.IsNullOrEmpty(faviconUrl) || !Uri.TryCreate(faviconUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                {
                    viewItem.FaviconPlaceholder.Visibility = Visibility.Visible;
                    viewItem.FaviconImage.Visibility = Visibility.Collapsed;
                    viewItem.FaviconImage.Source = null;
                    return;
                }
                try
                {
                    var bitmap = new BitmapImage { UriSource = uri };
                    viewItem.FaviconImage.Source = bitmap;
                    viewItem.FaviconImage.Visibility = Visibility.Visible;
                    viewItem.FaviconPlaceholder.Visibility = Visibility.Collapsed;
                }
                catch
                {
                    viewItem.FaviconImage.Visibility = Visibility.Collapsed;
                    viewItem.FaviconPlaceholder.Visibility = Visibility.Visible;
                }
            });
        }

        public void UpdateSuspendedState(IBrowserTab tab, bool suspended)
        {
            var viewItem = _tabs.FirstOrDefault(v => v.Tab == tab);
            if (viewItem == null) return;

            viewItem.IsSuspended = suspended;
            if (viewItem.SuspendedIndicator != null)
            {
                if (!viewItem.IsPinned)
                    viewItem.SuspendedIndicator.Visibility = suspended ? Visibility.Visible : Visibility.Collapsed;
            }
            string originalTitle = tab.Title ?? "新标签页";
            if (viewItem.TitleText != null)   // 无标签条模式（Metro）没有标题 UI
            {
                viewItem.TitleText.Text = suspended ? "[已挂起] " + originalTitle : originalTitle;
                // tooltip 顺带说明挂起收益，点击/切回即自动恢复
                ToolTipService.SetToolTip(viewItem.TitleText, suspended
                    ? $"{originalTitle}（后台已挂起以节省内存与 CPU，切回时自动恢复）"
                    : originalTitle);
            }
        }

        public async Task SwitchToTabAsync(TabViewItem viewItem)
        {
            if (viewItem == null || viewItem.Tab == _currentTab) return;

            var previousTab = _currentTab;
            _currentTab = viewItem.Tab;

            if (_currentTab.IsSuspended)
                await _currentTab.ResumeAsync();

            // 会话懒恢复：首次切到该标签时才加载页面。切换本身不等待加载完成。
            // 先记录待加载地址，等内容容器变为可见后再启动导航（WebView2 初始化要求控件已加载）。
            string? lazyUrl = viewItem.LazyUrl;
            viewItem.LazyUrl = null;

            var colors = GetColors();
            if (colors != null)
            {
                foreach (var item in _tabs)
                {
                    if (item.Container != null)
                        item.Container.Background = (item == viewItem) ? colors.TabActiveBackground : colors.TabInactiveBackground;
                    if (item.TabAccentBar != null)
                        item.TabAccentBar.Visibility = (item == viewItem) ? Visibility.Visible : Visibility.Collapsed;
                    if (item.ContentContainer != null)
                        item.ContentContainer.Visibility = (item == viewItem) ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            else
            {
                foreach (var item in _tabs)
                {
                    if (item.ContentContainer != null)
                        item.ContentContainer.Visibility = (item == viewItem) ? Visibility.Visible : Visibility.Collapsed;
                }
            }

            if (!string.IsNullOrEmpty(lazyUrl))
            {
                if (viewItem.LoadingRing != null)
                    viewItem.LoadingRing.Visibility = Visibility.Visible;
                _ = LoadDeferredTabAsync(viewItem, lazyUrl);
            }

            if (_enableTabSuspend && previousTab != null && previousTab != _currentTab)
                await SuspendTabAsync(previousTab);

            TabChanged?.Invoke(viewItem);
        }

        public async Task CloseTabAsync(TabViewItem viewItem, bool addToClosed = true)
        {
            if (viewItem == null || !_tabs.Contains(viewItem)) return;

            // 修复：只在需要保存到关闭列表时获取 URL
            if (addToClosed)
            {
                string url = !string.IsNullOrEmpty(viewItem.Tab.CurrentUrl)
                    ? viewItem.Tab.CurrentUrl
                    : (viewItem.FallbackUrl ?? "");
                if (!string.IsNullOrEmpty(url) && url != "about:blank")
                {
                    string title = viewItem.Tab.Title ?? viewItem.FallbackTitle ?? url;
                    _closedTabs.Push((url, title, viewItem.Tab.Engine));
                    while (_closedTabs.Count > MaxClosedTabs)
                        _closedTabs.Pop();

                    // InPrivate 窗口的关闭标签不进入系统跳转菜单
                    if (!IsInPrivateWindow)
                        ClosedTabRecorded?.Invoke(url, title, viewItem.Tab.Engine);
                }
            }

            _tabs.Remove(viewItem);

            if (viewItem.Container != null)
            {
                // 垂直标签模式：border 可能在 VerticalTabPanel 而非 _tabBarPanel
                var parent = viewItem.Container.Parent as Panel;
                parent?.Children.Remove(viewItem.Container);
            }
            if (viewItem.ContentContainer != null && _contentContainer != null)
                _contentContainer.Children.Remove(viewItem.ContentContainer);

            if (_currentTab == viewItem.Tab)
            {
                _currentTab = null;
                if (_tabs.Count > 0)
                    await SwitchToTabAsync(_tabs[0]);
            }

            viewItem.Tab.Dispose();
            CleanupSuspendTimer(viewItem.Tab);
            _pendingHistoryTitles.Remove(viewItem.Tab);

            TabClosed?.Invoke(viewItem);
            TabCountChanged?.Invoke(_tabs.Count);
            if (CanPersistSession) SessionManager.ScheduleSave(SessionSlot, _tabs);
        }

        public bool TryReopenClosedTab(out EngineType engine, out string url, out string title)
        {
            if (_closedTabs.Count > 0)
            {
                (url, title, engine) = _closedTabs.Pop();
                return true;
            }
            engine = EngineType.EdgeHtml;
            url = "";
            title = "";
            return false;
        }

        public void ClearClosedTabs() => ClearClosedTabs(true);

        /// <summary>
        /// 清空本窗口的关闭标签列表。notifyJumpList=false 用于 InPrivate 退出等
        /// 只影响本窗口、不应连带清空系统跳转菜单的场景。
        /// </summary>
        public void ClearClosedTabs(bool notifyJumpList)
        {
            _closedTabs.Clear();
            if (notifyJumpList)
                ClosedTabsCleared?.Invoke();
        }

        /// <summary>
        /// 立即调度一次会话保存（懒恢复完成后统一调用，避免批量建标签期间写入半截快照）。
        /// </summary>
        public void ScheduleSessionSave()
        {
            if (CanPersistSession) SessionManager.ScheduleSave(SessionSlot, _tabs);
        }

        /// <summary>
        /// 重新加载标签页。懒恢复标签尚未导航时直接加载其会话地址，
        /// 否则调用引擎自身的刷新（后台懒标签的 Refresh 会是空操作）。
        /// </summary>
        public Task ReloadTabAsync(TabViewItem viewItem)
        {
            if (viewItem == null) return Task.CompletedTask;

            if (!string.IsNullOrEmpty(viewItem.LazyUrl))
            {
                string url = viewItem.LazyUrl;
                viewItem.LazyUrl = null;
                if (viewItem.LoadingRing != null)
                    viewItem.LoadingRing.Visibility = Visibility.Visible;
                return LoadDeferredTabAsync(viewItem, url);
            }

            return viewItem.Tab?.RefreshAsync() ?? Task.CompletedTask;
        }

        private async Task SuspendTabAsync(IBrowserTab tab)
        {
            if (tab is WebView2Tab wv2 && !wv2.IsSuspended)
            {
                if (_suspendTimers.ContainsKey(tab))
                    _suspendTimers[tab].Stop();

                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(SuspendDelaySeconds) };
                timer.Tick += async (s, e) =>
                {
                    timer.Stop();
                    var target = tab;
                    if (target == _currentTab || target.IsSuspended)
                    {
                        _suspendTimers.Remove(target);
                        return;
                    }

                    // 排除名单（设置→性能）：URL 含任一关键词的标签永不挂起
                    string suspendUrl = target.CurrentUrl ?? "";
                    if (_suspendExclusions.Any(k => !string.IsNullOrWhiteSpace(k) &&
                        suspendUrl.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    {
                        _suspendTimers.Remove(target);
                        return;
                    }

                    bool hasActiveDownload = DownloadManager.Downloads.Any(d =>
                        d.Status == DownloadStatus.Downloading ||
                        d.Status == DownloadStatus.Paused);
                    if (hasActiveDownload)
                    {
                        _suspendTimers.Remove(target);
                        return;
                    }

                    if (target is WebView2Tab wv2Target)
                    {
                        await wv2Target.SuspendAsync();
                        var vi = _tabs.FirstOrDefault(v => v.Tab == wv2Target);
                        if (vi != null)
                        {
                            vi.IsSuspended = true;
                            TabSuspendedChanged?.Invoke(target, true);
                        }
                    }
                    _suspendTimers.Remove(target);
                };
                _suspendTimers[tab] = timer;
                timer.Start();
            }
        }

        private void CleanupSuspendTimer(IBrowserTab tab)
        {
            if (_suspendTimers.ContainsKey(tab))
            {
                _suspendTimers[tab].Stop();
                _suspendTimers.Remove(tab);
            }
        }

        public void UpdateTheme(SkinManager.SkinColors colors)
        {
            foreach (var item in _tabs)
            {
                if (item.Container != null)
                {
                    item.Container.Background = (item.Tab == _currentTab)
                        ? colors.TabActiveBackground
                        : colors.TabInactiveBackground;
                }
                if (item.TabAccentBar != null)
                {
                    item.TabAccentBar.Visibility = (item.Tab == _currentTab) ? Visibility.Visible : Visibility.Collapsed;
                    if (colors.AccentBrush != null)
                        item.TabAccentBar.Background = colors.AccentBrush;
                }
                if (item.TitleText != null)
                    item.TitleText.Foreground = colors.ForegroundBrush;
                if (item.CloseButton != null)
                    item.CloseButton.Foreground = colors.MutedForegroundBrush;
                if (item.ContentContainer != null)
                    item.ContentContainer.Background = _contentContainer?.Background ?? new SolidColorBrush(Colors.White);
                if (item.FaviconPlaceholder != null)
                    item.FaviconPlaceholder.Foreground = colors.MutedForegroundBrush;
            }
        }

        public void ReorderTab(int fromIndex, int toIndex)
        {
            if (fromIndex == toIndex || fromIndex < 0 || toIndex < 0 ||
                fromIndex >= _tabs.Count || toIndex > _tabs.Count) return;

            var item = _tabs[fromIndex];
            _tabs.RemoveAt(fromIndex);
            int adjustedIndex = (toIndex > fromIndex) ? toIndex - 1 : toIndex;
            _tabs.Insert(adjustedIndex, item);

            TabOrderChanged?.Invoke();
            if (CanPersistSession) SessionManager.ScheduleSave(SessionSlot, _tabs);
        }

        public int GetTabIndex(TabViewItem item) => _tabs.IndexOf(item);

        // ---- 固定标签支持 ----
        public async Task TogglePinTabAsync(TabViewItem viewItem)
        {
            if (viewItem == null) return;
            viewItem.IsPinned = !viewItem.IsPinned;

            if (viewItem.IsPinned)
            {
                viewItem.TitleText.Visibility = Visibility.Collapsed;
                viewItem.EngineMark.Visibility = Visibility.Collapsed;
                viewItem.SuspendedIndicator.Visibility = Visibility.Collapsed;
                viewItem.CloseButton.Visibility = Visibility.Collapsed;
                viewItem.Container.Width = PinnedTabWidth;
                viewItem.Container.MinWidth = PinnedTabWidth;
                viewItem.Container.MaxWidth = PinnedTabWidth;

                if (viewItem.FaviconImage.Source != null)
                {
                    viewItem.FaviconImage.Visibility = Visibility.Visible;
                    viewItem.FaviconPlaceholder.Visibility = Visibility.Collapsed;
                }
                else
                {
                    viewItem.FaviconImage.Visibility = Visibility.Collapsed;
                    viewItem.FaviconPlaceholder.Visibility = Visibility.Visible;
                    viewItem.FaviconPlaceholder.Glyph = "\uE75E";
                }

                ReorderTabToPinnedSection(viewItem);
            }
            else
            {
                viewItem.TitleText.Visibility = Visibility.Visible;
                viewItem.EngineMark.Visibility = Visibility.Visible;
                viewItem.SuspendedIndicator.Visibility = viewItem.Tab.IsSuspended ? Visibility.Visible : Visibility.Collapsed;
                viewItem.CloseButton.Visibility = Visibility.Visible;
                viewItem.Container.Width = LayoutManager.MaxTabWidth;
                viewItem.Container.MinWidth = LayoutManager.MinTabWidth;
                viewItem.Container.MaxWidth = LayoutManager.MaxTabWidth;
                viewItem.FaviconImage.Visibility = Visibility.Visible;
                viewItem.FaviconPlaceholder.Visibility = Visibility.Collapsed;

                string displayTitle = !string.IsNullOrEmpty(viewItem.Tab.Title)
                    ? viewItem.Tab.Title
                    : (viewItem.FallbackTitle ?? "新标签页");
                if (viewItem.Tab.IsSuspended)
                    displayTitle = "[已挂起] " + displayTitle;
                viewItem.TitleText.Text = displayTitle;
                ToolTipService.SetToolTip(viewItem.TitleText, displayTitle);
            }

            TabOrderChanged?.Invoke();
            TabCountChanged?.Invoke(_tabs.Count);
            if (CanPersistSession && !SuppressSessionSave) SessionManager.ScheduleSave(SessionSlot, _tabs);
        }

        private void ReorderTabToPinnedSection(TabViewItem viewItem)
        {
            if (viewItem == null || !viewItem.IsPinned) return;

            var pinnedTabs = _tabs.Where(t => t.IsPinned).ToList();
            if (pinnedTabs.Count <= 1) return;

            int pinnedEndIndex = _tabs.IndexOf(pinnedTabs.Last());
            int currentIndex = _tabs.IndexOf(viewItem);

            if (currentIndex < pinnedEndIndex)
            {
                _tabs.RemoveAt(currentIndex);
                _tabs.Insert(pinnedEndIndex, viewItem);
            }
            else if (currentIndex > pinnedEndIndex)
            {
                _tabs.RemoveAt(currentIndex);
                _tabs.Insert(pinnedEndIndex, viewItem);
            }
        }

        public int GetPinnedTabCount() => _tabs.Count(t => t.IsPinned);

        public IReadOnlyList<TabViewItem> GetPinnedTabs() => _tabs.Where(t => t.IsPinned).ToList();

        public bool IsAnyPinnedTab() => _tabs.Any(t => t.IsPinned);

        public void DisposeAll()
        {
            // 窗口关闭期逐标签释放：单个 WebView2 释放失败（窗口销毁竞态）
            // 不应中断其余标签，也不应让异常冒泡到页面 Unloaded
            foreach (var item in _tabs)
            {
                try
                {
                    item.Tab?.Dispose();
                }
                catch (Exception ex)
                {
                    Services.Diagnostics.Log($"[TabManager] 标签释放异常 ({item.Tab?.Engine}): {ex.Message}");
                }
            }
            _tabs.Clear();
            _currentTab = null;
            foreach (var timer in _suspendTimers.Values)
            {
                try { timer.Stop(); } catch { }
            }
            _suspendTimers.Clear();
        }
    }
}