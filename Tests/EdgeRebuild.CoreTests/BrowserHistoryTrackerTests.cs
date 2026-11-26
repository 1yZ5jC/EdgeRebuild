using System.Collections.Generic;
using EdgeRebuild.Core;
using Xunit;

namespace EdgeRebuild.CoreTests
{
    public class BrowserHistoryTrackerTests
    {
        [Fact]
        public void Record_AppendsAndMovesToEnd()
        {
            var history = new BrowserHistoryTracker();

            Assert.True(history.Record("https://a/"));
            Assert.True(history.Record("https://b/"));
            Assert.True(history.Record("https://c/"));

            Assert.Equal(3, history.Urls.Count);
            Assert.Equal(2, history.Index);
            Assert.True(history.CanGoBack);
            Assert.False(history.CanGoForward);
        }

        [Fact]
        public void Record_SameUrl_DoesNotDuplicate()
        {
            var history = new BrowserHistoryTracker();

            Assert.True(history.Record("https://a/"));
            Assert.False(history.Record("https://a/"));
            Assert.Single(history.Urls);
        }

        [Fact]
        public void Record_TruncatesForwardBranch()
        {
            var history = new BrowserHistoryTracker();
            history.Restore(new[] { "https://a/", "https://b/", "https://c/" }, 1);

            Assert.True(history.Record("https://d/"));

            Assert.Equal(new[] { "https://a/", "https://b/", "https://d/" }, history.Urls);
            Assert.Equal(2, history.Index);
            Assert.True(history.CanGoBack);
            Assert.False(history.CanGoForward);
        }

        [Fact]
        public void AlignCurrent_ReplacesOnlyCurrentEntry_AndKeepsForwardBranch()
        {
            var history = new BrowserHistoryTracker();
            history.Restore(new[] { "https://a/", "http://example.com/", "https://c/" }, 1);

            Assert.True(history.AlignCurrent("https://example.com/"));
            Assert.Equal(new[] { "https://a/", "https://example.com/", "https://c/" }, history.Urls);
            Assert.Equal(1, history.Index);
            Assert.True(history.CanGoForward);
        }

        [Fact]
        public void ObserveNavigationStart_CancelsStaleStep_ForOrdinaryNavigation()
        {
            var history = new BrowserHistoryTracker();
            history.Restore(new[] { "https://a/", "https://b/", "https://c/" }, 2);

            // 同文档后退没有导航完成事件，待处理步骤仍挂着；下一次普通导航必须清掉它。
            history.BeginStep(-1);
            history.ObserveNavigationStart("https://d/");

            Assert.False(history.IsStepPending);
            Assert.True(history.Record("https://d/"));
            Assert.Equal(new[] { "https://a/", "https://b/", "https://c/", "https://d/" }, history.Urls);
            Assert.Equal(3, history.Index);
        }

        [Fact]
        public void ObserveNavigationStart_KeepsStepAcrossRedirect()
        {
            var history = new BrowserHistoryTracker();
            history.Restore(new[] { "https://a/", "https://b/", "https://c/" }, 2);

            history.BeginStep(-1);
            history.ObserveNavigationStart("https://b/");
            history.ObserveNavigationStart("https://b/redirected/");

            Assert.True(history.IsStepPending);
            Assert.True(history.CompleteStep("https://b/redirected/"));
            Assert.Equal(1, history.Index);
            Assert.Equal("https://b/redirected/", history.Urls[1]);
        }

        [Fact]
        public void ObserveNavigationStart_IgnoredWithoutPendingStep()
        {
            var history = new BrowserHistoryTracker();
            history.Restore(new[] { "https://a/", "https://b/" }, 1);

            history.ObserveNavigationStart("https://c/");

            Assert.Equal(1, history.Index);
            Assert.Equal(new[] { "https://a/", "https://b/" }, history.Urls);
        }

        [Fact]
        public void Restore_KeepsBackAndForwardAvailability()
        {
            var history = new BrowserHistoryTracker();

            history.Restore(new[] { "https://a/", "https://b/", "https://c/" }, 1);

            Assert.True(history.CanGoBack);
            Assert.True(history.CanGoForward);
            Assert.True(history.EngineHistoryPartial);
            Assert.Equal("https://a/", history.PeekStep(-1));
            Assert.Equal("https://c/", history.PeekStep(1));
        }

        [Fact]
        public void CompleteStep_MovesOneEntryAndAcceptsRedirectUrl()
        {
            var history = new BrowserHistoryTracker();
            history.Restore(new[] { "https://a/", "https://b/" }, 1);

            history.BeginStep(-1);
            Assert.True(history.CompleteStep("https://a-redirect/"));

            Assert.Equal(0, history.Index);
            Assert.Equal("https://a-redirect/", history.Urls[0]);
        }

        [Fact]
        public void CancelStep_LeavesIndexUntouched()
        {
            var history = new BrowserHistoryTracker();
            history.Restore(new[] { "https://a/", "https://b/" }, 1);

            history.BeginStep(-1);
            history.CancelStep();

            Assert.False(history.IsStepPending);
            Assert.Equal(1, history.Index);
        }

        [Fact]
        public void Restore_ClampsIndexAndFiltersBlankEntries()
        {
            var history = new BrowserHistoryTracker();

            history.Restore(new List<string> { "", "about:blank", "https://a/", "https://b/" }, 99);

            Assert.Equal(new[] { "https://a/", "https://b/" }, history.Urls);
            Assert.Equal(1, history.Index);
        }

        [Fact]
        public void Record_TrimsOldestBeyondLimit()
        {
            var history = new BrowserHistoryTracker();
            for (int i = 0; i < BrowserHistoryTracker.MaxEntries + 5; i++)
                history.Record("https://example.com/" + i);

            Assert.Equal(BrowserHistoryTracker.MaxEntries, history.Urls.Count);
            Assert.Equal(BrowserHistoryTracker.MaxEntries - 1, history.Index);
            Assert.Equal("https://example.com/5", history.Urls[0]);
        }
    }
}
