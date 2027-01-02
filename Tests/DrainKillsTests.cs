using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// Drain, Drink of Souls, Parasite and Absorb (one verb, <c>verbs.drain</c>) kill the creature they drain, as in RTK
/// (<c>rtklua/Accepted/Spells/rogue/drain.lua</c>): the caster gains the vita it had left, and nothing about the creature makes
/// the blow smaller. They refuse a creature more than 6 tiles off and then a poisoned one, for free and before the mana. (The
/// project owner, 2027-01-02: "Kill, and RTK's limits".)
///
/// <para>The blow used to be netted by the creature's armour after the caster had been healed by all of its vita, so one with
/// good armour lived and could be drained again. Who can be a victim at all is <see cref="DrainKamikazeVictimTests"/>' and
/// <see cref="NpcVictimTests"/>'; that the kill is paid once, <see cref="KillRewardTests"/>' too.</para>
///
/// <para>Every cast is the real 0x0F frame at the creature's id, by a fresh caster, on one map that is swept after each.</para>
/// </summary>
[Collection("world")]
public sealed class DrainKillsTests
{
    private const ushort CX = 20, CY = 20;
    private const uint Vita = 50_000, Mana = 5_000;
    private const int Worth = 1_234;
    private const string TooFar = "Target is too far away!", No = "It doesn't work.";
    private static readonly ushort Field = SessionFixture.FreshMap();
    private static int _serial;

    private readonly SessionFixture _fx;
    public DrainKillsTests(SessionFixture fx) => _fx = fx;

    private static readonly string[] Spells = { "drain_rogue", "drink_of_souls_rogue", "parasite_rogue", "absorb_rogue" };

    public static TheoryData<string, int, string, int> Creatures
    {
        get
        {
            var rows = new TheoryData<string, int, string, int>();
            foreach (string key in Spells)
                foreach (int ac in new[] { -100, -50, 0, 75 })
                    foreach (string state in new[] { "awake", "slept", "in a sleep trap", "held" })
                        foreach (int hp in new[] { 1, 500, 1_000 })
                            rows.Add(key, ac, state, hp);
            return rows;
        }
    }

    /// <summary>The creature dies and the caster gains what it had left, once, for 60 mana: at any armour, awake, asleep (the
    /// next hit's bonus armed) or held. It is an ordinary death: the kill is paid and counted once, and what the creature was
    /// handed falls where it stood. Red on the old blow for good armour (-50: 250 of 500 taken, all 500 gained).</summary>
    [Theory]
    [MemberData(nameof(Creatures))]
    public void ADrainedCreatureAlwaysDies(string key, int ac, string state, int hp)
    {
        using var p = new Scene(_fx, key);
        var mob = p.Creature(CX + 1, CY, hp, ac);
        if (state == "slept") { Assert.True(_fx.World.ApplyMobStatus(mob, Mob.SleepSlot, 60_000, hold: true, blind: false)); _fx.World.ArmDamageAmp(mob, 1.5, 60_000); }
        if (state == "in a sleep trap") mob.SleepInTrap(Environment.TickCount64 + 60_000, Environment.TickCount64, 2, 1_500);
        if (state == "held") _fx.World.HoldMob(mob, 60_000);
        _fx.World.HandItemToMob(mob, new InvItem(0, Content.ItemByKey("acorn")!.Id, 3));

        p.Cast(mob.Id);

        Assert.False(mob.Alive, $"{hp} vita, AC {ac}, {state}: {mob.Hp} left");
        Assert.Empty(_fx.World.MobsAt(p.Map, CX + 1, CY));
        Assert.Equal((hp, 60, (uint)Worth, 1, 1), (p.Gained, p.Spent, p.C.Exp, p.S.KillCount(mob.Key), p.S.TotalKills));
        Assert.Equal($"{Worth:N0} experience! | You cast {Content.SpellByKey(key)!.Name}.", p.Lines);
        var fell = Assert.Single(_fx.World.ItemsOn(p.Map));
        Assert.Equal((Content.ItemByKey("acorn")!.Id, 3, CX + 1, (int)CY), (fell.ItemId, fell.Amount, fell.X, fell.Y));
    }

    /// <summary>What is drawn is what always was: the spell's graphic over the creature, the caster, and the creature again,
    /// the caster's bar, then the creature's, empty. Green on the old verb as well.</summary>
    [Theory]
    [InlineData("drain_rogue", 1)]
    [InlineData("absorb_rogue", 84)]
    public void TheGraphicsAreAsTheyWere(string key, int anim)
    {
        using var p = new Scene(_fx, key);
        var mob = p.Creature(CX + 1, CY, 500);
        p.Cast(mob.Id);
        uint me = p.S.PlayerId;
        Assert.Equal(new[] { (mob.Id, anim), (me, anim), (mob.Id, anim) },
                     p.Out.BodiesOf(ServerOp.Effect).Select(b => (Id(b), (int)b[4])));
        var bars = p.Out.BodiesOf(ServerOp.Damage);
        Assert.Equal(new[] { me, mob.Id }, bars.Select(Id));
        Assert.Equal(0, bars[1][5]);
    }

    /// <summary>Six tiles on either axis is near enough, the corner too; seven on one is not: "Target is too far away!",
    /// free, before the poison and before the mana.</summary>
    [Theory]
    [InlineData(6, 0, true)]
    [InlineData(-6, 6, true)]
    [InlineData(6, -6, true)]
    [InlineData(7, 0, false)]
    [InlineData(0, 7, false)]
    [InlineData(-7, 1, false)]
    [InlineData(2, -7, false)]
    public void ItReachesSixTiles(int dx, int dy, bool near)
    {
        foreach (string key in Spells)
        {
            using var p = new Scene(_fx, key);
            var mob = p.Creature(CX + dx, CY + dy, 500, ac: -50);
            p.Cast(mob.Id);
            if (near) { Assert.Equal((false, 500, 60), (mob.Alive, p.Gained, p.Spent)); continue; }
            p.AssertRefused(mob, 500, TooFar);

            Assert.True(_fx.World.PoisonMob(mob, 1, 60_000, 60_000, 0, spellKey: "venom_mage"));
            p.C.Mp = 0;
            p.Cast(mob.Id);
            p.AssertRefused(mob, 500, TooFar);
        }
    }

    /// <summary>A creature with any of this server's poisons, whoever's, is refused with "It doesn't work.", free, and before
    /// the mana. Once the poison has ended it can be drained.</summary>
    [Theory]
    [InlineData("venom_mage")]                    // the mage's four, and a weapon's
    [InlineData("burn")]
    [InlineData("poison_dart_trap")]
    [InlineData("toxic_spray")]
    public void APoisonedCreatureIsRefused(string poison)
    {
        foreach (string key in Spells)
        {
            using var p = new Scene(_fx, key);
            var mob = p.Creature(CX + 1, CY, 500);
            Assert.True(_fx.World.PoisonMob(mob, 1, 60_000, 60_000, 0, spellKey: poison));
            p.Cast(mob.Id);
            p.AssertRefused(mob, 500, No);
            p.C.Mp = 59;
            p.Cast(mob.Id);
            p.AssertRefused(mob, 500, No);

            mob.PoisonUntil = 0;
            mob.ClearStatus("venoms");
            p.Cast(mob.Id);                       // short of 60 now: the lines it always had
            p.AssertRefused(mob, 500, "You do not have enough mana. | Your will is too weak.");

            using var q = new Scene(_fx, key);    // another caster: a session may act only so often in a second
            var cured = q.Creature(CX + 1, CY, 500);
            Assert.True(_fx.World.PoisonMob(cured, 1, 60_000, 60_000, 0, spellKey: poison));
            cured.PoisonUntil = 0;
            cured.ClearStatus("venoms");
            q.C.Mp = 60;
            q.Cast(cured.Id);
            Assert.Equal((false, 500, 60), (cured.Alive, q.Gained, q.Spent));
        }
    }

    /// <summary>A creature with more than 1,000 vita is refused as before, whatever its armour.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-95)]
    [InlineData(75)]
    public void AThousandVitaIsTheMost(int ac)
    {
        using var p = new Scene(_fx, "drain_rogue");
        var mob = p.Creature(CX + 1, CY, 1_001, ac);
        p.Cast(mob.Id);
        p.AssertRefused(mob, 1_001, No);
    }

    /// <summary>A mythic boss worn down that far still has its stand at a blow that would kill it, as at any other and as in
    /// RTK (<c>AI/mob_ai_mythic.lua</c> on_attacked): the first time it heals, and then may live. The caster gains the 500 the
    /// blow took either way.</summary>
    [Fact]
    public void AMythicBossKeepsItsStand()
    {
        var (boss, rule) = Content.MobBosses.First(b => b.Value.LastStandMs > 0 && b.Value.HealAmount > 1_000);
        using var p = new Scene(_fx, "drain_rogue");
        var mob = p.Creature(CX + 1, CY, 500, ac: -50, key: boss);
        p.Cast(mob.Id);
        Assert.True(mob.SecondWindUsed);
        Assert.Equal((500, 60), (p.Gained, p.Spent));
        Assert.Equal(mob.Alive ? rule.HealAmount : 0, mob.Hp);
    }

    /// <summary>Another player's blow lands between the spell's questions and its own. The caster gains what was left when
    /// theirs had landed, no more, and is paid for the kill.</summary>
    [Fact]
    public void AStrikeInBetweenIsNotGained()
    {
        using var p = new Scene(_fx, "drain_rogue");
        var mob = p.Creature(CX + 1, CY, 900);
        var ctx = p.Asked(mob);
        Assert.True(_fx.World.TryDamage(p.Map, mob, 650, out bool died, attackerId: 0));
        Assert.False(died);

        Assert.True(ctx.drain(1_000, 60));

        Assert.Equal((false, 250, 60, (uint)Worth, 1), (mob.Alive, p.Gained, p.Spent, p.C.Exp, p.S.KillCount(mob.Key)));
    }

    /// <summary>Another player kills it in between, or heals it above 1,000: the spell does nothing, is free, and the kill is
    /// not paid a second time.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AKillOrAHealInBetweenLeavesNothingToDrain(bool killed)
    {
        using var p = new Scene(_fx, "drain_rogue");
        var other = p.Join("drain_rogue", dy: 1);
        try
        {
            var mob = p.Creature(CX + 1, CY, 900);
            var ctx = p.Asked(mob);
            if (killed) other.S.Receive(SpellCastSupport.CastFrame(0, mob.Id));
            else mob.Hp = 1_001;
            int left = mob.Hp;
            p.Out.Clear();

            Assert.False(ctx.drain(1_000, 60));

            p.AssertRefused(mob, left, "");
            Assert.Equal(killed ? (1, (uint)Worth) : (0, 0u), (other.S.KillCount(mob.Key), other.C.Exp));
        }
        finally { _fx.World.LeaveMap(other.S, p.Map); }
    }

    /// <summary>Two Rogues drain the same creature while a third player strikes it, all at once: what the two gain and what
    /// the strikes took is the creature's vita, never more, and one of them killed it. True however the threads fall; the
    /// strikes take one vita each, so that they are still falling when the spells land. Red with the vita read ahead of the
    /// world lock the blow takes.</summary>
    [Fact]
    public async Task DrainedAndStruckAtOnceItsVitaIsTakenOnce()
    {
        for (int round = 0; round < 50; round++)
        {
            using var p = new Scene(_fx, "drain_rogue");       // fresh casters: a session may act only so often in a second
            var other = p.Join("drain_rogue", dy: 1);
            try
            {
                var mob = p.Creature(CX + 1, CY, 1_000);
                int struck = 0, killedByStrike = 0;
                using var go = new Barrier(3);
                await Task.WhenAll(
                    Task.Run(() => { go.SignalAndWait(); p.S.Receive(SpellCastSupport.CastFrame(0, mob.Id)); }),
                    Task.Run(() => { go.SignalAndWait(); other.S.Receive(SpellCastSupport.CastFrame(0, mob.Id)); }),
                    Task.Run(() =>
                    {
                        go.SignalAndWait();
                        while (_fx.World.TryDamage(p.Map, mob, 1, out bool died)) { struck++; if (died) killedByStrike++; }
                    }));
                int gained = (int)p.C.Hp + (int)other.C.Hp - 10_000, drains = p.S.KillCount(mob.Key) + other.S.KillCount(mob.Key);
                Assert.Equal((false, 1_000, 1), (mob.Alive, gained + struck, drains + killedByStrike));
                Assert.Equal(60u * (uint)drains, 2 * Mana - p.C.Mp - other.C.Mp);
            }
            finally { _fx.World.LeaveMap(other.S, p.Map); }
        }
    }

    // ===== helpers =======================================================================================

    private static uint Id(byte[] b) => (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);

    /// <summary>A level-99 caster with the spell in slot 0 and a tenth of their vita, alone on the field.</summary>
    private sealed class Scene : IDisposable
    {
        private readonly SessionFixture _fx;
        private uint _hp, _mp;

        public Scene(SessionFixture fx, string key)
        {
            _fx = fx;
            (S, Out, C) = Join(key);
        }

        public ushort Map => Field;
        public Session S { get; }
        public RecordingOutbound Out { get; }
        public Character C { get; }
        public int Gained => (int)C.Hp - (int)_hp;
        public int Spent => (int)_mp - (int)C.Mp;
        public string Lines => string.Join(" | ", SpellCastSupport.MiniTexts(Out));

        /// <summary>Another Rogue, one tile south of the caster.</summary>
        public (Session S, RecordingOutbound Out, Character C) Join(string key, int dy = 0) =>
            _fx.PlayerWith($"Drk{Interlocked.Increment(ref _serial)}", c =>
            {
                c.ClassName = "Rogue"; c.Level = 99; c.Totem = 4; c.Dir = 1;
                c.MaxHp = Vita; c.Hp = Vita / 10; c.MaxMp = c.Mp = Mana;
                c.MapXs = c.MapYs = 60;
                c.Spells.Add(Content.SpellByKey(key)!.Id);
            }, Map, CX, (ushort)(CY + dy));

        public Mob Creature(int x, int y, int hp, int ac = 0, string? key = null)
        {
            var mob = new Mob(_fx.World.AllocateMobId(), 1, (ushort)x, (ushort)y, "Drk creature", 100_000)
            { Key = key ?? $"drain_kills_{Interlocked.Increment(ref _serial)}", Dir = 3, Exp = Worth, Ac = ac };
            _fx.World.AddMob(Map, mob);
            mob.Hp = hp;
            return mob;
        }

        public void Cast(uint target)
        {
            Out.Clear();
            (_hp, _mp) = (C.Hp, C.Mp);
            S.Receive(SpellCastSupport.CastFrame(0, target));
        }

        /// <summary>A cast at <paramref name="mob"/> that has asked its questions and not yet struck.</summary>
        public SpellContext Asked(Mob mob)
        {
            Out.Clear();
            (_hp, _mp) = (C.Hp, C.Mp);
            var ctx = new SpellContext(S, Content.SpellById(C.Spells[0])!, mob.Id, null);
            Assert.True(ctx.hasTarget);
            Assert.False(ctx.victimHasStatus("venoms"));
            return ctx;
        }

        /// <summary>One line, and nothing spent, gained, shown or taken.</summary>
        public void AssertRefused(Mob mob, int hp, string line)
        {
            Assert.Equal((line, 0, 0, hp, 0u), (Lines, Gained, Spent, mob.Hp, C.Exp));
            Assert.Empty(Out.BodiesOf(ServerOp.Effect));
            Assert.Empty(Out.BodiesOf(ServerOp.Damage));
            Assert.Empty(Out.BodiesOf(ServerOp.Action));
        }

        public void Dispose()
        {
            _fx.World.LeaveMap(S, Map);
            _fx.World.ClearMap(Map);
            foreach (var g in _fx.World.ItemsOn(Map)) _fx.World.PickUp(Map, g.X, g.Y);
        }
    }
}
