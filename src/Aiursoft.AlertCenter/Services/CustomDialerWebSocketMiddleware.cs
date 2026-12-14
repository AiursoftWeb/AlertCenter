using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aiursoft.AlertCenter.Configuration;
using Microsoft.Extensions.Options;

namespace Aiursoft.AlertCenter.Services;

/// <summary>
/// Accepts custom dialer service connections on the standardized /ws/voice-dialer endpoint,
/// authenticates them with Voice:CustomDialer:Token (Authorization: Bearer), registers them
/// in CustomDialerRegistry, and resolves pending dispatches from call_status reports.
/// </summary>
public sealed class CustomDialerWebSocketMiddleware(
    RequestDelegate next,
    CustomDialerRegistry registry,
    IOptions<VoiceSettings> voiceOptions,
    ILogger<CustomDialerWebSocketMiddleware> logger)
{
    public const string DialerPath = "/ws/voice-dialer";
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
        if (!settings.UseCustomDialer ||
            settings.CustomDialer is not { } dialer ||
            string.IsNullOrWhiteSpace(dialer.Token))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        if (!IsAuthorized(context.Request.Headers.Authorization.ToString(), dialer.Token))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var socket = await context.WebSockets.AcceptWebSocketAsync();
        await HandleConnectionAsync(socket);
    }

    private async Task HandleConnectionAsync(WebSocket socket)
    {
        var connection = new CustomDialerClientConnection { Socket = socket };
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
                "Custom dialer client {ClientId} connected (protocolVersion={ProtocolVersion}, clientVersion={ClientVersion}, capabilities={Capabilities}, clips={Clips})",
                connection.ClientId, connection.ProtocolVersion, connection.ClientVersion,
                string.Join(',', connection.Capabilities), string.Join(',', connection.Clips));

            while (socket.State == WebSocketState.Open)
            {
                var text = await ReceiveTextAsync(socket, buffer, CancellationToken.None);
                if (text == null)
                {
                    break;
                }

                HandleClientMessage(connection, text);
            }
        }
        catch (OperationCanceledException) when (!registered)
        {
            logger.LogWarning("Custom dialer client sent no hello within {Timeout}; closing connection", HelloTimeout);
            await CloseQuietlyAsync(socket, WebSocketCloseStatus.PolicyViolation, "Hello timeout");
        }
        catch (WebSocketException exception)
        {
            logger.LogDebug("Custom dialer connection error: {Message}", exception.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (registered)
            {
                registry.Remove(connection.ClientId, connection);
                connection.FailAllPending(new CustomDialerCallResult("disconnected", null, null, null));
                logger.LogInformation("Custom dialer client {ClientId} disconnected", connection.ClientId);
            }

            await CloseQuietlyAsync(socket, WebSocketCloseStatus.NormalClosure, null);
            await connection.DisposeAsync();
        }
    }

    private void HandleClientMessage(CustomDialerClientConnection connection, string text)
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
                    logger.LogDebug("Ignored unknown custom dialer message type: {Type}", type ?? "(empty)");
                    break;
            }
        }
        catch (JsonException exception)
        {
            logger.LogDebug("Malformed custom dialer message: {Message}", exception.Message);
        }
    }

    private static void HandleCallStatus(CustomDialerClientConnection connection, JsonElement root)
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
        int? httpStatus = root.TryGetProperty("httpStatus", out var httpStatusElement) &&
                          httpStatusElement.ValueKind == JsonValueKind.Number &&
                          httpStatusElement.TryGetInt32(out var code)
            ? code
            : null;

        // Intermediate reports (dialing/answered) are ignored inside the connection; only
        // terminal reports complete the pending dispatch.
        connection.ReportCallStatus(commandId, status, outcome, reason, durationSec, httpStatus);
    }

    private static bool TryReadHello(string json, CustomDialerClientConnection connection)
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

            var clientId = root.TryGetProperty("clientId", out var clientIdElement) && clientIdElement.ValueKind == JsonValueKind.String
                ? clientIdElement.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(clientId))
            {
                return false;
            }

            var protocolVersion = root.TryGetProperty("protocolVersion", out var protocolVersionElement) &&
                                  protocolVersionElement.ValueKind == JsonValueKind.Number &&
                                  protocolVersionElement.TryGetInt32(out var parsedVersion) &&
                                  parsedVersion > 0
                ? parsedVersion
                : CustomDialerClientConnection.DefaultProtocolVersion;

            var clientVersion = root.TryGetProperty("clientVersion", out var clientVersionElement) && clientVersionElement.ValueKind == JsonValueKind.String
                ? clientVersionElement.GetString()?.Trim()
                : null;

            var capabilities = ReadStringList(root, "capabilities");
            var clips = ReadStringList(root, "clips");

            connection.UpdateHello(clientId, protocolVersion, clientVersion, capabilities, clips);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static List<string> ReadStringList(JsonElement root, string propertyName)
    {
        var items = new List<string>();
        if (root.TryGetProperty(propertyName, out var arrayElement) && arrayElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in arrayElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var value = element.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    items.Add(value);
                }
            }
        }

        return items;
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
                throw new InvalidOperationException("Custom dialer message exceeds the 256KB limit.");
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
