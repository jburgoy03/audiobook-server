using System.ComponentModel;
using System.Diagnostics;

namespace AudiobookServer.Core.Media;

/// <summary>
/// Runs ffprobe or ffmpeg with a time limit, and makes sure it's gone afterwards.
///
/// Before 2026-12 both callers awaited WaitForExitAsync(ct). Cancelling that stops the
/// *wait*, not the process: a file that sent ffmpeg into a loop hung a scan forever, and
/// a cover request aborted by the client left its ffmpeg running. A listener requesting
/// such a cover over and over could pile up processes until the container ran out of
/// memory or PIDs. Now the process is killed (with any children) on timeout and on
/// cancellation.
///
/// The library comes from outside (downloads), so every file is treated as possibly
/// hostile: arguments go through ArgumentList (no shell, no quoting), and callers pass
/// <see cref="InputGuard"/> so ffmpeg reads local files only.
/// </summary>
public static class ExternalProcess
{
    /// <summary>
    /// Input options for every ffprobe/ffmpeg run on a library file. ffmpeg chooses a
    /// demuxer by content, not extension, so a playlist or concat script renamed .mp3
    /// could otherwise make it open other files or URLs. With this it can only read
    /// plain local files. Must come before the input (before -i for ffmpeg).
    /// </summary>
    public static readonly IReadOnlyList<string> InputGuard = ["-protocol_whitelist", "file"];

    public sealed record Result(int ExitCode, string Stdout, string Stderr);

    /// <exception cref="TimeoutException">It ran longer than <paramref name="timeout"/> and was killed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled; the process was killed.</exception>
    public static async Task<Result> RunAsync(
        string executable, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {executable}.");

        // Not tied to the token: the pipes close when the process dies, which ends these.
        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException(
                $"{Path.GetFileName(executable)} ran longer than {timeout.TotalSeconds:0} s and was stopped.");
        }

        return new Result(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { /* exited in between */ }
        catch (Win32Exception) { /* exiting; nothing left to kill */ }
    }
}
