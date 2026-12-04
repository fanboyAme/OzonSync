using System.ComponentModel.DataAnnotations;

namespace OzonAnalytics.Application.Options
{
    public class SyncLockOptions
    {
        public const string Name = "Sync";
        [Range(1, 60)]
        public int LockTtlMinutes { get; set; } = 10;
    }
}
