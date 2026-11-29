using System.Globalization;

namespace EdgeRebuild.Core
{
    /// <summary>
    /// 页面内左右滑动桥（触摸 + 触摸板）：右滑后退、左滑前进。
    /// EdgeHTML 与 WebView2 共用同一段检测逻辑，只有上报函数不同——
    /// WebView2 用 postMessage，EdgeHTML 写入 marker 由宿主轮询。
    /// 触摸用 touch 事件；触摸板横向滚动同时兼容标准 wheel 与旧式 mousewheel，
    /// 并把 deltaMode（像素/行/页）归一成像素后再累计。
    /// 鼠标/触控笔不参与；输入框不接管；网页横向滚动优先，只有滚动到对应边缘
    /// （后退=左边缘、前进=右边缘）时才允许翻页，避免与轮播、横向表格冲突。
    /// 页面内同时绘制滑动指示器：继续滑动时提示方向，达到阈值后提示松开即导航。
    /// </summary>
    public static class PageGestureBridge
    {
        /// <summary>
        /// 宿主横向轮兜底在导航前的页面探测：返回 '1' 表示当前页面 / 指针位置
        /// 仍能朝手势方向横向滚动（或阅读器、HTML 全屏、嵌入内容），宿主必须放行；
        /// 只有已到对应边缘（后退=左边缘、前进=右边缘）才返回 '0' 允许导航。
        /// </summary>
        public static string BuildHorizontalScrollProbeScript(double x, double y, int direction)
        {
            string sx = x.ToString("0.##", CultureInfo.InvariantCulture);
            string sy = y.ToString("0.##", CultureInfo.InvariantCulture);
            string dir = direction < 0 ? "-1" : "1";
            return "(function(){"
                + " try {"
                + "   var h = (location.hostname || '').toLowerCase();"
                + "   var p = location.protocol || '';"
                + "   if (p === 'ms-local-stream:' || h === 'epubreader.local' || h === 'pdfviewer.local') return '1';"
                + "   if (document.fullscreenElement || document.webkitFullscreenElement || document.msFullscreenElement) return '1';"
                // 页面桥最近收到过横向轮：说明事件已到达网页，由页面脚本自行判断滚动/翻页，
                // 宿主兜底不再重复处理，避免两条路径对同一次手势归属判断不一致。
                + "   try { var seen = window.__edgWheelSeenAt || 0; if (seen && Date.now() - seen < 700) return '1'; } catch(e){}"
                + "   function canScrollEl(n){"
                + "     if (!n) return false;"
                + "     var max = n.scrollWidth - n.clientWidth;"
                + "     if (max <= 4) return false;"
                + "     var st = null; try { st = getComputedStyle(n); } catch(e){ return false; }"
                + "     if (!st || (st.overflowX !== 'auto' && st.overflowX !== 'scroll')) return false;"
                + "     return " + dir + " < 0 ? n.scrollLeft > 1 : n.scrollLeft < max - 1;"
                + "   }"
                + "   function canScrollDoc(n){"
                + "     if (!n) return false;"
                + "     var max = n.scrollWidth - n.clientWidth;"
                + "     if (max <= 8) return false;"
                + "     var st = null; try { st = getComputedStyle(n); } catch(e){ return false; }"
                + "     if (!st || st.overflowX === 'hidden' || st.overflowX === 'clip') return false;"
                + "     return " + dir + " < 0 ? n.scrollLeft > 1 : n.scrollLeft < max - 1;"
                + "   }"
                // EdgeHTML 下 scrollingElement 可能是 body 或与 documentElement 不一致，
                // 三个候选都检查，避免漏掉真正的横向滚动容器。
                + "   var d = document.scrollingElement;"
                + "   if (canScrollDoc(d) || canScrollDoc(document.documentElement) || canScrollDoc(document.body)) return '1';"
                // scrollLeft 在某些引擎下滞后：用视口横向偏移再确认一次。
                + "   try {"
                + "     var x = window.pageXOffset || 0;"
                + "     var de = document.documentElement;"
                + "     if (de) {"
                + "       var wmax = de.scrollWidth - de.clientWidth;"
                + "       if (wmax > 8 && " + dir + " < 0 && x > 1) return '1';"
                + "       if (wmax > 8 && " + dir + " > 0 && x < wmax - 1) return '1';"
                + "     }"
                + "   } catch(e){}"
                // elementsFromPoint 能穿透透明覆盖层，找到指针下真正的横向滚动容器；
                // 老 EdgeHTML 没有该 API 时退回 elementFromPoint。iframe/嵌入内容无法
                // 检查内部滚动，一律放行，避免把地图、轮播等嵌入内容误判成翻页。
                + "   var at = [];"
                + "   try {"
                + "     if (document.elementsFromPoint) at = document.elementsFromPoint(" + sx + "," + sy + ");"
                + "     else if (document.msElementsFromPoint) at = document.msElementsFromPoint(" + sx + "," + sy + ");"
                + "     else { var one = document.elementFromPoint(" + sx + "," + sy + "); if (one) at = [one]; }"
                + "   } catch(e){}"
                + "   for (var a=0; a<at.length; a++){"
                + "     var n = at[a];"
                + "     for (var i=0; n && i<16; i++, n=n.parentElement){"
                + "       var tag = (n.tagName || '').toLowerCase();"
                + "       if (tag === 'iframe' || tag === 'frame' || tag === 'object' || tag === 'embed') return '1';"
                + "       if (tag === 'input' || tag === 'textarea' || tag === 'select'"
                + "           || tag === 'canvas' || tag === 'video' || n.isContentEditable) return '1';"
                + "       if (canScrollEl(n)) return '1';"
                + "     }"
                + "   }"
                + " } catch(e){}"
                + " return '0';"
                + " })()";
        }

        /// <summary>宿主切换开关时同步到已打开的页面：true=启用，false=禁用并隐藏指示器。</summary>
        public static string BuildSwipeEnabledScript(bool enabled)
        {
            return "window.__edgSwipeDisabled = " + (enabled ? "false" : "true") + ";";
        }

        /// <summary>解析设置值：只有明确写入 "False" 才关闭，缺省保持启用。</summary>
        public static bool IsEnabledSetting(string? value)
        {
            return !string.Equals(value, "False", System.StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>生成滑动检测脚本；sendFunction 为页面内已有的上报函数名。</summary>
        public static string BuildSwipeScript(string sendFunction)
        {
            return "(function(){ if (window.__edgSwipeBridge) return; window.__edgSwipeBridge = true;"
                + " var docReader = false;"
                + " try {"
                + "   var h = (location.hostname || '').toLowerCase();"
                + "   var p = location.protocol || '';"
                + "   docReader = p === 'ms-local-stream:' || h === 'epubreader.local' || h === 'pdfviewer.local';"
                + " } catch(e){}"
                + " if (docReader) return;"   // 本地 EPUB/PDF 阅读器有自己的翻页交互
                + " try { if (window.top !== window) return; } catch(e){}"   // 仅顶层文档，避免 iframe 重复
                + " var sx=0, sy=0, st=0, active=false, tstart=null, tpage=false;"
                + " var wx=0, wy=0, wc=0, wt=0, wlock=0, wdiag=false, wany=false, wlast=0, wpending=0;"
                + " var wels=null, wstart=null;"   // 横向轮起手时的滚动位置快照，用于识别网页实际滚动
                // 一次触摸板手势一旦曾由网页横向滚动消费（wown），此后即使滚到边缘也不再翻页，
                // 必须抬手后重新起手（此时已在边缘）才允许导航，避免惯性滚动到边缘时误触发。
                + " var wown=false, wlastMove=0, wscrolled=false;"
                + " var twels=null, twstart=null;"   // 触摸起手时的横向滚动快照
                + " var hint=null, hintCircle=null, hintArrow=null, hintLabel=null;"
                + " var hintVisible=false, hintSide=0, hintText='';"
                + " var hintIdle=0, hintHide=0, touchTimer=0;"
                + " function report(m){ try { " + sendFunction + "(m); } catch(e){} }"
                + " function elOf(el){ return el && el.nodeType === 3 ? el.parentElement : el; }"
                + " function skipTarget(el){"
                + "   var n = elOf(el);"
                + "   for (var i=0; n && n !== document.body && i<8; i++, n=n.parentElement || n.parentNode){"
                + "     var tag = (n.tagName || '').toLowerCase();"
                + "     if (tag === 'iframe' || tag === 'frame' || tag === 'object' || tag === 'embed') return true;"
                + "     if (tag === 'input' || tag === 'textarea' || tag === 'select'"
                + "         || tag === 'canvas' || tag === 'video' || n.isContentEditable) return true;"
                + "   }"
                + "   return false;"
                + " }"
                // 触摸板/触摸：只有网页朝手势方向还能继续横向滚动时才让网页消费；
                // 已到对应边缘（后退=左边缘，前进=右边缘）才允许翻页。
                + " function canScrollX(el, dir){"
                + "   var n = elOf(el);"
                + "   for (var i=0; n && i<16; i++, n=n.parentElement || n.parentNode){"
                + "     var st = null; try { st = getComputedStyle(n); } catch(e){}"
                + "     if (!st) continue;"
                + "     if (st.overflowX !== 'auto' && st.overflowX !== 'scroll') continue;"
                + "     var max = n.scrollWidth - n.clientWidth;"
                + "     if (max <= 4) continue;"
                + "     if (dir < 0 ? n.scrollLeft > 1 : n.scrollLeft < max - 1) return true;"
                + "   }"
                + "   return false;"
                + " }"
                + " function docCanScrollX(dir){"
                + "   try {"
                // scrollingElement、documentElement、body 三者都可能是 EdgeHTML 的视口滚动宿主，
                // 不能只取其中一个，否则会把仍在横向滚动的页面误判为已到边缘。
                + "     var list = [document.scrollingElement, document.documentElement, document.body];"
                + "     for (var i=0; i<list.length; i++){"
                + "       var n = list[i];"
                + "       if (!n) continue;"
                + "       var max = n.scrollWidth - n.clientWidth;"
                + "       if (max <= 8) continue;"
                + "       var st = null; try { st = getComputedStyle(n); } catch(e2){ continue; }"
                + "       if (!st || st.overflowX === 'hidden' || st.overflowX === 'clip') continue;"
                + "       if (dir < 0 ? n.scrollLeft > 1 : n.scrollLeft < max - 1) return true;"
                + "     }"
                + "     var x = window.pageXOffset || 0;"
                + "     if (dir < 0 && x > 1) return true;"
                + "     var de = document.documentElement;"
                + "     if (de) {"
                + "       var wmax = de.scrollWidth - de.clientWidth;"
                + "       if (wmax > 8 && dir > 0 && x < wmax - 1) return true;"
                + "     }"
                + "   } catch(e){}"
                + "   return false;"
                + " }"
                + " function wheelParts(e, legacy){"
                + "   var dx=0, dy=0, mode=0;"
                + "   if (legacy) {"
                + "     if (typeof e.wheelDeltaX !== 'number' && typeof e.wheelDeltaY !== 'number'"
                + "         && typeof e.wheelDelta !== 'number') return null;"
                + "     dx = -(e.wheelDeltaX || 0) * 0.8333;"   // 120 单位 ≈ 100px
                + "     dy = -(typeof e.wheelDeltaY === 'number' ? e.wheelDeltaY : (e.wheelDelta || 0)) * 0.8333;"
                + "   } else {"
                + "     dx = e.deltaX || 0; dy = e.deltaY || 0; mode = e.deltaMode || 0;"
                + "     if (mode === 1) { dx *= 32; dy *= 32; }"
                + "     else if (mode === 2) { dx *= (window.innerWidth || 800); dy *= (window.innerHeight || 600); }"
                + "   }"
                + "   return { dx: dx, dy: dy, mode: mode };"
                + " }"
                // 记录起手时指针下所有可能横向滚动的元素（含祖先与覆盖层下的元素），
                // 触发阈值后若这些元素的 scrollLeft 已变化，说明网页自己消费了横滑，放弃翻页。
                + " function pushEl(list, n){"
                + "   if (!n || n.nodeType !== 1) return;"
                + "   for (var i=0; i<list.length; i++) if (list[i] === n) return;"
                + "   list.push(n);"
                + " }"
                + " function collectWheelEls(target, x, y){"
                + "   var list=[];"
                + "   var n=elOf(target);"
                + "   for (var i=0; n && i<24; i++, n=n.parentElement || n.parentNode) pushEl(list, n);"
                + "   var at=[];"
                + "   try {"
                + "     if (document.elementsFromPoint) at = document.elementsFromPoint(x, y);"
                + "     else if (document.msElementsFromPoint) at = document.msElementsFromPoint(x, y);"
                + "     else { var one = document.elementFromPoint(x, y); if (one) at = [one]; }"
                + "   } catch(e){}"
                + "   for (var j=0; j<at.length; j++){"
                + "     var m=at[j];"
                + "     for (var k=0; m && k<24; k++, m=m.parentElement || m.parentNode) pushEl(list, m);"
                + "   }"
                + "   pushEl(list, document.scrollingElement);"
                + "   pushEl(list, document.documentElement); pushEl(list, document.body);"
                + "   return list;"
                + " }"
                + " function snapScrollX(list){"
                + "   var out=[];"
                + "   for (var i=0; list && i<list.length; i++){"
                + "     try { out.push(list[i].scrollLeft || 0); } catch(e){ out.push(0); }"
                + "   }"
                + "   return out;"
                + " }"
                + " function scrollXMoved(list, startVals){"
                + "   for (var i=0; list && startVals && i<list.length && i<startVals.length; i++){"
                + "     try { if (Math.abs((list[i].scrollLeft || 0) - startVals[i]) > 1) return true; } catch(e){}"
                + "   }"
                + "   return false;"
                + " }"
                + " function resetWheel(){ wx=0; wy=0; wc=0; wels=null; wstart=null; }"
                // 诊断：每个页面首次出现“带横向分量”的轮事件回传一次（swa），
                // 首个真正横向分量占优的事件再回传一次（swd），用于确认事件是否到达页面。
                + " function noteWheel(src, dx, dy, mode){"
                + "   var tag = src + ',' + Math.round(dx) + ',' + Math.round(dy) + ',' + mode;"
                + "   if (!wany) { wany = true; report('swa:' + tag); }"
                + "   if (wdiag || Math.abs(dx) <= Math.abs(dy)) return;"
                + "   wdiag = true;"
                + "   report('swd:' + tag);"
                + " }"
                // ---- 页面内滑动指示器（HTML 覆盖层，避开 XAML/WebView airspace） ----
                + " function ensureHint(){"
                + "   var host = document.body || document.documentElement;"
                + "   var attached = false;"
                + "   try { attached = !!(hint && host && (host.contains ? host.contains(hint) : hint.parentNode === host)); } catch(e){}"
                + "   if (attached) return true;"
                + "   hint = hintCircle = hintArrow = hintLabel = null;"
                + "   hintSide = 0; hintText = '';"
                + "   try {"
                + "     var root = document.createElement('div');"
                + "     root.id = '__edgSwipeHint';"
                + "     try { root.setAttribute('aria-hidden', 'true'); } catch(e){}"
                + "     var s = root.style;"
                + "     s.position='fixed'; s.top='50%'; s.zIndex='2147483647'; s.display='none';"
                + "     s.pointerEvents='none'; s.opacity='0'; s.margin='0'; s.padding='0';"
                + "     s.textAlign='center'; s.fontFamily='Segoe UI, sans-serif';"
                + "     s.transition='opacity 120ms ease, transform 120ms ease';"
                + "     var circle = document.createElement('div');"
                + "     var cs = circle.style;"
                + "     cs.width='52px'; cs.height='52px'; cs.borderRadius='50%'; cs.boxSizing='border-box';"
                + "     cs.background='rgba(0,0,0,0.62)'; cs.border='2px solid rgba(255,255,255,0.5)';"
                + "     cs.boxShadow='0 2px 12px rgba(0,0,0,0.4)'; cs.display='flex';"
                + "     cs.alignItems='center'; cs.justifyContent='center'; cs.margin='0 auto';"
                + "     cs.transition='background 120ms ease, border-color 120ms ease, transform 120ms ease';"
                + "     var arrow = document.createElement('div');"
                + "     var as = arrow.style;"
                + "     as.width='14px'; as.height='14px'; as.boxSizing='border-box';"
                + "     as.borderTop='3px solid #fff'; as.borderRight='3px solid #fff';"
                + "     as.transform='rotate(45deg)'; as.marginLeft='-4px';"
                + "     circle.appendChild(arrow);"
                + "     var label = document.createElement('div');"
                + "     var ls = label.style;"
                + "     ls.marginTop='8px'; ls.display='inline-block'; ls.padding='3px 9px';"
                + "     ls.borderRadius='10px'; ls.background='rgba(0,0,0,0.62)';"
                + "     ls.border='1px solid rgba(255,255,255,0.25)'; ls.color='#fff';"
                + "     ls.fontSize='12px'; ls.lineHeight='18px'; ls.whiteSpace='nowrap';"
                + "     root.appendChild(circle); root.appendChild(label);"
                + "     host.appendChild(root);"
                + "     hint = root; hintCircle = circle; hintArrow = arrow; hintLabel = label;"
                + "     return true;"
                + "   } catch(e){ hint = null; return false; }"
                + " }"
                + " function showHint(dir, p, ready, mode){"
                + "   if (!ensureHint()) return;"
                + "   if (hintHide) { clearTimeout(hintHide); hintHide = 0; }"
                + "   if (p < 0) p = 0; else if (p > 1) p = 1;"
                + "   if (dir !== hintSide) {"
                + "     hintSide = dir;"
                + "     hint.style.left = dir < 0 ? '18px' : 'auto';"
                + "     hint.style.right = dir < 0 ? 'auto' : '18px';"
                + "     hintArrow.style.transform = dir < 0 ? 'rotate(-135deg)' : 'rotate(45deg)';"
                + "     hintArrow.style.marginLeft = dir < 0 ? '4px' : '-4px';"
                + "   }"
                + "   var text = dir < 0 ? '继续滑动可返回' : '继续滑动可前进';"
                + "   if (ready) text = mode === 'touch' ? (dir < 0 ? '松开即返回' : '松开即前进')"
                + "                                       : (dir < 0 ? '正在返回…' : '正在前进…');"
                + "   if (text !== hintText) { hintText = text; hintLabel.textContent = text; }"
                + "   hintCircle.style.background = ready ? '#0078D7' : 'rgba(0,0,0,0.62)';"
                + "   hintCircle.style.borderColor = ready ? 'rgba(255,255,255,0.95)' : 'rgba(255,255,255,0.5)';"
                + "   hintCircle.style.transform = 'scale(' + (0.92 + 0.08 * p) + ')';"
                + "   hint.style.display = 'block';"
                + "   hint.style.opacity = String(0.55 + 0.45 * p);"
                + "   hint.style.transform = 'translateY(-50%) scale(' + (0.94 + 0.06 * p) + ')';"
                + "   hintVisible = true;"
                + " }"
                + " function hideHint(){"
                + "   if (hintHide) { clearTimeout(hintHide); hintHide = 0; }"
                + "   if (hintIdle) { clearTimeout(hintIdle); hintIdle = 0; }"
                + "   if (touchTimer) { clearTimeout(touchTimer); touchTimer = 0; }"
                + "   if (!hintVisible) return;"
                + "   hintVisible = false;"
                + "   if (hint) hint.style.display = 'none';"
                + " }"
                + " function hideHintSoon(ms){"
                + "   if (hintHide) clearTimeout(hintHide);"
                + "   hintHide = setTimeout(function(){ hintHide = 0; hideHint(); }, ms);"
                + " }"
                + " function onWheel(e, legacy){"
                + "   var now = Date.now();"
                + "   if (window.__edgSwipeDisabled) { resetWheel(); hideHint(); return; }"
                + "   if (legacy && now - wlast < 80) return;"   // 同一物理事件同时派发 wheel/mousewheel 时去重
                + "   if (!legacy) wlast = now;"
                + "   if (document.fullscreenElement || document.webkitFullscreenElement || document.msFullscreenElement) { resetWheel(); hideHint(); return; }"
                + "   if (e.ctrlKey || e.shiftKey || e.altKey || e.metaKey) { resetWheel(); hideHint(); return; }"
                + "   var p = wheelParts(e, legacy);"
                + "   if (!p) { hideHint(); return; }"
                + "   var dx = p.dx, dy = p.dy;"
                // 纵向轮事件、纯纵向滚动不参与：不清空已有横向累计，避免触摸板抖动
                // 或手指标注偏差把一次连续横滑拆成多段。
                + "   if (Math.abs(dx) < 1) return;"
                + "   noteWheel(legacy ? 'm' : 'w', dx, dy, p.mode);"
                // 告知宿主兜底：横向轮已到达页面，由页面脚本决定滚动或翻页。
                // 冷却期内也要刷新，避免页面刚导航后宿主兜底接手同一次连续手势。
                + "   window.__edgWheelSeenAt = now;"
                + "   if (now < wlock) { if (!wpending) hideHint(); return; }"
                + "   if (skipTarget(e.target)) { resetWheel(); hideHint(); return; }"
                // 距上一次横向轮超过 600ms 视为新手势。一次手势只要网页曾参与横向滚动，
                // 就整段交给网页，即使中途滚到边缘也不翻页，避免惯性滚动误触发。
                + "   if (now - wlastMove > 600) { wown = false; wscrolled = false; resetWheel(); }"
                + "   wlastMove = now;"
                // 先按窗口清理过期累计，否则上一次残留的 wx 会把本次方向判反，
                // 导致检查错边缘（应查右边缘却查左边缘）。
                + "   if (now - wt > 600) resetWheel();"
                + "   var dir = wx !== 0 ? (wx < 0 ? -1 : 1) : (dx < 0 ? -1 : 1);"
                + "   if (canScrollX(e.target, dir) || docCanScrollX(dir)) {"
                + "     wown = true;"
                + "     resetWheel(); hideHint(); return;"
                + "   }"
                + "   if (wown) { resetWheel(); hideHint(); return; }"
                + "   if (!wc) { wels = collectWheelEls(e.target, e.clientX, e.clientY); wstart = snapScrollX(wels); wscrolled = false; }"
                // 起手后任何横向滚动（含未命中祖先链的容器/脚本轮播）都说明网页在消费手势。
                + "   wscrolled = wscrolled || scrollXMoved(wels, wstart);"
                + "   if (wscrolled) { resetWheel(); hideHint(); return; }"
                // 大幅反向才重新开始；小幅反向抖动只冲减累计，避免频繁清零。
                + "   if (wx !== 0 && ((wx > 0) !== (dx > 0)) && Math.abs(dx) * 2 >= Math.abs(wx)) {"
                + "     wx = 0; wy = 0; wc = 0;"
                + "   }"
                + "   wt = now; wx += dx; wy += dy; wc++;"
                + "   var need = wc >= 2 ? 96 : 240;"
                + "   var progress = Math.min(1, Math.abs(wx) / need);"
                + "   if (hintIdle) { clearTimeout(hintIdle); hintIdle = 0; }"
                + "   hintIdle = setTimeout(function(){ hintIdle = 0; resetWheel(); hideHint(); }, 700);"
                + "   if (Math.abs(wx) >= need && Math.abs(wx) > Math.abs(wy)) {"
                + "     var dir = wx < 0 ? -1 : 1;"
                // 达到阈值前网页已滚动过，就不显示“正在前进/返回”，也不导航。
                + "     if (wscrolled || scrollXMoved(wels, wstart)) { resetWheel(); hideHint(); return; }"
                + "     var list = wels, startVals = wstart;"
                + "     showHint(dir, 1, true, 'wheel');"
                + "     resetWheel();"
                + "     wlock = now + 1000;"
                // 稍等一拍：若网页在这段时间内实际滚动了横向位置（原生滚动或脚本轮播），
                // 判定为网页消费了手势，放弃导航。
                + "     wpending = setTimeout(function(){"
                + "       wpending = 0;"
                + "       if (scrollXMoved(list, startVals)) { hideHint(); return; }"
                + "       hideHintSoon(180);"
                + "       report(dir < 0 ? 'swb' : 'swf');"
                + "     }, 80);"
                + "   } else if (Math.abs(wx) >= 24) {"
                + "     showHint(wx < 0 ? -1 : 1, progress, false, 'wheel');"
                + "   } else {"
                + "     hideHint();"
                + "   }"
                + " }"
                + " document.addEventListener('touchstart', function(e){"
                + "   if (window.__edgSwipeDisabled) { active = false; hideHint(); return; }"
                + "   if (e.touches.length !== 1) { active = false; hideHint(); return; }"
                + "   if (document.fullscreenElement || document.webkitFullscreenElement || document.msFullscreenElement) { active = false; hideHint(); return; }"
                + "   var t = e.touches[0];"
                + "   if (t.clientX < 24 || t.clientX > (window.innerWidth - 24)) { active = false; hideHint(); return; }"
                + "   if (skipTarget(e.target)) { active = false; hideHint(); return; }"
                + "   sx = t.clientX; sy = t.clientY; st = Date.now(); tstart = e.target; active = true; tpage = false;"
                + "   twels = collectWheelEls(e.target, t.clientX, t.clientY); twstart = snapScrollX(twels);"
                + "   hideHint();"
                + "   if (touchTimer) clearTimeout(touchTimer);"
                + "   touchTimer = setTimeout(function(){ touchTimer = 0; if (active && Date.now() - st > 900) { active = false; hideHint(); } }, 920);"
                + " }, { passive: true, capture: true });"
                + " document.addEventListener('touchmove', function(e){"
                + "   if (window.__edgSwipeDisabled) { active = false; hideHint(); return; }"
                + "   if (!active) return;"
                + "   if (e.touches.length !== 1) { active = false; hideHint(); return; }"
                + "   var t = e.touches[0], dx = t.clientX - sx, dy = t.clientY - sy;"
                + "   if (Date.now() - st > 900) { active = false; hideHint(); return; }"
                + "   if (Math.abs(dy) > 40) { if (Math.abs(dy) > Math.abs(dx)) active = false; hideHint(); return; }"
                + "   if (Math.abs(dx) < 24) { hideHint(); return; }"
                + "   if (Math.abs(dx) <= Math.abs(dy)) return;"
                + "   var dir = dx > 0 ? -1 : 1;"   // 右滑(dir=-1)后退，左滑前进
                + "   if (scrollXMoved(twels, twstart)) tpage = true;"
                + "   if (canScrollX(tstart, dir) || docCanScrollX(dir)) { tpage = true; hideHint(); return; }"
                // 本段触摸只要滚动过网页，就整段交给网页，滚到边缘也不翻页。
                + "   if (tpage) { hideHint(); return; }"
                + "   showHint(dir, Math.abs(dx) / 120, Math.abs(dx) >= 120, 'touch');"
                + " }, { passive: true, capture: true });"
                + " document.addEventListener('touchend', function(e){"
                + "   if (window.__edgSwipeDisabled) { active = false; hideHint(); return; }"
                + "   if (touchTimer) { clearTimeout(touchTimer); touchTimer = 0; }"
                + "   if (!active) { hideHint(); return; }"
                + "   active = false;"
                + "   var t = e.changedTouches && e.changedTouches[0];"
                + "   if (!t) { hideHint(); return; }"
                + "   var dx = t.clientX - sx, dy = t.clientY - sy;"
                + "   if (Date.now() - st > 900) { hideHint(); return; }"
                + "   if (Math.abs(dx) < 120 || Math.abs(dy) > 40) { hideHint(); return; }"
                + "   var dir = dx > 0 ? -1 : 1;"
                + "   if (tpage || scrollXMoved(twels, twstart)) { hideHint(); return; }"
                + "   if (canScrollX(tstart, dir) || docCanScrollX(dir)) { hideHint(); return; }"
                + "   showHint(dir, 1, true, 'touch');"
                + "   hideHintSoon(180);"
                + "   report(dx > 0 ? 'swb' : 'swf');"
                + " }, { passive: true, capture: true });"
                + " document.addEventListener('touchcancel', function(){ active = false; tpage = false; hideHint(); },"
                + "   { passive: true, capture: true });"
                // 捕获任意横向滚动（不冒泡的 scroll 也能在捕获阶段收到），
                // 作为 80ms 复查之外的兜底信号，进一步降低轮播/嵌套滚动误判。
                + " document.addEventListener('scroll', function(e){"
                + "   if (!wels || wscrolled) return;"
                + "   try {"
                + "     var t = e.target;"
                + "     if (t === document || t === document.documentElement || t === document.body) { wscrolled = true; return; }"
                + "     for (var i=0; i<wels.length; i++){ if (wels[i] === t) { wscrolled = true; return; } }"
                + "   } catch(e2){}"
                + " }, { passive: true, capture: true });"
                + " document.addEventListener('wheel', function(e){ onWheel(e, false); },"
                + "   { passive: true, capture: true });"
                + " document.addEventListener('mousewheel', function(e){ onWheel(e, true); },"
                + "   { passive: true, capture: true });"
                + "})();";
        }
    }
}
