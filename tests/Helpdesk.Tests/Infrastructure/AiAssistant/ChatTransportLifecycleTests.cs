using System.Text.Json;
using System.Threading.Channels;
using Helpdesk.AgentClient;
using Helpdesk.Application.Events;
using Helpdesk.Application.AiAssistant.Chat;
using Helpdesk.Infrastructure.AiAssistant.Chat;
using Helpdesk.Infrastructure.Configuration;
using Helpdesk.Infrastructure.Orchestration;
using Helpdesk.Infrastructure.Persistence.Connectivity;
using Helpdesk.Mcp.Tools;
using Helpdesk.Shared.AiAssistant.Chat;
using Helpdesk.Shared.DTOs.Orchestration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Helpdesk.Tests.Infrastructure.AiAssistant;

public sealed partial class ChatTransportLifecycleTests(ChatPostgresFixture fixture) : IClassFixture<ChatPostgresFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_child_chain_receives_multiple_followups_under_one_idempotent_admission(bool organization)
    {
        await using var run = await Run.CreateAsync(fixture, organization: organization);
        await run.SendAsync();
        await run.Client.EmitAsync(new { type = "text", sessionId = run.Client.SessionId, text = "Same valid answer." });
        await run.Client.CompleteAsync(1, ["child-a", "child-b"]);
        await run.WaitForAsync(items => items.Count(x => x.Type == "turn_completed") == 1);
        await using (var db = fixture.Context())
        {
            var store = fixture.Store(db);
            var pending = await store.LoadAsync(run.Scope, run.Conversation, 0, "operator", default);
            Assert.Equal(ChatState.WaitingForChildren, pending.State);
            Assert.Equal(run.Request.ClientMessageId, pending.ActiveMessageId);
            Assert.Equal(new[] { "child-a", "child-b" }, pending.Continuation!.OpenChildRunIds);
            Assert.False(await store.AcceptMessageAsync(run.Scope, run.Request, "operator", default));
            await Assert.ThrowsAsync<ChatConflictException>(() => store.AcceptMessageAsync(run.Scope,
                run.Request with { ClientMessageId = Guid.NewGuid(), Text = "New unrelated task" }, "operator", default));
        }
        Assert.False(run.Client.Disposed);
        // A duplicate native completion is identified by ordinal, not its text.
        await run.Client.CompleteAsync(1, ["child-a", "child-b"]);
        await run.Client.EmitAsync(new { type = "text_delta", sessionId = run.Client.SessionId, text = "Continuation draft" });
        var delta = await run.WaitForDeltaAsync("Continuation draft");
        Assert.Equal(run.Request.ClientMessageId, delta.OperatorMessageId);
        await run.Client.EmitAsync(new { type = "text", sessionId = run.Client.SessionId, text = "Same valid answer." });
        await run.Client.CompleteAsync(2, ["child-b"]);
        await run.WaitForAsync(items => items.Count(x => x.Type == "turn_completed") == 2);
        await run.Client.EmitAsync(new { type = "text", sessionId = run.Client.SessionId, text = "Final report." });
        await run.Client.CompleteAsync(3, []);
        var events = await run.WaitForAsync(items => items.Count(x => x.Type == "turn_completed") == 3);
        Assert.Single(events, x => x.Type == "operator");
        Assert.Equal(3, events.Count(x => x.Type == "assistant"));
        Assert.Equal(2, events.Count(x => x.Type == "assistant" && x.Text == "Same valid answer."));
        Assert.All(events.Where(x => x.Type != "operator"), x => Assert.Null(x.ClientMessageId));
        Assert.Equal(new[] { 1, 2, 3 }, events.Where(x => x.Type == "turn_completed")
            .Select(x => ChatContinuationSafety.Read(x.MetadataJson)!.TurnNumber!.Value));
        Assert.Single(run.Client.Sent);
        await using var check = fixture.Context();
        var reloaded = await fixture.Store(check).LoadAsync(run.Scope, run.Conversation, 0, "operator", default);
        Assert.Equal(ChatState.Idle, reloaded.State);
        Assert.Empty(reloaded.Continuation!.OpenChildRunIds!);
        Assert.Equal(events.Count, reloaded.Events.Count);
    }

    [Fact]
    public async Task Child_approval_remains_actionable_after_parent_completion_without_auto_approval()
    {
        await using var run = await Run.CreateAsync(fixture);
        await run.SendAsync();
        await run.Client.EmitApprovalAsync("child-call");
        await run.Client.CompleteAsync(1, ["child-a"]);
        await run.WaitForAsync(items => items.Any(x => x.Type == "turn_completed"));
        await using (var db = fixture.Context())
        {
            var pending = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            Assert.Equal(ChatState.AwaitingApproval, pending.State);
            Assert.Null((await db.Set<AiAssistantChatInteraction>().SingleAsync(x => x.ConversationId == run.Conversation)).SelectedKey);
            Assert.Empty(run.Client.Responses);
            await fixture.Store(db).AcceptApprovalAsync(run.Scope, "child-call", new(run.Conversation, "approve_once"), "approver", default);
        }
        await run.Manager.RespondAsync(run.Conversation, "child-call", "approve_once", default);
        Assert.Equal((run.Client.SessionId, "child-call", "approve_once"), Assert.Single(run.Client.Responses));
        await run.Client.EmitAsync(new { type = "text", sessionId = run.Client.SessionId, text = "Approved child report." });
        await run.Client.CompleteAsync(2, []);
        await run.WaitForAsync(items => items.Count(x => x.Type == "turn_completed") == 2);
        await using var check = fixture.Context();
        Assert.Equal(ChatState.Idle, (await check.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation)).State);
    }

    [Theory]
    [InlineData("failed", false, ChatState.WaitingForChildren)]
    [InlineData("completed", true, ChatState.WaitingForChildren)]
    [InlineData("skipped", true, ChatState.WaitingForChildren)]
    public async Task Failed_and_quiet_parent_outcomes_do_not_claim_children_finished(string outcome, bool quiet, ChatState expected)
    {
        await using var run = await Run.CreateAsync(fixture);
        await run.SendAsync();
        await run.Client.CompleteAsync(1, ["child-a"], outcome, quiet);
        await run.WaitForAsync(items => items.Any(x => x.Type == "turn_completed"));
        await using var check = fixture.Context();
        var saved = await fixture.Store(check).LoadAsync(run.Scope, run.Conversation, 0, "operator", default);
        Assert.Equal(expected, saved.State);
        Assert.Equal(outcome, saved.Continuation!.TurnOutcome);
        Assert.Equal(quiet, saved.Continuation.QuietEnd);
        Assert.Single(saved.Continuation.OpenChildRunIds!);
    }

    [Fact]
    public async Task Known_pending_children_cannot_be_cleared_by_a_legacy_unknown_snapshot()
    {
        await using var run = await Run.CreateAsync(fixture);
        await run.SendAsync();
        await run.Client.CompleteAsync(1, ["child-a"]);
        await run.WaitForAsync(items => items.Any(x => x.Type == "turn_completed"));
        await run.Client.CompleteAsync(2, null);
        await run.WaitForAsync(items => items.Count(x => x.Type == "turn_completed") == 2);
        await using var check = fixture.Context();
        var saved = await fixture.Store(check).LoadAsync(run.Scope, run.Conversation, 0, "operator", default);
        Assert.Equal(ChatState.WaitingForChildren, saved.State);
        Assert.False(saved.Continuation!.ChildSnapshotKnown);
        Assert.Null(saved.Continuation.OpenChildRunIds);
        Assert.Single(saved.Continuation.PendingChildRunIds!);
    }

    [Fact]
    public async Task Failed_parent_and_failed_empty_snapshot_retain_original_children_until_a_nonfailed_clear_turn()
    {
        await using var run = await Run.CreateAsync(fixture);
        await run.SendAsync();
        await run.Client.CompleteAsync(1, ["child-a"], "failed");
        await run.WaitForAsync(items => items.Count(x => x.Type == "turn_completed") == 1);
        Assert.False(run.Client.Disposed);
        await run.Client.CompleteAsync(2, [], "failed");
        await run.WaitForAsync(items => items.Count(x => x.Type == "turn_completed") == 2);
        await using (var db = fixture.Context())
        {
            var pending = await fixture.Store(db).LoadAsync(run.Scope, run.Conversation, 0, "operator", default);
            Assert.Equal(ChatState.WaitingForChildren, pending.State);
            Assert.Equal("failed", pending.Continuation!.TurnOutcome);
            Assert.Empty(pending.Continuation.OpenChildRunIds!);
            Assert.Single(pending.Continuation.PendingChildRunIds!);
        }
        await run.Client.EmitAsync(new { type = "text", sessionId = run.Client.SessionId, text = "The later child report completed." });
        await run.Client.CompleteAsync(3, []);
        await run.WaitForAsync(items => items.Count(x => x.Type == "turn_completed") == 3);
        await using var check = fixture.Context();
        var final = await fixture.Store(check).LoadAsync(run.Scope, run.Conversation, 0, "operator", default);
        Assert.Equal(ChatState.Idle, final.State);
        Assert.Empty(final.Continuation!.PendingChildRunIds!);
        Assert.Equal(2, final.Events.Count(x => x.Type == "turn_completed" && ChatContinuationSafety.Read(x.MetadataJson)!.TurnOutcome == "failed"));
        Assert.Single(run.Client.Sent);
    }

    [Fact]
    public async Task Child_observation_survives_idle_aging_but_expires_at_a_finite_durable_deadline()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 7, 10, 0, 0, TimeSpan.Zero));
        await using var run = await Run.CreateAsync(fixture, clock);
        await run.SendAsync();
        await run.Client.CompleteAsync(1, ["child-a"]);
        await run.WaitForAsync(items => items.Any(x => x.Type == "turn_completed"));
        clock.Advance(TimeSpan.FromMinutes(16));
        await run.Manager.SweepPendingContinuationsAsync(default);
        Assert.False(run.Client.Disposed);
        await using (var db = fixture.Context())
            Assert.Equal(ChatState.WaitingForChildren, (await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation)).State);
        clock.Advance(TimeSpan.FromMinutes(45));
        await run.Manager.SweepPendingContinuationsAsync(default);
        Assert.True(run.Client.Disposed);
        await using var check = fixture.Context();
        var expired = await fixture.Store(check).LoadAsync(run.Scope, run.Conversation, 0, "operator", default);
        Assert.Equal(ChatState.DeliveryUnknown, expired.State);
        Assert.Single(expired.Continuation!.OpenChildRunIds!);
        Assert.Contains(expired.Events, x => x.Type == "delivery_unknown" && x.Text.Contains("one-hour"));
        Assert.Single(run.Client.Sent);
    }

    [Fact]
    public async Task Disconnected_child_chain_reattachment_remains_uncertain_and_expires_without_an_unbounded_owner()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 7, 10, 0, 0, TimeSpan.Zero));
        await using var run = await Run.CreateAsync(fixture, clock);
        await run.SendAsync();
        await run.Client.CompleteAsync(1, ["child-a"]);
        await run.WaitForAsync(items => items.Any(x => x.Type == "turn_completed"));
        await run.Client.EmitAsync(new { type = "transport_closed" });
        await run.WaitForAsync(items => items.Any(x => x.Type == "delivery_unknown"));
        await run.Manager.RetireAsync(run.Conversation, default);
        var reattached = new ControlledClient
        {
            RecentMessages = JsonSerializer.SerializeToElement(new[]
            {
                new { role = "user", content = $"[helpdesk-chat:{run.Conversation:D}:{run.Request.ClientMessageId:D}]\nOriginal request" }
            })
        };
        run.Factory.Next = reattached;
        await run.Manager.ReconcileAsync(run.Conversation, default);
        Assert.False(reattached.Disposed);
        Assert.Equal(ChatTransportConnectionState.Connected, run.Manager.ObserveConnection(run.Conversation)!.State);
        clock.Advance(TimeSpan.FromMinutes(61));
        await run.Manager.SweepPendingContinuationsAsync(default);
        Assert.True(reattached.Disposed);
        Assert.Null(run.Manager.ObserveConnection(run.Conversation));
        await using (var check = fixture.Context())
        {
            var expired = await fixture.Store(check).LoadAsync(run.Scope, run.Conversation, 0, "operator", default);
            Assert.Equal(ChatState.DeliveryUnknown, expired.State);
            Assert.Single(expired.Continuation!.PendingChildRunIds!);
            Assert.Contains(expired.Events, x => x.Type == "delivery_unknown" && x.Text.Contains("one-hour"));
        }
        var creations = run.Factory.Creations;
        await Assert.ThrowsAsync<ChatConflictException>(() => run.Manager.ReconcileAsync(run.Conversation, default));
        Assert.Equal(creations, run.Factory.Creations);
        Assert.Empty(reattached.Sent);
        Assert.Single(run.Client.Sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quiet_connected_turn_keeps_original_identity_and_receives_late_terminal_output(bool failed)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 6, 8, 0, 0, TimeSpan.Zero));
        await using var run = await Run.CreateAsync(fixture, clock);
        await run.SendAsync();
        clock.Advance(TimeSpan.FromMinutes(6));
        await run.Manager.SweepStaleProcessingAsync(default);
        await run.Manager.SweepStaleProcessingAsync(default);
        await using (var db = fixture.Context())
        {
            var current = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            Assert.Equal(ChatState.Processing, current.State);
            Assert.Equal(run.Request.ClientMessageId, current.ActiveMessageId);
            Assert.Equal(run.Client.SessionId, current.AiAssistantSessionId);
            Assert.Equal(clock.GetUtcNow().AddMinutes(-6), current.LastTransportActivityAtUtc);
            Assert.Single(await db.Set<AiAssistantChatEvent>().Where(x => x.ConversationId == run.Conversation && x.Type == "observation_waiting").ToListAsync());
        }
        Assert.False(run.Client.Disposed);
        clock.Advance(TimeSpan.FromMinutes(40));
        await run.Manager.SweepStaleProcessingAsync(default);
        await run.Client.EmitAsync(new { type = "text_delta", sessionId = run.Client.SessionId, text = "Late live output" });
        var delta = await run.WaitForDeltaAsync("Late live output");
        await using (var db = fixture.Context())
        {
            var resumed = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            Assert.Equal(resumed.LastSequence, delta.AfterSequence);
            Assert.Equal(ChatState.Processing, resumed.State);
        }
        if (failed) await run.Client.EmitAsync(new { type = "error", sessionId = run.Client.SessionId });
        await run.Client.EmitAsync(new { type = "text", sessionId = run.Client.SessionId, text = failed ? "The read-only task could not finish." : "Read-only report complete." });
        await run.Client.EmitAsync(new { type = "turn_completed", sessionId = run.Client.SessionId, turnOutcome = failed ? "failed" : "completed" });
        var events = await run.WaitForAsync(items => items.Any(x => x.Type == "turn_completed"));
        Assert.Single(events, item => item.Type == "operator" && item.ClientMessageId == run.Request.ClientMessageId);
        Assert.Single(events, item => item.Type == "assistant");
        Assert.Single(events, item => item.Type == "turn_completed");
        Assert.Contains(events, item => item.Type == "observation_resumed");
        Assert.Equal(events.Count, events.Select(item => item.Sequence).Distinct().Count());
        Assert.Single(run.Client.Sent);
        await using var check = fixture.Context();
        Assert.Equal(ChatState.Idle, (await check.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation)).State);
    }

    [Fact]
    public async Task Foreground_stop_keeps_the_live_receiver_and_persists_only_the_matching_late_turn()
    {
        await using var run = await Run.CreateAsync(fixture);
        await run.SendAsync();
        await using (var db = fixture.Context())
            await fixture.Store(db).StopWaitingAsync(run.Scope, new(run.Conversation, run.Request.ClientMessageId), "operator", default);
        await run.Manager.ReconcileAsync(run.Conversation, default);
        Assert.False(run.Client.Disposed);

        await run.Client.CompleteAsync(9, []);
        await run.Client.EmitAsync(new { type = "text", sessionId = run.Client.SessionId, text = "Original late report" });
        await run.Client.CompleteAsync(1, []);
        var events = await run.WaitForAsync(items => items.Any(x => x.Type == "observation_reconciled"));

        Assert.Single(events, x => x.Type == "operator");
        Assert.Equal("Original late report", Assert.Single(events, x => x.Type == "assistant").Text);
        Assert.Equal(1, ChatContinuationSafety.Read(Assert.Single(events, x => x.Type == "turn_completed").MetadataJson)!.TurnNumber);
        Assert.Single(run.Client.Sent);
        Assert.Empty(run.Client.Responses);
        await using var verify = fixture.Context();
        var saved = await fixture.Store(verify).LoadAsync(run.Scope, run.Conversation, 0, "operator", default);
        Assert.Equal(ChatState.Idle, saved.State);
        Assert.Equal(run.Request.ClientMessageId, saved.ActiveMessageId);
    }

    [Fact]
    public async Task Automatic_recovery_has_backoff_a_finite_budget_and_explicit_manual_reset_without_resends()
    {
        var isolated = new ChatPostgresFixture();
        await isolated.InitializeAsync();
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 6, 8, 0, 0, TimeSpan.Zero));
            await using var run = await Run.CreateAsync(isolated, clock);
            await run.SendAsync();
            await using (var db = isolated.Context())
            {
                var current = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
                current.State = ChatState.DeliveryUnknown;
                await db.SaveChangesAsync();
            }
            await run.Manager.RetireAsync(run.Conversation, default);
            // A failed check itself consumes time; its backoff starts when it finishes.
            run.Factory.Next = new ControlledClient { FailConnect = true, OnConnect = () => clock.Advance(TimeSpan.FromSeconds(30)) };
            var initial = run.Factory.Creations;
            for (var attempt = 0; attempt < 6; attempt++)
            {
                await run.Manager.ReconcilePendingAsync(default);
                var count = run.Factory.Creations;
                await run.Manager.ReconcilePendingAsync(default);
                Assert.Equal(count, run.Factory.Creations);
                clock.Advance(TimeSpan.FromMinutes(6));
            }
            Assert.Equal(initial + 6, run.Factory.Creations);
            await run.Manager.ReconcilePendingAsync(default);
            Assert.Equal(initial + 6, run.Factory.Creations);
            await using (var db = isolated.Context())
            {
                var current = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
                Assert.Contains("paused after six", current.RecoveryResult);
                Assert.Equal(run.Request.ClientMessageId, current.ActiveMessageId);
            }
            await run.Manager.ReconcileAsync(run.Conversation, default);
            Assert.Equal(initial + 7, run.Factory.Creations);
            Assert.Single(run.Client.Sent);
            Assert.Empty(run.Factory.Next.Sent);
        }
        finally { await isolated.DisposeAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stalled_recovery_connection_terminates_on_deadline_or_caller_cancellation_without_resending(bool cancelCaller)
    {
        var clock = new DeadlineTimeProvider();
        await using var run = await Run.CreateAsync(fixture, clock);
        await run.SendAsync();
        await using (var db = fixture.Context())
        {
            var current = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            current.State = ChatState.DeliveryUnknown;
            await db.SaveChangesAsync();
        }
        await run.Manager.RetireAsync(run.Conversation, default);
        var stalled = new ControlledClient { ConnectGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        run.Factory.Next = stalled;
        using var caller = new CancellationTokenSource();
        using var testBudget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var recovery = run.Manager.ReconcileAsync(run.Conversation, caller.Token);
        await stalled.ConnectStarted.Task.WaitAsync(testBudget.Token);
        if (cancelCaller)
        {
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recovery.WaitAsync(testBudget.Token));
        }
        else
        {
            var (callback, state) = await clock.Deadline.Task.WaitAsync(testBudget.Token);
            callback(state);
            await recovery.WaitAsync(testBudget.Token);
        }
        Assert.True(stalled.Disposed);
        Assert.Empty(stalled.Sent);
        Assert.Single(run.Client.Sent);
        await using (var db = fixture.Context())
        {
            var current = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            Assert.Equal(ChatState.DeliveryUnknown, current.State);
            Assert.Equal(run.Request.ClientMessageId, current.ActiveMessageId);
            if (!cancelCaller) Assert.NotNull(current.RecoveryLastAttemptUtc);
        }
        run.Factory.Next = new ControlledClient();
        await run.Manager.ReconcileAsync(run.Conversation, testBudget.Token);
        Assert.Empty(run.Factory.Next.Sent);
        Assert.Empty(run.Factory.Next.Responses);
    }

    [Fact]
    public async Task FinalApprovalRenewsProviderProcessingLease()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero));
        await using var run = await Run.CreateAsync(fixture, clock);
        await run.SendAsync();
        await run.Client.EmitApprovalAsync("call-one");
        await run.WaitForAsync(events => events.Any(x => x.Type == "approval_request"));

        clock.Advance(TimeSpan.FromMinutes(20));
        await using (var db = fixture.Context())
        {
            await fixture.Store(db, timeProvider: clock).AcceptApprovalAsync("incidents", run.Ticket, "call-one", new(run.Conversation, "approve_once"), "approver", default);
            var accepted = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            Assert.Equal(ChatState.Processing, accepted.State);
            Assert.Equal(clock.GetUtcNow(), accepted.LastTransportActivityAtUtc);
        }
        await run.Manager.RespondAsync(run.Conversation, "call-one", "approve_once", default);
        Assert.Single(run.Client.Responses);

        await run.Manager.SweepStaleProcessingAsync(default);
        await AssertStateAsync(ChatState.Processing);
        clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
        await run.Manager.SweepStaleProcessingAsync(default);
        await AssertStateAsync(ChatState.Processing);
        clock.Advance(TimeSpan.FromSeconds(2));
        await run.Manager.SweepStaleProcessingAsync(default);
        await AssertStateAsync(ChatState.Processing);
        Assert.False(run.Client.Disposed);
        await run.WaitForAsync(events => events.Any(item => item.Type == "observation_waiting"));

        async Task AssertStateAsync(ChatState expected)
        {
            await using var check = fixture.Context();
            Assert.Equal(expected, await check.Set<AiAssistantChatConversation>().AsNoTracking()
                .Where(x => x.Id == run.Conversation).Select(x => x.State).SingleAsync());
        }
    }

    [Fact]
    public async Task ImmediateApprovalDeltaUsesCommittedDecisionBoundary()
    {
        await using var run = await Run.CreateAsync(fixture);
        await run.SendAsync();
        await run.Client.EmitApprovalAsync("call-one");
        await run.WaitForAsync(events => events.Any(x => x.Type == "approval_request"));
        long decisionHead;
        await using (var db = fixture.Context())
        {
            await fixture.Store(db).AcceptApprovalAsync("incidents", run.Ticket, "call-one", new(run.Conversation, "approve_once"), "approver", default);
            decisionHead = (await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation)).LastSequence;
        }
        run.Client.TextOnResponse = "Immediate resumed text";
        await run.Manager.RespondAsync(run.Conversation, "call-one", "approve_once", default);
        var delta = await run.WaitForDeltaAsync("Immediate resumed text");
        Assert.Equal(decisionHead, delta.AfterSequence);
        await using var check = fixture.Context();
        Assert.Equal(decisionHead, (await check.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation)).LastSequence);
    }

    [Fact]
    public async Task SharedApprovalHasOneAuditedWinnerAndCompletesThroughTransport()
    {
        await using var run = await Run.CreateAsync(fixture);
        await run.SendAsync();
        await run.Client.EmitApprovalAsync("call-one");
        await run.WaitForAsync(events => events.Any(x => x.Type == "approval_request"));

        async Task<bool> SelectAsync(string actor)
        {
            await using var db = fixture.Context();
            try
            {
                await fixture.Store(db).AcceptApprovalAsync("incidents", run.Ticket, "call-one", new(run.Conversation, "approve_once"), actor, default);
                return true;
            }
            catch (ChatConflictException) { return false; }
        }

        var winners = await Task.WhenAll(SelectAsync("operator-a"), SelectAsync("operator-b"));
        Assert.Single(winners, x => x);
        await using (var db = fixture.Context())
        {
            var selected = await db.Set<AiAssistantChatInteraction>().SingleAsync(x => x.ConversationId == run.Conversation);
            Assert.Equal(winners[0] ? "operator-a" : "operator-b", selected.AnsweredByUserId);
            await Assert.ThrowsAsync<ChatConflictException>(() => fixture.Store(db).AcceptApprovalAsync("incidents", run.Ticket, "call-one", new(run.Conversation, "deny"), "operator-c", default));
        }

        await run.Manager.RespondAsync(run.Conversation, "call-one", "approve_once", default);
        Assert.Equal((run.Client.SessionId, "call-one", "approve_once"), Assert.Single(run.Client.Responses));
        await run.Client.EmitAsync(new { type = "tool_result", sessionId = run.Client.SessionId, toolName = "safe_tool", callId = "call-one", result = "Synthetic approved tool result" });
        await run.Client.EmitAsync(new { type = "text", sessionId = run.Client.SessionId, text = "Approved work completed." });
        await run.Client.EmitAsync(new { type = "turn_completed", sessionId = run.Client.SessionId });
        var events = await run.WaitForAsync(events => events.Any(x => x.Type == "turn_completed"));
        Assert.Single(events, x => x.Type == "approval_response");
        Assert.Single(events, x => x.Type == "assistant");
        Assert.Equal("Synthetic approved tool result", JsonSerializer.Deserialize<ChatActivityMetadata>(
            Assert.Single(events, x => x.Type == "tool_result").MetadataJson!)!.Details!.Result);
        await using var check = fixture.Context();
        Assert.Equal(ChatState.Idle, (await check.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation)).State);
    }

    [Fact]
    public async Task FailedDecisionBecomesUnknownWhileAnotherApprovalRemainsPending()
    {
        await using var run = await Run.CreateAsync(fixture);
        await run.SendAsync();
        await run.Client.EmitApprovalAsync("call-one");
        await run.Client.EmitApprovalAsync("call-two");
        await run.WaitForAsync(events => events.Count(x => x.Type == "approval_request") == 2);
        await using (var db = fixture.Context())
            await fixture.Store(db).AcceptApprovalAsync("incidents", run.Ticket, "call-one", new(run.Conversation, "approve_once"), "approver", default);
        run.Client.FailResponse = true;
        await run.Manager.RespondAsync(run.Conversation, "call-one", "approve_once", default);
        await using var check = fixture.Context();
        Assert.Equal(ChatState.DeliveryUnknown, (await check.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation)).State);
        Assert.Null((await check.Set<AiAssistantChatInteraction>().SingleAsync(x => x.ConversationId == run.Conversation && x.CallId == "call-two")).SelectedKey);
        Assert.Single(run.Client.Responses);
        await Assert.ThrowsAsync<ChatConflictException>(() => fixture.Store(check).AcceptApprovalAsync("incidents", run.Ticket, "call-two", new(run.Conversation, "deny"), "other", default));
    }

    [Fact]
    public async Task Inconclusive_join_can_refresh_later_history_without_resending()
    {
        await using var run = await Run.CreateAsync(fixture);
        run.Client.FailSend = true; await run.SendAsync();
        var original = Assert.Single(run.Client.Sent);
        var inconclusive = new ControlledClient { RecentMessages = JsonSerializer.SerializeToElement(Array.Empty<object>()) };
        run.Factory.Next = inconclusive;
        await run.Manager.ReconcileAsync(run.Conversation, default);
        var refreshed = new ControlledClient { RecentMessages = JsonSerializer.SerializeToElement(new[] { new { role = "user", content = original } }) };
        run.Factory.Next = refreshed;
        await run.Manager.ReconcileAsync(run.Conversation, default);
        Assert.True(inconclusive.Disposed); Assert.Empty(inconclusive.Sent); Assert.Empty(refreshed.Sent);
        var events = await run.WaitForAsync(items => items.Any(x => x.Type == "recovery_admission_confirmed"));
        Assert.Single(events, x => x.Type == "recovery_inconclusive");
        Assert.Single(events, x => x.Type == "recovery_admission_confirmed");
        await using var db = fixture.Context();
        Assert.Equal(ChatState.DeliveryUnknown, (await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation)).State);
    }

    [Fact]
    public async Task Profile_conflict_finishes_recovery_progress_without_changing_ownership_or_resending()
    {
        await using var run = await Run.CreateAsync(fixture);
        run.Client.FailSend = true; await run.SendAsync();
        await using (var db = fixture.Context())
        {
            await fixture.Store(db).RequestRecoveryAsync("incidents", run.Ticket, run.Conversation, "operator", default);
            var row = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            row.ProviderProfileFingerprint = "other-provider"; await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<ChatConflictException>(() => run.Manager.ReconcileAsync(run.Conversation, default));
        await using var check = fixture.Context();
        var conversation = await check.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
        Assert.Equal("other-provider", conversation.ProviderProfileFingerprint);
        Assert.Equal(ChatState.DeliveryUnknown, conversation.State);
        Assert.Contains("unavailable", conversation.RecoveryResult);
        Assert.Single(run.Client.Sent);
    }

    [Theory]
    [InlineData("Final report after remote completion")]
    [InlineData("Partial work before remote interruption")]
    [InlineData("Still working")]
    [InlineData("Approval may be outstanding")]
    public async Task Role_content_join_cannot_prove_exact_turn_outcome_and_repeated_checks_keep_attached_owner(string historicalText)
    {
        await using var run = await Run.CreateAsync(fixture);
        run.Client.FailSend = true; await run.SendAsync();
        var original = Assert.Single(run.Client.Sent);
        var resumed = new ControlledClient { RecentMessages = JsonSerializer.SerializeToElement(new[]
        { new { role = "user", content = original }, new { role = "assistant", content = historicalText } }) };
        run.Factory.Next = resumed;
        await run.Manager.ReconcileAsync(run.Conversation, default);
        var count = run.Factory.Snapshots.Count;
        await run.Manager.ReconcileAsync(run.Conversation, default);
        await run.Manager.ReconcileAsync(run.Conversation, default);
        Assert.Equal(count, run.Factory.Snapshots.Count);
        Assert.False(resumed.Disposed); Assert.Empty(resumed.Sent); Assert.Empty(resumed.Responses);
        await using var db = fixture.Context();
        var conversation = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
        Assert.Equal(ChatState.DeliveryUnknown, conversation.State);
        Assert.Contains("outcome unknown", conversation.RecoveryResult);
        var events = await db.Set<AiAssistantChatEvent>().Where(x => x.ConversationId == run.Conversation).ToListAsync();
        Assert.Single(events, x => x.Type == "recovery_admission_confirmed");
        Assert.DoesNotContain(events, x => x.Type is "assistant" or "turn_completed");
    }

    [Fact]
    public async Task Native_request_UUID_diagnostic_stays_a_failed_tool_result_in_the_saved_transcript()
    {
        var tools = new HelpdeskTools(Substitute.For<IHelpdeskAgentClient>(),
            new AgentClientConfigurationStore(Path.Combine(Path.GetTempPath(), $"chat-tool-{Guid.NewGuid():N}.json")));
        var diagnostic = await tools.helpdesk_requests("get", JsonSerializer.SerializeToElement(new { requestId = "REQ-ABC-DEF-123" }));
        Assert.False(diagnostic.Success);
        Assert.Equal("request_uuid_required", diagnostic.Failure?.Code);

        await using var run = await Run.CreateAsync(fixture);
        await run.SendAsync();
        await run.Client.EmitAsync(new
        {
            type = "tool_result", sessionId = run.Client.SessionId, callId = "request-lookup",
            toolName = "helpdesk_requests", result = JsonSerializer.Serialize(diagnostic, JsonSerializerOptions.Web),
            toolFailureCode = diagnostic.Failure?.Code
        });
        var events = await run.WaitForAsync(items => items.Any(item => item.Type == "tool_result"));
        var activity = Assert.Single(events, item => item.Type == "tool_result");
        var details = JsonSerializer.Deserialize<ChatActivityMetadata>(activity.MetadataJson!)!.Details!;
        Assert.Equal("request_uuid_required", details.FailureCode);
        using var result = JsonDocument.Parse(details.Result!);
        Assert.False(result.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("validation_failed", result.RootElement.GetProperty("status").GetString());
        Assert.DoesNotContain(events, item => item.Type is "assistant" or "turn_completed");
    }

    [Fact]
    public async Task Parallel_native_tool_frames_persist_actual_payloads_and_source_times_per_call()
    {
        await using var run = await Run.CreateAsync(fixture); await run.SendAsync();
        foreach (var call in new[] { "parallel-one", "parallel-two" })
            await run.Client.EmitAsync(new { type = "tool_call", sessionId = run.Client.SessionId, callId = call, toolName = "provider/lookup", timestampMs = 1793606400000L,
                argumentsJson = "{\"query\":\"safe\",\"password\":\"PRIVATE_ARGUMENT\"}" });
        await run.Client.EmitAsync(new { type = "tool_result", sessionId = run.Client.SessionId, callId = "parallel-two", toolName = "provider/lookup", timestampMs = 1793606401000L,
            result = "{\"value\":2,\"token\":\"PRIVATE_RESULT\"}", toolFailureCode = "Denied" });
        await run.Client.EmitAsync(new { type = "turn_completed", sessionId = run.Client.SessionId });
        var events = await run.WaitForAsync(x => x.Any(e => e.Type == "turn_completed"));
        var tools = events.Where(x => x.Type is "tool_call" or "tool_result").ToList();
        Assert.Equal(3, tools.Count);
        foreach (var call in tools.Where(x => x.Type == "tool_call"))
            Assert.Equal("{\"query\":\"safe\",\"password\":\"PRIVATE_ARGUMENT\"}", JsonSerializer.Deserialize<ChatActivityMetadata>(call.MetadataJson!)!.Details!.Arguments);
        var result = JsonSerializer.Deserialize<ChatActivityMetadata>(Assert.Single(tools, x => x.Type == "tool_result").MetadataJson!)!;
        Assert.Equal("Denied", result.Details!.FailureCode); Assert.False(result.Details.Redacted);
        Assert.Equal("{\"value\":2,\"token\":\"PRIVATE_RESULT\"}", result.Details.Result);
        Assert.Equal("provider/lookup", result.Details.ToolName);
        Assert.NotNull(result.DurationMs); Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1793606401000L), result.Details.SourceTimestampUtc);
        Assert.Equal("parallel-two", Assert.Single(tools, x => x.Type == "tool_result").CallId);
    }

    [Theory]
    [InlineData("matched", true)]
    [InlineData("assistant-quote", false)]
    [InlineData("different-message", false)]
    [InlineData("legacy", false)]
    [InlineData("duplicate", false)]
    public async Task RecoveryRequiresExactUserMarkerAndNeverInfersCompletion(string historyKind, bool admissionConfirmed)
    {
        await using var run = await Run.CreateAsync(fixture);
        run.Client.FailSend = true;
        await run.SendAsync();
        var original = Assert.Single(run.Client.Sent);
        var history = historyKind switch
        {
            "matched" => new[] { new { role = "user", content = original }, new { role = "assistant", content = "Potentially intermediate response" } },
            "assistant-quote" => new[] { new { role = "assistant", content = original } },
            "different-message" => new[] { new { role = "user", content = original.Replace(run.Request.ClientMessageId.ToString("D"), Guid.NewGuid().ToString("D"), StringComparison.Ordinal) } },
            "legacy" => new[] { new { role = "user", content = run.Request.Text } },
            _ => new[] { new { role = "user", content = original }, new { role = "user", content = original } }
        };
        var resumed = new ControlledClient { RecentMessages = JsonSerializer.SerializeToElement(history) };
        run.Factory.Next = resumed;
        await run.Manager.ReconcileAsync(run.Conversation, default);
        Assert.Equal(run.Client.SessionId, resumed.RequestedSessionId);
        Assert.True(run.Client.Disposed);
        Assert.Single(run.Client.Sent);
        Assert.Empty(resumed.Sent);
        await using var db = fixture.Context();
        Assert.Equal(ChatState.DeliveryUnknown, (await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation)).State);
        var events = await db.Set<AiAssistantChatEvent>().Where(x => x.ConversationId == run.Conversation).ToListAsync();
        Assert.Contains(events, x => x.Type == (admissionConfirmed ? "recovery_admission_confirmed" : "recovery_inconclusive"));
        Assert.DoesNotContain(events, x => x.Type is "assistant" or "turn_completed");
        if (admissionConfirmed)
        {
            await resumed.EmitAsync(new { type = "text", sessionId = resumed.SessionId, text = "Authoritative final output" });
            await resumed.EmitAsync(new { type = "turn_completed", sessionId = resumed.SessionId });
            await resumed.EmitAsync(new { type = "session_joined", sessionId = resumed.SessionId, recentMessages = Array.Empty<object>() });
            var retained = await run.WaitForAsync(x => x.Any(e => e.Type == "recovery_inconclusive"));
            Assert.DoesNotContain(retained, x => x.Type is "assistant" or "turn_completed");
        }
    }

    [Fact]
    public async Task Administrator_confirmed_legacy_uncertain_session_reconciles_without_resending()
    {
        const string endpoint = "https://provider-a.invalid/hub/session";
        var runtime = new AiAssistantChatRuntimeState(Options.Create(new AiAssistantChatOptions
        {
            Enabled = true,
            Endpoint = endpoint,
            DeviceToken = "synthetic-device-token-a"
        }));
        await using var run = await Run.CreateAsync(fixture, runtimeState: runtime);
        run.Client.FailSend = true;
        await run.SendAsync();
        var original = Assert.Single(run.Client.Sent);

        await using (var db = fixture.Context())
        {
            var conversation = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            Assert.Equal(ChatState.DeliveryUnknown, conversation.State);
            Assert.NotNull(conversation.AiAssistantSessionId);
            conversation.ProviderProfileFingerprint = null;
            await db.SaveChangesAsync();
        }

        var confirmed = await ConfirmLegacySessionAsync(fixture, run.Conversation, endpoint);
        Assert.Equal(runtime.Current.ProfileFingerprint, confirmed.ProviderProfileFingerprint);
        var resumed = new ControlledClient
        {
            RecentMessages = JsonSerializer.SerializeToElement(new[] { new { role = "user", content = original } })
        };
        run.Factory.Next = resumed;

        await run.Manager.ReconcileAsync(run.Conversation, default);

        Assert.Equal(run.Client.SessionId, resumed.RequestedSessionId);
        Assert.Single(run.Client.Sent);
        Assert.Empty(resumed.Sent);
        var events = await run.WaitForAsync(items => items.Any(item => item.Type == "recovery_admission_confirmed"));
        Assert.Contains(events, item => item.Type == "recovery_admission_confirmed");

        await resumed.EmitAsync(new { type = "text", sessionId = resumed.SessionId, text = "Recovered historical turn output" });
        await resumed.EmitAsync(new { type = "turn_completed", sessionId = resumed.SessionId });
        await resumed.EmitAsync(new { type = "session_joined", sessionId = resumed.SessionId, recentMessages = Array.Empty<object>() });
        var retained = await run.WaitForAsync(items => items.Any(item => item.Type == "recovery_inconclusive"));
        Assert.DoesNotContain(retained, item => item.Type is "assistant" or "turn_completed");
        await using var check = fixture.Context();
        var persisted = await check.Set<AiAssistantChatConversation>().AsNoTracking().SingleAsync(x => x.Id == run.Conversation);
        Assert.Equal(ChatState.DeliveryUnknown, persisted.State);
        Assert.Equal(confirmed.ProviderProfileFingerprint, persisted.ProviderProfileFingerprint);
        Assert.Single(run.Client.Sent);
        Assert.Empty(resumed.Sent);
    }

    [Fact]
    public async Task ArchiveDuringConnectionCannotWriteSessionBindingOrSend()
    {
        await using var run = await Run.CreateAsync(fixture);
        run.Client.ConnectGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = run.SendAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await run.Client.ConnectStarted.Task.WaitAsync(timeout.Token);
        await using (var db = fixture.Context())
        {
            var conversation = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation, timeout.Token);
            conversation.State = ChatState.Archived;
            await db.SaveChangesAsync(timeout.Token);
        }
        run.Client.ConnectGate.TrySetResult();
        await sending.WaitAsync(timeout.Token);
        await using var check = fixture.Context();
        var archived = await check.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation, timeout.Token);
        Assert.Equal(ChatState.Archived, archived.State);
        Assert.Null(archived.AiAssistantSessionId);
        Assert.Empty(run.Client.Sent);
        Assert.True(run.Client.Disposed);
    }

    [Fact]
    public async Task FailedReconnectPersistsSafeOutcomeWithoutResending()
    {
        await using var run = await Run.CreateAsync(fixture);
        run.Client.FailSend = true;
        await run.SendAsync();
        var failed = new ControlledClient { FailConnect = true };
        run.Factory.Next = failed;
        await run.Manager.ReconcileAsync(run.Conversation, default);
        await using var db = fixture.Context();
        Assert.Equal(ChatState.DeliveryUnknown, (await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation)).State);
        var events = await db.Set<AiAssistantChatEvent>().Where(x => x.ConversationId == run.Conversation).ToListAsync();
        Assert.Contains(events, x => x.Type == "recovery_inconclusive");
        Assert.DoesNotContain("PRIVATE_PROVIDER_DETAIL", JsonSerializer.Serialize(events));
        Assert.Single(run.Client.Sent);
        Assert.Empty(failed.Sent);
        Assert.True(failed.Disposed);
    }

    [Fact]
    public async Task ArchivedConversationRejectsLateOutputAndFurtherSending()
    {
        await using var run = await Run.CreateAsync(fixture);
        await run.SendAsync();
        long archivedSequence;
        await using (var db = fixture.Context())
        {
            var conversation = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            conversation.State = ChatState.Archived;
            archivedSequence = conversation.LastSequence;
            await db.SaveChangesAsync();
        }
        await run.Client.EmitAsync(new { type = "text", sessionId = run.Client.SessionId, text = "Late remote response" });
        await run.Client.EmitAsync(new { type = "turn_completed", sessionId = run.Client.SessionId });
        // This attempt retires and drains the cached owner, providing a deterministic
        // barrier before checking that late callbacks left the archive untouched.
        await run.Manager.SendAsync(run.Conversation, run.Request.ClientMessageId, run.Request.Text, default);
        await using var check = fixture.Context();
        var archived = await check.Set<AiAssistantChatConversation>().AsNoTracking().SingleAsync(x => x.Id == run.Conversation);
        Assert.Equal(ChatState.Archived, archived.State);
        Assert.Equal(archivedSequence, archived.LastSequence);
        Assert.Single(run.Client.Sent);
        Assert.True(run.Client.Disposed);
    }

    [Theory]
    [InlineData("https://chat.invalid/hub/session", false)]
    [InlineData("http://10.23.45.67/hub/session", true)]
    public async Task Administrator_confirmed_legacy_session_resumes_with_its_historical_provider(
        string historicalEndpoint,
        bool allowPrivateHttp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (ticket, conversationId) = await fixture.CreateAsync();
        await using (var db = fixture.Context())
        {
            var conversation = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == conversationId);
            conversation.AiAssistantSessionId = "legacy-session";
            conversation.ProviderProfileFingerprint = null;
            await db.SaveChangesAsync(timeout.Token);
        }

        var runtime = new AiAssistantChatRuntimeState(Options.Create(new AiAssistantChatOptions
        {
            Enabled = true,
            Endpoint = historicalEndpoint,
            DeviceToken = "synthetic-device-token-a",
            AllowPrivateHttp = allowPrivateHttp
        }));

        await using (var db = fixture.Context())
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Netclaw:Enabled"] = "true",
                ["Netclaw:Endpoint"] = historicalEndpoint,
                ["Netclaw:DeviceToken"] = "synthetic-device-token-a",
                ["Netclaw:AllowPrivateHttp"] = allowPrivateHttp.ToString()
            }).Build();
            var settings = new IntegrationProviderSettingsService(
                db,
                configuration,
                new IntegrationProviderSecretProtector(new EphemeralDataProtectionProvider(NullLoggerFactory.Instance)),
                Options.Create(new AiAssistantChatOptions()),
                new DatabaseOptions { Provider = "PostgreSql" },
                TimeProvider.System,
                NullLogger<IntegrationProviderSettingsService>.Instance);
            var confirmed = await settings.ConfirmNetclawLegacySessionsAsync(new ConfirmNetclawLegacySessionsDto
            {
                HistoricalEndpoint = historicalEndpoint,
                AllowPrivateHttp = allowPrivateHttp,
                ExpectedEligibleConversations = 1,
                ConversationIds = [conversationId]
            }, "synthetic-admin", timeout.Token);
            Assert.Equal(runtime.Current.ProfileFingerprint, confirmed.ProviderProfileFingerprint);
        }

        await using var run = await Run.AttachAsync(fixture, ticket, conversationId, runtimeState: runtime, cancellationToken: timeout.Token);

        await run.SendAsync(timeout.Token);

        Assert.Equal("legacy-session", run.Client.RequestedSessionId);
        await using var check = fixture.Context();
        var adopted = await check.Set<AiAssistantChatConversation>().AsNoTracking().SingleAsync(x => x.Id == run.Conversation);
        Assert.Equal("legacy-session", adopted.AiAssistantSessionId);
        Assert.Equal(runtime.Current.ProfileFingerprint, adopted.ProviderProfileFingerprint);
    }

    [Fact]
    public async Task Unbound_legacy_session_is_never_reused_even_when_runtime_flag_is_true()
    {
        var runtime = new AiAssistantChatRuntimeState(Options.Create(EnabledTestOptions()));
        runtime.Publish(runtime.Current with { CanAdoptLegacySessions = true });
        await using var run = await Run.CreateAsync(fixture, runtimeState: runtime);
        await using (var db = fixture.Context())
        {
            var conversation = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            conversation.AiAssistantSessionId = "legacy-session";
            conversation.ProviderProfileFingerprint = null;
            await db.SaveChangesAsync();
        }

        await run.SendAsync();

        Assert.Null(run.Client.RequestedSessionId);
        await using var check = fixture.Context();
        Assert.Equal(ChatState.DeliveryUnknown, (await check.Set<AiAssistantChatConversation>().AsNoTracking().SingleAsync(x => x.Id == run.Conversation)).State);
        Assert.Equal("legacy-session", (await check.Set<AiAssistantChatConversation>().AsNoTracking().SingleAsync(x => x.Id == run.Conversation)).AiAssistantSessionId);
    }

    [Fact]
    public async Task Concurrently_appearing_unbound_session_is_rejected_after_connect_with_runtime_flag_true()
    {
        var runtime = new AiAssistantChatRuntimeState(Options.Create(EnabledTestOptions()));
        runtime.Publish(runtime.Current with { CanAdoptLegacySessions = true });
        await using var run = await Run.CreateAsync(fixture, runtimeState: runtime);
        run.Client.ConnectGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var sending = run.SendAsync();
        await run.Client.ConnectStarted.Task.WaitAsync(timeout.Token);

        await using (var db = fixture.Context())
        {
            var conversation = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation, timeout.Token);
            conversation.AiAssistantSessionId = run.Client.SessionId;
            conversation.ProviderProfileFingerprint = null;
            await db.SaveChangesAsync(timeout.Token);
        }

        run.Client.ConnectGate.TrySetResult();
        await sending.WaitAsync(timeout.Token);

        Assert.Null(run.Client.RequestedSessionId);
        Assert.Empty(run.Client.Sent);
        await using var check = fixture.Context();
        var persisted = await check.Set<AiAssistantChatConversation>().AsNoTracking().SingleAsync(x => x.Id == run.Conversation);
        Assert.Equal(ChatState.DeliveryUnknown, persisted.State);
        Assert.Equal("signalr/lifecycle-test", persisted.AiAssistantSessionId);
        Assert.Null(persisted.ProviderProfileFingerprint);
    }

    [Fact]
    public async Task Different_deployment_provider_cannot_resume_administrator_bound_legacy_session()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var runtime = new AiAssistantChatRuntimeState(Options.Create(new AiAssistantChatOptions
        {
            Enabled = true,
            Endpoint = "https://provider-b.invalid/hub/session",
            DeviceToken = "synthetic-token-b"
        }));
        var (ticket, conversationId) = await fixture.CreateAsync();
        await using (var db = fixture.Context())
        {
            var conversation = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == conversationId);
            conversation.AiAssistantSessionId = "session-a";
            conversation.ProviderProfileFingerprint = null;
            await db.SaveChangesAsync(timeout.Token);
        }

        await using (var db = fixture.Context())
        {
            var configurationB = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Netclaw:Enabled"] = "true",
                ["Netclaw:Endpoint"] = "https://provider-b.invalid/hub/session",
                ["Netclaw:DeviceToken"] = "synthetic-token-b"
            }).Build();
            var service = new IntegrationProviderSettingsService(
                db,
                configurationB,
                new IntegrationProviderSecretProtector(new EphemeralDataProtectionProvider(NullLoggerFactory.Instance)),
                Options.Create(new AiAssistantChatOptions()),
                new DatabaseOptions { Provider = "PostgreSql" },
                TimeProvider.System,
                NullLogger<IntegrationProviderSettingsService>.Instance);
            var confirmedA = await service.ConfirmNetclawLegacySessionsAsync(new ConfirmNetclawLegacySessionsDto
            {
                HistoricalInstance = "dev",
                HistoricalEndpoint = "http://10.23.45.67/hub/session",
                AllowPrivateHttp = true,
                ExpectedEligibleConversations = 1,
                ConversationIds = [conversationId]
            }, "synthetic-admin", timeout.Token);
            var resolvedB = await service.GetResolvedNetclawSettingsAsync();
            Assert.NotEqual(confirmedA.ProviderProfileFingerprint, resolvedB.ProfileFingerprint);
            Assert.Equal(runtime.Current.ProfileFingerprint, resolvedB.ProfileFingerprint);
            Assert.False(resolvedB.CanAdoptLegacySessions);
        }

        await using var run = await Run.AttachAsync(fixture, ticket, conversationId, runtimeState: runtime, cancellationToken: timeout.Token);
        await run.SendAsync(timeout.Token);

        Assert.False(run.Client.ConnectStarted.Task.IsCompleted);
        Assert.Empty(run.Client.Sent);
        await using var check = fixture.Context();
        var conversationAfter = await check.Set<AiAssistantChatConversation>().AsNoTracking().SingleAsync(x => x.Id == run.Conversation);
        Assert.Equal("session-a", conversationAfter.AiAssistantSessionId);
        Assert.NotEqual(runtime.Current.ProfileFingerprint, conversationAfter.ProviderProfileFingerprint);

        var (freshTicket, freshConversation) = await fixture.CreateAsync();
        var freshRequest = new ChatMessageRequest(freshConversation, Guid.NewGuid(), "Start a fresh conversation with provider B.");
        await using (var db = fixture.Context())
            await fixture.Store(db).AcceptMessageAsync("incidents", freshTicket, freshRequest, "operator", default);
        var freshClient = new ControlledClient("provider-b-fresh-session");
        run.Factory.Next = freshClient;
        await run.Manager.SendAsync(freshConversation, freshRequest.ClientMessageId, freshRequest.Text, default);

        Assert.Null(freshClient.RequestedSessionId);
        Assert.Single(freshClient.Sent);
        await using var freshCheck = fixture.Context();
        var persistedFresh = await freshCheck.Set<AiAssistantChatConversation>().AsNoTracking().SingleAsync(x => x.Id == freshConversation);
        Assert.Equal("provider-b-fresh-session", persistedFresh.AiAssistantSessionId);
        Assert.Equal(runtime.Current.ProfileFingerprint, persistedFresh.ProviderProfileFingerprint);
    }

    [Fact]
    public async Task Administrator_confirmed_legacy_approval_wait_resumes_with_provider_A_without_resending()
    {
        const string endpoint = "https://provider-a.invalid/hub/session";
        var runtime = new AiAssistantChatRuntimeState(Options.Create(new AiAssistantChatOptions
        {
            Enabled = true,
            Endpoint = endpoint,
            DeviceToken = "synthetic-device-token-a"
        }));
        await using var run = await Run.CreateAsync(fixture, runtimeState: runtime);
        await run.SendAsync();
        await run.Client.EmitApprovalAsync("call-one");
        var events = await run.WaitForAsync(items => items.Any(item => item.Type == "approval_request"));
        await using (var stateDb = fixture.Context())
            Assert.Equal(ChatState.AwaitingApproval, await stateDb.Set<AiAssistantChatConversation>().AsNoTracking()
                .Where(item => item.Id == run.Conversation).Select(item => item.State).SingleAsync());

        var savedSession = run.Client.SessionId;
        await using (var db = fixture.Context())
        {
            var conversation = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            conversation.ProviderProfileFingerprint = null;
            await db.SaveChangesAsync();
        }
        var confirmed = await ConfirmLegacySessionAsync(fixture, run.Conversation, endpoint);
        Assert.Equal(runtime.Current.ProfileFingerprint, confirmed.ProviderProfileFingerprint);
        await run.Manager.RetireAsync(run.Conversation, default);
        var resumed = new ControlledClient();
        run.Factory.Next = resumed;

        await using (var db = fixture.Context())
            await fixture.Store(db).AcceptApprovalAsync("incidents", run.Ticket, "call-one", new(run.Conversation, "approve_once"), "approver", default);
        await run.Manager.RespondAsync(run.Conversation, "call-one", "approve_once", default);

        Assert.Equal(savedSession, resumed.RequestedSessionId);
        Assert.Equal((savedSession, "call-one", "approve_once"), Assert.Single(resumed.Responses));
        Assert.Single(run.Client.Sent);
        Assert.Empty(resumed.Sent);
        await using var check = fixture.Context();
        var conversationAfter = await check.Set<AiAssistantChatConversation>().AsNoTracking().SingleAsync(x => x.Id == run.Conversation);
        Assert.Equal(ChatState.Processing, conversationAfter.State);
        Assert.Equal(confirmed.ProviderProfileFingerprint, conversationAfter.ProviderProfileFingerprint);
        Assert.Equal(savedSession, conversationAfter.AiAssistantSessionId);
        Assert.Single(events, item => item.Type == "approval_request");
    }

    [Fact]
    public async Task Active_turn_from_a_different_provider_is_fenced_before_connecting()
    {
        var runtime = new AiAssistantChatRuntimeState(Options.Create(new AiAssistantChatOptions
        {
            Enabled = true,
            Endpoint = "https://chat.invalid/hub/session",
            DeviceToken = "device-token"
        }));
        runtime.Publish(runtime.Current with
        {
            Revision = 2,
            ProfileFingerprint = "provider-new",
            Source = "database",
            SourceKey = "database"
        });
        await using var run = await Run.CreateAsync(fixture, runtimeState: runtime);
        await using (var db = fixture.Context())
        {
            var conversation = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            conversation.AiAssistantSessionId = "old-session";
            conversation.ProviderProfileFingerprint = "provider-old";
            await db.SaveChangesAsync();
        }

        await run.SendAsync();

        Assert.Null(run.Client.RequestedSessionId);
        await using var check = fixture.Context();
        var fenced = await check.Set<AiAssistantChatConversation>().AsNoTracking().SingleAsync(x => x.Id == run.Conversation);
        Assert.Equal(ChatState.DeliveryUnknown, fenced.State);
        Assert.Equal("old-session", fenced.AiAssistantSessionId);
        Assert.Equal("provider-old", fenced.ProviderProfileFingerprint);
    }

    [Fact]
    public async Task Same_provider_token_rotation_reuses_durable_session_and_uses_new_runtime_credential()
    {
        var runtime = new AiAssistantChatRuntimeState(Options.Create(new AiAssistantChatOptions()));
        var initial = new AiAssistantChatRuntimeSnapshot(
            Enabled: true,
            Instance: "dev",
            Endpoint: "https://chat.invalid/hub/session",
            DeviceToken: "old-device-token",
            AllowPrivateHttp: false,
            IdleMinutes: 15,
            ConnectionCapacity: 2,
            TurnInactivityTimeout: TimeSpan.FromMinutes(5),
            ActivityHeartbeatInterval: TimeSpan.FromSeconds(15),
            ProfileFingerprint: "provider-same",
            Revision: 1,
            Source: "database",
            ManagedByDeployment: false,
            SourceKey: "database",
            CanAdoptLegacySessions: false);
        Assert.True(runtime.TryPublish(initial));

        await using var run = await Run.CreateAsync(fixture, runtimeState: runtime);
        await using (var db = fixture.Context())
        {
            var conversation = await db.Set<AiAssistantChatConversation>().SingleAsync(x => x.Id == run.Conversation);
            conversation.AiAssistantSessionId = "same-provider-session";
            conversation.ProviderProfileFingerprint = initial.ProfileFingerprint;
            await db.SaveChangesAsync();
        }

        var rotated = initial with
        {
            Revision = 2,
            DeviceToken = "rotated-device-token"
        };
        Assert.True(await run.Manager.TryReconfigureAsync(rotated, default));

        await run.SendAsync();

        Assert.Equal("same-provider-session", run.Client.RequestedSessionId);
        Assert.Equal("rotated-device-token", Assert.Single(run.Factory.Snapshots).DeviceToken);
        await using var check = fixture.Context();
        var persisted = await check.Set<AiAssistantChatConversation>().AsNoTracking().SingleAsync(x => x.Id == run.Conversation);
        Assert.Equal("same-provider-session", persisted.AiAssistantSessionId);
        Assert.Equal(initial.ProfileFingerprint, persisted.ProviderProfileFingerprint);
    }

    private static async Task<NetclawLegacySessionConfirmationDto> ConfirmLegacySessionAsync(
        ChatPostgresFixture fixture,
        Guid conversationId,
        string historicalEndpoint,
        bool allowPrivateHttp = false,
        CancellationToken cancellationToken = default)
    {
        await using var db = fixture.Context();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var settings = new IntegrationProviderSettingsService(
            db,
            configuration,
            new IntegrationProviderSecretProtector(new EphemeralDataProtectionProvider(NullLoggerFactory.Instance)),
            Options.Create(new AiAssistantChatOptions()),
            new DatabaseOptions { Provider = "PostgreSql" },
            TimeProvider.System,
            NullLogger<IntegrationProviderSettingsService>.Instance);
        return await settings.ConfirmNetclawLegacySessionsAsync(new ConfirmNetclawLegacySessionsDto
        {
            HistoricalInstance = "dev",
            HistoricalEndpoint = historicalEndpoint,
            AllowPrivateHttp = allowPrivateHttp,
            ExpectedEligibleConversations = 1,
            ConversationIds = [conversationId]
        }, "synthetic-admin", cancellationToken);
    }

    private static AiAssistantChatOptions EnabledTestOptions()
        => new()
        {
            Enabled = true,
            Endpoint = "https://chat.invalid/hub/session",
            DeviceToken = "synthetic-chat-device-token"
        };

    private sealed class Run : IAsyncDisposable
    {
        private readonly ChatPostgresFixture fixture;
        private readonly ServiceProvider services;
        private readonly ChatLiveFeed feed;
        private readonly ChannelReader<ChatDelta> reader;
        private readonly TimeProvider? timeProvider;
        public AiAssistantChatSessionManager Manager { get; }
        public ControlledClient Client { get; }
        public ControlledFactory Factory { get; }
        public string Ticket { get; }
        public Guid Conversation { get; }
        public ChatMessageRequest Request { get; }
        public ChatScope Scope { get; }

        private Run(ChatPostgresFixture fixture, ServiceProvider services, ChatLiveFeed feed, AiAssistantChatSessionManager manager, ControlledFactory factory, string ticket, Guid conversation, TimeProvider? timeProvider, ChatScope? scope)
        {
            this.fixture = fixture;
            this.services = services;
            this.feed = feed;
            Manager = manager;
            Factory = factory;
            Client = factory.Next;
            Ticket = ticket;
            Conversation = conversation;
            this.timeProvider = timeProvider;
            Request = new(conversation, Guid.NewGuid(), "Investigate this ticket.");
            Scope = scope ?? ChatScope.Ticket("incidents", ticket);
            reader = feed.Subscribe(conversation);
        }

        public static async Task<Run> CreateAsync(
            ChatPostgresFixture fixture,
            TimeProvider? timeProvider = null,
            IAiAssistantChatRuntimeState? runtimeState = null,
            bool organization = false)
        {
            if (organization)
            {
                await using var db = fixture.Context();
                var created = await fixture.Store(db).CreateOrganizationAsync("org", new(Guid.NewGuid(), "Synthetic child investigation", []), "operator", default);
                return await AttachAsync(fixture, "org", created.ConversationId, timeProvider, runtimeState, scope: ChatScope.Organization("org"));
            }
            var (ticket, conversation) = await fixture.CreateAsync();
            return await AttachAsync(fixture, ticket, conversation, timeProvider, runtimeState);
        }

        public static async Task<Run> AttachAsync(
            ChatPostgresFixture fixture,
            string ticket,
            Guid conversation,
            TimeProvider? timeProvider = null,
            IAiAssistantChatRuntimeState? runtimeState = null,
            CancellationToken cancellationToken = default,
            ChatScope? scope = null)
        {
            var services = new ServiceCollection().AddScoped(_ => fixture.Context())
                .AddSingleton(Substitute.For<IDomainEventPublisher>())
                .AddSingleton(Substitute.For<ICorrelationContext>()).BuildServiceProvider();
            var factory = new ControlledFactory();
            var feed = new ChatLiveFeed();
            var manager = new AiAssistantChatSessionManager(
                services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(EnabledTestOptions()),
                feed,
                NullLogger<AiAssistantChatSessionManager>.Instance,
                factory,
                timeProvider,
                runtimeState);
            await manager.StartAsync(cancellationToken);
            return new(fixture, services, feed, manager, factory, ticket, conversation, timeProvider, scope);
        }

        public async Task SendAsync(CancellationToken cancellationToken = default)
        {
            await using var db = fixture.Context();
            Assert.True(await fixture.Store(db, timeProvider: timeProvider).AcceptMessageAsync(Scope, Request, "operator", cancellationToken));
            await Manager.SendAsync(Conversation, Request.ClientMessageId, Request.Text, cancellationToken);
        }

        public async Task<List<AiAssistantChatEvent>> WaitForAsync(Func<List<AiAssistantChatEvent>, bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (true)
            {
                await using var db = fixture.Context();
                var events = await db.Set<AiAssistantChatEvent>().Where(x => x.ConversationId == Conversation).OrderBy(x => x.Sequence).ToListAsync(timeout.Token);
                if (condition(events)) return events;
                await reader.ReadAsync(timeout.Token);
            }
        }

        public async Task<ChatDelta> WaitForDeltaAsync(string text)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (true)
            {
                var delta = await reader.ReadAsync(timeout.Token);
                if (delta.Text == text) return delta;
            }
        }

        public async ValueTask DisposeAsync()
        {
            feed.Unsubscribe(Conversation, reader);
            await Manager.StopAsync(default);
            Manager.Dispose();
            await services.DisposeAsync();
        }
    }

    private sealed class ControlledFactory : IAiAssistantChatClientFactory, IAiAssistantChatRuntimeClientFactory
    {
        public int Creations { get; private set; }
        public ControlledClient Next { get; set; } = new();
        public List<AiAssistantChatRuntimeSnapshot> Snapshots { get; } = [];
        public IAiAssistantChatClient Create() { Creations++; return Next; }
        public IAiAssistantChatClient Create(AiAssistantChatRuntimeSnapshot snapshot)
        {
            Creations++;
            Snapshots.Add(snapshot);
            return Next;
        }
    }

    private sealed class ControlledClient : IAiAssistantChatClient
    {
        private Func<JsonElement, Task>? output;
        public string SessionId { get; private set; }

        public ControlledClient(string sessionId = "signalr/lifecycle-test") => SessionId = sessionId;

        public string? RequestedSessionId { get; private set; }
        public JsonElement? RecentMessages { get; init; }
        public bool FailSend { get; set; }
        public bool FailResponse { get; set; }
        public string? TextOnResponse { get; set; }
        public bool FailConnect { get; init; }
        public Action? OnConnect { get; init; }
        public TaskCompletionSource? ConnectGate { get; set; }
        public TaskCompletionSource ConnectStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public bool IsConnected => !Disposed;
        public List<string> Sent { get; } = [];
        public List<(string Session, string Call, string Key)> Responses { get; } = [];
        public async Task<SessionEnsureResult> ConnectAsync(string? sessionId, Func<JsonElement, Task> callback, CancellationToken ct)
        {
            output = callback;
            RequestedSessionId = sessionId;
            SessionId = sessionId ?? SessionId;
            ConnectStarted.TrySetResult();
            OnConnect?.Invoke();
            if (ConnectGate is not null) await ConnectGate.Task.WaitAsync(ct);
            if (FailConnect) throw new IOException("PRIVATE_PROVIDER_DETAIL");
            await EmitAsync(new { type = "session_joined", sessionId = SessionId, recentMessages = RecentMessages ?? JsonSerializer.SerializeToElement(Array.Empty<object>()) });
            return new(SessionId, sessionId is null);
        }
        public Task EmitAsync(object value) => output!(JsonSerializer.SerializeToElement(value));
        public Task CompleteAsync(int ordinal, string[]? children, string outcome = "completed", bool quiet = false)
            => EmitAsync(new { type = "turn_completed", sessionId = SessionId, turnNumber = ordinal, turnOutcome = outcome, quietEnd = quiet, openChildRunIds = children });
        public Task EmitApprovalAsync(string callId) => EmitAsync(new { type = "tool_interaction", sessionId = SessionId, callId, toolName = "safe_tool", interactionOptions = new[] { new { key = "approve_once", label = "RAW_UNTRUSTED_LABEL" }, new { key = "deny", label = "Deny" } } });
        public Task SendAsync(string sessionId, string text, CancellationToken ct)
        {
            Sent.Add(text);
            return FailSend ? Task.FromException(new IOException("Acknowledgement lost")) : Task.CompletedTask;
        }
        public async Task RespondAsync(string sessionId, string callId, string key, CancellationToken ct)
        {
            Responses.Add((sessionId, callId, key));
            if (TextOnResponse is not null) await EmitAsync(new { type = "text_delta", sessionId, text = TextOnResponse });
            if (FailResponse) throw new IOException("Decision acknowledgement lost");
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class DeadlineTimeProvider : TimeProvider
    {
        public TaskCompletionSource<(TimerCallback Callback, object? State)> Deadline { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromSeconds(30), dueTime);
            Deadline.TrySetResult((callback, state));
            return Substitute.For<ITimer>();
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan duration) => current += duration;
    }
}
