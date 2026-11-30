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
}
