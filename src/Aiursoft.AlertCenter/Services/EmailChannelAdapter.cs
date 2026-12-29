using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text;
using Aiursoft.AlertCenter.Configuration;
using Aiursoft.AlertCenter.Entities;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Localization;

namespace Aiursoft.AlertCenter.Services;

public sealed record EmailMessage(IReadOnlyList<string> Recipients, IReadOnlyList<string> CcRecipients, string Subject, string Body, string? HtmlBody = null)
{
    public Guid NotificationId { get; init; } = Guid.NewGuid();
    public Guid? ParentNotificationId { get; init; }
    public Guid? ChannelId { get; init; }
}

public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default);
}

public sealed class SmtpEmailSender(IOptions<EmailSettings> options) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        if (!settings.TryValidate(out var error)) throw new InvalidOperationException(error);
        using var mail = new MailMessage();
        mail.From = new MailAddress(settings.From);
        // Stable per notification and channel, shared by all To/CC recipients and retries.
        string MessageId(Guid id) => $"<alertcenter.{message.ChannelId?.ToString("N") ?? "oncall"}.{id:N}@{mail.From.Host.ToLowerInvariant()}>";
        mail.Headers.Add("Message-ID", MessageId(message.NotificationId));
        if (message.ParentNotificationId is { } parentId)
        {
            var parent = MessageId(parentId);
            mail.Headers.Add("In-Reply-To", parent);
            mail.Headers.Add("References", parent);
        }
        mail.Subject = message.Subject;
        mail.SubjectEncoding = Encoding.UTF8;
        mail.Body = message.Body;
        mail.BodyEncoding = Encoding.UTF8;
        mail.IsBodyHtml = false;
        if (message.HtmlBody != null)
            mail.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(message.HtmlBody, Encoding.UTF8, "text/html"));
        foreach (var recipient in message.Recipients) mail.To.Add(recipient);
        foreach (var recipient in message.CcRecipients) mail.CC.Add(recipient);
        using var client = new SmtpClient(settings.Host, settings.Port);
        client.EnableSsl = settings.RequireTls;
        client.UseDefaultCredentials = false;
        client.Timeout = 10_000;
        if (!string.IsNullOrWhiteSpace(settings.UserName))
            client.Credentials = new NetworkCredential(settings.UserName, settings.Password);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await client.SendMailAsync(mail, timeout.Token);
    }
}

public class EmailChannelAdapter(IEmailSender sender, IStringLocalizer<EmailChannelAdapter> localizer, IOptions<EmailSettings> options) : INotificationChannelAdapter
{
    private const int MaximumRecipients = 50;

    public ChannelTypeDefinition Definition { get; } = new("email", localizer["Email (SMTP)"].Value,
        localizer["Send incident notifications to specified email addresses via the global SMTP server."].Value, "mail", false);

    public static bool TryParseRecipient(string? value, out string recipient, out string? error, IStringLocalizer? localizer = null)
    {
        recipient = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            error = (localizer is null ? "Please enter the recipient email address." : localizer["Please enter the recipient email address."].Value);
            return false;
        }
        if (!TryParseAddress(value.Trim(), out recipient))
        {
            error = (localizer is null ? "Invalid recipient email format. Display names are not supported." : localizer["Invalid recipient email format. Display names are not supported."].Value);
            return false;
        }
        return true;
    }

    public static bool TryParseCcRecipients(string? value, out List<string> recipients, out string? error, IStringLocalizer? localizer = null)
    {
        recipients = [];
        error = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        foreach (var item in value.Split([';', ',', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryParseAddress(item, out var address))
            {
                error = (localizer is null ? "Invalid CC email format. Display names are not supported." : localizer["Invalid CC email format. Display names are not supported."].Value);
                return false;
            }
            if (!recipients.Contains(address, StringComparer.OrdinalIgnoreCase)) recipients.Add(address);
        }
        if (recipients.Count > MaximumRecipients)
        {
            error = string.Format(CultureInfo.InvariantCulture, (localizer is null ? "Each email channel supports up to {0} CC recipients." : localizer["Each email channel supports up to {0} CC recipients."].Value), MaximumRecipients);
            return false;
        }
        return true;
    }

    private static bool TryParseAddress(string value, out string address)
    {
        address = string.Empty;
        if (value.Length > 320 || value.Any(char.IsControl)) return false;
        try
        {
            var parsedAddress = new MailAddress(value);
            if (!string.Equals(parsedAddress.Address, value, StringComparison.OrdinalIgnoreCase)) return false;
            address = parsedAddress.Address;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public async Task<NotificationDeliveryResult> DeliverAsync(PushDelivery delivery, CancellationToken cancellationToken = default)
    {
        if (delivery.IncidentEvent is { Type: not (IncidentTimelineEntry.Mitigated or IncidentTimelineEntry.Resolved or IncidentTimelineEntry.Reopened), IsEscalation: false })
            return new(false, ErrorMessage: localizer["Email notifications are only sent when an incident is created, escalated, mitigated, resolved or reopened."].Value);
        List<string> recipients;
        List<string> ccRecipients;
        if (delivery.OnCallEmail is { } snapshot)
        {
            if (snapshot.ValidationError != null) return new(false, ErrorMessage: snapshot.ValidationError);
            if (snapshot.Recipients.Count == 0 || snapshot.Recipients.Any(engineer => !TryParseRecipient(engineer.Email, out _, out _, localizer: localizer)) ||
                !TryParseCcRecipients(snapshot.CcRecipients, out ccRecipients, out _, localizer: localizer))
                return new(false, ErrorMessage: localizer["The on-call email recipient snapshot is invalid; cannot re-select the current OCE delivery."].Value);
            recipients = snapshot.Recipients.Select(engineer => engineer.Email!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            ccRecipients.RemoveAll(address => recipients.Contains(address, StringComparer.OrdinalIgnoreCase));
        }
        else
        {
            if (!TryParseRecipient(delivery.Channel?.EmailRecipient, out var recipient, out _, localizer: localizer) ||
                !TryParseCcRecipients(delivery.Channel?.EmailCcRecipients, out ccRecipients, out _, localizer: localizer) ||
                ccRecipients.Contains(recipient, StringComparer.OrdinalIgnoreCase))
                return new(false, ErrorMessage: localizer["Invalid recipient or CC configuration for the email channel. Please check the channel settings."].Value);
            recipients = [recipient];
        }
        try
        {
            await sender.SendAsync(CreateMessage(delivery, recipients, ccRecipients), cancellationToken);
            return new(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new(false, ErrorMessage: localizer["Email sending timed out. The mail server may have received the message; please verify and retry."].Value);
        }
        catch (InvalidOperationException)
        {
            return new(false, ErrorMessage: localizer["Invalid SMTP configuration. Please check Email settings."].Value);
        }
        catch (SmtpException)
        {
            return new(false, ErrorMessage: localizer["Email sending failed. Please check SMTP configuration, network, or mail server."].Value);
        }
        catch (TimeoutException)
        {
            return new(false, ErrorMessage: localizer["Email sending timed out. The mail server may have received the message; please verify and retry."].Value);
        }
    }

    private Uri ResolvePublicBaseUri()
    {
        var baseUrl = options.Value.PublicBaseUrl;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var site) ||
            site.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(site.UserInfo) ||
            !string.IsNullOrEmpty(site.Query) || !string.IsNullOrEmpty(site.Fragment))
            throw new InvalidOperationException("Email:PublicBaseUrl must be an absolute HTTP(S) site URL.");
        return new Uri(site.AbsoluteUri.TrimEnd('/') + "/");
    }

    private EmailMessage CreateMessage(PushDelivery delivery, IReadOnlyList<string> recipients, IReadOnlyList<string> ccRecipients)
    {
        var siteRoot = ResolvePublicBaseUri();
        if (delivery.OnCallEmail is { HandoverContent: { } summary } handoverSnapshot)
        {
            var handoverSubject = $"📋 [AlertCenter] {localizer["Unresolved incident handover"]}: {SanitizeSubject(handoverSnapshot.GroupName)}";
            var handoverData = OnCallHandoverData.TryDeserialize(handoverSnapshot.HandoverDataJson);
            var handoverHtml = handoverData != null
                ? RenderHandoverHtml(delivery, handoverSnapshot, handoverData, siteRoot, localizer)
                : RenderHandoverFallbackHtml(delivery, handoverSnapshot, summary, siteRoot, localizer);
            return new(recipients, ccRecipients, handoverSubject, summary, handoverHtml)
            {
                NotificationId = delivery.Id
            };
        }
        var message = delivery.Incident;
        var incidentEvent = delivery.IncidentEvent;
        var title = incidentEvent?.Type switch
        {
            IncidentTimelineEntry.LevelChanged => string.Format(CultureInfo.InvariantCulture, localizer["Incident escalated ({0} → {1}): {2}"].Value,
                incidentEvent.PreviousLevel!.ToUpperInvariant(), incidentEvent.NewLevel!.ToUpperInvariant(), incidentEvent.Incident.Title),
            IncidentTimelineEntry.Mitigated => string.Format(CultureInfo.InvariantCulture, localizer["Incident mitigated: {0}"].Value, incidentEvent.Incident.Title),
            IncidentTimelineEntry.Reopened => string.Format(CultureInfo.InvariantCulture, localizer["Incident reopened: {0}"].Value, incidentEvent.Incident.Title),
            IncidentTimelineEntry.Resolved => string.Format(CultureInfo.InvariantCulture, localizer["Incident resolved: {0}"].Value, incidentEvent.Incident.Title),
            _ => message?.Title ?? localizer["Channel test notification"].Value
        };
        var level = message?.Level ?? incidentEvent?.NewLevel ?? "sev3";
        var incident = message ?? incidentEvent?.Incident;
        var action = incidentEvent?.Type switch
        {
            IncidentTimelineEntry.Mitigated => "Mitigate",
            IncidentTimelineEntry.Resolved => "Resolve",
            IncidentTimelineEntry.Reopened => "Reopen",
            IncidentTimelineEntry.LevelChanged => "Escalate",
            _ => "New"
        };
        var subject = incident == null
            ? $"🧪 [AlertCenter][{level}] {SanitizeSubject(title)}"
            : $"{IncidentSubjectPrefix(level, incidentEvent?.Type)} [Alert {level}][{action} #{incident.ShortId}] {SanitizeSubject(incident.Title)}";
        var incidentId = message?.Id ?? incidentEvent?.IncidentId;
        var url = new Uri(siteRoot, incidentId.HasValue ? $"Incidents/Details/{incidentId.Value}" : "").AbsoluteUri;
        var body = new StringBuilder()
            .AppendLine(Introduction(delivery, localizer))
            .AppendLine();
        if (incident != null)
            body.AppendLine(string.Format(CultureInfo.InvariantCulture, localizer["Incident ID: {0}"].Value, $"#{incident.ShortId} ({incident.Id})")).AppendLine();
        body.AppendLine(string.Format(CultureInfo.InvariantCulture, localizer["Title: {0}"].Value, title))
            .AppendLine(string.Format(CultureInfo.InvariantCulture, localizer["Severity: {0}"].Value, level))
            .AppendLine(string.Format(CultureInfo.InvariantCulture, localizer["Occurred at (UTC): {0:O}"].Value, (message ?? incidentEvent?.Incident)?.OccurredAtUtc ?? delivery.CreatedAtUtc))
            .AppendLine(string.Format(CultureInfo.InvariantCulture, localizer["Delivery ID: {0}"].Value, delivery.Id));
        if (incidentEvent != null)
            body.AppendLine(string.Format(CultureInfo.InvariantCulture, localizer["Action time (UTC): {0:O}"].Value, incidentEvent.CreatedAtUtc))
                .AppendLine(string.Format(CultureInfo.InvariantCulture, localizer["Reason: {0}"].Value, incidentEvent.Note ?? localizer["None"].Value));
        if (incidentEvent is { IsEscalation: true })
            body.AppendLine(string.Format(CultureInfo.InvariantCulture, localizer["Severity increased: {0} → {1}"].Value,
                incidentEvent.PreviousLevel!.ToUpperInvariant(), incidentEvent.NewLevel!.ToUpperInvariant()));
        if (message?.Content is not null) body.AppendLine().AppendLine(localizer["Content: "].Value).AppendLine(message.Content);
        var context = IncidentContextPresentation.ScalarFields((message ?? incidentEvent?.Incident)?.ContextJson);
        if (context.Count > 0)
        {
            body.AppendLine().AppendLine(localizer["Context:"].Value);
            foreach (var field in context) body.AppendLine($"{field.Key}: {field.Value}");
        }
        if (delivery.OnCallEmail is { } snapshot)
        {
            body.AppendLine().AppendLine(string.Format(CultureInfo.InvariantCulture, localizer["On-call group: {0}"].Value, snapshot.GroupName))
                .AppendLine(string.Format(CultureInfo.InvariantCulture, localizer["OCE Query Time (UTC): {0:O}"].Value, snapshot.NotificationAtUtc))
                .AppendLine(string.Format(CultureInfo.InvariantCulture, localizer["On-call time (UTC): {0:O} — {1:O}"].Value, snapshot.StartsAtUtc, snapshot.EndsAtUtc));
        }
        body.AppendLine().AppendLine(localizer["Open in AlertCenter"].Value).AppendLine(url);
        if (incidentId.HasValue)
            body.AppendLine().AppendLine(localizer["Acknowledge"].Value).AppendLine(url + "?ack=true");
        if (!string.IsNullOrWhiteSpace(incident?.InvestigateUrl))
            body.AppendLine().AppendLine(localizer["Investigate"].Value).AppendLine(incident.InvestigateUrl);
        if (!string.IsNullOrWhiteSpace(incident?.EffectiveReferenceUrl))
            body.AppendLine().AppendLine(localizer["Reference"].Value).AppendLine(incident.EffectiveReferenceUrl);
        return new(recipients, ccRecipients, subject, body.ToString(),
            RenderHtml(delivery, title, level, url, localizer, context))
        {
            // The first incident email is the thread root; lifecycle events are distinct replies.
            NotificationId = incidentEvent?.Id ?? incidentId ?? delivery.Id,
            ParentNotificationId = incidentEvent?.IncidentId,
            ChannelId = delivery.ChannelId
        };
    }

    private static string Introduction(PushDelivery delivery, IStringLocalizer localizer) => delivery.IncidentEvent?.Type switch
    {
        IncidentTimelineEntry.LevelChanged => localizer["The incident severity has increased and requires attention."].Value,
        IncidentTimelineEntry.Mitigated => localizer["The incident has been mitigated."].Value,
        IncidentTimelineEntry.Resolved => localizer["The incident has been resolved."].Value,
        IncidentTimelineEntry.Reopened => localizer["The incident has been reopened and requires attention."].Value,
        _ => delivery.Incident != null ? localizer["A new incident has been reported."].Value
            : delivery.TestContent ?? localizer["This is a test message for the push channel."].Value
    };

    private static string SanitizeSubject(string value) => value.Replace('\r', ' ').Replace('\n', ' ');

    private static string IncidentSubjectPrefix(string level, string? incidentEventType)
    {
        var (active, single) = level.ToLowerInvariant() switch
        {
            "sev0" => ("🚨🚨🚨🚨", "🚨"),
            "sev1" => ("🔴🔴🔴", "🔴"),
            "sev2" => ("🟠🟠", "🟠"),
            "sev3" => ("🔵", "🔵"),
            _ => ("⚪", "⚪")
        };
        return incidentEventType is IncidentTimelineEntry.Mitigated or IncidentTimelineEntry.Resolved
            ? $"✅{single}"
            : active;
    }

    private static string HandoverAccentColor(IReadOnlyList<OnCallHandoverSeverityCount> severities)
    {
        if (severities.Any(item => item.Level.Equals("sev0", StringComparison.OrdinalIgnoreCase) ||
            item.Level.Equals("sev1", StringComparison.OrdinalIgnoreCase)))
            return "#b42318";
        if (severities.Any(item => item.Level.Equals("sev2", StringComparison.OrdinalIgnoreCase)))
            return "#b54708";
        return "#175cd3";
    }

    private static (string Background, string Border, string Text) SeverityBadgePalette(string level)
    {
        if (level.Equals("sev0", StringComparison.OrdinalIgnoreCase) || level.Equals("sev1", StringComparison.OrdinalIgnoreCase))
            return ("#fee2e2", "#fecaca", "#991b1b");
        if (level.Equals("sev2", StringComparison.OrdinalIgnoreCase))
            return ("#ffedd5", "#fed7aa", "#9a3412");
        if (level.Equals("sev3", StringComparison.OrdinalIgnoreCase))
            return ("#dbeafe", "#bfdbfe", "#1e40af");
        return ("#f1f5f9", "#cbd5e1", "#334155");
    }

    private static string RenderSeverityPill(OnCallHandoverSeverityCount severity, bool compact)
    {
        var (bg, border, text) = SeverityBadgePalette(severity.Level);
        var sizing = compact
            ? "margin:2px 6px 2px 0;padding:2px 7px;font-size:11px;"
            : "margin:2px 6px 2px 0;padding:4px 10px;font-size:12px;";
        return $"<span style=\"display:inline-block;{sizing}background-color:{bg};border:1px solid {border};border-radius:999px;color:{text};font-weight:bold;line-height:1.4;\">{Encode(severity.Level.ToUpperInvariant())} &middot; {severity.Count}</span>";
    }

    private static string FormatShiftWindow(OnCallEmailSnapshot snapshot, string timeZoneId)
    {
        if (snapshot.StartsAtUtc is not { } startsAt || snapshot.EndsAtUtc is not { } endsAt)
            return string.Empty;
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out var teamZone) ? teamZone : TimeZoneInfo.Utc;
        var resolvedZoneId = teamZone == null ? zone.Id : timeZoneId;
        string LocalTime(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone)
            .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return $"{LocalTime(startsAt)} – {LocalTime(endsAt)} ({resolvedZoneId})";
    }

    private static string RenderHandoverHtml(PushDelivery delivery, OnCallEmailSnapshot snapshot, OnCallHandoverData data,
        Uri siteRoot, IStringLocalizer localizer)
    {
        var accent = HandoverAccentColor(data.Severities);
        var incidentsUrl = new Uri(siteRoot, "Incidents").AbsoluteUri;
        var myShiftsUrl = new Uri(siteRoot, "OnCall/Mine").AbsoluteUri;
        var teamScheduleUrl = new Uri(siteRoot, $"OnCall/ScheduleDetails/{snapshot.GroupId}").AbsoluteUri;
        var shiftWindow = FormatShiftWindow(snapshot, data.TimeZoneId);
        var shiftBlock = !string.IsNullOrEmpty(shiftWindow) ? $$"""
                <div style="margin:0 0 20px;padding:12px 16px;background-color:#f8fafc;border:1px solid #e2e8f0;border-radius:8px;">
                    <div style="font-size:12px;line-height:1.4;color:#526579;">{{Encode(localizer["On-call shift"].Value)}}</div>
                    <div style="margin-top:4px;font-size:14px;line-height:1.5;font-weight:bold;color:#102a43;">{{Encode(shiftWindow)}}</div>
                </div>
            """ : string.Empty;

        var severityRow = data.Severities.Count > 0 ? $$"""
                <tr><td colspan="2" bgcolor="#ffffff" style="padding:12px 16px;background-color:#ffffff;border-top:1px solid #e2e8f0;border-radius:0 0 8px 8px;">
                    {{string.Concat(data.Severities.Select(item => RenderSeverityPill(item, compact: false)))}}
                </td></tr>
            """ : string.Empty;

        var unackColor = data.UnacknowledgedCount > 0 ? "#b42318" : "#15803d";

        var appRows = new StringBuilder();
        foreach (var app in data.Applications)
        {
            var appUrl = new Uri(siteRoot, $"Incidents?ApplicationId={app.ApplicationId}").AbsoluteUri;
            var appPills = string.Concat(app.Severities.Select(item => RenderSeverityPill(item, compact: true)));
            var unackTag = app.UnacknowledgedCount > 0
                ? $"<span style=\"display:inline-block;margin:2px 0;font-size:12px;line-height:1.4;color:#b42318;font-weight:bold;\">{Encode(string.Format(CultureInfo.InvariantCulture, localizer["{0} unacknowledged"].Value, app.UnacknowledgedCount))}</span>"
                : $"<span style=\"display:inline-block;margin:2px 0;font-size:12px;line-height:1.4;color:#15803d;\">{Encode(localizer["All acknowledged"].Value)}</span>";
            appRows.Append($$"""
                <tr style="border-top:1px solid #e2e8f0;">
                    <td bgcolor="#ffffff" style="padding:12px 14px;vertical-align:top;background-color:#ffffff;border-top:1px solid #e2e8f0;overflow-wrap:anywhere;word-break:break-word;">
                        <a href="{{Encode(appUrl)}}" style="color:{{accent}};font-size:14px;font-weight:bold;text-decoration:none;line-height:1.4;">{{Encode(app.ApplicationName)}}</a>
                        <div style="margin-top:6px;line-height:1.6;">{{appPills}}{{unackTag}}</div>
                    </td>
                    <td bgcolor="#ffffff" align="right" style="padding:12px 14px;vertical-align:top;text-align:right;white-space:nowrap;background-color:#ffffff;border-top:1px solid #e2e8f0;">
                        <a href="{{Encode(appUrl)}}" style="display:inline-block;padding:4px 10px;background-color:#f1f5f9;border:1px solid #e2e8f0;border-radius:6px;color:#102a43;font-size:14px;font-weight:bold;text-decoration:none;">{{app.TotalCount}}</a>
                    </td>
                </tr>
                """);
        }
        if (data.HiddenApplicationCount > 0)
        {
            var moreLabel = string.Format(CultureInfo.InvariantCulture,
                localizer["+{0} more applications — view all in AlertCenter"].Value, data.HiddenApplicationCount);
            appRows.Append($$"""
                <tr>
                    <td colspan="2" bgcolor="#f8fafc" align="center" style="padding:10px 14px;background-color:#f8fafc;border-top:1px solid #e2e8f0;font-size:12px;line-height:1.5;text-align:center;">
                        <a href="{{Encode(incidentsUrl)}}" style="color:{{accent}};font-weight:bold;text-decoration:none;">{{Encode(moreLabel)}}</a>
                    </td>
                </tr>
                """);
        }

        // Tables and inline styles also work when email clients strip stylesheets.
        // Encode every external value; only the markup in this renderer is trusted.
        return $$"""
            <!doctype html>
            <html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head>
            <body style="margin:0;padding:0;background-color:#f1f5f9;color:#172b4d;font-family:Arial,Helvetica,sans-serif;">
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background-color:#f1f5f9;"><tr><td align="center" style="padding:24px 12px;">
            <table role="presentation" width="640" bgcolor="#ffffff" cellspacing="0" cellpadding="0" style="width:100%;max-width:640px;background-color:#ffffff;border:1px solid #dce3ed;border-radius:12px;">
            <tr><td style="padding:24px 28px;background-color:{{accent}};border-radius:12px 12px 0 0;color:#ffffff;font-size:20px;font-weight:bold;">AlertCenter · {{Encode(localizer["Unresolved incident handover"].Value)}}</td></tr>
            <tr><td bgcolor="#ffffff" style="padding:28px;background-color:#ffffff;color:#172b4d;">
                <span style="display:inline-block;padding:6px 12px;background-color:{{accent}};border-radius:6px;color:#ffffff;font-size:12px;font-weight:bold;">{{Encode(localizer["On-call handover"].Value)}}</span>
                <h1 style="margin:16px 0 8px;font-size:24px;line-height:1.35;color:#102a43;overflow-wrap:anywhere;word-break:break-word;">{{Encode(snapshot.GroupName)}}</h1>
                <p style="margin:0 0 18px;font-size:15px;line-height:1.6;color:#526579;">{{Encode(localizer["You are now on call. Review the unresolved incidents below."].Value)}}</p>
                {{shiftBlock}}
                <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;border-collapse:separate;border-spacing:0;background-color:#f8fafc;border:1px solid #e2e8f0;border-radius:8px;margin-bottom:20px;">
                    <tr>
                        <td width="50%" bgcolor="#f8fafc" style="width:50%;padding:16px;background-color:#f8fafc;border-right:1px solid #e2e8f0;vertical-align:top;">
                            <div style="font-size:12px;line-height:1.4;color:#526579;">{{Encode(localizer["Unresolved incidents"].Value)}}</div>
                            <div style="margin-top:4px;font-size:28px;line-height:1.2;font-weight:bold;color:#102a43;">{{data.TotalCount}}</div>
                        </td>
                        <td width="50%" bgcolor="#f8fafc" style="width:50%;padding:16px;background-color:#f8fafc;vertical-align:top;">
                            <div style="font-size:12px;line-height:1.4;color:#526579;">{{Encode(localizer["Unacknowledged"].Value)}}</div>
                            <div style="margin-top:4px;font-size:28px;line-height:1.2;font-weight:bold;color:{{unackColor}};">{{data.UnacknowledgedCount}}</div>
                        </td>
                    </tr>
                    {{severityRow}}
                </table>
                <div style="margin:0 0 6px;">
                    <a href="{{Encode(incidentsUrl)}}" style="display:inline-block;margin:0 8px 10px 0;padding:12px 20px;background-color:{{accent}};border:1px solid {{accent}};border-radius:6px;color:#ffffff;text-decoration:none;font-size:14px;font-weight:bold;">{{Encode(localizer["View unresolved incidents"].Value)}}</a>
                    <a href="{{Encode(myShiftsUrl)}}" style="display:inline-block;margin:0 8px 10px 0;padding:12px 16px;background-color:#ffffff;border:1px solid #cbd5e1;border-radius:6px;color:#334155;text-decoration:none;font-size:14px;font-weight:bold;">{{Encode(localizer["My on-call shifts"].Value)}}</a>
                    <a href="{{Encode(teamScheduleUrl)}}" style="display:inline-block;margin:0 0 10px 0;padding:12px 16px;background-color:#ffffff;border:1px solid #cbd5e1;border-radius:6px;color:#334155;text-decoration:none;font-size:14px;font-weight:bold;">{{Encode(localizer["Team schedule"].Value)}}</a>
                </div>
                <h2 style="margin:22px 0 10px;font-size:14px;line-height:1.5;color:#102a43;">{{Encode(localizer["By application"].Value)}}</h2>
                <table width="100%" cellspacing="0" cellpadding="0" style="width:100%;border-collapse:collapse;border:1px solid #e2e8f0;font-size:14px;line-height:1.5;">
                    <tr>
                        <th scope="col" align="left" bgcolor="#f8fafc" style="padding:10px 14px;background-color:#f8fafc;color:#526579;font-size:12px;font-weight:bold;text-align:left;">{{Encode(localizer["Application"].Value)}}</th>
                        <th scope="col" align="right" bgcolor="#f8fafc" style="padding:10px 14px;background-color:#f8fafc;color:#526579;font-size:12px;font-weight:bold;text-align:right;white-space:nowrap;">{{Encode(localizer["Unresolved"].Value)}}</th>
                    </tr>
                    {{appRows}}
                </table>
                <p style="margin:24px 0 8px;font-size:12px;line-height:1.6;color:#526579;">{{Encode(localizer["If the buttons do not work, open these links:"].Value)}}<br>
                    {{Encode(localizer["My on-call shifts"].Value)}}: <a href="{{Encode(myShiftsUrl)}}" style="color:{{accent}};overflow-wrap:anywhere;word-break:break-all;">{{Encode(myShiftsUrl)}}</a><br>
                    {{Encode(localizer["Team schedule"].Value)}}: <a href="{{Encode(teamScheduleUrl)}}" style="color:{{accent}};overflow-wrap:anywhere;word-break:break-all;">{{Encode(teamScheduleUrl)}}</a>
                </p>
            </td></tr>
            <tr><td style="padding:18px 28px;background-color:#f8fafc;border-top:1px solid #e2e8f0;border-radius:0 0 12px 12px;font-size:11px;line-height:1.8;color:#526579;overflow-wrap:anywhere;word-break:break-all;">
                {{Encode(localizer["On-call team"].Value)}}: {{Encode(snapshot.GroupName)}}<br>{{Encode(localizer["Delivery ID"].Value)}}: {{delivery.Id}}
            </td></tr>
            </table>
            </td></tr></table>
            </body></html>
            """;
    }

    private static string RenderHandoverFallbackHtml(PushDelivery delivery, OnCallEmailSnapshot snapshot, string summary,
        Uri siteRoot, IStringLocalizer localizer)
    {
        const string accent = "#175cd3";
        var myShiftsUrl = new Uri(siteRoot, "OnCall/Mine").AbsoluteUri;
        var teamScheduleUrl = new Uri(siteRoot, $"OnCall/ScheduleDetails/{snapshot.GroupId}").AbsoluteUri;
        return $$"""
            <!doctype html>
            <html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head>
            <body style="margin:0;padding:0;background-color:#f1f5f9;color:#172b4d;font-family:Arial,Helvetica,sans-serif;">
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background-color:#f1f5f9;"><tr><td align="center" style="padding:24px 12px;">
            <table role="presentation" width="640" bgcolor="#ffffff" cellspacing="0" cellpadding="0" style="width:100%;max-width:640px;background-color:#ffffff;border:1px solid #dce3ed;border-radius:12px;">
            <tr><td style="padding:24px 28px;background-color:{{accent}};border-radius:12px 12px 0 0;color:#ffffff;font-size:20px;font-weight:bold;">AlertCenter · {{Encode(localizer["Unresolved incident handover"].Value)}}</td></tr>
            <tr><td bgcolor="#ffffff" style="padding:28px;background-color:#ffffff;color:#172b4d;">
                <span style="display:inline-block;padding:6px 12px;background-color:{{accent}};border-radius:6px;color:#ffffff;font-size:12px;font-weight:bold;">{{Encode(localizer["On-call handover"].Value)}}</span>
                <h1 style="margin:16px 0 12px;font-size:24px;line-height:1.35;color:#102a43;overflow-wrap:anywhere;word-break:break-word;">{{Encode(snapshot.GroupName)}}</h1>
                <div style="margin:0 0 8px;">
                    <a href="{{Encode(myShiftsUrl)}}" style="display:inline-block;margin:0 8px 10px 0;padding:12px 18px;background-color:{{accent}};border:1px solid {{accent}};border-radius:6px;color:#ffffff;text-decoration:none;font-size:14px;font-weight:bold;">{{Encode(localizer["My on-call shifts"].Value)}}</a>
                    <a href="{{Encode(teamScheduleUrl)}}" style="display:inline-block;margin:0 0 10px 0;padding:12px 16px;background-color:#ffffff;border:1px solid #cbd5e1;border-radius:6px;color:#334155;text-decoration:none;font-size:14px;font-weight:bold;">{{Encode(localizer["Team schedule"].Value)}}</a>
                </div>
                {{Section(localizer["Handover summary"].Value, summary)}}
            </td></tr>
            <tr><td style="padding:18px 28px;background-color:#f8fafc;border-top:1px solid #e2e8f0;border-radius:0 0 12px 12px;font-size:11px;line-height:1.8;color:#526579;overflow-wrap:anywhere;word-break:break-all;">
                {{Encode(localizer["On-call team"].Value)}}: {{Encode(snapshot.GroupName)}}<br>{{Encode(localizer["Delivery ID"].Value)}}: {{delivery.Id}}
            </td></tr>
            </table>
            </td></tr></table>
            </body></html>
            """;
    }

    private static string RenderHtml(PushDelivery delivery, string title, string level, string url,
        IStringLocalizer localizer, IReadOnlyList<KeyValuePair<string, string>> context)
    {
        var incident = delivery.Incident ?? delivery.IncidentEvent?.Incident;
        var color = delivery.IncidentEvent?.Type switch
        {
            IncidentTimelineEntry.Mitigated => "#facc15",
            IncidentTimelineEntry.Resolved => "#15803d",
            _ => incident != null ? "#b42318" : "#175cd3"
        };
        var accentForeground = delivery.IncidentEvent?.Type == IncidentTimelineEntry.Mitigated ? "#422006" : "#ffffff";
        var linkColor = delivery.IncidentEvent?.Type == IncidentTimelineEntry.Mitigated ? "#854d0e" : color;
        var status = delivery.IncidentEvent?.Type switch
        {
            IncidentTimelineEntry.LevelChanged => localizer["Escalated"].Value,
            IncidentTimelineEntry.Mitigated => localizer["Mitigated"].Value,
            IncidentTimelineEntry.Resolved => localizer["Resolved"].Value,
            IncidentTimelineEntry.Reopened => localizer["Reopened"].Value,
            _ => incident != null ? localizer["New incident"].Value : localizer["Test notification"].Value
        };
        var introduction = Introduction(delivery, localizer);
        var sections = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(incident?.Content))
            sections.Append(Section(localizer["Incident details"].Value, incident.Content));
        if (delivery.IncidentEvent is { } entry)
        {
            if (entry.IsEscalation)
                sections.Append(Section(localizer["Severity escalation"].Value,
                    $"{entry.PreviousLevel!.ToUpperInvariant()} → {entry.NewLevel!.ToUpperInvariant()}"));
            sections.Append(Section(localizer["Reason"].Value, entry.Note ?? localizer["None"].Value));
        }
        if (delivery.OnCallEmail is { } snapshot)
        {
            var engineers = string.Join(", ", snapshot.Recipients.Select(person => person.DisplayName));
            sections.Append(Section(localizer["On-call team"].Value,
                $"{snapshot.GroupName}\n{engineers}\n{snapshot.StartsAtUtc:yyyy-MM-dd HH:mm} — {snapshot.EndsAtUtc:yyyy-MM-dd HH:mm} UTC"));
        }
        if (context.Count > 0)
        {
            sections.Append($"<h2 style=\"margin:26px 0 10px;font-size:14px;color:#102a43;\">{Encode(localizer["Context"].Value)}</h2>");
            sections.Append("<table width=\"100%\" cellspacing=\"0\" cellpadding=\"0\" style=\"width:100%;table-layout:fixed;border-collapse:collapse;font-size:14px;line-height:1.6;\">");
            foreach (var field in context)
                sections.Append($"<tr><th scope=\"row\" style=\"width:35%;padding:12px;text-align:left;vertical-align:top;background-color:#f1f5f9;border:1px solid #e2e8f0;overflow-wrap:anywhere;word-break:break-word;\">{Encode(field.Key)}</th><td style=\"padding:12px;vertical-align:top;border:1px solid #e2e8f0;overflow-wrap:anywhere;word-break:break-word;white-space:pre-wrap;\">{Encode(field.Value)}</td></tr>");
            sections.Append("</table>");
        }
        var incidentId = incident?.Id;
        var reference = incidentId.HasValue
            ? $"{localizer["Incident ID"].Value}: #{incident!.ShortId} ({incidentId.Value})"
            : localizer["Channel test notification"].Value;
        var occurredAt = incident?.OccurredAtUtc ?? delivery.CreatedAtUtc;
        var acknowledgeButton = incidentId.HasValue ? $$"""
            <td style="padding-left:12px;">
                <a href="{{Encode(url + "?ack=true")}}" style="display:inline-block;border:1px solid #526579;padding:13px 16px;color:#334155;background-color:#ffffff;text-decoration:none;font-size:15px;font-weight:bold;border-radius:6px;">{{Encode(localizer["Acknowledge"].Value)}}</a>
            </td>
            """ : string.Empty;
        var investigateButton = !string.IsNullOrWhiteSpace(incident?.InvestigateUrl) ? $$"""
            <td style="padding-left:12px;">
                <a href="{{Encode(incident.InvestigateUrl)}}" style="display:inline-block;border:1px solid #526579;padding:13px 16px;color:#334155;background-color:#ffffff;text-decoration:none;font-size:15px;font-weight:bold;border-radius:6px;">{{Encode(localizer["Investigate"].Value)}}</a>
            </td>
            """ : string.Empty;
        var referenceUrl = incident?.EffectiveReferenceUrl;
        var referenceButton = !string.IsNullOrWhiteSpace(referenceUrl) ? $$"""
            <td style="padding-left:12px;">
                <a href="{{Encode(referenceUrl)}}" style="display:inline-block;border:1px solid #526579;padding:13px 16px;color:#334155;background-color:#ffffff;text-decoration:none;font-size:15px;font-weight:bold;border-radius:6px;">{{Encode(localizer["Reference"].Value)}}</a>
            </td>
            """ : string.Empty;
        var investigateFallback = !string.IsNullOrWhiteSpace(incident?.InvestigateUrl) ? $$"""
                <p style="margin:12px 0 8px;font-size:12px;line-height:1.6;color:#526579;">{{Encode(localizer["Investigate link:"].Value)}}<br>
                    <a href="{{Encode(incident.InvestigateUrl)}}" style="color:{{linkColor}};overflow-wrap:anywhere;word-break:break-all;">{{Encode(incident.InvestigateUrl)}}</a>
                </p>
            """ : string.Empty;
        var referenceFallback = !string.IsNullOrWhiteSpace(referenceUrl) ? $$"""
                <p style="margin:12px 0 8px;font-size:12px;line-height:1.6;color:#526579;">{{Encode(localizer["Reference link:"].Value)}}<br>
                    <a href="{{Encode(referenceUrl)}}" style="color:{{linkColor}};overflow-wrap:anywhere;word-break:break-all;">{{Encode(referenceUrl)}}</a>
                </p>
            """ : string.Empty;
        var incidentReference = incident != null ? $" #{incident.ShortId}" : string.Empty;
        // Tables and inline styles also work when email clients strip stylesheets.
        // Encode every external value; only the markup in this renderer is trusted.
        return $$"""
            <!doctype html>
            <html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head>
            <body style="margin:0;padding:0;background-color:#f1f5f9;color:#172b4d;font-family:Arial,Helvetica,sans-serif;">
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background-color:#f1f5f9;"><tr><td align="center" style="padding:24px 12px;">
            <table role="presentation" width="640" bgcolor="#ffffff" cellspacing="0" cellpadding="0" style="width:100%;max-width:640px;background-color:#ffffff;border:1px solid #dce3ed;border-radius:12px;">
            <tr><td style="padding:24px 28px;background-color:{{color}};border-radius:12px 12px 0 0;color:{{accentForeground}};font-size:20px;font-weight:bold;">AlertCenter · {{Encode(status)}}{{Encode(incidentReference)}}</td></tr>
            <tr><td bgcolor="#ffffff" style="padding:28px;background-color:#ffffff;color:#172b4d;">
                <span style="display:inline-block;padding:6px 12px;background-color:{{color}};border-radius:6px;color:{{accentForeground}};font-size:12px;font-weight:bold;">{{Encode(level.ToUpperInvariant())}}</span>
                <h1 style="margin:18px 0 12px;font-size:24px;line-height:1.35;color:#102a43;overflow-wrap:anywhere;word-break:break-word;">{{Encode(title)}}</h1>
                <p style="margin:0 0 22px;font-size:15px;line-height:1.6;color:#526579;">{{Encode(introduction)}}</p>
                <table role="presentation" cellspacing="0" cellpadding="0"><tr><td bgcolor="{{color}}" style="border-radius:6px;">
                    <a href="{{Encode(url)}}" style="display:inline-block;border:1px solid {{color}};padding:13px 22px;color:{{accentForeground}};text-decoration:none;font-size:15px;font-weight:bold;border-radius:6px;">{{Encode(localizer["Open in AlertCenter"].Value)}}</a>
                </td>{{acknowledgeButton}}{{investigateButton}}{{referenceButton}}</tr></table>
                <p style="margin:20px 0 0;font-size:12px;line-height:1.6;color:#526579;">{{Encode(localizer["Occurred at (UTC)"].Value)}}: {{occurredAt:yyyy-MM-dd HH:mm:ss}}</p>
                {{sections}}
                <p style="margin:24px 0 8px;font-size:12px;line-height:1.6;color:#526579;">{{Encode(localizer["If the button does not work, open this link:"].Value)}}<br>
                    <a href="{{Encode(url)}}" style="color:{{linkColor}};overflow-wrap:anywhere;word-break:break-all;">{{Encode(url)}}</a>
                </p>
                {{investigateFallback}}
                {{referenceFallback}}
            </td></tr>
            <tr><td style="padding:18px 28px;background-color:#f8fafc;border-top:1px solid #e2e8f0;font-size:11px;line-height:1.8;color:#526579;overflow-wrap:anywhere;word-break:break-all;">
                {{Encode(reference)}}<br>{{Encode(localizer["Delivery ID"].Value)}}: {{delivery.Id}}
            </td></tr>
            </table>
            </td></tr></table>
            </body></html>
            """;
    }

    private static string Section(string heading, string text) => $$"""
        <h2 style="margin:26px 0 10px;font-size:14px;line-height:1.5;color:#102a43;">{{Encode(heading)}}</h2>
        <div style="padding:16px;background-color:#f8fafc;border:1px solid #e2e8f0;border-radius:6px;font-size:14px;line-height:1.7;color:#334155;overflow-wrap:anywhere;word-break:break-word;">{{Encode(text).Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "<br>")}}</div>
        """;

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
