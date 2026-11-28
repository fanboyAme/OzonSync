using Microsoft.Extensions.Options;
using OzonAnalytics.Application.Exceptions;
using OzonAnalytics.Application.Interfaces.Orders;
using OzonAnalytics.Application.Interfaces.Repositories;
using OzonAnalytics.Application.Options;

namespace OzonAnalytics.Worker
{
    public class Worker(ILogger<Worker> logger, IServiceScopeFactory serviceScopeFactory, IOptions<WorkerOptions> options) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = serviceScopeFactory.CreateScope();
                    var orchestrationService = scope.ServiceProvider.GetRequiredService<ISyncOrchestrationService>();
                    var shops = await scope.ServiceProvider.GetRequiredService<IShopRepository>().GetShopsForBackgroundSync(stoppingToken);
                    var processed = 0;
                    var skipped = 0;
                    var failed = 0;
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        logger.LogInformation("Worker running at: {time}", DateTimeOffset.Now);
                    }
                    foreach (var shop in shops)
                    {
                        try
                        {
                            await orchestrationService.SyncShopAsync(shop.ShopId, shop.UserId, null, null, stoppingToken);
                            processed++;
                            logger.LogInformation("Магазин {shopid} пользователя {userid} успешно синхронизирован", shop.ShopId, shop.UserId);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (ConflictException)
                        {
                            skipped++;
                            logger.LogInformation("Магазин {shopid} пользователя {userid} пропущен", shop.ShopId, shop.UserId);
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            logger.LogError(ex, "Магазин {shopid} пользователя {userid} вызвал ошибку при синхронизации", shop.ShopId, shop.UserId);
                        }
                    }
                    logger.LogInformation("Синхронизировано: {processed}, пропущено: {skipped}, упало: {failed}", processed, skipped, failed);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Ошибка при выполнении прохода синхронизации");
                }
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(options.Value.SyncIntervalMinutes), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    logger.LogInformation("Worker stopping");
                    break;
                }
            }
            logger.LogInformation("Воркер закончил работу");
        }
    }
}
