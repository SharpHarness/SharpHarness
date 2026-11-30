// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using SharpHarness.Abstractions;
using static SharpHarness.Scaffold.Tests.RuntimeFixture;

namespace SharpHarness.Scaffold.Tests;

public sealed class RuntimeReviewTests
{
    private static CancellationTokenSource Watchdog() => new(TimeSpan.FromSeconds(20));
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Start both live subscriptions while the model is held. Releasing or
    // cancelling one enumerator must not cancel the model or its peer.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disposing_or_cancelling_one_subscriber_leaves_turn_and_peer_active(bool cancel)
    {
        using var watchdog = Watchdog();
        using var observerCancellation = CancellationTokenSource.CreateLinkedTokenSource(watchdog.Token);
        var f = new RuntimeFixture();
        var entered = Signal();
        var release = Signal();
        var modelCancelled = Signal();
        f.Model.Scripts.Enqueue((request, token) => Hold(request, token));
        f.Model.Final("next turn");
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        await entered.Task.WaitAsync(watchdog.Token);
        try
        {
            await using var peer = runtime.SubscribeAsync(session.SessionId,
                new(CursorKind.LiveOnly, null, 64), watchdog.Token).GetAsyncEnumerator();
            var peerFirst = peer.MoveNextAsync().AsTask();
            await using (var departing = session.SubscribeAsync(new(CursorKind.FromBeginning, null, 64),
                observerCancellation.Token).GetAsyncEnumerator())
            {
                Assert.True(await departing.MoveNextAsync());
                Assert.IsType<SessionCreated>(Assert.IsType<CommittedFact>(departing.Current.Payload).Event.Payload);
                if (cancel)
                {
                    observerCancellation.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await departing.MoveNextAsync(); });
                }
            }

            Assert.False(modelCancelled.Task.IsCompleted);
            var steer = await session.SubmitAsync(Command(session.SessionId,
                new SteerTurn(receipt.TurnId!.Value, [new TextPart("still active")])), watchdog.Token);
            Assert.Equal(ReceiptStatus.Accepted, steer.Status);
            Assert.True(await peerFirst);
            Assert.IsType<TurnSteered>(Assert.IsType<CommittedFact>(peer.Current.Payload).Event.Payload);
            release.TrySetResult();
            var terminal = await ReadTerminal(peer, receipt.TurnId.Value);
            Assert.Equal(TurnStatus.Completed, terminal.Status);
            Assert.False(modelCancelled.Task.IsCompleted);
            var next = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
            Assert.Equal(ReceiptStatus.Accepted, next.Status);
            Assert.Equal(TurnStatus.Completed, (await ReadTerminal(peer, next.TurnId!.Value)).Status);
            Assert.Equal(2, f.Model.Requests.Count);
        }
        finally { release.TrySetResult(); }

        async IAsyncEnumerable<ModelEvent> Hold(ModelRequest request, [EnumeratorCancellation] CancellationToken token)
        {
            using var registration = token.Register(() => modelCancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            yield return new ModelCompleted(new(new(MessageRole.Assistant, [new TextPart("done")]),
                ModelFinishReason.Stop, new(request.InputTokens, 1)));
        }
    }

    [Theory]
    [InlineData(CursorKind.FromBeginning, 0)]
    [InlineData(CursorKind.AfterSequence, 1)]
    public async Task One_subscription_replays_then_receives_live_commits_without_gaps_or_reordering(
        CursorKind cursor, int after)
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        var entered = Signal();
        var release = Signal();
        f.Model.Scripts.Enqueue((request, token) => Hold(request, token));
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        await entered.Task.WaitAsync(watchdog.Token);
        var snapshot = await f.Store.ReadAsync(session.SessionId, watchdog.Token);
        Assert.NotNull(snapshot);
        var highWater = snapshot.LastSequence;
        Assert.True(highWater - after >= 2);
        try
        {
            await using var observer = session.SubscribeAsync(
                new(cursor, cursor == CursorKind.FromBeginning ? null : (long?)after, 64), watchdog.Token).GetAsyncEnumerator();
            var seen = new List<AgentEventEnvelope>();
            Assert.True(await observer.MoveNextAsync());
            seen.Add(Assert.IsType<CommittedFact>(observer.Current.Payload).Event);
            // While the same enumerator is suspended INSIDE historical replay,
            // commit an event strictly beyond its captured high-water.
            var firstSteer = await session.SubmitAsync(Command(session.SessionId,
                new SteerTurn(receipt.TurnId!.Value, [new TextPart("during replay")])), watchdog.Token);
            Assert.Equal(ReceiptStatus.Accepted, firstSteer.Status);
            while (seen.Last().Sequence <= highWater)
            {
                Assert.True(await observer.MoveNextAsync());
                seen.Add(Assert.IsType<CommittedFact>(observer.Current.Payload).Event);
            }
            Assert.Equal(highWater + 1, seen.Last().Sequence);
            Assert.IsType<TurnSteered>(seen.Last().Payload);
            // Now the very same enumerator is in live delivery. Commit again
            // while MoveNextAsync is outstanding, not via a reconnect.
            var nextLive = observer.MoveNextAsync().AsTask();
            var secondSteer = await session.SubmitAsync(Command(session.SessionId,
                new SteerTurn(receipt.TurnId.Value, [new TextPart("during live")])), watchdog.Token);
            Assert.Equal(ReceiptStatus.Accepted, secondSteer.Status);
            Assert.True(await nextLive);
            seen.Add(Assert.IsType<CommittedFact>(observer.Current.Payload).Event);
            Assert.IsType<TurnSteered>(seen.Last().Payload);
            Assert.Equal(highWater + 2, seen.Last().Sequence);
            release.TrySetResult();
            while (seen.Last().Payload is not TurnCompleted)
            {
                Assert.True(await observer.MoveNextAsync());
                if (observer.Current.Payload is CommittedFact fact)
                    seen.Add(fact.Event);
            }
            Assert.Equal(TurnStatus.Completed, Assert.IsType<TurnCompleted>(seen.Last().Payload).Status);
            var retained = await f.Store.ReadAsync(session.SessionId, watchdog.Token);
            Assert.NotNull(retained);
            Assert.Equal(Enumerable.Range(after + 1, seen.Count).Select(i => (long)i), seen.Select(e => e.Sequence));
            Assert.Equal(retained.Journal.Skip(after).Select(e => e.EventId), seen.Select(e => e.EventId));
            Assert.Equal(seen.Count, seen.Select(e => e.EventId).Distinct().Count());
            Assert.Equal(retained.LastSequence, seen.Last().Sequence);
        }
        finally { release.TrySetResult(); }

        async IAsyncEnumerable<ModelEvent> Hold(ModelRequest request, [EnumeratorCancellation] CancellationToken token)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            yield return new ModelCompleted(new(new(MessageRole.Assistant, [new TextPart("done")]),
                ModelFinishReason.Stop, new(request.InputTokens, 1)));
        }
    }

    [Fact]
    public async Task Throwing_observer_is_isolated_but_journal_failure_reaches_live_peer_and_session()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        var entered = Signal();
        var release = Signal();
        f.Model.Scripts.Enqueue((request, token) => Hold(request, token));
        var runtime = f.CreateRuntime();
        var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        try
        {
            var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
            await entered.Task.WaitAsync(watchdog.Token);
            await using var peer = session.SubscribeAsync(new(CursorKind.LiveOnly, null, 64),
                watchdog.Token).GetAsyncEnumerator();
            var next = peer.MoveNextAsync().AsTask();
            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in session.SubscribeAsync(new(CursorKind.FromBeginning, null, 64), watchdog.Token))
                    throw new InvalidOperationException("synthetic observer processing failure");
            });
            Assert.Equal("synthetic observer processing failure", thrown.Message);

            // A separate observer exception must not stop the Actor or suppress
            // ordinary journal commits to another live subscriber.
            var steer = await session.SubmitAsync(Command(session.SessionId,
                new SteerTurn(receipt.TurnId!.Value, [new TextPart("after observer failure")])), watchdog.Token);
            Assert.Equal(ReceiptStatus.Accepted, steer.Status);
            Assert.True(await next);
            Assert.IsType<TurnSteered>(Assert.IsType<CommittedFact>(peer.Current.Payload).Event.Payload);
            f.Store.RefuseCommit = c => c.Events.Any(e => e.Payload is ToolInvocationPrepared)
                ? new(c.SessionId, c.CommitId, CommitStatus.NotCommitted, null, null,
                    new(ErrorCode.StorageNotCommitted, RecoveryGuidance.RequiresReconciliation)) : null;
            release.TrySetResult();
            var observed = new List<AgentEventEnvelope>();
            var fault = await Assert.ThrowsAsync<AgentRuntimeException>(async () =>
            {
                while (await peer.MoveNextAsync())
                    if (peer.Current.Payload is CommittedFact fact)
                        observed.Add(fact.Event);
            });
            Assert.Equal(ErrorCode.StorageNotCommitted, fault.Error.Code);
            Assert.DoesNotContain(observed, e => e.Payload is ToolInvocationPrepared or TurnCompleted);
            Assert.Contains(observed, e => e.Payload is ToolPolicyEvaluated);
            Assert.Empty(f.Tool.Executions);
            Assert.Single(f.Model.Requests);
            var retained = await f.Store.ReadAsync(session.SessionId, watchdog.Token);
            Assert.NotNull(retained);
            Assert.DoesNotContain(retained.Journal, e => e.Payload is ToolInvocationPrepared or TurnCompleted);
            var replayFault = await Assert.ThrowsAsync<AgentRuntimeException>(async () =>
            {
                await foreach (var _ in session.SubscribeAsync(new(CursorKind.FromBeginning, null, 64), watchdog.Token))
                {
                    // Retained acknowledged facts are replayable, followed by the storage error.
                }
            });
            Assert.Equal(ErrorCode.StorageNotCommitted, replayFault.Error.Code);
            Assert.Equal(ShutdownStatus.ShutdownIncomplete, (await session.CloseAsync()).Status);
            await Assert.ThrowsAsync<AgentRuntimeException>(() => runtime.DisposeAsync().AsTask());
        }
        finally { release.TrySetResult(); }

        async IAsyncEnumerable<ModelEvent> Hold(ModelRequest request, [EnumeratorCancellation] CancellationToken token)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            yield return new ModelCompleted(new(new(MessageRole.Assistant, [new ToolCallPart(Call())]),
                ModelFinishReason.ToolCalls, new(request.InputTokens, 1)));
        }
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("version")]
    [InlineData("declared-capabilities")]
    public async Task Tool_definition_changed_after_accepted_approval_and_pending_intent_cannot_dispatch(string changed)
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Policy.Verdict = PolicyVerdict.Ask;
        f.Model.Calls(Call());
        f.Model.Final();
        var intentEntered = Signal();
        var releaseIntent = Signal();
        f.Store.BeforeCommit = async commit =>
        {
            if (commit.Events.Any(e => e.Payload is ToolInvocationPrepared))
            {
                intentEntered.TrySetResult();
                await releaseIntent.Task.WaitAsync(watchdog.Token);
            }
        };
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        var approval = await UntilApproval(session, watchdog.Token);
        try
        {
            var accepted = await session.SubmitAsync(Command(session.SessionId,
                new ResolveApproval(approval, ApprovalDecision.Allow)), watchdog.Token);
            Assert.Equal(ReceiptStatus.Accepted, accepted.Status);
            await intentEntered.Task.WaitAsync(watchdog.Token);
            Assert.Empty(f.Tool.Executions);
            f.Tool.Definition = changed switch
            {
                "identity" => f.Tool.Definition with { ToolId = "test.changed" },
                "version" => f.Tool.Definition with { Version = "2" },
                _ => f.Tool.Definition with { DeclaredCapabilities = ["changed"] }
            };
            releaseIntent.TrySetResult();
            var facts = await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token);
            var resolved = Assert.Single(facts.Select(e => e.Payload).OfType<ApprovalResolved>());
            var prepared = Assert.Single(facts.Select(e => e.Payload).OfType<ToolInvocationPrepared>());
            var invalidated = Assert.Single(facts.Select(e => e.Payload).OfType<ApprovalInvalidated>());
            var result = Assert.Single(facts.Select(e => e.Payload).OfType<ToolCompleted>()).Result;
            Assert.Equal(approval.ApprovalId, resolved.ApprovalId);
            Assert.Equal(approval.ApprovalId, prepared.ApprovalId);
            Assert.Equal(approval.ApprovalId, invalidated.ApprovalId);
            Assert.Equal(approval.InvocationId, prepared.Invocation.InvocationId);
            Assert.Equal(approval.InvocationId, invalidated.InvocationId);
            Assert.Equal(approval.InvocationId, result.InvocationId);
            Assert.Equal(approval.ToolId, prepared.Invocation.ToolId);
            Assert.Equal(approval.ToolVersion, prepared.Invocation.ToolVersion);
            Assert.Equal(ErrorCode.ApprovalMismatch, invalidated.Error.Code);
            Assert.Equal(ErrorCode.ApprovalMismatch, result.Error!.Code);
            Assert.Equal(ToolStatus.Rejected, result.Status);
            Assert.Equal(SideEffectState.None, result.SideEffectState);
            Assert.Empty(f.Tool.Executions);
            Assert.Single(f.Policy.Evaluations);
            Assert.Equal(2, f.Model.Requests.Count);
            Assert.Equal(TurnStatus.Completed, Assert.Single(facts.Select(e => e.Payload).OfType<TurnCompleted>()).Status);
        }
        finally { releaseIntent.TrySetResult(); }
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("version")]
    [InlineData("scope")]
    [InlineData("capabilities")]
    public async Task Altered_approval_binding_is_rejected_and_cannot_authorize_dispatch(string field)
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Policy.Verdict = PolicyVerdict.Ask;
        f.Model.Calls(Call());
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        var approval = await UntilApproval(session, watchdog.Token);
        var changed = field switch
        {
            "identity" => approval with { ToolId = "test.changed" },
            "version" => approval with { ToolVersion = "2" },
            "scope" => approval with { Scope = [new("synthetic", "different")] },
            _ => approval with { Capabilities = ["changed"] }
        };
        var refused = await session.SubmitAsync(Command(session.SessionId,
            new ResolveApproval(changed, ApprovalDecision.Allow)), watchdog.Token);
        Assert.Equal(ReceiptStatus.Rejected, refused.Status);
        Assert.Equal(ErrorCode.ApprovalMismatch, refused.Error!.Code);
        Assert.Empty(f.Tool.Executions);
        await session.SubmitAsync(Command(session.SessionId, new InterruptTurn(receipt.TurnId!.Value)), watchdog.Token);
        var facts = await UntilTerminal(session, receipt.TurnId.Value, watchdog.Token);
        Assert.DoesNotContain(facts, e => e.Payload is ApprovalResolved or ToolInvocationPrepared);
        Assert.Single(facts.Select(e => e.Payload).OfType<ApprovalInvalidated>());
        Assert.Empty(f.Tool.Executions);
        Assert.Equal(TurnStatus.Interrupted, Assert.Single(facts.Select(e => e.Payload).OfType<TurnCompleted>()).Status);
    }

    [Fact]
    public async Task Policy_controls_managed_invocations_not_arbitrary_same_process_code()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Policy.Verdict = PolicyVerdict.Deny;
        f.Model.Calls(Call());
        f.Model.Final();
        var memoryMarker = 0;
        f.Tool.Execute = (_, _) =>
        {
            Interlocked.Increment(ref memoryMarker);
            return ValueTask.FromResult(new ToolExecutionResult(ToolStatus.Succeeded,
                [new TextPart("synthetic only")], null, null, false, SideEffectState.None));
        };
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        var facts = await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token);
        Assert.Equal(ErrorCode.PolicyDenied, Assert.Single(facts.Select(e => e.Payload).OfType<ToolCompleted>()).Result.Error!.Code);
        Assert.Empty(f.Tool.Executions);
        Assert.Equal(0, Volatile.Read(ref memoryMarker));
        Assert.DoesNotContain(facts, e => e.Payload is ToolInvocationPrepared);

        // A trusted host already holding a same-process IAgentTool reference
        // can call its own synthetic memory-only code directly. This is NOT
        // a Runtime dispatch or a supported authorization bypass API. No
        // filesystem, process, network, or actual OS side effect is exercised.
        var invocation = Assert.Single(f.Policy.Evaluations);
        IAgentTool sameProcessTool = f.Tool;
        var direct = await sameProcessTool.ExecuteAsync(new(invocation, TimeSpan.FromSeconds(1), 64), watchdog.Token);
        Assert.Equal(ToolStatus.Succeeded, direct.Status);
        Assert.Equal(1, Volatile.Read(ref memoryMarker));
        Assert.Single(f.Tool.Executions);
        Assert.Single(f.Policy.Evaluations);
        var retained = await f.Store.ReadAsync(session.SessionId, watchdog.Token);
        Assert.NotNull(retained);
        Assert.Equal(facts.Select(e => e.EventId), retained.Journal.Select(e => e.EventId));
        Assert.DoesNotContain(retained.Journal, e => e.Payload is ToolInvocationPrepared);
    }

    private static async Task<TurnCompleted> ReadTerminal(IAsyncEnumerator<AgentNotification> observer, Guid turnId)
    {
        while (await observer.MoveNextAsync())
            if (observer.Current.Payload is CommittedFact { Event.Payload: TurnCompleted terminal } && terminal.TurnId == turnId)
                return terminal;
        throw new InvalidOperationException("Expected terminal fact.");
    }
}
