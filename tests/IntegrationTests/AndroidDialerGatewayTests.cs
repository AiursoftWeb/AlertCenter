using System.Net.WebSockets;
using System.Text;
using Aiursoft.AlertCenter.Services;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AlertCenter.Tests.IntegrationTests;

[TestClass]
public class AndroidDialerGatewayTests : TestBase
{
    protected override string[] ServerArguments =>
    [
        "Voice:Provider=AndroidDialer",
        "Voice:AndroidDialer:DeviceToken=e2e-dialer-token",
        "Voice:AndroidDialer:DispatchTimeoutSeconds=10",
        "Voice:AndroidDialer:PlayTimes=3"
    ];

    [TestMethod]
    public async Task ConnectWithoutTokenIsRejected()
    {
        using var socket = new ClientWebSocket();
        await Assert.ThrowsAsync<WebSocketException>(() =>
            socket.ConnectAsync(DialerUri(), CancellationToken.None));
        Assert.AreNotEqual(WebSocketState.Open, socket.State);
    }

    [TestMethod]
    public async Task ConnectWithWrongTokenIsRejected()
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer wrong-token");
        await Assert.ThrowsAsync<WebSocketException>(() =>
            socket.ConnectAsync(DialerUri(), CancellationToken.None));
        Assert.AreNotEqual(WebSocketState.Open, socket.State);
    }

    [TestMethod]
    public async Task HelloRegistersDeviceInTheRegistry()
    {
        using var socket = await ConnectDialerAsync();
        await SendTextAsync(socket, BuildHello("dialer-e2e"));

        var registry = Server!.Services.GetRequiredService<AndroidDialerRegistry>();
        var device = await WaitForDeviceAsync(registry, "dialer-e2e");

        Assert.IsNotNull(device);
        Assert.IsTrue(device.Rooted);
        CollectionAssert.Contains(device.Clips.ToList(), "new_incident");
        Assert.AreEqual("SPEAKERPHONE", device.AudioMode);
    }

    [TestMethod]
    public async Task SenderDispatchesDialAndMapsAcceptedOutcome()
    {
        using var socket = await ConnectDialerAsync();
        await SendTextAsync(socket, BuildHello("dialer-e2e"));

        var registry = Server!.Services.GetRequiredService<AndroidDialerRegistry>();
        await WaitForDeviceAsync(registry, "dialer-e2e");

        var outcomes = new List<(string Phone, VoiceCallOutcome Outcome)>();
        var sender = Server!.Services.GetRequiredService<IVoiceSender>();
        var sendTask = sender.SendAsync(BuildMessage("+8613800138000", outcomes));

        // The server must dispatch the dial command over the WebSocket.
        var dial = JObject.Parse(await ReceiveTextAsync(socket));
        Assert.AreEqual("dial", dial["type"]!.ToString());
        Assert.AreEqual("+8613800138000", dial["phoneNumber"]!.ToString());
        Assert.AreEqual("new_incident", dial["clip"]!.ToString());
        Assert.AreEqual(3, dial["playTimes"]!.Value<int>());
        Assert.AreEqual(45, dial["ringTimeoutSec"]!.Value<int>());

        // The device answers and completes playback.
        await SendTextAsync(socket, new JObject(
            new JProperty("type", "call_status"),
            new JProperty("commandId", dial["commandId"]!.ToString()),
            new JProperty("status", "completed"),
            new JProperty("outcome", "accepted"),
            new JProperty("reason", "Played 'new_incident' (3x)"),
            new JProperty("durationSec", 14)).ToString());

        await sendTask;

        lock (outcomes)
        {
            CollectionAssert.AreEqual(
                new[] { VoiceCallOutcome.Unknown, VoiceCallOutcome.Accepted },
                outcomes.Select(pair => pair.Outcome).ToArray());
        }
    }

    private static VoiceCallMessage BuildMessage(string phone, List<(string, VoiceCallOutcome)> outcomes) =>
        new VoiceCallMessage([phone], "new_incident", Array.Empty<string>()) with
    {
        RecordOutcomeAsync = (recordedPhone, outcome) =>
        {
            lock (outcomes)
            {
                outcomes.Add((recordedPhone, outcome));
            }

            return Task.CompletedTask;
        }
    };

    private static string BuildHello(string deviceId) => new JObject(
        new JProperty("type", "hello"),
        new JProperty("deviceId", deviceId),
        new JProperty("appVersion", "0.1.0"),
        new JProperty("rooted", true),
        new JProperty("clips", new JArray("new_incident", "escalated", "reopened")),
        new JProperty("audioMode", "SPEAKERPHONE"),
        new JProperty("ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).ToString();

    private Uri DialerUri() => new($"ws://localhost:{Http.BaseAddress!.Port}/ws/voice-dialer");

    private async Task<ClientWebSocket> ConnectDialerAsync()
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer e2e-dialer-token");
        await socket.ConnectAsync(DialerUri(), CancellationToken.None);
        return socket;
    }

    private static async Task SendTextAsync(WebSocket socket, string payload)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var bytes = Encoding.UTF8.GetBytes(payload);
        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, timeout.Token);
    }

    private static async Task<string> ReceiveTextAsync(WebSocket socket)
    {
        var buffer = new byte[64 * 1024];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var builder = new StringBuilder();
        while (true)
        {
            var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
            builder.Append(Encoding.UTF8.GetString(buffer, 0, received.Count));
            if (received.EndOfMessage)
            {
                return builder.ToString();
            }
        }
    }

    private static async Task<AndroidDialerDeviceConnection?> WaitForDeviceAsync(
        AndroidDialerRegistry registry,
        string deviceId,
        int timeoutSeconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            var device = registry.Snapshot().FirstOrDefault(item => item.DeviceId == deviceId);
            if (device != null)
            {
                return device;
            }

            await Task.Delay(100);
        }

        return registry.Snapshot().FirstOrDefault(item => item.DeviceId == deviceId);
    }
}