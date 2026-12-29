using System.Diagnostics;
using System.Xml.Linq;
using Shared;
using Xunit;

namespace Tests;

/// <summary>A test host always works in a state directory of its own, whatever its shell has set.
///
/// <para><see cref="TestProcessState"/> makes that directory in every process this assembly is loaded into but one: the
/// game server <see cref="CrashLogFlushTests"/> starts. It used to know that one by a variable,
/// <c>CRASH_LOG_FLUSH_CHILD</c>, so a <c>dotnet test</c> from a shell that had it set made none, and its database was
/// the one the configuration names: by default the clone's own, in <c>state</c>.</para></summary>
public class TestIsolationTests
{
    /// <summary>How long the second test host may take. A bound on a hang, not a measurement: it takes a few seconds on
    /// an idle machine.</summary>
    private static readonly TimeSpan HostBound = TimeSpan.FromMinutes(5);

    /// <summary>The variable that used to turn the isolation off. Nothing reads it now.</summary>
    private const string FormerSwitch = "CRASH_LOG_FLUSH_CHILD";

    /// <summary>This process's state directory, and so its database, is inside its run's scratch folder. The fact below
    /// runs this one again in a test host of its own.</summary>
    [Fact]
    public void A_test_host_keeps_its_state_in_its_scratch_folder()
    {
        Assert.NotNull(TestProcessState.Scratch);
        Assert.Equal(Path.Combine(TestProcessState.ScratchDirectory, "state"), RepoPaths.StateDir());
        Assert.StartsWith(TestProcessState.ScratchDirectory + Path.DirectorySeparatorChar, Db.Path);
    }

    /// <summary>The same, in a real second test host whose shell has the old switch set. Its <c>P1998_STATE</c> names an
    /// empty folder in this run's scratch, which stands for the clone's real <c>state</c>: a host that skipped its
    /// isolation would use that folder, so this fact cannot reach a real one even when it fails.
    /// <para>Falsification: decide <see cref="StartupHook.InGameServer"/> by that variable again, and the second host's
    /// fact fails.</para></summary>
    [Fact]
    public async Task A_variable_left_set_in_the_shell_does_not_turn_the_isolation_off()
    {
        string temp = Path.Combine(TestProcessState.ScratchDirectory, $"isolation-{Guid.NewGuid():N}");
        string shellState = Path.Combine(temp, "state");
        Directory.CreateDirectory(shellState);
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = temp,
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(TestIsolationTests).Assembly.Location);
        start.ArgumentList.Add($"--TestCaseFilter:FullyQualifiedName={typeof(TestIsolationTests).FullName}." +
                               nameof(A_test_host_keeps_its_state_in_its_scratch_folder));
        start.ArgumentList.Add("--ResultsDirectory:" + Path.Combine(temp, "results"));
        start.ArgumentList.Add("--logger:trx;LogFileName=host.trx");
        start.Environment["P1998_STATE"] = shellState;
        start.Environment[FormerSwitch] = "1";

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start a test host.");
        try
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            using var bound = new CancellationTokenSource(HostBound);
            try { await process.WaitForExitAsync(bound.Token); }
            catch (OperationCanceledException) { Assert.Fail($"the second test host had not finished after {HostBound}"); }

            string console = await stdout + await stderr;
            Assert.True(process.ExitCode == 0, $"the second test host's own fact failed:\n{console}");
            // A filter that matches nothing exits 0 too, so the results file has to say that one fact ran and passed.
            var counters = XDocument.Load(Path.Combine(temp, "results", "host.trx")).Descendants()
                .Single(e => e.Name.LocalName == "Counters");
            Assert.Equal("1", counters.Attribute("passed")?.Value);
            Assert.Empty(Directory.EnumerateFileSystemEntries(shellState));
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(); }
        }
    }

    /// <summary>Only the game server's own program counts as it. Anything else, a host .NET cannot name included,
    /// isolates.</summary>
    [Fact]
    public void Only_the_game_servers_program_goes_without_a_scratch_folder()
    {
        Assert.True(StartupHook.IsGameServer(typeof(Server.Session).Assembly));
        Assert.False(StartupHook.IsGameServer(typeof(TestIsolationTests).Assembly));
        Assert.False(StartupHook.IsGameServer(null));
        Assert.False(StartupHook.InGameServer);
    }
}
