using Helpdesk.Application.Notifications;
using Helpdesk.Application.Services.Email;
using Helpdesk.Application.Timeline;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Infrastructure.Ticketing;
using Helpdesk.Shared.DTOs.Notification;
using Helpdesk.Shared.DTOs.Worklog;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Helpdesk.Infrastructure.Email;

/// <summary>Dispatches committed effects in fresh scopes, with bounded, fenced replica claims.</summary>
public sealed class MailboxOutboxDispatcher(IServiceScopeFactory scopes, ILogger<MailboxOutboxDispatcher> logger)
    : BackgroundService
{
    private readonly string owner = Guid.NewGuid().ToString("N");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                await DispatchBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogWarning("Mailbox outbox cycle failed. ErrorCode={ErrorCode}", error.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task<int> DispatchBatchAsync(CancellationToken ct = default)
    {
        IReadOnlyList<Guid> candidates;
        await using (var discovery = scopes.CreateAsyncScope())
            candidates = await discovery.ServiceProvider.GetRequiredService<MailboxOutboxStore>().GetCandidatesAsync(16, ct);
        var completed = 0;
        await Parallel.ForEachAsync(candidates, new ParallelOptions
        {
            MaxDegreeOfParallelism = 4, CancellationToken = ct
        }, async (id, token) =>
        {
            if (await DispatchOneAsync(id, token))
                Interlocked.Increment(ref completed);
        });
        return completed;
    }

    private async Task<bool> DispatchOneAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<MailboxOutboxStore>();
        var claim = await store.TryClaimAsync(id, owner, ct);
        if (claim is null)
            return false;
        bool succeeded;
        bool requiresReview = false;
        string? errorCode = null;
        MailboxSubmissionResult? submission = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            if (claim.Kind == MailboxEffectKind.SelfServiceSubmission)
                return await store.CompleteSelfServiceSubmissionAsync(claim,
                    services.GetRequiredService<SelfServiceSubmissionEffectHandler>(), timeout.Token);
            if (claim.Kind == MailboxEffectKind.SupportGroupAssignment)
                return await store.CompleteSupportGroupAssignmentAsync(claim,
                    services.GetRequiredService<TicketQueueNotificationProcessor>(), timeout.Token);
            var result = await DispatchAsync(claim, services, timeout.Token);
            submission = result;
            succeeded = result.Status is "Accepted by provider" or "Suppressed";
            requiresReview = result.Status is "Needs configuration" or "Needs review" or "Outcome unknown";
            errorCode = result.Status switch
            {
                "Suppressed" => result.ErrorCode == "TicketRecipientScopeChanged" ? result.ErrorCode : "Suppressed",
                "Outcome unknown" => "SubmissionOutcomeUnknown",
                _ => result.ErrorCode
            };
            if (!succeeded && errorCode is null) errorCode = "DeliveryRejected";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Leave the claim to expire. Remote delivery may already have succeeded.
            throw;
        }
        catch (Exception error)
        {
            if (claim.Kind is MailboxEffectKind.SelfServiceSubmission or MailboxEffectKind.SupportGroupAssignment)
                services.GetRequiredService<HelpdeskDbContext>().ChangeTracker.Clear();
            succeeded = false;
            requiresReview = claim.Kind == MailboxEffectKind.Email;
            errorCode = requiresReview ? "DispatchOutcomeUnknown"
                : error is OperationCanceledException ? "DispatchTimedOut" : error.GetType().Name;
        }

        return await store.CompleteAsync(claim, succeeded, errorCode, ct, requiresReview, submission) && succeeded;
    }

    private static async Task<MailboxSubmissionResult> DispatchAsync(MailboxOutboxEffect effect, IServiceProvider services, CancellationToken ct)
    {
        if (services.GetRequiredService<IIngressEffectContext>().IsActive)
            throw new InvalidOperationException("Outbox dispatch cannot run inside an ingress business scope.");
        switch (effect.Kind)
        {
            case MailboxEffectKind.Email:
                var store = services.GetRequiredService<MailboxOutboxStore>();
                var email = store.PrepareEmailForDelivery(effect);
                var queueNotifications = services.GetService<TicketQueueNotificationProcessor>();
                if (queueNotifications != null)
                {
                    var authorized = await queueNotifications.AuthorizeDeliveryAsync(email, ct);
                    if (authorized == null) return new("Suppressed", "TicketRecipientScopeChanged");
                    email = authorized;
                }
                if (email.MailboxId is null)
                    return new("Needs review", email.SenderBindingError ?? "LegacySenderBindingMissing");
                var recipientScopeChanged = false;
                var result = await services.GetRequiredService<MailboxEmailService>().SendPinnedAsync(email.MailboxId.Value,
                    email.OrganizationId, email.TicketId, email.Recipients, email.Cc,
                    email.Subject, email.Html, email.Attachments, email.ReplyTo, effect.Id, ct,
                    email.MailboxConfigurationVersion, email.OutgoingConfigurationVersion, email.Bcc,
                    async token =>
                    {
                        if (queueNotifications != null && email.TicketId != null)
                        {
                            var current = await queueNotifications.AuthorizeDeliveryAsync(email, token);
                            recipientScopeChanged = current == null || !email.Recipients.SequenceEqual(current.Recipients) ||
                                !(email.Cc ?? []).SequenceEqual(current.Cc ?? []) || !email.Bcc.SequenceEqual(current.Bcc);
                            if (recipientScopeChanged) return false;
                        }
                        return await store.TryBeginSubmissionAsync(effect, token);
                    });
                return recipientScopeChanged ? new("Suppressed", "TicketRecipientScopeChanged") : result;
            case MailboxEffectKind.Notification:
                services.GetRequiredService<INotificationEventBus>().Publish(
                    MailboxOutboxStore.Deserialize<NotificationDto>(effect.Payload));
                return new("Accepted by provider");
            case MailboxEffectKind.Timeline:
                var timeline = MailboxOutboxStore.Deserialize<TicketTimelineEventDto>(effect.Payload);
                // Another replica may have delivered an email before its queued Pending
                // publication. Publish the latest durable status instead of regressing the UI.
                if (timeline.EventType == TimelineEventType.EmailDelivery)
                {
                    var current = await services.GetRequiredService<HelpdeskDbContext>().TicketTimelineEvents
                        .AsNoTracking().SingleOrDefaultAsync(x => x.Id == timeline.Id, ct);
                    if (current is not null)
                    {
                        timeline.EmailStatus = current.EmailStatus;
                        timeline.MessageText = current.MessageText;
                        timeline.RetryCount = current.RetryCount;
                        timeline.IsRetryable = current.IsRetryable;
                        timeline.QueueTransitionId = current.QueueTransitionId;
                    }
                }
                else if (timeline.EventType == TimelineEventType.SupportGroupAssignmentEmail)
                {
                    var current = await services.GetRequiredService<HelpdeskDbContext>().TicketTimelineEvents.AsNoTracking()
                        .SingleOrDefaultAsync(row => row.Id == timeline.Id, ct);
                    if (current is null) return new("Suppressed");
                    timeline = TicketTimelineProjection.ToDto(current);
                }
                else if (timeline.EventType is TimelineEventType.Worklog or TimelineEventType.InternalNote)
                {
                    // Retained pre-upgrade publications have numeric Hours but
                    // lack the additive availability/link fields. Publish the
                    // migrated durable snapshot using the exact event identity.
                    var current = await services.GetRequiredService<HelpdeskDbContext>().TicketTimelineEvents
                        .AsNoTracking().SingleOrDefaultAsync(x => x.Id == timeline.Id &&
                            x.TicketId == timeline.TicketId && x.EventType == timeline.EventType, ct);
                    if (current is not null)
                    {
                        timeline.Hours = current.Hours ?? 0;
                        timeline.RecordedHours = current.Hours;
                        timeline.WorkLogId = current.WorkLogId;
                    }
                }
                await services.GetRequiredService<ITimelineEventBus>().PublishAsync(timeline);
                return new("Accepted by provider");
            default:
                throw new InvalidOperationException("Unsupported durable ingress effect kind.");
        }
    }
}
