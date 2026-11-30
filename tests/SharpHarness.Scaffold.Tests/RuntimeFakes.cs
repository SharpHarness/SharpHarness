// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SharpHarness.Abstractions;
using SharpHarness.Core;

namespace SharpHarness.Scaffold.Tests;

internal sealed class FakeSessionStore : ISessionStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, SessionRead> _sessions = [];
    private readonly Dictionary<(Guid, Guid), (string Fingerprint, CommitResult Result)> _commits = [];
    private readonly HashSet<(Guid, Guid)> _pending = [];
    internal Func<SessionCommit, Task>? BeforeCommit { get; set; }
    internal Func<SessionCommit, CommitResult?>? RefuseCommit { get; set; }
    internal Func<SessionCommit, CommitResult, CommitResult>? AfterCommit { get; set; }
    internal Func<Guid, Guid, CommitResult?>? OverrideResolve { get; set; }
    internal ConcurrentQueue<SessionCommit> Requests { get; } = new();

    public ValueTask<SessionRead?> ReadAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            return ValueTask.FromResult(_sessions.GetValueOrDefault(sessionId));
    }

    public async ValueTask<CommitResult> CommitAsync(SessionCommit commit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Enqueue(commit);
        var key = (commit.SessionId, commit.CommitId);
        var fingerprint = WireCodec.Fingerprint(commit);
        lock (_gate)
        {
            if (_commits.TryGetValue(key, out var prior))
                return prior.Fingerprint == fingerprint ? prior.Result : Conflict(commit);
            if (!_pending.Add(key))
                return new(commit.SessionId, commit.CommitId, CommitStatus.Unknown, null, null,
                    new(ErrorCode.StorageUncertain, RecoveryGuidance.RequiresReconciliation));
        }
        try
        {
            if (BeforeCommit is { } before)
                await before(commit).ConfigureAwait(false);
            CommitResult result;
            lock (_gate)
            {
                var current = _sessions.GetValueOrDefault(commit.SessionId) ??
                    new SessionRead(commit.SessionId, -1, 0, [], []);
                if (RefuseCommit?.Invoke(commit) is { } refusal)
                    result = refusal;
                else if (current.Version != commit.ExpectedVersion || current.LastSequence != commit.ExpectedSequence ||
                    commit.Events.Where((e, i) => e.SessionId != commit.SessionId ||
                        e.Sequence != current.LastSequence + i + 1).Any() ||
                    (commit.Command is { } command && current.Commands.Any(c => c.CommandId == command.CommandId)))
                    result = Conflict(commit);
                else
                {
                    var updated = current with
                    {
                        Version = current.Version + 1,
                        LastSequence = current.LastSequence + commit.Events.Length,
                        Journal = current.Journal.AddRange(commit.Events),
                        Commands = commit.Command is null ? current.Commands : current.Commands.Add(commit.Command)
                    };
                    _sessions[commit.SessionId] = updated;
                    result = new(commit.SessionId, commit.CommitId, CommitStatus.Committed,
                        updated.Version, updated.LastSequence, null);
                }
                _commits.Add(key, (fingerprint, result));
            }
            return AfterCommit?.Invoke(commit, result) ?? result;
        }
        finally { lock (_gate) _pending.Remove(key); }
    }

    public ValueTask<CommitResult> ResolveCommitAsync(Guid sessionId, Guid commitId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OverrideResolve?.Invoke(sessionId, commitId) is { } overridden)
            return ValueTask.FromResult(overridden);
        lock (_gate)
        {
            if (_commits.TryGetValue((sessionId, commitId), out var stored))
                return ValueTask.FromResult(stored.Result);
            return ValueTask.FromResult(new CommitResult(sessionId, commitId, CommitStatus.Unknown, null, null,
                new(ErrorCode.StorageUncertain, RecoveryGuidance.RequiresReconciliation)));
        }
    }

    internal void Seed(SessionRead image)
    {
        lock (_gate)
            _sessions.Add(image.SessionId, image);
    }

    private static CommitResult Conflict(SessionCommit commit) =>
        new(commit.SessionId, commit.CommitId, CommitStatus.Conflict, null, null,
            new(ErrorCode.StorageConflict, RecoveryGuidance.RequiresReconciliation));
}

internal sealed class ScriptedModel : IAgentModelClient
{
    internal ConcurrentQueue<Func<ModelRequest, CancellationToken, IAsyncEnumerable<ModelEvent>>> Scripts { get; } = new();
    internal ConcurrentQueue<ModelRequest> Requests { get; } = new();
    internal long? InputTokens { get; set; } = 1;
    public ModelCapabilities Capabilities { get; set; } = new(CapabilitySupport.Supported,
        CapabilitySupport.Supported, CapabilitySupport.Supported, CapabilitySupport.Unsupported,
        CapabilitySupport.Unsupported, 1000);

    public ValueTask<long?> CountInputTokensAsync(ImmutableArray<Message> messages,
        ImmutableArray<ToolDefinition> tools, JsonElement? providerOptions, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(InputTokens);
    }

    public IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(request);
        if (!Scripts.TryDequeue(out var script))
            throw new InvalidOperationException("Missing scripted response.");
        return script(request, cancellationToken);
    }

    internal void Final(string text = "done") => Scripts.Enqueue((request, _) =>
        Events(new ModelTextDelta(text), new ModelCompleted(new(new(MessageRole.Assistant, [new TextPart(text)]),
            ModelFinishReason.Stop, new(request.InputTokens, 1)))));

    internal void Calls(params ModelToolCall[] calls) => Scripts.Enqueue((request, _) =>
        Events(new ModelCompleted(new(new(MessageRole.Assistant, calls.Select(c => (ContentPart)new ToolCallPart(c)).ToImmutableArray()),
            ModelFinishReason.ToolCalls, new(request.InputTokens, 1)))));

    internal static async IAsyncEnumerable<ModelEvent> Events(params ModelEvent[] events)
    {
        await Task.Yield();
        foreach (var item in events)
            yield return item;
    }

    internal static async IAsyncEnumerable<ModelEvent> WaitForCancellation(ModelRequest request,
        TaskCompletionSource entered, TaskCompletionSource stopped, [EnumeratorCancellation] CancellationToken token)
    {
        entered.TrySetResult();
        try { await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false); }
        finally { stopped.TrySetResult(); }
        yield return new ModelCompleted(new(new(MessageRole.Assistant, [new TextPart("unexpected")]),
            ModelFinishReason.Stop, new(request.InputTokens, 1)));
    }
}

internal sealed class FakeTool : IAgentTool
{
    private static readonly JsonElement Schema = JsonSerializer.Deserialize<JsonElement>(
        """{"type":"object","properties":{"value":{"type":"string"}},"required":["value"],"additionalProperties":false}""");
    private ToolDefinition _definition = new("test.echo", "1", "echo", "Synthetic echo", Schema, ["synthetic"]);
    public ToolDefinition Definition
    {
        get => Volatile.Read(ref _definition);
        set => Volatile.Write(ref _definition, value);
    }
    internal ConcurrentQueue<ToolExecutionRequest> Executions { get; } = new();
    internal Func<ToolExecutionRequest, CancellationToken, ValueTask<ToolExecutionResult>>? Execute { get; set; }
    public ValueTask<ToolExecutionResult> ExecuteAsync(ToolExecutionRequest request, CancellationToken cancellationToken)
    {
        Executions.Enqueue(request);
        cancellationToken.ThrowIfCancellationRequested();
        return Execute?.Invoke(request, cancellationToken) ??
            ValueTask.FromResult(new ToolExecutionResult(ToolStatus.Succeeded,
                [new TextPart(request.Invocation.Arguments.GetProperty("value").GetString()!)],
                null, null, false, SideEffectState.None));
    }
}

internal sealed class FakeRegistry(params ToolRegistration[] tools) : IToolRegistry
{
    public ImmutableArray<ToolRegistration> Registrations { get; } = tools.ToImmutableArray();
}

internal sealed class FakeValidator : IToolValidator
{
    internal Func<ModelToolCall, ToolValidation>? Override { get; set; }
    public ValueTask<ToolValidation> ValidateAsync(ToolRegistration registration, ModelToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Override?.Invoke(call) ??
            new ToolValidation(new(call.Arguments.Clone(), [new("synthetic", "fixture")], ["synthetic"]), null));
    }
}

internal sealed class FakePolicy : IPolicyEvaluator
{
    internal PolicyVerdict Verdict { get; set; } = PolicyVerdict.Allow;
    internal bool Throw { get; set; }
    internal ConcurrentQueue<ToolInvocation> Evaluations { get; } = new();
    public ValueTask<PolicyDecision> EvaluateAsync(ToolInvocation invocation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Evaluations.Enqueue(invocation);
        if (Throw)
            throw new InvalidOperationException("Synthetic policy failure.");
        return ValueTask.FromResult(new PolicyDecision(Verdict, Verdict.ToString()));
    }
}

internal sealed class RuntimeFixture
{
    internal ScriptedModel Model { get; } = new();
    internal FakeSessionStore Store { get; } = new();
    internal FakeTool Tool { get; } = new();
    internal FakeValidator Validator { get; } = new();
    internal FakePolicy Policy { get; } = new();
    internal ToolExecutionClass ExecutionClass { get; set; } = ToolExecutionClass.SyntheticOnly;
    internal RuntimeOptions Options { get; set; } = new(32, 1024, 4096, 4096, 65536,
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    internal AgentRuntime CreateRuntime(params IContextContributor[] contributors) => new(Model,
        new FakeRegistry(new ToolRegistration(Tool, ExecutionClass, ["synthetic"])), Validator, Policy,
        Store, contributors, Clock, Options);
    internal static ModelToolCall Call(int index = 0, string name = "echo", string json = """{"value":"hello"}""") =>
        new("call-" + index, index, name, JsonSerializer.Deserialize<JsonElement>(json));
    internal static AgentCommand Command(Guid session, CommandPayload payload, Guid? id = null) =>
        new(new(1, 0), session, id ?? Guid.NewGuid(), payload);
    internal static StartTurn Start(int models = 4, int tools = 4, long tokens = 100) =>
        new([new TextPart("test")], new(models, tools, tokens, TimeSpan.FromSeconds(30)));

    internal static async Task<ImmutableArray<AgentEventEnvelope>> UntilTerminal(IAgentSession session, Guid turnId,
        CancellationToken token)
    {
        var events = ImmutableArray.CreateBuilder<AgentEventEnvelope>();
        await foreach (var notification in session.SubscribeAsync(new(CursorKind.FromBeginning, null, 1024), token))
        {
            if (notification.Payload is not CommittedFact fact)
                continue;
            events.Add(fact.Event);
            if (fact.Event.Payload is TurnCompleted terminal && terminal.TurnId == turnId)
                return events.ToImmutable();
        }
        throw new InvalidOperationException("No terminal fact.");
    }

    internal static async Task<ApprovalBinding> UntilApproval(IAgentSession session, CancellationToken token)
    {
        await foreach (var notification in session.SubscribeAsync(new(CursorKind.FromBeginning, null, 1024), token))
            if (notification.Payload is CommittedFact { Event.Payload: ApprovalRequested approval })
                return approval.Binding;
        throw new InvalidOperationException("No approval fact.");
    }
}
