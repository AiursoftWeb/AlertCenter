using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;

namespace Aiursoft.AlertCenter.Services;

public sealed record AndroidDialerCallResult(string Status, string? Outcome, string? Reason, int? DurationSec);

/// <summary>
/// One connected Android dialer device (rooted phone) over the /ws/voice-dialer WebSocket.
/// </summary>
public sealed class AndroidDialerDeviceConnection : IAsyncDisposable
{
    private static readonly HashSet<string> TerminalCallStatuses = new(StringComparer.Ordinal)
    {
        "completed", "no_answer", "rejected", "failed", "cancelled"
    };

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AndroidDialerCallResult>> _pending = new(StringComparer.Ordinal);

    public required WebSocket Socket { get; init; }
    public string DeviceId { get; private set; } = string.Empty;
    public string? AppVersion { get; private set; }
    public bool Rooted { get; private set; }
    public IReadOnlyList<string> Clips { get; private set; } = [];
    public string? AudioMode { get; private set; }
    public DateTimeOffset ConnectedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; private set; } = DateTimeOffset.UtcNow;

    public void UpdateHello(string deviceId, string? appVersion, bool rooted, IReadOnlyList<string> clips, string? audioMode)
    {
        DeviceId = deviceId;
        AppVersion = appVersion;
        Rooted = rooted;
        Clips = clips;
        AudioMode = audioMode;
        Touch();
    }

    public void Touch() => LastSeenAt = DateTimeOffset.UtcNow;

    public void TrackPending(string commandId, TaskCompletionSource<AndroidDialerCallResult> completion)
    {
        _pending[commandId] = completion;
    }

    public void ForgetPending(string commandId)
    {
        _pending.TryRemove(commandId, out _);
    }

    public bool ResolvePending(string commandId, AndroidDialerCallResult result)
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
    public bool ReportCallStatus(string? commandId, string? status, string? outcome, string? reason, int? durationSec)
    {
        if (string.IsNullOrWhiteSpace(commandId) ||
            status == null ||
            !TerminalCallStatuses.Contains(status, StringComparer.Ordinal))
        {
            return false;
        }

        return ResolvePending(commandId, new AndroidDialerCallResult(status, outcome, reason, durationSec));
    }

    public void FailAllPending(AndroidDialerCallResult result)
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

    public async ValueTask DisposeAsync()
    {
        _sendLock.Dispose();
        await ValueTask.CompletedTask;
    }
}

/// <summary>
/// Registry of currently connected Android dialer devices. Thread safe.
/// </summary>
public sealed class AndroidDialerRegistry
{
    private readonly ConcurrentDictionary<string, AndroidDialerDeviceConnection> _connections = new(StringComparer.Ordinal);

    public void AddOrUpdate(AndroidDialerDeviceConnection connection)
    {
        if (string.IsNullOrWhiteSpace(connection.DeviceId))
        {
            return;
        }

        _connections[connection.DeviceId] = connection;
    }

    public void Remove(string deviceId, AndroidDialerDeviceConnection connection)
    {
        _connections.TryRemove(new KeyValuePair<string, AndroidDialerDeviceConnection>(deviceId, connection));
    }

    /// <summary>
    /// Picks an online device; prefers one that reports the requested clip, falls back to any online device.
    /// </summary>
    public AndroidDialerDeviceConnection? PickOnlineDevice(string? clipKey)
    {
        var online = _connections.Values
            .Where(connection => connection.Socket.State == WebSocketState.Open)
            .OrderByDescending(connection => connection.ConnectedAt)
            .ToList();

        return online.FirstOrDefault(connection =>
                   clipKey == null || connection.Clips.Contains(clipKey, StringComparer.Ordinal))
            ?? online.FirstOrDefault();
    }

    public IReadOnlyList<AndroidDialerDeviceConnection> Snapshot() => _connections.Values.ToList();
}