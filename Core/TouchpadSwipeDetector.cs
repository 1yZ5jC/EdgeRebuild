using System;

namespace EdgeRebuild.Core
{
    /// <summary>
    /// 宿主级触摸板横向轮累计器（与页面脚本中的 wheel 逻辑保持一致）。
    /// 只处理已由调用方确认位于网页内容区内的横向轮事件；
    /// 正 delta 为向右（前进），负 delta 为向左（后退）。
    /// 纯逻辑、无 WinRT 依赖，可被单元测试项目直接链接。
    /// </summary>
    public sealed class TouchpadSwipeDetector
    {
        public const int Threshold = 96;       // 触发阈值（横向轮累计）
        public const int WindowMs = 600;       // 连续事件窗口
        public const int CooldownMs = 1000;    // 触发后冷却
        private const int SingleEventThreshold = 240;   // 单次大位移也允许触发，兼容合并事件

        private long _accumulated;
        private int _count;
        private long _lastMs;
        private long _lockUntil;

        /// <summary>加入一个横向轮 delta，返回应执行的导航键；未达阈值返回 null。</summary>
        public PageShortcutKey? Add(int delta, long nowMs)
        {
            if (nowMs < _lastMs) Reset();   // 时钟回退：丢弃旧状态
            if (nowMs < _lockUntil) return null;
            if (delta == 0) return null;

            if (_count > 0 && nowMs - _lastMs > WindowMs)
            {
                _accumulated = 0;
                _count = 0;
            }

            // 方向改变：只有反向幅度足够大（超过已累计的一半）才作废重来；
            // 触摸板抖动产生的小幅反向事件只冲减累计，避免一次连续横滑被拆散。
            if ((_accumulated > 0 && delta < 0) || (_accumulated < 0 && delta > 0))
            {
                if (Math.Abs(delta) * 2 >= Math.Abs(_accumulated))
                {
                    _accumulated = 0;
                    _count = 0;
                }
            }

            _lastMs = nowMs;
            _accumulated += delta;
            _count++;

            long magnitude = Math.Abs(_accumulated);
            if (magnitude < Threshold) return null;
            if (_count < 2 && magnitude < SingleEventThreshold) return null;

            PageShortcutKey result = _accumulated < 0
                ? PageShortcutKey.SwipeBack
                : PageShortcutKey.SwipeForward;
            _accumulated = 0;
            _count = 0;
            _lockUntil = nowMs + CooldownMs;
            return result;
        }

        public void Reset()
        {
            _accumulated = 0;
            _count = 0;
            _lastMs = 0;
            _lockUntil = 0;
        }
    }
}
