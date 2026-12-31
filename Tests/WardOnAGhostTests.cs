using System.Reflection;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// Sanctuary, Harden Armor, Bolster and their versions, twenty spells, are refused on a dead player, for free (the project owner,
/// 2026-12-31, as RTK). They used to land on a ghost for their whole price: the slot, the graphic and the ghost's line, and
/// nothing complained.
/// <para>RTK asks <c>target.state == 1</c> after the mana and before the slot (<see cref="Lines"/>; paths under
/// <c>rtklua/Accepted/Spells/</c>). Ensure and its three versions share Bolster's verb and slot and have no RTK script, and Valor
/// is not in the decision: those land on a ghost as they did.</para>
/// <para>Every cast is the real 0x0F frame, and nothing waits or rolls.</para>
/// </summary>
[Collection("world")]
public sealed class WardOnAGhostTests
{
    private const ushort Town = 64705, Arena = 3018;   // content-free; PvP on and no spawns
    private const uint Mana = 50_000;
    private const string Sanctuary = "You can't cast that now.", Harden = "That is no longer useful.", Bolster = "It doesn't work.",
                         Taken = "Another spell of that type is already in effect.";

    private static readonly FieldInfo NextActionTick = Private("_nextActionTick"), ActionCount = Private("_actionCount");
    private static FieldInfo Private(string name) =>
        typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public WardOnAGhostTests(SessionFixture fx) => _fx = fx;

    private static readonly Dictionary<string, (string Line, string Rtk)> Lines = new()
    {
        ["sanctuary_mage"]         = (Sanctuary, "mage/sanctuary.lua:19-20"),
        ["protect_soul_mage"]      = (Sanctuary, "mage/sanctuary.lua:79-80"),
        ["guard_life_mage"]        = (Sanctuary, "mage/sanctuary.lua:139-140"),
        ["magic_shield_mage"]      = (Sanctuary, "mage/sanctuary.lua:199-200"),
        ["sanctuary_poet"]         = (Sanctuary, "poet/sanctuary.lua:19-20"),
        ["protect_soul_poet"]      = (Sanctuary, "poet/sanctuary.lua:83-84"),
        ["guard_life_poet"]        = (Sanctuary, "poet/sanctuary.lua:146-147"),
        ["magic_shield_poet"]      = (Sanctuary, "poet/sanctuary.lua:209-210"),
        ["harden_armor_mage"]      = (Harden, "mage/harden_armor.lua:19-20"),
        ["thicken_skin_mage"]      = (Harden, "mage/harden_armor.lua:81-82"),
        ["shield_of_life_mage"]    = (Harden, "mage/harden_armor.lua:143-144"),
        ["elemental_armor_mage"]   = (Harden, "mage/harden_armor.lua:205-206"),
        ["harden_armor_poet"]      = (Harden, "poet/harden_armor.lua:18-19"),
        ["thicken_skin_poet"]      = (Harden, "poet/harden_armor.lua:79-80"),
        ["shield_of_life_poet"]    = (Harden, "poet/harden_armor.lua:140-141"),
        ["elemental_armor_poet"]   = (Harden, "poet/harden_armor.lua:201-202"),
        ["bolster_poet"]           = (Bolster, "poet/bolster.lua:15-16"),
        ["dark_armor_poet"]        = (Bolster, "poet/bolster.lua:72-73"),
        ["life_armor_poet"]        = (Bolster, "poet/bolster.lua:129-130"),
        ["armor_of_elements_poet"] = (Bolster, "poet/bolster.lua:186-187"),
    };

    public static TheoryData<string> TheTwenty { get { var d = new TheoryData<string>(); foreach (string k in Lines.Keys) d.Add(k); return d; } }

    /// <summary>Each of the twenty at a ghost, aimed and by the faced tile, in a town and on a PvP map, with the slot free and with it
    /// taken: its line, no mana, no pose, no graphic, no slot, and not a word to the ghost. Red with the test out of
    /// <c>verbs.ward</c> (the wards: a taken slot answers first) or out of <c>Session.TakeSanctuary</c>.</summary>
    [Theory]
    [MemberData(nameof(TheTwenty))]
    public void EachIsRefusedOnTheDeadForFree(string key)
    {
        foreach (ushort map in new[] { Town, Arena })
            foreach (bool taken in new[] { false, true })
                foreach (bool aimed in new[] { true, false })
                    With(map, key, (caster, target) =>
                    {
                        Kill(target);
                        if (taken) Fill(target.S, key);
                        string held = State(target.S);
                        Assert.Equal(taken, held.Length > 0);
                        Cast(caster, aimed ? target : null);
                        string what = $"{key} ({Lines[key].Rtk}) on map {map}, slot {(taken ? "taken" : "free")}, {(aimed ? "aimed" : "faced")}";
                        Assert.True(string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out)) == Lines[key].Line && caster.C.Mp == Mana,
                                    $"{what}: [{string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out))}], spent {Mana - caster.C.Mp}");
                        Assert.True(State(target.S) == held && target.S.IsDead, $"{what}: [{held}] then [{State(target.S)}]");
                        foreach (var p in new[] { caster, target })
                            Assert.True(p.Out.BodiesOf(ServerOp.Effect).Count == 0 && p.Out.BodiesOf(ServerOp.Action).Count == 0, $"{what}: drawn");
                        Assert.Empty(SpellCastSupport.MiniTexts(target.Out));
                    });
    }

    /// <summary>The mana is asked first, of a caster aiming at a ghost too.</summary>
    [Theory]
    [MemberData(nameof(TheTwenty))]
    public void ShortOfManaIsRefusedFirst(string key) => With(Town, key, (caster, target) =>
    {
        Kill(target);
        caster.C.Mp = 29;
        Cast(caster, target);
        Assert.Equal(("You do not have enough mana.", 29u), (string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out)), caster.C.Mp));
    });

    /// <summary>On the living each lands as it did, and is refused over itself in the line it had: the price once, one graphic over the
    /// target, the target told who cast it. Red with the ghost's line said of everyone.</summary>
    [Theory]
    [MemberData(nameof(TheTwenty))]
    public void TheLivingAreAsTheyWere(string key) => With(Town, key, (caster, target) =>
    {
        string name = Content.SpellByKey(key)!.Name;
        Cast(caster, target);
        uint price = Mana - caster.C.Mp;
        Assert.Equal((uint)(Lines[key].Line == Sanctuary ? 60 : Lines[key].Line == Harden ? 30 : 1_000), price);
        Assert.Equal($"You cast {name}.", string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out)));
        Assert.Equal($"{caster.C.Name} casts {name} on you.", string.Join(" | ", SpellCastSupport.MiniTexts(target.Out)));
        Assert.Single(target.Out.BodiesOf(ServerOp.Effect));
        string held = State(target.S);
        Assert.NotEqual("", held);
        Cast(caster, target);
        Assert.Equal((Taken, Mana - price, held), (string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out)), caster.C.Mp, State(target.S)));
    });

    /// <summary>Ensure and its three versions, in Bolster's own slot, and Valor still land on a ghost, for their price. Red with
    /// the ghost's line given to the whole bolsters slot, or to every buff.</summary>
    [Theory]
    [InlineData("ensure_poet")]
    [InlineData("spirit_shield_poet")]
    [InlineData("soul_guard_poet")]
    [InlineData("rock_blessing_poet")]
    [InlineData("valor_poet")]
    public void TheOthersStillLandOnTheDead(string key) => With(Town, key, (caster, target) =>
    {
        Kill(target);
        Cast(caster, target);
        Assert.Contains($"You cast {Content.SpellByKey(key)!.Name}.", SpellCastSupport.MiniTexts(caster.Out));
        Assert.True(caster.C.Mp < Mana && State(target.S).Contains(key), $"spent {Mana - caster.C.Mp}, [{State(target.S)}]");
    });

    /// <summary>One who dies after the cast found them alive, and before it writes: the step that writes asks again, inside their own
    /// monitor, so nothing is written, drawn or said, and it answers the verb, which has not charged yet. Red with that second
    /// test out of <c>Session.TakeWard</c>; a Sanctuary asks only there.</summary>
    [Theory]
    [MemberData(nameof(TheTwenty))]
    public void OneWhoDiesInBetweenGetsNothing(string key) => With(Town, key, (caster, target) =>
    {
        var ctx = new SpellContext(caster.S, Content.SpellByKey(key)!, target.S.PlayerId, null);
        bool ward = Lines[key].Line != Sanctuary, found = false;
        caster.S.WithState(() => found = ward ? ctx.wardTarget("ally") && !ctx.wardTargetIsDead() : ctx.buffTarget("target"));
        Assert.True(found);
        Kill(target);
        caster.Out.Clear();
        string got = "";
        caster.S.WithState(() => got = ward ? ctx.applyWard(Content.SpellParams[key]["category"], "armor", -4, 60_000, livingOnly: true).ToString()
                                            : ctx.applyDeduction(0.5, 60_000));
        Assert.Equal((ward ? "False" : "dead", ""), (got, State(target.S)));
        foreach (var p in new[] { caster, target })
        {
            Assert.Empty(p.Out.BodiesOf(ServerOp.Effect));
            Assert.Empty(SpellCastSupport.MiniTexts(p.Out));
        }
    });

    private static readonly FieldInfo WardPc = Private("_wardPc"), BuffPc = Private("_buffPc");
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);   // a hang's bound, never a wait on a healthy run

    /// <summary>The same death under the whole cast, so that the verb's own half is asked too: it says the refusal's line, and
    /// charges, poses and says "You cast X." only after the write has landed. This thread holds the target's monitor. The
    /// caster's real 0x0F frame runs on another, finds the target alive and stops at that monitor, in the step that writes
    /// (<c>Session.TakeWard</c>, <c>Session.TakeSanctuary</c>): nothing between the target found and that step waits. Then
    /// the target dies and the monitor is let go. No sleep and no race: the order is the same on a busy machine.
    /// <para>Red for the two wards with the debit in <c>verbs.ward</c> before <c>applyWard</c>, with its refusal ignored, or
    /// with <c>livingOnly</c> passed false; for the Sanctuary with the debit in <c>apply_buff</c> before
    /// <c>applyDeduction</c>.</para></summary>
    [Theory]
    [InlineData("harden_armor_poet")]
    [InlineData("bolster_poet")]
    [InlineData("sanctuary_poet")]
    public void OneWhoDiesUnderTheCastCostsNothing(string key) => With(Town, key, (caster, target) =>
    {
        FieldInfo found = Lines[key].Line == Sanctuary ? BuffPc : WardPc;
        Exception? fault = null;
        bool waited = false;
        var cast = new Thread(() => { try { Cast(caster, target); } catch (Exception e) { fault = e; } })
                   { IsBackground = true, Name = "caster" };
        target.S.WithState(() =>
        {
            cast.Start();
            waited = SpinWait.SpinUntil(() => (cast.ThreadState & ThreadState.WaitSleepJoin) != 0
                                              && ReferenceEquals(found.GetValue(caster.S), target.S), Bound);
            Kill(target);
        });
        Assert.True(cast.Join(Bound), "the cast never finished");
        Assert.Null(fault);
        Assert.True(waited, "the cast never stopped at the target's monitor");
        Assert.Equal((Lines[key].Line, Mana, "", true),
                     (string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out)), caster.C.Mp, State(target.S), target.S.IsDead));
        foreach (var p in new[] { caster, target })
            Assert.True(p.Out.BodiesOf(ServerOp.Effect).Count == 0 && p.Out.BodiesOf(ServerOp.Action).Count == 0, "drawn");
        Assert.Empty(SpellCastSupport.MiniTexts(target.Out));
    });

    // ===== helpers =======================================================================================

    private sealed record Who(Session S, RecordingOutbound Out, Character C);

    /// <summary>The caster faces the target on the next tile.</summary>
    private void With(ushort map, string key, Action<Who, Who> body)
    {
        Who Player(int x, params string[] book)
        {
            var (s, o, ch) = _fx.PlayerWith($"GhostWard{Interlocked.Increment(ref _serial)}", c =>
            {
                c.ClassName = "Poet"; c.Level = 99; c.MaxHp = 1_000; c.Hp = 1_000; c.MaxMp = Mana; c.Mp = Mana; c.Dir = 1;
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

    private static void Kill(Who who)
    {
        who.S.ReceiveEnvironmentDamage(1_000_000, "A test.");
        Assert.True(who.S.IsDead);
        who.Out.Clear();
    }

    /// <summary>The spell's own slot, filled on a ghost by a writer that does not ask whether they live.</summary>
    private static void Fill(Session s, string key)
    {
        if (Lines[key].Line == Sanctuary) s.ApplySanctuaryDeduction(0.5, 600_000, "Sanctuary");
        else s.ReceiveCurse("armor", -10, 600_000, "held_before", "Held before", Content.SpellParams[key]["category"]);
    }

    private static void Cast(Who caster, Who? target)
    {
        caster.S.WithState(() => { NextActionTick.SetValue(caster.S, 0L); ActionCount.SetValue(caster.S, 0); });
        caster.Out.Clear(); target?.Out.Clear();
        caster.S.Receive(SpellCastSupport.CastFrame(0, target?.S.PlayerId));
    }

    /// <summary>Every slot this player holds, and their sanctuary; "" for none.</summary>
    private static string State(Session s)
    {
        string state = "";
        s.WithState(() =>
        {
            foreach (var b in (System.Collections.IEnumerable)Private("_buffs").GetValue(s)!)
                state += string.Join("/", new[] { "Key", "Category", "Amount", "Expires" }.Select(f => b.GetType().GetField(f)!.GetValue(b))) + " ";
            if (s.SancDeductActive) state += $"sanctuary {s.SancDeductName}/{s.SancDeductUntil}";
        });
        return state;
    }
}
