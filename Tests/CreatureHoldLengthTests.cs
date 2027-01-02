using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// How long a hold and a base curse last, by what they land on (the project owner, 2027-01-01, as RTK). An ordinary creature used
/// to hold each for its script's figure in clock time, and nothing complained. RTK's creature timer takes 1,000 off the
/// figure every 1.5 s (<c>rtk/src/map/mob.c:479</c>, <c>:644-655</c>), so it holds them 1.5 times as long. A boss keeps its
/// cap on a hold and the clock time of a curse, and a player keeps the figure: RTK's player timer beats every second
/// (<c>rtk/src/map/pc.c:192</c>).
/// <para>Every cast is the real 0x0F frame, and an end is read, never waited for. Each of these rolls to take hold, so a fact casts
/// until one does.</para>
/// </summary>
[Collection("world")]
public sealed class CreatureHoldLengthTests
{
    private const ushort Arena = 3018;   // PvP on, no spawns
    private const int X = 16, Y = 42;

    private static readonly FieldInfo NextActionTick = Private("_nextActionTick"), ActionCount = Private("_actionCount");
    private static FieldInfo Private(string name) =>
        typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public CreatureHoldLengthTests(SessionFixture fx) => _fx = fx;

    /// <summary>Every hold and every base curse: its slot on a creature, its row's figure, and how long an ordinary creature and a
    /// boss hold it. Suppress and Deteriorate have no RTK script, so no creature timer counts theirs. Each other figure is its
    /// script's, Blind's and Static's since 2027-01-02 (the project owner, as RTK; <c>mage/blind.lua:3</c>, <c>:60</c>,
    /// <c>:117</c>, <c>:174</c>, <c>mage/static.lua:3</c>): they were 60 s and 10.</summary>
    private static readonly Dictionary<string, (string Slot, int Figure, int Ordinary, int Boss)> Lengths = new()
    {
        ["sleep_mage"]               = ("sleeps", 8_000, 12_000, 3_000),
        ["sweet_musings_mage"]       = ("sleeps", 8_000, 12_000, 3_000),
        ["essence_of_poppies_mage"]  = ("sleeps", 8_000, 12_000, 3_000),
        ["stillness_mage"]           = ("sleeps", 8_000, 12_000, 3_000),
        ["doze_mage"]                = ("sleeps", 10_000, 15_000, 3_000),
        ["voids_touch_mage"]         = ("sleeps", 10_000, 15_000, 3_000),
        ["still_ethers_mage"]        = ("sleeps", 10_000, 15_000, 3_000),
        ["still_waters_mage"]        = ("sleeps", 10_000, 15_000, 3_000),
        ["paralyze_mage"]            = ("paras", 20_000, 30_000, 2_000),
        ["spirit_leash_mage"]        = ("paras", 20_000, 30_000, 2_000),
        ["cold_binds_mage"]          = ("paras", 20_000, 30_000, 2_000),
        ["lockup_mage"]              = ("paras", 20_000, 30_000, 2_000),
        ["static_mage"]              = ("paras", 15_000, 22_500, 2_000),
        ["blind_mage"]               = ("blinds", 50_000, 75_000, 2_000),
        ["dark_veil_mage"]           = ("blinds", 50_000, 75_000, 2_000),
        ["winters_shadow_mage"]      = ("blinds", 50_000, 75_000, 2_000),
        ["ice_glare_mage"]           = ("blinds", 50_000, 75_000, 2_000),
        ["blind"]                    = ("blinds", 10_000, 15_000, 2_000),
        ["vex_mage"]                 = ("curses", 425_000, 637_500, 425_000),
        ["deaths_face_mage"]         = ("curses", 425_000, 637_500, 425_000),
        ["unnatural_selection_mage"] = ("curses", 425_000, 637_500, 425_000),
        ["flaw_mage"]                = ("curses", 425_000, 637_500, 425_000),
        ["scourge_poet"]             = ("curses", 425_000, 637_500, 425_000),
        ["damage_will_poet"]         = ("curses", 425_000, 637_500, 425_000),
        ["drop_guard_poet"]          = ("curses", 425_000, 637_500, 425_000),
        ["unalign_armor_poet"]       = ("curses", 425_000, 637_500, 425_000),
        ["pestilence_mage"]          = ("curses", 200_000, 300_000, 200_000),
        ["hindrance_mage"]           = ("curses", 6_000, 9_000, 6_000),
        ["ju_jak_curse_mage"]        = ("curses", 6_000, 9_000, 6_000),
        ["curse"]                    = ("curses", 50_000, 75_000, 50_000),
        ["chill"]                    = ("curses", 60_000, 90_000, 60_000),
        ["corrupt"]                  = ("curses", 50_000, 75_000, 50_000),
        ["taint"]                    = ("curses", 50_000, 75_000, 50_000),
        ["forsake"]                  = ("curses", 62_000, 93_000, 62_000),
        ["dishearten_poet"]          = ("disheartens", 18_000, 27_000, 18_000),
        ["dark_fear_poet"]           = ("disheartens", 18_000, 27_000, 18_000),
        ["break_will_poet"]          = ("disheartens", 18_000, 27_000, 18_000),
        ["harshen_attack_poet"]      = ("disheartens", 18_000, 27_000, 18_000),
        ["suppress_mage"]            = ("curses", 187_000, 187_000, 187_000),
        ["deteriorate_poet"]         = ("disheartens", 18_000, 18_000, 18_000),
    };

    public static TheoryData<string> Spells { get { var d = new TheoryData<string>(); foreach (string k in Lengths.Keys) d.Add(k); return d; } }

    public static TheoryData<string> OnPlayers
    {
        get
        {
            var d = new TheoryData<string>();
            foreach (var (k, v) in Lengths)
                if (v.Slot is "curses" or "disheartens" || Content.HoldHitsPlayers(Content.SpellByKey(k)!)) d.Add(k);
            return d;
        }
    }

    /// <summary>A hold or a base curse added later fails here until its length is given. (A guard on the table.)</summary>
    [Fact]
    public void EveryOneIsInTheTable() =>
        Assert.Equal(Content.SpellFx.Where(kv => kv.Value.Debuff is "sleep" or "paralyze" or "blind").Select(kv => kv.Key)
                            .Concat(Content.SpellParams.Where(kv => kv.Value.GetValueOrDefault("verb", "") is "curse" or "blind")
                                                       .Select(kv => kv.Key)).Distinct().Order(),
                     Lengths.Keys.Order());

    /// <summary>Each on an ordinary creature and on a boss: the slot, and with it all the spell does there, a hold's stillness, a blind's
    /// darkness, a curse's armour and the repeating graphic, runs to one end, which is the length above. Red on the ordinary
    /// rows with the creature timer out of <c>Session.LuaHoldTarget</c> or <c>LuaApplyCurse</c>; red on the boss rows with it
    /// given to a boss; red for the two with no script with it given to every curse.</summary>
    [Theory]
    [MemberData(nameof(Spells))]
    public void ACreatureHoldsItAsLongAsRtks(string key)
    {
        var (slot, figure, ordinary, boss) = Lengths[key];
        Assert.Equal(figure, Content.SpellParams.TryGetValue(key, out var row) && row.GetValueOrDefault("verb", "") is "curse" or "blind"
                             ? int.Parse(row!["duration"]) : Content.SpellFx[key].DurationMs);
        foreach (bool isBoss in new[] { false, true })
        {
            int length = isBoss ? boss : ordinary;
            var mob = new Mob(_fx.World.AllocateMobId(), 1, X + 1, Y, "Held", 1_000_000) { IsBoss = isBoss };
            _fx.World.AddMob(Arena, mob);
            var caster = Player(X, key);
            try
            {
                var (before, after) = Land(caster, key, mob.Id, () => _fx.World.MobHasStatus(mob, slot), () => mob.Statuses?.Clear());
                long until = 0, effect = 0, graphic = 0;
                _fx.World.UnderWorldLockForTest(() =>
                {
                    until = mob.Statuses![slot].Until;
                    effect = slot switch
                    {
                        "sleeps" or "paras" => mob.FrozenUntil,
                        "blinds" => mob.BlindUntil,
                        _ => mob.Buffs!.Single(b => b.Key == key).ExpiresAt,
                    };
                    graphic = mob.FxRepeats?.Single().Until ?? 0;
                });
                string what = $"{key} on {(isBoss ? "a boss" : "an ordinary creature")}";
                Assert.True(until >= before + length && until <= after + length, $"{what}: {until - before} ms, not {length}");
                Assert.True(effect >= before + length && effect <= after + length, $"{what}: what it does runs {effect - before} ms, not {length}");
                Assert.True(graphic == 0 || graphic == until, $"{what}: the graphic runs {graphic - before} ms, not {length}");
            }
            finally { _fx.World.LeaveMap(caster, Arena); _fx.World.DespawnMob(Arena, mob); }
        }
    }

    /// <summary>A player holds a Doze, a curse and a Dishearten for the figure itself, as they did. Red with the creature timer given
    /// to everyone.</summary>
    [Theory]
    [MemberData(nameof(OnPlayers))]
    public void APlayerHoldsItForTheFigureItself(string key)
    {
        int length = Lengths[key].Figure;
        var caster = Player(X, key);
        var target = Player(X + 1);
        try
        {
            var (before, after) = Land(caster, key, target.PlayerId, () => SpellCastSupport.BuffEntry(target, key) is not null, () => { });
            long read = Environment.TickCount64, left = SpellCastSupport.BuffEntry(target, key)!.Value.LeftMs, done = Environment.TickCount64;
            Assert.True(read + left <= after + length && done + left >= before + length, $"{key}: {left} ms left of {length}");
            Assert.Equal(Lengths[key].Slot == "sleeps", target.Asleep);
        }
        finally { _fx.World.LeaveMap(target, Arena); _fx.World.LeaveMap(caster, Arena); }
    }

    // ===== helpers =======================================================================================

    private Session Player(int x, params string[] book) =>
        _fx.PlayerWith($"HoldLength{Interlocked.Increment(ref _serial)}", c =>
        {
            c.ClassName = "Mage"; c.Level = 99; c.Dir = 1; c.Will = 99;   // Static takes hold Will times in 100
            c.MaxHp = 10_000; c.Hp = 10_000; c.MaxMp = 1_000_000; c.Mp = 1_000_000;
            c.MapXs = 100; c.MapYs = 100;
            foreach (string k in book) c.Spells.Add(Content.SpellByKey(k)!.Id);
        }, Arena, (ushort)x, Y).Item1;

    /// <summary>Casts until it lands: the clock before and after the cast that did. A cast that a stall made outlast a boss's 2 s is
    /// cast again, so its slot is read while it runs.</summary>
    private static (long Before, long After) Land(Session caster, string key, uint target, Func<bool> landed, Action clear)
    {
        for (int i = 0; i < 200; i++)
        {
            SpellCastSupport.ClearAether(caster, key);
            caster.WithState(() => { NextActionTick.SetValue(caster, 0L); ActionCount.SetValue(caster, 0); });
            long before = Environment.TickCount64;
            caster.Receive(SpellCastSupport.CastFrame(0, target));
            long after = Environment.TickCount64;
            if (landed()) return (before, after);
        }
        Assert.Fail($"{key} did not land in 200 casts");
        return default;
    }
}
