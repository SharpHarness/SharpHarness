// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SharpHarness.Abstractions;

public readonly record struct ProtocolVersion(int Major, int Minor);
public readonly record struct SchemaVersion(int Major, int Minor);

public enum ErrorCode
{
    InvalidArgument, InvalidCommand, IncompatibleProtocol, IncompatibleSchema,
    SessionNotFound, SessionAlreadyExists, SessionAlreadyOpen, SessionClosing,
    SessionQuarantined, Busy, NoActiveTurn, TurnMismatch, DuplicateCommandConflict,
    ApprovalNotFound, ApprovalMismatch, ApprovalExpired, ApprovalAlreadyResolved,
    ApprovalDenied, StorageConflict, StorageNotCommitted, StorageUncertain,
    StorageUnavailable, HistoryUnavailable, InvalidCursor, SubscriptionOverflow,
    UnknownTool, InvalidToolArguments, ScopeUnresolved, PolicyDenied, PolicyFailure,
    ExternalExecutionNotSupported, InvalidToolResult, ToolTimeout, ToolFailure,
    Authentication, RateLimit, ModelTransient, ModelProtocol, UnsupportedCapability,
    ModelTimeout, ModelFailure, UsageUnavailable, BudgetExceeded, Cancelled,
    ShutdownIncomplete, InternalFailure
}
public enum RecoveryGuidance
{
    None, ResubmitSameCommandId, SubmitNewCommand, ResumeFromProcessedSequence,
    RequiresReconciliation, RequiresCompatibleVersion, RequiresOperator
}
public sealed record AgentError(ErrorCode Code, RecoveryGuidance Recovery,
    string? Diagnostic = null);
public sealed class AgentRuntimeException : Exception
{
    public AgentError Error { get; }
    public AgentRuntimeException(AgentError error) : base(error.Code.ToString())
        => Error = error;
}

public enum TurnStatus { Queued, Running, AwaitingApproval, Completed, Failed, Interrupted }
public enum StepKind { ContextBuild, ModelInvocation, ToolInvocation, ContextCompaction, Verification }
public enum CompletionReason
{
    NaturalStop, UserInterrupted, SessionClosing, ModelCallLimit, ToolCallLimit,
    TokenLimit, TimeLimit, ContextLimit, ModelError, ToolProtocolError, StorageError,
    RuntimeError
}
public enum ReceiptStatus { Accepted, Rejected }
public enum ShutdownStatus { Closed, ClosedWithUnknownEffects, ShutdownIncomplete }
public enum CursorKind { FromBeginning, AfterSequence, LiveOnly }

public sealed record TurnBudget(int MaxModelCalls, int MaxToolCalls, long MaxTotalTokens,
    TimeSpan MaxElapsed);
public sealed record RuntimeOptions(int CommandQueueCapacity, int MaxSubscriberBuffer,
    int MaxArgumentBytes, int MaxToolOutputBytes, int MaxModelResponseBytes, TimeSpan ModelTimeout,
    TimeSpan ToolTimeout, TimeSpan ApprovalTimeout, TimeSpan CleanupGracePeriod);
public sealed record SubscriptionRequest(CursorKind Cursor, long? AfterSequence, int BufferCapacity);
public sealed record ShutdownResult(ShutdownStatus Status, AgentError? Error);

public interface IAgentRuntime : IAsyncDisposable
{
    Task<IAgentSession> CreateSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);
    Task<IAgentSession> OpenSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);
    IAsyncEnumerable<AgentNotification> SubscribeAsync(Guid sessionId,
        SubscriptionRequest request, CancellationToken cancellationToken = default);
}
public interface IAgentSession : IAsyncDisposable
{
    Guid SessionId { get; }
    Task<CommandReceipt> SubmitAsync(AgentCommand command, CancellationToken cancellationToken = default);
    IAsyncEnumerable<AgentNotification> SubscribeAsync(SubscriptionRequest request,
        CancellationToken cancellationToken = default);
    Task<ShutdownResult> CloseAsync();
}
public sealed record AgentCommand(ProtocolVersion ProtocolVersion, Guid SessionId,
    Guid CommandId, CommandPayload Payload);
public abstract record CommandPayload;
public sealed record StartTurn(ImmutableArray<ContentPart> Content, TurnBudget Budget,
    JsonElement? ProviderOptions = null) : CommandPayload;
public sealed record SteerTurn(Guid TurnId, ImmutableArray<ContentPart> Content) : CommandPayload;
public sealed record InterruptTurn(Guid TurnId) : CommandPayload;
public sealed record ResolveApproval(ApprovalBinding Binding, ApprovalDecision Decision) : CommandPayload;
public sealed record CommandReceipt(ProtocolVersion ProtocolVersion, Guid SessionId,
    Guid CommandId, ReceiptStatus Status, Guid? TurnId, AgentError? Error);
public sealed record CommandRecord(Guid CommandId, string PayloadFingerprint, CommandReceipt Receipt);

public enum MessageRole { System, Developer, User, Assistant, Tool }
public enum CapabilitySupport { Unknown, Unsupported, Supported }
public enum ModelFinishReason { Stop, ToolCalls }
public sealed record ModelCapabilities(CapabilitySupport Tools, CapabilitySupport Vision,
    CapabilitySupport Streaming, CapabilitySupport Reasoning, CapabilitySupport StructuredOutput,
    long? MaxContextTokens);
public abstract record ContentPart;
public sealed record TextPart(string Text) : ContentPart;
public sealed record ImagePart(string MediaType, ImmutableArray<byte> Data) : ContentPart;
public sealed record ExtensionPart(string Type, JsonElement Data) : ContentPart;
public sealed record ToolCallPart(ModelToolCall Call) : ContentPart;
public sealed record ToolResultPart(ToolResult Result) : ContentPart;
public sealed record Message(MessageRole Role, ImmutableArray<ContentPart> Content);
public sealed record ModelToolCall(string ToolCallId, int CallIndex, string ToolName, JsonElement Arguments);
public sealed record ModelUsage(long InputTokens, long OutputTokens);
public sealed record ModelRequest(Guid SessionId, Guid TurnId, Guid RequestId,
    ImmutableArray<Message> Messages, ImmutableArray<ToolDefinition> Tools,
    JsonElement? ProviderOptions, long InputTokens, long MaxOutputTokens);
public sealed record ModelResponse(Message Message, ModelFinishReason FinishReason, ModelUsage? Usage);
public abstract record ModelEvent;
public sealed record ModelTextDelta(string Text) : ModelEvent;
public sealed record ModelToolCallDelta(int CallIndex, string? ToolCallIdFragment,
    string? NameFragment, string? ArgumentsFragment) : ModelEvent;
public sealed record ModelCompleted(ModelResponse Response) : ModelEvent;
public sealed record ModelFailed(AgentError Error) : ModelEvent;
public interface IAgentModelClient
{
    ModelCapabilities Capabilities { get; }
    // Return null if a trustworthy count is unavailable; never invent usage.
    ValueTask<long?> CountInputTokensAsync(ImmutableArray<Message> messages,
        ImmutableArray<ToolDefinition> tools, JsonElement? providerOptions,
        CancellationToken cancellationToken);
    IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, CancellationToken cancellationToken);
}

public sealed record ContextRequest(Guid SessionId, Guid TurnId, ImmutableArray<Message> History);
public sealed record ContextContribution(string SourceId, int Priority, ImmutableArray<ContentPart> Content);
public interface IContextContributor
{
    ValueTask<ImmutableArray<ContextContribution>> ContributeAsync(ContextRequest request,
        CancellationToken cancellationToken);
}

public enum ToolExecutionClass { Unknown, SyntheticOnly, External }
public enum PolicyVerdict { Deny, Ask, Allow }
public enum ApprovalDecision { Deny, Allow }
public enum ToolStatus { Succeeded, Failed, Rejected, Cancelled, Unknown }
public enum SideEffectState { None, Confirmed, Unknown }
public sealed record ToolDefinition(string ToolId, string Version, string Name,
    string Description, JsonElement ArgumentSchema, ImmutableArray<string> DeclaredCapabilities);
public sealed record ToolRegistration(IAgentTool Tool, ToolExecutionClass ExecutionClass,
    ImmutableArray<string> TrustedCapabilities);
public sealed record ResourceScope(string Kind, string Resource);
public sealed record ValidatedToolArguments(JsonElement Arguments,
    ImmutableArray<ResourceScope> Scope, ImmutableArray<string> Capabilities);
public sealed record ToolInvocation(Guid SessionId, Guid TurnId, Guid RequestId, Guid InvocationId,
    string ToolCallId, int CallIndex, string ToolId, string ToolVersion, string ToolName,
    JsonElement Arguments, string ArgumentFingerprint, ImmutableArray<ResourceScope> Scope,
    ImmutableArray<string> Capabilities);
public sealed record ToolValidation(ValidatedToolArguments? Value, AgentError? Error);
public interface IToolRegistry
{
    ImmutableArray<ToolRegistration> Registrations { get; }
}
public interface IToolValidator
{
    ValueTask<ToolValidation> ValidateAsync(ToolRegistration registration, ModelToolCall call,
        CancellationToken cancellationToken);
}
public sealed record PolicyDecision(PolicyVerdict Verdict, string Reason);
public interface IPolicyEvaluator
{
    ValueTask<PolicyDecision> EvaluateAsync(ToolInvocation invocation, CancellationToken cancellationToken);
}
public sealed record ApprovalBinding(Guid ApprovalId, Guid SessionId, Guid TurnId, Guid InvocationId,
    string ToolId, string ToolVersion, string ArgumentFingerprint,
    ImmutableArray<ResourceScope> Scope, ImmutableArray<string> Capabilities, DateTimeOffset ExpiresAt);
public sealed record ToolExecutionRequest(ToolInvocation Invocation, TimeSpan Timeout, int MaxOutputBytes);
public sealed record ToolExecutionResult(ToolStatus Status, ImmutableArray<ContentPart> Content,
    string? DisplayText, AgentError? Error, bool Truncated, SideEffectState SideEffectState);
public interface IAgentTool
{
    ToolDefinition Definition { get; }
    ValueTask<ToolExecutionResult> ExecuteAsync(ToolExecutionRequest request,
        CancellationToken cancellationToken);
}
public sealed record ToolResult(Guid InvocationId, string ToolCallId, int CallIndex,
    ToolStatus Status, ImmutableArray<ContentPart> Content, string? DisplayText,
    AgentError? Error, TimeSpan? Duration, bool Truncated, SideEffectState SideEffectState);

public abstract record AgentEvent;
public sealed record SessionCreated : AgentEvent;
public sealed record TurnStarted(Guid TurnId, StartTurn Input) : AgentEvent;
public sealed record TurnSteered(Guid TurnId, ImmutableArray<ContentPart> Content) : AgentEvent;
public sealed record TurnInterruptRequested(Guid TurnId) : AgentEvent;
public sealed record ModelRequestPrepared(ModelRequest Request) : AgentEvent;
public sealed record ModelResponseRecorded(Guid RequestId, ModelResponse Response) : AgentEvent;
public sealed record ToolCallRegistered(Guid RequestId, Guid InvocationId, ModelToolCall Call) : AgentEvent;
public sealed record ToolInvocationValidated(ToolInvocation Invocation) : AgentEvent;
public sealed record ToolPolicyEvaluated(Guid InvocationId, PolicyDecision Decision) : AgentEvent;
public sealed record ApprovalRequested(ApprovalBinding Binding) : AgentEvent;
public sealed record ApprovalResolved(Guid ApprovalId, Guid InvocationId, ApprovalDecision Decision) : AgentEvent;
public sealed record ApprovalInvalidated(Guid ApprovalId, Guid InvocationId, AgentError Error) : AgentEvent;
public sealed record ToolInvocationPrepared(ToolInvocation Invocation, Guid? ApprovalId) : AgentEvent;
public sealed record ToolCompleted(Guid RequestId, ToolResult Result) : AgentEvent;
public sealed record TurnCompleted(Guid TurnId, TurnStatus Status, CompletionReason Reason,
    AgentError? Error, int ModelCalls, int ToolCalls, long? TotalTokens) : AgentEvent;
public sealed record SessionClosing : AgentEvent;
public sealed record SessionClosed(ShutdownResult Result) : AgentEvent;
public sealed record AgentEventEnvelope(SchemaVersion SchemaVersion, Guid SessionId, Guid? TurnId,
    long Sequence, Guid EventId, Guid? CorrelationId, DateTimeOffset Timestamp, AgentEvent Payload);
public abstract record NotificationPayload;
public sealed record CommittedFact(AgentEventEnvelope Event) : NotificationPayload;
public sealed record TextDelta(Guid TurnId, Guid RequestId, string Text) : NotificationPayload;
public sealed record EphemeralLoss : NotificationPayload;
public sealed record AgentNotification(ProtocolVersion ProtocolVersion, Guid SessionId,
    NotificationPayload Payload);

public enum CommitStatus { Committed, NotCommitted, Conflict, Unknown }
public sealed record SessionCommit(Guid SessionId, Guid CommitId, Guid? TurnId,
    long TurnGeneration, long ExpectedVersion, long ExpectedSequence,
    ImmutableArray<AgentEventEnvelope> Events, CommandRecord? Command);
public sealed record CommitResult(Guid SessionId, Guid CommitId, CommitStatus Status,
    long? Version, long? LastSequence, AgentError? Error);
public sealed record SessionRead(Guid SessionId, long Version, long LastSequence,
    ImmutableArray<AgentEventEnvelope> Journal, ImmutableArray<CommandRecord> Commands);
public interface ISessionStore
{
    ValueTask<SessionRead?> ReadAsync(Guid sessionId, CancellationToken cancellationToken);
    ValueTask<CommitResult> CommitAsync(SessionCommit commit, CancellationToken cancellationToken);
    ValueTask<CommitResult> ResolveCommitAsync(Guid sessionId, Guid commitId,
        CancellationToken cancellationToken);
}
