using System.Diagnostics;
using AudiobookServer.Core.Media;

namespace AudiobookServer.Tests;

/// <summary>
/// ffprobe and ffmpeg are run on files from outside, so a stuck one must be stopped,
/// not waited on forever (or abandoned still running when the request is cancelled).
/// A sleeping shell command stands in for a stuck ffmpeg.
/// </summary>
public class ExternalProcessTests
{
    private static (string Executable, string[] Args) Sleep(int seconds) =>
        OperatingSystem.IsWindows()
            ? ("powershell", ["-NoProfile", "-NonInteractive", "-Command", $"Start-Sleep -Seconds {seconds}"])
            : ("sleep", [seconds.ToString()]);

    [Fact]
    public async Task A_run_past_its_time_limit_is_stopped()
    {
        var (exe, args) = Sleep(60);
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutException>(() =>
            ExternalProcess.RunAsync(exe, args, TimeSpan.FromSeconds(1), CancellationToken.None));

        // Killed, not waited out.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task Cancelling_stops_the_process_and_says_cancelled()
    {
        var (exe, args) = Sleep(60);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExternalProcess.RunAsync(exe, args, TimeSpan.FromMinutes(5), cts.Token));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task A_quick_run_returns_its_exit_code()
    {
        var (exe, args) = Sleep(0);
        var result = await ExternalProcess.RunAsync(exe, args, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void Every_run_on_a_library_file_reads_local_files_only()
    {
        Assert.Equal(new[] { "-protocol_whitelist", "file" }, ExternalProcess.InputGuard);
    }
}
