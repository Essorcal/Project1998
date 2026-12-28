using System.Buffers.Binary;
using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A viewer with Magic Effect off ("Believe in magic", 0x1b sub-5) is sent no spell graphic (<c>0x29</c>) of any kind, and a
/// viewer beside them with it on is sent every one (the project owner, 2026-12-28, "All of them, as RTK"). RTK asks the option
/// of each viewer in <c>clif_sendanimation</c> (<c>rtk/src/map/clif.c:8717</c>, <c>FLAG_MAGIC</c>), which every
/// <c>sendAnimation</c> goes through. Here a cast asked it, and a creature's spell and every repeating graphic did not.
/// The sounds are pinned as they were: a creature's spell and a boss's healing are heard with the option off.
/// The Ice Beast's melt, which is no spell's, is <c>MobAiTickTests.AWanderingIceBeastMeltsOnItsLava</c>'s.
/// <para>No fact waits: each graphic is made due and the beat run.</para>
/// </summary>
[Collection("world")]
public sealed class MagicEffectOptionTests
{
    private const ushort Map = 65343;   // content-free: no registry row, no terrain, no spawns
    private const int TenMinutes = 600_000, Curse = 34, Sleep = 2, Venom = 1;
    private const string BossKey = "boar_champion";   // MobBosses.csv: heals 5,000 with graphic 5 and sound 708
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    private readonly SessionFixture _fx;
    public MagicEffectOptionTests(SessionFixture fx) => _fx = fx;

    /// <summary>A cast's graphic, which asked before too.</summary>
    [Fact]
    public void ACastsGraphic() => WithThree((s, own, on, off) =>
    {
        s.LuaFx(5, 4);
        Assert.Equal(new[] { 5 }, Over(own, s.PlayerId));
        Assert.Equal(new[] { 5 }, Over(on, s.PlayerId));
        Assert.Empty(Over(off, s.PlayerId));
        Assert.Empty(off.BodiesOf(ServerOp.Audio));   // a cast's sound asks too, as before
    });

    /// <summary>A creature's spell on a player. Its sound does not ask.</summary>
    [Fact]
    public void ACreaturesSpellOnAPlayer() => WithThree((s, own, on, off) =>
    {
        var caster = new Mob(_fx.World.AllocateMobId(), 1, 6, 6, "Magic effect caster", 10);
        s.ApplyMobSpell(caster, new Content.MobSpellDef(
            MobKey: "test_caster", Name: "Scourge", Effect: "curse", Chance: 1, EveryMs: 0, Range: 1, Amount: 1,
            Stat: "might", Category: "disheartens", DurationMs: 30_000, Anim: 10, Sound: 12, Say: ""));
        Assert.Equal(new[] { 10 }, Over(own, s.PlayerId));
        Assert.Equal(new[] { 10 }, Over(on, s.PlayerId));
        Assert.Empty(Over(off, s.PlayerId));
        Assert.Single(on.BodiesOf(ServerOp.Audio));
        Assert.Single(off.BodiesOf(ServerOp.Audio));
    });

    /// <summary>The graphics that repeat over a player: a curse's, a sleep's and a venom's.</summary>
    [Fact]
    public void WhatRepeatsOverAPlayer() => WithThree((s, own, on, off) =>
    {
        Afflict(s);
        Beat(s, own, on, off);
        Assert.Equal(new[] { Sleep, Venom, Curse }, Over(own, s.PlayerId));
        Assert.Equal(new[] { Sleep, Venom, Curse }, Over(on, s.PlayerId));
        Assert.Empty(Over(off, s.PlayerId));
    });

    /// <summary>The afflicted player's own option hides them from that player alone, and turning it on again brings them
    /// back while the effects still run.</summary>
    [Fact]
    public void AnAfflictedPlayersOwnOption() => WithThree((s, own, on, off) =>
    {
        var me = (Character)typeof(Session).GetField("_char", Private)!.GetValue(s)!;
        Afflict(s);
        me.SettingFlags &= ~Character.SettingBit(5);
        Beat(s, own, on, off);
        Assert.Empty(Over(own, s.PlayerId));
        Assert.Equal(new[] { Sleep, Venom, Curse }, Over(on, s.PlayerId));

        me.SettingFlags |= Character.SettingBit(5);
        Beat(s, own, on, off);
        Assert.Equal(new[] { Venom, Curse }, Over(own, s.PlayerId));   // the venom's tick on the first beat ended the sleep
    });

    /// <summary>The graphics that repeat over a creature, from its own beat.</summary>
    [Fact]
    public void WhatRepeatsOverACreature() => WithThree((_, _, on, off) =>
    {
        var mob = Creature("");
        Assert.True(_fx.World.ApplyMobCurse(mob, "curses", "armor", 50, TenMinutes, "scourge_poet", Curse, 1_500));
        Assert.True(_fx.World.ApplyMobStatus(mob, Mob.SleepSlot, TenMinutes, hold: true, blind: false,
                                             fxAnim: Sleep, fxEveryMs: 1_500, spellKey: "sleep_mage"));
        _fx.World.UnderWorldLockForTest(() => { foreach (var fx in mob.FxRepeats!) fx.Next = 0; });
        on.Clear(); off.Clear();
        _fx.World.TickOnceForTest();
        Assert.Equal(new[] { Curse, Sleep }, Over(on, mob.Id));
        Assert.Empty(Over(off, mob.Id));
        _fx.World.DespawnMob(Map, mob);
    });

    /// <summary>What a creature's blow or step queues for the next beat (a mythic boss's Last Stand here; the traps share the
    /// queue), then its healing while the stand runs. Neither sound asks.</summary>
    [Fact]
    public void ABosssLastStandAndHealing() => WithThree((_, _, on, off) =>
    {
        var boss = Creature(BossKey);
        var row = Content.MobBosses[BossKey];
        Assert.True(_fx.World.TryDamage(Map, boss, 100_000, out _));
        Assert.True(boss.SecondWindUsed);
        _fx.World.UnderWorldLockForTest(() => boss.LastStandUntil = 0);   // the queued graphic alone, no healing
        on.Clear(); off.Clear();
        _fx.World.TickOnceForTest();
        Assert.Contains(11, Over(on, boss.Id));   // World.LastStandAnim
        Assert.Empty(Over(off, boss.Id));
        Assert.NotEmpty(off.BodiesOf(ServerOp.Audio));
        if (boss.Alive) _fx.World.DespawnMob(Map, boss);   // the blow's own roll says whether it lived

        boss = Creature(BossKey);
        _fx.World.UnderWorldLockForTest(() => { boss.Hp = 1; boss.LastStandUntil = Environment.TickCount64 + TenMinutes; });
        on.Clear(); off.Clear();
        _fx.World.TickOnceForTest();
        Assert.Contains(row.Anim, Over(on, boss.Id));
        Assert.Empty(Over(off, boss.Id));
        Assert.NotEmpty(off.BodiesOf(ServerOp.Audio));
        Assert.Equal(on.BodiesOf(ServerOp.Audio).Count(), off.BodiesOf(ServerOp.Audio).Count());
        _fx.World.DespawnMob(Map, boss);
    });

    /// <summary>A graphic that is no spell's is left as it was: a karma change's sparkle, on the player's own client.</summary>
    [Fact]
    public void AKarmaChangeStillSparkles() => WithThree((s, own, _, _) =>
    {
        ((Character)typeof(Session).GetField("_char", Private)!.GetValue(s)!).SettingFlags &= ~Character.SettingBit(5);
        s.WithState(() => s.AddKarma(1));
        Assert.Equal(new[] { Karma.Effect }, Over(own, s.PlayerId));
    });

    private static void Afflict(Session s)
    {
        s.ReceiveCurse("armor", 10, TenMinutes, "vex_mage", "Vex", "minorcurses");
        s.ReceiveSleep("sleeps", TenMinutes, "doze_mage", "Doze", Sleep, 1_000);
        s.ReceivePoison(dps: 1, durMs: TenMinutes, by: 0, anim: Venom, key: "venom_mage", name: "Venom",
                        perTick: 1, tickMinMs: 1_000, tickMaxMs: 1_000);
    }

    /// <summary>One beat of the player's three ticks, each graphic made due.</summary>
    private static void Beat(Session s, params RecordingOutbound[] outs)
    {
        foreach (string due in new[] { "_sleepFxNext", "_poisonNextTick", "_curseFxNext" })
            typeof(Session).GetField(due, Private)!.SetValue(s, 0L);
        foreach (var o in outs) o.Clear();
        s.TickSleep(); s.TickPoison(); s.TickCurseGraphic();
    }

    private Mob Creature(string key)
    {
        var mob = new Mob(_fx.World.AllocateMobId(), 1, 6, 7, "Magic effect creature", 100_000) { Key = key };
        _fx.World.AddMob(Map, mob);
        return mob;
    }

    private static List<int> Over(RecordingOutbound to, uint id) =>
        to.BodiesOf(ServerOp.Effect)
          .Where(b => b.Length >= 5 && BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0)) == id)
          .Select(b => b[4] - ServerConfig.Current.EfxWireOffset).ToList();

    /// <summary>A player, a viewer with the option on, and one beside them with it off.</summary>
    private void WithThree(Action<Session, RecordingOutbound, RecordingOutbound, RecordingOutbound> body)
    {
        static void Alive(Character c) { c.Hp = 50_000; c.MaxHp = 50_000; c.MapXs = 100; c.MapYs = 100; }
        var (s, own, _) = _fx.PlayerWith("MagicFxSelf", Alive, Map, 5, 5);
        var (a, on, _) = _fx.PlayerWith("MagicFxOn", Alive, Map, 7, 5);
        var (b, off, _) = _fx.PlayerWith("MagicFxOff", c => { Alive(c); c.SettingFlags &= ~Character.SettingBit(5); }, Map, 8, 5);
        try { own.Clear(); on.Clear(); off.Clear(); body(s, own, on, off); }
        finally { foreach (var p in new[] { s, a, b }) _fx.World.LeaveMap(p, Map); }
    }
}
