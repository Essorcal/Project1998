using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;
using static Tests.Support.TrapSupport;

namespace Tests;

/// <summary>
/// The Rogue's Bladestorm trap (the project owner, 2026-12-29): "As RTK it catches players on PvP maps only, and drains its
/// owner 5,000 mana a second while it stands. It would still leave a player 1 vita, where RTK can kill." It used to catch any
/// player anywhere, a ghost too, and to cost its 1,520 mana and nothing more. RTK:
/// <c>rtklua/Accepted/NPCs/trap/rogue_traps/bladestorm_trap.lua</c> (the click's tests :15-23, the action :2-12) and
/// <c>rtklua/Accepted/Spells/rogue/bladestorm_trap.lua</c> (addNPC's 1000 and 21000).
///
/// <para>Nothing waits: a drain is made due by its own deadline, and the regeneration clock is held off the beat.</para>
/// </summary>
[Collection("world")]
public sealed class BladestormTrapTests
{
    private const uint Vita = 100_000, Mana = 200_000;
    private const long SlackMs = 5_000;

    private static FieldInfo Private(string name) => typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo Leaving = Private("_leaving"), Replaced = Private("_replaced");

    private readonly SessionFixture _fx;
    private static int _serial;
    public BladestormTrapTests(SessionFixture fx) => _fx = fx;

    // ===== whom it catches =====================================================================================

    /// <summary>A player alive on a PvP map springs it with their own step, their own trap too: half their vita and 35,000 to 0
    /// armour off, "AIEE~!", never the last vita. Red with it taken out of the players' filter.</summary>
    [Fact]
    public void ItCatchesAPlayerOnAPvpMapAndLeavesOneVita()
    {
        foreach (var (vita, own, left) in new[] { (Vita, false, 15_000u), (Vita, true, 15_000u), (60_000u, false, 1u), (1u, false, 1u) })
        {
            var (x, y) = OpenRun(Arena, 0);
            var (s, o, c) = Player("Walker", Arena, x, y, vita);
            try
            {
                _fx.World.PlaceTrap(Arena, (ushort)(x + 1), (ushort)y, World.Bladestorm, own ? s.PlayerId : Owner, Environment.TickCount64 + 600_000);
                o.Clear();
                Walk(s, East);
                Assert.True(c.Hp == left && !s.IsDead && TrapsAt(_fx.World, Arena, x + 1, y) == 0
                            && Lines(o) == "AIEE~! A trap goes off right beneath you!", $"from {vita}: vita {c.Hp}, [{Lines(o)}]");
            }
            finally { ClearTraps(_fx.World, Arena); _fx.World.LeaveMap(s, Arena); }
        }
    }

    /// <summary>Off a PvP map, as a ghost, while logging out or once replaced, a player walks over it: nothing is said or
    /// taken, it stays, and the next creature springs it for three quarters of its vita as before (a map under 60000). Red
    /// with the old filter, which sprang on all four.</summary>
    [Fact]
    public void ElsewhereItStaysForTheNextCreature()
    {
        const ushort field = 41;
        Assert.False(Content.IsPvpMap(field));
        foreach (var (what, map, vita, latch, on, off) in new (string, ushort, uint, FieldInfo?, object?, object?)[]
                 { ("off PvP", field, Vita, null, null, null), ("ghost", Arena, 0, null, null, null),
                   ("leaving", Arena, Vita, Leaving, true, false), ("replaced", Arena, Vita, Replaced, 1, 0) })
        {
            var (x, y) = OpenRun(map, 0);
            var (s, o, c) = Player("Walker", map, x, y, vita);
            var mob = new Mob(_fx.World.AllocateMobId(), 1, (ushort)(x + 2), (ushort)y, "Trap taker", 1_000_000);
            try
            {
                _fx.World.PlaceTrap(map, (ushort)(x + 1), (ushort)y, World.Bladestorm, Owner, Environment.TickCount64 + 600_000);
                o.Clear();
                latch?.SetValue(s, on);
                try { s.WithState(() => _fx.World.CheckPlayerTrapTrigger(s, map, (ushort)(x + 1), (ushort)y, East)); }
                finally { latch?.SetValue(s, off); }
                Assert.True(TrapsAt(_fx.World, map, x + 1, y) == 1 && c.Hp == vita && Lines(o) == "", $"{what}: vita {c.Hp}, [{Lines(o)}]");
                _fx.World.LeaveMap(s, map);
                _fx.World.AddMob(map, mob);
                _fx.World.FlushTickForTest(Step(_fx.World, map, mob, x + 1, y, 3));
                Assert.True(TrapsAt(_fx.World, map, x + 1, y) == 0 && mob.Hp == 250_000, $"{what}: the creature has {mob.Hp}");
            }
            finally { ClearTraps(_fx.World, map); _fx.World.DespawnMob(map, mob); _fx.World.LeaveMap(s, map); }
        }
    }

    // ===== the drain ===========================================================================================

    /// <summary>The spell itself: 1,520 mana, then 5,000 at each second of the trap's 21, on another map than its owner's too,
    /// the last with its end (RTK's timer runs the action before it asks the duration), and nothing after. Red with the drain
    /// taken out of the tick, and with it queued after the expiry sweep (20).</summary>
    [Fact]
    public void ItDrainsItsOwnerEachSecondUntilItEnds()
    {
        ushort map = SessionFixture.FreshMap(), away = SessionFixture.FreshMap();
        var (s, _, c) = Player("Owner", map, 20, 20, configure: ch => ch.Spells.Add(Content.SpellByKey("set_bladestorm_trap")!.Id));
        try
        {
            long before = Environment.TickCount64;
            s.Receive(SpellCastSupport.CastFrame(0));
            Assert.Equal(Mana - 1_520, c.Mp);
            var trap = Assert.Single(_fx.World.TrapsNear(map, 20, 20, 0));
            Assert.InRange(trap.NextDrain, before + 1_000, Environment.TickCount64 + 1_000);
            Assert.InRange(trap.ExpiresAt, before + 21_000, Environment.TickCount64 + 21_000);
            Beat();
            Assert.True(trap.NextDrain < before + 1_000 + SlackMs);
            _fx.World.LeaveMap(s, map);
            _fx.World.EnterMap(s, away);
            uint start = c.Mp;
            for (int second = 1; second <= 21; second++)
            {
                long now = Environment.TickCount64;
                trap.NextDrain = now;
                if (second == 21) trap.ExpiresAt = now;
                Beat();
                Assert.Equal(start - 5_000u * (uint)second, c.Mp);
                Assert.True(trap.NextDrain > now, "due twice in one beat");
            }
            Assert.Equal(0, TrapsAt(_fx.World, map, 20, 20));
            trap.NextDrain = 1;
            Beat();
            Assert.Equal(start - 105_000, c.Mp);
        }
        finally { ClearTraps(_fx.World, map); _fx.World.LeaveMap(s, map); _fx.World.LeaveMap(s, away); }
    }

    /// <summary>Not below 0; a dead owner too (the script asks no state); nothing off one who is leaving or replaced, and
    /// nothing at all for an owner who is not online. A trap that has sprung drains no more. Red with the leaving test taken
    /// out of <c>Session.DrainForBladestorm</c>.</summary>
    [Fact]
    public void ItTakesNoMoreThanThereIsAndNothingFromOneWhoIsGone()
    {
        ushort map = SessionFixture.FreshMap();
        var (s, _, c) = Player("Owner", map, 20, 20);
        var mob = new Mob(_fx.World.AllocateMobId(), 1, 21, 20, "Trap taker", 1_000_000);
        _fx.World.AddMob(map, mob);
        try
        {
            var trap = _fx.World.PlaceTrap(map, 20, 20, World.Bladestorm, s.PlayerId, Environment.TickCount64 + 600_000);
            _fx.World.PlaceTrap(map, 30, 20, World.Bladestorm, Owner, Environment.TickCount64 + 600_000).NextDrain = 1;
            void Due(string what, uint mana, uint left)
            {
                c.Mp = mana;
                trap.NextDrain = Environment.TickCount64;
                Beat();
                Assert.True(c.Mp == left, $"{what}: {mana} -> {c.Mp}, not {left}");
            }
            Due("plenty", 5_001, 1);
            Due("just enough", 5_000, 0);
            Due("too little", 4_999, 0);
            Due("none", 0, 0);
            foreach (var (latch, on, off) in new (FieldInfo, object, object)[] { (Leaving, true, false), (Replaced, 1, 0) })
            {
                latch.SetValue(s, on);
                try { c.Mp = 9_000; s.DrainForBladestorm(); Assert.Equal(9_000u, c.Mp); }
                finally { latch.SetValue(s, off); }
            }
            c.Hp = 0;
            Due("a ghost", 9_000, 4_000);
            c.Hp = Vita;
            _fx.World.FlushTickForTest(Step(_fx.World, map, mob, 20, 20, 3));
            Assert.Equal(0, TrapsAt(_fx.World, map, 20, 20));
            Due("sprung", 9_000, 9_000);
        }
        finally { ClearTraps(_fx.World, map); _fx.World.DespawnMob(map, mob); _fx.World.LeaveMap(s, map); }
    }

    /// <summary>The drain is written inside its owner's own monitor: while their thread holds it, the drain waits. (In Debug the
    /// monitor itself refuses to be entered under <c>World._lock</c>, so every beat of this class also shows the drain is not
    /// run from inside it.) Red with the monitor taken out of <c>Session.DrainForBladestorm</c>.</summary>
    [Fact]
    public void TheDrainWaitsForItsOwnersOwnThread()
    {
        ushort map = SessionFixture.FreshMap();
        var (s, _, c) = Player("Owner", map, 20, 20);
        try
        {
            var drain = new Thread(s.DrainForBladestorm) { IsBackground = true };
            s.WithState(() =>
            {
                drain.Start();
                drain.Join(200);   // room for a drain that does not wait; one that does passes however slow the machine
                Assert.Equal(Mana, c.Mp);
            });
            drain.Join();
            Assert.Equal(Mana - 5_000, c.Mp);
        }
        finally { _fx.World.LeaveMap(s, map); }
    }

    // ===== helpers =============================================================================================

    /// <summary>One world beat, with the regeneration beat (its own 25 s clock) held off so that only the drain moves mana.</summary>
    private void Beat()
    {
        _fx.World.RegenClockMsForTest = 0;
        _fx.World.TickOnceForTest();
    }

    private (Session, RecordingOutbound, Character) Player(string name, ushort map, int x, int y, uint vita = Vita, Action<Character>? configure = null) =>
        _fx.PlayerWith($"Blade{name}{Interlocked.Increment(ref _serial)}", c =>
        {
            c.ClassName = "Rogue"; c.Level = 99; c.Ac = 0; c.Dir = East;
            c.MaxHp = Vita; c.Hp = vita; c.MaxMp = Mana; c.Mp = Mana;
            Size(c, map);
            configure?.Invoke(c);
        }, map, (ushort)x, (ushort)y);
}
