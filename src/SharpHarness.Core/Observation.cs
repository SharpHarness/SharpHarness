// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SharpHarness.Abstractions;

namespace SharpHarness.Core;

// The per-Session observation gate protects publication and subscription registration,
// not execution state. Only the owning Actor publishes its acknowledged image.
internal sealed class ObservationSlot
{
    internal readonly object Gate = new();
    internal readonly SemaphoreSlim Initialization = new(1);
    internal SessionRead? Image;
    internal SessionActor? Owner;
    internal bool Reserved;
    internal bool Quarantined;
    internal bool Stopped;
    internal AgentError? Fault;
    private readonly List<Observer> _observers = [];

    internal void Publish(SessionRead image, ImmutableArray<AgentEventEnvelope> events)
    {
        lock (Gate)
        {
            Image = image;
            foreach (var item in events)
                foreach (var observer in _observers.ToArray())
                    if (!observer.Offer(new(WireCodec.Protocol, image.SessionId, new CommittedFact(item)), true))
                        _observers.Remove(observer);
        }
    }

    internal void Delta(Guid sessionId, TextDelta delta)
    {
        lock (Gate)
            foreach (var observer in _observers)
                observer.Offer(new(WireCodec.Protocol, sessionId, delta), false);
    }

    internal void Fail(AgentError error)
    {
        lock (Gate)
        {
            Fault = error;
            foreach (var observer in _observers)
                observer.End(error);
            _observers.Clear();
        }
    }

    internal void Stop()
    {
        lock (Gate)
        {
            Stopped = true;
            foreach (var observer in _observers)
                observer.End(null);
            _observers.Clear();
        }
    }

    internal async IAsyncEnumerable<AgentNotification> Observe(
        SubscriptionRequest request, int maximum, [EnumeratorCancellation] CancellationToken token)
    {
        if (!Enum.IsDefined(request.Cursor) || request.BufferCapacity <= 0 || request.BufferCapacity > maximum ||
            (request.Cursor == CursorKind.AfterSequence ? request.AfterSequence is null or < 0 : request.AfterSequence is not null))
            throw AgentRuntime.Failure(ErrorCode.InvalidCursor);
        Observer observer;
        ImmutableArray<AgentEventEnvelope> history;
        Guid id;
        lock (Gate)
        {
            var image = Image ?? throw AgentRuntime.Failure(ErrorCode.SessionNotFound);
            id = image.SessionId;
            var cursor = request.Cursor switch
            {
                CursorKind.FromBeginning => 0,
                CursorKind.LiveOnly => image.LastSequence,
                _ => request.AfterSequence!.Value
            };
            if (cursor > image.LastSequence)
                throw AgentRuntime.Failure(ErrorCode.InvalidCursor);
            history = image.Journal.Where(e => e.Sequence > cursor).ToImmutableArray();
            if (history.Length != image.LastSequence - cursor ||
                history.Where((e, i) => e.Sequence != cursor + i + 1).Any())
                throw AgentRuntime.Failure(ErrorCode.HistoryUnavailable);
            observer = new(request.BufferCapacity);
            if (Fault is not null || Stopped)
                observer.End(Fault);
            else
                _observers.Add(observer);
        }
        try
        {
            foreach (var item in history)
            {
                token.ThrowIfCancellationRequested();
                observer.ThrowIfOverflow();
                yield return new(WireCodec.Protocol, id, new CommittedFact(item));
            }

            while (await observer.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                observer.ThrowIfOverflow();
                if (observer.TakeLoss())
                    yield return new(WireCodec.Protocol, id, new EphemeralLoss());
                if (observer.Reader.TryRead(out var item))
                    yield return item;
            }
            if (observer.TakeLoss())
                yield return new(WireCodec.Protocol, id, new EphemeralLoss());
            observer.ThrowIfFaulted();
        }
        finally
        {
            lock (Gate)
                _observers.Remove(observer);
            observer.End(null);
        }
    }

    private sealed class Observer
    {
        private readonly Channel<AgentNotification> _channel;
        private AgentError? _error;
        private int _loss;
        internal Observer(int size)
        {
            _channel = Channel.CreateBounded<AgentNotification>(new BoundedChannelOptions(size)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });
        }
        internal ChannelReader<AgentNotification> Reader => _channel.Reader;
        internal bool Offer(AgentNotification value, bool durable)
        {
            if (_channel.Writer.TryWrite(value))
                return true;
            if (!durable)
            {
                Interlocked.Exchange(ref _loss, 1);
                return true;
            }
            End(new(ErrorCode.SubscriptionOverflow, RecoveryGuidance.ResumeFromProcessedSequence));
            return false;
        }
        internal bool TakeLoss() => Interlocked.Exchange(ref _loss, 0) != 0;
        internal void End(AgentError? error)
        {
            if (error is not null)
                Interlocked.CompareExchange(ref _error, error, null);
            _channel.Writer.TryComplete();
        }
        internal void ThrowIfOverflow()
        {
            var error = Volatile.Read(ref _error);
            if (error?.Code == ErrorCode.SubscriptionOverflow)
                throw new AgentRuntimeException(error);
        }
        internal void ThrowIfFaulted()
        {
            var error = Volatile.Read(ref _error);
            if (error is not null)
                throw new AgentRuntimeException(error);
        }
    }
}
