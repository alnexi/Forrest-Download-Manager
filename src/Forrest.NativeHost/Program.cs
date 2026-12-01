using System.Diagnostics;
using Forrest.Core.Ipc;

namespace Forrest.NativeHost;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            using Stream stdin = Console.OpenStandardInput();
            using Stream stdout = Console.OpenStandardOutput();

            var bridge = new NativeHostBridge(
                stdin,
                stdout,
                SendDesktopIpcAsync,
                LaunchDesktopApplicationAsync,
                TimeSpan.FromSeconds(8),
                Console.Error);

            await bridge.RunAsync(cts.Token).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"[Forrest.NativeHost] Fatal error: {ex}").ConfigureAwait(false);
            return 1;
        }
    }

    private static Task<IpcEnvelope> SendDesktopIpcAsync(
        IpcEnvelope envelope,
        TimeSpan timeout,
        CancellationToken ct)
    {
        string pipeName = ResolveActiveOrPreferredPipeName();
        var client = new NamedPipeIpcClient(pipeName);
        return client.SendAsync(envelope, timeout, ct);
    }

    internal static string ResolveActiveOrPreferredPipeName()
    {
        var sidClient = new NamedPipeIpcClient();
        string sidPipeName = sidClient.PipeName;
        if (PipeExists(sidPipeName))
        {
            return sidPipeName;
        }

        string userKey = new string(Environment.UserName.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        string legacyUserPipeName = $"ForrestDM.Ipc.{userKey}";
        if (PipeExists(legacyUserPipeName))
        {
            return legacyUserPipeName;
        }

        return sidPipeName;
    }

    private static bool PipeExists(string pipeName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            return File.Exists($@"\\.\pipe\{pipeName}");
        }
        catch
        {
            return false;
        }
    }

    private static Task<bool> LaunchDesktopApplicationAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string? exePath = ResolveDesktopExecutablePath();
        if (exePath is null)
        {
            Console.Error.WriteLine("[Forrest.NativeHost] Could not locate Forrest.App.exe for auto-launch.");
            return Task.FromResult(false);
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath)!,
                UseShellExecute = true
            };

            Process? started = Process.Start(startInfo);
            return Task.FromResult(started is not null);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Forrest.NativeHost] Failed to start '{exePath}': {ex.Message}");
            return Task.FromResult(false);
        }
    }

    internal static string? ResolveDesktopExecutablePath()
    {
        var searchRoots = new List<string>();
        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
        {
            searchRoots.Add(AppContext.BaseDirectory);
        }

        string? processDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(processDir) &&
            !searchRoots.Contains(processDir, StringComparer.OrdinalIgnoreCase))
        {
            searchRoots.Add(processDir);
        }

        foreach (string baseDir in searchRoots)
        {
            // 1. Side-by-side deployment (installed folder)
            string sideBySide = Path.Combine(baseDir, "Forrest.App.exe");
            if (File.Exists(sideBySide))
            {
                return sideBySide;
            }

            // 2. Repo build outputs: walk up until src\Forrest.App\bin\... is found
            DirectoryInfo? current = new DirectoryInfo(baseDir);
            for (int depth = 0; depth < 6 && current is not null; depth++)
            {
                string[] relativeCandidates =
                [
                    Path.Combine("Forrest.App", "bin", "x64", "Release", "net10.0-windows10.0.19041.0", "Forrest.App.exe"),
                    Path.Combine("Forrest.App", "bin", "x64", "Debug", "net10.0-windows10.0.19041.0", "Forrest.App.exe"),
                    Path.Combine("src", "Forrest.App", "bin", "x64", "Release", "net10.0-windows10.0.19041.0", "Forrest.App.exe"),
                    Path.Combine("src", "Forrest.App", "bin", "x64", "Debug", "net10.0-windows10.0.19041.0", "Forrest.App.exe")
                ];

                foreach (string rel in relativeCandidates)
                {
                    string candidate = Path.GetFullPath(Path.Combine(current.FullName, rel));
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }

                current = current.Parent;
            }
        }

        return null;
    }
}
