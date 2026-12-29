using System.Globalization;
using Aiursoft.AlertCenter.Configuration;
using Microsoft.Extensions.Options;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.AlertCenter.SDK.Models;
using System.Net.Mail;
using System.Security.Claims;
using Aiursoft.AlertCenter.Authorization;
using Aiursoft.AlertCenter.Controllers;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.AlertCenter.Tests;

public partial class PushCenterTests
{
    private async Task<OnCallGroup> OnCallTeam(SourceApplication application, string? secondEmail = "bob@example.com")
    {
        _db.Users.AddRange(
            new User { Id = "oce-alice", UserName = "alice", DisplayName = "Alice", Email = "alice@example.com" },
            new User { Id = "oce-bob", UserName = "bob", DisplayName = "Bob", Email = secondEmail },
            new User { Id = "off-duty", UserName = "off-duty", DisplayName = "Off duty", Email = "off@example.com" });
        var group = new OnCallGroup
        {
            Name = "Production OCE", TimeZoneId = "Asia/Shanghai",
            EmailCcRecipients = "team@example.com; ALICE@example.com\nTEAM@example.com",
            Members = [new OnCallGroupMember { UserId = "oce-alice", RotationOrder = 0 },
                new OnCallGroupMember { UserId = "oce-bob", RotationOrder = 1 },
                new OnCallGroupMember { UserId = "off-duty", RotationOrder = 2 }]
        };
        _db.OnCallShifts.Add(new OnCallShift
        {
            Group = group, StartsAtUtc = DateTime.UtcNow.AddHours(-1), EndsAtUtc = DateTime.UtcNow.AddHours(7),
            Members = [new OnCallShiftMember { UserId = "oce-alice" }, new OnCallShiftMember { UserId = "oce-bob" }]
        });
        application.OnCallGroup = group;
        await _db.SaveChangesAsync();
        return group;
    }

    private Task<PushDelivery> BuiltInDelivery() => _db.PushDeliveries.Include(delivery => delivery.OnCallEmail)
        .ThenInclude(snapshot => snapshot!.Recipients).SingleAsync(delivery => delivery.OnCallEmail != null);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MissingCoverageQueuesFallbackSnapshotAndRetainsOriginalRecipientsForLaterEvents(bool emptyShift)
    {
        var application = await Application();
        var group = await OnCallTeam(application);
        group.FallbackRecipients.Add(new() { UserId = "off-duty" });
        var shift = await _db.OnCallShifts.Include(item => item.Members).SingleAsync();
        if (emptyShift) _db.OnCallShiftMembers.RemoveRange(shift.Members);
        else shift.EndsAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();
        await Report(application, Guid.NewGuid());
        var delivery = await BuiltInDelivery();
        Assert.IsTrue(delivery.OnCallEmail!.IsFallback);
        Assert.IsNull(delivery.OnCallEmail.ValidationError);
        Assert.AreEqual("off-duty", delivery.OnCallEmail.Recipients.Single().UserId);
        await _processor.ProcessAsync(delivery.Id, default);
        Assert.AreEqual("off@example.com", _email.Messages.Single().Recipients.Single());
        group.FallbackRecipients.Clear();
        var incident = await _db.Incidents.SingleAsync();
        var entry = new IncidentTimelineEntry { Incident = incident, Type = IncidentTimelineEntry.Resolved };
        await OnCallEmailQueue.CreateEventAsync(_db, entry, default);
        await _db.SaveChangesAsync();
        var later = await _db.PushDeliveries.Include(item => item.OnCallEmail).ThenInclude(snapshot => snapshot!.Recipients)
            .SingleAsync(item => item.IncidentEventId == entry.Id);
        Assert.IsTrue(later.OnCallEmail!.IsFallback);
        Assert.AreEqual("off-duty", later.OnCallEmail.Recipients.Single().UserId);
    }

    [TestMethod]
    public async Task HandoverSummaryUsesExistingDeliveryProcessorAndStableNotificationId()
    {
        var application = await Application();
        var group = await OnCallTeam(application);
        var now = DateTime.UtcNow;
        _db.ApplicationUserAccesses.AddRange(
            new ApplicationUserAccess { ApplicationId = application.Id, UserId = "oce-alice", CanViewIncidents = true },
            new ApplicationUserAccess { ApplicationId = application.Id, UserId = "oce-bob", CanViewIncidents = true });
        var incident = new Incident { ApplicationId = application.Id, Title = "Open outage", Level = "sev1", Status = Incident.Mitigated };
        _db.Incidents.Add(incident);
        await _db.SaveChangesAsync();
        await OnCallMaintenanceWorker.MaintainGroupAsync(_db, TestLocalization.For<OnCallScheduleGenerator>(),
            TestLocalization.For<OnCallMaintenanceWorker>(), "https://example.com", group.Id, now, default);
        var deliveries = await _db.PushDeliveries.Where(delivery => delivery.OnCallEmail!.HandoverKey != null).ToListAsync();
        Assert.AreEqual(2, deliveries.Count);
        foreach (var delivery in deliveries) await _processor.ProcessAsync(delivery.Id, default);
        Assert.AreEqual(2, _email.Messages.Count);
        Assert.IsTrue(_email.Messages.All(message => message.Subject.StartsWith("📋 [AlertCenter] ", StringComparison.Ordinal) &&
            message.Subject.Contains("Unresolved incident handover") &&
            message.Body.Contains("1 total (SEV1 1), 1 unacknowledged") &&
            message.Body.Contains($"/Incidents?ApplicationId={application.Id}") &&
            !message.Body.Contains("Open outage") && !message.Body.Contains("/Incidents/Details/") &&
            message.HtmlBody != null &&
            message.HtmlBody.Contains("<!doctype html>") &&
            message.HtmlBody.Contains($"href=\"https://alertcenter.aiursoft.com/Incidents?ApplicationId={application.Id}\"") &&
            !message.HtmlBody.Contains("Open outage") && !message.HtmlBody.Contains("/Incidents/Details/")));
        CollectionAssert.AreEquivalent(deliveries.Select(delivery => delivery.Id).ToArray(), _email.Messages.Select(message => message.NotificationId).ToArray());
        await OnCallMaintenanceWorker.MaintainGroupAsync(_db, TestLocalization.For<OnCallScheduleGenerator>(),
            TestLocalization.For<OnCallMaintenanceWorker>(), "https://example.com", group.Id, now, default);
        Assert.AreEqual(2, await _db.PushDeliveries.CountAsync());
        Assert.IsTrue(await _db.PushDeliveries.AllAsync(delivery => delivery.Status == PushDelivery.Succeeded));
    }

    [TestMethod]
    public async Task SilentIncidentKeepsRosterAndOnlyEscalationStartsNotifications()
    {
        var application = await Application();
        await OnCallTeam(application);
        var email = await Channel("email");
        await BindAllLevels(application.Id, email.Id);
        // Even a historical opt-in cannot override the silent severity policy.
        var binding = await _db.ApplicationPushChannels.SingleAsync();
        binding.ReceiveSev4 = true;
        await _db.SaveChangesAsync();
        await Report(application, Guid.NewGuid(), "sev4");
        var incident = await _db.Incidents.SingleAsync();
        var original = await BuiltInDelivery();
        Assert.AreEqual(PushDelivery.Suppressed, original.Status);
        Assert.AreEqual(1, await _db.PushDeliveries.CountAsync());
        foreach (var action in new[] { IncidentTimelineEntry.Mitigated, IncidentTimelineEntry.Resolved, IncidentTimelineEntry.Reopened })
        {
            var entry = new IncidentTimelineEntry { Incident = incident, Type = action, NewLevel = "sev4" };
            await QueuedIncidentDispatcher.DispatchEmailEventAsync(_db, entry, default, TestLocalization.Factory);
        }
        await _db.SaveChangesAsync();
        Assert.AreEqual(1, await _db.PushDeliveries.CountAsync());
        Assert.AreEqual(0, _email.Messages.Count);

        var shift = await _db.OnCallShifts.Include(item => item.Members).SingleAsync();
        shift.Members.Clear();
        shift.Members.Add(new OnCallShiftMember { UserId = "off-duty" });
        incident.Level = "sev3";
        var escalation = new IncidentTimelineEntry
        {
            Incident = incident, Type = IncidentTimelineEntry.LevelChanged,
            PreviousLevel = "sev4", NewLevel = "sev3"
        };
        _db.IncidentTimelineEntries.Add(escalation);
        await QueuedIncidentDispatcher.DispatchEmailEventAsync(_db, escalation, default, TestLocalization.Factory);
        await _db.SaveChangesAsync();
        var deliveries = await _db.PushDeliveries.Where(item => item.Status == PushDelivery.Pending).ToListAsync();
        Assert.AreEqual(2, deliveries.Count);
        foreach (var delivery in deliveries) await _processor.ProcessAsync(delivery.Id, default);
        Assert.AreEqual(2, _email.Messages.Count);
        var onCall = _email.Messages.Single(item => item.ChannelId == null);
        CollectionAssert.AreEquivalent(new[] { "alice@example.com", "bob@example.com" }, onCall.Recipients.ToArray());
        Assert.DoesNotContain("off@example.com", onCall.Recipients);
        Assert.AreEqual(PushDelivery.Suppressed, original.Status);
    }

    [TestMethod]
    [DataRow("email")]
    [DataRow("webhook")]
    [DataRow("inapp")]
    public async Task PendingDeliveriesCannotNotifyAfterAnIncidentBecomesSilent(string type)
    {
        var application = await Application();
        var channel = await Channel(type);
        await BindAllLevels(application.Id, channel.Id);
        await Report(application, Guid.NewGuid());
        var incident = await _db.Incidents.SingleAsync();
        var delivery = await _db.PushDeliveries.SingleAsync();
        incident.Level = "sev4";
        await _db.SaveChangesAsync();
        await _processor.ProcessAsync(delivery.Id, default);
        Assert.AreEqual(PushDelivery.Suppressed, delivery.Status);
        Assert.AreEqual(0, _email.Messages.Count);
        Assert.AreEqual(0, _http.Requests.Count);
        Assert.AreEqual(0, await _db.InAppNotifications.CountAsync());
    }

    [TestMethod]
    [DataRow("sev0")]
    [DataRow("sev1")]
    [DataRow("sev2")]
    [DataRow("sev3")]
    [DataRow("sev4")]
    public async Task SeverityControlsOceEmailWithoutLosingOriginalRoster(string level)
    {
        var application = await Application();
        var group = await OnCallTeam(application);
        var reportId = Guid.NewGuid();
        Assert.AreEqual(Code.JobDone, ((CreateIncidentResponse)((JsonResult)await Report(application, reportId, level)).Value!).Code);
        var delivery = await BuiltInDelivery();
        var snapshot = delivery.OnCallEmail!;
        Assert.IsNull(delivery.ChannelId);
        Assert.AreEqual(group.Id, snapshot.GroupId);
        Assert.AreEqual("Production OCE", snapshot.GroupName);
        Assert.AreEqual("team@example.com", snapshot.CcRecipients);
        Assert.AreEqual((await _db.Incidents.SingleAsync()).OccurredAtUtc, snapshot.NotificationAtUtc);
        Assert.AreEqual((await _db.OnCallShifts.SingleAsync()).Id, snapshot.ShiftId);
        CollectionAssert.AreEquivalent(new[] { "oce-alice", "oce-bob" }, snapshot.Recipients.Select(recipient => recipient.UserId).ToArray());
        Assert.AreEqual(0, await _db.PushChannels.CountAsync());
        Assert.AreEqual(0, await _db.ApplicationPushChannels.CountAsync());
        Assert.AreEqual(0, await _db.InAppNotifications.CountAsync());
        Assert.AreEqual(Code.NoActionTaken, ((CreateIncidentResponse)((JsonResult)await Report(application, reportId, level)).Value!).Code);
        Assert.AreEqual(1, await _db.PushDeliveries.CountAsync());
        await _processor.ProcessAsync(delivery.Id, default);
        await _processor.ProcessAsync(delivery.Id, default);
        if (level == "sev4")
        {
            Assert.AreEqual(0, _email.Messages.Count);
            Assert.AreEqual(PushDelivery.Suppressed, (await BuiltInDelivery()).Status);
            Assert.AreEqual(0, (await BuiltInDelivery()).Attempts);
            return;
        }
        var sent = _email.Messages.Single();
        Assert.Contains("#b42318", sent.HtmlBody!);
        Assert.DoesNotContain("#175cd3", sent.HtmlBody!);
        CollectionAssert.AreEquivalent(new[] { "alice@example.com", "bob@example.com" }, sent.Recipients.ToArray());
        CollectionAssert.AreEqual(new[] { "team@example.com" }, sent.CcRecipients.ToArray());
        Assert.AreEqual(PushDelivery.Succeeded, (await BuiltInDelivery()).Status);
        Assert.AreEqual(1, (await BuiltInDelivery()).Attempts);
    }

    [TestMethod]
    public async Task DelayedReportUsesOccurrenceRosterAndLifecycleRetainsItAfterChanges()
    {
        var application = await Application();
        await OnCallTeam(application);
        var incident = new Incident
        {
            ApplicationId = application.Id, Title = "Delayed report",
            OccurredAtUtc = DateTime.UtcNow.AddHours(-2), ReceivedAtUtc = DateTime.UtcNow
        };
        var current = await _db.OnCallShifts.SingleAsync();
        _db.OnCallShifts.Add(new OnCallShift
        {
            GroupId = current.GroupId, StartsAtUtc = incident.OccurredAtUtc.AddHours(-1),
            EndsAtUtc = current.StartsAtUtc, Members = [new OnCallShiftMember { UserId = "off-duty" }]
        });
        _db.Incidents.Add(incident);
        await _db.SaveChangesAsync();
        await new QueuedIncidentDispatcher(_db, TestLocalization.Factory).DispatchAsync(incident);
        await _db.SaveChangesAsync();
        var original = (await BuiltInDelivery()).OnCallEmail!;
        Assert.AreEqual("off-duty", original.Recipients.Single().UserId);
        Assert.AreEqual(incident.OccurredAtUtc, original.NotificationAtUtc);
        Assert.AreEqual(incident.ReceivedAtUtc, original.Delivery.CreatedAtUtc);
        (await _db.SourceApplications.SingleAsync()).OnCallGroupId = null;
        (await _db.Users.SingleAsync(user => user.Id == "off-duty")).Email = "changed@example.com";
        (await _db.OnCallGroups.SingleAsync()).EmailCcRecipients = "changed-cc@example.com";
        _db.OnCallShifts.RemoveRange(await _db.OnCallShifts.ToListAsync());
        await _db.SaveChangesAsync();
        Assert.AreEqual(200, (await IncidentWorkflowService.ResolveForApplicationAsync(_db,
            application.Id, incident.Id, incident.Version, "Recovered", default)).StatusCode);
        var later = await _db.PushDeliveries.Include(delivery => delivery.OnCallEmail).ThenInclude(snapshot => snapshot!.Recipients)
            .SingleAsync(delivery => delivery.IncidentEventId != null);
        Assert.AreEqual("off@example.com", later.OnCallEmail!.Recipients.Single().Email);
        Assert.AreEqual("changed-cc@example.com", later.OnCallEmail.CcRecipients);
        (await _db.OnCallGroups.SingleAsync()).EmailCcRecipients = "edited-after-queue@example.com";
        await _db.SaveChangesAsync();
        Assert.AreEqual(original.ShiftId, later.OnCallEmail.ShiftId);
        await _processor.ProcessAsync(later.Id, default);
        CollectionAssert.AreEqual(new[] { "off@example.com" }, _email.Messages.Single().Recipients.ToArray());
        Assert.Contains(incident.OccurredAtUtc.ToString("O", CultureInfo.InvariantCulture), _email.Messages.Single().Body);
        CollectionAssert.AreEqual(new[] { "changed-cc@example.com" }, _email.Messages.Single().CcRecipients.ToArray());
        Assert.IsNull((await _db.SourceApplications.SingleAsync()).OnCallGroupId);
    }

    [TestMethod]
    [DataRow("cc")]
    [DataRow("original-to")]
    [DataRow("deleted-cc-team")]
    public async Task CorrectedCcRecoversLaterEmailWithoutReplacingInvalidOriginalOce(string scenario)
    {
        var application = await Application();
        var group = await OnCallTeam(application, scenario == "original-to" ? "not-an-email" : "bob@example.com");
        if (scenario != "original-to")
        {
            group.EmailCcRecipients = "invalid-cc";
            await _db.SaveChangesAsync();
        }
        await Report(application, Guid.NewGuid());
        var original = await BuiltInDelivery();
        Assert.AreEqual(PushDelivery.Failed, original.Status);
        (await _db.OnCallGroups.SingleAsync()).EmailCcRecipients = "fixed-cc@example.com";
        (await _db.Users.SingleAsync(user => user.Id == "oce-bob")).Email = "new-profile@example.com";
        await _db.SaveChangesAsync();
        if (scenario == "deleted-cc-team")
        {
            (await _db.SourceApplications.SingleAsync()).OnCallGroupId = null;
            await _db.SaveChangesAsync();
            _db.OnCallGroups.Remove(await _db.OnCallGroups.SingleAsync());
            await _db.SaveChangesAsync();
        }
        var incident = await _db.Incidents.SingleAsync();
        Assert.AreEqual(200, (await IncidentWorkflowService.ResolveForApplicationAsync(_db,
            application.Id, incident.Id, incident.Version, "Recovered", default)).StatusCode);
        var later = await _db.PushDeliveries.Include(delivery => delivery.OnCallEmail).ThenInclude(snapshot => snapshot!.Recipients)
            .SingleAsync(delivery => delivery.IncidentEventId != null);
        if (scenario == "cc")
        {
            Assert.IsNull(later.OnCallEmail!.ValidationError);
            await _processor.ProcessAsync(later.Id, default);
            Assert.AreEqual(PushDelivery.Succeeded, later.Status);
            CollectionAssert.AreEquivalent(new[] { "alice@example.com", "bob@example.com" }, _email.Messages.Single().Recipients.ToArray());
            CollectionAssert.AreEqual(new[] { "fixed-cc@example.com" }, _email.Messages.Single().CcRecipients.ToArray());
        }
        else
        {
            Assert.AreEqual(PushDelivery.Failed, later.Status);
            await _processor.ProcessAsync(later.Id, default);
            Assert.AreEqual(0, _email.Messages.Count);
        }
        Assert.AreEqual(PushDelivery.Failed, original.Status);
    }

    [TestMethod]
    public async Task CustomWebhookInAppAndEmailFanOutRemainsAdditiveAndIndependent()
    {
        await AddAdministrators();
        var application = await Application();
        await OnCallTeam(application);
        var webhook = await Channel();
        var inbox = await Channel("inapp");
        var extraEmail = await Channel("email");
        var disabled = await Channel(enabled: false);
        await BindAllLevels(application.Id, webhook.Id, inbox.Id, extraEmail.Id, disabled.Id);
        await Report(application, Guid.NewGuid());
        Assert.AreEqual(4, await _db.PushDeliveries.CountAsync());
        _http.ThrowNetworkError = true;
        foreach (var id in await _db.PushDeliveries.Select(delivery => delivery.Id).ToListAsync())
            await _processor.ProcessAsync(id, default);
        Assert.AreEqual(PushDelivery.Succeeded, (await BuiltInDelivery()).Status);
        Assert.AreEqual(PushDelivery.Failed, (await _db.PushDeliveries.SingleAsync(delivery => delivery.ChannelId == webhook.Id)).Status);
        Assert.AreEqual(2, _email.Messages.Count);
        Assert.AreEqual(2, await _db.InAppNotifications.CountAsync());
        await BindAllLevels(application.Id);
        await Report(application, Guid.NewGuid());
        Assert.AreEqual(2, await _db.OnCallEmailSnapshots.CountAsync());
        Assert.AreEqual(5, await _db.PushDeliveries.CountAsync());
    }

    [TestMethod]
    public async Task OceEmailRetryUsesOriginalRecipientsEvenAfterTeamScheduleAndProfileChanges()
    {
        var application = await Application();
        var group = await OnCallTeam(application);
        await Report(application, Guid.NewGuid());
        var id = (await BuiltInDelivery()).Id;
        var failureSender = new FailingEmailSender();
        var failing = new PushDeliveryProcessor(_db, [new EmailChannelAdapter(failureSender, localizer: TestLocalization.For<EmailChannelAdapter>(), options: Options.Create(new EmailSettings()))], NullLogger<PushDeliveryProcessor>.Instance, localizer: TestLocalization.For<PushDeliveryProcessor>());
        await failing.ProcessAsync(id, default);
        Assert.AreEqual(PushDelivery.Failed, (await BuiltInDelivery()).Status);
        Assert.AreEqual(1, failureSender.Attempts);
        _db.ChangeTracker.Clear();
        var shift = await _db.OnCallShifts.Include(item => item.Members).SingleAsync();
        _db.OnCallShiftMembers.RemoveRange(shift.Members);
        shift.Members = [new OnCallShiftMember { UserId = "off-duty" }];
        var storedGroup = await _db.OnCallGroups.SingleAsync();
        storedGroup.Name = "Renamed";
        storedGroup.EmailCcRecipients = "new-team@example.com";
        (await _db.Users.SingleAsync(user => user.Id == "oce-alice")).Email = "new-alice@example.com";
        (await _db.SourceApplications.SingleAsync()).OnCallGroupId = null;
        await _db.SaveChangesAsync();
        Assert.IsInstanceOfType<RedirectToActionResult>(await Controller().Retry(id));
        await _processor.ProcessAsync(id, default);
        _db.ChangeTracker.Clear();
        var delivery = await BuiltInDelivery();
        Assert.AreEqual(PushDelivery.Succeeded, delivery.Status, delivery.Error);
        Assert.AreEqual(2, delivery.Attempts);
        Assert.AreEqual(group.Id, delivery.OnCallEmail!.GroupId);
        Assert.AreEqual("Production OCE", delivery.OnCallEmail.GroupName);
        CollectionAssert.AreEquivalent(new[] { "alice@example.com", "bob@example.com" }, _email.Messages.Single().Recipients.ToArray());
        CollectionAssert.AreEqual(new[] { "team@example.com" }, _email.Messages.Single().CcRecipients.ToArray());
        _db.OnCallGroupMembers.RemoveRange(await _db.OnCallGroupMembers.Where(member => member.UserId.StartsWith("oce-")).ToListAsync());
        await _db.SaveChangesAsync();
        _db.Users.RemoveRange(await _db.Users.Where(user => user.Id.StartsWith("oce-")).ToListAsync());
        await _db.SaveChangesAsync();
        Assert.AreEqual(2, (await BuiltInDelivery()).OnCallEmail!.Recipients.Count);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("not-an-email")]
    public async Task MissingOceEmailRecordsFailureWithoutBlockingConfiguredCustomChannel(string? email)
    {
        var application = await Application();
        await OnCallTeam(application, email);
        var webhook = await Channel();
        await BindAllLevels(application.Id, webhook.Id);
        Assert.AreEqual(Code.JobDone, ((CreateIncidentResponse)((JsonResult)await Report(application, Guid.NewGuid())).Value!).Code);
        var builtIn = await BuiltInDelivery();
        Assert.AreEqual(PushDelivery.Failed, builtIn.Status);
        Assert.Contains("registered email", builtIn.Error!);
        Assert.AreEqual(0, builtIn.Attempts);
        await _processor.ProcessAsync(builtIn.Id, default);
        Assert.AreEqual(0, _email.Messages.Count);
        await _processor.ProcessAsync((await _db.PushDeliveries.SingleAsync(delivery => delivery.ChannelId == webhook.Id)).Id, default);
        Assert.AreEqual(1, _http.Requests.Count);
        Assert.IsInstanceOfType<ConflictObjectResult>(await Controller().Retry(builtIn.Id));
        Assert.IsNull(builtIn.OnCallEmail!.Recipients.Single(recipient => recipient.UserId == "oce-bob").Email);
    }

    [TestMethod]
    [DataRow("gap")]
    [DataRow("empty")]
    [DataRow("overlap")]
    [DataRow("invalid-cc")]
    public async Task InvalidScheduleOrCcCreatesExplicitNonRetryableDeliveryFailure(string scenario)
    {
        var application = await Application();
        await OnCallTeam(application);
        var shift = await _db.OnCallShifts.Include(item => item.Members).SingleAsync();
        if (scenario == "gap") shift.EndsAtUtc = DateTime.UtcNow.AddMinutes(-1);
        if (scenario == "empty") _db.OnCallShiftMembers.RemoveRange(shift.Members);
        if (scenario == "overlap") _db.OnCallShifts.Add(new OnCallShift
        {
            GroupId = shift.GroupId, StartsAtUtc = shift.StartsAtUtc.AddMinutes(1), EndsAtUtc = shift.EndsAtUtc,
            Members = [new OnCallShiftMember { UserId = "off-duty" }]
        });
        if (scenario == "invalid-cc") (await _db.OnCallGroups.SingleAsync()).EmailCcRecipients = "not-an-email";
        await _db.SaveChangesAsync();
        await Report(application, Guid.NewGuid());
        var failed = await BuiltInDelivery();
        if (scenario == "overlap")
        {
            Assert.AreEqual(PushDelivery.Pending, failed.Status);
            Assert.IsNull(failed.OnCallEmail!.ValidationError);
            CollectionAssert.AreEquivalent(new[] { "oce-alice", "oce-bob", "off-duty" },
                failed.OnCallEmail.Recipients.Select(person => person.UserId).ToArray());
            return;
        }
        Assert.AreEqual(PushDelivery.Failed, failed.Status);
        Assert.IsNotNull(failed.OnCallEmail!.ValidationError);
        Assert.IsNotNull(failed.CompletedAtUtc);
        Assert.IsInstanceOfType<ConflictObjectResult>(await Controller().Retry(failed.Id));
    }

    [TestMethod]
    public async Task SharedMailboxesAreDeduplicatedAndCcNeverRepeatsTo()
    {
        var application = await Application();
        await OnCallTeam(application, "ALICE@example.com");
        (await _db.OnCallGroups.SingleAsync()).EmailCcRecipients = "alice@example.com; ALICE@example.com";
        await _db.SaveChangesAsync();
        await Report(application, Guid.NewGuid());
        var delivery = await BuiltInDelivery();
        Assert.AreEqual(2, delivery.OnCallEmail!.Recipients.Count);
        await _processor.ProcessAsync(delivery.Id, default);
        Assert.AreEqual(1, _email.Messages.Single().Recipients.Count);
        Assert.AreEqual(0, _email.Messages.Single().CcRecipients.Count);
    }

    [TestMethod]
    public async Task AcknowledgementDoesNotSuppressNewIncidents()
    {
        var application = await Application();
        await OnCallTeam(application);
        await Report(application, Guid.NewGuid());
        var incident = await _db.Incidents.SingleAsync();
        incident.AcknowledgedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await Report(application, Guid.NewGuid());
        Assert.AreEqual(2, await _db.PushDeliveries.CountAsync());
        Assert.AreEqual(2, await _db.Incidents.CountAsync());
        await _processor.ProcessAsync((await _db.PushDeliveries.FirstAsync()).Id, default);
        Assert.AreEqual(1, _email.Messages.Count);
    }

    [TestMethod]
    public async Task BuiltInDeliveryAccessUsesApplicationGrantsWithoutCustomChannelGrant()
    {
        await AddAdministrators();
        var application = await Application();
        await OnCallTeam(application);
        await Report(application, Guid.NewGuid());
        var id = (await BuiltInDelivery()).Id;
        Assert.IsInstanceOfType<ForbidResult>(await Controller("ordinary-user", false).Delivery(id, default));
        _db.ApplicationUserAccesses.Add(new ApplicationUserAccess { CanViewIncidents = true, ApplicationId = application.Id, UserId = "ordinary-user" });
        await _db.SaveChangesAsync();
        Assert.IsInstanceOfType<ForbidResult>(await Controller("ordinary-user", false).Retry(id));
        (await _db.ApplicationUserAccesses.SingleAsync()).CanManageApplication = true;
        var failed = await BuiltInDelivery();
        failed.Status = PushDelivery.Failed;
        await _db.SaveChangesAsync();
        Assert.IsInstanceOfType<RedirectToActionResult>(await Controller("ordinary-user", false,
            new Claim(AppPermissions.Type, AppPermissionNames.CanManagePush)).Retry(id));
    }

    [TestMethod]
    public async Task DeletingCustomChannelDoesNotDeleteBuiltInMailHistory()
    {
        var application = await Application();
        await OnCallTeam(application);
        var custom = await Channel();
        await BindAllLevels(application.Id, custom.Id);
        await Report(application, Guid.NewGuid());
        Assert.IsInstanceOfType<RedirectToActionResult>(await Controller().Delete(custom.Id));
        Assert.AreEqual(1, await _db.PushDeliveries.CountAsync());
        Assert.AreEqual(1, await _db.OnCallEmailSnapshots.CountAsync());
        Assert.AreEqual(2, (await BuiltInDelivery()).OnCallEmail!.Recipients.Count);
        Assert.IsInstanceOfType<RedirectToActionResult>(await new ApplicationsController(_db, new ApplicationAccessService(_db), localizer: TestLocalization.For<ApplicationsController>())
        {
            ControllerContext = Controller().ControllerContext
        }.DeleteApplication(application.Id, application.Name, default));
        Assert.AreEqual(0, await _db.PushDeliveries.CountAsync());
        Assert.AreEqual(0, await _db.OnCallEmailSnapshots.CountAsync());
    }

    [TestMethod]
    public async Task SmtpFailureDoesNotPreventCustomWebhookDelivery()
    {
        var application = await Application();
        await OnCallTeam(application);
        var webhook = await Channel();
        await BindAllLevels(application.Id, webhook.Id);
        await Report(application, Guid.NewGuid());
        var processor = new PushDeliveryProcessor(_db,
            [new EmailChannelAdapter(new FailingEmailSender(), localizer: TestLocalization.For<EmailChannelAdapter>(), options: Options.Create(new EmailSettings())), _adapters.Single(adapter => adapter.Definition.Key == "webhook")],
            NullLogger<PushDeliveryProcessor>.Instance, localizer: TestLocalization.For<PushDeliveryProcessor>());
        await processor.ProcessAsync((await BuiltInDelivery()).Id, default);
        await processor.ProcessAsync((await _db.PushDeliveries.SingleAsync(delivery => delivery.ChannelId == webhook.Id)).Id, default);
        Assert.AreEqual(PushDelivery.Failed, (await BuiltInDelivery()).Status);
        Assert.AreEqual(PushDelivery.Succeeded, (await _db.PushDeliveries.SingleAsync(delivery => delivery.ChannelId == webhook.Id)).Status);
        Assert.AreEqual(1, _http.Requests.Count);
    }

    [TestMethod]
    public async Task SnapshotPersistenceFailureRollsBackAlertIncidentAndAllRoutes()
    {
        var application = await Application();
        await OnCallTeam(application);
        var channel = await Channel();
        await BindAllLevels(application.Id, channel.Id);
        await _db.Database.ExecuteSqlRawAsync("CREATE TRIGGER RejectOceSnapshot BEFORE INSERT ON OnCallEmailSnapshots BEGIN SELECT RAISE(ABORT, 'Snapshot persistence failure'); END");
        var reportId = Guid.NewGuid();
        await Assert.ThrowsAsync<DbUpdateException>(() => Report(application, reportId));
        _db.ChangeTracker.Clear();
        Assert.AreEqual(0, await _db.Incidents.CountAsync());
        Assert.AreEqual(0, await _db.PushDeliveries.CountAsync());
        Assert.AreEqual(0, await _db.OnCallEmailSnapshots.CountAsync());
        await _db.Database.ExecuteSqlRawAsync("DROP TRIGGER RejectOceSnapshot");
        Assert.AreEqual(Code.JobDone, ((CreateIncidentResponse)((JsonResult)await Report(application, reportId)).Value!).Code);
        Assert.AreEqual(1, await _db.OnCallEmailSnapshots.CountAsync());
        Assert.AreEqual(2, await _db.PushDeliveries.CountAsync());
    }

    [TestMethod]
    public async Task HandoverEmailRendersStyledHtmlWithPerApplicationBreakdownAndEncoding()
    {
        var primaryApp = await Application();
        primaryApp.Name = "Payments <prod> & Billing";
        var group = await OnCallTeam(primaryApp);
        group.Name = "Ops <script>alert(1)</script> Team";
        var secondaryApp = new SourceApplication { Name = "Search Indexer", OnCallGroup = group };
        _db.SourceApplications.Add(secondaryApp);
        var now = DateTime.UtcNow;
        _db.ApplicationUserAccesses.AddRange(
            new ApplicationUserAccess { ApplicationId = primaryApp.Id, UserId = "oce-alice", CanViewIncidents = true },
            new ApplicationUserAccess { ApplicationId = secondaryApp.Id, UserId = "oce-alice", CanViewIncidents = true });
        _db.Incidents.AddRange(
            new Incident { Application = primaryApp, Title = "Secret outage 1", Level = "sev1" },
            new Incident { Application = primaryApp, Title = "Secret outage 2", Level = "sev2", AcknowledgedAtUtc = now },
            new Incident { Application = primaryApp, Title = "Secret outage 3", Level = "sev3" },
            new Incident { Application = secondaryApp, Title = "Secret outage 4", Level = "sev3", AcknowledgedAtUtc = now });
        await _db.SaveChangesAsync();

        await OnCallMaintenanceWorker.MaintainGroupAsync(_db, TestLocalization.For<OnCallScheduleGenerator>(),
            TestLocalization.For<OnCallMaintenanceWorker>(), "https://alertcenter.aiursoft.com", group.Id, now, default);
        var delivery = await _db.PushDeliveries.Include(item => item.OnCallEmail)
            .SingleAsync(item => item.OnCallEmail!.HandoverKey != null);
        var structured = OnCallHandoverData.TryDeserialize(delivery.OnCallEmail!.HandoverDataJson);
        Assert.IsNotNull(structured);
        Assert.AreEqual(4, structured.TotalCount);
        Assert.AreEqual(2, structured.UnacknowledgedCount);
        Assert.AreEqual(2, structured.Applications.Count);
        Assert.AreEqual(primaryApp.Id, structured.Applications[0].ApplicationId);
        Assert.AreEqual(3, structured.Applications[0].TotalCount);
        Assert.AreEqual(2, structured.Applications[0].UnacknowledgedCount);
        Assert.AreEqual(3, structured.Applications[0].Severities.Count);
        Assert.AreEqual(secondaryApp.Id, structured.Applications[1].ApplicationId);
        Assert.AreEqual(0, structured.Applications[1].UnacknowledgedCount);

        await _processor.ProcessAsync(delivery.Id, default);
        var mail = _email.Messages.Single();
        Assert.IsNotNull(mail.HtmlBody);
        var html = mail.HtmlBody;
        Assert.Contains("#b42318", html);
        Assert.Contains("Ops &lt;script&gt;alert(1)&lt;/script&gt; Team", html);
        Assert.Contains("Payments &lt;prod&gt; &amp; Billing", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains($"href=\"https://alertcenter.aiursoft.com/Incidents?ApplicationId={primaryApp.Id}\"", html);
        Assert.Contains($"href=\"https://alertcenter.aiursoft.com/Incidents?ApplicationId={secondaryApp.Id}\"", html);
        Assert.Contains("SEV1 &middot; 1", html);
        Assert.Contains("SEV2 &middot; 1", html);
        Assert.Contains("SEV3 &middot; 2", html);
        Assert.Contains("2 unacknowledged", html);
        Assert.Contains("All acknowledged", html);
        Assert.Contains("View unresolved incidents", html);
        Assert.Contains("My on-call shifts", html);
        Assert.Contains("Team schedule", html);
        Assert.Contains($"https://alertcenter.aiursoft.com/OnCall/ScheduleDetails/{group.Id}", html);
        Assert.Contains($"Delivery ID: {delivery.Id}", html);
        Assert.DoesNotContain("Secret outage", html);
        Assert.DoesNotContain("/Incidents/Details/", html);
    }

    [TestMethod]
    [DataRow("sev2", "#b54708")]
    [DataRow("sev3", "#175cd3")]
    public async Task HandoverEmailAccentMatchesHighestSeverityAndShowsOverflowRow(string level, string expectedAccent)
    {
        var firstApp = await Application();
        var group = await OnCallTeam(firstApp);
        var now = DateTime.UtcNow;
        var apps = new List<SourceApplication> { firstApp };
        for (var i = 1; i < 22; i++)
        {
            var app = new SourceApplication { Name = $"Service {i:D2}", OnCallGroup = group };
            _db.SourceApplications.Add(app);
            apps.Add(app);
        }
        foreach (var app in apps)
        {
            _db.ApplicationUserAccesses.Add(new ApplicationUserAccess
            {
                ApplicationId = app.Id, UserId = "oce-alice", CanViewIncidents = true
            });
            _db.Incidents.Add(new Incident { Application = app, Title = "Incident", Level = level });
        }
        await _db.SaveChangesAsync();

        await OnCallMaintenanceWorker.MaintainGroupAsync(_db, TestLocalization.For<OnCallScheduleGenerator>(),
            TestLocalization.For<OnCallMaintenanceWorker>(), "https://alertcenter.aiursoft.com", group.Id, now, default);
        var delivery = await _db.PushDeliveries.Include(item => item.OnCallEmail)
            .SingleAsync(item => item.OnCallEmail!.HandoverKey != null);
        await _processor.ProcessAsync(delivery.Id, default);
        var html = _email.Messages.Single().HtmlBody!;
        Assert.Contains($"background-color:{expectedAccent};", html);
        Assert.Contains("+2 more applications", html);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("{invalid-json")]
    public async Task LegacyHandoverSnapshotWithoutStructuredDataRendersFallbackHtmlCard(string? rawJson)
    {
        var delivery = new PushDelivery
        {
            OnCallEmail = new OnCallEmailSnapshot
            {
                GroupId = Guid.NewGuid(),
                GroupName = "Legacy <Team>",
                HandoverKey = "legacy-key",
                HandoverContent = "You are now on call: Legacy <Team>\nUnresolved incidents: 1 total (SEV3 1), 1 unacknowledged",
                HandoverDataJson = rawJson,
                Recipients = [new OnCallEmailRecipient { UserId = "oce-alice", DisplayName = "Alice", Email = "alice@example.com" }]
            }
        };
        _db.PushDeliveries.Add(delivery);
        await _db.SaveChangesAsync();

        await _processor.ProcessAsync(delivery.Id, default);
        var mail = _email.Messages.Single();
        Assert.IsNotNull(mail.HtmlBody);
        Assert.Contains("<!doctype html>", mail.HtmlBody);
        Assert.Contains("Legacy &lt;Team&gt;", mail.HtmlBody);
        Assert.Contains("Handover summary", mail.HtmlBody);
        Assert.Contains("My on-call shifts", mail.HtmlBody);
        Assert.Contains($"https://alertcenter.aiursoft.com/OnCall/ScheduleDetails/{delivery.OnCallEmail!.GroupId}", mail.HtmlBody);
        Assert.Contains($"Delivery ID: {delivery.Id}", mail.HtmlBody);
    }

    private sealed class FailingEmailSender : IEmailSender
    {
        public int Attempts { get; private set; }
        public Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
        {
            Attempts++;
            throw new SmtpException("Private SMTP failure");
        }
    }
}
