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
        if (!ReferenceEquals(_turn, turn) || _closing || turn.Cancelled)
            throw new OperationCanceledException(turn.Cancellation.Token);
        if (_fault is not null)
            throw new AgentRuntimeException(_fault);
        if (Remaining(turn) <= TimeSpan.Zero)
        {
            turn.Stop(CompletionReason.TimeLimit);
            throw Budget(CompletionReason.TimeLimit);
        }
    }

    // All workers are registered with the Actor before handoff. A timed-out wait
    // is not worker completion. Close observes the actual task lifetime.
    private async Task<T> Operation<T>(Turn turn, TimeSpan limit,
        Func<CancellationToken, Task<T>> operation, Action? before = null,
        ErrorCode timeoutCode = ErrorCode.ModelTimeout)
    {
        var setup = await Ask(() =>
        {
            Check(turn);
            var timeout = Min(Remaining(turn), limit);
            before?.Invoke();
            var lease = CancellationTokenSource.CreateLinkedTokenSource(turn.Cancellation.Token);
            var task = Task.Run(async () =>
            {
                if (!turn.Claim())
                    throw new OperationCanceledException(lease.Token);
                return await operation(lease.Token).ConfigureAwait(false);
            });
            _workers.Add(task);
            _ = task.ContinueWith(completed =>
            {
                _ = completed.Exception;
                lease.Dispose();
                Post(() => _workers.Remove(completed));
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return (task, lease, timeout);
        }).ConfigureAwait(false);
        try
        {
            var value = await setup.task.WaitAsync(setup.timeout, _runtime.Clock, turn.Cancellation.Token).ConfigureAwait(false);
            await Ask(() => { Check(turn); return true; }).ConfigureAwait(false);
            return value;
        }
        catch (TimeoutException)
        {
            try { _ = ObserveCompletion(setup.lease.CancelAsync()); }
            catch (ObjectDisposedException) { }
            if (Remaining(turn) <= TimeSpan.Zero)
                throw Budget(CompletionReason.TimeLimit);
            throw new AgentRuntimeException(new(timeoutCode, RecoveryGuidance.None));
        }
    }

    private async Task RunTurnAsync(Turn turn)
    {
        TurnStatus status = TurnStatus.Completed;
        CompletionReason reason = CompletionReason.NaturalStop;
        AgentError? error = null;
        using var deadline = _runtime.Clock.CreateTimer(_ =>
            Post(() => { if (ReferenceEquals(_turn, turn)) turn.Stop(CompletionReason.TimeLimit); }),
            null, turn.Input.Budget.MaxElapsed, Timeout.InfiniteTimeSpan);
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
                        () => turn.ModelCalls++).ConfigureAwait(false);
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
                        turn.TotalTokens = null;
                        var contextBound = _runtime.Model.Capabilities.MaxContextTokens!.Value - request.InputTokens;
                        throw Budget(contextBound < turn.Input.Budget.MaxTotalTokens - request.InputTokens
                            ? CompletionReason.ContextLimit : CompletionReason.TokenLimit);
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
                            new(ErrorCode.ToolFailure, RecoveryGuidance.RequiresReconciliation));
                }
            }
        }
        catch (OperationCanceledException)
        {
            reason = await Ask(() => turn.StopReason ?? CompletionReason.UserInterrupted).ConfigureAwait(false);
            status = reason is CompletionReason.UserInterrupted or CompletionReason.SessionClosing
                ? TurnStatus.Interrupted : TurnStatus.Failed;
            error = new(reason == CompletionReason.TimeLimit ? ErrorCode.BudgetExceeded : ErrorCode.Cancelled,
                RecoveryGuidance.None);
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
                var possible = await Ask(() => turn.Dispatched.Contains(call.InvocationId)).ConfigureAwait(false);
                var outcome = Result(call, possible ? ToolStatus.Unknown : ToolStatus.Cancelled,
                    possible ? ErrorCode.ToolFailure : ErrorCode.Cancelled,
                    possible ? SideEffectState.Unknown : SideEffectState.None);
                await CommitAsync(turn.Id, call.InvocationId, [new ToolCompleted(call.RequestId, outcome)]).ConfigureAwait(false);
            }
            var final = await Ask(() =>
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
                return new TurnCompleted(turn.Id, status, reason, error, turn.ModelCalls, turn.ToolCalls, turn.TotalTokens);
            }).ConfigureAwait(false);
            await CommitAsync(turn.Id, turn.Id, [final], () =>
            {
                if (ReferenceEquals(_turn, turn))
                    _turn = null;
            }).ConfigureAwait(false);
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
            var builder = ImmutableArray.CreateBuilder<Message>();
            foreach (var fact in _image.Journal)
            {
                switch (fact.Payload)
                {
                    case TurnStarted start: builder.Add(new(MessageRole.User, start.Input.Content)); break;
                    case TurnSteered steer: builder.Add(new(MessageRole.User, steer.Content)); break;
                    case ModelResponseRecorded model: builder.Add(model.Response.Message); break;
                    case ToolCompleted tool: builder.Add(new(MessageRole.Tool, [new ToolResultPart(tool.Result)])); break;
                }
            }
            return builder.ToImmutable();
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
                if (part.Id.Length > 0 && part.Id.ToString() != call.ToolCallId ||
                    part.Name.Length > 0 && part.Name.ToString() != call.ToolName)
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
        if (registered.Registration.ExecutionClass != ToolExecutionClass.SyntheticOnly)
            return Reject(ErrorCode.ExternalExecutionNotSupported);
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
        if (!ToolSchema.ValidScope(value.Scope) || !ToolSchema.ValidSet(value.Capabilities) ||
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
            if (decision is null || !Enum.IsDefined(decision.Verdict))
                return Reject(ErrorCode.PolicyFailure);
            decision = decision with { Reason = decision.Verdict.ToString() };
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
                    if (registered.Registration.ExecutionClass != ToolExecutionClass.SyntheticOnly ||
                        WireCodec.Fingerprint(registered.Definition) != WireCodec.Fingerprint(registered.Registration.Tool.Definition))
                        throw AgentRuntime.Failure(ErrorCode.ExternalExecutionNotSupported);
                    if (approval is not null && Expired(turn, approval))
                        throw AgentRuntime.Failure(ErrorCode.ApprovalExpired);
                    turn.Dispatched.Add(call.InvocationId);
                }, ErrorCode.ToolTimeout).ConfigureAwait(false);
            execution = WireCodec.Snapshot(execution);
            if (execution.Status == ToolStatus.Rejected || !Enum.IsDefined(execution.Status) ||
                !Enum.IsDefined(execution.SideEffectState) ||
                (execution.Status == ToolStatus.Unknown) != (execution.SideEffectState == SideEffectState.Unknown) ||
                execution.Content.IsDefault || execution.Content.Any(p => p is not (TextPart or ImagePart)))
                return Result(call, ToolStatus.Unknown, ErrorCode.InvalidToolResult, SideEffectState.Unknown);
            if (execution.Status == ToolStatus.Unknown)
                return Result(call, ToolStatus.Unknown, ErrorCode.ToolFailure, SideEffectState.Unknown);
            var output = execution.Content;
            var display = execution.DisplayText;
            var truncated = execution.Truncated;
            if (WireCodec.Encode(new { Content = output, DisplayText = display }).Length > _runtime.Options.MaxToolOutputBytes)
            {
                output = [];
                display = null;
                truncated = true;
            }
            return new(call.InvocationId, call.Call.ToolCallId, call.Call.CallIndex,
                execution.Status, output, display, execution.Error is null ? null : execution.Error with { Diagnostic = null },
                _runtime.Clock.GetElapsedTime(started), truncated, execution.SideEffectState);
        }
        catch (OperationCanceledException) { throw; }
        catch (TurnFailure) { throw; }
        catch (Exception ex)
        {
            var dispatched = await Ask(() => turn.Dispatched.Contains(call.InvocationId)).ConfigureAwait(false);
            var code = ex is AgentRuntimeException runtimeError ? runtimeError.Error.Code : ErrorCode.ToolFailure;
            return dispatched ? Result(call, ToolStatus.Unknown, code, SideEffectState.Unknown) : Reject(code);
        }
    }
}
