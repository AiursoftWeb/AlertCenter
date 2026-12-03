using Newtonsoft.Json;
using System.ComponentModel.DataAnnotations;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AlertCenter.SDK.Models;

public sealed class CreateIncidentRequest : IValidatableObject
{
    public Guid ReportId { get; set; }
    [Required, StringLength(200)] public string Title { get; set; } = string.Empty;
    [StringLength(4000)] public string? Content { get; set; }
    [Required, RegularExpression("^sev[0-4]$")] public string Level { get; set; } = "sev3";
    public DateTimeOffset OccurredAtUtc { get; set; }
    public JObject? Context { get; set; }
    [JsonConverter(typeof(IncidentMetadataConverter))]
    public JObject? Metadata { get; set; }
    [MaxLength(2048), Url] public string? InvestigateUrl { get; set; }
    [MaxLength(2048)] public string? ReferenceUrl { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Metadata != null && IncidentMetadata.Validate(Metadata) is { } error)
            yield return new ValidationResult(error, [nameof(Metadata)]);
        if (ReportId == Guid.Empty)
            yield return new ValidationResult("A non-empty report ID is required.", [nameof(ReportId)]);
        if (OccurredAtUtc == default)
            yield return new ValidationResult("The occurrence time is required.", [nameof(OccurredAtUtc)]);
        if (!string.IsNullOrWhiteSpace(InvestigateUrl) &&
            (!Uri.TryCreate(InvestigateUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            yield return new ValidationResult("The investigate URL must be a valid HTTP or HTTPS URL.", [nameof(InvestigateUrl)]);
        if (!string.IsNullOrWhiteSpace(ReferenceUrl) &&
            (!Uri.TryCreate(ReferenceUrl.Trim(), UriKind.Absolute, out var referenceUri) || (referenceUri.Scheme != Uri.UriSchemeHttp && referenceUri.Scheme != Uri.UriSchemeHttps)))
            yield return new ValidationResult("The reference URL must be a valid HTTP or HTTPS URL.", [nameof(ReferenceUrl)]);
    }
}
