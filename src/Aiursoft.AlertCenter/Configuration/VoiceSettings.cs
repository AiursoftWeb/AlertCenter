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

public sealed class AndroidDialerSettings
{
    public string DeviceToken { get; set; } = string.Empty;
    public int DispatchTimeoutSeconds { get; set; } = 90;
    public int PlayTimes { get; set; } = 3;
    public int RingTimeoutSeconds { get; set; } = 45;
}

public sealed class VoiceSettings
{
    public const string TencentCloudProvider = "TencentCloud";
    public const string AndroidDialerProvider = "AndroidDialer";

    public string Provider { get; set; } = TencentCloudProvider;
    public string SecretId { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;
    public string VoiceSdkAppid { get; set; } = string.Empty;
    public VoiceTemplateSettings? Templates { get; set; } = new();
    public int PlayTimes { get; set; } = 2;
    public string Region { get; set; } = "ap-guangzhou";
    public string Endpoint { get; set; } = "vms.tencentcloudapi.com";
    public AndroidDialerSettings? AndroidDialer { get; set; } = new();

    public bool UseAndroidDialer =>
        string.Equals(Provider?.Trim(), AndroidDialerProvider, StringComparison.OrdinalIgnoreCase);

    // AndroidDialer 模式下模板 ID 即拨号端内置音频键（new_incident / escalated / reopened）。
    public string ResolveTemplateId(string? incidentEventType)
    {
        if (UseAndroidDialer)
        {
            return incidentEventType switch
            {
                null => "new_incident",
                IncidentTimelineEntry.LevelChanged => "escalated",
                IncidentTimelineEntry.Reopened => "reopened",
                _ => string.Empty
            };
        }

        return (incidentEventType switch
        {
            null => Templates?.NewIncident,
            IncidentTimelineEntry.LevelChanged => Templates?.Escalated,
            IncidentTimelineEntry.Reopened => Templates?.Reopened,
            _ => null
        })?.Trim() ?? string.Empty;
    }

    public bool TryValidate(out string? error, IStringLocalizer? localizer = null)
    {
        error = null;
        if (UseAndroidDialer)
        {
            var dialer = AndroidDialer ?? new AndroidDialerSettings();
            if (string.IsNullOrWhiteSpace(dialer.DeviceToken) ||
                dialer.DispatchTimeoutSeconds is < 5 or > 600 ||
                dialer.PlayTimes is < 1 or > 5 ||
                dialer.RingTimeoutSeconds is < 10 or > 120)
            {
                error = localizer is null
                    ? "Please configure Voice:AndroidDialer:DeviceToken, Voice:AndroidDialer:DispatchTimeoutSeconds (5-600), Voice:AndroidDialer:PlayTimes (1-5), and Voice:AndroidDialer:RingTimeoutSeconds (10-120)."
                    : localizer["Please configure Voice:AndroidDialer:DeviceToken, Voice:AndroidDialer:DispatchTimeoutSeconds (5-600), Voice:AndroidDialer:PlayTimes (1-5), and Voice:AndroidDialer:RingTimeoutSeconds (10-120)."].Value;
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
