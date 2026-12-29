using System.Buffers.Binary;
using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A creature that steps on a Rogue's Sleep trap sleeps as under a cast sleep (the project owner, 2026-12-29, "As RTK"): the
/// first hit wakes it and lands harder, and graphic 2 plays while it sleeps. It used to be held for 38 s however often it was
/// hit, for no extra damage, and nothing said so. RTK's script is <c>rtklua/Accepted/NPCs/trap/rogue_traps/sleep_trap.lua</c>:
/// <c>sleep = 1.3</c> (:38), the graphic on each beat (:42-46), over on the first damage (:48-54). The 38 s are Nexus Atlas's
/// (rogue page, 2002-12-30: "Sleep trap casts a 38 second sleep on whoever walks on it.").
///
/// <para>Every trap is sprung by the creature's own committed step (<c>World.MobMovement.StepMobTo</c>). Nothing waits: a
/// deadline is read, or moved as the clock would move it.</para>
/// </summary>
[Collection("world")]
public sealed class SleepTrapTests
{
    private const int X = 10, Y = 10, Hp = 10_000_000, Raw = 333, TenMinutes = 600_000, Anim = 2;
    private const uint Mana = 50_000;

    private static readonly FieldInfo NextActionTick = Private("_nextActionTick"), ActionCount = Private("_actionCount");
    private static FieldInfo Private(string name) =>
        typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private readonly ushort _map = SessionFixture.FreshMap();
    private static int _serial;
    public SleepTrapTests(SessionFixture fx) => _fx = fx;

    // ===== the sleep =====================================================================================

    /// <summary>38 s asleep and held, a boss too, which a cast holds 2 s. Red with the trap's old hold, which fills no slot.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheTrapPutsACreatureToSleepFor38Seconds(bool boss) => With(mob =>
    {
        mob.IsBoss = boss;
        long before = Environment.TickCount64;
        Spring(mob);
        long after = Environment.TickCount64;

        long until = mob.FrozenUntil;
        Assert.InRange(until, before + 38_000, after + 38_000);
        Assert.Equal((Mob.SleepTrapKey, until), (mob.Statuses![Mob.SleepSlot].Key, mob.Statuses[Mob.SleepSlot].Until));
        Assert.Equal((until, 0L), (mob.SleepTrapAmpUntil, mob.WakeKeepsUntil));
        var fx = Assert.Single(mob.FxRepeats!);
        Assert.Equal((Anim, 1_500, until), (fx.Anim, fx.EveryMs, fx.Until));
        Assert.InRange(fx.Next, before + 1_500, after + 1_500);
    });

    /// <summary>The graphic plays on each due beat and stops with the waking hit; no sound plays; a viewer with Magic Effect
    /// off is sent none. Red with the trap laying no graphic, or with <c>Mob.Wake</c> leaving it.</summary>
    [Fact]
    public void ItsGraphicRepeatsUntilTheHitThatWakes() => With(mob =>
    {
        var (a, on, _) = _fx.PlayerWith($"SleepTrapOn{Interlocked.Increment(ref _serial)}", Viewer, _map, X, Y + 2);
        var (b, off, _) = _fx.PlayerWith($"SleepTrapOff{Interlocked.Increment(ref _serial)}",
            c => { Viewer(c); c.SettingFlags &= ~Character.SettingBit(5); }, _map, X + 2, Y + 2);
        try
        {
            on.Clear(); off.Clear();
            Spring(mob);
            Later(mob, TenMinutes);
            for (int beat = 1; beat <= 3; beat++)
            {
                _fx.World.UnderWorldLockForTest(() => Assert.Single(mob.FxRepeats!).Next = 0);
                _fx.World.TickOnceForTest();
                Assert.Equal(Enumerable.Repeat(Anim, beat), Over(on, mob.Id));
            }
            Assert.True(_fx.World.TryDamage(_map, mob, 1, out _));
            _fx.World.UnderWorldLockForTest(() => Assert.Single(mob.FxRepeats!).Next = 0);
            _fx.World.TickOnceForTest();
            Assert.Equal(3, Over(on, mob.Id).Count);
            Assert.Empty(Over(off, mob.Id));
            Assert.Empty(on.BodiesOf(ServerOp.Audio));
        }
        finally { _fx.World.LeaveMap(a, _map); _fx.World.LeaveMap(b, _map); }
    });

    /// <summary>Once the 38 s are up it is awake, and a hit lands its own figure, a swing's included.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASleepThatHasRunOutLeavesNothing(bool swing) => With(mob =>
    {
        Spring(mob);
        Later(mob, -38_001);
        Assert.False(_fx.World.MobHasStatus(mob, Mob.SleepSlot));
        Assert.True(mob.FrozenUntil <= Environment.TickCount64);
        Assert.Equal(Raw, Hit(mob, swing));
    });

    // ===== the first hit =================================================================================

    /// <summary>The waking hit, whoever deals it: 333 lands floor(333 x 1.3) = 432 (RTK <c>magicDamage.lua:95</c>), a swing
    /// ceil(432 x 1.3) = 562 (<c>swingDamage.lua:92</c>, :143-145), and from behind twice that (:147-150). The next lands its own
    /// figure. Red with the trap arming no bonus, or without the swing's second 1.3. The order of the steps is the next
    /// fact's to tell: these figures come out the same with one floor over both.</summary>
    [Theory]
    [InlineData(false, false, 432, 333)]
    [InlineData(true, false, 562, 333)]
    [InlineData(true, true, 1_124, 666)]
    public void TheFirstHitWakesItAndLandsHarder(bool swing, bool rear, int first, int next)
    {
        foreach (uint hitter in new[] { 0u, 4_000_010u })
            With(mob =>
            {
                Spring(mob);
                Later(mob, TenMinutes);
                Assert.Equal(first, Hit(mob, swing, rear, hitter));
                AssertAwake(mob);
                Assert.Equal(next, Hit(mob, swing, rear, hitter));
            });
    }

    /// <summary>A real swing and Ambush's strike by a Peasant's bare hand (4.5 or 5.0, three times that on a crit) at AC +75,
    /// the trap sprung anew before each: 7.875 x 1.3 = 10.2, floor 10, x 1.3 = 13; 8.75 x 1.3 = 11.4, floor 11, x 1.3 = 14.3,
    /// ceil 15; on a crit 30 to 39 and 34 to 45; from behind, twice each. One floor over both 1.3s gives 13 and 14, and the
    /// x2 before the second 1.3 gives 26 and 29. A miss leaves the sleep, its graphic and its bonus. Red with either caller
    /// not saying it is a swing (10 and 11).</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ARealSwingTakesItTwiceAndAMissSpendsNothing(bool ambush, bool rear) => With(mob =>
    {
        mob.Ac = 75; mob.Dir = rear ? (byte)1 : (byte)3;
        mob.Level = 144;   // the hit roll at 60
        var (s, _, _) = _fx.PlayerWith($"SleepTrapHand{Interlocked.Increment(ref _serial)}", c =>
        {
            c.Level = 99; c.Grace = 100; c.Might = 40; c.Dir = 1;
            c.MaxHp = 100_000; c.Hp = 100_000; c.MapXs = 100; c.MapYs = 100;
        }, _map, X, Y);
        try
        {
            var landed = new List<int>();
            int misses = 0;
            for (int i = 0; i < 300; i++)
            {
                if (!Asleep(mob)) Spring(mob);
                Later(mob, 1_000);
                int was = mob.Hp;
                if (ambush)
                    s.WithState(() => { Assert.True(s.LuaAmbushMob()); s.LuaAmbushStrike(Content.SpellByKey("ambush_rogue")!); });
                else
                {
                    s.WithState(() => NextActionTick.SetValue(s, 0L));
                    s.Receive(SessionFixture.Frame(ClientOp.Attack, new byte[] { 0 }));
                }
                if (mob.Hp != was) { landed.Add(was - mob.Hp); AssertAwake(mob); continue; }
                misses++;
                Assert.True(Asleep(mob) && mob.SleepTrapAmpUntil != 0 && mob.FxRepeatOf(Mob.SleepTrapKey) is not null);
            }
            int x = rear ? 2 : 1;
            Assert.True(misses > 0);
            Assert.Contains(13 * x, landed);
            Assert.Contains(15 * x, landed);
            Assert.All(landed, hit => Assert.Contains(hit, new[] { 13 * x, 15 * x, 39 * x, 45 * x }));
        }
        finally { _fx.World.LeaveMap(s, _map); }
    });

    /// <summary>A real Spark takes it once: 98.875 x 1.3 = 128.5 lands 128, and the next 98.</summary>
    [Fact]
    public void ARealSpellTakesItOnce() => With(mob =>
    {
        mob.Ac = 75;
        var (s, _) = Caster("spark_mage", level: 13);
        try
        {
            Spring(mob);
            Later(mob, TenMinutes);
            Cast(s, "spark_mage");
            Assert.Equal(128, Hp - mob.Hp);
            AssertAwake(mob);
            Cast(s, "spark_mage");
            Assert.Equal(128 + 98, Hp - mob.Hp);
        }
        finally { _fx.World.LeaveMap(s, _map); }
    });

    /// <summary>What lands from the world's own beat: a pet's swing (50 or 51) takes it twice, as RTK works a creature's blow at
    /// a creature out in swingDamage (<c>rtk/src/map/mob.c:2030</c>), 65 to 85 or 66 to 86; a trap's 500 once, 650; a poison's
    /// tick not at all, and it still wakes the creature (RTK's ticks pass sleep 0, <c>Spells/mage/venom.lua:65</c>). Red with
    /// the pet's blow not a swing (65 or 66), or the tick taking the bonus (130).</summary>
    [Theory]
    [InlineData("pet", new[] { 85, 86 })]
    [InlineData("trap", new[] { 650 })]
    [InlineData("poison", new[] { 100 })]
    public void WhatTheBeatLands(string source, int[] figures) => With(mob =>
    {
        var pet = new Mob(_fx.World.AllocateMobId(), 1, X + 1, Y + 1, "Pet", 1_000) { MinDam = 50, MaxDam = 50 };
        Spring(mob);
        Later(mob, TenMinutes);
        if (source == "poison")
            Assert.True(_fx.World.PoisonMob(mob, 1_000, TenMinutes, TenMinutes, ownerId: 0, flatTick: 100, spellKey: "burn"));
        var q = new World.TickQueues();
        _fx.World.UnderWorldLockForTest(() =>
        {
            if (source == "pet") q.MobHits.Add((_map, pet, mob));
            if (source == "trap") q.TrapDamage.Add((_map, mob, 500, 0));
            mob.PoisonNextTick = 0;
            World.MobAiTick.StepStatusBeats(_fx.World.MobTickContextForTest(_map, q), mob, Environment.TickCount64);
        });
        _fx.World.FlushTickForTest(q);
        Assert.Contains(Hp - mob.Hp, figures);
        AssertAwake(mob);
        int was = mob.Hp;
        Assert.True(_fx.World.TryDamage(_map, mob, Raw, out _));
        Assert.Equal(Raw, was - mob.Hp);
    });

    /// <summary>A fleeing creature covers several tiles in one turn, so it can spring a Pit trap asleep. The strike takes the
    /// bonus, once, and wakes it: (5,000 + 5,000) x 1.3. Red with <c>Mob.TakeDamageAmp</c> leaving the trap's bonus for the
    /// landing to take again.</summary>
    [Fact]
    public void APitTrapsStrikeTakesItOnce() => With(mob =>
    {
        var (owner, _, _) = _fx.PlayerWith($"SleepTrapPit{Interlocked.Increment(ref _serial)}",
            c => { c.MaxHp = 10_000; c.Hp = 10_000; c.MaxMp = 10_000; c.Mp = 10_000; c.MapXs = 100; c.MapYs = 100; }, _map, X, Y + 3);
        try
        {
            Spring(mob);
            Later(mob, TenMinutes);
            var (vita, mana) = owner.PeerMaxVitaMana;
            var q = new World.TickQueues();
            Spring(mob, World.PitTrap, owner.PlayerId, q);
            _fx.World.FlushTickForTest(q);
            Assert.Equal((int)((vita * 0.5 + mana * 0.5) * 1.3), Hp - mob.Hp);
            AssertAwake(mob);
        }
        finally { _fx.World.LeaveMap(owner, _map); }
    });

    /// <summary>The waking hit ends the trap's sleep and no other hold, laid before it or after, shorter or longer: each ends
    /// when it would have with no sleep.</summary>
    [Theory]
    [InlineData("paras", 20_000)]
    [InlineData("paras", 900_000)]
    [InlineData("slows", 20_000)]
    [InlineData(World.BarrierHoldSlot, 20_000)]
    [InlineData("snare", 75_000)]
    [InlineData("flash", 10_000)]
    public void AnotherHoldOutlivesTheWakingHit(string hold, int ms)
    {
        foreach (bool holdFirst in new[] { true, false })
            With(mob =>
            {
                if (!holdFirst) Spring(mob);
                long before = Environment.TickCount64;
                if (hold is "snare" or "flash") Spring(mob, hold);
                else Assert.True(_fx.World.ApplyMobStatus(mob, hold, ms, hold: true, blind: false, spellKey: "other"));
                long end = mob.WakeKeepsUntil;
                Assert.InRange(end, before + ms, Environment.TickCount64 + ms);
                if (holdFirst) Spring(mob);
                Assert.Equal(432, Hit(mob, swing: false));
                Assert.False(Asleep(mob));
                Assert.Equal(end, mob.FrozenUntil);
            });
    }

    // ===== the trap and a cast sleep =====================================================================

    /// <summary>All eight Sleeps and Dozes are refused on a trapped creature, for free, and change nothing on it, as RTK's
    /// scripts refuse <c>target.sleep &gt; 1</c> (<c>mage/sleep.lua:15</c>, <c>mage/doze.lua:20</c>). The line is not this
    /// class's. Red with the old hold: the cast lands.</summary>
    [Theory]
    [InlineData("sleep_mage")]
    [InlineData("sweet_musings_mage")]
    [InlineData("essence_of_poppies_mage")]
    [InlineData("stillness_mage")]
    [InlineData("doze_mage")]
    [InlineData("voids_touch_mage")]
    [InlineData("still_ethers_mage")]
    [InlineData("still_waters_mage")]
    public void ACastSleepIsRefusedOnATrappedCreature(string key) => With(mob =>
    {
        var (s, c) = Caster(key, level: 99);
        try
        {
            Spring(mob);
            Later(mob, TenMinutes);
            var was = State(mob);
            for (int i = 0; i < 10; i++) Cast(s, key, mob.Id);   // a take-hold roll is lost one time in five
            Assert.Equal((Mana, was), (c.Mp, State(mob)));
            Assert.Equal(432, Hit(mob, swing: false));
        }
        finally { _fx.World.LeaveMap(s, _map); }
    });

    /// <summary>The bonus a cast arms after its own sleep was ended by a hit is not armed on a trap's sleep the creature has
    /// walked into since. Red with <c>World.ArmSleepAmp</c> asking only whether it sleeps: 499.</summary>
    [Fact]
    public void ACastsLateBonusIsNotArmedOnATrapsSleep() => With(mob =>
    {
        CastSleep(mob, 1.5, 8_000);
        Assert.Equal(499, Hit(mob, swing: false));
        Spring(mob);
        _fx.World.ArmSleepAmp(mob, 1.5, 8_000);
        Assert.Equal(432, Hit(mob, swing: false));
    });

    /// <summary>A trap under a running cast sleep (no creature walks in its sleep, so only this step reaches it): the hit gets
    /// the cast's own figure, a swing the trap's after the floor (RTK's <c>hasDuration("sleep_trap")</c>), 499 and
    /// ceil(499 x 1.3) = 649; the cast's bonus ends when it would have, and the trap's sleep and 1.3 run on to its 38 s. One
    /// hit ends both, and their graphic. Red with the trap overwriting the cast's bonus (432).</summary>
    [Theory]
    [InlineData(false, false, 499)]
    [InlineData(true, false, 649)]
    [InlineData(false, true, 432)]
    [InlineData(true, true, 562)]
    public void ATrapUnderACastSleepLeavesTheCastsBonusAlone(bool swing, bool castOver, int landed) => With(mob =>
    {
        CastSleep(mob, 1.5, 8_000);
        var (amp, until) = (mob.DamageAmp, mob.DamageAmpUntil);
        Spring(mob);
        Assert.Equal((amp, until), (mob.DamageAmp, mob.DamageAmpUntil));
        Assert.Single(mob.FxRepeats!, fx => fx.Until != 0);
        Later(mob, castOver ? -9_000 : 5_000);   // 8 s of the cast, 38 of the trap
        Assert.True(Asleep(mob) && mob.FrozenUntil > Environment.TickCount64);
        Assert.Equal(landed, Hit(mob, swing));
        AssertAwake(mob);
        Assert.Equal(Raw, Hit(mob, swing));
    });

    /// <summary>A trap never shortens a cast sleep that would outlast it.</summary>
    [Fact]
    public void ATrapNeverShortensACastSleep() => With(mob =>
    {
        CastSleep(mob, 1.3, TenMinutes);
        long until = mob.FrozenUntil;
        Spring(mob);
        Assert.Equal((until, until), (mob.FrozenUntil, mob.Statuses![Mob.SleepSlot].Until));
    });

    /// <summary>A second trap starts the sleep over (RTK's <c>cast</c>, <c>sleep_trap.lua:31-36</c>), with one graphic and one
    /// bonus.</summary>
    [Fact]
    public void ASecondTrapStartsItOver() => With(mob =>
    {
        Spring(mob);
        Later(mob, -20_000);
        long before = Environment.TickCount64;
        Spring(mob);
        Assert.InRange(mob.Statuses![Mob.SleepSlot].Until, before + 38_000, Environment.TickCount64 + 38_000);
        Assert.Single(mob.FxRepeats!, fx => fx.Until != 0);
        Assert.Equal(432, Hit(mob, swing: false));
        AssertAwake(mob);
        Assert.Equal(Raw, Hit(mob, swing: false));
    });

    // ===== helpers =======================================================================================

    private void With(Action<Mob> body)
    {
        var mob = new Mob(_fx.World.AllocateMobId(), 1, X + 1, Y, $"Trapped {Interlocked.Increment(ref _serial)}", Hp);
        _fx.World.AddMob(_map, mob);
        try { body(mob); }
        finally { if (mob.Alive) _fx.World.DespawnMob(_map, mob); }
    }

    /// <summary>A trap on the creature's own tile, and its real step onto it from the tile east.</summary>
    private void Spring(Mob mob, string kind = "sleep", uint owner = 77, World.TickQueues? q = null)
    {
        _fx.World.PlaceTrap(_map, X + 1, Y, kind, owner, Environment.TickCount64 + TenMinutes);
        _fx.World.UnderWorldLockForTest(() =>
        {
            mob.X = X + 2;
            Assert.True(World.MobMovement.StepToForTest(_fx.World.MobTickContextForTest(_map, q ?? new World.TickQueues()), mob, X + 1, Y, 3));
        });
        Assert.Empty(_fx.World.TrapsNear(_map, X, Y, 5));
    }

    private void CastSleep(Mob mob, double amp, int ms)
    {
        Assert.True(_fx.World.ApplyMobStatus(mob, Mob.SleepSlot, ms, hold: true, blind: false, fxAnim: Anim, fxEveryMs: 1_500,
                                             spellKey: "sleep_mage"));
        _fx.World.ArmSleepAmp(mob, amp, ms);
        Assert.Equal(amp, mob.DamageAmp);
    }

    private int Hit(Mob mob, bool swing, bool rear = false, uint hitter = 0)
    {
        int was = mob.Hp;
        Assert.True(_fx.World.TryDamage(_map, mob, Raw, out _, hitter, fromBehind: rear, swing: swing));
        return was - mob.Hp;
    }

    private bool Asleep(Mob mob) => _fx.World.MobHasStatus(mob, Mob.SleepSlot);

    private void AssertAwake(Mob mob)
    {
        Assert.False(Asleep(mob));
        Assert.Equal((0L, 0L, 0L), (mob.FrozenUntil, mob.SleepTrapAmpUntil, mob.DamageAmpUntil));
        Assert.All(mob.FxRepeats!, fx => Assert.True(fx.Until == 0 || fx.Key == "burn"));
    }

    private static (string, long, long, double, long, string) State(Mob mob) =>
        (mob.Statuses![Mob.SleepSlot].Key, mob.Statuses[Mob.SleepSlot].Until, mob.FrozenUntil, mob.DamageAmp,
         mob.SleepTrapAmpUntil, string.Join(",", mob.FxRepeats!.Select(f => $"{f.Key} {f.Until}")));

    /// <summary>Move every deadline of the creature's sleep by <paramref name="ms"/>, as the clock would.</summary>
    private void Later(Mob mob, long ms) => _fx.World.UnderWorldLockForTest(() =>
    {
        var slot = mob.Statuses![Mob.SleepSlot];
        mob.SetStatus(Mob.SleepSlot, slot.Until + ms, slot.Key);
        mob.FrozenUntil += ms;
        mob.SleepTrapAmpUntil += ms;
        if (mob.DamageAmpUntil != 0) mob.DamageAmpUntil += ms;
        foreach (var fx in mob.FxRepeats!) if (fx.Until != 0) fx.Until += ms;
    });

    private static void Viewer(Character c) { c.MaxHp = 500; c.Hp = 500; c.MapXs = 100; c.MapYs = 100; }

    private (Session, Character) Caster(string key, int level)
    {
        var (s, _, c) = _fx.PlayerWith($"SleepTrapCast{Interlocked.Increment(ref _serial)}", c =>
        {
            c.ClassName = "Mage"; c.Level = (byte)level; c.Will = 3; c.Dir = 1;
            c.MaxHp = 10_000; c.Hp = 10_000; c.MaxMp = Mana; c.Mp = Mana; c.MapXs = 100; c.MapYs = 100;
            c.Spells.Add(Content.SpellByKey(key)!.Id);
        }, _map, X, Y);
        return (s, c);
    }

    private static void Cast(Session s, string key, uint? target = null)
    {
        s.WithState(() => { NextActionTick.SetValue(s, 0L); ActionCount.SetValue(s, 0); });
        SpellCastSupport.ClearAether(s, key);
        s.Receive(SpellCastSupport.CastFrame(0, target));
    }

    private static List<int> Over(RecordingOutbound to, uint id) =>
        to.BodiesOf(ServerOp.Effect)
          .Where(b => b.Length >= 5 && BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0)) == id)
          .Select(b => b[4] - ServerConfig.Current.EfxWireOffset).ToList();
}
