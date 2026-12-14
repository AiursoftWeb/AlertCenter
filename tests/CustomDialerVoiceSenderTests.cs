using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Aiursoft.AlertCenter.Configuration;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.Services;
using Aiursoft.AlertCenter.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AlertCenter.Tests;

[TestClass]
public class CustomDialerVoiceSenderTests
{
    private CustomDialerRegistry _registry = null!;
    private FakeDialerSocket _socket = null!;
    private CustomDialerClientConnection _connection = null!;
    private List<(string Phone, VoiceCallOutcome Outcome)> _outcomes = null!;

    [TestInitialize]
    public void Initialize()
    {
        _registry = new CustomDialerRegistry();
        _socket = new FakeDialerSocket();
        _connection = new CustomDialerClientConnection { Socket = _socket };
        _connection.UpdateHello(
            "dialer-test",
            protocolVersion: 1,
            clientVersion: "1.0.0",
            capabilities: ["dial", "clip"],
            clips: ["new_incident", "escalated", "reopened"]);
        _registry.AddOrUpdate(_connection);
        _outcomes = [];
    }

    private CustomDialerVoiceSender CreateSender(CustomDialerSettings? dialerSettings = null)
    {
        var settings = new VoiceSettings
        {
            Provider = VoiceSettings.CustomDialerProvider,
            CustomDialer = dialerSettings ?? new CustomDialerSettings { Token = "dialer-secret" }
        };
        return new CustomDialerVoiceSender(
            _registry,
            Options.Create(settings),
            NullLogger<CustomDialerVoiceSender>.Instance);
    }

    private VoiceCallMessage CreateMessage(params string[] phones) =>
        new VoiceCallMessage(phones, "new_incident", Array.Empty<string>()) with
        {
            RecordOutcomeAsync = (phone, outcome) =>
            {
                lock (_outcomes)
                {
                    _outcomes.Add((phone, outcome));
                }

                return Task.CompletedTask;
            }
        };

    private async Task<string> WaitForSentDialAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (_socket.SentFrames.TryDequeue(out var frame))
            {
                return frame;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("The sender never sent a dial command.");
    }

    [TestMethod]
    public async Task AcceptedCallIsRecordedAsAccepted()
    {
        var sender = CreateSender();
        var sendTask = sender.SendAsync(CreateMessage("+8613800138000"));

        var dial = JObject.Parse(await WaitForSentDialAsync());
        Assert.AreEqual("dial", dial["type"]!.ToString());
        Assert.AreEqual("+8613800138000", dial["phoneNumber"]!.ToString());
        Assert.AreEqual("new_incident", dial["clip"]!.ToString());
        Assert.AreEqual(3, dial["playTimes"]!.Value<int>());
        Assert.AreEqual(45, dial["ringTimeoutSec"]!.Value<int>());

        Assert.IsTrue(_connection.ResolvePending(dial["commandId"]!.ToString(),
            new CustomDialerCallResult("completed", "accepted", "Played 'new_incident' (3x)", 14, 200)));
        await sendTask;

        CollectionAssert.AreEqual(
            new[] { VoiceCallOutcome.Unknown, VoiceCallOutcome.Accepted },
            _outcomes.Select(pair => pair.Outcome).ToArray());
    }

    [TestMethod]
    public async Task ClientRejectionIsRecordedAsRejectedAndThrowsDeliveryException()
    {
        var sender = CreateSender();
        var sendTask = sender.SendAsync(CreateMessage("+8613800138000"));
        var dial = JObject.Parse(await WaitForSentDialAsync());
        _connection.ResolvePending(dial["commandId"]!.ToString(),
            new CustomDialerCallResult("rejected", "rejected", "Phone number is not in allowlist", null, 403));

        var exception = await Assert.ThrowsAsync<VoiceDeliveryException>(() => sendTask);
        StringAssert.Contains(exception.Message, "HTTP 403");
        StringAssert.Contains(exception.Message, "+861****8000");
        Assert.DoesNotContain("+8613800138000", exception.Message);

        CollectionAssert.AreEqual(
            new[] { VoiceCallOutcome.Unknown, VoiceCallOutcome.Rejected },
            _outcomes.Select(pair => pair.Outcome).ToArray());
    }

    [TestMethod]
    public async Task NoOnlineClientIsRecordedAsRejectedAndThrowsDeliveryException()
    {
        _registry.Remove(_connection.ClientId, _connection);
        var sender = CreateSender();

        var exception = await Assert.ThrowsAsync<VoiceDeliveryException>(() => sender.SendAsync(CreateMessage("+8613800138000")));
        StringAssert.Contains(exception.Message, "no custom dialer client is online");

        CollectionAssert.AreEqual(
            new[] { VoiceCallOutcome.Unknown, VoiceCallOutcome.Rejected },
            _outcomes.Select(pair => pair.Outcome).ToArray());
    }

    [TestMethod]
    public async Task ClientDisconnectFailsPendingDispatchAsUnknown()
    {
        var sender = CreateSender();
        var sendTask = sender.SendAsync(CreateMessage("+8613800138000"));
        await WaitForSentDialAsync();
        _connection.FailAllPending(new CustomDialerCallResult("disconnected", null, null, null));

        var exception = await Assert.ThrowsAsync<VoiceDeliveryException>(() => sendTask);
        StringAssert.Contains(exception.Message, "uncertain result");

        CollectionAssert.AreEqual(
            new[] { VoiceCallOutcome.Unknown },
            _outcomes.Select(pair => pair.Outcome).ToArray());
    }

    [TestMethod]
    public async Task MissingFinalReportTimesOutAsUnknown()
    {
        var sender = CreateSender(new CustomDialerSettings
        {
            Token = "irrelevant-for-sender",
            DispatchTimeoutSeconds = 5
        });

        var sendTask = sender.SendAsync(CreateMessage("+8613800138000"));
        await WaitForSentDialAsync();

        var exception = await Assert.ThrowsAsync<VoiceDeliveryException>(() => sendTask);
        StringAssert.Contains(exception.Message, "timed out");

        CollectionAssert.AreEqual(
            new[] { VoiceCallOutcome.Unknown },
            _outcomes.Select(pair => pair.Outcome).ToArray());
    }

    [TestMethod]
    public async Task IntermediateStatusesDoNotCompleteTheDispatch()
    {
        var sender = CreateSender();
        var sendTask = sender.SendAsync(CreateMessage("+8613800138000"));
        var dial = JObject.Parse(await WaitForSentDialAsync());

        foreach (var status in new[] { "dialing", "answered" })
        {
            Assert.IsFalse(_connection.ReportCallStatus(dial["commandId"]!.ToString(), status, null, null, null));
        }

        Assert.IsFalse(sendTask.IsCompleted);

        Assert.IsTrue(_connection.ReportCallStatus(dial["commandId"]!.ToString(),
            "no_answer", null, "No answer within 45s", null, 408));
        var exception = await Assert.ThrowsAsync<VoiceDeliveryException>(() => sendTask);
        StringAssert.Contains(exception.Message, "No answer within 45s");

        CollectionAssert.AreEqual(
            new[] { VoiceCallOutcome.Unknown },
            _outcomes.Select(pair => pair.Outcome).ToArray());
    }

    [TestMethod]
    public void CustomDialerModeResolvesDefaultAndOverriddenClipKeys()
    {
        var defaults = new VoiceSettings { Provider = VoiceSettings.CustomDialerProvider };
        Assert.AreEqual("new_incident", defaults.ResolveTemplateId(null));
        Assert.AreEqual("escalated", defaults.ResolveTemplateId(IncidentTimelineEntry.LevelChanged));
        Assert.AreEqual("reopened", defaults.ResolveTemplateId(IncidentTimelineEntry.Reopened));
        Assert.AreEqual(string.Empty, defaults.ResolveTemplateId("something-else"));

        var overridden = new VoiceSettings
        {
            Provider = VoiceSettings.CustomDialerProvider,
            CustomDialer = new CustomDialerSettings
            {
                Token = "secret",
                Clips = new CustomDialerClipSettings
                {
                    NewIncident = "ops_alert_new",
                    Escalated = "ops_alert_escalated",
                    Reopened = "ops_alert_reopened"
                }
            }
        };
        Assert.AreEqual("ops_alert_new", overridden.ResolveTemplateId(null));
        Assert.AreEqual("ops_alert_escalated", overridden.ResolveTemplateId(IncidentTimelineEntry.LevelChanged));
        Assert.AreEqual("ops_alert_reopened", overridden.ResolveTemplateId(IncidentTimelineEntry.Reopened));
    }

    [TestMethod]
    public void CustomDialerValidationDoesNotRequireTencentCredentialsAndRejectsUnknownProvider()
    {
        var valid = new VoiceSettings
        {
            Provider = VoiceSettings.CustomDialerProvider,
            CustomDialer = new CustomDialerSettings { Token = "dialer-secret" }
        };
        Assert.IsTrue(valid.TryValidate(out var error));
        Assert.IsNull(error);

        var missingToken = new VoiceSettings
        {
            Provider = VoiceSettings.CustomDialerProvider,
            CustomDialer = new CustomDialerSettings { Token = string.Empty }
        };
        Assert.IsFalse(missingToken.TryValidate(out error));
        StringAssert.Contains(error, "Voice:CustomDialer:Token");

        var unknownProvider = new VoiceSettings { Provider = "InvalidProvider" };
        Assert.IsFalse(unknownProvider.TryValidate(out error));
        StringAssert.Contains(error, "Unsupported Voice:Provider");

        var tencentDefaults = new VoiceSettings();
        Assert.IsFalse(tencentDefaults.TryValidate(out _));
    }

    [TestMethod]
    public void RegistryFiltersByDialCapabilityAndPrefersMatchingClip()
    {
        var registry = new CustomDialerRegistry();

        var nonDialClient = new CustomDialerClientConnection { Socket = new FakeDialerSocket() };
        nonDialClient.UpdateHello("sms-only", 1, "1.0.0", ["sms"], ["new_incident"]);
        registry.AddOrUpdate(nonDialClient);
        Assert.IsNull(registry.PickOnlineClient("new_incident"));

        var genericDialClient = new CustomDialerClientConnection { Socket = new FakeDialerSocket() };
        genericDialClient.UpdateHello("dial-generic", 1, "1.0.0", ["dial"], ["other_clip"]);
        registry.AddOrUpdate(genericDialClient);

        var clipDialClient = new CustomDialerClientConnection { Socket = new FakeDialerSocket() };
        clipDialClient.UpdateHello("dial-with-clip", 1, "1.0.0", ["dial", "clip"], ["custom_clip"]);
        registry.AddOrUpdate(clipDialClient);

        Assert.AreEqual("dial-with-clip", registry.PickOnlineClient("custom_clip")?.ClientId);
        Assert.IsNotNull(registry.PickOnlineClient("unlisted_clip"));
    }

    [TestMethod]
    public async Task VoiceChannelAdapterUsesGenericCustomDialerDefinitionWhenConfigured()
    {
        await using var db = new SqliteContext(new DbContextOptionsBuilder<SqliteContext>().UseSqlite("DataSource=:memory:").Options);
        var settings = new VoiceSettings
        {
            Provider = VoiceSettings.CustomDialerProvider,
            CustomDialer = new CustomDialerSettings { Token = "dialer-secret" }
        };
        var adapter = new VoiceChannelAdapter(
            db,
            CreateSender(),
            Options.Create(settings),
            TestLocalization.For<VoiceChannelAdapter>());

        Assert.AreEqual("Phone Call (Custom Dialer)", adapter.Definition.Name);
        StringAssert.Contains(adapter.Definition.Description, "custom dialer service");
        Assert.DoesNotContain("Tencent", adapter.Definition.Name, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Android", adapter.Definition.Description, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FakeDialerSocket : WebSocket
    {
        public readonly ConcurrentQueue<string> SentFrames = new();

        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;

        public override void Abort()
        {
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override void Dispose()
        {
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromException<WebSocketReceiveResult>(
                new InvalidOperationException("The unit tests never receive from the fake socket."));

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            SentFrames.Enqueue(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            return Task.CompletedTask;
        }
    }
}
