// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Threading.Channels;
using SharpHarness.Abstractions;

namespace SharpHarness.Core;

internal sealed partial class SessionActor : IAgentSession
{
    private readonly AgentRuntime _runtime;
    private readonly ObservationSlot _slot;
    private readonly Channel<Action> _mailbox = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly SemaphoreSlim _normalSlots;
    private readonly SemaphoreSlim _controlSlots;
    private readonly Queue<CommitWork> _commits = new();
    private readonly Dictionary<Guid, PendingCommand> _pendingCommands = new();
    private readonly HashSet<Task> _workers = [];
    private readonly object _closeGate = new();
    private readonly Task _actor;
    private Task<ShutdownResult>? _close;
    private SessionRead _image;
    private CommitWork? _inFlight;
    private AgentError? _fault;
    private UnresolvedCommit? _unresolved;
    private TaskCompletionSource? _recovery;
    private bool _recovering;
    private Turn? _turn;
    private long _generation;
    private bool _closing;
    private bool _quarantined;
    private bool _recoveryRequiresOperator;
    private bool _closed;

    internal SessionActor(AgentRuntime runtime, ObservationSlot slot, SessionRead image)
    {
        _runtime = runtime;
        _slot = slot;
        _image = image;
        SessionId = image.SessionId;
        _normalSlots = new(runtime.Options.CommandQueueCapacity);
        _controlSlots = new(runtime.Options.CommandQueueCapacity);
        _actor = Task.Run(RunMailboxAsync);
    }

    public Guid SessionId { get; }

    private async Task RunMailboxAsync()
    {
        await foreach (var action in _mailbox.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { action(); }
            catch (Exception) { Fault(new(ErrorCode.InternalFailure, RecoveryGuidance.RequiresOperator)); }
        }
    }

    private bool Post(Action action) => _mailbox.Writer.TryWrite(action);

    private Task<T> Ask<T>(Func<T> action)
    {
        var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Post(() =>
        {
            try { answer.TrySetResult(action()); }
            catch (Exception error) { answer.TrySetException(error); }
        }))
            answer.TrySetException(AgentRuntime.Failure(ErrorCode.SessionClosing));
        return answer.Task;
    }

    internal async Task InitializeAsync(bool create, bool inProcessReconciliation = false)
    {
        if (create)
        {
            await CommitAsync(null, null, [new SessionCreated()]).ConfigureAwait(false);
            return;
        }
        // Reopening never resumes an existing model or tool operation.
        var history = _image.Journal;
        var unfinished = history.Select(e => e.Payload).OfType<TurnStarted>()
            .Where(t => !history.Any(e => e.Payload is TurnCompleted c && c.TurnId == t.TurnId)).ToArray();
        if (unfinished.Length > 1)
            throw AgentRuntime.Failure(ErrorCode.IncompatibleSchema);
        // A store lease proves writer ownership, not liveness of orphaned processes.
        // Preserve reconciliation-only access and reject new work if External intent
        // may have escaped without a terminal fact or a prior shutdown was incomplete.
        var latestShutdown = history.LastOrDefault(e => e.Payload is SessionClosed or SessionClosing)?.Payload;
        var potentialOrphan = history.Select(e => e.Payload).OfType<ToolInvocationPrepared>()
            .Any(p => p.Invocation.Scope.Any(s => s.Kind == ResourceScopeKinds.Workspace) &&
                !history.Any(e => e.Payload is ToolCompleted c && c.Result.InvocationId == p.Invocation.InvocationId));
        var lastCleanClose = history.LastOrDefault(e => e.Payload is SessionClosed { Result.Status: ShutdownStatus.Closed or ShutdownStatus.ClosedWithUnknownEffects })?.Sequence ?? 0;
        var unconfirmedStop = history.Any(e => e.Sequence > lastCleanClose &&
            e.Payload is ToolCompleted { Result.Status: ToolStatus.Unknown } completion &&
            history.Any(p => p.Payload is ToolInvocationPrepared intent &&
                intent.Invocation.InvocationId == completion.Result.InvocationId &&
                intent.Invocation.Scope.Any(s => s.Kind == ResourceScopeKinds.Workspace)));
        if (!inProcessReconciliation && _runtime.Store is IVerifiedDurableStore &&
            (potentialOrphan || unconfirmedStop || latestShutdown is SessionClosing or SessionClosed { Result.Status: ShutdownStatus.ShutdownIncomplete }))
        {
            await Ask(() =>
            {
                _recoveryRequiresOperator = true;
                _quarantined = true;
                return true;
            }).ConfigureAwait(false);
        }
        var pendingApprovals = history.Select(e => e.Payload).OfType<ApprovalRequested>()
            .Where(a => !history.Any(e => e.Payload is ApprovalResolved r && r.ApprovalId == a.Binding.ApprovalId ||
                                         e.Payload is ApprovalInvalidated i && i.ApprovalId == a.Binding.ApprovalId)).ToArray();
        foreach (var a in pendingApprovals)
            await CommitAsync(a.Binding.TurnId, a.Binding.ApprovalId,
                [new ApprovalInvalidated(a.Binding.ApprovalId, a.Binding.InvocationId, new(ErrorCode.Cancelled, RecoveryGuidance.None))]).ConfigureAwait(false);
        foreach (var call in history.Select(e => e.Payload).OfType<ToolCallRegistered>())
        {
            if (history.Any(e => e.Payload is ToolCompleted t && t.Result.InvocationId == call.InvocationId))
                continue;
            var envelope = history.First(e => e.Payload is ToolCallRegistered c && c.InvocationId == call.InvocationId);
            var possible = history.Any(e => e.Payload is ToolInvocationPrepared p && p.Invocation.InvocationId == call.InvocationId);
            var result = new ToolResult(call.InvocationId, call.Call.ToolCallId, call.Call.CallIndex,
                possible ? ToolStatus.Unknown : ToolStatus.Cancelled, [], null,
                new(possible ? ErrorCode.ToolFailure : ErrorCode.Cancelled,
                    possible ? RecoveryGuidance.RequiresReconciliation : RecoveryGuidance.None),
                null, false, possible ? SideEffectState.Unknown : SideEffectState.None);
            await CommitAsync(envelope.TurnId, call.InvocationId, [new ToolCompleted(call.RequestId, result)]).ConfigureAwait(false);
        }
        foreach (var t in unfinished)
        {
            var interrupted = history.Any(e => e.Payload is TurnInterruptRequested i && i.TurnId == t.TurnId);
            await CommitAsync(t.TurnId, t.TurnId, [new TurnCompleted(t.TurnId,
                interrupted ? TurnStatus.Interrupted : TurnStatus.Failed,
                interrupted ? CompletionReason.UserInterrupted : CompletionReason.RuntimeError,
                new(ErrorCode.Cancelled, RecoveryGuidance.RequiresReconciliation), 0, 0, null)]).ConfigureAwait(false);
        }
    }

    public IAsyncEnumerable<AgentNotification> SubscribeAsync(SubscriptionRequest request,
        CancellationToken cancellationToken = default) =>
        _runtime.SubscribeAsync(SessionId, request, cancellationToken);

    public async Task<CommandReceipt> SubmitAsync(AgentCommand command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (command is null || command.CommandId == Guid.Empty || command.SessionId != SessionId ||
            command.Payload is not (StartTurn or SteerTurn or InterruptTurn or ResolveApproval))
            throw AgentRuntime.Failure(ErrorCode.InvalidCommand);
        if (command.ProtocolVersion != WireCodec.Protocol)
            throw AgentRuntime.Failure(ErrorCode.IncompatibleProtocol, RecoveryGuidance.RequiresCompatibleVersion);
        string fingerprint;
        try
        {
            command = WireCodec.Snapshot(command);
            fingerprint = WireCodec.Fingerprint(command);
        }
        catch (AgentRuntimeException) { throw; }
        catch (Exception) { throw AgentRuntime.Failure(ErrorCode.InvalidCommand); }

        var control = command.Payload is InterruptTurn or ResolveApproval;
        var slots = control ? _controlSlots : _normalSlots;
        await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        var answer = new TaskCompletionSource<CommandReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Capacity covers both the mailbox and admitted commands waiting for a
        // journal acknowledgement. Cancelling the caller's wait does not free
        // the slot until the underlying command outcome is known.
        _ = answer.Task.ContinueWith(completed =>
        {
            _ = completed.Exception;
            slots.Release();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        if (!Post(() =>
        {
            try { Admit(command, fingerprint, answer); }
            catch (Exception ex) { answer.TrySetException(ex); }
        }))
            answer.TrySetException(AgentRuntime.Failure(ErrorCode.SessionClosing));
        return await answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Admit(AgentCommand command, string fingerprint, TaskCompletionSource<CommandReceipt> answer)
    {
        var existing = _image.Commands.FirstOrDefault(c => c.CommandId == command.CommandId);
        if (existing is not null)
        {
            if (existing.PayloadFingerprint == fingerprint)
                answer.TrySetResult(existing.Receipt);
            else
                answer.TrySetException(AgentRuntime.Failure(ErrorCode.DuplicateCommandConflict));
            return;
        }
        if (_pendingCommands.TryGetValue(command.CommandId, out var pending))
        {
            if (pending.Fingerprint != fingerprint)
                answer.TrySetException(AgentRuntime.Failure(ErrorCode.DuplicateCommandConflict));
            else
                pending.Waiters.Add(answer);
            return;
        }
        if (_closing || _closed)
            throw AgentRuntime.Failure(ErrorCode.SessionClosing);
        if (_fault is not null || _recovering)
        {
            RetryAfterReconciliation(command, fingerprint, answer);
            return;
        }
        if (_quarantined)
            throw AgentRuntime.Failure(ErrorCode.SessionQuarantined, RecoveryGuidance.RequiresOperator);

        AgentError? error = null;
        Guid? turnId = _turn?.Id;
        ImmutableArray<AgentEvent> events = [];
        Action? after = null;

        switch (command.Payload)
        {
            case StartTurn start:
                if (_turn is not null)
                    error = new(ErrorCode.Busy, RecoveryGuidance.SubmitNewCommand);
                else if (!start.Content.IsDefault && start.Content.Any(p => p is ExtensionPart))
                    error = new(ErrorCode.UnsupportedCapability, RecoveryGuidance.SubmitNewCommand);
                else if (!ValidStart(start))
                    error = new(ErrorCode.InvalidArgument, RecoveryGuidance.SubmitNewCommand);
                else
                {
                    var turn = new Turn(Guid.NewGuid(), ++_generation, start, _runtime.Clock.GetTimestamp());
                    _turn = turn;
                    turnId = turn.Id;
                    events = [new TurnStarted(turn.Id, start)];
                    after = () => turn.Run = Task.Run(() => RunTurnAsync(turn));
                }
                break;
            case SteerTurn steer:
                error = TurnError(steer.TurnId);
                if (error is null && !steer.Content.IsDefault && steer.Content.Any(p => p is ExtensionPart))
                    error = new(ErrorCode.UnsupportedCapability, RecoveryGuidance.SubmitNewCommand);
                else if (error is null && !ValidUserContent(steer.Content))
                    error = new(ErrorCode.InvalidArgument, RecoveryGuidance.SubmitNewCommand);
                if (error is null)
                    events = [new TurnSteered(steer.TurnId, steer.Content)];
                break;
            case InterruptTurn interrupt:
                error = TurnError(interrupt.TurnId);
                if (error is null && _turn is { } running)
                {
                    StopTurn(running, CompletionReason.UserInterrupted);
                    events = [new TurnInterruptRequested(interrupt.TurnId)];
                }
                break;
            case ResolveApproval resolve:
                error = TurnError(resolve.Binding.TurnId);
                if (error is null && _turn is { } waiting)
                {
                    var approval = waiting.Approval;
                    if (approval is null)
                        error = new(ErrorCode.ApprovalNotFound, RecoveryGuidance.SubmitNewCommand);
                    else if (waiting.ResolutionReserved || waiting.Cancelled)
                        error = new(ErrorCode.ApprovalAlreadyResolved, RecoveryGuidance.SubmitNewCommand);
                    else if (WireCodec.Fingerprint(approval) != WireCodec.Fingerprint(resolve.Binding))
                        error = new(ErrorCode.ApprovalMismatch, RecoveryGuidance.SubmitNewCommand);
                    else if (Expired(waiting, approval))
                        error = new(ErrorCode.ApprovalExpired, RecoveryGuidance.SubmitNewCommand);
                    else
                    {
                        waiting.ResolutionReserved = true;
                        events = [new ApprovalResolved(approval.ApprovalId, approval.InvocationId, resolve.Decision)];
                        after = () => waiting.ApprovalAnswer?.TrySetResult(resolve.Decision);
                    }
                }
                break;
        }

        var receipt = new CommandReceipt(WireCodec.Protocol, SessionId, command.CommandId,
            error is null ? ReceiptStatus.Accepted : ReceiptStatus.Rejected, turnId, error);
        var record = new CommandRecord(command.CommandId, fingerprint, receipt);
        var waitingCommand = new PendingCommand(fingerprint, [answer]);
        _pendingCommands.Add(command.CommandId, waitingCommand);
        _ = ObserveCompletion(Enqueue(turnId, command.CommandId, events, record, () =>
        {
            after?.Invoke();
            _pendingCommands.Remove(command.CommandId);
            foreach (var waiter in waitingCommand.Waiters)
                waiter.TrySetResult(receipt);
        }));
    }

    private AgentError? TurnError(Guid id) =>
        _turn is null || _turn.TerminalReserved ? new(ErrorCode.NoActiveTurn, RecoveryGuidance.SubmitNewCommand) :
        _turn.Id != id ? new(ErrorCode.TurnMismatch, RecoveryGuidance.SubmitNewCommand) : null;

    private static bool ValidUserContent(ImmutableArray<ContentPart> content) =>
        !content.IsDefaultOrEmpty && content.All(p => p is TextPart { Text: not null } ||
            p is ImagePart image && !string.IsNullOrWhiteSpace(image.MediaType) && !image.Data.IsDefaultOrEmpty);

    private static bool ValidStart(StartTurn start) =>
        ValidUserContent(start.Content) && start.Budget is { MaxModelCalls: > 0, MaxToolCalls: > 0, MaxTotalTokens: > 0 } b &&
        b.MaxElapsed > TimeSpan.Zero && b.MaxElapsed.TotalMilliseconds <= uint.MaxValue - 1;

    private async Task CommitAsync(Guid? turnId, Guid? correlation, ImmutableArray<AgentEvent> events,
        Action? after = null)
    {
        var task = await Ask(() =>
        {
            if (_fault is not null)
                throw new AgentRuntimeException(_fault);
            return Enqueue(turnId, correlation, events, null, after);
        }).ConfigureAwait(false);
        await task.ConfigureAwait(false);
    }

    private Task Enqueue(Guid? turnId, Guid? correlation, ImmutableArray<AgentEvent> events,
        CommandRecord? command, Action? after)
    {
        var work = new CommitWork(turnId, correlation, events, command, after);
        _commits.Enqueue(work);
        PumpCommit();
        return work.Answer.Task;
    }

    private void PumpCommit()
    {
        if (_inFlight is not null || _fault is not null || !_commits.TryDequeue(out var work))
            return;
        _inFlight = work;
        var commitId = Guid.NewGuid();
        var sequence = _image.LastSequence;
        var facts = work.Events.Select(e => new AgentEventEnvelope(WireCodec.Schema, SessionId,
            work.TurnId, checked(++sequence), Guid.NewGuid(), work.Correlation ?? commitId,
            _runtime.Clock.GetUtcNow().ToUniversalTime(), e)).ToImmutableArray();
        var before = _image;
        var commit = new SessionCommit(SessionId, commitId, work.TurnId, _generation,
            before.Version, before.LastSequence, facts, work.Command);
        _ = Task.Run(async () =>
        {
            CommitResult? result;
            try { result = await _runtime.Store.CommitAsync(commit, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { result = null; }
            if (!Confirmed(commit, result) && result?.Status is not (CommitStatus.NotCommitted or CommitStatus.Conflict))
            {
                try
                {
                    result = await _runtime.Store.ResolveCommitAsync(SessionId, commitId, CancellationToken.None).ConfigureAwait(false);
                    if (Confirmed(commit, result))
                    {
                        var image = await _runtime.ReadAsync(SessionId, CancellationToken.None).ConfigureAwait(false);
                        if (!MatchesImage(ExpectedImage(before, commit), image))
                            result = null;
                    }
                }
                catch (Exception) { result = null; }
            }
            Post(() => FinishCommit(work, before, commit, result));
        });
    }

    private static bool Confirmed(SessionCommit commit, CommitResult? result) =>
        result is not null && result.SessionId == commit.SessionId && result.CommitId == commit.CommitId &&
        result.Status == CommitStatus.Committed && result.Error is null &&
        result.Version == commit.ExpectedVersion + 1 &&
        result.LastSequence == commit.ExpectedSequence + commit.Events.Length;

    private static SessionRead ExpectedImage(SessionRead before, SessionCommit commit) =>
        before with
        {
            Version = commit.ExpectedVersion + 1,
            LastSequence = commit.ExpectedSequence + commit.Events.Length,
            Journal = before.Journal.AddRange(commit.Events),
            Commands = commit.Command is null ? before.Commands : before.Commands.Add(commit.Command)
        };

    private static bool MatchesImage(SessionRead expected, SessionRead? actual) =>
        actual is null ? expected.Version == -1 && expected.LastSequence == 0 :
            WireCodec.Fingerprint(expected with { Commands = expected.Commands.OrderBy(c => c.CommandId).ToImmutableArray() }) ==
            WireCodec.Fingerprint(actual with { Commands = actual.Commands.OrderBy(c => c.CommandId).ToImmutableArray() });

    private void FinishCommit(CommitWork work, SessionRead before, SessionCommit commit, CommitResult? result)
    {
        if (!ReferenceEquals(_inFlight, work))
            return;
        _inFlight = null;
        if (!Confirmed(commit, result))
        {
            var code = result is not null && result.SessionId == SessionId && result.CommitId == commit.CommitId ?
                result.Status switch
                {
                    CommitStatus.NotCommitted => ErrorCode.StorageNotCommitted,
                    CommitStatus.Conflict => ErrorCode.StorageConflict,
                    _ => ErrorCode.StorageUncertain
                } : ErrorCode.StorageUncertain;
            var error = new AgentError(code, RecoveryGuidance.RequiresReconciliation);
            _unresolved = code == ErrorCode.StorageConflict ? null : new(before, commit);
            work.Answer.TrySetException(new AgentRuntimeException(error));
            Fault(error);
            return;
        }
        _image = ExpectedImage(before, commit);
        _slot.Publish(_image, commit.Events);
        if (_fault is not null)
        {
            // Historical committed facts may be published, but an unrelated fault
            // cannot revive the operation that was waiting for this acknowledgement.
            work.Answer.TrySetException(new AgentRuntimeException(_fault));
            return;
        }
        work.After?.Invoke();
        work.Answer.TrySetResult();
        PumpCommit();
    }

    private void RetryAfterReconciliation(AgentCommand command, string fingerprint,
        TaskCompletionSource<CommandReceipt> answer)
    {
        var unresolved = _unresolved;
        if (_quarantined || _closing || _closed || (unresolved is null && _recovery is null))
            throw new AgentRuntimeException(_fault ??
                new(ErrorCode.StorageUncertain, RecoveryGuidance.RequiresReconciliation));
        if (unresolved?.Commit.Command is { } original)
        {
            if (original.CommandId != command.CommandId)
                throw new AgentRuntimeException(_fault ??
                    new(ErrorCode.StorageUncertain, RecoveryGuidance.RequiresReconciliation));
            if (original.PayloadFingerprint != fingerprint)
                throw AgentRuntime.Failure(ErrorCode.DuplicateCommandConflict);
        }

        if (_recovery is null)
        {
            if (unresolved is null)
                throw AgentRuntime.Failure(ErrorCode.StorageUncertain, RecoveryGuidance.RequiresReconciliation);
            _recovery = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _recovering = true;
            var completion = _recovery;
            _ = Task.Run(() => ReconcileAsync(unresolved, completion));
        }
        _ = ResumeAfterRecoveryAsync(_recovery!.Task, command, fingerprint, answer);
    }

    private async Task ResumeAfterRecoveryAsync(Task recovery, AgentCommand command, string fingerprint,
        TaskCompletionSource<CommandReceipt> answer)
    {
        try
        {
            await recovery.ConfigureAwait(false);
            if (!Post(() =>
            {
                try { Admit(command, fingerprint, answer); }
                catch (Exception ex) { answer.TrySetException(ex); }
            }))
                answer.TrySetException(AgentRuntime.Failure(ErrorCode.SessionClosing));
        }
        catch (Exception ex) { answer.TrySetException(ex); }
    }

    private async Task ReconcileAsync(UnresolvedCommit unresolved, TaskCompletionSource completion)
    {
        try
        {
            // The original commit call has returned. Resolve the same identity;
            // do not use a fresh CommitId to infer noncommit or repeat effects.
            var previous = await Ask(() => (Run: _turn?.Run, Workers: _workers.ToArray())).ConfigureAwait(false);
            if (previous.Run is not null)
                await previous.Run.WaitAsync(_runtime.Options.CleanupGracePeriod, _runtime.Clock).ConfigureAwait(false);
            await Task.WhenAll(previous.Workers.Select(ObserveCompletion))
                .WaitAsync(_runtime.Options.CleanupGracePeriod, _runtime.Clock).ConfigureAwait(false);

            var result = await Task.Run(async () => await _runtime.Store.ResolveCommitAsync(
                SessionId, unresolved.Commit.CommitId, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            var actual = await _runtime.ReadAsync(SessionId, CancellationToken.None).ConfigureAwait(false);
            var committed = Confirmed(unresolved.Commit, result);
            var notCommitted = result.SessionId == SessionId && result.CommitId == unresolved.Commit.CommitId &&
                result.Status == CommitStatus.NotCommitted;
            var expected = committed ? ExpectedImage(unresolved.Before, unresolved.Commit) : unresolved.Before;
            if ((!committed && !notCommitted) || !MatchesImage(expected, actual))
                throw AgentRuntime.Failure(result.Status == CommitStatus.Conflict ? ErrorCode.StorageConflict :
                    ErrorCode.StorageUncertain, RecoveryGuidance.RequiresReconciliation);

            await Ask(() =>
            {
                if (_closing || _quarantined || !ReferenceEquals(_unresolved, unresolved) ||
                    _inFlight is not null || _commits.Count != 0 || _workers.Any(t => !t.IsCompleted))
                    throw AgentRuntime.Failure(ErrorCode.ShutdownIncomplete, RecoveryGuidance.RequiresOperator);
                if (committed)
                {
                    _image = expected;
                    _slot.Publish(_image, unresolved.Commit.Events);
                }
                // Never execute the original acknowledgement callback: its Turn
                // was stopped when the storage failure became observable.
                if (_turn is { } old)
                    old.Cancellation.Dispose();
                _turn = null;
                _unresolved = null;
                _fault = null;
                return true;
            }).ConfigureAwait(false);

            // Incomplete retained turns and intents become terminal/Unknown,
            // not fresh model requests or tool invocations.
            await InitializeAsync(false, inProcessReconciliation: true).ConfigureAwait(false);
            await Ask(() =>
            {
                if (_closing || _fault is not null)
                    throw AgentRuntime.Failure(ErrorCode.StorageUncertain, RecoveryGuidance.RequiresReconciliation);
                lock (_slot.Gate)
                    _slot.Fault = null;
                _recovering = false;
                _recovery = null;
                completion.TrySetResult();
                return true;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var error = ex is AgentRuntimeException known ? known.Error :
                new AgentError(ErrorCode.StorageUncertain, RecoveryGuidance.RequiresReconciliation);
            if (!Post(() =>
            {
                _recovering = false;
                _recovery = null;
                if (error.Code == ErrorCode.StorageConflict)
                    _unresolved = null;
                Fault(error);
                completion.TrySetException(new AgentRuntimeException(error));
            }))
                completion.TrySetException(new AgentRuntimeException(error));
        }
    }

    private sealed record UnresolvedCommit(SessionRead Before, SessionCommit Commit);

    private void Fault(AgentError error)
    {
        _fault ??= error;
        _inFlight?.Answer.TrySetException(new AgentRuntimeException(error));
        if (_turn is { } turn)
            StopTurn(turn, CompletionReason.StorageError, error);
        foreach (var command in _pendingCommands.Values)
            foreach (var waiter in command.Waiters)
                waiter.TrySetException(new AgentRuntimeException(error));
        _pendingCommands.Clear();
        while (_commits.TryDequeue(out var work))
            work.Answer.TrySetException(new AgentRuntimeException(error));
        _slot.Fail(error);
    }

    public Task<ShutdownResult> CloseAsync()
    {
        lock (_closeGate)
            return _close ??= CloseCoreAsync();
    }

    private async Task<ShutdownResult> CloseCoreAsync()
    {
        var start = _runtime.Clock.GetTimestamp();
        TimeSpan Remaining() => _runtime.Options.CleanupGracePeriod - _runtime.Clock.GetElapsedTime(start);
        try
        {
            var running = await Ask(() =>
            {
                _closing = true;
                if (_turn is { } turn)
                    StopTurn(turn, CompletionReason.SessionClosing);
                return _turn?.Run;
            }).ConfigureAwait(false);
            if (running is not null)
                await running.WaitAsync(Remaining(), _runtime.Clock).ConfigureAwait(false);
            // A StartTurn acknowledgement can arrive while Closing. Wait for the closing
            // transaction and any newly scheduled cancellation-only turn cleanup.
            await CommitAsync(null, null, [new SessionClosing()]).WaitAsync(Remaining(), _runtime.Clock).ConfigureAwait(false);
            var late = await Ask(() => _turn?.Run).ConfigureAwait(false);
            if (late is not null)
                await late.WaitAsync(Remaining(), _runtime.Clock).ConfigureAwait(false);
            var workers = await Ask(() => _workers.ToArray()).ConfigureAwait(false);
            await Task.WhenAll(workers.Select(ObserveCompletion)).WaitAsync(Remaining(), _runtime.Clock).ConfigureAwait(false);
            var outcome = await Ask(() =>
            {
                if (_fault is not null || _recovering || _turn is not null || _inFlight is not null || _commits.Count != 0)
                    throw AgentRuntime.Failure(ErrorCode.ShutdownIncomplete);
                if (_recoveryRequiresOperator)
                    return new ShutdownResult(ShutdownStatus.ShutdownIncomplete,
                        new(ErrorCode.ShutdownIncomplete, RecoveryGuidance.RequiresOperator));
                return new ShutdownResult(_image.Journal.Any(e => e.Payload is ToolCompleted c && c.Result.Status == ToolStatus.Unknown)
                    ? ShutdownStatus.ClosedWithUnknownEffects : ShutdownStatus.Closed, null);
            }).ConfigureAwait(false);
            await CommitAsync(null, null, [new SessionClosed(outcome)]).WaitAsync(Remaining(), _runtime.Clock).ConfigureAwait(false);
            await Ask(() =>
            {
                _closed = true;
                lock (_slot.Gate)
                {
                    _slot.Owner = null;
                    _slot.Reserved = false;
                    if (outcome.Status == ShutdownStatus.ShutdownIncomplete)
                        _slot.Quarantined = true;
                }
                _mailbox.Writer.TryComplete();
                return true;
            }).ConfigureAwait(false);
            await _actor.ConfigureAwait(false);
            return outcome;
        }
        catch (Exception)
        {
            lock (_slot.Gate)
                _slot.Quarantined = true;
            return new(ShutdownStatus.ShutdownIncomplete, new(ErrorCode.ShutdownIncomplete, RecoveryGuidance.RequiresOperator));
        }
    }

    private void Track(Task task)
    {
        if (!_workers.Add(task))
            return;
        _ = task.ContinueWith(completed =>
        {
            _ = completed.Exception;
            Post(() => _workers.Remove(completed));
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void StopTurn(Turn turn, CompletionReason reason, AgentError? error = null)
    {
        Track(turn.Stop(reason, error));
    }

    private static async Task ObserveCompletion(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception) { /* Completion is observed; effect classification is separate. */ }
    }

    public async ValueTask DisposeAsync()
    {
        var result = await CloseAsync().ConfigureAwait(false);
        if (result.Status == ShutdownStatus.ShutdownIncomplete)
            throw new AgentRuntimeException(result.Error!);
    }

    private sealed record PendingCommand(string Fingerprint, List<TaskCompletionSource<CommandReceipt>> Waiters);

    private sealed record CommitWork(Guid? TurnId, Guid? Correlation, ImmutableArray<AgentEvent> Events,
        CommandRecord? Command, Action? After)
    {
        internal TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Turn(Guid id, long generation, StartTurn input, long started)
    {
        internal Guid Id { get; } = id;
        internal long Generation { get; } = generation;
        internal StartTurn Input { get; } = input;
        internal long Started { get; } = started;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task? Run { get; set; }
        internal ApprovalBinding? Approval { get; set; }
        internal TaskCompletionSource<ApprovalDecision>? ApprovalAnswer { get; set; }
        internal long ApprovalStarted { get; set; }
        internal TimeSpan ApprovalDuration { get; set; }
        internal bool ResolutionReserved { get; set; }
        internal HashSet<Guid> Dispatched { get; } = [];
        internal Dictionary<Guid, Task<ToolExecutionResult>> ToolTasks { get; } = [];
        internal int ModelCalls { get; set; }
        internal int ToolCalls { get; set; }
        internal long? TotalTokens { get; set; } = 0;
        internal CompletionReason? StopReason { get; private set; }
        internal AgentError? StopError { get; private set; }
        internal bool TerminalReserved { get; set; }
        internal bool Cancelled { get { lock (_dispatchGate) return StopReason is not null; } }
        private readonly object _dispatchGate = new();
        private Task? _cancellation;
        internal bool Claim(Action? claimed)
        {
            lock (_dispatchGate)
            {
                if (StopReason is not null)
                    return false;
                // The enqueue of the claim and revocation share a short gate.
                // No adapter code runs while the gate is held.
                claimed?.Invoke();
                return true;
            }
        }
        internal Task Stop(CompletionReason reason, AgentError? error)
        {
            lock (_dispatchGate)
            {
                if (StopReason is null)
                {
                    StopReason = reason;
                    StopError = error;
                }
                return _cancellation ??= Cancellation.CancelAsync();
            }
        }
    }
}
