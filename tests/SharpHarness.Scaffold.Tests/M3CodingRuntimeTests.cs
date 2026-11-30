// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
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
    private static AgentRuntime Runtime(string root, SqliteSessionStore store, ScriptedModel model,
        IToolValidator? validator = null)
    {
        var coding = new CodingTools(new(root), Options, new(Options.CleanupGracePeriod, true));
        var policy = new CodingPolicy(new(true, [
            new(CodingCapabilities.WorkspaceRead, PolicyVerdict.Ask),
            new(CodingCapabilities.WorkspaceWrite, PolicyVerdict.Ask),
            new(CodingCapabilities.ShellExecute, PolicyVerdict.Ask),
            new(CodingCapabilities.GitStatus, PolicyVerdict.Ask)]));
        return new(model, coding, validator ?? coding, policy, store, [], TimeProvider.System, Options);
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
}
