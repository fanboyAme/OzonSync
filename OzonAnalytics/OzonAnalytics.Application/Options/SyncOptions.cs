using System.ComponentModel.DataAnnotations;

namespace OzonAnalytics.Application.Options
{
    public class SyncOptions
    {
        public const string Name = "Sync";
        [Range(1, 10000)]
        public int MaxPages { get; set; } = 200;
    }
}
