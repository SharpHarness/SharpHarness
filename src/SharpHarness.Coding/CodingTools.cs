// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using SharpHarness.Abstractions;

namespace SharpHarness.Coding;

// Host-composed immutable tool registry and trusted workspace validator.
// No executor is exposed as an alternate path through the Runtime.
public sealed class CodingTools : IToolRegistry, IToolValidator
{
    private readonly Workspace _workspace;
    private readonly RuntimeOptions _options;
    private readonly ProcessTerminationLimits _termination;
    public ImmutableArray<ToolRegistration> Registrations { get; }

    public CodingTools(WorkspaceOptions workspace, RuntimeOptions options, ProcessTerminationLimits termination,
        string? protectedDatabasePath = null)
    {
        _workspace = new(workspace, protectedDatabasePath);
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _termination = termination ?? throw new ArgumentNullException(nameof(termination));
        if (!termination.RequestProcessTreeTermination || termination.GracePeriod <= TimeSpan.Zero ||
            options.MaxToolOutputBytes <= 0)
            throw new ArgumentException("Positive process cleanup limits and tree termination are required.");
        Registrations =
        [
            Register(CodingToolIds.ReadFile, "Read UTF-8 workspace file", """{"path":{"type":"string"},"maxBytes":{"type":"integer"}}""", ["path"], [CodingCapabilities.WorkspaceRead]),
            Register(CodingToolIds.ListFiles, "List workspace files", """{"path":{"type":"string"}}""", [], [CodingCapabilities.WorkspaceRead]),
            Register(CodingToolIds.Search, "Search workspace text", """{"query":{"type":"string"},"path":{"type":"string"}}""", ["query"], [CodingCapabilities.WorkspaceRead]),
            Register(CodingToolIds.ApplyPatch, "Apply a unified text diff", """{"patch":{"type":"string"}}""", ["patch"], [CodingCapabilities.WorkspaceWrite]),
            Register(CodingToolIds.RunCommand, "Execute an argv process", """{"argv":{"type":"array","items":{"type":"string"}},"cwd":{"type":"string"}}""", ["argv"], [CodingCapabilities.ShellExecute]),
            Register(CodingToolIds.GitStatus, "Read Git status", """{"path":{"type":"string"}}""", [], [CodingCapabilities.GitStatus, CodingCapabilities.WorkspaceRead])
        ];
    }

    private ToolRegistration Register(string id, string description, string properties, string[] required,
        ImmutableArray<string> capabilities)
    {
        var schema = JsonSerializer.Deserialize<JsonElement>(
            "{\"type\":\"object\",\"properties\":" + properties + ",\"required\":" +
            JsonSerializer.Serialize(required) + ",\"additionalProperties\":false}");
        var definition = new ToolDefinition(id, "1.0", id, description, schema, capabilities);
        return new(new Tool(this, definition), ToolExecutionClass.External, capabilities);
    }

    private static AgentRuntimeException Invalid() =>
        new(new(ErrorCode.InvalidToolArguments, RecoveryGuidance.None));

    private static string String(JsonElement args, string name, string? fallback = null)
    {
        if (!args.TryGetProperty(name, out var value))
            return fallback ?? throw Invalid();
        if (value.ValueKind != JsonValueKind.String)
            throw Invalid();
        return value.GetString() ?? throw Invalid();
    }

    private static string[] Argv(JsonElement args)
    {
        var value = args.GetProperty("argv");
        if (value.ValueKind != JsonValueKind.Array)
            throw Invalid();
        var argv = value.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.String
            ? a.GetString() ?? throw Invalid() : throw Invalid()).ToArray();
        if (argv.Length == 0 || string.IsNullOrWhiteSpace(argv[0]) || argv.Any(s => s.Contains('\0')))
            throw Invalid();
        return argv;
    }

    private int ReadLimit(JsonElement args, int limit)
    {
        if (!args.TryGetProperty("maxBytes", out var max))
            return limit;
        if (max.ValueKind != JsonValueKind.Number || !max.TryGetInt32(out var n) || n <= 0)
            throw Invalid();
        return Math.Min(n, limit);
    }

    private static void ValidateKeys(JsonElement args, string[] allowed, string[] required)
    {
        if (args.ValueKind != JsonValueKind.Object)
            throw Invalid();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in args.EnumerateObject())
            if (!keys.Add(property.Name) || !allowed.Contains(property.Name, StringComparer.Ordinal))
                throw Invalid();
        if (!required.All(keys.Contains))
            throw Invalid();
    }

    private ImmutableArray<ResourceScope> Resolve(string tool, JsonElement args)
    {
        IEnumerable<string> paths;
        switch (tool)
        {
            case CodingToolIds.ReadFile:
                ValidateKeys(args, ["path", "maxBytes"], ["path"]);
                _ = ReadLimit(args, _options.MaxToolOutputBytes);
                paths = [_workspace.Resolve(String(args, "path"))];
                break;
            case CodingToolIds.ListFiles:
                ValidateKeys(args, ["path"], []);
                paths = [_workspace.Resolve(String(args, "path", "."))];
                break;
            case CodingToolIds.GitStatus:
            {
                ValidateKeys(args, ["path"], []);
                var requested = _workspace.Resolve(String(args, "path", "."));
                var repository = _workspace.GitRepository(requested);
                paths = [requested, repository.Root, repository.GitDirectory];
                break;
            }
            case CodingToolIds.Search:
                ValidateKeys(args, ["query", "path"], ["query"]);
                if (String(args, "query").Length == 0)
                    throw Invalid();
                paths = [_workspace.Resolve(String(args, "path", "."))];
                break;
            case CodingToolIds.ApplyPatch:
                ValidateKeys(args, ["patch"], ["patch"]);
                paths = UnifiedPatch.Parse(String(args, "patch"), _workspace).Paths;
                break;
            case CodingToolIds.RunCommand:
                ValidateKeys(args, ["argv", "cwd"], ["argv"]);
                _ = Argv(args);
                paths = [_workspace.Resolve(String(args, "cwd", "."), mutation: true)];
                break;
            default: throw Invalid();
        }
        return paths.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => new ResourceScope(ResourceScopeKinds.Workspace, p)).ToImmutableArray();
    }

    public ValueTask<ToolValidation> ValidateAsync(ToolRegistration registration, ModelToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var known = Registrations.SingleOrDefault(r => ReferenceEquals(r.Tool, registration.Tool));
            if (known is null || registration.ExecutionClass != ToolExecutionClass.External ||
                known.Tool.Definition.Name != call.ToolName ||
                !known.TrustedCapabilities.SequenceEqual(registration.TrustedCapabilities))
                throw Invalid();
            var scope = Resolve(call.ToolName, call.Arguments);
            return ValueTask.FromResult(new ToolValidation(
                new(call.Arguments.Clone(), scope, known.TrustedCapabilities), null));
        }
        catch (AgentRuntimeException ex) { return ValueTask.FromResult(new ToolValidation(null, ex.Error)); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
            JsonException or IOException or UnauthorizedAccessException or FormatException)
        {
            return ValueTask.FromResult(new ToolValidation(null,
                new(ErrorCode.InvalidToolArguments, RecoveryGuidance.None)));
        }
    }

    private static ToolExecutionResult Success(string text, bool truncated = false, bool changed = false) =>
        new(ToolStatus.Succeeded, [new TextPart(text)], null, null, truncated,
            changed ? SideEffectState.Confirmed : SideEffectState.None);
    private static ToolExecutionResult Failure(ErrorCode code, bool possibleEffect) =>
        new(possibleEffect ? ToolStatus.Unknown : ToolStatus.Failed, [], null,
            new(code, possibleEffect ? RecoveryGuidance.RequiresReconciliation : RecoveryGuidance.None),
            false, possibleEffect ? SideEffectState.Unknown : SideEffectState.None);

    private sealed class Tool(CodingTools owner, ToolDefinition definition) : IAgentTool
    {
        public ToolDefinition Definition { get; } = definition;
        public ValueTask<ToolExecutionResult> ExecuteAsync(ToolExecutionRequest request, CancellationToken cancellationToken) =>
            owner.ExecuteAsync(Definition.ToolId, request, cancellationToken);
    }

    private async ValueTask<ToolExecutionResult> ExecuteAsync(string tool, ToolExecutionRequest request, CancellationToken token)
    {
        var possibleEffect = false;
        void Started() => possibleEffect = true;
        try
        {
            token.ThrowIfCancellationRequested();
            var invocation = request.Invocation;
            var args = invocation.Arguments;
            // Adapter defense in depth: use only the currently resolved,
            // approved paths, never reinterpret untrusted lexical paths in I/O.
            if (tool != invocation.ToolId || invocation.ToolVersion != "1.0" ||
                !Resolve(tool, args).SequenceEqual(invocation.Scope))
                return Failure(ErrorCode.ScopeUnresolved, false);
            var limit = request.MaxOutputBytes;
            switch (tool)
            {
                case CodingToolIds.ReadFile:
                {
                    var (text, truncated) = await ReadTextAsync(invocation.Scope[0].Resource,
                        ReadLimit(args, limit), token).ConfigureAwait(false);
                    return Success(text, truncated);
                }
                case CodingToolIds.ListFiles:
                case CodingToolIds.Search:
                {
                    var output = new StringBuilder();
                    var bytes = 0;
                    var truncated = false;
                    bool Append(string line)
                    {
                        var count = Encoding.UTF8.GetByteCount(line) + 1;
                        if (count > limit - bytes)
                        {
                            truncated = true;
                            return false;
                        }
                        output.Append(line).Append('\n');
                        bytes += count;
                        return true;
                    }
                    foreach (var file in _workspace.Files(invocation.Scope[0].Resource, token))
                    {
                        var relative = Path.GetRelativePath(_workspace.Root, file);
                        if (tool == CodingToolIds.ListFiles)
                        {
                            if (!Append(relative))
                                break;
                        }
                        else
                        {
                            var query = String(args, "query");
                            try
                            {
                                using var reader = new StreamReader(file, new UTF8Encoding(false, true), false);
                                string? line;
                                var lineNumber = 0L;
                                while ((line = await reader.ReadLineAsync(token).ConfigureAwait(false)) is not null)
                                {
                                    lineNumber++;
                                    if (line.Contains('\0'))
                                        break;
                                    if (line.Contains(query, StringComparison.Ordinal) &&
                                        !Append($"{relative}:{lineNumber}:{line}"))
                                        break;
                                }
                            }
                            catch (DecoderFallbackException) { } // binary/non-UTF-8 files are not searched
                            if (truncated)
                                break;
                        }
                    }
                    return Success(output.ToString(), truncated);
                }
                case CodingToolIds.ApplyPatch:
                {
                    var patch = UnifiedPatch.Parse(String(args, "patch"), _workspace);
                    if (!patch.Paths.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal)
                        .SequenceEqual(invocation.Scope.Select(p => p.Resource)))
                        return Failure(ErrorCode.ScopeUnresolved, false);
                    patch.Apply(_workspace, token, Started);
                    return Success("Patch applied.", changed: true);
                }
                case CodingToolIds.RunCommand:
                case CodingToolIds.GitStatus:
                {
                    string[] argv;
                    string cwd;
                    if (tool == CodingToolIds.GitStatus)
                    {
                        var repository = _workspace.GitRepository(_workspace.Resolve(String(args, "path", ".")));
                        argv = ["git", "--no-optional-locks", "--git-dir=" + repository.GitDirectory,
                            "--work-tree=" + repository.Root, "-c", "core.fsmonitor=false",
                            "status", "--porcelain=v1", "--untracked-files=all", "--ignore-submodules=all"];
                        cwd = repository.Root;
                    }
                    else
                    {
                        argv = Argv(args);
                        cwd = invocation.Scope[0].Resource;
                    }
                    var result = await ControlledProcess.RunAsync(argv, cwd, limit,
                        request.Timeout, _termination, token, Started).ConfigureAwait(false);
                    if (result.ExitCode != 0)
                        return Failure(ErrorCode.ToolFailure, possibleEffect && tool == CodingToolIds.RunCommand);
                    return Success(result.Text, result.Truncated, tool == CodingToolIds.RunCommand);
                }
                default: return Failure(ErrorCode.UnknownTool, false);
            }
        }
        catch (OperationCanceledException) { return Failure(ErrorCode.Cancelled, possibleEffect); }
        catch (AgentRuntimeException ex) { return Failure(ex.Error.Code, possibleEffect); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return Failure(ErrorCode.ToolFailure, possibleEffect);
        }
    }

    private static async Task<(string Text, bool Truncated)> ReadTextAsync(string path, int limit, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            8192, FileOptions.Asynchronous);
        var buffer = new byte[limit];
        var read = 0;
        while (read < limit)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read), token).ConfigureAwait(false);
            if (count == 0)
                break;
            read += count;
        }
        var truncated = stream.ReadByte() >= 0;
        if (Array.IndexOf(buffer, (byte)0, 0, read) >= 0)
            throw new IOException("Non-text file.");
        var decoder = new UTF8Encoding(false, true).GetDecoder();
        var chars = new char[read];
        var length = decoder.GetChars(buffer, 0, read, chars, 0, flush: !truncated);
        return (new string(chars, 0, length), truncated);
    }
}

public sealed class CodingPolicy : IPolicyEvaluator
{
    private readonly ImmutableDictionary<string, PolicyVerdict> _grants;
    public CodingPolicy(CodingAuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.PermissionApprovalRequired || options.Grants.IsDefault ||
            options.Grants.Any(g => g is null || string.IsNullOrWhiteSpace(g.Capability) || !Enum.IsDefined(g.DefaultVerdict)))
            throw new ArgumentException("Invalid authorization options.", nameof(options));
        _grants = options.Grants.ToImmutableDictionary(g => g.Capability, g => g.DefaultVerdict, StringComparer.Ordinal);
        foreach (var (capability, verdict) in _grants)
        {
            if (capability is CodingCapabilities.WorkspaceOutside or CodingCapabilities.Network or
                CodingCapabilities.Credentials or CodingCapabilities.GitDestructive)
            {
                if (verdict != PolicyVerdict.Deny)
                    throw new ArgumentException("Restricted capability.", nameof(options));
            }
            else if (capability is CodingCapabilities.WorkspaceWrite or CodingCapabilities.ShellExecute or CodingCapabilities.GitStatus)
            {
                if (verdict == PolicyVerdict.Allow)
                    throw new ArgumentException("Explicit approval is required.", nameof(options));
            }
            else if (capability != CodingCapabilities.WorkspaceRead)
                throw new ArgumentException("Unknown capability.", nameof(options));
        }
    }

    public ValueTask<PolicyDecision> EvaluateAsync(ToolInvocation invocation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var verdict = PolicyVerdict.Allow;
        if (invocation.Capabilities.IsDefaultOrEmpty)
            verdict = PolicyVerdict.Deny;
        else
            foreach (var capability in invocation.Capabilities)
            {
                var grant = _grants.GetValueOrDefault(capability, PolicyVerdict.Deny);
                if (grant == PolicyVerdict.Deny)
                {
                    verdict = PolicyVerdict.Deny;
                    break;
                }
                if (grant == PolicyVerdict.Ask)
                    verdict = PolicyVerdict.Ask;
            }
        return ValueTask.FromResult(new PolicyDecision(verdict, "Configured workspace capability policy."));
    }
}
