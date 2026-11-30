// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using SharpHarness.Abstractions;

namespace SharpHarness.Core;

// Validate retained facts before creating a controller. Projection is derived
// from the journal; no adapter-provided mutable state or permissions are used.
internal static class JournalProjection
{
    private sealed class Invocation(ToolCallRegistered call, Guid turnId)
    {
        internal ToolCallRegistered Call { get; } = call;
        internal Guid TurnId { get; } = turnId;
        internal ToolInvocation? Validated { get; set; }
        internal PolicyVerdict? Policy { get; set; }
        internal ApprovalBinding? Approval { get; set; }
        internal ApprovalDecision? Decision { get; set; }
        internal bool Invalidated { get; set; }
        internal bool Prepared { get; set; }
        internal bool Completed { get; set; }
    }

    internal static void Validate(SessionRead image)
    {
        var turns = new HashSet<Guid>();
        Guid? active = null;
        var requests = new Dictionary<Guid, (Guid Turn, ModelRequest Request)>();
        var responses = new Dictionary<Guid, ModelResponse>();
        var calls = new Dictionary<Guid, Invocation>();
        var callSlots = new HashSet<(Guid Request, int Index)>();
        var approvals = new Dictionary<Guid, Invocation>();
        var commandFacts = new Dictionary<Guid, AgentEventEnvelope>();

        void Require(bool condition)
        {
            if (!condition)
                throw AgentRuntime.Failure(ErrorCode.IncompatibleSchema, RecoveryGuidance.RequiresCompatibleVersion);
        }

        Invocation Call(Guid id)
        {
            if (!calls.TryGetValue(id, out var call))
                throw AgentRuntime.Failure(ErrorCode.IncompatibleSchema, RecoveryGuidance.RequiresCompatibleVersion);
            return call;
        }

        void CommandFact(AgentEventEnvelope fact)
        {
            Require(fact.CorrelationId.HasValue);
            Require(commandFacts.TryAdd(fact.CorrelationId!.Value, fact));
        }

        foreach (var fact in image.Journal)
        {
            switch (fact.Payload)
            {
                case SessionCreated:
                    Require(fact.Sequence == 1 && fact.TurnId is null);
                    break;
                case TurnStarted start:
                    Require(active is null && fact.TurnId == start.TurnId && turns.Add(start.TurnId));
                    active = start.TurnId;
                    CommandFact(fact);
                    break;
                case TurnSteered steer:
                    Require(active == steer.TurnId && fact.TurnId == active);
                    CommandFact(fact);
                    break;
                case TurnInterruptRequested interrupt:
                    Require(active == interrupt.TurnId && fact.TurnId == active);
                    CommandFact(fact);
                    break;
                case ModelRequestPrepared prepared:
                    Require(active is not null && fact.TurnId == active && prepared.Request.TurnId == active &&
                        prepared.Request.SessionId == image.SessionId &&
                        prepared.Request.InputTokens >= 0 && prepared.Request.MaxOutputTokens > 0);
                    Require(requests.TryAdd(prepared.Request.RequestId, (active!.Value, prepared.Request)));
                    break;
                case ModelResponseRecorded recorded:
                    Require(active is not null && fact.TurnId == active &&
                        requests.TryGetValue(recorded.RequestId, out var request) && request.Turn == active &&
                        recorded.Response.Message.Role == MessageRole.Assistant &&
                        responses.TryAdd(recorded.RequestId, recorded.Response));
                    break;
                case ToolCallRegistered registered:
                    Require(active is not null && fact.TurnId == active &&
                        requests.TryGetValue(registered.RequestId, out var modelRequest) && modelRequest.Turn == active &&
                        responses.TryGetValue(registered.RequestId, out var response) &&
                        response.Message.Content.OfType<ToolCallPart>().Any(p =>
                            WireCodec.Fingerprint(p.Call) == WireCodec.Fingerprint(registered.Call)) &&
                        callSlots.Add((registered.RequestId, registered.Call.CallIndex)));
                    Require(calls.TryAdd(registered.InvocationId, new(registered, active!.Value)));
                    break;
                case ToolInvocationValidated validated:
                {
                    var call = Call(validated.Invocation.InvocationId);
                    var value = validated.Invocation;
                    Require(active == call.TurnId && fact.TurnId == active && call.Validated is null &&
                        value.SessionId == image.SessionId && value.TurnId == active &&
                        value.RequestId == call.Call.RequestId && value.ToolCallId == call.Call.Call.ToolCallId &&
                        value.CallIndex == call.Call.Call.CallIndex && value.ToolName == call.Call.Call.ToolName &&
                        value.ArgumentFingerprint == WireCodec.Hash(value.Arguments) &&
                        value.ArgumentFingerprint == WireCodec.Hash(call.Call.Call.Arguments) &&
                        (ToolSchema.ValidScope(value.Scope) || ToolSchema.ValidScope(value.Scope, true)) && ToolSchema.ValidSet(value.Capabilities));
                    call.Validated = value;
                    break;
                }
                case ToolPolicyEvaluated evaluated:
                {
                    var call = Call(evaluated.InvocationId);
                    Require(active == call.TurnId && fact.TurnId == active && call.Validated is not null &&
                        call.Policy is null && !call.Completed);
                    call.Policy = evaluated.Decision.Verdict;
                    break;
                }
                case ApprovalRequested requested:
                {
                    var binding = requested.Binding;
                    var call = Call(binding.InvocationId);
                    var invocation = call.Validated;
                    Require(active == call.TurnId && fact.TurnId == active && invocation is not null &&
                        call.Policy == PolicyVerdict.Ask && call.Approval is null &&
                        binding.SessionId == image.SessionId && binding.TurnId == active &&
                        binding.ToolId == invocation!.ToolId && binding.ToolVersion == invocation.ToolVersion &&
                        binding.ArgumentFingerprint == invocation.ArgumentFingerprint &&
                        binding.Scope.SequenceEqual(invocation.Scope) &&
                        binding.Capabilities.SequenceEqual(invocation.Capabilities));
                    Require(approvals.TryAdd(binding.ApprovalId, call));
                    call.Approval = binding;
                    break;
                }
                case ApprovalResolved resolved:
                {
                    var call = Call(resolved.InvocationId);
                    Require(active == call.TurnId && fact.TurnId == active &&
                        call.Approval?.ApprovalId == resolved.ApprovalId && call.Decision is null &&
                        !call.Invalidated && !call.Completed);
                    call.Decision = resolved.Decision;
                    CommandFact(fact);
                    break;
                }
                case ApprovalInvalidated invalidated:
                {
                    var call = Call(invalidated.InvocationId);
                    Require(fact.TurnId == call.TurnId && call.Approval?.ApprovalId == invalidated.ApprovalId &&
                        !call.Invalidated);
                    call.Invalidated = true;
                    break;
                }
                case ToolInvocationPrepared intent:
                {
                    var call = Call(intent.Invocation.InvocationId);
                    Require(active == call.TurnId && fact.TurnId == active && call.Validated is not null &&
                        !call.Prepared && !call.Completed &&
                        WireCodec.Fingerprint(call.Validated) == WireCodec.Fingerprint(intent.Invocation) &&
                        (call.Policy == PolicyVerdict.Allow && intent.ApprovalId is null ||
                         call.Policy == PolicyVerdict.Ask && call.Decision == ApprovalDecision.Allow &&
                         !call.Invalidated && intent.ApprovalId == call.Approval?.ApprovalId));
                    call.Prepared = true;
                    break;
                }
                case ToolCompleted completed:
                {
                    var result = completed.Result;
                    var call = Call(result.InvocationId);
                    Require(fact.TurnId == call.TurnId && !call.Completed &&
                        completed.RequestId == call.Call.RequestId && result.ToolCallId == call.Call.Call.ToolCallId &&
                        result.CallIndex == call.Call.Call.CallIndex &&
                        (result.Status == ToolStatus.Unknown) == (result.SideEffectState == SideEffectState.Unknown) &&
                        (result.Status != ToolStatus.Rejected || result.SideEffectState == SideEffectState.None) &&
                        (result.Status is ToolStatus.Rejected or ToolStatus.Cancelled || call.Prepared));
                    call.Completed = true;
                    break;
                }
                case TurnCompleted terminal:
                    Require(active == terminal.TurnId && fact.TurnId == active &&
                        terminal.Status is TurnStatus.Completed or TurnStatus.Failed or TurnStatus.Interrupted &&
                        terminal.ModelCalls >= 0 && terminal.ToolCalls >= 0 && terminal.TotalTokens is null or >= 0);
                    active = null;
                    break;
                case SessionClosing or SessionClosed:
                    Require(fact.TurnId is null);
                    break;
                default:
                    Require(false);
                    break;
            }
        }

        foreach (var record in image.Commands)
        {
            var receipt = record.Receipt;
            Require(record.PayloadFingerprint.Length == 74 &&
                record.PayloadFingerprint.StartsWith("sha256-v1:", StringComparison.Ordinal) &&
                record.PayloadFingerprint[10..].All(c => char.IsAsciiHexDigitLower(c)));
            if (receipt.Status == ReceiptStatus.Accepted)
            {
                Require(commandFacts.Remove(record.CommandId, out var fact) &&
                    fact.TurnId == receipt.TurnId && receipt.Error is null);
            }
            else
                Require(receipt.Status == ReceiptStatus.Rejected && receipt.Error is not null &&
                    !commandFacts.ContainsKey(record.CommandId));
        }
        Require(commandFacts.Count == 0);
    }
}
