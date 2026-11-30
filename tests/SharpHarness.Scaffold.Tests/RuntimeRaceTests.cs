// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SharpHarness.Abstractions;
using SharpHarness.Core;
using static SharpHarness.Scaffold.Tests.RuntimeFixture;

namespace SharpHarness.Scaffold.Tests;

public sealed class RuntimeRaceTests
{
    private static CancellationTokenSource Watchdog() => new(TimeSpan.FromSeconds(20));
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TurnCompleted Terminal(ImmutableArray<AgentEventEnvelope> facts) =>
        Assert.Single(facts.Select(f => f.Payload).OfType<TurnCompleted>());

    [Fact]
    public async Task A03_RT011_Sessions_run_independently_without_leaking_history()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        var entered = Signal();
        var stopped = Signal();
        f.Model.Scripts.Enqueue((request, token) => ScriptedModel.WaitForCancellation(request, entered, stopped, token));
        f.Model.Final();
        await using var runtime = f.CreateRuntime();
        await using var first = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        await using var second = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var one = await first.SubmitAsync(Command(first.SessionId, Start() with { Content = [new TextPart("one")] }), watchdog.Token);
        await entered.Task.WaitAsync(watchdog.Token);
        var two = await second.SubmitAsync(Command(second.SessionId, Start() with { Content = [new TextPart("two")] }), watchdog.Token);
        var secondFacts = await UntilTerminal(second, two.TurnId!.Value, watchdog.Token);
        Assert.Equal(TurnStatus.Completed, Terminal(secondFacts).Status);
        var request = Assert.Single(f.Model.Requests.Where(r => r.SessionId == second.SessionId));
        Assert.Equal("two", Assert.IsType<TextPart>(Assert.Single(Assert.Single(request.Messages).Content)).Text);
        Assert.All(secondFacts, e => Assert.Equal(second.SessionId, e.SessionId));
        await first.SubmitAsync(Command(first.SessionId, new InterruptTurn(one.TurnId!.Value)), watchdog.Token);
        await stopped.Task.WaitAsync(watchdog.Token);
        Assert.Equal(TurnStatus.Interrupted, Terminal(await UntilTerminal(first, one.TurnId.Value, watchdog.Token)).Status);
    }

    [Fact]
    public async Task A03_RT007_Steer_applies_only_at_next_immutable_model_checkpoint()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        var entered = Signal();
        var release = Signal();
        f.Model.Scripts.Enqueue((request, token) => First(request, token));
        f.Model.Final();
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        await entered.Task.WaitAsync(watchdog.Token);
        var steer = await session.SubmitAsync(Command(session.SessionId,
            new SteerTurn(receipt.TurnId!.Value, [new TextPart("new constraint")])), watchdog.Token);
        Assert.Equal(ReceiptStatus.Accepted, steer.Status);
        release.TrySetResult();
        Assert.Equal(TurnStatus.Completed, Terminal(await UntilTerminal(session, receipt.TurnId.Value, watchdog.Token)).Status);
        var requests = f.Model.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.DoesNotContain(requests[0].Messages.SelectMany(m => m.Content).OfType<TextPart>(), p => p.Text == "new constraint");
        Assert.Contains(requests[1].Messages.SelectMany(m => m.Content).OfType<TextPart>(), p => p.Text == "new constraint");

        async IAsyncEnumerable<ModelEvent> First(ModelRequest request, [EnumeratorCancellation] CancellationToken token)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            yield return new ModelCompleted(new(new(MessageRole.Assistant, [new ToolCallPart(Call())]),
                ModelFinishReason.ToolCalls, new(request.InputTokens, 1)));
        }
    }

    [Fact]
    public async Task A05_CT007_CT018_CT019_Interrupt_latch_prevents_late_successful_intent_ack_dispatch()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        var entered = Signal();
        var release = Signal();
        f.Model.Calls(Call());
        f.Store.BeforeCommit = async commit =>
        {
            if (commit.Events.Any(e => e.Payload is ToolInvocationPrepared))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(watchdog.Token);
            }
        };
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var start = Command(session.SessionId, Start());
        var receipt = await session.SubmitAsync(start, watchdog.Token);
        await entered.Task.WaitAsync(watchdog.Token);
        try
        {
            var interrupt = session.SubmitAsync(Command(session.SessionId, new InterruptTurn(receipt.TurnId!.Value)), watchdog.Token);
            // The Actor processes a later known duplicate while the store is held.
            // FIFO mailbox ordering makes this an acknowledgement-independent barrier.
            Assert.Equal(receipt, await session.SubmitAsync(start, watchdog.Token));
            Assert.False(interrupt.IsCompleted);
            Assert.Empty(f.Tool.Executions);
            release.TrySetResult();
            Assert.Equal(ReceiptStatus.Accepted, (await interrupt).Status);
            var facts = await UntilTerminal(session, receipt.TurnId.Value, watchdog.Token);
            Assert.Equal(TurnStatus.Interrupted, Terminal(facts).Status);
            Assert.Single(facts.Select(e => e.Payload).OfType<ToolInvocationPrepared>());
            var result = Assert.Single(facts.Select(e => e.Payload).OfType<ToolCompleted>()).Result;
            Assert.Equal(ToolStatus.Cancelled, result.Status);
            Assert.Equal(SideEffectState.None, result.SideEffectState);
            Assert.Empty(f.Tool.Executions);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task A05_CT014_Unknown_start_receipt_reconciles_same_id_without_restarting_turn()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Store.AfterCommit = (commit, result) => commit.Events.Any(e => e.Payload is TurnStarted)
            ? new(commit.SessionId, commit.CommitId, CommitStatus.Unknown, null, null,
                new(ErrorCode.StorageUncertain, RecoveryGuidance.RequiresReconciliation)) : result;
        f.Store.OverrideResolve = (id, commitId) => new(id, commitId, CommitStatus.Unknown, null, null,
            new(ErrorCode.StorageUncertain, RecoveryGuidance.RequiresReconciliation));
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var command = Command(session.SessionId, Start());
        var uncertain = await Assert.ThrowsAsync<AgentRuntimeException>(() => session.SubmitAsync(command, watchdog.Token));
        Assert.Equal(ErrorCode.StorageUncertain, uncertain.Error.Code);
        var conflict = await Assert.ThrowsAsync<AgentRuntimeException>(() =>
            session.SubmitAsync(command with { Payload = Start(models: 2) }, watchdog.Token));
        Assert.Equal(ErrorCode.DuplicateCommandConflict, conflict.Error.Code);
        f.Store.OverrideResolve = null;
        var recovered = await session.SubmitAsync(command, watchdog.Token);
        Assert.Equal(ReceiptStatus.Accepted, recovered.Status);
        var facts = await UntilTerminal(session, recovered.TurnId!.Value, watchdog.Token);
        Assert.Equal(TurnStatus.Failed, Terminal(facts).Status);
        Assert.Single(facts.Select(e => e.Payload).OfType<TurnStarted>());
        Assert.Empty(f.Model.Requests);
        Assert.Empty(f.Tool.Executions);
        Assert.Equal(recovered, await session.SubmitAsync(command, watchdog.Token));
    }

    [Fact]
    public async Task A05_CT014_Definite_noncommit_can_re_evaluate_same_id_after_reconciliation()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        var fail = 1;
        f.Store.RefuseCommit = commit =>
            commit.Events.Any(e => e.Payload is TurnStarted) && Interlocked.Exchange(ref fail, 0) == 1
                ? new(commit.SessionId, commit.CommitId, CommitStatus.NotCommitted, null, null,
                    new(ErrorCode.StorageNotCommitted, RecoveryGuidance.RequiresReconciliation)) : null;
        f.Model.Final();
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var command = Command(session.SessionId, Start());
        var error = await Assert.ThrowsAsync<AgentRuntimeException>(() => session.SubmitAsync(command, watchdog.Token));
        Assert.Equal(ErrorCode.StorageNotCommitted, error.Error.Code);
        var receipt = await session.SubmitAsync(command, watchdog.Token);
        var facts = await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token);
        Assert.Equal(TurnStatus.Completed, Terminal(facts).Status);
        Assert.Single(facts.Select(e => e.Payload).OfType<TurnStarted>());
        Assert.Single(f.Model.Requests);
    }

    [Fact]
    public async Task A05_RT049_CT009_Retained_intent_without_terminal_is_unknown_and_not_dispatched()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        SessionRead? retained = null;
        f.Model.Calls(Call());
        f.Model.Final();
        f.Store.BeforeCommit = async commit =>
        {
            if (commit.Events.Any(e => e.Payload is ToolCompleted))
                retained = await f.Store.ReadAsync(commit.SessionId, watchdog.Token);
        };
        var id = Guid.NewGuid();
        Guid turnId;
        await using (var runtime = f.CreateRuntime())
        {
            await using var session = await runtime.CreateSessionAsync(id, watchdog.Token);
            var receipt = await session.SubmitAsync(Command(id, Start()), watchdog.Token);
            turnId = receipt.TurnId!.Value;
            await UntilTerminal(session, turnId, watchdog.Token);
        }
        Assert.NotNull(retained);
        var invocation = Assert.Single(retained.Journal.Select(e => e.Payload).OfType<ToolInvocationPrepared>()).Invocation;
        // Separate retained-image fixture after the original controlled test
        // runtime stopped. This is not a process-crash/durability claim.
        var next = new RuntimeFixture();
        next.Store.Seed(retained);
        await using var recoveredRuntime = next.CreateRuntime();
        await using var reopened = await recoveredRuntime.OpenSessionAsync(id, watchdog.Token);
        var facts = await UntilTerminal(reopened, turnId, watchdog.Token);
        var result = Assert.Single(facts.Select(e => e.Payload).OfType<ToolCompleted>()).Result;
        Assert.Equal(invocation.InvocationId, result.InvocationId);
        Assert.Equal(ToolStatus.Unknown, result.Status);
        Assert.Equal(SideEffectState.Unknown, result.SideEffectState);
        Assert.Empty(next.Tool.Executions);
        Assert.Empty(next.Model.Requests);
    }

    [Fact]
    public async Task A06_RT010_Injected_monotonic_deadline_terminates_waiting_model()
    {
        using var watchdog = Watchdog();
        var clock = new ManualClock();
        var f = new RuntimeFixture { Clock = clock };
        var entered = Signal();
        var stopped = Signal();
        f.Model.Scripts.Enqueue((request, token) => ScriptedModel.WaitForCancellation(request, entered, stopped, token));
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var start = Start();
        var receipt = await session.SubmitAsync(Command(session.SessionId, start with
        {
            Budget = start.Budget with { MaxElapsed = TimeSpan.FromSeconds(2) }
        }), watchdog.Token);
        await entered.Task.WaitAsync(watchdog.Token);
        await clock.WaitForTimerAsync(TimeSpan.FromSeconds(2), watchdog.Token);
        clock.Advance(TimeSpan.FromSeconds(3));
        await stopped.Task.WaitAsync(watchdog.Token);
        var terminal = Terminal(await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token));
        Assert.Equal(TurnStatus.Failed, terminal.Status);
        Assert.Equal(CompletionReason.TimeLimit, terminal.Reason);
        Assert.Equal(ErrorCode.BudgetExceeded, terminal.Error!.Code);
    }

    [Fact]
    public async Task A02_CT022_Approval_expiry_uses_injected_clock_and_fails_closed()
    {
        using var watchdog = Watchdog();
        var clock = new ManualClock();
        var f = new RuntimeFixture { Clock = clock };
        f.Options = f.Options with { ApprovalTimeout = TimeSpan.FromSeconds(3) };
        f.Policy.Verdict = PolicyVerdict.Ask;
        f.Model.Calls(Call());
        f.Model.Final();
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        var approval = await UntilApproval(session, watchdog.Token);
        await clock.WaitForTimerAsync(TimeSpan.FromSeconds(3), watchdog.Token);
        clock.Advance(TimeSpan.FromSeconds(4));
        var late = await session.SubmitAsync(Command(session.SessionId,
            new ResolveApproval(approval, ApprovalDecision.Allow)), watchdog.Token);
        Assert.Equal(ReceiptStatus.Rejected, late.Status);
        var facts = await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token);
        Assert.Single(facts.Select(e => e.Payload).OfType<ApprovalInvalidated>());
        Assert.Equal(ToolStatus.Rejected, Assert.Single(facts.Select(e => e.Payload).OfType<ToolCompleted>()).Result.Status);
        Assert.Empty(f.Tool.Executions);
    }

    [Fact]
    public async Task A02_RT009_Output_truncation_preserves_valid_Unicode_and_byte_bound()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Options = f.Options with { MaxToolOutputBytes = 120 };
        f.Model.Calls(Call());
        f.Model.Final();
        f.Tool.Execute = (_, _) => ValueTask.FromResult(new ToolExecutionResult(ToolStatus.Succeeded,
            [new TextPart(string.Concat(Enumerable.Repeat("中😀", 100))), new ImagePart("image/png", new byte[1000].ToImmutableArray())],
            "large display", null, false, SideEffectState.None));
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        var facts = await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token);
        var result = Assert.Single(facts.Select(e => e.Payload).OfType<ToolCompleted>()).Result;
        Assert.True(result.Truncated);
        Assert.Equal(ToolStatus.Succeeded, result.Status);
        Assert.NotEmpty(Assert.IsType<TextPart>(Assert.Single(result.Content)).Text);
        Assert.True(WireCodec.Encode(new { result.Content, result.DisplayText }).Length <= f.Options.MaxToolOutputBytes);
    }

    [Fact]
    public async Task A06_RT008_Missing_usage_and_structured_rate_limit_fail_without_retry()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Model.Scripts.Enqueue((_, _) => ScriptedModel.Events(new ModelCompleted(
            new(new(MessageRole.Assistant, [new TextPart("no usage")]), ModelFinishReason.Stop, null))));
        f.Model.Scripts.Enqueue((_, _) => ScriptedModel.Events(new ModelFailed(new(ErrorCode.RateLimit, RecoveryGuidance.None))));
        await using var runtime = f.CreateRuntime();
        await using var first = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await first.SubmitAsync(Command(first.SessionId, Start()), watchdog.Token);
        var missing = Terminal(await UntilTerminal(first, receipt.TurnId!.Value, watchdog.Token));
        Assert.Equal(ErrorCode.UsageUnavailable, missing.Error!.Code);
        Assert.Null(missing.TotalTokens);
        await using var second = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var next = await second.SubmitAsync(Command(second.SessionId, Start()), watchdog.Token);
        Assert.Equal(ErrorCode.RateLimit, Terminal(await UntilTerminal(second, next.TurnId!.Value, watchdog.Token)).Error!.Code);
        Assert.Equal(2, f.Model.Requests.Count);
    }

    [Fact]
    public async Task A04_CT016_A08_CT029_Unsupported_schema_or_missing_history_is_not_silently_replayed()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        var badSchema = Guid.NewGuid();
        f.Store.Seed(new(badSchema, 0, 1,
            [new(new(2, 0), badSchema, null, 1, Guid.NewGuid(), null, DateTimeOffset.UtcNow, new SessionCreated())], []));
        var gap = Guid.NewGuid();
        f.Store.Seed(new(gap, 1, 2,
            [new(new(1, 0), gap, null, 1, Guid.NewGuid(), null, DateTimeOffset.UtcNow, new SessionCreated())], []));
        await using var runtime = f.CreateRuntime();
        var schema = await Assert.ThrowsAsync<AgentRuntimeException>(() => runtime.OpenSessionAsync(badSchema, watchdog.Token));
        Assert.Equal(ErrorCode.IncompatibleSchema, schema.Error.Code);
        await using var stream = runtime.SubscribeAsync(gap, new(CursorKind.FromBeginning, null, 64), watchdog.Token).GetAsyncEnumerator();
        var history = await Assert.ThrowsAsync<AgentRuntimeException>(async () => { await stream.MoveNextAsync(); });
        Assert.Equal(ErrorCode.HistoryUnavailable, history.Error.Code);
        Assert.Empty(f.Model.Requests);
    }
}
