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
        long cursor;
        long highWater;
        Guid id;
        lock (Gate)
        {
            var image = Image ?? throw AgentRuntime.Failure(ErrorCode.SessionNotFound);
            id = image.SessionId;
            cursor = request.Cursor switch
            {
                CursorKind.FromBeginning => 0,
                CursorKind.LiveOnly => image.LastSequence,
                _ => request.AfterSequence!.Value
            };
            if (cursor > image.LastSequence)
                throw AgentRuntime.Failure(ErrorCode.InvalidCursor);
            // Capture the immutable acknowledged image and register live delivery
            // under one gate. Iteration/validation of history occurs off the Actor.
            history = image.Journal;
            highWater = image.LastSequence;
            observer = new(request.BufferCapacity);
            if (Fault is not null || Stopped)
                observer.End(Fault);
            else
                _observers.Add(observer);
        }
        try
        {
            if (history.Length != highWater)
                throw AgentRuntime.Failure(ErrorCode.HistoryUnavailable);
            for (var index = cursor; index < highWater; index++)
            {
                token.ThrowIfCancellationRequested();
                observer.ThrowIfOverflow();
                var item = history[checked((int)index)];
                if (item.Sequence != index + 1)
                    throw AgentRuntime.Failure(ErrorCode.HistoryUnavailable);
                yield return new(WireCodec.Protocol, id, new CommittedFact(item));
            }

            while (await observer.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                observer.ThrowIfOverflow();
                if (observer.TryTake(out var item, out var loss))
                {
                    if (loss)
                        yield return new(WireCodec.Protocol, id, new EphemeralLoss());
                    yield return item!;
                }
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
        private readonly object _deliveryGate = new();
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
            lock (_deliveryGate)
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
        }
        internal bool TakeLoss() => Interlocked.Exchange(ref _loss, 0) != 0;
        internal bool TryTake(out AgentNotification? value, out bool loss)
        {
            lock (_deliveryGate)
            {
                if (!_channel.Reader.TryRead(out value))
                {
                    loss = false;
                    return false;
                }
                loss = TakeLoss();
                return true;
            }
        }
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
