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
                         Protected = "The target is already protected.";

    private static readonly FieldInfo NextActionTick =
        typeof(Session).GetField("_nextActionTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo ActionCount =
        typeof(Session).GetField("_actionCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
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

    /// <summary>The decision names the Bolsters alone: a Harden Armor still tells its own spell from another of its slot. Red with
    /// the Bolsters' line given to every ward.</summary>
    [Theory]
    [InlineData("harden_armor_mage", "You already cast that spell.")]
    [InlineData("thicken_skin_mage", CurseLine)]
    public void AHardenArmorKeepsItsTwoLines(string holder, string line) =>
        Scene("harden_armor_mage", true, (caster, target) =>
        {
            Assert.True(target.Put(holder));
            var cast = Cast(caster, target.Id);
            Assert.Equal((line, 0), (string.Join(" | ", cast.Lines), cast.Spent));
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
                        state += string.Join("/", new[] { "Key", "Category", "Stat", "Amount", "Expires" }
                                                     .Select(f => b.GetType().GetField(f)!.GetValue(b))) + " ";
                });
            return state;
        }
    }

    /// <summary>One cast of the caster's only spell at <paramref name="target"/>, the shared cast slot and the budget
    /// of three casts a second freed first, so that it need not wait out the ones before it: the lines
    /// the caster read and the mana it took.</summary>
    private static (List<string> Lines, int Spent) Cast((Session S, RecordingOutbound Out, Character C) caster, uint target)
    {
        caster.S.WithState(() => { NextActionTick.SetValue(caster.S, 0L); ActionCount.SetValue(caster.S, 0); });
        caster.Out.Clear();
        uint before = caster.C.Mp;
        caster.S.Receive(SpellCastSupport.CastFrame(0, target));
        return (SpellCastSupport.MiniTexts(caster.Out), (int)before - (int)caster.C.Mp);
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
