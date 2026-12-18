using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using OzonAnalytics.Application.Interfaces.Repositories;
using OzonAnalytics.Application.Interfaces.Sync;
using OzonAnalytics.Application.Options;
using OzonAnalytics.Application.Services.Sync;
using OzonAnalytics.Domain.Entities;
using OzonAnalytics.Domain.Enums;

namespace OzonAnalytics.Tests.Application.Services.Sync
{
    public class StaleSyncReaperTest
    {
        private readonly IOptions<SyncLockOptions> _syncLockOptions = Microsoft.Extensions.Options.Options.Create(new SyncLockOptions());
        private readonly Mock<ISyncLogRepository> _logRepository = new();
        private readonly Mock<ILogger<StaleSyncReaper>> _logger = new();
        private readonly Mock<ISyncLock> _syncLock = new();
        private readonly Mock<IShopRepository> _shopRepository = new();

        private StaleSyncReaper CreateService() => new(_syncLockOptions, _logRepository.Object, _logger.Object, _syncLock.Object, _shopRepository.Object);

        [Fact]
        public async Task ReapAsync_StaleLogNoLock_ResetsShopToReadyAndFailsLog()
        {
            var shop = new Shop(Guid.NewGuid(), "ClientId", "ApiKey", "Name", DateTime.UtcNow.AddDays(10));
            var logList = new List<SyncLog>()
            {
                new SyncLog(shop.Id, DateTime.UtcNow.AddDays(-2))
            };
            shop.MarkReady(DateTime.UtcNow.AddHours(-2));
            shop.MarkSyncing();
            _logRepository.Setup(lr => lr.GetStalledLogs(It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(logList);
            _shopRepository.Setup(sr => sr.GetByIdAsync(shop.Id, It.IsAny<CancellationToken>())).ReturnsAsync(shop);
            _syncLock.Setup(sl => sl.IsKeyTakenAsync(shop.Id)).ReturnsAsync(false);


            var data = CreateService();

            var result = await data.ReapAsync(CancellationToken.None);

            Assert.Equal(1, result);
            Assert.Equal(SyncStatus.Failed, logList[0].Status);
            Assert.Equal(ShopStatus.Ready, shop.Status);
            Assert.NotNull(logList[0].FinishedAt);
            Assert.Contains("не завершилась", logList[0].ErrorMessage!);


            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Once());
            _logRepository.Verify(r => r.UpdateAsync(logList[0], It.IsAny<CancellationToken>()), Times.Once);
        }
        [Fact]
        public async Task ReapAsync_LiveLock_SkipsLog()
        {
            var shop = new Shop(Guid.NewGuid(), "ClientId", "ApiKey", "Name", DateTime.UtcNow.AddDays(10));
            var logList = new List<SyncLog>()
            {
                new SyncLog(shop.Id, DateTime.UtcNow.AddDays(-2))
            };
            shop.MarkReady(DateTime.UtcNow.AddHours(-2));
            shop.MarkSyncing();
            _logRepository.Setup(lr => lr.GetStalledLogs(It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(logList);
            _syncLock.Setup(sl => sl.IsKeyTakenAsync(shop.Id)).ReturnsAsync(true);

            var data = CreateService();

            var result = await data.ReapAsync(CancellationToken.None);

            Assert.Equal(0, result);

            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Never());
            _logRepository.Verify(r => r.UpdateAsync(logList[0], It.IsAny<CancellationToken>()), Times.Never);
        }
        [Fact]
        public async Task ReapAsync_ShopNeverSynced_SetsPending()
        {
            var shop = new Shop(Guid.NewGuid(), "ClientId", "ApiKey", "Name", DateTime.UtcNow.AddDays(10));
            var logList = new List<SyncLog>()
            {
                new SyncLog(shop.Id, DateTime.UtcNow.AddDays(-2))
            };

            shop.MarkSyncing();
            _logRepository.Setup(lr => lr.GetStalledLogs(It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(logList);
            _shopRepository.Setup(sr => sr.GetByIdAsync(shop.Id, It.IsAny<CancellationToken>())).ReturnsAsync(shop);
            _syncLock.Setup(sl => sl.IsKeyTakenAsync(shop.Id)).ReturnsAsync(false);

            var data = CreateService();

            var result = await data.ReapAsync(CancellationToken.None);

            Assert.Equal(1, result);
            Assert.Equal(SyncStatus.Failed, logList[0].Status);
            Assert.Equal(ShopStatus.Pending, shop.Status);
            Assert.Null(shop.LastSyncedAt);
            Assert.Contains("не завершилась за", logList[0].ErrorMessage!);

        }
        [Fact]
        public async Task ReapAsync_ShopNotFound_StillFailsLog()
        {
            var shop = new Shop(Guid.NewGuid(), "ClientId", "ApiKey", "Name", DateTime.UtcNow.AddDays(10));
            var logList = new List<SyncLog>()
            {
                new SyncLog(shop.Id, DateTime.UtcNow.AddDays(-2))
            };
            shop.MarkReady(DateTime.UtcNow.AddHours(-2));
            shop.MarkSyncing();
            _logRepository.Setup(lr => lr.GetStalledLogs(It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(logList);
            _shopRepository.Setup(sr => sr.GetByIdAsync(shop.Id, It.IsAny<CancellationToken>())).ReturnsAsync((Shop?)null);
            _syncLock.Setup(sl => sl.IsKeyTakenAsync(shop.Id)).ReturnsAsync(false);


            var data = CreateService();

            var result = await data.ReapAsync(CancellationToken.None);

            Assert.Equal(1, result);
            Assert.Equal(SyncStatus.Failed, logList[0].Status);
            Assert.NotNull(logList[0].FinishedAt);
            Assert.Contains("магазин не найден", logList[0].ErrorMessage!);


            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Never());
            _logRepository.Verify(r => r.UpdateAsync(logList[0], It.IsAny<CancellationToken>()), Times.Once);
        }
        [Fact]
        public async Task ReapAsync_NoStalledLogs_ReturnsZero()
        {
            _logRepository.Setup(lr => lr.GetStalledLogs(It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<SyncLog>());

            var data = CreateService();

            var result = await data.ReapAsync(CancellationToken.None);

            Assert.Equal(0, result);
            _syncLock.Verify(sl => sl.IsKeyTakenAsync(It.IsAny<Guid>()), Times.Never);
        }
        [Fact]
        public async Task ReapAsync_ShopNotSyncing_StillClosesLog()
        {
            var shop = new Shop(Guid.NewGuid(), "ClientId", "ApiKey", "Name", DateTime.UtcNow.AddDays(10));
            var logList = new List<SyncLog>()
            {
                new SyncLog(shop.Id, DateTime.UtcNow.AddDays(-2))
            };
            shop.MarkError();
            _logRepository.Setup(lr => lr.GetStalledLogs(It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(logList);
            _shopRepository.Setup(sr => sr.GetByIdAsync(shop.Id, It.IsAny<CancellationToken>())).ReturnsAsync(shop);
            _syncLock.Setup(sl => sl.IsKeyTakenAsync(shop.Id)).ReturnsAsync(false);


            var data = CreateService();

            var result = await data.ReapAsync(CancellationToken.None);

            Assert.Equal(1, result);
            Assert.Equal(SyncStatus.Failed, logList[0].Status);
            Assert.Equal(ShopStatus.Error, shop.Status);
            Assert.NotNull(logList[0].FinishedAt);
            Assert.Contains("не завершилась", logList[0].ErrorMessage!);


            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Never());
            _logRepository.Verify(r => r.UpdateAsync(logList[0], It.IsAny<CancellationToken>()), Times.Once);
        }
    }
}
