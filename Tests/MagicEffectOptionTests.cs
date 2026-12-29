using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A viewer with Magic Effect off ("Believe in magic", 0x1b sub-5) is sent no graphic (<c>0x29</c>) of any kind, and a
/// viewer beside them with it on is sent every one. The project owner: 2026-12-28, "All of them, as RTK", and 2026-12-29,
/// "As RTK: all three are hidden", for the three that are no spell's (the Ice Beast's melt, a karma change's sparkle and the
/// blessing of the stars). RTK asks the option of each viewer in <c>clif_sendanimation</c>
/// (<c>rtk/src/map/clif.c:8717</c>, <c>FLAG_MAGIC</c>), which every <c>sendAnimation</c> goes through.
/// The sounds are pinned as they were: a creature's spell and a boss's healing are heard with the option off.
/// The Ice Beast's melt is <c>MobAiTickTests.AWanderingIceBeastMeltsOnItsLava</c>'s. The staff probe <c>@efx</c> does not
/// ask.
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

    /// <summary>A karma change: the sparkle and then its line, and with the option off the line alone. The karma moves either
    /// way. RTK: <c>player:sendAnimation(49)</c>, then the line (<c>rtklua/Accepted/player.lua:4556-4557</c>,
    /// <c>:4569-4570</c>). Red with <c>SendEffect</c> back in <c>AddKarma</c> (the first two) or <c>RemoveKarma</c> (the
    /// others).</summary>
    [Theory]
    [InlineData(1, "Your karma has risen.")]
    [InlineData(0.5, "Your karma rises slightly.")]
    [InlineData(-1, "Your karma has decreased.")]
    [InlineData(-0.5, "Your karma decreases.")]
    public void AKarmaChange(double by, string line)
    {
        void Change(Session s) => s.WithState(() => { if (by > 0) s.AddKarma(by); else s.RemoveKarma(-by); });
        var on = Sent("MagicFxKarma", true, c => c.Karma = 5, Map, 5, 5, Change);
        var off = Sent("MagicFxKarma", false, c => c.Karma = 5, Map, 5, 5, Change);
        Assert.Equal(new[] { ServerOp.Effect, ServerOp.MiniText }, on.Frames.Select(f => f.Op));
        OnlyTheGraphicsDiffer(on, off, Karma.Effect);
        Assert.Equal(line, Assert.Single(off.Lines));
        Assert.Equal((5 + by, 5 + by), (on.Who.Karma, off.Who.Karma));
    }

    /// <summary>The staff command that sets karma follows the real change. Red with <c>SendEffect</c> back in
    /// <c>SetKarmaCmd</c>.</summary>
    [Fact]
    public void TheStaffKarmaCommand()
    {
        EnsureGmRoster();
        var on = Sent(GmName, true, _ => { }, Map, 5, 5, s => Say(s, "@karma 7"));
        var off = Sent(GmName, false, _ => { }, Map, 5, 5, s => Say(s, "@karma 7"));
        OnlyTheGraphicsDiffer(on, off, Karma.Effect);
        Assert.Contains(off.Lines, l => l.StartsWith("karma set to 7 "));
        Assert.Equal((7d, 7d), (on.Who.Karma, off.Who.Karma));
    }

    /// <summary>The staff probe shows the graphics it is given whatever the option says. Red with <c>EffectOver</c> in
    /// <c>EffectProbe</c>.</summary>
    [Fact]
    public void TheStaffGraphicProbeDoesNotAsk()
    {
        EnsureGmRoster();
        var on = Sent(GmName, true, _ => { }, Map, 5, 5, s => Say(s, "@efx 5 63"));
        var off = Sent(GmName, false, _ => { }, Map, 5, 5, s => Say(s, "@efx 5 63"));
        Assert.Equal(new[] { 5, 63 }, on.Graphics);
        Assert.Equal(new[] { 5, 63 }, off.Graphics);
    }

    /// <summary>The blessing of the stars, from a white amber dropped in the Mythic Nexus's middle circle: the cloud, the swirl,
    /// then its two lines, and with the option off everything but the two graphics. The amber goes and the legend comes either
    /// way. RTK: <c>rtklua/Accepted/Items/Quest/white_amber.lua:13-25</c>. Red with <c>SendEffect</c> back for either
    /// graphic.</summary>
    [Fact]
    public void TheBlessingOfTheStars()
    {
        var amber = Content.ItemByKey(BlessedByTheStars.Offering)!;
        void Bearer(Character c)
        {
            c.Level = BlessedByTheStars.MinLevel;
            c.Inventory.Add(new InvItem { Slot = 0, ItemId = amber.Id, Amount = 2 });
        }
        static void Drop(Session s) => s.Receive(SessionFixture.Frame(ClientOp.DropItem, new byte[] { 1, 0, 0 }));
        var on = Sent("MagicFxStars", true, Bearer, BlessedByTheStars.NexusMap, 30, 32, Drop);
        var off = Sent("MagicFxStars", false, Bearer, BlessedByTheStars.NexusMap, 30, 32, Drop);
        OnlyTheGraphicsDiffer(on, off, BlessedByTheStars.CloudEffect, BlessedByTheStars.SwirlEffect);
        foreach (var sent in new[] { on, off })
        {
            Assert.Equal(new[] { "Energy from the stars fills your body.", "The white amber is absorbed in a flash of light." },
                         sent.Lines.Take(2));
            Assert.Equal(1, Assert.Single(sent.Who.Inventory).Amount);
            Assert.Single(sent.Who.Legends, l => l.Name == ArmorQuest.BlessedLegend);
        }
    }

    /// <summary>What one player's own client was sent by <paramref name="act"/>, every frame in order.</summary>
    private sealed record Received(Character Who, List<(byte Op, string Body)> Frames, List<int> Graphics, List<string> Lines);

    private Received Sent(string name, bool option, Action<Character> shape, ushort map, ushort x, ushort y, Action<Session> act)
    {
        var (s, to, who) = _fx.PlayerWith(name, c =>
        {
            c.Hp = 100; c.MaxHp = 100;
            if (!option) c.SettingFlags &= ~Character.SettingBit(5);
            shape(c);
        }, map, x, y);
        try
        {
            to.Clear();
            act(s);
            var frames = to.Frames.Select(f =>
            {
                Assert.True(TkPacket.TryParse(f, out var pkt, out _));
                return (pkt.Opcode, Convert.ToHexString(TkCrypt.Crypt(pkt.Body, pkt.Increment, TkCrypt.LoginKey)));
            }).ToList();
            return new Received(who, frames, Over(to, s.PlayerId), SpellCastSupport.MiniTexts(to));
        }
        finally { _fx.World.LeaveMap(s, map); }
    }

    /// <summary>With the option on, <paramref name="graphics"/> in order, together and right before the first line; with it off,
    /// the same frames in the same order without them.</summary>
    private static void OnlyTheGraphicsDiffer(Received on, Received off, params int[] graphics)
    {
        Assert.Equal(graphics, on.Graphics);
        int line = on.Frames.FindIndex(f => f.Op == ServerOp.MiniText);
        Assert.All(Enumerable.Range(line - graphics.Length, graphics.Length), i => Assert.Equal(ServerOp.Effect, on.Frames[i].Op));
        Assert.Equal(on.Frames.Where(f => f.Op != ServerOp.Effect), off.Frames);
    }

    private const string GmName = "cmdgm";   // the roster name every GM-command class writes (see GmExpCommandTests)
    private static bool _rosterWritten;

    private static void EnsureGmRoster()
    {
        lock (TestProcessState.Gate)
        {
            if (_rosterWritten) return;
            Directory.CreateDirectory(TestProcessState.StateDirectory);
            File.WriteAllText(Path.Combine(TestProcessState.StateDirectory, "gm_accounts.txt"), GmName + "\n");
            StaffAccounts.Load();
            _rosterWritten = true;
        }
    }

    /// <summary>A line said as the client sends it, a framed <c>0x0E</c> of type 0.</summary>
    private static void Say(Session s, string text) =>
        s.Receive(SessionFixture.Frame(0x0E, new byte[] { 0, (byte)text.Length }.Concat(Encoding.ASCII.GetBytes(text)).ToArray()));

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
