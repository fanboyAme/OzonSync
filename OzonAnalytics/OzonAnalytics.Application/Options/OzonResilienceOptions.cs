using Microsoft.Extensions.Options;
using System.ComponentModel.DataAnnotations;

namespace OzonAnalytics.Application.Options
{
    public class OzonResilienceOptions
    {
        public const string Name = "Ozon:Resilience";

        [Required]
        [ValidateObjectMembers]
        public RetryOptions Retry { get; set; } = new();

        [Range(1, 300)]
        public int AttemptTimeoutSec { get; set; } = 20;

        [Range(1, 600)]
        public int TotalRequestTimeoutSec { get; set; } = 100;
    }

    public class RetryOptions
    {
        [Range(1, 10)]
        public int MaxRetryAttempts { get; set; } = 3;

        [Range(1, 60)]
        public int DelaySec { get; set; } = 2;

        [Range(1, 300)]
        public int MaxDelaySec { get; set; } = 30;

        public bool UseJitter { get; set; } = true;

        public bool ShouldRetryAfterHeader { get; set; } = true;
    }
}