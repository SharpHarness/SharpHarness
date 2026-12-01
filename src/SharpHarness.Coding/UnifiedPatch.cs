// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.RegularExpressions;
using SharpHarness.Abstractions;

namespace SharpHarness.Coding;

// Unified text diffs: pre-validate all files and hunks before writing any file.
// Extended binary, rename, mode and quoted Git patches are rejected rather
// than interpreted with a different path grammar from the validator.
internal sealed class UnifiedPatch
{
    private sealed record Hunk(int OldStart, int OldCount, int NewStart, int NewCount, string[] Lines);
    private sealed record Edit(string Path, bool Create, bool Delete, Hunk[] Hunks);
    private readonly Edit[] _edits;
    private static readonly Regex Header = new(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@(?: .*)?$",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly System.Text.UTF8Encoding Utf8 = new(false, true);

    private UnifiedPatch(Edit[] edits) => _edits = edits;
    private static AgentRuntimeException Invalid() =>
        new(new(ErrorCode.InvalidToolArguments, RecoveryGuidance.None));

    internal IEnumerable<string> Paths => _edits.Select(e => e.Path);

    internal static UnifiedPatch Parse(string patch, Workspace workspace)
    {
        var lines = patch.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var end = lines.Length;
        if (end != 0 && lines[^1].Length == 0)
            end--;
        var i = 0;
        var edits = new List<Edit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (i < end)
        {
            // Git's optional informational headers are accepted only when
            // their paths are simple and match the following text headers.
            string? gitOld = null;
            string? gitNew = null;
            if (lines[i].StartsWith("diff --git ", StringComparison.Ordinal))
            {
                var parts = lines[i++][11..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2 || !parts[0].StartsWith("a/", StringComparison.Ordinal) ||
                    !parts[1].StartsWith("b/", StringComparison.Ordinal))
                    throw Invalid();
                gitOld = parts[0];
                gitNew = parts[1];
                if (i < end && (lines[i] is "new file mode 100644" or "deleted file mode 100644"))
                    i++;
                if (i < end && Regex.IsMatch(lines[i], @"^index [0-9a-f]+\.\.[0-9a-f]+(?: 100644)?$", RegexOptions.CultureInvariant))
                    i++;
            }
            if (i + 1 >= end || !lines[i].StartsWith("--- ", StringComparison.Ordinal) ||
                !lines[i + 1].StartsWith("+++ ", StringComparison.Ordinal))
                throw Invalid();
            var old = lines[i++][4..].Split('\t')[0];
            var next = lines[i++][4..].Split('\t')[0];
            var create = old == "/dev/null";
            var delete = next == "/dev/null";
            if (create && delete || (gitOld is not null && !create && old != gitOld) ||
                (gitNew is not null && !delete && next != gitNew))
                throw Invalid();
            var oldPath = create ? null : ResolveHeader(old, "a/", workspace);
            var newPath = delete ? null : ResolveHeader(next, "b/", workspace);
            if (oldPath is not null && newPath is not null && oldPath != newPath)
                throw Invalid();
            var path = oldPath ?? newPath ?? throw Invalid();
            if (!seen.Add(path))
                throw Invalid();
            var hunks = new List<Hunk>();
            while (i < end && lines[i].StartsWith("@@ ", StringComparison.Ordinal))
            {
                var m = Header.Match(lines[i++]);
                if (!m.Success)
                    throw Invalid();
                int Number(int g, int fallback) => m.Groups[g].Success &&
                    int.TryParse(m.Groups[g].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                    ? n : m.Groups[g].Success ? throw Invalid() : fallback;
                var oldStart = Number(1, 0);
                var oldCount = Number(2, 1);
                var newStart = Number(3, 0);
                var newCount = Number(4, 1);
                if ((oldCount > 0 && oldStart == 0) || (newCount > 0 && newStart == 0))
                    throw Invalid();
                var body = new List<string>();
                var removed = 0;
                var added = 0;
                while (removed < oldCount || added < newCount)
                {
                    if (i >= end || lines[i].Length == 0)
                        throw Invalid();
                    var line = lines[i++];
                    switch (line[0])
                    {
                        case ' ': removed++; added++; break;
                        case '-': removed++; break;
                        case '+': added++; break;
                        default: throw Invalid();
                    }
                    if (removed > oldCount || added > newCount)
                        throw Invalid();
                    body.Add(line);
                }
                hunks.Add(new(oldStart, oldCount, newStart, newCount, body.ToArray()));
            }
            if (hunks.Count == 0)
                throw Invalid();
            edits.Add(new(path, create, delete, hunks.ToArray()));
        }
        if (edits.Count == 0)
            throw Invalid();
        return new(edits.ToArray());
    }

    private static string ResolveHeader(string path, string prefix, Workspace workspace)
    {
        if (path.StartsWith(prefix, StringComparison.Ordinal))
            path = path[prefix.Length..];
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Contains('\\') ||
            path.StartsWith('"') || path.Split('/').Any(p => p is "." or ".." or ""))
            throw Invalid();
        return workspace.Resolve(path, mutation: true);
    }

    internal void Apply(Workspace workspace, CancellationToken token, Action effectStarted)
    {
        var plans = new List<(Edit Edit, string? Text)>();
        foreach (var edit in _edits)
        {
            token.ThrowIfCancellationRequested();
            if (workspace.Resolve(edit.Path, mutation: true) != edit.Path ||
                Directory.Exists(edit.Path) || File.Exists(edit.Path) == edit.Create)
                throw Invalid();
            var source = edit.Create ? "" : Utf8.GetString(File.ReadAllBytes(edit.Path));
            if (source.Contains('\0') || (source.Length != 0 && !source.EndsWith('\n')))
                throw Invalid(); // no-newline marker is not silently ignored
            var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            if (newline == "\r\n" && source.Replace("\r\n", "", StringComparison.Ordinal).Contains('\n'))
                throw Invalid();
            string[] old = source.Length == 0 ? [] : source.Replace("\r\n", "\n", StringComparison.Ordinal)[..^1].Split('\n');
            var output = new List<string>();
            var consumed = 0;
            foreach (var hunk in edit.Hunks)
            {
                var start = hunk.OldCount == 0 ? hunk.OldStart : hunk.OldStart - 1;
                var newStart = hunk.NewCount == 0 ? hunk.NewStart : hunk.NewStart - 1;
                if (start < consumed || start > old.Length)
                    throw Invalid();
                output.AddRange(old[consumed..start]);
                consumed = start;
                if (output.Count != newStart)
                    throw Invalid();
                foreach (var line in hunk.Lines)
                {
                    if (line[0] is ' ' or '-')
                    {
                        if (consumed >= old.Length || old[consumed++] != line[1..])
                            throw Invalid();
                    }
                    if (line[0] is ' ' or '+')
                        output.Add(line[1..]);
                }
            }
            output.AddRange(old[consumed..]);
            if (edit.Delete && output.Count != 0)
                throw Invalid();
            plans.Add((edit, edit.Delete ? null : output.Count == 0 ? "" : string.Join(newline, output) + newline));
        }
        // Recheck all paths after reading the old content; a residual TOCTOU
        // interval still exists, as documented in §7.6.
        foreach (var plan in plans)
            if (workspace.Resolve(plan.Edit.Path, mutation: true) != plan.Edit.Path)
                throw Invalid();
        foreach (var (edit, content) in plans)
        {
            token.ThrowIfCancellationRequested();
            if (workspace.Resolve(edit.Path, mutation: true) != edit.Path)
                throw Invalid();
            effectStarted();
            if (content is null)
                File.Delete(edit.Path);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(edit.Path)!);
                using var stream = new FileStream(edit.Path, edit.Create ? FileMode.CreateNew : FileMode.Truncate,
                    FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(stream, Utf8);
                writer.Write(content);
            }
        }
    }
}
