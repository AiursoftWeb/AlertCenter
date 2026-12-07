using Aiursoft.AlertCenter.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.AlertCenter.Services;

public class PushDeliveryProcessor(TemplateDbContext db, IEnumerable<INotificationChannelAdapter> adapters, ILogger<PushDeliveryProcessor> logger, IStringLocalizer<PushDeliveryProcessor> localizer)
{
    public async Task ProcessAsync(Guid id, CancellationToken cancellationToken)
    {
        // Claim the delivery atomically so workers and manual retries cannot send it concurrently.
        var claimed = await db.PushDeliveries.Where(delivery => delivery.Id == id && delivery.Status == PushDelivery.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(delivery => delivery.Status, PushDelivery.Sending)
                .SetProperty(delivery => delivery.AttemptedAtUtc, DateTime.UtcNow)
                .SetProperty(delivery => delivery.Attempts, delivery => delivery.Attempts + 1), cancellationToken);
        if (claimed == 0) return;
        var delivery = await db.PushDeliveries.Include(item => item.Channel)
            .Include(item => item.Incident).ThenInclude(incident => incident!.Application)
            .Include(item => item.IncidentEvent).ThenInclude(entry => entry!.Incident).ThenInclude(incident => incident.Application)
            .Include(item => item.OnCallEmail).ThenInclude(snapshot => snapshot!.Recipients)
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (delivery == null) return;
        await db.Entry(delivery).ReloadAsync(cancellationToken);

        // Also suppress previously queued deliveries and manual retries after a downgrade.
        var policy = await new SeverityPolicyStore(db).LoadAsync(cancellationToken);
        if (!policy.Allows(delivery))
        {
            delivery.Status = PushDelivery.Suppressed;
            delivery.Error = null;
            delivery.CompletedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        NotificationDeliveryResult result;
        var channelType = delivery.OnCallEmail?.ChannelType ?? delivery.Channel?.Type;
        var adapter = adapters.SingleOrDefault(item => item.Definition.Key == channelType);
        if (delivery.OnCallEmail == null && delivery.Channel?.IsEnabled != true)
            result = new(false, ErrorMessage: localizer["Channel is disabled. Enable it to retry manually."].Value);
        else if (adapter == null)
            result = new(false, ErrorMessage: localizer["This channel type is currently unavailable."].Value);
        else
        {
            try
            {
                result = await adapter.DeliverAsync(delivery, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError("Delivery {Id} failed with {ExceptionType}.", id, exception.GetType().Name);
                // Discard partially staged notifications when an adapter fails.
                db.ChangeTracker.Clear();
                db.PushDeliveries.Attach(delivery);
                result = new(false, ErrorMessage: localizer["Push execution failed. Please check the channel configuration and try again."].Value);
            }
        }
        delivery.Status = result.Succeeded ? PushDelivery.Succeeded : PushDelivery.Failed;
        delivery.Error = result.ErrorMessage is { Length: > 2000 } error ? error[..2000] : result.ErrorMessage;
        delivery.CompletedAtUtc = DateTime.UtcNow;
        if (channelType == "voice")
        {
            // A timed-out attempt may already have been superseded by a manual retry.
            await db.PushDeliveries.Where(item => item.Id == id && item.Status == PushDelivery.Sending &&
                    item.Attempts == delivery.Attempts)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, delivery.Status)
                    .SetProperty(item => item.Error, delivery.Error)
                    .SetProperty(item => item.CompletedAtUtc, delivery.CompletedAtUtc), cancellationToken);
            db.Entry(delivery).State = EntityState.Detached;
            return;
        }
        // Commit in-app notifications and delivery success in the same transaction.
        await db.SaveChangesAsync(cancellationToken);
    }
}
