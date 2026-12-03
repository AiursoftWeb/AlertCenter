using Newtonsoft.Json;
using Aiursoft.AiurProtocol.Models;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AlertCenter.SDK.Models;

public sealed class QueryIncidentsResponse : AiurResponse
{
    public List<IncidentDetails> Items { get; set; } = [];
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalCount { get; set; }
}

public sealed class IncidentDetails
{
    public Guid IncidentId { get; set; }
    public Guid Version { get; set; }
    public Guid ReportId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Content { get; set; }
    public string Level { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? InvestigateUrl { get; set; }
    public string? ReferenceUrl { get; set; }
    public DateTimeOffset? AcknowledgedAtUtc { get; set; }
    public DateTimeOffset? MitigatedAtUtc { get; set; }
    public DateTimeOffset? ResolvedAtUtc { get; set; }
    public bool IsAcknowledged => AcknowledgedAtUtc.HasValue;
    public string? OwnerId { get; set; }
    public string? OwnerDisplayName { get; set; }
    public DateTimeOffset OccurredAtUtc { get; set; }
    public DateTimeOffset ReceivedAtUtc { get; set; }
    public JObject? Context { get; set; }
    [JsonConverter(typeof(IncidentMetadataConverter))]
    public JObject Metadata { get; set; } = new();
}
