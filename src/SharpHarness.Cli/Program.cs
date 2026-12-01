// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SharpHarness.Abstractions;
using SharpHarness.Coding;
using SharpHarness.Core;
using SharpHarness.Infrastructure;

namespace SharpHarness.Cli;

internal static class Program
{
    private const string Disclosure =
        "SharpHarness M3 CLI (deterministic local scripted model; no real provider adapter).\n" +
        "No OS sandbox. Policy is authorization, not isolation; shell commands may escape the workspace or use the network. " +
        "There is no confinement of arbitrary in-process code, complete TOCTOU/symlink protection, prompt-injection immunity, " +
        "exactly-once tool execution, or cross-process proof that orphaned work stopped. Unknown effects are not auto-retried. " +
        "Process-tree termination is best effort; detached or inaccessible children may remain. Process-kill testing is not power-loss testing. " +
        "--no-persist cannot enable External tools.";

    internal static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        try { return await RunAsync(args, Console.In, Console.Out, stop.Token).ConfigureAwait(false); }
        finally { Console.CancelKeyPress -= cancel; }
    }

    internal sealed record Settings(string Workspace, string Database, RuntimeOptions Runtime,
        CodingAuthorizationOptions Authorization, Guid? Session, bool NoPersist, TimeSpan BusyTimeout);

    internal static Settings Parse(string[] args)
    {
        string? workspace = null;
        string? database = null;
        Guid? session = null;
        var noPersist = false;
        var busyTimeout = TimeSpan.FromSeconds(5);
        var options = new RuntimeOptions(32, 1024, 262144, 262144, 1048576,
            TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(15), TimeSpan.FromSeconds(10));
        var grants = new Dictionary<string, PolicyVerdict>(StringComparer.Ordinal)
        {
            [CodingCapabilities.WorkspaceRead] = PolicyVerdict.Ask,
            [CodingCapabilities.WorkspaceWrite] = PolicyVerdict.Ask,
            [CodingCapabilities.ShellExecute] = PolicyVerdict.Ask,
            [CodingCapabilities.GitStatus] = PolicyVerdict.Ask,
            [CodingCapabilities.WorkspaceOutside] = PolicyVerdict.Deny,
            [CodingCapabilities.Network] = PolicyVerdict.Deny,
            [CodingCapabilities.Credentials] = PolicyVerdict.Deny,
            [CodingCapabilities.GitDestructive] = PolicyVerdict.Deny
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var seenGrants = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var flag = args[i];
            if (flag != "--grant" && !seen.Add(flag))
                throw new ArgumentException("Duplicate option.");
            string Next() => ++i < args.Length ? args[i] : throw new ArgumentException("Missing option value.");
            switch (flag)
            {
                case "--workspace": workspace = Next(); break;
                case "--database": database = Next(); break;
                case "--session":
                    if (!Guid.TryParseExact(Next(), "D", out var id) || id == Guid.Empty)
                        throw new ArgumentException("Invalid session ID.");
                    session = id;
                    break;
                case "--no-persist": noPersist = true; break;
                case "--busy-timeout": busyTimeout = Seconds(Next()); break;
                case "--grant":
                {
                    var parts = Next().Split('=');
                    if (parts.Length != 2 || !seenGrants.Add(parts[0]) ||
                        parts[0] is not (CodingCapabilities.WorkspaceRead or CodingCapabilities.WorkspaceWrite or
                            CodingCapabilities.ShellExecute or CodingCapabilities.GitStatus))
                        throw new ArgumentException("Invalid or restricted grant.");
                    var verdict = parts[1] switch
                    {
                        "allow" => PolicyVerdict.Allow,
                        "ask" => PolicyVerdict.Ask,
                        "deny" => PolicyVerdict.Deny,
                        _ => throw new ArgumentException("Unknown grant verdict.")
                    };
                    if (verdict == PolicyVerdict.Allow && parts[0] != CodingCapabilities.WorkspaceRead)
                        throw new ArgumentException("Write, shell and Git require approval.");
                    grants[parts[0]] = verdict;
                    break;
                }
                case "--approval-timeout": options = options with { ApprovalTimeout = Seconds(Next()) }; break;
                case "--tool-timeout": options = options with { ToolTimeout = Seconds(Next()) }; break;
                case "--cleanup-grace": options = options with { CleanupGracePeriod = Seconds(Next()) }; break;
                case "--model-timeout": options = options with { ModelTimeout = Seconds(Next()) }; break;
                case "--command-queue-capacity": options = options with { CommandQueueCapacity = Positive(Next()) }; break;
                case "--subscriber-buffer": options = options with { MaxSubscriberBuffer = Positive(Next()) }; break;
                case "--max-argument-bytes": options = options with { MaxArgumentBytes = Positive(Next()) }; break;
                case "--max-tool-output-bytes": options = options with { MaxToolOutputBytes = Positive(Next()) }; break;
                case "--max-model-response-bytes": options = options with { MaxModelResponseBytes = Positive(Next()) }; break;
                default: throw new ArgumentException("Unknown option.");
            }
        }
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
            throw new ArgumentException("An existing --workspace is required.");
        workspace = Path.GetFullPath(workspace);
        if (database is not null && string.IsNullOrWhiteSpace(database))
            throw new ArgumentException("Invalid database path.");
        database ??= Path.Combine(workspace, ".sharpharness", "store.sqlite");
        return new(workspace, database, options, new(true,
            grants.OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new CapabilityGrant(g.Key, g.Value)).ToImmutableArray()),
            session, noPersist, busyTimeout);
    }

    private static int Positive(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number : throw new ArgumentException("Expected a positive integer.");

    private static TimeSpan Seconds(string value)
    {
        if (!double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ||
            !double.IsFinite(number) || number <= 0 || number * 1000 > uint.MaxValue - 1)
            throw new ArgumentException("Expected positive finite seconds.");
        var result = TimeSpan.FromSeconds(number);
        return result > TimeSpan.Zero ? result : throw new ArgumentException("Timeout too small.");
    }

    internal static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, CancellationToken token)
    {
        await output.WriteLineAsync(Disclosure).ConfigureAwait(false);
        if (args is ["--help"])
        {
            await output.WriteLineAsync(
                "--workspace <path> [--database <path>] [--session <guid>] [--grant <capability>=allow|ask|deny] " +
                "[--busy-timeout <seconds>] [--approval-timeout <seconds>] [--tool-timeout <seconds>] [--cleanup-grace <seconds>] " +
                "[--model-timeout <seconds>] [--command-queue-capacity <n>] [--subscriber-buffer <n>] " +
                "[--max-argument-bytes <n>] [--max-tool-output-bytes <n>] [--max-model-response-bytes <n>] [--no-persist]\n" +
                "Enter one JSON object per turn: {\"tool\":\"read_file\",\"arguments\":{\"path\":\"README.md\"}}. " +
                "Approve each exact requested invocation with 'yes'; anything else denies. EOF exits.").ConfigureAwait(false);
            return 0;
        }

        SqliteSessionStore? store = null;
        AgentRuntime? runtime = null;
        var code = 0;
        var stopped = true;
        try
        {
            var settings = Parse(args);
            if (settings.NoPersist)
            {
                await output.WriteLineAsync("ExternalExecutionNotSupported: coding tools require verified durable persistence.").ConfigureAwait(false);
                return 2;
            }
            var clock = TimeProvider.System;
            store = new(new(settings.Database, settings.BusyTimeout, true), clock);
            var tools = new CodingTools(new(settings.Workspace), settings.Runtime,
                new(settings.Runtime.CleanupGracePeriod, true), settings.Database);
            var policy = new CodingPolicy(settings.Authorization);
            // Validate options and protected paths before creating the store directory.
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(settings.Database))!);
            var verification = await store.VerifyDurabilityAsync(token).ConfigureAwait(false);
            await output.WriteLineAsync($"SQLite WAL/FULL: {verification.WalEnabled}/{verification.SynchronousFull}").ConfigureAwait(false);
            var model = new LocalScriptModel();
            runtime = new AgentRuntime(model, tools, tools, policy, store, [], clock, settings.Runtime);
            var session = settings.Session is { } id
                ? await runtime.OpenSessionAsync(id, token).ConfigureAwait(false)
                : await runtime.CreateSessionAsync(Guid.NewGuid(), token).ConfigureAwait(false);
            stopped = false;
            await output.WriteLineAsync("Session: " + session.SessionId.ToString("D")).ConfigureAwait(false);
            // Unknown history is visible to the operator; no prior invocation is replayed.
            if (settings.Session is not null && await store.ReadAsync(session.SessionId, token).ConfigureAwait(false) is { } history &&
                history.Journal.Any(e => e.Payload is ToolCompleted { Result.Status: ToolStatus.Unknown }))
                await output.WriteLineAsync("Retained Unknown effect: RequiresReconciliation; no automatic retry.").ConfigureAwait(false);

            while (!token.IsCancellationRequested)
            {
                await output.WriteLineAsync("Tool JSON (EOF to exit):").ConfigureAwait(false);
                var line = await input.ReadLineAsync(token).ConfigureAwait(false);
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                if (System.Text.Encoding.UTF8.GetByteCount(line) > settings.Runtime.MaxArgumentBytes)
                {
                    await output.WriteLineAsync("InvalidToolArguments").ConfigureAwait(false);
                    continue;
                }
                ModelToolCall call;
                try { call = ParseCall(line); }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException)
                {
                    await output.WriteLineAsync("InvalidToolArguments").ConfigureAwait(false);
                    continue;
                }
                var before = await store.ReadAsync(session.SessionId, token).ConfigureAwait(false);
                model.Set(call);
                var elapsed = TimeSpan.FromMilliseconds(Math.Min(uint.MaxValue - 1d,
                    settings.Runtime.ApprovalTimeout.TotalMilliseconds + settings.Runtime.ToolTimeout.TotalMilliseconds +
                    settings.Runtime.ModelTimeout.TotalMilliseconds * 2 + settings.Runtime.CleanupGracePeriod.TotalMilliseconds));
                var command = new AgentCommand(new(1, 0), session.SessionId, Guid.NewGuid(),
                    new StartTurn([new TextPart("Run the explicitly selected local scripted tool.")],
                        new TurnBudget(4, 1, 1000000, elapsed)));
                var receipt = await session.SubmitAsync(command, token).ConfigureAwait(false);
                if (receipt.Status != ReceiptStatus.Accepted || receipt.TurnId is null)
                {
                    await output.WriteLineAsync("Command rejected: " + receipt.Error?.Code).ConfigureAwait(false);
                    code = 1;
                    continue;
                }
                if (!await ObserveTurnAsync(session, receipt.TurnId.Value, before?.LastSequence ?? 0,
                    settings.Runtime.MaxSubscriberBuffer, input, output, token).ConfigureAwait(false))
                    code = 1;
            }
            var closed = await session.CloseAsync().ConfigureAwait(false);
            stopped = closed.Status != ShutdownStatus.ShutdownIncomplete;
            if (!stopped)
            {
                await output.WriteLineAsync("ShutdownIncomplete: RequiresOperator.").ConfigureAwait(false);
                code = 1;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { code = 1; }
        catch (AgentRuntimeException ex)
        {
            await output.WriteLineAsync($"{ex.Error.Code}: {ex.Error.Recovery}").ConfigureAwait(false);
            code = 1;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await output.WriteLineAsync("InvalidArgument or local I/O failure. See --help.").ConfigureAwait(false);
            code = 2;
        }
        finally
        {
            if (runtime is not null)
            {
                try
                {
                    await runtime.DisposeAsync().ConfigureAwait(false);
                    stopped = true;
                }
                catch (AgentRuntimeException)
                {
                    stopped = false;
                    code = 1;
                    await output.WriteLineAsync("ShutdownIncomplete: RequiresOperator.").ConfigureAwait(false);
                }
            }
            // Do not dispose a store beneath a still-running controlled operation.
            // On incomplete shutdown the CLI exits and the OS releases the lease.
            if (store is not null && stopped)
                await store.DisposeAsync().ConfigureAwait(false);
        }
        return code;
    }

    private static ModelToolCall ParseCall(string line)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
            !root.TryGetProperty("tool", out var tool) || tool.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("arguments", out var args) || args.ValueKind != JsonValueKind.Object ||
            string.IsNullOrWhiteSpace(tool.GetString()))
            throw new ArgumentException("Expected tool and arguments.");
        return new(Guid.NewGuid().ToString("D"), 0, tool.GetString()!, args.Clone());
    }

    private static async Task<bool> ObserveTurnAsync(IAgentSession session, Guid turn, long after, int buffer,
        TextReader input, TextWriter output, CancellationToken token)
    {
        ToolInvocation? invocation = null;
        var successful = true;
        await foreach (var note in session.SubscribeAsync(new(CursorKind.AfterSequence, after, buffer), token).ConfigureAwait(false))
        {
            if (note.Payload is not CommittedFact fact || fact.Event.TurnId != turn)
                continue;
            switch (fact.Event.Payload)
            {
                case ToolInvocationValidated valid:
                    invocation = valid.Invocation;
                    break;
                case ApprovalRequested approval:
                    var binding = approval.Binding;
                    // Display JSON rather than raw terminal escape sequences.
                    await output.WriteLineAsync("Approval required for exact invocation: " +
                        JsonSerializer.Serialize(new { binding.ToolId, binding.InvocationId, binding.ArgumentFingerprint,
                            binding.Scope, binding.Capabilities, Arguments = invocation?.Arguments })).ConfigureAwait(false);
                    await output.WriteLineAsync("Type 'yes' to allow this invocation, anything else to deny:").ConfigureAwait(false);
                    using (var expiry = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        var remaining = binding.ExpiresAt - DateTimeOffset.UtcNow;
                        if (remaining > TimeSpan.Zero)
                        {
                            expiry.CancelAfter(remaining);
                            string? answer = null;
                            try { answer = await input.ReadLineAsync(expiry.Token).ConfigureAwait(false); }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                            if (!expiry.IsCancellationRequested)
                                await session.SubmitAsync(new(new(1, 0), session.SessionId, Guid.NewGuid(),
                                    new ResolveApproval(binding, answer == "yes" ? ApprovalDecision.Allow : ApprovalDecision.Deny)), token).ConfigureAwait(false);
                        }
                    }
                    break;
                case ToolCompleted completed:
                    successful &= completed.Result.Status == ToolStatus.Succeeded;
                    await output.WriteLineAsync($"Tool {completed.Result.Status}: {completed.Result.Error?.Code} {completed.Result.Error?.Recovery}").ConfigureAwait(false);
                    foreach (var part in completed.Result.Content.OfType<TextPart>())
                        await output.WriteLineAsync(JsonSerializer.Serialize(part.Text)).ConfigureAwait(false);
                    break;
                case TurnCompleted terminal:
                    await output.WriteLineAsync($"Turn {terminal.Status}: {terminal.Error?.Code} {terminal.Error?.Recovery}").ConfigureAwait(false);
                    return successful && terminal.Status == TurnStatus.Completed;
            }
        }
        return false;
    }

    // Explicitly deterministic local model; no network, no credentials, no claim
    // that its synthetic token units are counts from an external provider.
    private sealed class LocalScriptModel : IAgentModelClient
    {
        private ModelToolCall? _next;
        internal void Set(ModelToolCall call) => Interlocked.Exchange(ref _next, call);
        public ModelCapabilities Capabilities { get; } = new(CapabilitySupport.Supported,
            CapabilitySupport.Unsupported, CapabilitySupport.Supported, CapabilitySupport.Unsupported,
            CapabilitySupport.Unsupported, 1000000);
        public ValueTask<long?> CountInputTokensAsync(ImmutableArray<Message> messages, ImmutableArray<ToolDefinition> tools,
            JsonElement? providerOptions, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<long?>(messages.Length + tools.Length);
        }
        public async IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            var call = Interlocked.Exchange(ref _next, null);
            yield return call is not null
                ? new ModelCompleted(new(new(MessageRole.Assistant, [new ToolCallPart(call)]), ModelFinishReason.ToolCalls,
                    new(request.InputTokens, 1)))
                : new ModelCompleted(new(new(MessageRole.Assistant, [new TextPart("Local scripted tool finished.")]),
                    ModelFinishReason.Stop, new(request.InputTokens, 1)));
        }
    }
}
