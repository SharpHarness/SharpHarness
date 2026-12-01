// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SharpHarness.Abstractions;

namespace SharpHarness.Core;

public sealed class AgentRuntime : IAgentRuntime
{
    private readonly ConcurrentDictionary<Guid, ObservationSlot> _slots = new();
    private readonly object _lifecycle = new();
    private bool _disposed;
    private Task? _disposeTask;

    internal IAgentModelClient Model { get; }
    internal IToolValidator Validator { get; }
    internal IPolicyEvaluator Policy { get; }
    internal ISessionStore Store { get; }
    internal ImmutableArray<IContextContributor> Contributors { get; }
    internal TimeProvider Clock { get; }
    internal RuntimeOptions Options { get; }
    internal ImmutableDictionary<string, RegisteredTool> Tools { get; }

    public AgentRuntime(IAgentModelClient model, IToolRegistry tools, IToolValidator validator,
        IPolicyEvaluator policy, ISessionStore store, IEnumerable<IContextContributor> contributors,
        TimeProvider clock, RuntimeOptions options)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        Validator = validator ?? throw new ArgumentNullException(nameof(validator));
        Policy = policy ?? throw new ArgumentNullException(nameof(policy));
        Store = store ?? throw new ArgumentNullException(nameof(store));
        Clock = clock ?? throw new ArgumentNullException(nameof(clock));
        Options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.CommandQueueCapacity <= 0 || options.MaxSubscriberBuffer <= 0 ||
            options.MaxArgumentBytes <= 0 || options.MaxToolOutputBytes <= 0 || options.MaxModelResponseBytes <= 0 ||
            !Positive(options.ModelTimeout) || !Positive(options.ToolTimeout) ||
            !Positive(options.ApprovalTimeout) || !Positive(options.CleanupGracePeriod))
            throw new ArgumentException("Invalid runtime limits.", nameof(options));
        Contributors = (contributors ?? throw new ArgumentNullException(nameof(contributors))).ToImmutableArray();
        if (Contributors.Any(c => c is null))
            throw new ArgumentException("Null context contributor.", nameof(contributors));
        var registrations = (tools ?? throw new ArgumentNullException(nameof(tools))).Registrations;
        if (registrations.IsDefault)
            throw new ArgumentException("Default registrations.", nameof(tools));
        var map = ImmutableDictionary.CreateBuilder<string, RegisteredTool>(StringComparer.Ordinal);
        var identities = new HashSet<(string, string)>();
        foreach (var registration in registrations)
        {
            if (registration is null || registration.Tool is null ||
                !Enum.IsDefined(registration.ExecutionClass) || !ToolSchema.ValidSet(registration.TrustedCapabilities))
                throw new ArgumentException("Invalid registration.", nameof(tools));
            var definition = WireCodec.Snapshot(registration.Tool.Definition);
            if (string.IsNullOrWhiteSpace(definition.ToolId) || string.IsNullOrWhiteSpace(definition.Version)
                || string.IsNullOrWhiteSpace(definition.Name) || definition.DeclaredCapabilities.IsDefault
                || definition.DeclaredCapabilities.Any(string.IsNullOrWhiteSpace)
                || definition.DeclaredCapabilities.Distinct(StringComparer.Ordinal).Count() != definition.DeclaredCapabilities.Length
                || !identities.Add((definition.ToolId, definition.Version)) || map.ContainsKey(definition.Name))
                throw new ArgumentException("Invalid or duplicate tool identity.", nameof(tools));
            map.Add(definition.Name, new(registration with
            {
                TrustedCapabilities = registration.TrustedCapabilities.ToImmutableArray()
            }, definition, new ToolSchema(definition.ArgumentSchema, registration.ExecutionClass == ToolExecutionClass.External)));
        }
        Tools = map.ToImmutable();
    }

    private static bool Positive(TimeSpan duration) =>
        duration > TimeSpan.Zero && duration.TotalMilliseconds <= uint.MaxValue - 1;

    internal static AgentRuntimeException Failure(ErrorCode code, RecoveryGuidance recovery = RecoveryGuidance.None) =>
        new(new(code, recovery));

    public Task<IAgentSession> CreateSessionAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        AcquireAsync(sessionId, true, cancellationToken);

    public Task<IAgentSession> OpenSessionAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        AcquireAsync(sessionId, false, cancellationToken);

    private ObservationSlot GetSlot(Guid id)
    {
        if (id == Guid.Empty)
            throw Failure(ErrorCode.InvalidArgument);
        lock (_lifecycle)
        {
            if (_disposed)
                throw Failure(ErrorCode.SessionClosing);
            return _slots.GetOrAdd(id, _ => new());
        }
    }

    private async Task<IAgentSession> AcquireAsync(Guid id, bool create, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var slot = GetSlot(id);
        lock (slot.Gate)
        {
            if (slot.Quarantined)
                throw Failure(ErrorCode.SessionQuarantined, RecoveryGuidance.RequiresOperator);
            if (slot.Reserved || slot.Owner is not null)
                throw Failure(ErrorCode.SessionAlreadyOpen);
            slot.Reserved = true;
        }
        SessionActor? actor = null;
        var entered = false;
        try
        {
            await slot.Initialization.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            var image = await ReadAsync(id, token).ConfigureAwait(false);
            if (create && image is not null)
                throw Failure(ErrorCode.SessionAlreadyExists);
            if (!create && image is null)
                throw Failure(ErrorCode.SessionNotFound);
            lock (_lifecycle)
            {
                if (_disposed)
                    throw Failure(ErrorCode.SessionClosing);
                lock (slot.Gate)
                {
                    slot.Fault = null;
                    slot.Image = image;
                    actor = new SessionActor(this, slot, image ?? new(id, -1, 0, [], []));
                    slot.Owner = actor;
                }
            }
            // Once initialized, do not abandon a possible create commit on caller cancellation.
            await actor.InitializeAsync(create).ConfigureAwait(false);
            return actor;
        }
        catch
        {
            if (actor is not null)
                await actor.CloseAsync().ConfigureAwait(false);
            else
                lock (slot.Gate)
                    slot.Reserved = false;
            throw;
        }
        finally
        {
            if (entered)
                slot.Initialization.Release();
        }
    }

    internal async Task<SessionRead?> ReadAsync(Guid id, CancellationToken token)
    {
        SessionRead? image;
        try
        {
            image = await Task.Run(async () => await Store.ReadAsync(id, token).ConfigureAwait(false), token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (AgentRuntimeException) { throw; }
        catch (Exception) { throw Failure(ErrorCode.StorageUnavailable, RecoveryGuidance.RequiresReconciliation); }
        if (image is null)
            return null;
        try
        {
            image = WireCodec.Snapshot(image);
            if (image.SessionId != id || image.Version < 0 || image.Journal.IsDefaultOrEmpty ||
                image.Commands.IsDefault || image.LastSequence != image.Journal.Length ||
                image.Journal[0].Payload is not SessionCreated ||
                image.Journal.Where((e, i) => e.SessionId != id || e.Sequence != i + 1 ||
                    e.SchemaVersion != WireCodec.Schema).Any() ||
                image.Journal.Select(e => e.EventId).Distinct().Count() != image.Journal.Length ||
                image.Commands.Select(c => c.CommandId).Distinct().Count() != image.Commands.Length ||
                image.Commands.Any(c => c.Receipt.SessionId != id || c.CommandId != c.Receipt.CommandId ||
                    c.Receipt.ProtocolVersion != WireCodec.Protocol || !c.PayloadFingerprint.StartsWith("sha256-v1:", StringComparison.Ordinal) ||
                    (c.Receipt.Status == ReceiptStatus.Accepted) != (c.Receipt.Error is null)))
                throw Failure(ErrorCode.HistoryUnavailable);
            JournalProjection.Validate(image);
            return image;
        }
        catch (AgentRuntimeException) { throw; }
        catch (Exception) { throw Failure(ErrorCode.IncompatibleSchema, RecoveryGuidance.RequiresCompatibleVersion); }
    }

    public async IAsyncEnumerable<AgentNotification> SubscribeAsync(Guid sessionId, SubscriptionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var slot = GetSlot(sessionId);
        bool needsRead;
        lock (slot.Gate)
            needsRead = slot.Image is null;
        if (needsRead)
        {
            await slot.Initialization.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (slot.Gate)
                    needsRead = slot.Image is null;
                if (needsRead)
                {
                    var image = await ReadAsync(sessionId, cancellationToken).ConfigureAwait(false);
                    lock (slot.Gate)
                        slot.Image ??= image;
                }
            }
            finally { slot.Initialization.Release(); }
        }
        await foreach (var item in slot.Observe(request, Options.MaxSubscriberBuffer, cancellationToken).ConfigureAwait(false))
            yield return item;
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifecycle)
        {
            _disposed = true;
            return new(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        var actors = new List<SessionActor>();
        foreach (var slot in _slots.Values)
        {
            lock (slot.Gate)
                if (slot.Owner is not null)
                    actors.Add(slot.Owner);
        }
        var results = await Task.WhenAll(actors.Select(a => a.CloseAsync())).ConfigureAwait(false);
        foreach (var slot in _slots.Values)
            slot.Stop();
        if (results.Any(r => r.Status == ShutdownStatus.ShutdownIncomplete) ||
            _slots.Values.Any(s => { lock (s.Gate) return s.Reserved; }))
            throw Failure(ErrorCode.ShutdownIncomplete, RecoveryGuidance.RequiresOperator);
    }
}
