using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OzonAnalytics.Application.Interfaces.Repositories;
using OzonAnalytics.Application.Interfaces.Sync;
using OzonAnalytics.Application.Options;
using OzonAnalytics.Domain.Enums;

namespace OzonAnalytics.Application.Services.Sync
{
    public class StaleSyncReaper : IStaleSyncReaper
    {
        private readonly SyncLockOptions _options;
        private readonly ISyncLogRepository _logRepository;
        private readonly ILogger<StaleSyncReaper> _logger;
        private readonly ISyncLock _syncLock;
        private readonly IShopRepository _shopRepository;

        public StaleSyncReaper(IOptions<SyncLockOptions> options, ISyncLogRepository logRepository, ILogger<StaleSyncReaper> logger, ISyncLock syncLock, IShopRepository shopRepository)
        {
            _options = options.Value;
            _logRepository = logRepository;
            _logger = logger;
            _syncLock = syncLock;
            _shopRepository = shopRepository;
        }
        public async Task<int> ReapAsync(CancellationToken ct)
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-_options.LockTtlMinutes * 2);

            var stalledLogs = await _logRepository.GetStalledLogs(cutoff, ct);
            var fixShops = 0;

            foreach (var stalledLog in stalledLogs)
            {
                var isKeyTaken = await _syncLock.IsKeyTakenAsync(stalledLog.ShopId);
                if (isKeyTaken) continue;
                var shop = await _shopRepository.GetByIdAsync(stalledLog.ShopId, ct);

                if (shop is not null && shop.Status == ShopStatus.Syncing)
                {
                    shop.MarkIdle();
                    await _shopRepository.UpdateShopAsync(shop, ct);
                }
                stalledLog.Fail(shop is null ? $"Синхронизация прервана, магазин не найден" : $"Синхронизация прервана, не завершилась за {_options.LockTtlMinutes * 2} минут");
                await _logRepository.UpdateAsync(stalledLog, ct);
                fixShops++;
            }
            if (fixShops > 0) _logger.LogWarning("Починено {countLogs} магазинов", fixShops);

            return fixShops;
        }
    }
}
