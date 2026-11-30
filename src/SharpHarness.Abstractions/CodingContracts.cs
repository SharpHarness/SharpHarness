// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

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
