using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.SDK.Models;

namespace Aiursoft.AlertCenter.Services;

public static class IncidentSorting
{
    public static IOrderedQueryable<Incident> ApplySort(this IQueryable<Incident> query, string? sort) =>
        IncidentSortOptions.Normalize(sort) switch
        {
            IncidentSortOptions.ReceivedDesc => query
                .OrderByDescending(incident => incident.ReceivedAtUtc)
                .ThenByDescending(incident => incident.Id),
            IncidentSortOptions.SeverityDesc => query
                .OrderBy(incident => incident.Level)
                .ThenByDescending(incident => incident.OccurredAtUtc)
                .ThenByDescending(incident => incident.ReceivedAtUtc)
                .ThenByDescending(incident => incident.Id),
            IncidentSortOptions.AckedDesc => query
                .OrderBy(incident => incident.AcknowledgedAtUtc == null)
                .ThenByDescending(incident => incident.AcknowledgedAtUtc)
                .ThenByDescending(incident => incident.OccurredAtUtc)
                .ThenByDescending(incident => incident.ReceivedAtUtc)
                .ThenByDescending(incident => incident.Id),
            IncidentSortOptions.ResolvedDesc => query
                .OrderBy(incident => incident.ResolvedAtUtc == null)
                .ThenByDescending(incident => incident.ResolvedAtUtc)
                .ThenByDescending(incident => incident.OccurredAtUtc)
                .ThenByDescending(incident => incident.ReceivedAtUtc)
                .ThenByDescending(incident => incident.Id),
            IncidentSortOptions.ActiveFirst => query
                .OrderBy(incident => incident.Status == Incident.Resolved)
                .ThenByDescending(incident => incident.OccurredAtUtc)
                .ThenByDescending(incident => incident.ReceivedAtUtc)
                .ThenByDescending(incident => incident.Id),
            _ => query
                .OrderByDescending(incident => incident.OccurredAtUtc)
                .ThenByDescending(incident => incident.ReceivedAtUtc)
                .ThenByDescending(incident => incident.Id)
        };
}
