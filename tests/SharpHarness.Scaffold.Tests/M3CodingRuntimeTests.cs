// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using SharpHarness.Abstractions;
using SharpHarness.Coding;
using SharpHarness.Core;
using SharpHarness.Infrastructure;
using static SharpHarness.Scaffold.Tests.RuntimeFixture;

namespace SharpHarness.Scaffold.Tests;

public sealed class M3CodingRuntimeTests
{
    private static readonly RuntimeOptions Options = new(32, 1024, 262144, 262144, 1048576,
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(5));
    private const string Patch = "--- a/sample.txt\n+++ b/sample.txt\n@@ -1 +1 @@\n-before\n+after\n";
    private static AgentRuntime Runtime(string root, ISessionStore store, ScriptedModel model,
        IToolValidator? validator = null, IToolRegistry? registry = null)
    {
        var coding = new CodingTools(new(root), Options, new(Options.CleanupGracePeriod, true));
        var policy = new CodingPolicy(new(true, [
            new(CodingCapabilities.WorkspaceRead, PolicyVerdict.Ask),
            new(CodingCapabilities.WorkspaceWrite, PolicyVerdict.Ask),
            new(CodingCapabilities.ShellExecute, PolicyVerdict.Ask),
            new(CodingCapabilities.GitStatus, PolicyVerdict.Ask)]));
        return new(model, registry ?? coding, validator ?? coding, policy, store, [], TimeProvider.System, Options);
    }

    private static async Task GitAsync(string root, CancellationToken token)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = root, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("init");
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync(token);
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task Temporary_git_repository_six_tools_durable_approval_busy_receipt_and_reopen()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("sharpharness-e2e-");
        try
        {
            await GitAsync(root.FullName, token);
            var file = Path.Combine(root.FullName, "sample.txt");
            File.WriteAllText(file, "before\n");
            var dbDir = Directory.CreateDirectory(Path.Combine(root.FullName, ".sharpharness"));
            var options = new SqliteSessionStoreOptions(Path.Combine(dbDir.FullName, "store.sqlite"),
                TimeSpan.FromSeconds(5), true);
            var id = Guid.NewGuid();
            var command = Command(id, Start(tools: 8));
            var busy = Command(id, Start());
            CommandReceipt first;
            CommandReceipt? busyReceipt = null;
            var model = new ScriptedModel();
            model.Calls(Call(0, CodingToolIds.ReadFile, """{"path":"sample.txt"}"""),
                Call(1, CodingToolIds.ListFiles, """{"path":"."}"""),
                Call(2, CodingToolIds.Search, """{"path":"sample.txt","query":"before"}"""),
                Call(3, CodingToolIds.ApplyPatch, JsonSerializer.Serialize(new { patch = Patch })),
                Call(4, CodingToolIds.GitStatus, """{"path":"."}"""),
                Call(5, CodingToolIds.RunCommand, """{"argv":["git","rev-parse","--is-inside-work-tree"]}"""));
            model.Final();
            await using (var store = new SqliteSessionStore(options, TimeProvider.System))
            await using (var runtime = Runtime(root.FullName, store, model))
            {
                var session = await runtime.CreateSessionAsync(id, token);
                first = await session.SubmitAsync(command, token);
                Assert.Equal(ReceiptStatus.Accepted, first.Status);
                var approvals = 0;
                var results = new List<ToolResult>();
                await foreach (var note in session.SubscribeAsync(new(CursorKind.FromBeginning, null, 1024), token))
                {
                    if (note.Payload is not CommittedFact fact)
                        continue;
                    if (fact.Event.Payload is ApprovalRequested approval)
                    {
                        approvals++;
                        var durable = Assert.IsType<SessionRead>(await store.ReadAsync(id, token));
                        Assert.Contains(durable.Journal, e => e.EventId == fact.Event.EventId);
                        Assert.All(approval.Binding.Scope, s => Assert.Equal(ResourceScopeKinds.Workspace, s.Kind));
                        if (approvals == 1)
                        {
                            busyReceipt = await session.SubmitAsync(busy, token);
                            Assert.Equal(ErrorCode.Busy, busyReceipt.Error?.Code);
                        }
                        var allowed = await session.SubmitAsync(Command(id,
                            new ResolveApproval(approval.Binding, ApprovalDecision.Allow)), token);
                        Assert.Equal(ReceiptStatus.Accepted, allowed.Status);
                    }
                    if (fact.Event.Payload is ToolCompleted completed)
                    {
                        var durable = Assert.IsType<SessionRead>(await store.ReadAsync(id, token));
                        var intent = Assert.Single(durable.Journal.Where(e =>
                            e.Payload is ToolInvocationPrepared p && p.Invocation.InvocationId == completed.Result.InvocationId));
                        Assert.True(intent.Sequence < fact.Event.Sequence);
                        results.Add(completed.Result);
                    }
                    if (fact.Event.Payload is TurnCompleted terminal && terminal.TurnId == first.TurnId)
                    {
                        Assert.Equal(TurnStatus.Completed, terminal.Status);
                        break;
                    }
                }
                Assert.Equal(6, approvals);
                Assert.Equal(6, results.Count);
                Assert.All(results, result => Assert.Equal(ToolStatus.Succeeded, result.Status));
                Assert.Equal("after\n", File.ReadAllText(file));
                Assert.Contains("true", Assert.Single(results[5].Content.OfType<TextPart>()).Text);
                await store.WriteSnapshotAsync(id, token);
                Assert.Equal(ShutdownStatus.Closed, (await session.CloseAsync()).Status);
            }
            var freshModel = new ScriptedModel();
            await using (var reopened = new SqliteSessionStore(options with { CreateIfMissing = false }, TimeProvider.System))
            await using (var runtime = Runtime(root.FullName, reopened, freshModel))
            {
                var session = await runtime.OpenSessionAsync(id, token);
                Assert.Equal(first, await session.SubmitAsync(command, token));
                Assert.NotNull(busyReceipt);
                Assert.Equal(busyReceipt, await session.SubmitAsync(busy, token));
                Assert.Empty(freshModel.Requests);
                Assert.Equal("after\n", File.ReadAllText(file));
                Assert.Equal(ShutdownStatus.Closed, (await session.CloseAsync()).Status);
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Traversal_and_reserved_store_mutation_fail_validation()
    {
        var root = Directory.CreateTempSubdirectory("sharpharness-scope-");
        try
        {
            var coding = new CodingTools(new(root.FullName), Options, new(TimeSpan.FromSeconds(5), true));
            var read = coding.Registrations.Single(r => r.Tool.Definition.ToolId == CodingToolIds.ReadFile);
            Assert.NotNull((await coding.ValidateAsync(read, Call(0, CodingToolIds.ReadFile,
                """{"path":"../outside.txt"}"""), default)).Error);
            var shell = coding.Registrations.Single(r => r.Tool.Definition.ToolId == CodingToolIds.RunCommand);
            Assert.NotNull((await coding.ValidateAsync(shell, Call(0, CodingToolIds.RunCommand,
                """{"argv":["git","status"],"cwd":".sharpharness"}"""), default)).Error);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Cli_defaults_explicit_approval_and_no_persist_fail_closed()
    {
        var root = Directory.CreateTempSubdirectory("sharpharness-cli-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "sample.txt"), "before\n");
            var args = new[] { "--workspace", root.FullName };
            var settings = SharpHarness.Cli.Program.Parse(args);
            Assert.True(settings.Authorization.PermissionApprovalRequired);
            Assert.False(settings.NoPersist);
            Assert.Equal(Path.Combine(root.FullName, ".sharpharness", "store.sqlite"), settings.Database);
            Assert.Throws<ArgumentException>(() => SharpHarness.Cli.Program.Parse(
                [..args, "--grant", "shell.execute=allow"]));
            using var noPersistOutput = new StringWriter();
            Assert.Equal(2, await SharpHarness.Cli.Program.RunAsync([..args, "--no-persist"],
                new StringReader(""), noPersistOutput, default));
            Assert.False(File.Exists(settings.Database));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var output = new StringWriter();
            var input = JsonSerializer.Serialize(new { tool = CodingToolIds.ApplyPatch, arguments = new { patch = Patch } }) + "\nyes\n";
            Assert.Equal(0, await SharpHarness.Cli.Program.RunAsync(args, new StringReader(input), output, deadline.Token));
            Assert.Equal("after\n", File.ReadAllText(Path.Combine(root.FullName, "sample.txt")));
            Assert.True(File.Exists(settings.Database));
            Assert.Contains("No OS sandbox", output.ToString());
        }
        finally { root.Delete(true); }
    }

    private static async Task<int> WaitPid(string marker, CancellationToken token)
    {
        while (!File.Exists(marker))
            await Task.Delay(20, token);
        return int.Parse(File.ReadAllText(marker), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task WaitExited(int pid, CancellationToken token)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (process)
        {
            await process.WaitForExitAsync(token);
            Assert.True(process.HasExited);
        }
    }

    private static void KillFixture(int pid)
    {
        if (pid <= 0)
            return;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited)
                process.Kill(true);
            process.WaitForExit(5000);
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private static string FixturePath()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        return Path.Combine(RepositoryLayout.Root(), "tests", "SharpHarness.ProcessFixture",
            "bin", configuration, "net10.0", "SharpHarness.ProcessFixture.dll");
    }

    [Fact]
    public async Task Interrupt_requests_ordinary_process_tree_termination()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("sharpharness-tree-");
        var parentPid = 0;
        var childPid = 0;
        try
        {
            var parent = Path.Combine(root.FullName, "parent.pid");
            var child = Path.Combine(root.FullName, "child.pid");
            var model = new ScriptedModel();
            model.Calls(Call(0, CodingToolIds.RunCommand, JsonSerializer.Serialize(new {
                argv = new[] { "dotnet", FixturePath(), "tree", parent, child } })));
            var db = new SqliteSessionStoreOptions(Path.Combine(root.FullName, "store.sqlite"), TimeSpan.FromSeconds(5), true);
            await using var store = new SqliteSessionStore(db, TimeProvider.System);
            await using var runtime = Runtime(root.FullName, store, model);
            var session = await runtime.CreateSessionAsync(Guid.NewGuid(), token);
            var start = await session.SubmitAsync(Command(session.SessionId, Start()), token);
            var approval = await UntilApproval(session, token);
            await session.SubmitAsync(Command(session.SessionId, new ResolveApproval(approval, ApprovalDecision.Allow)), token);
            parentPid = await WaitPid(parent, token);
            childPid = await WaitPid(child, token);
            await session.SubmitAsync(Command(session.SessionId, new InterruptTurn(start.TurnId!.Value)), token);
            var journal = await UntilTerminal(session, start.TurnId.Value, token);
            Assert.Contains(journal, e => e.Payload is TurnCompleted { Status: TurnStatus.Interrupted });
            await WaitExited(parentPid, token);
            await WaitExited(childPid, token);
            Assert.NotEqual(ShutdownStatus.ShutdownIncomplete, (await session.CloseAsync()).Status);
        }
        finally { KillFixture(childPid); KillFixture(parentPid); root.Delete(true); }
    }

    private sealed class IntentFaultStore(SqliteSessionStore real, bool uncertain) : IVerifiedDurableStore
    {
        private Guid _faultId;
        public ValueTask<DurableStoreVerification> VerifyDurabilityAsync(CancellationToken token) =>
            real.VerifyDurabilityAsync(token);
        public ValueTask<SessionRead?> ReadAsync(Guid id, CancellationToken token) => real.ReadAsync(id, token);
        public async ValueTask<CommitResult> CommitAsync(SessionCommit commit, CancellationToken token)
        {
            if (!commit.Events.Any(e => e.Payload is ToolInvocationPrepared))
                return await real.CommitAsync(commit, token);
            _faultId = commit.CommitId;
            if (!uncertain)
            {
                // Real SQLite unique event-ID constraint forces rollback of the entire transaction.
                var image = Assert.IsType<SessionRead>(await real.ReadAsync(commit.SessionId, token));
                var events = commit.Events.SetItem(0, commit.Events[0] with { EventId = image.Journal[0].EventId });
                return await real.CommitAsync(commit with { Events = events }, token);
            }
            var persisted = await real.CommitAsync(commit, token);
            Assert.Equal(CommitStatus.Committed, persisted.Status);
            // Fault-inject the transport acknowledgement, not the database.
            return Unknown(commit.SessionId, commit.CommitId);
        }

        public ValueTask<CommitResult> ResolveCommitAsync(Guid id, Guid commitId, CancellationToken token) =>
            uncertain && commitId == _faultId ? ValueTask.FromResult(Unknown(id, commitId)) :
                real.ResolveCommitAsync(id, commitId, token);

        private static CommitResult Unknown(Guid id, Guid commitId) =>
            new(id, commitId, CommitStatus.Unknown, null, null,
                new(ErrorCode.StorageUncertain, RecoveryGuidance.RequiresReconciliation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_intent_commit_failure_or_unconfirmed_ack_never_dispatches_patch(bool uncertain)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("sharpharness-intent-");
        try
        {
            var file = Path.Combine(root.FullName, "sample.txt");
            File.WriteAllText(file, "before\n");
            var model = new ScriptedModel();
            model.Calls(Call(0, CodingToolIds.ApplyPatch, JsonSerializer.Serialize(new { patch = Patch })));
            var db = new SqliteSessionStoreOptions(Path.Combine(root.FullName, "store.sqlite"), TimeSpan.FromSeconds(5), true);
            await using var store = new SqliteSessionStore(db, TimeProvider.System);
            var runtime = Runtime(root.FullName, new IntentFaultStore(store, uncertain), model);
            try
            {
                var session = await runtime.CreateSessionAsync(Guid.NewGuid(), token);
                var start = await session.SubmitAsync(Command(session.SessionId, Start()), token);
                var approval = await UntilApproval(session, token);
                Assert.Equal(ReceiptStatus.Accepted, (await session.SubmitAsync(Command(session.SessionId,
                    new ResolveApproval(approval, ApprovalDecision.Allow)), token)).Status);
                var error = await Assert.ThrowsAsync<AgentRuntimeException>(() => UntilTerminal(session, start.TurnId!.Value, token));
                Assert.Equal(uncertain ? ErrorCode.StorageUncertain : ErrorCode.StorageNotCommitted, error.Error.Code);
                var actual = Assert.IsType<SessionRead>(await store.ReadAsync(session.SessionId, token));
                Assert.Equal(uncertain ? 1 : 0, actual.Journal.Count(e => e.Payload is ToolInvocationPrepared));
                Assert.Equal(actual.Journal.Length, actual.LastSequence);
                Assert.Equal("before\n", File.ReadAllText(file));
                Assert.Single(model.Requests);
                Assert.Equal(ShutdownStatus.ShutdownIncomplete, (await session.CloseAsync()).Status);
            }
            finally
            {
                try { await runtime.DisposeAsync(); }
                catch (AgentRuntimeException ex) when (ex.Error.Code == ErrorCode.ShutdownIncomplete) { }
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Approved_patch_rejects_link_redirected_outside_workspace()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("sharpharness-link-");
        var outside = Directory.CreateTempSubdirectory("sharpharness-outside-");
        try
        {
            var inside = Path.Combine(root.FullName, "sample.txt");
            var external = Path.Combine(outside.FullName, "sample.txt");
            File.WriteAllText(inside, "before\n");
            File.WriteAllText(external, "before\n");
            var model = new ScriptedModel();
            model.Calls(Call(0, CodingToolIds.ApplyPatch, JsonSerializer.Serialize(new { patch = Patch })));
            model.Final();
            await using var store = new SqliteSessionStore(new(Path.Combine(root.FullName, "store.sqlite"),
                TimeSpan.FromSeconds(5), true), TimeProvider.System);
            await using var runtime = Runtime(root.FullName, store, model);
            var session = await runtime.CreateSessionAsync(Guid.NewGuid(), token);
            var start = await session.SubmitAsync(Command(session.SessionId, Start()), token);
            var approval = await UntilApproval(session, token);
            File.Delete(inside);
            File.CreateSymbolicLink(inside, external);
            var resolved = await session.SubmitAsync(Command(session.SessionId,
                new ResolveApproval(approval, ApprovalDecision.Allow)), token);
            Assert.Equal(ReceiptStatus.Accepted, resolved.Status);
            var events = await UntilTerminal(session, start.TurnId!.Value, token);
            Assert.DoesNotContain(events, e => e.Payload is ToolInvocationPrepared);
            var result = Assert.Single(events.Select(e => e.Payload).OfType<ToolCompleted>()).Result;
            Assert.Equal(approval.InvocationId, result.InvocationId);
            Assert.Equal(ToolStatus.Rejected, result.Status);
            Assert.Contains(result.Error!.Code, new[] { ErrorCode.ScopeUnresolved, ErrorCode.ApprovalMismatch });
            Assert.Equal("before\n", File.ReadAllText(external));
            await session.CloseAsync();
        }
        finally { root.Delete(true); outside.Delete(true); }
    }

    [Fact]
    public async Task Killed_cli_after_real_effect_reopens_as_unknown_without_replay()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("sharpharness-crash-");
        var marker = Path.Combine(root.FullName, "effect.pid");
        var childPid = 0;
        Process? process = null;
        try
        {
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var cli = Path.Combine(RepositoryLayout.Root(), "src", "SharpHarness.Cli", "bin",
                configuration, "net10.0", "SharpHarness.Cli.dll");
            var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { cli, "--workspace", root.FullName, "--tool-timeout", "45" })
                info.ArgumentList.Add(arg);
            process = Process.Start(info)!;
            Guid sessionId;
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(token);
                Assert.NotNull(line);
                if (line.StartsWith("Session: ", StringComparison.Ordinal))
                {
                    sessionId = Guid.Parse(line["Session: ".Length..]);
                    break;
                }
            }
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { tool = CodingToolIds.RunCommand,
                arguments = new { argv = new[] { "dotnet", FixturePath(), "hold", marker } } }));
            await process.StandardInput.WriteLineAsync("yes");
            await process.StandardInput.FlushAsync(token);
            childPid = await WaitPid(marker, token);
            // Kill a real host while the executor is running and before any terminal acknowledgement.
            // This is a process-kill test, NOT a hardware power-loss or liveness proof.
            process.Kill(true);
            await process.WaitForExitAsync(token);

            var options = new SqliteSessionStoreOptions(Path.Combine(root.FullName, ".sharpharness", "store.sqlite"),
                TimeSpan.FromSeconds(5), false);
            await using var store = new SqliteSessionStore(options, TimeProvider.System);
            var before = Assert.IsType<SessionRead>(await store.ReadAsync(sessionId, token));
            var intent = Assert.Single(before.Journal.Select(e => e.Payload).OfType<ToolInvocationPrepared>());
            Assert.DoesNotContain(before.Journal, e => e.Payload is ToolCompleted);
            var model = new ScriptedModel();
            var runtime = Runtime(root.FullName, store, model);
            try
            {
                var session = await runtime.OpenSessionAsync(sessionId, token);
                var after = Assert.IsType<SessionRead>(await store.ReadAsync(sessionId, token));
                var outcome = Assert.Single(after.Journal.Select(e => e.Payload).OfType<ToolCompleted>()).Result;
                Assert.Equal(intent.Invocation.InvocationId, outcome.InvocationId);
                Assert.Equal(ToolStatus.Unknown, outcome.Status);
                Assert.Equal(SideEffectState.Unknown, outcome.SideEffectState);
                Assert.Equal(RecoveryGuidance.RequiresReconciliation, outcome.Error?.Recovery);
                var error = await Assert.ThrowsAsync<AgentRuntimeException>(() => session.SubmitAsync(Command(sessionId, Start()), token));
                Assert.Equal(ErrorCode.SessionQuarantined, error.Error.Code);
                Assert.Empty(model.Requests);
                Assert.Equal(childPid.ToString(System.Globalization.CultureInfo.InvariantCulture), File.ReadAllText(marker));
                Assert.Equal(ShutdownStatus.ShutdownIncomplete, (await session.CloseAsync()).Status);
            }
            finally
            {
                try { await runtime.DisposeAsync(); }
                catch (AgentRuntimeException ex) when (ex.Error.Code == ErrorCode.ShutdownIncomplete) { }
            }
        }
        finally
        {
            if (process is not null)
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                    await process.WaitForExitAsync();
                }
                process.Dispose();
            }
            KillFixture(childPid);
            root.Delete(true);
        }
    }

    private sealed class HeldIntentStore(SqliteSessionStore real) : IVerifiedDurableStore
    {
        public SessionCommit? Intent { get; private set; }
        public CommitResult? Acknowledgement { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<DurableStoreVerification> VerifyDurabilityAsync(CancellationToken token) =>
            real.VerifyDurabilityAsync(token);
        public ValueTask<SessionRead?> ReadAsync(Guid id, CancellationToken token) => real.ReadAsync(id, token);
        public ValueTask<CommitResult> ResolveCommitAsync(Guid id, Guid commitId, CancellationToken token) =>
            real.ResolveCommitAsync(id, commitId, token);

        public async ValueTask<CommitResult> CommitAsync(SessionCommit commit, CancellationToken token)
        {
            var result = await real.CommitAsync(commit, token);
            if (commit.Events.Any(e => e.Payload is ToolInvocationPrepared))
            {
                Assert.Equal(CommitStatus.Committed, result.Status);
                Intent = commit;
                Acknowledgement = result;
                Entered.TrySetResult();
                await Release.Task;
            }
            return result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_real_intent_ack_cannot_dispatch_after_interrupt_or_close(bool close)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("sharpharness-late-");
        try
        {
            var file = Path.Combine(root.FullName, "sample.txt");
            File.WriteAllText(file, "before\n");
            var model = new ScriptedModel();
            model.Calls(Call(0, CodingToolIds.ApplyPatch, JsonSerializer.Serialize(new { patch = Patch })));
            await using var store = new SqliteSessionStore(new(Path.Combine(root.FullName, "store.sqlite"),
                TimeSpan.FromSeconds(5), true), TimeProvider.System);
            var held = new HeldIntentStore(store);
            var runtime = Runtime(root.FullName, held, model);
            try
            {
                var session = await runtime.CreateSessionAsync(Guid.NewGuid(), token);
                var command = Command(session.SessionId, Start());
                var receipt = await session.SubmitAsync(command, token);
                var approval = await UntilApproval(session, token);
                await session.SubmitAsync(Command(session.SessionId, new ResolveApproval(approval, ApprovalDecision.Allow)), token);
                await held.Entered.Task.WaitAsync(token);
                if (close)
                {
                    // The native transaction has completed but its acknowledgement is held.
                    // CloseAsync completes its bounded grace period without dispatching it.
                    var stopped = await session.CloseAsync().WaitAsync(token);
                    Assert.Equal(ShutdownStatus.ShutdownIncomplete, stopped.Status);
                    Assert.Equal("before\n", File.ReadAllText(file));
                    held.Release.TrySetResult();
                }
                else
                {
                    var interrupt = session.SubmitAsync(Command(session.SessionId,
                        new InterruptTurn(receipt.TurnId!.Value)), token);
                    // Actor mailbox duplicate receipt serves as an acknowledgement-independent barrier.
                    Assert.Equal(receipt, await session.SubmitAsync(command, token));
                    Assert.False(interrupt.IsCompleted);
                    Assert.Equal("before\n", File.ReadAllText(file));
                    held.Release.TrySetResult();
                    Assert.Equal(ReceiptStatus.Accepted, (await interrupt).Status);
                }
                var facts = await UntilTerminal(session, receipt.TurnId!.Value, token);
                Assert.Single(facts.Select(e => e.Payload).OfType<ToolInvocationPrepared>());
                var result = Assert.Single(facts.Select(e => e.Payload).OfType<ToolCompleted>()).Result;
                Assert.Equal(ToolStatus.Cancelled, result.Status);
                Assert.Equal(SideEffectState.None, result.SideEffectState);
                Assert.Equal("before\n", File.ReadAllText(file));
                var durable = Assert.IsType<SessionRead>(await store.ReadAsync(session.SessionId, token));
                Assert.Single(durable.Journal.Select(e => e.Payload).OfType<TurnCompleted>());
                Assert.Equal(receipt, await session.SubmitAsync(command, token));
                if (!close)
                    Assert.Equal(ShutdownStatus.Closed, (await session.CloseAsync()).Status);
            }
            finally
            {
                held.Release.TrySetResult();
                try { await runtime.DisposeAsync(); }
                catch (AgentRuntimeException ex) when (ex.Error.Code == ErrorCode.ShutdownIncomplete) { }
            }
        }
        finally { root.Delete(true); }
    }

    // The wrapper counts the real executor entry and records the real trusted
    // validator's results; it does not fabricate scopes or tool outcomes.
    private sealed class CountedCoding : IToolRegistry, IToolValidator
    {
        private readonly CodingTools _coding;
        private int _executions;
        public int Executions => Volatile.Read(ref _executions);
        public ConcurrentQueue<ToolValidation> Validations { get; } = new();
        public ImmutableArray<ToolRegistration> Registrations { get; }

        public CountedCoding(string root)
        {
            _coding = new(new(root), Options, new(Options.CleanupGracePeriod, true));
            Registrations = _coding.Registrations.Select(r => r with
            {
                Tool = new CountedTool(this, r.Tool)
            }).ToImmutableArray();
        }

        public async ValueTask<ToolValidation> ValidateAsync(ToolRegistration registration, ModelToolCall call,
            CancellationToken token)
        {
            var original = _coding.Registrations.Single(r => r.Tool.Definition.ToolId == registration.Tool.Definition.ToolId);
            var result = await _coding.ValidateAsync(original, call, token);
            Validations.Enqueue(result);
            return result;
        }

        private sealed class CountedTool(CountedCoding owner, IAgentTool inner) : IAgentTool
        {
            public ToolDefinition Definition => inner.Definition;
            public ValueTask<ToolExecutionResult> ExecuteAsync(ToolExecutionRequest request, CancellationToken token)
            {
                Interlocked.Increment(ref owner._executions);
                return inner.ExecuteAsync(request, token);
            }
        }
    }

    [Fact]
    public async Task Killed_cli_with_pending_approval_invalidates_binding_without_replay()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("sharpharness-pending-approval-");
        Process? process = null;
        try
        {
            var file = Path.Combine(root.FullName, "sample.txt");
            File.WriteAllText(file, "before\n");
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var cli = Path.Combine(RepositoryLayout.Root(), "src", "SharpHarness.Cli", "bin",
                configuration, "net10.0", "SharpHarness.Cli.dll");
            var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { cli, "--workspace", root.FullName, "--approval-timeout", "120" })
                info.ArgumentList.Add(arg);
            process = Process.Start(info)!;
            Guid sessionId;
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(token);
                Assert.NotNull(line);
                if (line.StartsWith("Session: ", StringComparison.Ordinal))
                {
                    sessionId = Guid.Parse(line["Session: ".Length..]);
                    break;
                }
            }
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                tool = CodingToolIds.ApplyPatch, arguments = new { patch = Patch }
            }));
            await process.StandardInput.FlushAsync(token);
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(token);
                Assert.NotNull(line);
                // This message is produced only after the committed ApprovalRequested.
                if (line.StartsWith("Approval required for exact invocation: ", StringComparison.Ordinal))
                    break;
            }
            // No answer sent and no graceful Close: leave the approval unresolved.
            process.Kill(true);
            await process.WaitForExitAsync(token);
            var options = new SqliteSessionStoreOptions(Path.Combine(root.FullName, ".sharpharness", "store.sqlite"),
                TimeSpan.FromSeconds(5), false);
            await using var store = new SqliteSessionStore(options, TimeProvider.System);
            var before = Assert.IsType<SessionRead>(await store.ReadAsync(sessionId, token));
            var pending = Assert.Single(before.Journal.Select(e => e.Payload).OfType<ApprovalRequested>()).Binding;
            Assert.DoesNotContain(before.Journal, e => e.Payload is ApprovalResolved or ApprovalInvalidated
                or ToolInvocationPrepared or ToolCompleted or TurnCompleted);
            var model = new ScriptedModel();
            var counted = new CountedCoding(root.FullName);
            await using var runtime = Runtime(root.FullName, store, model, counted, counted);
            var session = await runtime.OpenSessionAsync(sessionId, token);
            var recovered = Assert.IsType<SessionRead>(await store.ReadAsync(sessionId, token));
            var invalidated = Assert.Single(recovered.Journal.Select(e => e.Payload).OfType<ApprovalInvalidated>());
            Assert.Equal(pending.ApprovalId, invalidated.ApprovalId);
            Assert.Equal(pending.InvocationId, invalidated.InvocationId);
            Assert.Contains(invalidated.Error.Code, new[] { ErrorCode.Cancelled, ErrorCode.ApprovalExpired });
            var tool = Assert.Single(recovered.Journal.Select(e => e.Payload).OfType<ToolCompleted>()).Result;
            Assert.Equal(pending.InvocationId, tool.InvocationId);
            Assert.Equal(ToolStatus.Cancelled, tool.Status);
            Assert.Equal(SideEffectState.None, tool.SideEffectState);
            var terminal = Assert.Single(recovered.Journal.Select(e => e.Payload).OfType<TurnCompleted>());
            Assert.Equal(pending.TurnId, terminal.TurnId);
            var stale = await session.SubmitAsync(Command(sessionId, new ResolveApproval(pending, ApprovalDecision.Allow)), token);
            Assert.Equal(ReceiptStatus.Rejected, stale.Status);
            Assert.Contains(stale.Error!.Code, new[] { ErrorCode.NoActiveTurn, ErrorCode.ApprovalNotFound, ErrorCode.ApprovalExpired });
            var after = Assert.IsType<SessionRead>(await store.ReadAsync(sessionId, token));
            Assert.DoesNotContain(after.Journal, e => e.Payload is ApprovalResolved or ToolInvocationPrepared);
            Assert.Single(after.Journal.Select(e => e.Payload).OfType<ToolCompleted>());
            Assert.Single(after.Journal.Select(e => e.Payload).OfType<TurnCompleted>());
            Assert.Empty(model.Requests);
            Assert.Empty(counted.Validations);
            Assert.Equal(0, counted.Executions);
            Assert.Equal("before\n", File.ReadAllText(file));
            Assert.Equal(ShutdownStatus.Closed, (await session.CloseAsync()).Status);
        }
        finally
        {
            if (process is not null)
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                    await process.WaitForExitAsync();
                }
                process.Dispose();
            }
            root.Delete(true);
        }
    }

    [Fact]
    public async Task Scope_changes_between_successful_post_approval_check_and_dispatch_check()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("sharpharness-second-scope-");
        try
        {
            var original = Path.Combine(root.FullName, "original.txt");
            var replacement = Path.Combine(root.FullName, "replacement.txt");
            var link = Path.Combine(root.FullName, "sample.txt");
            File.WriteAllText(original, "before\n");
            File.WriteAllText(replacement, "before\n");
            // Relative targets stay inside the bound canonical root even on macOS,
            // where the temporary directory spelling can have a /var alias.
            File.CreateSymbolicLink(link, Path.GetFileName(original));
            var model = new ScriptedModel();
            model.Calls(Call(0, CodingToolIds.ApplyPatch, JsonSerializer.Serialize(new { patch = Patch })));
            model.Final();
            var counted = new CountedCoding(root.FullName);
            await using var store = new SqliteSessionStore(new(Path.Combine(root.FullName, "store.sqlite"),
                TimeSpan.FromSeconds(5), true), TimeProvider.System);
            var held = new HeldIntentStore(store);
            await using var runtime = Runtime(root.FullName, held, model, counted, counted);
            var session = await runtime.CreateSessionAsync(Guid.NewGuid(), token);
            var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), token);
            var approval = await UntilApproval(session, token);
            try
            {
                Assert.Equal(ReceiptStatus.Accepted, (await session.SubmitAsync(Command(session.SessionId,
                    new ResolveApproval(approval, ApprovalDecision.Allow)), token)).Status);
                // The first post-approval re-resolution must have succeeded to
                // reach this durable intent transaction. Its ACK is still held,
                // so the second (pre-dispatch) validation cannot have begun.
                await held.Entered.Task.WaitAsync(token);
                var checks = counted.Validations.ToArray();
                Assert.Equal(2, checks.Length);
                Assert.All(checks, c =>
                {
                    Assert.Null(c.Error);
                    Assert.True(approval.Scope.SequenceEqual(c.Value!.Scope));
                });
                Assert.Equal(0, counted.Executions);
                File.Delete(link);
                File.CreateSymbolicLink(link, Path.GetFileName(replacement));
                held.Release.TrySetResult();
                var facts = await UntilTerminal(session, receipt.TurnId!.Value, token);
                checks = counted.Validations.ToArray();
                Assert.Equal(3, checks.Length);
                Assert.Null(checks[2].Error); // A valid *different* in-workspace scope.
                Assert.NotNull(checks[2].Value);
                Assert.False(approval.Scope.SequenceEqual(checks[2].Value!.Scope));
                Assert.EndsWith("replacement.txt", Assert.Single(checks[2].Value!.Scope).Resource);
                var intent = Assert.Single(facts.Select(e => e.Payload).OfType<ToolInvocationPrepared>());
                Assert.Equal(approval.InvocationId, intent.Invocation.InvocationId);
                var invalidated = Assert.Single(facts.Select(e => e.Payload).OfType<ApprovalInvalidated>());
                Assert.Equal(approval.ApprovalId, invalidated.ApprovalId);
                var outcome = Assert.Single(facts.Select(e => e.Payload).OfType<ToolCompleted>()).Result;
                Assert.Equal(approval.InvocationId, outcome.InvocationId);
                Assert.Equal(ToolStatus.Rejected, outcome.Status);
                Assert.Equal(ErrorCode.ApprovalMismatch, outcome.Error?.Code);
                Assert.Equal(SideEffectState.None, outcome.SideEffectState);
                Assert.Equal(0, counted.Executions);
                Assert.Equal("before\n", File.ReadAllText(original));
                Assert.Equal("before\n", File.ReadAllText(replacement));
                Assert.Equal("before\n", File.ReadAllText(link));
                var durable = Assert.IsType<SessionRead>(await store.ReadAsync(session.SessionId, token));
                Assert.Single(durable.Journal.Select(e => e.Payload).OfType<ToolCallRegistered>());
                Assert.Single(durable.Journal.Select(e => e.Payload).OfType<ToolCompleted>());
            }
            finally { held.Release.TrySetResult(); }
            Assert.Equal(ShutdownStatus.Closed, (await session.CloseAsync()).Status);
        }
        finally { root.Delete(true); }
    }

    // The store interface returns one result per call, so a duplicate mailbox
    // delivery must be injected at the Actor's real acknowledgement boundary.
    // Reflection is test-only; no new production callback or public API.
    private static async Task<T> OnActor<T>(IAgentSession session, Func<T> action, CancellationToken token)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action work = () =>
        {
            try { answer.TrySetResult(action()); }
            catch (Exception ex) { answer.TrySetException(ex); }
        };
        Assert.Equal(true, session.GetType().GetMethod("Post", flags)!.Invoke(session, [work]));
        return await answer.Task.WaitAsync(token);
    }

    [Fact]
    public async Task Duplicate_real_intent_ack_after_committed_terminal_is_ignored_by_actor()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("sharpharness-duplicate-ack-");
        try
        {
            var file = Path.Combine(root.FullName, "sample.txt");
            File.WriteAllText(file, "before\n");
            var model = new ScriptedModel();
            model.Calls(Call(0, CodingToolIds.ApplyPatch, JsonSerializer.Serialize(new { patch = Patch })));
            model.Final();
            var counted = new CountedCoding(root.FullName);
            await using var store = new SqliteSessionStore(new(Path.Combine(root.FullName, "store.sqlite"),
                TimeSpan.FromSeconds(5), true), TimeProvider.System);
            var held = new HeldIntentStore(store);
            await using var runtime = Runtime(root.FullName, held, model, counted, counted);
            var session = await runtime.CreateSessionAsync(Guid.NewGuid(), token);
            var receipt = await session.SubmitAsync(Command(session.SessionId, Start()), token);
            var approval = await UntilApproval(session, token);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var actorType = session.GetType();
            var inFlight = actorType.GetField("_inFlight", flags)!;
            var image = actorType.GetField("_image", flags)!;
            var finish = actorType.GetMethod("FinishCommit", flags)!;
            try
            {
                await session.SubmitAsync(Command(session.SessionId, new ResolveApproval(approval, ApprovalDecision.Allow)), token);
                await held.Entered.Task.WaitAsync(token);
                var captured = await OnActor(session, () => (Work: inFlight.GetValue(session), Before: image.GetValue(session)), token);
                Assert.NotNull(captured.Work);
                Assert.NotNull(captured.Before);
                Assert.NotNull(held.Intent);
                Assert.NotNull(held.Acknowledgement);
                held.Release.TrySetResult();
                var facts = await UntilTerminal(session, receipt.TurnId!.Value, token);
                Assert.Equal(TurnStatus.Completed, Assert.Single(facts.Select(e => e.Payload).OfType<TurnCompleted>()).Status);
                Assert.Equal(1, counted.Executions);
                Assert.Equal("after\n", File.ReadAllText(file));
                var before = Assert.IsType<SessionRead>(await store.ReadAsync(session.SessionId, token));
                var actorBefore = await OnActor(session, () => WireCodec.Fingerprint((SessionRead)image.GetValue(session)!), token);
                // Obtain an actual duplicate result from the same SQLite commit,
                // then deliver it to the very same original CommitWork.
                var duplicate = await store.CommitAsync(held.Intent!, token);
                Assert.Equal(held.Acknowledgement, duplicate);
                var actorAfter = await OnActor(session, () =>
                {
                    finish.Invoke(session, [captured.Work, captured.Before, held.Intent, duplicate]);
                    finish.Invoke(session, [captured.Work, captured.Before, held.Intent, duplicate]);
                    return WireCodec.Fingerprint((SessionRead)image.GetValue(session)!);
                }, token);
                Assert.Equal(actorBefore, actorAfter);
                var after = Assert.IsType<SessionRead>(await store.ReadAsync(session.SessionId, token));
                Assert.Equal(WireCodec.Fingerprint(before), WireCodec.Fingerprint(after));
                Assert.Equal(before.Version, after.Version);
                Assert.Equal(before.LastSequence, after.LastSequence);
                Assert.Single(after.Journal.Select(e => e.Payload).OfType<TurnCompleted>());
                Assert.Single(after.Journal.Select(e => e.Payload).OfType<ToolCompleted>());
                Assert.Single(after.Journal.Select(e => e.Payload).OfType<ToolInvocationPrepared>());
                Assert.Equal(1, counted.Executions);
                Assert.Equal("after\n", File.ReadAllText(file));
            }
            finally { held.Release.TrySetResult(); }
            Assert.Equal(ShutdownStatus.Closed, (await session.CloseAsync()).Status);
        }
        finally { root.Delete(true); }
    }
}
