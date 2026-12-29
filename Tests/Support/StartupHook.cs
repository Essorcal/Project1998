using System.Reflection;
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
/// <para>It changes the log and the console of the CHILD. In a test run's own process it does nothing
/// (<see cref="InGameServer"/>), which is why <c>TestSeamCollectionTests</c> exempts it.</para></summary>
internal static class StartupHook
{
    /// <summary>The message of the exception the child dies of.</summary>
    public const string Payload = "thrown by the crash log flush fact";

    /// <summary>The program this process runs is the game server, so it is the one the fact started: nothing else puts
    /// this assembly into a server. Read from the program and never from the environment, because
    /// <see cref="Tests.TestProcessState"/> gives a process no scratch state directory when this is true: a variable
    /// left set in a shell would send a whole test run to the clone's real <c>state</c> folder.</summary>
    public static bool InGameServer => IsGameServer(Assembly.GetEntryAssembly());

    /// <summary>Whether <paramref name="program"/> is the game server. Anything else is not, an unknown one (null, from
    /// a host that is not a .NET program) included, so a doubt isolates.</summary>
    internal static bool IsGameServer(Assembly? program) => program == typeof(Server.Session).Assembly;

    public static void Initialize()
    {
        if (!InGameServer) return;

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
