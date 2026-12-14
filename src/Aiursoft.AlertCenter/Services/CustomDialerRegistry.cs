using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;

namespace Aiursoft.AlertCenter.Services;

public sealed record CustomDialerCallResult(
    string Status,
    string? Outcome,
    string? Reason,
    int? DurationSec,
    int? HttpStatus = null);

/// <summary>
/// One connected custom dialer service client over the standardized /ws/voice-dialer WebSocket.
/// </summary>
public sealed class CustomDialerClientConnection : IAsyncDisposable
{
    public const int DefaultProtocolVersion = 1;
    public const string DialCapability = "dial";

    private static readonly HashSet<string> TerminalCallStatuses = new(StringComparer.Ordinal)
    {
        "completed", "no_answer", "rejected", "failed", "cancelled"
    };

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CustomDialerCallResult>> _pending = new(StringComparer.Ordinal);

    public required WebSocket Socket { get; init; }
    public string ClientId { get; private set; } = string.Empty;
    public int ProtocolVersion { get; private set; } = DefaultProtocolVersion;
    public string? ClientVersion { get; private set; }
    public IReadOnlyList<string> Capabilities { get; private set; } = [];
    public IReadOnlyList<string> Clips { get; private set; } = [];
    public DateTimeOffset ConnectedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; private set; } = DateTimeOffset.UtcNow;

    public bool SupportsDial =>
        Capabilities.Count == 0 ||
        Capabilities.Contains(DialCapability, StringComparer.OrdinalIgnoreCase);

    public void UpdateHello(
        string clientId,
        int protocolVersion,
        string? clientVersion,
        IReadOnlyList<string> capabilities,
        IReadOnlyList<string> clips)
    {
        ClientId = clientId;
        ProtocolVersion = protocolVersion > 0 ? protocolVersion : DefaultProtocolVersion;
        ClientVersion = clientVersion;
        Capabilities = capabilities;
        Clips = clips;
        Touch();
    }

    public void Touch() => LastSeenAt = DateTimeOffset.UtcNow;

    public void TrackPending(string commandId, TaskCompletionSource<CustomDialerCallResult> completion)
    {
        _pending[commandId] = completion;
    }

    public void ForgetPending(string commandId)
    {
        _pending.TryRemove(commandId, out _);
    }

    public bool ResolvePending(string commandId, CustomDialerCallResult result)
    {
        if (!_pending.TryRemove(commandId, out var completion))
        {
            return false;
        }

        return completion.TrySetResult(result);
    }

    /// <summary>
    /// Forwards a call_status report to the pending dispatch. Intermediate states
    /// (dialing/answered) are ignored; only terminal reports complete the dispatch.
    /// </summary>
    public bool ReportCallStatus(
        string? commandId,
        string? status,
        string? outcome,
        string? reason,
        int? durationSec,
        int? httpStatus = null)
    {
        if (string.IsNullOrWhiteSpace(commandId) ||
            status == null ||
            !TerminalCallStatuses.Contains(status))
        {
            return false;
        }

        return ResolvePending(commandId, new CustomDialerCallResult(status, outcome, reason, durationSec, httpStatus));
    }

    public void FailAllPending(CustomDialerCallResult result)
    {
        foreach (var commandId in _pending.Keys)
        {
            if (_pending.TryRemove(commandId, out var completion))
            {
                completion.TrySetResult(result);
            }
        }
    }

    public async Task SendTextAsync(string payload, CancellationToken cancellationToken = default)
    {
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            var bytes = Encoding.UTF8.GetBytes(payload);
            await Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        _sendLock.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Registry of currently connected custom dialer service clients. Thread safe.
/// </summary>
public sealed class CustomDialerRegistry
{
    private readonly ConcurrentDictionary<string, CustomDialerClientConnection> _connections = new(StringComparer.Ordinal);

    public void AddOrUpdate(CustomDialerClientConnection connection)
    {
        if (string.IsNullOrWhiteSpace(connection.ClientId))
        {
            return;
        }

        _connections[connection.ClientId] = connection;
    }

    public void Remove(string clientId, CustomDialerClientConnection connection)
    {
        _connections.TryRemove(new KeyValuePair<string, CustomDialerClientConnection>(clientId, connection));
    }

    /// <summary>
    /// Picks an online dial-capable client; prefers one that reports the requested clip,
    /// falling back to any online dial-capable client.
    /// </summary>
    public CustomDialerClientConnection? PickOnlineClient(string? clipKey)
    {
        var online = _connections.Values
            .Where(connection => connection.Socket.State == WebSocketState.Open && connection.SupportsDial)
            .OrderByDescending(connection => connection.ConnectedAt)
            .ToList();

        return online.FirstOrDefault(connection =>
                   clipKey == null || connection.Clips.Contains(clipKey, StringComparer.Ordinal))
            ?? online.FirstOrDefault();
    }

    public IReadOnlyList<CustomDialerClientConnection> Snapshot() =>
        _connections.Values
            .Where(connection => connection.Socket.State == WebSocketState.Open)
            .OrderByDescending(connection => connection.ConnectedAt)
            .ToList();
}
