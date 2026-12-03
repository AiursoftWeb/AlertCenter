using System.ComponentModel.DataAnnotations;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.AlertCenter.Models;

public class ApplicationsViewModel : UiStackLayoutViewModel
{
    public ApplicationsViewModel() { PageTitle = "Alert Center"; }
    public List<SourceApplication> Applications { get; set; } = [];
    public Dictionary<Guid, ApplicationIncidentCounts> IncidentCounts { get; set; } = [];
    public string? ApplicationSearchKeyword { get; set; }
    public CreateApplicationRequest ApplicationInput { get; set; } = new();
    public List<OnCallGroup> OnCallGroups { get; set; } = [];
    public bool CanCreateApplications { get; set; }
    public HashSet<Guid> CreatableApplicationIds { get; set; } = [];
    public HashSet<Guid> ViewableApplicationIds { get; set; } = [];
    public HashSet<Guid> KeyManageableApplicationIds { get; set; } = [];
    public HashSet<Guid> OwnedApplicationIds { get; set; } = [];
    public HashSet<Guid> ManageableApplicationIds { get; set; } = [];
}

public sealed record ApplicationIncidentCounts(int Active, int Mitigated);

public class CreateApplicationRequest : IValidatableObject
{
    [Required, StringLength(100)] public string Name { get; set; } = string.Empty;
    public Guid? OnCallGroupId { get; set; }
    [MaxLength(2048)]
    public string? DefaultReferenceUrl { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrWhiteSpace(DefaultReferenceUrl) &&
            (!Uri.TryCreate(DefaultReferenceUrl.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            yield return new ValidationResult("The default reference URL must be a valid HTTP or HTTPS URL.", [nameof(DefaultReferenceUrl)]);
    }
}
