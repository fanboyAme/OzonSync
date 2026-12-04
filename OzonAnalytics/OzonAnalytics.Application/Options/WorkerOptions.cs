using System.ComponentModel.DataAnnotations;

namespace OzonAnalytics.Application.Options
{
    public class WorkerOptions
    {
        public const string Name = "Worker";

        [Range(1, 1440)]
        public int SyncIntervalMinutes { get; set; } = 180;
    }
}
