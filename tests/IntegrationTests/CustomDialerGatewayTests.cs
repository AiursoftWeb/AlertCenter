using System.Net.WebSockets;
using System.Text;
using Aiursoft.AlertCenter.Services;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AlertCenter.Tests.IntegrationTests;

[TestClass]
public class CustomDialerGatewayTests : TestBase
{
    protected override string[] ServerArguments =>
    [
        "Voice:Provider=CustomDialer",
        "Voice:CustomDialer:Token=e2e-dialer-token",
        "Voice:CustomDialer:DispatchTimeoutSeconds=10",
        "Voice:CustomDialer:PlayTimes=3"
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
    public async Task HelloRegistersClientInTheRegistry()
    {
        using var socket = await ConnectDialerAsync();
        await SendTextAsync(socket, BuildHello("dialer-e2e"));

        var registry = Server!.Services.GetRequiredService<CustomDialerRegistry>();
        var client = await WaitForClientAsync(registry, "dialer-e2e");

        Assert.IsNotNull(client);
        Assert.AreEqual(1, client.ProtocolVersion);
        Assert.AreEqual("1.0.0", client.ClientVersion);
        CollectionAssert.Contains(client.Capabilities.ToList(), "dial");
        CollectionAssert.Contains(client.Clips.ToList(), "new_incident");
    }

    [TestMethod]
    public async Task SenderDispatchesDialAndMapsAcceptedOutcome()
    {
        using var socket = await ConnectDialerAsync();
        await SendTextAsync(socket, BuildHello("dialer-e2e"));

        var registry = Server!.Services.GetRequiredService<CustomDialerRegistry>();
        await WaitForClientAsync(registry, "dialer-e2e");

        var outcomes = new List<(string Phone, VoiceCallOutcome Outcome)>();
        var sender = Server!.Services.GetRequiredService<IVoiceSender>();
        var sendTask = sender.SendAsync(BuildMessage("+8613800138000", outcomes));

        // The server must dispatch the standardized dial command over the WebSocket.
        var dial = JObject.Parse(await ReceiveTextAsync(socket));
        Assert.AreEqual("dial", dial["type"]!.ToString());
        Assert.AreEqual("+8613800138000", dial["phoneNumber"]!.ToString());
        Assert.AreEqual("new_incident", dial["clip"]!.ToString());
        Assert.AreEqual(3, dial["playTimes"]!.Value<int>());
        Assert.AreEqual(45, dial["ringTimeoutSec"]!.Value<int>());

        // The dialer client answers and completes playback.
        await SendTextAsync(socket, new JObject(
            new JProperty("type", "call_status"),
            new JProperty("commandId", dial["commandId"]!.ToString()),
            new JProperty("status", "completed"),
            new JProperty("outcome", "accepted"),
            new JProperty("httpStatus", 200),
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

    [TestMethod]
    public async Task SenderMapsExplicitRejectionWithHttpStatus()
    {
        using var socket = await ConnectDialerAsync();
        await SendTextAsync(socket, BuildHello("dialer-e2e-reject"));

        var registry = Server!.Services.GetRequiredService<CustomDialerRegistry>();
        await WaitForClientAsync(registry, "dialer-e2e-reject");

        var outcomes = new List<(string Phone, VoiceCallOutcome Outcome)>();
        var sender = Server!.Services.GetRequiredService<IVoiceSender>();
        var sendTask = sender.SendAsync(BuildMessage("+8613800138000", outcomes));

        var dial = JObject.Parse(await ReceiveTextAsync(socket));
        await SendTextAsync(socket, new JObject(
            new JProperty("type", "call_status"),
            new JProperty("commandId", dial["commandId"]!.ToString()),
            new JProperty("status", "rejected"),
            new JProperty("outcome", "rejected"),
            new JProperty("httpStatus", 403),
            new JProperty("reason", "Phone number not allowed")).ToString());

        var exception = await Assert.ThrowsAsync<VoiceDeliveryException>(() => sendTask);
        StringAssert.Contains(exception.Message, "HTTP 403");

        lock (outcomes)
        {
            CollectionAssert.AreEqual(
                new[] { VoiceCallOutcome.Unknown, VoiceCallOutcome.Rejected },
                outcomes.Select(pair => pair.Outcome).ToArray());
        }
    }

    [TestMethod]
    public async Task PushPagesDisplayCustomDialerStatusAndStandardizedProtocol()
    {
        await LoginAsAdmin();

        var offlineIndex = await Http.GetAsync("/Push");
        offlineIndex.EnsureSuccessStatusCode();
        var offlineHtml = await offlineIndex.Content.ReadAsStringAsync();
        StringAssert.Contains(offlineHtml, "Phone Call (Custom Dialer)");
        StringAssert.Contains(offlineHtml, "No custom dialer service online");

        using var socket = await ConnectDialerAsync();
        await SendTextAsync(socket, BuildHello("dialer-e2e-ui"));
        var registry = Server!.Services.GetRequiredService<CustomDialerRegistry>();
        await WaitForClientAsync(registry, "dialer-e2e-ui");

        var editResponse = await Http.GetAsync("/Push/Create?type=voice");
        editResponse.EnsureSuccessStatusCode();
        var editHtml = await editResponse.Content.ReadAsStringAsync();
        StringAssert.Contains(editHtml, "Custom dialer service");
        StringAssert.Contains(editHtml, "dialer-e2e-ui");
        StringAssert.Contains(editHtml, "/ws/voice-dialer");
        StringAssert.Contains(editHtml, "Standardized WebSocket Dialer Interface Specification");
        Assert.DoesNotContain("Tencent Cloud Voice service", editHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Android", editHtml, StringComparison.OrdinalIgnoreCase);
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

    private static string BuildHello(string clientId) => new JObject(
        new JProperty("type", "hello"),
        new JProperty("protocolVersion", 1),
        new JProperty("clientId", clientId),
        new JProperty("clientVersion", "1.0.0"),
        new JProperty("capabilities", new JArray("dial", "clip")),
        new JProperty("clips", new JArray("new_incident", "escalated", "reopened")),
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

    private static async Task<CustomDialerClientConnection?> WaitForClientAsync(
        CustomDialerRegistry registry,
        string clientId,
        int timeoutSeconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            var client = registry.Snapshot().FirstOrDefault(item => item.ClientId == clientId);
            if (client != null)
            {
                return client;
            }

            await Task.Delay(100);
        }

        return registry.Snapshot().FirstOrDefault(item => item.ClientId == clientId);
    }
}
