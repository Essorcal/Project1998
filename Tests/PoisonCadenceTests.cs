using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// #446. A fixed-rate poison, and a creature's repeating graphic, keep their interval on average whatever the heartbeat.
/// Each next tick used to be timed from the beat that fired the last one, and a 333 ms heartbeat reaches 1,500 ms on its
/// fifth beat, 1,665 ms on: a silent 10% fewer ticks than the figures say. The project owner's word: "As RTK, creatures +
/// players". RTK's timers re-arm from when they were due (<c>rtk/src/common/timer.c:332-336</c>), for creatures
/// (<c>rtk/src/map/map.c:1863</c>, <c>rtk/src/map/mob.c:633-690</c>) and players (<c>rtk/src/map/pc.c:195</c>).
///
/// <para>No fact waits or depends on the machine's speed: the poison is laid on through its real entry point, its first due
/// time is read back, and the beats are then run at times the fact chooses (<c>MobAiTick.StepStatusBeats</c>'s
/// <c>now</c>, <c>Session.TickPoison</c>'s <c>clock</c>).</para>
/// </summary>
[Collection("world")]
public sealed class PoisonCadenceTests
{
    private readonly SessionFixture _fx;
    public PoisonCadenceTests(SessionFixture fx) => _fx = fx;

    // Content-free maps: no registry row, no terrain, no spawns.
    private const ushort MobMap = 60360, PlayerMap = 60361;
    private const int Gap = World.PoisonTickMs, FlashAnim = 1, TenMinutes = 600_000;
    /// <summary>Where in a beat the poison lands: any figure that is not a multiple of either heartbeat will do.</summary>
    private const int Phase = 101;

    private static readonly FieldInfo NextTick = Field("_poisonNextTick"), Until = Field("_poisonUntil");
    private static FieldInfo Field(string name) =>
        typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static int _serial;

    // ===== a creature ====================================================================================

    /// <summary>Over five minutes a venomed creature takes one tick per 1,500 ms and draws its flash on the same beats,
    /// at the live heartbeat and at another. Red with the next tick timed from the beat: 180 at 333 ms, 166 at 600.</summary>
    [Theory]
    [InlineData(333)]
    [InlineData(600)]
    public void ACreaturesPoisonAndItsFlashKeepTheirIntervalTogether(int beatMs) => WithMob(mob =>
    {
        long start = Venom(mob, TenMinutes);
        var ctx = _fx.World.MobTickContextForTest(MobMap);
        long at = 0;
        for (long t = Phase; t <= 300_000; t += beatMs)
        {
            World.MobAiTick.StepStatusBeats(ctx, mob, start + t);
            at = t;
            // One of each per interval so far, on this very beat: never early, never late by more than the beat, in step.
            Assert.True(ctx.TrapDamage.Count == t / Gap && ctx.FxRepeats.Count == t / Gap,
                        $"at {t} ms: {ctx.TrapDamage.Count} ticks and {ctx.FxRepeats.Count} flashes, expected {t / Gap}");
        }
        Assert.InRange(at, 299_000, 300_000);   // the loop reached the end of the window
    });

    /// <summary>Every other status has its own repeating graphic at its own interval: 1,500 ms for a sleep and a curse, and
    /// any other figure a status may bring.</summary>
    [Theory]
    [InlineData("sleeps", 1_500)]
    [InlineData("sleeps", 1_000)]
    [InlineData("curses", 1_500)]
    public void AnyRepeatingGraphicKeepsItsOwnInterval(string category, int everyMs) => WithMob(mob =>
    {
        Assert.True(_fx.World.ApplyMobStatus(mob, category, TenMinutes, hold: false, blind: false,
                                             fxAnim: 34, fxEveryMs: everyMs, spellKey: "cadence_probe"));
        long start = mob.FxRepeats!.Single().Next - everyMs;
        var ctx = _fx.World.MobTickContextForTest(MobMap);
        for (long t = Phase; t <= 300_000; t += 333)
        {
            World.MobAiTick.StepStatusBeats(ctx, mob, start + t);
            Assert.True(ctx.FxRepeats.Count == t / everyMs, $"at {t} ms: {ctx.FxRepeats.Count} graphics, expected {t / everyMs}");
        }
        Assert.Empty(ctx.TrapDamage);
    });

    /// <summary>After a stall (or a stay on an empty map, which does not tick) one tick and one flash land, not the
    /// twenty that were missed, and the next of each is a whole interval from then. A beat late by less than an interval
    /// drops nothing and moves nothing. Red with the "never made up" half of <c>Cadence.NextDue</c> taken out.</summary>
    [Fact]
    public void AStalledCreatureTakesOneTickAndStartsAgainFromNow() => WithMob(mob =>
    {
        long start = Venom(mob, TenMinutes);
        var ctx = _fx.World.MobTickContextForTest(MobMap);
        (int Ticks, int Flashes) At(long t)
        {
            World.MobAiTick.StepStatusBeats(ctx, mob, start + t);
            return (ctx.TrapDamage.Count, ctx.FxRepeats.Count);
        }
        Assert.Equal((0, 0), At(1_499));
        Assert.Equal((1, 1), At(1_500));
        Assert.Equal((2, 2), At(3_900));      // 900 ms late...
        Assert.Equal((2, 2), At(4_499));
        Assert.Equal((3, 3), At(4_500));      // ...and the schedule stands
        Assert.Equal((4, 4), At(34_700));     // thirty seconds gone: one
        for (long t = 34_733; t < 36_200; t += 333) Assert.Equal((4, 4), At(t));
        Assert.Equal((5, 5), At(36_200));     // and a whole interval from then
        Assert.Equal(start + 37_700, mob.PoisonNextTick);
        Assert.Equal(mob.PoisonNextTick, mob.FxRepeats!.Single().Next);
    });

    /// <summary>A poison ten intervals long lands nine ticks: the first an interval after it lands, and none at its end,
    /// as before (nine, or eight when the drift lost one). A finished poison stops, graphic and all.</summary>
    [Fact]
    public void APoisonOfTenIntervalsLandsNineTicksAndStops() => WithMob(mob =>
    {
        long start = Venom(mob, 10_000);   // a figure, which RTK's creature timer counts at 1.5 s for each 1,000
        Assert.Equal(start + 10 * Gap, mob.PoisonUntil);
        var ctx = _fx.World.MobTickContextForTest(MobMap);
        for (long t = Phase; t <= 20 * Gap; t += 333) World.MobAiTick.StepStatusBeats(ctx, mob, start + t);
        Assert.Equal((9, 9, 0L), (ctx.TrapDamage.Count, ctx.FxRepeats.Count, mob.FxRepeats!.Single().Until));
    });

    /// <summary>The real beat (<c>MobAiTick.Step</c>, on the real clock) runs this rule: a tick and a flash due a moment ago
    /// are both re-armed from that moment and stay together.</summary>
    [Fact]
    public void TheRealBeatRearmsFromWhenTheTickWasDue() => WithMob(mob =>
    {
        Venom(mob, TenMinutes);
        mob.Hold(long.MaxValue);   // held: Step returns before anything rolls
        long due = Environment.TickCount64 - 200;
        mob.PoisonNextTick = mob.FxRepeats!.Single().Next = due;
        var ctx = _fx.World.MobTickContextForTest(MobMap);
        World.MobAiTick.Step(ctx, mob);
        long after = Environment.TickCount64;
        Assert.Single(ctx.TrapDamage);
        Assert.Single(ctx.FxRepeats);
        Assert.Equal(mob.PoisonNextTick, mob.FxRepeats!.Single().Next);
        // A machine that froze for over a second inside Step may have restarted the schedule, which is right too.
        Assert.True(mob.PoisonNextTick == due + Gap || after >= due + Gap,
                    $"next tick {mob.PoisonNextTick - due} ms after the last was due");
    });

    // ===== a player ======================================================================================

    /// <summary>Over five minutes a fixed-rate venom takes a player's vita once per 1,500 ms, at the live heartbeat and at
    /// another. Red with the next tick timed from the beat: 180 at 333 ms, 166 at 600.</summary>
    [Theory]
    [InlineData(333)]
    [InlineData(600)]
    public void APlayersFixedRateVenomKeepsItsInterval(int beatMs) => WithPlayer((p, c) =>
    {
        long start = Venom(p, TenMinutes) - Gap;
        for (long t = Phase; t <= 300_000; t += beatMs)
        {
            p.TickPoison(start + t);
            Assert.True(MaxHp - c.Hp == t / Gap, $"at {t} ms: {MaxHp - c.Hp} ticks, expected {t / Gap}");
        }
    });

    /// <summary>A stalled server owes a player one tick, and the next comes a whole interval later.</summary>
    [Fact]
    public void AStalledPlayerTakesOneTickAndStartsAgainFromNow() => WithPlayer((p, c) =>
    {
        long start = Venom(p, TenMinutes) - Gap;
        long At(long t) { p.TickPoison(start + t); return MaxHp - c.Hp; }
        Assert.Equal(0L, At(1_499));
        Assert.Equal(1L, At(1_500));
        Assert.Equal(2L, At(3_900));
        Assert.Equal(2L, At(4_499));
        Assert.Equal(3L, At(4_500));
        Assert.Equal(4L, At(34_700));
        for (long t = 34_733; t < 36_200; t += 333) Assert.Equal(4L, At(t));
        Assert.Equal(5L, At(36_200));
    });

    /// <summary>The length the mage venoms give a player, 160 s, lands 106 ticks (95 or 96 before), and the venom then
    /// ends.</summary>
    [Fact]
    public void AVenomOf160SecondsTicks106Times() => WithPlayer((p, c) =>
    {
        long start = Venom(p, 160_000) - Gap;
        Until.SetValue(p, start + 160_000);   // ReceivePoison reads the clock once for the end and again for the first tick
        for (long t = Phase; t < 162_000; t += 333) p.TickPoison(start + t);
        Assert.Equal(106u, MaxHp - c.Hp);
        Assert.False(p.Poisoned);
    });

    /// <summary>Toxic spray on a player, from its own trap spring: a gap whose min equals its max is a fixed one, so its
    /// 40 s land 39 ticks, one a second (the project owner, 2026-12-23, "Fix it, as RTK"; RTK runs its <c>while_cast</c>
    /// from a player's 1,000 ms timer, <c>rtk/src/map/pc.c:192</c>). Red with it timed from the beat: 30.</summary>
    [Fact]
    public void ToxicSprayOnAPlayerTicksOnceASecond() => WithPlayer((p, c) =>
    {
        p.SpringSpyTrap(World.ToxicSprayTrap, ownerId: 0);
        long start = (long)NextTick.GetValue(p)! - 1_000;
        Until.SetValue(p, start + World.ToxicSprayPcMs);   // as above: one reading of the clock for both
        int perTick = World.ToxicSprayTick(MaxHp);
        for (long t = Phase; t < 42_000; t += 333)
        {
            p.TickPoison(start + t);
            long expected = Math.Min(t / 1_000, 39);
            Assert.True(MaxHp - c.Hp == expected * perTick, $"at {t} ms: {(MaxHp - c.Hp) / perTick} ticks, expected {expected}");
        }
        Assert.False(p.Poisoned);
    });

    /// <summary>A venom whose gap is drawn from a band is left alone: each is still a whole number of seconds of the band,
    /// counted from the beat that fired the tick. The library venom's 1-4 s. Red with it put on the schedule: the gap is
    /// then short by however late the beat was.</summary>
    [Fact]
    public void AVenomWithARandomGapStillCountsFromTheBeat() => WithPlayer((p, c) =>
    {
        const int minMs = 1_000, maxMs = 4_000;
        long t = Venom(p, TenMinutes, minMs, maxMs);
        var seen = new HashSet<long>();
        for (int i = 1; i <= 100; i++)
        {
            t += 137;                      // the beat comes 137 ms after the tick is due
            p.TickPoison(t);
            Assert.Equal((uint)i, MaxHp - c.Hp);
            long next = (long)NextTick.GetValue(p)!, gap = next - t;
            Assert.True(gap >= minMs && gap <= maxMs && gap % 1_000 == 0, $"tick {i}: the next is {gap} ms after its beat");
            seen.Add(gap);
            t = next;
        }
        Assert.Equal((maxMs - minMs) / 1_000 + 1, seen.Count);   // every step of the band came up in 100 draws
    });

    // ===== helpers =======================================================================================

    private const uint MaxHp = 1_000_000;

    /// <summary>Run <paramref name="body"/> on a fresh creature under the world lock, as the beat runs.</summary>
    private void WithMob(Action<Mob> body)
    {
        var mob = new Mob(_fx.World.AllocateMobId(), 1, 5, 5, "Cadence", 1_000_000);
        _fx.World.AddMob(MobMap, mob);
        try { _fx.World.UnderWorldLockForTest(() => body(mob)); }
        finally { _fx.World.DespawnMob(MobMap, mob); }
    }

    /// <summary>Venom the creature with a flash, for the length RTK's creature timer gives <paramref name="figure"/> (half
    /// as long again: <c>World.CreatureTimerMs</c>); when it landed.</summary>
    private long Venom(Mob mob, int figure)
    {
        Assert.True(_fx.World.PoisonMob(mob, 1_000, figure, figure, ownerId: 0, flatTick: 1, fxAnim: FlashAnim, spellKey: "cadence_venom"));
        Assert.Equal(mob.PoisonNextTick, mob.FxRepeats!.Single().Next);
        return mob.PoisonNextTick - Gap;
    }

    private void WithPlayer(Action<Session, Character> body)
    {
        var (p, _, c) = _fx.PlayerWith($"Cadence{Interlocked.Increment(ref _serial)}", c =>
        {
            c.MaxHp = MaxHp; c.Hp = MaxHp; c.Level = 50; c.MapXs = 100; c.MapYs = 100;
        }, PlayerMap, 10, 10);
        try { p.WithState(() => body(p, c)); }
        finally { _fx.World.LeaveMap(p, PlayerMap); }
    }

    /// <summary>Venom the player, 1 vita a tick; when its first tick is due.</summary>
    private static long Venom(Session p, int durMs, int minMs = 0, int maxMs = 0)
    {
        p.ReceivePoison(dps: 1, durMs: durMs, by: 0, anim: FlashAnim, key: "cadence_venom", name: "Probe Venom",
                        perTick: 1, tickMinMs: minMs, tickMaxMs: maxMs);
        return (long)NextTick.GetValue(p)!;
    }
}
