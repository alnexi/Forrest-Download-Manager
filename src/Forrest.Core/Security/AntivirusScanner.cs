using System.Diagnostics;
using Forrest.Core.Models;
using Forrest.Core.Persistence;

namespace Forrest.Core.Security;

public sealed record AntivirusScanOutcome(
    AntivirusScanStatus Status,
    string? Details = null);

/// <summary>
/// Post-download malware scanner interface.
/// </summary>
public interface IAntivirusScanner
{
    Task<AntivirusScanOutcome> ScanAsync(string filePath, CancellationToken cancellationToken = default);
}

/// <summary>
/// Configurable command-line antivirus scanner defaulting to Windows Defender (MpCmdRun.exe).
/// </summary>
public sealed class CommandLineAntivirusScanner : IAntivirusScanner
{
    private readonly ISettingsRepository _settings;

    public CommandLineAntivirusScanner(ISettingsRepository settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public async Task<AntivirusScanOutcome> ScanAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new AntivirusScanOutcome(AntivirusScanStatus.Failed, "Target file does not exist.");
        }

        bool enabled = await _settings.GetBoolAsync(SettingKeys.AntivirusEnabled, false, cancellationToken).ConfigureAwait(false);
        if (!enabled)
        {
            return new AntivirusScanOutcome(AntivirusScanStatus.None, "Antivirus scanning is disabled.");
        }

        string exePath = await _settings.GetAsync(SettingKeys.AntivirusExecutablePath, cancellationToken).ConfigureAwait(false)
            ?? @"C:\Program Files\Windows Defender\MpCmdRun.exe";
        string argsTemplate = await _settings.GetAsync(SettingKeys.AntivirusArgumentsTemplate, cancellationToken).ConfigureAwait(false)
            ?? "-Scan -ScanType 3 -File \"{file}\"";

        if (!File.Exists(exePath))
        {
            return new AntivirusScanOutcome(AntivirusScanStatus.Failed, $"Antivirus executable not found: '{exePath}'.");
        }

        string arguments = argsTemplate.Replace("{file}", filePath, StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return new AntivirusScanOutcome(AntivirusScanStatus.Failed, "Failed to start antivirus process.");
            }

            string stdout = await proc.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            string stderr = await proc.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

            string summary = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();

            return proc.ExitCode switch
            {
                0 => new AntivirusScanOutcome(AntivirusScanStatus.Clean, summary),
                2 => new AntivirusScanOutcome(AntivirusScanStatus.ThreatDetected, summary),
                _ => new AntivirusScanOutcome(AntivirusScanStatus.Failed, $"Exit code {proc.ExitCode}: {summary}")
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AntivirusScanOutcome(AntivirusScanStatus.Failed, ex.Message);
        }
    }
}
