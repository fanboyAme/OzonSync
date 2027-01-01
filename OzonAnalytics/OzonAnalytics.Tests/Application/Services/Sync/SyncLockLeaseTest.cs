using Moq;
using OzonAnalytics.Application.Interfaces.Sync;
using OzonAnalytics.Application.Services.Sync;

namespace OzonAnalytics.Tests.Application.Services.Sync
{
    public class SyncLockLeaseTest
    {
        private readonly Mock<ISyncLock> _syncLock = new();
        private readonly Guid _shopId = Guid.NewGuid();
        private readonly Guid _token = Guid.NewGuid();
        [Fact]
        public void Constructor_NullSyncLock_ThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() => new SyncLockLease(null!, _shopId, _token, TimeSpan.FromMilliseconds(600), null));
        }
        [Fact]
        public void Constructor_EmptyShopId_ThrowsArgumentException()
        {
            Assert.Throws<ArgumentException>(() => new SyncLockLease(_syncLock.Object, Guid.Empty, _token, TimeSpan.FromMilliseconds(600), null));
        }
        [Fact]
        public void Constructor_EmptyToken_ThrowsArgumentException()
        {
            Assert.Throws<ArgumentException>(() => new SyncLockLease(_syncLock.Object, _shopId, Guid.Empty, TimeSpan.FromMilliseconds(600), null));
        }
        [Fact]
        public void Constructor_NonPositiveTtl_ThrowsArgumentOutOfRangeException()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new SyncLockLease(_syncLock.Object, _shopId, _token, TimeSpan.FromMilliseconds(0), null));
        }
        [Theory]
        [InlineData(600, 0)]
        [InlineData(100, 100)]
        public void Constructor_InvalidRenewInterval_ThrowsArgumentOutOfRangeException(int ttl, int renewInterval)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new SyncLockLease(_syncLock.Object, _shopId, _token, TimeSpan.FromMilliseconds(ttl), TimeSpan.FromMilliseconds(renewInterval)));
        }
        [Fact]
        public void Constructor_TtlTooSmallForDefaultInterval_ThrowsArgumentOutOfRangeException()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new SyncLockLease(_syncLock.Object, _shopId, _token, TimeSpan.FromTicks(1)));
        }
        [Fact]
        public async Task Constructor_DefaultRenewInterval_RenewsEveryThirdOfTtl()
        {
            var extended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _syncLock.Setup(sl => sl.ExtendAsync(_shopId, _token, It.IsAny<TimeSpan>()))
                .Callback(() => extended.TrySetResult(true))
                .ReturnsAsync(true);

            await using var lease = new SyncLockLease(
                _syncLock.Object, _shopId, _token,
                ttl: TimeSpan.FromMilliseconds(600));
            Assert.False(lease.IsLost);
            await extended.Task.WaitAsync(TimeSpan.FromSeconds(5));

            _syncLock.Verify(sl => sl.ExtendAsync(_shopId, _token, TimeSpan.FromMilliseconds(600)), Times.AtLeastOnce());
            Assert.False(lease.IsLost);
        }
        [Fact]
        public async Task RenewLoop_ExtendReturnsTrue_RepeatedlyExtendsAndStaysAlive()
        {
            int calls = 0;
            var extended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _syncLock.Setup(sl => sl.ExtendAsync(_shopId, _token, It.IsAny<TimeSpan>()))
                .Callback(() =>
                {
                    if (Interlocked.Increment(ref calls) >= 2) extended.TrySetResult(true);
                })
                .ReturnsAsync(true);

            await using var lease = new SyncLockLease(
                _syncLock.Object, _shopId, _token,
                ttl: TimeSpan.FromMilliseconds(600),
                renewInterval: TimeSpan.FromMilliseconds(20));
            Assert.False(lease.IsLost);
            await extended.Task.WaitAsync(TimeSpan.FromSeconds(5));

            _syncLock.Verify(sl => sl.ExtendAsync(_shopId, _token, TimeSpan.FromMilliseconds(600)), Times.AtLeast(2));
            Assert.False(lease.IsLost);
        }
        [Fact]
        public async Task RenewLoop_ExtendReturnsFalse_MarksLeaseLostAndStopsRenewing()
        {
            var extended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _syncLock.Setup(sl => sl.ExtendAsync(_shopId, _token, It.IsAny<TimeSpan>()))
                .Callback(() => extended.TrySetResult(true))
                .ReturnsAsync(false);

            await using var lease = new SyncLockLease(
                _syncLock.Object, _shopId, _token,
                ttl: TimeSpan.FromMilliseconds(600),
                renewInterval: TimeSpan.FromMilliseconds(20));

            await extended.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await lease.DisposeAsync();

            _syncLock.Verify(sl => sl.ExtendAsync(_shopId, _token, TimeSpan.FromMilliseconds(600)), Times.Once());
            Assert.True(lease.IsLost);
        }
        [Fact]
        public async Task RenewLoop_ExtendThrows_MarksLeaseLostAndStopsRenewing()
        {
            var extendException = new InvalidOperationException("Redis недоступен");
            var extended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _syncLock.Setup(sl => sl.ExtendAsync(_shopId, _token, It.IsAny<TimeSpan>()))
                .Callback(() => extended.TrySetResult(true))
                .ThrowsAsync(extendException);

            await using var lease = new SyncLockLease(
                _syncLock.Object, _shopId, _token,
                ttl: TimeSpan.FromMilliseconds(600),
                renewInterval: TimeSpan.FromMilliseconds(20));

            await extended.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await lease.DisposeAsync();

            _syncLock.Verify(sl => sl.ExtendAsync(_shopId, _token, TimeSpan.FromMilliseconds(600)), Times.Once());
            Assert.True(lease.IsLost);
        }
        [Fact]
        public async Task DisposeAsync_BeforeFirstTick_DoesNotExtend()
        {
            await using var lease = new SyncLockLease(
                _syncLock.Object, _shopId, _token,
                ttl: TimeSpan.FromSeconds(10),
                renewInterval: TimeSpan.FromSeconds(5));

            await lease.DisposeAsync();

            Assert.False(lease.IsLost);

            _syncLock.Verify(sl => sl.ExtendAsync(_shopId, _token, TimeSpan.FromSeconds(10)), Times.Never());
        }
        [Fact]
        public async Task DisposeAsync_StopsRenewal_AndIsIdempotent()
        {
            int calls = 0;
            var extended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _syncLock.Setup(sl => sl.ExtendAsync(_shopId, _token, It.IsAny<TimeSpan>()))
                .Callback(() =>
                {
                    Interlocked.Increment(ref calls);
                    extended.TrySetResult(true);
                })
                .ReturnsAsync(true);

            var lease = new SyncLockLease(
                _syncLock.Object, _shopId, _token,
                ttl: TimeSpan.FromMilliseconds(600),
                renewInterval: TimeSpan.FromMilliseconds(20));

            await extended.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await lease.DisposeAsync();

            var callsAfterDispose = Volatile.Read(ref calls);

            await lease.DisposeAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(100));

            Assert.Equal(callsAfterDispose, Volatile.Read(ref calls));
            Assert.False(lease.IsLost);

            _syncLock.Verify(sl => sl.ExtendAsync(_shopId, _token, TimeSpan.FromMilliseconds(600)), Times.AtLeastOnce());

        }
        [Fact]
        public async Task DisposeAsync_WaitsForInFlightExtend_AndDoesNotMarkLost()
        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var extended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _syncLock.Setup(sl => sl.ExtendAsync(_shopId, _token, It.IsAny<TimeSpan>())).Callback(() => started.TrySetResult(true)).Returns(extended.Task);

            var lease = new SyncLockLease(
                _syncLock.Object, _shopId, _token,
                ttl: TimeSpan.FromMilliseconds(600),
                renewInterval: TimeSpan.FromMilliseconds(20));

            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var dispose = lease.DisposeAsync().AsTask();

            await Task.Delay(TimeSpan.FromMilliseconds(100));

            Assert.False(dispose.IsCompleted);

            extended.TrySetResult(true);

            await dispose.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(lease.IsLost);

            _syncLock.Verify(sl => sl.ExtendAsync(_shopId, _token, TimeSpan.FromMilliseconds(600)), Times.Once());

        }
    }
}