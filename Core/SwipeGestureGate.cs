using System;

namespace EdgeRebuild.Core
{
    /// <summary>
    /// 页面桥与宿主级触摸板回退共用的去重闸门：同一次物理手势可能同时被
    /// 页面 wheel 脚本和宿主 XAML 横向轮检测到，只允许第一条导航生效。
    /// 纯逻辑、无 WinRT 依赖，可被单元测试项目直接链接。
    /// </summary>
    public static class SwipeGestureGate
    {
        private static readonly object Lock = new object();
        private static long _lastTicks;

        public static bool TryAccept(int cooldownMs = 1000)
        {
            lock (Lock)
            {
                long now = DateTime.UtcNow.Ticks;
                long cooldown = TimeSpan.FromMilliseconds(cooldownMs).Ticks;
                if (_lastTicks != 0 && now - _lastTicks < cooldown) return false;
                _lastTicks = now;
                return true;
            }
        }

        public static void Reset()
        {
            lock (Lock) { _lastTicks = 0; }
        }
    }
}
