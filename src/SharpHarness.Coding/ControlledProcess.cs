// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using SharpHarness.Abstractions;

namespace SharpHarness.Coding;

internal static class ControlledProcess
{
    internal sealed record Output(int ExitCode, string Text, bool Truncated);
    private static async Task<(byte[] Bytes, bool Truncated)> DrainAsync(Stream stream, int limit)
    {
        using var captured = new MemoryStream();
        var buffer = new byte[8192];
        var truncated = false;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            var keep = Math.Min(read, limit - (int)captured.Length);
            if (keep > 0)
                captured.Write(buffer, 0, keep);
            truncated |= keep != read;
        }
        return (captured.ToArray(), truncated);
    }

    internal static async Task<Output> RunAsync(string[] argv, string cwd, int maxBytes, TimeSpan timeout,
        ProcessTerminationLimits limits, CancellationToken token, Action started)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo
        {
            FileName = argv[0],
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        foreach (var argument in argv.Skip(1))
            info.ArgumentList.Add(argument);
        info.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "WINDIR" })
            if (Environment.GetEnvironmentVariable(name) is { } value)
                info.Environment[name] = value;
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";

        using var process = new Process { StartInfo = info };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        if (!process.Start())
            throw new IOException("Process could not start.");
        started();
        process.StandardInput.Close();
        var stdout = DrainAsync(process.StandardOutput.BaseStream, maxBytes);
        var stderr = DrainAsync(process.StandardError.BaseStream, maxBytes);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch
        {
            // Kill(entireProcessTree) is best effort: detached/escaped children
            // and descendants inaccessible to the host are not confined.
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: limits.RequestProcessTreeTermination);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            try
            {
                await process.WaitForExitAsync().WaitAsync(limits.GracePeriod).ConfigureAwait(false);
                await Task.WhenAll(stdout, stderr).WaitAsync(limits.GracePeriod).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException) { }
            // Never report confirmed no-effect merely because the parent exited.
            throw;
        }
        var (outBytes, outTruncated) = await stdout.ConfigureAwait(false);
        var (errBytes, errTruncated) = await stderr.ConfigureAwait(false);
        var available = Math.Max(0, maxBytes - outBytes.Length);
        var combined = Encoding.UTF8.GetString(outBytes) +
            Encoding.UTF8.GetString(errBytes.AsSpan(0, Math.Min(errBytes.Length, available)));
        return new(process.ExitCode, combined, outTruncated || errTruncated || errBytes.Length > available);
    }
}
