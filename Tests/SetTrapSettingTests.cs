using System.Reflection;
using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;
using static Tests.Support.TrapSupport;

namespace Tests;

/// <summary>
/// Setting a trap (the project owner, 2026-12-29): "On PvP maps, setting a Flash, Poison, Death or Sleep trap starts a 20 s
/// wait before setting that kind again", and a Repeating dart is "One at a time, gone after 10 s if nothing steps on it, one
/// hit." No kind had a wait or an end before. RTK: <c>rtklua/Accepted/Spells/rogue/flash_trap.lua</c>,
/// <c>poison_dart_trap.lua</c>, <c>death_trap.lua</c>, <c>sleep_trap.lua</c> (setAether 20000 inside <c>canPK</c>) and
/// <c>repeating_dart_trap.lua</c> (its 10,000 ms duration and addNPC's 10000).
///
/// <para>Each trap is set by the real cast frame of Set Trap with its typed answer, the only way in today, or by the single
/// spell's own path. Nothing waits: a deadline is read or taken away.</para>
/// </summary>
[Collection("world")]
public sealed class SetTrapSettingTests
{
    /// <summary>Abandoned Castle, a PvP map that allows spells (Panjai, the other classes', does not) and no
    /// other class uses.</summary>
    private const ushort Pvp = 3050;
    private const uint Mana = 50_000;
    private const long SlackMs = 5_000;
    private const string Repeating = "set_repeating_dart_trap";

    private static FieldInfo Private(string name) => typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo NextActionTick = Private("_nextActionTick"), ActionCount = Private("_actionCount"),
        Flags = Private("_statusFlags"), Markers = Private("_trapMarkers");

    private readonly SessionFixture _fx;
    private static int _serial;
    public SetTrapSettingTests(SessionFixture fx) => _fx = fx;

    public static TheoryData<string, string> Waiting => new()
    {
        { "Flash trap", "set_flash_trap" }, { "Poison trap", "set_poison_dart_trap" },
        { "Death trap", "set_death_trap" }, { "Sleep trap", "set_sleep_trap" },
    };

    /// <summary>On a PvP map the first sets the trap and starts 20 s; the second is refused in this server's words for a wait,
    /// with no mana gone and no trap placed, the typed answer and the single spell alike, there and on any other map, and
    /// another kind is not held by it. When it is over the kind sets again. Red with the wait taken out of
    /// <c>Session.LuaPlaceTrap</c>, or kept under Set Trap's own name.</summary>
    [Theory]
    [MemberData(nameof(Waiting))]
    public void AWaitingKindWaitsTwentySecondsOnAPvpMap(string answer, string key) => With(Pvp, (s, o, c, map) =>
    {
        var sp = Content.SpellByKey(key)!;
        uint cost = (uint)Content.TrapSpellFor(sp)!.Value.Mana;
        Assert.True(Set(s, answer));
        Assert.Equal(Mana - cost, c.Mp);
        Assert.InRange(SpellCastSupport.AetherLeft(s, key), 20_000 - SlackMs, 20_000);
        foreach (bool single in new[] { false, true })
        {
            o.Clear();
            Assert.False(single ? SetSingle(s, sp) : Set(s, answer));
            Assert.Equal(($"{sp.Name} isn't ready yet.", Mana - cost), (Lines(o), c.Mp));
        }
        ushort field = SessionFixture.FreshMap();
        _fx.World.LeaveMap(s, map);
        c.Map = field;
        try { Assert.False(Set(s, answer)); }
        finally { c.Map = map; _fx.World.EnterMap(s, map); }
        Assert.True(Set(s, answer == "Death trap" ? "Flash trap" : "Death trap"), "another kind was held");
        SpellCastSupport.ClearAether(s, key);
        Assert.True(SetSingle(s, sp));
        Assert.InRange(SpellCastSupport.AetherLeft(s, key), 20_000 - SlackMs, 20_000);
        Assert.False(Set(s, answer));
    });

    /// <summary>Off a PvP map no wait starts, and the kinds that have none never start one. Red with the PvP test taken out of
    /// <c>Session.LuaPlaceTrap</c>.</summary>
    [Theory]
    [InlineData("Flash trap", "set_flash_trap", false)]
    [InlineData("Poison trap", "set_poison_dart_trap", false)]
    [InlineData("Death trap", "set_death_trap", false)]
    [InlineData("Sleep trap", "set_sleep_trap", false)]
    [InlineData("Dart trap", "set_dart_trap", true)]
    [InlineData("Snare trap", "set_snare_trap", true)]
    [InlineData("Spear trap", "set_spear_trap", true)]
    public void ElsewhereAndForTheOtherKindsThereIsNoWait(string answer, string key, bool pvp) =>
        With(pvp ? Pvp : SessionFixture.FreshMap(), (s, _, c, map) =>
        {
            uint cost = (uint)Content.TrapSpellFor(Content.SpellByKey(key)!)!.Value.Mana;
            for (uint n = 1; n <= 3; n++)
            {
                Assert.True(Set(s, answer));
                Assert.Equal((Mana - n * cost, 0L), (c.Mp, SpellCastSupport.AetherLeft(s, key)));
            }
            Assert.All(_fx.World.TrapsNear(map, s.PlayerX, s.PlayerY, 0), t => Assert.Equal(0, t.ExpiresAt));
        });

    /// <summary>Short of mana nothing is set and no wait starts, and a Repeating dart does not start its 10 s.</summary>
    [Theory]
    [InlineData("Flash trap", "set_flash_trap")]
    [InlineData("Repeating dart", Repeating)]
    public void ShortOfManaNothingStarts(string answer, string key) => With(Pvp, (s, o, c, _) =>
    {
        c.Mp = 100;
        o.Clear();
        Assert.False(Set(s, answer));
        Assert.Equal(("You do not have enough mana.", 100u, 0L, false),
                     (Lines(o), c.Mp, SpellCastSupport.AetherLeft(s, key), s.WithState(() => s.LuaHasDuration(key))));
    });

    /// <summary>A Repeating dart is one at a time, on any map: another is refused with nothing said, charged or placed while the
    /// first's 10 s run, even once it has sprung, and sets when they are over. Red with the refusal, or the 10 s, taken out of
    /// <c>Session.LuaPlaceTrap</c>.</summary>
    [Fact]
    public void ARepeatingDartIsOneAtATime() => With(SessionFixture.FreshMap(), (s, o, c, map) =>
    {
        var sp = Content.SpellByKey(Repeating)!;
        long before = Environment.TickCount64;
        Assert.True(Set(s, "Repeating dart"));
        var trap = Assert.Single(_fx.World.TrapsNear(map, s.PlayerX, s.PlayerY, 0));
        Assert.InRange(trap.ExpiresAt, before + 10_000, Environment.TickCount64 + 10_000);
        Assert.InRange(s.WithState(() => s.LuaDurationLeft(Repeating)), 10_000 - (int)SlackMs, 10_000);
        void Refused(int traps)
        {
            foreach (bool single in new[] { false, true })
            {
                s.WithState(() => ((Dictionary<string, long>)Flags.GetValue(s)!)[Repeating] = Environment.TickCount64 + 600_000);
                o.Clear();
                Assert.False(single ? SetSingle(s, sp) : Set(s, "Repeating dart"));
                Assert.Equal(("", Mana - 120, traps), (Lines(o), c.Mp, TrapsAt(_fx.World, map, s.PlayerX, s.PlayerY)));
            }
        }
        Refused(1);
        var mob = new Mob(_fx.World.AllocateMobId(), 1, (ushort)(s.PlayerX + 1), s.PlayerY, "Trap taker", 1_000_000);
        _fx.World.AddMob(map, mob);
        try
        {
            _fx.World.RegenClockMsForTest = 0;   // the 25 s regeneration, on this beat, would give the trap's mana back
            _fx.World.FlushTickForTest(Step(_fx.World, map, mob, s.PlayerX, s.PlayerY, 3));
            Assert.Equal(999_500, mob.Hp);   // one hit, and it is gone
        }
        finally { _fx.World.DespawnMob(map, mob); }
        Refused(0);
        s.WithState(() => ((Dictionary<string, long>)Flags.GetValue(s)!)[Repeating] = Environment.TickCount64);
        Assert.True(Set(s, "Repeating dart"));
        Assert.Equal((Mana - 240, 1), (c.Mp, TrapsAt(_fx.World, map, s.PlayerX, s.PlayerY)));
    });

    /// <summary>With nothing on it the trap goes at the end of its 10 s, and the marker of whoever spotted it with it; another
    /// kind beside it stays. Red with the marker's line taken out of the expiry sweep.</summary>
    [Fact]
    public void ARepeatingDartGoesAfterTenSecondsWithItsMarker() => With(SessionFixture.FreshMap(), (s, _, _, map) =>
    {
        Assert.True(Set(s, "Repeating dart"));
        Assert.True(Set(s, "Dart trap"));
        var traps = _fx.World.TrapsNear(map, s.PlayerX, s.PlayerY, 0);
        Assert.Equal(2, traps.Length);
        s.WithState(() => s.LuaRevealTraps());
        bool Marked(Trap t) => ((System.Collections.IDictionary)Markers.GetValue(s)!).Contains(t.Id);
        Assert.All(traps, t => Assert.True(Marked(t)));
        var repeating = traps.Single(t => t.Kind == "repeating");
        repeating.ExpiresAt = Environment.TickCount64;
        _fx.World.TickOnceForTest();
        var left = Assert.Single(_fx.World.TrapsNear(map, s.PlayerX, s.PlayerY, 0));
        Assert.True(left.Kind == "dart" && Marked(left) && !Marked(repeating));
    });

    /// <summary>A caster who is leaving, or whose session a second login has replaced, sets no trap: nothing placed, charged,
    /// started, drawn or said. The verb can wait at the Lua gate while a kick lands, so the primitive asks inside the caster's
    /// monitor. Then the same caster, back, sets it. Red with <c>CasterGone</c> out of <c>Session.LuaPlaceTrap</c>, and for the last
    /// row out of <c>Session.LuaPlaceBladestorm</c>, whose verb owns the mana and the wait.</summary>
    [Theory]
    [InlineData("set_sleep_trap", "_leaving")]
    [InlineData("set_sleep_trap", "_replaced")]
    [InlineData(Repeating, "_leaving")]
    [InlineData(Repeating, "_replaced")]
    [InlineData("bladestorm", "_leaving")]
    [InlineData("bladestorm", "_replaced")]
    public void AGoneCasterSetsNothing(string key, string gone) => With(Pvp, (s, o, c, map) =>
    {
        bool Place()
        {
            if (key != "bladestorm") return s.LuaPlaceTrap(Content.SpellByKey(key)!, null);
            s.LuaPlaceBladestorm(600_000);
            return false;
        }
        o.Clear();
        s.WithState(() =>
        {
            var field = Private(gone);
            field.SetValue(s, gone == "_leaving" ? true : 1);
            try { Assert.False(Place()); }
            finally { field.SetValue(s, gone == "_leaving" ? false : 0); }
        });
        Assert.Equal((0, Mana, 0L, false), (TrapsAt(_fx.World, map, s.PlayerX, s.PlayerY), c.Mp, SpellCastSupport.AetherLeft(s, key),
                                            s.WithState(() => s.LuaHasDuration(key))));
        Assert.Empty(o.Frames);
        s.WithState(() => { Place(); });
        Assert.Equal(1, TrapsAt(_fx.World, map, s.PlayerX, s.PlayerY));
        Assert.Equal(key != "bladestorm", c.Mp < Mana);
    });

    // ===== helpers =============================================================================================

    private void With(ushort map, Action<Session, RecordingOutbound, Character, ushort> body)
    {
        var (x, y) = OpenRun(map, 0);
        var (s, o, c) = _fx.PlayerWith($"TrapSetter{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.ClassName = "Rogue"; ch.Level = 99; ch.Ac = 0;
            ch.MaxHp = 1_000; ch.Hp = 1_000; ch.MaxMp = Mana; ch.Mp = Mana;
            Size(ch, map);
            ch.Spells.Add(Content.SpellByKey("set_trap")!.Id);
        }, map, (ushort)x, (ushort)y);
        try { body(s, o, c, map); }
        finally { ClearTraps(_fx.World, map); _fx.World.LeaveMap(s, map); }
    }

    /// <summary>Set Trap's cast frame with the typed <paramref name="answer"/>. True when a trap was placed.</summary>
    private bool Set(Session s, string answer) => Placed(s, () =>
    {
        s.WithState(() => { NextActionTick.SetValue(s, 0L); ActionCount.SetValue(s, 0); });
        s.Receive(SessionFixture.Frame(ClientOp.Cast, new byte[] { 1 }.Concat(Encoding.ASCII.GetBytes(answer)).Append((byte)0).ToArray()));
    });

    /// <summary>The single spell's own path, which only a server that has switched the split traps on reaches.</summary>
    private bool SetSingle(Session s, SpellDef sp) => Placed(s, () => s.WithState(() => { s.LuaPlaceTrap(sp, null); }));

    private bool Placed(Session s, Action cast)
    {
        int Count() => _fx.World.TrapsNear(s.CharMap, s.PlayerX, s.PlayerY, 0).Length;
        int was = Count();
        cast();
        return Count() > was;
    }
}
