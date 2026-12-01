// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using SharpHarness.Abstractions;

namespace SharpHarness.Coding;

// The canonical root is bound at construction. This is a managed check, not an
// OS sandbox; filesystem changes after the last resolution can still race I/O.
internal sealed class Workspace
{
    internal string Root { get; }
    private readonly string? _database;
    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    internal Workspace(WorkspaceOptions options, string? protectedDatabase)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.RootPath))
            throw new ArgumentException("Workspace is required.", nameof(options));
        CheckPath(options.RootPath);
        Root = ResolveAbsolute(Path.GetFullPath(options.RootPath), null, 0);
        if (!Directory.Exists(Root))
            throw new ArgumentException("Workspace must exist.", nameof(options));
        _database = protectedDatabase is null ? null : ResolveAbsolute(Path.GetFullPath(protectedDatabase), null, 0);
    }

    private static AgentRuntimeException Unresolved() =>
        new(new(ErrorCode.ScopeUnresolved, RecoveryGuidance.None));

    private static bool Inside(string path, string root) =>
        string.Equals(path, root, StringComparison.Ordinal) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.Ordinal);

    private static void CheckPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path)))
            throw Unresolved();
        var root = Path.GetPathRoot(path) ?? "";
        foreach (var part in path[root.Length..].Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or "..")
                continue;
            if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                (OperatingSystem.IsWindows() && (part.EndsWith('.') || part.EndsWith(' ') ||
                    IsWindowsDevice(part))))
                throw Unresolved();
        }
    }

    private static bool IsWindowsDevice(string component)
    {
        var name = component.Split('.')[0].ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) ||
                name.StartsWith("LPT", StringComparison.Ordinal)) && (char.IsDigit(name[3]) || name[3] is '¹' or '²' or '³'));
    }

    private static string ResolveAbsolute(string path, string? bound, int depth)
    {
        if (depth > 40)
            throw Unresolved();
        CheckPath(path);
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (bound is not null && !Inside(path, bound))
            throw Unresolved();

        var current = bound ?? Path.GetPathRoot(path) ?? throw Unresolved();
        var relative = path[current.Length..].TrimStart(Separators);
        foreach (var part in relative.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            // Inspect every existing component, including dangling links. Do not
            // interpret a failed permission check as a nonexistent write target.
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            string? target;
            try { target = info.LinkTarget; }
            catch (FileNotFoundException) { target = null; }
            catch (DirectoryNotFoundException) { target = null; }
            if (target is not null)
            {
                var absolute = Path.IsPathFullyQualified(target) ? target :
                    Path.GetFullPath(target, Path.GetDirectoryName(current) ?? throw Unresolved());
                current = ResolveAbsolute(absolute, bound, depth + 1);
            }
            else
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw Unresolved();
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
            if (bound is not null && !Inside(current, bound))
                throw Unresolved();
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    internal string Resolve(string path, bool mutation = false)
    {
        try
        {
            CheckPath(path);
            // A replaced root must not silently rebind the configured workspace.
            if (!Directory.Exists(Root) || ResolveAbsolute(Root, null, 0) != Root)
                throw Unresolved();
            var lexical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, Root));
            var resolved = ResolveAbsolute(lexical, Root, 0);
            if (mutation && (Reserved(lexical) || Reserved(resolved)))
                throw Unresolved();
            return resolved;
        }
        catch (AgentRuntimeException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            throw Unresolved();
        }
    }

    private bool Reserved(string path)
    {
        var reserved = Path.Combine(Root, ".sharpharness");
        // Conservative case-insensitive comparison for reserved metadata, even
        // on case-sensitive filesystems. This cannot broaden access.
        if (string.Equals(path, reserved, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(reserved + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return true;
        if (_database is null)
            return false;
        return new[] { _database, _database + "-wal", _database + "-shm", _database + ".writer.lock" }
            .Any(p => string.Equals(path, p, StringComparison.OrdinalIgnoreCase));
    }

    internal (string Root, string GitDirectory) GitRepository(string path)
    {
        var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? throw Unresolved();
        while (Inside(directory, Root))
        {
            var git = Path.Combine(directory, ".git");
            if (File.Exists(git))
                throw Unresolved(); // worktree/submodule metadata may point outside the workspace
            if (Directory.Exists(git))
                return (Resolve(directory), Resolve(git));
            if (directory == Root)
                break;
            directory = Path.GetDirectoryName(directory) ?? throw Unresolved();
        }
        throw Unresolved(); // no upward discovery outside the bound workspace
    }

    internal IEnumerable<string> Files(string path, CancellationToken token)
    {
        if (File.Exists(path))
        {
            if (!Reserved(path))
                yield return path;
            yield break;
        }
        if (!Directory.Exists(path))
            throw new IOException("Workspace path not found.");
        var directories = new Stack<string>();
        directories.Push(path);
        while (directories.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (Reserved(entry) || (File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    continue;
                var resolved = Resolve(entry);
                if (Directory.Exists(resolved))
                    directories.Push(resolved);
                else if (File.Exists(resolved))
                    yield return resolved;
            }
        }
    }
}
