using System.ComponentModel.DataAnnotations;

namespace OzonAnalytics.Application.ProjectDtos.SyncDTO
{
    public record class SyncDto(Guid shopId, DateTime? since, [property: Range(1, 1000)] int? limit);
}
