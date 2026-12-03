using System.ComponentModel.DataAnnotations;
using Aiursoft.UiStack.Layout;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace Aiursoft.AlertCenter.Models;

public class CreateIncidentViewModel : UiStackLayoutViewModel, IValidatableObject
{
    public CreateIncidentViewModel() => PageTitle = "New alert";
    [BindNever] public List<SelectListItem> Applications { get; set; } = [];
    public Guid ApplicationId { get; set; }
    [Required, StringLength(200)] public string Title { get; set; } = string.Empty;
    [StringLength(4000)] public string? Content { get; set; }
    [Required, RegularExpression("^sev[0-4]$")] public string Level { get; set; } = "sev4";
    [MaxLength(2048), Url] public string? InvestigateUrl { get; set; }
    [MaxLength(2048)] public string? ReferenceUrl { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrWhiteSpace(InvestigateUrl) &&
            (!Uri.TryCreate(InvestigateUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            yield return new ValidationResult("The investigate URL must be a valid HTTP or HTTPS URL.", [nameof(InvestigateUrl)]);
        if (!string.IsNullOrWhiteSpace(ReferenceUrl) &&
            (!Uri.TryCreate(ReferenceUrl.Trim(), UriKind.Absolute, out var referenceUri) || (referenceUri.Scheme != Uri.UriSchemeHttp && referenceUri.Scheme != Uri.UriSchemeHttps)))
            yield return new ValidationResult("The reference URL must be a valid HTTP or HTTPS URL.", [nameof(ReferenceUrl)]);
    }
}
