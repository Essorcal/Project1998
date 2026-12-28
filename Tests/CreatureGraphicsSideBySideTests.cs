using System.Buffers.Binary;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// Every running effect on a creature repeats its own graphic, side by side (the project owner, 2026-12-23, "As RTK, show
/// each one"). RTK runs each duration's own <c>while_cast</c> on the creature's timer (<c>rtk/src/map/mob.c:463-514</c>,
/// <c>mob_duratimer</c>'s walk over <c>mob->da</c>). A creature here used to hold one repeating graphic, so a later effect
/// silenced an earlier one that still held, and nothing complained.
///
/// <para>No fact waits or depends on the machine's speed: the effects are laid on through their real entry points, their due
/// times are read back or set, and the beats run at times the fact chooses (<c>MobAiTick.StepStatusBeats</c>'s
/// <c>now</c>).</para>
/// </summary>
[Collection("world")]
public sealed class CreatureGraphicsSideBySideTests
{
    // Content-free maps: no registry row, no terrain, no spawns.
    private const ushort MobMap = 65310, WireMap = 65311;
    private const int Gap = 1_500, SleepAnim = 2, CurseAnim = 34, VenomAnim = 1;
    private const string Sleep = "sleep_mage", Curse = "scourge_poet", Venom = "venom_mage";

    private readonly SessionFixture _fx;
    public CreatureGraphicsSideBySideTests(SessionFixture fx) => _fx = fx;

    /// <summary>A sleep, a curse and a venom, laid on 400 ms apart, each draw once per interval counted from their own start,
    /// to their own end, for five minutes. Red with one graphic to a creature: only the venom's plays.</summary>
    [Fact]
    public void ThreeEffectsEachKeepTheirOwnCadenceAndEnd() => WithMob(mob =>
    {
        long t0 = LayThree(mob);
        // Set apart by a known phase, with ends of their own: the entry points all read the one real clock.
        var plan = new (string Key, int Anim, long From, long Until)[]
        {
            (Sleep, SleepAnim, 0, 60_000), (Curse, CurseAnim, 400, 290_000), (Venom, VenomAnim, 800, 130_000),
        };
        foreach (var p in plan)
        {
            var fx = mob.FxRepeatOf(p.Key)!;
            fx.Next = t0 + p.From + Gap; fx.Until = t0 + p.Until;
        }
        var ctx = _fx.World.MobTickContextForTest(MobMap);
        for (long t = 101; t <= 300_000; t += 333)
        {
            World.MobAiTick.StepStatusBeats(ctx, mob, t0 + t);
            foreach (var p in plan)
            {
                if (t >= p.Until - 333 && t < p.Until) continue;   // its last beat may or may not be behind us yet
                long expected = Math.Max(0, (Math.Min(t, p.Until - 1) - p.From) / Gap);
                int seen = ctx.FxRepeats.Count(f => f.anim == p.Anim);
                Assert.True(t < p.Until ? seen == expected : seen >= expected - 1 && seen <= expected,
                            $"{p.Key} at {t} ms: {seen} graphics, expected {expected}");
            }
        }
        Assert.All(mob.FxRepeats!, f => Assert.Equal(0, f.Until));   // all over, none left behind
    });

    /// <summary>Two different effects with the same graphic number both play (RTK runs both scripts). Red with the graphics
    /// told apart by number: one a beat.</summary>
    [Fact]
    public void TwoEffectsWithOneGraphicNumberBothPlay() => WithMob(mob =>
    {
        Assert.True(_fx.World.ApplyMobCurse(mob, "curses", "armor", 50, 600_000, Curse, CurseAnim, Gap));
        Assert.True(_fx.World.ApplyMobStatus(mob, "probe", 600_000, hold: false, blind: false,
                                             fxAnim: CurseAnim, fxEveryMs: Gap, spellKey: "probe_same_number"));
        long now = mob.FxRepeats!.Max(f => f.Next);
        Assert.Equal(new[] { CurseAnim, CurseAnim }, Beat(mob, now));
    });

    /// <summary>The same effect laid again starts its own graphic again, in its own place, and moves no other's. Red with the
    /// second laid beside the first: two a beat.</summary>
    [Fact]
    public void TheSameEffectAgainReplacesOnlyItsOwn() => WithMob(mob =>
    {
        long t0 = LayThree(mob);
        var others = mob.FxRepeats!.Where(f => f.Key != Curse).Select(f => (f.Key, f.Next, f.Until)).ToList();
        mob.SetFxRepeat(CurseAnim, 0, Gap, t0 + 900_000, t0 + 1_000, Curse);
        Assert.Equal(new[] { Sleep, Curse, Venom }, mob.FxRepeats!.Select(f => f.Key));
        Assert.Equal((t0 + 1_000 + Gap, t0 + 900_000), (mob.FxRepeatOf(Curse)!.Next, mob.FxRepeatOf(Curse)!.Until));
        Assert.Equal(others, mob.FxRepeats!.Where(f => f.Key != Curse).Select(f => (f.Key, f.Next, f.Until)));
    });

    /// <summary>Ending one status (a shrug's <c>EndStatus</c>, a waking hit) stops its own graphic and leaves the others' due
    /// times and ends alone; the next effect takes the first free place, as RTK's <c>mobl_setduration</c> does
    /// (<c>rtk/src/map/sl.c</c>), and the beat draws them in that order. Red with any ending that clears them all, and with
    /// the new one put last.</summary>
    [Fact]
    public void EndingOneLeavesTheOthersAndFreesItsPlace() => WithMob(mob =>
    {
        LayThree(mob);
        (string, long, long)[] Except(string key) =>
            mob.FxRepeats!.Where(f => f.Until != 0 && f.Key != key).Select(f => (f.Key, f.Next, f.Until)).ToArray();

        var beside = Except(Curse);
        Assert.Equal(2, beside.Length);
        mob.EndStatus("curses");
        Assert.Null(mob.FxRepeatOf(Curse));
        Assert.Equal(beside, Except(""));

        beside = Except(Sleep);
        mob.Wake(Environment.TickCount64);
        Assert.Null(mob.FxRepeatOf(Sleep));
        Assert.Equal(beside, Except(""));

        Assert.True(_fx.World.ApplyMobCurse(mob, "curses", "armor", 30, 600_000, "vex_mage", 35, Gap));
        Assert.Equal(new[] { 35, VenomAnim }, Beat(mob, mob.FxRepeats!.Max(f => f.Next)));
        Assert.Equal(3, mob.FxRepeats!.Count);   // the place was used again, not a fourth added
    });

    /// <summary>On the wire: one real flush sends a player beside the creature all three graphics over it, in order. The
    /// creature is then killed with every graphic it still has due, and the next beats send none. Red with one graphic to a creature: the
    /// venom's alone.</summary>
    [Fact]
    public void AWatcherSeesAllThreeAndNoneAfterTheDeath()
    {
        var (watcher, sent) = _fx.Player("SideBySideWatcher", WireMap, x: 6, y: 5);
        var mob = NewMob(WireMap);
        try
        {
            var q = new World.TickQueues();
            _fx.World.UnderWorldLockForTest(() =>
            {
                LayThree(mob);
                World.MobAiTick.StepStatusBeats(_fx.World.MobTickContextForTest(WireMap, q), mob, mob.FxRepeats!.Max(f => f.Next));
            });
            sent.Clear();
            _fx.World.FlushTickForTest(q);
            Assert.Equal(new[] { SleepAnim, CurseAnim, VenomAnim }, EffectsOver(sent, mob.Id));

            void AllDue() => _fx.World.UnderWorldLockForTest(() => { foreach (var fx in mob.FxRepeats!) fx.Next = 0; });
            AllDue();
            sent.Clear();
            _fx.World.TickOnceForTest();   // the control: alive, the whole beat draws them (the venom's tick woke it: no sleep)
            Assert.Equal(new[] { CurseAnim, VenomAnim }, EffectsOver(sent, mob.Id));

            AllDue();
            Assert.True(_fx.World.TryDamage(WireMap, mob, int.MaxValue / 2, out bool died) && died);
            sent.Clear();
            for (int i = 0; i < 3; i++) _fx.World.TickOnceForTest();
            Assert.Empty(EffectsOver(sent, mob.Id));
        }
        finally
        {
            if (mob.Alive) _fx.World.DespawnMob(WireMap, mob);
            _fx.World.LeaveMap(watcher, WireMap);
        }
    }

    /// <summary>A beat allocates nothing for a creature with nothing running, and nothing for one with three effects none of
    /// which is due. Two passes, the second is the claim (<c>StatusTickAllocationTests</c>). Red with the running ones
    /// picked out by a query each beat.</summary>
    [Fact]
    public void ABeatWithNothingDueAllocatesNothing() => WithMob(mob =>
    {
        var idle = new Mob(_fx.World.AllocateMobId(), 1, 6, 5, "Idle", 1_000_000);
        long t0 = LayThree(mob);
        var ctx = _fx.World.MobTickContextForTest(MobMap);
        long taken = -1;
        for (int pass = 0; pass < 2; pass++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1_000; i++)
            {
                World.MobAiTick.StepStatusBeats(ctx, idle, t0);
                World.MobAiTick.StepStatusBeats(ctx, mob, t0);
            }
            taken = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Assert.Empty(ctx.FxRepeats);
        Assert.Null(idle.FxRepeats);
        Assert.Equal(0, taken);
    });

    // ===== helpers =======================================================================================

    /// <summary>A sleep, then a curse, then a venom, each through the entry point its verb uses; when they landed (a moment
    /// before the first one's first beat).</summary>
    private long LayThree(Mob mob)
    {
        Assert.True(_fx.World.ApplyMobStatus(mob, Mob.SleepSlot, 600_000, hold: true, blind: false,
                                             fxAnim: SleepAnim, fxEveryMs: Gap, spellKey: Sleep));
        Assert.True(_fx.World.ApplyMobCurse(mob, "curses", "armor", 50, 600_000, Curse, CurseAnim, Gap));
        Assert.True(_fx.World.PoisonMob(mob, 1_000, 400_000, 400_000, ownerId: 0, flatTick: 1, fxAnim: VenomAnim, spellKey: Venom));
        return mob.FxRepeatOf(Sleep)!.Next - Gap;
    }

    /// <summary>The graphics one beat at <paramref name="now"/> draws over the creature, in order.</summary>
    private int[] Beat(Mob mob, long now)
    {
        var ctx = _fx.World.MobTickContextForTest(MobMap);
        World.MobAiTick.StepStatusBeats(ctx, mob, now);
        return ctx.FxRepeats.Select(f => f.anim).ToArray();
    }

    private Mob NewMob(ushort map)
    {
        var mob = new Mob(_fx.World.AllocateMobId(), 1, 5, 5, "Side by side", 1_000_000);
        _fx.World.AddMob(map, mob);
        return mob;
    }

    /// <summary>Run <paramref name="body"/> on a fresh creature under the world lock, as the beat runs.</summary>
    private void WithMob(Action<Mob> body)
    {
        var mob = NewMob(MobMap);
        try { _fx.World.UnderWorldLockForTest(() => body(mob)); }
        finally { _fx.World.DespawnMob(MobMap, mob); }
    }

    /// <summary>The effect ids a client was told to draw over <paramref name="id"/>, in order: the 0x29 body is
    /// <c>id(u32 BE) | effect(u8) | ...</c> (<c>Session.SendEffect</c>).</summary>
    private static List<int> EffectsOver(RecordingOutbound sent, uint id) =>
        sent.BodiesOf(ServerOp.Effect)
            .Where(b => b.Length >= 5 && BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0)) == id)
            .Select(b => b[4] - ServerConfig.Current.EfxWireOffset)
            .ToList();
}
