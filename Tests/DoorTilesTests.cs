using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A door that swings as a player leaves the map never shows on the map they go to (the project owner, 2026-12-31).
///
/// <para>The swing goes to everyone on the map's roster as it was read, one after the other. A player who changed maps
/// meanwhile was sent the old door's objects behind the new map's <c>0x15</c>, and the client writes a <c>0x06</c> into
/// whichever map it holds: the door stood on the new map until that was loaded again. <c>Session.PatchDoor</c> sends nothing
/// to one who has left, and sends the cells again, as the new map has them, to one who left while the patch went out.</para>
///
/// <para>The client is modelled as what it does with those two frames: a <c>0x15</c> drops every cell and a <c>0x06</c>
/// writes its own (<see cref="WrongCells"/>). The threads are real ones, held at a frame, so nothing here depends on
/// timing. The door is Sun Moon Arena's at (16-18,9); no other class uses any of these maps, and the swings are saved in
/// each fact's own database.</para>
/// </summary>
[Collection("world")]
public sealed class DoorTilesTests
{
    private const ushort Arena = 3922, Wide = 1613, Narrow = 2512, Short = 3541;
    private const int DoorX = 16, DoorY = 9, DoorW = 3;
    private const int V495 = 2005, V533 = 2006;
    private static readonly ushort[] AsShipped = { 111, 112, 113 }, Swung = { 99, 100, 101 };
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private readonly SessionFixture _fx;
    private readonly List<(Session Session, Character Character)> _in = new();
    private static int _serial;

    public DoorTilesTests(SessionFixture fx) => _fx = fx;

    public static IEnumerable<object[]> Moves() =>
        from port in new[] { V495, V533 }
        from to in new[] { "in sight", "out of sight", "narrow map", "short map", "there and back", "jump" }
        select new object[] { port, to };

    /// <summary>The swing is on its way to a player when they leave: past its first look at the roster, its frame not yet
    /// sent. It goes out at each point of the move in turn, one run a point: as they come off the roster, before each frame
    /// they are sent, and after the last. Every cell their client holds at the end is the map's they are on. What is sent
    /// again stays on that map. Red without the second look at the roster, both clients: the door is on the new map at each point
    /// after its 0x15 (in sight, after its terrain). Green then too: the short map, which ends above the door's row, and the
    /// two moves that end on the door's own map.</summary>
    [Theory, MemberData(nameof(Moves))]
    public void ADoorOnItsWayOutWhenThePlayerLeavesIsNotOnTheirNewMap(int port, string to) =>
        AtEachPointOfTheMove(port, to, held: "its frame");

    /// <summary>The swing has read the roster and is still with another player when this one leaves; it comes to them at each
    /// point of the move in turn. They are sent nothing by it, unless they are back on that roster by then. Red without the first
    /// look at the roster, every row.</summary>
    [Theory, MemberData(nameof(Moves))]
    public void ADoorThatComesToAPlayerWhoHasLeftIsNotSent(int port, string to) =>
        AtEachPointOfTheMove(port, to, held: "the one before");

    private void AtEachPointOfTheMove(int port, string to, string held)
    {
        var wrong = new List<string>();
        int points = 0;
        OnArena(() =>
        {
            // Both swings: off the map file's state, which the arrival replays, and back to it, which it does not.
            foreach (bool fromTheFile in new[] { true, false })
            for (int at = 0, last = int.MaxValue; at <= last; at++)
            {
                var (first, _, _) = Player(Arena, 30, 30, V495);
                var (v, _, c) = Player(Arena, 17, 21, port);
                var (opener, _, _) = Player(Arena, 17, 10, V495);   // last on the roster, and out of the traveller's sight
                if (Door().SequenceEqual(AsShipped) != fromTheFile) DoorSavingTests.Open(opener);
                using var waiting = new ManualResetEventSlim();
                using var go = new ManualResetEventSlim();
                using var through = new ManualResetEventSlim();
                Thread? swing = null;
                int n = 0, sent = 0, main = Environment.CurrentManagedThreadId;
                bool onTime = true, back = false;
                byte[]? again = null;
                bool Patch(byte[] f) => Thread.CurrentThread == swing && f[3] == ServerOp.MapCells;
                void Hold() { waiting.Set(); onTime &= go.Wait(Limit); }
                void Point()
                {
                    if (n++ != at) return;
                    back = v.OnMap == Arena;
                    go.Set();
                    onTime &= through.Wait(Limit);   // it has gone out to them, or gone past them
                }
                GateFigureTests.Tap(first, f =>
                {
                    if (Patch(f) && held == "the one before") Hold();
                    if (Environment.CurrentManagedThreadId == main && f[3] == ServerOp.Despawn && c.Map == Arena) Point();
                });
                var sees = GateFigureTests.Tap(v, f =>
                {
                    if (Environment.CurrentManagedThreadId == main) Point();
                    else if (Patch(f) && sent++ == 0) { if (held == "its frame") Hold(); }
                    else if (Patch(f)) again = f;
                }, f => { if (Patch(f)) through.Set(); });
                GateFigureTests.Tap(opener, f => { if (Patch(f)) through.Set(); });
                try
                {
                    var before = Door();
                    swing = new Thread(() => DoorSavingTests.Open(opener)) { IsBackground = true };
                    swing.Start();
                    Assert.True(waiting.Wait(Limit), "the swing never came");
                    Go(v, to);
                    Point();
                    last = n - 1;
                    Assert.True(at <= last, $"point {at} of {n}");
                    go.Set();
                    Assert.True(swing.Join(Limit) && onTime, $"point {at}: a thread was never let go");
                    Assert.NotEqual(before, Door());
                    points = n;

                    if (again is not null)
                    {
                        var b = TkCrypt.Crypt(again.AsSpan(5), again[4], TkCrypt.LoginKey);
                        if (b[1] + b[4] > c.MapXs || b[3] >= c.MapYs) wrong.Add($"point {at}: sent again off the map's edge");
                    }
                    foreach (var cell in WrongCells(sees, c, port)) wrong.Add($"from the file {fromTheFile}, point {at}: {cell}");
                    if (held == "the one before" && sent != (back ? 1 : 0)) wrong.Add($"from the file {fromTheFile}, point {at}: sent {sent} patch(es)");
                }
                finally { go.Set(); through.Set(); LeaveAll(); }
            }
        });
        Assert.True(points > 5, $"the move had {points} points");
        Assert.Empty(wrong);
    }

    /// <summary>The patch goes out as the traveller comes off the roster, before their map is written: the cells that put it
    /// right wait for the move to end, and are the new map's. Red without the traveller's monitor: they are read from the old
    /// map, and land behind the new one's 0x15.</summary>
    [Theory]
    [InlineData(V495)]
    [InlineData(V533)]
    public void TheCellsThatPutItRightAreReadWhenTheMoveIsOver(int port) => OnArena(() =>
    {
        var (first, _, _) = Player(Arena, 30, 30, V495);
        var (v, _, c) = Player(Arena, 17, 21, port);
        var (opener, _, _) = Player(Arena, 17, 10, V495);
        using var waiting = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        using var landed = new ManualResetEventSlim();
        using var again = new ManualResetEventSlim();
        using var arrived = new ManualResetEventSlim();
        Thread? swing = null;
        int sent = 0, main = Environment.CurrentManagedThreadId;
        bool onTime = true;
        bool Patch(byte[] f) => Thread.CurrentThread == swing && f[3] == ServerOp.MapCells;
        try
        {
            GateFigureTests.Tap(first, f =>
            {
                if (Environment.CurrentManagedThreadId != main || f[3] != ServerOp.Despawn || go.IsSet) return;
                go.Set();
                onTime &= landed.Wait(Limit);
                // Either it waits for this move, or it is about to send what it read too early.
                onTime &= SpinWait.SpinUntil(() => again.IsSet || !swing!.IsAlive || (swing.ThreadState & ThreadState.WaitSleepJoin) != 0, Limit);
            });
            var sees = GateFigureTests.Tap(v, f =>
            {
                if (!Patch(f)) return;
                if (sent++ == 0) { waiting.Set(); onTime &= go.Wait(Limit); }
                else { again.Set(); onTime &= arrived.Wait(Limit); }
            }, f =>
            {
                if (Patch(f)) landed.Set();
                if (f[3] == ServerOp.MapInfo) arrived.Set();
            });
            swing = new Thread(() => DoorSavingTests.Open(opener)) { IsBackground = true };
            swing.Start();
            Assert.True(waiting.Wait(Limit), "the swing never came");
            Go(v, "out of sight");
            Assert.True(swing.Join(Limit) && onTime, "a thread was never let go");
            Assert.Equal(2, sent);
            Assert.Empty(WrongCells(sees, c, port));
        }
        finally { go.Set(); landed.Set(); arrived.Set(); LeaveAll(); }
    });

    /// <summary>Whoever stays, the one who swung it among them, is sent the one frame they always were, on each client, and
    /// one again when the door is swung back. Green before this change and after it.</summary>
    [Fact]
    public void WhoeverStaysIsSentTheOneFrameTheyAlwaysWere() => OnArena(() =>
    {
        var (opener, a, _) = Player(Arena, 17, 10, V495);
        var (_, b, _) = Player(Arena, 17, 21, V495);
        var (_, d, _) = Player(Arena, 20, 21, V533);
        try
        {
            foreach (var objs in new[] { Swung, AsShipped })
            {
                foreach (var o in new[] { a, b, d }) o.Clear();
                DoorSavingTests.Open(opener);
                Assert.Equal(objs, Door());

                // x 16, y 9, 3 wide, 1 high, then each cell: ground 1331 and the object; the 5.33 cell has its pass between.
                string old = "001000090301" + string.Concat(objs.Select(i => $"0533{i:X4}"));
                string five = "001000090301" + string.Concat(objs.Select(i =>
                    $"{TileTranslation.Ground(1331, Session.ClientVersion.V533):X4}0000{TileTranslation.Object(i, Session.ClientVersion.V533):X4}"));
                foreach (var (o, body) in new[] { (a, old), (b, old), (d, five) })
                {
                    Assert.Equal(new[] { body }, o.BodiesOf(ServerOp.MapCells).Select(Convert.ToHexString));
                    Assert.Single(o.Frames);
                }
            }
        }
        finally { LeaveAll(); }
    });

    // ===== helpers ==============================================================================================

    private static ushort[] Door() => DoorSavingTests.Objs(DoorSavingTests.Live(Arena), DoorX, DoorY, DoorW);

    private static void Go(Session v, string to)
    {
        switch (to)
        {
            case "in sight": GateFigureTests.Move(v, Wide, 17, 12); break;
            case "out of sight": GateFigureTests.Move(v, Wide, 13, 40); break;   // the terrain sent on arrival stops short of row 9
            case "narrow map": GateFigureTests.Move(v, Narrow, 9, 12); break;    // 18 wide: two of the door's three columns
            case "short map": GateFigureTests.Move(v, Short, 4, 4); break;       // 9 high: none of its row
            case "there and back": GateFigureTests.Move(v, Wide, 13, 40); GateFigureTests.Move(v, Arena, 17, 21); break;
            case "jump": GateFigureTests.Move(v, Arena, 17, 22); break;
            default: throw new ArgumentException(to);
        }
    }

    /// <summary>The cells the client that was sent <paramref name="sees"/> holds otherwise than the map its player is on: a
    /// 0x15 drops what it held and a 0x06 writes its cells, whatever map they were meant for. Those off the map are left
    /// out.</summary>
    private static List<string> WrongCells(RecordingOutbound sees, Character c, int port)
    {
        var ver = port == V533 ? Session.ClientVersion.V533 : Session.ClientVersion.V495;
        int size = MapCell.BytesPerCell(ver);
        var holds = new Dictionary<(int X, int Y), string>();
        foreach (var frame in sees.Frames)
        {
            Assert.True(TkPacket.TryParse(frame, out var pkt, out _));
            if (pkt.Opcode == ServerOp.MapInfo) holds.Clear();
            if (pkt.Opcode != ServerOp.MapCells) continue;
            var b = TkCrypt.Crypt(pkt.Body, pkt.Increment, TkCrypt.LoginKey);
            int x0 = (b[0] << 8) | b[1], y0 = (b[2] << 8) | b[3], w = b[4], h = b[5];
            Assert.Equal(6 + w * h * size, b.Length);
            for (int i = 0; i < w * h; i++) holds[(x0 + i % w, y0 + i / w)] = Convert.ToHexString(b, 6 + i * size, size);
        }
        var map = DoorSavingTests.Live(c.Map);
        var wrong = new List<string>();
        foreach (var ((x, y), cell) in holds)
        {
            if (x >= map.Xs || y >= map.Ys) continue;
            var own = new List<byte>();
            MapCell.Write(own, TileTranslation.Ground(map.GroundWord(x, y), ver), map.Pass(x, y), TileTranslation.Object(map.Obj(x, y), ver), ver);
            if (cell != Convert.ToHexString(own.ToArray())) wrong.Add($"({x},{y}) on map {c.Map} is {cell}, not {Convert.ToHexString(own.ToArray())}");
        }
        return wrong;
    }

    /// <summary>Run <paramref name="body"/> with the arena loaded fresh and its doors saved in a database of the fact's own.</summary>
    private static void OnArena(Action body)
    {
        using var db = new IsolatedDatabase();
        MapStore.WithDatabaseForTest(db.Path, () =>
        {
            MapData.ForgetForTest(Arena);
            try { body(); }
            finally { MapData.ForgetForTest(Arena); }
        });
    }

    private (Session Session, RecordingOutbound Out, Character Character) Player(ushort map, int x, int y, int port)
    {
        var p = _fx.PlayerWith($"DoorTile{Interlocked.Increment(ref _serial)}", c => { TrapSupport.Size(c, map); c.Dir = 0; }, map, (ushort)x, (ushort)y, port);
        _in.Add((p.session, p.character));
        return p;
    }

    private void LeaveAll()
    {
        foreach (var (s, c) in _in) _fx.World.LeaveMap(s, c.Map);
        _in.Clear();
    }
}
