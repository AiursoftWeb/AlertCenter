using System.ComponentModel.DataAnnotations;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.AlertCenter.Models;

public sealed class PersonalApiKeysViewModel : UiStackLayoutViewModel
{
    public PersonalApiKeysViewModel() => PageTitle = "Personal API Keys";
    public IReadOnlyList<PersonalApiKey> Keys { get; init; } = [];
}

public sealed class PersonalApiKeyCreateViewModel : UiStackLayoutViewModel
{
    public const int MaxExpirationDays = 36500;

    public PersonalApiKeyCreateViewModel() => PageTitle = "Create Personal API Key";

    [Required(ErrorMessage = "The {0} field is required.")]
    [StringLength(100, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "Friendly Name")]
    public string Name { get; set; } = string.Empty;

    [Range(1, MaxExpirationDays, ErrorMessage = "Expiration must be between 1 day and 100 years.")]
    [Display(Name = "Expiration")]
    public int ExpirationDays { get; set; } = 365;

    [Display(Name = "Incident Handling")]
    public bool CanHandleIncidents { get; set; }
}

public sealed class PersonalApiKeyEditViewModel : UiStackLayoutViewModel
{
    public PersonalApiKeyEditViewModel() => PageTitle = "Edit Personal API Key";

    public Guid Id { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? LastUsedAtUtc { get; set; }
    public long TotalCalls { get; set; }

    [Required(ErrorMessage = "The {0} field is required.")]
    [StringLength(100, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "Friendly Name")]
    public string Name { get; set; } = string.Empty;

    [Display(Name = "Incident Handling")]
    public bool CanHandleIncidents { get; set; }

    [Required(ErrorMessage = "The {0} field is required.")]
    [Display(Name = "Expiration Time")]
    public DateTime? ExpiresAtUtc { get; set; }
}

public sealed class PersonalApiKeyDeleteViewModel : UiStackLayoutViewModel
{
    public PersonalApiKeyDeleteViewModel() => PageTitle = "Revoke Personal API Key";
    public required PersonalApiKey Key { get; init; }
}

public sealed class PersonalApiKeyUsageViewModel : UiStackLayoutViewModel
{
    public PersonalApiKeyUsageViewModel() => PageTitle = "Personal API Key Usage";
    public required PersonalApiKey Key { get; init; }
    public string? RawKey { get; init; }
    public required string BaseUrl { get; init; }
}
