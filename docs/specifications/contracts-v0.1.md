# Public Contract Specification v0.1

**Status:** M0 catalog retained; **M2 exact implementation specification accepted; T002 v0.1 Accepted / Completed** (§6; [independent specification review](../review/t002-spec-review.md), [independent implementation acceptance](../review/t002-impl-review.md); implementation merged into `main` in PR #11 on 2026-11-30 America/Los_Angeles), not generated source or stable public SDK API. C01–C07 observable behavioral requirements remain approved in [M0-B01](m0-contract-decisions-v0.1.md); publication contracts remain Draft; **T003 v0.1 Accepted / Completed** (§7; [independent specification review](../review/t003-spec-review.md), [independent implementation acceptance](../review/t003-impl-review.md); implementation merged into `main` in PR #14 on 2026-11-30 America/Los_Angeles), not a stable public SDK API.

## 1. Type catalog

| Contract | Required semantics | Notes |
| --- | --- | --- |
| `IAgentRuntime` | Create/open Session, inject service set, honor lifecycle | C01 Accepted: exclusive controller per SessionId within one Runtime; second OpenSession returns `SessionAlreadyOpen` |
| `IAgentSession` | Stable `SessionId`; submit command; subscribe; dispose | C01+C06 Accepted: exclusive control per Runtime; Dispose defaults to Cancel + Bounded Cleanup and releases ownership only when safely stopped; independent subscriptions have no control ownership |
| `AgentCommand` | Version, stable `CommandId`, `SessionId`, typed payload | C02 Accepted: `(SessionId, CommandId)` is the dedup key; same canonical payload replays original durable receipt, different payload conflicts |
| `CommandReceipt` | Accepted/rejected, status, correlation/Turn ID if available | C02 Accepted: persist original Accepted or deterministic Rejected outcome incl. Busy; same-ID retry never reevaluates; commit uncertainty not a confirmed receipt |
| `AgentNotification` | Typed durable fact delivery or ephemeral stream item, per-subscription | C03 Accepted: independent broadcast, per-subscriber bounded buffer, explicit overflow; ephemeral deltas may coalesce/drop with loss signaling and have no durable Sequence |
| `AgentEventEnvelope` | SchemaVersion, SessionId, TurnId?, Sequence, EventId, CorrelationId?, timestamp, event | C03 Accepted: publish only committed facts; monotonic per-Session Sequence; retained journal supports gap-free replay-to-live |
| `IAgentModelClient` | Stream normalized model responses; cancellation; declared capabilities | Model provider implementation injected |
| `ModelRequest` | Immutable messages, tools, provider options, budgets | Preserve multimodal and provider extensions |
| `ModelEvent` | Text/ToolCall fragments, completion, usage/error | Incomplete ToolCall never runnable |
| `IAgentTool` | Definition + execute request → typed result | Does **not** authorize itself; runtime-mediated invocations always traverse ADR-0006 mandatory policy/approval gates |
| `ToolDefinition` | Stable tool name, schema, capabilities, version | Metadata is not proof of safety |
| `ToolInvocation` | Stable runtime InvocationId, model ToolCallId, CallIndex, tool ID/version, validated canonical args, resolved scope, origin | C05 Accepted: one logical invocation identity survives recovery; cannot regenerate identity to bypass uncertain/rejected states |
| `ToolResult` | Status, normalized content, error, truncation, side-effect state | C05 Accepted: Succeeded/Failed/Rejected/Cancelled/Unknown are distinct; Unknown external effects are not blindly retried |
| `IPolicyEvaluator` | Mandatory Policy verdict Allow/Deny/Ask with explicit reason | ADR-0006 Accepted: fail closed on unknown scope, denied/failed policy or invalid approval; cannot be skipped/reordered |
| `IContextContributor` | Contribute prioritized context parts into builder | ADR-0004: typed stage-specific contract, no mutation of Session history; ordering/error policy TBD |
| `ISessionStore` | Append/replay durable facts, expected Sequence/version, atomic transition commit and optional versioned snapshots | ADR-0005 + C04 Accepted: SQLite is default local adapter; store executes Actor-prepared requests, sends correlated commit results; cannot decide Session transitions |

**ADR-0004 approved architecture constraints:** Core fixes execution phase boundaries, lifecycle and mandatory checkpoints; standard Context, Model, Tool and Event/Observability components are registered by explicit DI contracts. No universal `IMiddleware` or all-powerful Hook may wrap the Agent Loop. Telemetry observers may fail independently without hiding critical Journal failures. Public interfaces, DI lifetimes, ordering and error policies remain unapproved implementation details.

**ADR-0005 accepted storage constraints:** `SharpHarness.Core` must remain SQLite-independent. Default first production-grade local adapter is `Microsoft.Data.Sqlite` using SQLite `journal_mode=WAL` and `synchronous=FULL`. Journal is append-only durable facts; optional Snapshots are coherent derived state with applied Sequence. Journal, version counter, command deduplication and related state/index updates must have documented atomicity. External tool actions are never part of an SQLite transaction; missing trustworthy terminal facts after possible execution imply `Unknown` and no blind retry. Table structure, connection policy, busy timeout, event-retention/compaction and precise transactional API remain pending detailed contract review.

**ADR-0006 accepted security constraints:** Every runtime-mediated ToolInvocation requires registered tool resolution, argument/schema validation, effective resource scope, Policy Allow/Deny/Ask, bound Approval for Ask, successful SQLite journal intent commit before possible side effects, and controlled execution. Deny/invalid/unknown/missing approvals fail closed without Executor dispatch. Approval correlates exact Session, Turn, InvocationId, tool identity/version, canonical arguments, resolved scope, capability class and expiry; exact DTOs and scope canonicalization remain to be designed. Policy/Approval are **not** an OS Sandbox; malicious in-process code can bypass the managed runtime entirely and is outside the claimed protection boundary. CLI default permission matrix is not yet approved.

**C06 Accepted (2026-10-21):** disposing an owning Session handle MUST stop accepting normal Commands/new tool dispatch, request active Turn cancellation, then attempt **bounded** cleanup, never implicit Detach or unbounded waiting. The observable result distinguishes safe `Closed`, safe-to-release `ClosedWithUnknownEffects` (no live controlled execution, historical effects still Unknown) and `ShutdownIncomplete` (potential ongoing work / unverified cleanup, no uncoordinated reopening). On incomplete shutdown, retain/quarantine exclusive control and require explicit recovery/termination coordination before reopening. A completed historical Unknown is not itself reason to quarantine after liveness is verified stopped. Subscription cancellation is independent, as is `InterruptTurn` which does not dispose the Session. Shutdown outcome names, timeouts and quarantine/OS process coordination APIs remain Draft.

**C05 Accepted (2026-10-20):** Each runtime-mediated tool action owns stable `InvocationId` distinct from model `ToolCallId`; each requested permission uses an `ApprovalId` tied to `SessionId`, `TurnId`, InvocationId, tool identity/version, canonical argument fingerprint, effective resolved resource scope, capabilities/permissions and expiry. Approval changes, duplicate/late/expired decisions and post-cancellation replies MUST fail closed unless safely returning the same original idempotent result. A successful approval does not bypass C04 actor state revalidation or the durable SQLite intent barrier. Tool status distinguishes Succeeded, Failed, Rejected, Cancelled, Unknown, and uncertain external side effects MUST NOT be automatically rerun. CLI default permission grants, task-wide authorizations, path canonicalization/TOCTOU and native sandbox remain deferred to M3, not approved here.

**C04 Accepted (2026-10-20):** Session Actor exclusively decides mutable state transitions and assigns durable Sequence; storage operations may execute on a genuinely separate I/O execution context but MUST return correlated results through Actor serialization. Journal/Sequence/version, command receipts and derived indexes of one logical transition commit atomically with expected-version conflict detection. Side-effect Tool execution requires confirmed pre-dispatch intent commit **and** Actor revalidation of live Turn/Invocation generation, cancellation and authorization status immediately before dispatch; a late commit success after Interrupt cannot start an undispatched tool. Failed or uncertain commit/acknowledgement prevents dispatch. Late/duplicate storage callbacks cannot mutate terminated/superseded Turn state. Commit success does not imply Tool dispatch; a side effect that may have occurred with no trustworthy terminal fact remains Unknown and is not replayed. Storage I/O cannot block command/approval/interrupt responsiveness. Worker scheduling, event taxonomy, SQLite DDL and public signatures remain detailed contracts.

**C03 Accepted (2026-10-20):** subscribers select `FromBeginning`, exclusive `AfterSequence(n)` or `LiveOnly`. Replay-to-live delivery of retained, committed durable facts MUST be gap-free per Session; reconnect may cause duplicate delivery and clients deduplicate by `(SessionId, Sequence)` or `EventId`. Each observer receives independent broadcast with bounded buffering. On durable overrun, explicitly terminate/disconnect that subscription so the client can resubscribe using its *last actually processed* Sequence; never block the Actor or silently drop durable facts. Ephemeral deltas have no durable Sequence and may be combined/dropped with observable loss signaling. Unavailable/compacted history must yield an explicit cursor/history error, not a false replay guarantee. Specific API method signatures and error types remain Draft.

**C02 Accepted (2026-10-20):** production-capable stores MUST atomically retain a command's valid `(SessionId, CommandId)` identity, canonical typed-payload fingerprint, original Accepted or deterministically Rejected receipt (including Busy), and associated state/facts. Same ID/payload returns the original receipt without rerunning; same ID/different payload yields `DuplicateCommandConflict` without modifying original decision. Records survive restarts for the retained Session; no silent TTL-based expiry. If store failure or uncertain commit prevents confirmation, the Runtime MUST NOT fabricate a successful receipt or claim reliable rejection; retry with the same CommandId reconciles the committed result before further action. Invalid/missing command identity and unavailable storage are not assumed to produce persisted rejection records. Exact serialization, fingerprint algorithm, transaction API, and error type names remain for signature/implementation review.

**C01 Accepted (2026-10-20):** one Runtime MAY own many Sessions concurrently, but at most one controlling `IAgentSession` handle/Actor per SessionId. Another same-Runtime `OpenSession` MUST return `SessionAlreadyOpen` rather than reuse or create a competing actor. Multiple independent read-only event subscriptions are allowed and do not acquire Session control ownership. Reopening after ownership is properly released is permitted subject to C06 final disposal rules. This local-Runtime guarantee does NOT imply a working cross-process/distributed lock. Public signatures and exact observation handle types remain Draft.

## 2. Required result and state semantics

- `TurnStatus`: Queued, Running, AwaitingApproval, Completed, Failed, Interrupted; statuses terminal after Completed/Failed/Interrupted.
- `StepKind`: ContextBuild, ModelInvocation, ToolInvocation, ContextCompaction, Verification.
- `ToolResult.Status`: Succeeded, Failed, Rejected, Cancelled, Unknown. Unknown = possible side effect not reconciled.
- Model errors classified as Authentication, RateLimit, Transient, Protocol, UnsupportedCapability, Cancelled, Unknown.
- Completion reasons must distinguish natural stop, budget exceeded, user interrupted, fatal infrastructure failure.

## 3. Cancellation and threading

`SubmitAsync` cancellation only cancels the acceptance wait; after acceptance the Turn continues until completed or explicitly interrupted. `InterruptTurn` cancels running Turn. `SubscribeAsync` cancellation stops that subscriber only, not the Session or other subscribers. Durable facts are replayable when a durable store is enabled; ephemeral deltas may be lost across disconnect. `DisposeAsync` **C06 Accepted**: default Cancel + Bounded Cleanup, stop new Commands/tool dispatch, terminate active Turn and controlled resources as far as verifiable. Only release Session ownership after safe stop; report `ShutdownIncomplete` and quarantine on unverified running operations or unsafe release. If work has ended but historical side effects remain uncertain, report/retain `Unknown` while permitting safe ownership release. No implicit Detach. Exact result/error DTO and timeout remain a separate detailed API review.

Actor owns mutable Session state; asynchronous model/tool tasks return internal messages. Each Session allows only one active Turn; a second `StartTurn` returns `Busy` rather than queueing or mutating the running Turn (ADR-0002). Client listeners cannot mutate internal state by accessing Event objects. Payloads treated as immutable snapshots.

**C07 Accepted (2026-10-21):** `ProtocolVersion` (versioned Commands/Receipts/Notifications; documented Major/Minor compatibility), persistent Journal/Snapshot `SchemaVersion`, and SDK/NuGet package version are **independent**. Unsupported Major, unknown Command type, unrecognized durable Event semantics or any unknown security-sensitive field MUST fail closed. Only explicitly safe-to-ignore, nonsecurity optional extensions may be ignored; unsupported Snapshot may be rebuilt only from a complete compatible Journal. Machine-readable stable error codes and recovery guidance distinguish CommandReceipt, Turn Completion, ToolResult and Runtime/Storage failures. A replayable command transport request with the **same CommandId** is not authorization to repeat external side effects; Unknown cannot blindly retry. Public exact DTO signatures, Result/Exception mapping, serializers and migration mechanics remain Draft.

## 4. Serialization and compatibility

- Use explicit typed discriminators with versioning: `ProtocolVersion` for Commands/Receipts/Notifications and `SchemaVersion` for durable Events/Snapshots. Maintain separate SDK/NuGet versioning; unsupported protocol Major fails closed.
- Unknown Command and durable Event semantics must fail closed; unknown security-sensitive fields must never be silently ignored. Ordinary optional forward-compatible fields may be ignored/preserved only by an explicit, reviewed compatibility policy. Unsupported Snapshot may be rebuilt only when complete compatible Journal facts remain available.
- Time is `DateTimeOffset` UTC for machine records; public IDs opaque, not derived from paths.
- Tool name and JSON Schema are stable per invocation; argument JSON validation and effective scope resolution happen before Policy. Failed Policy or stale/invalid Approval cannot start Executor; an uncertain durable pre-execution commit also prevents tool dispatch.
- Secret fields, private prompts and internal reasoning must not leak into logs by default.

## 5. Contract review gates before coding

Decide final DTO types including C06 shutdown outcomes and quarantine/recovery API, JSON serializer strategy/AOT constraints, SQLite transaction boundaries/schema/constraints and verified WAL/FULL configuration, persistence consistency guarantees, event history replay API method signatures, cursor/history-unavailable error type and buffer-limit configuration (C03 semantics approved), command fingerprint serialization and storage-reconciliation algorithm (C02 behavior approved), notification backpressure, native runtime packaging, busy/backup/migration policy, precise `CommandReceipt` DTO/error taxonomy, extension metadata policy, DI registration/lifetimes, contributor ordering and stage-specific failure policies, detailed approval DTO, trusted-scope canonicalization/TOCTOU, default CLI permission matrix, Sandbox boundary disclosure, and exact protocol Minor compatibility/handshake, schema migration, source-generator strategy and SDK public version policy (C07 behavior approved). Every decision must be documented before public NuGet publication.
## M2 implementation specification (T002 v0.1)

**Status: Accepted / Completed (2026-11-30 America/Los_Angeles).** This section is the independently accepted exact M2 contract for [T002 v0.1](../tasks/T002-minimal-agent.md), not generated source or a stable public SDK API. Implementation was authorized within T002 scope after specification integration into main and independent reviewer verification of the integrated record; it has since been independently accepted and merged into main in PR #11. See [implementation acceptance](../review/t002-impl-review.md). M3 remains unapproved. This section governs the M2 signatures, DTOs, wire format and implementation choices; the accepted ADRs/C01–C07 remain superior. Sections 1–5 retain the M0 behavioral catalog and outstanding M3/publication obligations; candidate names or statements that exact signatures are Draft there describe the historical catalog, not alternative M2 signatures. Do not implement remaining catalog types merely because they appear there.

### 6.1 Scope, placement and construction

All declarations below belong to namespace `SharpHarness.Abstractions` in the existing net10.0 project, nullable enabled. The block is one compilation unit for review (may be split into files when implementing). Only BCL types; no new package, host framework, SQLite, provider SDK, service container, JSON Schema engine or OS adapter. Core implements these contracts and keeps Actor, mailbox, Turn loop, context builder, authorization coordinator, controlled executor, event hub and state reducer internal. A concrete Runtime construction entry point in Core is specified in §6.2. No public generic middleware, service locator, direct runtime-mediated executor entry point or mutable Session state.

Public names are accepted and implemented within T002 scope, not published as a stable SDK API. All settings are explicit, positive/finite where numeric bounds apply. Reject invalid settings/IDs/default ImmutableArray, null required values, overflow and impossible state combinations at ingress. Never assume a record constructor alone validates an untrusted object. Guid IDs must be nonempty, opaque; use independent IDs for Session, Command, Turn, ModelRequest, Invocation, Approval, Event and Commit. Provider ToolCallId is opaque ordinal string scoped to one model response, not runtime authority. Runtime IDs are generated once and persisted before relying on them; repeated delivery must use existing identity. CallIndex is zero-based, unique and contiguous per completed model response. All timestamps UTC DateTimeOffset, normalized to offset zero. Durations use TimeSpan.

### 6.2 Accepted public C# declarations

```csharp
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
```

Core construction signature (declaration, not a second implementation or an additional Abstractions dependency): public sealed `SharpHarness.Core.AgentRuntime : IAgentRuntime`, public constructor
`AgentRuntime(IAgentModelClient model, IToolRegistry tools, IToolValidator validator, IPolicyEvaluator policy, ISessionStore store, IEnumerable<IContextContributor> contributors, TimeProvider clock, RuntimeOptions options)`. Its public instance API is exactly IAgentRuntime; Session implementation is internal. No other public Core entry points required. No default service configuration; missing dependencies or invalid registrations fail construction. ContextCompaction/Verification enum values reserve architecture vocabulary only and have no M2 execution stage.

### 6.3 Composition / DI lifetimes and immutability

| Component | Lifetime / ownership |
| --- | --- |
| AgentRuntime | One per host composition; owns per-Session ownership registry, observation routing, Actor lifetimes; no static mutable state. Runtime is not itself a Session. |
| IAgentSession / Actor | Per successful create/open, one logical writer per SessionId per Runtime; not a container singleton. Actor owns an explicit per-Session resource scope (mailbox, observation registration, operation leases and cancellation sources) and per-Session commit ordering. This is a logical service/resource scope, not a dependency on a particular DI container; dispose Session-owned resources only after controlled operations stop. |
| IAgentModelClient, IToolRegistry, IToolValidator, IPolicyEvaluator, ISessionStore | Explicit host-supplied runtime-lifetime instances; must support concurrent independent Sessions. Fake Store may outlive Runtime and retain data for tests; never disposed by individual Sessions. |
| IAgentTool | One trusted instance per registration in immutable registry snapshot, runtime lifetime; must support concurrent Sessions (within each Turn sequential dispatch). No ambient Session or mutable global policy. |
| IContextContributor | Host-supplied runtime lifetime, ordered list captured once; thread-safe across Sessions. |
| TimeProvider / RuntimeOptions | Explicit runtime lifetime, fake clock in tests; monotonic elapsed time via TimeProvider timestamps, UTC for persisted expiry/timestamps. |
| Turn and worker operations | Owned by Actor per Turn/operation; linked cancellation and generation/correlation; no shared mutable state between workers. |
| Subscriptions | Per enumerator independent bounded delivery and cancellation; do not own Session control. |

Constructor injection without Microsoft.Extensions.DependencyInjection dependency. Host owns disposal of injected services/tools and must keep them alive until Runtime controlled operations stop; Runtime owns and disposes its own CTS, channels and tasks. Runtime.DisposeAsync closes all owned Sessions concurrently with bounded cleanup, prevents new opens, ends observation streams; any incomplete Session yields structured ShutdownIncomplete and retains quarantine in that Runtime (cannot be used after runtime disposal). Host must not instantiate a competing Runtime to evade quarantine; no cross-Runtime/process ownership guarantee.

Capture immutable DTOs at trust boundaries: copy collections into ImmutableArray; clone JsonElement (including provider options, schemas, extension data and arguments) away from disposed JsonDocument; copy binary input. Reject undefined JsonElement and default arrays. No caller/extension gets a mutable history or Actor state. Registry snapshot captures tool identity/definition and trusted class/capabilities once, rejects duplicate names or tool identities/versions, invalid schemas/capabilities. Host registration, not model/tool metadata, is trusted; revalidate captured registration identity before dispatch. Test host supplies synthetic implementations only. No raw reasoning, auth headers, credentials, secrets in fixtures, telemetry or diagnostics. No logging raw command/model/tool contents by default.

### 6.4 Commands, lifecycle and atomic storage

- Create reserves SessionId atomically within Runtime before asynchronous store access; creates SessionCreated in one expected-version=-1, expected-sequence=0 commit (first version 0, first event sequence 1). Already existing Session yields SessionAlreadyExists; Open missing SessionNotFound; same-Runtime second controlling create/open SessionAlreadyOpen, quarantined Session SessionQuarantined. Open validates committed journal and command index before admitting work. Observation via Runtime.SubscribeAsync does not reserve control. Release opening reservation only when no operation may still create/control the Session; uncertain creation/close stays reserved until safe resolution. No global lock across Session I/O.
- Only Actor mutates Session/Turn/approval/invocation state and assigns Sequence. Actor mailbox accepts bounded commands, internal completions and responsive cancellation/control; it must not await model/tool/store tasks inline. When normal command queue full, wait for capacity subject to submission cancellation (not Busy, which means active Turn); reserve a control lane or equivalent non-starving mechanism for Interrupt/ResolveApproval and internal completions. Control commands use same Actor serialization and dedup/commit rules. Mailbox must not drop internal completions; worker concurrency bounded by one pending store commit plus current governed operations per Session. Use independent I/O execution context even for blocking adapters. All state-changing results carry Session/Turn/generation/operation correlation; stale/duplicate messages cannot revive state. Actor also assigns a fresh internal Session ownership generation on each successful open; worker closures carry that generation along with CommitId and TurnGeneration, and invocation worker closures additionally carry invocation generation. These are internal routing identities, not replacements for stable persisted InvocationId. A stale completion from a prior Session handle cannot apply to a reopened Session.
- Admission checks valid identity and exact protocol/type before execution. For valid compatible commands, compute fingerprint (§6.9), look up original receipt **before** checking current Turn state. Identical ID/fingerprint returns original receipt unchanged; different fingerprint returns structured DuplicateCommandConflict (runtime exception, no replacement receipt). Same ID in flight joins same outcome; conflicting in-flight duplicate fails. Invalid identity/unrecognized protocol/type fails with structured runtime exception and no persisted receipt. Semantic rejections of valid commands (Busy, NoActiveTurn, TurnMismatch, stale/denied resolution as applicable, etc.) are stored atomically; Accepted means command admission, not Turn completion. No receipt on failed/unknown commit; throw StorageNotCommitted/StorageConflict/StorageUncertain with appropriate guidance. SubmitAsync token cancels caller admission/receipt wait only; once enqueued, command can still be admitted; retry same ID to reconcile. Never propagate that token as Turn cancellation.
- StartTurn: only idle and healthy Session, allocate TurnId, commit receipt + TurnStarted before model work. Turn transitions Queued → Running ↔ AwaitingApproval → exactly one Completed/Failed/Interrupted terminal. Active reservation begins on Actor's provisional admission to prevent two starts while commit pending. Busy rejects new StartTurn without queueing a second Turn or changing current one. SteerTurn matches active TurnId; commit receipt + TurnSteered and incorporate constraints in next context checkpoint only; already sent request remains unchanged. InterruptTurn matches active TurnId; commit receipt + TurnInterruptRequested and cancel active controlled operations. Immediately latch cancellation/dispatch prohibition on a valid interrupt when Actor processes it, even during pending commit; this safety latch is not itself a confirmed receipt. If interrupt commit fails the latch stays closed, fault/reconcile, no unauthorized restart. Approval command acceptance records Allow or Deny decision, not execution; Deny itself is a valid resolution, not a rejected command. Mismatched, expired or already resolved approval is deterministic rejection. All decisions serialized; exact repeated command follows C02.
- Store contract: ReadAsync returns a coherent committed image (full retained journal and command index), null only for known missing Session. M2 reads full history, no pagination/compaction/snapshots. CommitAsync atomically checks expected version AND last Sequence, appends events numbered consecutively (starting at 1), updates command record/index and advances version by one, even for receipt-only transitions. No partial writes or competing store decisions. Actor validates result correlation and exact expected resulting version/sequence before applying/publishing. Store must retain original commit outcomes by CommitId and make identical re-submission idempotent; same commit ID with different content is a conflict. Duplicate CommandId cannot overwrite original record. No TTL. Derived invocation/approval/state indexes are deterministic projections of journal, committed with corresponding facts if materialized by Fake Store; validate projection and journal/receipt consistency on Open.
- One in-flight state commit per Session; subsequent ordinary durable decisions await its outcome without blocking Actor mailbox. Actor can process control messages, set safety latches and enqueue their ordered transition decisions while storage is pending; no contradictory committed version/sequence speculation, no receipt before commit. Store exceptions, cancellation after start or mismatched ack are uncertain unless store can establish NotCommitted or Conflict. Unknown prevents dependent transitions/dispatch; freeze further ordinary work, preserve responsive cancellation/close. ResolveCommitAsync reports Committed or definite NotCommitted/Conflict only with authoritative proof the original operation cannot later change that outcome; Unknown otherwise. An absent record while commit may still complete is not proof of noncommit. Reconcile using same CommitId and coherent ReadAsync image before new admission; validate exact recorded payload/receipt/events. If confirmed committed, apply/publish once in sequence without resurrecting cancelled work; if definitely not committed, same CommandId can be evaluated only after reconciliation in current safe state (no previous committed decision). Conflict from unexpected other writer faults Session; never overwrite. Unresolved failures surface structured Runtime/Storage error, block new dispatch/admission, and may prevent durable terminal fact: do not fabricate terminal events. If a previously accepted Turn cannot reach a confirmed terminal fact due to unreconciled storage, terminate affected Session subscriptions with an out-of-band AgentRuntimeException carrying the storage error (not a droppable ephemeral item or synthetic durable fact); new subscriptions may replay verified facts, then surface the same fault while it remains unresolved. Submit/open/close likewise surface the relevant structured error/outcome. No automatic tool retry.
- Event facts are sufficient to recover retained history, command receipts, model messages, Turn state, tool IDs, approvals, intent and outcome. CorrelationId is causing CommandId or operation ID (request/invocation/approval/commit), nullable only if no causal operation; repeated IDs do not create duplicate events. Persist ToolCallRegistered for each normalized call before any resolution/validation and keep its InvocationId across all later facts. ToolInvocationPrepared is acknowledged pre-execution intent, not proof of actual dispatch. Missing trusted ToolCompleted after intent means potential execution; reconstruct Unknown conservatively, never rerun that InvocationId. A known undispatched cancellation can record Cancelled/None; never infer this solely from presence of intent. Missing terminal facts on restored incomplete Turns are reconciled to Failed/RuntimeError or Interrupted if a committed interrupt exists, after resolving pending storage and verifying no live controlled operation. Do not automatically resume model/tool dispatch in M2. Expire/invalidate unresolved approvals on recovery. Reopen simulation with same Fake Store allowed only after verified stopped operations; tests may construct retained incomplete journal and explicit no-live-work fixture. No crash/OS liveness proof, production takeover or unquarantine API in M2.

### 6.5 Event stream contract (C03)

SubscribeAsync returns a separate async enumerable; registration begins on enumeration, not method call. Runtime-level observer is read-only and can subscribe without opening a controller; use Runtime's per-Session observation coordinator synchronized with Actor registration/ownership changes. For closed/not currently owned Sessions, validate retained store image and coordinate future opens/publication with same local gate; never create a second state writer. Missing Session produces SessionNotFound. Session handle subscription delegates to that coordinator; subscriber lifetime is independent of control handle.

Actor/coordinator atomically captures last **acknowledged** committed sequence H and registers live subscriber; replay from consistent retained journal through H off Actor, with live committed facts after H buffered independently, then drain in order. A store read may see pending committed facts beyond H; do not replay them early. FromBeginning starts at sequence 1; AfterSequence(n) exclusive (n >= 0 and <= H); LiveOnly starts after H. For FromBeginning/LiveOnly AfterSequence must be null. Missing/unavailable retained range or invalid cursor raises HistoryUnavailable/InvalidCursor; never silently skip. In M2 complete retained history starts at 1, tests inject unavailable history. Reconnect can repeat facts, dedup by (SessionId, Sequence) or EventId; client retains last actually processed Sequence.

Per subscriber buffer capacity 1..MaxSubscriberBuffer. No Actor wait on observers. Durable overflow atomically disconnects that subscription with out-of-band structured SubscriptionOverflow (ResumeFromProcessedSequence); never silently drop a fact and pretend complete delivery, and do not rely on room in full queue for error signal. Clients must resubscribe from last processed cursor, not last enqueued. Ephemeral deltas are unsequenced, not persisted or replayed; may coalesce/drop on pressure. Emit EphemeralLoss out-of-band before next delivered ephemeral item or before normal end; if terminal durable overflow happens, disconnect error also means ephemeral completeness lost. Keep bounded pending loss flag, not unbounded marker queue. Cancellation/disposal ends only that enumerator, not Turn, Session, other subscribers or actor; runtime disposal may end all. Observer exceptions cannot change committed state. Critical store error is not best-effort observer failure. All delivery uses immutable notification payloads.

### 6.6 Context / model loop and budgets

1. At each safe model checkpoint, Actor captures immutable committed history and all committed active-Turn steer constraints in commit order; later steering does not erase earlier constraints implicitly. Build context outside Actor from fixed history plus contributors in order of descending Priority (tie: injection registration order then returned array order). Reject empty/duplicate SourceId within a contributor result; dedup across contributors by first SourceId in that order. Contributor failure stops Turn with RuntimeError; no implicit ignore. Contributions are untrusted data, placed in user-role data-only text/content with explicit source labeling, never System/Developer/ToolCall/ToolResult instructions. User Start/Steer accepts text/image and explicitly supported user extension only; no caller-supplied system/developer/tool roles. Existing committed conversation and steering are retained; no history truncation, compaction or removal of active constraints in M2. No implicit default system prompt/CLI profile. Reject unsupported content/capability rather than silently discard. Context contributors cannot access control/Store through Core.
2. ModelRequest captures Session/Turn/RequestId, complete message history (user, assistant and correlated tool responses), stable registry tool definitions, provider options, trustworthy input token count and remaining output allowance. It is immutable after construction. Persist ModelRequestPrepared before sending and ModelResponseRecorded when normalized complete; test-only fake data is safe for fixtures, no secrets or raw private reasoning. Request snapshot is not a logging permission. Tool messages carry ToolResultPart correlated by ToolCallId and InvocationId; multiple results appended in CallIndex order, exactly once. No partial UI delta becomes authoritative history.
3. Model capability support is tri-state; only Supported enables use of corresponding feature, Unknown is not permission. StreamAsync is the normalized provider boundary; no vendor assumptions. Require Streaming Supported for M2 client, Tools Supported for advertised registered tools, Vision Supported for images. ExtensionPart uses explicit type + opaque JSON; preserve without interpretation only for explicitly supported model data; M2 only Text/Image and typed ToolCall/ToolResult content runnable, unrecognized ExtensionPart fails UnsupportedCapability (never silently discard). No provider-specific private reasoning text or implicit credentials. ProviderOptions is opaque cloned JSON for model stage only, never interprets policy/authorization.
4. ModelTextDelta is ephemeral; ModelToolCallDelta fragments are never runnable. Adapter/fake assembles and validates complete calls and emits exactly one terminal ModelCompleted or ModelFailed, followed by end of stream. No completion, duplicate terminal, events after terminal, malformed/duplicate call IDs, invalid/gapped CallIndex, conflicting fragment assembly or truncated JSON fails ModelProtocol before dispatch. For fragmented calls, concatenate fragments by CallIndex in received order; final IDs/names/argument JSON must agree with full normalized call (canonical JSON equality). Interleave indexes freely; final complete calls sorted by index. A nonfragmented completed call is allowed. Bound accumulated UTF-8 serialized normalized stream events (including fragments and terminal response) by MaxModelResponseBytes, count bytes with checked arithmetic, and cancel/fail ModelProtocol on excess. Do not buffer unbounded fragment or text data. Validate complete stream before executing any call. ToolCalls finish requires at least one complete call; Stop requires no calls, and is the natural final response. Assistant message only; call parts cannot occur in other roles. Invalid complete arguments/tool identity/schema yield structured rejected result (or protocol error if malformed stream) and zero Executor invocations. ModelFailed or thrown transport exception maps to structured model error, no retry in M2 (429/transient/timeout classified, not silently looped).
5. Budget per Turn: positive limits on model dispatch count, tool call attempts (including denied/invalid recognized calls), total tokens and elapsed time. Time includes context, approval waits, store and operations, tracked monotonic with injected TimeProvider. Check cancellation, generation and remaining time at every checkpoint, before dispatch and on returned results; elapsed expiry stops new work. Tool and model each additionally bounded by respective configured timeout, min remaining Turn time. ModelCalls counts dispatched requests even on failure; ToolCalls counts registered attempts, including refusals; precheck remaining capacity for whole normalized call batch before registering/dispatching (if insufficient, terminate ToolCallLimit, no partial batch). After final natural response at exact limit may complete; next required call beyond limit ends Failed with specific reason. No automatic retries of any calls.
6. CountInputTokensAsync is trusted model-specific accounting in M2 (deterministic Fake count, not guessed tokenization). Missing/negative/overflow count fails UsageUnavailable/ModelProtocol before dispatch. Input must fit remaining total budget with at least one output token and declared MaxContextTokens if known; when context limit unknown, enforce explicit total budget and fail if context feasibility cannot be established by fake capabilities. Require fake client known positive MaxContextTokens. MaxOutputTokens = min(remaining total tokens minus input, context limit minus input). Require ModelUsage on successful completion, nonnegative values, reported input consistent with counted input, output <= allowance, checked cumulative input+output. Usage missing/inconsistent fails closed before another model/tool dispatch; excess tokens fails TokenLimit (or ContextLimit if context bound), no invented usage. TotalTokens nullable if usage not trustworthy; terminal records counts and exact limit/error. No real-provider cost/tokenization guarantees in M2. Do not exceed model/tool call caps even with repeated denied calls.
7. Natural stop yields Completed/NaturalStop; user interrupt or Session close yields Interrupted/UserInterrupted or SessionClosing; budget exhaustion yields Failed with exact limit and BudgetExceeded; nonrecoverable model/protocol/storage/runtime fault yields Failed with corresponding reason/error if terminal commit can be confirmed. Tool business failures/denials return normalized tool result to model and do not automatically fail Turn. Cancel/expiry races use Actor order: once terminal committed no state reversal; cancellation latch stops new dispatch even before its command receipt is confirmed. If storage is unavailable, report structured failure instead of pretending a durable TurnCompleted exists.

### 6.7 Mandatory managed tool path (ADR-0006, C04/C05)

- M2 dispatch is **unconditionally restricted to trusted host-registered SyntheticOnly tools in deterministic test composition**. Unknown/External execution class is rejected before dispatch regardless of policy Allow, approval or Fake Store success. No real filesystem, process, network, credential, Git, OS effects or workspace tools. Fake Store has no capability to enable production mutation; a successful simulated commit never substitutes for the production SQLite barrier. Synthetic outcomes may simulate side-effect uncertainty to test C05, not perform actual external effects. This is a test scope constraint, not a sandbox for malicious same-process code.
- Actor records stable call identity then controls fixed stage order: lookup captured registration by ordinal ToolName; validate JSON/schema/size and resolve actual scope/capabilities with trusted IToolValidator; Policy evaluate; exact bound Approval if Ask; commit ToolInvocationPrepared intent and await confirmed acknowledgement; Actor revalidate immediately before dispatch; controlled invocation of IAgentTool.ExecuteAsync; normalize and commit ToolCompleted before feeding model. All stages run as separately scheduled work when potentially blocking, return to Actor; no external service chooses state transitions. Executor is internal, no public shortcut. All synthetic dispatches require simulated intent commit, including read-only. Unknown tool, invalid validation, policy exceptions or unknown verdicts fail closed. No schema/scope/policy failure may be downgraded to Allow.
- Validation: M2 supports a deliberately small explicit JSON Schema subset for trusted fixtures: root object, properties with scalar types string/integer/number/boolean/null, required names, additionalProperties:false; nested object/array, references, formats or unknown keywords rejected (not ignored). Validate schema at registration, argument object at call, exact property types, required/extras, strict JSON duplicates/size. Tool names nonempty ordinal, identity/version fixed. Canonical args are cloned, validated original values (no coercion); ArgumentFingerprint per §6.9. ResourceScope values are nonempty ordinal pairs with Kind exactly "synthetic" and Resource an explicit fixture identifier; no paths/URLs, unknown scope invalid. Scope and capability sets nonempty, distinct, sorted ordinal, exact trusted registry capability subset; never inferred from model or tool metadata. IToolValidator returns one of Value/Error, not both; Core rechecks argument equality, identity, canonical form, scope/class and capability constraints independent of untrusted payloads; validator is trusted test-stage service, not arbitrary untrusted plugin. No M3 path canonicalization/TOCTOU policy here.
- Persist validated invocation and Policy verdict. Ask creates fresh ApprovalId and immutable ApprovalBinding from current invocation and expiry (clock.GetUtcNow + configured ApprovalTimeout, not later than Turn deadline; expire when either UTC expiry reached or monotonic elapsed limit reached). Persist ApprovalRequested before exposing request/accepting resolution; Turn AwaitingApproval. ResolveApproval echoes complete binding and decision, compares every field including exact sorted scope/capability sets, argument hash, identity/version, Session/Turn/Invocation/Approval IDs and expiry; no identity-only approval. Valid decision recorded through command receipt + ApprovalResolved atomically, Deny returns Rejected/None. Expiry/cancel/changed state yields ApprovalInvalidated and no dispatch; stale/conflicting decisions never authorize another invocation. A changed execution binding requires validation and fresh Policy/Approval; M2 rejects changed binding rather than automatically re-evaluating or creating a replacement InvocationId. New model call is distinct logical action, but after Unknown do not automatically ask model to repeat: end Turn Failed/RuntimeError with RequiresReconciliation, no further dispatch on that Turn.
- Confirm exact intent commit; immediately in Actor dispatch decision recheck generation/current invocation, live Turn, cancellation latch, registry/class, canonical args/scope/capabilities, approval binding and current expiry/deadline. No intervening ungoverned asynchronous step; if worker handoff, use Actor-owned revocable dispatch gate with atomic claim vs cancellation so undispatched work cannot start after processed interrupt/Closing. Late ack success after cancellation can publish historical committed facts but cannot start work. Failed, conflicting or uncertain intent blocks dispatch. Intent and result transactions never span actual execution.
- Controlled Executor passes immutable invocation, timeout and max bytes, propagates linked cancellation, tracks actual worker completion. Cancellation/timeout requests stop; not proof of stop. Result identity assigned by Actor; adapter cannot create different InvocationId/ToolCallId. Adapter must not return Rejected after dispatch; validate status/side-effect combinations, content and error. Succeeded = trustworthy completion; Failed = confirmed failure; Rejected = before dispatch; Cancelled = sufficiently known effect state; Unknown = possible effect without trusted completion. Unknown must carry SideEffectState.Unknown and RequiresReconciliation; other statuses may use None/Confirmed when justified, Rejected always None. For simulated uncertainty or invalid/untrusted post-dispatch result with uncertain effect evidence, classify Unknown, never silently Failed/Cancelled. Actual synthetic tools have no external effect; fixtures explicitly simulate confirmed or uncertain effects to verify classification and recovery. Truncate output before journal/model by UTF-8 serialized result-content/display byte budget (including metadata of retained content; preserve valid Unicode and complete typed parts, drop oversized non-text parts atomically and mark Truncated; do not truncate identifiers/status/error). If even empty content/display exceeds allowed content budget, emit empty content and null display plus Truncated; never output unbounded diagnostics. Result content only text/image/supported opaque data, no executable ToolCall/ToolResult nesting. ToolCompleted must be committed before result enters model history. When a Turn stops before dispatching remaining registered calls, record their known non-dispatch cancellation/rejection as applicable, subject to confirmed storage; registered calls without intent are never evidence of actual dispatch. No trustworthy terminal commit after possible effect → unresolved Unknown, no automatic repeat.
- No default CLI grants or task-wide approvals. Policy Deny/Ask/Allow is authorization only, not OS Sandbox; arbitrary malicious in-process code can bypass managed pipeline, so test registration is trusted. Never promise exactly-once effects, prompt-injection immunity or actual OS containment.

### 6.8 Cancellation and shutdown (C06)

Submit wait cancellation is separate from Turn cancellation; subscription cancellation separate from both. Interrupt latches no new dispatch, cancels current model/tool/approval/context workers and invalidates pending approvals; cleanup bounded by CleanupGracePeriod even if operation ignores cancellation. Store work already initiated must be reconciled, not simply discarded; do not equate timeout with no commit. If controlled work may still execute after grace, record interrupted/failed outcome only if supported by committed facts, keep Session unavailable for new Turn (SessionQuarantined) until close safely verifies stop; no concurrent new work. No unbounded wait on workers in Actor. Late completion cannot mutate an already committed terminal Turn or dispatch, but needed reconciliation may append separate truthful facts (e.g. unresolved tool result) without rewriting terminal state. If absence of effects cannot be proved, record Unknown.

CloseAsync atomically enters Closing, refuses new ordinary commands/dispatch (same already committed command receipt can be read only if safe; no new decision after closing), requests cancellation, attempts necessary committed closing/terminal facts and controlled-resource cleanup for configured grace. CloseAsync has no caller cancellation so caller cannot abandon ownership coordination. Concurrent/repeated calls share one close operation and its outcome. Return Closed if stopped and required persistence/ownership release verified; ClosedWithUnknownEffects if only historical Unknown remains and liveness and release verified; ShutdownIncomplete if live work/commit uncertainty/cleanup or release safety cannot be established by deadline. For incomplete close retain quarantined ownership; no new controlling handle, no automatic unquarantine in M2. A failed/uncertain closing commit cannot be treated as safe release. SessionClosed facts represent handle lifecycle, not deletion of Session; safe reopen preserves history. If store unavailable, structured shutdown result visible to caller even without confirmed SessionClosed fact; never publish uncommitted fact. DisposeAsync delegates to same CloseAsync, throws AgentRuntimeException(ShutdownIncomplete) for incomplete; safe outcomes do not throw and can be retrieved via same CloseAsync result, including ClosedWithUnknownEffects. No implicit Detach. Explicit recovery/OS termination coordination deferred M3; same Runtime never clears quarantine without separately approved protocol. Simulated historical Unknown with confirmed stopped work does not itself force quarantine.

### 6.9 Serialization, fingerprints and C07 errors

- ProtocolVersion current (1,0); SchemaVersion current (1,0), separate domains and independent of future package version. For M2 only exact supported versions accepted. No implicit minor compatibility/negotiation, extension or migration; future minor optional nonsecurity additions require separate reviewed policy. Unknown Major/Minor, Command/discriminator, enum, durable event schema or security-sensitive field fails closed; unsupported journal prevents Open/replay. No snapshot API or unsupported snapshot fallback in M2; production schema migration and snapshot verification remain M3.
- System.Text.Json reflection-based serializer for M2, no source generation or AOT claim. Explicit closed polymorphism map for abstract base records, stable discriminator property "$kind", exact case, no fallback/unknown derived type. Map below is normative (type names as written, not assembly-qualified names); when implementing use JsonDerivedType/JsonPolymorphic attributes or explicit DefaultJsonTypeInfoResolver registration with the same mapping. One shared configured codec for protocol and journal (version fields independently checked); never arbitrary type activation. camelCase properties, enums string using exact declared member names with integer values forbidden (check exact case; reject numeric or unknown names), UTF-8, no BOM, no comments/trailing commas; JsonUnmappedMemberHandling.Disallow for typed records, PropertyNameCaseInsensitive=false, RespectRequiredConstructorParameters=true, RespectNullableAnnotations=true, strict numbers, duplicate properties rejected recursively before typed deserialize. Null optional fields serialized explicitly; mandatory fields missing/null rejected, including value-type defaults that violate invariants. Explicitly check presence of every required typed field before deserialization (including both major and minor in version structs, even if a missing field would default to the supported value); STJ constructor options alone are insufficient. Opaque JSON in ExtensionPart/ProviderOptions not interpreted as typed commands or security fields; argument schema validated separately. No arbitrary JsonExtensionData swallowing unknown fields. Use standard JSON arrays for immutable collections, Guid lower-case D format, UTC DateTimeOffset round-trip ISO 8601 offset +00:00, TimeSpan invariant constant format. ImmutableArray<byte> wire representation JSON array of 0..255. Validate these formats on read, not just output. Discriminator and version validated before applying any semantics.
- Discriminators (case-sensitive, exact): CommandPayload = StartTurn, SteerTurn, InterruptTurn, ResolveApproval; ContentPart = TextPart, ImagePart, ExtensionPart, ToolCallPart, ToolResultPart; ModelEvent = ModelTextDelta, ModelToolCallDelta, ModelCompleted, ModelFailed; AgentEvent = SessionCreated, TurnStarted, TurnSteered, TurnInterruptRequested, ModelRequestPrepared, ModelResponseRecorded, ToolCallRegistered, ToolInvocationValidated, ToolPolicyEvaluated, ApprovalRequested, ApprovalResolved, ApprovalInvalidated, ToolInvocationPrepared, ToolCompleted, TurnCompleted, SessionClosing, SessionClosed; NotificationPayload = CommittedFact, TextDelta, EphemeralLoss. No polymorphism for service instances or Exception. Serialize typed payloads via their abstract base contract, not concrete-type shortcut that omits discriminator. Protocol/Schema fields are envelope data, not serializer assembly versions.
- Canonical fingerprint v1: serialize the typed command's ProtocolVersion and Payload (including "$kind", target TurnId, binding, budget and options) as object {"protocolVersion":...,"payload":...}; exclude SessionId/CommandId because they form dedup key. Normalize optional typed defaults to explicit null, canonical UTC/Guid/enum formats and sort semantically unordered scope/capability sets after validating canonical binding (noncanonical input rejected, not silently privilege-expanded). Canonical JSON recursively sorts object properties by ordinal decoded name, rejects duplicates including escaped-name aliases, preserves array order, uses JSON string escaping via System.Text.Json Utf8JsonWriter default encoder, emits no insignificant whitespace, booleans/null literal. Numbers in opaque JSON retain validated original JSON lexeme (1, 1.0 and 1e0 intentionally different; object ordering and whitespace equivalent); typed numeric values serialized invariantly. For numeric lexemes use validated raw JSON token, never double-roundtrip. No Unicode normalization, ordinal decoded strings; reject malformed Unicode. Enforce configured argument byte limit on original and canonical argument bytes; command ingress also bounded by host test fixture, no production untrusted transport. SHA-256 of canonical UTF-8 bytes, lowercase 64-char hex, prefix "sha256-v1:" stored in PayloadFingerprint and ArgumentFingerprint (same algorithm applied directly to validated argument object). Equality uses ordinal fingerprint comparison; no process-dependent record/GetHashCode, culture or object reference equality. Canonical form for commit idempotence is same algorithm over full typed SessionCommit including expected version/sequence, events and receipt. Test reordering/whitespace equivalence, changed payload/args, string/number distinctions, duplicate/unknown fields, round-trip of every discriminator and invalid protocol/schema/security fields.
- Result/error mapping: confirmed accepted/deterministically rejected CommandReceipt has Accepted with null Error or Rejected with stable AgentError; cannot change after Turn result. Invalid identity/incompatible wire/ownership/duplicate conflict/unconfirmed store/subscription errors use AgentRuntimeException with structured Error (caller wait cancellation uses OperationCanceledException, reconcile same command ID). Storage failures cannot manufacture a receipt. TurnCompleted has status/reason and error when applicable; ToolResult distinct status/effect semantics. ErrorCode names are stable for this proposed protocol, diagnostic optional sanitized human text (no parsing); use RecoveryGuidance.ResubmitSameCommandId only for uncertain command transport/commit after reconciliation; known Busy rejection requires SubmitNewCommand for genuinely new intent; overflow ResumeFromProcessedSequence; compatibility RequiresCompatibleVersion; unknown tool effects RequiresReconciliation; incomplete shutdown RequiresOperator. No generic Retryable bool; resubmission of same ID never grants re-execution of possible side effects. Error on unexpected worker exception mapped at appropriate layer, no raw stack/message/secrets in serialized diagnostic. Null/invalid enum combinations fail closed; no enum default fallback.

### 6.10 Explicit review decisions and deferred work

This accepted M2 specification selects Guid IDs, immutable records/arrays, strict version 1.0 for each independent wire domain, SHA-256 canonical typed payloads with lexical opaque numbers, structured runtime exceptions vs immutable receipts, explicit CloseAsync, full-history atomic store API, constructor DI, injected TimeProvider, sequential fake tools, no model retry/compaction, exact bounded budgets, strict synthetic scope and unconditional external-tool prohibition. These choices were accepted by the independent reviewer under T002-S01..S05, not merely by approval of M0 behavior or M2 scope. The [independent review record](../review/t002-spec-review.md) covers exact SHA `5d2d9c16e29188cd0aa11059481107a8c9b0b009`, 2026-11-30 (America/Los_Angeles), all five gates Pass, S02 compilation of the extracted declarations in a temporary net10.0 project (Nullable and TreatWarningsAsErrors; .NET SDK 10.0.404; 0 warnings / 0 errors), and the accepted RT-003 serial CallIndex ordering plus out-of-order normalization fixture interpretation (no parallel-tool execution claim). No required changes. Specification acceptance alone did not establish executable behavior; the separate [implementation acceptance record](../review/t002-impl-review.md) records the completed implementation serializer and runtime verification within T002 scope.

Deferred: real model adapters/usage negotiation, production schema validation breadth, production workspace scope/permission defaults and TOCTOU, SQLite implementation/DDL/WAL-FULL/locking/retention/migration/backup/snapshot/native deployment, production recovery/unquarantine and OS process-tree handling, CLI/profile, SDK publication and binary compatibility, Native AOT/source-generation, real project tests. No production behavior waived. Do not change accepted ADRs/C01–C07 to fit this proposal.

## M3 implementation specification (T003 v0.1)

**Status: Accepted / Completed (2026-11-30 America/Los_Angeles).** This section is the exact accepted M3 contract for [T003 v0.1](../tasks/T003-coding-agent-alpha.md), independently reviewed as a specification at SHA `741e970b7739972f4ba9560f2d84e0a1b03e90cc` ([specification review](../review/t003-spec-review.md)) and independently accepted as implemented at SHA `b8ec1cb79698fd5b2fac12a07886a0632deb361e` ([implementation acceptance](../review/t003-impl-review.md)); implementation merged into `main` in PR #14, Merge Commit `5b1acd85825154f258c2953871f921aef373e32f`. It is not generated source and not a stable public SDK API.

### 7.1 Scope, placement and construction

All declarations in §7.2 belong to namespace `SharpHarness.Abstractions` in the existing net10.0 Abstractions project, nullable enabled, BCL types only. The §7 block is an additional compilation unit that must compile *together with* the accepted §6 declarations (T003-S02). It must not redeclare or modify any §6 type, member, enum value or constructor. No `Microsoft.Data.Sqlite`, provider SDK, host framework, service container, JSON Schema engine or OS adapter type appears in this declaration block. Infrastructure, Coding, Tools and Cli implement these contracts; Core may consume Abstractions types only, including `IVerifiedDurableStore` as a typed eligibility check on the already injected `ISessionStore`.

The accepted Core construction signature in §6 is unchanged: `SharpHarness.Core.AgentRuntime` public constructor `AgentRuntime(IAgentModelClient model, IToolRegistry tools, IToolValidator validator, IPolicyEvaluator policy, ISessionStore store, IEnumerable<IContextContributor> contributors, TimeProvider clock, RuntimeOptions options)`. Cli and test hosts supply production implementations of those parameters. No additional public Core constructor is required. No service locator, no universal middleware, no default service configuration that silently enables External tools.

`ISessionStore` remains the full-history Actor/store API from §6. `ReadAsync` must still return a coherent committed image (complete retained journal and command index) or null for a known missing Session. Snapshots are optional derived caches added beside that API; they must not become a competing source of truth and must not require changing `ISessionStore`. Production durability, snapshot, backup and schema operations are exposed on `IVerifiedDurableStore` and `ISqliteSessionStore` only. Fake Store used by accepted M2 tests must not implement these interfaces.

Current store schema version is `SqliteStoreSchemaVersion(1)`. Current event `SchemaVersion` and `ProtocolVersion` remain `(1,0)` as in §6.9. This section adds no new `AgentEvent`, `CommandPayload`, `ContentPart`, `ModelEvent` or `NotificationPayload` discriminators and does not add `ErrorCode` or `RecoveryGuidance` values. Implementations must reuse existing codes: `IncompatibleSchema` and `RequiresCompatibleVersion` for store/event/snapshot schema or digest failure; `StorageUnavailable` / `StorageNotCommitted` / `StorageConflict` / `StorageUncertain` for SQLite I/O, lock and commit outcomes; `ScopeUnresolved`, `ApprovalMismatch`, `InvalidToolArguments` and `PolicyDenied` for workspace/authorization failures; `ExternalExecutionNotSupported` when External dispatch is requested without a verified durable store; `ToolTimeout`, `ToolFailure`, `Cancelled` and `ShutdownIncomplete` / `RequiresOperator` / `RequiresReconciliation` as in §6.9.

### 7.2 Additive public C# declarations

```csharp
#nullable enable
using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace SharpHarness.Abstractions;

public static class ResourceScopeKinds
{
    public const string Synthetic = "synthetic";
    public const string Workspace = "workspace";
}

public static class CodingCapabilities
{
    public const string WorkspaceRead = "workspace.read";
    public const string WorkspaceWrite = "workspace.write";
    public const string ShellExecute = "shell.execute";
    public const string GitStatus = "git.status";
    public const string WorkspaceOutside = "workspace.outside";
    public const string Network = "network";
    public const string Credentials = "credentials";
    public const string GitDestructive = "git.destructive";
}

public sealed record CapabilityGrant(string Capability, PolicyVerdict DefaultVerdict);

public sealed record WorkspaceOptions(string RootPath);

public sealed record CodingAuthorizationOptions(
    bool PermissionApprovalRequired,
    ImmutableArray<CapabilityGrant> Grants);

public sealed record DurableStoreVerification(
    bool WalEnabled,
    bool SynchronousFull,
    bool ForeignKeysOn,
    string DatabasePath,
    string NativeProviderDescription);

public interface IVerifiedDurableStore : ISessionStore
{
    ValueTask<DurableStoreVerification> VerifyDurabilityAsync(CancellationToken cancellationToken);
}

public readonly record struct SqliteStoreSchemaVersion(int Value);

public sealed record SqliteSessionStoreOptions(
    string DatabasePath,
    TimeSpan BusyTimeout,
    bool CreateIfMissing);

public sealed record SessionSnapshot(
    SchemaVersion EventSchemaVersion,
    SqliteStoreSchemaVersion StoreSchemaVersion,
    Guid SessionId,
    long AppliedVersion,
    long AppliedSequence,
    string JournalPrefixDigest,
    ImmutableArray<AgentEventEnvelope> JournalPrefix,
    ImmutableArray<CommandRecord> Commands,
    DateTimeOffset CreatedAt);

public interface ISqliteSessionStore : IVerifiedDurableStore, IAsyncDisposable
{
    SqliteStoreSchemaVersion StoreSchemaVersion { get; }
    ValueTask<SessionSnapshot> WriteSnapshotAsync(Guid sessionId, CancellationToken cancellationToken);
    ValueTask<SessionSnapshot?> ReadLatestCompatibleSnapshotAsync(Guid sessionId, CancellationToken cancellationToken);
    ValueTask BackupAsync(string destinationDatabasePath, CancellationToken cancellationToken);
}

public static class CodingToolIds
{
    public const string ReadFile = "read_file";
    public const string ListFiles = "list_files";
    public const string Search = "search";
    public const string ApplyPatch = "apply_patch";
    public const string RunCommand = "run_command";
    public const string GitStatus = "git_status";
}

public sealed record ProcessTerminationLimits(TimeSpan GracePeriod, bool RequestProcessTreeTermination);
```

`SqliteSessionStore` is a public sealed Infrastructure type (declaration, not a second Abstractions dependency): `SharpHarness.Infrastructure.SqliteSessionStore : ISqliteSessionStore`, public constructor `SqliteSessionStore(SqliteSessionStoreOptions options, TimeProvider clock)`. Missing or invalid options (empty path, non-positive or infinite `BusyTimeout`) fail construction. The official `Microsoft.Data.Sqlite` package and its native assets are referenced only from Infrastructure; the exact package version is recorded in the implementation project and PR, not in this declaration block. Cli or the test host owns store lifetime and disposes it only after Runtime controlled operations stop, consistent with §6.3.

### 7.3 Composition, lifetimes and module placement

| Component | Assembly / lifetime / ownership |
| --- | --- |
| AgentRuntime / IAgentSession | Unchanged from §6.3. Core still has no storage-engine or Coding/Cli reference. |
| ISessionStore | Host-supplied runtime lifetime. Production CLI default is `SqliteSessionStore`. Fake Store remains test-only and must not implement `IVerifiedDurableStore`. The store may outlive a Session and is never disposed by an individual Session. |
| IVerifiedDurableStore / ISqliteSessionStore | Implemented only in Infrastructure. Runtime-lifetime, supports concurrent independent Sessions with SQLite serializing writers. `VerifyDurabilityAsync` must be successfully completed (WAL enabled and FULL synchronous verified) before any External dispatch using that store instance. |
| IToolRegistry / IAgentTool | `SharpHarness.Tools` may provide a generic immutable registry builder. Coding tools are registered as `ToolExecutionClass.External` with an explicit trusted capability set. Registry snapshot is immutable at Runtime construction. |
| IToolValidator / IPolicyEvaluator / WorkspaceOptions / CodingAuthorizationOptions | Coding (or test doubles) supplies trusted implementations at host composition. Validator performs schema, path and scope resolution; Core still independently rechecks argument equality, identity, canonical form, scope/class and capability constraints, and must invoke trusted re-resolution after approval and immediately before External dispatch. |
| SharpHarness.Cli | Composition root and CLI. Manual explicit constructor injection is required; Microsoft.Extensions.DependencyInjection is not required and must not appear in Core. TUI is out of T003 required scope. |
| SharpHarness.Models | Not implemented in T003; Fake Model remains the blocking default. |

Host-constructed first-version CLI option defaults (not Abstractions record fields; implemented in Cli) are specified in §7.7. Numeric bounds remain explicit, positive and finite. `WorkspaceOptions.RootPath` is required, non-empty, and must name an existing directory at construction. `SqliteSessionStoreOptions.DatabasePath` is required, non-empty, and must be a local filesystem path; network-URI or multi-host WAL sharing is rejected. `CreateIfMissing` may be true for a new CLI database. Default `BusyTimeout` is 5 seconds, overridable to any positive finite value; infinite or zero timeouts are invalid.

### 7.4 SQLite adapter, schema, locking, backup and snapshots

On every open and on every writing connection, the adapter must execute and **verify** `PRAGMA journal_mode=WAL` (the returned mode is WAL) and `PRAGMA synchronous=FULL` (the setting is actually FULL). `PRAGMA foreign_keys=ON` is required for this schema and must be verified on connections that use it. WAL+NORMAL, unverified pragmas, or a silent fallback do not satisfy ADR-0005. `VerifyDurabilityAsync` reports the observed values, the database path, and a description of the loaded native provider sufficient to diagnose a missing native binary. SQLite WAL is not the Agent Journal. `Microsoft.Data.Sqlite` asynchronous methods are not non-blocking disk I/O; the store must run I/O off the Actor mailbox, with short bounded transactions, as required by C04 and §6.4.

Store schema v1 tables (logical contract; SQL identifiers may be snake_case as written here):

- `store_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)` including `store_schema_version = 1`.
- `sessions(session_id TEXT PRIMARY KEY, version INTEGER NOT NULL, last_sequence INTEGER NOT NULL, created_utc TEXT NOT NULL)`.
- `journal(session_id TEXT NOT NULL, sequence INTEGER NOT NULL, event_id TEXT NOT NULL, schema_major INTEGER NOT NULL, schema_minor INTEGER NOT NULL, turn_id TEXT NULL, correlation_id TEXT NULL, timestamp_utc TEXT NOT NULL, payload_json TEXT NOT NULL, PRIMARY KEY(session_id, sequence), UNIQUE(session_id, event_id), FOREIGN KEY(session_id) REFERENCES sessions(session_id))`.
- `commands(session_id TEXT NOT NULL, command_id TEXT NOT NULL, payload_fingerprint TEXT NOT NULL, receipt_json TEXT NOT NULL, PRIMARY KEY(session_id, command_id), FOREIGN KEY(session_id) REFERENCES sessions(session_id))`.
- `commits(session_id TEXT NOT NULL, commit_id TEXT NOT NULL, status TEXT NOT NULL, version INTEGER NULL, last_sequence INTEGER NULL, canonical_fingerprint TEXT NOT NULL, result_json TEXT NOT NULL, PRIMARY KEY(session_id, commit_id), FOREIGN KEY(session_id) REFERENCES sessions(session_id))`.
- `snapshots(session_id TEXT NOT NULL, applied_sequence INTEGER NOT NULL, applied_version INTEGER NOT NULL, event_schema_major INTEGER NOT NULL, event_schema_minor INTEGER NOT NULL, store_schema_version INTEGER NOT NULL, journal_prefix_digest TEXT NOT NULL, payload_json TEXT NOT NULL, created_utc TEXT NOT NULL, PRIMARY KEY(session_id, applied_sequence), FOREIGN KEY(session_id) REFERENCES sessions(session_id))`.

Identifiers and JSON payloads use the §6.9 codec (Guid lower-case D format, UTC timestamps, closed `$kind` maps, fail-closed unknown security fields). `CommitAsync` remains one atomic SQLite transaction for the session row version/sequence advance, appended journal rows, command record if present, and commit-outcome row, with expected-version and expected-sequence checks as in §6.4. Same `CommitId` with identical canonical fingerprint is idempotent; a different fingerprint is `Conflict`. Duplicate `CommandId` cannot overwrite the original record. Snapshot writes are a **separate** transaction that records a cache of already committed state; they must not invent journal facts or advance the session version. Journal retention in T003 is **full history**; journal compaction or deletion is out of scope.

`ReadAsync` must: verify store schema and durability pragmas; return null only for a known missing session; attempt the latest compatible snapshot; verify `JournalPrefixDigest` against the canonical SHA-256 (`sha256-v1:` prefix, same algorithm family as §6.9 applied to the canonical serialization of journal facts 1..AppliedSequence); if the snapshot is missing, incompatible, or the digest or prefix does not match, rebuild from the complete compatible journal; if the journal is incomplete or incompatible so that neither a verified snapshot nor a complete compatible journal can reconstruct the session, fail closed with `IncompatibleSchema` / `RequiresCompatibleVersion` (or `StorageUnavailable` for detected corruption) and do not invent facts. Successful reconstruction must equal a full-journal `SessionRead` and preserve monotonic sequence (RT-015). Incompatible snapshots are never silently applied (CT-030, RT-055 snapshot portion). Unsupported newer store schema, unknown event schema in retained facts, and unknown security-sensitive fields remain fail-closed as in C07 / §6.9. v1 defines no upgrade from a prior store schema; opening a newer or unknown `store_schema_version` fails closed.

Default WAL databases are local. One process holds writer ownership of a given database file (SQLite locking plus a long-lived write connection or equivalent exclusive reserved lock). Multiple Sessions may be concurrent inside that process; SQLite still serializes write transactions. A second process that cannot acquire the writer lock fails with `StorageUnavailable` and must not pretend to share control. This is not a distributed lock and is not a cross-host mutex; do not recommend network-filesystem sharing. After the holding process exits, the OS releases the lock; WAL recovery may run; a new process may open the file.

`BackupAsync` must use SQLite's consistent backup facility (online backup API or `VACUUM INTO` to the destination path) and must not be implemented as a naive copy of a live `.db` while connections are open. Restore is performed by opening the backup file as `DatabasePath` of a new store instance. Copying a live database file and calling it a backup is a test failure. Connection/transaction failures, busy timeout expiry, and disk errors must be observable as structured storage errors. Bounded busy handling must not spin unbounded or block the Actor mailbox.

Native SQLite assets must load on ubuntu-latest, windows-latest and macos-latest in the existing CI, with a real write, read and process-restart against a temporary database file (RT-031). Native AOT is not required.

### 7.5 Recovery, restart, process liveness and the dispatch gate

Side-effect capable tools, and in T003 every managed Coding tool including reads, require a confirmed durable `ToolInvocationPrepared` (or the equivalent intent fact already defined in §6) on the SQLite store before Executor start. Failed or `Unknown` commit results fail closed and must not start an External executor (RT-013, RT-034, C04). Intent is not proof of dispatch. Uncertain commit is not auto-retried as a new side effect; `ResolveCommitAsync` follows §6.4.

If a tool may have executed and no trustworthy terminal fact exists, restore the invocation as `Unknown` with `SideEffectState.Unknown` and `RequiresReconciliation`, using the stable `InvocationId`; do not automatically rerun it (RT-014, C05). A known undispatched cancellation may record `Cancelled` with `SideEffectState.None` only when absence of start can be proved; never infer that solely from the presence of intent. Missing terminal facts on incomplete Turns are reconciled as in §6.4 after resolving pending storage and verifying no live controlled operation. Do not automatically resume model or tool dispatch of an Unknown invocation after restart. Unresolved approvals are expired or invalidated on recovery.

Same-Runtime in-memory quarantine remains as in §6.8: this Runtime never auto-clears quarantine. The M3 recovery/OS coordination protocol is: after the previous process has exited, a **new** Runtime may open the same Session if the store writer lock can be acquired, the journal/schema are compatible, and recovery classification above is applied. If durable facts indicate `ShutdownIncomplete` or possible live external work, Open may proceed for reconciliation but must surface `RequiresReconciliation` / `RequiresOperator`, must not auto-dispatch residual invocations, and must not claim a complete cross-process liveness proof. Orphaned children that outlive the parent are a documented limitation; operator reconciliation is required. Historical `Unknown` with verified stopped work does not itself force quarantine (`ClosedWithUnknownEffects`). Conflict from an unexpected other writer still faults the Session; never overwrite.

The §6.7 Actor-owned revocable dispatch gate is mandatory for External tools: after Interrupt or Closing is processed, undispatched work cannot start, even if a later intent commit acknowledges; after dispatch, cancellation must request process-tree termination subject to §7.6; a late or duplicate storage acknowledgement after `CloseAsync` or a terminal Turn cannot start a tool or rewrite terminal state (RT-044, CT-019). Process-kill and abrupt-exit tests are required evidence; they are **not** hardware power-loss validation and must not be described as such. Absolute power-fail durability is not promised when the underlying device does not honor synchronicity.

`ToolExecutionClass.External` may be dispatched only when all of the following hold: the injected store is `IVerifiedDurableStore`; `VerifyDurabilityAsync` has succeeded with `WalEnabled` and `SynchronousFull`; the managed authorization path has passed; a confirmed durable intent commit has been acknowledged; and the Actor revalidation and dispatch gate allow start. Otherwise External dispatch fails closed (`ExternalExecutionNotSupported` or the applicable authorization/storage error). The M2 rule that Fake Store and SyntheticOnly test composition cannot enable production mutation remains in force. Existing M2 tests must keep passing.

### 7.6 Workspace scope, re-resolution, Coding tools and process trees

`ResourceScopeKinds.Synthetic` remains valid for M2-style fixtures. Production Coding tools use `ResourceScopeKinds.Workspace`. The `Resource` value is a canonical absolute path: fully qualified, with trailing directory separators trimmed except for a root path that requires one, ordinal comparison, UTC/ordinal and no locale-dependent case folding beyond the host filesystem's actual comparison when checking containment. `WorkspaceOptions.RootPath` is resolved at construction to an existing directory's canonical real path (the bound root); subsequent comparisons use that bound root.

Path resolution, fail closed:

1. Reject empty, null, embedded NUL, and invalid path characters; reject Windows device paths (`\\.\`, `\\?\` except as a verified canonical prefix the implementation fully understands and still subjects to containment checks). Do not accept a path that cannot be resolved.
2. Unrooted argument paths are resolved relative to the bound workspace root. Rooted paths are still required to fall under that root.
3. After lexical full-path normalization, a candidate is inside the workspace only if it equals the bound root or is under `root + directory separator`. Otherwise reject with `ScopeUnresolved`.
4. Symlinks: resolve existing intermediate and final components; if any resolved real path escapes the bound root, reject. For a not-yet-existing write target, resolve the longest existing prefix the same way and apply containment to the remaining lexical suffix; if escape cannot be ruled out, fail closed.
5. The reserved directory `.sharpharness` under the workspace root (CLI default database location) is not a legal `workspace.write` target and is not a legal `run_command` working directory; tools must not modify the session store files.

Post-approval dynamic re-resolution (T002 leftover, now required): after a valid Approval and again immediately before dispatch (Actor revalidation, no ungoverned gap that skips this check), the trusted `IToolValidator` re-resolves scope from the same canonical arguments and current filesystem reality. The resulting `ResourceScope` set must be an exact ordinal match (sorted as in §6) to both the `ToolInvocation.Scope` and the `ApprovalBinding.Scope`. Any change, expansion, or unresolved result fails closed (`ApprovalMismatch` or `ScopeUnresolved`) and must not create a replacement `InvocationId` to bypass Unknown or approval. This does not claim complete TOCTOU immunity after the last check or during Executor I/O; that residual window is a known limitation without an OS sandbox.

Production validator schema breadth (additive; M2 synthetic fixtures may keep the tighter subset): a root object; properties that are scalars, arrays of scalars, or one level of nested objects of scalars; `required`; `additionalProperties: false`. `$ref`, `$defs`, `format`, `oneOf`/`anyOf`/`allOf`, and unknown keywords are rejected, not ignored. Canonical arguments remain cloned validated originals without coercion; fingerprints follow §6.9.

First-version Coding tools (`ToolExecutionClass.External`; identities in `CodingToolIds`; version `"1.0"`) all traverse validation → Policy → Approval when Ask → SQLite intent → controlled Executor, including reads. Declared tool metadata is untrusted. Required first-version trusted capability bindings: `read_file` / `list_files` / `search` → `workspace.read`; `apply_patch` → `workspace.write`; `run_command` → `shell.execute`; `git_status` → `git.status` and `workspace.read`. Argument contracts:

- `read_file`: `{ "path": string }` with optional integer `maxBytes` capped by `RuntimeOptions.MaxToolOutputBytes`. Default file interpretation UTF-8; binary or invalid text is a structured failure or an explicitly flagged non-text result, not a guessed recode that corrupts data.
- `list_files`: optional `{ "path": string }`, listing only inside the workspace, no escape via links.
- `search`: `{ "query": string }` with optional `"path"`. Search is confined to the workspace.
- `apply_patch`: `{ "patch": string }` containing a unified diff whose target paths all resolve inside the workspace. Malformed diffs, path escape, or unapplyable hunks fail closed and must not write outside the workspace. This is a mutating tool.
- `run_command`: `{ "argv": string[] }` with optional `"cwd"` that must resolve inside the workspace (default: workspace root). **No shell-string command line and no `UseShellExecute`.** Environment is controlled and minimal; do not log secrets; do not invent a second policy bypass via environment variables. Output is bounded and truncated per §6.7 rules.
- `git_status`: optional `{ "path": string }` inside the workspace; invokes `git` as a controlled process, not a destructive Git command.

`ProcessTerminationLimits` default: `RequestProcessTreeTermination = true` and `GracePeriod` equal to the host `RuntimeOptions.CleanupGracePeriod` unless a tighter tool timeout applies. Where the platform permits, the executor must request termination of the started process and its children (Windows Job Object or equivalent; POSIX process group / `kill` of the group). Tests must attempt to observe leftover children. Documented exceptions are required for cases the platform cannot guarantee (double-fork/daemonization, processes that escape the job or group, or APIs unavailable on a given OS). Those exceptions are evidence notes, not a claim that Policy confined them. Cancellation or timeout is not by itself proof of stop; Unknown applies when effects may have occurred.

Untrusted tool, file, Git or command output cannot grant capabilities, change Policy, or skip gates (RT-016). No claim of prompt-injection immunity, exactly-once side effects, or OS isolation (RT-036). A shell running with user privileges may still reach the network or leave the workspace; first-version Policy must not advertise otherwise.

### 7.7 CLI defaults, overrides and known limitations

This T003 specification is the separate approval vehicle for first-version risk-based CLI defaults required by ADR-0006 and test-strategy §4.

**Defaults (must ship as the CLI first-version defaults unless the user overrides as allowed below):**

- Permission approval is **ON**. `CodingAuthorizationOptions.PermissionApprovalRequired` is `true`. Default grants:

| Capability | DefaultVerdict |
| --- | --- |
| `workspace.read` | Ask |
| `workspace.write` | Ask |
| `shell.execute` | Ask |
| `git.status` | Ask |
| `workspace.outside` | Deny |
| `network` | Deny |
| `credentials` | Deny |
| `git.destructive` | Deny |

- Local SQLite persistence is **ON**. The CLI constructs `SqliteSessionStore` and injects it into `AgentRuntime`. The default database path is `<workspace>/.sharpharness/store.sqlite`, created if missing.

CLI `RuntimeOptions` defaults (overridable to other positive finite values): `CommandQueueCapacity=32`, `MaxSubscriberBuffer=1024`, `MaxArgumentBytes=262144`, `MaxToolOutputBytes=262144`, `MaxModelResponseBytes=1048576`, `ModelTimeout=120s`, `ToolTimeout=60s`, `ApprovalTimeout=15 minutes` (this is the §6.7 approval expiry/wait interval, `clock.GetUtcNow + ApprovalTimeout`, also capped by the Turn deadline), `CleanupGracePeriod=10s`. These defaults are for the interactive CLI host; tests may inject tighter fixtures.

**Required CLI capabilities (flag names are normative for the first version):** `--workspace <path>` (required); `--database <path>` (optional, default as above); `--grant <capability>=allow|ask|deny` (repeatable); `--approval-timeout`, `--tool-timeout`, `--cleanup-grace` and equivalent finite overrides; `--no-persist`. The CLI must print a startup disclosure that no OS sandbox is provided, Policy is not isolation, shell commands may escape the workspace or use the network, and Unknown effects are not auto-retried.

**Override limits:** `--grant workspace.read=allow` is permitted (opt-in auto-allow of workspace reads). `--grant` may set `workspace.write`, `shell.execute` or `git.status` only to `ask` or `deny`, not `allow`. `--grant` for `workspace.outside`, `network`, `credentials` or `git.destructive` is rejected in the first-version CLI; those four remain `deny`. A global `--approval off` / auto-approve-all switch is **not** provided and must be rejected if offered by an implementation. `--no-persist` is documented but **must not** register or dispatch `ToolExecutionClass.External` tools; construction or start fails closed if External tools would otherwise be enabled. Test hosts may inject `IPolicyEvaluator` and approval resolvers; that is not a production default. No task-wide approval, no hidden Yes-to-all in the production CLI.

Policy Deny/Ask/Allow is authorization only. Known security limitations that the CLI and the implementation report must include: no OS sandbox; no confinement of arbitrary same-process .NET code; no complete TOCTOU/symlink immunity; no prompt-injection immunity; no exactly-once tool execution; process-tree stop is best-effort with documented platform exceptions; process-kill tests are not power-loss tests; persistence OFF cannot be used to bypass the durable-intent barrier.

Optional real-provider smoke tests are out of the blocking PR workflow: no secrets in the repository, no default `dotnet test SharpHarness.slnx` dependency on network or paid API, and no CI workflow change in T003 to enable them. Fake Model remains the deterministic primary. TUI is not required.

### 7.8 Serialization and version domains

Protocol, event schema and fingerprint rules remain exactly as in C07 and §6.9. Independent domains: `ProtocolVersion`, event `SchemaVersion`, `SqliteStoreSchemaVersion`, and future SDK/NuGet versions. No implicit minor negotiation. Snapshot `payload_json` and journal payloads use the same closed codec; `JournalPrefixDigest` uses the §6.9 SHA-256 canonical form over the ordered journal prefix. Unknown Major/Minor, discriminator, enum, durable event semantics, store schema, or security-sensitive field fail closed. This section does not add polymorphic types and does not amend the §6.9 discriminator map. System.Text.Json source generation and Native AOT remain out of scope.

### 7.9 Explicit review decisions and deferred work

This proposed M3 specification selects: additive Abstractions types rather than any edit to the accepted §6 C# body; reuse of existing `PolicyVerdict` for first-version grants rather than a parallel enum; `IVerifiedDurableStore` as the External-dispatch eligibility hook so Core never references Infrastructure; SQLite as the only first production-capable local store, with verified WAL/FULL, full journal retention, optional snapshots, local writer locking, and WAL-aware backup; conservative first-version CLI defaults (approval ON, persistence ON, Ask for workspace read/write/shell/git_status, Deny for outside/network/credentials/destructive Git); argv-only shell execution; exact post-approval scope re-resolution; best-effort process-tree termination with documented exceptions; no new event discriminators or ErrorCode values; Fake Model as the blocking primary. These choices were accepted by the independent reviewer under T003-S01..S05 at SHA `741e970b7739972f4ba9560f2d84e0a1b03e90cc`; see [independent specification review](../review/t003-spec-review.md). The corresponding implementation was independently accepted at SHA `b8ec1cb79698fd5b2fac12a07886a0632deb361e` and merged into `main` in PR #14; see [independent implementation acceptance](../review/t003-impl-review.md). This is not an SDK publication readiness statement.

Deferred (not silently dropped): OS sandbox; MCP; dynamic untrusted plugins; Native AOT / source-generated serializers; parallel tool execution; required context compaction; distributed/RPC ownership; Rulesets; branch deletion; CI workflow redesign; CodeQL/AI review; package, NuGet, TUI and Web UI publishing; real provider adapters as blocking work; journal compaction; hardware power-loss testing; encryption at rest; task-wide approvals; Git tools beyond `git_status`; a fully exhaustive RT-057/CT-032 combinatorial matrix beyond the production-relevant cases required in T003-A07/A08 and the inventory boundary; complete TOCTOU elimination; cross-process liveness proof for orphaned processes. No accepted M0 or M2 behavior is waived. Do not change accepted ADRs, C01–C07, or the §6 C# declaration body to fit this proposal.
