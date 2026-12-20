using System.Diagnostics;
using SharedConfig;
using Xunit;

namespace TelegramMusicStatus.Tests;

/// <summary>
///     Cross-process config safety with a REAL second process (a small test-only helper
///     executable from the same repo): two processes patch the same file concurrently and
///     no write is lost. Uses only temp directories — no network, no tokens, no production
///     project is added for tests. Skips gracefully when no dotnet host is available.
/// </summary>
public class CrossProcessConfigTests
{
    [Fact]
    public async Task TwoProcesses_PatchingSameFile_LoseNothing()
    {
        var dotnet = FindDotnet();
        if (dotnet is null) return; // environment cannot host a second process — skip

        var helper = FindHelperDll();
        if (helper is null) return; // helper not built (e.g. filtered build) — skip

        var directory = Path.Combine(Path.GetTempPath(), "tms-xproc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "config.json");
            await File.WriteAllTextAsync(path, "{}");

            const int perProcess = 20;
            var first = RunHelper(dotnet, helper, path, "a", perProcess);
            var second = RunHelper(dotnet, helper, path, "b", perProcess);
            var exited = await Task.WhenAll(first, second);
            Assert.All(exited, code => Assert.Equal(0, code));

            var doc = await new ConfigStore(path).ReadAsync();
            for (var i = 0; i < perProcess; i++)
            {
                Assert.Equal(i, doc[$"a{i}"]!.GetValue<int>());
                Assert.Equal(i, doc[$"b{i}"]!.GetValue<int>());
            }

            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    private static async Task<int> RunHelper(string dotnet, string helperDll, string configPath, string prefix,
        int count)
    {
        var startInfo = new ProcessStartInfo(dotnet)
        {
            ArgumentList = { helperDll, configPath, prefix, count.ToString() },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start helper.");
        var waitTask = process.WaitForExitAsync();
        var finished = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(60)));
        if (finished != waitTask)
        {
            // Defensive: never let a stuck helper hang the whole test run.
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // Already gone.
            }

            process.Dispose();
            return -1;
        }

        var exitCode = process.ExitCode;
        process.Dispose();
        return exitCode;
    }

    private static string? FindDotnet()
    {
        try
        {
            var probe = Process.Start(new ProcessStartInfo("dotnet", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (probe is null) return null;
            probe.WaitForExit(10_000);
            var ok = probe.ExitCode == 0;
            probe.Dispose();
            return ok ? "dotnet" : null;
        }
        catch (Exception)
        {
            return null; // no dotnet host on PATH
        }
    }

    private static string? FindHelperDll()
    {
        // Walk up from the test bin to the repo root (the directory with the .sln).
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TelegramMusicStatus.sln")))
            dir = dir.Parent;
        if (dir is null) return null;

        var binRoot = Path.Combine(dir.FullName, "TelegramMusicStatus.Tests.Helper", "bin");
        if (!Directory.Exists(binRoot)) return null;

        // Prefer the build configuration and framework this test run uses (bin/<config>/<tfm>),
        // so a stale helper from the other configuration is never picked when both exist.
        var testBin = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var preferred = Path.Combine(testBin.Parent?.Name ?? "", testBin.Name);
        var candidates = Directory.EnumerateFiles(binRoot, "TelegramMusicStatus.Tests.Helper.dll",
            SearchOption.AllDirectories).ToList();
        return candidates.FirstOrDefault(c => c.Contains(Path.DirectorySeparatorChar + preferred + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase))
               ?? candidates.OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }
}
