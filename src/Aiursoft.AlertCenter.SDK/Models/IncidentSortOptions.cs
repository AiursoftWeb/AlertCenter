namespace Aiursoft.AlertCenter.SDK.Models;

public static class IncidentSortOptions
{
    public const string OccurredDesc = "occurred-desc";
    public const string ReceivedDesc = "received-desc";
    public const string SeverityDesc = "severity-desc";
    public const string AckedDesc = "acked-desc";
    public const string ResolvedDesc = "resolved-desc";
    public const string ActiveFirst = "active-first";

    public const string ValidationPattern =
        "^(occurred-desc|received-desc|severity-desc|acked-desc|resolved-desc|active-first)$";

    public static string Normalize(string? sort) =>
        string.IsNullOrWhiteSpace(sort) ? OccurredDesc : sort.Trim();
}
