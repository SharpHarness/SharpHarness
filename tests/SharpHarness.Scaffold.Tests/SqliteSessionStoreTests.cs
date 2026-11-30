// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using SharpHarness.Abstractions;
using SharpHarness.Infrastructure;

namespace SharpHarness.Scaffold.Tests;

public sealed class SqliteSessionStoreTests
{
    [Fact]
    public async Task Real_database_commits_reopens_snapshots_and_restores_backup()
    {
        var root = Directory.CreateTempSubdirectory("sharpharness-sqlite-");
        try
        {
            var path = Path.Combine(root.FullName, "store.sqlite");
            var backup = Path.Combine(root.FullName, "backup.sqlite");
            var id = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var created = new AgentEventEnvelope(new(1, 0), id, null, 1, Guid.NewGuid(), null, now, new SessionCreated());
            var commit = new SessionCommit(id, Guid.NewGuid(), null, 0, -1, 0, [created], null);
            var options = new SqliteSessionStoreOptions(path, TimeSpan.FromSeconds(5), true);
            await using (var store = new SqliteSessionStore(options, TimeProvider.System))
            {
                var verified = await store.VerifyDurabilityAsync(default);
                Assert.True(verified.WalEnabled);
                Assert.True(verified.SynchronousFull);
                Assert.True(verified.ForeignKeysOn);
                var first = await store.CommitAsync(commit, default);
                Assert.Equal(CommitStatus.Committed, first.Status);
                Assert.Equal(first, await store.CommitAsync(commit, default));
                Assert.Equal(first, await store.ResolveCommitAsync(id, commit.CommitId, default));
                Assert.Equal(CommitStatus.Conflict, (await store.CommitAsync(commit with { TurnGeneration = 1 }, default)).Status);
                var snapshot = await store.WriteSnapshotAsync(id, default);
                Assert.Equal(1, snapshot.AppliedSequence);
                Assert.Equal(snapshot.JournalPrefixDigest, (await store.ReadLatestCompatibleSnapshotAsync(id, default))?.JournalPrefixDigest);
                var next = new SessionCommit(id, Guid.NewGuid(), null, 0, 0, 1,
                    [new(new(1, 0), id, null, 2, Guid.NewGuid(), null, now, new SessionClosing())], null);
                Assert.Equal(CommitStatus.Committed, (await store.CommitAsync(next, default)).Status);
                await store.BackupAsync(backup, default);
            }

            await using (var reopened = new SqliteSessionStore(options with { CreateIfMissing = false }, TimeProvider.System))
            await using (var restored = new SqliteSessionStore(options with { DatabasePath = backup, CreateIfMissing = false }, TimeProvider.System))
            {
                var original = Assert.IsType<SessionRead>(await reopened.ReadAsync(id, default));
                var copy = Assert.IsType<SessionRead>(await restored.ReadAsync(id, default));
                Assert.Equal(2, original.LastSequence);
                Assert.Equal(1, original.Version);
                Assert.Equal(WireCodec.Fingerprint(original), WireCodec.Fingerprint(copy));
                Assert.Equal(CommitStatus.Committed, (await reopened.ResolveCommitAsync(id, commit.CommitId, default)).Status);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Fake_store_is_not_a_verified_durable_store()
    {
        await Task.CompletedTask;
        Assert.False((ISessionStore)new FakeSessionStore() is IVerifiedDurableStore);
    }

    [Fact]
    public void Declarations_match_reviewed_contracts()
    {
        var root = RepositoryLayout.Root();
        const string header = "// Copyright 2026 SharpHarness\n// SPDX-License-Identifier: Apache-2.0\n\n";
        var spec = File.ReadAllText(Path.Combine(root, "docs/specifications/contracts-v0.1.md")).Replace("\r\n", "\n", StringComparison.Ordinal);
        foreach (var (section, name) in new[] { (6, "Contracts.cs"), (7, "CodingContracts.cs") })
        {
            var heading = spec.IndexOf($"### {section}.2 ", StringComparison.Ordinal);
            var start = spec.IndexOf("```csharp\n", heading, StringComparison.Ordinal) + 10;
            var end = spec.IndexOf("\n```", start, StringComparison.Ordinal) + 1;
            Assert.True(start > heading && end > start);
            var body = spec[start..end];
            var file = File.ReadAllText(Path.Combine(root, "src/SharpHarness.Abstractions", name)).Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.Equal(header + body, file);
            if (section == 6)
                Assert.Equal("23f35956a771a3eb56c28660fbfddc5acd5f96e42360f301b1f4a810314fc207",
                    Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body))));
        }
    }

    [Fact]
    public async Task Second_writer_fails_closed_and_can_reopen_after_owner_releases()
    {
        var root = Directory.CreateTempSubdirectory("sharpharness-lock-");
        try
        {
            var options = new SqliteSessionStoreOptions(Path.Combine(root.FullName, "store.sqlite"), TimeSpan.FromSeconds(1), true);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var competitor = new SqliteSessionStore(options, TimeProvider.System);
            await using (var owner = new SqliteSessionStore(options, TimeProvider.System))
            {
                await owner.VerifyDurabilityAsync(deadline.Token);
                var error = await Assert.ThrowsAsync<AgentRuntimeException>(() =>
                    competitor.VerifyDurabilityAsync(deadline.Token).AsTask());
                Assert.Equal(ErrorCode.StorageUnavailable, error.Error.Code);
            }
            Assert.True((await competitor.VerifyDurabilityAsync(deadline.Token)).WalEnabled);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_snapshot_digest_or_store_schema_is_not_silently_applied(bool invalidSchema)
    {
        var root = Directory.CreateTempSubdirectory("sharpharness-corruption-");
        try
        {
            var path = Path.Combine(root.FullName, "store.sqlite");
            var options = new SqliteSessionStoreOptions(path, TimeSpan.FromSeconds(5), true);
            var id = Guid.NewGuid();
            string digest;
            string expected;
            await using (var owner = new SqliteSessionStore(options, TimeProvider.System))
            {
                var first = new AgentEventEnvelope(new(1, 0), id, null, 1, Guid.NewGuid(), null,
                    DateTimeOffset.UtcNow, new SessionCreated());
                Assert.Equal(CommitStatus.Committed, (await owner.CommitAsync(
                    new(id, Guid.NewGuid(), null, 0, -1, 0, [first], null), default)).Status);
                digest = (await owner.WriteSnapshotAsync(id, default)).JournalPrefixDigest;
                expected = WireCodec.Fingerprint(Assert.IsType<SessionRead>(await owner.ReadAsync(id, default)));
            }
            // Offline fault injection against a closed, real SQLite database. Do not copy a live database.
            var data = File.ReadAllBytes(path);
            var pattern = System.Text.Encoding.UTF8.GetBytes(invalidSchema ? "store_schema_version1" : digest);
            var offset = data.AsSpan().IndexOf(pattern);
            Assert.True(offset >= 0, "Expected persisted SQLite field not found.");
            if (invalidSchema)
                data[offset + pattern.Length - 1] = (byte)'9';
            else
                data[offset] = (byte)'x';
            File.WriteAllBytes(path, data);
            await using var reopened = new SqliteSessionStore(options with { CreateIfMissing = false }, TimeProvider.System);
            if (invalidSchema)
            {
                var error = await Assert.ThrowsAsync<AgentRuntimeException>(() => reopened.ReadAsync(id, default).AsTask());
                Assert.Equal(ErrorCode.IncompatibleSchema, error.Error.Code);
                Assert.Equal(RecoveryGuidance.RequiresCompatibleVersion, error.Error.Recovery);
            }
            else
            {
                Assert.Null(await reopened.ReadLatestCompatibleSnapshotAsync(id, default));
                Assert.Equal(expected, WireCodec.Fingerprint(Assert.IsType<SessionRead>(await reopened.ReadAsync(id, default))));
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Invalid_database_file_is_not_treated_as_missing_session()
    {
        var root = Directory.CreateTempSubdirectory("sharpharness-invalid-db-");
        try
        {
            var path = Path.Combine(root.FullName, "store.sqlite");
            File.WriteAllText(path, "Not a SQLite database.");
            await using var store = new SqliteSessionStore(new(path, TimeSpan.FromSeconds(1), false), TimeProvider.System);
            var error = await Assert.ThrowsAsync<AgentRuntimeException>(() => store.ReadAsync(Guid.NewGuid(), default).AsTask());
            Assert.Contains(error.Error.Code, new[] { ErrorCode.StorageUnavailable, ErrorCode.IncompatibleSchema });
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("version")]
    [InlineData("sequence")]
    [InlineData("invariant")]
    [InlineData("command")]
    [InlineData("statement")]
    public async Task Definitive_outcomes_survive_reopen_and_reserve_original_commit_id(string failure)
    {
        var root = Directory.CreateTempSubdirectory("sharpharness-rejected-commit-");
        try
        {
            var options = new SqliteSessionStoreOptions(Path.Combine(root.FullName, "store.sqlite"), TimeSpan.FromSeconds(5), true);
            var id = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var first = new AgentEventEnvelope(new(1, 0), id, null, 1, Guid.NewGuid(), null, now, new SessionCreated());
            var create = new SessionCommit(id, Guid.NewGuid(), null, 0, -1, 0, [first], null);
            var next = new AgentEventEnvelope(new(1, 0), id, null, 2, Guid.NewGuid(), null, now, new SessionClosing());
            var commandId = Guid.NewGuid();
            var record = new CommandRecord(commandId, WireCodec.Fingerprint(new StartTurn([new TextPart("test")],
                new(1, 1, 10, TimeSpan.FromSeconds(1)))), new(new(1, 0), id, commandId, ReceiptStatus.Rejected,
                null, new(ErrorCode.Busy, RecoveryGuidance.SubmitNewCommand)));
            var valid = new SessionCommit(id, Guid.NewGuid(), null, 0, 0, 1, [next], record);
            var rejected = failure switch
            {
                "version" => valid with { ExpectedVersion = 1 },
                "sequence" => valid with { ExpectedSequence = 0 },
                "invariant" => valid with { Events = [next with { Sequence = 3 }] },
                "command" => valid with { Command = record with { CommandId = Guid.NewGuid() } },
                // First append succeeds; second violates a real UNIQUE constraint.
                "statement" => valid with { Events = [next, next with { Sequence = 3, EventId = first.EventId }] },
                _ => throw new ArgumentException(nameof(failure))
            };
            var expectedStatus = failure == "statement" ? CommitStatus.NotCommitted : CommitStatus.Conflict;
            CommitResult original;
            string initial;
            await using (var store = new SqliteSessionStore(options, TimeProvider.System))
            {
                Assert.Equal(CommitStatus.Committed, (await store.CommitAsync(create, default)).Status);
                initial = WireCodec.Fingerprint(Assert.IsType<SessionRead>(await store.ReadAsync(id, default)));
                original = await store.CommitAsync(rejected, default);
                Assert.Equal(expectedStatus, original.Status);
                Assert.Equal(expectedStatus == CommitStatus.Conflict ? ErrorCode.StorageConflict : ErrorCode.StorageNotCommitted,
                    original.Error?.Code);
                Assert.Equal(original, await store.ResolveCommitAsync(id, rejected.CommitId, default));
                Assert.Equal(original, await store.CommitAsync(rejected, default));
                Assert.Equal(CommitStatus.Conflict, (await store.CommitAsync(valid, default)).Status);
                Assert.Equal(initial, WireCodec.Fingerprint(Assert.IsType<SessionRead>(await store.ReadAsync(id, default))));
            }
            await using (var reopened = new SqliteSessionStore(options with { CreateIfMissing = false }, TimeProvider.System))
            {
                Assert.Equal(original, await reopened.ResolveCommitAsync(id, rejected.CommitId, default));
                Assert.Equal(original, await reopened.CommitAsync(rejected, default));
                Assert.Equal(CommitStatus.Conflict, (await reopened.CommitAsync(valid, default)).Status);
                Assert.Equal(original, await reopened.ResolveCommitAsync(id, rejected.CommitId, default));
                var unchanged = Assert.IsType<SessionRead>(await reopened.ReadAsync(id, default));
                Assert.Equal(initial, WireCodec.Fingerprint(unchanged));
                Assert.Equal(0, unchanged.Version);
                Assert.Equal(1, unchanged.LastSequence);
                Assert.Empty(unchanged.Commands);
                // Corrected content is legal under a NEW CommitId only.
                Assert.Equal(CommitStatus.Committed, (await reopened.CommitAsync(valid with { CommitId = Guid.NewGuid() }, default)).Status);
                Assert.Equal(original, await reopened.ResolveCommitAsync(id, rejected.CommitId, default));
            }
        }
        finally { root.Delete(true); }
    }
}
