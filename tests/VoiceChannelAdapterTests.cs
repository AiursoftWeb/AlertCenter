using System.Net;
using System.Net.Sockets;
using System.Text;
using Aiursoft.AlertCenter.Configuration;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.Services;
using Aiursoft.AlertCenter.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AlertCenter.Tests;

[TestClass]
public class VoiceChannelAdapterTests
{
    private SqliteContext _db = null!;
    private FakeVoiceSender _sender = null!;
    private VoiceSettings _settings = null!;
    private VoiceChannelAdapter _adapter = null!;

    [TestInitialize]
    public async Task Initialize()
    {
        _db = new SqliteContext(new DbContextOptionsBuilder<SqliteContext>().UseSqlite("DataSource=:memory:").Options);
        await _db.Database.OpenConnectionAsync();
        await _db.Database.MigrateAsync();
        _sender = new FakeVoiceSender();
        _settings = new VoiceSettings
        {
            SecretId = "AKID-test",
            SecretKey = "secret-test",
            VoiceSdkAppid = "1401224081",
            Templates = new VoiceTemplateSettings
            {
                NewIncident = "voice-new",
                Escalated = "voice-escalated",
                Reopened = "voice-reopened"
            },
            PlayTimes = 2,
            Region = "ap-guangzhou"
        };
        _adapter = new VoiceChannelAdapter(_db, _sender, Options.Create(_settings), TestLocalization.For<VoiceChannelAdapter>());
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _db.DisposeAsync();
    }

    [TestMethod]
    public void VoiceSettingsValidationAndTemplateResolutionWorkForThreeScenarios()
    {
        var invalid = new VoiceSettings();
        Assert.IsFalse(invalid.TryValidate(out var error));
        Assert.IsNotNull(error);

        Assert.IsTrue(_settings.TryValidate(out var okError));
        Assert.IsNull(okError);
        Assert.AreEqual("voice-new", _settings.ResolveTemplateId(null));
        Assert.AreEqual("voice-escalated", _settings.ResolveTemplateId(IncidentTimelineEntry.LevelChanged));
        Assert.AreEqual("voice-reopened", _settings.ResolveTemplateId(IncidentTimelineEntry.Reopened));
        Assert.AreEqual(string.Empty, _settings.ResolveTemplateId(IncidentTimelineEntry.Mitigated));
        Assert.AreEqual(string.Empty, _settings.ResolveTemplateId(IncidentTimelineEntry.Resolved));

        var invalidPlayTimes = new VoiceSettings
        {
            SecretId = "AKID-test",
            SecretKey = "secret-test",
            VoiceSdkAppid = "1401224081",
            Templates = new VoiceTemplateSettings
            {
                NewIncident = "voice-new",
                Escalated = "voice-escalated",
                Reopened = "voice-reopened"
            },
            PlayTimes = 4,
            Region = "ap-guangzhou"
        };
        Assert.IsFalse(invalidPlayTimes.TryValidate(out _));

        var missingTemplate = new VoiceSettings
        {
            SecretId = "AKID-test",
            SecretKey = "secret-test",
            VoiceSdkAppid = "1401224081",
            Templates = new VoiceTemplateSettings
            {
                NewIncident = "voice-new",
                Escalated = "voice-escalated",
                Reopened = ""
            },
            PlayTimes = 2,
            Region = "ap-guangzhou"
        };
        Assert.IsFalse(missingTemplate.TryValidate(out _));
    }

    [TestMethod]
    public void VoiceEventPolicyDefaultsAndAllowsMatchSpecification()
    {
        var policy = new VoiceEventPolicy();
        Assert.IsTrue(policy.Allows(null));
        Assert.IsTrue(policy.Allows(IncidentTimelineEntry.LevelChanged));
        Assert.IsTrue(policy.Allows(IncidentTimelineEntry.Reopened));
        Assert.IsFalse(policy.Allows(IncidentTimelineEntry.Mitigated));
        Assert.IsFalse(policy.Allows(IncidentTimelineEntry.Resolved));

        var map = new Dictionary<string, string?>
        {
            [VoiceEventPolicy.NewIncidentKey] = "True",
            [VoiceEventPolicy.EscalatedKey] = "False",
            [VoiceEventPolicy.ReopenedKey] = "True"
        };
        var loaded = VoiceEventPolicy.FromSettingsMap(map);
        Assert.IsTrue(loaded.NewIncident);
        Assert.IsFalse(loaded.Escalated);
        Assert.IsTrue(loaded.Reopened);
    }

    [TestMethod]
    public async Task CustomVoiceChannelResolvesAndDeduplicatesBoundPhoneNumbers()
    {
        var alice = new User { UserName = "alice", DisplayName = "Alice", PhoneNumber = "+86 138-0013-8000" };
        var bob = new User { UserName = "bob", DisplayName = "Bob", PhoneNumber = "+8613800138000" };
        var carol = new User { UserName = "carol", DisplayName = "Carol", PhoneNumber = "+14155552671" };
        var dave = new User { UserName = "dave", DisplayName = "Dave", PhoneNumber = null };
        _db.Users.AddRange(alice, bob, carol, dave);

        var app = new SourceApplication { Name = "Payments API" };
        var channel = new PushChannel { Name = "Ops Voice", Type = "voice", IsEnabled = true };
        var incident = new Incident { Application = app, Title = "Database down", Level = "sev0" };
        var delivery = new PushDelivery { Channel = channel, Incident = incident };
        _db.AddRange(app, channel, incident, delivery);
        _db.PushDeliveryRecipients.AddRange(
            new PushDeliveryRecipient { Delivery = delivery, UserId = alice.Id },
            new PushDeliveryRecipient { Delivery = delivery, UserId = bob.Id },
            new PushDeliveryRecipient { Delivery = delivery, UserId = carol.Id },
            new PushDeliveryRecipient { Delivery = delivery, UserId = dave.Id });
        await _db.SaveChangesAsync();

        var result = await _adapter.DeliverAsync(delivery);
        Assert.IsTrue(result.Succeeded, result.ErrorMessage);
        Assert.AreEqual(1, _sender.Messages.Count);
        var sent = _sender.Messages[0];
        Assert.AreEqual("voice-new", sent.TemplateId);
        CollectionAssert.AreEquivalent(new[] { "+8613800138000", "+14155552671" }, sent.PhoneNumbers.ToArray());
        Assert.IsEmpty(sent.TemplateParams);
    }

    [TestMethod]
    public async Task VoiceRetryOnlyCallsRejectedNumbersAfterReload()
    {
        var accepted = "+8613800138000";
        var rejected = "+8613900139999";
        var unknown = "+8613700137777";
        var delivery = new PushDelivery
        {
            Status = PushDelivery.Sending,
            Attempts = 1,
            OnCallEmail = new OnCallEmailSnapshot
            {
                ChannelType = "voice",
                Recipients = [.. new[] { accepted, rejected, unknown }.Select(number =>
                    new OnCallEmailRecipient { UserId = number, PhoneNumber = number })]
            }
        };
        _db.PushDeliveries.Add(delivery);
        await _db.SaveChangesAsync();
        _sender.OnSend = async message =>
        {
            var record = message.RecordOutcomeAsync!;
            await record(accepted, VoiceCallOutcome.Unknown);
            await record(accepted, VoiceCallOutcome.Accepted);
            await record(rejected, VoiceCallOutcome.Unknown);
            await record(rejected, VoiceCallOutcome.Rejected);
            await record(unknown, VoiceCallOutcome.Unknown);
            throw new VoiceDeliveryException("Partial failure");
        };

        Assert.IsFalse((await _adapter.DeliverAsync(delivery)).Succeeded);
        await _db.Entry(delivery).ReloadAsync();
        Assert.IsTrue(delivery.HasRejectedVoiceCalls);
        delivery.Attempts++;
        await _db.SaveChangesAsync();
        _sender.OnSend = async message =>
        {
            var record = message.RecordOutcomeAsync!;
            await record(rejected, VoiceCallOutcome.Unknown);
            await record(rejected, VoiceCallOutcome.Accepted);
        };

        var result = await _adapter.DeliverAsync(delivery);
        CollectionAssert.AreEqual(new[] { rejected }, _sender.Messages[^1].PhoneNumbers.ToArray());
        Assert.IsFalse(result.Succeeded, "The original unknown outcome must remain visible.");
        await _db.Entry(delivery).ReloadAsync();
        Assert.IsFalse(delivery.HasRejectedVoiceCalls);
    }

    [TestMethod]
    public async Task VoiceAdapterRejectsMitigatedAndResolvedEventsAndAllowsEscalationAndReopen()
    {
        var app = new SourceApplication { Name = "Billing" };
        var incident = new Incident { Application = app, Title = "Outage", Level = "sev1" };
        var escalated = new IncidentTimelineEntry
        {
            Incident = incident, Type = IncidentTimelineEntry.LevelChanged,
            PreviousLevel = "sev2", NewLevel = "sev1"
        };
        var reopened = new IncidentTimelineEntry
        {
            Incident = incident, Type = IncidentTimelineEntry.Reopened, NewLevel = "sev1"
        };
        var mitigated = new IncidentTimelineEntry
        {
            Incident = incident, Type = IncidentTimelineEntry.Mitigated, NewLevel = "sev1"
        };
        var resolved = new IncidentTimelineEntry
        {
            Incident = incident, Type = IncidentTimelineEntry.Resolved, NewLevel = "sev1"
        };

        var snapshot = () => new OnCallEmailSnapshot
        {
            ChannelType = "voice",
            GroupId = Guid.NewGuid(),
            GroupName = "SRE",
            NotificationAtUtc = DateTime.UtcNow,
            Recipients = [new OnCallEmailRecipient { UserId = "u1", DisplayName = "Alice", PhoneNumber = "+8613800138000" }]
        };

        var mitigatedResult = await _adapter.DeliverAsync(new PushDelivery { IncidentEvent = mitigated, OnCallEmail = snapshot() });
        Assert.IsFalse(mitigatedResult.Succeeded);

        var resolvedResult = await _adapter.DeliverAsync(new PushDelivery { IncidentEvent = resolved, OnCallEmail = snapshot() });
        Assert.IsFalse(resolvedResult.Succeeded);

        var escalatedResult = await _adapter.DeliverAsync(new PushDelivery { IncidentEvent = escalated, OnCallEmail = snapshot() });
        Assert.IsTrue(escalatedResult.Succeeded, escalatedResult.ErrorMessage);
        Assert.AreEqual("voice-escalated", _sender.Messages[^1].TemplateId);

        var reopenedResult = await _adapter.DeliverAsync(new PushDelivery { IncidentEvent = reopened, OnCallEmail = snapshot() });
        Assert.IsTrue(reopenedResult.Succeeded, reopenedResult.ErrorMessage);
        Assert.AreEqual("voice-reopened", _sender.Messages[^1].TemplateId);
    }

    [TestMethod]
    public async Task OnCallQueueCreatesVoiceSnapshotWhenEnabledAndRespectsDefaultSeverityPolicy()
    {
        var oce = new User { UserName = "oce1", DisplayName = "OCE One", Email = "oce1@example.com", PhoneNumber = "+8613800138000" };
        var group = new OnCallGroup { Name = "Core SRE", VoiceNotificationsEnabled = true };
        var now = DateTime.UtcNow;
        var shift = new OnCallShift
        {
            Group = group,
            StartsAtUtc = now.AddHours(-1),
            EndsAtUtc = now.AddHours(7),
            Members = [new OnCallShiftMember { User = oce }]
        };
        var app = new SourceApplication { Name = "Checkout", OnCallGroup = group };
        _db.AddRange(oce, group, shift, app);
        await _db.SaveChangesAsync();

        var sev1 = new Incident { ApplicationId = app.Id, Application = app, Title = "Sev1 outage", Level = "sev1", OccurredAtUtc = now };
        var sev2 = new Incident { ApplicationId = app.Id, Application = app, Title = "Sev2 latency", Level = "sev2", OccurredAtUtc = now };
        _db.Incidents.AddRange(sev1, sev2);

        await OnCallEmailQueue.CreateAsync(_db, sev1, CancellationToken.None);
        await OnCallEmailQueue.CreateAsync(_db, sev2, CancellationToken.None);
        await _db.SaveChangesAsync();

        var sev1Voice = await _db.PushDeliveries.Include(d => d.OnCallEmail).ThenInclude(s => s!.Recipients)
            .SingleAsync(d => d.IncidentId == sev1.Id && d.OnCallEmail != null && d.OnCallEmail.ChannelType == "voice");
        Assert.AreEqual(PushDelivery.Pending, sev1Voice.Status);
        Assert.AreEqual("+8613800138000", sev1Voice.OnCallEmail!.Recipients.Single().PhoneNumber);

        // By default, sev2 suppresses voice calls while preserving the snapshot for possible escalation.
        var sev2Voice = await _db.PushDeliveries.Include(d => d.OnCallEmail)
            .SingleAsync(d => d.IncidentId == sev2.Id && d.OnCallEmail != null && d.OnCallEmail.ChannelType == "voice");
        Assert.AreEqual(PushDelivery.Suppressed, sev2Voice.Status);

        // Update OCE phone number and escalate sev2 -> sev1; event should use updated phone number.
        oce.PhoneNumber = "+8613900139000";
        sev2.Level = "sev1";
        var escalation = new IncidentTimelineEntry
        {
            Incident = sev2, IncidentId = sev2.Id, Type = IncidentTimelineEntry.LevelChanged,
            PreviousLevel = "sev2", NewLevel = "sev1", CreatedAtUtc = now.AddMinutes(5)
        };
        _db.IncidentTimelineEntries.Add(escalation);
        await _db.SaveChangesAsync();

        await QueuedIncidentDispatcher.DispatchEmailEventAsync(_db, escalation, CancellationToken.None);
        await _db.SaveChangesAsync();

        var escalatedVoice = await _db.PushDeliveries.Include(d => d.OnCallEmail).ThenInclude(s => s!.Recipients)
            .SingleAsync(d => d.IncidentEventId == escalation.Id && d.OnCallEmail != null && d.OnCallEmail.ChannelType == "voice");
        Assert.AreEqual(PushDelivery.Pending, escalatedVoice.Status);
        Assert.AreEqual("+8613900139000", escalatedVoice.OnCallEmail!.Recipients.Single().PhoneNumber);

        // Mitigated and resolved events must never queue voice deliveries.
        var mitigated = new IncidentTimelineEntry
        {
            Incident = sev1, IncidentId = sev1.Id, Type = IncidentTimelineEntry.Mitigated,
            NewLevel = "sev1", CreatedAtUtc = now.AddMinutes(10)
        };
        _db.IncidentTimelineEntries.Add(mitigated);
        await QueuedIncidentDispatcher.DispatchEmailEventAsync(_db, mitigated, CancellationToken.None);
        await _db.SaveChangesAsync();

        Assert.IsFalse(await _db.PushDeliveries.AnyAsync(d =>
            d.IncidentEventId == mitigated.Id && d.OnCallEmail != null && d.OnCallEmail.ChannelType == "voice"));
    }

    [TestMethod]
    public void TencentCloudVoiceSenderClassifiesExplicitRejectionsAndUncertainErrors()
    {
        string[] explicitRejections =
        [
            "FailedOperation.PhonenumberUnappliedOrExpired",
            "FailedOperation.TemplateIncorrectOrUnapproved",
            "FailedOperation.ContainSensitiveWord",
            "FailedOperation.InsufficientBalanceInVoicePackage",
            "FailedOperation.InvalidJsonParameters",
            "FailedOperation.InvalidParameters",
            "FailedOperation.JsonParseFail",
            "FailedOperation.FailResolvePacket",
            "UnauthorizedOperation.SdkAppidIsDisabled",
            "UnauthorizedOperation.ServiceSuspendDueToArrears",
            "UnauthorizedOperation.VoiceSdkAppidVerifyFail",
            "LimitExceeded.DeliveryFrequencyLimit",
            "RequestLimitExceeded.GlobalRegionUinLimitExceeded",
            "InvalidParameterValue.CalledNumberVerifyFail",
            "AuthFailure.SignatureFailure",
            "UnsupportedOperation"
        ];
        foreach (var code in explicitRejections)
        {
            Assert.IsTrue(TencentCloudVoiceSender.IsExplicitRejection(code), $"Expected {code} to be treated as an explicit rejection.");
        }

        string?[] uncertainErrors =
        [
            null,
            "",
            "FailedOperation.AccessUpstreamTimeout",
            "FailedOperation.ParametersOtherError",
            "InternalError.AccessUpstreamTimeout",
            "InternalError.SsoSendRecvFail",
            "InternalError.UpstreamError",
            "FailedOperation.UnknownFutureCode"
        ];
        foreach (var code in uncertainErrors)
        {
            Assert.IsFalse(TencentCloudVoiceSender.IsExplicitRejection(code), $"Expected {code ?? "<null>"} to remain uncertain.");
        }
    }

    [TestMethod]
    public async Task TencentCloudVoiceSenderCallsEachRecipientAndReportsPartialFailuresWithMaskedNumbers()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = CaptureVoiceRequestsAsync(listener, count: 2, cts.Token);

        var settings = new VoiceSettings
        {
            SecretId = "AKID-test",
            SecretKey = "secret-test",
            VoiceSdkAppid = "1401224081",
            Templates = new VoiceTemplateSettings
            {
                NewIncident = "voice-new",
                Escalated = "voice-escalated",
                Reopened = "voice-reopened"
            },
            PlayTimes = 3,
            Region = "ap-guangzhou",
            Endpoint = $"http://127.0.0.1:{port}"
        };

        var sender = new TencentCloudVoiceSender(Options.Create(settings));
        var outcomes = new Dictionary<string, VoiceCallOutcome>();
        var message = new VoiceCallMessage(["+8613800138000", "+8613900139999"], "voice-new", [])
        {
            RecordOutcomeAsync = (number, outcome) =>
            {
                outcomes[number] = outcome;
                return Task.CompletedTask;
            }
        };
        var exception = await Assert.ThrowsAsync<VoiceDeliveryException>(() => sender.SendAsync(message, cts.Token));
        Assert.AreEqual(VoiceCallOutcome.Accepted, outcomes["+8613800138000"]);
        Assert.AreEqual(VoiceCallOutcome.Rejected, outcomes["+8613900139999"]);
        var receivedPayloads = await serverTask;

        Assert.AreEqual(2, receivedPayloads.Count);
        Assert.AreEqual("1401224081", receivedPayloads[0]["VoiceSdkAppid"]?.Value<string>());
        Assert.AreEqual("voice-new", receivedPayloads[0]["TemplateId"]?.Value<string>());
        Assert.AreEqual("+8613800138000", receivedPayloads[0]["CalledNumber"]?.Value<string>());
        Assert.AreEqual(3, receivedPayloads[0]["PlayTimes"]?.Value<int>());
        Assert.IsNull(receivedPayloads[0]["TemplateParamSet"]);
        Assert.AreEqual("+8613900139999", receivedPayloads[1]["CalledNumber"]?.Value<string>());
        StringAssert.Contains(exception.Message, "+861****9999");
        Assert.DoesNotContain("+8613900139999", exception.Message);
    }

    private static async Task<List<JObject>> CaptureVoiceRequestsAsync(TcpListener listener, int count, CancellationToken cancellationToken)
    {
        var receivedPayloads = new List<JObject>(count);
        for (var i = 0; i < count; i++)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            await using var stream = client.GetStream();
            var body = await ReadHttpBodyAsync(stream, cancellationToken);
            receivedPayloads.Add(JObject.Parse(body));

            var responseBody = i == 0
                ? """{"Response":{"SendStatus":{"CallId":"call-ok-1"},"RequestId":"req-1"}}"""
                : """{"Response":{"Error":{"Code":"FailedOperation.InsufficientBalanceInVoicePackage","Message":"Insufficient balance"},"RequestId":"req-2"}}""";
            var responseBytes = Encoding.UTF8.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(responseBody)}\r\nConnection: close\r\n\r\n{responseBody}");
            await stream.WriteAsync(responseBytes, cancellationToken);
        }

        return receivedPayloads;
    }

    private static async Task<string> ReadHttpBodyAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        var headerEnd = -1;
        var contentLength = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            ms.Write(buffer, 0, read);
            var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            if (headerEnd < 0)
            {
                headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (headerEnd >= 0)
                {
                    var headers = text[..headerEnd];
                    foreach (var line in headers.Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(line["Content-Length:".Length..].Trim(), out var parsed))
                        {
                            contentLength = parsed;
                        }
                    }
                }
            }

            if (headerEnd >= 0)
            {
                var headerBytes = Encoding.UTF8.GetByteCount(text[..(headerEnd + 4)]);
                if (ms.Length - headerBytes >= contentLength)
                {
                    return Encoding.UTF8.GetString(ms.GetBuffer(), headerBytes, contentLength);
                }
            }
        }

        return string.Empty;
    }

    private sealed class FakeVoiceSender : IVoiceSender
    {
        public List<VoiceCallMessage> Messages { get; } = [];
        public Func<VoiceCallMessage, Task>? OnSend { get; set; }

        public Task SendAsync(VoiceCallMessage message, CancellationToken cancellationToken = default)
        {
            Messages.Add(message);
            return OnSend != null ? OnSend(message) : Task.CompletedTask;
        }
    }
}
