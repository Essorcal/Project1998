using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A poison tick on a creature under Sleep or Doze lands its own figure and never kills (the project owner, 2026-12-29, as RTK).
/// It used to be multiplied by the harder next hit the sleep arms, use it up, and kill with it, though the tick is cut to leave 1
/// vita. RTK's ticks pass sleep 0 to <c>removeHealthExtend</c> (<c>rtklua/Accepted/Spells/mage/venom.lua:64-68</c>,
/// <c>Spells/NPCs/venom.lua:73-77</c>, <c>Spells/NPCs/burn.lua:58-62</c>,
/// <c>NPCs/trap/rogue_traps/Spy/toxic_spray.lua:76-80</c>), and its poison dart trap sends the plain figure
/// (<c>poison_dart_trap.lua</c>, <c>while_cast_1500</c>).
/// <para>The tick still wakes the creature, and the harder next hit ends with the sleep ("It ends, as RTK"): RTK's
/// <c>on_takedamage_while_cast</c> ends the sleep's duration, whose <c>uncast</c> sets <c>block.sleep = 1</c>
/// (<c>mage/sleep.lua:50-58</c>, <c>mage/doze.lua</c>). Only the tick that takes the creature to 1 vita does not: the scripts
/// write <c>health = 1</c> there, which is no hit, and the Poison dart trap's does nothing at all
/// (<c>poison_dart_trap.lua:61</c>).</para>
/// <para>Each tick is the creature's own beat (<c>World.MobAiTick.Step</c>), made due, and the beat's real flush. Nothing
/// waits, and every sleep and bonus runs ten minutes.</para>
/// </summary>
[Collection("world")]
public sealed class SleptCreaturePoisonTickTests
{
    private const ushort Map = 64703;   // content-free: no registry row, no terrain, no spawns
    private const int TenMinutes = 600_000, Vita = 100_000;

    private static readonly FieldInfo NextActionTick =
        typeof(Session).GetField("_nextActionTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo ActionCount =
        typeof(Session).GetField("_actionCount", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public SleptCreaturePoisonTickTests(SessionFixture fx) => _fx = fx;

    /// <summary>Every poison on a creature, over a Sleep (1.5) or a Doze (1.3), both laid by their real casts: the tick takes its figure and no more, wakes the
    /// creature, and is the owner's, and the next real hit of 333 lands 333. Red with the tick landed by
    /// <c>ApplyTrapDamage</c> (multiplied), and with <c>Mob.Wake</c> leaving the bonus (the hit lands 499 or 432).</summary>
    [Theory]
    [InlineData("venom_mage", "sleep_mage", 1.5)]
    [InlineData("venom", "doze_mage", 1.3)]
    [InlineData("burn", "sleep_mage", 1.5)]
    [InlineData("poison", "doze_mage", 1.3)]
    [InlineData(World.ToxicSprayTrap, "sleep_mage", 1.5)]
    public void ATickIsNotMultipliedAndEndsTheBonusWithTheSleep(string poison, string sleep, double amp) => With(Vita, (owner, mob) =>
    {
        Poison(owner, mob, poison);
        for (int i = 0; i < 40 && !Asleep(mob); i++) Cast(owner, sleep, mob);   // each takes hold 80 times in 100
        _fx.World.UnderWorldLockForTest(() => mob.SetStatus(Mob.SleepSlot, Environment.TickCount64 + TenMinutes, sleep));
        Assert.Equal((true, amp), (Asleep(mob), mob.DamageAmp));
        _fx.World.ArmDamageAmp(mob, amp, TenMinutes);
        int figure = mob.PoisonTickDam;
        Assert.True(figure > 1);

        Tick(mob);

        Assert.Equal((Vita - figure, false, 0L), (mob.Hp, Asleep(mob), mob.FrozenUntil));
        Assert.Equal(figure, mob.ThreatOf(owner.PlayerId));
        Assert.True(_fx.World.TryDamage(Map, mob, 333, out _));
        Assert.Equal(Vita - figure - 333, mob.Hp);
    });

    /// <summary>The tick whose figure would take the last vita leaves 1, whatever bonus is armed, and the creature sleeps on with
    /// it (<c>health = 1</c>: <c>mage/venom.lua:66-68</c>, <c>NPCs/venom.lua:75-77</c>, <c>NPCs/burn.lua:60-62</c>,
    /// <c>Spy/toxic_spray.lua:78-80</c>); a Poison dart trap's takes nothing at all (<c>poison_dart_trap.lua:61</c>). With one
    /// vita more than the figure the tick is an ordinary one and wakes it, and at 1 vita none lands. Red with
    /// <c>World.ApplyPoisonTick</c> waking on every tick (all but the dart), with <c>Mob.PoisonSkipsLast</c> not read (the
    /// dart), and with the tick landed by <c>ApplyTrapDamage</c>: the creature dies.</summary>
    [Theory]
    [InlineData("venom_mage", 1.5)]
    [InlineData("venom", 1.3)]
    [InlineData("burn", 1.5)]
    [InlineData("burn", 1.3)]
    [InlineData(World.ToxicSprayTrap, 1.5)]
    [InlineData("poison", 1.5)]
    public void TheLastTickLeavesOneVitaAndWakesNobody(string poison, double amp) => With(Vita, (owner, mob) =>
    {
        Poison(owner, mob, poison);
        int figure = mob.PoisonTickDam, left = poison == "poison" ? figure : 1;
        Assert.True(figure > 1);
        Sleep(mob, amp);
        foreach (int hp in new[] { figure, 1 })
        {
            mob.Hp = hp;
            Tick(mob);
            Assert.Equal((true, Math.Min(hp, left), true, amp), (mob.Alive, mob.Hp, Asleep(mob), mob.DamageAmp));
        }
        mob.Hp = figure + 1;
        Tick(mob);
        Assert.Equal((true, 1, false, 0.0), (mob.Alive, mob.Hp, Asleep(mob), mob.DamageAmp));
    });

    /// <summary>A blow in the same beat, before the tick lands, turns it into the last one: it leaves 1 and does not wake, or is
    /// skipped whole for a dart trap. The blow is not one that wakes (the vita is lowered by hand). Red with
    /// <c>World.ApplyPoisonTick</c> going by what the beat queued.</summary>
    [Theory]
    [InlineData("burn", 1)]
    [InlineData("poison", 400)]
    public void WhichTickIsTheLastIsReadWhereItLands(string poison, int left) => With(Vita, (owner, mob) =>
    {
        Poison(owner, mob, poison);
        Sleep(mob, 1.3);
        Tick(mob, after: _ => mob.Hp = 400);
        Assert.Equal((left, true, 1.3), (mob.Hp, Asleep(mob), mob.DamageAmp));
    });

    /// <summary>A bonus on a creature that is not asleep is not the tick's to end: it stays for the next real hit. (No cast
    /// leaves one now: a bonus ends with its sleep, <c>World.ArmSleepAmp</c>.) Red with the tick landed by
    /// <c>ApplyTrapDamage</c>, which takes it.</summary>
    [Fact]
    public void ABonusOnAWakingCreatureStaysForTheNextRealHit() => With(Vita, (owner, mob) =>
    {
        Poison(owner, mob, "burn");
        _fx.World.ArmDamageAmp(mob, 1.5, TenMinutes);
        Tick(mob);
        Assert.Equal((Vita - 1_000, 1.5), (mob.Hp, mob.DamageAmp));
        Assert.True(_fx.World.TryDamage(Map, mob, 333, out _));
        Assert.Equal(Vita - 1_000 - 499, mob.Hp);
    });

    /// <summary>A blow that lands between the beat's cut and the tick's landing (a pet's swing) is counted: the tick still leaves
    /// 1. Red with the second cut taken out of <c>World.ApplyPoisonTick</c>: the creature dies.</summary>
    [Fact]
    public void ABlowInTheSameBeatDoesNotLetTheTickKill() => With(1_020, (owner, mob) =>
    {
        Poison(owner, mob, "burn");   // 1,000 a tick: the beat's cut lets it by at 1,020
        var pet = new Mob(_fx.World.AllocateMobId(), 1, 13, 10, "Pet", 1_000) { MinDam = 50, MaxDam = 50 };
        _fx.World.AddMob(Map, pet);
        try
        {
            Tick(mob, q => q.MobHits.Add((Map, pet, mob)));
            Assert.Equal((true, 1), (mob.Alive, mob.Hp));
        }
        finally { _fx.World.DespawnMob(Map, pet); }
    });

    /// <summary>Only the tick lands this way: a trap's hit queued before it on another creature, and one queued after it on the
    /// same creature, still kill. Red with <c>TickQueues.PoisonTicks</c> naming the wrong entry of the list.</summary>
    [Fact]
    public void ATrapsHitBesideTheTickStillKills() => With(Vita, (owner, mob) =>
    {
        Poison(owner, mob, "burn");
        var other = new Mob(_fx.World.AllocateMobId(), 1, 13, 10, "Beside", 500);
        _fx.World.AddMob(Map, other);
        Tick(mob, q => q.TrapDamage.Add((Map, other, 500, 0)), q => q.TrapDamage.Add((Map, mob, Vita - 1_000, 0)));
        Assert.False(other.Alive);
        Assert.False(mob.Alive);
    });

    // ===== helpers =======================================================================================

    private static readonly string[] Book = { "venom_mage", "venom", "burn", "sleep_mage", "doze_mage" };

    /// <summary>The real 0x0F frame, with the shared cast slot, the budget of three casts a second and the spell's own aether
    /// freed first.</summary>
    private static void Cast(Session owner, string key, Mob mob)
    {
        owner.WithState(() => { NextActionTick.SetValue(owner, 0L); ActionCount.SetValue(owner, 0); });
        SpellCastSupport.ClearAether(owner, key);
        owner.Receive(SpellCastSupport.CastFrame(Array.IndexOf(Book, key), mob.Id));
    }

    private void With(int hp, Action<Session, Mob> body)
    {
        var (owner, _, _) = _fx.PlayerWith($"SleptTick{Interlocked.Increment(ref _serial)}", c =>
        {
            c.ClassName = "Mage"; c.Level = 99; c.Dir = 1; c.Hp = 10_000; c.MaxHp = 10_000; c.MaxMp = 50_000; c.Mp = 50_000;
            c.MapXs = 100; c.MapYs = 100;
            foreach (string key in Book) c.Spells.Add(Content.SpellByKey(key)!.Id);
        }, Map, 10, 10);
        var mob = new Mob(_fx.World.AllocateMobId(), 1, 11, 10, "Slept", hp);
        _fx.World.AddMob(Map, mob);
        try { body(owner, mob); }
        finally
        {
            if (mob.Alive) _fx.World.DespawnMob(Map, mob);
            _fx.World.LeaveMap(owner, Map);
        }
    }

    /// <summary>A spell's poison by the real cast; a trap's by the creature's real step onto it.</summary>
    private void Poison(Session owner, Mob mob, string key)
    {
        if (Book.Contains(key)) Cast(owner, key, mob);
        else
        {
            _fx.World.PlaceTrap(Map, (ushort)(mob.X + 1), mob.Y, key, owner.PlayerId, Environment.TickCount64 + TenMinutes);
            _fx.World.UnderWorldLockForTest(() =>
                Assert.True(World.MobMovement.StepToForTest(_fx.World.MobTickContextForTest(Map), mob, mob.X + 1, mob.Y, 1)));
        }
        Assert.True(mob.PoisonUntil != 0, $"{key} did not land");
        _fx.World.UnderWorldLockForTest(() => mob.PoisonUntil += TenMinutes);
    }

    private void Sleep(Mob mob, double amp)
    {
        Assert.True(_fx.World.ApplyMobStatus(mob, Mob.SleepSlot, TenMinutes, hold: true, blind: false, spellKey: "sleep_mage"));
        _fx.World.ArmDamageAmp(mob, amp, TenMinutes);
    }

    private bool Asleep(Mob mob)
    {
        bool asleep = false;
        _fx.World.UnderWorldLockForTest(() => asleep = mob.HasStatus(Mob.SleepSlot, Environment.TickCount64));
        return asleep;
    }

    /// <summary>One beat with the poison due and the creature held, so that it does nothing else, and its flush.</summary>
    private void Tick(Mob mob, Action<World.TickQueues>? before = null, Action<World.TickQueues>? after = null)
    {
        var q = new World.TickQueues();
        _fx.World.UnderWorldLockForTest(() =>
        {
            before?.Invoke(q);
            mob.PoisonNextTick = 0;
            World.MobAiTick.StepStatusBeats(_fx.World.MobTickContextForTest(Map, q), mob, Environment.TickCount64);
            after?.Invoke(q);
        });
        _fx.World.FlushTickForTest(q);
    }
}
