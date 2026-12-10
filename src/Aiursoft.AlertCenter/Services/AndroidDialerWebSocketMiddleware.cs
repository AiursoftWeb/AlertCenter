using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aiursoft.AlertCenter.Configuration;
using Microsoft.Extensions.Options;

namespace Aiursoft.AlertCenter.Services;

/// <summary>
/// Accepts Android dialer device connections on /ws/voice-dialer, authenticates them with
/// Voice:AndroidDialer:DeviceToken (Authorization: Bearer), registers them in the registry and
/// resolves pending dispatches from call_status reports.
/// </summary>
public sealed class AndroidDialerWebSocketMiddleware(
    RequestDelegate next,
    AndroidDialerRegistry registry,
    IOptions<VoiceSettings> voiceOptions,
    ILogger<AndroidDialerWebSocketMiddleware> logger)
{
    private const string DialerPath = "/ws/voice-dialer";
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(15);

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments(DialerPath, StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var settings = voiceOptions.Value;
        if (!settings.UseAndroidDialer ||
            settings.AndroidDialer is not { } dialer ||
            string.IsNullOrWhiteSpace(dialer.DeviceToken))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        if (!IsAuthorized(context.Request.Headers.Authorization.ToString(), dialer.DeviceToken))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var socket = await context.WebSockets.AcceptWebSocketAsync();
        await HandleConnectionAsync(socket);
    }

    private async Task HandleConnectionAsync(WebSocket socket)
    {
        var connection = new AndroidDialerDeviceConnection { Socket = socket };
        var registered = false;
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
            helloTimeout.CancelAfter(HelloTimeout);
            var hello = await ReceiveTextAsync(socket, buffer, helloTimeout.Token);
            if (hello == null || !TryReadHello(hello, connection))
            {
                await CloseQuietlyAsync(socket, WebSocketCloseStatus.ProtocolError, "Expected hello message");
                return;
            }

            registry.AddOrUpdate(connection);
            registered = true;
            logger.LogInformation(
                "Android dialer device {DeviceId} connected (appVersion={AppVersion}, rooted={Rooted}, clips={Clips}, audioMode={AudioMode})",
                connection.DeviceId, connection.AppVersion, connection.Rooted,
                string.Join(',', connection.Clips), connection.AudioMode);

            while (socket.State == WebSocketState.Open)
            {
                var text = await ReceiveTextAsync(socket, buffer, CancellationToken.None);
                if (text == null)
                {
                    break;
                }

                HandleDeviceMessage(connection, text);
            }
        }
        catch (OperationCanceledException) when (!registered)
        {
            logger.LogWarning("Android dialer device sent no hello within {Timeout}; closing connection", HelloTimeout);
            await CloseQuietlyAsync(socket, WebSocketCloseStatus.PolicyViolation, "Hello timeout");
        }
        catch (WebSocketException exception)
        {
            logger.LogDebug("Android dialer connection error: {Message}", exception.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (registered)
            {
                registry.Remove(connection.DeviceId, connection);
                connection.FailAllPending(new AndroidDialerCallResult("disconnected", null, null, null));
                logger.LogInformation("Android dialer device {DeviceId} disconnected", connection.DeviceId);
            }

            await CloseQuietlyAsync(socket, WebSocketCloseStatus.NormalClosure, null);
            await connection.DisposeAsync();
        }
    }

    private void HandleDeviceMessage(AndroidDialerDeviceConnection connection, string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var type = document.RootElement.TryGetProperty("type", out var typeElement)
                ? typeElement.GetString()?.Trim().ToLowerInvariant()
                : null;

            switch (type)
            {
                case "hello":
                    TryReadHello(text, connection);
                    break;
                case "pong":
                    connection.Touch();
                    break;
                case "call_status":
                    HandleCallStatus(connection, document.RootElement);
                    break;
                default:
                    logger.LogDebug("Ignored unknown dialer message type: {Type}", type ?? "(empty)");
                    break;
            }
        }
        catch (JsonException exception)
        {
            logger.LogDebug("Malformed dialer message: {Message}", exception.Message);
        }
    }

    private void HandleCallStatus(AndroidDialerDeviceConnection connection, JsonElement root)
    {
        var commandId = root.TryGetProperty("commandId", out var commandIdElement)
            ? commandIdElement.GetString()?.Trim()
            : null;
        var status = root.TryGetProperty("status", out var statusElement)
            ? statusElement.GetString()?.Trim().ToLowerInvariant()
            : null;
        var outcome = root.TryGetProperty("outcome", out var outcomeElement) && outcomeElement.ValueKind == JsonValueKind.String
            ? outcomeElement.GetString()
            : null;
        var reason = root.TryGetProperty("reason", out var reasonElement) && reasonElement.ValueKind == JsonValueKind.String
            ? reasonElement.GetString()
            : null;
        int? durationSec = root.TryGetProperty("durationSec", out var durationElement) &&
                           durationElement.ValueKind == JsonValueKind.Number &&
                           durationElement.TryGetInt32(out var duration)
            ? duration
            : null;

        // Intermediate reports (dialing/answered) are ignored inside the connection; only
        // terminal reports complete the pending dispatch.
        connection.ReportCallStatus(commandId, status, outcome, reason, durationSec);
    }

    private static bool TryReadHello(string json, AndroidDialerDeviceConnection connection)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString()?.Trim().ToLowerInvariant() : null;
            if (type != "hello")
            {
                return false;
            }

            var deviceId = root.TryGetProperty("deviceId", out var deviceIdElement)
                ? deviceIdElement.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                return false;
            }

            var appVersion = root.TryGetProperty("appVersion", out var appVersionElement) && appVersionElement.ValueKind == JsonValueKind.String
                ? appVersionElement.GetString()
                : null;
            var rooted = root.TryGetProperty("rooted", out var rootedElement) && rootedElement.ValueKind == JsonValueKind.True;
            var clips = new List<string>();
            if (root.TryGetProperty("clips", out var clipsElement) && clipsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var clip in clipsElement.EnumerateArray())
                {
                    var clipKey = clip.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(clipKey))
                    {
                        clips.Add(clipKey);
                    }
                }
            }

            var audioMode = root.TryGetProperty("audioMode", out var audioModeElement) && audioModeElement.ValueKind == JsonValueKind.String
                ? audioModeElement.GetString()
                : null;

            connection.UpdateHello(deviceId, appVersion, rooted, clips, audioMode);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<string?> ReceiveTextAsync(WebSocket socket, byte[] buffer, CancellationToken cancellationToken)
    {
        using var message = new MemoryStream();
        while (true)
        {
            var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(buffer, 0, received.Count);
            if (message.Length > 256 * 1024)
            {
                throw new InvalidOperationException("Dialer message exceeds the 256KB limit.");
            }

            if (received.EndOfMessage)
            {
                return Encoding.UTF8.GetString(message.ToArray());
            }
        }
    }

    private static async Task CloseQuietlyAsync(WebSocket socket, WebSocketCloseStatus closeStatus, string? description)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseAsync(closeStatus, description, CancellationToken.None);
            }
        }
        catch (Exception)
        {
            // The socket may already be gone; nothing else to clean up here.
        }
    }

    private static bool IsAuthorized(string? authorizationHeader, string expectedToken)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return false;
        }

        const string scheme = "Bearer ";
        if (!authorizationHeader.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var presented = authorizationHeader[scheme.Length..].Trim();
        var expectedBytes = Encoding.UTF8.GetBytes(expectedToken);
        var presentedBytes = Encoding.UTF8.GetBytes(presented);
        return presentedBytes.Length == expectedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(presentedBytes, expectedBytes);
    }
}