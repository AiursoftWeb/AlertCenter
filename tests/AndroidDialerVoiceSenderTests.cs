using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Aiursoft.AlertCenter.Configuration;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AlertCenter.Tests;

[TestClass]
public class AndroidDialerVoiceSenderTests
{
    private AndroidDialerRegistry _registry = null!;
    private FakeDialerSocket _socket = null!;
    private AndroidDialerDeviceConnection _connection = null!;
    private List<(string Phone, VoiceCallOutcome Outcome)> _outcomes = null!;

    [TestInitialize]
    public void Initialize()
    {
        _registry = new AndroidDialerRegistry();
        _socket = new FakeDialerSocket();
        _connection = new AndroidDialerDeviceConnection { Socket = _socket };
        _connection.UpdateHello(
            "dialer-test",
            "0.1.0",
            rooted: true,
            ["new_incident", "escalated", "reopened"],
            "SPEAKERPHONE");
        _registry.AddOrUpdate(_connection);
        _outcomes = [];
    }

    private AndroidDialerVoiceSender CreateSender(AndroidDialerSettings? dialerSettings = null)
    {
        var settings = new VoiceSettings
        {
            Provider = VoiceSettings.AndroidDialerProvider,
            AndroidDialer = dialerSettings ?? new AndroidDialerSettings { DeviceToken = "device-secret" }
        };
        return new AndroidDialerVoiceSender(
            _registry,
            Options.Create(settings),
            NullLogger<AndroidDialerVoiceSender>.Instance);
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
            new AndroidDialerCallResult("completed", "accepted", "Played 'new_incident' (3x)", 14)));
        await sendTask;

        CollectionAssert.AreEqual(
            new[] { VoiceCallOutcome.Unknown, VoiceCallOutcome.Accepted },
            _outcomes.Select(pair => pair.Outcome).ToArray());
    }

    [TestMethod]
    public async Task DeviceRejectionIsRecordedAsRejectedWithoutDeliveryException()
    {
        var sender = CreateSender();
        var sendTask = sender.SendAsync(CreateMessage("+8613800138000"));
        var dial = JObject.Parse(await WaitForSentDialAsync());
        _connection.ResolvePending(dial["commandId"]!.ToString(),
            new AndroidDialerCallResult("completed", "rejected", "Unknown audio clip", null));

        await sendTask;

        CollectionAssert.AreEqual(
            new[] { VoiceCallOutcome.Unknown, VoiceCallOutcome.Rejected },
            _outcomes.Select(pair => pair.Outcome).ToArray());
    }

    [TestMethod]
    public async Task NoOnlineDeviceIsRecordedAsRejectedWithoutException()
    {
        _registry.Remove(_connection.DeviceId, _connection);
        var sender = CreateSender();

        await sender.SendAsync(CreateMessage("+8613800138000"));

        CollectionAssert.AreEqual(
            new[] { VoiceCallOutcome.Unknown, VoiceCallOutcome.Rejected },
            _outcomes.Select(pair => pair.Outcome).ToArray());
    }

    [TestMethod]
    public async Task DeviceDisconnectFailsPendingDispatchAsUnknown()
    {
        var sender = CreateSender();
        var sendTask = sender.SendAsync(CreateMessage("+8613800138000"));
        var dial = JObject.Parse(await WaitForSentDialAsync());
        _connection.FailAllPending(new AndroidDialerCallResult("disconnected", null, null, null));

        var exception = await Assert.ThrowsAsync<VoiceDeliveryException>(() => sendTask);
        StringAssert.Contains(exception.Message, "uncertain result");

        CollectionAssert.AreEqual(
            new[] { VoiceCallOutcome.Unknown },
            _outcomes.Select(pair => pair.Outcome).ToArray());
    }

    [TestMethod]
    public async Task MissingFinalReportTimesOutAsUnknown()
    {
        var sender = CreateSender(new AndroidDialerSettings
        {
            DeviceToken = "irrelevant-for-sender",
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
            "no_answer", null, "No answer within 45s", null));
        var exception = await Assert.ThrowsAsync<VoiceDeliveryException>(() => sendTask);
        StringAssert.Contains(exception.Message, "No answer within 45s");

        CollectionAssert.AreEqual(
            new[] { VoiceCallOutcome.Unknown },
            _outcomes.Select(pair => pair.Outcome).ToArray());
    }

    [TestMethod]
    public void AndroidDialerModeUsesAudioKeysAsTemplateIds()
    {
        var settings = new VoiceSettings { Provider = VoiceSettings.AndroidDialerProvider };
        Assert.AreEqual("new_incident", settings.ResolveTemplateId(null));
        Assert.AreEqual("escalated", settings.ResolveTemplateId(IncidentTimelineEntry.LevelChanged));
        Assert.AreEqual("reopened", settings.ResolveTemplateId(IncidentTimelineEntry.Reopened));
        Assert.AreEqual(string.Empty, settings.ResolveTemplateId("something-else"));
    }

    [TestMethod]
    public void AndroidDialerValidationDoesNotRequireTencentCredentials()
    {
        var valid = new VoiceSettings
        {
            Provider = VoiceSettings.AndroidDialerProvider,
            AndroidDialer = new AndroidDialerSettings { DeviceToken = "device-secret" }
        };
        Assert.IsTrue(valid.TryValidate(out var error));
        Assert.IsNull(error);

        var missingToken = new VoiceSettings
        {
            Provider = VoiceSettings.AndroidDialerProvider,
            AndroidDialer = new AndroidDialerSettings { DeviceToken = string.Empty }
        };
        Assert.IsFalse(missingToken.TryValidate(out error));
        StringAssert.Contains(error, "Voice:AndroidDialer:DeviceToken");

        var tencentDefaults = new VoiceSettings();
        Assert.IsFalse(tencentDefaults.TryValidate(out _));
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