namespace OzonAnalytics.Application.Interfaces.Sync
{
    public interface IStaleSyncReaper
    {
        public Task<int> ReapAsync(CancellationToken ct);
    }
}
