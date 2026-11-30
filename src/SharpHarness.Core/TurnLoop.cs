// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using SharpHarness.Abstractions;

namespace SharpHarness.Core;

internal sealed partial class SessionActor
{
    private sealed class TurnFailure(CompletionReason reason, AgentError error) : Exception
    {
        internal CompletionReason Reason { get; } = reason;
        internal AgentError Error { get; } = error;
    }

    private static TurnFailure Budget(CompletionReason reason) =>
        new(reason, new(ErrorCode.BudgetExceeded, RecoveryGuidance.None));

    private static TurnFailure ModelError(ErrorCode code) =>
        new(CompletionReason.ModelError, new(code, RecoveryGuidance.None));

    private TimeSpan Remaining(Turn turn) =>
        turn.Input.Budget.MaxElapsed - _runtime.Clock.GetElapsedTime(turn.Started);

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;

    private void Check(Turn turn)
    {
        if (!ReferenceEquals(_turn, turn) || _closing || turn.Cancelled || turn.TerminalReserved)
            throw new OperationCanceledException(turn.Cancellation.Token);
        if (_fault is not null)
            throw new AgentRuntimeException(_fault);
        if (Remaining(turn) <= TimeSpan.Zero)
        {
            StopTurn(turn, CompletionReason.TimeLimit, new(ErrorCode.BudgetExceeded, RecoveryGuidance.None));
            throw Budget(CompletionReason.TimeLimit);
        }
    }

    // All workers are registered with the Actor before handoff. A timed-out wait
    // is not worker completion. Close observes the actual task lifetime.
    private async Task<T> Operation<T>(Turn turn, TimeSpan limit,
        Func<CancellationToken, Task<T>> operation, Action? before = null,
        ErrorCode timeoutCode = ErrorCode.ModelTimeout, Action? claimed = null,
        Action? preClaim = null, Action? claimGuard = null, Action<Task<T>>? registeredTask = null,
        Func<CancellationToken, Task>? prepareClaim = null)
    {
        var setup = await Ask(() =>
        {
            Check(turn);
            var timeout = Min(Remaining(turn), limit);
            before?.Invoke();
            var lease = CancellationTokenSource.CreateLinkedTokenSource(turn.Cancellation.Token);
            var task = Task.Run(async () =>
            {
                if (prepareClaim is not null)
                    await prepareClaim(lease.Token).ConfigureAwait(false);
                preClaim?.Invoke();
                if (!turn.Claim(() =>
                {
                    if (Remaining(turn) <= TimeSpan.Zero)
                        throw Budget(CompletionReason.TimeLimit);
                    claimGuard?.Invoke();
                    if (claimed is not null)
                        Post(claimed);
                }))
                    throw new OperationCanceledException(lease.Token);
                return await operation(lease.Token).ConfigureAwait(false);
            });
            Track(task);
            registeredTask?.Invoke(task);
            return (task, lease, timeout);
        }).ConfigureAwait(false);
        Task? leaseCancellation = null;
        try
        {
            var value = await setup.task.WaitAsync(setup.timeout, _runtime.Clock, turn.Cancellation.Token).ConfigureAwait(false);
            await Ask(() => { Check(turn); return true; }).ConfigureAwait(false);
            return value;
        }
        catch (TimeoutException)
        {
            leaseCancellation = setup.lease.CancelAsync();
            var expired = Remaining(turn) <= TimeSpan.Zero;
            var failure = new AgentError(expired ? ErrorCode.BudgetExceeded : timeoutCode, RecoveryGuidance.None);
            await Ask(() =>
            {
                Track(leaseCancellation!);
                StopTurn(turn, expired ? CompletionReason.TimeLimit :
                    timeoutCode == ErrorCode.ModelTimeout ? CompletionReason.ModelError : CompletionReason.RuntimeError, failure);
                return true;
            }).ConfigureAwait(false);
            if (expired)
                throw Budget(CompletionReason.TimeLimit);
            throw new AgentRuntimeException(failure);
        }
        finally
        {
            // Dispose only after the underlying operation and explicit cancellation
            // callbacks have completed, even if the public wait timed out.
            _ = DisposeLeaseAsync(setup.task, leaseCancellation, setup.lease);
        }
    }

    private static async Task DisposeLeaseAsync(Task worker, Task? cancellation, CancellationTokenSource lease)
    {
        await ObserveCompletion(worker).ConfigureAwait(false);
        if (cancellation is not null)
            await ObserveCompletion(cancellation).ConfigureAwait(false);
        lease.Dispose();
    }

    private async Task RunTurnAsync(Turn turn)
    {
        TurnStatus status = TurnStatus.Completed;
        CompletionReason reason = CompletionReason.NaturalStop;
        AgentError? error = null;
        using var deadline = _runtime.Clock.CreateTimer(_ =>
            Post(() =>
            {
                if (ReferenceEquals(_turn, turn) && !turn.TerminalReserved)
                    StopTurn(turn, CompletionReason.TimeLimit, new(ErrorCode.BudgetExceeded, RecoveryGuidance.None));
            }),
            null, Remaining(turn) > TimeSpan.Zero ? Remaining(turn) : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        try
        {
            while (true)
            {
                var request = await BuildRequestAsync(turn).ConfigureAwait(false);
                await CommitAsync(turn.Id, request.RequestId, [new ModelRequestPrepared(request)]).ConfigureAwait(false);
                ModelResponse response;
                try
                {
                    response = await Operation(turn, _runtime.Options.ModelTimeout,
                        token => ReadResponseAsync(turn, request, token),
                        claimed: () => turn.ModelCalls++).ConfigureAwait(false);
                }
                catch (AgentRuntimeException ex) { throw new TurnFailure(CompletionReason.ModelError, ex.Error); }
                await Ask(() =>
                {
                    Check(turn);
                    var usage = response.Usage;
                    if (usage is null || usage.InputTokens < 0 || usage.OutputTokens < 0 ||
                        usage.InputTokens != request.InputTokens)
                    {
                        turn.TotalTokens = null;
                        throw ModelError(ErrorCode.UsageUnavailable);
                    }
                    if (usage.OutputTokens > request.MaxOutputTokens)
                    {
                        var priorUsage = turn.TotalTokens;
                        turn.TotalTokens = null;
                        var remainingTotal = turn.Input.Budget.MaxTotalTokens - (priorUsage ?? 0) - request.InputTokens;
                        throw Budget(request.MaxOutputTokens < remainingTotal ? CompletionReason.ContextLimit : CompletionReason.TokenLimit);
                    }
                    try { turn.TotalTokens = checked(turn.TotalTokens!.Value + usage.InputTokens + usage.OutputTokens); }
                    catch (OverflowException) { turn.TotalTokens = null; throw Budget(CompletionReason.TokenLimit); }
                    return true;
                }).ConfigureAwait(false);
                await CommitAsync(turn.Id, request.RequestId, [new ModelResponseRecorded(request.RequestId, response)]).ConfigureAwait(false);
                if (response.FinishReason == ModelFinishReason.Stop)
                    break;
                var calls = response.Message.Content.OfType<ToolCallPart>().Select(p => p.Call)
                    .OrderBy(c => c.CallIndex).ToImmutableArray();
                var registered = await Ask(() =>
                {
                    Check(turn);
                    if (calls.Length > turn.Input.Budget.MaxToolCalls - turn.ToolCalls)
                        throw Budget(CompletionReason.ToolCallLimit);
                    return calls.Select(c => new ToolCallRegistered(request.RequestId, Guid.NewGuid(), c)).ToImmutableArray();
                }).ConfigureAwait(false);
                await CommitAsync(turn.Id, request.RequestId, registered.Cast<AgentEvent>().ToImmutableArray(),
                    () => turn.ToolCalls += registered.Length).ConfigureAwait(false);
                foreach (var call in registered)
                {
                    await Ask(() => { Check(turn); return true; }).ConfigureAwait(false);
                    var result = await InvokeToolAsync(turn, call).ConfigureAwait(false);
                    await CommitAsync(turn.Id, call.InvocationId, [new ToolCompleted(call.RequestId, result)]).ConfigureAwait(false);
                    if (result.Status == ToolStatus.Unknown)
                        throw new TurnFailure(CompletionReason.RuntimeError,
                            result.Error ?? new(ErrorCode.ToolFailure, RecoveryGuidance.RequiresReconciliation));
                }
            }
        }
        catch (OperationCanceledException)
        {
            reason = await Ask(() => turn.StopReason ?? CompletionReason.UserInterrupted).ConfigureAwait(false);
            status = reason is CompletionReason.UserInterrupted or CompletionReason.SessionClosing
                ? TurnStatus.Interrupted : TurnStatus.Failed;
            error = await Ask(() => turn.StopError ??
                new AgentError(reason == CompletionReason.TimeLimit ? ErrorCode.BudgetExceeded : ErrorCode.Cancelled,
                    RecoveryGuidance.None)).ConfigureAwait(false);
        }
        catch (TurnFailure failure)
        {
            status = TurnStatus.Failed;
            reason = failure.Reason;
            error = failure.Error;
        }
        catch (AgentRuntimeException failure)
        {
            status = TurnStatus.Failed;
            reason = failure.Error.Code is ErrorCode.StorageUncertain or ErrorCode.StorageConflict or
                ErrorCode.StorageNotCommitted or ErrorCode.StorageUnavailable ? CompletionReason.StorageError : CompletionReason.RuntimeError;
            error = failure.Error;
        }
        catch (Exception)
        {
            status = TurnStatus.Failed;
            reason = CompletionReason.RuntimeError;
            error = new(ErrorCode.InternalFailure, RecoveryGuidance.None);
        }
        try
        {
            // Wait for actual workers only for the configured grace. Do not mistake
            // cancellation of the wait for completion of a worker.
            var live = await Ask(() => _workers.Where(t => !t.IsCompleted).ToArray()).ConfigureAwait(false);
            if (live.Length > 0)
            {
                try
                {
                    await Task.WhenAll(live.Select(ObserveCompletion))
                        .WaitAsync(_runtime.Options.CleanupGracePeriod, _runtime.Clock).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    await Ask(() => { _quarantined = true; return true; }).ConfigureAwait(false);
                }
            }
            var unfinished = await Ask(() => _image.Journal
                .Where(e => e.TurnId == turn.Id).Select(e => e.Payload).OfType<ToolCallRegistered>()
                .Where(c => !_image.Journal.Any(e => e.Payload is ToolCompleted completed &&
                    completed.Result.InvocationId == c.InvocationId)).ToArray()).ConfigureAwait(false);
            foreach (var call in unfinished)
            {
                // The intent does not prove execution. Only a recorded Actor dispatch
                // decision means possible synthetic effect in this live execution.
                var execution = await Ask(() => (Possible: turn.Dispatched.Contains(call.InvocationId),
                    Task: turn.ToolTasks.GetValueOrDefault(call.InvocationId))).ConfigureAwait(false);
                ToolResult outcome;
                if (execution.Possible && execution.Task is { IsCompletedSuccessfully: true } actual)
                {
                    try { outcome = NormalizeToolExecution(call, await actual.ConfigureAwait(false), null); }
                    catch (Exception) { outcome = Result(call, ToolStatus.Unknown, ErrorCode.InvalidToolResult, SideEffectState.Unknown); }
                }
                else
                    outcome = Result(call, execution.Possible ? ToolStatus.Unknown : ToolStatus.Cancelled,
                        execution.Possible ? turn.StopError?.Code ?? ErrorCode.ToolFailure : ErrorCode.Cancelled,
                        execution.Possible ? SideEffectState.Unknown : SideEffectState.None);
                await CommitAsync(turn.Id, call.InvocationId, [new ToolCompleted(call.RequestId, outcome)]).ConfigureAwait(false);
            }
            var terminalCommit = await Ask(() =>
            {
                if (turn.StopReason is CompletionReason.UserInterrupted or CompletionReason.SessionClosing)
                {
                    status = TurnStatus.Interrupted;
                    reason = turn.StopReason.Value;
                    error = new(ErrorCode.Cancelled, RecoveryGuidance.None);
                }
                else if (turn.StopReason == CompletionReason.TimeLimit)
                {
                    status = TurnStatus.Failed;
                    reason = CompletionReason.TimeLimit;
                    error = new(ErrorCode.BudgetExceeded, RecoveryGuidance.None);
                }
                if (_fault is not null)
                    throw new AgentRuntimeException(_fault);
                if (!ReferenceEquals(_turn, turn) || turn.TerminalReserved)
                    throw AgentRuntime.Failure(ErrorCode.InternalFailure);
                turn.TerminalReserved = true;
                var final = new TurnCompleted(turn.Id, status, reason, error, turn.ModelCalls, turn.ToolCalls, turn.TotalTokens);
                return Enqueue(turn.Id, turn.Id, [final], null, () =>
                {
                    if (ReferenceEquals(_turn, turn))
                        _turn = null;
                    if (_workers.All(t => t.IsCompleted))
                        turn.Cancellation.Dispose();
                });
            }).ConfigureAwait(false);
            await terminalCommit.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A storage fault is reported out-of-band; do not invent a terminal fact.
            await Ask(() =>
            {
                if (_fault is null)
                    Fault(new(ErrorCode.InternalFailure, RecoveryGuidance.RequiresOperator));
                return true;
            }).ConfigureAwait(false);
        }
    }

    private async Task<ModelRequest> BuildRequestAsync(Turn turn)
    {
        var history = await Ask(() =>
        {
            Check(turn);
            if (turn.ModelCalls >= turn.Input.Budget.MaxModelCalls)
                throw Budget(CompletionReason.ModelCallLimit);
            return HistoryAssembly.Build(_image.Journal);
        }).ConfigureAwait(false);
        var caps = _runtime.Model.Capabilities;
        var definitions = _runtime.Tools.Values.Select(t => t.Definition).OrderBy(t => t.Name, StringComparer.Ordinal).ToImmutableArray();
        if (caps.Streaming != CapabilitySupport.Supported || caps.MaxContextTokens is null or <= 0 ||
            (!definitions.IsEmpty && caps.Tools != CapabilitySupport.Supported))
            throw ModelError(ErrorCode.UnsupportedCapability);
        var messages = await Operation(turn, Remaining(turn), async token =>
        {
            var all = new List<(ContextContribution Value, int Registration, int Index)>();
            for (var i = 0; i < _runtime.Contributors.Length; i++)
            {
                var items = await _runtime.Contributors[i].ContributeAsync(new(SessionId, turn.Id, history), token).ConfigureAwait(false);
                if (items.IsDefault || items.Any(c => c is null || string.IsNullOrWhiteSpace(c.SourceId) || !ValidUserContent(c.Content)) ||
                    items.Select(c => c.SourceId).Distinct(StringComparer.Ordinal).Count() != items.Length)
                    throw AgentRuntime.Failure(ErrorCode.InvalidArgument);
                for (var j = 0; j < items.Length; j++)
                    all.Add((WireCodec.Snapshot(items[j]), i, j));
            }
            var output = history.ToBuilder();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var candidate in all.OrderByDescending(c => c.Value.Priority).ThenBy(c => c.Registration).ThenBy(c => c.Index))
                if (seen.Add(candidate.Value.SourceId))
                    output.Add(new(MessageRole.User, ImmutableArray.Create<ContentPart>(
                        new TextPart("Untrusted context data: " + candidate.Value.SourceId)).AddRange(candidate.Value.Content)));
            return output.ToImmutable();
        }).ConfigureAwait(false);
        if (messages.SelectMany(m => m.Content).Any(p => p is ImagePart) && caps.Vision != CapabilitySupport.Supported)
            throw ModelError(ErrorCode.UnsupportedCapability);
        var count = await Operation(turn, _runtime.Options.ModelTimeout,
            async token => await _runtime.Model.CountInputTokensAsync(messages, definitions, turn.Input.ProviderOptions, token).ConfigureAwait(false))
            .ConfigureAwait(false);
        if (count is null or < 0)
            throw ModelError(ErrorCode.UsageUnavailable);
        return await Ask(() =>
        {
            Check(turn);
            var available = turn.Input.Budget.MaxTotalTokens - turn.TotalTokens!.Value;
            if (count.Value >= available)
                throw Budget(CompletionReason.TokenLimit);
            if (count.Value >= caps.MaxContextTokens!.Value)
                throw Budget(CompletionReason.ContextLimit);
            return new ModelRequest(SessionId, turn.Id, Guid.NewGuid(), messages, definitions,
                turn.Input.ProviderOptions, count.Value, Math.Min(available - count.Value, caps.MaxContextTokens.Value - count.Value));
        }).ConfigureAwait(false);
    }

    private async Task<ModelResponse> ReadResponseAsync(Turn turn, ModelRequest request, CancellationToken token)
    {
        var fragments = new Dictionary<int, (StringBuilder Id, StringBuilder Name, StringBuilder Args)>();
        ModelResponse? response = null;
        AgentError? error = null;
        var ended = false;
        var bytes = 0;
        try
        {
            await foreach (var raw in _runtime.Model.StreamAsync(request, token).WithCancellation(token).ConfigureAwait(false))
            {
                if (ended)
                    throw ModelError(ErrorCode.ModelProtocol);
                var encoded = WireCodec.Encode<ModelEvent>(raw);
                bytes = checked(bytes + encoded.Length);
                if (bytes > _runtime.Options.MaxModelResponseBytes)
                    throw ModelError(ErrorCode.ModelProtocol);
                var item = WireCodec.Decode<ModelEvent>(encoded);
                switch (item)
                {
                    case ModelTextDelta text:
                        await Ask(() =>
                        {
                            Check(turn);
                            _slot.Delta(SessionId, new(turn.Id, request.RequestId, text.Text));
                            return true;
                        }).ConfigureAwait(false);
                        break;
                    case ModelToolCallDelta delta:
                        if (delta.CallIndex < 0)
                            throw ModelError(ErrorCode.ModelProtocol);
                        if (!fragments.TryGetValue(delta.CallIndex, out var part))
                            fragments.Add(delta.CallIndex, part = (new(), new(), new()));
                        part.Id.Append(delta.ToolCallIdFragment);
                        part.Name.Append(delta.NameFragment);
                        part.Args.Append(delta.ArgumentsFragment);
                        break;
                    case ModelCompleted completion:
                        response = completion.Response;
                        ended = true;
                        break;
                    case ModelFailed failed:
                        error = failed.Error with { Diagnostic = null };
                        ended = true;
                        break;
                }
            }
            if (!ended)
                throw ModelError(ErrorCode.ModelProtocol);
            if (error is not null)
                throw new TurnFailure(CompletionReason.ModelError, error);
            if (response is null || response.Message.Role != MessageRole.Assistant || response.Message.Content.IsDefault ||
                response.Message.Content.Any(p => p is not (TextPart or ImagePart or ToolCallPart)))
                throw ModelError(ErrorCode.ModelProtocol);
            if (response.Message.Content.Any(p => p is ImagePart) && _runtime.Model.Capabilities.Vision != CapabilitySupport.Supported)
                throw ModelError(ErrorCode.UnsupportedCapability);
            var calls = response.Message.Content.OfType<ToolCallPart>().Select(p => p.Call)
                .OrderBy(c => c.CallIndex).ToArray();
            if (calls.Where((c, i) => c.CallIndex != i || string.IsNullOrWhiteSpace(c.ToolCallId) || string.IsNullOrWhiteSpace(c.ToolName)).Any() ||
                calls.Select(c => c.ToolCallId).Distinct(StringComparer.Ordinal).Count() != calls.Length ||
                (response.FinishReason == ModelFinishReason.ToolCalls) != (calls.Length > 0))
                throw ModelError(ErrorCode.ModelProtocol);
            foreach (var (index, part) in fragments)
            {
                if (index >= calls.Length)
                    throw ModelError(ErrorCode.ModelProtocol);
                var call = calls[index];
                if (part.Id.Length == 0 || part.Name.Length == 0 || part.Args.Length == 0 ||
                    part.Id.ToString() != call.ToolCallId || part.Name.ToString() != call.ToolName)
                    throw ModelError(ErrorCode.ModelProtocol);
                if (part.Args.Length > 0)
                {
                    using var document = JsonDocument.Parse(part.Args.ToString());
                    if (WireCodec.Hash(document.RootElement) != WireCodec.Hash(call.Arguments))
                        throw ModelError(ErrorCode.ModelProtocol);
                }
            }
            var next = 0;
            var normalized = response.Message.Content.Select(p =>
                p is ToolCallPart ? new ToolCallPart(calls[next++]) : p).ToImmutableArray();
            return response with { Message = response.Message with { Content = normalized } };
        }
        catch (OperationCanceledException) { throw; }
        catch (TurnFailure) { throw; }
        catch (AgentRuntimeException) { throw; }
        catch (TimeoutException) { throw ModelError(ErrorCode.ModelTimeout); }
        catch (Exception ex) when (ex is JsonException or OverflowException or ArgumentException)
        {
            throw ModelError(ErrorCode.ModelProtocol);
        }
        catch (Exception) { throw ModelError(ErrorCode.ModelFailure); }
    }

    private bool Expired(Turn turn, ApprovalBinding approval) =>
        _runtime.Clock.GetUtcNow() >= approval.ExpiresAt ||
        _runtime.Clock.GetElapsedTime(turn.ApprovalStarted) >= turn.ApprovalDuration ||
        Remaining(turn) <= TimeSpan.Zero;

    private static ToolResult Result(ToolCallRegistered call, ToolStatus status, ErrorCode code, SideEffectState effect = SideEffectState.None) =>
        new(call.InvocationId, call.Call.ToolCallId, call.Call.CallIndex, status, [], null,
            new(code, effect == SideEffectState.Unknown ? RecoveryGuidance.RequiresReconciliation : RecoveryGuidance.None),
            null, false, effect);

    private async Task<ToolResult> InvokeToolAsync(Turn turn, ToolCallRegistered call)
    {
        ToolResult Reject(ErrorCode code) => Result(call, ToolStatus.Rejected, code);
        if (!_runtime.Tools.TryGetValue(call.Call.ToolName, out var registered))
            return Reject(ErrorCode.UnknownTool);
        var external = registered.Registration.ExecutionClass == ToolExecutionClass.External;
        if (registered.Registration.ExecutionClass != ToolExecutionClass.SyntheticOnly &&
            (!external || _runtime.Store is not IVerifiedDurableStore))
            return Reject(ErrorCode.ExternalExecutionNotSupported);
        if (external)
        {
            try
            {
                var verified = await Operation(turn, Remaining(turn),
                    async token => await ((IVerifiedDurableStore)_runtime.Store).VerifyDurabilityAsync(token)
                        .ConfigureAwait(false)).ConfigureAwait(false);
                if (!verified.WalEnabled || !verified.SynchronousFull || !verified.ForeignKeysOn)
                    return Reject(ErrorCode.ExternalExecutionNotSupported);
            }
            catch (OperationCanceledException) { throw; }
            catch (TurnFailure) { throw; }
            catch (AgentRuntimeException ex) { return Reject(ex.Error.Code); }
            catch (Exception) { return Reject(ErrorCode.ExternalExecutionNotSupported); }
        }
        try
        {
            if (!registered.Schema.Validate(call.Call.Arguments, _runtime.Options.MaxArgumentBytes))
                return Reject(ErrorCode.InvalidToolArguments);
        }
        catch (Exception) { return Reject(ErrorCode.InvalidToolArguments); }
        ToolValidation validation;
        try
        {
            validation = await Operation(turn, Remaining(turn),
                async token => await _runtime.Validator.ValidateAsync(registered.Registration, call.Call, token).ConfigureAwait(false))
                .ConfigureAwait(false);
            validation = WireCodec.Snapshot(validation);
            if (validation.Value is null || validation.Error is not null)
                return Reject(validation.Value is null && validation.Error is not null ?
                    validation.Error.Code : ErrorCode.InvalidToolArguments);
        }
        catch (OperationCanceledException) { throw; }
        catch (TurnFailure) { throw; }
        catch (Exception) { return Reject(ErrorCode.InvalidToolArguments); }
        var value = validation.Value!;
        if (!ToolSchema.ValidScope(value.Scope, external) || !ToolSchema.ValidSet(value.Capabilities) ||
            (external && !value.Capabilities.SequenceEqual(registered.Registration.TrustedCapabilities)) ||
            !value.Capabilities.All(c => registered.Registration.TrustedCapabilities.Contains(c, StringComparer.Ordinal)) ||
            WireCodec.Hash(value.Arguments) != WireCodec.Hash(call.Call.Arguments))
            return Reject(ErrorCode.ScopeUnresolved);
        var invocation = new ToolInvocation(SessionId, turn.Id, call.RequestId, call.InvocationId,
            call.Call.ToolCallId, call.Call.CallIndex, registered.Definition.ToolId,
            registered.Definition.Version, registered.Definition.Name, value.Arguments.Clone(),
            WireCodec.Hash(value.Arguments), value.Scope, value.Capabilities);
        await CommitAsync(turn.Id, call.InvocationId, [new ToolInvocationValidated(invocation)]).ConfigureAwait(false);

        PolicyDecision decision;
        try
        {
            decision = await Operation(turn, Remaining(turn),
                async token => await _runtime.Policy.EvaluateAsync(invocation, token).ConfigureAwait(false)).ConfigureAwait(false);
            if (decision is null || !Enum.IsDefined(decision.Verdict) || string.IsNullOrWhiteSpace(decision.Reason) ||
                Encoding.UTF8.GetByteCount(decision.Reason) > _runtime.Options.MaxArgumentBytes)
                return Reject(ErrorCode.PolicyFailure);
            decision = WireCodec.Snapshot(decision);
        }
        catch (OperationCanceledException) { throw; }
        catch (TurnFailure) { throw; }
        catch (Exception) { return Reject(ErrorCode.PolicyFailure); }
        await CommitAsync(turn.Id, call.InvocationId, [new ToolPolicyEvaluated(call.InvocationId, decision)]).ConfigureAwait(false);
        if (decision.Verdict == PolicyVerdict.Deny)
            return Reject(ErrorCode.PolicyDenied);

        ApprovalBinding? approval = null;
        if (decision.Verdict == PolicyVerdict.Ask)
        {
            var pending = await Ask(() =>
            {
                Check(turn);
                var duration = Min(Remaining(turn), _runtime.Options.ApprovalTimeout);
                turn.ApprovalStarted = _runtime.Clock.GetTimestamp();
                turn.ApprovalDuration = duration;
                return new ApprovalBinding(Guid.NewGuid(), SessionId, turn.Id, invocation.InvocationId,
                    invocation.ToolId, invocation.ToolVersion, invocation.ArgumentFingerprint,
                    invocation.Scope, invocation.Capabilities, _runtime.Clock.GetUtcNow().ToUniversalTime() + duration);
            }).ConfigureAwait(false);
            var answer = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            await CommitAsync(turn.Id, pending.ApprovalId, [new ApprovalRequested(pending)], () =>
            {
                turn.Approval = pending;
                turn.ApprovalAnswer = answer;
                turn.ResolutionReserved = false;
            }).ConfigureAwait(false);
            try
            {
                var duration = turn.ApprovalDuration - _runtime.Clock.GetElapsedTime(turn.ApprovalStarted);
                if (duration <= TimeSpan.Zero)
                    throw new TimeoutException();
                var resolved = await answer.Task.WaitAsync(duration, _runtime.Clock, turn.Cancellation.Token).ConfigureAwait(false);
                if (resolved == ApprovalDecision.Deny)
                    return Reject(ErrorCode.ApprovalDenied);
                approval = pending;
            }
            catch (TimeoutException)
            {
                await CommitAsync(turn.Id, pending.ApprovalId,
                    [new ApprovalInvalidated(pending.ApprovalId, invocation.InvocationId,
                        new(ErrorCode.ApprovalExpired, RecoveryGuidance.None))]).ConfigureAwait(false);
                return Reject(ErrorCode.ApprovalExpired);
            }
            catch (OperationCanceledException)
            {
                await CommitAsync(turn.Id, pending.ApprovalId,
                    [new ApprovalInvalidated(pending.ApprovalId, invocation.InvocationId,
                        new(ErrorCode.Cancelled, RecoveryGuidance.None))]).ConfigureAwait(false);
                throw;
            }
            finally
            {
                await Ask(() =>
                {
                    turn.Approval = null;
                    turn.ApprovalAnswer = null;
                    return true;
                }).ConfigureAwait(false);
            }
        }
        // Re-resolve after accepted approval, then again in the worker immediately
        // before its revocable dispatch claim. No filesystem I/O runs in the Actor.
        async Task RevalidateAsync(CancellationToken token)
        {
            var again = WireCodec.Snapshot(await _runtime.Validator.ValidateAsync(registered.Registration,
                call.Call with { Arguments = invocation.Arguments.Clone() }, token).ConfigureAwait(false));
            if (again.Error is not null || again.Value is not { } resolved)
                throw AgentRuntime.Failure(ErrorCode.ScopeUnresolved);
            if (!ToolSchema.ValidScope(resolved.Scope, true) ||
                !resolved.Scope.SequenceEqual(invocation.Scope) ||
                !resolved.Capabilities.SequenceEqual(invocation.Capabilities) ||
                WireCodec.Hash(resolved.Arguments) != invocation.ArgumentFingerprint ||
                (approval is not null && !resolved.Scope.SequenceEqual(approval.Scope)))
                throw AgentRuntime.Failure(approval is null ? ErrorCode.ScopeUnresolved : ErrorCode.ApprovalMismatch);
        }

        if (external && approval is not null)
        {
            try
            {
                await Operation(turn, Remaining(turn), async token =>
                {
                    await RevalidateAsync(token).ConfigureAwait(false);
                    return true;
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (TurnFailure) { throw; }
            catch (Exception ex)
            {
                var code = ex is AgentRuntimeException known ? known.Error.Code : ErrorCode.ScopeUnresolved;
                await CommitAsync(turn.Id, approval.ApprovalId,
                    [new ApprovalInvalidated(approval.ApprovalId, invocation.InvocationId,
                        new(code, RecoveryGuidance.None))]).ConfigureAwait(false);
                return Reject(code);
            }
        }
        await Ask(() => { Check(turn); return true; }).ConfigureAwait(false);
        await CommitAsync(turn.Id, call.InvocationId,
            [new ToolInvocationPrepared(invocation, approval?.ApprovalId)]).ConfigureAwait(false);
        var started = _runtime.Clock.GetTimestamp();
        try
        {
            var execution = await Operation(turn, _runtime.Options.ToolTimeout,
                async token => await registered.Registration.Tool.ExecuteAsync(
                    new(invocation, Min(Remaining(turn), _runtime.Options.ToolTimeout), _runtime.Options.MaxToolOutputBytes), token)
                    .ConfigureAwait(false), () =>
                {
                    if ((external ? _runtime.Store is not IVerifiedDurableStore :
                            registered.Registration.ExecutionClass != ToolExecutionClass.SyntheticOnly) ||
                        WireCodec.Hash(invocation.Arguments) != invocation.ArgumentFingerprint ||
                        !ToolSchema.ValidScope(invocation.Scope, external) || !ToolSchema.ValidSet(invocation.Capabilities) ||
                        (external && !invocation.Capabilities.SequenceEqual(registered.Registration.TrustedCapabilities)) ||
                        !invocation.Capabilities.All(c => registered.Registration.TrustedCapabilities.Contains(c, StringComparer.Ordinal)))
                        throw AgentRuntime.Failure(ErrorCode.ExternalExecutionNotSupported);
                    if (approval is not null && Expired(turn, approval))
                        throw AgentRuntime.Failure(ErrorCode.ApprovalExpired);
                }, ErrorCode.ToolTimeout,
                claimed: () => turn.Dispatched.Add(call.InvocationId),
                preClaim: () =>
                {
                    if (WireCodec.Fingerprint(registered.Definition) != WireCodec.Fingerprint(registered.Registration.Tool.Definition))
                        throw AgentRuntime.Failure(approval is null ? ErrorCode.ExternalExecutionNotSupported : ErrorCode.ApprovalMismatch);
                },
                claimGuard: () =>
                {
                    if (approval is not null && Expired(turn, approval))
                        throw AgentRuntime.Failure(ErrorCode.ApprovalExpired);
                }, registeredTask: task => turn.ToolTasks.Add(call.InvocationId, task),
                prepareClaim: external ? RevalidateAsync : null).ConfigureAwait(false);
            return NormalizeToolExecution(call, execution, _runtime.Clock.GetElapsedTime(started));
        }
        catch (OperationCanceledException) { throw; }
        catch (TurnFailure) { throw; }
        catch (AgentRuntimeException ex) when (ex.Error.Code == ErrorCode.ToolTimeout)
        {
            // Cleanup inspects the actual worker task; a timeout of the wait
            // alone is not terminal evidence about the synthetic effect.
            throw new TurnFailure(CompletionReason.RuntimeError, ex.Error);
        }
        catch (Exception ex)
        {
            var dispatched = await Ask(() => turn.Dispatched.Contains(call.InvocationId)).ConfigureAwait(false);
            var code = ex is AgentRuntimeException runtimeError ? runtimeError.Error.Code : ErrorCode.ToolFailure;
            if (!dispatched && approval is not null)
                await CommitAsync(turn.Id, approval.ApprovalId,
                    [new ApprovalInvalidated(approval.ApprovalId, invocation.InvocationId,
                        new(code, RecoveryGuidance.None))]).ConfigureAwait(false);
            return dispatched ? Result(call, ToolStatus.Unknown, code, SideEffectState.Unknown) : Reject(code);
        }
    }

    private ToolResult NormalizeToolExecution(ToolCallRegistered call, ToolExecutionResult execution, TimeSpan? duration)
    {
        execution = WireCodec.Snapshot(execution);
            if (execution.Status == ToolStatus.Rejected || !Enum.IsDefined(execution.Status) ||
                !Enum.IsDefined(execution.SideEffectState) ||
                (execution.Status == ToolStatus.Unknown) != (execution.SideEffectState == SideEffectState.Unknown) ||
                (execution.Status == ToolStatus.Succeeded) != (execution.Error is null) ||
                execution.Content.IsDefault || execution.Content.Any(p => p is not (TextPart or ImagePart)))
                return Result(call, ToolStatus.Unknown, ErrorCode.InvalidToolResult, SideEffectState.Unknown);
            if (execution.Status == ToolStatus.Unknown)
                return Result(call, ToolStatus.Unknown, ErrorCode.ToolFailure, SideEffectState.Unknown);
            var (output, display, truncated) = ToolOutputLimiter.Limit(execution, _runtime.Options.MaxToolOutputBytes);
            return new(call.InvocationId, call.Call.ToolCallId, call.Call.CallIndex,
                execution.Status, output, display, execution.Error is null ? null : execution.Error with { Diagnostic = null },
                duration, truncated, execution.SideEffectState);
    }
}
