using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using OzonAnalytics.Application.Exceptions;
using OzonAnalytics.Application.Interfaces.Cache;
using OzonAnalytics.Application.Interfaces.Ozon;
using OzonAnalytics.Application.Interfaces.Repositories;
using OzonAnalytics.Application.Interfaces.Security;
using OzonAnalytics.Application.Interfaces.Sync;
using OzonAnalytics.Application.Interfaces.Transaction;
using OzonAnalytics.Application.Options;
using OzonAnalytics.Application.ProjectDtos.ShopDtos.ResponceDtos;
using OzonAnalytics.Application.ProjectDtos.SyncDTO;
using OzonAnalytics.Application.Services.Mapping;
using OzonAnalytics.Application.Services.Sync;
using OzonAnalytics.Domain.Entities;
using OzonAnalytics.Domain.Enums;

namespace OzonAnalytics.Tests.Application.Services.Sync
{
    public class SyncOrchestrationServiceTest
    {
        private readonly Mock<ILogger<SyncOrchestrationService>> _logger = new();

        private readonly Mock<IOzonClient> _client = new();

        private readonly Mock<IShopRepository> _shopRepository = new();
        private readonly Mock<IOrderRepository> _orderRepository = new();
        private readonly Mock<IOrderItemRepository> _orderItemRepository = new();
        private readonly Mock<IProductRepository> _productRepository = new();
        private readonly Mock<ISyncLogRepository> _syncLogRepository = new();

        private readonly Mock<IEncryptionService> _encryptionService = new();

        private readonly Mock<ITransactionManager> _transactionManager = new();

        private readonly Mock<ISyncLock> _syncLock = new();
        private readonly IOptions<SyncLockOptions> _syncLockOptions = Microsoft.Extensions.Options.Options.Create(new SyncLockOptions());
        private readonly IOptions<SyncOptions> _syncOptions = Microsoft.Extensions.Options.Options.Create(new SyncOptions());
        private readonly Mock<ICacheService> _cacheService = new();


        private SyncOrchestrationService CreateService(TimeSpan? leaseRenewInterval = null) => new(_logger.Object, _client.Object, _shopRepository.Object, _orderRepository.Object, _orderItemRepository.Object, _productRepository.Object, _syncLogRepository.Object, _encryptionService.Object, _transactionManager.Object, _syncLock.Object, _syncLockOptions, _cacheService.Object, _syncOptions, leaseRenewInterval);
        private Shop CreateShop(Guid UserId, DateTime? ozonApiKeyExpiresAt = null, DateTime? lastSyncedAt = null)
        {
            var shop = new Shop(
                UserId,
                "ClientId",
                "ApiKey",
                "Name",
                ozonApiKeyExpiresAt ?? DateTime.UtcNow.AddDays(1));
            if (lastSyncedAt.HasValue)
            {
                shop.MarkReady(lastSyncedAt.Value);
            }
            return shop;
        }

        private Task SetupLostLock(Shop shop, Guid lockToken)
        {
            var extend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _syncLock.Setup(sl => sl.ExtendAsync(shop.Id, lockToken, It.IsAny<TimeSpan>())).Callback(() => extend.TrySetResult(true)).ReturnsAsync(false);
            return extend.Task;
        }
        private OzonOrdersPageResult CreateOzonOrdersPage(string? cursor, bool hasNext, List<OzonOrderData> orderData)
        {
            return new OzonOrdersPageResult
            {
                Cursor = cursor,
                HasNext = hasNext,
                Orders = orderData
            };
        }
        private static OzonOrderData CreateOzonOrderData(
        string? postingNumber,
        string? status,
        string? substatus,
        DateTime? inProccessAt,
        long? sku,
        int? quantity,
        IEnumerable<OzonOrderItemData>? items)
        {
            return new OzonOrderData
            {
                PostingNumber = postingNumber ?? "12345-0001-1",
                Status = status ?? "acceptance_in_progress",
                Substatus = substatus ?? "posting_acceptance_in_progress",
                InProcessAt = inProccessAt ?? DateTime.UtcNow,
                Items = items?.ToList() ??
                [
                    new OzonOrderItemData()
                    {
                    Sku = sku ?? 100500,
                    Quantity = quantity ?? 1,
                    }
                ]
            };
        }

        private void SetupDefaultSuccessPath(Shop shop, Guid lockToken)
        {
            _shopRepository.Setup(sr => sr.GetByIdAsync(shop.Id, It.IsAny<CancellationToken>())).ReturnsAsync(shop);
            _syncLock.Setup(sl => sl.TryAcquireAsync(shop.Id, It.IsAny<TimeSpan>())).ReturnsAsync(lockToken);
            _syncLock.Setup(sl => sl.ExtendAsync(shop.Id, lockToken, It.IsAny<TimeSpan>())).ReturnsAsync(true);
            _shopRepository.Setup(sr => sr.UpdateShopAsync(It.IsAny<Shop>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            _syncLogRepository.Setup(sl => sl.AddAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            _encryptionService.Setup(es => es.Unprotect(It.IsAny<string>())).Returns("plainApiKey");
            _orderRepository.Setup(or => or.GetOrdersByShopId(shop.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Order>());
            _productRepository.Setup(pr => pr.GetProductByShopId(shop.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Product>());
            _transactionManager.Setup(tm => tm.BeginTransactionAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            _transactionManager.Setup(tm => tm.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            _transactionManager.Setup(tm => tm.RollbackAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        }
        [Fact]
        public async Task SyncShopAsync_ShopNotFound_NotFoundException()
        {
            var userId = Guid.NewGuid();
            var shopId = Guid.NewGuid();

            _shopRepository.Setup(sr => sr.GetByIdAsync(shopId, It.IsAny<CancellationToken>())).ReturnsAsync((Shop?)null);

            var data = CreateService();

            await Assert.ThrowsAsync<NotFoundException>(() => data.SyncShopAsync(shopId, userId, null, null, CancellationToken.None));

            _syncLock.Verify(sl => sl.TryAcquireAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>()), Times.Never);

            _client.VerifyNoOtherCalls();
        }
        [Fact]
        public async Task SyncShopAsync_WhereUserIsNotOwner_ForbiddenException()
        {
            var userId = Guid.NewGuid();
            var ownerId = Guid.NewGuid();
            var shopId = Guid.NewGuid();

            var shop = new Shop(ownerId, "ozonId", "apiKey", "name", DateTime.UtcNow);

            _shopRepository.Setup(sr => sr.GetByIdAsync(shopId, It.IsAny<CancellationToken>())).ReturnsAsync(shop);

            var data = CreateService();

            await Assert.ThrowsAsync<ForbiddenException>(() => data.SyncShopAsync(shopId, userId, null, null, CancellationToken.None));

            _syncLock.Verify(sl => sl.TryAcquireAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>()), Times.Never);

            _client.VerifyNoOtherCalls();
        }
        [Fact]
        public async Task SyncShopAsync_ShopLocked_ConflictException()
        {
            var ownerId = Guid.NewGuid();
            var shopId = Guid.NewGuid();
            var expectedTtl = TimeSpan.FromMinutes(_syncLockOptions.Value.LockTtlMinutes);

            var shop = new Shop(ownerId, "ozonId", "apiKey", "name", DateTime.UtcNow);

            _shopRepository.Setup(sr => sr.GetByIdAsync(shopId, It.IsAny<CancellationToken>())).ReturnsAsync(shop);
            _syncLock.Setup(sl => sl.TryAcquireAsync(shopId, expectedTtl)).ReturnsAsync((Guid?)null);

            var data = CreateService();

            await Assert.ThrowsAsync<ConflictException>(() => data.SyncShopAsync(shopId, ownerId, null, null, CancellationToken.None));

            _shopRepository.Verify(sr => sr.UpdateShopAsync(It.IsAny<Shop>(), It.IsAny<CancellationToken>()), Times.Never);
            _syncLock.Verify(sl => sl.TryAcquireAsync(shopId, expectedTtl), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shopId, It.IsAny<Guid>()), Times.Never);

            _client.VerifyNoOtherCalls();
        }
        [Fact]
        public async Task SyncShopAsync_EmptyApiKey_ThrowsAndReleasesLock()
        {
            var ownerId = Guid.NewGuid();
            var shopId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();

            var shop = new Shop(ownerId, "ozonId", "apiKey", "name", DateTime.UtcNow);


            _shopRepository.Setup(sr => sr.GetByIdAsync(shopId, It.IsAny<CancellationToken>())).ReturnsAsync(shop);
            _syncLock.Setup(sl => sl.TryAcquireAsync(shopId, It.IsAny<TimeSpan>())).ReturnsAsync(syncLockId);
            _shopRepository.Setup(sr => sr.UpdateShopAsync(It.IsAny<Shop>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            _syncLogRepository.Setup(sl => sl.AddAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            _encryptionService.Setup(es => es.Unprotect(It.IsAny<string>())).Returns("");

            var data = CreateService();

            await Assert.ThrowsAsync<InvalidOperationException>(() => data.SyncShopAsync(shopId, ownerId, DateTime.UtcNow, 10, CancellationToken.None));

            _orderRepository.Verify(or => or.GetOrdersByShopId(shopId, It.IsAny<CancellationToken>()), Times.Never);
            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Exactly(2));
            _syncLogRepository.Verify(sr => sr.AddAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>()), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shopId, It.IsAny<Guid>()), Times.Once);
            _shopRepository.Verify(sr => sr.ClearTracker(), Times.Once);

            _client.VerifyNoOtherCalls();
        }
        [Fact]
        public async Task SyncShopAsync_WhenGetOrdersByShopIdReturnsNull_ThrowsAndHandlesFailure()
        {
            var ownerId = Guid.NewGuid();
            var shopId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();

            var shop = new Shop(ownerId, "ozonId", "apiKey", "name", DateTime.UtcNow);


            _shopRepository.Setup(sr => sr.GetByIdAsync(shopId, It.IsAny<CancellationToken>())).ReturnsAsync(shop);
            _syncLock.Setup(sl => sl.TryAcquireAsync(shopId, It.IsAny<TimeSpan>())).ReturnsAsync(syncLockId);
            _shopRepository.Setup(sr => sr.UpdateShopAsync(It.IsAny<Shop>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            _syncLogRepository.Setup(sl => sl.AddAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            _encryptionService.Setup(es => es.Unprotect(It.IsAny<string>())).Returns("plainApiKey");
            _orderRepository.Setup(or => or.GetOrdersByShopId(shopId, It.IsAny<CancellationToken>())).ReturnsAsync((List<Order>)null!);

            var data = CreateService();

            await Assert.ThrowsAsync<ArgumentNullException>(() => data.SyncShopAsync(shopId, ownerId, DateTime.UtcNow, 10, CancellationToken.None));

            _productRepository.Verify(pr => pr.GetProductByShopId(shopId, It.IsAny<CancellationToken>()), Times.Never);
            _orderRepository.Verify(or => or.GetOrdersByShopId(shopId, It.IsAny<CancellationToken>()), Times.Once);
            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Exactly(2));
            _syncLogRepository.Verify(sr => sr.AddAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>()), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shopId, It.IsAny<Guid>()), Times.Once);
            _shopRepository.Verify(sr => sr.ClearTracker(), Times.Once);

            _client.VerifyNoOtherCalls();
        }
        [Fact]
        public async Task SyncShopAsync_WhenGetProductByShopIdReturnsNull_ThrowsAndHandlesFailure()
        {
            var ownerId = Guid.NewGuid();
            var shopId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();

            var shop = new Shop(ownerId, "ozonId", "apiKey", "name", DateTime.UtcNow);


            _shopRepository.Setup(sr => sr.GetByIdAsync(shopId, It.IsAny<CancellationToken>())).ReturnsAsync(shop);
            _syncLock.Setup(sl => sl.TryAcquireAsync(shopId, It.IsAny<TimeSpan>())).ReturnsAsync(syncLockId);
            _shopRepository.Setup(sr => sr.UpdateShopAsync(It.IsAny<Shop>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            _syncLogRepository.Setup(sl => sl.AddAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            _encryptionService.Setup(es => es.Unprotect(It.IsAny<string>())).Returns("plainApiKey");
            _orderRepository.Setup(or => or.GetOrdersByShopId(shopId, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Order>());
            _productRepository.Setup(pr => pr.GetProductByShopId(shopId, It.IsAny<CancellationToken>())).ReturnsAsync((List<Product>)null!);

            var data = CreateService();

            await Assert.ThrowsAsync<ArgumentNullException>(() => data.SyncShopAsync(shopId, ownerId, DateTime.UtcNow, 10, CancellationToken.None));

            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never());
            _productRepository.Verify(pr => pr.GetProductByShopId(shopId, It.IsAny<CancellationToken>()), Times.Once);
            _orderRepository.Verify(or => or.GetOrdersByShopId(shopId, It.IsAny<CancellationToken>()), Times.Once);
            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Exactly(2));
            _syncLogRepository.Verify(sr => sr.AddAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>()), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shopId, It.IsAny<Guid>()), Times.Once);
            _shopRepository.Verify(sr => sr.ClearTracker(), Times.Once);

            _client.VerifyNoOtherCalls();
        }
        [Theory]
        [InlineData(0, 1)]
        [InlineData(-5, 1)]
        [InlineData(100000, 1000)]
        public async Task SyncShopAsync_LimitOutOfRange_ClampedToBounds(int requestedLimit, int expected)
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            int? result = int.MinValue;

            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Callback<string, string, DateTime, DateTime, string?, int, CancellationToken>((_, _, _, _, _, limit, _) => result = limit).ReturnsAsync(CreateOzonOrdersPage(null, false, []));

            var data = CreateService();

            await data.SyncShopAsync(shop.Id, ownerId, null, requestedLimit, CancellationToken.None);

            Assert.Equal(expected, result);
        }
        [Fact]
        public async Task SyncShopAsync_ExplicitSinceAndLimit_PassedToClient()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();

            var lastSyncedAt = DateTime.UtcNow.AddDays(-2);
            var shop = CreateShop(ownerId, lastSyncedAt: lastSyncedAt);
            var requestedSince = DateTime.UtcNow.AddDays(-3);
            var sentLimit = int.MinValue;
            var sentSince = DateTime.MinValue;
            SetupDefaultSuccessPath(shop, syncLockId);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Callback<string, string, DateTime, DateTime, string?, int, CancellationToken>((_, _, s, _, _, l, _) => { sentSince = s; sentLimit = l; }).ReturnsAsync(CreateOzonOrdersPage(null, false, []));

            var data = CreateService();

            await data.SyncShopAsync(shop.Id, ownerId, requestedSince, 10, CancellationToken.None);

            Assert.Equal(requestedSince, sentSince);
            Assert.Equal(10, sentLimit);

        }
        [Fact]
        public async Task SyncShopAsync_NoSince_UsesLastSyncedAtMinus14Days()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();

            var lastSyncedAt = DateTime.UtcNow.AddDays(-2);
            var shop = CreateShop(ownerId, lastSyncedAt: lastSyncedAt);
            var sentLimit = int.MinValue;
            var sentSince = DateTime.MinValue;
            SetupDefaultSuccessPath(shop, syncLockId);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Callback<string, string, DateTime, DateTime, string?, int, CancellationToken>((_, _, s, _, _, l, _) => { sentSince = s; sentLimit = l; }).ReturnsAsync(CreateOzonOrdersPage(null, false, []));

            var data = CreateService();

            await data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None);

            Assert.Equal(lastSyncedAt.AddDays(-14), sentSince);
            Assert.Equal(50, sentLimit);

        }
        [Fact]
        public async Task SyncShopAsync_Success_One_Page()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            SyncLog? syncLog = null;

            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);

            var ozonOrder = CreateOzonOrderData(null, null, null, null, null, null, null);

            var ozonOrderPage = CreateOzonOrdersPage(null, false, [ozonOrder]);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(ozonOrderPage);
            _syncLogRepository.Setup(slr => slr.AddAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>())).Callback<SyncLog, CancellationToken>((log, _) => syncLog = log).Returns(Task.CompletedTask);

            var data = CreateService();

            await data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None);

            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), 50, It.IsAny<CancellationToken>()), Times.Once());

            _orderRepository.Verify(or => or.AddRangeAsync(It.Is<List<Order>>(order => order.Count == 1 && order[0].OzonOrderId == ozonOrder.PostingNumber), It.IsAny<CancellationToken>()), Times.Once());
            _productRepository.Verify(pr => pr.AddRangeAsync(It.Is<List<Product>>(product => product.Count == 1 && product[0].OzonSku == ozonOrder.Items[0].Sku), It.IsAny<CancellationToken>()), Times.Once());
            _orderItemRepository.Verify(oit => oit.AddRangeAsync(It.Is<List<OrderItem>>(orderItem => orderItem.Count == 1 && orderItem[0].Quantity == ozonOrder.Items[0].Quantity), It.IsAny<CancellationToken>()), Times.Once());
            _transactionManager.Verify(tm => tm.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
            _cacheService.Verify(cs => cs.IncreaseVersionCacheShop(shop.Id), Times.Once);
            _syncLogRepository.Verify(slr => slr.AddAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.NotNull(syncLog);
            Assert.Equal(1, syncLog.OrdersSynced);
            Assert.Equal(SyncStatus.Success, syncLog.Status);
            _syncLogRepository.Verify(slr => slr.UpdateAsync(syncLog, It.IsAny<CancellationToken>()), Times.Once);
            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Exactly(2));
            _transactionManager.Verify(tm => tm.RollbackAsync(It.IsAny<CancellationToken>()), Times.Never);
            _orderRepository.Verify(or => or.UpdateRangeAsync(It.IsAny<List<Order>>(), It.IsAny<CancellationToken>()), Times.Never());
        }
        [Fact]
        public async Task SyncShopAsync_Lost_Lock_On_Success_Path()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();


            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);
            var lockLost = SetupLostLock(shop, syncLockId);
            var data = CreateService(TimeSpan.FromMilliseconds(20));
            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(async () =>
            {
                await lockLost.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(100);
                return CreateOzonOrdersPage(null, false, []);
            });

            await Assert.ThrowsAsync<ConflictException>(() => data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None));
            Assert.Equal(ShopStatus.Syncing, shop.Status);
            _cacheService.Verify(cs => cs.IncreaseVersionCacheShop(It.IsAny<Guid>()), Times.Never);
            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Once);
            _syncLogRepository.Verify(slr => slr.UpdateAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>()), Times.Never);
            _shopRepository.Verify(sr => sr.ClearTracker(), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
        }
        [Fact]
        public async Task SyncShopAsync_Lost_Lock_After_Commit_Page()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);
            var data = CreateService(TimeSpan.FromMilliseconds(20));

            var ozonOrder = CreateOzonOrderData(null, null, null, null, null, null, null);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(CreateOzonOrdersPage("c1", true, [ozonOrder]));

            var lockLost = SetupLostLock(shop, syncLockId);
            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), "c1", It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(async () =>
            {
                await lockLost.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(100);
                return CreateOzonOrdersPage(null, false, []);
            });

            await Assert.ThrowsAsync<ConflictException>(() => data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None));
            Assert.Equal(ShopStatus.Syncing, shop.Status);
            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), 50, It.IsAny<CancellationToken>()), Times.Exactly(2));
            _orderRepository.Verify(or => or.AddRangeAsync(It.Is<List<Order>>(o => o.Count == 1 && o[0].OzonOrderId == ozonOrder.PostingNumber), It.IsAny<CancellationToken>()), Times.Once);
            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Once);
            _transactionManager.Verify(tm => tm.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
            _cacheService.Verify(cs => cs.IncreaseVersionCacheShop(shop.Id), Times.Once);
            _syncLogRepository.Verify(slr => slr.UpdateAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>()), Times.Never);
            _shopRepository.Verify(sr => sr.ClearTracker(), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
        }
        [Fact]
        public async Task SyncShopAsync_Lost_Lock_And_Client_Error()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);
            var data = CreateService(TimeSpan.FromMilliseconds(20));
            var lockLost = SetupLostLock(shop, syncLockId);
            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(async () =>
            {
                await lockLost.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(100);
                throw new OzonApiException(502, "Ошибка OzonApi");
            });

            var exc = await Assert.ThrowsAsync<ConflictException>(() => data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None));
            Assert.Equal(ShopStatus.Syncing, shop.Status);
            Assert.Contains("Блокировка синхронизации потеряна", exc.Message);
            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), 50, It.IsAny<CancellationToken>()), Times.Once);
            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Once);
            _cacheService.Verify(cs => cs.IncreaseVersionCacheShop(shop.Id), Times.Never);
            _syncLogRepository.Verify(slr => slr.UpdateAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>()), Times.Never);
            _shopRepository.Verify(sr => sr.ClearTracker(), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
        }
        [Fact]
        public async Task SyncShopAsync_Lost_Lock_Cancelled_ThrowsOperationCanceled()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);
            var data = CreateService(TimeSpan.FromMilliseconds(20));
            var lockLost = SetupLostLock(shop, syncLockId);
            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(async () =>
            {
                await lockLost.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(100);
                throw new OperationCanceledException("Операция прервана");
            });

            await Assert.ThrowsAsync<OperationCanceledException>(() => data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None));
            Assert.Equal(ShopStatus.Syncing, shop.Status);
            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), 50, It.IsAny<CancellationToken>()), Times.Once);
            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Once);
            _cacheService.Verify(cs => cs.IncreaseVersionCacheShop(shop.Id), Times.Never);
            _syncLogRepository.Verify(slr => slr.UpdateAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>()), Times.Never);
            _shopRepository.Verify(sr => sr.ClearTracker(), Times.Never);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
        }
        [Fact]
        public async Task SyncShopAsync_Lost_Lock_ConflictException_RethrowsSameInstance()
        {
            var original = new ConflictException("Исходный конфликт");
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);
            var data = CreateService(TimeSpan.FromMilliseconds(20));
            var lockLost = SetupLostLock(shop, syncLockId);
            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(async () =>
            {
                await lockLost.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(100);
                throw original;
            });

            var exc = await Assert.ThrowsAsync<ConflictException>(() => data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None));
            Assert.Same(original, exc);
            _shopRepository.Verify(sr => sr.ClearTracker(), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
            _syncLogRepository.Verify(slr => slr.UpdateAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        [Fact]
        public async Task SyncShopAsync_Success_Extension_Lock()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);
            var calls = 0;

            var ozonOrder = CreateOzonOrderData(null, null, null, null, null, null, null);
            var ozonOrderPage = CreateOzonOrdersPage(null, false, [ozonOrder]);

            var renewed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _syncLock.Setup(sl => sl.ExtendAsync(shop.Id, syncLockId, It.IsAny<TimeSpan>())).Callback(() =>
            {
                if (Interlocked.Increment(ref calls) >= 2) renewed.TrySetResult(true);
            }).ReturnsAsync(true);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(async () =>
            {
                await renewed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return ozonOrderPage;
            });

            SyncLog? syncLog = null;
            _syncLogRepository.Setup(slr => slr.AddAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>())).Callback<SyncLog, CancellationToken>((log, _) => syncLog = log).Returns(Task.CompletedTask);
            var data = CreateService(TimeSpan.FromMilliseconds(20));
            await data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None);

            Assert.Equal(ShopStatus.Ready, shop.Status);
            Assert.NotNull(syncLog);
            Assert.Equal(SyncStatus.Success, syncLog.Status);
            Assert.Equal(1, syncLog.OrdersSynced);
            _syncLock.Verify(sl => sl.ExtendAsync(shop.Id, syncLockId, TimeSpan.FromMinutes(10)), Times.AtLeast(2));
            _cacheService.Verify(cs => cs.IncreaseVersionCacheShop(shop.Id), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
        }
        [Fact]
        public async Task SyncShopAsync_ExpiredApiKey_SetsExpiredFlag()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();

            var shop = CreateShop(ownerId);
            shop.OzonApiKeyExpiresAt = DateTime.UtcNow.AddDays(-10);
            SetupDefaultSuccessPath(shop, syncLockId);

            Assert.False(shop.OzonApiKeyIsExpired);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(CreateOzonOrdersPage(null, false, []));

            var data = CreateService();

            await data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None);

            Assert.True(shop.OzonApiKeyIsExpired);

            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
        [Fact]
        public async Task SyncShopAsync_Cancelled_DoesNotMarkError_AndReleasesLock()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            var operationCanceled = new OperationCanceledException("Операция прервана");

            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(operationCanceled);

            var data = CreateService();

            await Assert.ThrowsAsync<OperationCanceledException>(() => data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None));
            Assert.Equal(ShopStatus.Syncing, shop.Status);
            _shopRepository.Verify(sr => sr.ClearTracker(), Times.Never);
            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Once);
            _syncLogRepository.Verify(slr => slr.UpdateAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>()), Times.Never);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
        }
        [Fact]
        public async Task SyncShopAsync_Success_Two_Page()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            SyncLog? syncLog = null;

            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);

            var ozonOrderFirst = CreateOzonOrderData(null, null, null, null, null, null, null);

            var ozonOrderSecond = CreateOzonOrderData(postingNumber: "12345-0001-2", null, null, null, null, null, null);

            var ozonOrderFirstPage = CreateOzonOrdersPage("c1", true, [ozonOrderFirst]);

            var ozonOrderSecondPage = CreateOzonOrdersPage("", false, [ozonOrderSecond]);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), "c1", It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(ozonOrderSecondPage);
            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(ozonOrderFirstPage);
            _syncLogRepository.Setup(slr => slr.AddAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>())).Callback<SyncLog, CancellationToken>((log, _) => syncLog = log).Returns(Task.CompletedTask);

            var data = CreateService();

            await data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None);

            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, 50, It.IsAny<CancellationToken>()), Times.Once());
            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), "c1", 50, It.IsAny<CancellationToken>()), Times.Once());
            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), 50, It.IsAny<CancellationToken>()), Times.Exactly(2));

            _orderRepository.Verify(or => or.AddRangeAsync(It.Is<List<Order>>(order => order.Count == 1 && order[0].OzonOrderId == ozonOrderFirst.PostingNumber), It.IsAny<CancellationToken>()), Times.Once());
            _orderRepository.Verify(or => or.AddRangeAsync(It.Is<List<Order>>(order => order.Count == 1 && order[0].OzonOrderId == ozonOrderSecond.PostingNumber), It.IsAny<CancellationToken>()), Times.Once());
            _transactionManager.Verify(tm => tm.CommitAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
            _cacheService.Verify(cs => cs.IncreaseVersionCacheShop(shop.Id), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
            Assert.NotNull(syncLog);
            Assert.Equal(2, syncLog.OrdersSynced);
            Assert.Equal(SyncStatus.Success, syncLog.Status);
            _transactionManager.Verify(tm => tm.RollbackAsync(It.IsAny<CancellationToken>()), Times.Never);
        }
        [Fact]
        public async Task SyncShopAsync_Success_UpdateOrders()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            SyncLog? syncLog = null;

            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);

            var ozonOrder = CreateOzonOrderData("12345-0001-1", null, null, null, null, null, null);

            var ozonOrderPage = CreateOzonOrdersPage("", false, [ozonOrder]);


            _orderRepository.Setup(or => or.GetOrdersByShopId(shop.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Order>() { new Order { OzonOrderId = "12345-0001-1" } });
            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(ozonOrderPage);
            _syncLogRepository.Setup(slr => slr.AddAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>())).Callback<SyncLog, CancellationToken>((log, _) => syncLog = log).Returns(Task.CompletedTask);

            var data = CreateService();

            await data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None);

            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), 50, It.IsAny<CancellationToken>()), Times.Once());


            _orderRepository.Verify(or => or.UpdateRangeAsync(It.Is<List<Order>>(order => order.Count == 1 && order.First().OzonOrderId == "12345-0001-1" && order.First().Status == MappingService.GetStatus(ozonOrder.Status) && order.First().Substatus == MappingService.GetSubstatus(ozonOrder.Substatus)), It.IsAny<CancellationToken>()), Times.Once());
            _orderRepository.Verify(or => or.AddRangeAsync(It.IsAny<List<Order>>(), It.IsAny<CancellationToken>()), Times.Never());
            _transactionManager.Verify(tm => tm.CommitAsync(It.IsAny<CancellationToken>()), Times.Exactly(1));
            _cacheService.Verify(cs => cs.IncreaseVersionCacheShop(shop.Id), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);

            _transactionManager.Verify(tm => tm.RollbackAsync(It.IsAny<CancellationToken>()), Times.Never);
        }
        [Fact]
        public async Task SyncShopAsync_Error_AddRange_InvalidOperationException()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            Shop? updatedShop = null;
            SyncLog? syncLog = null;
            var dbException = new InvalidOperationException("Ошибка базы данных");

            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);

            var ozonOrder = CreateOzonOrderData(null, null, null, null, null, null, null);

            var ozonOrderPage = CreateOzonOrdersPage(null, false, [ozonOrder]);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(ozonOrderPage);
            _orderRepository.Setup(or => or.AddRangeAsync(It.IsAny<List<Order>>(), It.IsAny<CancellationToken>())).ThrowsAsync(dbException);

            _shopRepository.Setup(sr => sr.UpdateShopAsync(It.IsAny<Shop>(), It.IsAny<CancellationToken>())).Callback<Shop, CancellationToken>((s, _) => updatedShop = s).Returns(Task.CompletedTask);
            _syncLogRepository.Setup(sr => sr.UpdateAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>())).Callback<SyncLog, CancellationToken>((l, _) => syncLog = l).Returns(Task.CompletedTask);


            var data = CreateService();

            await Assert.ThrowsAsync<InvalidOperationException>(() => data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None));

            _transactionManager.Verify(tm => tm.BeginTransactionAsync(It.IsAny<CancellationToken>()), Times.Once);
            _transactionManager.Verify(tm => tm.RollbackAsync(It.IsAny<CancellationToken>()), Times.Once);
            _transactionManager.Verify(tm => tm.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
            _shopRepository.Verify(sr => sr.ClearTracker(), Times.Once);
            Assert.NotNull(updatedShop);
            Assert.Equal(updatedShop.Id, shop.Id);
            Assert.Equal(ShopStatus.Error, updatedShop.Status);
            Assert.NotNull(syncLog);
            Assert.Equal(SyncStatus.Failed, syncLog.Status);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
            _cacheService.Verify(cs => cs.IncreaseVersionCacheShop(It.IsAny<Guid>()), Times.Never);
        }
        [Fact]
        public async Task SyncShopAsync_PageLimitExceeded_ThrowsAndMarksShopError()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();

            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);

            _syncOptions.Value.MaxPages = 2;
            var page = CreateOzonOrdersPage("c1", true, [CreateOzonOrderData("postingNumber-1", null, null, null, null, null, null)]);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(page);

            var data = CreateService();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None));

            Assert.Contains("лимит страниц", ex.Message);

            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

            _shopRepository.Verify(sr => sr.UpdateShopAsync(It.Is<Shop>(s => s.Status == ShopStatus.Error), It.IsAny<CancellationToken>()), Times.AtLeastOnce);

            _syncLogRepository.Verify(slr => slr.UpdateAsync(It.Is<SyncLog>(l => l.Status == SyncStatus.Failed), It.IsAny<CancellationToken>()), Times.Once);

            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
            _transactionManager.Verify(tm => tm.RollbackAsync(It.IsAny<CancellationToken>()), Times.Never);
        }
        [Fact]
        public async Task SyncShopAsync_Error_UpdateRangeAsync_InvalidOperationException()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            Shop? updatedShop = null;
            SyncLog? syncLog = null;
            var dbException = new InvalidOperationException("Ошибка базы данных");

            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);

            var ozonOrder = CreateOzonOrderData(null, null, null, null, null, null, null);

            var ozonOrderPage = CreateOzonOrdersPage(null, false, [ozonOrder]);

            _orderRepository.Setup(or => or.GetOrdersByShopId(shop.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Order>() { new Order { OzonOrderId = "12345-0001-1" } });
            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(ozonOrderPage);

            _orderRepository.Setup(or => or.UpdateRangeAsync(It.IsAny<List<Order>>(), It.IsAny<CancellationToken>())).ThrowsAsync(dbException);

            _shopRepository.Setup(sr => sr.UpdateShopAsync(It.IsAny<Shop>(), It.IsAny<CancellationToken>())).Callback<Shop, CancellationToken>((s, _) => updatedShop = s).Returns(Task.CompletedTask);
            _syncLogRepository.Setup(sr => sr.UpdateAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>())).Callback<SyncLog, CancellationToken>((l, _) => syncLog = l).Returns(Task.CompletedTask);

            var data = CreateService();

            await Assert.ThrowsAsync<InvalidOperationException>(() => data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None));

            _transactionManager.Verify(tm => tm.BeginTransactionAsync(It.IsAny<CancellationToken>()), Times.Once);
            _transactionManager.Verify(tm => tm.RollbackAsync(It.IsAny<CancellationToken>()), Times.Once);
            _transactionManager.Verify(tm => tm.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
            _shopRepository.Verify(sr => sr.ClearTracker(), Times.Once);
            Assert.NotNull(updatedShop);
            Assert.Equal(updatedShop.Id, shop.Id);
            Assert.Equal(ShopStatus.Error, updatedShop.Status);
            Assert.NotNull(syncLog);
            Assert.Equal(SyncStatus.Failed, syncLog.Status);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
            _cacheService.Verify(cs => cs.IncreaseVersionCacheShop(It.IsAny<Guid>()), Times.Never);
        }
        [Fact]
        public async Task SyncShopAsync_CancelledAfterCommit_InvalidatesCache()
        {

            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            var operationCanceled = new OperationCanceledException("Операция прервана");

            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);

            var ozonOrderFirst = CreateOzonOrderData(null, null, null, null, null, null, null);

            var ozonOrderSecond = CreateOzonOrderData(postingNumber: "12345-0001-2", null, null, null, null, null, null);

            var ozonOrderFirstPage = CreateOzonOrdersPage("c1", true, [ozonOrderFirst]);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), "c1", It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(operationCanceled);
            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(ozonOrderFirstPage);

            var data = CreateService();

            await Assert.ThrowsAsync<OperationCanceledException>(() => data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None));
            Assert.Equal(ShopStatus.Syncing, shop.Status);

            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, 50, It.IsAny<CancellationToken>()), Times.Once());
            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), "c1", 50, It.IsAny<CancellationToken>()), Times.Once());
            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), 50, It.IsAny<CancellationToken>()), Times.Exactly(2));

            _orderRepository.Verify(or => or.AddRangeAsync(It.Is<List<Order>>(order => order.Count == 1 && order[0].OzonOrderId == ozonOrderFirst.PostingNumber), It.IsAny<CancellationToken>()), Times.Once());
            _orderRepository.Verify(or => or.AddRangeAsync(It.Is<List<Order>>(order => order.Count == 1 && order[0].OzonOrderId == ozonOrderSecond.PostingNumber), It.IsAny<CancellationToken>()), Times.Never());
            _transactionManager.Verify(tm => tm.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
            _cacheService.Verify(cs => cs.IncreaseVersionCacheShop(shop.Id), Times.Once);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
            _syncLogRepository.Verify(sr => sr.UpdateAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>()), Times.Never);
            _shopRepository.Verify(sr => sr.UpdateShopAsync(shop, It.IsAny<CancellationToken>()), Times.Once);
            _transactionManager.Verify(tm => tm.RollbackAsync(It.IsAny<CancellationToken>()), Times.Never);
        }
        [Fact]
        public async Task SyncShopAsync_SecondPageClientError_CommitsFirstPageAndInvalidatesCache()
        {
            var ownerId = Guid.NewGuid();
            var syncLockId = Guid.NewGuid();
            Shop? updatedShop = null;
            SyncLog? syncLog = null;
            var dbException = new InvalidOperationException("Ошибка базы данных");

            var shop = CreateShop(ownerId);
            SetupDefaultSuccessPath(shop, syncLockId);

            var ozonOrderFirst = CreateOzonOrderData(null, null, null, null, null, null, null);

            var ozonOrderSecond = CreateOzonOrderData(postingNumber: "12345-0001-2", null, null, null, null, null, null);

            var ozonOrderFirstPage = CreateOzonOrdersPage("c1", true, [ozonOrderFirst]);

            var ozonOrderSecondPage = CreateOzonOrdersPage("", false, [ozonOrderSecond]);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(ozonOrderFirstPage);

            _client.Setup(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), "c1", It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(dbException);

            _shopRepository.Setup(sr => sr.UpdateShopAsync(It.IsAny<Shop>(), It.IsAny<CancellationToken>())).Callback<Shop, CancellationToken>((s, _) => updatedShop = s).Returns(Task.CompletedTask);
            _syncLogRepository.Setup(sr => sr.UpdateAsync(It.IsAny<SyncLog>(), It.IsAny<CancellationToken>())).Callback<SyncLog, CancellationToken>((l, _) => syncLog = l).Returns(Task.CompletedTask);

            var data = CreateService();

            await Assert.ThrowsAsync<InvalidOperationException>(() => data.SyncShopAsync(shop.Id, ownerId, null, null, CancellationToken.None));

            _client.Verify(c => c.GetOrdersAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), 50, It.IsAny<CancellationToken>()), Times.Exactly(2));
            _transactionManager.Verify(tm => tm.BeginTransactionAsync(It.IsAny<CancellationToken>()), Times.Once);
            _transactionManager.Verify(tm => tm.RollbackAsync(It.IsAny<CancellationToken>()), Times.Never);
            _transactionManager.Verify(tm => tm.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
            _shopRepository.Verify(sr => sr.ClearTracker(), Times.Once);
            Assert.NotNull(updatedShop);
            Assert.Equal(updatedShop.Id, shop.Id);
            Assert.Equal(ShopStatus.Error, updatedShop.Status);
            Assert.NotNull(syncLog);
            Assert.Equal(SyncStatus.Failed, syncLog.Status);
            _syncLock.Verify(sl => sl.ReleaseAsync(shop.Id, syncLockId), Times.Once);
            _cacheService.Verify(cs => cs.IncreaseVersionCacheShop(It.IsAny<Guid>()), Times.Once);
        }
        [Fact]
        public async Task GetLogsAsync_Shop_Not_Found()
        {
            var userId = Guid.NewGuid();
            var shop = CreateShop(userId);

            _shopRepository.Setup(sr => sr.GetByIdAsync(shop.Id, It.IsAny<CancellationToken>())).ReturnsAsync((Shop?)null);

            var data = CreateService();

            await Assert.ThrowsAsync<NotFoundException>(() => data.GetLogsAsync(shop.Id, 10, userId, CancellationToken.None));

            _syncLogRepository.Verify(slr => slr.GetLogsByShopIdAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        [Fact]
        public async Task GetLogsAsync_WhereUserIsNotOwner_Forbidden()
        {
            var ownerId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var shop = CreateShop(ownerId);

            _shopRepository.Setup(sr => sr.GetByIdAsync(shop.Id, It.IsAny<CancellationToken>())).ReturnsAsync(shop);

            var data = CreateService();

            await Assert.ThrowsAsync<ForbiddenException>(() => data.GetLogsAsync(shop.Id, 10, userId, CancellationToken.None));

            _syncLogRepository.Verify(slr => slr.GetLogsByShopIdAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        [Fact]
        public async Task GetLogsAsync_Success()
        {
            var userId = Guid.NewGuid();
            var now = DateTime.UtcNow;
            var shop = CreateShop(userId);
            var logs = new List<SyncLog>()
            {
                new SyncLog(shop.Id, now)
            };
            var logsDto = new List<SyncLogDto>()
            {
                new SyncLogDto(logs[0].Id, shop.Id, now, null, SyncStatus.InProcces, 0, null)
            };

            _shopRepository.Setup(sr => sr.GetByIdAsync(shop.Id, It.IsAny<CancellationToken>())).ReturnsAsync(shop);
            _syncLogRepository.Setup(slr => slr.GetLogsByShopIdAsync(shop.Id, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(logs);

            var data = CreateService();

            var result = await data.GetLogsAsync(shop.Id, 10, userId, CancellationToken.None);

            Assert.Equal(logsDto, result);
            _shopRepository.Verify(sr => sr.GetByIdAsync(shop.Id, It.IsAny<CancellationToken>()), Times.Once);
            _syncLogRepository.Verify(slr => slr.GetLogsByShopIdAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        }

    }
}
