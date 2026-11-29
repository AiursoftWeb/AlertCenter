using System.ComponentModel.DataAnnotations;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.AlertCenter.Models;

public class ApplicationApiKeysViewModel : UiStackLayoutViewModel
{
    public ApplicationApiKeysViewModel() => PageTitle = "API Key Management";
    public SourceApplication Application { get; set; } = null!;
    public List<ApplicationApiKey> Keys { get; set; } = [];
    public string? NewKey { get; set; }
    public Guid? NewKeyId { get; set; }
}

public class ApplicationApiKeyEditViewModel : UiStackLayoutViewModel
{
    public const int MaxExpirationDays = 36500;

    public ApplicationApiKeyEditViewModel() => PageTitle = "API Key";
    public Guid ApplicationId { get; set; }
    public Guid? Id { get; set; }
    public string ApplicationName { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? LastUsedAtUtc { get; set; }
    public long TotalCalls { get; set; }

    [Required(ErrorMessage = "The {0} field is required.")]
    [StringLength(100, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "Friendly Name")]
    public string Name { get; set; } = string.Empty;

    public bool IsEnabled { get; set; } = true;

    [Range(1, MaxExpirationDays, ErrorMessage = "Expiration must be between 1 day and 100 years.")]
    [Display(Name = "Expiration")]
    public int ExpirationDays { get; set; } = 365;

    [Display(Name = "Expiration Time")]
    public DateTime? ExpiresAtUtc { get; set; }

    public bool CanQueryIncidents { get; set; }
    public bool CanCreateIncidents { get; set; }
    public bool CanMitigateIncidents { get; set; }
    public bool CanReopenIncidents { get; set; }
    public bool CanPatchIncidentMetadata { get; set; }
    public bool CanCommentIncidents { get; set; }
    public bool CanResolveIncidents { get; set; }
    public bool CanChangeIncidentSeverity { get; set; }
}

public class ApplicationApiKeyUsageViewModel : UiStackLayoutViewModel
{
    public ApplicationApiKeyUsageViewModel() => PageTitle = "API Key Usage";
    public required SourceApplication Application { get; init; }
    public required ApplicationApiKey Key { get; init; }
    public required string BaseUrl { get; init; }
}
