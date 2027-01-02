using System.Reflection;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A curse, a Dishearten, a Doze and a poison are refused on a dead player, for free, each in its script's line (the project
/// owner, 2027-01-01, as RTK). On a PvP map the first three used to land on a ghost for their whole price, and a poison was
/// charged and shown and left nothing; nothing complained.
/// <para>RTK asks <c>target.state == 1</c> after the mana and before the map and the slot for a curse and a Dishearten, and
/// before the mana for a Doze; its mage's Venom refuses every player in the one line (<see cref="Lines"/>; paths under
/// <c>rtklua/Accepted/Spells/</c>). So a ghost off a PvP map hears that line too, where it heard "You can't attack that
/// target.".</para>
/// <para>Every cast is the real 0x0F frame, and nothing waits on the clock. A curse and a Doze roll to take hold, which a
/// refusal comes before; a fact that needs one to land casts until it does.</para>
/// </summary>
[Collection("world")]
public sealed class HostileSpellOnAGhostTests
{
    private const ushort Town = 64705, Arena = 3018;   // content-free; PvP on and no spawns
    private const uint Mana = 50_000;
    private const string Curse = "That is no longer useful.", Weak = "It doesn't work.", Doze = "You can't do that.";

    private static readonly FieldInfo NextActionTick = Private("_nextActionTick"), ActionCount = Private("_actionCount");
    private static FieldInfo Private(string name) =>
        typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public HostileSpellOnAGhostTests(SessionFixture fx) => _fx = fx;

    /// <summary>The 32 spells: the line, and the script that says it. Suppress and Deteriorate have no RTK script and take their
    /// slot's line; the NPCs' Venom and Burn, which a weapon casts, take the mage's Venom's.</summary>
    private static readonly Dictionary<string, (string Line, string Rtk)> Lines = new()
    {
        ["vex_mage"]                 = (Curse, "mage/vex.lua:15-16"),
        ["deaths_face_mage"]         = (Curse, "mage/vex.lua:92-93"),
        ["unnatural_selection_mage"] = (Curse, "mage/vex.lua:169-170"),
        ["flaw_mage"]                = (Curse, "mage/vex.lua:246-247"),
        ["pestilence_mage"]          = (Curse, "mage/pestilence.lua:15-16"),
        ["hindrance_mage"]           = (Curse, "mage/hindrance.lua:15-16"),
        ["ju_jak_curse_mage"]        = (Curse, "mage/ju_jak_curse.lua:15-16"),
        ["scourge_poet"]             = (Curse, "poet/scourge.lua:15-16"),
        ["damage_will_poet"]         = (Curse, "poet/scourge.lua:96-97"),
        ["drop_guard_poet"]          = (Curse, "poet/scourge.lua:177-178"),
        ["unalign_armor_poet"]       = (Curse, "poet/scourge.lua:258-259"),
        ["curse"]                    = (Curse, "NPCs/curse.lua:15-16"),
        ["chill"]                    = (Curse, "NPCs/chill.lua:15-16"),
        ["corrupt"]                  = (Curse, "NPCs/corrupt.lua:15-16"),
        ["taint"]                    = (Curse, "NPCs/taint.lua:15-16"),
        ["forsake"]                  = (Curse, "NPCs/forsake.lua:15-16"),
        ["suppress_mage"]            = (Curse, "no script"),
        ["dishearten_poet"]          = (Weak, "poet/dishearten.lua:15-16"),
        ["dark_fear_poet"]           = (Weak, "poet/dishearten.lua:86-87"),
        ["break_will_poet"]          = (Weak, "poet/dishearten.lua:152-153"),
        ["harshen_attack_poet"]      = (Weak, "poet/dishearten.lua:218-219"),
        ["deteriorate_poet"]         = (Weak, "no script"),
        ["doze_mage"]                = (Doze, "mage/doze.lua:10-11"),
        ["voids_touch_mage"]         = (Doze, "mage/doze.lua:87-88"),
        ["still_ethers_mage"]        = (Doze, "mage/doze.lua:166-167"),
        ["still_waters_mage"]        = (Doze, "mage/doze.lua:245-246"),
        ["venom_mage"]               = (Weak, "mage/venom.lua:16-17"),
        ["spirits_leech_mage"]       = (Weak, "mage/venom.lua:102-103"),
        ["snake_bite_mage"]          = (Weak, "mage/venom.lua:184-185"),
        ["corruption_mage"]          = (Weak, "mage/venom.lua:263-264"),
        ["venom"]                    = (Weak, "the mage's"),
        ["burn"]                     = (Weak, "the mage's"),
    };

    public static TheoryData<string> Spells { get { var d = new TheoryData<string>(); foreach (string k in Lines.Keys) d.Add(k); return d; } }

    private static string Slot(string key) => Lines[key].Line == Doze ? Mob.SleepSlot : Content.SpellParams[key]["category"];

    /// <summary>A curse, a poison or a Doze added later fails here until it is given its line. (A guard on the table.)</summary>
    [Fact]
    public void EveryOneIsInTheTable() =>
        Assert.Equal(Content.SpellParams.Where(kv => kv.Value.GetValueOrDefault("verb", "") is "curse" or "venom").Select(kv => kv.Key)
                            .Concat(Content.Spells.Where(Content.HoldHitsPlayers).Select(s => s.Key)).Order(),
                     Lines.Keys.Order());

    /// <summary>Each at a ghost, aimed and by the faced tile, in a town and on a PvP map, with the slot free and with it taken: its
    /// line, no mana, no wait, no pose, no graphic, the slot as it was, and not a word to the ghost. Red with the question out
    /// of <c>verbs.curse</c>, of <c>arch_debuff</c> and <c>Session.HoldRefused</c>, or of <c>Session.LuaApplyVenom</c>.</summary>
    [Theory]
    [MemberData(nameof(Spells))]
    public void EachIsRefusedOnTheDeadForFree(string key)
    {
        foreach (ushort map in new[] { Town, Arena })
            foreach (bool taken in new[] { false, true })
                foreach (bool aimed in new[] { true, false })
                    With(map, key, (caster, target) =>
                    {
                        Kill(target);
                        if (taken) target.S.ReceiveCurse("armor", 5, 600_000, "held_before", "Held before", Slot(key));
                        string held = State(target.S);
                        Assert.Equal(taken, held.Length > 0);
                        Cast(caster, aimed ? target : null);
                        Refused($"{key} ({Lines[key].Rtk}) on map {map}, slot {(taken ? "taken" : "free")}, {(aimed ? "aimed" : "faced")}",
                                key, caster, target, held);
                    });
    }

    /// <summary>A caster short of the mana, at a ghost: a Doze still says its line, since its script asks the dead first; the
    /// others say the mana's, as theirs do. Red with the Doze's question after the mana, or a curse's before it.</summary>
    [Theory]
    [MemberData(nameof(Spells))]
    public void OnlyADozeAsksBeforeTheMana(string key) => With(Arena, key, (caster, target) =>
    {
        Kill(target);
        caster.C.Mp = 9;
        Cast(caster, target);
        Assert.Equal((Lines[key].Line == Doze ? Doze : "You do not have enough mana.", 9u),
                     (string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out)), caster.C.Mp));
    });

    /// <summary>At the living, on a PvP map, each lands as it did: the slot filled, its graphic over the target once (a curse of
    /// the NPCs', Suppress and Deteriorate have none), its price, and the target told. Red with a ghost's line said of everyone. In a town each is refused as it was.</summary>
    [Theory]
    [MemberData(nameof(Spells))]
    public void TheLivingAreAsTheyWere(string key)
    {
        With(Arena, key, (caster, target) =>
        {
            for (int i = 0; State(target.S).Length == 0; i++)
            {
                Assert.True(i < 200, $"{key} did not land in 200 casts");
                SpellCastSupport.ClearAether(caster.S, key);
                caster.C.Mp = Mana;
                Cast(caster, target);
            }
            uint price = (uint)(Lines[key].Line == Doze ? Content.SpellFx[key].Mana : int.Parse(Content.SpellParams[key]["mana"]));
            Assert.Equal((price, $"You cast {Content.SpellByKey(key)!.Name}."),
                         (Mana - caster.C.Mp, SpellCastSupport.MiniTexts(caster.Out)[^1]));
            Assert.Contains($"{key}/{Slot(key)}/", State(target.S));
            Assert.Equal(Content.SpellFx.ContainsKey(key) ? 1 : 0, target.Out.BodiesOf(ServerOp.Effect).Count);
            Assert.Contains($"{caster.C.Name} casts {Content.SpellByKey(key)!.Name} on you.", SpellCastSupport.MiniTexts(target.Out));
        });
        With(Town, key, (caster, target) =>
        {
            Cast(caster, target);
            Assert.Equal(("You can't attack that target.", Mana, ""),
                         (string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out)), caster.C.Mp, State(target.S)));
        });
    }

    /// <summary>The holds that land on no player. A Blind and Static say "That is no longer useful." of a dead one, as their scripts do
    /// (the project owner, 2027-01-02, as RTK; <c>mage/blind.lua:15-16</c>, <c>:72-73</c>, <c>:129-130</c>, <c>:186-187</c>,
    /// <c>mage/static.lua:15-16</c>, <c>NPCs/blind.lua:15-16</c>); a Paralyze's script has the one line for a player, dead or not
    /// (<c>mage/paralyze.lua:17-18</c>), and a Sleep's asks for no dead. All after the mana, before the slot but for a
    /// Sleep's, on any map, and free. Of a living player each says "It doesn't work.", as before. Red with the line out of
    /// <c>Session.HoldRefused</c>; with it said of every hold; with it said of the living; and, for Static, with its slot
    /// asked before the dead.</summary>
    [Theory]
    [InlineData("blind_mage", Curse)]
    [InlineData("dark_veil_mage", Curse)]
    [InlineData("winters_shadow_mage", Curse)]
    [InlineData("ice_glare_mage", Curse)]
    [InlineData("blind", Curse)]
    [InlineData("static_mage", Curse)]
    [InlineData("paralyze_mage", Weak)]
    [InlineData("sleep_mage", Weak)]
    public void AHoldThatLandsOnNoPlayerHasItsLineForTheDead(string key, string line)
    {
        string slot = key == "sleep_mage" ? Mob.SleepSlot : key is "static_mage" or "paralyze_mage" ? "paras" : "blinds";
        foreach (ushort map in new[] { Town, Arena })
            foreach (bool taken in new[] { false, true })
                foreach (bool aimed in new[] { true, false })
                    With(map, key, (caster, target) =>
                    {
                        Cast(caster, aimed ? target : null);
                        Assert.Equal((Weak, Mana), (string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out)), caster.C.Mp));
                        Kill(target);
                        if (taken && key != "sleep_mage") target.S.ReceiveCurse("", 0, 600_000, "held_before", "Held before", slot);
                        string held = State(target.S);
                        Cast(caster, aimed ? target : null);
                        Refused($"{key} on map {map}, slot {(taken ? "taken" : "free")}, {(aimed ? "aimed" : "faced")}",
                                key, caster, target, held, line);
                        caster.C.Mp = 4;
                        Cast(caster, aimed ? target : null);
                        Assert.Equal(("You do not have enough mana.", 4u),
                                     (string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out)), caster.C.Mp));
                    });
    }

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);   // a hang's bound, never a wait on a healthy run

    /// <summary>One who dies under the cast. This thread holds the target's monitor; the caster's real 0x0F frame runs on another,
    /// finds the target alive and stops at that monitor, in the step that writes (<c>Session.IfLiving</c>). Then the target
    /// dies and the monitor is let go: the line, for free, and nothing on the ghost. No sleep, and nothing turns on the clock:
    /// a cast held up before it looks finds the target dead already, and its answer is the same. A cast that loses its
    /// take-hold roll never comes to the monitor, so it is cast again.
    /// <para>Red with the test out of <c>Session.IfLiving</c>, with the debit in <c>LuaApplyCurse</c> before the write,
    /// or with its answer, <c>LuaHoldTarget</c>'s or <c>LuaApplyVenom</c>'s ignored.</para></summary>
    [Theory]
    [InlineData("vex_mage")]
    [InlineData("dishearten_poet")]
    [InlineData("doze_mage")]
    [InlineData("venom_mage")]
    public void OneWhoDiesUnderTheCastCostsNothing(string key) => With(Arena, key, (caster, target) =>
    {
        DieUnderTheCast(key, caster, target);
        Refused(key, key, caster, target, "");
    });

    /// <summary>The same death under the two kinds of subpath curse, which asked for the dead already: Insult, on the caster's four
    /// sides, and Soften skin, aimed. Nothing lands. Insult's mana is spent with nobody beside the caster, so it is spent here
    /// too. Red with <c>IsDead</c> out of the monitor's step in <c>Session.LuaCurseAround</c> or <c>LuaCurseAimed</c>.</summary>
    [Theory]
    [InlineData("insult", 200u)]
    [InlineData("soften_skin", 0u)]
    public void ASubpathsCurseDoesNotLandOnOneEither(string key, uint price) => With(Arena, key, (caster, target) =>
    {
        DieUnderTheCast(key, caster, target);
        Assert.Equal(("", Mana - price, true), (State(target.S), caster.C.Mp, target.S.IsDead));
        Assert.Empty(target.Out.BodiesOf(ServerOp.Effect));
        Assert.Empty(SpellCastSupport.MiniTexts(target.Out));
    });

    /// <summary>A weapon that casts one on the swing, at a ghost on a PvP map: real swings until its 4 in 100 has come up. The wielder
    /// reads the spell's line, as RTK's script says it to them, pays nothing, and nothing is drawn or left on the ghost. Red
    /// as <see cref="EachIsRefusedOnTheDeadForFree"/> is.</summary>
    [Theory]
    [InlineData("cursed_blade", "curse")]
    [InlineData("frost_sabre", "chill")]
    [InlineData("blood", "venom")]
    [InlineData("flamefang", "burn")]
    [InlineData("forsaken_staff", "blind")]
    public void AWeaponsSpellIsRefusedOnTheDeadToo(string item, string key) => With(Arena, key, (caster, target) =>
    {
        Assert.Equal(key, Content.WeaponProcFor(item)!.Value.Spell);
        caster.S.WithState(() => caster.C.Equipment.Add(new InvItem { Slot = 1, ItemId = Content.ItemByKey(item)!.Id }));
        Kill(target);
        var lines = new List<string>();
        for (int i = 0; lines.Count == 0; i++)
        {
            Assert.True(i < 2_000, $"{item} cast nothing in 2,000 swings");
            caster.S.WithState(() => { NextActionTick.SetValue(caster.S, 0L); ActionCount.SetValue(caster.S, 0); });
            caster.Out.Clear(); target.Out.Clear();
            caster.S.Receive(SessionFixture.Frame(ClientOp.Attack, new byte[] { 0 }));
            lines = SpellCastSupport.MiniTexts(caster.Out);
        }
        Assert.Equal((key == "blind" ? Curse : Lines[key].Line, Mana, ""), (string.Join(" | ", lines), caster.C.Mp, State(target.S)));
        foreach (var p in new[] { caster, target }) Assert.Empty(p.Out.BodiesOf(ServerOp.Effect));
        Assert.Empty(SpellCastSupport.MiniTexts(target.Out));
    });

    // ===== helpers =======================================================================================

    private sealed record Who(Session S, RecordingOutbound Out, Character C);

    /// <summary>The caster faces the target on the next tile.</summary>
    private void With(ushort map, string key, Action<Who, Who> body)
    {
        Who Player(int x, params string[] book)
        {
            var (s, o, ch) = _fx.PlayerWith($"GhostFoe{Interlocked.Increment(ref _serial)}", c =>
            {
                c.ClassName = "Mage"; c.Level = 99; c.MaxHp = 1_000; c.Hp = 1_000; c.MaxMp = Mana; c.Mp = Mana; c.Dir = 1;
                c.MapXs = 100; c.MapYs = 100;
                foreach (string k in book) c.Spells.Add(Content.SpellByKey(k)!.Id);
            }, map, (ushort)x, 40);
            return new Who(s, o, ch);
        }
        var caster = Player(16, key);
        var target = Player(17);
        try { body(caster, target); }
        finally { _fx.World.LeaveMap(target.S, map); _fx.World.LeaveMap(caster.S, map); }
    }

    private static void Refused(string what, string key, Who caster, Who target, string held, string? line = null)
    {
        string lines = string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out));
        Assert.True(lines == (line ?? Lines[key].Line) && caster.C.Mp == Mana && SpellCastSupport.AetherLeft(caster.S, key) == 0,
                    $"{what}: [{lines}], spent {Mana - caster.C.Mp}, a wait of {SpellCastSupport.AetherLeft(caster.S, key)} ms");
        Assert.True(State(target.S) == held && target.S.IsDead && !target.S.Poisoned && !target.S.Asleep,
                    $"{what}: [{held}] then [{State(target.S)}]");
        foreach (var p in new[] { caster, target })
            Assert.True(p.Out.BodiesOf(ServerOp.Effect).Count == 0 && p.Out.BodiesOf(ServerOp.Action).Count == 0, $"{what}: drawn");
        Assert.Empty(SpellCastSupport.MiniTexts(target.Out));
    }

    private static void DieUnderTheCast(string key, Who caster, Who target)
    {
        bool waited = false;
        for (int i = 0; !waited; i++)
        {
            Assert.True(i < 200, $"{key} never came to the target's monitor in 200 casts");
            SpellCastSupport.ClearAether(caster.S, key);
            caster.C.Mp = Mana;
            Exception? fault = null;
            var cast = new Thread(() => { try { Cast(caster, target); } catch (Exception e) { fault = e; } })
                       { IsBackground = true, Name = "caster" };
            target.S.WithState(() =>
            {
                cast.Start();
                bool Waiting() => (cast.ThreadState & ThreadState.WaitSleepJoin) != 0;
                Assert.True(SpinWait.SpinUntil(() => Waiting() || !cast.IsAlive, Bound), "the cast neither waited nor ended");
                waited = cast.IsAlive;
                if (waited) Kill(target);
            });
            Assert.True(cast.Join(Bound), "the cast never finished");
            Assert.Null(fault);
        }
    }

    private static void Kill(Who who)
    {
        who.S.ReceiveEnvironmentDamage(1_000_000, "A test.");
        Assert.True(who.S.IsDead);
        who.Out.Clear();
    }

    private static void Cast(Who caster, Who? target)
    {
        caster.S.WithState(() => { NextActionTick.SetValue(caster.S, 0L); ActionCount.SetValue(caster.S, 0); });
        caster.Out.Clear(); target?.Out.Clear();
        caster.S.Receive(SpellCastSupport.CastFrame(0, target?.S.PlayerId));
    }

    /// <summary>Every slot this player holds; "" for none.</summary>
    private static string State(Session s)
    {
        string state = "";
        s.WithState(() =>
        {
            foreach (var b in (System.Collections.IEnumerable)Private("_buffs").GetValue(s)!)
                state += string.Join("/", new[] { "Key", "Category", "Amount", "Expires" }.Select(f => b.GetType().GetField(f)!.GetValue(b))) + " ";
        });
        return state;
    }
}
