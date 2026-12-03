using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.Services;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.AlertCenter.Models;

public class SeverityPolicyViewModel : UiStackLayoutViewModel
{
    public SeverityPolicyViewModel() => PageTitle = "Severity policy";
    public bool SmsAvailable { get; set; }
    public bool VoiceAvailable { get; set; }
    public List<SeverityRule> Rules { get; set; } = [];
    public SmsEventPolicy SmsEvents { get; set; } = new();
    public VoiceEventPolicy VoiceEvents { get; set; } = new();
}
