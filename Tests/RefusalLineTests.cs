using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// What a caster reads when a curse or a poison is refused because one is already there (the project owner, 2026-12-29,
/// "RTK's lines"): a curse says "Another spell of this type is in effect.", a poison "Another spell of this type is already
/// cast.", whichever spell holds the slot and whoever cast it. Both used to say "You already cast that spell." when the slot
/// held the same spell, so a second player's Vex told them they had cast it, and nothing complained. The Dishearten family
/// did the same until the project owner's later answer that day ("As RTK"): "Another spell of that type is already in
/// effect.", over a Dishearten or a Bolster, the same spell or not and whoever cast it. A refused Bolster says that line too
/// (his answer after it, "Build all three", as RTK); it is a ward, so it is in a table of its own.
///
/// <para>So do Harden Armor, Valor, Sanctuary, the rogue's Might and their kin and Tiger's might, by his later answer again ("as RTK"),
/// and a Sleep or a Doze says "This spell is already in effect." (<see cref="OneLine"/>). By his answer of 2026-12-31
/// ("Refusals") 38 more say RTK's line: a Blind, a Paralyze and Static (<see cref="Holds"/>), the furies
/// (<see cref="EveryFuryIsRefusedInOneLine"/>) and Second Sight (<see cref="EverySecondSightIsRefusedInItsOwnName"/>). The
/// spells his answers do not name keep the two lines of before (<see cref="TheOthersStillTellTheirOwnSpellFromAnother"/>).</para>
///
/// <para>RTK's lines were read spell by spell (<see cref="Refusals"/>; paths under <c>rtklua/Accepted/Spells/</c>). Hindrance
/// and Ju Jak Curse word theirs "Another spell of that type is already in effect."; the project owner's words cover every
/// curse, so they say what the others do. The Dishearten family runs the same verb in a slot of its own, with its own script's line.</para>
///
/// <para>A refused cast here is the real 0x0F frame through <c>Session.Receive</c>, at a creature or at a player on the Savage
/// Arena (3018, a PvP map with no spawns), and the verb refuses before its take-hold roll, so none is a matter of luck. The
/// one exception is <see cref="ASlotFilledMeanwhileIsRefusedInTheSameLine"/>, which calls the curse's write itself, the step
/// after the roll; <c>CurseSlotAndArmourTests</c> reaches that refusal through a real cast. Nothing waits, and whatever holds a
/// slot runs for ten minutes or more, so a stalled machine cannot outlast it.</para>
/// </summary>
[Collection("world")]
public sealed class RefusalLineTests
{
    private const ushort Arena = 3018;
    private const int X = 16, Y = 16, TenMinutes = 600_000;
    private const uint Mana = 50_000;
    private const string CurseLine = "Another spell of this type is in effect.",
                         PoisonLine = "Another spell of this type is already cast.",
                         DisheartenLine = "Another spell of that type is already in effect.",
                         Protected = "The target is already protected.",
                         SleepLine = "This spell is already in effect.",
                         SameSpell = "You already cast that spell.",
                         StaticLine = "A more powerful spell is in effect.",
                         FuryLine = "This spell is already active.";

    private static readonly FieldInfo NextActionTick =
        typeof(Session).GetField("_nextActionTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo ActionCount =
        typeof(Session).GetField("_actionCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo CharField =
        typeof(Session).GetField("_char", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo Buffs =
        typeof(Session).GetField("_buffs", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo PoisonUntil =
        typeof(Session).GetField("_poisonUntil", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo PublishBuffs =
        typeof(Session).GetMethod("PublishBuffTotals", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public RefusalLineTests(SessionFixture fx) => _fx = fx;

    /// <summary>Every spell bound to <c>verbs.curse</c> or <c>verbs.venom</c>: another spell of its slot, the line it says when
    /// it is in its own way, the line it says when the other one is, and where its RTK script refuses.</summary>
    private static readonly Dictionary<string, (string Other, string Own, string Others, string Rtk)> Refusals = new()
    {
        ["pestilence_mage"]          = ("vex_mage", CurseLine, CurseLine, "mage/pestilence.lua:25-26"),
        ["hindrance_mage"]           = ("vex_mage", CurseLine, CurseLine, "mage/hindrance.lua:20-21, other words"),
        ["ju_jak_curse_mage"]        = ("vex_mage", CurseLine, CurseLine, "mage/ju_jak_curse.lua:20-21, other words"),
        ["vex_mage"]                 = ("scourge_poet", CurseLine, CurseLine, "mage/vex.lua:25-26"),
        ["deaths_face_mage"]         = ("scourge_poet", CurseLine, CurseLine, "mage/vex.lua:102-103"),
        ["unnatural_selection_mage"] = ("scourge_poet", CurseLine, CurseLine, "mage/vex.lua:179-180"),
        ["flaw_mage"]                = ("scourge_poet", CurseLine, CurseLine, "mage/vex.lua:256-257"),
        ["scourge_poet"]             = ("vex_mage", CurseLine, CurseLine, "poet/scourge.lua:25-26"),
        ["damage_will_poet"]         = ("vex_mage", CurseLine, CurseLine, "poet/scourge.lua:106-107"),
        ["drop_guard_poet"]          = ("vex_mage", CurseLine, CurseLine, "poet/scourge.lua:187-188"),
        ["unalign_armor_poet"]       = ("vex_mage", CurseLine, CurseLine, "poet/scourge.lua:268-269"),
        ["curse"]                    = ("vex_mage", CurseLine, CurseLine, "NPCs/curse.lua:25-26"),
        ["chill"]                    = ("vex_mage", CurseLine, CurseLine, "NPCs/chill.lua:25-26"),
        ["corrupt"]                  = ("vex_mage", CurseLine, CurseLine, "NPCs/corrupt.lua:25-26"),
        ["taint"]                    = ("vex_mage", CurseLine, CurseLine, "NPCs/taint.lua:25-26"),
        ["forsake"]                  = ("vex_mage", CurseLine, CurseLine, "NPCs/forsake.lua:25-26"),
        ["suppress_mage"]            = ("vex_mage", CurseLine, CurseLine, "no RTK script"),
        ["venom_mage"]               = ("burn", PoisonLine, PoisonLine, "mage/venom.lua:21-22"),
        ["spirits_leech_mage"]       = ("burn", PoisonLine, PoisonLine, "mage/venom.lua:107-108"),
        ["snake_bite_mage"]          = ("burn", PoisonLine, PoisonLine, "mage/venom.lua:189-190"),
        ["corruption_mage"]          = ("burn", PoisonLine, PoisonLine, "mage/venom.lua:268-269"),
        ["venom"]                    = ("burn", PoisonLine, PoisonLine, "NPCs/venom.lua:17-18, :25-26"),
        ["burn"]                     = ("venom", PoisonLine, PoisonLine, "NPCs/burn.lua:13-14, :21-22"),
        ["dishearten_poet"]          = ("dark_fear_poet", DisheartenLine, DisheartenLine, "poet/dishearten.lua:24-32"),
        ["dark_fear_poet"]           = ("dishearten_poet", DisheartenLine, DisheartenLine, "poet/dishearten.lua:90-98"),
        ["break_will_poet"]          = ("dishearten_poet", DisheartenLine, DisheartenLine, "poet/dishearten.lua:156-164"),
        ["harshen_attack_poet"]      = ("dishearten_poet", DisheartenLine, DisheartenLine, "poet/dishearten.lua:222-230"),
        ["deteriorate_poet"]         = ("dishearten_poet", DisheartenLine, DisheartenLine, "no RTK script"),
    };

    public static TheoryData<string, bool> Spells
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (string key in Refusals.Keys) { data.Add(key, false); data.Add(key, true); }
            return data;
        }
    }

    /// <summary>A spell bound to either verb later, and never read, fails here. (A guard on the table: red by dropping a row
    /// from <see cref="Refusals"/>.)</summary>
    [Fact]
    public void EveryCurseAndPoisonIsInTheTable() =>
        Assert.Equal(Content.SpellParams.Where(kv => kv.Value.GetValueOrDefault("verb", "") is "curse" or "venom")
                                        .Select(kv => kv.Key).Order(), Refusals.Keys.Order());

    /// <summary>Player A's spell takes hold. A casts it again, and player B casts the same one: each reads RTK's one line, pays
    /// nothing, and the target carries exactly what it carried. Red with any of the three families telling the same spell from another:
    /// "You already cast that spell." to both.</summary>
    [Theory]
    [InlineData("vex_mage", false, CurseLine)]
    [InlineData("vex_mage", true, CurseLine)]
    [InlineData("dishearten_poet", false, DisheartenLine)]
    [InlineData("dishearten_poet", true, DisheartenLine)]
    [InlineData("venom_mage", false, PoisonLine)]
    [InlineData("venom_mage", true, PoisonLine)]
    [InlineData("harden_armor_mage", true, DisheartenLine)]
    [InlineData("valor_poet", true, DisheartenLine)]
    public void TheSameSpellIsRefusedAlikeForItsCasterAndForAnother(string key, bool atPlayer, string line) =>
        Scene(key, atPlayer, (caster, target) =>
        {
            for (int i = 0; ; i++)   // Vex and Dishearten roll to take hold, 85 and 80 % a cast
            {
                Assert.True(i < 40, $"{key} lost its roll 40 times");
                if (!Cast(caster, target.Id).Lines.Contains("Something went wrong.")) break;
            }
            target.Lengthen();   // a Venom can roll 6 s on a creature
            string held = target.State();
            Assert.Contains(key, held);

            var again = Cast(caster, target.Id);
            var (other, otherOut, oc) = Player("Second", X, Y + 1, key);
            try
            {
                var second = Cast((other, otherOut, oc), target.Id);
                Assert.Equal((line, 0), (string.Join(" | ", again.Lines), again.Spent));
                Assert.Equal((line, 0), (string.Join(" | ", second.Lines), second.Spent));
                Assert.Equal(held, target.State());
            }
            finally { _fx.World.LeaveMap(other, Arena); }
        });

    /// <summary>Each spell over itself, over another of its slot, for a Dishearten over a Bolster and, for a curse, over a
    /// protection: the line, for free, and the target as it was. Red with the same spell told from another ("You already cast
    /// that spell."), and for a poison or a Dishearten with the curses' line.</summary>
    [Theory]
    [MemberData(nameof(Spells))]
    public void EveryCurseAndPoisonIsRefusedInItsOwnLine(string key, bool atPlayer)
    {
        var (other, own, others, rtk) = Refusals[key];
        foreach (var (holder, line) in new[] { (key, own), (other, others), ("bolster_poet", DisheartenLine), ("hoche_warrior", Protected) })
        {
            if (holder == "bolster_poet" && own != DisheartenLine) continue;   // a Bolster stops only a Dishearten
            if (line == Protected && own == PoisonLine) continue;   // a protection stops no poison
            Scene(key, atPlayer, (caster, target) =>
            {
                Assert.True(target.Put(holder), $"{holder} did not land");
                string held = target.State();
                var cast = Cast(caster, target.Id);
                Assert.True(string.Join(" | ", cast.Lines) == line && cast.Spent == 0 && target.State() == held,
                            $"{key} ({rtk}) under {holder}: [{string.Join(" | ", cast.Lines)}], spent {cast.Spent}, " +
                            $"[{held}] then [{target.State()}]");
            });
        }
    }

    /// <summary>A poison no player's spell laid refuses a venom with the same line: a poison dart trap's or a Toxic spray's on a
    /// creature, a Toxic spray's or a creature's own on a player. Red with the curses' line.</summary>
    [Theory]
    [InlineData("poison", false)]
    [InlineData(World.ToxicSprayTrap, false)]
    [InlineData(World.ToxicSprayTrap, true)]
    [InlineData("a creature's", true)]
    public void AVenomOverAnotherSourcesPoisonIsRefusedAlike(string source, bool atPlayer) =>
        Scene("venom_mage", atPlayer, (caster, target) =>
        {
            if (target.Mob is { } mob)
            {
                _fx.World.PlaceTrap(Arena, (ushort)(mob.X + 1), mob.Y, source, 77, Environment.TickCount64 + TenMinutes);
                _fx.World.UnderWorldLockForTest(() =>
                    Assert.True(World.MobMovement.StepToForTest(_fx.World.MobTickContextForTest(Arena), mob, mob.X + 1, mob.Y, 1)));
            }
            else if (source == World.ToxicSprayTrap) target.Pc!.SpringSpyTrap(World.ToxicSprayTrap, 77);
            else
                target.Pc!.ApplyMobSpell(new Mob(_fx.World.AllocateMobId(), 1, X, Y - 1, "Viper", 10), new Content.MobSpellDef(
                    MobKey: "refusal_viper", Name: "venom", Effect: "poison", Chance: 1, EveryMs: 0, Range: 1, Amount: 1,
                    Stat: "", Category: "venoms", DurationMs: TenMinutes, Anim: 0, Sound: 0, Say: "", PerTick: 1,
                    TickMinMs: 1000, TickMaxMs: 1000));
            target.Lengthen();   // a dart's can be 3 s, a Toxic spray's on a player is 40 s
            string held = target.State();
            Assert.Contains("venoms", held);

            var cast = Cast(caster, target.Id);
            Assert.Equal((PoisonLine, 0), (string.Join(" | ", cast.Lines), cast.Spent));
            Assert.Equal(held, target.State());
        });

    /// <summary>The second route: the slot fills after the verb has looked at it, so the refusal is the curse's own write
    /// (<c>Session.LuaApplyCurse</c>, which only a creature's slot can refuse). The same line as the verb's. Red for a
    /// spell under itself with the slot's spell compared there; red for Dishearten with the curses' line for every slot.</summary>
    [Theory]
    [InlineData("vex_mage", "vex_mage", CurseLine)]
    [InlineData("vex_mage", "scourge_poet", CurseLine)]
    [InlineData("dishearten_poet", "dishearten_poet", DisheartenLine)]
    [InlineData("dishearten_poet", "dark_fear_poet", DisheartenLine)]
    public void ASlotFilledMeanwhileIsRefusedInTheSameLine(string key, string rival, string line) =>
        Scene(key, false, (caster, target) =>
        {
            Assert.True(target.Put(rival));
            string held = target.State();
            var ctx = new SpellContext(caster.S, Content.SpellByKey(key)!, target.Id, null);
            caster.Out.Clear();
            caster.S.WithState(() => ctx.applyCurse(Content.SpellParams[key]["category"], "armor", 6, 18_000));
            Assert.Equal(line, string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out)));
            Assert.Equal(held, target.State());
        });

    /// <summary>The eight Bolsters, and where each RTK script refuses, over a Dishearten and over a Bolster.</summary>
    private static readonly Dictionary<string, string> Bolsters = new()
    {
        ["bolster_poet"]           = "poet/bolster.lua:20-27",
        ["dark_armor_poet"]        = "poet/bolster.lua:77-84",
        ["life_armor_poet"]        = "poet/bolster.lua:134-141",
        ["armor_of_elements_poet"] = "poet/bolster.lua:191-198",
        ["ensure_poet"]            = "no RTK script",
        ["spirit_shield_poet"]     = "no RTK script",
        ["soul_guard_poet"]        = "no RTK script",
        ["rock_blessing_poet"]     = "no RTK script",
    };

    public static TheoryData<string, bool> BolsterCasts
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (string key in Bolsters.Keys) { data.Add(key, false); data.Add(key, true); }
            return data;
        }
    }

    /// <summary>A Bolster over every Bolster, itself included, and over every Dishearten, on another player and on yourself: RTK's
    /// one line, for free, and the target as it was. Red with the wards' own lines ("You already cast that spell.", "Another
    /// spell of this type is in effect.").</summary>
    [Theory]
    [MemberData(nameof(BolsterCasts))]
    public void EveryBolsterIsRefusedInOneLine(string key, bool onYourself)
    {
        string[] InSlot(string slot) => Content.SpellParams.Where(kv => kv.Value.GetValueOrDefault("category", "") == slot)
                                                           .Select(kv => kv.Key).Order().ToArray();
        Assert.Equal(Bolsters.Keys.Order(), InSlot("bolsters"));
        foreach (string holder in InSlot("bolsters").Concat(InSlot("disheartens")))
            Scene(key, true, (caster, other) =>
            {
                var target = onYourself ? new Target(_fx.World, null, caster.S) : other;
                Assert.True(target.Put(holder));
                string held = target.State();
                var cast = Cast(caster, target.Id);
                Assert.True(string.Join(" | ", cast.Lines) == DisheartenLine && cast.Spent == 0 && target.State() == held,
                            $"{key} ({Bolsters[key]}) under {holder}: [{string.Join(" | ", cast.Lines)}], spent {cast.Spent}, " +
                            $"[{held}] then [{target.State()}]");
            });
    }

    /// <summary>Player A's Bolster lands. A casts it again, and player B casts the same one: each reads the one line and pays
    /// nothing. Red with the wards' own lines: "You already cast that spell." to both.</summary>
    [Theory]
    [InlineData("bolster_poet", false)]
    [InlineData("bolster_poet", true)]
    [InlineData("ensure_poet", false)]
    [InlineData("ensure_poet", true)]
    public void ABolsterIsRefusedAlikeForItsCasterAndForAnother(string key, bool onYourself) =>
        Scene(key, true, (caster, other) =>
        {
            var target = onYourself ? new Target(_fx.World, null, caster.S) : other;
            Cast(caster, target.Id);
            target.Lengthen();   // 37 s
            string held = target.State();
            Assert.Contains(key, held);
            var second = Player("Second", X, Y + 1, key);
            try
            {
                foreach (var who in new[] { caster, second })
                {
                    var cast = Cast(who, target.Id);
                    Assert.Equal((DisheartenLine, 0), (string.Join(" | ", cast.Lines), cast.Spent));
                }
                Assert.Equal(held, target.State());
            }
            finally { _fx.World.LeaveMap(second.Item1, Arena); }
        });

    /// <summary>The 37 spells with one line of RTK's for a slot that is taken, and where each script says it. The holders are what
    /// each meets in its slot: its kin, itself included, and for a might the other mights.</summary>
    private static readonly Dictionary<string, string> OneLine = new()
    {
        ["harden_armor_mage"]       = "mage/harden_armor.lua:24-25",
        ["thicken_skin_mage"]       = "mage/harden_armor.lua:86-87",
        ["shield_of_life_mage"]     = "mage/harden_armor.lua:148-149",
        ["elemental_armor_mage"]    = "mage/harden_armor.lua:210-211",
        ["harden_armor_poet"]       = "poet/harden_armor.lua:23-24",
        ["thicken_skin_poet"]       = "poet/harden_armor.lua:84-85",
        ["shield_of_life_poet"]     = "poet/harden_armor.lua:145-146",
        ["elemental_armor_poet"]    = "poet/harden_armor.lua:206-207",
        ["valor_mage"]              = "mage/valor.lua:17-18",
        ["strengthen_mage"]         = "mage/valor.lua:62-63",
        ["bless_muscles_mage"]      = "mage/valor.lua:107-108",
        ["power_burst_mage"]        = "mage/valor.lua:152-153",
        ["valor_poet"]              = "poet/valor.lua:16-17",
        ["strengthen_poet"]         = "poet/valor.lua:63-64",
        ["bless_muscles_poet"]      = "poet/valor.lua:110-111",
        ["power_burst_poet"]        = "poet/valor.lua:157-158",
        ["might_rogue"]             = "rogue/might.lua:14-15",
        ["spirit_strength_rogue"]   = "rogue/might.lua:58-59",
        ["inner_blessing_rogue"]    = "rogue/might.lua:102-103",
        ["temper_rogue"]            = "rogue/might.lua:146-147",
        ["tigers_might"]            = "Subpaths/Barbarian/tigers_might.lua:13-14",
        ["sanctuary_mage"]          = "mage/sanctuary.lua:24-25",
        ["protect_soul_mage"]       = "mage/sanctuary.lua:84-85",
        ["guard_life_mage"]         = "mage/sanctuary.lua:144-145",
        ["magic_shield_mage"]       = "mage/sanctuary.lua:204-205",
        ["sanctuary_poet"]          = "poet/sanctuary.lua:24-25",
        ["protect_soul_poet"]       = "poet/sanctuary.lua:88-89",
        ["guard_life_poet"]         = "poet/sanctuary.lua:151-152",
        ["magic_shield_poet"]       = "poet/sanctuary.lua:214-215",
        ["sleep_mage"]              = "mage/sleep.lua:15-16",
        ["sweet_musings_mage"]      = "mage/sleep.lua:83-84",
        ["essence_of_poppies_mage"] = "mage/sleep.lua:151-152",
        ["stillness_mage"]          = "mage/sleep.lua:219-220",
        ["doze_mage"]               = "mage/doze.lua:20-21",
        ["voids_touch_mage"]        = "mage/doze.lua:97-98",
        ["still_ethers_mage"]       = "mage/doze.lua:176-177",
        ["still_waters_mage"]       = "mage/doze.lua:255-256",
    };

    /// <summary>Mage Might and its three versions: RTK's script refreshes them (<c>mage/might.lua</c>), so it has no line for them.</summary>
    private static readonly string[] MageMights = { "might_mage", "spirit_strength_mage", "inner_blessing_mage", "temper_mage" };

    private static readonly string[] Hardens = OneLine.Keys.Where(k => OneLine[k].Contains("harden_armor")).ToArray();
    private static readonly string[] Sleeps  = OneLine.Keys.Where(k => OneLine[k].Contains("sleep") || OneLine[k].Contains("doze")).ToArray();
    private static readonly string[] Sanctuaries = OneLine.Keys.Where(k => OneLine[k].Contains("sanctuary")).ToArray();
    private static readonly string[] Mights  = OneLine.Keys.Except(Hardens).Except(Sleeps).Except(Sanctuaries).ToArray();

    public static TheoryData<string> TheBuffs { get { var d = new TheoryData<string>(); foreach (string k in OneLine.Keys.Except(Sleeps)) d.Add(k); return d; } }
    public static TheoryData<string> TheSleeps { get { var d = new TheoryData<string>(); foreach (string k in Sleeps) d.Add(k); return d; } }

    /// <summary>A spell given to one of the four slots later, and never read, fails here. (A guard on the table: red by dropping
    /// a row from <see cref="OneLine"/>.)</summary>
    [Fact]
    public void EverySpellOfTheFourSlotsIsInTheTable()
    {
        Assert.Equal(Content.SpellParams.Where(kv => kv.Value.GetValueOrDefault("category", "") == "hardarmors")
                                        .Select(kv => kv.Key).Order(), Hardens.Order());
        Assert.Equal(Content.SpellFx.Where(kv => kv.Value.Debuff == "sleep").Select(kv => kv.Key).Order(), Sleeps.Order());
        Assert.Equal(Content.SpellFx.Where(kv => kv.Value.BuffStat == "might").Select(kv => kv.Key).Order(),
                     Mights.Concat(MageMights).Order());
        Assert.Equal(Content.SpellFx.Where(kv => kv.Value.BuffStat == "deduction").Select(kv => kv.Key).Order(), Sanctuaries.Order());
    }

    /// <summary>Each Harden Armor, each might and each Sanctuary, over every spell of its slot, itself included and laid by its
    /// real cast: the one line, for free, with no pose, and the target as it was (its time runs on) and told nothing. On
    /// yourself, and, for those that take a target, on another player who laid the holder on themselves. Red with the two lines
    /// of before ("You already cast that spell.", "Another spell of this type is in effect."); red for the Sanctuaries with
    /// their slot unasked (each lands again, for 60).</summary>
    [Theory]
    [MemberData(nameof(TheBuffs))]
    public void EveryHardenArmorMightAndSanctuaryIsRefusedInOneLine(string key)
    {
        bool takesATarget = !key.EndsWith("_rogue") && key != "tigers_might";
        foreach (string holder in Hardens.Contains(key) ? Hardens : Sanctuaries.Contains(key) ? Sanctuaries : Mights.Concat(MageMights))
            foreach (bool onYourself in takesATarget ? new[] { true, false } : new[] { true })
                OverALaidBuff(key, holder, onYourself, (cast, unchanged) =>
                    Assert.True(string.Join(" | ", cast.Lines) == DisheartenLine && cast.Spent == 0 && unchanged,
                                $"{key} ({OneLine[key]}) under {holder}{(onYourself ? ", on yourself" : "")}: " +
                                $"[{string.Join(" | ", cast.Lines)}], spent {cast.Spent}, unchanged {unchanged}"));
    }

    /// <summary>Each Sleep and each Doze over every one of the eight, itself included, on a creature and on a sleeping player: the
    /// one line, for free, and the target as it was. Then the engine's own refusals, <c>ctx.canHold</c> and
    /// <c>ctx.holdTarget</c>, which the verb reaches when the slot fills after its look: the same line, for a creature under
    /// any of them and for a player under a Doze (a Sleep holds no player there). Red with the two lines of before in the
    /// verb; red with them in the engine.</summary>
    [Theory]
    [MemberData(nameof(TheSleeps))]
    public void EverySleepAndDozeIsRefusedInOneLineByBothRoutes(string key)
    {
        foreach (string holder in Sleeps)
            foreach (bool atPlayer in new[] { false, true })
                Scene(key, atPlayer, (caster, target) =>
                {
                    if (target.Mob is { } mob) Assert.True(_fx.World.ApplyMobStatus(mob, "sleeps", TenMinutes, hold: true, blind: false, spellKey: holder));
                    else target.Pc!.ReceiveSleep("sleeps", TenMinutes, holder, holder, 0, 0);
                    string held = target.State();
                    Assert.Contains(holder, held);
                    string what = $"{key} ({OneLine[key]}) under {holder} on a {(atPlayer ? "player" : "creature")}";

                    var cast = Cast(caster, target.Id);
                    Assert.True(string.Join(" | ", cast.Lines) == SleepLine && cast.Spent == 0 && target.State() == held,
                                $"{what}: [{string.Join(" | ", cast.Lines)}], spent {cast.Spent}");

                    if (atPlayer && !Content.HoldHitsPlayers(Content.SpellByKey(key)!)) return;
                    foreach (bool hold in new[] { false, true })
                    {
                        var ctx = new SpellContext(caster.S, Content.SpellByKey(key)!, target.Id, null);
                        caster.Out.Clear();
                        bool landed = true;
                        caster.S.WithState(() => landed = hold ? ctx.holdTarget("sleeps", 8_000, true, false, 0) : ctx.canHold("sleeps"));
                        string lines = string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out));
                        Assert.True(!landed && lines == SleepLine && target.State() == held,
                                    $"{what}, {(hold ? "holdTarget" : "canHold")}: [{lines}], landed {landed}");
                    }
                });
    }

    /// <summary>A Sanctuary is refused over every other sanctuary there is, as over a cast one: a potion drunk (the longest, 15
    /// minutes, which a Sanctuary's five used to cut short), either Muse's song, a Good earth trap's. The line, for free, and that
    /// sanctuary runs on. RTK's <c>sanctuaries</c> set (<c>spellTables.lua:1-13</c>) holds them all but Tranquil symphony, a slip
    /// the songs' own port reads as this server's one slot. Red with the slot unasked.</summary>
    [Theory]
    [InlineData("lime_potion", 900_000)]
    [InlineData("sacred_verse", 60_000)]       // the song's length on a PvP map, as this one
    [InlineData("tranquil_symphony", 185_000)]
    [InlineData("good_earth", 300_000)]
    public void ASanctuaryIsRefusedOverAPotionASongAndATrap(string source, int ms)
    {
        foreach (bool onYourself in new[] { true, false })
            Scene("sanctuary_poet", true, (caster, other) =>
            {
                var target = onYourself ? new Target(_fx.World, null, caster.S) : other;
                var pc = target.Pc!;
                if (source == "lime_potion")
                {
                    pc.WithState(() => PlayerChar(pc).Inventory.Add(new InvItem(0, Content.ItemByKey(source)!.Id, 1)));
                    pc.Receive(SessionFixture.Frame(ClientOp.UseItem, new byte[] { 1 }));
                }
                else if (source == "good_earth") pc.SpringGoodEarth();
                else
                {
                    var muse = Player("Muse", X, Y + 3, source);
                    try { Cast(muse, 0); } finally { _fx.World.LeaveMap(muse.Item1, Arena); }
                }
                long left = pc.SancDeductUntil - Environment.TickCount64;
                Assert.True(pc.SancDeductActive && left <= ms && left > ms - 30_000, $"{source}: {left} ms");
                string held = target.State();
                var cast = Cast(caster, target.Id);
                Assert.True(string.Join(" | ", cast.Lines) == DisheartenLine && cast.Spent == 0 && target.State() == held,
                            $"over {source}: [{string.Join(" | ", cast.Lines)}], spent {cast.Spent}, [{held}] then [{target.State()}]");
            });
    }

    /// <summary>Baekho's Cunning is no sanctuary (RTK's set does not hold it), at any tier: a Sanctuary over it lands as ever, for
    /// 60 mana and five minutes, and the Cunning runs on beneath; the next one is refused. Red with the refusal asked of any
    /// reduction of the target's rather than of the Sanctuary line's slot.</summary>
    [Theory]
    [InlineData(0.85)]
    [InlineData(0.15)]
    public void ASanctuaryOverBaekhosCunningLands(double cunning)
    {
        foreach (bool onYourself in new[] { true, false })
            Scene("sanctuary_mage", true, (caster, other) =>
            {
                var pc = onYourself ? caster.S : other.Pc!;
                pc.WithState(() => pc.ApplyCunningDeduction(cunning, TenMinutes));
                Assert.Equal(cunning, pc.EffDeduction);
                var first = Cast(caster, pc.PlayerId);
                long left = pc.SancDeductUntil - Environment.TickCount64;
                Assert.True(first.Lines[^1] == "You cast Sanctuary." && first.Spent == 60 && pc.EffDeduction == 0.5 && pc.CunningDeductActive
                            && left is > 270_000 and <= 300_000, $"[{string.Join(" | ", first.Lines)}], spent {first.Spent}, x{pc.EffDeduction}, {left} ms");
                var second = Cast(caster, pc.PlayerId);
                Assert.Equal((DisheartenLine, 0), (string.Join(" | ", second.Lines), second.Spent));
            });
    }

    /// <summary>What comes before the refusal still does: a caster short of the 60 mana hears that, at a player in a sanctuary too,
    /// and a creature has no sanctuary to be refused over. Each free. Red with the slot asked before the mana.</summary>
    [Fact]
    public void ASanctuarysEarlierRefusalsComeFirst()
    {
        Scene("sanctuary_poet", true, (caster, target) =>
        {
            Cast(caster, target.Id);
            string held = target.State();
            caster.C.Mp = 59;
            var poor = Cast(caster, target.Id);
            Assert.Equal(("You do not have enough mana.", 0, held), (string.Join(" | ", poor.Lines), poor.Spent, target.State()));
        });
        Scene("sanctuary_poet", false, (caster, target) =>
        {
            for (int i = 0; i < 2; i++)
            {
                var cast = Cast(caster, target.Id);
                Assert.Equal(("Sanctuary has no effect on that.", 0), (string.Join(" | ", cast.Lines), cast.Spent));
            }
        });
    }

    /// <summary>The spells the decisions do not name tell their own spell from another of the slot, as before: mage Might, over
    /// itself, over its kin, and over a Valor, a rogue's Might or Tiger's might; a blessing, a potency, a shadow figure. Red for
    /// the mage's with the one line given to the whole mights slot; red for the rest with it given to every buff.</summary>
    [Theory]
    [InlineData("might_mage", "might_mage", SameSpell)]
    [InlineData("might_mage", "temper_mage", CurseLine)]
    [InlineData("might_mage", "valor_mage", CurseLine)]
    [InlineData("might_mage", "might_rogue", CurseLine)]
    [InlineData("might_mage", "tigers_might", CurseLine)]
    [InlineData("spirit_strength_mage", "spirit_strength_mage", SameSpell)]
    [InlineData("inner_blessing_mage", "inner_blessing_mage", SameSpell)]
    [InlineData("temper_mage", "temper_mage", SameSpell)]
    [InlineData("temper_mage", "valor_poet", CurseLine)]
    [InlineData("bless_warrior", "bless_warrior", SameSpell)]
    [InlineData("bless_warrior", "sanctification_warrior", CurseLine)]
    [InlineData("potence_warrior", "potence_warrior", SameSpell)]
    [InlineData("potence_warrior", "sharpen_warrior", CurseLine)]
    [InlineData("shadow_figure_rogue", "shadow_figure_rogue", SameSpell)]
    [InlineData("shadow_figure_rogue", "natural_defense_rogue", CurseLine)]
    [InlineData("barrier_poet", "barrier_poet", SameSpell)]
    public void TheOthersStillTellTheirOwnSpellFromAnother(string key, string holder, string line) =>
        OverALaidBuff(key, holder, true, (cast, unchanged) =>
            Assert.Equal((line, 0, true), (string.Join(" | ", cast.Lines), cast.Spent, unchanged)));

    /// <summary>The ten Blinds, Paralyzes and Static: the slot, RTK's one line for it, and where its script says it.</summary>
    private static readonly Dictionary<string, (string Slot, string Line, string Rtk)> Holds = new()
    {
        ["blind_mage"]          = ("blinds", SameSpell, "mage/blind.lua:25-26"),
        ["dark_veil_mage"]      = ("blinds", SameSpell, "mage/blind.lua:82-83"),
        ["winters_shadow_mage"] = ("blinds", SameSpell, "mage/blind.lua:139-140"),
        ["ice_glare_mage"]      = ("blinds", SameSpell, "mage/blind.lua:196-197"),
        ["blind"]               = ("blinds", CurseLine, "NPCs/blind.lua:26-27"),
        ["paralyze_mage"]       = ("paras", SameSpell, "mage/paralyze.lua:22-23"),
        ["spirit_leash_mage"]   = ("paras", SameSpell, "mage/paralyze.lua:78-79"),
        ["cold_binds_mage"]     = ("paras", SameSpell, "mage/paralyze.lua:134-135"),
        ["lockup_mage"]         = ("paras", SameSpell, "mage/paralyze.lua:190-191"),
        ["static_mage"]         = ("paras", StaticLine, "mage/static.lua:20-21"),
    };

    public static TheoryData<string> TheHolds { get { var d = new TheoryData<string>(); foreach (string k in Holds.Keys) d.Add(k); return d; } }

    /// <summary>A hold given to either slot later, and never read, fails here. (A guard on the table.)</summary>
    [Fact]
    public void EveryBlindAndParalysisIsInTheTable() =>
        Assert.Equal(Content.SpellFx.Where(kv => kv.Value.Debuff is "blind" or "paralyze").Select(kv => kv.Key)
                            .Concat(Content.SpellParams.Where(kv => kv.Value.GetValueOrDefault("verb", "") == "blind").Select(kv => kv.Key)).Order(),
                     Holds.Keys.Order());

    /// <summary>Each of the ten on a creature, over every spell of its slot, itself included, and over a holder that is no
    /// spell of theirs: its one line, for free, and the creature as it was. By the real cast, and by the engine's own refusals,
    /// <c>ctx.canHold</c> and <c>ctx.holdTarget</c>, which a slot that fills after the verb's look meets. Red with the two lines
    /// of before in the engine (<c>Session.BlockedStatusMsg</c>), and for Static's cast in the verb (<c>heldMsg</c>).</summary>
    [Theory]
    [MemberData(nameof(TheHolds))]
    public void EveryBlindParalyzeAndStaticIsRefusedInOneLineByBothRoutes(string key)
    {
        var (slot, line, rtk) = Holds[key];
        foreach (string holder in Holds.Keys.Where(k => Holds[k].Slot == slot).Append("something_else"))
            Scene(key, false, (caster, target) =>
            {
                Assert.True(_fx.World.ApplyMobStatus(target.Mob!, slot, TenMinutes, hold: false, blind: false, spellKey: holder));
                string held = target.State();
                Assert.Contains(holder, held);
                var cast = Cast(caster, target.Id);
                Assert.True(string.Join(" | ", cast.Lines) == line && cast.Spent == 0 && target.State() == held,
                            $"{key} ({rtk}) under {holder}: [{string.Join(" | ", cast.Lines)}], spent {cast.Spent}");
                foreach (bool hold in new[] { false, true })
                {
                    var ctx = new SpellContext(caster.S, Content.SpellByKey(key)!, target.Id, null);
                    caster.Out.Clear();
                    bool landed = true;
                    caster.S.WithState(() => landed = hold ? ctx.holdTarget(slot, 8_000, false, false, 0) : ctx.canHold(slot));
                    string lines = string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out));
                    Assert.True(!landed && lines == line && target.State() == held,
                                $"{key} under {holder}, {(hold ? "holdTarget" : "canHold")}: [{lines}], landed {landed}");
                }
            });
    }

    /// <summary>On a player whose slot is taken (a Flash trap's blind, a Human Barrier's hold) a Blind and a Paralyze say "It
    /// doesn't work.", as on any player, the slot unasked (the project owner, 2027-01-01, as RTK: <c>mage/blind.lua:20-27</c>,
    /// <c>mage/paralyze.lua:17-25</c> and their kin), and so does the NPC Blind. Static's script asks the slot first
    /// (<c>mage/static.lua:20-23</c>), so it says its slot's line. Red for the eight with the slot
    /// asked first, as it was; red for Static with the target asked first of every hold.</summary>
    [Theory]
    [MemberData(nameof(TheHolds))]
    public void OnAPlayerWhoseSlotIsTakenTheSame(string key) => Scene(key, true, (caster, target) =>
    {
        target.Pc!.ReceiveCurse("", 0, TenMinutes, "something_else", "Something else", Holds[key].Slot);
        string held = target.State();
        var cast = Cast(caster, target.Id);
        Assert.Equal((key == "static_mage" ? StaticLine : "It doesn't work.", 0, held),
                     (string.Join(" | ", cast.Lines), cast.Spent, target.State()));
    });

    /// <summary>A caster who can pay for none of it hears about the mana before the slot and the target, as they did: every one
    /// of the ten at a player with the slot taken. (A guard on the order the two above do not reach.)</summary>
    [Theory]
    [MemberData(nameof(TheHolds))]
    public void AHoldsManaStillComesFirst(string key) => Scene(key, true, (caster, target) =>
    {
        target.Pc!.ReceiveCurse("", 0, TenMinutes, "something_else", "Something else", Holds[key].Slot);
        caster.C.Mp = 4;
        var cast = Cast(caster, target.Id);
        Assert.Equal(("You do not have enough mana.", 0), (string.Join(" | ", cast.Lines), cast.Spent));
    });

    /// <summary>The 24 single-tier furies, each while a fury runs: itself, one of another tier, one that is not in the 24 (Golden
    /// fist) and a climbing one (Crossing swords). RTK's one line, for free, and the running fury as it was. RTK, under
    /// <c>Spells/</c>: <c>warrior/wolfs_fury.lua:13-14</c>, <c>:55-56</c>, <c>:97-98</c>, <c>:139-140</c>,
    /// <c>warrior/tigers_fury.lua:12-13</c>, <c>:53-54</c>, <c>:94-95</c>, <c>:135-136</c>, <c>warrior/dragons_fury.lua:12-13</c>,
    /// <c>:59-60</c>, <c>:106-107</c>, <c>:153-154</c>, <c>rogue/wolfs_fury.lua:12-13</c>, <c>:53-54</c>, <c>:94-95</c>,
    /// <c>:135-136</c>, <c>rogue/tigers_fury.lua:12-13</c>, <c>:58-59</c>, <c>:104-105</c>, <c>:150-151</c>,
    /// <c>dog/serpents_fury.lua:11-12</c>, <c>dog/spirit_fury.lua:15-16</c>, <c>rogue/baekhos_rage.lua:14-15</c>,
    /// <c>Subpaths/Barbarian/barbarian_rage.lua:13-14</c>. Red with the line of before.</summary>
    [Fact]
    public void EveryFuryIsRefusedInOneLine()
    {
        var furies = Content.Spells.Where(s => Content.RageAmountFor(s) is not null).Select(s => s.Key).ToList();
        Assert.Equal(24, furies.Count);
        foreach (string key in furies)
        foreach (string holder in new[] { key, key == "wolfs_fury_warrior" ? "spirit_fury" : "wolfs_fury_warrior", "golden_fist", "crossing_swords" })
        {
            var caster = Player("Fury", X, Y, holder);
            try
            {
                if (holder != key) caster.Item3.Spells.Add(Content.SpellByKey(key)!.Id);
                Cast(caster, 0);
                int rage = SpellCastSupport.Rage(caster.Item1).Amount;
                Assert.True(rage > 1, $"{holder} armed nothing");
                SpellCastSupport.ClearAether(caster.Item1, key);   // Serpent's Fury has a wait of its own, which comes first
                var cast = Cast(caster, 0, holder == key ? 0 : 1);
                Assert.True(string.Join(" | ", cast.Lines) == FuryLine && cast.Spent == 0 && SpellCastSupport.Rage(caster.Item1).Amount == rage,
                            $"{key} under {holder}: [{string.Join(" | ", cast.Lines)}], spent {cast.Spent}");
            }
            finally { _fx.World.LeaveMap(caster.Item1, Arena); }
        }
    }

    /// <summary>Each of the 24, short of its own mana while a fury runs: the mana is what the caster hears of, as with none running
    /// (the project owner, 2027-01-01, as RTK: every script above asks <c>player.magic</c> before <c>lesserFuries</c>), for free, and
    /// the running fury stays. With the mana it is the line above, so the two refusals are told apart. Red with the running
    /// fury asked first, as it was.</summary>
    [Fact]
    public void AFuryShortOfManaSaysSoWhileOneRuns()
    {
        foreach (string key in Content.Spells.Where(s => Content.RageAmountFor(s) is not null).Select(s => s.Key))
        {
            var caster = Player("PoorFury", X, Y, key);
            try
            {
                Cast(caster, 0);
                int rage = SpellCastSupport.Rage(caster.Item1).Amount;
                Assert.True(rage > 1, $"{key} armed nothing");
                SpellCastSupport.ClearAether(caster.Item1, key);
                caster.Item3.Mp = 4;
                var cast = Cast(caster, 0);
                Assert.True(string.Join(" | ", cast.Lines) == "You do not have enough mana." && cast.Spent == 0
                            && SpellCastSupport.Rage(caster.Item1).Amount == rage,
                            $"{key}: [{string.Join(" | ", cast.Lines)}], spent {cast.Spent}");
            }
            finally { _fx.World.LeaveMap(caster.Item1, Arena); }
        }
    }

    /// <summary>Second Sight and its three versions, each over any of the four: RTK's one line with the refused spell's own name, as
    /// this server shows it ("Second sight"), for free, and the running one as it was (<c>poet/second_sight.lua:15-16</c>,
    /// <c>:65-66</c>, <c>:115-116</c>, <c>:165-166</c>). Red with the two lines of before.</summary>
    [Theory]
    [InlineData("second_sight_poet", "Second sight")]
    [InlineData("hear_spirits_poet", "Hear Spirits")]
    [InlineData("improve_sight_poet", "Improve Sight")]
    [InlineData("show_hidden_poet", "Show Hidden")]
    public void EverySecondSightIsRefusedInItsOwnName(string key, string name)
    {
        var four = Content.SpellFx.Where(kv => kv.Value.CureCat == Session.SecondSightSlot).Select(kv => kv.Key).ToList();
        Assert.Equal(4, four.Count);
        foreach (string holder in four)
            OverALaidBuff(key, holder, true, (cast, unchanged) =>
                Assert.Equal(($"Not enough time has elapsed. Please try to cast {name} again.", 0, true),
                             (string.Join(" | ", cast.Lines), cast.Spent, unchanged)));
    }

    /// <summary>A hold in a slot no decision names still tells its own spell from another: the staff's Follow, in the slows. By
    /// the engine's own refusal. Red with one line given to every hold.</summary>
    [Theory]
    [InlineData("follow", SameSpell)]
    [InlineData("spin", CurseLine)]
    public void AnyOtherHoldStillTellsItsOwnSpellFromAnother(string holder, string line) =>
        Scene("follow", false, (caster, target) =>
        {
            Assert.True(_fx.World.ApplyMobStatus(target.Mob!, "slows", TenMinutes, hold: false, blind: false, spellKey: holder));
            string held = target.State();
            var ctx = new SpellContext(caster.S, Content.SpellByKey("follow")!, target.Id, null);
            caster.Out.Clear();
            caster.S.WithState(() => ctx.holdTarget("slows", 8_000, false, false, 0));
            Assert.Equal((line, held), (string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out)), target.State()));
        });

    // ===== helpers =======================================================================================

    /// <summary>What a cast is aimed at: a creature or a player, and everything it carries.</summary>
    private sealed record Target(World World, Mob? Mob, Session? Pc)
    {
        public uint Id => Mob?.Id ?? Pc!.PlayerId;

        /// <summary>Lay <paramref name="key"/> for ten minutes, through the writer its real cast uses.</summary>
        public bool Put(string key)
        {
            var row = Content.SpellParams[key];
            string cat = row["category"] == "minorcurses" && Mob is not null ? "curses" : row["category"];
            if (Mob is not null)
            {
                if (cat == "venoms") return World.PoisonMob(Mob, 1000, TenMinutes, TenMinutes, 77, spellKey: key);
                if (cat != "protections") return World.ApplyMobCurse(Mob, cat, "armor", 5, TenMinutes, key);
                return World.ApplyMobStatus(Mob, cat, TenMinutes, hold: false, blind: false, spellKey: key);
            }
            if (cat == "venoms") Pc!.ReceivePoison(1, TenMinutes, 77, 0, key, key);
            else Pc!.ReceiveCurse(cat == "protections" ? "" : "armor", cat == "protections" ? 0 : 5, TenMinutes, key, key, cat);
            return true;
        }

        /// <summary>Ten minutes more for everything it carries, for what a real cast or trap laid at its own length.</summary>
        public void Lengthen()
        {
            if (Mob is not null)
                World.UnderWorldLockForTest(() =>
                {
                    if (Mob.PoisonUntil != 0) Mob.PoisonUntil += TenMinutes;
                    foreach (var (slot, s) in Mob.Statuses!.ToList())
                        if (s.Until != 0) Mob.SetStatus(slot, s.Until + TenMinutes, s.Key);
                });
            else
                Pc!.WithState(() =>
                {
                    if (PoisonUntil.GetValue(Pc) is long until and not 0) PoisonUntil.SetValue(Pc, until + TenMinutes);
                    foreach (var b in (System.Collections.IEnumerable)Buffs.GetValue(Pc)!)
                    {
                        var expires = b.GetType().GetField("Expires")!;
                        expires.SetValue(b, (long)expires.GetValue(b)! + TenMinutes);
                    }
                    PublishBuffs.Invoke(Pc, null);   // the copy another player's cast reads
                });
        }

        public string State()
        {
            string state = "";
            if (Mob is not null)
                World.UnderWorldLockForTest(() => state =
                    $"ac {Mob.Ac}, poison {Mob.PoisonUntil} by {Mob.PoisonOwnerId}, " +
                    string.Join(" ", (Mob.Statuses ?? new()).OrderBy(s => s.Key)
                                         .Select(s => $"{s.Key}={s.Value.Key}/{s.Value.Until}")));
            else
                Pc!.WithState(() =>
                {
                    foreach (var b in (System.Collections.IEnumerable)Buffs.GetValue(Pc)!)
                        state += string.Join("/", new[] { "Key", "Name", "Category", "Stat", "Amount", "Expires" }
                                                     .Select(f => b.GetType().GetField(f)!.GetValue(b))) + " ";
                    if (Pc.SancDeductActive) state += $"sanctuary {Pc.SancDeductName}/{Pc.EffDeduction}/{Pc.SancDeductUntil}";
                });
            return state;
        }
    }

    private static Character PlayerChar(Session s) => (Character)CharField.GetValue(s)!;

    /// <summary>One cast of the caster's spell in <paramref name="slot"/> of the book at <paramref name="target"/>, the shared cast slot and the budget
    /// of three casts a second freed first, so that it need not wait out the ones before it: the lines
    /// the caster read and the mana it took.</summary>
    private static (List<string> Lines, int Spent) Cast((Session S, RecordingOutbound Out, Character C) caster, uint target, int slot = 0)
    {
        caster.S.WithState(() => { NextActionTick.SetValue(caster.S, 0L); ActionCount.SetValue(caster.S, 0); });
        caster.Out.Clear();
        uint before = caster.C.Mp;
        caster.S.Receive(SpellCastSupport.CastFrame(slot, target));
        return (SpellCastSupport.MiniTexts(caster.Out), (int)before - (int)caster.C.Mp);
    }

    /// <summary><paramref name="holder"/> laid by its real cast, by its target on themselves (none of these rolls), then
    /// <paramref name="key"/> cast at them: by the same player, or by another. What the cast said and cost, and whether the
    /// target carries what it carried.</summary>
    private void OverALaidBuff(string key, string holder, bool onYourself, Action<(List<string> Lines, int Spent), bool> check)
    {
        var target = Player("Holder", X, Y, holder);
        var caster = onYourself ? target : Player("Caster", X + 1, Y, key);
        try
        {
            if (onYourself && key != holder) target.Item3.Spells.Add(Content.SpellByKey(key)!.Id);
            var on = new Target(_fx.World, null, target.Item1);
            Cast(target, on.Id);
            string held = on.State();
            Assert.Contains(Content.SpellByKey(holder)!.Name, held);
            target.Item2.Clear();
            var cast = Cast(caster, on.Id, onYourself && key != holder ? 1 : 0);
            Assert.Empty(caster.Item2.BodiesOf(ServerOp.Action));
            if (!onYourself) Assert.Empty(SpellCastSupport.MiniTexts(target.Item2));
            check(cast, on.State() == held);
        }
        finally
        {
            if (!onYourself) _fx.World.LeaveMap(caster.Item1, Arena);
            _fx.World.LeaveMap(target.Item1, Arena);
        }
    }

    private void Scene(string key, bool atPlayer, Action<(Session S, RecordingOutbound Out, Character C), Target> body)
    {
        Assert.True(Content.IsPvpMap(Arena));
        var caster = Player("Caster", X, Y, key);
        var mob = atPlayer ? null : new Mob(_fx.World.AllocateMobId(), 1, X + 1, Y, "Refused", 1_000_000);
        Session? pc = null;
        if (mob is not null) _fx.World.AddMob(Arena, mob);
        else pc = Player("Target", X + 1, Y, key).Item1;
        try { body(caster, new Target(_fx.World, mob, pc)); }
        finally
        {
            if (mob is not null) _fx.World.DespawnMob(Arena, mob);
            if (pc is not null) _fx.World.LeaveMap(pc, Arena);
            _fx.World.LeaveMap(caster.Item1, Arena);
        }
    }

    private (Session, RecordingOutbound, Character) Player(string stem, int x, int y, string spell) =>
        _fx.PlayerWith($"Refusal{stem}{Interlocked.Increment(ref _serial)}", c =>
        {
            c.ClassName = "Mage"; c.Level = 99; c.Dir = 1;
            c.MaxHp = 10_000; c.Hp = 10_000; c.MaxMp = Mana; c.Mp = Mana;
            c.MapXs = 100; c.MapYs = 100;
            c.Spells.Add(Content.SpellByKey(spell)!.Id);
        }, Arena, (ushort)x, (ushort)y);
}
