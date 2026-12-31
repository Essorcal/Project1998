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
/// whichever map it holds: the door stood on the new map until those cells were sent again, by a walk away and back, Ctrl+R
/// or the next visit. <c>Session.PatchDoor</c> sends nothing to one who has left, and one who left while the patch went out is
/// sent the cells again as their own map has them, after everyone else has the door (<c>Session.SendOwnCells</c>).</para>
///
/// <para>The client is modelled by what those two frames do to the map on its screen: a <c>0x15</c> drops every cell and a
/// <c>0x06</c> writes its own (<see cref="WrongCells"/>). That is a simplification. The 4.95 client keeps what it was sent in a
/// file for each map, so a stray door can stay in the file of a map the player has only passed through; the server sends those
/// cells again before they are seen (docs/4.x/Protocol.md §10.7 and §10.8). The threads are real ones, held at a frame, so
/// nothing here depends on timing. The door is Sun Moon Arena's at (16-18,9); no other class uses any of these maps, but for
/// the one <see cref="DoorSavingTests"/> lends (this collection runs one class at a time), and the swings are saved in
/// each fact's own database.</para>
/// </summary>
[Collection("world")]
public sealed class DoorTilesTests
{
    private const ushort Arena = 3922, Wide = 1613, Narrow = 2512, Short = 4916;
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
        from to in new[] { "in sight", "out of sight", "narrow map", "short map", "on again", "there and back", "jump" }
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

    /// <summary>Nobody who stays waits for one who leaves. The patch is behind a leaver's 0x15 and their move is not over: the
    /// others all have the door by then. A second player swings it back in that time, and everyone who stays ends with the
    /// door as it is. Red with the leaver's cells sent inside the broadcast (after a minute, for the wait that never
    /// ends): the older swing comes last to everyone after them on the roster.</summary>
    [Theory]
    [InlineData(V495)]
    [InlineData(V533)]
    public void NobodyWhoStaysWaitsForOneWhoLeaves(int port) => OnArena(() =>
    {
        var (v, _, c) = Player(Arena, 17, 21, port);
        var (stayer, _, sc) = Player(Arena, 30, 30, port);
        var (opener, _, oc) = Player(Arena, 17, 10, port);
        var (second, _, bc) = Player(Arena, 17, 10, port);   // last on the roster
        using var waiting = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        using var moving = new ManualResetEventSlim();
        using var end = new ManualResetEventSlim();
        using var everyone = new ManualResetEventSlim();
        Thread? swing = null, leaver = null;
        int sent = 0;
        bool onTime = true;
        bool Patch(byte[] f) => Thread.CurrentThread == swing && f[3] == ServerOp.MapCells;
        try
        {
            var sees = GateFigureTests.Tap(v, f => { if (Patch(f) && sent++ == 0) { waiting.Set(); onTime &= go.Wait(Limit); } },
                f => { if (Thread.CurrentThread == leaver && f[3] == ServerOp.MapInfo) { moving.Set(); onTime &= end.Wait(Limit * 2); } });
            var a = GateFigureTests.Tap(stayer, _ => { });
            var b = GateFigureTests.Tap(opener, _ => { });
            var d = GateFigureTests.Tap(second, _ => { }, f => { if (Patch(f)) everyone.Set(); });
            swing = new Thread(() => DoorSavingTests.Open(opener)) { IsBackground = true };
            swing.Start();
            Assert.True(waiting.Wait(Limit), "the swing never came");
            leaver = new Thread(() => Go(v, "out of sight")) { IsBackground = true };
            leaver.Start();
            Assert.True(moving.Wait(Limit), "the leaver never left");
            go.Set();
            bool waited = !everyone.Wait(Limit);
            DoorSavingTests.Open(second);
            end.Set();
            Assert.True(leaver.Join(Limit) && swing.Join(Limit) && onTime, "a thread was never let go");

            Assert.Equal(AsShipped, Door());
            Assert.Empty(WrongCells(a, sc, port).Concat(WrongCells(b, oc, port)).Concat(WrongCells(d, bc, port)));
            Assert.False(waited, "the swing waited for the leaver");
            Assert.Equal(2, sent);
            Assert.Empty(WrongCells(sees, c, port));
        }
        finally { go.Set(); end.Set(); LeaveAll(); }
    });

    /// <summary>Two leave as their patches go out, and one is in no state to be sent their cells: gone from the game, or the
    /// send throws. The other is sent theirs and the door is saved. Red, for the throw, without the guard round each of
    /// them.</summary>
    [Theory]
    [InlineData("logged out")]
    [InlineData("throws")]
    public void OneLeaversFaultIsTheirsAlone(string how) => OnArena(() =>
    {
        var (bad, _, _) = Player(Arena, 17, 21, V495);
        var (v, _, c) = Player(Arena, 17, 22, V495);
        var (opener, _, _) = Player(Arena, 17, 10, V495);
        int main = Environment.CurrentManagedThreadId, badSent = 0, sent = 0;
        void OnAnotherThread(Action leave)
        {
            var t = new Thread(() => leave()) { IsBackground = true };
            t.Start();
            Assert.True(t.Join(Limit), "the move never ended");
        }
        try
        {
            // The swing is this thread, and each leaves inside their own frame.
            bool Patch(byte[] f) => Environment.CurrentManagedThreadId == main && f[3] == ServerOp.MapCells;
            GateFigureTests.Tap(bad, f =>
            {
                if (!Patch(f)) return;
                if (badSent++ > 0) throw new InvalidOperationException("a leaver's own fault");
                OnAnotherThread(how == "throws" ? () => Go(bad, "out of sight") : () => bad.EndReadLoopAsync(Task.CompletedTask).Wait(Limit));
            });
            var sees = GateFigureTests.Tap(v, f => { if (Patch(f) && sent++ == 0) OnAnotherThread(() => Go(v, "out of sight")); });
            int saves = 0;
            MapStore.DoorWriteReadProbeForTest = id => { if (id == Arena) saves++; };
            DoorSavingTests.Open(opener);

            Assert.Equal(how == "throws" ? 2 : 1, badSent);
            Assert.Equal(2, sent);
            Assert.Empty(WrongCells(sees, c, V495));
            Assert.Equal(1, saves);
        }
        finally { MapStore.DoorWriteReadProbeForTest = null; LeaveAll(); }
    });

    /// <summary>The door is saved before anything waits for one who left. A reload comes while the swing is still at a leaver's
    /// own cells: the map loads with the door open, as everyone who stayed sees it. Red with the save after those cells: no
    /// row yet, so the door loads shut, and the save then writes what that load shows.</summary>
    [Fact]
    public void AReloadWhileTheSwingIsAtALeaverKeepsTheDoor() => On(DoorSavingTests.ShutDoorMap, () =>
    {
        const ushort map = DoorSavingTests.ShutDoorMap;
        var (v, _, c) = Player(map, 15, 8, V495);
        var (opener, _, _) = Player(map, 15, 7, V495);
        int main = Environment.CurrentManagedThreadId, sent = 0;
        ushort loaded = 0;
        try
        {
            var sees = GateFigureTests.Tap(v, f =>
            {
                if (Environment.CurrentManagedThreadId != main || f[3] != ServerOp.MapCells) return;
                if (sent++ == 0)
                {
                    var leave = new Thread(() => Go(v, "out of sight")) { IsBackground = true };
                    leave.Start();
                    Assert.True(leave.Join(Limit), "the move never ended");
                    return;
                }
                MapData.ForgetForTest(map);   // what a reload does to each map
                loaded = DoorSavingTests.Live(map).Obj(15, 6);
            });
            Assert.Equal(340, DoorSavingTests.Live(map).Obj(15, 6));
            DoorSavingTests.Open(opener);

            Assert.Equal(2, sent);
            Assert.Equal(360, loaded);
            Assert.Equal(360, DoorSavingTests.Live(map).Obj(15, 6));
            Assert.Contains(MapStore.Cells(map), r => (r.X, r.Y, r.Obj) == (15, 6, 360));
            Assert.Empty(WrongCells(sees, c, V495));
        }
        finally { LeaveAll(); }
    });

    /// <summary>The patch has the ground of the door's own map. A player past the first look at the roster can be on another map
    /// as the cells are read, and back on the door's before the second look: the door would then stand on the other map's
    /// ground, with nothing owed. The door's roster is put back by hand for that moment, since the read has no frame to hold
    /// it at. Red with the ground read from the map the player is on.</summary>
    [Theory]
    [InlineData(V495)]
    [InlineData(V533)]
    public void TheGroundUnderTheDoorIsItsOwnMaps(int port) => OnArena(() =>
    {
        var (v, _, _) = Player(Arena, 17, 21, port);
        try
        {
            Go(v, "in sight");
            var sees = GateFigureTests.Tap(v, _ => { });
            v.OnMap = Arena;
            bool owed;
            try { owed = v.PatchDoor(DoorSavingTests.Live(Arena), DoorX, DoorY, AsShipped); }
            finally { v.OnMap = Wide; }
            Assert.False(owed);
            Assert.Equal(new[] { "001000090301" + string.Concat(Enumerable.Range(DoorX, DoorW).Select(x => Cell(DoorSavingTests.Live(Arena), x, DoorY, port))) },
                sees.BodiesOf(ServerOp.MapCells).Select(Convert.ToHexString));
        }
        finally { LeaveAll(); }
    });

    /// <summary>A map that ends above the door's row has none of those cells: nothing is read, and nothing sent. Red without that
    /// test: the read runs off the end of the map and throws.</summary>
    [Fact]
    public void AMapThatEndsAboveTheDoorIsSentNothing()
    {
        var (v, sees, _) = Player(Short, 4, 4, V495);
        try
        {
            v.SendOwnCells(DoorX, DoorY, DoorW);
            Assert.Empty(sees.Frames);
        }
        finally { LeaveAll(); }
    }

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
            case "short map": GateFigureTests.Move(v, Short, 4, 4); break;       // 25 wide and 9 high: none of its row
            case "on again": GateFigureTests.Move(v, Narrow, 9, 12); GateFigureTests.Move(v, Wide, 13, 40); break;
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
            string own = Cell(map, x, y, port);
            if (cell != own) wrong.Add($"({x},{y}) on map {c.Map} is {cell}, not {own}");
        }
        return wrong;
    }

    /// <summary>One cell of <paramref name="map"/> as it is now, as this client is sent it.</summary>
    private static string Cell(MapData map, int x, int y, int port)
    {
        var ver = port == V533 ? Session.ClientVersion.V533 : Session.ClientVersion.V495;
        var cell = new List<byte>();
        MapCell.Write(cell, TileTranslation.Ground(map.GroundWord(x, y), ver), map.Pass(x, y), TileTranslation.Object(map.Obj(x, y), ver), ver);
        return Convert.ToHexString(cell.ToArray());
    }

    private static void OnArena(Action body) => On(Arena, body);

    /// <summary>Run <paramref name="body"/> with <paramref name="map"/> loaded fresh and its doors saved in a database of the
    /// fact's own.</summary>
    private static void On(ushort map, Action body)
    {
        using var db = new IsolatedDatabase();
        MapStore.WithDatabaseForTest(db.Path, () =>
        {
            MapData.ForgetForTest(map);
            try { body(); }
            finally { MapData.ForgetForTest(map); }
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
