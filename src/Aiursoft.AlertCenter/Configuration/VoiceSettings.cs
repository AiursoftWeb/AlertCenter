using Aiursoft.AlertCenter.Entities;
using Microsoft.Extensions.Localization;

namespace Aiursoft.AlertCenter.Configuration;

public sealed class VoiceTemplateSettings
{
    public string NewIncident { get; set; } = string.Empty;
    public string Escalated { get; set; } = string.Empty;
    public string Reopened { get; set; } = string.Empty;

    public bool AreAllConfigured() =>
        !string.IsNullOrWhiteSpace(NewIncident) &&
        !string.IsNullOrWhiteSpace(Escalated) &&
        !string.IsNullOrWhiteSpace(Reopened);
}

public sealed class CustomDialerClipSettings
{
    public const string DefaultNewIncident = "new_incident";
    public const string DefaultEscalated = "escalated";
    public const string DefaultReopened = "reopened";

    public string NewIncident { get; set; } = DefaultNewIncident;
    public string Escalated { get; set; } = DefaultEscalated;
    public string Reopened { get; set; } = DefaultReopened;
}

public sealed class CustomDialerSettings
{
    public string Token { get; set; } = string.Empty;
    public int DispatchTimeoutSeconds { get; set; } = 90;
    public int PlayTimes { get; set; } = 3;
    public int RingTimeoutSeconds { get; set; } = 45;
    public CustomDialerClipSettings? Clips { get; set; } = new();
}

public sealed class VoiceSettings
{
    public const string TencentCloudProvider = "TencentCloud";
    public const string CustomDialerProvider = "CustomDialer";

    public string Provider { get; set; } = TencentCloudProvider;
    public string SecretId { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;
    public string VoiceSdkAppid { get; set; } = string.Empty;
    public VoiceTemplateSettings? Templates { get; set; } = new();
    public int PlayTimes { get; set; } = 2;
    public string Region { get; set; } = "ap-guangzhou";
    public string Endpoint { get; set; } = "vms.tencentcloudapi.com";
    public CustomDialerSettings? CustomDialer { get; set; } = new();

    public bool UseCustomDialer =>
        string.Equals(Provider.Trim(), CustomDialerProvider, StringComparison.OrdinalIgnoreCase);

    public string ResolveTemplateId(string? incidentEventType)
    {
        if (UseCustomDialer)
        {
            var clips = CustomDialer?.Clips;
            return (incidentEventType switch
            {
                null => FallbackClip(clips?.NewIncident, CustomDialerClipSettings.DefaultNewIncident),
                IncidentTimelineEntry.LevelChanged => FallbackClip(clips?.Escalated, CustomDialerClipSettings.DefaultEscalated),
                IncidentTimelineEntry.Reopened => FallbackClip(clips?.Reopened, CustomDialerClipSettings.DefaultReopened),
                _ => null
            })?.Trim() ?? string.Empty;
        }

        return (incidentEventType switch
        {
            null => Templates?.NewIncident,
            IncidentTimelineEntry.LevelChanged => Templates?.Escalated,
            IncidentTimelineEntry.Reopened => Templates?.Reopened,
            _ => null
        })?.Trim() ?? string.Empty;
    }

    private static string FallbackClip(string? configured, string defaultKey) =>
        string.IsNullOrWhiteSpace(configured) ? defaultKey : configured;

    public bool TryValidate(out string? error, IStringLocalizer? localizer = null)
    {
        error = null;
        var normalizedProvider = Provider.Trim();
        if (!string.IsNullOrEmpty(normalizedProvider) &&
            !string.Equals(normalizedProvider, TencentCloudProvider, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(normalizedProvider, CustomDialerProvider, StringComparison.OrdinalIgnoreCase))
        {
            error = localizer is null
                ? $"Unsupported Voice:Provider '{Provider}'. Supported values are '{TencentCloudProvider}' and '{CustomDialerProvider}'."
                : localizer["Unsupported Voice:Provider '{0}'. Supported values are '{1}' and '{2}'.", Provider, TencentCloudProvider, CustomDialerProvider].Value;
            return false;
        }

        if (UseCustomDialer)
        {
            var dialer = CustomDialer ?? new CustomDialerSettings();
            if (string.IsNullOrWhiteSpace(dialer.Token) ||
                dialer.DispatchTimeoutSeconds is < 5 or > 600 ||
                dialer.PlayTimes is < 1 or > 5 ||
                dialer.RingTimeoutSeconds is < 10 or > 120)
            {
                error = localizer is null
                    ? "Please configure Voice:CustomDialer:Token, Voice:CustomDialer:DispatchTimeoutSeconds (5-600), Voice:CustomDialer:PlayTimes (1-5), and Voice:CustomDialer:RingTimeoutSeconds (10-120)."
                    : localizer["Please configure Voice:CustomDialer:Token, Voice:CustomDialer:DispatchTimeoutSeconds (5-600), Voice:CustomDialer:PlayTimes (1-5), and Voice:CustomDialer:RingTimeoutSeconds (10-120)."].Value;
                return false;
            }

            return true;
        }

        if (string.IsNullOrWhiteSpace(SecretId) ||
            string.IsNullOrWhiteSpace(SecretKey) ||
            string.IsNullOrWhiteSpace(VoiceSdkAppid) ||
            string.IsNullOrWhiteSpace(Region) ||
            PlayTimes is < 1 or > 3 ||
            Templates is null ||
            !Templates.AreAllConfigured())
        {
            error = localizer is null
                ? "Please configure Voice:SecretId, Voice:SecretKey, Voice:VoiceSdkAppid, Voice:Region, Voice:PlayTimes (1-3), and all three template IDs under Voice:Templates (NewIncident, Escalated, Reopened)."
                : localizer["Please configure Voice:SecretId, Voice:SecretKey, Voice:VoiceSdkAppid, Voice:Region, Voice:PlayTimes (1-3), and all three template IDs under Voice:Templates (NewIncident, Escalated, Reopened)."].Value;
            return false;
        }

        return true;
    }
}
