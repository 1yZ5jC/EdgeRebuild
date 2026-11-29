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

            Assert.Null(detector.Add(-30, 0));
            Assert.Null(detector.Add(-30, 10));
            Assert.Equal(PageShortcutKey.SwipeBack, detector.Add(-40, 20));
        }

        [Fact]
        public void PositiveDelta_AccumulatesToForward()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(50, 0));
            Assert.Equal(PageShortcutKey.SwipeForward, detector.Add(60, 10));
        }

        [Fact]
        public void TwoSmallEvents_BelowRaisedThreshold_DoNotFire()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(-40, 0));
            Assert.Null(detector.Add(-40, 10));   // 80 单位不触发（旧阈值 64 会误触）
            Assert.Equal(PageShortcutKey.SwipeBack, detector.Add(-20, 20));
        }

        [Fact]
        public void SingleLargeDelta_FiresImmediately()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Equal(PageShortcutKey.SwipeBack, detector.Add(-300, 0));
        }

        [Fact]
        public void SmallSingleDelta_DoesNotFire()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(-150, 0));   // 单事件未达 240 时不触发
        }

        [Fact]
        public void SmallReverseJitter_DoesNotDiscardAccumulation()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(-50, 0));
            Assert.Null(detector.Add(10, 10));    // 反向抖动小于累计的一半：只冲减，不清零
            Assert.Null(detector.Add(-35, 20));   // 净 -75，仍不到 96
            Assert.Equal(PageShortcutKey.SwipeBack, detector.Add(-25, 30)); // 净 -100 触发
        }

        [Fact]
        public void LargeReverseDelta_RestartsAccumulation()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(-50, 0));
            Assert.Null(detector.Add(40, 10));    // 反向幅度超过累计的一半：作废旧方向
            Assert.Equal(PageShortcutKey.SwipeForward, detector.Add(60, 20));
        }

        [Fact]
        public void DirectionChange_DiscardsPreviousAccumulation()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(-50, 0));
            Assert.Null(detector.Add(50, 10));    // 反向：旧累计作废，从 +50 重新开始
            Assert.Equal(PageShortcutKey.SwipeForward, detector.Add(60, 20));
        }

        [Fact]
        public void PauseBeyondWindow_RestartsAccumulation()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Null(detector.Add(-50, 0));
            Assert.Null(detector.Add(-50, 2000)); // 超出 600ms 窗口，重新累计
            Assert.Equal(PageShortcutKey.SwipeBack, detector.Add(-50, 2010));
        }

        [Fact]
        public void Cooldown_BlocksRepeatUntilElapsed()
        {
            var detector = new TouchpadSwipeDetector();

            Assert.Equal(PageShortcutKey.SwipeBack, detector.Add(-300, 0));
            Assert.Null(detector.Add(-300, 100));
            Assert.Null(detector.Add(-300, 999));
            Assert.Equal(PageShortcutKey.SwipeBack, detector.Add(-300, 1000));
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

            Assert.Null(detector.Add(-150, 5000));
            Assert.Null(detector.Add(-150, 10));   // 时钟回退后旧累计被清空，单事件仍未达 240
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
