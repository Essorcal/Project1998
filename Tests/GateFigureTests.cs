using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A player who has left for another map is not drawn for those left behind, and is drawn when they come back (the project
/// owner, 2026-12-30, "Fix it").
///
/// <para>The heartbeat reads every map's roster once, then sweeps each viewer. A player who changed maps in between was
/// taken off the viewer's screen (<c>World.LeaveMap</c>) and then drawn again by the sweep, which still had them on its
/// roster. Nothing took that back: the viewer's drawn list held them, so on their return the server took them for drawn and
/// sent nothing, and nobody left behind could see them.</para>
///
/// <para>The map change is run inside the beat, on its thread, after the roster is read and before the first viewer is
/// swept (<c>Session.PeerSweepProbeForTest</c>), so nothing here depends on timing. "Gate" is a real step through a
/// door. That row and the death's trip home need maps the content knows; the others use content-free ones. No other class
/// uses any of them in the shared world (<see cref="GoneFromTheMapTests"/> has its own).</para>
/// </summary>
[Collection("world")]
public sealed class GateFigureTests
{
    // Heaven's Servant and Heaven's Hall, whose door (7,14) leads to (9,1) in Warps.csv. No creature or NPC lives on
    // either, so the beats here move nobody that another class looks for.
    private const ushort Servant = 3913, Hall = 3911;
    private const ushort From = 58935, To = 58936;
    private const ushort X = 7, Y = 13;
    private const byte South = 2;
    private const string GmName = "cmdgm";   // the staff name every class that runs a GM command writes

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly MethodInfo EnterMapMethod = typeof(Session).GetMethod("EnterMap", Private)!;
    private static readonly FieldInfo DrawnPeers = typeof(Session).GetField("_drawnPeers", Private)!,
        DrawnMobs = typeof(Session).GetField("_drawnMobs", Private)!, ShownItems = typeof(Session).GetField("_shownItems", Private)!,
        SummonTarget = typeof(Session).GetField("_pcSpellTarget", Private)!, Out = typeof(Session).GetField("_out", Private)!,
        MorphLook = typeof(Session).GetField("_morphLook", Private)!;

    private readonly SessionFixture _fx;
    private readonly List<(Session Session, Character Character)> _in = new();
    private static int _serial;

    public GateFigureTests(SessionFixture fx)
    {
        _fx = fx;
        lock (TestProcessState.Gate)
        {
            Directory.CreateDirectory(TestProcessState.StateDirectory);
            File.WriteAllText(Path.Combine(TestProcessState.StateDirectory, "gm_accounts.txt"), GmName + "\n");
            StaffAccounts.Load();
        }
    }

    /// <summary>The player leaves inside the beat, by each way there is off a map. Two viewers are left behind. When the
    /// player comes back both are sent them; until then neither has a figure nor an entry in the drawn list. Whoever stands
    /// where the player went sees them there. Red without <c>ShowPlayer</c>'s test of the maps, every row, on the return:
    /// the viewers are sent nothing.</summary>
    [Theory]
    [InlineData("gate")]
    [InlineData("spell or NPC")]
    [InlineData("Summon")]
    [InlineData("GM")]
    [InlineData("death's trip home")]
    public void APlayerWhoLeftInsideTheBeatIsSeenWhenTheyComeBack(string how)
    {
        var (from, to, x, y) = Ends(how);
        var (near, nearSees, _) = Player(from, X - 2, Y);
        var (far, farSees, _) = Player(from, X + 2, Y);
        var (v, _, _) = Player(from, X, Y);
        var (there, thereSees, tc) = Player(to, x - 1, y, how == "GM" ? GmName : null);
        try
        {
            _fx.World.TickOnceForTest();
            Assert.True(Drawn(near, v) && Drawn(far, v));
            Player(from, X, Y - 1);   // an arrival, so the beat sweeps
            nearSees.Clear(); farSees.Clear();

            InsideTheBeat(() => Leave(how, v, there, tc));
            for (int i = 0; i < 3; i++) _fx.World.TickOnceForTest();
            var figures = About(nearSees, v).Concat(About(farSees, v)).Where(s => s != "gone").ToArray();
            var listed = (Drawn(near, v), Drawn(far, v));
            Assert.Equal(new[] { "drawn" }, About(thereSees, v));

            nearSees.Clear(); farSees.Clear();
            Move(v, from, X, Y);
            Assert.Equal(new[] { "drawn" }, About(nearSees, v));
            Assert.Equal(new[] { "drawn" }, About(farSees, v));
            Assert.Empty(figures);
            Assert.Equal((false, false), listed);
        }
        finally { LeaveAll(); }
    }

    /// <summary>The one who leaves inside the beat is a viewer. On the new map they see who is there at once and are drawn
    /// nobody from the old one, and a friend from the old map who follows them is drawn when they arrive. Red without the
    /// test: the friend is drawn on the new map while still on the old one, and sent nothing when they come.</summary>
    [Fact]
    public void AViewerWhoLeftInsideTheBeatIsDrawnNobodyFromTheOldMap()
    {
        var (friend, _, _) = Player(From, X + 1, Y);
        var (v, sees, _) = Player(From, X, Y);
        var (there, _, _) = Player(To, X - 1, Y);
        try
        {
            InsideTheBeat(() => { sees.Clear(); Move(v, To, X, Y); });
            Assert.Equal(new[] { "drawn" }, About(sees, there));
            _fx.World.TickOnceForTest();
            var early = About(sees, friend).Where(s => s != "gone").ToArray();
            bool listed = Drawn(v, friend);

            sees.Clear();
            Move(friend, To, X + 1, Y);
            Assert.Equal(new[] { "drawn" }, About(sees, friend));
            Assert.Empty(early);
            Assert.False(listed);
        }
        finally { LeaveAll(); }
    }

    /// <summary>An old-roster sweep reaches the traveller at any point of the move: before each frame they are sent, one
    /// run a frame. A friend who went ahead is on their screen and in their list at the end, one who stayed is on neither.
    /// Red with the drawn list forgotten ahead of the 0x15 and nothing asked about the roster: the friend was drawn, wiped by
    /// the 0x15 and never drawn again.</summary>
    [Fact]
    public void ATravellerSweptAtAnyPointOfTheMoveSeesWhoIsThereAndNobodyElse()
    {
        var wrong = new List<string>();
        int frames = 0;
        for (int at = 0, sent = int.MaxValue; at < sent; at++)
        {
            var (ahead, _, _) = Player(From, X + 1, Y);
            var (stayed, _, _) = Player(From, X + 2, Y);
            var (v, _, _) = Player(From, X, Y);
            try
            {
                var roster = _fx.World.View(v, From).peers;
                Move(ahead, To, X + 1, Y);
                int n = 0;
                var sees = Tap(v, _ => { if (n++ == at) v.SyncPeers(roster); });
                Move(v, To, X, Y);
                frames = sent = n;

                var screen = OnScreen(sees);
                var got = (screen.Contains(ahead.PlayerId), Drawn(v, ahead), screen.Contains(stayed.PlayerId), Drawn(v, stayed));
                if (got != (true, true, false, false)) wrong.Add($"before frame {at}: {got}");
            }
            finally { LeaveAll(); }
        }
        Assert.True(frames > 4, $"the move sent {frames} frames");
        Assert.Empty(wrong);
    }

    /// <summary>A sweep's draw goes out just ahead of the 0x15 of a jump within one map, and the sweep is held there until
    /// the traveller has arrived: it then finds them on the roster and takes nothing back. The creature is still on their
    /// screen, because the arrival draws it. Red with the drawn list forgotten ahead of the 0x15: the arrival takes the
    /// creature for drawn, and it stays unseen.</summary>
    [Fact]
    public void ADrawTheMapChangeWipedIsMadeAgain()
    {
        var (v, _, _) = Player(From, X, Y);
        var mob = new Mob(_fx.World.AllocateMobId(), 1, X + 2, Y, "Stayer", 100);
        _fx.World.AddMob(From, mob);
        var limit = TimeSpan.FromSeconds(60);
        using var drawn = new ManualResetEventSlim();
        using var arrived = new ManualResetEventSlim();
        Thread? sweep = null;
        try
        {
            var mobs = _fx.World.View(v, From).mobs;
            var sees = Tap(v, f =>
            {
                if (f[3] != ServerOp.MapInfo) return;
                sweep = new Thread(() => v.SyncMobs(mobs)) { IsBackground = true };
                sweep.Start();
                Assert.True(drawn.Wait(limit), "the sweep never drew it");
            }, _ =>
            {
                if (Thread.CurrentThread != sweep) return;
                drawn.Set();
                arrived.Wait(limit);
            });
            // Forgotten here too, so the sweep draws it whichever side of the 0x15 the move forgets on.
            v.DespawnEntity(mob.Id);
            Move(v, From, X, Y);
            arrived.Set();
            Assert.True(sweep!.Join(limit), "the sweep never finished");
            Assert.Contains(mob.Id, OnScreen(sees));
            Assert.True(Listed(v, mob.Id));
        }
        finally { arrived.Set(); LeaveAll(); _fx.World.DespawnMob(From, mob); }
    }

    /// <summary>A sweep takes back what it has drawn for a traveller who is on no roster, and the traveller arrives while the
    /// 0x0E is on its way: just ahead of it, or just behind. The creature or the item is still there, so one beat later it is
    /// on the screen and in the list. Red, ahead of it, with the id forgotten before the 0x0E goes out: the arrival lists and
    /// draws it, the 0x0E takes it off, and it stays unseen.</summary>
    [Theory]
    [InlineData("creature", "ahead")]
    [InlineData("creature", "behind")]
    [InlineData("item", "ahead")]
    [InlineData("item", "behind")]
    public void WhatIsTakenBackWhileTheTravellerArrivesIsSeen(string what, string when)
    {
        var (v, _, _) = Player(From, X, Y);
        var (id, sweep, _, clear) = Subject(v, what);
        Thread? sweeper = null;
        bool arrived = false;
        using var taking = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        try
        {
            bool Taking(byte[] f) => Thread.CurrentThread == sweeper && f[3] == ServerOp.Despawn;
            void Arrive() { taking.Set(); arrived = done.Wait(Limit); }
            var sees = Tap(v, f =>
            {
                if (Taking(f) && when == "ahead") Arrive();
                if (f[3] != ServerOp.Position || sweeper is not null) return;   // after the wipe, on no roster
                sweeper = new Thread(() => sweep()) { IsBackground = true };
                sweeper.Start();
                Assert.True(taking.Wait(Limit), "the sweep took nothing back");
            }, f => { if (Taking(f) && when == "behind") Arrive(); });
            Move(v, From, X, Y);
            done.Set();
            Assert.True(sweeper!.Join(Limit) && arrived, "the sweep never finished");
            _fx.World.TickOnceForTest();
            Assert.Contains(id, OnScreen(sees));
            Assert.True(Listed(v, id));
        }
        finally { done.Set(); LeaveAll(); clear(); }
    }

    /// <summary>The 0x15 wipes an item just as a sweep has drawn it: the item is drawn again, by a jump within one map, by
    /// going out and back, and by Ctrl+R. Red with the item listed after its frame: it goes on the list the wipe has just
    /// emptied, or just ahead of the arrival's own sweep, which then takes it for drawn.</summary>
    [Theory]
    [InlineData("jump")]
    [InlineData("there and back")]
    [InlineData("Ctrl+R")]
    public void AnItemWipedAsItIsDrawnIsDrawnAgain(string how)
    {
        var (friend, _, _) = Player(From, X + 1, Y);
        var (v, _, _) = Player(From, X, Y);
        var (id, sweep, _, clear) = Subject(v, "item");
        Thread? sweeper = null;
        using var drawn = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        try
        {
            v.DespawnEntity(id);   // so the sweep draws it
            bool wiped = false;
            var sees = Tap(v, f =>
            {
                if (Thread.CurrentThread == sweeper) return;
                // Our own sweep, after the wipe: it sends the friend, and asks about the items next.
                if (f[3] == ServerOp.MapInfo) { wiped = true; return; }
                if (!wiped || f[3] != ServerOp.PlayerLook || goOn.IsSet || !Shows(f, friend.PlayerId)) return;
                goOn.Set();
                Assert.True(sweeper!.Join(Limit), "the sweep never finished");
            }, f =>
            {
                if (Thread.CurrentThread != sweeper || !Shows(f, id)) return;
                drawn.Set();
                goOn.Wait(Limit);
            });
            sweeper = new Thread(() => sweep()) { IsBackground = true };
            sweeper.Start();
            Assert.True(drawn.Wait(Limit), "the sweep never drew it");
            if (how == "Ctrl+R") v.WithState(v.RefreshMapInPlace);
            else
            {
                if (how == "there and back") Move(v, To, X, Y);
                Move(v, From, X, Y);
            }
            Assert.True(goOn.IsSet, "the friend was not drawn again");
            Assert.Contains(id, OnScreen(sees));
            Assert.True(Listed(v, id));
        }
        finally { goOn.Set(); LeaveAll(); clear(); }
    }

    /// <summary>Taken off the map, and the traveller back on its roster, between a sweep's draw and the end of its question:
    /// the draw is taken back. The question asks where the viewer is first and where the thing is second; red the other way
    /// round, creature and item: it was there, then the traveller was too, and it stays on their screen.</summary>
    [Theory]
    [InlineData("creature")]
    [InlineData("item")]
    public void WhereTheViewerIsIsAskedBeforeWhereTheThingIs(string what)
    {
        var (v, _, _) = Player(From, X, Y);
        var (id, sweep, take, clear) = Subject(v, what);
        Thread? sweeper = null;
        bool arrived = false;
        using var asked = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        try
        {
            var sees = Tap(v, f =>
            {
                if (f[3] != ServerOp.Position || sweeper is not null) return;   // after the wipe, on no roster
                sweeper = new Thread(() => sweep()) { IsBackground = true };
                sweeper.Start();
                Assert.True(asked.Wait(Limit), "the sweep never asked");
            });
            Session.RosterReadProbeForTest = () =>
            {
                if (Thread.CurrentThread != sweeper || asked.IsSet) return;
                take();
                asked.Set();
                arrived = done.Wait(Limit);
            };
            Move(v, From, X, Y);
            done.Set();
            Assert.True(sweeper!.Join(Limit) && arrived, "the sweep never finished");
            Assert.DoesNotContain(id, OnScreen(sees));
            Assert.False(Listed(v, id));
        }
        finally { Session.RosterReadProbeForTest = null; done.Set(); LeaveAll(); clear(); }
    }

    /// <summary>A jump within one map, swept at any point of it from a roster read before it, with everyone and everything on
    /// that roster gone before the traveller is back: a removal goes to the roster, so it does not reach them. Nothing is left
    /// on their screen or in their list. Gone after the sweep, it is red with the traveller judged by the map they are on
    /// rather than by the roster, at every frame after the 0x15: the friend, the creature and the item all stay. Gone before
    /// it, it is red when "on no map" passes for one and the same map: the creature and the item stay.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AJumpIsLeftWithNothingThatWentWhileItWasOnNoRoster(bool goneBeforeTheSweep)
    {
        var wrong = new List<string>();
        int frames = 0;
        for (int at = 0, sent = int.MaxValue; at < sent; at++)
        {
            var (friend, _, _) = Player(From, X + 1, Y);
            var (v, _, _) = Player(From, X, Y);
            var mob = new Mob(_fx.World.AllocateMobId(), 1, X + 2, Y, "Goner", 100);
            var item = new GroundItem { Id = _fx.World.AllocateItemId(), ItemId = -1, Graphic = 100, X = X + 3, Y = Y };
            _fx.World.AddMob(From, mob);
            _fx.World.DropItem(From, item);
            try
            {
                var (peers, mobs) = _fx.World.View(v, From);
                var items = _fx.World.ItemsOn(From);
                int n = 0;
                bool swept = false;
                var sees = Tap(v, _ =>
                {
                    if (n++ != at || _fx.World.View(friend, From).peers.Length > 0) return;   // v is back on the roster
                    swept = true;
                    void Sweep() { v.SyncPeers(peers); v.SyncMobs(mobs); v.SyncGroundItems(items); }
                    if (!goneBeforeTheSweep) Sweep();
                    Move(friend, To, X, Y);
                    Assert.True(_fx.World.DespawnMob(From, mob));
                    Assert.Same(item, _fx.World.PickUp(From, item.X, item.Y));
                    if (goneBeforeTheSweep) Sweep();
                });
                Move(v, From, X, Y);
                if (!swept) break;
                frames = at + 1;

                var screen = OnScreen(sees);
                foreach (var (name, id) in new[] { ("friend", friend.PlayerId), ("creature", mob.Id), ("item", item.Id) })
                    if (screen.Contains(id) || Listed(v, id)) wrong.Add($"{name}, before frame {at}");
            }
            finally { LeaveAll(); _fx.World.DespawnMob(From, mob); _fx.World.PickUp(From, item.X, item.Y); }
        }
        Assert.True(frames > 4, $"the jump sent {frames} frames off the roster");
        Assert.Empty(wrong);
    }

    /// <summary>The viewer leaves between the test of the maps and the frame: the beat is about to send the friend's figure
    /// when the viewer's own thread runs the whole move. The figure is taken back, and the friend is drawn when they follow.
    /// Red without the second look at the map: the friend stands on the new map, and is sent nothing when they come.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // the friend wears a creature's shape, which goes out as another frame
    public void AFigureOnItsWayOutWhenTheViewerLeavesIsTakenBack(bool morphed)
    {
        var (friend, _, _) = Player(From, X + 1, Y);
        var (v, _, vc) = Player(From, X, Y);
        try
        {
            if (morphed) MorphLook.SetValue(friend, (ushort)5);
            v.DespawnEntity(friend.PlayerId);   // so the next beat draws them
            Thread? move = null;
            var sees = Tap(v, f =>
            {
                if (move is not null || f[3] != (morphed ? ServerOp.CreatureList : ServerOp.PlayerLook)) return;
                move = new Thread(() => Move(v, To, X, Y)) { IsBackground = true };
                move.Start();
                Assert.True(move.Join(TimeSpan.FromSeconds(60)), "the move never finished");
            });
            _fx.World.TickOnceForTest();
            Assert.NotNull(move);
            Assert.Equal(To, vc.Map);
            Assert.DoesNotContain(friend.PlayerId, OnScreen(sees));
            Assert.False(Drawn(v, friend));

            Move(friend, To, X + 1, Y);
            Assert.Contains(friend.PlayerId, OnScreen(sees));
        }
        finally { LeaveAll(); }
    }

    /// <summary>A refusal made while the viewer was still elsewhere, overtaken by their arrival beside the subject: the
    /// figure is back on the next beat, and nothing is sent on the one after. The viewer's old roster is put back for the length
    /// of the draw, since the subject's held monitor lets no arrival finish inside it. Red with a refusal that sends the
    /// removal and leaves the drawn list alone: unseen for good.</summary>
    [Fact]
    public void ARefusalThatWasOvertakenHealsOnTheNextBeat()
    {
        var (viewer, sees, _) = Player(From, X - 2, Y);
        var (v, _, _) = Player(From, X, Y);
        try
        {
            for (int i = 0; i < 2; i++) _fx.World.TickOnceForTest();
            sees.Clear();
            viewer.OnMap = To;
            viewer.ShowPlayer(v);
            viewer.OnMap = From;
            Assert.Equal(new[] { "gone" }, About(sees, v));
            for (int i = 0; i < 2; i++) _fx.World.TickOnceForTest();
            Assert.Equal(new[] { "gone", "drawn" }, About(sees, v));
        }
        finally { LeaveAll(); }
    }

    /// <summary>Two friends in a group leave one after the other, between beats, with two viewers behind and two ahead. What
    /// each of the six is sent about the travellers is what it always was. "Within the map" goes out of the first two's sight
    /// and back into it. Green before this change and after it.</summary>
    [Theory]
    [InlineData("gate")]
    [InlineData("spell or NPC")]
    [InlineData("Summon")]
    [InlineData("GM")]
    [InlineData("death's trip home")]
    [InlineData("within the map")]
    public void OutsideTheBeatEveryoneSeesWhatTheyDid(string how)
    {
        // A removal goes to everyone on the map that is left, so within one map those at the far end get it too.
        var arrives = how == "within the map" ? new[] { "gone", "drawn" } : new[] { "drawn" };
        var (from, to, x, y) = Ends(how);
        var (_, near, _) = Player(from, X - 2, Y);
        var (_, far, _) = Player(from, X + 2, Y);
        var (a, aSees, _) = Player(from, X, Y);
        var (b, bSees, _) = Player(from, X, Y);
        SessionFixture.FormParty(a, b);
        var (ahead, first, ac) = Player(to, x - 1, y, how == "GM" ? GmName : null);
        var (_, second, _) = Player(to, x + 1, y);
        try
        {
            for (int i = 0; i < 2; i++) _fx.World.TickOnceForTest();
            foreach (var (s, _) in _in) ((RecordingOutbound)Out.GetValue(s)!).Clear();

            foreach (var who in new[] { a, b })
            {
                Leave(how, who, ahead, ac);
                _fx.World.TickOnceForTest();
            }
            foreach (var who in new[] { a, b })
            {
                Assert.Equal(new[] { "gone" }, About(near, who));
                Assert.Equal(new[] { "gone" }, About(far, who));
                Assert.Equal(arrives, About(first, who));
                Assert.Equal(arrives, About(second, who));
            }
            Assert.Equal(arrives, About(aSees, b));
            Assert.Equal(new[] { "gone", "drawn" }, About(bSees, a));

            near.Clear(); far.Clear();
            foreach (var who in new[] { a, b }) Move(who, from, X, Y);
            for (int i = 0; i < 2; i++) _fx.World.TickOnceForTest();
            foreach (var who in new[] { a, b })
            {
                Assert.Equal(arrives, About(near, who));
                Assert.Equal(arrives, About(far, who));
            }
        }
        finally { LeaveAll(); }
    }

    // ===== helpers ==============================================================================================

    private static (ushort From, ushort To, int X, int Y) Ends(string how) => how switch
    {
        "gate" or "death's trip home" => (Servant, Hall, 9, 1),
        "within the map" => (From, From, X + 60, Y),
        _ => (From, To, X, Y),
    };

    /// <summary>Off the map by <paramref name="how"/>, to <see cref="Ends"/>' tile or beside <paramref name="there"/>.</summary>
    private void Leave(string how, Session who, Session there, Character tc)
    {
        var (from, to, x, y) = Ends(how);
        switch (how)
        {
            case "gate": TrapSupport.Walk(who, South); break;
            case "Summon":
                SummonTarget.SetValue(there, who);
                Assert.True(there.LuaSummonTarget(Content.SpellByKey("summon_spell")!));
                break;
            case "GM": there.Receive(ChatFrame($"@bring {who.CharName}")); break;
            case "death's trip home": who.ReviveAt(to, (ushort)x, (ushort)y, "You live again."); break;
            default: Move(who, to, x, y); break;
        }
        Assert.Equal(to, _in.Single(p => p.Session == who).Character.Map);
        Assert.Equal(to, tc.Map);
        if (from != to) Assert.DoesNotContain(who, _fx.World.View(there, from).peers.Select(p => p.Session));
    }

    /// <summary>The move every way off a map ends in, as a door, a scroll, a Gateway or an NPC calls it.</summary>
    internal static void Move(Session who, ushort map, int x, int y)
    {
        var size = Content.Maps.TryGetValue(map, out var m) ? (m.Xs, m.Ys) : ((ushort)100, (ushort)100);
        Assert.NotNull(EnterMapMethod.Invoke(who, new object[]
            { map, size.Item1, size.Item2, (ushort)x, (ushort)y, "Gate figure", ArrivalPolicy.Clamp }));
    }

    /// <summary>One beat, with <paramref name="change"/> run in it once: after it has read the rosters, before it has decided
    /// for any viewer.</summary>
    private void InsideTheBeat(Action change)
    {
        int thread = Environment.CurrentManagedThreadId, ran = 0;
        Exception? thrown = null;   // the beat isolates each viewer's sweep, so a throw in here would only be logged
        Session.PeerSweepProbeForTest = () =>
        {
            // The change sweeps too (an arrival does), so the count goes up before it runs.
            if (Environment.CurrentManagedThreadId != thread || ran++ > 0) return;
            try { change(); }
            catch (Exception e) { thrown = e; }
        };
        try { _fx.World.TickOnceForTest(); }
        finally { Session.PeerSweepProbeForTest = null; }
        Assert.True(ran > 0, "the beat swept nobody");
        Assert.True(thrown is null, $"the change threw: {thrown}");
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    /// <summary>A creature or an item beside <paramref name="v"/>: its id, a sweep of <paramref name="v"/> with the roster as
    /// it is now, a way to take it off the map, and one that does not mind if it is off already.</summary>
    private (uint Id, Action Sweep, Action Take, Action Clear) Subject(Session v, string what)
    {
        if (what == "creature")
        {
            var mob = new Mob(_fx.World.AllocateMobId(), 1, X + 2, Y, "Subject", 100);
            _fx.World.AddMob(From, mob);
            var mobs = _fx.World.View(v, From).mobs;
            return (mob.Id, () => v.SyncMobs(mobs), () => Assert.True(_fx.World.DespawnMob(From, mob)), () => _fx.World.DespawnMob(From, mob));
        }
        var item = new GroundItem { Id = _fx.World.AllocateItemId(), ItemId = -1, Graphic = 100, X = X + 2, Y = Y };
        _fx.World.DropItem(From, item);
        var items = _fx.World.ItemsOn(From);
        return (item.Id, () => v.SyncGroundItems(items), () => Assert.Same(item, _fx.World.PickUp(From, item.X, item.Y)),
                () => _fx.World.PickUp(From, item.X, item.Y));
    }

    /// <summary>Whether <paramref name="frame"/> alone puts <paramref name="id"/> on a screen.</summary>
    internal static bool Shows(byte[] frame, uint id)
    {
        var one = new RecordingOutbound();
        one.Send(frame);
        return OnScreen(one).Contains(id);
    }

    /// <summary>What <paramref name="s"/>'s client is sent from here on, with <paramref name="before"/> run ahead of each
    /// frame and <paramref name="after"/> behind it.</summary>
    internal static RecordingOutbound Tap(Session s, Action<byte[]> before, Action<byte[]>? after = null)
    {
        var tap = new TapOutbound(before, after);
        Out.SetValue(s, tap);
        return tap.Rec;
    }

    private sealed class TapOutbound(Action<byte[]> before, Action<byte[]>? after) : IOutbound
    {
        public readonly RecordingOutbound Rec = new();
        public string Remote => Rec.Remote;
        public int Capacity => int.MaxValue;
        public int QueueDepth => 0;
        public bool Send(byte[] frame) { before(frame); Rec.Send(frame); after?.Invoke(frame); return true; }
        public void Close() => Rec.Close();
    }

    /// <summary>Who and what the client that was sent <paramref name="sees"/> has standing or lying on its map: a 0x33 or a
    /// 0x07 puts one there, a 0x0E takes it off and a 0x15 wipes them all.</summary>
    internal static HashSet<uint> OnScreen(RecordingOutbound sees)
    {
        var there = new HashSet<uint>();
        foreach (var frame in sees.Frames)
        {
            if (!TkPacket.TryParse(frame, out var pkt, out _)) continue;
            var b = TkCrypt.Crypt(pkt.Body, pkt.Increment, TkCrypt.LoginKey);
            switch (pkt.Opcode)
            {
                case ServerOp.MapInfo: there.Clear(); break;
                case ServerOp.PlayerLook: there.Add(BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(5))); break;
                case ServerOp.CreatureList:
                    for (int i = 0; i < BinaryPrimitives.ReadUInt16BigEndian(b); i++) there.Add(BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(6 + i * 12)));
                    break;
                case ServerOp.Despawn:
                    for (int i = 0; i < b[0]; i++) there.Remove(BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(1 + i * 4)));
                    break;
            }
        }
        return there;
    }

    private static List<string> About(RecordingOutbound sees, Session who) => LogoutFigureTests.About(sees, who);

    private static bool Drawn(Session viewer, Session who) =>
        ((Dictionary<uint, byte>)DrawnPeers.GetValue(viewer)!).ContainsKey(who.PlayerId);

    /// <summary>Whether <paramref name="id"/>, a player, a creature or an item, is on the viewer's drawn list.</summary>
    internal static bool Listed(Session viewer, uint id) =>
        ((Dictionary<uint, byte>)DrawnPeers.GetValue(viewer)!).ContainsKey(id)
        || ((Dictionary<uint, byte>)DrawnMobs.GetValue(viewer)!).ContainsKey(id) || ((HashSet<uint>)ShownItems.GetValue(viewer)!).Contains(id);

    /// <summary>A command as the read loop runs one: a framed 0x0E chat line.</summary>
    private static byte[] ChatFrame(string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        var body = new byte[2 + bytes.Length];
        body[1] = (byte)bytes.Length;
        bytes.CopyTo(body, 2);
        return SessionFixture.Frame(ClientOp.Chat, body);
    }

    private (Session Session, RecordingOutbound Out, Character Character) Player(ushort map, int x, int y, string? name = null)
    {
        var p = _fx.PlayerWith(name ?? $"GateFig{Interlocked.Increment(ref _serial)}", c =>
        {
            TrapSupport.Size(c, map);
            c.MaxHp = 1_000; c.Hp = 1_000; c.Totem = 0;
        }, map, (ushort)x, (ushort)y);
        _in.Add((p.session, p.character));
        _fx.World.Online.Register(p.session.UserKey, p.session, out _);
        return p;
    }

    private void LeaveAll()
    {
        foreach (var (s, c) in _in)
        {
            _fx.World.LeaveMap(s, c.Map);
            _fx.World.Online.Unregister(s.UserKey, s);
        }
        _in.Clear();
    }
}
