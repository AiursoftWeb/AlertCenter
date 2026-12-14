using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aiursoft.AlertCenter.Configuration;
using Microsoft.Extensions.Options;

namespace Aiursoft.AlertCenter.Services;

/// <summary>
/// Dispatches voice alert calls to connected custom dialer service clients over the standardized
/// /ws/voice-dialer WebSocket interface and maps the reported call_status to VoiceCallOutcome.
/// Outcome semantics match TencentCloudVoiceSender: uncertain results stay Unknown (never auto-retried),
/// explicit rejections are Rejected (retryable by an administrator).
/// </summary>
public sealed class CustomDialerVoiceSender(
    CustomDialerRegistry registry,
    IOptions<VoiceSettings> options,
    ILogger<CustomDialerVoiceSender> logger) : IVoiceSender
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task SendAsync(VoiceCallMessage message, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        if (!settings.TryValidate(out var error))
        {
            throw new InvalidOperationException(error);
        }

        var dialer = settings.CustomDialer!;
        var failed = new List<string>();

        foreach (var phoneNumber in message.PhoneNumbers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Persist the uncertain outcome before the command can reach the dialer service.
            if (message.RecordOutcomeAsync != null)
                await message.RecordOutcomeAsync(phoneNumber, VoiceCallOutcome.Unknown);

            var outcome = VoiceCallOutcome.Unknown;
            try
            {
                var connection = registry.PickOnlineClient(message.TemplateId);
                if (connection == null)
                {
                    // No dialer service client is online: an explicit, retryable rejection.
                    outcome = VoiceCallOutcome.Rejected;
                    logger.LogWarning(
                        "No custom dialer client is online for clip {Clip}; {Phone} is marked as rejected",
                        message.TemplateId,
                        SmsChannelAdapter.MaskPhoneNumber(phoneNumber));
                    failed.Add($"{SmsChannelAdapter.MaskPhoneNumber(phoneNumber)}: no custom dialer client is online");
                }
                else
                {
                    var commandId = Guid.NewGuid().ToString("N");
                    var result = await DispatchAsync(connection, commandId, phoneNumber, message.TemplateId, dialer, cancellationToken);
                    outcome = MapOutcome(result);
                    logger.LogInformation(
                        "Custom dialer client {ClientId} completed command {CommandId} for {Phone} (status={Status}, outcome={Outcome}, httpStatus={HttpStatus}, durationSec={DurationSec})",
                        connection.ClientId, commandId, SmsChannelAdapter.MaskPhoneNumber(phoneNumber),
                        result.Status, outcome, result.HttpStatus, result.DurationSec);
                    if (outcome == VoiceCallOutcome.Rejected)
                    {
                        failed.Add($"{SmsChannelAdapter.MaskPhoneNumber(phoneNumber)}: {DescribeRejected(result)}");
                    }
                    else if (outcome == VoiceCallOutcome.Unknown)
                    {
                        failed.Add($"{SmsChannelAdapter.MaskPhoneNumber(phoneNumber)}: {DescribeUncertain(result)}");
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                failed.Add($"{SmsChannelAdapter.MaskPhoneNumber(phoneNumber)}: timed out after {dialer.DispatchTimeoutSeconds}s waiting for the custom dialer service");
            }
            catch (WebSocketException)
            {
                failed.Add($"{SmsChannelAdapter.MaskPhoneNumber(phoneNumber)}: custom dialer service connection dropped");
            }

            if (outcome != VoiceCallOutcome.Unknown && message.RecordOutcomeAsync != null)
                await message.RecordOutcomeAsync(phoneNumber, outcome);
        }

        if (failed.Count > 0)
        {
            throw new VoiceDeliveryException($"Custom dialer service failed for {failed.Count} recipient(s): {string.Join("; ", failed)}");
        }
    }

    private async Task<CustomDialerCallResult> DispatchAsync(
        CustomDialerClientConnection connection,
        string commandId,
        string phoneNumber,
        string clipKey,
        CustomDialerSettings dialer,
        CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<CustomDialerCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.TrackPending(commandId, completion);
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "dial",
                commandId,
                phoneNumber,
                clip = clipKey,
                playTimes = dialer.PlayTimes,
                ringTimeoutSec = dialer.RingTimeoutSeconds
            }, JsonOptions);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, dialer.DispatchTimeoutSeconds)));
            await connection.SendTextAsync(payload, timeout.Token);
            return await completion.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            connection.ForgetPending(commandId);
        }
    }

    internal static VoiceCallOutcome MapOutcome(CustomDialerCallResult result) =>
        result.Outcome?.Trim().ToLowerInvariant() switch
        {
            "accepted" => VoiceCallOutcome.Accepted,
            "rejected" => VoiceCallOutcome.Rejected,
            _ => VoiceCallOutcome.Unknown
        };

    private static string DescribeRejected(CustomDialerCallResult result)
    {
        var statusPrefix = result.HttpStatus.HasValue ? $"HTTP {result.HttpStatus.Value}" : "rejected";
        var reason = string.IsNullOrWhiteSpace(result.Reason) ? null : result.Reason.Trim();
        return reason == null ? statusPrefix : $"{statusPrefix}: {reason}";
    }

    private static string DescribeUncertain(CustomDialerCallResult result)
    {
        var reason = string.IsNullOrWhiteSpace(result.Reason) ? null : result.Reason.Trim();
        return reason ?? $"uncertain result (status={result.Status})";
    }
}
