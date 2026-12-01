using EdgeRebuild.Services;
using System;
using System.Linq;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace EdgeRebuild.Core
{
    public class TabContextMenuManager
    {
        private readonly TabManager _tabManager;
        private readonly EngineType _defaultEngine;
        private readonly Func<EngineType> _getCurrentEngine;
        private readonly Func<Task>? _onPrintRequested;
        private readonly Func<Task>? _onViewSourceRequested;
        private readonly Action<TabViewItem>? _onTogglePin;
        private readonly Func<Task>? _onWebCapture;
        private readonly Func<Task>? _onShareRequested;
        private readonly Action<TabViewItem>? _onSweepTab;
        private readonly Action<MenuFlyout>? _applyTheme;
        private readonly Func<EngineType>? _getDefaultEngine;

        public TabContextMenuManager(
            TabManager tabManager,
            EngineType defaultEngine,
            Func<EngineType> getCurrentEngine,
            Func<Task>? onPrintRequested,
            Func<Task>? onViewSourceRequested,
            Action<TabViewItem>? onTogglePin = null,
            Func<Task>? onWebCapture = null,
            Func<Task>? onShareRequested = null,
            Action<TabViewItem>? onSweepTab = null,
            Action<MenuFlyout>? applyTheme = null,
            Func<EngineType>? getDefaultEngine = null)
        {
            _tabManager = tabManager;
            _defaultEngine = defaultEngine;
            _getCurrentEngine = getCurrentEngine;
            _onPrintRequested = onPrintRequested;
            _onViewSourceRequested = onViewSourceRequested;
            _onTogglePin = onTogglePin;
            _onWebCapture = onWebCapture;
            _onShareRequested = onShareRequested;
            _onSweepTab = onSweepTab;
            _applyTheme = applyTheme;
            _getDefaultEngine = getDefaultEngine;
        }

        private EngineType GetDefaultEngine() => _getDefaultEngine?.Invoke() ?? _defaultEngine;

        // 搜索项文案带当前引擎名；引擎名异步读取，菜单弹出后原地更新
        private static async Task LoadSearchItemLabelAsync(MenuFlyoutItem item)
        {
            try
            {
                string engineName = await Services.SettingsManager.GetAsync("SearchEngine") ?? "Google";
                item.Text = $"用 {engineName} 搜索";
            }
            catch { }
        }

        public void ShowTabRightClickMenu(Border tabBorder, TabViewItem viewItem)
        {
            if (viewItem == null) return;

            var menu = new MenuFlyout();
            ApplyThemeToFlyout(menu);

            // ---- 新建标签页 ----
            var newTabItem = new MenuFlyoutItem { Text = "新建标签页" };
            newTabItem.Click += async (_, _) => await _tabManager.CreateTabAsync(GetDefaultEngine(), "about:blank");
            menu.Items.Add(newTabItem);

            // ---- 重新加载 ----
            var reloadItem = new MenuFlyoutItem { Text = "重新加载" };
            reloadItem.Click += async (_, _) => await _tabManager.ReloadTabAsync(viewItem);
            menu.Items.Add(reloadItem);

            // ---- 关闭标签页 ----
            var closeItem = new MenuFlyoutItem { Text = "关闭标签页" };
            closeItem.Click += (_, _) => _ = _tabManager.CloseTabAsync(viewItem);
            menu.Items.Add(closeItem);

            menu.Items.Add(new MenuFlyoutSeparator());

            // ---- 固定/取消固定 ----
            if (_onTogglePin != null)
            {
                var pinItem = new MenuFlyoutItem
                {
                    Text = viewItem.IsPinned ? "取消固定" : "固定标签"
                };
                pinItem.Click += (_, _) => _onTogglePin?.Invoke(viewItem);
                menu.Items.Add(pinItem);
            }

            // ---- 搁置此标签页（固定标签、最后一个标签、InPrivate 时禁用） ----
            if (_onSweepTab != null)
            {
                bool canSweep = !viewItem.IsPinned
                    && !_tabManager.IsInPrivateWindow
                    && _tabManager.Tabs.Count > 1;
                var sweepItem = new MenuFlyoutItem
                {
                    Text = "搁置此标签页",
                    IsEnabled = canSweep
                };
                sweepItem.Click += (_, _) => _onSweepTab?.Invoke(viewItem);
                menu.Items.Add(sweepItem);
            }

            if (_onTogglePin != null || _onSweepTab != null)
                menu.Items.Add(new MenuFlyoutSeparator());

            // ---- 关闭其他标签页 ----
            var closeOthersItem = new MenuFlyoutItem { Text = "关闭其他标签页" };
            closeOthersItem.Click += (_, _) => CloseOtherTabs(viewItem);
            menu.Items.Add(closeOthersItem);

            // ---- 关闭右侧标签页 ----
            var closeRightItem = new MenuFlyoutItem { Text = "关闭右侧标签页" };
            closeRightItem.Click += (_, _) => CloseTabsToRight(viewItem);
            menu.Items.Add(closeRightItem);

            menu.Items.Add(new MenuFlyoutSeparator());

            // ---- 添加到集锦 ----
            var addColSubMenu = new MenuFlyoutSubItem { Text = "添加到集锦" };
            foreach (var group in CollectionManager.Instance.Groups)
            {
                var g = group;
                var groupItem = new MenuFlyoutItem { Text = g.Name };
                groupItem.Click += async (_, _) =>
                {
                    var tab = viewItem.Tab;
                    string? tabUrl = !string.IsNullOrEmpty(tab?.CurrentUrl) ? tab.CurrentUrl : viewItem.FallbackUrl;
                    if (tab == null || string.IsNullOrEmpty(tabUrl) || tabUrl == "about:blank")
                    {
                        NotificationService.ShowToast("集锦", "当前页面不可添加");
                        return;
                    }
                    string tabTitle = tab.Title ?? viewItem.FallbackTitle ?? tabUrl;
                    await CollectionManager.Instance.AddItemAsync(
                        tabTitle, tabUrl, CollectionItemType.Link, g.Id);
                    NotificationService.ShowToast("已加入集锦", $"{tabTitle} → {g.Name}");
                };
                addColSubMenu.Items.Add(groupItem);
            }
            menu.Items.Add(addColSubMenu);

            menu.ShowAt(tabBorder, new Point(0, tabBorder.ActualHeight));
        }

        public void ShowWebContextMenu(TabContextMenuEventArgs args, FrameworkElement? showTarget = null)
        {
            var flyout = new MenuFlyout();
            ApplyThemeToFlyout(flyout);

            // ---- 复制 ----
            // 启用规则：链接右键场景用"复制链接"（此处分组禁用）；图片/选区/页面场景
            // 均可复制。PDF 查看器等场景下 HasSelection 不可靠（常为 false），
            // 因此点击时实时取选区，取不到时给出提示。
            var copyItem = new MenuFlyoutItem
            {
                Text = args.MenuType == ContextMenuType.Image ? "复制图片" : "复制",
                IsEnabled = args.MenuType != ContextMenuType.Link
            };
            copyItem.Click += async (_, _) =>
            {
                // 图片右键：复制图片本身到剪贴板
                if (args.MenuType == ContextMenuType.Image && !string.IsNullOrEmpty(args.ImageUrl))
                {
                    if (await CopyImageToClipboardAsync(args.ImageUrl))
                        NotificationService.ShowToast("已复制", "图片已复制到剪贴板");
                    else
                        NotificationService.ShowToast("复制失败", "无法获取图片");
                    return;
                }

                string selectedText = args.HasSelection ? (args.SelectionText ?? "") : "";
                if (string.IsNullOrEmpty(selectedText))
                {
                    if (_tabManager.CurrentTab is WebView2Tab wv2 && wv2.CoreWebView2 != null)
                    {
                        string json = await wv2.CoreWebView2.ExecuteScriptAsync(
                            "window.getSelection() ? window.getSelection().toString() : ''");
                        try { selectedText = System.Text.Json.JsonDocument.Parse(json).RootElement.GetString() ?? ""; }
                        catch { }
                    }
                    else if (_tabManager.CurrentTab is EdgeHtmlTab edge)
                    {
                        string json = await edge.ExecuteScriptAsync(
                            "window.getSelection() ? window.getSelection().toString() : ''");
                        try { selectedText = System.Text.Json.JsonDocument.Parse(json).RootElement.GetString() ?? ""; }
                        catch { }
                    }
                }
                if (string.IsNullOrEmpty(selectedText))
                {
                    NotificationService.ShowToast("无法复制", "页面没有可复制的文本");
                    return;
                }
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(selectedText);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            };
            flyout.Items.Add(copyItem);

            // ---- 用搜索引擎搜索选中内容（旧版 Edge 交互：选区右键直达搜索，新标签打开） ----
            if (args.MenuType == ContextMenuType.Selection && !string.IsNullOrEmpty(args.SelectionText))
            {
                string searchText = args.SelectionText;
                var searchItem = new MenuFlyoutItem { Text = "搜索选中内容" };
                searchItem.Click += async (_, _) =>
                {
                    string engineName = "Google";
                    try { engineName = await Services.SettingsManager.GetAsync("SearchEngine") ?? "Google"; } catch { }
                    await _tabManager.CreateTabAsync(
                        GetDefaultEngine(),
                        Services.UrlInputResolver.BuildSearchUrl(searchText, engineName));
                };
                _ = LoadSearchItemLabelAsync(searchItem);
                flyout.Items.Add(searchItem);
            }

            // ---- 粘贴 ----
            var pasteItem = new MenuFlyoutItem { Text = "粘贴", IsEnabled = args.IsEditable };
            pasteItem.Click += async (_, _) =>
            {
                if (await TryPasteClipboardTextAsync(_tabManager.CurrentTab))
                    return;
                NotificationService.ShowToast("粘贴", "请按 Ctrl+V 粘贴");
            };
            flyout.Items.Add(pasteItem);

            // ---- 全选 ----
            var selectAllItem = new MenuFlyoutItem { Text = "全选" };
            selectAllItem.Click += async (_, _) =>
            {
                if (_tabManager.CurrentTab is WebView2Tab wv2 && wv2.CoreWebView2 != null)
                    await wv2.CoreWebView2.ExecuteScriptAsync("document.execCommand('selectAll');");
                else if (_tabManager.CurrentTab is EdgeHtmlTab edge)
                    await edge.ExecuteScriptAsync("document.execCommand('selectAll');");
            };
            flyout.Items.Add(selectAllItem);

            flyout.Items.Add(new MenuFlyoutSeparator());

            // ---- 标记高亮（选中文本时） ----
            if (args.HasSelection)
            {
                var markSubMenu = new MenuFlyoutSubItem { Text = "标记高亮" };
                foreach (var (name, color) in PageMarkManager.MarkColors)
                {
                    string c = color;
                    var colorItem = new MenuFlyoutItem { Text = name };
                    colorItem.Click += async (_, _) =>
                    {
                        var mark = await PageMarkManager.MarkSelectionAsync(_tabManager.CurrentTab, c);
                        if (mark == null)
                            NotificationService.ShowToast("标记高亮", "请先选中网页中的文字");
                    };
                    markSubMenu.Items.Add(colorItem);
                }
                flyout.Items.Add(markSubMenu);
            }

            // ---- 清除本页标记 ----
            var clearMarksItem = new MenuFlyoutItem { Text = "清除本页标记" };
            clearMarksItem.Click += async (_, _) => await PageMarkManager.ClearPageAsync(_tabManager.CurrentTab);
            flyout.Items.Add(clearMarksItem);

            // ---- 稍后读（旧版 Edge 阅读列表：一次性阅读队列） ----
            var readLaterItem = new MenuFlyoutItem { Text = "添加到稍后读" };
            readLaterItem.Click += async (_, _) =>
            {
                var tab = _tabManager.CurrentTab;
                if (tab == null || string.IsNullOrEmpty(tab.CurrentUrl) || tab.CurrentUrl == "about:blank")
                {
                    NotificationService.ShowToast("稍后读", "当前页面不可添加");
                    return;
                }
                await ReadingListManager.Instance.AddAsync(tab.Title ?? tab.CurrentUrl, tab.CurrentUrl);
                NotificationService.ShowToast("已加入稍后读", tab.Title ?? tab.CurrentUrl);
            };
            flyout.Items.Add(readLaterItem);

            // ---- 集锦（旧版 Edge Collections：分组收集链接/文本/图片） ----
            var addToColSubMenu = new MenuFlyoutSubItem { Text = "添加到集锦" };
            foreach (var group in CollectionManager.Instance.Groups)
            {
                var g = group;
                var groupItem = new MenuFlyoutItem { Text = g.Name };
                groupItem.Click += async (_, _) =>
                {
                    var tab = _tabManager.CurrentTab;
                    if (tab == null || string.IsNullOrEmpty(tab.CurrentUrl) || tab.CurrentUrl == "about:blank")
                    {
                        NotificationService.ShowToast("集锦", "当前页面不可添加");
                        return;
                    }
                    string title = tab.Title ?? tab.CurrentUrl;
                    string url = tab.CurrentUrl;
                    string? snippet = null;
                    if (tab is WebView2Tab wv2 && wv2.CoreWebView2 != null)
                    {
                        try
                        {
                            string json = await wv2.CoreWebView2.ExecuteScriptAsync(
                                "document.title || ''");
                            var docTitle = System.Text.Json.JsonDocument.Parse(json).RootElement.GetString();
                            if (!string.IsNullOrEmpty(docTitle)) title = docTitle;
                        }
                        catch { }
                    }
                    await CollectionManager.Instance.AddItemAsync(title, url, CollectionItemType.Link, g.Id, snippet);
                    NotificationService.ShowToast("已加入集锦", $"{title} → {g.Name}");
                };
                addToColSubMenu.Items.Add(groupItem);
            }
            // 新建分组快捷入口
            var newGroupItem = new MenuFlyoutItem { Text = "新建分组..." };
            newGroupItem.Click += async (_, _) =>
            {
                var dialog = new ContentDialog
                {
                    Title = "新建集锦分组",
                    PrimaryButtonText = "创建",
                    SecondaryButtonText = "取消"
                };
                var tb = new TextBox { PlaceholderText = "分组名称", Margin = new Thickness(0, 8, 0, 0) };
                dialog.Content = tb;
                if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(tb.Text))
                {
                    var newGroup = await CollectionManager.Instance.AddGroupAsync(tb.Text);
                    var tab = _tabManager.CurrentTab;
                    if (tab != null && !string.IsNullOrEmpty(tab.CurrentUrl) && tab.CurrentUrl != "about:blank")
                    {
                        await CollectionManager.Instance.AddItemAsync(
                            tab.Title ?? tab.CurrentUrl, tab.CurrentUrl,
                            CollectionItemType.Link, newGroup.Id);
                        NotificationService.ShowToast("已加入集锦", $"{tab.Title ?? tab.CurrentUrl} → {newGroup.Name}");
                    }
                }
            };
            addToColSubMenu.Items.Add(newGroupItem);
            flyout.Items.Add(addToColSubMenu);

            // ---- 网页捕获（截图批注；Metro 未提供时隐藏） ----
            var webCapture = _onWebCapture;
            if (webCapture != null)
            {
                var captureItem = new MenuFlyoutItem { Text = "网页捕获" };
                captureItem.Click += async (_, _) => await webCapture();
                flyout.Items.Add(captureItem);
            }

            // ---- 系统分享（Metro IE / 旧版 Edge 的分享入口） ----
            var shareRequested = _onShareRequested;
            if (shareRequested != null)
            {
                var shareItem = new MenuFlyoutItem { Text = "分享页面" };
                shareItem.Click += async (_, _) => await shareRequested();
                flyout.Items.Add(shareItem);
            }

            flyout.Items.Add(new MenuFlyoutSeparator());

            // ---- 后退 ----
            var backItem = new MenuFlyoutItem { Text = "后退", IsEnabled = args.CanGoBack };
            backItem.Click += (_, _) => _tabManager.CurrentTab?.GoBackAsync();
            flyout.Items.Add(backItem);

            // ---- 前进 ----
            var forwardItem = new MenuFlyoutItem { Text = "前进", IsEnabled = args.CanGoForward };
            forwardItem.Click += (_, _) => _tabManager.CurrentTab?.GoForwardAsync();
            flyout.Items.Add(forwardItem);

            // ---- 刷新 ----
            var refreshItem = new MenuFlyoutItem { Text = "刷新" };
            refreshItem.Click += (_, _) => _tabManager.CurrentTab?.RefreshAsync();
            flyout.Items.Add(refreshItem);

            // ---- 链接相关 ----
            bool hasLink = args.MenuType == ContextMenuType.Link && !string.IsNullOrEmpty(args.LinkUrl);
            bool hasImage = args.MenuType == ContextMenuType.Image && !string.IsNullOrEmpty(args.ImageUrl);
            if (hasLink || hasImage)
            {
                flyout.Items.Add(new MenuFlyoutSeparator());

                if (hasLink)
                {
                    var openInNewTabItem = new MenuFlyoutItem { Text = "在新标签页中打开" };
                    openInNewTabItem.Click += async (_, _) =>
                        await _tabManager.CreateTabAsync(_tabManager.CurrentTab?.Engine ?? GetDefaultEngine(), args.LinkUrl);
                    flyout.Items.Add(openInNewTabItem);

                    var copyLinkItem = new MenuFlyoutItem { Text = "复制链接" };
                    copyLinkItem.Click += (_, _) =>
                    {
                        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                        dp.SetText(args.LinkUrl);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                    };
                    flyout.Items.Add(copyLinkItem);
                }

                if (hasImage)
                {
                    var openImageItem = new MenuFlyoutItem { Text = "在新标签页中打开图片" };
                    openImageItem.Click += async (_, _) =>
                        await _tabManager.CreateTabAsync(_tabManager.CurrentTab?.Engine ?? GetDefaultEngine(), args.ImageUrl);
                    flyout.Items.Add(openImageItem);

                    var copyImageUrlItem = new MenuFlyoutItem { Text = "复制图片地址" };
                    copyImageUrlItem.Click += (_, _) =>
                    {
                        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                        dp.SetText(args.ImageUrl);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                    };
                    flyout.Items.Add(copyImageUrlItem);
                }
            }

            // ---- 打印 / 查看源代码（回调未提供时隐藏，避免死菜单项） ----
            var printRequested = _onPrintRequested;
            var viewSourceRequested = _onViewSourceRequested;
            if (printRequested != null || viewSourceRequested != null)
            {
                flyout.Items.Add(new MenuFlyoutSeparator());

                if (printRequested != null)
                {
                    var printItem = new MenuFlyoutItem { Text = "打印" };
                    printItem.Click += async (_, _) => await printRequested();
                    flyout.Items.Add(printItem);
                }

                if (viewSourceRequested != null)
                {
                    var sourceItem = new MenuFlyoutItem { Text = "查看页面源代码" };
                    sourceItem.Click += async (_, _) => await viewSourceRequested();
                    flyout.Items.Add(sourceItem);
                }
            }

            // ---- 开发者工具 ----
            if (_tabManager.CurrentTab is WebView2Tab wv2Tab && wv2Tab.CoreWebView2 != null)
            {
                flyout.Items.Add(new MenuFlyoutSeparator());
                var inspectItem = new MenuFlyoutItem { Text = "检查元素 (F12)" };
                inspectItem.Click += (_, _) => wv2Tab.CoreWebView2.OpenDevToolsWindow();
                flyout.Items.Add(inspectItem);
            }

            var targetElement = showTarget ?? _tabManager.CurrentTab?.ViewElement;
            if (targetElement != null)
                flyout.ShowAt(targetElement, new Point(
                    Math.Max(0, Math.Min(args.Location.X, targetElement.ActualWidth)),
                    Math.Max(0, Math.Min(args.Location.Y, targetElement.ActualHeight))
                ));
        }

        private void CloseOtherTabs(TabViewItem keepItem)
        {
            foreach (var item in _tabManager.Tabs.Where(t => t != keepItem).ToList())
                _ = _tabManager.CloseTabAsync(item);
        }

        /// <summary>
        /// 把文本转成 JavaScript 双引号字符串字面量（含引号、反斜杠、换行与控制字符）。
        /// </summary>
        private static string ToJsStringLiteral(string value)
        {
            var sb = new System.Text.StringBuilder(value.Length + 2);
            sb.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20 || c == '\u2028' || c == '\u2029')
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        /// <summary>
        /// 把剪贴板文本插入当前焦点/右键目标的可编辑元素。
        /// 浏览器不允许宿主直接调用原生粘贴，这里用 insertText 或 input/textarea
        /// 的选区替换兜底；失败时由调用方提示 Ctrl+V。
        /// </summary>
        private static async Task<bool> TryPasteClipboardTextAsync(IBrowserTab? tab)
        {
            if (tab == null) return false;
            try
            {
                var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                if (!content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text)) return false;
                string text = await content.GetTextAsync();
                if (string.IsNullOrEmpty(text)) return false;

                // 手工转义成可直接嵌入脚本的字符串字面量（避免 JsonSerializer
                // 的 IL2026/IL3050 裁剪警告）。
                string literal = ToJsStringLiteral(text);
                string script =
                    "(function(){"
                    + "var el=window.__edgCtxTarget||document.activeElement;"
                    + "if(!el)return false;"
                    + "try{el.focus();}catch(e){}"
                    + "try{if(document.execCommand&&document.execCommand('insertText',false," + literal + "))return true;}catch(e){}"
                    + "var t=(el.tagName||'').toUpperCase();"
                    + "if(t==='INPUT'||t==='TEXTAREA'){try{"
                    + "var s=el.selectionStart,e=el.selectionEnd;"
                    + "if(typeof s!=='number'){s=el.value.length;e=s;}"
                    + "el.value=el.value.slice(0,s)+" + literal + "+el.value.slice(e);"
                    + "el.selectionStart=el.selectionEnd=s+" + text.Length + ";"
                    + "el.dispatchEvent(new Event('input',{bubbles:true}));"
                    + "return true;}catch(e){}}"
                    + "return false;})()";
                string result = await tab.ExecuteScriptAsync(script);
                return result != null
                    && result.Trim('"').Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// 下载图片字节并写入剪贴板（WebView2/EdgeHTML 均无直接的"复制图片"API，
        /// 统一走下载 + SetBitmap）。
        /// </summary>
        private static async Task<bool> CopyImageToClipboardAsync(string url)
        {
            try
            {
                using var client = new Windows.Web.Http.HttpClient();
                var response = await client.GetAsync(new Uri(url));
                if (!response.IsSuccessStatusCode) return false;
                var stream = await response.Content.ReadAsInputStreamAsync();
                var ms = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await Windows.Storage.Streams.RandomAccessStream.CopyAsync(stream, ms);
                ms.Seek(0);
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromStream(ms));
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                return true;
            }
            catch { return false; }
        }

        private void CloseTabsToRight(TabViewItem startItem)
        {
            int index = _tabManager.Tabs.ToList().IndexOf(startItem);
            if (index < 0) return;
            foreach (var item in _tabManager.Tabs.Skip(index + 1).ToList())
                _ = _tabManager.CloseTabAsync(item);
        }

        private void ApplyThemeToFlyout(MenuFlyout flyout)
        {
            if (_applyTheme != null)
            {
                _applyTheme(flyout);
                return;
            }

            var style = new Style(typeof(MenuFlyoutPresenter));
            bool isDark = ThemeManager.IsDarkTheme;
            var acrylic = new AcrylicBrush
            {
                BackgroundSource = AcrylicBackgroundSource.HostBackdrop,
                TintColor = isDark ? Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B) : Color.FromArgb(0xFF, 0xE6, 0xF0, 0xFA),
                TintOpacity = 0.85,
                FallbackColor = isDark ? Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B) : Color.FromArgb(0xFF, 0xE6, 0xF0, 0xFA)
            };
            style.Setters.Add(new Setter(MenuFlyoutPresenter.BackgroundProperty, acrylic));
            style.Setters.Add(new Setter(MenuFlyoutPresenter.CornerRadiusProperty, new CornerRadius(0)));
            flyout.MenuFlyoutPresenterStyle = style;
        }
    }
}