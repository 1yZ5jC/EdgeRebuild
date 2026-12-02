using EdgeRebuild.Core;
using Xunit;

namespace EdgeRebuild.CoreTests
{
    public class PageGestureBridgeTests
    {
        [Theory]
        [InlineData("swb", PageShortcutKey.SwipeBack)]
        [InlineData("swf", PageShortcutKey.SwipeForward)]
        [InlineData("cr", PageShortcutKey.ReaderMode)]
        [InlineData("cst", PageShortcutKey.RestoreClosedTab)]
        [InlineData("csn", PageShortcutKey.NewInPrivateWindow)]
        public void Parse_MapsMarkers(string marker, PageShortcutKey expected)
        {
            Assert.Equal(expected, PageKeyMarkers.Parse(marker));
        }

        [Theory]
        [InlineData("")]
        [InlineData("unknown")]
        [InlineData("sw")]
        public void Parse_UnknownMarker_ReturnsNull(string marker)
        {
            Assert.Null(PageKeyMarkers.Parse(marker));
        }

        [Fact]
        public void BuildSwipeScript_ReportsBackAndForward()
        {
            string script = PageGestureBridge.BuildSwipeScript("send");

            Assert.Contains("touchstart", script);
            Assert.Contains("touchmove", script);
            Assert.Contains("touchend", script);
            Assert.Contains("'swb'", script);
            Assert.Contains("'swf'", script);
            Assert.Contains("send(m)", script);
            Assert.Contains("canScrollX(tstart, dir)", script);
            Assert.Contains("docCanScrollX(dir)", script);
            Assert.DoesNotContain("canScrollXAny", script);
        }

        [Fact]
        public void BuildSwipeScript_DoesNotBindMouseOrPointer()
        {
            string script = PageGestureBridge.BuildSwipeScript("mark");

            Assert.Contains("__edgSwipeBridge", script);
            Assert.DoesNotContain("mousedown", script);
            Assert.DoesNotContain("pointerdown", script);
            Assert.DoesNotContain("postMessage", script);
        }

        [Fact]
        public void BuildSwipeScript_ReportsTouchpadWheelOverscroll()
        {
            string script = PageGestureBridge.BuildSwipeScript("send");

            Assert.Contains("addEventListener('wheel'", script);
            Assert.Contains("addEventListener('mousewheel'", script);
            Assert.Contains("deltaX", script);
            Assert.Contains("wheelDeltaX", script);
            Assert.Contains("deltaMode", script);
            Assert.Contains("mode === 1", script);
            Assert.Contains("shiftKey", script);
            Assert.Contains("wc >= 2", script);
            Assert.Contains("canScrollX(e.target, dir)", script);
            Assert.Contains("docCanScrollX(dir)", script);
            Assert.Contains("scrollLeft > 1", script);
            Assert.Contains("scrollLeft < max - 1", script);
            Assert.Contains("swd:", script);
            Assert.Contains("swa:", script);
            Assert.Contains("scrollXMoved", script);
            Assert.Contains("Math.abs(dx) * 2 >= Math.abs(wx)", script);
        }

        [Fact]
        public void BuildSwipeScript_PageScrolledGestureNeverTurnsIntoNavigation()
        {
            string script = PageGestureBridge.BuildSwipeScript("send");

            // 一次手势内网页滚动过（wown/wscrolled）就不再翻页，必须在边缘重新起手。
            Assert.Contains("wown = true", script);
            Assert.Contains("if (wown) { resetWheel(); hideHint(); return; }", script);
            Assert.Contains("now - wlastMove > 600", script);
            Assert.Contains("wscrolled", script);
            Assert.Contains("addEventListener('scroll'", script);
            Assert.Contains("tpage = true", script);
            Assert.Contains("if (tpage) { hideHint(); return; }", script);
            Assert.Contains("twels = collectWheelEls", script);
            Assert.Contains("scrollXMoved(twels, twstart)", script);
            // 宿主兜底通过页面写入的时间戳识别“事件已到达网页”。
            Assert.Contains("__edgWheelSeenAt", script);
        }

        [Fact]
        public void BuildSwipeScript_CanBeDisabledAtRuntime()
        {
            string script = PageGestureBridge.BuildSwipeScript("send");

            Assert.Contains("__edgSwipeDisabled", script);
            Assert.Equal("window.__edgSwipeDisabled = false;",
                PageGestureBridge.BuildSwipeEnabledScript(true));
            Assert.Equal("window.__edgSwipeDisabled = true;",
                PageGestureBridge.BuildSwipeEnabledScript(false));
            Assert.True(PageGestureBridge.IsEnabledSetting(null));
            Assert.True(PageGestureBridge.IsEnabledSetting("True"));
            Assert.False(PageGestureBridge.IsEnabledSetting("False"));
            Assert.False(PageGestureBridge.IsEnabledSetting("false"));
        }

        [Fact]
        public void BuildSwipeScript_DrawsInPageSwipeHint()
        {
            string script = PageGestureBridge.BuildSwipeScript("send");

            Assert.Contains("__edgSwipeHint", script);
            Assert.Contains("pointerEvents", script);
            Assert.Contains("继续滑动可返回", script);
            Assert.Contains("继续滑动可前进", script);
            Assert.Contains("松开即返回", script);
            Assert.Contains("松开即前进", script);
            Assert.Contains("正在返回", script);
            Assert.Contains("hideHint", script);
        }

        [Fact]
        public void BuildSwipeScript_UsesRaisedSwipeThresholds()
        {
            string script = PageGestureBridge.BuildSwipeScript("send");

            Assert.Contains("wc >= 2 ? 96 : 240", script);
            Assert.Contains("wlock = now + 1000", script);
            Assert.Contains("Math.abs(wx) >= 24", script);
            Assert.Contains("Math.abs(dx) < 24", script);
            Assert.Contains("Math.abs(dx) >= 120", script);
            Assert.Contains("Math.abs(dx) < 120", script);
        }

        [Fact]
        public void BuildHorizontalScrollProbeScript_SuppressesHostSwipe()
        {
            string script = PageGestureBridge.BuildHorizontalScrollProbeScript(123.5, 456.25, -1);

            Assert.Contains("elementFromPoint(123.5,456.25)", script);
            Assert.Contains("elementsFromPoint", script);
            Assert.Contains("iframe", script);
            Assert.Contains("scrollWidth", script);
            Assert.Contains("overflowX", script);
            Assert.Contains("epubreader.local", script);
            Assert.Contains("fullscreenElement", script);
            Assert.Contains("scrollLeft > 1", script);
            Assert.Contains("return '1'", script);
            // 页面桥最近收到横向轮时宿主兜底放行；EdgeHTML 三个视口候选都检查。
            Assert.Contains("__edgWheelSeenAt", script);
            Assert.Contains("document.documentElement", script);
            Assert.Contains("document.body", script);
        }

        [Fact]
        public void BuildSwipeScript_SkipsDocumentReadersAndHtmlFullscreen()
        {
            string script = PageGestureBridge.BuildSwipeScript("send");

            Assert.Contains("epubreader.local", script);
            Assert.Contains("pdfviewer.local", script);
            Assert.Contains("ms-local-stream", script);
            Assert.Contains("fullscreenElement", script);
            Assert.Contains("window.top", script);
            Assert.Contains("canvas", script);
            Assert.Contains("video", script);
        }
    }
}
