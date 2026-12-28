using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A hit that wakes a sleeping creature ends its sleep and nothing else (#445). RTK's sleep family ends only its own
/// duration on the waking hit, <c>on_takedamage_while_cast</c> calling <c>block:setDuration("sleep_mage", 0)</c>
/// (<c>rtklua/Accepted/Spells/mage/sleep.lua:50-52</c>), whose <c>uncast</c> resets only <c>block.sleep</c>
/// (<c>:54-58</c>). A paralysis is a separate flag that nothing there touches, and Last Stand sets that flag for its
/// 8 s and clears it only in its own <c>uncast</c> (<c>Spells/NPCs/last_stand.lua:13-14</c>, <c>:17-19</c>). Before,
/// the waking hit set <c>FrozenUntil</c> and <c>FxRepeatUntil</c> to 0 (<c>World.TryDamage</c>), which freed a boss
/// that the same hit had sent into Last Stand, freed a paralysed creature, and stopped whatever repeating graphic was
/// running, not only the sleep's.
///
/// <para>The holds are put on through the World calls their verbs use (<c>ApplyMobStatus</c> for a cast hold or a
/// barrier, <c>HoldMob</c> for the viper stick's proc, <c>PoisonMob</c> for a venom), with the sleep's graphic as the
/// sleep verb lays it (animation 2 every 1.5 s under the spell's key). The sleeps here run longer than a boss's 2 s cap,
/// which lives in the cast path (<c>Session.LuaHoldTarget</c>), so a busy machine cannot let one lapse before the hit.
/// Content-free maps 63810-63813.</para>
/// </summary>
[Collection("world")]
public sealed class WakeEndsOnlyTheSleepTests
{
    private const ushort StandMap = 63810, HoldMap = 63811, GraphicMap = 63812, PlainMap = 63813;
    private const int SleepAnim = 2, SleepEveryMs = 1500, VenomAnim = 1;
    private const string SleepKey = "sleep_mage";

    private readonly SessionFixture _fx;
    private static int _serial;

    public WakeEndsOnlyTheSleepTests(SessionFixture fx) => _fx = fx;

    /// <summary>A mythic boss with a Last Stand, read off MobBosses.csv.</summary>
    private static Content.MobBossDef Boss => Content.MobBosses.Values.First(b => b.HealAmount > 0 && b.LastStandMs > 0);

    private Mob AddMob(ushort map, string key, int hp)
    {
        int n = Interlocked.Increment(ref _serial);
        var mob = new Mob(_fx.World.AllocateMobId(), 1, (ushort)(5 + n % 60), 10, $"Sleeper {n}", hp) { Key = key };
        _fx.World.AddMob(map, mob);
        return mob;
    }

    private void Remove(ushort map, Mob mob)
    {
        if (mob.Alive) _fx.World.DespawnMob(map, mob);
    }

    /// <summary>Put the creature to sleep as the sleep verb does: the "sleeps" slot, the hold, and the drowse graphic.</summary>
    private void Sleep(Mob mob, int ms) =>
        Assert.True(_fx.World.ApplyMobStatus(mob, "sleeps", ms, hold: true, blind: false,
                                             fxAnim: SleepAnim, fxSound: 0, fxEveryMs: SleepEveryMs, spellKey: SleepKey));

    private (bool Asleep, long Frozen, long FxUntil, string FxKey, long Now) Read(Mob mob)
    {
        (bool, long, long, string, long) r = default;
        _fx.World.UnderWorldLockForTest(() =>
        {
            long now = Environment.TickCount64;
            var fx = mob.FxRepeats?.Where(f => f.Until != 0).ToList() ?? new();   // every graphic still running
            r = (mob.HasStatus("sleeps", now), mob.FrozenUntil, fx.Count == 0 ? 0 : fx.Min(f => f.Until),
                 string.Join(",", fx.Select(f => f.Key)), now);
        });
        return r;
    }

    /// <summary>Hit a boss with a blow equal to its health until one goes into Last Stand and survives it (the save roll
    /// that follows Last Stand is RTK's; a boss loses it at most one time in two). A fresh boss for each try, each put
    /// to sleep first when <paramref name="asleep"/>. Returns the surviving boss, or null after 40 tries.</summary>
    private Mob? HitIntoLastStand(bool asleep)
    {
        for (int i = 0; i < 40; i++)
        {
            // Well below its full health, so the heal the save gives is not lost to the cap at full health.
            var boss = AddMob(StandMap, Boss.MobKey, hp: 1_000_000);
            boss.Hp = 100_000;
            if (asleep) Sleep(boss, 60_000);
            Assert.True(_fx.World.TryDamage(StandMap, boss, 100_000, out bool died));
            if (!died && boss.SecondWindUsed) return boss;
            Remove(StandMap, boss);
        }
        return null;
    }

    /// <summary>Item 1. A boss asleep when a blow sends it into Last Stand stays held until its Last Stand ends and heals
    /// on its beat while held, as a boss that was awake does. Red on the base: the slept boss's hold was 0 after the
    /// hit, so it walked and fought through its 8 s heal.</summary>
    [Fact]
    public void ABossSleptThenHitIntoLastStandStaysHeldAndHeals()
    {
        var slept = HitIntoLastStand(asleep: true);
        var awake = HitIntoLastStand(asleep: false);
        try
        {
            Assert.NotNull(slept);
            Assert.NotNull(awake);
            var s = Read(slept!);
            var a = Read(awake!);
            int hpBefore = slept!.Hp;
            _fx.World.UnderWorldLockForTest(() => World.MobAiTick.Step(_fx.World.MobTickContextForTest(StandMap), slept));
            int hpAfter = slept.Hp;
            long stand = slept.LastStandUntil;
            Assert.True(!s.Asleep && stand > s.Now && s.Frozen == stand && s.FxUntil == 0
                        && a.Frozen == awake!.LastStandUntil && awake.LastStandUntil > a.Now
                        && hpAfter > hpBefore,
                        $"slept boss: asleep {s.Asleep}, held to {(s.Frozen == 0 ? "0" : $"{s.Frozen - s.Now} ms")}, last stand {stand - s.Now} ms, " +
                        $"sleep graphic {s.FxUntil}, hp {hpBefore} -> {hpAfter} after one beat; " +
                        $"awake boss: held to {a.Frozen - a.Now} ms, last stand {awake!.LastStandUntil - a.Now} ms");
        }
        finally
        {
            if (slept is not null) Remove(StandMap, slept);
            if (awake is not null) Remove(StandMap, awake);
        }
    }

    public enum OtherHold { ParalysisBefore, ParalysisAfter, LongerParalysis, Slow, Barrier, ViperProc, SnareTrap }

    /// <summary>Spring a real trap of <paramref name="kind"/> under the creature: the trap goes on the tile east of it
    /// and the committed step onto it springs it (<c>World.TriggerTrapLocked</c>).</summary>
    private void SpringTrap(ushort map, Mob mob, string kind)
    {
        ushort x = (ushort)(mob.X + 1), y = mob.Y;
        _fx.World.PlaceTrap(map, x, y, kind, 77, Environment.TickCount64 + 20_000);
        _fx.World.UnderWorldLockForTest(() =>
            Assert.True(World.MobMovement.StepToForTest(_fx.World.MobTickContextForTest(map), mob, x, y, 1)));
    }

    private void ClearTraps(ushort map)
    {
        _fx.World.UnderWorldLockForTest(() => { foreach (var t in _fx.World.TrapsNear(map, 0, 0, 10_000)) t.ExpiresAt = 1; });
        _fx.World.TickOnceForTest();
    }

    /// <summary>Item 2. A creature asleep and held by something else keeps that other hold after the waking hit, to the
    /// very tick it would have ended with no sleep: no shorter (the base freed it at once) and no longer (it is not
    /// held to the sleep's end). The other hold is laid on before or after the sleep, shorter or longer than it.
    /// Red on the base: held to 0 in every case.</summary>
    [Theory]
    [InlineData(OtherHold.ParalysisBefore)]
    [InlineData(OtherHold.ParalysisAfter)]
    [InlineData(OtherHold.LongerParalysis)]
    [InlineData(OtherHold.Slow)]
    [InlineData(OtherHold.Barrier)]
    [InlineData(OtherHold.ViperProc)]
    [InlineData(OtherHold.SnareTrap)]
    public void AnotherHoldOutlivesTheWakingHit(OtherHold other)
    {
        var mob = AddMob(HoldMap, "", hp: 1_000_000);
        try
        {
            long otherEnd = 0;
            void LayOther()
            {
                switch (other)
                {
                    case OtherHold.ParalysisBefore or OtherHold.ParalysisAfter:
                        Assert.True(_fx.World.ApplyMobStatus(mob, "paras", 60_000, hold: true, blind: false, spellKey: "paralyze_mage"));
                        otherEnd = mob.Statuses!["paras"].Until; break;
                    case OtherHold.LongerParalysis:
                        Assert.True(_fx.World.ApplyMobStatus(mob, "paras", 900_000, hold: true, blind: false, spellKey: "paralyze_mage"));
                        otherEnd = mob.Statuses!["paras"].Until; break;
                    case OtherHold.Slow:
                        Assert.True(_fx.World.ApplyMobStatus(mob, "slows", 60_000, hold: true, blind: false, spellKey: "slow"));
                        otherEnd = mob.Statuses!["slows"].Until; break;
                    case OtherHold.Barrier:
                        Assert.True(_fx.World.ApplyMobStatus(mob, World.BarrierHoldSlot, 60_000, hold: true, blind: false, spellKey: "barrier"));
                        otherEnd = mob.Statuses![World.BarrierHoldSlot].Until; break;
                    case OtherHold.ViperProc:
                        Assert.True(_fx.World.HoldMob(mob, 60_000));   // refuses a creature already held, so it goes first
                        otherEnd = mob.FrozenUntil; break;
                    case OtherHold.SnareTrap:
                        SpringTrap(HoldMap, mob, "snare");             // a held creature does not step, so it goes first
                        otherEnd = mob.FrozenUntil; break;
                }
            }
            if (other != OtherHold.ParalysisAfter) LayOther();
            Sleep(mob, 300_000);
            if (other == OtherHold.ParalysisAfter) LayOther();
            var before = Read(mob);
            Assert.True(_fx.World.TryDamage(HoldMap, mob, 10, out _, attackerId: 4_000_001));
            var after = Read(mob);
            Assert.True(before.Asleep && !after.Asleep && otherEnd > after.Now && after.Frozen == otherEnd,
                        $"{other}: other hold ends in {otherEnd - before.Now} ms, held to {before.Frozen - before.Now} ms asleep; " +
                        $"after the hit asleep {after.Asleep}, held to {(after.Frozen == 0 ? "0" : $"{after.Frozen - after.Now} ms")} " +
                        $"(wanted {otherEnd - after.Now} ms)");
        }
        finally { Remove(HoldMap, mob); if (other == OtherHold.SnareTrap) ClearTraps(HoldMap); }
    }

    /// <summary>Item 3. The waking hit stops the sleep's repeating graphic and no other: a venom on the same creature,
    /// laid on before the sleep or after it, flashed beside the sleep's drowse and goes on flashing with its poison after the
    /// hit. Red with one graphic to a creature: the venom laid on first lost its flash to the sleep for good.</summary>
    [Fact]
    public void TheWakingHitStopsOnlyTheSleepsGraphic()
    {
        var venomLast = AddMob(GraphicMap, "", hp: 1_000_000);
        var sleepLast = AddMob(GraphicMap, "", hp: 1_000_000);
        try
        {
            Sleep(venomLast, 300_000);
            Assert.True(_fx.World.PoisonMob(venomLast, 1000, 300_000, 300_000, ownerId: 0, fxAnim: VenomAnim, spellKey: "venom_mage"));
            Assert.True(_fx.World.PoisonMob(sleepLast, 1000, 300_000, 300_000, ownerId: 0, fxAnim: VenomAnim, spellKey: "venom_mage"));
            Sleep(sleepLast, 300_000);
            Assert.Equal(("sleep_mage,venom_mage", "venom_mage,sleep_mage"), (Read(venomLast).FxKey, Read(sleepLast).FxKey));
            Assert.True(_fx.World.TryDamage(GraphicMap, venomLast, 10, out _));
            Assert.True(_fx.World.TryDamage(GraphicMap, sleepLast, 10, out _));
            var v = Read(venomLast);
            var s = Read(sleepLast);
            bool venomRuns = _fx.World.MobHasStatus(venomLast, "venoms") && _fx.World.MobHasStatus(sleepLast, "venoms");
            Assert.True(!v.Asleep && v.FxUntil > v.Now && v.FxKey == "venom_mage"
                        && !s.Asleep && s.FxUntil > s.Now && s.FxKey == "venom_mage" && venomRuns,
                        $"venom after sleep: asleep {v.Asleep}, graphic {(v.FxUntil == 0 ? "0" : $"{v.FxUntil - v.Now} ms")} '{v.FxKey}'; " +
                        $"sleep after venom: asleep {s.Asleep}, graphic {(s.FxUntil == 0 ? "0" : $"{s.FxUntil - s.Now} ms")} '{s.FxKey}'; " +
                        $"venoms running {venomRuns}");
        }
        finally { Remove(GraphicMap, venomLast); Remove(GraphicMap, sleepLast); }
    }

    /// <summary>A sleep trap's hold is a sleep too: on a creature that is also under a cast sleep, the waking hit ends
    /// both, as before (RTK's sleep trap ends on a hit by its own <c>on_takedamage_while_cast</c>,
    /// <c>rtklua/Accepted/NPCs/trap/rogue_traps/sleep_trap.lua:48-50</c>). Green on the base; red when the trap's hold
    /// is filed as one the waking hit keeps.</summary>
    [Fact]
    public void ASleepTrapsHoldEndsWithTheWakingHit()
    {
        var mob = AddMob(PlainMap, "", hp: 1_000_000);
        try
        {
            SpringTrap(PlainMap, mob, "sleep");
            long trapEnd = mob.FrozenUntil;
            Sleep(mob, 10_000);
            var before = Read(mob);
            Assert.True(_fx.World.TryDamage(PlainMap, mob, 10, out _, attackerId: 4_000_003));
            var after = Read(mob);
            Assert.True(trapEnd > before.Now && before.Asleep && !after.Asleep && after.Frozen == 0,
                        $"trap hold {trapEnd - before.Now} ms, asleep {before.Asleep}; after the hit asleep {after.Asleep}, " +
                        $"held to {(after.Frozen == 0 ? "0" : $"{after.Frozen - after.Now} ms")}");
        }
        finally { Remove(PlainMap, mob); ClearTraps(PlainMap); }
    }

    /// <summary>Item 4. A creature that is only asleep wakes exactly as before: the slot free, not held at all, the
    /// sleep's graphic stopped, and its target the player who hit it. Green on the base; red when the waking hit keeps
    /// the sleep's own hold or graphic.</summary>
    [Fact]
    public void ACreatureOnlyAsleepWakesAsBefore()
    {
        var mob = AddMob(PlainMap, "", hp: 1_000_000);
        try
        {
            Sleep(mob, 300_000);
            mob.TargetMobId = 99;
            var before = Read(mob);
            Assert.True(_fx.World.TryDamage(PlainMap, mob, 10, out _, attackerId: 4_000_002));
            var after = Read(mob);
            Assert.True(before.Asleep && before.FxKey == SleepKey && before.FxUntil > before.Now
                        && !after.Asleep && after.Frozen == 0 && after.FxUntil == 0
                        && mob.TargetId == 4_000_002 && mob.TargetMobId == 0,
                        $"before: asleep {before.Asleep}, graphic '{before.FxKey}'; after: asleep {after.Asleep}, " +
                        $"held to {after.Frozen}, graphic until {after.FxUntil}, target {mob.TargetId}/{mob.TargetMobId}");
        }
        finally { Remove(PlainMap, mob); }
    }
}
