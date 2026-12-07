using System.Text.Json;

namespace Aiursoft.AlertCenter.Services;

public sealed record OnCallHandoverSeverityCount(string Level, int Count);

public sealed record OnCallHandoverApplicationSummary(
    Guid ApplicationId,
    string ApplicationName,
    int TotalCount,
    int UnacknowledgedCount,
    IReadOnlyList<OnCallHandoverSeverityCount> Severities);

public sealed record OnCallHandoverData(
    string TimeZoneId,
    int TotalCount,
    int UnacknowledgedCount,
    IReadOnlyList<OnCallHandoverSeverityCount> Severities,
    IReadOnlyList<OnCallHandoverApplicationSummary> Applications,
    int HiddenApplicationCount)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static OnCallHandoverData? TryDeserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var wire = JsonSerializer.Deserialize<WireHandoverData>(json, JsonOptions);
            if (wire?.Severities is null || wire.Applications is null) return null;
            var severities = new List<OnCallHandoverSeverityCount>(wire.Severities.Length);
            foreach (var item in wire.Severities)
            {
                if (string.IsNullOrWhiteSpace(item.Level) || item.Count < 0) return null;
                severities.Add(new OnCallHandoverSeverityCount(item.Level, item.Count));
            }
            var applications = new List<OnCallHandoverApplicationSummary>(wire.Applications.Length);
            foreach (var app in wire.Applications)
            {
                if (app.ApplicationId == Guid.Empty || app.ApplicationName is null || app.Severities is null ||
                    app.TotalCount < 0 || app.UnacknowledgedCount < 0)
                    return null;
                var appSeverities = new List<OnCallHandoverSeverityCount>(app.Severities.Length);
                foreach (var level in app.Severities)
                {
                    if (string.IsNullOrWhiteSpace(level.Level) || level.Count < 0) return null;
                    appSeverities.Add(new OnCallHandoverSeverityCount(level.Level, level.Count));
                }
                applications.Add(new OnCallHandoverApplicationSummary(
                    app.ApplicationId, app.ApplicationName, app.TotalCount, app.UnacknowledgedCount, appSeverities));
            }
            return new OnCallHandoverData(
                string.IsNullOrWhiteSpace(wire.TimeZoneId) ? TimeZoneInfo.Utc.Id : wire.TimeZoneId,
                Math.Max(0, wire.TotalCount),
                Math.Max(0, wire.UnacknowledgedCount),
                severities,
                applications,
                Math.Max(0, wire.HiddenApplicationCount));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class WireHandoverData
    {
        public string? TimeZoneId { get; init; }
        public int TotalCount { get; init; }
        public int UnacknowledgedCount { get; init; }
        public WireSeverityCount[]? Severities { get; init; }
        public WireApplicationSummary[]? Applications { get; init; }
        public int HiddenApplicationCount { get; init; }
    }

    private sealed class WireSeverityCount
    {
        public string? Level { get; init; }
        public int Count { get; init; }
    }

    private sealed class WireApplicationSummary
    {
        public Guid ApplicationId { get; init; }
        public string? ApplicationName { get; init; }
        public int TotalCount { get; init; }
        public int UnacknowledgedCount { get; init; }
        public WireSeverityCount[]? Severities { get; init; }
    }
}
