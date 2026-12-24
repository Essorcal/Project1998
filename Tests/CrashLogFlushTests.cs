using System.Diagnostics;
using Xunit;

namespace Tests;

/// <summary>The game server's log keeps the reason for a crash (#437).
///
/// <para>The log is a queue that a background thread writes out, and the runtime ends the process as soon as the
/// unhandled-exception handler returns, without raising <c>ProcessExit</c>. A handler that only queues its FATAL line
/// therefore loses it whenever the writer is behind, and the log simply stops. The login server's handler already
/// ended with <c>Log.Shutdown()</c>; the game's did not.</para></summary>
public class CrashLogFlushTests
{
    /// <summary>How long the child may take to start and die. A bound on a hang, not a measurement: it takes well
    /// under a second on an idle machine.</summary>
    private static readonly TimeSpan ChildBound = TimeSpan.FromSeconds(120);

    /// <summary>The real server process, with its real handler, dies of an uncaught throw while the log's writer is
    /// blocked, and its FATAL line is in its file. <see cref="StartupHook"/> is how the throw and the blocked writer get
    /// into the child, and why it never listens.
    /// <para>The handler's other branch, for a payload that is not an exception, has no case here: a string thrown from
    /// IL reaches the handler wrapped in a <c>RuntimeWrappedException</c>, so no throw leads to it. The flush stands
    /// after both branches.</para>
    /// <para>Falsification: take <c>Log.Shutdown()</c> out of the handler in <c>Server/Program.cs</c> and the file
    /// holds its "log opened" line and nothing after it.</para></summary>
    [Fact]
    public async Task A_crash_leaves_its_reason_in_the_game_log_when_the_writer_is_behind()
    {
        string temp = Path.Combine(TestProcessState.ScratchDirectory, $"p1998-crash-flush-{Guid.NewGuid():N}");
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(typeof(Server.Session).Assembly.Location);
        // One port, which the server refuses to start on: were the hook ever not loaded, it would exit, not listen.
        start.ArgumentList.Add("--ports");
        start.ArgumentList.Add("2005");
        foreach (string key in start.Environment.Keys
                     .Where(k => k.StartsWith("P1998_", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(key);
        start.Environment["P1998_STATE"] = Path.Combine(temp, "state");
        start.Environment["P1998_LOGS"] = Path.Combine(temp, "logs");
        start.Environment["P1998_RUN"] = Path.Combine(temp, "run");
        start.Environment["DOTNET_STARTUP_HOOKS"] = typeof(StartupHook).Assembly.Location;
        start.Environment[StartupHook.Variable] = "1";

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Server.");
        try
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            using var bound = new CancellationTokenSource(ChildBound);
            try { await process.WaitForExitAsync(bound.Token); }
            catch (OperationCanceledException) { Assert.Fail($"the server had not died of its crash after {ChildBound}"); }

            string console = await stdout + await stderr;
            Assert.NotEqual(0, process.ExitCode);
            Assert.True(console.Contains("Unhandled exception", StringComparison.OrdinalIgnoreCase),
                $"the server ended, but not by an unhandled exception:\n{console}");

            string log = (await File.ReadAllTextAsync(Path.Combine(temp, "logs", "server.log"))).ReplaceLineEndings("\n");
            const string Reason = "!!! FATAL unhandled exception (process dying)\n" +
                                  "      System.InvalidOperationException: " + StartupHook.Payload;
            Assert.True(log.Contains(Reason, StringComparison.Ordinal),
                $"the crash left no reason in server.log, which holds:\n{log}\nand the console said:\n{console}");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(); }
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }
}
