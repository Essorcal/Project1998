using System.Reflection;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// An item or a creature that is off the map, or a viewer who has left it, ends with nothing drawn and no entry kept (the
/// project owner, 2026-12-30, "Fix them too").
///
/// <para>The heartbeat reads a map's creatures and items once and draws them later, so one taken away in between had its
/// removal sent first and its figure after: it stayed on that screen, and on the viewer's drawn list. Each way off a map is
/// run here at two points. "beat" is after the roster is read and before the viewer is swept. "frame" is on another thread
/// while the draw itself is about to go out. Nothing depends on timing.</para>
///
/// <para>Each row has a <see cref="World"/> of its own, since one of the ways rebuilds every creature there is.</para>
/// </summary>
[Collection("world")]
public sealed class GoneFromTheMapTests
{
    // Heaven's Servant: a real map, for its doorway mark at (7,14). Nothing lives on it.
    private const ushort From = 3913, To = 58937, X = 7, Y = 13;
    private const uint TrapId = 77;
    private const int Merchant = 990_137;

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo DrawnMobs = typeof(Session).GetField("_drawnMobs", Private)!,
        ShownItems = typeof(Session).GetField("_shownItems", Private)!, TrapMarkers = typeof(Session).GetField("_trapMarkers", Private)!,
        WarpMarkers = typeof(Session).GetField("_warpMarkers", Private)!;

    private readonly SessionFixture _fx;
    private readonly World _world = new();

    public GoneFromTheMapTests(SessionFixture fx) => _fx = fx;

    public static TheoryData<string, string, string> Ways()
    {
        var rows = new TheoryData<string, string, string>();
        foreach (var (what, how) in new[]
        {
            ("item", "picked up"), ("item", "viewer leaves"),
            ("creature", "killed"), ("creature", "taken off"), ("creature", "@kill"), ("creature", "@reload"), ("creature", "viewer leaves"),
            ("merchant", "switched off"), ("merchant", "viewer leaves"),
            ("trap mark", "trap goes off"), ("trap mark", "viewer leaves"),
            ("doorway mark", "switched off"), ("doorway mark", "viewer leaves"),
        })
        foreach (var point in new[] { "beat", "frame" })
            rows.Add(what, how, point);
        return rows;
    }

    /// <summary>What went is on neither the screen nor the list, now and three beats on; what stayed is on both; and what
    /// can come back is drawn again when it does. Red without <c>Session.TakeBackIfGone</c>, but for the rows where the
    /// sweep asks first: a dead creature is not drawn, and a mark is off the viewer's own list.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public void WhatIsOffTheMapIsNotDrawn(string what, string how, string point)
    {
        var (v, vc) = Viewer();
        var sees = GateFigureTests.Tap(v, _ => { });
        var item = new GroundItem { Id = _world.AllocateItemId(), ItemId = -1, Graphic = 100, X = X + 1, Y = Y };
        var mob = new Mob(_world.AllocateMobId(), 1, X + 2, Y, "Goner", 100);
        var stays = new Mob(_world.AllocateMobId(), 1, X - 1, Y, "Stayer", 100);
        var lies = new GroundItem { Id = _world.AllocateItemId(), ItemId = -1, Graphic = 100, X = X - 2, Y = Y };
        _world.DropItem(From, lies);
        uint id;
        switch (what)
        {
            case "item": _world.DropItem(From, item); id = item.Id; break;
            case "creature": _world.AddMob(From, mob); id = mob.Id; break;
            case "merchant": id = PlaceMerchant(); break;
            case "trap mark":
                typeof(Session).GetMethod("MarkRevealedTraps", Private)!.Invoke(v, new object[] { new[] { new Trap { Id = TrapId, X = X + 1, Y = Y } } });
                id = ((Dictionary<uint, GroundItem>)TrapMarkers.GetValue(v)!)[TrapId].Id;
                break;
            default:
                typeof(Session).GetMethod("StampWarpMarkers", Private)!.Invoke(v, new object[] { false });
                id = ((List<GroundItem>)WarpMarkers.GetValue(v)!).First(m => (m.X, m.Y) == (X, Y + 1)).Id;
                break;
        }
        if (how is not ("@kill" or "@reload")) _world.AddMob(From, stays);
        _world.TickOnceForTest();
        Assert.True(Listed(v, id) && Listed(v, lies.Id));
        foreach (var gone in new[] { id, stays.Id, lies.Id }) v.DespawnEntity(gone);   // so the next beat draws all three

        void Go()
        {
            switch (what, how)
            {
                case (_, "viewer leaves"): Move(v, To); break;
                case (_, "picked up"): Assert.Same(item, _world.PickUp(From, item.X, item.Y)); break;
                case (_, "killed"): Assert.True(_world.TryDamage(From, mob, 100_000, out bool died) && died); break;
                case (_, "taken off"): Assert.True(_world.DespawnMob(From, mob)); break;
                case (_, "@kill"): Assert.Equal(1, _world.ClearMap(From)); break;
                case (_, "@reload"): _world.RebuildPopulation(); break;
                case ("merchant", _): Assert.Equal(1, _world.DisableNpc(Merchant)); break;
                case ("trap mark", _): v.ClearTrapMarker(TrapId); break;
                default: typeof(Session).GetMethod("ClearWarpMarkers", Private)!.Invoke(v, null); break;
            }
        }
        if (point == "beat") sees = AfterTheRead(v, Go); else sees = AsItIsSent(v, id, Go);

        bool left = how == "viewer leaves";
        for (int beat = 0; beat < 3; beat++)
        {
            var screen = GateFigureTests.OnScreen(sees);
            Assert.False(screen.Contains(id), $"on the screen, beat {beat}");
            Assert.False(Listed(v, id), $"on the list, beat {beat}");
            Assert.Equal((!left, !left), (screen.Contains(lies.Id), Listed(v, lies.Id)));
            if (how is not ("@kill" or "@reload")) Assert.Equal((!left, !left), (screen.Contains(stays.Id), Listed(v, stays.Id)));
            _world.TickOnceForTest();
        }

        // And back again.
        if (left) Move(v, From);
        else if (what == "item") _world.DropItem(From, item);
        else if (how == "taken off") _world.AddMob(From, mob);
        else return;
        if (what is "trap mark" or "doorway mark") return;   // a mark lasts until its viewer leaves the map
        Assert.Contains(id, GateFigureTests.OnScreen(sees));
        Assert.True(Listed(v, id));
    }

    // ===== helpers ==============================================================================================

    private (Session, Character) Viewer()
    {
        var c = new Character
        {
            SchemaVersion = Character.CurrentSchemaVersion, Id = _world.AllocatePlayerId(), Name = "GoneFromMap",
            Map = From, X = X, Y = Y, MaxHp = 1_000, Hp = 1_000,
        };
        TrapSupport.Size(c, From);
        var v = new Session(new RecordingOutbound(), 2005, _fx.Store, _world, c);
        _world.EnterMap(v, From);
        return (v, c);
    }

    private uint PlaceMerchant()
    {
        var def = new NpcDef
        {
            Id = Merchant, Key = "test_merchant", Name = "Merchant", Map = From, X = X + 1, Y = Y, Dir = 2, Look = 1, Color = 0,
            IsChar = false, Shop = true, Repair = false, Bank = false, MoveTime = 0, ReturnDistance = 0,
        };
        _world.UnderWorldLockForTest(() => typeof(World).GetMethod("PlaceNpc", Private)!.Invoke(_world, new object[] { def }));
        return _world.NpcsNear(From, X, Y, 5).Single(m => m.NpcDefId == Merchant).Id;
    }

    private static void Move(Session who, ushort map)
    {
        var size = Content.Maps.TryGetValue(map, out var m) ? (m.Xs, m.Ys) : ((ushort)100, (ushort)100);
        Assert.NotNull(typeof(Session).GetMethod("EnterMap", Private)!.Invoke(who, new object[]
            { map, size.Item1, size.Item2, X, Y, "Gone from the map", ArrivalPolicy.Clamp }));
    }

    /// <summary>One beat, with <paramref name="go"/> run after it has read the map and before it sweeps the viewer.</summary>
    private RecordingOutbound AfterTheRead(Session v, Action go)
    {
        var sees = GateFigureTests.Tap(v, _ => { });
        int thread = Environment.CurrentManagedThreadId, ran = 0;
        Exception? thrown = null;   // the beat isolates each viewer's sweep, so a throw in here would only be logged
        Session.PeerSweepProbeForTest = () =>
        {
            if (Environment.CurrentManagedThreadId != thread || ran++ > 0) return;
            try { go(); }
            catch (Exception e) { thrown = e; }
        };
        try { _world.TickOnceForTest(); }
        finally { Session.PeerSweepProbeForTest = null; }
        Assert.True(ran > 0, "the beat swept nobody");
        Assert.True(thrown is null, $"it threw: {thrown}");
        return sees;
    }

    /// <summary>One beat, with <paramref name="go"/> run to its end on a thread of its own when the frame that draws
    /// <paramref name="id"/> is about to go out.</summary>
    private RecordingOutbound AsItIsSent(Session v, uint id, Action go)
    {
        Thread? other = null;
        Exception? thrown = null;
        var sees = GateFigureTests.Tap(v, frame =>
        {
            if (other is not null || frame[3] != ServerOp.CreatureList) return;
            var one = new RecordingOutbound();
            one.Send(frame);
            if (!GateFigureTests.OnScreen(one).Contains(id)) return;
            other = new Thread(() => { try { go(); } catch (Exception e) { thrown = e; } }) { IsBackground = true };
            other.Start();
            other.Join(TimeSpan.FromSeconds(60));
        });
        _world.TickOnceForTest();
        Assert.True(other is not null, "the beat never drew it");
        Assert.False(other!.IsAlive, "it never finished");
        Assert.True(thrown is null, $"it threw: {thrown}");
        return sees;
    }

    private static bool Listed(Session v, uint id) =>
        ((Dictionary<uint, byte>)DrawnMobs.GetValue(v)!).ContainsKey(id) || ((HashSet<uint>)ShownItems.GetValue(v)!).Contains(id);
}
