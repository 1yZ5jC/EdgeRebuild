using EdgeRebuild.Services;
using System;
using System.IO;
using Windows.Storage;
using Windows.System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;

namespace EdgeRebuild.Controls
{
    /// <summary>
    /// 旧版 Edge 风格的底部下载提示条：显示单个下载的文件名、进度和操作按钮。
    /// 只负责展示与操作当前下载；下载记录、文件夹回退等仍由 DownloadManager 管理。
    /// </summary>
    public sealed partial class DownloadBar : UserControl
    {
        private DownloadItem? _item;
        private bool _isShown;
        private bool _dismissed;
        private Storyboard? _animation;

        public event EventHandler? ViewDownloadsRequested;
        public event EventHandler? DisplayedChanged;
        public event EventHandler? ItemStateChanged;

        public DownloadBar()
        {
            this.InitializeComponent();
        }

        public DownloadItem? CurrentItem => _item;
        public bool IsDisplayed => _isShown;

        public void ShowFor(DownloadItem item)
        {
            _item = item;
            _dismissed = false;
            Refresh();

            if (_isShown) return;
            _isShown = true;
            DisplayedChanged?.Invoke(this, EventArgs.Empty);
            AnimateIn();
        }

        public void UpdateDownload(DownloadItem item)
        {
            if (!ReferenceEquals(_item, item) || _dismissed) return;
            Refresh();
        }

        /// <summary>用户主动关闭提示条：仅隐藏本条，下载继续，后续进度不再把它弹出来。</summary>
        public void Dismiss()
        {
            _dismissed = true;
            if (!_isShown) return;
            _isShown = false;
            DisplayedChanged?.Invoke(this, EventArgs.Empty);
            AnimateOut();
        }

        /// <summary>下载记录被删除（含自动清理）时收起对应提示条。</summary>
        public void HideFor(DownloadItem item)
        {
            if (!ReferenceEquals(_item, item)) return;
            _item = null;
            _dismissed = false;
            if (!_isShown) return;
            _isShown = false;
            DisplayedChanged?.Invoke(this, EventArgs.Empty);
            AnimateOut();
        }

        public void Reset()
        {
            _item = null;
            _dismissed = false;
            if (!_isShown) return;
            _isShown = false;
            DisplayedChanged?.Invoke(this, EventArgs.Empty);
            AnimateOut();
        }

        public void ApplyTheme(Brush background, SolidColorBrush foreground,
            SolidColorBrush muted, SolidColorBrush accent, bool isDark)
        {
            BarBorder.Background = background;
            BarBorder.BorderBrush = accent;
            DownloadGlyph.Foreground = accent;
            DownloadProgress.Foreground = accent;

            FileNameText.Foreground = foreground;
            StatusText.Foreground = muted;
            PauseResumeBtn.Foreground = foreground;
            CancelBtn.Foreground = foreground;
            RetryBtn.Foreground = foreground;
            OpenBtn.Foreground = foreground;
            ViewDownloadsBtn.Foreground = foreground;
            CloseBtn.Foreground = muted;

            // ModernIE 皮肤固定为深色底，但系统主题可能是浅色；用前景亮度兜底判断。
            bool darkSurface = isDark
                || (foreground.Color.R > 0xBF && foreground.Color.G > 0xBF && foreground.Color.B > 0xBF);

            if (Resources["DownloadBarHoverBrush"] is SolidColorBrush hover)
                hover.Color = darkSurface
                    ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0x14, 0x00, 0x00, 0x00);
            if (Resources["DownloadBarPressedBrush"] is SolidColorBrush pressed)
                pressed.Color = darkSurface
                    ? Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0x24, 0x00, 0x00, 0x00);
        }

        private void Refresh()
        {
            var item = _item;
            if (item == null) return;

            // AddAsync 先入库再挂 WebViewOperation；这段时间按“准备下载”显示，
            // 避免出现一个点了无效的暂停按钮。
            bool waitingForOperation = item.Status == DownloadStatus.Downloading
                && item.WebViewOperation == null;
            bool active = item.Status == DownloadStatus.Pending
                || item.Status == DownloadStatus.Downloading
                || item.Status == DownloadStatus.Paused;

            FileNameText.Text = string.IsNullOrWhiteSpace(item.FileName) ? "下载文件" : item.FileName;
            StatusText.Text = BuildStatusText(item, waitingForOperation);

            string tooltip = string.IsNullOrWhiteSpace(item.FullPath) ? FileNameText.Text : item.FullPath;
            ToolTipService.SetToolTip(FileNameText, tooltip);
            AutomationProperties.SetName(this, $"下载：{FileNameText.Text}，{StatusText.Text}");

            DownloadProgress.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            DownloadProgress.IsIndeterminate = item.Status == DownloadStatus.Downloading
                && item.Indeterminate;
            DownloadProgress.Value = Math.Clamp(item.Progress, 0, 100);

            PauseResumeBtn.Visibility = !waitingForOperation
                && (item.Status == DownloadStatus.Downloading || item.Status == DownloadStatus.Paused)
                && item.WebViewOperation != null
                    ? Visibility.Visible : Visibility.Collapsed;
            PauseResumeBtn.Content = item.Status == DownloadStatus.Paused ? "继续" : "暂停";
            AutomationProperties.SetName(PauseResumeBtn, item.Status == DownloadStatus.Paused ? "继续下载" : "暂停下载");

            CancelBtn.Visibility = !waitingForOperation && active
                ? Visibility.Visible : Visibility.Collapsed;
            CancelBtn.IsEnabled = item.WebViewOperation != null;

            RetryBtn.Visibility = item.Status == DownloadStatus.Interrupted
                || item.Status == DownloadStatus.Failed
                || item.Status == DownloadStatus.Cancelled
                    ? Visibility.Visible : Visibility.Collapsed;

            OpenBtn.Visibility = item.Status == DownloadStatus.Completed
                && !item.Deleted && File.Exists(item.FullPath)
                    ? Visibility.Visible : Visibility.Collapsed;
        }

        private static string BuildStatusText(DownloadItem item, bool waitingForOperation)
        {
            if (waitingForOperation) return "准备下载…";

            bool hasTotal = item.TotalBytesToReceive > 0;
            long received = hasTotal
                ? (long)Math.Round(item.TotalBytesToReceive * Math.Clamp(item.Progress, 0, 100) / 100.0)
                : 0;
            string sizeText = hasTotal
                ? $"{FormatBytes(received)} / {FormatBytes(item.TotalBytesToReceive)}"
                : "";

            return item.Status switch
            {
                DownloadStatus.Pending => "准备下载…",
                DownloadStatus.Downloading => hasTotal && !item.Indeterminate
                    ? $"{sizeText} - {item.Progress:0}%"
                    : "正在下载…",
                DownloadStatus.Paused => hasTotal && !item.Indeterminate
                    ? $"{sizeText} - 已暂停 ({item.Progress:0}%)"
                    : "已暂停",
                DownloadStatus.Completed => "下载已完成",
                DownloadStatus.Cancelled => "下载已取消",
                DownloadStatus.Interrupted => "下载已中断",
                DownloadStatus.Failed => "下载失败",
                DownloadStatus.FileMissing => "文件已丢失",
                _ => item.StatusText
            };
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = Math.Max(0, bytes);
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.#} {units[unit]}";
        }

        private void AnimateIn()
        {
            try
            {
                _animation?.Stop();
                Visibility = Visibility.Visible;
                SlideTransform.Y = 72;
                Opacity = 0;

                var storyboard = new Storyboard();
                var slide = new DoubleAnimation
                {
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(200),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(slide, SlideTransform);
                Storyboard.SetTargetProperty(slide, "Y");

                var fade = new DoubleAnimation
                {
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(160)
                };
                Storyboard.SetTarget(fade, this);
                Storyboard.SetTargetProperty(fade, "Opacity");

                storyboard.Children.Add(slide);
                storyboard.Children.Add(fade);
                storyboard.Completed += (s, e) =>
                {
                    if (ReferenceEquals(_animation, storyboard)) _animation = null;
                };
                _animation = storyboard;
                storyboard.Begin();
            }
            catch
            {
                Visibility = Visibility.Visible;
                SlideTransform.Y = 0;
                Opacity = 1;
            }
        }

        private void AnimateOut()
        {
            try
            {
                _animation?.Stop();
                var storyboard = new Storyboard();
                var slide = new DoubleAnimation
                {
                    To = 72,
                    Duration = TimeSpan.FromMilliseconds(150),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                };
                Storyboard.SetTarget(slide, SlideTransform);
                Storyboard.SetTargetProperty(slide, "Y");

                var fade = new DoubleAnimation
                {
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(120)
                };
                Storyboard.SetTarget(fade, this);
                Storyboard.SetTargetProperty(fade, "Opacity");

                storyboard.Children.Add(slide);
                storyboard.Children.Add(fade);
                storyboard.Completed += (s, e) =>
                {
                    if (!ReferenceEquals(_animation, storyboard)) return;
                    _animation = null;
                    // 新一轮下载可能已在收起动画期间开始；只有仍是本例时才真正折叠。
                    if (_isShown) return;
                    Visibility = Visibility.Collapsed;
                    SlideTransform.Y = 72;
                    Opacity = 0;
                };
                _animation = storyboard;
                storyboard.Begin();
            }
            catch
            {
                if (_isShown) return;
                Visibility = Visibility.Collapsed;
                SlideTransform.Y = 72;
                Opacity = 0;
            }
        }

        private void PauseResumeBtn_Click(object sender, RoutedEventArgs e)
        {
            var item = _item;
            if (item == null) return;

            if (item.Status == DownloadStatus.Paused) item.Resume();
            else item.Pause();

            Refresh();
            ItemStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void CancelBtn_Click(object sender, RoutedEventArgs e)
        {
            var item = _item;
            if (item == null) return;

            item.Cancel();
            Refresh();
            ItemStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void RetryBtn_Click(object sender, RoutedEventArgs e)
        {
            var item = _item;
            if (item == null) return;

            item.Retry();
            ItemStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private async void OpenBtn_Click(object sender, RoutedEventArgs e)
        {
            var item = _item;
            if (item == null) return;

            try
            {
                var file = await StorageFile.GetFileFromPathAsync(item.FullPath);
                await Launcher.LaunchFileAsync(file);
            }
            catch (Exception ex)
            {
                NotificationService.ShowToast("无法打开文件", ex.Message);
            }
        }

        private void ViewDownloadsBtn_Click(object sender, RoutedEventArgs e)
            => ViewDownloadsRequested?.Invoke(this, EventArgs.Empty);

        private void CloseBtn_Click(object sender, RoutedEventArgs e) => Dismiss();
    }
}
