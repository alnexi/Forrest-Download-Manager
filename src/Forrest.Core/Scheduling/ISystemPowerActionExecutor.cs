using System.Diagnostics;
using Forrest.Core.Models;

namespace Forrest.Core.Scheduling;

/// <summary>
/// Executes post-completion power or lifecycle actions when a download queue finishes.
/// </summary>
public interface ISystemPowerActionExecutor
{
    Task ExecuteAsync(
        PostCompletionAction action,
        string? customCommand = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default Windows implementation for post-completion queue power and shell actions.
/// </summary>
public sealed class WindowsSystemPowerActionExecutor : ISystemPowerActionExecutor
{
    private readonly Action? _onExitApplication;

    public WindowsSystemPowerActionExecutor(Action? onExitApplication = null)
    {
        _onExitApplication = onExitApplication;
    }

    public Task ExecuteAsync(
        PostCompletionAction action,
        string? customCommand = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        switch (action)
        {
            case PostCompletionAction.None:
            case PostCompletionAction.OpenFile:
            case PostCompletionAction.OpenFolder:
                return Task.CompletedTask;

            case PostCompletionAction.ExitApplication:
                if (_onExitApplication is not null)
                {
                    _onExitApplication();
                }
                else
                {
                    Environment.Exit(0);
                }
                return Task.CompletedTask;

            case PostCompletionAction.Shutdown:
                if (OperatingSystem.IsWindows())
                {
                    StartProcess("shutdown.exe", "/s /t 0");
                }
                return Task.CompletedTask;

            case PostCompletionAction.Sleep:
                if (OperatingSystem.IsWindows())
                {
                    StartProcess("rundll32.exe", "powrprof.dll,SetSuspendState 0,1,0");
                }
                return Task.CompletedTask;

            case PostCompletionAction.Hibernate:
                if (OperatingSystem.IsWindows())
                {
                    StartProcess("shutdown.exe", "/h");
                }
                return Task.CompletedTask;

            case PostCompletionAction.RunCustomCommand:
                if (!string.IsNullOrWhiteSpace(customCommand))
                {
                    string fileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
                    string args = OperatingSystem.IsWindows() ? $"/c {customCommand}" : $"-c \"{customCommand}\"";
                    StartProcess(fileName, args);
                }
                return Task.CompletedTask;

            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, "Unsupported post-completion action.");
        }
    }

    private static void StartProcess(string fileName, string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        Process.Start(psi);
    }
}
