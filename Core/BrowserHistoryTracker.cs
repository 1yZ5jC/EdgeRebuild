using System;
using System.Collections.Generic;

namespace EdgeRebuild.Core
{
    /// <summary>
    /// 标签页宿主侧导航历史：保存实际提交的顶层 URL 与当前索引。
    /// 引擎原生历史在会话恢复后为空，由本类跨会话还原前进 / 后退；
    /// 同一会话内引擎历史可用时仍优先走引擎，保持前进后退的瞬时体验。
    /// 纯逻辑、无 WinRT 依赖，可被单元测试项目直接链接。
    /// </summary>
    public sealed class BrowserHistoryTracker
    {
        public const int MaxEntries = 100;

        private readonly List<string> _urls = new List<string>();
        private int _index = -1;
        private int _pendingStep;
        private bool _stepStarted;

        public IReadOnlyList<string> Urls => _urls;
        public int Index => _index;
        public bool CanGoBack => _index > 0;
        public bool CanGoForward => _index >= 0 && _index < _urls.Count - 1;
        public bool IsStepPending => _pendingStep != 0;

        /// <summary>
        /// 引擎历史是否已与宿主记录脱节（会话恢复、挂起恢复或宿主代执行后退后）。
        /// 为 true 时前进 / 后退完全以宿主记录为准，避免把页面导航到错误条目。
        /// </summary>
        public bool EngineHistoryPartial { get; set; }

        /// <summary>
        /// 记录一次正常提交的导航。若当前不在末尾，先丢弃前进分支；
        /// 重定向到相同 URL 或刷新同一页时不重复追加。返回是否发生变化。
        /// </summary>
        public bool Record(string? url)
        {
            _pendingStep = 0;
            _stepStarted = false;
            if (string.IsNullOrEmpty(url)) return false;
            if (string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase)) return false;
            if (_index >= 0 && _index < _urls.Count
                && string.Equals(_urls[_index], url, StringComparison.Ordinal))
                return false;

            if (_index >= 0 && _index < _urls.Count - 1)
                _urls.RemoveRange(_index + 1, _urls.Count - _index - 1);

            _urls.Add(url!);
            if (_urls.Count > MaxEntries)
                _urls.RemoveRange(0, _urls.Count - MaxEntries);
            _index = _urls.Count - 1;
            return true;
        }

        /// <summary>
        /// 会话恢复后的首次导航：地址可能被站点重定向（http→https、补斜杠等），
        /// 此时应原地修正当前条目，而不是丢弃前进分支重新追加。
        /// 返回是否发生变化。
        /// </summary>
        public bool AlignCurrent(string? url)
        {
            if (_index < 0 || _index >= _urls.Count) return false;
            if (string.IsNullOrEmpty(url)
                || string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase))
                return false;
            if (string.Equals(_urls[_index], url, StringComparison.Ordinal)) return false;
            _urls[_index] = url!;
            return true;
        }

        /// <summary>在调用引擎或宿主后退 / 前进前标记方向（-1 / +1）。</summary>
        public void BeginStep(int direction)
        {
            _pendingStep = direction < 0 ? -1 : direction > 0 ? 1 : 0;
            _stepStarted = false;
        }

        /// <summary>
        /// 导航开始：后退 / 前进真正跳到了目标地址时锁定本次步骤；
        /// 若待处理方向尚未命中目标却先开始了别的导航，说明它已失效
        /// （例如同文档后退不触发导航完成），必须清掉，避免后续普通导航被误当成后退。
        /// </summary>
        public void ObserveNavigationStart(string? url)
        {
            if (_pendingStep == 0 || _stepStarted) return;
            string? target = PeekStep(_pendingStep);
            if (target != null && string.Equals(target, url, StringComparison.Ordinal))
            {
                _stepStarted = true;
                return;
            }
            CancelStep();
        }

        /// <summary>
        /// 导航完成后推进索引。后退 / 前进发生重定向时，用最终 URL 修正该条记录。
        /// 返回是否发生变化。
        /// </summary>
        public bool CompleteStep(string? finalUrl)
        {
            if (_pendingStep == 0) return false;
            int step = _pendingStep;
            _pendingStep = 0;
            _stepStarted = false;
            int target = _index + step;
            if (target < 0 || target >= _urls.Count) return false;
            _index = target;
            if (!string.IsNullOrEmpty(finalUrl)
                && !string.Equals(finalUrl, "about:blank", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(_urls[_index], finalUrl, StringComparison.Ordinal))
            {
                _urls[_index] = finalUrl!;
            }
            return true;
        }

        /// <summary>导航失败 / 取消时清除待处理方向，避免后续普通导航被误判为后退。</summary>
        public void CancelStep()
        {
            _pendingStep = 0;
            _stepStarted = false;
        }

        /// <summary>返回相邻条目 URL，不移动索引；无条目时返回 null。</summary>
        public string? PeekStep(int direction)
        {
            int target = _index + (direction < 0 ? -1 : 1);
            return target >= 0 && target < _urls.Count ? _urls[target] : null;
        }

        /// <summary>会话恢复：装入持久化条目并定位到上次索引。</summary>
        public void Restore(IEnumerable<string>? urls, int index)
        {
            _urls.Clear();
            _pendingStep = 0;
            _stepStarted = false;
            if (urls != null)
            {
                foreach (string url in urls)
                {
                    if (string.IsNullOrEmpty(url)
                        || string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase))
                        continue;
                    _urls.Add(url);
                }
            }

            if (_urls.Count > MaxEntries)
            {
                int remove = _urls.Count - MaxEntries;
                _urls.RemoveRange(0, remove);
                index -= remove;
            }

            if (_urls.Count == 0)
            {
                _index = -1;
                EngineHistoryPartial = false;
                return;
            }

            if (index < 0) index = 0;
            if (index >= _urls.Count) index = _urls.Count - 1;
            _index = index;
            EngineHistoryPartial = _urls.Count > 1;
        }
    }
}
