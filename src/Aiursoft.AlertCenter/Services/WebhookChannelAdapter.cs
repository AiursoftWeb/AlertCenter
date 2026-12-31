using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiursoft.AlertCenter.Entities;
using Microsoft.Extensions.Localization;

namespace Aiursoft.AlertCenter.Services;

public class WebhookChannelAdapter : INotificationChannelAdapter
{
    private readonly IHttpClientFactory _clients;
    private readonly WebhookConfigurationProtector _webhookConfigurationProtector;
    private readonly IStringLocalizer<WebhookChannelAdapter> _localizer;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _hostResolver;

    [ActivatorUtilitiesConstructor]
    public WebhookChannelAdapter(
        IHttpClientFactory clients,
        WebhookConfigurationProtector webhookConfigurationProtector,
        IStringLocalizer<WebhookChannelAdapter> localizer)
        : this(clients, webhookConfigurationProtector, localizer, ResolveHostAddressesAsync)
    {
    }

    internal WebhookChannelAdapter(
        IHttpClientFactory clients,
        WebhookConfigurationProtector webhookConfigurationProtector,
        IStringLocalizer<WebhookChannelAdapter> localizer,
        Func<string, CancellationToken, Task<IPAddress[]>> hostResolver)
    {
        _clients = clients;
        _webhookConfigurationProtector = webhookConfigurationProtector;
        _localizer = localizer;
        _hostResolver = hostResolver;
        Definition = new("webhook", "Webhook",
            _localizer["Send JSON messages to a specified HTTP address, suitable for connecting to existing systems."].Value, "webhook", true);
    }

    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Length", "Transfer-Encoding", "Host", "Connection", "Expect", "TE", "Trailer", "Upgrade",
        "Idempotency-Key"
    };

    private static readonly HashSet<string> PayloadPlaceholders = new(StringComparer.Ordinal)
    {
        "{{deliveryId}}", "{{incidentId}}", "{{title}}", "{{content}}", "{{level}}", "{{occurredAtUtc}}", "{{context}}"
    };

    public ChannelTypeDefinition Definition { get; }

    public static bool IsValidEndpoint(string? endpoint) =>
        IsValidEndpoint(endpoint, ResolveHostAddresses);

    internal static bool IsValidEndpoint(string? endpoint, Func<string, IPAddress[]> hostResolver)
    {
        if (!TryParseEndpointUri(endpoint, out var host)) return false;
        if (IPAddress.TryParse(host, out var literalIp)) return !IsDisallowedIpAddress(literalIp);

        try
        {
            var addresses = hostResolver(host);
            return addresses.Length > 0 && !addresses.Any(IsDisallowedIpAddress);
        }
        catch (SocketException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static Task<bool> IsValidEndpointAsync(string? endpoint, CancellationToken cancellationToken = default) =>
        IsValidEndpointAsync(endpoint, ResolveHostAddressesAsync, cancellationToken);

    internal static async Task<bool> IsValidEndpointAsync(
        string? endpoint,
        Func<string, CancellationToken, Task<IPAddress[]>> hostResolver,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseEndpointUri(endpoint, out var host)) return false;
        if (IPAddress.TryParse(host, out var literalIp)) return !IsDisallowedIpAddress(literalIp);

        try
        {
            var addresses = await hostResolver(host, cancellationToken);
            return addresses.Length > 0 && !addresses.Any(IsDisallowedIpAddress);
        }
        catch (SocketException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static ValueTask<Stream> ConnectToPublicEndpointAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken) =>
        ConnectToPublicEndpointAsync(context, ResolveHostAddressesAsync, cancellationToken);

    internal static async ValueTask<Stream> ConnectToPublicEndpointAsync(
        SocketsHttpConnectionContext context,
        Func<string, CancellationToken, Task<IPAddress[]>> hostResolver,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host.TrimEnd('.');
        if (string.IsNullOrWhiteSpace(host) || host.Contains('%', StringComparison.Ordinal) || IsDisallowedHostName(host))
        {
            throw new HttpRequestException("Webhook target hostname is not permitted.");
        }

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literalIp))
        {
            addresses = [literalIp];
        }
        else
        {
            try
            {
                addresses = await hostResolver(host, cancellationToken);
            }
            catch (SocketException ex)
            {
                throw new HttpRequestException("Unable to resolve Webhook target hostname.", ex);
            }
            catch (ArgumentException ex)
            {
                throw new HttpRequestException("Invalid Webhook target hostname.", ex);
            }
        }

        if (addresses.Length == 0 || addresses.Any(IsDisallowedIpAddress))
        {
            throw new HttpRequestException("Webhook target resolved to a disallowed IP address.");
        }

        Exception? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                socket.Dispose();
                lastError = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("Unable to connect to any resolved Webhook endpoint IP address.", lastError);
    }

    internal static IPAddress[] ResolveHostAddresses(string host) => Dns.GetHostAddresses(host);

    internal static Task<IPAddress[]> ResolveHostAddressesAsync(string host, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(host, cancellationToken);

    private static bool TryParseEndpointUri(string? endpoint, out string host)
    {
        host = string.Empty;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var candidate = uri.DnsSafeHost.TrimEnd('.');
        if (string.IsNullOrWhiteSpace(candidate) ||
            candidate.Contains('%', StringComparison.Ordinal) ||
            IsDisallowedHostName(candidate))
        {
            return false;
        }

        host = candidate;
        return true;
    }

    private static bool IsDisallowedHostName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDisallowedIpAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (!address.TryWriteBytes(bytes, out _)) return true;

            return bytes[0] == 0 || // 0.0.0.0/8 ("this network", reaches loopback on Linux)
                   bytes[0] == 10 || // 10.0.0.0/8 (RFC 1918)
                   (bytes[0] == 100 && (bytes[1] & 0xC0) == 64) || // 100.64.0.0/10 (RFC 6598 CGNAT)
                   bytes[0] == 127 || // 127.0.0.0/8 (loopback)
                   (bytes[0] == 169 && bytes[1] == 254) || // 169.254.0.0/16 (link-local & cloud metadata)
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) || // 172.16.0.0/12 (RFC 1918)
                   (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0) || // 192.0.0.0/24 (IETF protocol assignments)
                   (bytes[0] == 192 && bytes[1] == 168) || // 192.168.0.0/16 (RFC 1918)
                   (bytes[0] == 198 && (bytes[1] & 0xFE) == 18) || // 198.18.0.0/15 (RFC 2544 benchmarking)
                   bytes[0] >= 224; // 224.0.0.0/4 multicast + 240.0.0.0/4 reserved/broadcast
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(address) ||
                address.Equals(IPAddress.IPv6None) ||
                address.IsIPv6LinkLocal ||
                address.IsIPv6SiteLocal ||
                address.IsIPv6Multicast ||
                address.IsIPv6Teredo)
            {
                return true;
            }

            Span<byte> bytes = stackalloc byte[16];
            if (!address.TryWriteBytes(bytes, out _)) return true;

            // Unique Local Address (fc00::/7), link-local (fe80::/10), site-local (fec0::/10)
            if ((bytes[0] & 0xFE) == 0xFC ||
                (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) ||
                (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0xC0))
            {
                return true;
            }

            // Discard-only (100::/64)
            if (bytes[0] == 0x01 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] == 0 &&
                bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0)
            {
                return true;
            }

            // 6to4 (2002::/16) and Teredo (2001:0000::/32)
            if ((bytes[0] == 0x20 && bytes[1] == 0x02) ||
                (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00))
            {
                return true;
            }

            // NAT64 local-use prefix (64:ff9b:1::/48)
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B &&
                bytes[4] == 0x00 && bytes[5] == 0x01)
            {
                return true;
            }

            // NAT64 well-known prefix (64:ff9b::/96) -> validate embedded IPv4
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B &&
                bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0 &&
                bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0)
            {
                return IsDisallowedIpAddress(new IPAddress(bytes[12..16]));
            }

            // Deprecated IPv4-compatible IPv6 (::/96) -> validate embedded IPv4
            if (bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] == 0 &&
                bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0 &&
                bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0)
            {
                return IsDisallowedIpAddress(new IPAddress(bytes[12..16]));
            }

            return false;
        }

        // Fail closed for unknown address families.
        return true;
    }

    public static bool TryValidateCustomHeaders(string? customHeadersJson, out string? error, IStringLocalizer? localizer = null) =>
        TryParseCustomHeaders(customHeadersJson, out _, out error, localizer: localizer);

    public static bool TryValidatePayloadTemplate(string? payloadTemplate, out string? error, IStringLocalizer? localizer = null)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(payloadTemplate)) return true;
        try
        {
            var template = JsonNode.Parse(payloadTemplate);
            if (template is not JsonObject)
            {
                error = (localizer is null ? "Custom request body must be a JSON object." : localizer["Custom request body must be a JSON object."].Value);
                return false;
            }
            return TryValidatePlaceholders(template, out error, localizer: localizer);
        }
        catch (JsonException)
        {
            error = (localizer is null ? "Custom request body must be valid JSON." : localizer["Custom request body must be valid JSON."].Value);
            return false;
        }
    }

    public async Task<NotificationDeliveryResult> DeliverAsync(PushDelivery delivery, CancellationToken cancellationToken = default)
    {
        if (delivery.Channel == null || !await IsValidEndpointAsync(delivery.Channel.Endpoint, _hostResolver, cancellationToken))
            return new(false, ErrorMessage: _localizer["Invalid Webhook URL. Please check channel configuration."].Value);
        if (!_webhookConfigurationProtector.TryUnprotect(delivery.Channel.WebhookHeadersProtected, out var customHeadersJson) ||
            !TryParseCustomHeaders(customHeadersJson, out var headers, out _, localizer: _localizer) || !TryCreatePayload(delivery, out var payload, localizer: _localizer))
            return new(false, ErrorMessage: _localizer["Invalid Webhook custom configuration. Please check channel configuration."].Value);

        using var request = new HttpRequestMessage(HttpMethod.Post, delivery.Channel.Endpoint);
        request.Content = JsonContent.Create(payload);
        request.Headers.Add("Idempotency-Key", delivery.Id.ToString());
        foreach (var header in headers)
        {
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                return new(false, ErrorMessage: _localizer["Invalid Webhook custom headers. Please check channel configuration."].Value);
        }
        try
        {
            using var client = _clients.CreateClient("PushWebhook");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.IsSuccessStatusCode
                ? new(true)
                : new(false, ErrorMessage: string.Format(_localizer["Webhook returned HTTP {0}. Please check the receiver and retry manually."].Value, (int)response.StatusCode));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, ErrorMessage: _localizer["Webhook request timed out. The receiver may have received the message. Please verify and retry."].Value);
        }
        catch (HttpRequestException)
        {
            return new(false, ErrorMessage: _localizer["Unable to connect to Webhook. Please check the address, network, or receiving service."].Value);
        }
    }

    private static bool TryParseCustomHeaders(string? customHeadersJson, out Dictionary<string, string> headers, out string? error, IStringLocalizer? localizer = null)
    {
        headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = null;
        if (string.IsNullOrWhiteSpace(customHeadersJson)) return true;
        try
        {
            using var document = JsonDocument.Parse(customHeadersJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = (localizer is null ? "Custom request headers must be a JSON object." : localizer["Custom request headers must be a JSON object."].Value);
                return false;
            }
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!IsValidHeaderName(property.Name) || IsReservedHeader(property.Name))
                {
                    error = (localizer is null ? "Custom request headers contain disallowed names." : localizer["Custom request headers contain disallowed names."].Value);
                    return false;
                }
                if (property.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(property.Value.GetString()))
                {
                    error = (localizer is null ? "Custom request header values must be non-empty strings." : localizer["Custom request header values must be non-empty strings."].Value);
                    return false;
                }
                var value = property.Value.GetString()!;
                if (value.Length > 2048 || value.Any(char.IsControl) || !headers.TryAdd(property.Name, value))
                {
                    error = (localizer is null ? "Custom request headers contain invalid or duplicate values." : localizer["Custom request headers contain invalid or duplicate values."].Value);
                    return false;
                }
            }
            return true;
        }
        catch (JsonException)
        {
            error = (localizer is null ? "Custom request headers must be valid JSON." : localizer["Custom request headers must be valid JSON."].Value);
            return false;
        }
    }

    private static bool IsReservedHeader(string name) =>
        ReservedHeaders.Contains(name) || name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidHeaderName(string name) => name.Length is > 0 and <= 128 && name.All(character =>
        (character is >= 'A' and <= 'Z') || (character is >= 'a' and <= 'z') || (character is >= '0' and <= '9') ||
        "!#$%&'*+-.^_`|~".Contains(character));

    private static bool TryValidatePlaceholders(JsonNode? node, out string? error, IStringLocalizer? localizer = null)
    {
        error = null;
        if (node is JsonObject obj)
        {
            foreach (var property in obj)
            {
                if (!TryValidatePlaceholders(property.Value, out error, localizer: localizer)) return false;
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                if (!TryValidatePlaceholders(item, out error, localizer: localizer)) return false;
            }
        }
        else if (node is JsonValue value && value.TryGetValue<string>(out var text) &&
                 text.Contains("{{", StringComparison.Ordinal) && !PayloadPlaceholders.Contains(text))
        {
            error = (localizer is null ? "Custom request body contains unknown or incompletely used placeholders." : localizer["Custom request body contains unknown or incompletely used placeholders."].Value);
            return false;
        }
        return true;
    }

    private static bool TryCreatePayload(PushDelivery delivery, out JsonNode? payload, IStringLocalizer? localizer = null)
    {
        payload = null;
        try
        {
            var context = JsonNode.Parse(delivery.Incident?.ContextJson ?? "null");
            var message = delivery.Incident;
            var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
            {
                ["{{deliveryId}}"] = JsonValue.Create(delivery.Id.ToString()),
                ["{{incidentId}}"] = delivery.IncidentId.HasValue ? JsonValue.Create(delivery.IncidentId.Value.ToString()) : null,
                ["{{title}}"] = JsonValue.Create(message?.Title ?? (localizer is null ? "Channel test notification" : localizer["Channel test notification"].Value)),
                ["{{content}}"] = message == null ? JsonValue.Create(delivery.TestContent ?? (localizer is null ? "This is a test message for the push channel." : localizer["This is a test message for the push channel."].Value)) : JsonValue.Create(message.Content),
                ["{{level}}"] = JsonValue.Create(message?.Level ?? "sev3"),
                ["{{occurredAtUtc}}"] = JsonValue.Create(message?.OccurredAtUtc ?? delivery.CreatedAtUtc),
                ["{{context}}"] = context
            };
            if (string.IsNullOrWhiteSpace(delivery.Channel?.WebhookPayloadTemplate))
            {
                payload = new JsonObject
                {
                    ["deliveryId"] = values["{{deliveryId}}"], ["incidentId"] = values["{{incidentId}}"],
                    ["title"] = values["{{title}}"], ["content"] = values["{{content}}"],
                    ["level"] = values["{{level}}"], ["occurredAtUtc"] = values["{{occurredAtUtc}}"],
                    ["context"] = values["{{context}}"]
                };
                return true;
            }
            var template = JsonNode.Parse(delivery.Channel!.WebhookPayloadTemplate!);
            if (template is not JsonObject || !TryResolvePayload(template, values, out payload)) return false;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryResolvePayload(JsonNode? node, IReadOnlyDictionary<string, JsonNode?> values, out JsonNode? resolved)
    {
        resolved = null;
        if (node is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var property in obj)
            {
                if (!TryResolvePayload(property.Value, values, out var resolvedProperty)) return false;
                result[property.Key] = resolvedProperty;
            }
            resolved = result;
            return true;
        }
        if (node is JsonArray array)
        {
            var result = new JsonArray();
            foreach (var item in array)
            {
                if (!TryResolvePayload(item, values, out var resolvedItem)) return false;
                result.Add(resolvedItem);
            }
            resolved = result;
            return true;
        }
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            if (values.TryGetValue(text, out var replacement))
            {
                resolved = replacement?.DeepClone();
                return true;
            }
            if (text.Contains("{{", StringComparison.Ordinal)) return false;
        }
        resolved = node?.DeepClone();
        return true;
    }
}
