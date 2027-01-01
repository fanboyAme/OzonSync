using OzonAnalytics.Application.Interfaces.Sync;

namespace OzonAnalytics.Application.Services.Sync
{
    public class SyncLockLease : IAsyncDisposable
    {
        private readonly ISyncLock _syncLock;
        private readonly Guid _shopId;
        private readonly Guid _token;
        private readonly TimeSpan _ttl;
        private readonly TimeSpan _renewInterval;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _renewalTask;
        private volatile bool _isLost;
        public bool IsLost => _isLost;
        private int _disposed;

        public SyncLockLease(ISyncLock syncLock, Guid shopId, Guid token, TimeSpan ttl, TimeSpan? renewInterval = null)
        {
            ArgumentNullException.ThrowIfNull(syncLock);

            if (shopId == Guid.Empty)
                throw new ArgumentException("ShopId не может быть пустым.", nameof(shopId));

            if (token == Guid.Empty)
                throw new ArgumentException("Token не может быть пустым.", nameof(token));

            if (ttl <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(ttl), ttl, "TTL должен быть больше нуля.");

            if (renewInterval <= TimeSpan.Zero || renewInterval >= ttl)
                throw new ArgumentOutOfRangeException(nameof(renewInterval), renewInterval, "Интервал продления должен быть > 0 и < продления");


            _syncLock = syncLock;
            _shopId = shopId;
            _token = token;
            _ttl = ttl;
            _renewInterval = renewInterval ?? _ttl / 3;

            if (_renewInterval <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(ttl), ttl, "ttl слишком мал для вычисления интервала продления.");


            _renewalTask = RenewLoopAsync();
        }
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            try
            {

                _cts.Cancel();
                await _renewalTask;
            }
            finally
            {
                _cts.Dispose();
            }


        }
        private async Task RenewLoopAsync()
        {
            using var timer = new PeriodicTimer(_renewInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(_cts.Token))
                {
                    try
                    {
                        var extend = await _syncLock.ExtendAsync(_shopId, _token, _ttl);
                        if (extend)
                        {
                            continue;
                        }
                        else
                        {
                            _isLost = true;
                            break;
                        }
                    }
                    catch
                    {
                        _isLost = true;
                        break;
                    }
                }

            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {

            }
        }
    }
}
