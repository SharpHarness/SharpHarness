// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Reflection;

namespace SharpHarness.ProcessFixture;

// Test-only processes, used to prove real process termination and abrupt
// process restart. Never linked by any production project.
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args is ["hold", var marker])
        {
            Mark(marker);
            await Task.Delay(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
            return 0;
        }
        if (args is ["tree", var parentMarker, var childMarker])
        {
            var info = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? throw new InvalidOperationException(),
                UseShellExecute = false
            };
            info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            info.ArgumentList.Add("hold");
            info.ArgumentList.Add(childMarker);
            using var child = Process.Start(info) ?? throw new InvalidOperationException();
            Mark(parentMarker);
            await child.WaitForExitAsync().ConfigureAwait(false);
            return child.ExitCode;
        }
        return 2;
    }

    private static void Mark(string path)
    {
        var temp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temp, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move(temp, path, overwrite: false);
    }
}
