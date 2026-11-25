using EdgeRebuild.Core;
using Xunit;

namespace EdgeRebuild.CoreTests
{
    public class TouchpadSwipeDetectorTests
    {
        [Fact]
        public void NegativeDelta_AccumulatesToBack()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(-20, 0));
            Assert.Null(detector.Add(-20, 10));
            Assert.Equal(PageShortcutKey.SwipeBack, detector.Add(-30, 20));
        }

        [Fact]
        public void PositiveDelta_AccumulatesToForward()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(30, 0));
            Assert.Equal(PageShortcutKey.SwipeForward, detector.Add(40, 10));
        }

        [Fact]
        public void SingleLargeDelta_FiresImmediately()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Equal(PageShortcutKey.SwipeBack, detector.Add(-200, 0));
        }

        [Fact]
        public void SmallSingleDelta_DoesNotFire()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(-120, 0));   // 单事件未达 160px 时不触发
        }

        [Fact]
        public void DirectionChange_DiscardsPreviousAccumulation()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(-40, 0));
            Assert.Null(detector.Add(40, 10));    // 反向：旧累计作废，从 +40 重新开始
            Assert.Equal(PageShortcutKey.SwipeForward, detector.Add(30, 20));
        }

        [Fact]
        public void PauseBeyondWindow_RestartsAccumulation()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(-40, 0));
            Assert.Null(detector.Add(-40, 2000)); // 超出 600ms 窗口，重新累计
            Assert.Equal(PageShortcutKey.SwipeBack, detector.Add(-30, 2010));
        }

        [Fact]
        public void Cooldown_BlocksRepeatUntilElapsed()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Equal(PageShortcutKey.SwipeBack, detector.Add(-200, 0));
            Assert.Null(detector.Add(-200, 100));
            Assert.Equal(PageShortcutKey.SwipeBack, detector.Add(-200, 700));
        }

        [Fact]
        public void ZeroDelta_IsIgnored()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(0, 0));
            Assert.Null(detector.Add(-20, 10));
            Assert.Null(detector.Add(-20, 20));
        }

        [Fact]
        public void ClockRollback_DropsStaleState()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(-40, 5000));
            Assert.Null(detector.Add(-40, 10));   // 时钟回退后旧累计被清空
        }
    }

    public class SwipeGestureGateTests
    {
        [Fact]
        public void TryAccept_AllowsOnceThenSuppresses()
        {
            SwipeGestureGate.Reset();

            Assert.True(SwipeGestureGate.TryAccept(10000));
            Assert.False(SwipeGestureGate.TryAccept(10000));

            SwipeGestureGate.Reset();
            Assert.True(SwipeGestureGate.TryAccept(10000));
        }

        [Fact]
        public void TryAccept_ZeroCooldown_NeverSuppresses()
        {
            SwipeGestureGate.Reset();

            Assert.True(SwipeGestureGate.TryAccept(0));
            Assert.True(SwipeGestureGate.TryAccept(0));
        }
    }
}
