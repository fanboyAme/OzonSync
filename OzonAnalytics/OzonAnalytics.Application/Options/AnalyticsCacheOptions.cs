using System.ComponentModel.DataAnnotations;

namespace OzonAnalytics.Application.Options
{
    public class AnalyticsCacheOptions
    {
        public const string Name = "Cache";
        [Range(1, 60)]
        public int AnalyticsTtlMinutes { get; set; } = 5;
    }
}