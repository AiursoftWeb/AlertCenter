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

public sealed class VoiceSettings
{
    public string SecretId { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;
    public string VoiceSdkAppid { get; set; } = string.Empty;
    public VoiceTemplateSettings? Templates { get; set; } = new();
    public int PlayTimes { get; set; } = 2;
    public string Region { get; set; } = "ap-guangzhou";
    public string Endpoint { get; set; } = "vms.tencentcloudapi.com";

    public string ResolveTemplateId(string? incidentEventType) => (incidentEventType switch
    {
        null => Templates?.NewIncident,
        IncidentTimelineEntry.LevelChanged => Templates?.Escalated,
        IncidentTimelineEntry.Reopened => Templates?.Reopened,
        _ => null
    })?.Trim() ?? string.Empty;

    public bool TryValidate(out string? error, IStringLocalizer? localizer = null)
    {
        error = null;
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
