using Helpdesk.API.Endpoints.Ticketing;
using Helpdesk.API.Endpoints.RequestTasks;
using Helpdesk.Application.Events;
using Helpdesk.Application.Messaging;
using AppTicketServices = Helpdesk.Application.Services.Tickets;
using Helpdesk.Application.Services.Notifications;
using Helpdesk.Application.Orchestration;
using Helpdesk.Application.RequestTasks;
using Helpdesk.Application.Resources;
using Helpdesk.Application.Sla;
using Helpdesk.Application.Timeline;
using Helpdesk.Application.WorkLogs;
using Helpdesk.Application.Workflow;
using Helpdesk.Infrastructure.Persistence;
using Helpdesk.Infrastructure.Ticketing;
using Helpdesk.Shared.DTOs;
using Helpdesk.Shared.DTOs.Article;
using Helpdesk.Shared.DTOs.Request;
using Helpdesk.Shared.DTOs.RequestForm;
using Helpdesk.Shared.DTOs.Sla;
using Helpdesk.Shared.DTOs.Worklog;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;
using Helpdesk.Shared.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Security.Claims;
using System.Text.Json;

namespace Helpdesk.API.Endpoints.Requests;

public static class RequestEndpoints
{
    public static void MapRequestEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/requests")
            .AddEndpointFilter<Helpdesk.API.Endpoints.RequestTasks.RequestStateConcurrencyFilter>()
            .WithTags("Requests")
            .RequireAuthorization("RequestAccess");
        var staffGroup = app.MapGroup("/api/v1/requests")
            .AddEndpointFilter<Helpdesk.API.Endpoints.RequestTasks.RequestStateConcurrencyFilter>()
            .WithTags("Requests")
            .RequireAuthorization("RequestManager");

        staffGroup.MapCloseWork(closeParent: true);
        group.MapGet("/", GetRequests).WithMetadata(new QueueAwareEndpoint());

        group.MapGet("/{id}", async (
            [FromRoute] string id,
            [FromServices] HelpdeskDbContext db,
            [FromServices] IRepository<Request> repo,
            [FromServices] ITicketSlaService ticketSlaService,
            [FromServices] ITicketSlaRepository ticketSlaRepository,
            [FromServices] ISlaClockService slaClockService,
            [FromServices] ISlaEscalationEvaluator escalationEvaluator,
            [FromServices] IDomainEventPublisher domainEvents,
            [FromServices] ICorrelationContext correlationContext,
            [FromServices] ILoggerFactory loggerFactory,
            [FromServices] ICurrentUserAccessService accessService,
            ClaimsPrincipal user,
            CancellationToken token) =>
        {
            var entity = await repo.GetAsync(id);
            if (entity == null) return Results.Problem("Request not found", statusCode: 404);
            var access = await accessService.ResolveAsync(user, token);
            if (!TicketAccessPolicy.CanRead(access, entity))
                return access.HasRestrictedWorkforceAccess ? Results.Problem("Request not found", statusCode: 404) : Results.Forbid();

            var customer = !string.IsNullOrWhiteSpace(entity.CustomerId)
                ? await db.Customers
                    .AsNoTracking()
                    .Where(x => x.Id == entity.CustomerId)
                    .Select(x => new { x.Id, x.Name, x.Email })
                    .FirstOrDefaultAsync()
                : null;

            var categoryIds = await db.RequestCategoryLinks
                .Where(x => x.RequestId == entity.Id)
                .Select(x => x.TicketCategoryId)
                .ToListAsync();

            var slaSnapshot = await SyncAndComputeSlaAsync(
                entity.Id,
                ticketSlaService,
                ticketSlaRepository,
                slaClockService,
                entity,
                escalationEvaluator,
                domainEvents,
                correlationContext,
                loggerFactory.CreateLogger("RequestSla"));

            var sourceTicketTrackingId = string.IsNullOrWhiteSpace(entity.SourceTicketId)
                ? null
                : await TicketAccessPolicy.Readable(db, access)
                    .AsNoTracking()
                    .Where(x => x.Id == entity.SourceTicketId)
                    .Select(x => x.TrackingId)
                    .FirstOrDefaultAsync();

            var dto = new RequestDto
            {
                OrganizationId = entity.OrganizationId,
                Id = entity.Id,
                Title = entity.Title,
                Description = entity.Description,
                Priority = entity.Priority,
                State = entity.State,
                CreatedAt = entity.CreatedAt,
                UpdatedAt = entity.UpdatedAt,
                TrackingId = entity.TrackingId,
                AssignedToId = entity.AssignedToId,
                AssignedSupportGroupId = entity.AssignedSupportGroupId,
                AssignedSupportGroupName = await db.SupportGroups.Where(supportGroup => supportGroup.Id == entity.AssignedSupportGroupId)
                    .Select(supportGroup => supportGroup.Name).FirstOrDefaultAsync(token),
                QueueAssignmentVersion = entity.QueueAssignmentVersion,
                CustomerId = customer?.Id ?? entity.CustomerId,
                CustomerName = customer?.Name,
                CustomerEmail = customer?.Email ?? entity.RequesterEmail,
                LastReplierName = entity.LastReplierName,
                CategoryIds = categoryIds,
                ServiceId = entity.ServiceId,
                RequestFormId = entity.RequestFormId,
                PayloadJson = entity.PayloadJson,
                SubmittedFields = RequestSubmittedFields.Read(entity.PayloadJson, !string.IsNullOrWhiteSpace(entity.RequestFormId)),
                SourceTicketId = sourceTicketTrackingId != null ? entity.SourceTicketId : null,
                SourceTicketTrackingId = sourceTicketTrackingId,
                SourceAutomationBindingId = access.HasRestrictedWorkforceAccess ? null : entity.SourceAutomationBindingId,
                AdministrativeClosureReason = entity.AdministrativeClosureReason,
                StateVersion = entity.WorkflowStateVersion,
                WorkflowStatus = entity.WorkflowStatus,
                WorkflowBlockReason = entity.WorkflowBlockReason,
                WorkflowUpdatedAt = entity.WorkflowUpdatedAt,
                Sla = ToSlaDto(slaSnapshot)
            };
            return Results.Ok(dto);
        }).WithMetadata(new QueueAwareEndpoint());

        group.MapGet("/{id}/tasks", async (
            [FromRoute] string id,
            HttpContext context,
            [FromServices] ICurrentUserAccessService accessService,
            [FromServices] HelpdeskDbContext db,
            [FromServices] IRepository<Request> repo,
            CancellationToken token) =>
        {
            var authorization = await AuthorizeRequestAsync(id, context.User, accessService, db, requireManager: false, token);
            if (authorization.Failure is not null)
            {
                return authorization.Failure;
            }

            var request = await repo.GetAsync(id);
            if (request is null)
            {
                return Results.Problem("Request not found", statusCode: 404);
            }

            var restricted = authorization.Access!.HasRestrictedWorkforceAccess;
            if (restricted && !TicketAccessPolicy.CanReadStaffContent(authorization.Access, request)) return Results.Forbid();
            var taskQuery = db.RequestTasks.AsNoTracking().Where(t => t.RequestId == id);
            if (restricted)
                taskQuery = taskQuery.Where(t => t.OrganizationId == request.OrganizationId);
            var tasks = await taskQuery
                .OrderBy(t => t.Order)
                .ThenBy(t => t.CreatedAt).ThenBy(t => t.Id)
                .ToListAsync(token);
            if (restricted)
                return Results.Ok(tasks.Select(RequestTaskEndpoints.ToScopedDto).ToArray());
            var bindingStates = await LoadAutomationBindingStatesAsync(
                db,
                request.RequestFormId,
                tasks.Select(t => t.TemplateId),
                token);
            var showProviderDiagnostics = authorization.Access is { } access && RequestTaskEndpoints.CanReadTasks(access)
                && RequestTaskEndpoints.CanReadOrganization(access, authorization.Ticket!.OrganizationId);

            return Results.Ok(tasks.Select(t =>
            {
                bindingStates.TryGetValue(t.TemplateId ?? string.Empty, out var bindingState);
                return new RequestTaskDto
                {
                    Id = t.Id,
                    Name = t.Name,
                    Description = t.Description,
                    Type = t.Type,
                    AdministrativeClosureReason = t.AdministrativeClosureReason,
                    StateVersion = t.AutomationStateVersion,
                    Status = t.Status,
                    AssignedToId = t.AssignedToId,
                    Order = t.Order,
                    StartedAt = t.StartedAt,
                    CompletedAt = t.CompletedAt,
                    NextRetryAt = t.NextRetryAt,
                    DueAt = t.DueAt,
                    RetryCount = t.RetryCount,
                    FailureReason = !showProviderDiagnostics && t.ProviderDiagnostic is not null
                        ? "Automation needs support review." : t.FailureReason,
                    ProviderDiagnostic = showProviderDiagnostics ? t.ProviderDiagnostic : null,
                    PreviousProviderRejections = showProviderDiagnostics ? ProviderExecutionDiagnostics.RecentRejections(t) : [],
                    PendingRetryRecovery = showProviderDiagnostics && RequestTaskRetryRecovery.IsUnstartedRetry(t),
                    OrchestratorExecutionId = t.OrchestratorExecutionId,
                    AutomationBindingId = t.AutomationBindingId,
                    OrchestrationRequestDefinitionId = t.OrchestrationRequestDefinitionId,
                    OrchestrationJobDefinitionId = t.OrchestrationJobDefinitionId,
                    OrchestrationExternalRequestId = t.OrchestrationExternalRequestId,
                    OrchestrationExternalRunId = t.OrchestrationExternalRunId,
                    LastAutomationStatus = t.LastAutomationStatus,
                    LastAutomationUpdatedAt = t.LastAutomationUpdatedAt,
                    ExpectedRuntimeSeconds = t.ExpectedRuntimeSeconds,
                    GraceSeconds = t.GraceSeconds,
                    HardTimeoutSeconds = t.HardTimeoutSeconds,
                    AutomationDeadlineUtcTicks = t.AutomationDeadlineUtcTicks,
                    AutomationTimedOutAt = t.AutomationTimedOutAt,
                    AutomationTimedOutAttemptId = t.AutomationTimedOutAttemptId,
                    AutomationAttemptCorrelationId = t.AutomationAttemptCorrelationId,
                    OrchestrationLinkId = t.OrchestrationLinkId,
                    OrchestrationLinkRevision = t.OrchestrationLinkRevision,
                    TimeoutIncidentId = t.TimeoutIncidentId,
                    AutomationBindingEnabled = bindingState?.Enabled,
                    AutomationBindingSyncState = bindingState?.SyncState,
                    AutomationReadyToStart = bindingState?.ReadyToStart ?? true,
                    AutomationBlockReason = bindingState?.BlockReason,
                    AutomationSubmissionIssue = AutomationTaskStatuses.SafeSubmissionFailure(t.LastAutomationStatus,
                        t.FailureReason, authorization.Access?.IsHelpdeskAdmin == true)
                };
            }).ToList());
        }).WithMetadata(new QueueAwareEndpoint());

        group.MapPost("/", async (
            [FromBody] CreateRequestDto dto,
            [FromServices] ILoggerFactory loggerFactory,
            [FromServices] HelpdeskDbContext db,
            [FromServices] IRepository<Request> repo,
            [FromServices] IRepository<Customer> customers,
            [FromServices] ITicketSlaInitializer ticketSlaInitializer,
            [FromServices] AppTicketServices.ITicketRefGeneratorService refs,
            [FromServices] IRequestTaskGenerationService requestTaskGenerationService,
            [FromServices] IRequestFormSchemaParser schemaParser,
            [FromServices] ISelfServiceDatasetBindingResolver datasetBindingResolver,
            [FromServices] IAutomationBindingPayloadContractService automationPayloadContractService,
            [FromServices] IWorkflowEngine workflowEngine,
            [FromServices] ITicketNotificationService ticketNotificationService,
            [FromServices] IHtmlSanitizerService sanitizer,
            [FromServices] IHtmlToPlainTextConverter plainTextConverter,
            [FromServices] ICurrentUserAccessService accessService,
            ClaimsPrincipal user,
            CancellationToken token) =>
        {
            if (string.IsNullOrWhiteSpace(dto.Title) && string.IsNullOrWhiteSpace(dto.RequestFormId))
            {
                return Results.BadRequest("Title is required when RequestFormId is not provided.");
            }

            var groupId = dto.AssignedSupportGroupId?.Trim();
            await using var tx = groupId == null ? await db.Database.BeginTransactionAsync(token) :
                await db.Database.BeginTransactionAsync(global::System.Data.IsolationLevel.Serializable, token);
            var access = await accessService.ResolveAsync(user, token);
            var queueActor = TicketQueueEndpoints.ActorId(user, access);
            if (groupId != null)
            {
                if (string.IsNullOrWhiteSpace(queueActor)) return Results.Forbid();
                if (await TicketQueueEndpoints.ValidateCreationAsync(db, accessService, access, TicketType.Request,
                        dto.OrganizationId, groupId, dto.CustomerId, dto.AssignedToId, token) is { } queueIssue) return queueIssue;
            }
            if (access.HasRestrictedWorkforceAccess &&
                (groupId == null || dto.CcRecipients is { Count: > 0 } || dto.Attachments is { Count: > 0 } ||
                 dto.LinkedAssetIds is { Count: > 0 } || dto.RequestFormId != null || dto.ServiceId != null))
                return Results.Forbid();

            var categoryIds = NormalizeCategoryIds(dto.CategoryIds);
            var validation = await ValidateCategorySelectionAsync(
                db,
                categoryIds,
                TicketCategoryType.Request,
                token, dto.OrganizationId);
            if (validation is not null)
            {
                return validation;
            }

            var customerValidation = await ValidateCreateCustomerAsync(customers, dto.OrganizationId, dto.CustomerId);
            if (customerValidation.Result is not null)
            {
                return customerValidation.Result;
            }

            var customer = customerValidation.Customer!;
            if (groupId == null && (!access.CanCreateRequest(dto.OrganizationId, customer.Id, customer.Email) ||
                (!string.IsNullOrWhiteSpace(dto.AssignedToId) && !access.CanManageRequest(dto.OrganizationId))))
            {
                return Results.Forbid();
            }

            var assignmentValidation = groupId == null
                ? await TicketAssigneeValidation.RequestAsync(db, dto.OrganizationId, dto.AssignedToId, token) : null;
            if (assignmentValidation is not null)
            {
                return assignmentValidation;
            }

            var payloadJson = dto.PayloadJson;
            if (!string.IsNullOrWhiteSpace(dto.RequestFormId))
            {
                var form = await db.RequestForms.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(
                    candidate => candidate.Id == dto.RequestFormId
                        && (string.IsNullOrEmpty(candidate.OrganizationId) || candidate.OrganizationId == dto.OrganizationId), token);
                if (form is null || (form.AllowedOrganizationIds.Count > 0
                    && !form.AllowedOrganizationIds.Contains(dto.OrganizationId ?? string.Empty, StringComparer.OrdinalIgnoreCase)))
                {
                    return Results.BadRequest("The request form is unavailable in the selected organization.");
                }

                var fields = schemaParser.Parse(form.JsonSchema).Fields;
                var hasMultiSelect = fields.Any(field => field.MultiSelect);
                if (hasMultiSelect || payloadJson is not null)
                {
                    payloadJson ??= "{}";
                    if (hasMultiSelect && global::System.Text.Encoding.UTF8.GetByteCount(payloadJson) > RequestFormLimits.MaxPayloadBytes)
                    {
                        return Results.BadRequest($"PayloadJson exceeds maximum size of {RequestFormLimits.MaxPayloadBytes} bytes.");
                    }

                    using var organizationScope = db.BindSelfServiceOrganization(dto.OrganizationId!);
                    var normalized = await datasetBindingResolver.NormalizePayloadAsync(dto.OrganizationId!, fields, payloadJson, token);
                    if (!normalized.Success)
                    {
                        return Results.BadRequest(string.Join(Environment.NewLine, normalized.Errors));
                    }

                    if (hasMultiSelect)
                    {
                        var validationResult = await automationPayloadContractService.ValidateBoundRequestPayloadAsync(form, normalized.PayloadJson, token);
                        if (!validationResult.Success)
                        {
                            return Results.BadRequest(string.Join(Environment.NewLine, validationResult.Errors));
                        }
                    }

                    payloadJson = normalized.PayloadJson;
                }
            }

            var description = ToPlainTextDescription(sanitizer, plainTextConverter, dto.Description);

            var entity = new Request
            {
                Title = dto.Title ?? string.Empty,
                Description = description,
                Priority = dto.Priority,
                CustomerId = dto.CustomerId,
                OrganizationId = dto.OrganizationId,
                AssignedToId = string.IsNullOrWhiteSpace(dto.AssignedToId) ? null : dto.AssignedToId.Trim(),
                TrackingId = await refs.NextReferenceAsync("REQ"),
                DueDate = dto.DueDate,
                LegacyCategory = dto.Category,
                ServiceId = dto.ServiceId,
                RequestFormId = dto.RequestFormId,
                PayloadJson = payloadJson,
                RequesterEmail = customer.Email,
                CcRecipients = NormalizeEmails(dto.CcRecipients).ToList()
            };

            if (dto.LinkedAssetIds is not null)
                entity.LinkedAssetIds = dto.LinkedAssetIds.ToList();
            if (dto.Attachments is not null)
                entity.Attachments = dto.Attachments.ToList();

            if (groupId != null && queueActor != null)
                await TicketQueueAssignment.StageAsync(db, entity, groupId, entity.AssignedToId, queueActor, null, DateTime.UtcNow, token);

            var created = await repo.CreateAsync(entity);
            try
            {
                await ticketSlaInitializer.InitializeAsync(created);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loggerFactory.CreateLogger("RequestCreation").LogWarning(ex, "Request SLA initialization failed. RequestId={RequestId}", created.Id);
            }

            if (categoryIds.Count > 0)
            {
                db.RequestCategoryLinks.AddRange(categoryIds.Select(categoryId => new RequestCategoryLink
                {
                    RequestId = created.Id,
                    TicketCategoryId = categoryId
                }));
                await db.SaveChangesAsync(token);
            }

            try
            {
                await requestTaskGenerationService.GenerateForRequestAsync(created, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loggerFactory.CreateLogger("RequestCreation").LogWarning(ex, "Request task generation failed. RequestId={RequestId}", created.Id);
            }

            await tx.CommitAsync(token);

            await workflowEngine.RunAsync(created.Id, WorkflowRunReason.RequestCreated, token);

            var confirmationRecipient = FirstNonEmpty(created.RequesterEmail, customer.Email);
            if (!string.IsNullOrWhiteSpace(confirmationRecipient))
            {
                _ = await ticketNotificationService.SendNewTicketConfirmationAsync(
                    created,
                    confirmationRecipient,
                    FirstNonEmpty(customer.Name, confirmationRecipient) ?? confirmationRecipient,
                    created.CcRecipients,
                    token);
            }

            var responseDto = new RequestDto
            {
                OrganizationId = created.OrganizationId,
                Id = created.Id,
                Title = created.Title,
                Description = created.Description,
                Priority = created.Priority,
                State = created.State,
                CreatedAt = created.CreatedAt,
                UpdatedAt = created.UpdatedAt,
                TrackingId = created.TrackingId,
                AssignedToId = created.AssignedToId,
                AssignedSupportGroupId = created.AssignedSupportGroupId,
                AssignedSupportGroupName = await db.SupportGroups.Where(queue => queue.Id == created.AssignedSupportGroupId)
                    .Select(queue => queue.Name).FirstOrDefaultAsync(token),
                QueueAssignmentVersion = created.QueueAssignmentVersion,
                CustomerId = created.CustomerId,
                CustomerName = customer.Name,
                CustomerEmail = customer.Email,
                LastReplierName = created.LastReplierName,
                CategoryIds = categoryIds,
                ServiceId = created.ServiceId,
                RequestFormId = created.RequestFormId,
                PayloadJson = created.PayloadJson,
                SourceTicketId = created.SourceTicketId,
                SourceAutomationBindingId = created.SourceAutomationBindingId,
                AdministrativeClosureReason = created.AdministrativeClosureReason,
                StateVersion = created.WorkflowStateVersion,
                WorkflowStatus = created.WorkflowStatus,
                WorkflowBlockReason = created.WorkflowBlockReason,
                WorkflowUpdatedAt = created.WorkflowUpdatedAt
            };
            return Results.Created($"/api/v1/requests/{created.Id}", responseDto);
        }).WithMetadata(new QueueAwareEndpoint());

        group.MapPut("/{id}", async (
            [FromRoute] string id,
            [FromBody] UpdateRequestDto dto,
            ClaimsPrincipal user,
            [FromServices] ICurrentUserAccessService accessService,
            [FromServices] HelpdeskDbContext db,
            [FromServices] IRepository<Request> repo,
            [FromServices] ITicketSlaCompletionService ticketSlaCompletionService,
            [FromServices] ITicketSlaService ticketSlaService,
            [FromServices] ITicketSlaRepository ticketSlaRepository,
            [FromServices] ISlaClockService slaClockService,
            [FromServices] ISlaEscalationEvaluator escalationEvaluator,
            [FromServices] ITicketNotificationService ticketNotificationService,
            [FromServices] IDomainEventPublisher domainEvents,
            [FromServices] ICorrelationContext correlationContext,
            [FromServices] ILoggerFactory loggerFactory,
            CancellationToken token) =>
        {
            var existing = await repo.GetAsync(id);
            if (existing is null) return Results.Problem("Request not found", statusCode: 404);

            var access = await accessService.ResolveAsync(user, token);
            if (!access.CanManageRequest(existing.OrganizationId)) return Results.Forbid();

            if (dto.State.HasValue && !Enum.IsDefined(dto.State.Value)) return Results.BadRequest("Invalid ticket state.");
            if (dto.Priority.HasValue && !Enum.IsDefined(dto.Priority.Value)) return Results.BadRequest("Invalid ticket priority.");
            var previousState = existing.State;

            existing.Priority = dto.Priority ?? existing.Priority;
            existing.UpdatedAt = DateTime.UtcNow;

            await using var tx = await db.Database.BeginTransactionAsync(token);
            if (dto.State.HasValue)
                await ApplyActorStateAsync(existing, dto.State.Value, db, token);
            ApplyClosedAtTransition(existing, previousState, existing.State);

            if (dto.CategoryIds is not null)
            {
                var categoryIds = NormalizeCategoryIds(dto.CategoryIds);
                var validation = await ValidateCategorySelectionAsync(
                    db,
                    categoryIds,
                    TicketCategoryType.Request,
                    token, existing.OrganizationId,
                    await db.RequestCategoryLinks.Where(x => x.RequestId == id).Select(x => x.TicketCategoryId).ToListAsync(token));
                if (validation is not null)
                {
                    return validation;
                }

                await db.RequestCategoryLinks
                    .Where(x => x.RequestId == id)
                    .ExecuteDeleteAsync(token);

                if (categoryIds.Count > 0)
                {
                    db.RequestCategoryLinks.AddRange(categoryIds.Select(categoryId => new RequestCategoryLink
                    {
                        RequestId = id,
                        TicketCategoryId = categoryId
                    }));
                }

                await db.SaveChangesAsync(token);
            }

            var updated = await repo.UpdateAsync(existing);
            var snapshotChange = new RequestSnapshotChangedEvent(id, existing.OrganizationId,
                DateTimeOffset.UtcNow, correlationContext.GetCorrelationId() ?? Guid.NewGuid().ToString("N"));
            await RequestSnapshotJournal.StageAsync(db, [snapshotChange], token);
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
            await domainEvents.PublishAsync(snapshotChange, token);

            if (previousState != TicketState.Resolved && updated!.State == TicketState.Resolved)
            {
                await ticketSlaCompletionService.HandleTicketClosedAsync(updated.Id, "system", DateTimeOffset.UtcNow);
            }

            var slaSnapshot = await SyncAndComputeSlaAsync(
                id,
                ticketSlaService,
                ticketSlaRepository,
                slaClockService,
                updated!,
                escalationEvaluator,
                domainEvents,
                correlationContext,
                loggerFactory.CreateLogger("RequestSla"));

            if (previousState != TicketState.Resolved && updated!.State == TicketState.Resolved)
            {
                if (string.IsNullOrWhiteSpace(updated.RequestFormId))
                {
                    await SendResolvedNotificationAsync(updated, ticketNotificationService, token);
                }
            }

            var resultDto = new RequestDto
            {
                OrganizationId = updated.OrganizationId,
                Id = updated.Id,
                Title = updated.Title,
                Description = updated.Description,
                Priority = updated.Priority,
                State = updated.State,
                CreatedAt = updated.CreatedAt,
                UpdatedAt = updated.UpdatedAt,
                TrackingId = updated.TrackingId,
                AssignedToId = updated.AssignedToId,
                CustomerId = updated.CustomerId,
                CustomerEmail = updated.RequesterEmail,
                LastReplierName = updated.LastReplierName,
                CategoryIds = await db.RequestCategoryLinks
                    .Where(x => x.RequestId == updated.Id)
                    .Select(x => x.TicketCategoryId)
                    .ToListAsync(token),
                ServiceId = updated.ServiceId,
                RequestFormId = updated.RequestFormId,
                PayloadJson = updated.PayloadJson,
                SourceTicketId = updated.SourceTicketId,
                SourceAutomationBindingId = updated.SourceAutomationBindingId,
                AdministrativeClosureReason = updated.AdministrativeClosureReason,
                StateVersion = updated.WorkflowStateVersion,
                WorkflowStatus = updated.WorkflowStatus,
                WorkflowBlockReason = updated.WorkflowBlockReason,
                WorkflowUpdatedAt = updated.WorkflowUpdatedAt,
                Sla = ToSlaDto(slaSnapshot)
            };
            return Results.Ok(resultDto);
        })
        .RequireAuthorization("RequestManager");

        group.MapPost("/bulk/state", async (
            [FromBody] BulkStateChangeRequest req,
            ClaimsPrincipal user,
            [FromServices] ICurrentUserAccessService accessService,
            [FromServices] HelpdeskDbContext db,
            [FromServices] IRepository<Request> repo,
            [FromServices] ITicketSlaCompletionService ticketSlaCompletionService,
            [FromServices] ITicketNotificationService ticketNotificationService,
            [FromServices] IDomainEventPublisher domainEvents,
            [FromServices] ICorrelationContext correlationContext,
            CancellationToken token) =>
        {
            var ids = (req.Ids ?? []).Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (ids.Length is 0 or > 500) return Results.BadRequest("Select between 1 and 500 tickets.");
            if (!Enum.IsDefined(req.NewState)) return Results.BadRequest("Invalid ticket state.");
            var requests = (await repo.GetAllAsync()).Where(ticket => ids.Contains(ticket.Id, StringComparer.OrdinalIgnoreCase)).ToList();
            var access = await accessService.ResolveAsync(user, token);
            if (requests.Any(ticket => !access.CanManageRequest(ticket.OrganizationId))) return Results.Forbid();
            if (requests.Count != ids.Length) return Results.NotFound();
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(token)
                : null;
            var resolvedTransitions = new List<Request>();
            foreach (var request in requests)
            {
                var previousState = request.State;
                await ApplyActorStateAsync(request, req.NewState, db, token);
                ApplyClosedAtTransition(request, previousState, request.State);
                request.UpdatedAt = DateTime.UtcNow;
                if (previousState != TicketState.Resolved && request.State == TicketState.Resolved)
                {
                    resolvedTransitions.Add(request);
                }
            }

            foreach (var request in requests)
            {
                await repo.UpdateAsync(request);
                if (request.State == TicketState.Resolved)
                {
                    await ticketSlaCompletionService.HandleTicketClosedAsync(request.Id, "bulk", DateTimeOffset.UtcNow);
                }
            }

            var snapshotChanges = requests.Select(changed => new RequestSnapshotChangedEvent(changed.Id, changed.OrganizationId,
                DateTimeOffset.UtcNow, correlationContext.GetCorrelationId() ?? Guid.NewGuid().ToString("N"))).ToArray();
            await RequestSnapshotJournal.StageAsync(db, snapshotChanges, token);
            await db.SaveChangesAsync(token);
            if (transaction is not null) await transaction.CommitAsync(token);
            foreach (var change in snapshotChanges) await domainEvents.PublishAsync(change, token);
            foreach (var request in resolvedTransitions.Where(x => string.IsNullOrWhiteSpace(x.RequestFormId)))
            {
                await SendResolvedNotificationAsync(request, ticketNotificationService, token);
            }

            var blocked = requests.Where(request => request.State != req.NewState)
                .Select(request => new CloseWorkSelection(request.Id, request.WorkflowStateVersion)).ToList();
            return Results.Ok(new BulkRequestStateResult(requests.Count - blocked.Count, blocked));
        })
        .RequireAuthorization("RequestManager")
        .WithName("BulkUpdateRequestState")
        .WithSummary("Bulk update request state")
        .WithDescription("Updates the state of multiple requests in one request.")
        .WithTags("Requests");

        group.MapPost("/bulk/assign", async (
            [FromBody] BulkAssignRequest req,
            ClaimsPrincipal user,
            [FromServices] ICurrentUserAccessService accessService,
            [FromServices] HelpdeskDbContext db,
            [FromServices] IRepository<Request> repo,
            [FromServices] IDomainEventPublisher domainEvents,
            [FromServices] ICorrelationContext correlationContext,
            CancellationToken token) =>
        {
            var ids = (req.Ids ?? []).Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (ids.Length is 0 or > 500) return Results.BadRequest("Select between 1 and 500 tickets.");
            var requests = (await repo.GetAllAsync()).Where(ticket => ids.Contains(ticket.Id, StringComparer.OrdinalIgnoreCase)).ToList();
            var access = await accessService.ResolveAsync(user, token);
            if (requests.Any(ticket => !access.CanManageRequest(ticket.OrganizationId))) return Results.Forbid();
            if (requests.Count != ids.Length) return Results.NotFound();
            foreach (var request in requests)
            {
                var validation = request.AssignedSupportGroupId != null
                    ? await TicketAssigneeValidation.GroupAsync(db, accessService, TicketType.Request, request, req.AssignedToId, token)
                    : await TicketAssigneeValidation.RequestAsync(db, request.OrganizationId, req.AssignedToId, token);
                if (validation is not null) return validation;
            }
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(token)
                : null;
            foreach (var request in requests)
            {
                request.AssignedToId = string.IsNullOrWhiteSpace(req.AssignedToId) ? null : req.AssignedToId.Trim();
                request.UpdatedAt = DateTime.UtcNow;
                await repo.UpdateAsync(request);
            }

            var snapshotChanges = requests.Select(changed => new RequestSnapshotChangedEvent(changed.Id, changed.OrganizationId,
                DateTimeOffset.UtcNow, correlationContext.GetCorrelationId() ?? Guid.NewGuid().ToString("N"))).ToArray();
            await RequestSnapshotJournal.StageAsync(db, snapshotChanges, token);
            await db.SaveChangesAsync(token);
            if (transaction is not null) await transaction.CommitAsync(token);
            foreach (var change in snapshotChanges) await domainEvents.PublishAsync(change, token);
            return Results.Ok(new { updated = requests.Count });
        })
        .RequireAuthorization("RequestManager")
        .WithName("BulkAssignRequests")
        .WithSummary("Bulk assign requests to a user")
        .WithDescription("Assigns the selected requests to the specified team member.")
        .WithTags("Requests");

        staffGroup.MapPost("/{id}/state", async (
            [FromRoute] string id,
            [FromBody] QuickStateChangeRequest req,
            ClaimsPrincipal user,
            [FromServices] ICurrentUserAccessService accessService,
            [FromServices] IRepository<Request> repo,
            [FromServices] HelpdeskDbContext db,
            [FromServices] ITicketSlaCompletionService ticketSlaCompletionService,
            [FromServices] ITicketNotificationService ticketNotificationService,
            [FromServices] IDomainEventPublisher domainEvents,
            [FromServices] ICorrelationContext correlationContext,
            CancellationToken token) =>
        {
            var request = await repo.GetAsync(id);
            if (request is null)
            {
                return Results.NotFound();
            }

            var access = await accessService.ResolveAsync(user, token);
            if (!TicketAccessPolicy.CanWrite(access, request))
            {
                return access.HasRestrictedWorkforceAccess && !TicketAccessPolicy.CanRead(access, request) ? Results.NotFound() : Results.Forbid();
            }

            if (!Enum.IsDefined(req.NewState)) return Results.BadRequest("Invalid ticket state.");
            if (request.State == req.NewState && (req.NewState == TicketState.OnHold
                    ? request.OperatorHold == true : !RequestHoldPolicy.IsOperatorHeld(request)))
                return Results.Ok(new { request.Id, State = request.State, StateVersion = request.WorkflowStateVersion });
            var previousState = request.State;
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(token) : null;
            // Repeating OnHold explicitly takes ownership even when a timeout
            // already installed the same public state.
            await ApplyActorStateAsync(request, req.NewState, db, token);
            ApplyClosedAtTransition(request, previousState, request.State);
            request.UpdatedAt = DateTime.UtcNow;
            await repo.UpdateAsync(request);
            var snapshotChange = new RequestSnapshotChangedEvent(id, request.OrganizationId,
                DateTimeOffset.UtcNow, correlationContext.GetCorrelationId() ?? Guid.NewGuid().ToString("N"));
            await RequestSnapshotJournal.StageAsync(db, [snapshotChange], token);
            await db.SaveChangesAsync(token);
            if (transaction is not null) await transaction.CommitAsync(token);
            await domainEvents.PublishAsync(snapshotChange, token);

            if (request.State == TicketState.Resolved)
            {
                await ticketSlaCompletionService.HandleTicketClosedAsync(request.Id, "quick-state", DateTimeOffset.UtcNow);
            }

            if (previousState != TicketState.Resolved &&
                request.State == TicketState.Resolved &&
                string.IsNullOrWhiteSpace(request.RequestFormId))
            {
                await SendResolvedNotificationAsync(request, ticketNotificationService, token);
            }

            return Results.Ok(new { request.Id, State = request.State, StateVersion = request.WorkflowStateVersion });
        })
        .WithMetadata(new QueueAwareEndpoint())
        .WithName("QuickUpdateRequestState")
        .WithSummary("Quick update request state")
        .WithDescription("Updates one request state from a list row state picker.")
        .WithTags("Requests");

        group.MapGet("/{id}/worklogs", async (
            [FromRoute] string id,
            HttpContext context,
            [FromServices] ICurrentUserAccessService accessService,
            [FromServices] HelpdeskDbContext db,
            [FromServices] IRepository<WorkLog> repo,
            CancellationToken ct) =>
        {
            var authorization = await AuthorizeRequestAsync(id, context.User, accessService, db, requireManager: false, ct);
            if (authorization.Failure is not null)
            {
                return authorization.Failure;
            }

            var allLogs = await repo.GetAllAsync();
            var logs = allLogs
                .Where(log => log.TicketId == id)
                .Where(log => TicketAccessPolicy.CanReadStaffContent(authorization.Access!, authorization.Ticket!) || !log.IsInternalNote)
                .Select(l => new WorkLogDto
            {
                Id = l.Id,
                TicketId = l.TicketId,
                NotesHtml = l.NotesHtml,
                NotesText = l.NotesText,
                Hours = l.Hours,
                IsInternalNote = l.IsInternalNote,
                LoggedAt = l.LoggedAt,
                TechnicianId = l.TechnicianId
            });
            return Results.Ok(logs);
        });

        group.MapGet("/{id}/timeline", async (
            [FromRoute] string id,
            [FromQuery] string? order,
            HttpContext context,
            [FromServices] ICurrentUserAccessService accessService,
            [FromServices] HelpdeskDbContext db,
            CancellationToken ct) =>
        {
            var authorization = await AuthorizeRequestAsync(id, context.User, accessService, db, requireManager: false, ct);
            if (authorization.Failure is not null)
            {
                return authorization.Failure;
            }

            var timelineQuery = db.TicketTimelineEvents
                .AsNoTracking()
                .Where(evt => evt.TicketId == id);
            var restricted = authorization.Access!.HasRestrictedWorkforceAccess;
            timelineQuery = TicketTimelineAccess.Filter(timelineQuery,
                TicketAccessPolicy.CanReadStaffContent(authorization.Access, authorization.Ticket!), restricted);

            // The ticket and visibility filters remain in SQL. SQLite cannot order
            // DateTimeOffset, so order this already bounded ticket history in memory.
            var events = await timelineQuery.ToListAsync(ct);
            var ordered = string.Equals(order, "asc", StringComparison.OrdinalIgnoreCase)
                ? events.OrderBy(evt => evt.CreatedUtc)
                : events.OrderByDescending(evt => evt.CreatedUtc);
            var timeline = ordered.Select(evt => TicketTimelineAccess.Project(ToTimelineDto(evt), restricted)).ToList();

            return Results.Ok(timeline);
        }).WithMetadata(new QueueAwareEndpoint());

        group.MapGet("/{id}/timeline/stream", StreamTimeline).WithMetadata(new QueueAwareEndpoint());

        group.MapPost("/{id}/worklogs", async (
            [FromRoute] string id,
            [FromBody] CreateWorkLogDto dto,
            ClaimsPrincipal user,
            HttpContext context,
            [FromServices] ICurrentUserAccessService accessService,
            [FromServices] HelpdeskDbContext db,
            [FromServices] IRequestSender sender,
            CancellationToken ct) =>
        {
            var authorization = await AuthorizeRequestAsync(id, context.User, accessService, db, requireManager: false, ct, requireContributor: true);
            if (authorization.Failure is not null)
            {
                return authorization.Failure;
            }

            if ((dto.IsInternalNote || dto.Hours != 0) && !TicketAccessPolicy.CanWrite(authorization.Access!, authorization.Ticket!))
            {
                return Results.Forbid();
            }

            if (string.IsNullOrWhiteSpace(dto.Notes))
            {
                return Results.Problem("Notes cannot be empty", statusCode: 400);
            }

            var techId = user.FindFirstValue(ClaimTypes.NameIdentifier);
            var techName = user.Identity?.Name;
            var created = await sender.Send(new CreateWorkLogCommand(
                id,
                dto.Hours,
                dto.Notes,
                techId,
                techName,
                NotifyCustomer: !dto.IsInternalNote && !authorization.Access!.HasRestrictedWorkforceAccess,
                IsInternalNote: dto.IsInternalNote,
                AuthorizedTicket: authorization.Access.HasRestrictedWorkforceAccess ? authorization.Ticket : null));

            var response = new WorkLogDto
            {
                Id = created.Id,
                TicketId = created.TicketId,
                NotesHtml = created.NotesHtml,
                NotesText = created.NotesText,
                Hours = created.Hours,
                IsInternalNote = created.IsInternalNote,
                LoggedAt = created.LoggedAt,
                TechnicianId = created.TechnicianId,
                TechnicianName = user.Identity?.Name
            };
            return Results.Created($"/api/v1/worklogs/{response.Id}", response);
        }).WithMetadata(new QueueAwareEndpoint());

        group.MapDelete("/{id}", async (
            [FromRoute] string id,
            ClaimsPrincipal user,
            [FromServices] ICurrentUserAccessService accessService,
            [FromServices] IRepository<Request> repo,
            CancellationToken cancellationToken) =>
        {
            var request = await repo.GetAsync(id);
            if (request is null) return Results.Problem("Request not found", statusCode: 404);

            var access = await accessService.ResolveAsync(user, cancellationToken);
            if (!access.CanDeleteRequest(request.OrganizationId)) return Results.Forbid();

            return await repo.DeleteAsync(id)
                ? Results.NoContent()
                : Results.Problem("Request not found", statusCode: 404);
        });
    }

    private static async Task<IResult> GetRequests(
        [FromServices] HelpdeskDbContext db,
        [FromServices] ICurrentUserAccessService accessService,
        ClaimsPrincipal user,
        HttpRequest httpRequest,
        CancellationToken cancellationToken,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        [FromQuery] TicketState? state = null,
        [FromQuery] bool activeOnly = false,
        [FromQuery] bool historicOnly = false,
        [FromQuery] bool aiOnly = false,
        [FromQuery] bool includeTotal = true,
        [FromQuery] bool summaryOnly = false,
        [FromQuery] string? q = null)
    {
        if (!TicketListQuery.TryParse(httpRequest.Query, false, out var filters, out var filterError)) return Results.BadRequest(new { error = filterError });
        page = page.HasValue ? Math.Clamp(page.Value, 1, 1_000_000) : null;
        var effectivePageSize = Math.Clamp(pageSize ?? 10, 1, 100);

        var access = await accessService.ResolveAsync(user, cancellationToken);
        var query =
            from r in filters.Apply(TicketAccessPolicy.Readable(db.Requests.AsNoTracking(), access, TicketType.Request), false)
            join c in db.Customers.AsNoTracking() on r.CustomerId equals c.Id into rc
            from c in rc.DefaultIfEmpty()
            join o in db.Organizations.AsNoTracking() on r.OrganizationId equals o.Id into co
            from o in co.DefaultIfEmpty()
            select new
            {
                Request = r,
                OrgName = o != null ? o.Name : null,
                CustomerId = c != null ? c.Id : null,
                CustomerName = c != null ? c.Name : null,
                CustomerEmail = c != null ? c.Email : null
            };

        if (!filters.ExplicitStates)
        {
            if (state is not null)
            {
                query = query.Where(x => x.Request.State == state);
            }
            else if (historicOnly || httpRequest.Query["view"] == "historic")
            {
                query = query.Where(x => x.Request.State == TicketState.Resolved);
            }
            else if (activeOnly)
            {
                query = query.Where(x => x.Request.State != TicketState.Resolved);
            }
            else
            {
                query = query.Where(x => x.Request.State != TicketState.Resolved);
            }
        }

        if (aiOnly && access.HasRestrictedWorkforceAccess) return Results.Forbid();
        if (aiOnly)
        {
            query = query.Where(x =>
                x.Request.SourceTicketId != null ||
                x.Request.SourceAutomationBindingId != null);
        }

        if (!string.IsNullOrWhiteSpace(q))
        {
            var like = "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL"
                ? query.Where(x =>
                    EF.Functions.ILike(x.Request.Title, like, "\\") ||
                    EF.Functions.ILike(x.Request.Description, like, "\\") ||
                    EF.Functions.ILike(x.Request.TrackingId, like, "\\") ||
                    EF.Functions.ILike(x.OrgName!, like, "\\") ||
                    EF.Functions.ILike(x.CustomerName!, like, "\\") ||
                    EF.Functions.ILike(x.CustomerEmail!, like, "\\"))
                : query.Where(x =>
                    EF.Functions.Like(x.Request.Title, like, "\\") ||
                    EF.Functions.Like(x.Request.Description, like, "\\") ||
                    EF.Functions.Like(x.Request.TrackingId, like, "\\") ||
                    EF.Functions.Like(x.OrgName!, like, "\\") ||
                    EF.Functions.Like(x.CustomerName!, like, "\\") ||
                    EF.Functions.Like(x.CustomerEmail!, like, "\\"));
        }

        var totalCount = includeTotal ? await query.CountAsync(cancellationToken) : 0;

        var visibleSourceTickets = TicketAccessPolicy.Readable(db, access);
        var orderedQuery = filters.Order(query, "Request")
            .Select(x => new
            {
                x.Request.OrganizationId,
                x.Request.Id,
                x.Request.Title,
                x.Request.Description,
                x.Request.Priority,
                x.Request.State,
                x.Request.CreatedAt,
                UpdatedAt = x.Request.UpdatedAt ?? x.Request.CreatedAt,
                x.Request.TrackingId,
                x.Request.AssignedToId,
                x.Request.AssignedSupportGroupId,
                AssignedSupportGroupName = db.SupportGroups.Where(supportGroup => supportGroup.Id == x.Request.AssignedSupportGroupId)
                    .Select(supportGroup => supportGroup.Name).FirstOrDefault(),
                x.Request.QueueAssignmentVersion,
                x.Request.LastReplierName,
                CustomerOrgName = x.OrgName,
                x.CustomerId,
                x.CustomerName,
                x.CustomerEmail,
                x.Request.ServiceId,
                x.Request.RequestFormId,
                x.Request.PayloadJson,
                SourceTicketId = visibleSourceTickets.Any(source => source.Id == x.Request.SourceTicketId)
                    ? x.Request.SourceTicketId : null,
                SourceAutomationBindingId = access.HasRestrictedWorkforceAccess ? null : x.Request.SourceAutomationBindingId,
                x.Request.AdministrativeClosureReason,
                x.Request.WorkflowStateVersion,
                x.Request.WorkflowStatus,
                x.Request.WorkflowBlockReason,
                x.Request.WorkflowUpdatedAt
            });

        var rawItems = page.HasValue
            ? await orderedQuery
                .Skip((page.Value - 1) * effectivePageSize)
                .Take(effectivePageSize)
                .ToListAsync(cancellationToken)
            : await orderedQuery.ToListAsync(cancellationToken);

        var requestIds = rawItems.Select(x => x.Id).ToList();
        if (summaryOnly)
        {
            var summaryItems = rawItems.Select(i => new RequestDto
            {
                OrganizationId = i.OrganizationId,
                Id = i.Id,
                Title = i.Title,
                Description = i.Description,
                Priority = i.Priority,
                State = i.State,
                CreatedAt = i.CreatedAt,
                UpdatedAt = i.UpdatedAt,
                TrackingId = i.TrackingId,
                AssignedToId = i.AssignedToId,
                AssignedSupportGroupId = i.AssignedSupportGroupId,
                AssignedSupportGroupName = i.AssignedSupportGroupName,
                QueueAssignmentVersion = i.QueueAssignmentVersion,
                LastReplierName = i.LastReplierName,
                CustomerOrgName = i.CustomerOrgName,
                CustomerId = i.CustomerId,
                CustomerName = i.CustomerName,
                CustomerEmail = i.CustomerEmail,
                CategoryIds = [],
                ServiceId = i.ServiceId,
                RequestFormId = i.RequestFormId,
                PayloadJson = i.PayloadJson,
                SourceTicketId = i.SourceTicketId,
                SourceAutomationBindingId = i.SourceAutomationBindingId,
                AdministrativeClosureReason = i.AdministrativeClosureReason,
                StateVersion = i.WorkflowStateVersion,
                WorkflowStatus = i.WorkflowStatus,
                WorkflowBlockReason = i.WorkflowBlockReason,
                WorkflowUpdatedAt = i.WorkflowUpdatedAt
            }).ToList();

            return Results.Ok(new PagedResponse<RequestDto>
            {
                Page = page ?? 1,
                PageSize = effectivePageSize,
                TotalCount = includeTotal ? totalCount : summaryItems.Count,
                Items = summaryItems
            });
        }

        var categoryLookup = await db.RequestCategoryLinks
            .Where(link => requestIds.Contains(link.RequestId))
            .GroupBy(link => link.RequestId)
            .ToDictionaryAsync(
                g => g.Key,
                g => g.Select(link => link.TicketCategoryId).ToList(), cancellationToken);
        var sourceTicketIds = rawItems
            .Select(x => x.SourceTicketId)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct()
            .ToList();
        var sourceTicketLookup = sourceTicketIds.Count == 0
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : await TicketAccessPolicy.Readable(db, access)
                .AsNoTracking()
                .Where(x => sourceTicketIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.TrackingId, cancellationToken);

        var items = rawItems.Select(i => new RequestDto
        {
            OrganizationId = i.OrganizationId,
            Id = i.Id,
            Title = i.Title,
            Description = i.Description,
            Priority = i.Priority,
            State = i.State,
            CreatedAt = i.CreatedAt,
            UpdatedAt = i.UpdatedAt,
            TrackingId = i.TrackingId,
            AssignedToId = i.AssignedToId,
            AssignedSupportGroupId = i.AssignedSupportGroupId,
            AssignedSupportGroupName = i.AssignedSupportGroupName,
            QueueAssignmentVersion = i.QueueAssignmentVersion,
            LastReplierName = i.LastReplierName,
            CustomerOrgName = i.CustomerOrgName,
            CustomerId = i.CustomerId,
            CustomerName = i.CustomerName,
            CustomerEmail = i.CustomerEmail,
            CategoryIds = categoryLookup.TryGetValue(i.Id, out var ids) ? ids : new List<Guid>(),
            ServiceId = i.ServiceId,
            RequestFormId = i.RequestFormId,
            PayloadJson = i.PayloadJson,
            SourceTicketId = i.SourceTicketId,
            SourceTicketTrackingId = !string.IsNullOrWhiteSpace(i.SourceTicketId) && sourceTicketLookup.TryGetValue(i.SourceTicketId, out var trackingId)
                ? trackingId
                : null,
            SourceAutomationBindingId = i.SourceAutomationBindingId,
            AdministrativeClosureReason = i.AdministrativeClosureReason,
            StateVersion = i.WorkflowStateVersion,
            WorkflowStatus = i.WorkflowStatus,
            WorkflowBlockReason = i.WorkflowBlockReason,
            WorkflowUpdatedAt = i.WorkflowUpdatedAt
        }).ToList();

        var response = new PagedResponse<RequestDto>
        {
            Page = page ?? 1,
            PageSize = effectivePageSize,
            TotalCount = includeTotal ? totalCount : items.Count,
            Items = items
        };

        return Results.Ok(response);
    }

    private static List<Guid> NormalizeCategoryIds(IEnumerable<Guid>? categoryIds)
    {
        return categoryIds?
            .Where(x => x != Guid.Empty)
            .Distinct()
            .ToList()
            ?? new List<Guid>();
    }

    private static async Task ApplyActorStateAsync(Request request, TicketState requestedState, HelpdeskDbContext db, CancellationToken ct)
    {
        if (request.AdministrativeClosureReason != null)
            return;

        var wasOperatorHeld = RequestHoldPolicy.IsOperatorHeld(request);
        request.OperatorHold = requestedState == TicketState.OnHold;
        var unknown = await db.RequestTasks.AnyAsync(task => task.RequestId == request.Id
            && task.Type == RequestTaskType.Automation && task.LastAutomationStatus != null
            && (task.LastAutomationStatus.ToLower() == "executionunknownmanualreconcile"
                || task.LastAutomationStatus.ToLower() == "submituncertainmanualreconcile"), ct);
        var unrelated = RequestHoldPolicy.HasUnrelatedWorkflowHold(request);
        request.State = request.OperatorHold == true || unknown || unrelated ? TicketState.OnHold : requestedState;
        if (!unrelated)
        {
            if (unknown)
            {
                request.WorkflowStatus = "NeedsReconciliation";
                request.WorkflowBlockReason = AutomationTaskStatuses.ReconciliationHoldReason;
            }
            else if (request.OperatorHold == true)
            {
                request.WorkflowStatus = RequestHoldPolicy.OperatorStatus;
                request.WorkflowBlockReason = RequestHoldPolicy.OperatorReason;
            }
            else if (RequestHoldPolicy.OwnsOperatorMetadata(request) || RequestHoldPolicy.OwnsReconciliationHold(request))
            {
                request.WorkflowStatus = requestedState == TicketState.Resolved ? "Completed" : "InProgress";
                request.WorkflowBlockReason = null;
            }
            request.WorkflowUpdatedAt = DateTimeOffset.UtcNow;
        }
        if (wasOperatorHeld && request.OperatorHold == false && !unknown && !unrelated)
        {
            // Reuse the durable continuation worker after an operator releases
            // a known outcome; no callback has to arrive a second time.
            var continuation = await db.RequestTasks.Where(task => task.RequestId == request.Id)
                .OrderBy(task => task.Type == RequestTaskType.Automation ? 0 : 1)
                .ThenBy(task => task.Order).ThenBy(task => task.Id).FirstOrDefaultAsync(ct);
            if (continuation is not null)
            {
                continuation.AutomationContinuationPending = true;
                // A fresh wake-up must advance the version even when an older
                // worker already owns this same true marker.
                db.Entry(continuation).Property(task => task.AutomationStateVersion).IsModified = true;
            }
        }
    }

    private static void ApplyClosedAtTransition(Ticket ticket, TicketState previousState, TicketState currentState)
    {
        if (previousState != TicketState.Resolved && currentState == TicketState.Resolved)
        {
            ticket.ClosedAt = DateTimeOffset.UtcNow;
        }
        else if (previousState == TicketState.Resolved && currentState != TicketState.Resolved)
        {
            ticket.ClosedAt = null;
        }
    }

    private static async Task<IResult?> ValidateCategorySelectionAsync(
        HelpdeskDbContext db,
        IReadOnlyCollection<Guid> categoryIds,
        TicketCategoryType requestedType,
        CancellationToken token,
        string? organizationId,
        IReadOnlyCollection<Guid>? existingIds = null)
    {
        if (categoryIds.Count == 0)
        {
            return null;
        }

        var tenantId = Guid.TryParse(organizationId, out var parsedTenantId) ? parsedTenantId : (Guid?)null;
        var preservedIds = existingIds ?? Array.Empty<Guid>();
        var found = await db.TicketCategories
            .AsNoTracking()
            .Where(x => categoryIds.Contains(x.Id) &&
                (preservedIds.Contains(x.Id) || (x.IsActive && (x.TenantId == null || x.TenantId == tenantId))))
            .Select(x => new { x.Id, x.Type })
            .ToListAsync(token);

        if (found.Count != categoryIds.Count)
        {
            return Results.BadRequest("One or more category IDs are invalid.");
        }

        if (found.Any(x => !preservedIds.Contains(x.Id) && x.Type != requestedType && x.Type != TicketCategoryType.Service))
        {
            return Results.BadRequest($"Categories must match type '{requestedType}' or 'Service'.");
        }

        return null;
    }

    private static async Task<SlaClockSnapshot?> SyncAndComputeSlaAsync(
        string ticketId,
        ITicketSlaService ticketSlaService,
        ITicketSlaRepository ticketSlaRepository,
        ISlaClockService slaClockService,
        Ticket ticket,
        ISlaEscalationEvaluator escalationEvaluator,
        IDomainEventPublisher domainEvents,
        ICorrelationContext correlationContext,
        ILogger logger)
    {
        await ticketSlaService.AutoResumeIfDueAsync(ticketId);

        var state = await ticketSlaRepository.GetByTicketIdForUpdateAsync(ticketId);
        if (state is null)
        {
            return null;
        }

        var snapshot = slaClockService.Compute(state, DateTimeOffset.UtcNow);
        var changed = false;

        if (snapshot.ResponseBreached && !state.ResponseBreached)
        {
            state.ResponseBreached = true;
            changed = true;
            await domainEvents.PublishAsync(
                new TicketSlaBreachedDomainEvent(
                    ticketId,
                    ticket.OrganizationId,
                    SlaMetricType.Response,
                    state.Status,
                    DateTimeOffset.UtcNow,
                    SlaTriggerSources.System,
                    GetCorrelationId(correlationContext)),
                CancellationToken.None);
        }

        if (snapshot.ResolutionBreached && !state.ResolutionBreached)
        {
            state.ResolutionBreached = true;
            changed = true;
            await domainEvents.PublishAsync(
                new TicketSlaBreachedDomainEvent(
                    ticketId,
                    ticket.OrganizationId,
                    SlaMetricType.Resolution,
                    state.Status,
                    DateTimeOffset.UtcNow,
                    SlaTriggerSources.System,
                    GetCorrelationId(correlationContext)),
                CancellationToken.None);
        }

        if (snapshot.ResolutionBreached && state.Status != SlaStatus.Breached && state.Status != SlaStatus.Completed)
        {
            state.Status = SlaStatus.Breached;
            changed = true;
        }

        if (changed)
        {
            await ticketSlaRepository.UpdateAsync(state);
            snapshot = slaClockService.Compute(state, DateTimeOffset.UtcNow);
        }

        try
        {
            await escalationEvaluator.EvaluateAndNotifyAsync(ticket, state, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "SLA escalation evaluation failed for ticket {TicketId}.", ticketId);
        }

        return snapshot;
    }

    private static TicketSlaDto? ToSlaDto(SlaClockSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return null;
        }

        return new TicketSlaDto
        {
            StartedAt = snapshot.StartedAt,
            ResponseDueAt = snapshot.ResponseDueAt,
            ResolutionDueAt = snapshot.ResolutionDueAt,
            Status = snapshot.Status,
            PausedAt = snapshot.PausedAt,
            ResumeAt = snapshot.ResumeAt,
            PauseReason = snapshot.PauseReason,
            ResponseBreached = snapshot.ResponseBreached,
            ResolutionBreached = snapshot.ResolutionBreached,
            ResponseRemainingSeconds = (long)snapshot.ResponseRemaining.TotalSeconds,
            ResolutionRemainingSeconds = (long)snapshot.ResolutionRemaining.TotalSeconds,
            ResponsePercentUsed = snapshot.ResponsePercentUsed,
            ResolutionPercentUsed = snapshot.ResolutionPercentUsed
        };
    }

    private static async Task<Dictionary<string, AutomationBindingTaskState>> LoadAutomationBindingStatesAsync(
        HelpdeskDbContext db,
        string? requestFormId,
        IEnumerable<string?> templateIds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestFormId))
        {
            return new Dictionary<string, AutomationBindingTaskState>(StringComparer.OrdinalIgnoreCase);
        }

        var templateGuids = new List<Guid>();
        foreach (var templateId in templateIds)
        {
            if (Guid.TryParse(templateId, out var parsed))
            {
                templateGuids.Add(parsed);
            }
        }

        if (templateGuids.Count == 0)
        {
            return new Dictionary<string, AutomationBindingTaskState>(StringComparer.OrdinalIgnoreCase);
        }

        var bindings = await db.AutomationBindings.AsNoTracking()
            .Where(x => x.RequestFormId == requestFormId && templateGuids.Contains(x.TaskTemplateId))
            .ToListAsync(cancellationToken);

        return bindings.ToDictionary(
            x => x.TaskTemplateId.ToString("D"),
            x => new AutomationBindingTaskState(
                x.Enabled,
                x.SyncState,
                BuildAutomationBlockReason(x.Enabled, x.SyncState)),
            StringComparer.OrdinalIgnoreCase);
    }

    private static string? BuildAutomationBlockReason(bool enabled, AutomationBindingSyncState syncState)
        => !enabled ? "The NetRatel binding is disabled. Review the task’s binding in the request form editor."
            : syncState == AutomationBindingSyncState.Broken
                ? "The saved NetRatel job is unavailable. Review the connection and job in the request form editor."
                : null;

    private static async Task StreamTimeline(
        [FromRoute] string id,
        HttpContext context,
        [FromServices] ICurrentUserAccessService accessService,
        [FromServices] HelpdeskDbContext db,
        [FromServices] ITimelineEventBus eventBus,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var authorization = await AuthorizeRequestAsync(id, context.User, accessService, db, requireManager: false, ct);
        if (authorization.Failure is not null)
        {
            await authorization.Failure.ExecuteAsync(context);
            return;
        }

        var canReadInternalRequest = TicketAccessPolicy.CanReadStaffContent(authorization.Access!, authorization.Ticket!);
        var restricted = authorization.Access!.HasRestrictedWorkforceAccess;
        await RequestTimelineSse.RunAsync(id, context, db, eventBus, async token =>
        {
            var current = await AuthorizeRequestAsync(id, context.User, accessService, db, requireManager: false, token);
            if (current.Failure is not null) return false;
            canReadInternalRequest = TicketAccessPolicy.CanReadStaffContent(current.Access!, current.Ticket!);
            restricted = current.Access!.HasRestrictedWorkforceAccess;
            return true;
        }, item => TicketTimelineAccess.Includes(item, canReadInternalRequest, restricted),
            loggerFactory.CreateLogger("RequestEndpoints"), ct, item => TicketTimelineAccess.Project(item, restricted));
    }

    private static TicketTimelineEventDto ToTimelineDto(TicketTimelineEvent evt)
    {
        return TicketTimelineProjection.ToDto(evt);
    }

    private static async Task<RequestAuthorization> AuthorizeRequestAsync(
        string requestId,
        ClaimsPrincipal user,
        ICurrentUserAccessService accessService,
        HelpdeskDbContext db,
        bool requireManager,
        CancellationToken cancellationToken,
        bool requireContributor = false)
    {
        var request = await db.Requests.AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == requestId, cancellationToken);
        if (request is null) return new RequestAuthorization(null, null, Results.NotFound());

        var access = await accessService.ResolveAsync(user, cancellationToken);
        var canRead = TicketAccessPolicy.CanRead(access, request);
        var allowed = requireManager ? TicketAccessPolicy.CanWrite(access, request) :
            requireContributor ? TicketAccessPolicy.CanContribute(access, request) : canRead;
        return allowed
            ? new RequestAuthorization(access, request, null)
            : new RequestAuthorization(null, null, access.HasRestrictedWorkforceAccess && !canRead ? Results.NotFound() : Results.Forbid());
    }

    private sealed record RequestAuthorization(
        CurrentUserAccessProfile? Access,
        Request? Ticket,
        IResult? Failure);

    private static IEnumerable<string> NormalizeEmails(IEnumerable<string>? values)
    {
        return (values ?? Enumerable.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static string ToPlainTextDescription(
        IHtmlSanitizerService sanitizer,
        IHtmlToPlainTextConverter plainTextConverter,
        string? description)
    {
        var sanitized = sanitizer.Sanitize(description ?? string.Empty);
        return plainTextConverter.Convert(sanitized);
    }

    private static async Task<(IResult? Result, Customer? Customer)> ValidateCreateCustomerAsync(
        IRepository<Customer> customers,
        string? organizationId,
        string? customerId)
    {
        if (string.IsNullOrWhiteSpace(customerId))
        {
            return (Results.BadRequest("Customer is required."), null);
        }

        if (string.IsNullOrWhiteSpace(organizationId))
        {
            return (Results.BadRequest("Organization is required."), null);
        }

        var customer = await customers.GetAsync(customerId);
        if (customer is null)
        {
            return (Results.BadRequest("Customer was not found."), null);
        }

        if (!customer.IsEnabled)
        {
            return (Results.BadRequest("Customer is disabled."), null);
        }

        if (!string.Equals(customer.OrganizationId, organizationId, StringComparison.OrdinalIgnoreCase))
        {
            return (Results.BadRequest("Customer must belong to the selected organization."), null);
        }

        return (null, customer);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static async Task SendResolvedNotificationAsync(
        Request request,
        ITicketNotificationService ticketNotificationService,
        CancellationToken token)
    {
        var recipient = FirstNonEmpty(request.RequesterEmail);
        if (string.IsNullOrWhiteSpace(recipient))
        {
            return;
        }

        await ticketNotificationService.SendTicketResolvedAsync(
            request,
            recipient,
            recipient,
            request.CcRecipients,
            token);
    }

    private static string GetCorrelationId(ICorrelationContext correlationContext)
    {
        return correlationContext.GetCorrelationId() ?? $"corr-{Guid.NewGuid():N}";
    }
}

internal sealed record AutomationBindingTaskState(
    bool Enabled,
    AutomationBindingSyncState SyncState,
    string? BlockReason)
{
    public bool ReadyToStart => Enabled && SyncState != AutomationBindingSyncState.Broken;
}

internal sealed record BulkStateChangeRequest(List<string> Ids, TicketState NewState, string? Comment);

internal sealed record QuickStateChangeRequest(TicketState NewState);

internal sealed record BulkAssignRequest(List<string> Ids, string? AssignedToId);
