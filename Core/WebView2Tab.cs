using EdgeRebuild.Services;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace EdgeRebuild.Core
{
    public class WebView2Tab : IBrowserTab
    {
        private WebView2 _webView;
        private SemaphoreSlim _initLock = new SemaphoreSlim(1, 1);
        private string _faviconUri = "";
        private string _title = "";
        private bool _isSuspended = false;
        private string _suspendedUrl = "";
        private bool _disposed = false;
        private bool _metroHome = false;
        private bool _inPrivate = false;
        private bool _dntRegistered = false;
        private string? _currentDocSource;
        private bool _hostHistoryNavigating;
        private bool _historyRestorePending;
        private readonly BrowserHistoryTracker _history = new BrowserHistoryTracker();

        public string Id { get; } = Guid.NewGuid().ToString();
        public FrameworkElement ViewElement => _webView;
        public bool CanGoBack => _history.CanGoBack || (!_history.EngineHistoryPartial && (_webView?.CoreWebView2?.CanGoBack ?? false));
        public bool CanGoForward => _history.CanGoForward || (!_history.EngineHistoryPartial && (_webView?.CoreWebView2?.CanGoForward ?? false));
        public string CurrentUrl => _isSuspended ? _suspendedUrl : (_webView?.Source?.ToString() ?? "");  // 空检查
        public EngineType Engine => EngineType.WebView2;
        public string EngineIcon => "🧬";
        public string Title => _title;
        public string FaviconUri => _faviconUri;
        public bool IsSuspended => _isSuspended;
        public IReadOnlyList<string> HistoryUrls => _history.Urls;
        public int HistoryIndex => _history.Index;

        public CoreWebView2 CoreWebView2 => _webView.CoreWebView2!;

        public event Action<string>? TitleChanged;
        public event Action<string>? UrlChanged;
        public event Action<bool>? CanGoBackChanged;
        public event Action<bool>? CanGoForwardChanged;
        public event Action<string>? FaviconChanged;
        public event Action<TabContextMenuEventArgs>? ContextMenuRequested;
        public event Action<string>? NewWindowRequested;
        public event Action<bool>? LoadingChanged;
        public event Action<bool>? AudioPlayingChanged;   // 后台音频播放状态（标签喇叭指示）
        public event Action<string>? Scrolled;            // 页面滚动方向回报 "down|y"/"up|y"（Metro 底栏自动隐藏）
        public event Action<PageShortcutKey>? PageShortcutKeyPressed;
        public event Action<string>? PageMarkActionRequested;   // 页面标记动作回传（如 "remove:3"）
        public event Action<string>? TtsTextRequested;   // 大声朗读文本回传（EPUB 章节）
        public event Action<string>? NtpSearchRequested;   // 新标签页搜索词回传

        // 页面内快捷键桥：焦点在网页内容内时键击被引擎吞掉、宿主收不到，
        // 注入监听脚本经 window.chrome.webview.postMessage 回传（ES5，双引擎通用）。
        private static readonly string PageKeyBridgeJs =
            "(function(){ if (window.__edgPageKeyBridge) return; window.__edgPageKeyBridge = true;"
            + " function send(s){ try { window.chrome.webview.postMessage(s); } catch(e){ try { window.external.notify(s); } catch(e2){} } }"
            + " window.addEventListener('keydown', function(e){"
            + " var c=e.ctrlKey, s=e.shiftKey, k=e.keyCode;"
            + " if (c && !s && k===70) { send('cf'); e.preventDefault(); e.stopPropagation(); return; }"
            + " if (c && s && k===71) { send('scg'); e.preventDefault(); return; }"
            + " if (c && !s && k===71) { send('cg'); e.preventDefault(); return; }"
            + " if (!c && s && k===114) { send('sf3'); e.preventDefault(); return; }"
            + " if (!c && !s && k===114) { send('f3'); e.preventDefault(); return; }"
            + " if (!c && !s && k===27) { send('esc'); return; }"
            + " if (c && s && k===77) { send('hm'); e.preventDefault(); return; }"
            + " if (c && s && k===83) { send('cs'); e.preventDefault(); return; }"
            + " if (c && s && k===65) { send('qa'); e.preventDefault(); return; }"
            + " if (c && s && k===82) { send('cr'); e.preventDefault(); return; }"
            + " if (c && s && k===84) { send('cst'); e.preventDefault(); return; }"
            + " if (c && s && k===78) { send('csn'); e.preventDefault(); return; }"
            + " if (c && !s && k===84) { send('ct'); e.preventDefault(); return; }"
            + " if (c && !s && k===87) { send('cw'); e.preventDefault(); return; }"
            + " if (c && !s && k===76) { send('cl'); e.preventDefault(); return; }"
            + " if (!c && !s && k===122) { send('f11'); e.preventDefault(); return; }"
            + " }, false);"
            + " window.addEventListener('contextmenu', function(e){ window.__edgCtxTarget = e.target; }, true);"
            + PageGestureBridge.BuildSwipeScript("send")
            + " })();";

        private static PageShortcutKey? ParsePageKey(string msg) => PageKeyMarkers.Parse(msg);

        // 滚动方向桥：下滚 'scroll:down|y'，上滚 'scroll:up|y'；150ms 节流 + 8px 死区
        private const string ScrollBridgeJs =
            "(function(){ if (window.__edgScrollBridge) return; window.__edgScrollBridge = true;"
            + " var lastY = window.scrollY || window.pageYOffset || 0, pending = false;"
            + " function report(){"
            + "   pending = false;"
            + "   var y = window.scrollY || window.pageYOffset || 0;"
            + "   if (Math.abs(y - lastY) < 8) return;"
            + "   try { window.chrome.webview.postMessage('scroll:' + (y > lastY ? 'down' : 'up') + '|' + Math.round(y)); } catch(e){}"
            + "   lastY = y;"
            + " }"
            + " window.addEventListener('scroll', function(){ if (!pending){ pending = true; setTimeout(report, 150); } }, { passive: true });"
            + "})();";

        // 后台音频指示桥：监听媒体元素状态（捕获阶段，SPA 动态插入的播放器也能覆盖）。
        // 仅 WebView2 通道；EdgeHTML 无消息回传，不做音频指示（已知限制）。
        private const string AudioBridgeJs =
            "(function(){ if (window.__edgAudioBridge) return; window.__edgAudioBridge = true;"
            + " function report(){"
            + "   var playing = false;"
            + "   var media = document.querySelectorAll('audio,video');"
            + "   for (var i = 0; i < media.length; i++) {"
            + "     try { if (!media[i].paused && !media[i].muted && media[i].volume > 0) { playing = true; break; } } catch(e){}"
            + "   }"
            + "   try { window.chrome.webview.postMessage('audio:' + (playing ? '1' : '0')); } catch(e){}"
            + " }"
            + " ['play','pause','volumechange','ended','emptied'].forEach(function(ev){"
            + "   document.addEventListener(ev, function(){ setTimeout(report, 50); }, true);"
            + " });"
            + "})();";

        public WebView2Tab()
        {
            _webView = new WebView2();
            _webView.NavigationCompleted += OnNavigationCompleted;
        }

        public async Task EnsureInitializedAsync()
        {
            if (_webView.CoreWebView2 != null || _disposed) return;
            await _initLock.WaitAsync();
            try
            {
                if (_webView.CoreWebView2 != null || _disposed) return;
                try
                {
                    await _webView.EnsureCoreWebView2Async();
                }
                catch
                {
                    // 运行时在标签创建后被卸载/损坏：让 App 弹一次安装提示，异常仍交给上层处理。
                    if (!WebView2Runtime.IsAvailable)
                        WebView2Runtime.NotifyMissing();
                    throw;
                }
                if (_disposed) return;
                var core = _webView.CoreWebView2;
                if (core == null) return;
                core.DocumentTitleChanged += OnDocumentTitleChanged;
                core.HistoryChanged += OnHistoryChanged;
                core.ContextMenuRequested += OnContextMenuRequested;
                core.DownloadStarting += OnDownloadStarting;
                core.NewWindowRequested += OnNewWindowRequested;
                core.NavigationStarting += OnNavigationStarting;
                core.WebMessageReceived += OnWebMessageReceived;
                _ = core.AddScriptToExecuteOnDocumentCreatedAsync(PageKeyBridgeJs);
                // 后台音频指示桥（旧版 Edge/Chromium 标签喇叭图标）：媒体 play/pause 等事件
                // 时上报播放状态，宿主据此点亮标签条喇叭
                _ = core.AddScriptToExecuteOnDocumentCreatedAsync(AudioBridgeJs);
                // 滚动方向桥（Metro 底栏自动隐藏，IE11 Modern 行为）：节流回报滚动方向与位置
                _ = core.AddScriptToExecuteOnDocumentCreatedAsync(ScrollBridgeJs);
                // UWP 版 WebView2 无 IsFindEnabled（WinUI3 专有），
                // 禁用浏览器加速键以免 Ctrl+F 弹出原生查找条；
                // Ctrl+F/Ctrl+P/Ctrl+R 由应用层快捷键接管，F5 已在 ShortcutManager 注册。
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                // 页面内滑动导航由 PageGestureBridge 统一处理（触摸 + 触摸板），
                // 关闭 WebView2 原生 overscroll 手势，避免同一次滑动后退两次。
                try { core.Settings.IsSwipeNavigationEnabled = false; } catch { }
                // DoNotTrack 在引擎初始化时统一应用：懒恢复的标签首次激活也会经过这里，
                // 不需要在 CreateTabAsync 里提前初始化 WebView2。
                try
                {
                    string doNotTrack = await SettingsManager.GetAsync("DoNotTrack") ?? "False";
                    SetDoNotTrack(doNotTrack == "True" || doNotTrack == "true");
                }
                catch { }
                SetupLocalViewerHosts();
                CheckNavigationState();
            }
            finally { _initLock.Release(); }
        }

        /// <summary>
        /// 运行时切换 DoNotTrack：只作用于已初始化的 WebView2；
        /// 懒恢复标签未初始化时无需处理，首次 EnsureInitializedAsync 会读取当前设置。
        /// </summary>
        public void SetDoNotTrack(bool enabled)
        {
            var core = _webView?.CoreWebView2;
            if (core == null) return;
            if (enabled && !_dntRegistered)
            {
                core.WebResourceRequested += OnWebResourceRequestedForDNT;
                _dntRegistered = true;
            }
            else if (!enabled && _dntRegistered)
            {
                core.WebResourceRequested -= OnWebResourceRequestedForDNT;
                _dntRegistered = false;
            }
        }

        private void OnWebResourceRequestedForDNT(object sender, CoreWebView2WebResourceRequestedEventArgs e)
            => e.Request.Headers.SetHeader("DNT", "1");

        private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            NewWindowRequested?.Invoke(e.Uri);
        }

        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            LoadingChanged?.Invoke(true);
            if (!_hostHistoryNavigating) _history.ObserveNavigationStart(e.Uri);

            // PDF/EPUB 导航：Chromium 内置 PDF 插件会直接接管（不触发 DownloadStarting），
            // 必须在此拦截，经本地 pdf.js 查看器 / epubjs 阅读器渲染。
            if (IsViewerDocUrl(e.Uri))
            {
                e.Cancel = true;
                _ = OpenLocalViewerAsync(e.Uri.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? "pdf" : "epub", e.Uri);
            }
        }

        private static bool IsViewerDocUrl(string uri)
        {
            if (string.IsNullOrEmpty(uri)) return false;
            try
            {
                // 本地查看器域（虚拟主机）不拦截：viewer.html 的 file 参数里编码了
                // contentcache.local 的 .pdf/.epub 路径，URL 整体以 .pdf 结尾会误判。
                var host = new Uri(uri).Host;
                if (host.EndsWith("pdfviewer.local", StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith("epubreader.local", StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith("contentcache.local", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            catch { return false; }
            return uri.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                || uri.EndsWith(".epub", StringComparison.OrdinalIgnoreCase);
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string msg = e.TryGetWebMessageAsString() ?? "";
            if (msg.StartsWith("edgmark:", StringComparison.Ordinal))
            {
                PageMarkActionRequested?.Invoke(msg.Substring("edgmark:".Length));
                return;
            }
            if (msg.StartsWith("savepdf:", StringComparison.Ordinal))
            {
                _ = SaveAnnotatedPdfAsync(msg.Substring("savepdf:".Length));
                return;
            }
            if (msg.StartsWith("tts:", StringComparison.Ordinal))
            {
                TtsTextRequested?.Invoke(msg.Substring("tts:".Length));
                // 回写确认标记，页面据此判断朗读组件是否响应
                try { _webView.CoreWebView2?.ExecuteScriptAsync("window.__ttsAcked = true;"); } catch { }
                return;
            }
            if (msg.StartsWith("ntp:search:", StringComparison.Ordinal))
            {
                NtpSearchRequested?.Invoke(msg.Substring("ntp:search:".Length));
                return;
            }
            if (msg.StartsWith("audio:", StringComparison.Ordinal))
            {
                AudioPlayingChanged?.Invoke(msg.EndsWith("1"));
                return;
            }
            if (msg.StartsWith("scroll:", StringComparison.Ordinal))
            {
                Scrolled?.Invoke(msg.Substring("scroll:".Length));   // "down|123" / "up|45"
                return;
            }
            if (msg.StartsWith("swd:", StringComparison.Ordinal)
                || msg.StartsWith("swa:", StringComparison.Ordinal))
            {
                // 每页首次轮事件诊断：确认触摸板事件是否到达页面及分量/符号
                Diagnostics.Log("[Gesture] 页面轮 " + msg);
                return;
            }
            var key = ParsePageKey(msg);
            if (key.HasValue)
                PageShortcutKeyPressed?.Invoke(key.Value);
        }

        /// <summary>
        /// 查看器点"保存"后回写批注版 PDF 到 contentcache/annot_&lt;sha12(来源)&gt;.pdf，
        /// 下次打开同一来源时直接加载批注版（批注记忆）。
        /// </summary>
        private async Task SaveAnnotatedPdfAsync(string base64)
        {
            try
            {
                byte[] bytes = Convert.FromBase64String(base64);
                string? src = _currentDocSource;
                if (string.IsNullOrEmpty(src))
                {
                    Diagnostics.Log("[PDF] 批注回写跳过：缺少来源记录");
                    return;
                }
                var dir = Path.Combine(ApplicationData.Current.LocalFolder.Path, "contentcache");
                Directory.CreateDirectory(dir);
                string fileName = $"annot_{Sha12(src)}.pdf";
                await File.WriteAllBytesAsync(Path.Combine(dir, fileName), bytes);
                Diagnostics.Log($"[PDF] 批注已回写缓存: {fileName} ({bytes.Length} 字节)");
            }
            catch (Exception ex)
            {
                Diagnostics.Log($"[PDF] 批注回写失败: {ex.Message}");
            }
        }

        private static string Sha12(string s)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s));
            return Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 12);
        }

        public async Task SuspendAsync()
        {
            if (_isSuspended || _disposed) return;
            if (_webView.CoreWebView2 == null)
            {
                _suspendedUrl = _webView.Source?.ToString() ?? "";
                _isSuspended = true;
                return;
            }
            try
            {
                _suspendedUrl = _webView.Source?.ToString() ?? "";
                var result = await _webView.CoreWebView2.TrySuspendAsync();
                _isSuspended = result;
            }
            catch { _isSuspended = false; }
        }

        public async Task ResumeAsync()
        {
            if (!_isSuspended || _disposed) return;
            _isSuspended = false;
            if (_webView.CoreWebView2 != null)
            {
                _webView.CoreWebView2.Resume();
            }
            else if (!string.IsNullOrEmpty(_suspendedUrl))
            {
                _history.EngineHistoryPartial = true;
                _historyRestorePending = true;
                await NavigateAsync(_suspendedUrl);
            }
        }

        /// <summary>
        /// 本地静态资源托管：pdf.js 查看器 / epubjs 阅读器 / 文档缓存（同源加载免 CORS）。
        /// </summary>
        private void SetupLocalViewerHosts()
        {
            try
            {
                var basePath = Package.Current.InstalledLocation.Path;
                _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "pdfviewer.local",
                    Path.Combine(basePath, "Assets", "PdfViewer"),
                    CoreWebView2HostResourceAccessKind.Allow);
                _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "epubreader.local",
                    Path.Combine(basePath, "Assets", "EpubReader"),
                    CoreWebView2HostResourceAccessKind.Allow);
                _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "ntp.local",
                    Path.Combine(basePath, "Assets", "Ntp"),
                    CoreWebView2HostResourceAccessKind.Allow);
                var cacheDir = Path.Combine(ApplicationData.Current.LocalFolder.Path, "contentcache");
                Directory.CreateDirectory(cacheDir);
                _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "contentcache.local",
                    cacheDir,
                    CoreWebView2HostResourceAccessKind.Allow);
            }
            catch (Exception ex)
            {
                Diagnostics.Log($"[本地查看器] 虚拟主机映射失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 下载文档到本地缓存，再经本地查看器/阅读器打开。
        /// 用 Windows.Web.Http（UWP 原生网络栈，与 WebView2/系统代理一致），
        /// 比 System.Net.Http 在 UWP 沙箱中可靠。
        /// </summary>
        private async Task OpenLocalViewerAsync(string kind, string url)
        {
            var docKind = kind == "pdf" ? DocumentKind.Pdf : DocumentKind.Epub;
            try
            {
                // PDF 用固定 annot_<sha12(来源)> 缓存名：批注保存时回写同名文件，
                // 下次打开直接恢复批注。
                if (docKind == DocumentKind.Pdf)
                {
                    _currentDocSource = url;
                    string? annotPath = DocumentOpenService.GetCachePath(
                        $"annot_{DocumentOpenService.Sha12(url)}.pdf");
                    if (annotPath != null && File.Exists(annotPath))
                    {
                        await OpenLocalDocumentAsync(docKind, annotPath, url);
                        return;
                    }
                }

                string filePath = await DocumentOpenService.DownloadAsync(docKind, url);
                if (string.IsNullOrEmpty(filePath)) return;
                await OpenLocalDocumentAsync(docKind, filePath, url);
            }
            catch (Exception ex)
            {
                Diagnostics.Log($"[本地查看器] 打开 {kind} 失败: {ex}");
                try { NotificationService.ShowToast("打开失败", ex.Message); } catch { }
            }
        }

        /// <summary>
        /// 用 contentcache 中已有的文件打开本地 PDF/EPUB 查看器。
        /// 供本地文件打开、拖放与会话恢复共用（不重新下载）。
        /// </summary>
        public async Task OpenLocalDocumentAsync(DocumentKind kind, string cachePath, string sourceUrl)
        {
            if (_disposed || string.IsNullOrEmpty(cachePath)) return;
            try
            {
                await EnsureInitializedAsync();
                if (_webView?.CoreWebView2 == null) return;

                _currentDocSource = sourceUrl;
                string fileName = Path.GetFileName(cachePath);
                if (kind == DocumentKind.Pdf)
                {
                    // 已有批注版优先（批注回写与来源 URL/本地路径绑定）
                    string? annotPath = DocumentOpenService.GetCachePath(
                        $"annot_{DocumentOpenService.Sha12(sourceUrl ?? cachePath)}.pdf");
                    if (annotPath != null && File.Exists(annotPath))
                        fileName = Path.GetFileName(annotPath) ?? fileName;
                }

                string page = kind == DocumentKind.Pdf ? "viewer.html" : "reader.html";
                string viewerHost = kind == DocumentKind.Pdf ? "pdfviewer.local" : "epubreader.local";
                // src 参数保留来源网址/本地路径：地址栏据此显示原始来源
                string src = string.IsNullOrEmpty(sourceUrl)
                    ? ""
                    : "&src=" + Uri.EscapeDataString(sourceUrl);
                _webView.CoreWebView2.Navigate(
                    $"https://{viewerHost}/{page}?file=https://contentcache.local/{Uri.EscapeDataString(fileName)}{src}");
            }
            catch (Exception ex)
            {
                Diagnostics.Log($"[本地查看器] 打开缓存文档失败: {ex}");
            }
        }

        private static bool IsPdfLike(CoreWebView2DownloadOperation op)
        {
            return (op.MimeType?.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) == true)
                || (op.Uri?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) == true);
        }

        private static bool IsEpubLike(CoreWebView2DownloadOperation op)
        {
            return (op.MimeType?.Equals("application/epub+zip", StringComparison.OrdinalIgnoreCase) == true)
                || (op.Uri?.EndsWith(".epub", StringComparison.OrdinalIgnoreCase) == true);
        }

        private static bool IsLocalCacheUrl(string uri)
        {
            if (string.IsNullOrEmpty(uri)) return false;
            try
            {
                var host = new Uri(uri).Host;
                return host.EndsWith("pdfviewer.local", StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith("epubreader.local", StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith("contentcache.local", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// Content-Disposition 判断：无头/inline 视为"在浏览器内查看"，attachment 视为"必须下载"。
        /// </summary>
        private static bool IsAttachmentDisposition(string disposition)
        {
            if (string.IsNullOrWhiteSpace(disposition)) return false;
            return disposition.IndexOf("inline", StringComparison.OrdinalIgnoreCase) < 0;
        }

        private async void OnDownloadStarting(object sender, CoreWebView2DownloadStartingEventArgs e)
        {
            // PDF（inline）与 EPUB 下载：取消下载，经本地查看器/阅读器渲染。
            // 本地查看器域（contentcache 等）的下载不拦截，走正常下载流程（如查看器内"保存"）。
            if (!IsLocalCacheUrl(e.DownloadOperation.Uri)
                && !e.DownloadOperation.Uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
                && ((IsPdfLike(e.DownloadOperation) && !IsAttachmentDisposition(e.DownloadOperation.ContentDisposition))
                    || IsEpubLike(e.DownloadOperation)))
            {
                e.Cancel = true;
                _ = OpenLocalViewerAsync(
                    e.DownloadOperation.MimeType?.StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase) == true
                        || e.DownloadOperation.Uri?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) == true
                        ? "pdf" : "epub",
                    e.DownloadOperation.Uri ?? "");
                return;
            }

            var deferral = e.GetDeferral();
            try
            {
                var op = e.DownloadOperation;
                e.Handled = true;

                var existing = Services.DownloadManager.FindCompletedByFileNameSync(Path.GetFileName(op.ResultFilePath), op.Uri);
                if (existing != null)
                {
                    e.Cancel = true;
                    try
                    {
                        var file = await StorageFile.GetFileFromPathAsync(existing.FullPath);
                        await Windows.System.Launcher.LaunchFileAsync(file);
                    }
                    catch { }
                    return;
                }

                bool askBeforeDownload = false;
                try { askBeforeDownload = (await Services.SettingsManager.GetAsync("AskBeforeDownload") == "True"); } catch { }

                if (askBeforeDownload)
                {
                    StorageFolder? defaultFolder = null;
                    try { defaultFolder = await Services.DownloadManager.GetDownloadFolderAsync(); } catch { }

                    var dialog = new Controls.DownloadDialog(
                        Path.GetFileName(op.ResultFilePath),
                        op.Uri,
                        defaultFolder,
                        op.TotalBytesToReceive > 0 ? (long?)op.TotalBytesToReceive : null);
                    PlatformCompat.SetDialogRoot(dialog, ViewElement);

                    var result = await dialog.ShowAsync();
                    if (result != ContentDialogResult.Primary)
                    {
                        e.Cancel = true;
                        return;
                    }

                    if (!Controls.DownloadDialog.TryValidateFileName(dialog.FileName, out string safeName, out string error))
                    {
                        e.Cancel = true;
                        var invalidNameDialog = new ContentDialog
                        {
                            Title = "文件名无效",
                            Content = error,
                            CloseButtonText = "确定"
                        };
                        PlatformCompat.SetDialogRoot(invalidNameDialog, ViewElement);
                        await invalidNameDialog.ShowAsync();
                        return;
                    }

                    string folderPath = dialog.SelectedFolder?.Path ?? defaultFolder?.Path ?? "";
                    string fullPath = Path.Combine(folderPath, safeName);
                    if (File.Exists(fullPath))
                    {
                        string ext = Path.GetExtension(safeName);
                        string name = Path.GetFileNameWithoutExtension(safeName);
                        int counter = 1;
                        while (File.Exists(fullPath = Path.Combine(folderPath, $"{name} ({counter++}){ext}"))) ;
                    }
                    e.ResultFilePath = fullPath;
                    var item = await Services.DownloadManager.AddAsync(op.Uri, fullPath, Path.GetFileName(fullPath));
                    item.WebViewOperation = op;
                    item.TotalBytesToReceive = op.TotalBytesToReceive;
                    Services.DownloadManager.StartDownloadOperation(item);
                }
                else
                {
                    string fileName = Path.GetFileName(op.ResultFilePath);
                    StorageFolder folder = await Services.DownloadManager.GetDownloadFolderAsync();
                    string finalPath = Path.Combine(folder.Path, fileName);
                    if (File.Exists(finalPath))
                    {
                        string ext = Path.GetExtension(fileName);
                        string name = Path.GetFileNameWithoutExtension(fileName);
                        int counter = 1;
                        while (File.Exists(finalPath = Path.Combine(folder.Path, $"{name} ({counter++}){ext}"))) ;
                    }
                    e.ResultFilePath = finalPath;
                    var item = await Services.DownloadManager.AddAsync(op.Uri, finalPath, Path.GetFileName(finalPath));
                    item.WebViewOperation = op;
                    item.TotalBytesToReceive = op.TotalBytesToReceive;
                    Services.DownloadManager.StartDownloadOperation(item);
                }
            }
            catch (Exception ex)
            {
                e.Cancel = true;
                System.Diagnostics.Debug.WriteLine($"下载处理失败: {ex.Message}");
            }
            finally { deferral.Complete(); }
        }

        private void OnNavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (_isSuspended || _disposed) return;
            LoadingChanged?.Invoke(false);
            _ = ExecuteScriptAsync(PageGestureBridge.BuildSwipeEnabledScript(
                PageGestureBridge.IsEnabledSetting(
                    Services.SettingsManager.GetCached("SwipeNavigationEnabled"))));

            if (e.IsSuccess)
            {
                _hostHistoryNavigating = false;
                string url = sender.Source?.ToString() ?? "";
                UpdateHistoryAfterNavigation(url);
                UrlChanged?.Invoke(url);
                UpdateTitleFromDocument();
                CheckNavigationState();
                ExtractFavicon();
                _ = SeedTilesFromFavoritesIfConfiguredAsync();
            }
            else
            {
                _hostHistoryNavigating = false;
                _historyRestorePending = false;
                _history.CancelStep();
                string currentUrl = sender.Source?.ToString() ?? "";
                UrlChanged?.Invoke(currentUrl);
                ShowErrorPage(currentUrl, e.WebErrorStatus, e.HttpStatusCode);
            }
        }

        // P1-7：磁贴主页数据源=收藏夹时，ntpmetro 页加载完成后注入收藏磁贴
        private async Task SeedTilesFromFavoritesIfConfiguredAsync()
        {
            try
            {
                string uri = _webView.Source?.AbsoluteUri ?? "";
                if (!uri.Contains("/ntpmetro/")) return;
                if (!await NtpTileSeeder.ShouldSeedAsync()) return;
                await ExecuteScriptAsync(NtpTileSeeder.BuildSeedScript());
            }
            catch { }
        }

        // ---- 导航失败 → 本地错误页(参考规范 §5.5:offline/dns/cert/http + #failed-url 传参)----
        private void ShowErrorPage(string currentUrl, CoreWebView2WebErrorStatus status, int httpStatusCode)
        {
            if (_disposed || _isSuspended) return;
            if (string.IsNullOrEmpty(currentUrl)) return;
            if (status == CoreWebView2WebErrorStatus.OperationCanceled) return;
            if (!currentUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !currentUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;

            Uri uri;
            try { uri = new Uri(currentUrl); } catch { return; }
            if (uri.Host.EndsWith("contentcache.local", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("pdfviewer.local", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("epubreader.local", StringComparison.OrdinalIgnoreCase)) return;

            string kind = "other";
            switch (status)
            {
                case CoreWebView2WebErrorStatus.HostNameNotResolved:
                    kind = "dns";
                    break;
                case CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect:
                case CoreWebView2WebErrorStatus.CertificateExpired:
                case CoreWebView2WebErrorStatus.CertificateRevoked:
                case CoreWebView2WebErrorStatus.CertificateIsInvalid:
                case CoreWebView2WebErrorStatus.ClientCertificateContainsErrors:
                    kind = "cert";
                    break;
                default:
                    if (httpStatusCode >= 400 && httpStatusCode < 600)
                        kind = "http";
                    break;
            }

            try
            {
                EnsureErrorPagesLocalFile();
                string url = $"https://contentcache.local/errorpages/error.html?kind={kind}";
                if (httpStatusCode >= 400 && httpStatusCode < 600)
                    url += $"&code={httpStatusCode}";
                url += "#" + Uri.EscapeDataString(currentUrl);
                _webView.CoreWebView2?.Navigate(url);
            }
            catch (Exception ex)
            {
                Diagnostics.Log($"[错误页] 导航失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 把包内错误页复制到 LocalFolder（contentcache.local 映射目录）。
        /// </summary>
        private static void EnsureErrorPagesLocalFile()
        {
            try
            {
                var dir = Path.Combine(ApplicationData.Current.LocalFolder.Path, "contentcache", "errorpages");
                Directory.CreateDirectory(dir);
                var dest = Path.Combine(dir, "error.html");
                string srcPath = Path.Combine(Package.Current.InstalledLocation.Path, "Assets", "ErrorPages", "error.html");
                if (File.Exists(dest))
                {
                    if (new FileInfo(dest).Length == new FileInfo(srcPath).Length) return;
                }
                byte[] bytes = File.ReadAllBytes(srcPath);
                File.WriteAllBytes(dest, bytes);
            }
            catch (Exception ex)
            {
                Diagnostics.Log($"[错误页] 复制失败: {ex.Message}");
            }
        }

        private void OnDocumentTitleChanged(object sender, object e) => UpdateTitleFromDocument();
        private void UpdateTitleFromDocument()
        {
            string newTitle = _webView.CoreWebView2?.DocumentTitle ?? "";
            if (string.IsNullOrWhiteSpace(newTitle)) newTitle = _webView.Source?.Host ?? "新标签页";
            if (newTitle != _title) { _title = newTitle; TitleChanged?.Invoke(_title); }
        }
        private void OnHistoryChanged(object sender, object e) => CheckNavigationState();
        private void CheckNavigationState()
        {
            if (_webView.CoreWebView2 != null)
            {
                CanGoBackChanged?.Invoke(CanGoBack);
                CanGoForwardChanged?.Invoke(CanGoForward);
            }
        }

        private void UpdateHistoryAfterNavigation(string url)
        {
            bool changed;
            if (_historyRestorePending)
            {
                _historyRestorePending = false;
                changed = _history.AlignCurrent(url);
            }
            else if (_history.IsStepPending)
            {
                changed = _history.CompleteStep(url);
            }
            else
            {
                changed = _history.Record(url);
            }
            if (changed) CheckNavigationState();
        }

        public void RestoreHistory(IReadOnlyList<string>? urls, int index)
        {
            _history.Restore(urls, index);
            _historyRestorePending = _history.Urls.Count > 0;
            CheckNavigationState();
        }

        private async void ExtractFavicon()
        {
            if (_webView.CoreWebView2 == null || _webView.Source?.AbsoluteUri == "about:blank") return;
            try
            {
                var result = await _webView.CoreWebView2.ExecuteScriptAsync("(function(){ var l=document.querySelector('link[rel*=\"icon\"]'); return l?l.href:''; })()");
                if (!string.IsNullOrEmpty(result)) ProcessFaviconUrl(result.Trim('"'));
            }
            catch { }
        }

        private void ProcessFaviconUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out _) || url == _faviconUri) return;
            _faviconUri = url; FaviconChanged?.Invoke(url);
        }

        private void OnContextMenuRequested(object sender, CoreWebView2ContextMenuRequestedEventArgs e)
        {
            var args = new TabContextMenuEventArgs
            {
                CanGoBack = _webView.CoreWebView2.CanGoBack,
                CanGoForward = _webView.CoreWebView2.CanGoForward,
                Location = new Windows.Foundation.Point(e.Location.X, e.Location.Y),
                MenuType = ContextMenuType.Page
            };
            var target = e.ContextMenuTarget;
            if (target != null)
            {
                try
                {
                    // 已知 WebView2 问题：ContextMenuTarget 的属性（Kind/LinkUri/
                    // SelectionText 等）在页面导航/目标失效时会抛
                    // InvalidOperationException (0x8000000E)，整体防护，失败降级为普通菜单
                    bool hasSelection = target.HasSelection;
                    if (target.Kind == CoreWebView2ContextMenuTargetKind.Image)
                    {
                        args.MenuType = ContextMenuType.Image;
                        args.ImageUrl = target.SourceUri;
                    }
                    else if (!string.IsNullOrEmpty(target.LinkUri))
                    {
                        args.MenuType = ContextMenuType.Link;
                        args.LinkUrl = target.LinkUri;
                    }
                    else if (hasSelection)
                    {
                        // 选中文本右键：主窗口/Metro 的“搜索选中内容”“标记高亮”
                        // 依赖 Selection 类型；WebView2 的 Kind 可能是 SelectedText。
                        args.MenuType = ContextMenuType.Selection;
                    }
                    args.HasSelection = hasSelection;
                    try { args.SelectionText = target.SelectionText ?? ""; } catch { args.SelectionText = ""; }
                    args.IsEditable = target.IsEditable;
                }
                catch
                {
                    args.HasSelection = false;
                    args.SelectionText = "";
                    args.IsEditable = false;
                }
            }
            ContextMenuRequested?.Invoke(args);
            e.Handled = true;
        }

        public async Task<string> ExecuteScriptAsync(string script) => (_webView?.CoreWebView2 != null) ? await _webView.CoreWebView2.ExecuteScriptAsync(script) : "";

        public void SetMetroHome() => _metroHome = true;

        public void SetInPrivate() => _inPrivate = true;

        public async Task NavigateAsync(string url)
        {
            if (_disposed) return;
            if (string.IsNullOrWhiteSpace(url)) url = "about:blank";
            // 新标签页（about:blank）→ 本地 NTP 页面（设置里可改回真空白页）
            if (url == "about:blank")
            {
                if (_inPrivate)
                {
                    // InPrivate：隐身专属新标签页（无磁贴、无历史，防泄漏）
                    EnsureNtpLocalFile();
                    string theme = Services.ThemeManager.IsDarkTheme ? "dark" : "light";
                    url = $"https://contentcache.local/ntp/index.html?theme={theme}&inprivate=1";
                }
                else if (_metroHome)
                {
                    // Metro IE 窗口：磁贴风格主页，深色固定主题
                    EnsureNtpMetroLocalFile();
                    url = "https://contentcache.local/ntpmetro/index.html?theme=dark";
                }
                else
                {
                    // 主页类型（设置→常规→新标签页主页类型）：Classic 经典主页 /
                    // Metro 磁贴主页 / Blank 空白页；旧键 NewTabShowNtp 作兼容回退
                    string ntpType = "Classic";
                    try
                    {
                        string? v = await Services.SettingsManager.GetAsync("NewTabPageType");
                        if (!string.IsNullOrEmpty(v)) ntpType = v;
                        else if ((await Services.SettingsManager.GetAsync("NewTabShowNtp")) == "False") ntpType = "Blank";
                    }
                    catch { }
                    if (ntpType == "Metro")
                    {
                        EnsureNtpMetroLocalFile();
                        url = "https://contentcache.local/ntpmetro/index.html?theme=dark";
                    }
                    else if (ntpType != "Blank")
                    {
                        // 页面经 contentcache.local（LocalFolder）托管：InstalledLocation 的
                        // ntp.local 映射在部分环境中不生效（导航会 ERR_ACCESS_DENIED），
                        // LocalFolder 通道经 PDF/EPUB 缓存长期验证可用。
                        EnsureNtpLocalFile();
                        string theme = Services.ThemeManager.IsDarkTheme ? "dark" : "light";
                        url = $"https://contentcache.local/ntp/index.html?theme={theme}";
                    }
                }
            }

            try
            {
                await EnsureInitializedAsync();
                if (_webView.CoreWebView2 == null)
                {
                    LoadingChanged?.Invoke(false);
                    return;
                }

                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                {
                    string candidate = "https://" + url;
                    if (!Uri.TryCreate(candidate, UriKind.Absolute, out uri))
                        uri = new Uri("about:blank");
                }
                _webView.CoreWebView2.Navigate(uri.AbsoluteUri);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebView2 导航异常: {ex.Message}");
                LoadingChanged?.Invoke(false);
                UrlChanged?.Invoke($"error://{url}?error={Uri.EscapeDataString(ex.Message)}");
            }
        }

        /// <summary>
        /// 把包内 NTP 页面复制到 LocalFolder（contentcache.local 映射目录），
        /// 确保 WebView2 可经已生效的 LocalFolder 虚拟主机通道访问。
        /// </summary>
        private static void EnsureNtpLocalFile()
        {
            try
            {
                var dir = Path.Combine(ApplicationData.Current.LocalFolder.Path, "contentcache", "ntp");
                Directory.CreateDirectory(dir);
                var dest = Path.Combine(dir, "index.html");
                if (File.Exists(dest))
                {
                    var srcLen = new FileInfo(Path.Combine(Package.Current.InstalledLocation.Path, "Assets", "Ntp", "index.html")).Length;
                    if (new FileInfo(dest).Length == srcLen) return;
                }
                byte[] bytes = File.ReadAllBytes(Path.Combine(Package.Current.InstalledLocation.Path, "Assets", "Ntp", "index.html"));
                File.WriteAllBytes(dest, bytes);
            }
            catch (Exception ex)
            {
                Diagnostics.Log($"[本地查看器] NTP 页面复制失败: {ex.Message}");
            }
        }

        /// <summary>
        /// Metro IE 磁贴主页：复制 Assets\NtpMetro\ 到 LocalFolder 的
        /// contentcache\ntpmetro 目录（与 EnsureNtpLocalFile 同机制）。
        /// </summary>
        private static void EnsureNtpMetroLocalFile()
        {
            try
            {
                var dir = Path.Combine(ApplicationData.Current.LocalFolder.Path, "contentcache", "ntpmetro");
                Directory.CreateDirectory(dir);
                var dest = Path.Combine(dir, "index.html");
                if (File.Exists(dest))
                {
                    var srcLen = new FileInfo(Path.Combine(Package.Current.InstalledLocation.Path, "Assets", "NtpMetro", "index.html")).Length;
                    if (new FileInfo(dest).Length == srcLen) return;
                }
                byte[] bytes = File.ReadAllBytes(Path.Combine(Package.Current.InstalledLocation.Path, "Assets", "NtpMetro", "index.html"));
                File.WriteAllBytes(dest, bytes);
            }
            catch (Exception ex)
            {
                Diagnostics.Log($"[本地查看器] Metro NTP 页面复制失败: {ex.Message}");
            }
        }

        public async Task NavigateToHtmlAsync(string html)
        {
            if (_disposed || string.IsNullOrEmpty(html)) return;
            try
            {
                await EnsureInitializedAsync();
                _webView.CoreWebView2?.NavigateToString(html);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebView2 NavigateToString 异常: {ex.Message}");
            }
        }

        public async Task GoBackAsync()
        {
            if (!CanGoBack) return;
            await EnsureInitializedAsync();
            if (_webView.CoreWebView2 == null) return;

            bool useHost = _history.CanGoBack
                && (_history.EngineHistoryPartial || !_webView.CoreWebView2.CanGoBack);
            if (useHost)
            {
                string? url = _history.PeekStep(-1);
                if (url == null) return;
                _history.BeginStep(-1);
                _history.EngineHistoryPartial = true;
                await NavigateHistoryEntryAsync(url);
                return;
            }

            _history.BeginStep(-1);
            _webView.CoreWebView2.GoBack();
        }

        public async Task GoForwardAsync()
        {
            if (!CanGoForward) return;
            await EnsureInitializedAsync();
            if (_webView.CoreWebView2 == null) return;

            bool useHost = _history.CanGoForward
                && (_history.EngineHistoryPartial || !_webView.CoreWebView2.CanGoForward);
            if (useHost)
            {
                string? url = _history.PeekStep(1);
                if (url == null) return;
                _history.BeginStep(1);
                _history.EngineHistoryPartial = true;
                await NavigateHistoryEntryAsync(url);
                return;
            }

            _history.BeginStep(1);
            _webView.CoreWebView2.GoForward();
        }

        private async Task NavigateHistoryEntryAsync(string url)
        {
            try
            {
                _hostHistoryNavigating = true;
                if (!await DocumentOpenService.TryNavigateAsync(this, url))
                    await NavigateAsync(url);
            }
            catch (Exception ex)
            {
                _hostHistoryNavigating = false;
                _history.CancelStep();
                Diagnostics.Log($"[历史] 导航失败 url={url}: {ex.Message}");
            }
        }
        public Task RefreshAsync() { _webView.CoreWebView2?.Reload(); return Task.CompletedTask; }
        public Task StopAsync() { _webView.CoreWebView2?.Stop(); return Task.CompletedTask; }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            // 窗口关闭竞态：EnsureInitializedAsync 可能仍在等待此信号量，
            // 此时 Dispose 会抛 ObjectDisposedException——仅记录，不阻断后续释放
            try { _initLock?.Dispose(); }
            catch (Exception ex) { Services.Diagnostics.Log($"[WebView2] 信号量释放异常: {ex.Message}"); }
            if (_webView == null) return;

            // 解除事件
            _webView.NavigationCompleted -= OnNavigationCompleted;
            if (_webView.CoreWebView2 != null)
            {
                try
                {
                    _webView.CoreWebView2.DocumentTitleChanged -= OnDocumentTitleChanged;
                    _webView.CoreWebView2.HistoryChanged -= OnHistoryChanged;
                    _webView.CoreWebView2.ContextMenuRequested -= OnContextMenuRequested;
                    _webView.CoreWebView2.DownloadStarting -= OnDownloadStarting;
                    _webView.CoreWebView2.NewWindowRequested -= OnNewWindowRequested;
                    _webView.CoreWebView2.NavigationStarting -= OnNavigationStarting;
                }
                catch (Exception ex)
                {
                    // 窗口销毁竞态下 CoreWebView2 可能已失效——记录而非静默，
                    // 否则调试器首轮中断时零线索
                    Services.Diagnostics.Log($"[WebView2] 事件解绑异常: {ex.Message}");
                }
            }

            try
            {
                (_webView.Parent as Panel)?.Children.Remove(_webView);
                _webView.Close();
            }
            catch (Exception ex)
            {
                // 已知噪音源：AppWindow 销毁竞态下 Close 抛 COMException——落日志定位
                Services.Diagnostics.Log($"[WebView2] Close 异常: {ex.Message}");
            }
            _webView = null!;

            TitleChanged = null;
            UrlChanged = null;
            CanGoBackChanged = null;
            CanGoForwardChanged = null;
            FaviconChanged = null;
            ContextMenuRequested = null;
            NewWindowRequested = null;
            LoadingChanged = null;
        }
    }
}