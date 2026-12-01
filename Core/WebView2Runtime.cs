using EdgeRebuild.Services;
using Microsoft.Web.WebView2.Core;
using System;

namespace EdgeRebuild.Core
{
    /// <summary>
    /// WebView2 Evergreen Runtime 可用性探测与缺失通知。
    /// 只缓存“可用”结果；缺失时下次访问会重新探测，用户安装运行时后无需重启即可恢复。
    /// </summary>
    public static class WebView2Runtime
    {
        private static bool _available;
        private static bool _missingNotified;

        public static bool IsAvailable
        {
            get
            {
                if (_available) return true;
                try
                {
                    string version = CoreWebView2Environment.GetAvailableBrowserVersionString(null);
                    _available = !string.IsNullOrWhiteSpace(version);
                }
                catch
                {
                    _available = false;
                }
                return _available;
            }
        }

        /// <summary>运行时缺失时触发一次；由 App 负责显示安装提示。</summary>
        public static event Action? Missing;

        public static void NotifyMissing()
        {
            if (_missingNotified) return;
            _missingNotified = true;
            Diagnostics.Log("[WebView2] 未检测到 Evergreen Runtime，已回退到 EdgeHTML");
            try { Missing?.Invoke(); } catch { }
        }
    }
}
