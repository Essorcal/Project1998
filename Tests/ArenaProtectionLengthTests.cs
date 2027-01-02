using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// Sanctuary, Harden Armor and Valor and their versions, mage's and poet's, last 185 s on a player on a PvP map, and 300 s
/// in a town (the project owner, 2027-01-01, as RTK). On a creature a Harden Armor and a Valor last 450 s, the 300,000 as
/// RTK's creature timer counts it (2027-01-02). They lasted 300 s everywhere, and nothing complained.
/// <para>All 24 scripts open with it, read one by one: <c>duration = 300000</c>, and <c>185000</c> if <c>player:canPK(target)</c>
/// (<c>rtklua/Accepted/Spells/</c> <c>mage/</c> and <c>poet/</c>, <c>sanctuary.lua</c>, <c>harden_armor.lua</c>,
/// <c>valor.lua</c>). canPK asks the target's map, and not who they are (<c>Accepted/player.lua:3734-3744</c>), so the
/// caster's own and a friend's run 185 s there too.</para>
/// <para>Every cast is the real 0x0F frame. Nothing waits: an end is read, or moved by what the clock would have taken.</para>
/// </summary>
[Collection("world")]
public sealed class ArenaProtectionLengthTests
{
    private const ushort Town = 64705, Arena = 3018;   // content-free; PvP on and no spawns
    private const int ArenaMs = 185_000, ElsewhereMs = 300_000, CreatureMs = 450_000;
    private const string Taken = "Another spell of that type is already in effect.";

    private static readonly FieldInfo NextActionTick = Private("_nextActionTick"), ActionCount = Private("_actionCount"),
                                      SancUntil = Private("_sancDeductUntil"), Buffs = Private("_buffs");
    private static readonly MethodInfo BuffBox =
        typeof(Session).GetMethod("BuffBoxText", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static FieldInfo Private(string name) =>
        typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public ArenaProtectionLengthTests(SessionFixture fx) => _fx = fx;

    private static readonly string[] Names =
    {
        "sanctuary", "protect_soul", "guard_life", "magic_shield", "harden_armor", "thicken_skin", "shield_of_life",
        "elemental_armor", "valor", "strengthen", "bless_muscles", "power_burst",
    };

    public static TheoryData<string> The24
    {
        get
        {
            var d = new TheoryData<string>();
            foreach (string n in Names) { d.Add(n + "_mage"); d.Add(n + "_poet"); }
            return d;
        }
    }

    private static bool IsSanctuary(string key) => Content.FxFor(Content.SpellByKey(key)!)?.BuffStat == "deduction";

    /// <summary>Each of the 24 on another player, and on the caster, on a PvP map and in a town: its end, and the seconds the
    /// player's own list of effects gives it. Red with the PvP length out of <c>apply_buff</c> or out of <c>verbs.ward</c> (the
    /// PvP rows), and with it given everywhere (the town rows).</summary>
    [Theory]
    [MemberData(nameof(The24))]
    public void ItLasts185SecondsInAnArenaAnd300Elsewhere(string key)
    {
        foreach (var (map, length) in new[] { (Arena, ArenaMs), (Town, ElsewhereMs) })
            foreach (bool onYourself in new[] { false, true })
                With(map, key, (caster, other) =>
                {
                    Assert.Equal(length == ArenaMs, Content.IsPvpMap(map));
                    var on = onYourself ? caster : other;
                    long before = Environment.TickCount64;
                    string line = Cast(caster, on.S.PlayerId);
                    long until = End(on.S, key), left = Listed(on.S, key), after = Environment.TickCount64;
                    Assert.Equal($"You cast {Content.SpellByKey(key)!.Name}.", line.Split(" | ")[^1]);
                    Assert.InRange(until, before + length, after + length);
                    Assert.InRange(left, (length - (after - before)) / 1_000, length / 1_000);
                });
    }

    /// <summary>A Harden Armor or a Valor on a creature, ordinary or a boss, in a town or on a PvP map: its armour or its might runs
    /// 450 s, and is taken back whole by the world's own tick when that is up. A creature has no slot for either, so a recast is
    /// not refused: it starts the 450 s anew and does not add to it. A Sanctuary lands on none. Red with the creature timer out of
    /// <c>protectionMs</c> (300 s), with it kept from a boss, and with the PvP length given by the map alone.</summary>
    [Theory]
    [MemberData(nameof(The24))]
    public void OnACreatureItIs450Seconds(string key)
    {
        foreach (ushort map in new[] { Town, Arena })
            foreach (bool boss in new[] { false, true })
                With(map, key, (caster, _) =>
                {
                    var mob = new Mob(_fx.World.AllocateMobId(), 1, 16, 41, "Warded", 1_000) { IsBoss = boss };
                    _fx.World.AddMob(map, mob);
                    try
                    {
                        var bare = (mob.Ac, mob.MinDam, mob.MaxDam);
                        (int, int, int) warded = default;
                        for (int cast = 0; cast < 2; cast++)
                        {
                            long before = Environment.TickCount64;
                            string line = Cast(caster, mob.Id);
                            long after = Environment.TickCount64;
                            if (IsSanctuary(key)) { Assert.Equal($"{Content.SpellByKey(key)!.Name} has no effect on that.", line); return; }
                            Assert.Equal($"You cast {Content.SpellByKey(key)!.Name}.", line.Split(" | ")[^1]);
                            _fx.World.UnderWorldLockForTest(() =>
                            {
                                var b = Assert.Single(mob.Buffs!);
                                Assert.InRange(b.ExpiresAt, before + CreatureMs, after + CreatureMs);
                                b.ExpiresAt -= 100_000;   // 100 s on: the recast's end is its own
                                if (cast == 0) warded = (mob.Ac, mob.MinDam, mob.MaxDam);
                                Assert.NotEqual(bare, warded);
                                Assert.Equal(warded, (mob.Ac, mob.MinDam, mob.MaxDam));
                            });
                        }
                        _fx.World.UnderWorldLockForTest(() =>
                        {
                            Assert.Single(mob.Buffs!).ExpiresAt = Environment.TickCount64 - 1;
                            World.MobAiTick.Step(_fx.World.MobTickContextForTest(map), mob);
                            Assert.Equal(bare, (mob.Ac, mob.MinDam, mob.MaxDam));
                            Assert.Empty(mob.Buffs!);
                        });
                    }
                    finally { _fx.World.DespawnMob(map, mob); }
                });
    }

    /// <summary>The list, the end and the recast agree, one of each family on a PvP map: 100 s in, it is still listed and a recast is
    /// refused; 185 s in it is off the list, a Valor has said its end line, and a recast lands for 185 s more. Red at 300 s: at 185
    /// it is still there.</summary>
    [Theory]
    [InlineData("sanctuary_poet")]
    [InlineData("harden_armor_mage")]
    [InlineData("valor_poet")]
    public void TheListTheEndAndTheRecastAgree(string key) => With(Arena, key, (caster, other) =>
    {
        Cast(caster, other.S.PlayerId);
        Pass(other.S, key, 100_000);
        other.S.RegenTick(333, regenDue: true);
        Assert.True(Listed(other.S, key) is > 0 and <= 85);
        Assert.Equal(Taken, Cast(caster, other.S.PlayerId));

        other.Out.Clear();
        Pass(other.S, key, 85_000);
        Assert.Equal(-1, Listed(other.S, key));
        other.S.RegenTick(333, regenDue: true);
        if (key == "valor_poet") Assert.Contains("Your strength returns to normal.", SpellCastSupport.MiniTexts(other.Out));
        long before = Environment.TickCount64;
        Assert.Equal($"You cast {Content.SpellByKey(key)!.Name}.", Cast(caster, other.S.PlayerId));
        Assert.InRange(End(other.S, key), before + ArenaMs, Environment.TickCount64 + ArenaMs);
    });

    // ===== helpers =======================================================================================

    private sealed record Who(Session S, RecordingOutbound Out, Character C);

    private void With(ushort map, string key, Action<Who, Who> body)
    {
        Who Player(int x, params string[] book)
        {
            var (s, o, ch) = _fx.PlayerWith($"ArenaWard{Interlocked.Increment(ref _serial)}", c =>
            {
                c.ClassName = "Poet"; c.Level = 99; c.MaxHp = 1_000; c.Hp = 1_000; c.MaxMp = 50_000; c.Mp = 50_000; c.Dir = 1;
                c.MapXs = 100; c.MapYs = 100;
                foreach (string k in book) c.Spells.Add(Content.SpellByKey(k)!.Id);
            }, map, (ushort)x, 40);
            return new Who(s, o, ch);
        }
        var caster = Player(16, key);
        var other = Player(17);
        try { body(caster, other); }
        finally { _fx.World.LeaveMap(other.S, map); _fx.World.LeaveMap(caster.S, map); }
    }

    private static string Cast(Who caster, uint target)
    {
        caster.S.WithState(() => { NextActionTick.SetValue(caster.S, 0L); ActionCount.SetValue(caster.S, 0); });
        caster.Out.Clear();
        caster.S.Receive(SpellCastSupport.CastFrame(0, target));
        return string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out));
    }

    private static object? Entry(Session s, string key) =>
        ((System.Collections.IEnumerable)Buffs.GetValue(s)!).Cast<object>()
            .SingleOrDefault(b => (string)b.GetType().GetField("Key")!.GetValue(b)! == key);

    /// <summary>When the spell ends on this player: the one deadline every reader of it takes.</summary>
    private static long End(Session s, string key)
    {
        long until = 0;
        s.WithState(() => until = IsSanctuary(key) ? s.SancDeductUntil
                                : Entry(s, key) is { } b ? (long)b.GetType().GetField("Expires")!.GetValue(b)! : 0);
        return until;
    }

    /// <summary>The seconds the profile's list of effects gives the spell, or -1 when it is not on it.</summary>
    private static long Listed(Session s, string key)
    {
        string box = "";
        s.WithState(() => box = (string)BuffBox.Invoke(s, null)!);
        var m = System.Text.RegularExpressions.Regex.Match(box, System.Text.RegularExpressions.Regex.Escape(Content.SpellByKey(key)!.Name) + @" (\d+)s");
        return m.Success ? long.Parse(m.Groups[1].Value) : -1;
    }

    /// <summary>The spell's end brought nearer by <paramref name="ms"/>, as the clock would bring it.</summary>
    private static void Pass(Session s, string key, long ms) => s.WithState(() =>
    {
        if (IsSanctuary(key)) { SancUntil.SetValue(s, (long)SancUntil.GetValue(s)! - ms); return; }
        var b = Entry(s, key)!;
        var expires = b.GetType().GetField("Expires")!;
        expires.SetValue(b, (long)expires.GetValue(b)! - ms);
        typeof(Session).GetMethod("PublishBuffTotals", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s, null);
    });
}
