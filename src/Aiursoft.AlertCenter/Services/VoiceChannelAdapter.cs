using System.Globalization;
using Aiursoft.AlertCenter.Configuration;
using Aiursoft.AlertCenter.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using TencentCloud.Common;
using TencentCloud.Common.Profile;

namespace Aiursoft.AlertCenter.Services;

public sealed record VoiceCallMessage(IReadOnlyList<string> PhoneNumbers, string TemplateId, IReadOnlyList<string> TemplateParams)
{
    internal Func<string, VoiceCallOutcome, Task>? RecordOutcomeAsync { get; init; }
}

internal enum VoiceCallOutcome
{
    Unknown,
    Accepted,
    Rejected
}

public interface IVoiceSender
{
    Task SendAsync(VoiceCallMessage message, CancellationToken cancellationToken = default);
}

public sealed class VoiceDeliveryException(string message) : Exception(message);

public sealed class TencentCloudVoiceSender(IOptions<VoiceSettings> options) : IVoiceSender
{
    // 显式使用 PascalCase 序列化，避免 AiurProtocol 全局设置的 JsonConvert.DefaultSettings 将腾讯云字段转为 camelCase。
    private static readonly JsonSerializerSettings TencentJsonSettings = new()
    {
        ContractResolver = new DefaultContractResolver(),
        NullValueHandling = NullValueHandling.Ignore
    };

    private readonly Lock _clientLock = new();
    private (string SecretId, string SecretKey, string Region, string Endpoint)? _cachedKey;
    private CommonClient? _cachedClient;

    private sealed class SendTtsVoicePayload
    {
        public string VoiceSdkAppid { get; init; } = string.Empty;
        public string TemplateId { get; init; } = string.Empty;
        public string CalledNumber { get; init; } = string.Empty;
        public string[]? TemplateParamSet { get; init; }
        public int PlayTimes { get; init; } = 2;
    }

    private sealed class SendTtsVoiceApiResponse
    {
        public SendTtsVoiceResult? Response { get; init; }
    }

    private sealed class SendTtsVoiceResult
    {
        public SendTtsVoiceStatus? SendStatus { get; init; }
    }

    private sealed class SendTtsVoiceStatus
    {
        public string? CallId { get; init; }
    }

    private CommonClient GetOrCreateClient(VoiceSettings settings)
    {
        var secretId = settings.SecretId.Trim();
        var secretKey = settings.SecretKey.Trim();
        var region = settings.Region.Trim();
        var rawEndpoint = string.IsNullOrWhiteSpace(settings.Endpoint) ? "vms.tencentcloudapi.com" : settings.Endpoint.Trim();
        var key = (secretId, secretKey, region, rawEndpoint);

        lock (_clientLock)
        {
            if (_cachedClient != null && _cachedKey == key)
            {
                return _cachedClient;
            }

            var credential = new Credential
            {
                SecretId = secretId,
                SecretKey = secretKey
            };

            var useHttp = rawEndpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
            var host = (useHttp
                ? rawEndpoint["http://".Length..]
                : rawEndpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? rawEndpoint["https://".Length..]
                    : rawEndpoint).TrimEnd('/');

            var clientProfile = new ClientProfile
            {
                HttpProfile = new HttpProfile
                {
                    Endpoint = host,
                    Protocol = useHttp ? HttpProfile.REQ_HTTP : HttpProfile.REQ_HTTPS,
                    Timeout = 10
                }
            };

            _cachedClient = new CommonClient("vms", "2020-09-02", credential, region, clientProfile);
            _cachedKey = key;
            return _cachedClient;
        }
    }

    public async Task SendAsync(VoiceCallMessage message, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        if (!settings.TryValidate(out var error))
        {
            throw new InvalidOperationException(error);
        }

        var client = GetOrCreateClient(settings);
        var failed = new List<string>();

        // 腾讯云 SendTtsVoice 单次仅支持一个被叫号码；逐个拨打并汇总失败，避免单个号码异常阻断其他值班人员接听。
        foreach (var phoneNumber in message.PhoneNumbers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var payload = new SendTtsVoicePayload
            {
                VoiceSdkAppid = settings.VoiceSdkAppid.Trim(),
                TemplateId = message.TemplateId.Trim(),
                CalledNumber = phoneNumber,
                TemplateParamSet = message.TemplateParams.Count > 0 ? message.TemplateParams.ToArray() : null,
                PlayTimes = settings.PlayTimes
            };

            // Persist the uncertain outcome before the request can reach Tencent Cloud.
            if (message.RecordOutcomeAsync != null)
                await message.RecordOutcomeAsync(phoneNumber, VoiceCallOutcome.Unknown);

            var outcome = VoiceCallOutcome.Unknown;
            try
            {
                var payloadJson = JsonConvert.SerializeObject(payload, TencentJsonSettings);
                var rawResponse = await client.CallAsync(new CommonRequest(payloadJson), "SendTtsVoice");
                var response = JsonConvert.DeserializeObject<SendTtsVoiceApiResponse>(rawResponse, TencentJsonSettings)?.Response;
                if (string.IsNullOrWhiteSpace(response?.SendStatus?.CallId))
                {
                    failed.Add($"{SmsChannelAdapter.MaskPhoneNumber(phoneNumber)}: empty response without CallId");
                }
                else
                {
                    outcome = VoiceCallOutcome.Accepted;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TencentCloudSDKException exception) when (exception.InnerException is OperationCanceledException or TimeoutException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                failed.Add($"{SmsChannelAdapter.MaskPhoneNumber(phoneNumber)}: timed out");
            }
            catch (OperationCanceledException)
            {
                failed.Add($"{SmsChannelAdapter.MaskPhoneNumber(phoneNumber)}: timed out");
            }
            catch (TencentCloudSDKException exception)
            {
                if (!string.IsNullOrWhiteSpace(exception.RequestId) && IsExplicitRejection(exception.ErrorCode))
                    outcome = VoiceCallOutcome.Rejected;
                failed.Add($"{SmsChannelAdapter.MaskPhoneNumber(phoneNumber)}: {exception.ErrorCode ?? "result unknown"}");
            }

            if (outcome != VoiceCallOutcome.Unknown && message.RecordOutcomeAsync != null)
                await message.RecordOutcomeAsync(phoneNumber, outcome);
        }

        if (failed.Count > 0)
        {
            throw new VoiceDeliveryException($"Tencent Cloud VMS failed for {failed.Count} recipient(s): {string.Join("; ", failed)}");
        }
    }

    // Treat every unrecognized provider error as an uncertain outcome.
    internal static bool IsExplicitRejection(string? code) =>
        code is "InvalidParameter" or "InvalidParameterValue" or "MissingParameter" or "AuthFailure"
            or "UnauthorizedOperation" or "RequestLimitExceeded" or "UnsupportedOperation"
            or "LimitExceeded.DeliveryFrequencyLimit"
            or "FailedOperation.InsufficientBalanceInVoicePackage"
            or "FailedOperation.PhonenumberUnappliedOrExpired"
            or "FailedOperation.TemplateIncorrectOrUnapproved"
            or "FailedOperation.ContainSensitiveWord"
            or "FailedOperation.InvalidJsonParameters"
            or "FailedOperation.InvalidParameters"
            or "FailedOperation.JsonParseFail"
            or "FailedOperation.FailResolvePacket"
        || code?.StartsWith("InvalidParameter.", StringComparison.Ordinal) == true
        || code?.StartsWith("InvalidParameterValue.", StringComparison.Ordinal) == true
        || code?.StartsWith("AuthFailure.", StringComparison.Ordinal) == true
        || code?.StartsWith("UnauthorizedOperation.", StringComparison.Ordinal) == true
        || code?.StartsWith("RequestLimitExceeded.", StringComparison.Ordinal) == true;
}

public class VoiceChannelAdapter(
    TemplateDbContext db,
    IVoiceSender sender,
    IOptions<VoiceSettings> options,
    IStringLocalizer<VoiceChannelAdapter> localizer) : INotificationChannelAdapter
{
    public ChannelTypeDefinition Definition { get; } = options.Value.UseCustomDialer
        ? new(
            "voice",
            localizer["Phone Call (Custom Dialer)"].Value,
            localizer["Place voice call alerts via a custom dialer service over the standardized WebSocket interface to the bound phone numbers of selected users and user groups."].Value,
            "phone-call",
            false)
        : new(
            "voice",
            localizer["Phone Call (Tencent Cloud)"].Value,
            localizer["Place voice call alerts via Tencent Cloud VMS to the bound phone numbers of selected users and user groups."].Value,
            "phone-call",
            false);

    public async Task<NotificationDeliveryResult> DeliverAsync(PushDelivery delivery, CancellationToken cancellationToken = default)
    {
        if (delivery.IncidentEvent is { Type: not IncidentTimelineEntry.Reopened, IsEscalation: false })
        {
            return new(false, ErrorMessage: localizer["Phone call notifications are only placed when an incident is created, escalated, or reopened."].Value);
        }

        var outcomes = ReadOutcomes(delivery);
        List<string> phoneNumbers;
        if (delivery.Attempts > 1 || outcomes.Count > 0)
        {
            phoneNumbers = outcomes.Where(pair => pair.Value == VoiceCallOutcome.Rejected)
                .Select(pair => pair.Key).ToList();
            if (phoneNumbers.Count == 0)
                return new(false, ErrorMessage: localizer["No phone calls are eligible for retry."].Value);
        }
        else if (delivery.OnCallEmail is { } snapshot)
        {
            if (snapshot.ValidationError != null) return new(false, ErrorMessage: snapshot.ValidationError);
            phoneNumbers = ExtractUniquePhoneNumbers(snapshot.Recipients.Select(engineer => engineer.PhoneNumber));
            if (phoneNumbers.Count == 0)
            {
                return new(false, ErrorMessage: localizer["The on-call phone call recipient snapshot has no valid phone numbers; cannot re-select the current OCE delivery."].Value);
            }
        }
        else
        {
            var recipientIds = await db.PushDeliveryRecipients
                .Where(recipient => recipient.DeliveryId == delivery.Id)
                .Select(recipient => recipient.UserId)
                .ToListAsync(cancellationToken);

            if (recipientIds.Count == 0)
            {
                return new(false, ErrorMessage: localizer["No users available to receive phone call notifications. Please configure recipient users or user groups."].Value);
            }

            var rawPhones = await db.Users.AsNoTracking()
                .Where(user => recipientIds.Contains(user.Id) && user.PhoneNumber != null && user.PhoneNumber != string.Empty)
                .Select(user => user.PhoneNumber!)
                .ToListAsync(cancellationToken);

            phoneNumbers = ExtractUniquePhoneNumbers(rawPhones);
            if (phoneNumbers.Count == 0)
            {
                return new(false, ErrorMessage: localizer["None of the target recipients have a valid phone number bound. Ask users to bind their phone number in Profile Settings."].Value);
            }
        }

        var templateId = options.Value.ResolveTemplateId(delivery.IncidentEvent?.Type);
        if (string.IsNullOrWhiteSpace(templateId))
        {
            return new(false, ErrorMessage: options.Value.UseCustomDialer
                ? localizer["Custom dialer audio clip key is not configured for this notification type. Please check Voice:CustomDialer:Clips settings."].Value
                : localizer["Tencent Cloud VMS template ID is not configured for this notification type. Please check Voice:Templates settings."].Value);
        }

        try
        {
            var message = CreateMessage(phoneNumbers, templateId) with
            {
                RecordOutcomeAsync = async (number, outcome) =>
                {
                    outcomes[number] = outcome;
                    var serialized = System.Text.Json.JsonSerializer.Serialize(outcomes);
                    var hasRejections = outcomes.ContainsValue(VoiceCallOutcome.Rejected);
                    var updated = await db.PushDeliveries
                        .Where(item => item.Id == delivery.Id && item.Status == PushDelivery.Sending &&
                            item.Attempts == delivery.Attempts)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(item => item.VoiceCallOutcomes, serialized)
                            .SetProperty(item => item.HasRejectedVoiceCalls, hasRejections), cancellationToken);
                    if (updated == 0)
                        throw new VoiceDeliveryException("The phone call delivery is no longer active.");
                }
            };
            await sender.SendAsync(message, cancellationToken);
            return outcomes.ContainsValue(VoiceCallOutcome.Unknown)
                ? new(false, ErrorMessage: localizer["Some phone calls have an unknown result and will not be retried."].Value)
                : new(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new(false, ErrorMessage: localizer["Phone call request timed out. Some recipients may have received the call; please verify and retry."].Value);
        }
        catch (InvalidOperationException)
        {
            return new(false, ErrorMessage: options.Value.UseCustomDialer
                ? localizer["Invalid custom dialer service configuration. Please check Voice:CustomDialer settings."].Value
                : localizer["Invalid Tencent Cloud VMS configuration. Please check Voice settings."].Value);
        }
        catch (VoiceDeliveryException exception)
        {
            return new(false, ErrorMessage: exception.Message);
        }
        catch (TencentCloudSDKException exception) when (exception.InnerException is OperationCanceledException or TimeoutException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            return new(false, ErrorMessage: localizer["Phone call request timed out. Some recipients may have received the call; please verify and retry."].Value);
        }
        catch (TencentCloudSDKException exception)
        {
            return new(false, ErrorMessage: string.Format(
                CultureInfo.InvariantCulture,
                localizer["Tencent Cloud VMS API error: {0}"].Value,
                exception.Message));
        }
    }

    // 腾讯云语音通知仅支持全明文模板（不支持模板变量），因此不传递 TemplateParamSet。
    internal static VoiceCallMessage CreateMessage(IReadOnlyList<string> phoneNumbers, string templateId) =>
        new(phoneNumbers, templateId, []);

    internal static IEnumerable<string> GetRejectedPhoneNumbers(PushDelivery delivery) =>
        ReadOutcomes(delivery).Where(pair => pair.Value == VoiceCallOutcome.Rejected).Select(pair => pair.Key);

    private static Dictionary<string, VoiceCallOutcome> ReadOutcomes(PushDelivery delivery) =>
        delivery.VoiceCallOutcomes == null
            ? new(StringComparer.Ordinal)
            : System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, VoiceCallOutcome>>(delivery.VoiceCallOutcomes)
                ?? new(StringComparer.Ordinal);

    private static List<string> ExtractUniquePhoneNumbers(IEnumerable<string?> rawPhones)
    {
        var result = new List<string>();
        foreach (var rawPhone in rawPhones)
        {
            if (SmsChannelAdapter.TryNormalizePhoneNumber(rawPhone, out var normalized, out _) &&
                !result.Contains(normalized, StringComparer.Ordinal))
            {
                result.Add(normalized);
            }
        }
        return result;
    }
}
