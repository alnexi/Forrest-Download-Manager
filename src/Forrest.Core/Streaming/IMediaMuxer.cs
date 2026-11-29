using System.Diagnostics;

namespace Forrest.Core.Streaming;

/// <summary>
/// Optional muxer abstraction (e.g., FFmpeg) for combining separate video and audio stream tracks.
/// </summary>
public interface IMediaMuxer
{
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);
    Task MuxAsync(IReadOnlyList<string> inputFiles, string outputFilePath, CancellationToken cancellationToken = default);
}

public sealed class FFmpegMediaMuxer : IMediaMuxer
{
    private readonly string _executablePath;

    public FFmpegMediaMuxer(string executablePath = "ffmpeg")
    {
        _executablePath = executablePath;
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _executablePath,
                Arguments = "-version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }

            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task MuxAsync(
        IReadOnlyList<string> inputFiles,
        string outputFilePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputFiles);
        if (inputFiles.Count == 0)
        {
            throw new ArgumentException("At least one input file is required for muxing.", nameof(inputFiles));
        }

        string inputs = string.Join(" ", inputFiles.Select(f => $"-i \"{f}\""));
        string args = $"-y {inputs} -c copy \"{outputFilePath}\"";

        var psi = new ProcessStartInfo
        {
            FileName = _executablePath,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch FFmpeg process.");
        string stderr = await proc.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"FFmpeg muxing failed (exit {proc.ExitCode}): {stderr}");
        }
    }
}
