namespace OzonAnalytics.Application.Interfaces.Sync
{
    public interface ISyncLock
    {
        public Task<Guid?> TryAcquireAsync(Guid shopId, TimeSpan ttl);
        public Task<bool> ReleaseAsync(Guid shopId, Guid token);
        public Task<bool> IsKeyTakenAsync(Guid shopId);
        public Task<bool> ExtendAsync(Guid shopId, Guid token, TimeSpan ttl);
    }
}
