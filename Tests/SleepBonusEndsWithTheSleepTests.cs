using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// The harder next hit a Sleep or Doze arms ends with that sleep (the project owner, 2026-12-29, as RTK). It outlasted it in two
/// places, and nothing complained: a boss sleeps 3 s and kept the bonus for the spell's 8 or 10 s, and a player woken by a poison
/// tick kept it for the rest of the Doze. In RTK the bonus is the sleep: a boss's one duration is cut
/// (<c>rtklua/Accepted/Spells/mage/sleep.lua:23-24</c>, <c>mage/doze.lua:30-31</c>), a tick's loss ends it
/// (<c>rtk/src/map/clif.c:1313-1318</c>, <c>mage/doze.lua:61-63</c>), and either way the <c>uncast</c> sets <c>sleep = 1</c>
/// (<c>sleep.lua:54-58</c>, <c>doze.lua:65-67</c>). A real hit still takes it, once.
///
/// <para>Sleeps are laid by the real 0x0F frame. Nothing waits: a deadline is read, or every deadline of the sleep is moved by
/// the same amount, as the clock would move past them. The hits of 333 land 333, or 499 under a Sleep (1.5) and 432 under a
/// Doze (1.3).</para>
/// </summary>
[Collection("world")]
public sealed class SleepBonusEndsWithTheSleepTests
{
    private const ushort Arena = 3018;   // PvP on, no spawns
    private const int X = 16, Y = 16, TenMinutes = 600_000, Raw = 333, Figure = 40;
    private const uint Vita = 10_000;

    private static readonly FieldInfo NextActionTick = Private("_nextActionTick"), ActionCount = Private("_actionCount"),
        Amp = Private("_dmgAmp"), AmpUntil = Private("_dmgAmpUntil"), SleepUntil = Private("_sleepUntil"),
        NextPoison = Private("_poisonNextTick"), PerTick = Private("_poisonPerTick"), FoeUntil = Private("_pvpFoeUntil");
    private static readonly MethodInfo DozeCommand =
        typeof(Session).GetMethod("DozeSelfCmd", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static FieldInfo Private(string name) =>
        typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public SleepBonusEndsWithTheSleepTests(SessionFixture fx) => _fx = fx;

    // ===== a creature ====================================================================================

    public static TheoryData<string, bool> Sleeps
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (string key in new[] { "sleep_mage", "sweet_musings_mage", "essence_of_poppies_mage", "stillness_mage",
                                           "doze_mage", "voids_touch_mage", "still_ethers_mage", "still_waters_mage" })
            { data.Add(key, true); data.Add(key, false); }
            return data;
        }
    }

    /// <summary>All eight spells, on a boss and on an ordinary creature: the bonus ends when the sleep does, 3 s after the cast on
    /// a boss, and on any other the spell's 8 or 10 s as RTK's creature timer counts them, 12 or 15. While the sleep holds, the next hit takes it, once; once it has run
    /// out, a hit lands its own figure. The same whether the caster, another player or no player hits. Red on the boss rows with
    /// <c>Session.LuaAmplify</c> arming the uncut length (<c>World.ArmDamageAmp</c>), and with a boss's sleep back at 2 s.
    /// The 3 s are two beats of RTK's creature timer: a figure of 2,000 (<c>mage/sleep.lua:23-24</c>, <c>doze.lua:30-31</c>)
    /// that loses 1,000 every 1.5 s (<c>rtk/src/map/mob.c:479, :653-655</c>).</summary>
    [Theory]
    [MemberData(nameof(Sleeps))]
    public void ACreaturesBonusEndsWithItsSleep(string key, bool boss)
    {
        ushort map = SessionFixture.FreshMap();
        var sp = Content.SpellByKey(key)!;
        int length = Content.FxFor(sp)!.DurationMs;
        Assert.True(length > 2_000);
        length = boss ? 3_000 : length / 1_000 * 1_500;
        int amplified = key is "sleep_mage" or "sweet_musings_mage" or "essence_of_poppies_mage" or "stillness_mage" ? 499 : 432;
        var caster = Player("Caster", map, X, Y, key);
        var other = Player("Other", map, X, Y + 2);
        try
        {
            foreach (uint hitter in new[] { caster.S.PlayerId, other.S.PlayerId, 0u })
                foreach (bool ranOut in new[] { false, true })
                {
                    var mob = new Mob(_fx.World.AllocateMobId(), 1, X + 1, Y, "Slept", 1_000_000) { IsBoss = boss };
                    _fx.World.AddMob(map, mob);
                    try
                    {
                        long before = 0, after = 0;
                        for (int i = 0; SlotEnd(mob) == 0; i++)
                        {
                            Assert.True(i < 60, $"{key} did not take hold in 60 casts");
                            before = Environment.TickCount64;
                            Cast(caster.S, key, mob.Id);
                            after = Environment.TickCount64;
                            if (after - before > 1_000)   // a stall could outlast a boss's 3 s inside the cast: cast again
                                _fx.World.UnderWorldLockForTest(() => mob.Wake(after));
                        }
                        Assert.InRange(SlotEnd(mob), before + length, after + length);
                        Assert.Equal(SlotEnd(mob), mob.DamageAmpUntil);
                        Assert.Equal((SlotEnd(mob), SlotEnd(mob)), (mob.FrozenUntil, Assert.Single(mob.FxRepeats!).Until));

                        Move(mob, ranOut ? Environment.TickCount64 - SlotEnd(mob) : TenMinutes);
                        Assert.Equal(!ranOut, _fx.World.MobHasStatus(mob, Mob.SleepSlot));
                        Assert.True(_fx.World.TryDamage(map, mob, Raw, out _, hitter));
                        Assert.Equal(ranOut ? Raw : amplified, 1_000_000 - mob.Hp);
                        Assert.True(_fx.World.TryDamage(map, mob, Raw, out _, hitter));
                        Assert.Equal((ranOut ? Raw : amplified) + Raw, 1_000_000 - mob.Hp);
                    }
                    finally { _fx.World.DespawnMob(map, mob); }
                }
        }
        finally { _fx.World.LeaveMap(other.S, map); _fx.World.LeaveMap(caster.S, map); }
    }

    /// <summary>Only the sleeps got the longer time: a paralysis, a blind or a slow on a boss still ends 2 s after it is laid
    /// (the hold's own primitive, asked for 20 s). Red with <c>Session.LuaHoldTarget</c> giving every hold on a boss the
    /// sleeps' 3 s.</summary>
    [Theory]
    [InlineData("paralyze_mage", "paras", false)]
    [InlineData("blind_mage", "blinds", true)]
    [InlineData("paralyze_mage", "slows", false)]
    public void AnyOtherHoldOnABossIsStillTwoSeconds(string key, string slot, bool blind)
    {
        ushort map = SessionFixture.FreshMap();
        var caster = Player("Caster", map, X, Y);
        var mob = new Mob(_fx.World.AllocateMobId(), 1, X + 1, Y, "Held", 1_000_000) { IsBoss = true };
        _fx.World.AddMob(map, mob);
        try
        {
            var ctx = new SpellContext(caster.S, Content.SpellByKey(key)!, mob.Id, null);
            long before = Environment.TickCount64;
            Assert.True(caster.S.WithState(() => ctx.holdTarget(slot, 20_000, !blind, blind, 0)));
            Assert.InRange(mob.Statuses![slot].Until, before + 2_000, Environment.TickCount64 + 2_000);
        }
        finally { _fx.World.DespawnMob(map, mob); _fx.World.LeaveMap(caster.S, map); }
    }

    /// <summary>The hold and the arming are two steps, and a hit or a poison tick on another thread can wake the target between
    /// them: the bonus of a sleep that is over is not armed. Red with <c>Session.LuaAmplify</c> arming whatever it is
    /// given.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASleepEndedBeforeTheBonusIsArmedArmsNone(bool atPlayer) => Held(atPlayer, (ctx, caster, mob, pc) =>
    {
        if (pc is not null) { Poison(pc, 0); Tick(pc); Assert.False(pc.Asleep); }
        else Assert.True(_fx.World.TryDamage(Arena, mob!, 1, out _));

        caster.WithState(() => ctx.amplify(1.3, TenMinutes));

        Assert.Equal(0.0, pc is not null ? Read<double>(pc, Amp) : mob!.DamageAmp);
    });

    /// <summary>A bonus armed for longer than the sleep it goes with ends with it, to the millisecond, on a creature and on a
    /// player. Red with either <c>ArmSleepAmp</c> not cutting it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABonusNeverOutlastsItsSleep(bool atPlayer) => Held(atPlayer, (ctx, caster, mob, pc) =>
    {
        caster.WithState(() => ctx.amplify(1.3, 2 * TenMinutes));
        if (pc is not null)
            Assert.Equal((1.3, Read<long>(pc, SleepUntil)), (Read<double>(pc, Amp), Read<long>(pc, AmpUntil)));
        else Assert.Equal((1.3, SlotEnd(mob!)), (mob!.DamageAmp, mob.DamageAmpUntil));
    });

    /// <summary>A Doze held for ten minutes on a creature or on a player, and its bonus not armed yet: the verb's own primitives,
    /// stopped between two of its steps, as no frame can be.</summary>
    private void Held(bool atPlayer, Action<SpellContext, Session, Mob?, Session?> body)
    {
        var caster = Player("Caster", Arena, X, Y, "doze_mage");
        var target = Player("Target", Arena, X + 3, Y);
        var mob = new Mob(_fx.World.AllocateMobId(), 1, X + 1, Y, "Slept", 1_000_000);
        _fx.World.AddMob(Arena, mob);
        try
        {
            var ctx = new SpellContext(caster.S, Content.SpellByKey("doze_mage")!, atPlayer ? target.S.PlayerId : mob.Id, null);
            Assert.True(caster.S.WithState(() => ctx.holdTarget(Mob.SleepSlot, TenMinutes, true, false, 0)));
            body(ctx, caster.S, atPlayer ? null : mob, atPlayer ? target.S : null);
        }
        finally
        {
            _fx.World.DespawnMob(Arena, mob);
            _fx.World.LeaveMap(target.S, Arena); _fx.World.LeaveMap(caster.S, Arena);
        }
    }

    // ===== a player under a poison tick ==================================================================

    /// <summary>A tick on a player under each Doze, laid by another player's cast: it ends the sleep and the bonus with it, so the
    /// next real hit of 333 lands 333. The tick itself is what the same tick is on them awake: its figure, its
    /// line, its bar and the poisoner's foe mark, with "The pain wakes you." ahead. Red with the bonus left by
    /// <c>Session.TickPoison</c>: the hit lands 432.</summary>
    [Theory]
    [InlineData("doze_mage", 10_000u)]
    [InlineData("voids_touch_mage", 10_000u)]
    [InlineData("still_ethers_mage", 10_000u)]
    [InlineData("still_waters_mage", 10_000u)]
    [InlineData("doze_mage", Figure + 1u)]
    public void ATickThatWakesAPlayerEndsTheBonus(string key, uint hp) => Dozed(key, (caster, v) =>
    {
        Poison(v.S, caster.S.PlayerId);

        SetAsleep(v.S, false);
        var awake = TickAt(v, hp);
        SetAsleep(v.S, true);
        var slept = TickAt(v, hp);

        Assert.Equal(hp - Figure, awake.Hp);
        Assert.Equal(new[] { "Poison is spreading through your veins." }, awake.Lines);
        Assert.Equal(new[] { "The pain wakes you." }.Concat(awake.Lines), slept.Lines);
        Assert.Equal((awake.Hp, awake.Bars, caster.S.PlayerId), (slept.Hp, slept.Bars, slept.Foe));
        Assert.Equal((1, caster.S.PlayerId), (awake.Bars.Split(' ').Length, awake.Foe));
        Assert.False(v.S.Asleep);
        Assert.Equal(Raw, Hit(v, () => v.S.ReceiveMobSpell(Raw, Creature(), "Ice ray")));
    });

    /// <summary>The tick whose figure would take a player's last vita leaves 1 and wakes nobody: the sleep and the bonus stay, and
    /// the next real hit takes it. Every poison a player can carry, each laid by its own route: a player's Venom, Burn and the
    /// NPC Venom (<c>health = 1</c>: <c>mage/venom.lua:57-59</c>, <c>NPCs/burn.lua:52-54</c>, <c>NPCs/venom.lua:62-64</c>), Toxic
    /// spray (<c>Spy/toxic_spray.lua:65-67</c>), a creature's spell (as the NPC Venom, the one RTK's creatures cast), and a Poison
    /// dart trap, whose last tick takes nothing (<c>poison_dart_trap.lua:61</c>). Its line, bar and foe mark are a tick's. Red
    /// with <c>Session.TickPoison</c> waking on every tick, for all but the dart.</summary>
    [Theory]
    [InlineData("venom_mage")]
    [InlineData("burn")]
    [InlineData("venom")]
    [InlineData(World.ToxicSprayTrap)]
    [InlineData("a creature's")]
    [InlineData(World.PoisonDartKey)]
    public void TheLastTickLeavesAPlayerAsleep(string poison) => Dozed("doze_mage", (caster, v) =>
    {
        uint by = caster.S.PlayerId;
        switch (poison)
        {
            case World.ToxicSprayTrap: v.S.SpringSpyTrap(poison, by); break;
            case World.PoisonDartKey: v.S.SpringSetTrap("poison", by); break;
            case "a creature's":
                v.S.ReceivePoison(0, TenMinutes, 0, 0, "mob_Venom", "Venom", perTick: Figure);
                break;
            default: v.S.ReceivePoison(0, TenMinutes, by, 0, poison, "Venom", perTick: Figure); break;
        }
        bool dart = poison == World.PoisonDartKey;
        uint figure = (uint)Read<int>(v.S, PerTick);
        Assert.True(figure > 1);
        var last = TickAt(v, figure);
        Assert.Equal((dart ? figure : 1u, true), (last.Hp, v.S.Asleep));
        Assert.Equal((1.3, dart || poison == "a creature's" ? 0u : by), (Read<double>(v.S, Amp), last.Foe));
        Assert.DoesNotContain("The pain wakes you.", last.Lines);
        Assert.Equal(dart ? 0 : 1, last.Bars.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(432, Hit(v, () => v.S.ReceiveMobSpell(Raw, Creature(), "Ice ray")));
    });

    /// <summary>A tick that takes nothing, for a ward or at 1 vita, wakes nobody and ends nothing: the sleep and its bonus stay for
    /// the next real hit. Red with the bonus ended at the head of the tick.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATickThatTakesNothingLeavesTheSleepAndItsBonus(bool warded) => Dozed("doze_mage", (caster, v) =>
    {
        Poison(v.S, caster.S.PlayerId);
        if (warded) v.S.ItemSetStatus("harden_body", TenMinutes);
        uint hp = warded ? Vita : 1;
        Assert.Equal(hp, TickAt(v, hp).Hp);
        Assert.True(v.S.Asleep);
        Assert.Equal(432, Hit(v, () => v.S.ReceiveEnvironmentDamage(Raw, "The room bites.")));   // passes the ward
        Assert.False(v.S.Asleep);
    });

    /// <summary>A bonus on a player who is not asleep is not the tick's to end, as on a creature. No cast leaves one now, so it is
    /// armed by hand. Red with the tick ending it whoever it lands on.</summary>
    [Fact]
    public void ABonusOnAnAwakePlayerStaysForTheNextRealHit() => Dozed("doze_mage", (caster, v) =>
    {
        SetAsleep(v.S, false);
        v.S.ArmDamageAmp(1.3, TenMinutes);
        Poison(v.S, caster.S.PlayerId);
        Assert.Equal(Vita - Figure, TickAt(v, Vita).Hp);
        Assert.Equal(432, Hit(v, () => v.S.ReceiveMobSpell(Raw, Creature(), "Ice ray")));
    });

    /// <summary><c>@doze off</c>, "0" and "wake" end a real Doze and its harder next hit together. Red with the command leaving
    /// the bonus: the hit lands 432.</summary>
    [Theory]
    [InlineData("off")]
    [InlineData("0")]
    [InlineData("wake")]
    public void TheWakeCommandEndsTheBonusToo(string word) => Dozed("doze_mage", (_, v) =>
    {
        v.Out.Clear();
        v.S.WithState(() => DozeCommand.Invoke(v.S, new object[] { word }));
        Assert.Equal((false, 0.0), (v.S.Asleep, Read<double>(v.S, Amp)));
        Assert.Contains("You wake up.", SpellCastSupport.MiniTexts(v.Out));
        Assert.Equal(Raw, Hit(v, () => v.S.ReceiveMobSpell(Raw, Creature(), "Ice ray")));
    });

    // ===== a player under a real hit =====================================================================

    /// <summary>Every way a real hit reaches a player: at a sleeping one, poisoned or not, it takes the bonus, wakes them, and the
    /// next lands its own figure. All but the Pit trap wake before they read the bonus (<c>Session.TakeDamage</c>), so this is
    /// red for them with <c>Session.WakeUp</c> clearing it.</summary>
    [Theory]
    [InlineData("a creature's swing")]
    [InlineData("a creature's spell")]
    [InlineData("an NPC's spell")]
    [InlineData("a player's swing")]
    [InlineData("a player's spell")]
    [InlineData("the room")]
    [InlineData("a Pit trap")]
    public void ARealHitOnASleepingPlayerTakesTheBonusOnce(string route)
    {
        foreach (bool poisoned in new[] { false, true })
            Dozed("doze_mage", (caster, v) =>
            {
                if (poisoned) Poison(v.S, caster.S.PlayerId);
                Action hit = route switch
                {
                    "a creature's swing" => () => v.S.ApplyMobHit(Creature(), Raw),
                    "a creature's spell" => () => v.S.ReceiveMobSpell(Raw, Creature(), "Ice ray"),
                    "an NPC's spell"     => () => v.S.WithState(() => v.S.ReceiveNpcSpell(Raw, "Mythic", "Stormstrike")),
                    "a player's swing"   => () => v.S.ReceiveMeleeDamage(Raw, caster.S, crit: false),
                    "a player's spell"   => () => v.S.ReceiveSpellDamage(Raw, caster.S, "Spark"),
                    "the room"           => () => v.S.ReceiveEnvironmentDamage(Raw, "The room bites."),
                    "a Pit trap"         => () => v.S.SpringPitTrap(caster.S.PlayerId, Raw * 2, 0),
                    _ => throw new ArgumentException(route),
                };
                Assert.True(v.S.Asleep);
                Assert.Equal(432, Hit(v, hit));
                Assert.False(v.S.Asleep);
                Assert.Equal(Raw, Hit(v, hit));
            });
    }

    /// <summary>The same through the real frames: another player's Spark at a dozed player lands 1.3 times its figure, and their
    /// next Spark the figure alone. Red with <c>Session.WakeUp</c> clearing the bonus.</summary>
    [Fact]
    public void ARealSparkOnADozedPlayerTakesTheBonusOnce() => Dozed("doze_mage", (caster, v) =>
    {
        // 50 + level/2 = 99.5 (spell_effects.csv), one floor: 129 under 1.3, then 99.
        Assert.Equal((129, 99), (Spark(caster.S, v), Spark(caster.S, v)));
    });

    // ===== helpers =======================================================================================

    private sealed record Who(Session S, RecordingOutbound Out, Character C);

    private Who Player(string stem, ushort map, int x, int y, params string[] book)
    {
        var (s, o, ch) = _fx.PlayerWith($"SleepBonus{stem}{Interlocked.Increment(ref _serial)}", c =>
        {
            c.ClassName = "Mage"; c.Level = 99; c.Dir = 1; c.Ac = 0; c.Will = 3;
            c.MaxHp = Vita; c.Hp = Vita; c.MaxMp = 50_000; c.Mp = 50_000;
            c.MapXs = 100; c.MapYs = 100;
            foreach (string key in book) c.Spells.Add(Content.SpellByKey(key)!.Id);
        }, map, (ushort)x, (ushort)y);
        return new Who(s, o, ch);
    }

    /// <summary>A creature that is not behind the player it hits.</summary>
    private static Mob Creature() => new() { Id = 9001, Name = "Cave bat", Key = "no_such_mob", Level = 1, X = X + 2, Y = Y, Dir = 3 };

    /// <summary>The real frame, at slot <paramref name="slot"/>, with what paces a caster freed first.</summary>
    private static void Cast(Session caster, string key, uint target, int slot = 0)
    {
        caster.WithState(() => { NextActionTick.SetValue(caster, 0L); ActionCount.SetValue(caster, 0); });
        SpellCastSupport.ClearAether(caster, key);
        caster.Receive(SpellCastSupport.CastFrame(slot, target));
    }

    /// <summary>A player on the Savage Arena put to sleep by another player's real cast; then ten minutes more for the sleep and
    /// its bonus, which end together.</summary>
    private void Dozed(string key, Action<Who, Who> body)
    {
        Assert.True(Content.IsPvpMap(Arena));
        var caster = Player("Caster", Arena, X, Y, key, "spark_mage");
        var v = Player("Dozed", Arena, X + 1, Y);
        try
        {
            for (int i = 0; Read<long>(v.S, SleepUntil) == 0; i++)
            {
                Assert.True(i < 60, $"{key} did not take hold in 60 casts");
                Cast(caster.S, key, v.S.PlayerId);
            }
            Assert.Equal((1.3, Read<long>(v.S, SleepUntil)), (Read<double>(v.S, Amp), Read<long>(v.S, AmpUntil)));
            SetAsleep(v.S, true);
            body(caster, v);
        }
        finally { _fx.World.LeaveMap(v.S, Arena); _fx.World.LeaveMap(caster.S, Arena); }
    }

    /// <summary>The Doze's own state, ten minutes long, or none of it.</summary>
    private static void SetAsleep(Session s, bool asleep) => s.WithState(() =>
    {
        long until = asleep ? Environment.TickCount64 + TenMinutes : 0;
        SleepUntil.SetValue(s, until);
        Amp.SetValue(s, asleep ? 1.3 : 0.0);
        AmpUntil.SetValue(s, until);
    });

    private static void Poison(Session s, uint by) => s.ReceivePoison(0, TenMinutes, by, 0, "venom_mage", "Venom", perTick: Figure);

    private static void Tick(Session s)
    {
        s.WithState(() => NextPoison.SetValue(s, 0L));
        s.TickPoison();
    }

    private static (uint Hp, List<string> Lines, string Bars, uint Foe) TickAt(Who v, uint hp)
    {
        v.C.Hp = hp;
        v.S.WithState(() => FoeUntil.SetValue(v.S, 0L));
        v.Out.Clear();
        Tick(v.S);
        return (v.C.Hp, SpellCastSupport.MiniTexts(v.Out),
                string.Join(" ", v.Out.BodiesOf(ServerOp.Damage).Select(Convert.ToHexString)), v.S.PvpFoeId);
    }

    private static int Hit(Who v, Action hit)
    {
        v.C.Hp = Vita;
        hit();
        return (int)(Vita - v.C.Hp);
    }

    /// <summary>One Spark that lands: a deflected one is cast again.</summary>
    private static int Spark(Session caster, Who v)
    {
        for (int i = 0; i < 60; i++)
            if (Hit(v, () => Cast(caster, "spark_mage", v.S.PlayerId, slot: 1)) is > 0 and var landed) return landed;
        throw new InvalidOperationException("60 Sparks and none landed");
    }

    private static T Read<T>(Session s, FieldInfo field)
    {
        T value = default!;
        s.WithState(() => value = (T)field.GetValue(s)!);
        return value;
    }

    /// <summary>When the sleep's slot ends, run out or not; 0 before one is laid.</summary>
    private long SlotEnd(Mob mob)
    {
        long end = 0;
        _fx.World.UnderWorldLockForTest(() =>
            end = mob.Statuses is not null && mob.Statuses.TryGetValue(Mob.SleepSlot, out var s) ? s.Until : 0);
        return end;
    }

    /// <summary>Move the sleep's slot, its hold and its bonus by <paramref name="ms"/>, as the clock would.</summary>
    private void Move(Mob mob, long ms) => _fx.World.UnderWorldLockForTest(() =>
    {
        var slot = mob.Statuses![Mob.SleepSlot];
        mob.SetStatus(Mob.SleepSlot, slot.Until + ms, slot.Key);
        mob.FrozenUntil += ms;
        mob.DamageAmpUntil += ms;
    });
}
