using System.Text;
using Shared;

/// <summary>What <see cref="Tests.CrashLogFlushTests"/> puts into the game server it starts, and nothing else: a .NET
/// startup hook (<c>DOTNET_STARTUP_HOOKS</c> names this assembly), which the runtime runs before the program's own
/// first statement. The runtime finds it by this exact name, outside any namespace.
///
/// <para>It lets the real <c>Server/Program.cs</c> run up to the first line it logs, which is after that file has
/// attached the log and subscribed its crash handler. There it throws on a thread of its own, uncaught, and never lets
/// the program's own thread go on, so the child never reaches the listener.</para>
///
/// <para>It also holds the log's writer back, as a console blocked by a text selection does: the writer's console
/// write waits until somebody calls <see cref="Log.Shutdown"/>. So the FATAL line reaches the file only if the handler
/// waits for the writer, and no race decides it: with no flush the console stays blocked until the process is
/// gone.</para>
///
/// <para>It changes the log and the console of the CHILD. In a test run the variable is not set and nothing calls
/// it, which is why <c>TestSeamCollectionTests</c> exempts it.</para></summary>
internal static class StartupHook
{
    /// <summary>Set, to anything, in the child only.</summary>
    public const string Variable = "CRASH_LOG_FLUSH_CHILD";

    /// <summary>The message of the exception the child dies of.</summary>
    public const string Payload = "thrown by the crash log flush fact";

    /// <summary>This process is a game server the fact started, not a test run.</summary>
    public static bool InChild => Environment.GetEnvironmentVariable(Variable) is not null;

    public static void Initialize()
    {
        if (!InChild) return;

        Console.SetOut(new BlockedConsole());
        int reached = 0;
        Log.LineSinkForTest = (_, _) =>
        {
            if (Interlocked.Exchange(ref reached, 1) != 0) return;   // the handler's own line, on its way to the queue
            new Thread(() => throw new InvalidOperationException(Payload)) { Name = "crash-log-flush" }.Start();
            Thread.Sleep(Timeout.Infinite);
        };
    }

    private sealed class BlockedConsole : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => WaitForAFlush();

        public override void Write(string? value) => WaitForAFlush();

        private static void WaitForAFlush()
        {
            while (Log.ShutdownRunsForTest() == 0) Thread.Sleep(1);
        }
    }
}
