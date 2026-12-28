using System.Buffers.Binary;
using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A player under a curse whose RTK script repeats graphic 34 shows it once a second to everyone nearby, until the curse ends
/// (the project owner, 2026-12-23, "As RTK, show it"; RTK's <c>bl_duratimer</c>, <c>rtk/src/map/pc.c:192</c>). The beats run
/// at times each fact chooses (<c>TickCurseGraphic</c>'s clock), so none waits.
/// </summary>
[Collection("world")]
public sealed class CursedPlayerGraphicTests
{
    private const ushort Map = 65342;   // content-free: no registry row, no terrain, no spawns
    private const int Anim = 34, TenMinutes = 600_000;
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    private readonly SessionFixture _fx;
    public CursedPlayerGraphicTests(SessionFixture fx) => _fx = fx;

    /// <summary>First one second after the cast, then once a second to the curse's end, seen by the cursed player and a
    /// watcher alike, with no sound.</summary>
    [Fact]
    public void ItShowsOnceASecondToEveryoneUntilTheCurseEnds() => WithPair((s, own, watcher) =>
    {
        long t0 = Environment.TickCount64;
        Curse(s, "scourge_poet", 60_000);
        long late = Environment.TickCount64 - t0;   // the cast read the clock somewhere in here
        s.TickCurseGraphic(t0 + 999);
        Assert.Equal(0, Seen(own, s));
        s.TickCurseGraphic(t0 + 1_000 + late);
        Assert.Equal(1, Seen(own, s));
        for (long t = 1_333 + late; t < 90_000; t += 333) s.TickCurseGraphic(t0 + t);
        Assert.InRange(Seen(own, s), 59, 60);
        Assert.Equal(Seen(own, s), Seen(watcher, s));
        Assert.Empty(own.BodiesOf(ServerOp.Audio));
        Assert.Empty(watcher.BodiesOf(ServerOp.Audio));
    });

    /// <summary>Every key in the set shows it; the curses RTK gives no graphic, and the two with no RTK script, show none.</summary>
    [Fact]
    public void OnlyACurseWhoseScriptRepeatsItShowsIt() => WithPair((s, own, _) =>
    {
        foreach (string key in Session.CurseGraphicKeys) Assert.True(Flashes(s, own, key), key);
        foreach (string key in new[] { "dishearten_poet", "dark_fear_poet", "break_will_poet", "harshen_attack_poet",
                                       "suppress_mage", "deteriorate_poet", "smoke_screen" })
            Assert.False(Flashes(s, own, key), key);
    });

    /// <summary>A cure stops it at once, and so does death, which takes the curse with it.</summary>
    [Fact]
    public void ACureAndADeathStopIt() => WithPair((s, own, _) =>
    {
        Curse(s, "vex_mage", TenMinutes);
        Assert.Equal(1, s.WithState(() => s.LuaCureCategory("curses")));
        Assert.Equal(0, Beats(s, own));

        Curse(s, "vex_mage", TenMinutes);
        Assert.True(Beats(s, own) > 0);
        s.WithState(() => typeof(Session).GetMethod("ClearAllTimedEffects", Private)!.Invoke(s, null));
        Assert.Equal(0, Beats(s, own));
    });

    /// <summary>An invisible player shows none under any curse, to anyone, and shows it again once they can be seen and the
    /// curse still runs. RTK's scripts ask the same (<c>block.state ~= 2</c>, <c>PC_INVIS</c>), but for Pestilence's, which
    /// draws all the while; here it does not (the project owner, 2026-12-28, "Never while invisible").</summary>
    [Fact]
    public void AnInvisiblePlayerShowsNoneUntilSeenAgain() => WithPair((s, own, watcher) =>
    {
        foreach (string key in Session.CurseGraphicKeys)
        {
            Curse(s, key, TenMinutes);
            s.WithState(() => s.LuaSetStealth(TenMinutes));
            watcher.Clear();
            Assert.True(Beats(s, own) == 0, $"{key}: drawn over an invisible player");
            Assert.Equal(0, Seen(watcher, s));
            s.WithState(() => typeof(Session).GetField("_stealthUntil", Private)!.SetValue(s, 0L));
            Assert.True(Beats(s, own) > 0, $"{key}: not drawn once the player was seen again");
            Assert.Equal(Seen(own, s), Seen(watcher, s));
            s.WithState(() => s.LuaCureCategory("curses"));
        }
    });

    /// <summary>A curse that comes back with a relog brings its graphic back.</summary>
    [Fact]
    public void ARelogKeepsIt()
    {
        var (s, _, c) = _fx.PlayerWith("CurseFxRelog", Alive, Map, 5, 5);
        Session? again = null;
        try
        {
            Curse(s, "hindrance_mage", TenMinutes);
            s.WithState(() => typeof(Session).GetMethod("CaptureTimedEffects", Private)!.Invoke(s, null));
            _fx.World.LeaveMap(s, Map);
            var own = new RecordingOutbound("recorder:CurseFxRelog2");
            again = new Session(own, 2005, _fx.Store, _fx.World, c);
            _fx.World.EnterMap(again, Map);
            again.WithState(() => typeof(Session).GetMethod("RestoreTimedEffects", Private)!.Invoke(again, null));
            Assert.True(Beats(again, own) > 0);
        }
        finally { _fx.World.LeaveMap(again ?? s, Map); }
    }

    /// <summary>The world's own beat runs it.</summary>
    [Fact]
    public void TheWorldBeatRunsIt() => WithPair((s, own, watcher) =>
    {
        Curse(s, "scourge_poet", TenMinutes);
        typeof(Session).GetField("_curseFxNext", Private)!.SetValue(s, 0L);
        own.Clear(); watcher.Clear();
        _fx.World.TickOnceForTest();
        Assert.Equal(1, Seen(own, s));
        Assert.Equal(1, Seen(watcher, s));
    });

    private static void Alive(Character c) { c.Hp = 500; c.MaxHp = 500; }

    private static void Curse(Session s, string key, int ms) => s.ReceiveCurse("armor", 10, ms, key, key, "curses");

    private static bool Flashes(Session s, RecordingOutbound own, string key)
    {
        Curse(s, key, TenMinutes);
        bool seen = Beats(s, own) > 0;
        s.WithState(() => s.LuaCureCategory("curses"));
        return seen;
    }

    /// <summary>How many graphics five seconds of beats draw, on a clock that starts now.</summary>
    private static int Beats(Session s, RecordingOutbound own)
    {
        own.Clear();
        long now = Environment.TickCount64;
        // Each call starts its own five seconds, so an earlier call's beats must not have pushed the due time past them.
        var next = typeof(Session).GetField("_curseFxNext", Private)!;
        if ((long)next.GetValue(s)! > now + 1_000) next.SetValue(s, now + 1_000);
        for (long t = 0; t <= 5_000; t += 333) s.TickCurseGraphic(now + t);
        return Seen(own, s);
    }

    private static int Seen(RecordingOutbound to, Session over) =>
        to.BodiesOf(ServerOp.Effect).Count(b => b.Length >= 5
            && BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0)) == over.PlayerId
            && b[4] - ServerConfig.Current.EfxWireOffset == Anim);

    private void WithPair(Action<Session, RecordingOutbound, RecordingOutbound> body)
    {
        var (s, own, _) = _fx.PlayerWith("CurseFxVictim", Alive, Map, 5, 5);
        var (w, watcher, _) = _fx.PlayerWith("CurseFxWatcher", Alive, Map, 7, 5);
        try { own.Clear(); watcher.Clear(); body(s, own, watcher); }
        finally { _fx.World.LeaveMap(s, Map); _fx.World.LeaveMap(w, Map); }
    }
}
