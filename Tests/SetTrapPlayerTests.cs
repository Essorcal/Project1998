using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;
using static Tests.Support.TrapSupport;

namespace Tests;

/// <summary>
/// Set Trap's eight kinds spring on a player, on a PvP map only (the project owner, 2026-12-29: "All seven, as RTK", and
/// "Poison, as the script says"). Before, no player ever sprang one. The scripts are
/// <c>RTK-Server/rtklua/Accepted/NPCs/trap/rogue_traps/</c>: each <c>click</c> returns for a ghost (<c>block.state == 1</c>) and
/// for <c>not block:canPK(block)</c>, this server's PvP map, and leaves its trap where it is.
///
/// <para>Every trap is sprung by the player's own walk frame on Panjai Arena (3046). Nothing waits: a deadline is read, or a
/// beat is made due.</para>
/// </summary>
[Collection("world")]
public sealed class SetTrapPlayerTests
{
    private const uint Vita = 100_000;
    /// <summary>Slack on a time read straight after the step.</summary>
    private const long SlackMs = 5_000;
    private const string Stepped = "You stepped on a trap!";

    private static FieldInfo Private(string name) => typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo PoisonNextTick = Private("_poisonNextTick"), PoisonPerTick = Private("_poisonPerTick"),
        PoisonBy = Private("_poisonBy"), SleepUntil = Private("_sleepUntil"), SleepFxNext = Private("_sleepFxNext"),
        Amp = Private("_dmgAmp"), AmpUntil = Private("_dmgAmpUntil"), Leaving = Private("_leaving"), Replaced = Private("_replaced"),
        SleepFxEvery = Private("_sleepFxEvery"), Markers = Private("_trapMarkers");

    private readonly SessionFixture _fx;
    private static int _serial;
    public SetTrapPlayerTests(SessionFixture fx) => _fx = fx;

    public static TheoryData<string> Kinds => new() { "dart", "repeating", "spear", "death", "snare", "flash", "sleep", "poison" };

    /// <summary>One player at the start of a run with a trap on the next tile.</summary>
    private sealed record Walker(Session S, RecordingOutbound Out, Character C, int X, int Y, ushort Map)
    {
        public string Said => Lines(Out);
        public List<int> Drawn => Effects(Out, S.PlayerId);
    }

    private Walker Beside(string kind, int skip = 0, ushort map = Arena, uint hp = Vita, Action<Character>? configure = null,
                          Action<Session>? before = null, uint? owner = Owner)
    {
        var (x, y) = OpenRun(map, skip);
        var (s, o, c) = _fx.PlayerWith($"TrapWalker{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.Level = 50; ch.Ac = 0; ch.Dir = 1;
            ch.MaxHp = Vita; ch.Hp = hp; ch.MaxMp = 1_000; ch.Mp = 1_000;
            Size(ch, map);
            configure?.Invoke(ch);
        }, map, (ushort)x, (ushort)y);
        before?.Invoke(s);
        _fx.World.PlaceTrap(map, (ushort)(x + 1), (ushort)y, kind, owner ?? s.PlayerId);
        o.Clear();
        return new Walker(s, o, c, x, y, map);
    }

    private void With(Walker w, Action<Walker> body)
    {
        try { body(w); }
        finally { ClearTraps(_fx.World, w.Map); _fx.World.LeaveMap(w.S, w.Map); }
    }

    private int TrapsLeft(Walker w) => TrapsAt(_fx.World, w.Map, w.X + 1, w.Y);

    // ===== where it springs =====================================================================================

    /// <summary>It springs on a player alive on a PvP map: "You stepped on a trap!" first and the trap gone, its owner's own
    /// step included, as Spy kit's traps. Red with the eight taken out of <c>World.CheckPlayerTrapTrigger</c>'s filter.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public void ItSpringsOnAPvpMapOnItsOwnerToo(string kind)
    {
        Assert.True(Content.IsPvpMap(Arena));
        foreach (uint? owner in new uint?[] { Owner, null })
            With(Beside(kind, owner: owner), w =>
            {
                Walk(w.S, East);
                Assert.True(w.S.PlayerX == w.X + 1 && TrapsLeft(w) == 0 && w.Said.StartsWith(Stepped), $"traps {TrapsLeft(w)}, [{w.Said}]");
            });
    }

    /// <summary>Off a PvP map, as a ghost, while logging out or once replaced by a second login, the player walks on, nothing is
    /// said or done, and the trap stays: whoever spotted it still sees its marker, and the next creature springs it. Red with
    /// the PvP test, the ghost test or the leaving test taken out of <c>World.CheckPlayerTrapTrigger</c>.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public void ElsewhereItStaysForTheNextCreature(string kind)
    {
        ushort field = SessionFixture.FreshMap();
        Assert.False(Content.IsPvpMap(field));
        var cases = new (string What, ushort Map, uint Hp, FieldInfo? Latch, object? On, object? Off)[]
        {
            ("off PvP", field, Vita, null, null, null), ("ghost", Arena, 0, null, null, null),
            ("leaving", Arena, Vita, Leaving, true, false), ("replaced", Arena, Vita, Replaced, 1, 0),
        };
        foreach (var (what, map, hp, latch, on, off) in cases)
            With(Beside(kind, map: map, hp: hp), w =>
            {
                var trap = Assert.Single(_fx.World.TrapsNear(map, w.X + 1, w.Y, 0));
                var (rogue, _, _) = _fx.PlayerWith($"TrapSpotter{Interlocked.Increment(ref _serial)}",
                    c => { c.ClassName = "Rogue"; Size(c, map); }, map, (ushort)(w.X + 3), (ushort)w.Y);
                var mob = new Mob(_fx.World.AllocateMobId(), 1, (ushort)(w.X + 2), (ushort)w.Y, "Trap taker", 1_000_000);
                try
                {
                    rogue.WithState(() => rogue.LuaRevealTraps());
                    Assert.True(Marked(rogue, trap.Id));
                    uint vita = w.C.Hp;
                    int armor = w.S.ItemArmor;
                    latch?.SetValue(w.S, on);
                    try { w.S.WithState(() => _fx.World.CheckPlayerTrapTrigger(w.S, map, trap.X, trap.Y, East)); }
                    finally { latch?.SetValue(w.S, off); }
                    if (latch is null) Walk(w.S, East);
                    Assert.True(w.Said == "" && w.C.Hp == vita && w.S.ItemArmor == armor && !w.S.Poisoned && !w.S.Asleep
                                && !w.S.HasStatusCategory("blinds") && TrapsLeft(w) == 1 && Marked(rogue, trap.Id),
                                $"{what}: [{w.Said}] vita {w.C.Hp}, traps {TrapsLeft(w)}");
                    _fx.World.LeaveMap(w.S, map);
                    _fx.World.AddMob(map, mob);
                    _fx.World.FlushTickForTest(Step(_fx.World, map, mob, w.X + 1, w.Y, 3));
                    Assert.True(TrapsLeft(w) == 0, $"{what}: the next creature did not spring it");
                }
                finally { _fx.World.DespawnMob(map, mob); _fx.World.LeaveMap(rogue, map); }
            });
    }

    /// <summary>Is the trap still marked for <paramref name="s"/>, who spotted it?</summary>
    private static bool Marked(Session s, uint trap) => ((System.Collections.IDictionary)Markers.GetValue(s)!).Contains(trap);

    // ===== the four that strike =================================================================================

    /// <summary>500, 500, 3,500 and 11,650 through armour (clamped to -80 and 100), the sleep bonus and the deduction (RTK
    /// Scripts/scripts.lua:1163-1227, calculateDamage), graphic 12 or 44, the owner marked as the attacker, and no ward test
    /// (each click's plain <c>removeHealth</c>). Red with the armour, the bonus or the graphic taken out of
    /// <c>Session.TakeTrapStrike</c>.</summary>
    [Theory]
    [InlineData("dart", 500, 12)]
    [InlineData("repeating", 500, 12)]
    [InlineData("spear", 3_500, 12)]
    [InlineData("death", 11_650, 44)]
    public void AStrikeCountsArmourAndTheSleepBonus(string kind, int raw, int anim)
    {
        foreach (var (ac, amp, ward, want) in new[]
                 { (0, 1.0, false, raw), (-50, 1.0, false, raw / 2), (-95, 1.0, false, raw / 5), (100, 1.0, false, raw * 2),
                   (150, 1.0, false, raw * 2), (0, 1.3, false, (int)(raw * 1.3)), (0, 1.0, true, raw) })
            With(Beside(kind, configure: c => c.Ac = (sbyte)Math.Clamp(ac, -127, 127), before: s =>
                 {
                     if (amp > 1) s.ArmDamageAmp(amp, 60_000);
                     if (ward) s.ItemSetStatus("harden_body_poet", 60_000);
                     if (ac > 127) s.ReceiveCurse("armor", ac - 127, 60_000, "test_curse", "Test", "");
                 }), w =>
            {
                Walk(w.S, East);
                Assert.True(Vita - w.C.Hp == want && w.Said == Stepped && w.Drawn.SequenceEqual(new[] { anim }) && w.S.PvpFoeId == Owner,
                            $"AC {ac}, x{amp}, ward {ward}: took {Vita - w.C.Hp}, want {want}; [{w.Said}], graphics [{string.Join(",", w.Drawn)}], foe {w.S.PvpFoeId}");
            });
    }

    /// <summary>It never takes the last vita: from under the strike, from exactly the strike (where RTK's strict
    /// <c>block.health &lt; damage</c> kills) and from 1, where nothing comes off, 1 is left and the graphic plays. Red with
    /// <c>leavesOne</c> not read (the exact case dies).</summary>
    [Theory]
    [InlineData("dart", 500)]
    [InlineData("repeating", 500)]
    [InlineData("spear", 3_500)]
    [InlineData("death", 11_650)]
    public void AStrikeLeavesTheLastVita(string kind, int raw)
    {
        foreach (uint hp in new[] { (uint)raw - 1, (uint)raw, 1u })
            With(Beside(kind, hp: hp), w =>
            {
                Walk(w.S, East);
                Assert.True(w.C.Hp == 1 && !w.S.IsDead && w.Said == Stepped && w.Drawn.Count == 1 && TrapsLeft(w) == 0,
                            $"from {hp}: vita {w.C.Hp}, [{w.Said}], {w.Drawn.Count} graphics");
            });
    }

    // ===== snare, flash, sleep ==================================================================================

    /// <summary>Snare: armour 20 worse for 75 s and graphic 1 (snare_trap.lua:36-62), on walking still. Remove curse leaves it
    /// and Atone ends it (Spells/poet/atone.lua:14-15, <c>removeDuras(snares)</c>). It fills no curse
    /// slot, so a Vex still lands over it, as in RTK (<c>snares</c> is a table of its own, Spells/spellTables.lua:287). Red with
    /// <c>CureMatches</c> not naming its slot.</summary>
    [Fact]
    public void ASnareMakesArmourWorseUntilAtone() => With(Beside("snare"), w =>
    {
        int armor = w.S.ItemArmor;
        Walk(w.S, East);
        var slot = SpellCastSupport.BuffEntry(w.S, World.SnareTrapKey);
        Assert.True(w.S.ItemArmor - armor == 20 && slot is { Name: "Snare Trap" } && Near(slot.Value.LeftMs, 75_000)
                    && w.Said == Stepped && w.Drawn.SequenceEqual(new[] { 1 }), $"AC +{w.S.ItemArmor - armor}, {slot}, [{w.Said}]");
        Assert.False(w.S.HasStatusCategory("curses"));
        Walk(w.S, East);
        Assert.Equal(w.X + 2, w.S.PlayerX);
        w.S.WithState(() => w.S.LuaCureCategory("minorcurses"));
        Assert.Equal(20, w.S.ItemArmor - armor);
        w.S.WithState(() => w.S.LuaCureCategory("curses"));
        Assert.Equal(0, w.S.ItemArmor - armor);
    });

    /// <summary>A Snare is stopped by a protection (snare_trap.lua:15-17), by a curse, a minor one too, and by a running Snare
    /// (:38, <c>block.cursed == 1</c>); the trap is used up. Red with any of <c>SpringSetTrap</c>'s three tests taken out.</summary>
    [Theory]
    [InlineData("protections")]
    [InlineData("curses")]
    [InlineData("minorcurses")]
    [InlineData(World.SnareTrapSlot)]
    public void ASnareIsStoppedByAProtectionACurseOrASnare(string running) =>
        With(Beside("snare", before: s => s.ReceiveCurse("", 0, 60_000, "running", "Running", running)), w =>
        {
            int armor = w.S.ItemArmor;
            Walk(w.S, East);
            Assert.True(w.S.ItemArmor == armor && SpellCastSupport.BuffEntry(w.S, World.SnareTrapKey) is null && w.Said == Stepped
                        && w.Drawn.Count == 0 && TrapsLeft(w) == 0, $"AC +{w.S.ItemArmor - armor}, [{w.Said}], traps {TrapsLeft(w)}");
        });

    /// <summary>Flash: the blinds slot for 10 s and the script's line (Spells/NPCs/blind.lua:43-45), no graphic; over a running
    /// blind, nothing, the trap used up and the first blind's time kept. A protection does not stop it. Red with the blind test
    /// taken out of <c>SpringSetTrap</c>.</summary>
    [Fact]
    public void AFlashIsATenSecondBlindSlot()
    {
        With(Beside("flash", before: s => s.ReceiveCurse("", 0, 60_000, "curse_protection", "Curse protection", "protections")), w =>
        {
            Walk(w.S, East);
            var slot = SpellCastSupport.BuffEntry(w.S, World.FlashTrapKey);
            Assert.True(slot is { Category: "blinds", Name: "Blind" } && Near(slot.Value.LeftMs, 10_000) && w.Drawn.Count == 0
                        && w.Said == Stepped + " | Flash trap attacks you with Blind spell.", $"{slot}, [{w.Said}]");
        });
        With(Beside("flash", before: s => s.ReceiveCurse("", 0, 60_000, "smoke_screen", "Smoke", "blinds")), w =>
        {
            Walk(w.S, East);
            Assert.True(SpellCastSupport.BuffEntry(w.S, World.FlashTrapKey) is null && w.Said == Stepped && TrapsLeft(w) == 0
                        && Near(SpellCastSupport.BuffEntry(w.S, "smoke_screen")!.Value.LeftMs, 60_000), $"[{w.Said}]");
        });
    }

    /// <summary>Sleep: 38 s asleep (sleep_trap.lua:29), graphic 2 each second (:42-46), a next hit of 1.3 (:38) that ends with
    /// the sleep, and the first hit wakes (:48-50). No protection stops it, and it takes the place of a running sleep and its
    /// bonus. Red with the bonus not armed, or with the running sleep's entry not dropped.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASleepHoldsFor38SecondsOrTheFirstHit(bool overASleep) =>
        With(Beside("sleep", before: s => s.ReceiveCurse("", 0, 60_000, "curse_protection", "Curse protection", "protections")), w =>
        {
            if (overASleep)   // a sleeper takes no step, so the trap is sprung under them directly
            {
                w.S.ReceiveSleep("sleeps", 300_000, "doze_mage", "Doze", 2, 1000);
                w.S.ArmDamageAmp(1.5, 300_000);
                w.Out.Clear();
                w.S.WithState(() => _fx.World.CheckPlayerTrapTrigger(w.S, Arena, (ushort)(w.X + 1), (ushort)w.Y, East));
            }
            else Walk(w.S, East);
            long now = Environment.TickCount64, until = (long)SleepUntil.GetValue(w.S)!;
            var slot = SpellCastSupport.BuffEntry(w.S, World.SleepTrapKey);
            Assert.True(w.S.Asleep && Near(until - now, 38_000) && slot is { Category: "sleeps", Name: "Sleep Trap" }
                        && SpellCastSupport.BuffEntry(w.S, "doze_mage") is null && (double)Amp.GetValue(w.S)! == 1.3
                        && (long)AmpUntil.GetValue(w.S)! <= until && (int)SleepFxEvery.GetValue(w.S)! == 1000
                        && w.Said == Stepped + " | You fall asleep." && w.Drawn.Count == 0,
                        $"{until - now} ms, {slot}, x{Amp.GetValue(w.S)}, [{w.Said}]");
            w.S.WithState(() => SleepFxNext.SetValue(w.S, 0L));
            w.S.TickSleep();
            Assert.Equal(new[] { 2 }, w.Drawn);
            w.S.ReceiveEnvironmentDamage(1_000, "Hit.");
            Assert.True(Vita - w.C.Hp == 1_300 && !w.S.Asleep && SpellCastSupport.BuffEntry(w.S, World.SleepTrapKey) is null,
                        $"took {Vita - w.C.Hp}, asleep {w.S.Asleep}");
        });

    // ===== poison ===============================================================================================

    /// <summary>Poison dart: 224 s (poison_dart_trap.lua:35-38), graphic 11 once (:49), then every 1.5 s graphic 1 and 1% of
    /// base vita, 1 to 1,000, to the nearest whole (:52-63; the engine's own rounding), its owner the attacker, and no line on
    /// a tick or at its end: the script has none. Red with the tick's line sent.</summary>
    [Theory]
    [InlineData(54_321, 543)]
    [InlineData(54_350, 544)]
    [InlineData(20, 1)]
    [InlineData(5_000_000, 1_000)]
    public void APoisonDartTicksOnePercentWithNoLine(int maxHp, int tick) =>
        With(Beside("poison", hp: (uint)maxHp, configure: c => c.MaxHp = (uint)maxHp), w =>
        {
            Walk(w.S, East);
            var slot = SpellCastSupport.BuffEntry(w.S, World.PoisonDartKey);
            long next = (long)PoisonNextTick.GetValue(w.S)! - Environment.TickCount64;
            Assert.True(slot is { Category: "venoms", Name: "Poison Dart Trap" } && Near(slot.Value.LeftMs, 224_000) && next <= 1_500
                        && (int)PoisonPerTick.GetValue(w.S)! == tick && (uint)PoisonBy.GetValue(w.S)! == Owner
                        && w.Said == Stepped && w.Drawn.SequenceEqual(new[] { 11 }), $"{slot}, tick {PoisonPerTick.GetValue(w.S)}, [{w.Said}]");
            Assert.Equal((uint)tick, Beat(w));
            Assert.True(w.Said == "" && w.Drawn.SequenceEqual(new[] { 1 }) && w.S.PvpFoeId == Owner, $"[{w.Said}], foe {w.S.PvpFoeId}");
            w.S.WithState(() => w.S.CurePoison());
            Assert.True(!w.S.Poisoned && w.Said == "", $"cured: [{w.Said}]");
            // The next poison on them speaks again: the trap's silence ended with it.
            w.S.ReceivePoison(0, 60_000, 0, 0, "venom", "Venom", perTick: 1);
            Beat(w);
            Assert.Equal("Poison is spreading through your veins.", w.Said);
        });

    /// <summary>A tick that would take the last vita is skipped whole (<c>if block.health &gt; damage</c>), where other poisons
    /// are cut to leave 1; its graphic still plays. A ward stops every tick's loss (the project owner, 2026-10-21, "ward
    /// blocks every tick"). Red with <c>skipLast</c> not read (499 comes off).</summary>
    [Fact]
    public void APoisonDartsLastTickIsSkippedAndAWardStopsEach()
    {
        foreach (var (hp, left) in new[] { (1_001u, 1u), (1_000u, 1_000u), (500u, 500u), (1u, 1u) })
            With(Beside("poison"), w =>
            {
                Walk(w.S, East);
                w.S.WithState(() => w.C.Hp = hp);
                Beat(w);
                Assert.True(w.C.Hp == left && w.Drawn.SequenceEqual(new[] { 1 }), $"from {hp}: {w.C.Hp}");
            });
        With(Beside("poison"), w =>
        {
            Walk(w.S, East);
            w.S.ItemSetStatus("harden_body_poet", 60_000);
            Assert.Equal(0u, Beat(w));
            Assert.True(w.S.Poisoned && w.Drawn.SequenceEqual(new[] { 1 }) && w.Said == "", $"[{w.Said}]");
        });
    }

    /// <summary>A protection or a running venom stops it (poison_dart_trap.lua:20-25) and the trap is used up, the running
    /// venom's source and time kept. Red with either test taken out of <c>SpringSetTrap</c>.</summary>
    [Theory]
    [InlineData("protections")]
    [InlineData("venoms")]
    public void APoisonDartIsStoppedByAProtectionOrAVenom(string running) =>
        With(Beside("poison", before: s =>
        {
            if (running == "venoms") s.ReceivePoison(1_000, 60_000, 5, 0, "venom", "Venom");
            else s.ReceiveCurse("", 0, 60_000, "curse_protection", "Curse protection", running);
        }), w =>
        {
            Walk(w.S, East);
            Assert.True(SpellCastSupport.BuffEntry(w.S, World.PoisonDartKey) is null && w.Said == Stepped && w.Drawn.Count == 0
                        && (uint)PoisonBy.GetValue(w.S)! == (running == "venoms" ? 5u : 0u) && TrapsLeft(w) == 0,
                        $"[{w.Said}], poisoned {w.S.Poisoned}, traps {TrapsLeft(w)}");
        });

    private static bool Near(long left, long want) => left > want - SlackMs && left <= want;

    /// <summary>One poison beat, forced due: the vita it took. What it sent is left to read.</summary>
    private static uint Beat(Walker w)
    {
        w.Out.Clear();
        uint took = 0;
        w.S.WithState(() =>
        {
            uint before = w.C.Hp;
            PoisonNextTick.SetValue(w.S, 0L);
            w.S.TickPoison();
            took = before - w.C.Hp;
        });
        return took;
    }
}
