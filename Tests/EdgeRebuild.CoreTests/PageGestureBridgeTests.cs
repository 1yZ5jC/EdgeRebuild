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
            Assert.Contains("hasScrollableX(tstart)", script);
            Assert.Contains("docHasScrollableX()", script);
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
            Assert.Contains("hasScrollableX(e.target)", script);
            Assert.Contains("docHasScrollableX()", script);
            Assert.Contains("swd:", script);
            Assert.Contains("swa:", script);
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
            string script = PageGestureBridge.BuildHorizontalScrollProbeScript(123.5, 456.25);

            Assert.Contains("elementFromPoint(123.5,456.25)", script);
            Assert.Contains("scrollWidth", script);
            Assert.Contains("overflowX", script);
            Assert.Contains("epubreader.local", script);
            Assert.Contains("fullscreenElement", script);
            Assert.Contains("return '1'", script);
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
