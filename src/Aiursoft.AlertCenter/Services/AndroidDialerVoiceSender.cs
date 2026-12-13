using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aiursoft.AlertCenter.Configuration;
using Microsoft.Extensions.Options;

namespace Aiursoft.AlertCenter.Services;

/// <summary>
/// Dispatches voice alert calls to connected rooted Android dialer devices over WebSocket and
/// maps the reported call_status to VoiceCallOutcome. Outcome semantics match the Tencent Cloud
/// sender: uncertain results stay Unknown (never auto-retried), explicit rejections are Rejected
/// (retryable by an administrator).
/// </summary>
public sealed class AndroidDialerVoiceSender(
    AndroidDialerRegistry registry,
    IOptions<VoiceSettings> options,
    ILogger<AndroidDialerVoiceSender> logger) : IVoiceSender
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

        var dialer = settings.AndroidDialer!;
        var failed = new List<string>();

        foreach (var phoneNumber in message.PhoneNumbers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Persist the uncertain outcome before the command can reach the device.
            if (message.RecordOutcomeAsync != null)
                await message.RecordOutcomeAsync(phoneNumber, VoiceCallOutcome.Unknown);

            var outcome = VoiceCallOutcome.Unknown;
            try
            {
                var connection = registry.PickOnlineDevice(message.TemplateId);
                if (connection == null)
                {
                    // No dialer device is online: an explicit, retryable rejection.
                    outcome = VoiceCallOutcome.Rejected;
                    logger.LogWarning(
                        "No Android dialer device is online for clip {Clip}; {Phone} is marked as rejected",
                        message.TemplateId,
                        SmsChannelAdapter.MaskPhoneNumber(phoneNumber));
                }
                else
                {
                    var commandId = Guid.NewGuid().ToString("N");
                    var result = await DispatchAsync(connection, commandId, phoneNumber, message.TemplateId, dialer, cancellationToken);
                    outcome = MapOutcome(result);
                    logger.LogInformation(
                        "Android dialer device {DeviceId} completed command {CommandId} for {Phone} (status={Status}, outcome={Outcome}, durationSec={DurationSec})",
                        connection.DeviceId, commandId, SmsChannelAdapter.MaskPhoneNumber(phoneNumber),
                        result.Status, outcome, result.DurationSec);
                    if (outcome == VoiceCallOutcome.Unknown)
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
                failed.Add($"{SmsChannelAdapter.MaskPhoneNumber(phoneNumber)}: timed out after {dialer.DispatchTimeoutSeconds}s waiting for the dialer device");
            }
            catch (WebSocketException)
            {
                failed.Add($"{SmsChannelAdapter.MaskPhoneNumber(phoneNumber)}: dialer device connection dropped");
            }

            if (outcome != VoiceCallOutcome.Unknown && message.RecordOutcomeAsync != null)
                await message.RecordOutcomeAsync(phoneNumber, outcome);
        }

        if (failed.Count > 0)
        {
            throw new VoiceDeliveryException($"Android dialer failed for {failed.Count} recipient(s): {string.Join("; ", failed)}");
        }
    }

    private async Task<AndroidDialerCallResult> DispatchAsync(
        AndroidDialerDeviceConnection connection,
        string commandId,
        string phoneNumber,
        string clipKey,
        AndroidDialerSettings dialer,
        CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<AndroidDialerCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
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

    internal static VoiceCallOutcome MapOutcome(AndroidDialerCallResult result) =>
        result.Outcome?.Trim().ToLowerInvariant() switch
        {
            "accepted" => VoiceCallOutcome.Accepted,
            "rejected" => VoiceCallOutcome.Rejected,
            _ => VoiceCallOutcome.Unknown
        };

    private static string DescribeUncertain(AndroidDialerCallResult result)
    {
        var reason = string.IsNullOrWhiteSpace(result.Reason) ? null : result.Reason.Trim();
        return reason ?? $"uncertain result (status={result.Status})";
    }
}