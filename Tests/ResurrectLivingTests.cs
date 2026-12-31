using System.Buffers.Binary;
using System.Reflection;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// The poet's four Resurrects cast on a living player, as RTK (the project owner, 2026-12-29), and on a dead one on a PvP map, whom
/// they no longer raise (2026-12-31, as RTK). A cast at the living used to say "Resurrect has no
/// effect on the living." for free, and still show the pose and "You cast Resurrect.".
/// <para>RTK's script (<c>rtklua/Accepted/Spells/poet/resurrect.lua:9-35</c>) asks the mana, then <c>player:canPK(target)</c>,
/// where it returns with nothing done, then plays the pose and the graphic, takes 3,000 mana, says its line and starts its 8 s
/// wait; only the revival itself asks whether the target is dead. <c>canPK</c> (<c>rtklua/Accepted/player.lua:3734-3744</c>)
/// is the PvP map here.</para>
/// <para>Every cast is the real 0x0F frame, and nothing waits.</para>
/// </summary>
[Collection("world")]
public sealed class ResurrectLivingTests
{
    private const ushort Town = 64705, Arena = 3018;   // content-free; PvP on and no spawns
    private const uint Mana = 10_000, Cost = 3_000, Hurt = 400;
    private const int Pose = 6;

    private static readonly FieldInfo NextActionTick = Private("_nextActionTick"), ActionCount = Private("_actionCount");
    private static FieldInfo Private(string name) =>
        typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public ResurrectLivingTests(SessionFixture fx) => _fx = fx;

    /// <summary>Off a PvP map the cast goes through at a living player, another or the caster: the pose, the spell's graphic over
    /// the target, 3,000 mana, "You cast X." and the 8 s wait. Nothing about the target changes and they read nothing. Red with
    /// the old refusal back in <c>verbs.revive</c>, and with <c>ctx:reviveTarget()</c> called for the living (healed, and told).
    /// </summary>
    [Theory]
    [InlineData("resurrect_poet", 11, false)]
    [InlineData("return_spirit_poet", 96, false)]
    [InlineData("mingken_blessing_poet", 116, false)]
    [InlineData("death_undone_poet", 92, false)]
    [InlineData("resurrect_poet", 11, true)]
    public void OffAPvpMapTheCastIsPaidForAndDoesNothing(string key, int graphic, bool self) => With(Town, key, (caster, other) =>
    {
        var target = self ? caster : other;
        Cast(caster, target);

        string line = $"You cast {Content.SpellByKey(key)!.Name}.";
        Assert.Equal(new[] { line }, SpellCastSupport.MiniTexts(caster.Out));
        Assert.Empty(SpellCastSupport.MiniTexts(other.Out));
        Assert.Equal(new[] { (target.S.PlayerId, graphic) }, Graphics(other.Out));
        Assert.Equal(new[] { (caster.S.PlayerId, Pose) }, Poses(other.Out));
        Assert.Equal(Mana - Cost, caster.C.Mp);
        Assert.InRange(SpellCastSupport.AetherLeft(caster.S, key), 3_000, 8_000);
        Assert.Equal((Hurt, Hurt), (caster.C.Hp, other.C.Hp));
        Assert.Equal(Mana, other.C.Mp);
    });

    /// <summary>On a PvP map, where the caster may fight them, nothing is shown, said, charged or waited, on another living player
    /// or on the caster. Red with the PvP test taken out of <c>verbs.revive</c>, and with it answering true (the pose and "You
    /// cast X." come from <c>HandleCast</c> then).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnAPvpMapNothingHappens(bool self) => With(Arena, "resurrect_poet", (caster, other) =>
    {
        Assert.True(Content.IsPvpMap(Arena));
        Cast(caster, self ? caster : other);
        foreach (var p in new[] { caster, other })
        {
            Assert.Empty(SpellCastSupport.MiniTexts(p.Out));
            Assert.Empty(Graphics(p.Out));
            Assert.Empty(Poses(p.Out));
            Assert.Equal((Hurt, Mana), (p.C.Hp, p.C.Mp));
        }
        Assert.Equal(0, SpellCastSupport.AetherLeft(caster.S, "resurrect_poet"));
    });

    /// <summary>Short of 3,000 mana the refusal comes first, on either map, as before.</summary>
    [Theory]
    [InlineData(Town)]
    [InlineData(Arena)]
    public void ShortOfManaIsRefusedFirst(ushort map) => With(map, "resurrect_poet", (caster, other) =>
    {
        caster.C.Mp = Cost - 1;
        Cast(caster, other);
        Assert.Equal(new[] { "Your will is too weak." }, SpellCastSupport.MiniTexts(caster.Out));
        Assert.Empty(Graphics(other.Out));
        Assert.Empty(Poses(other.Out));
        Assert.Equal(Cost - 1, caster.C.Mp);
        Assert.Equal(0, SpellCastSupport.AetherLeft(caster.S, "resurrect_poet"));
    });

    /// <summary>Off a PvP map the dead come back where they lie: full vita, their line, the graphic, the cost and the wait. Red
    /// with the refusal given to the dead everywhere.</summary>
    [Theory]
    [MemberData(nameof(TheFour))]
    public void OffAPvpMapTheDeadAreRaisedAsBefore(string key, int graphic) => With(Town, key, (caster, other) =>
    {
        Kill(other);
        Cast(caster, other);

        string name = Content.SpellByKey(key)!.Name;
        Assert.Equal((false, 1_000u), (other.S.IsDead, other.C.Hp));
        Assert.Contains($"{caster.C.Name} cast {name} on you.", SpellCastSupport.MiniTexts(other.Out));
        Assert.Equal(new[] { $"You cast {name}." }, SpellCastSupport.MiniTexts(caster.Out));
        Assert.Equal(new[] { (other.S.PlayerId, graphic) }, Graphics(other.Out));
        Assert.Equal(new[] { (caster.S.PlayerId, Pose) }, Poses(other.Out));
        Assert.Equal(Mana - Cost, caster.C.Mp);
        Assert.InRange(SpellCastSupport.AetherLeft(caster.S, key), 3_000, 8_000);
    });

    /// <summary>On a PvP map nobody comes back: the ghost stays one, and there is no line, mana, wait, pose or graphic, aimed or by the
    /// tile faced (RTK <c>rtklua/Accepted/Spells/poet/resurrect.lua:14</c>, <c>:61</c>, <c>:108</c>, <c>:155</c>). Red with the
    /// PvP test asked of the living alone.</summary>
    [Theory]
    [MemberData(nameof(TheFour))]
    public void OnAPvpMapTheDeadStayDead(string key, int _) => With(Arena, key, (caster, other) =>
    {
        Kill(other);
        foreach (bool aimed in new[] { true, false })
        {
            Cast(caster, other, aimed);
            foreach (var p in new[] { caster, other })
            {
                Assert.Empty(SpellCastSupport.MiniTexts(p.Out));
                Assert.Empty(Graphics(p.Out));
                Assert.Empty(Poses(p.Out));
                Assert.Equal(Mana, p.C.Mp);
            }
            Assert.Equal((true, 0u), (other.S.IsDead, other.C.Hp));
            Assert.Equal(0, SpellCastSupport.AetherLeft(caster.S, key));
        }
    }, beside: true);

    public static TheoryData<string, int> TheFour => new()
    {
        { "resurrect_poet", 11 }, { "return_spirit_poet", 96 }, { "mingken_blessing_poet", 116 }, { "death_undone_poet", 92 },
    };

    private static void Kill(Who who)
    {
        who.S.ReceiveEnvironmentDamage(1_000_000, "A test.");
        Assert.True(who.S.IsDead);
        who.Out.Clear();
    }

    // ===== helpers =======================================================================================

    private sealed record Who(Session S, RecordingOutbound Out, Character C);

    private void With(ushort map, string key, Action<Who, Who> body, bool beside = false)
    {
        Who Player(int x, params string[] book)
        {
            var (s, o, ch) = _fx.PlayerWith($"RezLiving{Interlocked.Increment(ref _serial)}", c =>
            {
                c.ClassName = "Poet"; c.Level = 99; c.MaxHp = 1_000; c.Hp = Hurt; c.MaxMp = Mana; c.Mp = Mana; c.Dir = 1;
                c.MapXs = 100; c.MapYs = 100;
                foreach (string k in book) c.Spells.Add(Content.SpellByKey(k)!.Id);
            }, map, (ushort)x, 16);
            return new Who(s, o, ch);
        }
        var caster = Player(16, key);
        var other = Player(beside ? 17 : 18);
        try { body(caster, other); }
        finally { _fx.World.LeaveMap(other.S, map); _fx.World.LeaveMap(caster.S, map); }
    }

    private static void Cast(Who caster, Who target, bool aimed = true)
    {
        caster.S.WithState(() => { NextActionTick.SetValue(caster.S, 0L); ActionCount.SetValue(caster.S, 0); });
        caster.Out.Clear(); target.Out.Clear();
        caster.S.Receive(SpellCastSupport.CastFrame(0, aimed ? target.S.PlayerId : null));
    }

    private static List<(uint, int)> Graphics(RecordingOutbound to) =>
        to.BodiesOf(ServerOp.Effect).Select(b =>
            (BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0)), b[4] - ServerConfig.Current.EfxWireOffset)).ToList();

    private static List<(uint, int)> Poses(RecordingOutbound to) =>
        to.BodiesOf(ServerOp.Action).Select(b => (BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0)), (int)b[4])).ToList();
}
