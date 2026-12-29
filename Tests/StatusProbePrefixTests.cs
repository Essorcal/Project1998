using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Protocol.Tk495;
using Server;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>The HTTP status sniff runs before game framing. These loopback facts drive the real Session read
/// loop so a split probe cannot pass by testing a copy of the hook while the production hook still drops it.
///
/// <para>A <see cref="SessionFixture"/> of its own, not the <c>"world"</c> collection's. Nothing here reads
/// or writes shared world state: a probe never logs in, and the status document is asserted only up to
/// <c>"players":</c>. What the shared collection cost was time on the suite's critical path, because
/// <c>"world"</c> runs its classes one at a time and the two handshake-watchdog facts below wait out
/// <c>FrameReader.DefaultHandshakeMs</c> (15 s) each: 30 s of a 68 s Debug suite were these two waits
/// (trx of 2026-10-05 at 9c00b98). Run beside the other collections, they overlap the rest of the
/// suite instead of adding to it.</para></summary>
public sealed class StatusProbePrefixTests(SessionFixture fixture) : IClassFixture<SessionFixture>
{
    private static readonly byte[] Request = Encoding.ASCII.GetBytes("GET / HTTP/1.0\r\n\r\n");

    /// <summary>How long one wait may take before the run counts as wedged. A bound on a hang, never a measurement:
    /// every continuation here, the server's included, needs a thread-pool thread, and on a busy machine whose other
    /// tests hold them all the runtime can wait a second per pool thread before it adds one. At 5 s a CI runner
    /// reached it once: that server closed the session, on the peer's close, 5.4 s after it had answered.</summary>
    private static readonly TimeSpan WedgeBound = TimeSpan.FromSeconds(120);

    /// <summary>What tells a session the handshake watchdog ended from one that ended by itself, on the clock
    /// <see cref="ProbeConnection"/> starts before the watchdog is armed. The half second is for the timer's own
    /// granularity.</summary>
    private static readonly long WatchdogFloorMs = FrameReader.DefaultHandshakeMs - 500;

    /// <summary>A proper prefix waits for the rest of GET, then receives one status response and EOF.
    /// Falsified by restoring the old one-read LooksLikeHttp gate in Session's buffered hook.</summary>
    [Fact]
    public async Task GetSplitBeforeSpaceIsAnsweredOnceThenClosed()
    {
        using var connection = await OpenSessionAsync();

        await connection.Stream.WriteAsync(Request.AsMemory(0, 3));
        await Task.Delay(100);
        Assert.False(connection.Run.IsCompleted);

        await connection.Stream.WriteAsync(Request.AsMemory(3));
        string response = await ReadToEofAsync(connection.Stream);
        connection.ShutdownSend();   // the hook drains to EOF now, so the peer's own close is what ends the session
        await connection.EndsBeforeTheWatchdogAsync();

        AssertStatusResponse(response);
        Assert.Equal(1, Count(response, "HTTP/1.1 200 OK"));
    }

    /// <summary>The F2 case from the PR #228 review: the request tail arrives AFTER the fourth byte, so it is
    /// still unread when the session closes. The peer must receive the whole response, not an RST. Falsified by
    /// removing the shutdown-and-drain from the hook: the read then fails with "An established connection was
    /// aborted by the software in your host machine".</summary>
    [Fact]
    public async Task RequestTailArrivingAfterTheFourthByteStillReceivesTheResponse()
    {
        using var connection = await OpenSessionAsync();

        await connection.Stream.WriteAsync(Request.AsMemory(0, 2));    // "GE"
        await Task.Delay(100);
        await connection.Stream.WriteAsync(Request.AsMemory(2, 2));    // "T " — the buffer is now exactly "GET "
        await Task.Delay(100);
        await connection.Stream.WriteAsync(Request.AsMemory(4));       // the tail, unread at close before this fix

        string response = await ReadToEofAsync(connection.Stream);
        connection.ShutdownSend();
        await connection.EndsBeforeTheWatchdogAsync();

        AssertStatusResponse(response);
        Assert.Equal(1, Count(response, "HTTP/1.1 200 OK"));
    }

    /// <summary>A scanner beginning with G is dropped promptly when its next byte breaks the HTTP prefix.
    /// Falsified by making the hook wait for four bytes without checking the prefix after each read.</summary>
    [Fact]
    public async Task BrokenGetPrefixIsDroppedAsSoonAsItBreaks()
    {
        using var connection = await OpenSessionAsync();

        await connection.Stream.WriteAsync(new byte[] { (byte)'G' });
        await Task.Delay(100);
        Assert.False(connection.Run.IsCompleted);

        await connection.Stream.WriteAsync(new byte[] { 0xAA });
        await connection.EndsBeforeTheWatchdogAsync();
        Assert.Equal(string.Empty, await ReadToEofAsync(connection.Stream));
    }

    /// <summary>The existing one-write probe shape is unchanged. Falsified by disabling the complete GET
    /// branch while leaving the new proper-prefix branch intact.</summary>
    [Fact]
    public async Task CompleteGetInOneWriteIsStillAnsweredOnceThenClosed()
    {
        using var connection = await OpenSessionAsync();

        await connection.Stream.WriteAsync(Request);
        string response = await ReadToEofAsync(connection.Stream);
        connection.ShutdownSend();
        await connection.EndsBeforeTheWatchdogAsync();

        AssertStatusResponse(response);
        Assert.Equal(1, Count(response, "HTTP/1.1 200 OK"));
    }

    /// <summary>A peer that is answered and then never closes its own side is ended by the existing handshake
    /// watchdog, not held forever on the drain read — the drain adds no timer of its own. Falsified by removing
    /// the watchdog close (the session never ends) or the drain (it ends immediately, well under the budget).
    /// </summary>
    [Fact]
    public async Task AnsweredPeerThatNeverClosesIsEndedByTheHandshakeWatchdog()
    {
        using var connection = await OpenSessionAsync();

        await connection.Stream.WriteAsync(Encoding.ASCII.GetBytes("GET "));
        string response = await ReadToEofAsync(connection.Stream);   // response, then our FIN — the peer stays open
        AssertStatusResponse(response);
        Assert.False(connection.Run.IsCompleted);

        long ended = await connection.EndedAfterMsAsync();
        Assert.True(ended >= WatchdogFloorMs, $"connection closed after {ended}ms, before the handshake watchdog");
    }

    /// <summary>An incomplete HTTP prefix is held only for the existing handshake budget. Falsified by
    /// restoring the old one-read gate (immediate drop) and by removing the watchdog close (never ends).</summary>
    [Fact]
    public async Task IncompleteGetPrefixEndsAtHandshakeWatchdog()
    {
        using var connection = await OpenSessionAsync();

        await connection.Stream.WriteAsync(Request.AsMemory(0, 3));
        await Task.Delay(100);
        Assert.False(connection.Run.IsCompleted);

        long ended = await connection.EndedAfterMsAsync();
        Assert.True(ended >= WatchdogFloorMs, $"connection closed after {ended}ms, before the handshake watchdog");
        Assert.Equal(string.Empty, await ReadToEofAsync(connection.Stream));
    }

    private async Task<ProbeConnection> OpenSessionAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            // NoDelay: these facts depend on each small write arriving as its own read, which is the split a
            // probe over a slow link produces and what Nagle would coalesce away.
            var client = new TcpClient { NoDelay = true };
            Task connect = client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            TcpClient accepted = await listener.AcceptTcpClientAsync();
            await connect;

            var session = new Session(accepted, 2005, fixture.Store, fixture.World);
            return new ProbeConnection(client, session);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<string> ReadToEofAsync(NetworkStream stream)
    {
        using var response = new MemoryStream();
        var chunk = new byte[1024];
        while (true)
        {
            int n = await stream.ReadAsync(chunk).AsTask().WaitAsync(WedgeBound);
            if (n == 0) break;
            response.Write(chunk, 0, n);
        }
        return Encoding.ASCII.GetString(response.ToArray());
    }

    private static void AssertStatusResponse(string response)
    {
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", response);
        Assert.Contains("Content-Type: application/json\r\n", response);
        Assert.Contains("Connection: close\r\n\r\n", response);
        Assert.Contains("{\"up\":true,\"players\":", response);
    }

    private static int Count(string haystack, string needle) =>
        (haystack.Length - haystack.Replace(needle, string.Empty).Length) / needle.Length;

    private sealed class ProbeConnection : IDisposable
    {
        private readonly TcpClient _client;
        private readonly Task<long> _endedAfterMs;

        public ProbeConnection(TcpClient client, Session session)
        {
            _client = client;
            Stream = client.GetStream();
            // Started before the session arms its watchdog and read as the session ends, on the thread that ends it,
            // so a test thread that gets its turn late cannot move the figure either way.
            var open = Stopwatch.StartNew();
            Run = session.RunAsync();
            _endedAfterMs = Run.ContinueWith(_ => open.ElapsedMilliseconds, CancellationToken.None,
                                             TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        public NetworkStream Stream { get; }
        public Task Run { get; }

        /// <summary>Waits for the session to end, and says how long after its opening it did.</summary>
        public async Task<long> EndedAfterMsAsync()
        {
            await Run.WaitAsync(WedgeBound);
            return await _endedAfterMs;
        }

        /// <summary>The session ends by itself. The handshake watchdog closes any probe's session in the end, so a hook
        /// that never noticed the peer's close, or never dropped a broken prefix, would end too, only at the budget:
        /// ending before it is the fact, and the budget is the server's, which no wait here can lengthen.</summary>
        public async Task EndsBeforeTheWatchdogAsync()
        {
            long ended = await EndedAfterMsAsync();
            Assert.True(ended < WatchdogFloorMs,
                $"the session ended after {ended}ms, when the handshake watchdog closes it, not by itself");
        }

        /// <summary>Close the peer's send side, the way a probe that has read its response does. The hook drains
        /// to EOF before the socket closes, so this is what lets an answered session finish promptly.</summary>
        public void ShutdownSend()
        {
            try { _client.Client.Shutdown(SocketShutdown.Send); }
            catch (SocketException) { /* already gone */ }
        }

        public void Dispose() => _client.Dispose();
    }
}
