// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using SharpHarness.Abstractions;
using SharpHarness.Core;
using static SharpHarness.Scaffold.Tests.RuntimeFixture;

namespace SharpHarness.Scaffold.Tests;

public sealed class RuntimeTests
{
    private static CancellationTokenSource Watchdog() => new(TimeSpan.FromSeconds(20));
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TurnCompleted Terminal(ImmutableArray<AgentEventEnvelope> events) =>
        Assert.Single(events.Select(e => e.Payload).OfType<TurnCompleted>());
    private static ToolResult[] Results(ImmutableArray<AgentEventEnvelope> events) =>
        events.Select(e => e.Payload).OfType<ToolCompleted>().Select(c => c.Result).ToArray();

    [Fact]
    public async Task A01_RT001_Final_turn_commits_one_terminal_and_immutable_history()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Model.Final();
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        Assert.Equal(ReceiptStatus.Accepted, receipt.Status);
        var facts = await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token);
        var terminal = Terminal(facts);
        Assert.Equal(TurnStatus.Completed, terminal.Status);
        Assert.Equal(CompletionReason.NaturalStop, terminal.Reason);
        Assert.Equal(1, terminal.ModelCalls);
        Assert.Equal(2L, terminal.TotalTokens);
        Assert.Equal(Enumerable.Range(1, facts.Length).Select(i => (long)i), facts.Select(e => e.Sequence));
        Assert.Single(facts.Select(e => e.Payload).OfType<ModelRequestPrepared>());
        Assert.Single(facts.Select(e => e.Payload).OfType<ModelResponseRecorded>());
        Assert.Empty(f.Tool.Executions);
    }

    [Fact]
    public async Task A01_RT002_RT003_Multi_tool_loop_dispatches_serially_in_call_index_order()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Model.Calls(Call(1, json: """{"value":"second"}"""), Call(0, json: """{"value":"first"}"""));
        f.Model.Final();
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        var facts = await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token);
        Assert.Equal(TurnStatus.Completed, Terminal(facts).Status);
        Assert.Equal(new[] { 0, 1 }, f.Tool.Executions.Select(e => e.Invocation.CallIndex));
        Assert.Equal(new[] { 0, 1 }, Results(facts).Select(e => e.CallIndex));
        Assert.Equal(2, f.Model.Requests.Count);
        var feedback = f.Model.Requests.Last().Messages.SelectMany(m => m.Content)
            .OfType<ToolResultPart>().Select(p => p.Result).ToArray();
        Assert.Equal(Results(facts).Select(r => r.InvocationId), feedback.Select(r => r.InvocationId));
        Assert.Equal(2, feedback.Select(r => r.InvocationId).Distinct().Count());
        foreach (var result in feedback)
        {
            var prepared = Assert.Single(facts.Where(e => e.Payload is ToolInvocationPrepared p &&
                p.Invocation.InvocationId == result.InvocationId));
            var completed = Assert.Single(facts.Where(e => e.Payload is ToolCompleted c &&
                c.Result.InvocationId == result.InvocationId));
            Assert.True(prepared.Sequence < completed.Sequence);
        }
        // Independent normalization fixture: reverse completion order, restore CallIndex order.
        Assert.Equal(new[] { 0, 1 }, HistoryAssembly.NormalizeResults(feedback.Reverse()).Select(r => r.CallIndex));
    }

    [Theory]
    [InlineData("deny", ErrorCode.PolicyDenied)]
    [InlineData("policy-failure", ErrorCode.PolicyFailure)]
    [InlineData("invalid-arguments", ErrorCode.InvalidToolArguments)]
    [InlineData("unknown-tool", ErrorCode.UnknownTool)]
    [InlineData("external", ErrorCode.ExternalExecutionNotSupported)]
    [InlineData("unknown-class", ErrorCode.ExternalExecutionNotSupported)]
    [InlineData("scope", ErrorCode.ScopeUnresolved)]
    public async Task A02_RT004_RT005_RT032_CT012_Forbidden_invocations_never_dispatch(string mode, ErrorCode code)
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        switch (mode)
        {
            case "deny": f.Policy.Verdict = PolicyVerdict.Deny; break;
            case "policy-failure": f.Policy.Throw = true; break;
            case "external": f.ExecutionClass = ToolExecutionClass.External; break;
            case "unknown-class": f.ExecutionClass = ToolExecutionClass.Unknown; break;
            case "scope": f.Validator.Override = c => new(new(c.Arguments, [new("filesystem", "root")], ["synthetic"]), null); break;
        }
        f.Model.Calls(mode == "invalid-arguments" ? Call(json: """{"value":1}""") :
            mode == "unknown-tool" ? Call(name: "missing") : Call());
        f.Model.Final();
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        var facts = await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token);
        var result = Assert.Single(Results(facts));
        Assert.Equal(ToolStatus.Rejected, result.Status);
        Assert.Equal(code, result.Error!.Code);
        Assert.Empty(f.Tool.Executions);
        Assert.DoesNotContain(facts, e => e.Payload is ToolInvocationPrepared);
    }

    [Theory]
    [InlineData(ApprovalDecision.Allow, ToolStatus.Succeeded)]
    [InlineData(ApprovalDecision.Deny, ToolStatus.Rejected)]
    public async Task A02_RT033_CT008_Approval_binds_exact_invocation_and_deduplicates_resolution(
        ApprovalDecision decision, ToolStatus expected)
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Policy.Verdict = PolicyVerdict.Ask;
        f.Model.Calls(Call());
        f.Model.Final();
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var start = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        var binding = await UntilApproval(session, watchdog.Token);
        Assert.Equal(start.TurnId, binding.TurnId);
        Assert.Empty(f.Tool.Executions);
        var invalid = await session.SubmitAsync(Command(session.SessionId,
            new ResolveApproval(binding with { ArgumentFingerprint = "different" }, ApprovalDecision.Allow)), watchdog.Token);
        Assert.Equal(ReceiptStatus.Rejected, invalid.Status);
        Assert.Equal(ErrorCode.ApprovalMismatch, invalid.Error!.Code);
        var resolution = Command(session.SessionId, new ResolveApproval(binding, decision));
        var accepted = await session.SubmitAsync(resolution, watchdog.Token);
        Assert.Equal(ReceiptStatus.Accepted, accepted.Status);
        var facts = await UntilTerminal(session, start.TurnId!.Value, watchdog.Token);
        Assert.Equal(expected, Assert.Single(Results(facts)).Status);
        Assert.Equal(accepted, await session.SubmitAsync(resolution, watchdog.Token));
        Assert.Single(facts.Select(e => e.Payload).OfType<ApprovalResolved>());
        if (decision == ApprovalDecision.Allow)
            Assert.Single(f.Tool.Executions);
        else
            Assert.Empty(f.Tool.Executions);
    }

    [Fact]
    public async Task A02_RT020_Incomplete_stream_never_dispatches()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Model.Scripts.Enqueue((_, _) => ScriptedModel.Events(
            new ModelToolCallDelta(0, "id", "echo", "{")));
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        var terminal = Terminal(await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token));
        Assert.Equal(TurnStatus.Failed, terminal.Status);
        Assert.Equal(ErrorCode.ModelProtocol, terminal.Error!.Code);
        Assert.Empty(f.Tool.Executions);
    }

    [Fact]
    public async Task A02_RT048_Unknown_effect_ends_turn_without_reexecution()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Model.Calls(Call());
        f.Tool.Execute = (_, _) => ValueTask.FromResult(new ToolExecutionResult(ToolStatus.Unknown, [], null,
            new(ErrorCode.ToolFailure, RecoveryGuidance.RequiresReconciliation), false, SideEffectState.Unknown));
        await using var runtime = f.CreateRuntime();
        var id = Guid.NewGuid();
        var session = await runtime.CreateSessionAsync(id, watchdog.Token);
        var receipt = await session.SubmitAsync(Command(id, Start()), watchdog.Token);
        var facts = await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token);
        Assert.Equal(TurnStatus.Failed, Terminal(facts).Status);
        Assert.Equal(ToolStatus.Unknown, Assert.Single(Results(facts)).Status);
        Assert.Single(f.Tool.Executions);
        Assert.Single(f.Model.Requests);
        Assert.Equal(ShutdownStatus.ClosedWithUnknownEffects, (await session.CloseAsync()).Status);
        await using var reopened = await runtime.OpenSessionAsync(id, watchdog.Token);
        var replay = await UntilTerminal(reopened, receipt.TurnId.Value, watchdog.Token);
        Assert.Equal(Assert.Single(Results(facts)).InvocationId, Assert.Single(Results(replay)).InvocationId);
        Assert.Single(f.Tool.Executions);
    }

    [Fact]
    public async Task A03_CT001_CT002_CT003_CT013_Busy_receipt_survives_idle_and_reopen()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        var entered = Signal();
        var stopped = Signal();
        f.Model.Scripts.Enqueue((request, token) => ScriptedModel.WaitForCancellation(request, entered, stopped, token));
        await using var runtime = f.CreateRuntime();
        var id = Guid.NewGuid();
        var session = await runtime.CreateSessionAsync(id, watchdog.Token);
        var duplicateOpen = await Assert.ThrowsAsync<AgentRuntimeException>(() => runtime.OpenSessionAsync(id, watchdog.Token));
        Assert.Equal(ErrorCode.SessionAlreadyOpen, duplicateOpen.Error.Code);
        var first = await session.SubmitAsync(Command(id, Start()), watchdog.Token);
        await entered.Task.WaitAsync(watchdog.Token);
        var busyCommand = Command(id, Start());
        var busy = await session.SubmitAsync(busyCommand, watchdog.Token);
        Assert.Equal(ReceiptStatus.Rejected, busy.Status);
        Assert.Equal(ErrorCode.Busy, busy.Error!.Code);
        var conflict = await Assert.ThrowsAsync<AgentRuntimeException>(() =>
            session.SubmitAsync(busyCommand with { Payload = Start(models: 2) }, watchdog.Token));
        Assert.Equal(ErrorCode.DuplicateCommandConflict, conflict.Error.Code);
        await session.SubmitAsync(Command(id, new InterruptTurn(first.TurnId!.Value)), watchdog.Token);
        await stopped.Task.WaitAsync(watchdog.Token);
        Assert.Equal(TurnStatus.Interrupted, Terminal(await UntilTerminal(session, first.TurnId.Value, watchdog.Token)).Status);
        Assert.Equal(busy, await session.SubmitAsync(busyCommand, watchdog.Token));
        Assert.Equal(ShutdownStatus.Closed, (await session.CloseAsync()).Status);
        await using var reopened = await runtime.OpenSessionAsync(id, watchdog.Token);
        Assert.Equal(busy, await reopened.SubmitAsync(busyCommand, watchdog.Token));
        Assert.Single(f.Model.Requests);
    }

    [Fact]
    public async Task A03_CT004_RT022_Cancelled_receipt_wait_does_not_interrupt_accepted_turn()
    {
        using var watchdog = Watchdog();
        using var wait = new CancellationTokenSource();
        var f = new RuntimeFixture();
        var entered = Signal();
        var release = Signal();
        f.Store.BeforeCommit = async commit =>
        {
            if (commit.Events.Any(e => e.Payload is TurnStarted))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(watchdog.Token);
            }
        };
        f.Model.Final();
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var command = Command(session.SessionId, Start());
        var submit = session.SubmitAsync(command, wait.Token);
        await entered.Task.WaitAsync(watchdog.Token);
        wait.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => submit);
        release.TrySetResult();
        var receipt = await session.SubmitAsync(command, watchdog.Token);
        var facts = await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token);
        Assert.Equal(TurnStatus.Completed, Terminal(facts).Status);
        Assert.Single(facts.Select(e => e.Payload).OfType<TurnStarted>());
        Assert.Single(f.Model.Requests);
    }

    [Fact]
    public async Task A04_CT005_CT006_CT015_CT027_Independent_replay_and_overflow()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Model.Final();
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        await using var slow = session.SubscribeAsync(new(CursorKind.FromBeginning, null, 1), watchdog.Token).GetAsyncEnumerator();
        Assert.True(await slow.MoveNextAsync());
        var first = Assert.IsType<CommittedFact>(slow.Current.Payload).Event;
        Assert.Equal(1L, first.Sequence);
        await using var live = runtime.SubscribeAsync(session.SessionId, new(CursorKind.LiveOnly, null, 64), watchdog.Token).GetAsyncEnumerator();
        var nextLive = live.MoveNextAsync().AsTask();
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        Assert.True(await nextLive);
        Assert.IsType<TurnStarted>(Assert.IsType<CommittedFact>(live.Current.Payload).Event.Payload);
        var facts = await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token);
        var overflow = await Assert.ThrowsAsync<AgentRuntimeException>(async () => { await slow.MoveNextAsync(); });
        Assert.Equal(ErrorCode.SubscriptionOverflow, overflow.Error.Code);
        await using var resumed = session.SubscribeAsync(new(CursorKind.AfterSequence, 1, 64), watchdog.Token).GetAsyncEnumerator();
        foreach (var expected in facts.Skip(1))
        {
            Assert.True(await resumed.MoveNextAsync());
            Assert.Equal(expected.EventId, Assert.IsType<CommittedFact>(resumed.Current.Payload).Event.EventId);
        }
        await using var invalid = session.SubscribeAsync(new(CursorKind.AfterSequence, 1000, 64), watchdog.Token).GetAsyncEnumerator();
        var cursorError = await Assert.ThrowsAsync<AgentRuntimeException>(async () => { await invalid.MoveNextAsync(); });
        Assert.Equal(ErrorCode.InvalidCursor, cursorError.Error.Code);
    }

    [Fact]
    public async Task A05_CT014_CT018_RT043_Failed_intent_ack_prevents_tool_dispatch()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Model.Calls(Call());
        f.Store.RefuseCommit = c => c.Events.Any(e => e.Payload is ToolInvocationPrepared)
            ? new(c.SessionId, c.CommitId, CommitStatus.NotCommitted, null, null,
                new(ErrorCode.StorageNotCommitted, RecoveryGuidance.RequiresReconciliation)) : null;
        var runtime = f.CreateRuntime();
        var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        var error = await Assert.ThrowsAsync<AgentRuntimeException>(() =>
            UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token));
        Assert.Equal(ErrorCode.StorageNotCommitted, error.Error.Code);
        Assert.Empty(f.Tool.Executions);
        Assert.Equal(ShutdownStatus.ShutdownIncomplete, (await session.CloseAsync()).Status);
        await Assert.ThrowsAsync<AgentRuntimeException>(() => runtime.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task A05_CT014_Lost_commit_ack_is_reconciled_against_retained_image()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Model.Calls(Call());
        f.Model.Final();
        f.Store.AfterCommit = (commit, result) => commit.Events.Any(e => e.Payload is ToolInvocationPrepared)
            ? new(commit.SessionId, commit.CommitId, CommitStatus.Unknown, null, null,
                new(ErrorCode.StorageUncertain, RecoveryGuidance.RequiresReconciliation)) : result;
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        var facts = await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token);
        Assert.Equal(TurnStatus.Completed, Terminal(facts).Status);
        Assert.Single(f.Tool.Executions);
        Assert.Single(facts.Select(e => e.Payload).OfType<ToolInvocationPrepared>());
    }

    [Theory]
    [InlineData("model", CompletionReason.ModelCallLimit)]
    [InlineData("tool", CompletionReason.ToolCallLimit)]
    [InlineData("token", CompletionReason.TokenLimit)]
    public async Task A06_RT010_Budget_stops_before_exceeding_dispatch_limit(string mode, CompletionReason reason)
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        if (mode == "tool")
            f.Model.Calls(Call(0), Call(1));
        else
            f.Model.Calls(Call());
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var start = Start(models: mode == "model" ? 1 : 4, tools: mode == "tool" ? 1 : 4,
            tokens: mode == "token" ? 1 : 100);
        var receipt = await session.SubmitAsync(Command(session.SessionId, start), watchdog.Token);
        var terminal = Terminal(await UntilTerminal(session, receipt.TurnId!.Value, watchdog.Token));
        Assert.Equal(TurnStatus.Failed, terminal.Status);
        Assert.Equal(reason, terminal.Reason);
        Assert.Equal(ErrorCode.BudgetExceeded, terminal.Error!.Code);
        if (mode != "model")
            Assert.Empty(f.Tool.Executions);
    }

    [Fact]
    public async Task A06_RT006_Interrupt_during_approval_wait_never_dispatches()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Policy.Verdict = PolicyVerdict.Ask;
        f.Model.Calls(Call());
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        var approval = await UntilApproval(session, watchdog.Token);
        await session.SubmitAsync(Command(session.SessionId, new InterruptTurn(receipt.TurnId!.Value)), watchdog.Token);
        var facts = await UntilTerminal(session, receipt.TurnId.Value, watchdog.Token);
        Assert.Equal(TurnStatus.Interrupted, Terminal(facts).Status);
        Assert.Empty(f.Tool.Executions);
        var late = await session.SubmitAsync(Command(session.SessionId,
            new ResolveApproval(approval, ApprovalDecision.Allow)), watchdog.Token);
        Assert.Equal(ReceiptStatus.Rejected, late.Status);
    }

    [Fact]
    public async Task A07_CT025_Hanging_model_quarantines_session_after_bounded_close()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        f.Options = f.Options with { CleanupGracePeriod = TimeSpan.FromMilliseconds(200) };
        var entered = Signal();
        var release = Signal();
        f.Model.Scripts.Enqueue((request, _) => Hold(request, entered, release));
        var runtime = f.CreateRuntime();
        var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        await session.SubmitAsync(Command(session.SessionId, Start()), watchdog.Token);
        await entered.Task.WaitAsync(watchdog.Token);
        try
        {
            var outcome = await session.CloseAsync().WaitAsync(watchdog.Token);
            Assert.Equal(ShutdownStatus.ShutdownIncomplete, outcome.Status);
            var error = await Assert.ThrowsAsync<AgentRuntimeException>(() => runtime.OpenSessionAsync(session.SessionId, watchdog.Token));
            Assert.Equal(ErrorCode.SessionQuarantined, error.Error.Code);
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<AgentRuntimeException>(() => runtime.DisposeAsync().AsTask());

        static async IAsyncEnumerable<ModelEvent> Hold(ModelRequest request, TaskCompletionSource entered, TaskCompletionSource release)
        {
            entered.TrySetResult();
            await release.Task;
            yield return new ModelCompleted(new(new(MessageRole.Assistant, [new TextPart("late")]),
                ModelFinishReason.Stop, new(request.InputTokens, 1)));
        }
    }

    [Fact]
    public async Task A08_RT054_CT028_Unsupported_protocol_fails_closed()
    {
        using var watchdog = Watchdog();
        var f = new RuntimeFixture();
        await using var runtime = f.CreateRuntime();
        await using var session = await runtime.CreateSessionAsync(Guid.NewGuid(), watchdog.Token);
        var error = await Assert.ThrowsAsync<AgentRuntimeException>(() => session.SubmitAsync(
            Command(session.SessionId, Start()) with { ProtocolVersion = new(2, 0) }, watchdog.Token));
        Assert.Equal(ErrorCode.IncompatibleProtocol, error.Error.Code);
        Assert.Empty(f.Model.Requests);
        Assert.Empty(f.Tool.Executions);
    }

    [Fact]
    public void A08_CT031_Strict_wire_rejects_unknown_fields_discriminators_and_duplicate_keys()
    {
        var command = Command(Guid.NewGuid(), Start());
        var encoded = Encoding.UTF8.GetString(WireCodec.Encode(command));
        Assert.Equal(command.CommandId, WireCodec.Decode<AgentCommand>(Encoding.UTF8.GetBytes(encoded)).CommandId);
        Assert.Throws<JsonException>(() => WireCodec.Decode<AgentCommand>(Encoding.UTF8.GetBytes(
            encoded.Replace("\"$kind\":\"StartTurn\"", "\"$kind\":\"FutureCommand\"", StringComparison.Ordinal))));
        Assert.Throws<JsonException>(() => WireCodec.Decode<AgentCommand>(Encoding.UTF8.GetBytes(
            encoded.Replace("\"$kind\":\"StartTurn\"", "\"$kind\":\"StartTurn\",\"overridePolicy\":true", StringComparison.Ordinal))));
        Assert.Throws<JsonException>(() => WireCodec.Decode<AgentCommand>(Encoding.UTF8.GetBytes(
            encoded.Replace("\"minor\":0", "\"minor\":0,\"minor\":0", StringComparison.Ordinal))));
        Assert.Throws<JsonException>(() => WireCodec.Decode<AgentCommand>(Encoding.UTF8.GetBytes(
            encoded.Replace(",\"minor\":0", "", StringComparison.Ordinal))));
    }

    [Fact]
    public void A08_C02_Fingerprints_preserve_opaque_number_lexemes_and_canonical_object_order()
    {
        static JsonElement Parse(string text) => JsonSerializer.Deserialize<JsonElement>(text);
        var first = WireCodec.Hash(Parse("""{"b":2,"a":1}"""));
        Assert.Equal(first, WireCodec.Hash(Parse("""{ "a":1, "b":2 }""")));
        Assert.NotEqual(first, WireCodec.Hash(Parse("""{"a":1.0,"b":2}""")));
        Assert.Throws<JsonException>(() => WireCodec.Hash(Parse("""{"a":1,"\u0061":2}""")));
    }
}
