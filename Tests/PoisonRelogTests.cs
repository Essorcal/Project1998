using System.Reflection;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;
using static Tests.Support.RelogSupport;

namespace Tests;

/// <summary>
/// A poison on a player goes on after a relog for the time it had left at the logout (the project owner, 2026-12-30, "As RTK").
/// Only its slot used to be saved: a relog ended the damage, and the game still counted the player as poisoned, so a new poison did
/// nothing to them until the old one would have ended. Nothing logged and nothing looked wrong.
/// <para>RTK stops the player's timers at the disconnect (<c>rtk/src/map/clif.c:10946</c>) and saves each duration as time left, with
/// no caster (<c>rtk/src/char/char_db.c:640</c>, <c>:1380</c>).</para>
/// <para>Each poison is laid by its own route: the caster's real 0x0F frame, a creature's spell, a trap's step. The logout is the
/// real teardown; the time away is moved, not waited for.</para>
/// </summary>
[Collection("world")]
public sealed class PoisonRelogTests
{
    private const ushort Arena = 3018;   // PvP on, no spawns
    private const uint Vita = 50_000;
    private const long Day = 86_400_000;
    private const string CreaturePoison = "a creature's";

    private static readonly FieldInfo Until = Field("_poisonUntil"), Next = Field("_poisonNextTick"), PerTick = Field("_poisonPerTick"),
        By = Field("_poisonBy"), Frozen = Field("_waitsFrozenAt"), NextAction = Field("_nextActionTick"), Actions = Field("_actionCount"),
        Dirty = Field("_dirty"), Leaving = Field("_leaving"), Anim = Field("_poisonFxAnim");
    private static readonly FieldInfo[] Rule = { PerTick, Anim, Field("_poisonTickMin"), Field("_poisonTickMax"),
        Field("_poisonLineEven"), Field("_poisonNoLine"), Field("_poisonSkipsLast"), Field("_poisonEndLine") };

    private readonly SessionFixture _fx;
    private static int _serial;
    public PoisonRelogTests(SessionFixture fx) => _fx = fx;

    public static TheoryData<string> Poisons => new()
    {
        "venom_mage", "spirits_leech_mage", "snake_bite_mage", "corruption_mage", "venom", "burn",
        CreaturePoison, World.ToxicSprayTrap, World.PoisonDartKey,
    };

    // ===== it goes on ====================================================================================

    /// <summary>Every poison a player can carry, a day away. What is left is what was left at the logout; its damage, its graphic, its
    /// lines, its beat and its last-tick rule are the same, to the next beat; the slot, and so the profile's line, ends with it. A
    /// beat after the relog is a beat before it, but that nobody is marked by it. Red with <c>RestoreHeld</c>'s poison half out (no beat),
    /// with the slot left to the clock (gone after a day), and with any of the numbers left out of <c>CaptureHeld</c>.</summary>
    [Theory]
    [MemberData(nameof(Poisons))]
    public void ItGoesOnForTheTimeLeftAtTheLogout(string poison) => Poisoned(poison, (v, by) =>
    {
        var rule = Rules(v.S);
        var beat = Beat(v);
        Assert.Equal((by, by), (Read<uint>(v.S, By), beat.Foe));
        string key = Slot(v.S, "venoms").Key;

        LogOut(v.S);
        long left = Read<long>(v.S, Until) - Read<long>(v.S, Frozen), toNext = Read<long>(v.S, Until) - Read<long>(v.S, Next);
        Assert.True(left > 0);
        Away(_fx, v.C.Name, Day);
        var back = LogIn(_fx, v.C.Name, Arena);
        var b = new Who(back.S, back.Out, back.C);
        try
        {
            Assert.True(b.S.Poisoned);
            Assert.InRange(Read<long>(b.S, Until), back.From + left, back.To + left);
            Assert.Equal(toNext, Read<long>(b.S, Until) - Read<long>(b.S, Next));
            Assert.Equal((key, Read<long>(b.S, Until)), Slot(b.S, "venoms"));
            Assert.Equal(rule, Rules(b.S));

            b.C.Hp = Vita;
            var after = Beat(b);
            Assert.Equal((beat.Took, beat.Lines, beat.Graphics), (after.Took, after.Lines, after.Graphics));
            Assert.True(after.Took > 0);
            Assert.Equal((0u, 0u), (Read<uint>(b.S, By), after.Foe));

            b.Out.Clear();
            b.S.TickPoison(Read<long>(b.S, Until));   // its time is up
            Assert.Equal((false, ("", 0L)), (b.S.Poisoned, Slot(b.S, "venoms")));
            Assert.Equal(poison is World.ToxicSprayTrap or World.PoisonDartKey ? Array.Empty<string>() : new[] { "The poison passes." },
                         SpellCastSupport.MiniTexts(b.Out));
        }
        finally { _fx.World.LeaveMap(b.S, Arena); }
    });

    /// <summary>After the relog the last tick is still the poison's own (1 vita left, or nothing taken by a Poison dart trap's), a
    /// ward still blocks a tick, another poison is refused while this one runs, and a cure ends it: no beat after it and the slot free.
    /// Red with the last-tick rule left out of <c>CaptureHeld</c> (the dart).</summary>
    [Theory]
    [MemberData(nameof(Poisons))]
    public void TheRulesOfAPoisonHoldAfterTheRelog(string poison) => Poisoned(poison, (v, _) =>
    {
        LogOut(v.S);
        var back = LogIn(_fx, v.C.Name, Arena);
        var b = new Who(back.S, back.Out, back.C);
        try
        {
            uint figure = (uint)Read<int>(b.S, PerTick);
            b.C.Hp = figure;
            Beat(b);
            Assert.Equal(poison == World.PoisonDartKey ? figure : 1u, b.C.Hp);

            b.C.Hp = Vita;
            b.S.ItemSetStatus("harden_body_poet", 60_000);
            Assert.Equal(0u, Beat(b).Took);

            long end = Read<long>(b.S, Until);
            b.S.SpringSetTrap("poison", 1);
            Assert.Equal((figure, end), ((uint)Read<int>(b.S, PerTick), Read<long>(b.S, Until)));

            b.S.WithState(() => b.S.LuaCureCategory("venoms"));
            Assert.Equal((false, ("", 0L), 0u), (b.S.Poisoned, Slot(b.S, "venoms"), Beat(b).Took));
        }
        finally { _fx.World.LeaveMap(b.S, Arena); }
    });

    /// <summary>No relog makes it longer: the row says what was left when the character left, whichever end wrote it, and a login
    /// starts from that. By a logout, by the next login's kick of the session parked after one, ten minutes later (its second write
    /// says what the first did), and by a second login while the first is on. Red with the capture counting from now for a session
    /// that has ended (the parked session's poison has run out by the clock and is not in the row).</summary>
    [Fact]
    public void ARelogNeverMakesItLonger() => Poisoned(World.PoisonDartKey, (v, _) =>
    {
        long left = long.MaxValue;
        var on = v.S;
        foreach (string end in new[] { "logout", "logout, then a kick", "second login", "logout" })
        {
            long until = Read<long>(on, Until), before = Environment.TickCount64;
            if (end == "second login") Assert.True(on.KickForReplacement());
            else LogOut(on);
            long after = Environment.TickCount64, first = Row(_fx, v.C.Name).StatusFlags["held.poison.left"];
            Assert.InRange(first, until - after, until - before);
            if (end == "logout, then a kick")
            {
                Pass(on, 600_000);
                Assert.True(on.KickForReplacement());
                Assert.Equal(first, Row(_fx, v.C.Name).StatusFlags["held.poison.left"]);
            }
            Assert.True(first <= left, $"{end}: {first} ms left, {left} before");
            left = first;
            _fx.World.LeaveMap(on, Arena);
            var back = LogIn(_fx, v.C.Name, Arena);
            Assert.InRange(Read<long>(back.S, Until), back.From + left, back.To + left);
            on = back.S;
        }
        _fx.World.LeaveMap(on, Arena);
    });

    // ===== when it does not beat =========================================================================

    /// <summary>No beat before the arrival has put the player on a map, however overdue, and then one on the next heartbeat. The
    /// first half is a guard: the heartbeat asks only those on a map. The second is red with <c>World.FlushTick</c> not calling
    /// <c>TickPoison</c>.</summary>
    [Fact]
    public void NoBeatBeforeThePlayerHasArrived() => Poisoned(World.PoisonDartKey, (v, _) =>
    {
        LogOut(v.S);
        var (s, _, c, _, _) = Load(_fx, v.C.Name);
        s.WithState(() => Next.SetValue(s, 0L));
        c.Hp = Vita;
        _fx.World.RegenClockMsForTest = 0;   // the 25 s regeneration, on the beat below, would give back more than the dart takes
        _fx.World.TickOnceForTest();
        Assert.Equal((Vita, true), (c.Hp, s.Poisoned));
        _fx.World.EnterMap(s, Arena);
        try
        {
            _fx.World.TickOnceForTest();
            Assert.True(c.Hp < Vita, "no beat once on the map");
        }
        finally { _fx.World.LeaveMap(s, Arena); }
    });

    /// <summary>No beat, and no end, on a player who is leaving (a teardown that has let go of its monitor) or whom a second login has
    /// replaced, though the heartbeat still holds them: what they left with stands. And no new poison on one. Red with the test taken
    /// out of <c>Session.TickPoison</c>, or of <c>Session.ReceivePoison</c>.</summary>
    [Theory]
    [InlineData("leaving")]
    [InlineData("replaced")]
    public void NothingHappensToOneWhoHasGone(string how) => Poisoned("venom_mage", (v, _) =>
    {
        if (how == "replaced") Assert.True(v.S.KickForReplacement());
        else v.S.WithState(() => Leaving.SetValue(v.S, true));
        long until = Read<long>(v.S, Until);
        v.C.Hp = Vita;
        v.Out.Clear();
        v.S.WithState(() => Next.SetValue(v.S, 0L));
        v.S.TickPoison();
        v.S.TickPoison(until + 1);
        v.S.ReceivePoison(0, 1_000, 0, 0, "burn", "Burn", perTick: 7);
        Assert.Equal((Vita, until), (v.C.Hp, Read<long>(v.S, Until)));
        Assert.Equal("venom_mage", Slot(v.S, "venoms").Key);
        Assert.Empty(v.Out.Frames);
    });

    // ===== the row =======================================================================================

    /// <summary>A poison whose time is up at the logout is not in the row and does not come back.</summary>
    [Fact]
    public void OneThatHasRunOutDoesNotComeBack() => Poisoned("venom_mage", (v, _) =>
    {
        Pass(v.S, Day);
        LogOut(v.S);
        var row = Row(_fx, v.C.Name);
        Assert.DoesNotContain(row.StatusFlags.Keys, k => k.StartsWith("held.", StringComparison.Ordinal));
        Assert.DoesNotContain(row.Buffs, b => b.Category == "venoms");
        var (s, _, _, _, _) = Load(_fx, v.C.Name);
        Assert.False(s.Poisoned);
    });

    /// <summary>The clock stops for a poison alone: after an hour away a ward of half an hour is gone, a curse of an hour and a half
    /// has half an hour left, and the poison has what it had. Red with either given back the hour.</summary>
    [Fact]
    public void EveryOtherEffectsClockRunsOn() => Poisoned("venom_mage", (v, _) =>
    {
        v.S.ReceiveCurse("armor", 10, 5_400_000, "vex_mage", "Vex", "curses");
        v.S.ItemSetStatus("harden_body_poet", 1_800_000);
        LogOut(v.S);
        Away(_fx, v.C.Name, 3_600_000);
        var (s, _, _, _, _) = Load(_fx, v.C.Name);
        var (curse, until) = Slot(s, "curses");
        Assert.Equal((true, "vex_mage", false), (s.Poisoned, curse, s.DamageImmune));
        Assert.InRange(until - Environment.TickCount64, 1_800_000 - 60_000, 1_800_000 + 1_000);
    });

    /// <summary>A row of the server before this one, which saved the slot alone: it loads, and the slot runs out by the clock with no
    /// beats, as it did there. A row of this one is in that server's form: the same members and no others (its loader refuses a member
    /// it does not know), the slot with the end that server reads, and every number beside it long past as the expiry that server
    /// takes it for, so it is dropped there. Red with a member added to <c>TimedEffects</c> or <c>SavedBuff</c>.</summary>
    [Fact]
    public void RowsPassBothWaysBetweenThisServerAndTheOneBefore() => Poisoned("venom_mage", (v, _) =>
    {
        LogOut(v.S);
        var row = Row(_fx, v.C.Name);
        long clock = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.True(row.Buffs.Single(b => b.Category == "venoms").Until > clock);
        var held = row.StatusFlags.Where(f => f.Key.StartsWith("held.", StringComparison.Ordinal)).ToList();
        Assert.Equal(7, held.Count);
        Assert.All(held, f => Assert.InRange(f.Value, 0, int.MaxValue));
        Assert.Equal("BackstabUntil Buffs CrRageTier CunningMult CunningUntil FlankUntil FourWayUntil MorphColor MorphKey MorphLook " +
                     "MorphUntil RageAmount RageName RageUntil SancMult SancName SancUntil StatusFlags StealthName StealthUntil",
                     Members(typeof(TimedEffects)));
        Assert.Equal("Amount Category Key Name Stat Until", Members(typeof(SavedBuff)));

        EditRow(_fx, v.C.Name, e => { foreach (var f in held) e.StatusFlags.Remove(f.Key); });
        var (s, _, c, _, _) = LogIn(_fx, v.C.Name, Arena);
        try
        {
            c.Hp = Vita;
            s.TickPoison();
            Assert.Equal((false, "venom_mage", Vita), (s.Poisoned, Slot(s, "venoms").Key, c.Hp));
        }
        finally { _fx.World.LeaveMap(s, Arena); }
    });

    private static string Members(Type type) => string.Join(" ", type.GetMembers(BindingFlags.Public | BindingFlags.Instance)
        .Where(m => m is FieldInfo or PropertyInfo).Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal));

    /// <summary>What a crash finds. A poison is written with the next autosave, and again within a minute while it runs, though
    /// nothing else has changed; once it has ended, by a cure or by its time, the next autosave writes the row without it. Red with
    /// <c>MarkDirty</c> out of <c>ReceivePoison</c> or <c>CurePoison</c>, and with <c>WaitRunning</c> not asking for a
    /// poison.</summary>
    [Theory]
    [InlineData("cure")]
    [InlineData("time")]
    public void TheRowIsNeverLongBehind(string end) => Poisoned("venom_mage", (v, _) =>
    {
        Assert.True(Read<bool>(v.S, Dirty));
        v.S.WithState(() => v.S.FlushNow());
        long first = Row(_fx, v.C.Name).StatusFlags["held.poison.left"];
        Assert.False(Read<bool>(v.S, Dirty));

        Pass(v.S, Session.WaitSaveMs);
        v.S.WithState(() => v.S.FlushFromSweep(Environment.TickCount64));
        Assert.True(Row(_fx, v.C.Name).StatusFlags["held.poison.left"] <= first - Session.WaitSaveMs, "not written again");

        if (end == "cure") v.S.WithState(() => v.S.LuaCureCategory("venoms"));
        else v.S.TickPoison(Read<long>(v.S, Until));
        Assert.True(Read<bool>(v.S, Dirty));
        v.S.WithState(() => v.S.FlushNow());
        Assert.False(Row(_fx, v.C.Name).StatusFlags.ContainsKey("held.poison.left"));
    });

    // ===== helpers =======================================================================================

    private sealed record Who(Session S, RecordingOutbound Out, Character C);
    private sealed record Landed(uint Took, string Lines, string Graphics, uint Foe);

    /// <summary>A player on the Savage Arena with <paramref name="poison"/> laid on them by its own route, and who laid it (0 for a
    /// creature).</summary>
    private void Poisoned(string poison, Action<Who, uint> body)
    {
        bool spell = Content.SpellByKey(poison) is not null && poison is not (World.ToxicSprayTrap or World.PoisonDartKey);
        var v = Player("Victim", 12);
        var by = Player("Poisoner", 14, spell ? new[] { poison } : Array.Empty<string>());
        var clock = Session.PoisonLineClock;
        Session.PoisonLineClock = () => 2;   // an even second, where Toxic spray speaks
        try
        {
            if (poison == CreaturePoison)
                v.S.ApplyMobSpell(new Mob(9_001, 1, 13, 16, "Rat", 10), new Content.MobSpellDef(
                    MobKey: "test_rat", Name: "Venom", Effect: "poison", Chance: 1, EveryMs: 0, Range: 1, Amount: 0, Stat: "",
                    Category: "venoms", DurationMs: 160_000, Anim: 1, Sound: 0, Say: "", PerTick: 30, TickMinMs: 1_000, TickMaxMs: 4_000));
            else if (poison == World.ToxicSprayTrap) v.S.SpringSpyTrap(poison, by.S.PlayerId);
            else if (poison == World.PoisonDartKey) v.S.SpringSetTrap("poison", by.S.PlayerId);
            for (int i = 0; spell && !v.S.Poisoned; i++)
            {
                Assert.True(i < 60, $"{poison} did not land in 60 casts");
                by.S.WithState(() => { NextAction.SetValue(by.S, 0L); Actions.SetValue(by.S, 0); });
                SpellCastSupport.ClearAether(by.S, poison);
                by.S.Receive(SpellCastSupport.CastFrame(0, v.S.PlayerId));
            }
            Assert.True(v.S.Poisoned, $"{poison} did not land");
            body(v, poison == CreaturePoison ? 0 : by.S.PlayerId);
        }
        finally
        {
            Session.PoisonLineClock = clock;
            _fx.World.LeaveMap(v.S, Arena); _fx.World.LeaveMap(by.S, Arena);
        }
    }

    private Who Player(string stem, int x, params string[] book)
    {
        var (s, o, ch) = _fx.PlayerWith($"PoisonRelog{stem}{Interlocked.Increment(ref _serial)}", c =>
        {
            c.ClassName = "Mage"; c.Level = 99; c.Will = 3; c.Ac = 0;
            c.MaxHp = Vita; c.Hp = Vita; c.MaxMp = 50_000; c.Mp = 50_000; c.Map = Arena;
            c.MapXs = 100; c.MapYs = 100;
            foreach (string key in book) c.Spells.Add(Content.SpellByKey(key)!.Id);
        }, Arena, (ushort)x, 16);
        return new Who(s, o, ch);
    }

    private static string Rules(Session s) => s.WithState(() => string.Join(" ", Rule.Select(f => f.GetValue(s))));

    /// <summary>One beat, made due, and what it did; the next is due when it was before.</summary>
    private static Landed Beat(Who w)
    {
        long next = Read<long>(w.S, Next);
        uint before = w.C.Hp;
        w.Out.Clear();
        w.S.WithState(() => Next.SetValue(w.S, 0L));
        w.S.TickPoison();
        w.S.WithState(() => Next.SetValue(w.S, next));
        return new Landed(before - w.C.Hp, string.Join(" | ", SpellCastSupport.MiniTexts(w.Out)),
            string.Join(" ", w.Out.BodiesOf(ServerOp.Effect).Select(b => b[4])), w.S.PvpFoeId);
    }
}
