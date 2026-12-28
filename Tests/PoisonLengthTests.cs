using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// #446. A creature's poison lasts as long as RTK's: the script's <c>setDuration</c> figure as RTK's creature timer counts
/// it, 1.5 s for each 1,000 (the project owner, 2026-12-23, "As RTK, 1.5 times"). <c>mob_timer_spawns</c> runs every 50 ms
/// and <c>mob_duratimer</c> on one step of its 30 (<c>rtk/src/map/mob.c:463-514</c>, <c>:633-690</c>,
/// <c>rtk/src/map/map.c:1863</c>). The figures used to be read as clock time, so every poison but Toxic spray ran a third
/// short and nothing complained. And the poison dart trap's poison flashes on every tick (2026-12-24, "As RTK, show it").
///
/// <para>No fact waits: a poison is laid on by its real verb or its real trap, its start is read back from its first due
/// tick, and the beats then run at times the fact chooses (<c>MobAiTick.StepStatusBeats</c>'s <c>now</c>).</para>
/// </summary>
[Collection("world")]
public sealed class PoisonLengthTests
{
    // Content-free maps (no Maps.csv row, no spawns), and Duel (Maps.csv MapPvP 1, MapSpells 1): no other class uses them.
    private const ushort MobMap = 64735, TrapMap = 64736, Duel = 29200;
    private const int Gap = World.PoisonTickMs, TrapAnim = 1, LeechAnim = 84;
    private const string TrapKey = "poison_dart_trap";

    private static readonly FieldInfo PlayerUntil =
        typeof(Session).GetField("_poisonUntil", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public PoisonLengthTests(SessionFixture fx) => _fx = fx;

    /// <summary>The rule: 1.5 s for each 1,000, and a part second takes a whole beat, because <c>mob_duratimer</c> takes
    /// 1,000 at a time and ends the duration only once it is at or below 0. The last three are the figures that used this
    /// rule before, whole seconds all, and are where they were. Red with the part second dropped: 1,001, 1,501, 3,001 and
    /// 30,001 each lose a beat.</summary>
    [Theory]
    [InlineData(1_000, 1_500)]
    [InlineData(1_001, 3_000)]
    [InlineData(1_501, 3_000)]
    [InlineData(3_001, 6_000)]
    [InlineData(30_000, 45_000)]
    [InlineData(30_001, 46_500)]
    [InlineData(75_000, 112_500)]
    [InlineData(World.TripwireFigure, 55_500)]
    [InlineData(World.ToxicSprayMobFigure, 277_500)]
    [InlineData(425_000, 637_500)]
    public void RtksCreatureTimerCountsAPartSecondAsAWholeOne(int figure, int ms) =>
        Assert.Equal(ms, World.CreatureTimerMs(figure));

    /// <summary>Each poison spell's shortest and longest length on a creature and the ticks it lands, through its verb with
    /// its real row and the roll pinned to the row's own bound. The figures are RTK's: 1 + random(3000, 30000) for Venom,
    /// 1 + random(1500, 30000) for its three reskins (<c>rtklua/Accepted/Spells/mage/venom.lua:33</c> and below),
    /// random(1000, 20000) for the weapons' Venom (<c>Spells/NPCs/venom.lua:3</c>), 75,000 for Burn
    /// (<c>Spells/NPCs/burn.lua:3</c>). A length of N beats lands N - 1 ticks, none at its end. Red with the figures read
    /// as clock time: Burn 75 s and 49 ticks, the longest mage venom 30 s and 20.</summary>
    [Theory]
    [InlineData("venom_mage", 6_000, 3, 46_500, 30)]
    [InlineData("spirits_leech_mage", 3_000, 1, 46_500, 30)]
    [InlineData("snake_bite_mage", 3_000, 1, 46_500, 30)]
    [InlineData("corruption_mage", 3_000, 1, 46_500, 30)]
    [InlineData("venom", 1_500, 0, 30_000, 19)]
    [InlineData("burn", 112_500, 74, 112_500, 74)]
    public void APoisonSpellLastsRtksLengthOnACreature(string key, int shortest, int fewest, int longest, int most)
    {
        var caster = Placed(MobMap, 10);
        try
        {
            Assert.Equal((shortest, fewest), CastPinned(caster, key, "base"));
            Assert.Equal((longest, most), CastPinned(caster, key, "duration"));
        }
        finally { _fx.World.LeaveMap(caster, MobMap); }
    }

    /// <summary>The unpinned roll: a figure of the row's range, so always a whole number of beats inside the two bounds,
    /// and not the same one every time. Red with the figure read as clock time: a length is a whole number of beats once in
    /// 1,500 casts.</summary>
    [Fact]
    public void TheRollIsAFigureNotAClockTime()
    {
        var caster = Placed(MobMap, 10);
        try
        {
            var seen = new HashSet<int>();
            for (int i = 0; i < 40; i++)
            {
                int length = CastPinned(caster, "spirits_leech_mage", null).Length;
                Assert.True(length % Gap == 0 && length is >= 3_000 and <= 46_500, $"cast {i}: {length} ms");
                seen.Add(length);
            }
            Assert.True(seen.Count > 1, $"40 casts all lasted {seen.First()} ms");
        }
        finally { _fx.World.LeaveMap(caster, MobMap); }
    }

    /// <summary>A creature that steps on a poison dart trap is poisoned for RTK's 1 + random(1500, 30000) at its creature
    /// timer, and graphic 1 is drawn over it, with no sound, on the beat of every tick and on no other, until the poison
    /// ends (<c>rtklua/Accepted/NPCs/trap/rogue_traps/poison_dart_trap.lua:40</c>, <c>:52-64</c>). The slot stays free, as
    /// before. Forty traps. Red without the graphic: no flash; red with the figure read as clock time: a length that is no
    /// whole number of beats.</summary>
    [Fact]
    public void ThePoisonDartTrapFlashesOnEveryTickForRtksLength()
    {
        for (int i = 0; i < 40; i++) WithMob(TrapMap, mob =>
        {
            Spring(mob);
            long start = mob.PoisonNextTick - Gap, length = mob.PoisonUntil - start;
            Assert.True(length % Gap == 0 && length is >= 3_000 and <= 46_500, $"trap {i}: {length} ms");
            Assert.False(mob.HasStatus("venoms", start));
            Assert.Equal((length / Gap - 1, length / Gap - 1), RunOut(TrapMap, mob, start, length, (TrapAnim, 0)));
        });
    }

    /// <summary>The flash goes on over a creature the poison has brought to 1 vita, as RTK's does (it draws before it looks at
    /// the health), and no tick lands there.</summary>
    [Fact]
    public void TheTrapsFlashGoesOnAtOneVita() => WithMob(TrapMap, mob =>
    {
        Spring(mob);
        mob.Hp = 1;
        long start = mob.PoisonNextTick - Gap, length = mob.PoisonUntil - start;
        Assert.Equal((0L, length / Gap - 1), RunOut(TrapMap, mob, start, length, (TrapAnim, 0)));
    });

    /// <summary>The trap's flash plays beside another effect's, whichever came first. Beside a Spirit's Leech's, which runs on
    /// with its slot though the trap has replaced its poison (as before); a venom laid on once the trap's poison is over takes
    /// that slot, and the Leech's flash ends there. Beside a sleep's; a hit that wakes the sleeper stops the sleep's graphic
    /// and leaves the trap's. Red with one graphic to a creature: only the latest is there; red with the slot's old flash
    /// left running: the Leech's beside the venom's.</summary>
    [Fact]
    public void TheTrapsFlashPlaysBesideTheOthers()
    {
        WithMob(TrapMap, mob =>
        {
            Assert.True(_fx.World.PoisonMob(mob, 1_000, 300_000, 300_000, ownerId: 0, fxAnim: LeechAnim, spellKey: "spirits_leech_mage"));
            long leech = mob.PoisonUntil;
            Spring(mob);
            Assert.Equal(new[] { (LeechAnim, "spirits_leech_mage", leech), (TrapAnim, TrapKey, mob.PoisonUntil) }, Running(mob));
            mob.PoisonUntil = 1;   // the trap's poison is over
            Assert.True(_fx.World.PoisonMob(mob, 1_000, 30_000, 30_000, ownerId: 0, fxAnim: TrapAnim, spellKey: "venom_mage"));
            Assert.Null(mob.FxRepeatOf("spirits_leech_mage"));
            Assert.Equal(mob.PoisonUntil, mob.FxRepeatOf("venom_mage")!.Until);
        });
        WithMob(TrapMap, mob =>
        {
            Sleep(mob);
            Spring(mob);
            Assert.Equal(new[] { (2, "sleep_mage", mob.FrozenUntil), (TrapAnim, TrapKey, mob.PoisonUntil) }, Running(mob));
            mob.Wake(Environment.TickCount64);
            Assert.Equal(new[] { (TrapAnim, TrapKey, mob.PoisonUntil) }, Running(mob));
        });
        WithMob(TrapMap, mob =>
        {
            Spring(mob);
            long until = mob.PoisonUntil;
            Sleep(mob);
            Assert.Equal(until, mob.PoisonUntil);
            Assert.Equal(new[] { (TrapAnim, TrapKey, until), (2, "sleep_mage", mob.FrozenUntil) }, Running(mob));
        });
    }

    /// <summary>Every repeating graphic the creature carries, in the order it draws them.</summary>
    private static (int Anim, string Key, long Until)[] Running(Mob mob) =>
        mob.FxRepeats!.Where(f => f.Until != 0).Select(f => (f.Anim, f.Key, f.Until)).ToArray();

    /// <summary>The control: the same six spells hold a player for 160 s of clock time, as before. Green on the base too; red
    /// with the creature timer put on the player's length.</summary>
    [Theory]
    [InlineData("venom_mage")]
    [InlineData("spirits_leech_mage")]
    [InlineData("snake_bite_mage")]
    [InlineData("corruption_mage")]
    [InlineData("venom")]
    [InlineData("burn")]
    public void APlayersVenomKeepsItsLength(string key)
    {
        var caster = Placed(Duel, 10);
        var target = Placed(Duel, 11);
        try
        {
            long before = Environment.TickCount64;
            Assert.True(Run(caster, key, target.PlayerId, null));
            long after = Environment.TickCount64, until = 0;
            target.WithState(() => until = (long)PlayerUntil.GetValue(target)!);
            Assert.InRange(until, before + 160_000, after + 160_000);
        }
        finally { _fx.World.LeaveMap(target, Duel); _fx.World.LeaveMap(caster, Duel); }
    }

    // ===== helpers =======================================================================================

    /// <summary>Cast <paramref name="key"/> at a fresh creature, with the roll pinned to the row's <paramref name="bound"/>
    /// (null: the row as it is), and run the poison out: its length and the ticks it landed.</summary>
    private (int Length, int Ticks) CastPinned(Session caster, string key, string? bound)
    {
        (int, int) r = default;
        var mob = new Mob(_fx.World.AllocateMobId(), 1, 11, 10, "Venomed", 1_000_000);
        _fx.World.AddMob(MobMap, mob);
        try
        {
            Assert.True(Run(caster, key, mob.Id, bound));
            _fx.World.UnderWorldLockForTest(() =>
            {
                long start = mob.PoisonNextTick - Gap, length = mob.PoisonUntil - start;
                r = ((int)length, (int)RunOut(MobMap, mob, start, length, null).Ticks);
            });
        }
        finally { _fx.World.DespawnMob(MobMap, mob); }
        return r;
    }

    /// <summary>The verb as a cast runs it (<c>ApplyCast</c>'s <c>SpellScript.Run</c>, in the caster's monitor), with the
    /// spell's real row.</summary>
    private static bool Run(Session caster, string key, uint target, string? bound)
    {
        var sp = Content.SpellByKey(key)!;
        var real = Content.SpellParams[key];
        var row = new Dictionary<string, string>(real);
        if (bound is not null) row["base"] = row["duration"] = real[bound];
        return caster.WithState(() => SpellScript.Run(real["verb"], new SpellContext(caster, sp, target, null), row)) == true;
    }

    /// <summary>Run the creature's beats, 333 ms apart, from the poison's start to well past its end. The ticks and flashes
    /// it gave; each flash is <paramref name="flash"/> when that is given, and on the beat of a tick unless none can land
    /// (1 vita).</summary>
    private (long Ticks, long Flashes) RunOut(ushort map, Mob mob, long start, long length, (int Anim, int Sound)? flash)
    {
        var ctx = _fx.World.MobTickContextForTest(map);
        bool bled = mob.Hp > 1;
        for (long t = 101; t <= length + 5 * Gap; t += 333)
        {
            World.MobAiTick.StepStatusBeats(ctx, mob, start + t);
            if (flash is not null && bled) Assert.Equal(ctx.TrapDamage.Count, ctx.FxRepeats.Count);
        }
        if (flash is { } f) Assert.All(ctx.FxRepeats, x => Assert.Equal(f, (x.anim, x.sound)));
        return (ctx.TrapDamage.Count, ctx.FxRepeats.Count);
    }

    /// <summary>Put a poison dart trap on the tile east of the creature and step it on.</summary>
    private void Spring(Mob mob)
    {
        ushort x = (ushort)(mob.X + 1), y = mob.Y;
        _fx.World.PlaceTrap(TrapMap, x, y, "poison", 77, Environment.TickCount64 + 20_000);
        Assert.True(World.MobMovement.StepToForTest(_fx.World.MobTickContextForTest(TrapMap), mob, x, y, 1));
        Assert.Equal(77u, mob.PoisonOwnerId);
    }

    private void Sleep(Mob mob) =>
        Assert.True(_fx.World.ApplyMobStatus(mob, Mob.SleepSlot, 300_000, hold: true, blind: false,
                                             fxAnim: 2, fxSound: 0, fxEveryMs: Gap, spellKey: "sleep_mage"));

    private void WithMob(ushort map, Action<Mob> body)
    {
        var mob = new Mob(_fx.World.AllocateMobId(), 1, 5, 5, "Poisoned", 1_000_000);
        _fx.World.AddMob(map, mob);
        try { _fx.World.UnderWorldLockForTest(() => body(mob)); }
        finally { _fx.World.DespawnMob(map, mob); }
    }

    private Session Placed(ushort map, ushort x) =>
        _fx.PlayerWith($"PoisonLen{Interlocked.Increment(ref _serial)}", c =>
        {
            c.MaxHp = 10_000; c.Hp = 10_000; c.MaxMp = 50_000; c.Mp = 50_000; c.Level = 99; c.Dir = 1;
            if (Content.Maps.TryGetValue(map, out var m)) { c.MapXs = m.Xs; c.MapYs = m.Ys; }
            else { c.MapXs = 100; c.MapYs = 100; }
        }, map, x, 10).session;
}
