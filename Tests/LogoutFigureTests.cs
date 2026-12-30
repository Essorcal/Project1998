using System.Reflection;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// Nobody is left looking at a player who has logged out (the project owner, 2026-12-29: "No figure is left standing. A
/// blow thrown before you left still lands and can still kill you.").
///
/// <para>The logout takes the figure off everyone's screen once (<c>World.LeaveMap</c>). One drawn after that stayed for as
/// long as the watcher did, because the heartbeat's sweep only visits players still on the map. Four things drew one: a
/// stealth that ran out on the heartbeat the player left in, a killing blow queued before the logout, a blow that broke a
/// worn piece, and a sweep walking a roster read before the logout. The last needs no spell and no fight.</para>
///
/// <para>The logout is the real end of the read loop, and the blows go through the heartbeat's own queue and flush. What
/// the watcher's client holds is read off the wire. Content-free maps no other class uses.</para>
/// </summary>
[Collection("world")]
public sealed class LogoutFigureTests
{
    private const ushort StealthMap = 58930, BlowMap = 58931, CostMap = 58932, SweepMap = 58933, ParkMap = 58934;
    private const ushort CX = 10, CY = 10;
    private const int TenMinutes = 600_000, Lethal = 10_000_000;

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static FieldInfo Field(string name) => typeof(Session).GetField(name, Private)!;
    private static readonly FieldInfo CharField = Field("_char"), Leaving = Field("_leaving"),
        StealthUntil = Field("_stealthUntil");

    private readonly SessionFixture _fx;
    private static int _serial;

    public LogoutFigureTests(SessionFixture fx) => _fx = fx;

    // ===== a stealth that runs out ==============================================================================

    /// <summary>The heartbeat has found the stealth run out, and the player is gone before it is drawn ended: logged out,
    /// part-way through a teardown that has let go of its monitor, or replaced by a second login and still on the map. The
    /// watcher is sent nothing about them on that beat but the logout's own removal, and nothing after it. A player who
    /// stays is drawn as always: taken off, then their own look, and the spell's own line to them. The row holds no stealth
    /// either way. Red without <c>RevertStealth</c>'s test, each way of being gone with its own half of it left out;
    /// "stays" is green either way.</summary>
    [Theory]
    [InlineData("logout")]
    [InlineData("part-way")]
    [InlineData("second login")]
    [InlineData("stays")]
    public void AStealthThatRunsOutOnAPlayerWhoIsGoneIsNotDrawn(string how)
    {
        var (watcher, seen, _) = Player(StealthMap, CX - 2);
        var (v, own, _) = Player(StealthMap, CX);
        try
        {
            v.WithState(() => v.LuaHide(Content.SpellByKey("blend")!, TenMinutes, 9));
            _fx.World.TickOnceForTest();
            Assert.False(Standing(seen, v));
            v.WithState(() => StealthUntil.SetValue(v, Environment.TickCount64 - 1));

            TickWith(() =>
            {
                Assert.True(v.IsStealthExpired);   // so this beat has it on its list
                seen.Clear(); own.Clear();         // the sweep, earlier in the beat, draws who is no longer hidden
                if (how == "logout") LogOut(v);
                else if (how == "part-way") v.WithState(() => Leaving.SetValue(v, true));
                else if (how == "second login") Assert.True(v.KickForReplacement());
            });

            var expected = how switch
            {
                "logout" => new[] { "gone" },
                "stays" => new[] { "gone", "drawn" },
                _ => Array.Empty<string>(),
            };
            Assert.Equal(expected, About(seen, v));
            Assert.Equal(how == "stays", SpellCastSupport.MiniTexts(own).Contains("You are no longer invisible."));

            if (how != "logout") LogOut(v);
            for (int i = 0; i < 5; i++) _fx.World.TickOnceForTest();
            Assert.Equal("gone", About(seen, v)[^1]);
            Assert.False(Standing(seen, v));
            var saved = Saved(v).Effects;
            Assert.Equal((0L, ""), (saved.StealthUntil, saved.StealthName));
        }
        finally { Leave(StealthMap, v, watcher); }
    }

    // ===== a blow queued before the logout ======================================================================

    /// <summary>A creature's blow is queued, the player logs out, the blow lands. It kills, or breaks what they wear; either
    /// redraws them. The watcher is left with no figure, whatever the player wore, and the blow shows no bar and plays no
    /// sound over nobody. Red without <c>ShowPlayer</c>'s test (the figure, every row); the last two lines are red without
    /// <c>TakeDamage</c>'s.</summary>
    [Theory]
    [InlineData("kills")]
    [InlineData("kills in a form")]
    [InlineData("kills in stealth")]
    [InlineData("breaks a worn piece")]
    public void ABlowAfterALogoutLeavesNoFigure(string what)
    {
        var (watcher, seen, _) = Player(BlowMap, CX - 2);
        var (v, _, c) = Player(BlowMap, CX);
        try
        {
            bool kills = what.StartsWith("kills", StringComparison.Ordinal);
            if (what.EndsWith("form", StringComparison.Ordinal))
                v.WithState(() => { v.LuaSetPendingMorph(29, 0, 0, TenMinutes); v.LuaApplyMorph(Content.SpellByKey("beast_mage")!); });
            if (what.EndsWith("stealth", StringComparison.Ordinal)) v.WithState(() => v.LuaSetStealth(TenMinutes));
            var piece = Content.Items.First(i => i is { Type: 3, Durability: > 0, Indestructible: false, Protected: false });
            if (!kills)
                v.WithState(() => c.Equipment.Add(new InvItem { ItemId = piece.Id, Slot = piece.EquipSlot, Amount = 1, Dura = 1 }));
            _fx.World.TickOnceForTest();
            LogOut(v);
            Assert.False(Standing(seen, v));
            seen.Clear();

            // A hit wears a piece about every second time.
            for (int i = 0; i < 200 && (kills ? !v.IsDead : c.Equipment.Count > 0); i++) Blow(BlowMap, v, kills ? Lethal : 1);

            Assert.Equal(kills, v.IsDead);
            Assert.Empty(c.Equipment);
            for (int i = 0; i < 5; i++) _fx.World.TickOnceForTest();
            Assert.False(Standing(seen, v));
            Assert.DoesNotContain("drawn", About(seen, v));
            Assert.DoesNotContain("bar", About(seen, v));
            Assert.Equal(0, HitSounds(seen));
        }
        finally { Leave(BlowMap, v, watcher); }
    }

    /// <summary>The same blow on a player who stays: the bar, the hit's sound and the ghost, as ever.</summary>
    [Fact]
    public void ABlowOnAPlayerWhoStaysIsShown()
    {
        var (watcher, seen, _) = Player(BlowMap, CX - 2);
        var (v, _, _) = Player(BlowMap, CX);
        try
        {
            seen.Clear();
            Blow(BlowMap, v, Lethal);
            Assert.True(v.IsDead);
            Assert.Equal(new[] { "bar", "gone", "drawn" }, About(seen, v).Take(3));
            Assert.Equal(1, HitSounds(seen));
            Assert.True(Standing(seen, v));
        }
        finally { Leave(BlowMap, v, watcher); }
    }

    /// <summary>What that blow costs is untouched: the row it leaves is the row the same blow leaves on a player who stayed
    /// in, field for field (the bag and purse are empty, since what falls out of them is rolled), and a purse loses its
    /// share to a pile on the floor. Green before this change and after it: only what others see changed.</summary>
    [Theory]
    [InlineData(99)]
    [InlineData(30)]
    public void ThatBlowCostsWhatItAlwaysDid(int level)
    {
        const uint exp = 1_000_000_000;
        var rows = new List<string>();
        foreach (bool logsOut in new[] { false, true })
        {
            var (v, _, c) = Player(CostMap, CX);
            try
            {
                v.WithState(() => { c.Level = (byte)level; c.Exp = exp; c.Karma = 3; v.LuaSetStealth(TenMinutes); });
                if (logsOut) { LogOut(v); Assert.Equal((exp, 1_000u), (Saved(v).Exp, Saved(v).Hp)); }
                Blow(CostMap, v, Lethal);
                var row = Saved(v);
                Assert.Equal(0u, row.Hp);
                Assert.True(row.Exp < exp, $"the death took no experience at level {level}");
                if (level == 99) Assert.Equal(exp / 2, row.Exp);
                row.Id = 0; row.Name = "";
                rows.Add(CharacterStore.Serialize(row));
            }
            finally { Leave(CostMap, v); }
        }
        Assert.Equal(rows[0], rows[1]);

        var (rich, _, rc) = Player(CostMap, CX);
        try
        {
            rich.WithState(() => rc.Coins = 1_000);
            LogOut(rich);
            Blow(CostMap, rich, Lethal);
            var pile = Assert.Single(_fx.World.ItemsOn(CostMap));
            Assert.InRange(pile.Amount, 50, 350);
            Assert.Equal((1_000u - (uint)pile.Amount, rich.PileKey), (Saved(rich).Coins, pile.Looter));
        }
        finally
        {
            Leave(CostMap, rich);
            while (_fx.World.PickUp(CostMap, CX, CY) is not null) { }
        }
    }

    // ===== a sweep that began before the logout =================================================================

    /// <summary>The heartbeat reads every map's roster once, then sweeps each viewer. A player who logs out in between is
    /// still on that roster: their removal has just told the viewer's sweep the figure is not drawn, so the sweep drew it
    /// again, for good. No spell or blow is needed, only a logout on the wrong beat. The same for a viewer who had not been
    /// sent them yet. Red without <c>ShowPlayer</c>'s test.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASweepThatBeganBeforeTheLogoutLeavesNoFigure(bool drawn)
    {
        var (watcher, seen, _) = Player(SweepMap, CX - 2);
        if (drawn) _fx.World.TickOnceForTest();
        var (v, _, _) = Player(SweepMap, CX);
        if (drawn) { _fx.World.TickOnceForTest(); Assert.True(Standing(seen, v)); }
        var (mover, _, _) = Player(SweepMap, CX + 1);   // an arrival, so this beat sweeps
        try
        {
            int thread = Environment.CurrentManagedThreadId, ran = 0;
            Session.PeerSweepProbeForTest = () =>
            {
                if (Environment.CurrentManagedThreadId == thread && ran++ == 0) LogOut(v);
            };
            try { _fx.World.TickOnceForTest(); }
            finally { Session.PeerSweepProbeForTest = null; }
            Assert.True(ran > 0, "the beat swept nobody");

            for (int i = 0; i < 5; i++) _fx.World.TickOnceForTest();
            Assert.False(Standing(seen, v));
            Assert.True(Standing(seen, mover));
        }
        finally { Session.PeerSweepProbeForTest = null; Leave(SweepMap, v, watcher, mover); }
    }

    /// <summary>The narrowest case: the draw has passed the test and is on its way out when the logout starts on another
    /// thread. The logout waits for the draw, so its removal comes after it. The viewer's connection holds the draw's frame
    /// back until the logout has either finished or blocked. Red with the subject's monitor let go before the send (the
    /// logout finishes first, and the held frame then puts the figure back).</summary>
    [Fact]
    public void ADrawOnItsWayOutIsFollowedByTheRemoval()
    {
        var (v, _, _) = Player(ParkMap, CX);
        var outbound = new ParkingOutbound($"recorder:Park{Interlocked.Increment(ref _serial)}");
        var viewer = new Session(outbound, 2005, _fx.Store, _fx.World, Character($"ParkViewer{_serial}", ParkMap, CX - 2));
        _fx.World.EnterMap(viewer, ParkMap);
        Thread? logout = null;
        try
        {
            outbound.Rec.Clear();
            outbound.OnLook = () =>
            {
                logout = new Thread(() => LogOut(v)) { IsBackground = true };
                logout.Start();
                Assert.True(SpinWait.SpinUntil(() => !logout.IsAlive || (logout.ThreadState & ThreadState.WaitSleepJoin) != 0,
                                               TimeSpan.FromSeconds(60)), "the logout neither finished nor blocked");
            };
            viewer.ShowPlayer(v);
            Assert.NotNull(logout);
            Assert.True(logout!.Join(TimeSpan.FromSeconds(60)), "the logout never finished");

            Assert.Equal(new[] { "drawn", "gone" }, About(outbound.Rec, v));
        }
        finally { Leave(ParkMap, v, viewer); }
    }

    // ===== helpers ==============================================================================================

    /// <summary>A recorder that runs <see cref="OnLook"/> once before it takes the first player look (0x33).</summary>
    private sealed class ParkingOutbound : IOutbound
    {
        public readonly RecordingOutbound Rec;
        public Action? OnLook;
        public ParkingOutbound(string remote) => Rec = new RecordingOutbound(remote);
        public string Remote => Rec.Remote;
        public int Capacity => int.MaxValue;
        public int QueueDepth => 0;
        public bool Send(byte[] frame)
        {
            if (frame[3] == ServerOp.PlayerLook && Interlocked.Exchange(ref OnLook, null) is { } first) first();
            return Rec.Send(frame);
        }
        public void Close() => Rec.Close();
    }

    /// <summary>What <paramref name="outbound"/>'s client was sent about <paramref name="who"/>, frame by frame: "gone"
    /// (0x0E), "drawn" (0x33, or the creature's 0x07), "patched" (0x1d, which only changes a figure that is there) and "bar"
    /// (0x13).</summary>
    internal static List<string> About(RecordingOutbound outbound, Session who)
    {
        uint id = who.PlayerId;
        var said = new List<string>();
        foreach (var frame in outbound.Frames)
        {
            if (!TkPacket.TryParse(frame, out var pkt, out _)) continue;
            var b = TkCrypt.Crypt(pkt.Body, pkt.Increment, TkCrypt.LoginKey);
            switch (pkt.Opcode)
            {
                case ServerOp.Despawn:
                    for (int i = 0, at = 1; i < b[0]; i++, at += 4) if (U32(b, at) == id) said.Add("gone");
                    break;
                case ServerOp.CreatureList:
                    for (int i = 0, n = (b[0] << 8) | b[1], at = 2; i < n; i++, at += 12) if (U32(b, at + 4) == id) said.Add("drawn");
                    break;
                case ServerOp.PlayerLook when U32(b, 5) == id: said.Add("drawn"); break;
                case ServerOp.LookUpdate when U32(b, 0) == id: said.Add("patched"); break;
                case ServerOp.Damage when U32(b, 0) == id: said.Add("bar"); break;
            }
        }
        return said;
    }

    /// <summary>Whether that client is left with a figure of <paramref name="who"/>.</summary>
    private static bool Standing(RecordingOutbound outbound, Session who) =>
        About(outbound, who).LastOrDefault(s => s is "gone" or "drawn") == "drawn";

    private static int HitSounds(RecordingOutbound outbound) =>
        outbound.BodiesOf(ServerOp.Audio).Count(b => ((b[2] << 8) | b[3]) == Session.MobHitSfx);

    private static uint U32(byte[] b, int at) => (uint)((b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3]);

    /// <summary>The read loop's exit: the real teardown.</summary>
    private static void LogOut(Session s) => s.EndReadLoopAsync(Task.CompletedTask).GetAwaiter().GetResult();

    /// <summary>A creature's swing for <paramref name="raw"/> as the heartbeat runs one it queued: its own queue and flush.
    /// The regen clock starts from 0, so this flush is no regen beat.</summary>
    private void Blow(ushort map, Session target, int raw)
    {
        var brute = new Mob { Id = _fx.World.AllocateMobId(), Name = "Late brute", Key = "", Level = 1, MinDam = raw, MaxDam = raw,
                              X = CX, Y = CY + 1, Dir = 0 };
        _fx.World.RegenClockMsForTest = 0;
        var q = new World.TickQueues();
        q.Hits.Add((map, brute, target));
        _fx.World.FlushTickForTest(q);
    }

    /// <summary>One beat with <paramref name="between"/> run inside it, after the beat has listed what ran out and before it
    /// acts on it. Only on this thread: the seam is static.</summary>
    private void TickWith(Action between)
    {
        int thread = Environment.CurrentManagedThreadId, ran = 0;
        World.PhaseProbeForTest = () =>
        {
            if (Environment.CurrentManagedThreadId != thread) return;
            ran++;
            between();
        };
        try { _fx.World.TickOnceForTest(); }
        finally { World.PhaseProbeForTest = null; }
        Assert.Equal(1, ran);
    }

    private Character Saved(Session s)
    {
        var load = _fx.Store.Load(s.CharName);
        Assert.Equal(CharacterLoadStatus.Ok, load.Status);
        return load.Character!;
    }

    private Character Character(string name, ushort map, int x) => Shape(new Character
    {
        SchemaVersion = Shared.Character.CurrentSchemaVersion, Id = _fx.World.AllocatePlayerId(), Name = name, Map = map,
        X = (ushort)x, Y = CY,
    });

    private static Character Shape(Character c)
    {
        c.MapXs = 30; c.MapYs = 30; c.MaxHp = 1_000; c.Hp = 1_000; c.Totem = 0;
        c.SettingFlags &= ~Shared.Character.SettingBit(4);
        return c;
    }

    private (Session Session, RecordingOutbound Out, Character Character) Player(ushort map, int x) =>
        _fx.PlayerWith($"LateFig{Interlocked.Increment(ref _serial)}", c => Shape(c), map, (ushort)x, CY);

    /// <summary>Off the map, and a parked slot out of the registry.</summary>
    private void Leave(ushort map, params Session[] sessions)
    {
        foreach (var s in sessions)
        {
            _fx.World.LeaveMap(s, map);
            _fx.World.Online.Register(s.UserKey, s, out _);
            _fx.World.Online.Unregister(s.UserKey, s);
        }
    }
}
