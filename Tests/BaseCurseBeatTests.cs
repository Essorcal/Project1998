using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A base curse (<c>verbs.curse</c> in <c>game-data/spell_verbs.lua</c>) on a creature redraws its script's
/// <c>while_cast</c> graphic over the creature once a creature-timer beat for as long as the curse holds, as RTK (#447;
/// the project owner, 2026-12-18, "as RTK: a base curse redraws graphic 34 over a cursed creature on each beat"). Before,
/// a cursed creature showed only the one cast graphic: <c>Session.LuaApplyCurse</c> handed <c>World.ApplyMobStatus</c> no
/// beat, so <c>Mob.SetFxRepeat</c> was never called.
///
/// <para>The graphic is each spell's own, read from its own script under
/// <c>RTK-Server/rtklua/Accepted/Spells/</c>: every key below that draws 34 has a <c>while_cast</c> of
/// <c>block:sendAnimation(34, 0)</c>; the Dishearten family's script (<c>poet/dishearten.lua</c>) has no
/// <c>while_cast</c>, so it draws none. The beat is RTK's creature timer: <c>mob_timer_spawns</c> runs every 50 ms
/// (<c>rtk/src/map/map.c:1863</c>) and runs <c>mob_duratimer</c>, which calls the <c>while_cast</c>, on one step of its 30
/// (<c>rtk/src/map/mob.c:644-655</c>, <c>:685-686</c>, <c>:488-492</c>): every 1.5 s, the subpath curses' beat.</para>
///
/// <para>Every cast is the real 0x0F frame through <c>Session.Receive</c>, by a fresh level-99 caster facing east at a
/// creature on the faced tile, aimed by its id. A curse rolls to take hold (75 to 85 %), so fresh casters at fresh
/// creatures until one does, at most 30. Content-free maps 63960-63962.</para>
/// </summary>
[Collection("world")]
public sealed class BaseCurseBeatTests
{
    private const ushort BeatMap = 63960, ShrugMap = 63961, StandMap = 63962;
    private const int BeatMs = 1500, ShrugAnim = 10, BaseAc = 10;

    private readonly SessionFixture _fx;
    private static int _serial;

    public BaseCurseBeatTests(SessionFixture fx) => _fx = fx;

    /// <summary>Each base curse's graphic, by its own RTK script (path under <c>rtklua/Accepted/Spells/</c> and the
    /// lines of its <c>while_cast</c>); 0 where the script has none.</summary>
    private static readonly Dictionary<string, (int Anim, string Rtk)> Beat = new()
    {
        ["pestilence_mage"]          = (34, "mage/pestilence.lua:51-53 (no condition)"),
        ["hindrance_mage"]           = (34, "mage/hindrance.lua:51-57"),
        ["ju_jak_curse_mage"]        = (34, "mage/ju_jak_curse.lua:51-57"),
        ["vex_mage"]                 = (34, "mage/vex.lua:51-57"),
        ["deaths_face_mage"]         = (34, "mage/vex.lua:128-134"),
        ["unnatural_selection_mage"] = (34, "mage/vex.lua:205-211"),
        ["flaw_mage"]                = (34, "mage/vex.lua:282-288"),
        ["scourge_poet"]             = (34, "poet/scourge.lua:55-61"),
        ["damage_will_poet"]         = (34, "poet/scourge.lua:136-142"),
        ["drop_guard_poet"]          = (34, "poet/scourge.lua:217-223"),
        ["unalign_armor_poet"]       = (34, "poet/scourge.lua:298-304"),
        ["curse"]                    = (34, "NPCs/curse.lua:55-61"),
        ["chill"]                    = (34, "NPCs/chill.lua:57-63"),
        ["corrupt"]                  = (34, "NPCs/corrupt.lua:55-61"),
        ["taint"]                    = (34, "NPCs/taint.lua:55-61"),
        ["forsake"]                  = (34, "NPCs/forsake.lua:55-61"),
        ["dishearten_poet"]          = (0, "poet/dishearten.lua:1-70, no while_cast"),
        ["dark_fear_poet"]           = (0, "poet/dishearten.lua:72-136, no while_cast"),
        ["break_will_poet"]          = (0, "poet/dishearten.lua:138-202, no while_cast"),
        ["harshen_attack_poet"]      = (0, "poet/dishearten.lua:204-268, no while_cast"),
    };

    /// <summary>The base curses with no RTK script at all (no table of that name anywhere under <c>rtklua/</c>): not
    /// decided here, left for the project owner, so they stay as they were.</summary>
    private static readonly HashSet<string> NoScript = new() { "suppress_mage", "deteriorate_poet" };

    public static IEnumerable<object[]> BeatKeys() => Beat.Keys.Select(k => new object[] { k });

    /// <summary>Every spell <c>game-data/SpellParams.csv</c> binds to <c>verbs.curse</c> is read here: either its script's
    /// graphic is in <see cref="Beat"/> or it is one of the two with no script. A curse bound later and never read
    /// fails here. (A guard on the table, not on the change: red by dropping a row from <see cref="Beat"/>.)</summary>
    [Fact]
    public void EveryBaseCurseIsReadFromItsScript()
    {
        var bound = Content.SpellParams.Where(kv => kv.Value.TryGetValue("verb", out var v) && v == "curse")
                                       .Select(kv => kv.Key).OrderBy(k => k).ToList();
        var read = Beat.Keys.Concat(NoScript).OrderBy(k => k).ToList();
        Assert.Equal(read, bound);
    }

    /// <summary>The cast lands its curse on a creature, and the creature then carries its script's graphic every 1.5 s
    /// under the curse's own key, ending at the very millisecond its slot does (one <c>until</c> for both); the tick then
    /// queues that graphic over it at the beat. A spell whose script draws none carries none. Red with the beat taken out
    /// of <c>verbs.curse</c> (or <c>LuaApplyCurse</c>): no repeating graphic on any of the sixteen.</summary>
    [Theory]
    [MemberData(nameof(BeatKeys))]
    public void ABaseCurseRedrawsItsScriptsGraphicOnACreature(string key)
    {
        var (anim, rtk) = Beat[key];
        var (mob, caster) = Land(key, BeatMap, 10 + Interlocked.Increment(ref _serial) % 30 * 3);
        try
        {
            string slot = Slot(key);
            long slotUntil = 0, fxUntil = 0;
            int fxAnim = 0, fxEvery = 0;
            string fxKey = "";
            bool queued = false;
            _fx.World.UnderWorldLockForTest(() =>
            {
                slotUntil = mob.Statuses![slot].Until;
                if (mob.FxRepeats?.Single() is { } fx)
                {
                    fxUntil = fx.Until; fxAnim = fx.Anim; fxEvery = fx.EveryMs; fxKey = fx.Key;
                    fx.Next = 0;   // the beat is due now
                }
                var ctx = _fx.World.MobTickContextForTest(BeatMap);
                World.MobAiTick.Step(ctx, mob);
                queued = ctx.FxRepeats.Any(f => f.id == mob.Id && f.anim == 34);
            });
            string seen = $"{key} ({rtk}): slot until {slotUntil}, beat until {fxUntil}, {fxAnim}/{fxEvery} '{fxKey}', queued {queued}";
            if (anim > 0)
                Assert.True(fxUntil == slotUntil && fxAnim == anim && fxEvery == BeatMs && fxKey == key && queued, seen);
            else
                Assert.True(fxUntil == 0 && !queued, seen);
        }
        finally { Remove(BeatMap, mob); _fx.World.LeaveMap(caster, BeatMap); }
    }

    /// <summary>A mythic boss's curse shrug ends a real base curse's beat with its slot and armour (<c>Mob.EndStatus</c>
    /// under the curse's key; RTK <c>mob:setDuration(curses[i], 0)</c>, <c>rtklua/Accepted/AI/mob_ai_mythic.lua</c>). Vex
    /// (the minor curses) and Scourge (the curses). Red with the beat taken out: no beat before the shrug.</summary>
    [Theory]
    [InlineData("vex_mage", 30)]
    [InlineData("scourge_poet", 50)]
    public void TheShrugEndsABaseCursesBeat(string key, int armour)
    {
        var (boss, caster) = Land(key, ShrugMap, 10 + Interlocked.Increment(ref _serial) % 30 * 3, BossKey);
        try
        {
            var before = Read(boss);
            int beats = -1;
            bool flash = false;
            for (int beat = 1; beat <= 200 && beats < 0; beat++)
            {
                bool cursed = true;
                _fx.World.UnderWorldLockForTest(() =>
                {
                    boss.CurseShrugAt = 0;
                    var ctx = _fx.World.MobTickContextForTest(ShrugMap);
                    World.MobAiTick.Step(ctx, boss);
                    flash |= ctx.FxRepeats.Any(f => f.id == boss.Id && f.anim == ShrugAnim);
                    cursed = boss.HasStatus("curses", Environment.TickCount64);
                });
                if (!cursed) beats = beat;
            }
            var after = Read(boss);
            Assert.True(before.FxKey == key && before.FxLeft > 0 && before.Ac == BaseAc + armour
                        && beats > 0 && flash && after.FxLeft == 0 && after.Ac == BaseAc,
                        $"{key}: before beat '{before.FxKey}' {before.FxLeft} ms, ac {before.Ac}; shrug after {beats} beats, " +
                        $"flash {flash}; after beat {after.FxLeft} ms, ac {after.Ac}");
        }
        finally { Remove(ShrugMap, boss); _fx.World.LeaveMap(caster, ShrugMap); }
    }

    /// <summary>Last Stand (the first lethal blow of a mythic boss's life) ends a real base curse's beat with it (RTK
    /// <c>mob:removeDuras(curses)</c>, <c>rtklua/Accepted/Spells/NPCs/last_stand.lua</c>). Red with the beat taken out: no
    /// beat before the blow.</summary>
    [Fact]
    public void LastStandEndsABaseCursesBeat()
    {
        var (boss, caster) = Land("scourge_poet", StandMap, 10, BossKey, hp: 100_000);
        try
        {
            var before = Read(boss);
            Assert.True(_fx.World.TryDamage(StandMap, boss, 100_000, out _));
            var after = Read(boss);
            Assert.True(before.FxKey == "scourge_poet" && before.FxLeft > 0 && boss.SecondWindUsed && after.FxLeft == 0
                        && after.Ac == BaseAc,
                        $"before beat '{before.FxKey}' {before.FxLeft} ms; last stand {boss.SecondWindUsed}; after beat " +
                        $"{after.FxLeft} ms, ac {after.Ac}");
        }
        finally { Remove(StandMap, boss); _fx.World.LeaveMap(caster, StandMap); }
    }

    /// <summary>A mythic boss that both shrugs and has a Last Stand, read off MobBosses.csv (as BossCurseShrugTests).</summary>
    private static string BossKey => Content.MobBosses.Values.First(b => b.HealAmount > 0 && b.LastStandMs > 0).MobKey;

    /// <summary>The creature slot a curse fills: the minor curses share the curses slot on a creature.</summary>
    private static string Slot(string key)
    {
        string cat = Content.SpellParams[key]["category"];
        return cat == "minorcurses" ? "curses" : cat;
    }

    /// <summary>Cast <paramref name="key"/> for real at a fresh creature east of a fresh caster until it takes hold.</summary>
    private (Mob mob, Session caster) Land(string key, ushort map, int x, string mobKey = "", int hp = 1_000_000)
    {
        var sp = Content.SpellByKey(key);
        Assert.NotNull(sp);
        string slot = Slot(key);
        for (int i = 0; i < 30; i++)
        {
            var mob = new Mob(_fx.World.AllocateMobId(), 1, (ushort)(x + 1), 10, $"Beat target {Interlocked.Increment(ref _serial)}", hp)
            {
                Key = mobKey,
                Ac = BaseAc,
            };
            _fx.World.AddMob(map, mob);
            var made = _fx.PlayerWith(Letters("Beater"), ch =>
            {
                ch.ClassName = "Mage";
                ch.Level = 99;
                ch.MaxHp = 10_000; ch.Hp = 10_000;
                ch.MaxMp = 400_000; ch.Mp = 400_000;
                ch.Dir = 1;
                ch.MapXs = 100; ch.MapYs = 100;
                ch.Spells.Add(sp!.Id);
            }, map, (ushort)x, 10);
            made.session.Receive(SpellCastSupport.CastFrame(0, mob.Id));
            if (_fx.World.MobStatusKey(mob, slot) == key) return (mob, made.session);
            Remove(map, mob);
            _fx.World.LeaveMap(made.session, map);
        }
        Assert.Fail($"{key} took hold on no creature in 30 casts");
        return default;
    }

    private (int Ac, long FxLeft, string FxKey) Read(Mob mob)
    {
        (int, long, string) r = default;
        _fx.World.UnderWorldLockForTest(() =>
        {
            long now = Environment.TickCount64;
            var fx = mob.FxRepeats?.SingleOrDefault(f => f.Until != 0);
            r = (mob.Ac, fx is null ? 0 : Math.Max(0, fx.Until - now), fx?.Key ?? "");
        });
        return r;
    }

    private void Remove(ushort map, Mob mob)
    {
        if (mob.Alive) _fx.World.DespawnMob(map, mob);
    }

    private static string Letters(string stem)
    {
        int n = Interlocked.Increment(ref _serial);
        var sb = new StringBuilder(stem);
        do { sb.Append((char)('a' + n % 26)); n /= 26; } while (n > 0);
        return sb.ToString();
    }
}
