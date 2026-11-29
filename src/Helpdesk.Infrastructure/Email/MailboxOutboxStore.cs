using System.Text.Json;
using Helpdesk.Application.Services.Email;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Infrastructure.Ticketing;
using Helpdesk.Shared.DTOs.Worklog;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.Infrastructure.Email;

public sealed class MailboxOutboxStore(HelpdeskDbContext db, IIngressEffectContext context, TimeProvider timeProvider,
    IDataProtectionProvider? publicLinkKeys = null, QueueNotificationEligibility? queueEligibility = null)
{
    public const int MaximumAttempts = 5;
    private static readonly TimeSpan ClaimDuration = TimeSpan.FromMinutes(5);

    public void StageSelfServiceSubmission(SelfServiceSubmissionEffect effect)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Self-service effects require the request transaction.");

        db.Set<MailboxOutboxEffect>().Add(new MailboxOutboxEffect
        {
            EffectKey = $"self-service:{effect.RequestId}",
            Kind = MailboxEffectKind.SelfServiceSubmission,
            Payload = JsonSerializer.Serialize(effect),
            AvailableUnixMilliseconds = timeProvider.GetUtcNow().ToUnixTimeMilliseconds()
        });
    }

    public Task<bool> OwnsDeliveryHistoryAsync(Guid deliveryEventId, CancellationToken ct = default) =>
        db.Set<MailboxOutboxEffect>().AsNoTracking().AnyAsync(x =>
            x.Kind == MailboxEffectKind.Email && x.DeliveryEventId == deliveryEventId, ct);

    public async Task<MailboxOutboxEffect> QueueDirectAsync(IngressEmailEffect email, CancellationToken ct)
    {
        if (context.IsActive) throw new InvalidOperationException("Ingress mail must use its receipt transaction.");
        await ValidateDeliveryBindingAsync(email, ct);
        var now = timeProvider.GetUtcNow();
        var row = new MailboxOutboxEffect
        {
            Kind = MailboxEffectKind.Email, EffectKey = $"direct:{Guid.NewGuid():N}",
            AvailableUnixMilliseconds = now.ToUnixTimeMilliseconds(),
            DeliveryEventId = email.TimelineDeliveryId
        };
        row.DispatchGroup = EmailDispatchGroup(email.MailboxId, row.Id);
        if (email.TimelineDeliveryId is null && !email.SuppressTimeline && !string.IsNullOrWhiteSpace(email.TicketId))
        {
            var delivery = new TicketTimelineEvent
            {
                TicketId = email.TicketId, EventType = TimelineEventType.EmailDelivery,
                WorkLogId = email.WorkLogId,
                QueueTransitionId = await QueueTransitionIdAsync(email.SupportDeliveryId, ct),
                CreatedUtc = now, CreatedByUserId = "system", CreatedByUserName = "System",
                EmailStatus = EmailDeliveryStatus.Pending, EmailRecipient = string.Join(",", email.Recipients),
                MessageText = "Email queued for delivery."
            };
            db.TicketTimelineEvents.Add(delivery);
            row.DeliveryEventId = delivery.Id;
            email = email with { TimelineDeliveryId = delivery.Id, SuppressTimeline = true };
        }
        row.Payload = SerializeEmail(email, row.Id);
        if (row.Payload.Length > 24 * 1024 * 1024)
            throw new InvalidOperationException("Email delivery payload exceeds the durable queue limit.");
        db.Set<MailboxOutboxEffect>().Add(row);
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        context.Validate();
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Ingress effects must be flushed in the receipt business transaction.");
        var now = timeProvider.GetUtcNow();
        foreach (var effect in context.Effects)
        {
            var row = new MailboxOutboxEffect
            {
                ReceiptId = context.ReceiptId, EffectKey = effect.Key, Kind = effect.Kind,
                Payload = effect.Payload, AvailableUnixMilliseconds = now.ToUnixTimeMilliseconds()
            };
            if (effect.Kind == MailboxEffectKind.Email)
            {
                var email = Deserialize<IngressEmailEffect>(effect.Payload);
                await ValidateDeliveryBindingAsync(email, ct);
                row.DispatchGroup = EmailDispatchGroup(email.MailboxId, row.Id);
                if (email.TimelineDeliveryId is null && !email.SuppressTimeline && !string.IsNullOrWhiteSpace(email.TicketId))
                {
                    var delivery = new TicketTimelineEvent
                    {
                        TicketId = email.TicketId, EventType = TimelineEventType.EmailDelivery,
                        WorkLogId = email.WorkLogId,
                        QueueTransitionId = await QueueTransitionIdAsync(email.SupportDeliveryId, ct),
                        CreatedUtc = now, CreatedByUserId = "system", CreatedByUserName = "System",
                        EmailStatus = EmailDeliveryStatus.Pending, EmailRecipient = string.Join(",", email.Recipients),
                        MessageText = "Email queued for delivery."
                    };
                    db.TicketTimelineEvents.Add(delivery);
                    email = email with { TimelineDeliveryId = delivery.Id, SuppressTimeline = true };
                    if (delivery.QueueTransitionId is null)
                        AddTimelineEffect(row.ReceiptId, row.EffectKey + ":pending", delivery, now.ToUnixTimeMilliseconds());
                }
                row.DeliveryEventId = email.TimelineDeliveryId;
                row.Payload = SerializeEmail(email, row.Id);
            }
            db.Set<MailboxOutboxEffect>().Add(row);
        }
        await db.SaveChangesAsync(ct);
    }

    private string SerializeEmail(IngressEmailEffect email, Guid deliveryId) => JsonSerializer.Serialize(email with
    {
        Subject = PublicLinkMailContent.Protect(email.Subject, deliveryId, publicLinkKeys),
        Html = PublicLinkMailContent.Protect(email.Html, deliveryId, publicLinkKeys)
    });

    internal IngressEmailEffect PrepareEmailForDelivery(MailboxOutboxEffect effect)
    {
        var email = Deserialize<IngressEmailEffect>(effect.Payload);
        return email with
        {
            Subject = PublicLinkMailContent.Unprotect(email.Subject, effect.Id, publicLinkKeys),
            Html = PublicLinkMailContent.Unprotect(email.Html, effect.Id, publicLinkKeys)
        };
    }

    private async Task ValidateDeliveryBindingAsync(IngressEmailEffect email, CancellationToken ct)
    {
        if (email.WorkLogId is { } worklogId)
        {
            var worklog = await db.WorkLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == worklogId, ct)
                ?? db.ChangeTracker.Entries<WorkLog>()
                    .Where(x => x.State == Microsoft.EntityFrameworkCore.EntityState.Added && x.Entity.Id == worklogId)
                    .Select(x => x.Entity).SingleOrDefault();
            if (worklog is null || worklog.TicketId != email.TicketId || worklog.IsInternalNote)
                throw new InvalidOperationException("Delivery requires the exact public worklog for this ticket.");
        }

        if (email.TimelineDeliveryId is not { } timelineId)
        {
            if (email.SuppressTimeline && !string.IsNullOrWhiteSpace(email.TicketId))
                throw new InvalidOperationException("Ticket email requires its canonical delivery history.");
            return;
        }

        var delivery = await db.TicketTimelineEvents.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == timelineId, ct)
            ?? db.ChangeTracker.Entries<TicketTimelineEvent>()
                .Where(x => x.State == Microsoft.EntityFrameworkCore.EntityState.Added && x.Entity.Id == timelineId)
                .Select(x => x.Entity).SingleOrDefault();
        if (delivery is null || delivery.EventType != TimelineEventType.EmailDelivery ||
            string.IsNullOrWhiteSpace(email.TicketId) || delivery.TicketId != email.TicketId ||
            delivery.EmailStatus != EmailDeliveryStatus.Pending ||
            delivery.WorkLogId != email.WorkLogId)
            throw new InvalidOperationException("Delivery history does not match the pending ticket email.");

        if (db.ChangeTracker.Entries<MailboxOutboxEffect>().Any(x =>
                x.State == Microsoft.EntityFrameworkCore.EntityState.Added && x.Entity.DeliveryEventId == timelineId) ||
            await db.Set<MailboxOutboxEffect>().AsNoTracking().AnyAsync(x => x.DeliveryEventId == timelineId, ct))
            throw new InvalidOperationException("Delivery history already has a durable owner; use its supported retry flow.");
    }

    public async Task<IReadOnlyList<Guid>> GetCandidatesAsync(int count, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var limit = Math.Clamp(count, 1, 64);
        var due = db.Set<MailboxOutboxEffect>().AsNoTracking()
            .Where(x => (x.State == MailboxEffectState.Pending && x.AvailableUnixMilliseconds <= now)
                || ((x.State == MailboxEffectState.InFlight || x.State == MailboxEffectState.Submitting) && x.LeaseExpiresUnixMilliseconds <= now));
        var other = await due.Where(x => x.Kind != MailboxEffectKind.Email)
            .OrderBy(x => x.AvailableUnixMilliseconds).ThenBy(x => x.EffectKey)
            .Take(Math.Min(4, limit)).Select(x => x.Id).ToListAsync(ct);
        var capacity = limit - other.Count;
        var emailDue = due.Where(x => x.Kind == MailboxEffectKind.Email);
        var emailHeads = capacity == 0 ? [] : await emailDue
            .Where(x => x.Id == emailDue.Where(candidate => candidate.DispatchGroup == x.DispatchGroup)
                .OrderBy(candidate => candidate.AvailableUnixMilliseconds)
                .ThenBy(candidate => candidate.EffectKey).Select(candidate => candidate.Id).FirstOrDefault())
            .OrderBy(x => x.AvailableUnixMilliseconds).ThenBy(x => x.EffectKey)
            .Take(capacity).Select(x => x.Id).ToListAsync(ct);
        var selected = other.Concat(emailHeads).ToList();
        if (selected.Count < limit)
        {
            var additional = await due.Where(x => !selected.Contains(x.Id))
                .OrderBy(x => x.AvailableUnixMilliseconds).ThenBy(x => x.EffectKey)
                .Take(limit - selected.Count).Select(x => x.Id).ToListAsync(ct);
            selected.AddRange(additional);
        }
        return selected;
    }

    public async Task<MailboxOutboxEffect?> TryClaimAsync(Guid id, string owner, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var row = await db.Set<MailboxOutboxEffect>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (row is null || row.State is MailboxEffectState.Completed or MailboxEffectState.Exhausted or MailboxEffectState.NeedsReview or MailboxEffectState.Cancelled or MailboxEffectState.Removed)
            return null;
        if (row.Kind == MailboxEffectKind.Email && row.State is (MailboxEffectState.InFlight or MailboxEffectState.Submitting) &&
            row.LeaseExpiresUnixMilliseconds <= now)
        {
            await HoldExpiredEmailAsync(row, now, ct);
            return null;
        }
        if (row.Attempts >= MaximumAttempts)
        {
            await ExhaustExpiredAsync(row, now, ct);
            return null;
        }
        // Older workers have no submission gate. Their unexpired claims must remain non-cancellable.
        if (row.Kind == MailboxEffectKind.Email) owner = "pre-submit:" + owner;
        var nextFence = checked(row.Fence + 1);
        var expires = checked(now + (long)ClaimDuration.TotalMilliseconds);
        var changed = await db.Set<MailboxOutboxEffect>()
            .Where(x => x.Id == id && x.Fence == row.Fence && x.Attempts < MaximumAttempts
                && ((x.State == MailboxEffectState.Pending && x.AvailableUnixMilliseconds <= now)
                    || ((x.State == MailboxEffectState.InFlight || x.State == MailboxEffectState.Submitting) && x.LeaseExpiresUnixMilliseconds <= now)))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Owner, owner)
                .SetProperty(x => x.Fence, nextFence).SetProperty(x => x.State, MailboxEffectState.InFlight)
                .SetProperty(x => x.Attempts, x => x.Attempts + 1)
                .SetProperty(x => x.LeaseExpiresUnixMilliseconds, expires), ct);
        if (changed != 1)
            return null;
        row.Owner = owner;
        row.Fence = nextFence;
        row.State = MailboxEffectState.InFlight;
        row.Attempts++;
        row.LeaseExpiresUnixMilliseconds = expires;
        return row;
    }

    /// <summary>Linearization point before transport submission. Cancellation and this CAS have one winner.</summary>
    public async Task<bool> TryBeginSubmissionAsync(MailboxOutboxEffect claim, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        return await db.Set<MailboxOutboxEffect>()
            .Where(x => x.Id == claim.Id && x.Kind == MailboxEffectKind.Email &&
                x.State == MailboxEffectState.InFlight && x.Owner == claim.Owner && x.Fence == claim.Fence &&
                x.LeaseExpiresUnixMilliseconds > now)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.State, MailboxEffectState.Submitting), ct) == 1;
    }

    public Task<bool> CompleteAsync(MailboxOutboxEffect claim, bool succeeded, string? errorCode, CancellationToken ct) =>
        CompleteAsync(claim, succeeded, errorCode, ct, false);

    public Task<bool> CompleteAsync(MailboxOutboxEffect claim, bool succeeded, string? errorCode, CancellationToken ct,
        bool requiresReview, MailboxSubmissionResult? submission = null) =>
        CompleteAsync(claim, succeeded, errorCode, ct, requiresReview, submission, null);

    internal Task<bool> CompleteSelfServiceSubmissionAsync(MailboxOutboxEffect claim,
        SelfServiceSubmissionEffectHandler handler, CancellationToken ct) =>
        CompleteAsync(claim, true, null, ct, false, null, token => handler.ApplyAsync(claim, token));

    internal Task<bool> CompleteSupportGroupAssignmentAsync(MailboxOutboxEffect claim,
        TicketQueueNotificationProcessor processor, CancellationToken ct) =>
        CompleteAsync(claim, true, null, ct, false, null,
            token => processor.DispatchAssignmentAsync(Deserialize<string>(claim.Payload), token));

    private async Task<bool> CompleteAsync(MailboxOutboxEffect claim, bool succeeded, string? errorCode,
        CancellationToken ct, bool requiresReview, MailboxSubmissionResult? submission, Func<CancellationToken, Task>? apply)
    {
        var now = timeProvider.GetUtcNow();
        var milliseconds = now.ToUnixTimeMilliseconds();
        if (!succeeded && submission?.AcceptedRecipients?.Count > 0)
        {
            requiresReview = true;
            errorCode = "SmtpPartialRecipientAcceptance";
        }
        var state = succeeded ? MailboxEffectState.Completed
            : requiresReview ? MailboxEffectState.NeedsReview
            : claim.Attempts >= MaximumAttempts ? MailboxEffectState.Exhausted : MailboxEffectState.Pending;
        var nextAttempt = milliseconds + (long)TimeSpan.FromSeconds(30 * Math.Pow(2, claim.Attempts - 1)).TotalMilliseconds;
        var recipientOutcomeJson = submission is { AcceptedRecipients: not null } or { RejectedRecipients: not null }
            ? JsonSerializer.Serialize(new MailboxRecipientOutcome(
                submission.AcceptedRecipients?.ToArray() ?? [], submission.RejectedRecipients?.ToArray() ?? []))
            : null;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = await db.Set<MailboxOutboxEffect>()
            .Where(x => x.Id == claim.Id && x.Owner == claim.Owner && x.Fence == claim.Fence
                && (x.State == MailboxEffectState.InFlight || x.State == MailboxEffectState.Submitting) && x.LeaseExpiresUnixMilliseconds > milliseconds)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, state)
                .SetProperty(x => x.Owner, (string?)null).SetProperty(x => x.LeaseExpiresUnixMilliseconds, 0L)
                .SetProperty(x => x.AvailableUnixMilliseconds, nextAttempt)
                .SetProperty(x => x.LastErrorCode, errorCode)
                .SetProperty(x => x.RecipientOutcomeJson, recipientOutcomeJson), ct);
        if (changed != 1)
            return false;
        if (apply is not null)
            await apply(ct);
        if (state == MailboxEffectState.Exhausted)
            await RecordAssignmentFailureAsync(claim, now, ct);
        await UpdateDeliveryAsync(claim, succeeded, state, errorCode, now, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<bool> RetryForTimelineAsync(Guid timelineId, CancellationToken ct, string? actor = null, string? reason = null)
    {
        var row = await db.Set<MailboxOutboxEffect>().AsNoTracking().SingleOrDefaultAsync(x => x.DeliveryEventId == timelineId, ct);
        if (row is null)
            return false;
        if (row.Kind != MailboxEffectKind.Email)
            throw new InvalidOperationException("This delivery has no email outbox owner.");
        if (row.State is not (MailboxEffectState.Exhausted or MailboxEffectState.NeedsReview))
            throw new InvalidOperationException("This delivery is no longer available for retry.");
        if (row.RecipientOutcomeJson is not null)
        {
            MailboxRecipientOutcome recipients;
            try
            {
                recipients = JsonSerializer.Deserialize<MailboxRecipientOutcome>(row.RecipientOutcomeJson)
                    ?? throw new JsonException("Missing recipient outcome.");
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("Recipient outcomes require review before retry.");
            }
            if (recipients.AcceptedRecipients is null || recipients.RejectedRecipients is null)
                throw new InvalidOperationException("Recipient outcomes require review before retry.");
            if (recipients.AcceptedRecipients.Length > 0)
                throw new InvalidOperationException("Accepted recipients require individual review before retry.");
        }
        if (row.State == MailboxEffectState.NeedsReview &&
            row.LastErrorCode is not ("OutgoingNotConfigured" or "OutgoingDisabled" or
                "SmtpCredentialMissing" or "GraphCredentialMissing" or "ReplyToMismatch"))
            throw new InvalidOperationException("This delivery requires sender or recipient review before retry.");
        if (row.LastErrorCode is "DispatchOutcomeUnknown" or "SubmissionOutcomeUnknown" or
            "SmtpPartialRecipientAcceptance")
            throw new InvalidOperationException("The previous delivery outcome is uncertain; check the recipient before retrying.");
        IngressEmailEffect email;
        try { email = Deserialize<IngressEmailEffect>(row.Payload); }
        catch (JsonException) { throw new InvalidOperationException("The delivery payload requires review before retry."); }
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        SupportNotificationDelivery? supportDelivery = null;
        if (email.SupportDeliveryId is { } supportId)
        {
            supportDelivery = await db.SupportNotificationDeliveries.AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == supportId && row.Status == SupportNotificationDeliveryStatus.Failed, ct);
            if (supportDelivery is null)
                throw new InvalidOperationException("The support notification is no longer failed.");
            if (supportDelivery.QueueTransitionId is not null &&
                (queueEligibility is null || !await queueEligibility.CanDeliverAsync(supportDelivery, ct)))
                throw new InvalidOperationException("The support group assignment or recipient access changed.");
        }
        var changed = await db.Set<MailboxOutboxEffect>()
            .Where(x => x.Id == row.Id && x.DeliveryEventId == timelineId && x.Kind == MailboxEffectKind.Email &&
                x.State == row.State && x.Fence == row.Fence && x.Payload == row.Payload &&
                x.LastErrorCode == row.LastErrorCode && x.RecipientOutcomeJson == row.RecipientOutcomeJson)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, MailboxEffectState.Pending)
                .SetProperty(x => x.Attempts, 0).SetProperty(x => x.Fence, x => x.Fence + 1)
                .SetProperty(x => x.Owner, (string?)null).SetProperty(x => x.LeaseExpiresUnixMilliseconds, 0L)
                .SetProperty(x => x.AvailableUnixMilliseconds, now).SetProperty(x => x.LastErrorCode, (string?)null)
                .SetProperty(x => x.RecipientOutcomeJson, (string?)null), ct);
        if (changed != 1)
            throw new InvalidOperationException("Delivery changed during retry; refresh before trying again.");
        var timelineChanged = await db.TicketTimelineEvents.Where(x => x.Id == timelineId &&
                x.EventType == TimelineEventType.EmailDelivery && x.EmailStatus == EmailDeliveryStatus.Failed)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.EmailStatus, EmailDeliveryStatus.Pending)
                .SetProperty(x => x.RetryError, (string?)null), ct);
        if (timelineChanged != 1)
            throw new InvalidOperationException("Delivery timeline changed during retry; refresh before trying again.");
        if (email.SupportDeliveryId is { } deliveryId)
        {
            var supportChanged = await db.SupportNotificationDeliveries
                .Where(x => x.Id == deliveryId && x.Status == SupportNotificationDeliveryStatus.Failed)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, SupportNotificationDeliveryStatus.Pending)
                    .SetProperty(x => x.FailureReason, (string?)null)
                    .SetProperty(x => x.FailedUtc, (DateTimeOffset?)null)
                    .SetProperty(x => x.UpdatedUtc, timeProvider.GetUtcNow()), ct);
            if (supportChanged != 1)
                throw new InvalidOperationException("Support notification changed during retry; refresh before trying again.");
        }
        if (actor is not null)
        {
            db.ActivityLogs.Add(new ActivityLog { TicketId = email.TicketId, UserId = actor, RelatedEntityId = timelineId.ToString("D"),
                Timestamp = timeProvider.GetUtcNow().UtcDateTime,
                Message = $"Email queue retry. TimelineId={timelineId:D}; Fence={row.Fence}; Reason={reason ?? "Manual retry"}; existing sender binding retained." });
        }
        if (supportDelivery?.QueueTransitionId is { } transitionId)
            await QueueAssignmentTimeline.RefreshAsync(db, transitionId, $"{row.EffectKey}:retry:{row.Fence + 1}",
                DateTimeOffset.FromUnixTimeMilliseconds(now), ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    internal async Task SuppressPendingGroupDeliveryAsync(MailboxOutboxEffect row, string transitionId, string reason, CancellationToken ct)
    {
        var email = Deserialize<IngressEmailEffect>(row.Payload);
        if (email.SupportDeliveryId is not { } deliveryId) return;
        var now = timeProvider.GetUtcNow();
        var updated = await db.SupportNotificationDeliveries.Where(delivery => delivery.Id == deliveryId &&
                delivery.QueueTransitionId == transitionId && delivery.Status == SupportNotificationDeliveryStatus.Pending)
            .ExecuteUpdateAsync(update => update.SetProperty(delivery => delivery.Status, SupportNotificationDeliveryStatus.Skipped)
                .SetProperty(delivery => delivery.FailureReason, reason).SetProperty(delivery => delivery.UpdatedUtc, now), ct);
        if (updated > 0)
            await QueueAssignmentTimeline.RefreshAsync(db, transitionId, $"{row.EffectKey}:operator:{row.Fence + 1}", now, ct);
    }

    private async Task ExhaustExpiredAsync(MailboxOutboxEffect row, long now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = await db.Set<MailboxOutboxEffect>()
            .Where(x => x.Id == row.Id && x.Fence == row.Fence && x.Attempts >= MaximumAttempts
                && (((x.State == MailboxEffectState.InFlight || x.State == MailboxEffectState.Submitting) && x.LeaseExpiresUnixMilliseconds <= now)
                    || x.State == MailboxEffectState.Pending))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, MailboxEffectState.Exhausted)
                .SetProperty(x => x.Owner, (string?)null).SetProperty(x => x.LastErrorCode, "DispatchOutcomeUnknown"), ct);
        if (changed == 1)
        {
            await RecordAssignmentFailureAsync(row, DateTimeOffset.FromUnixTimeMilliseconds(now), ct);
            await UpdateDeliveryAsync(row, false, MailboxEffectState.Exhausted, "DispatchOutcomeUnknown",
                DateTimeOffset.FromUnixTimeMilliseconds(now), ct);
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    private async Task RecordAssignmentFailureAsync(MailboxOutboxEffect claim, DateTimeOffset now, CancellationToken ct)
    {
        const string prefix = "queue-assignment:";
        if (claim.Kind != MailboxEffectKind.SupportGroupAssignment || !claim.EffectKey.StartsWith(prefix, StringComparison.Ordinal)) return;
        var transitionId = claim.EffectKey[prefix.Length..];
        var updated = await db.TicketQueueTransitions.Where(row => row.Id == transitionId && row.NotificationResolutionCode == null)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.NotificationResolutionCode, "AssignmentProcessingFailed"), ct);
        if (updated > 0)
            await QueueAssignmentTimeline.RefreshAsync(db, transitionId, $"{claim.EffectKey}:failed", now, ct);
    }

    private async Task HoldExpiredEmailAsync(MailboxOutboxEffect row, long now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = await db.Set<MailboxOutboxEffect>()
            .Where(x => x.Id == row.Id && x.Kind == MailboxEffectKind.Email &&
                (x.State == MailboxEffectState.InFlight || x.State == MailboxEffectState.Submitting) && x.Fence == row.Fence && x.Owner == row.Owner &&
                x.LeaseExpiresUnixMilliseconds <= now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, MailboxEffectState.NeedsReview)
                .SetProperty(x => x.Owner, (string?)null)
                .SetProperty(x => x.LeaseExpiresUnixMilliseconds, 0L)
                .SetProperty(x => x.LastErrorCode, "DispatchOutcomeUnknown"), ct);
        if (changed == 1)
        {
            await UpdateDeliveryAsync(row, false, MailboxEffectState.NeedsReview, "DispatchOutcomeUnknown",
                DateTimeOffset.FromUnixTimeMilliseconds(now), ct);
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    private async Task UpdateDeliveryAsync(MailboxOutboxEffect row, bool succeeded, MailboxEffectState state,
        string? errorCode, DateTimeOffset now, CancellationToken ct)
    {
        if (row.Kind != MailboxEffectKind.Email)
            return;
        IngressEmailEffect? email;
        try
        {
            email = JsonSerializer.Deserialize<IngressEmailEffect>(row.Payload);
        }
        catch (JsonException)
        {
            // A corrupt payload must still reach Exhausted; its durable timeline ID
            // remains usable even when optional support metadata cannot be decoded.
            email = null;
        }
        var suppressed = errorCode is "Suppressed" or "TicketRecipientScopeChanged";
        string? transitionId = null;
        if (email?.SupportDeliveryId is { } supportId)
        {
            var delivery = await db.SupportNotificationDeliveries.SingleOrDefaultAsync(x => x.Id == supportId, ct);
            if (delivery is not null)
            {
                transitionId = delivery.QueueTransitionId;
                delivery.Status = suppressed ? SupportNotificationDeliveryStatus.Skipped
                    : succeeded ? SupportNotificationDeliveryStatus.Sent
                    : state is MailboxEffectState.Exhausted or MailboxEffectState.NeedsReview
                        ? SupportNotificationDeliveryStatus.Failed : SupportNotificationDeliveryStatus.Pending;
                delivery.AttemptedUtc = now;
                delivery.UpdatedUtc = now;
                delivery.SentUtc = succeeded && !suppressed ? now : null;
                delivery.FailedUtc = state is MailboxEffectState.Exhausted or MailboxEffectState.NeedsReview ? now : null;
                delivery.FailureReason = errorCode;
            }
        }
        if (row.DeliveryEventId is { } timelineId)
        {
            var delivery = await db.TicketTimelineEvents.SingleOrDefaultAsync(x => x.Id == timelineId, ct);
            if (delivery is not null)
            {
                delivery.EmailStatus = suppressed ? EmailDeliveryStatus.Suppressed
                    : succeeded ? EmailDeliveryStatus.Delivered
                    : state is MailboxEffectState.Exhausted or MailboxEffectState.NeedsReview
                        ? EmailDeliveryStatus.Failed : EmailDeliveryStatus.Pending;
                delivery.RetryCount = Math.Max(0, row.Attempts - 1);
                delivery.LastRetryUtc = now;
                delivery.RetryError = errorCode;
                delivery.MessageText = suppressed ? (errorCode == "TicketRecipientScopeChanged"
                    ? "Email suppressed because the recipient's ticket access changed."
                    : "Automatic email suppressed to prevent a mailbox loop.")
                    : succeeded ? "Email accepted by provider."
                    : errorCode is "DispatchOutcomeUnknown" or "SubmissionOutcomeUnknown"
                        ? "Email submission outcome is unknown; verify with recipients before taking action."
                    : errorCode == "SmtpPartialRecipientAcceptance"
                        ? "Some SMTP recipients were accepted; review recipient outcomes before retrying."
                    : state == MailboxEffectState.NeedsReview ? "Email delivery needs sender review."
                    : state == MailboxEffectState.Exhausted
                    ? "Email delivery requires retry." : "Email queued for another delivery attempt.";
                transitionId ??= delivery.QueueTransitionId;
                if (transitionId is null)
                    AddTimelineEffect(row.ReceiptId, $"{row.EffectKey}:result:{row.Fence}", delivery, now.ToUnixTimeMilliseconds());
            }
        }
        if (transitionId is not null)
        {
            await db.SaveChangesAsync(ct);
            await QueueAssignmentTimeline.RefreshAsync(db, transitionId, $"{row.EffectKey}:result:{row.Fence}", now, ct);
        }
    }

    private Task<string?> QueueTransitionIdAsync(string? deliveryId, CancellationToken ct) => deliveryId is null
        ? Task.FromResult<string?>(null)
        : db.SupportNotificationDeliveries.AsNoTracking().Where(row => row.Id == deliveryId)
            .Select(row => row.QueueTransitionId).SingleOrDefaultAsync(ct);

    private void AddTimelineEffect(Guid? receiptId, string key, TicketTimelineEvent delivery, long now) =>
        db.Set<MailboxOutboxEffect>().Add(new MailboxOutboxEffect
        {
            ReceiptId = receiptId, EffectKey = key, Kind = MailboxEffectKind.Timeline,
            AvailableUnixMilliseconds = now, Payload = JsonSerializer.Serialize(ToDto(delivery))
        });

    internal static TicketTimelineEventDto ToDto(TicketTimelineEvent delivery) => new()
    {
        Id = delivery.Id, TicketId = delivery.TicketId, CreatedUtc = delivery.CreatedUtc,
        CreatedByUserId = delivery.CreatedByUserId, CreatedByUserName = delivery.CreatedByUserName,
        EventType = delivery.EventType, MessageHtml = delivery.MessageHtml, MessageText = delivery.MessageText,
        QueueTransitionId = delivery.QueueTransitionId, GroupEmailOutcome = delivery.GroupEmailOutcome,
        WorkLogId = delivery.WorkLogId,
        EmailStatus = delivery.EmailStatus, EmailRecipient = delivery.EmailRecipient,
        RetryCount = delivery.RetryCount, IsRetryable = delivery.IsRetryable
    };

    internal static T Deserialize<T>(string payload) => JsonSerializer.Deserialize<T>(payload)
        ?? throw new InvalidOperationException("Invalid durable ingress effect payload.");

    private static string EmailDispatchGroup(Guid? mailboxId, Guid effectId) =>
        mailboxId is { } id ? $"mailbox:{id:N}" : $"legacy:{effectId:N}";
}
