using System.ComponentModel.DataAnnotations;
using Aiursoft.UiStack.Layout;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Aiursoft.AlertCenter.Models;

public class ApplicationReferenceViewModel : UiStackLayoutViewModel, IValidatableObject
{
    public ApplicationReferenceViewModel() { PageTitle = "Default reference"; }
    public Guid Id { get; set; }
    [BindNever] public string ApplicationName { get; set; } = string.Empty;
    [MaxLength(2048)]
    public string? DefaultReferenceUrl { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrWhiteSpace(DefaultReferenceUrl) &&
            (!Uri.TryCreate(DefaultReferenceUrl.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            yield return new ValidationResult("The default reference URL must be a valid HTTP or HTTPS URL.", [nameof(DefaultReferenceUrl)]);
    }
}
