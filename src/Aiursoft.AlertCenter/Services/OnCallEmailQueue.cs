using Aiursoft.AlertCenter.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.AlertCenter.Services;

public static class OnCallEmailQueue
{
    public static async Task CreateAsync(TemplateDbContext db, Incident incident, CancellationToken cancellationToken, IStringLocalizer? localizer = null, IStringLocalizerFactory? localizerFactory = null, IncidentSeverityPolicy? policy = null)
    {
        await CreateAsync(db, incident.ApplicationId, new PushDelivery { Incident = incident, IncidentId = incident.Id },
            DateTime.SpecifyKind(incident.OccurredAtUtc, DateTimeKind.Utc), cancellationToken, localizer: localizer, localizerFactory: localizerFactory, policy: policy);
    }

    public static Task<OnCallEmailSnapshot?> GetOriginalSnapshotAsync(TemplateDbContext db, Guid incidentId,
        CancellationToken cancellationToken, string channelType = "email") =>
        db.OnCallEmailSnapshots.AsNoTracking().Include(snapshot => snapshot.Recipients)
            .Where(snapshot => snapshot.Delivery.IncidentId == incidentId && snapshot.ChannelType == channelType)
            .OrderBy(snapshot => snapshot.Delivery.CreatedAtUtc).ThenBy(snapshot => snapshot.DeliveryId)
            .FirstOrDefaultAsync(cancellationToken);

    public static async Task CreateEventAsync(TemplateDbContext db, IncidentTimelineEntry entry, CancellationToken cancellationToken,
        IStringLocalizer? localizer = null, IStringLocalizerFactory? localizerFactory = null, IncidentSeverityPolicy? policy = null)
    {
        localizer ??= localizerFactory?.Create(typeof(OnCallEmailQueue));
        var original = await GetOriginalSnapshotAsync(db, entry.Incident.Id, cancellationToken);
        var delivery = new PushDelivery
        {
            IncidentEvent = entry, IncidentEventId = entry.Id, CreatedAtUtc = entry.CreatedAtUtc
        };
        if (original == null)
        {
            // Historical incidents without a captured roster must never notify today's OCE instead.
            var group = await db.SourceApplications.AsNoTracking().Where(application => application.Id == entry.Incident.ApplicationId)
                .Select(application => application.OnCallGroup).SingleOrDefaultAsync(cancellationToken);
            if (group == null) return;
            delivery.OnCallEmail = new OnCallEmailSnapshot
            {
                GroupId = group.Id, GroupName = group.Name,
                NotificationAtUtc = DateTime.SpecifyKind(entry.Incident.OccurredAtUtc, DateTimeKind.Utc),
                ValidationError = localizer is null ? "The original incident OCE snapshot is unavailable; email was not sent to the current OCE."
                    : localizer["The original incident OCE snapshot is unavailable; email was not sent to the current OCE."].Value
            };
        }
        else
        {
            delivery.OnCallEmail = new OnCallEmailSnapshot
            {
                GroupId = original.GroupId, GroupName = original.GroupName, ShiftId = original.ShiftId,
                StartsAtUtc = original.StartsAtUtc, EndsAtUtc = original.EndsAtUtc,
                NotificationAtUtc = original.NotificationAtUtc, CcRecipients = original.CcRecipients,
                IsFallback = original.IsFallback,
                ValidationError = original.ValidationError,
                Recipients = original.Recipients.Select(person => new OnCallEmailRecipient
                {
                    UserId = person.UserId, DisplayName = person.DisplayName, Email = person.Email
                }).ToList()
            };
        }
        if (original != null)
        {
            // CC is team configuration, independent of the incident's original shift.
            // Capture the current configuration for this delivery; retries retain it.
            var group = await db.OnCallGroups.AsNoTracking().Where(item => item.Id == original.GroupId)
                .Select(item => new { item.EmailCcRecipients }).SingleOrDefaultAsync(cancellationToken);
            // A corrected CC configuration can recover later notifications. Invalid or missing
            // original OCE addresses remain frozen and cannot be replaced by today's roster.
            if (group != null && original.Recipients.Count > 0 && original.Recipients.All(person =>
                    EmailChannelAdapter.TryParseRecipient(person.Email, out _, out _)))
                delivery.OnCallEmail!.ValidationError = null;
            var ccSource = group == null ? original.CcRecipients : group.EmailCcRecipients;
            if (!EmailChannelAdapter.TryParseCcRecipients(ccSource, out var cc, out _,
                    localizer: localizerFactory?.Create(typeof(EmailChannelAdapter))))
            {
                delivery.OnCallEmail!.ValidationError ??= localizer is null ? "On-call group CC email configuration is invalid."
                    : localizer["On-call group CC email configuration is invalid."].Value;
            }
            var to = original.Recipients.Select(person => person.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);
            delivery.OnCallEmail!.CcRecipients = string.Join('\n', cc.Where(address => !to.Contains(address)));
        }
        await AddDeliveryAsync(db, delivery, cancellationToken, policy);
    }

    public static async Task CreateSmsEventAsync(TemplateDbContext db, IncidentTimelineEntry entry, CancellationToken cancellationToken,
        IStringLocalizer? localizer = null, IStringLocalizerFactory? localizerFactory = null, IncidentSeverityPolicy? policy = null)
    {
        localizer ??= localizerFactory?.Create(typeof(OnCallEmailQueue));
        var original = await GetOriginalSnapshotAsync(db, entry.Incident.Id, cancellationToken, "sms");
        var delivery = new PushDelivery
        {
            IncidentEvent = entry, IncidentEventId = entry.Id, CreatedAtUtc = entry.CreatedAtUtc
        };
        if (original == null)
        {
            var group = await db.SourceApplications.AsNoTracking()
                .Where(application => application.Id == entry.Incident.ApplicationId)
                .Select(application => application.OnCallGroup).SingleOrDefaultAsync(cancellationToken);
            if (group == null || !group.SmsNotificationsEnabled) return;
            delivery.OnCallEmail = new OnCallEmailSnapshot
            {
                ChannelType = "sms",
                GroupId = group.Id, GroupName = group.Name,
                NotificationAtUtc = DateTime.SpecifyKind(entry.Incident.OccurredAtUtc, DateTimeKind.Utc),
                ValidationError = localizer is null ? "The original incident OCE SMS snapshot is unavailable; SMS was not sent to the current OCE."
                    : localizer["The original incident OCE SMS snapshot is unavailable; SMS was not sent to the current OCE."].Value
            };
        }
        else
        {
            // Keep the original OCE roster (UserIds), but resolve each engineer's latest bound phone number
            // so number changes, bindings, or unbindings take effect for subsequent lifecycle updates.
            var recipientIds = original.Recipients.Select(person => person.UserId).Distinct(StringComparer.Ordinal).ToList();
            var currentPhones = recipientIds.Count == 0
                ? new Dictionary<string, string?>(StringComparer.Ordinal)
                : await db.Users.AsNoTracking()
                    .Where(user => recipientIds.Contains(user.Id))
                    .ToDictionaryAsync(user => user.Id, user => user.PhoneNumber, StringComparer.Ordinal, cancellationToken);

            var smsRecipients = original.Recipients.Select(person =>
            {
                var rawPhone = currentPhones.GetValueOrDefault(person.UserId);
                var valid = SmsChannelAdapter.TryNormalizePhoneNumber(rawPhone, out var normalized, out _);
                return new OnCallEmailRecipient
                {
                    UserId = person.UserId,
                    DisplayName = person.DisplayName,
                    Email = person.Email,
                    PhoneNumber = valid ? normalized : null
                };
            }).ToList();

            string? smsError;
            if (original.Recipients.Count == 0)
            {
                smsError = original.ValidationError;
            }
            else if (!smsRecipients.Any(r => r.PhoneNumber != null))
            {
                smsError = localizer is null
                    ? "Current OCE lacks a valid bound phone number; on-call SMS not sent."
                    : localizer["Current OCE lacks a valid bound phone number; on-call SMS not sent."].Value;
            }
            else
            {
                smsError = null;
            }

            delivery.OnCallEmail = new OnCallEmailSnapshot
            {
                ChannelType = "sms",
                GroupId = original.GroupId, GroupName = original.GroupName, ShiftId = original.ShiftId,
                StartsAtUtc = original.StartsAtUtc, EndsAtUtc = original.EndsAtUtc,
                NotificationAtUtc = original.NotificationAtUtc,
                IsFallback = original.IsFallback,
                ValidationError = smsError,
                Recipients = smsRecipients
            };
        }
        await AddDeliveryAsync(db, delivery, cancellationToken, policy);
    }

    public static async Task CreateVoiceEventAsync(TemplateDbContext db, IncidentTimelineEntry entry, CancellationToken cancellationToken,
        IStringLocalizer? localizer = null, IStringLocalizerFactory? localizerFactory = null, IncidentSeverityPolicy? policy = null)
    {
        localizer ??= localizerFactory?.Create(typeof(OnCallEmailQueue));
        var original = await GetOriginalSnapshotAsync(db, entry.Incident.Id, cancellationToken, "voice");
        var delivery = new PushDelivery
        {
            IncidentEvent = entry, IncidentEventId = entry.Id, CreatedAtUtc = entry.CreatedAtUtc
        };
        if (original == null)
        {
            var group = await db.SourceApplications.AsNoTracking()
                .Where(application => application.Id == entry.Incident.ApplicationId)
                .Select(application => application.OnCallGroup).SingleOrDefaultAsync(cancellationToken);
            if (group == null || !group.VoiceNotificationsEnabled) return;
            delivery.OnCallEmail = new OnCallEmailSnapshot
            {
                ChannelType = "voice",
                GroupId = group.Id, GroupName = group.Name,
                NotificationAtUtc = DateTime.SpecifyKind(entry.Incident.OccurredAtUtc, DateTimeKind.Utc),
                ValidationError = localizer is null ? "The original incident OCE phone call snapshot is unavailable; phone call was not placed to the current OCE."
                    : localizer["The original incident OCE phone call snapshot is unavailable; phone call was not placed to the current OCE."].Value
            };
        }
        else
        {
            // Keep the original OCE roster (UserIds), but resolve each engineer's latest bound phone number
            // so number changes, bindings, or unbindings take effect for subsequent lifecycle updates.
            var recipientIds = original.Recipients.Select(person => person.UserId).Distinct(StringComparer.Ordinal).ToList();
            var currentPhones = recipientIds.Count == 0
                ? new Dictionary<string, string?>(StringComparer.Ordinal)
                : await db.Users.AsNoTracking()
                    .Where(user => recipientIds.Contains(user.Id))
                    .ToDictionaryAsync(user => user.Id, user => user.PhoneNumber, StringComparer.Ordinal, cancellationToken);

            var voiceRecipients = original.Recipients.Select(person =>
            {
                var rawPhone = currentPhones.GetValueOrDefault(person.UserId);
                var valid = SmsChannelAdapter.TryNormalizePhoneNumber(rawPhone, out var normalized, out _);
                return new OnCallEmailRecipient
                {
                    UserId = person.UserId,
                    DisplayName = person.DisplayName,
                    Email = person.Email,
                    PhoneNumber = valid ? normalized : null
                };
            }).ToList();

            string? voiceError;
            if (original.Recipients.Count == 0)
            {
                voiceError = original.ValidationError;
            }
            else if (!voiceRecipients.Any(r => r.PhoneNumber != null))
            {
                voiceError = localizer is null
                    ? "Current OCE lacks a valid bound phone number; on-call phone call not placed."
                    : localizer["Current OCE lacks a valid bound phone number; on-call phone call not placed."].Value;
            }
            else
            {
                voiceError = null;
            }

            delivery.OnCallEmail = new OnCallEmailSnapshot
            {
                ChannelType = "voice",
                GroupId = original.GroupId, GroupName = original.GroupName, ShiftId = original.ShiftId,
                StartsAtUtc = original.StartsAtUtc, EndsAtUtc = original.EndsAtUtc,
                NotificationAtUtc = original.NotificationAtUtc,
                IsFallback = original.IsFallback,
                ValidationError = voiceError,
                Recipients = voiceRecipients
            };
        }
        await AddDeliveryAsync(db, delivery, cancellationToken, policy);
    }

    private static async Task CreateAsync(TemplateDbContext db, Guid applicationId, PushDelivery delivery, DateTime atUtc, CancellationToken cancellationToken, IStringLocalizer? localizer = null, IStringLocalizerFactory? localizerFactory = null, IncidentSeverityPolicy? policy = null)
    {
        var group = await db.SourceApplications.AsNoTracking().Where(application => application.Id == applicationId)
            .Select(application => application.OnCallGroup).SingleOrDefaultAsync(cancellationToken);
        if (group == null) return;
        var oce = await new OnCallOceService(db, localizer: localizerFactory == null ? null : new StringLocalizer<OnCallOceService>(localizerFactory)).QueryAsync(group.Id, atUtc, cancellationToken);
        // Keep recipient history independent of mutable users and shifts, including retries.
        var snapshot = new OnCallEmailSnapshot
        {
            GroupId = group.Id, GroupName = group.Name, ShiftId = oce.ShiftId,
            StartsAtUtc = oce.StartsAtUtc, EndsAtUtc = oce.EndsAtUtc, NotificationAtUtc = atUtc,
            ValidationError = oce.Error,
            IsFallback = oce.IsFallback,
            Recipients = oce.Engineers.Select(engineer => new OnCallEmailRecipient
            {
                UserId = engineer.UserId, DisplayName = engineer.DisplayName, Email = engineer.Email
            }).ToList()
        };
        if (!EmailChannelAdapter.TryParseCcRecipients(group.EmailCcRecipients, out var cc, out _, localizer: localizerFactory?.Create(typeof(EmailChannelAdapter))))
        {
            snapshot.ValidationError ??= (localizer is null ? "On-call group CC email configuration is invalid." : localizer["On-call group CC email configuration is invalid."].Value);
            cc.Clear();
        }
        var to = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var engineer in snapshot.Recipients)
        {
            if (!EmailChannelAdapter.TryParseRecipient(engineer.Email, out var email, out _, localizer: localizerFactory?.Create(typeof(EmailChannelAdapter))))
            {
                engineer.Email = null;
                snapshot.ValidationError ??= (localizer is null ? "Current OCE lacks a valid system registered email; on-call email not sent." : localizer["Current OCE lacks a valid system registered email; on-call email not sent."].Value);
            }
            else
            {
                engineer.Email = email;
                to.Add(email);
            }
        }
        snapshot.CcRecipients = string.Join('\n', cc.Where(address => !to.Contains(address)));
        delivery.CreatedAtUtc = delivery.Incident?.ReceivedAtUtc ?? atUtc;
        delivery.OnCallEmail = snapshot;
        policy ??= await new SeverityPolicyStore(db).LoadAsync(cancellationToken);
        await AddDeliveryAsync(db, delivery, cancellationToken, policy);

        if (group.SmsNotificationsEnabled)
        {
            var smsRecipients = oce.Engineers.Select(engineer =>
            {
                var valid = SmsChannelAdapter.TryNormalizePhoneNumber(engineer.PhoneNumber, out var normalized, out _);
                return new OnCallEmailRecipient
                {
                    UserId = engineer.UserId,
                    DisplayName = engineer.DisplayName,
                    Email = engineer.Email,
                    PhoneNumber = valid ? normalized : null
                };
            }).ToList();

            var smsError = oce.Error;
            if (smsError == null && !smsRecipients.Any(r => r.PhoneNumber != null))
            {
                smsError = localizer is null
                    ? "Current OCE lacks a valid bound phone number; on-call SMS not sent."
                    : localizer["Current OCE lacks a valid bound phone number; on-call SMS not sent."].Value;
            }

            var smsDelivery = new PushDelivery
            {
                Incident = delivery.Incident,
                IncidentId = delivery.IncidentId,
                CreatedAtUtc = delivery.CreatedAtUtc,
                OnCallEmail = new OnCallEmailSnapshot
                {
                    ChannelType = "sms",
                    GroupId = group.Id,
                    GroupName = group.Name,
                    ShiftId = oce.ShiftId,
                    StartsAtUtc = oce.StartsAtUtc,
                    EndsAtUtc = oce.EndsAtUtc,
                    NotificationAtUtc = atUtc,
                    IsFallback = oce.IsFallback,
                    ValidationError = smsError,
                    Recipients = smsRecipients
                }
            };
            await AddDeliveryAsync(db, smsDelivery, cancellationToken, policy);
        }

        if (group.VoiceNotificationsEnabled)
        {
            var voiceRecipients = oce.Engineers.Select(engineer =>
            {
                var valid = SmsChannelAdapter.TryNormalizePhoneNumber(engineer.PhoneNumber, out var normalized, out _);
                return new OnCallEmailRecipient
                {
                    UserId = engineer.UserId,
                    DisplayName = engineer.DisplayName,
                    Email = engineer.Email,
                    PhoneNumber = valid ? normalized : null
                };
            }).ToList();

            var voiceError = oce.Error;
            if (voiceError == null && !voiceRecipients.Any(r => r.PhoneNumber != null))
            {
                voiceError = localizer is null
                    ? "Current OCE lacks a valid bound phone number; on-call phone call not placed."
                    : localizer["Current OCE lacks a valid bound phone number; on-call phone call not placed."].Value;
            }

            var voiceDelivery = new PushDelivery
            {
                Incident = delivery.Incident,
                IncidentId = delivery.IncidentId,
                CreatedAtUtc = delivery.CreatedAtUtc,
                OnCallEmail = new OnCallEmailSnapshot
                {
                    ChannelType = "voice",
                    GroupId = group.Id,
                    GroupName = group.Name,
                    ShiftId = oce.ShiftId,
                    StartsAtUtc = oce.StartsAtUtc,
                    EndsAtUtc = oce.EndsAtUtc,
                    NotificationAtUtc = atUtc,
                    IsFallback = oce.IsFallback,
                    ValidationError = voiceError,
                    Recipients = voiceRecipients
                }
            };
            await AddDeliveryAsync(db, voiceDelivery, cancellationToken, policy);
        }
    }

    private static async Task AddDeliveryAsync(TemplateDbContext db, PushDelivery delivery, CancellationToken cancellationToken, IncidentSeverityPolicy? policy = null)
    {
        policy ??= await new SeverityPolicyStore(db).LoadAsync(cancellationToken);
        if (!policy.Allows(delivery))
        {
            // Keep the original OCE snapshot for a possible escalation, without sending mail.
            delivery.Status = PushDelivery.Suppressed;
            delivery.CompletedAtUtc = DateTime.UtcNow;
        }
        else if (delivery.OnCallEmail?.ValidationError is { } error)
        {
            delivery.Status = PushDelivery.Failed;
            delivery.Error = error;
            delivery.CompletedAtUtc = DateTime.UtcNow;
        }
        db.PushDeliveries.Add(delivery);
    }
}
