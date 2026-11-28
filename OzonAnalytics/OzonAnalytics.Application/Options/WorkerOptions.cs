namespace OzonAnalytics.Application.Options
{
    public class WorkerOptions
    {
        public const string Name = "Worker";
        public int SyncIntervalMinutes { get; set; } = 180;
    }
}
