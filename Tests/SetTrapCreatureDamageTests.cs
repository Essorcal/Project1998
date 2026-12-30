using Server;
using Shared;
using Tests.Support;
using Xunit;
using static Tests.Support.TrapSupport;

namespace Tests;

/// <summary>
/// Set Trap's four damage kinds on a creature (the project owner, 2026-12-29, "As RTK": "A creature's armour raises or lowers the
/// damage, and the trap always leaves it at least 1 vita. The trap's graphic plays when it springs. Rogues can no longer kill or
/// earn experience with these alone."). They used to take their flat figure, kill and pay. RTK:
/// <c>rtklua/Accepted/NPCs/trap/rogue_traps/dart_trap.lua</c>, <c>repeating_dart_trap.lua</c>, <c>spear_trap.lua</c>,
/// <c>death_trap.lua</c>, through <c>calculateDamage</c> (<c>rtklua/Accepted/Scripts/scripts.lua:1163-1227</c>).
///
/// <para>Every trap is sprung by the creature's own committed step and lands through the tick's own flush.</para>
/// </summary>
[Collection("world")]
public sealed class SetTrapCreatureDamageTests
{
    private const int X = 20, Y = 20;

    private readonly SessionFixture _fx;
    private readonly ushort _map = SessionFixture.FreshMap();
    private static int _serial;
    public SetTrapCreatureDamageTests(SessionFixture fx) => _fx = fx;

    /// <summary>The figure is RTK's to 0 armour, more over it and less under it, armour held between -95 and 100
    /// (scripts.lua:1191-1200), and the graphic is the script's: 44 for Death, 12 for the rest. Red with the old flat
    /// figures in every row but the 0 armour ones, and there on the graphic.</summary>
    [Theory]
    [InlineData("dart", 0, 500, 12)]
    [InlineData("dart", 50, 750, 12)]
    [InlineData("repeating", 0, 500, 12)]
    [InlineData("repeating", -50, 250, 12)]
    [InlineData("spear", 0, 3_500, 12)]
    [InlineData("spear", -50, 1_750, 12)]
    [InlineData("spear", 400, 7_000, 12)]
    [InlineData("death", 0, 11_650, 44)]
    [InlineData("death", 20, 13_980, 44)]
    [InlineData("death", -400, 582, 44)]
    public void ArmourCountsAndTheGraphicPlays(string kind, int armour, int took, int anim) => With(1_000_000, (mob, _, _) =>
    {
        var (viewer, seen, _) = Player("Viewer");
        try
        {
            mob.Ac = armour;
            seen.Clear();
            Spring(mob, kind);
            Assert.Equal(took, 1_000_000 - mob.Hp);
            Assert.Equal(new[] { anim }, Effects(seen, mob.Id));
        }
        finally { _fx.World.LeaveMap(viewer, _map); }
    });

    /// <summary>More than the creature has left leaves 1, and so does a strike exactly equal to it, which the Pit trap's rule
    /// would let kill; at 1 vita nothing comes off and the graphic still plays. Nobody is paid, and a strike that landed marks
    /// the owner as its attacker. Red with <c>leavesOne</c> false in <c>World.TriggerTrapLocked</c> (the exact rows), and with
    /// the old flat figures.</summary>
    [Theory]
    [InlineData("dart", 499)]
    [InlineData("dart", 500)]
    [InlineData("repeating", 500)]
    [InlineData("spear", 3_500)]
    [InlineData("death", 11_650)]
    [InlineData("death", 200)]
    [InlineData("death", 2)]
    [InlineData("death", 1)]
    public void ItAlwaysLeavesOneVitaAndPaysNothing(string kind, int hp) => With(hp, (mob, owner, oc) =>
    {
        var (viewer, seen, _) = Player("Viewer");
        try
        {
            uint exp = oc.Exp;
            seen.Clear();
            Spring(mob, kind, owner.PlayerId);
            Assert.True(mob.Alive && mob.Hp == 1 && oc.Exp == exp && Effects(seen, mob.Id).Count == 1
                        && mob.TargetId == (hp == 1 ? 0u : owner.PlayerId),
                        $"{kind} from {hp}: vita {mob.Hp}, alive {mob.Alive}, exp {exp} -> {oc.Exp}, target {mob.TargetId}, " +
                        $"graphics [{string.Join(",", Effects(seen, mob.Id))}]");
        }
        finally { _fx.World.LeaveMap(viewer, _map); }
    });

    public enum First { Trap, PoisonTick, Pet, PlayersBlow, PitTrap }

    /// <summary>Whatever lands on the creature first in the same beat, the trap still leaves 1: another trap, a poison tick
    /// queued before its step, a pet's swing, a player's blow between the step and the landing, or a Pit trap, which itself
    /// leaves 1 of 5,000. Red with the cap read only as the trap springs (<c>World.ApplyTrapStrike</c>'s taken out).</summary>
    [Theory]
    [InlineData(First.Trap)]
    [InlineData(First.PoisonTick)]
    [InlineData(First.Pet)]
    [InlineData(First.PlayersBlow)]
    [InlineData(First.PitTrap)]
    public void ItLeavesOneVitaWhateverLandsFirstInTheBeat(First first) => With(5_000, (mob, owner, oc) =>
    {
        uint exp = oc.Exp;
        var pet = new Mob(_fx.World.AllocateMobId(), 1, X + 1, Y + 1, "Pet", 1_000) { MinDam = 1_000, MaxDam = 1_000 };
        _fx.World.AddMob(_map, pet);
        var q = new World.TickQueues();
        _fx.World.PlaceTrap(_map, X + 1, Y, first switch { First.Trap => "dart", First.PitTrap => World.PitTrap, _ => "spear" }, owner.PlayerId);
        _fx.World.PlaceTrap(_map, X + 2, Y, "spear", owner.PlayerId);
        _fx.World.UnderWorldLockForTest(() =>
        {
            var ctx = _fx.World.MobTickContextForTest(_map, q);
            if (first == First.PoisonTick) { q.PoisonTicks.Add(q.TrapDamage.Count); q.TrapDamage.Add((_map, mob, 1_000, 0)); }
            if (first == First.Pet) q.MobHits.Add((_map, pet, mob));
            Assert.True(World.MobMovement.StepToForTest(ctx, mob, X + 1, Y, East));
            Assert.True(World.MobMovement.StepToForTest(ctx, mob, X + 2, Y, East));
        });
        if (first == First.PlayersBlow) Assert.True(_fx.World.TryDamage(_map, mob, 4_000, out _, owner.PlayerId));
        _fx.World.FlushTickForTest(q);
        _fx.World.DespawnMob(_map, pet);
        Assert.True(mob.Alive && mob.Hp == (first == First.Trap ? 1_000 : 1) && oc.Exp == exp, $"vita {mob.Hp}, alive {mob.Alive}, exp {exp} -> {oc.Exp}");
    });

    /// <summary>Two Death traps in one beat on a creature with less than one of them: 1 vita left, nobody paid. A player's blow
    /// after them kills and pays as ever.</summary>
    [Fact]
    public void TwoTrapsInOneBeatLeaveOneVitaAndABlowAfterThemKills() => With(5_000, (mob, owner, oc) =>
    {
        uint exp = oc.Exp;
        var q = new World.TickQueues();
        _fx.World.PlaceTrap(_map, X + 1, Y, "death", owner.PlayerId);
        _fx.World.PlaceTrap(_map, X + 2, Y, "death", owner.PlayerId);
        _fx.World.UnderWorldLockForTest(() =>
        {
            var ctx = _fx.World.MobTickContextForTest(_map, q);
            Assert.True(World.MobMovement.StepToForTest(ctx, mob, X + 1, Y, East));
            Assert.True(World.MobMovement.StepToForTest(ctx, mob, X + 2, Y, East));
        });
        _fx.World.FlushTickForTest(q);
        Assert.True(mob.Alive && mob.Hp == 1 && oc.Exp == exp, $"vita {mob.Hp}, alive {mob.Alive}, exp {exp} -> {oc.Exp}");
        Assert.True(_fx.World.TryDamage(_map, mob, 1, out bool died, owner.PlayerId) && died);
    });

    /// <summary>A cast sleep's bonus goes to the trap that springs, once (calculateDamage's <c>block.sleep</c>,
    /// scripts.lua:1163-1227), and is spent by it; a Snare's armour counts, 20 worse. Red with the old flat figures.</summary>
    [Fact]
    public void ASleepBonusAndASnareCount() => With(1_000_000, (mob, _, _) =>
    {
        _fx.World.ArmDamageAmp(mob, 1.5, 600_000);
        Spring(mob, "spear");
        Assert.Equal(5_250, 1_000_000 - mob.Hp);
        Spring(mob, "spear");
        Assert.Equal(8_750, 1_000_000 - mob.Hp);
        Spring(mob, "snare");
        Spring(mob, "spear");
        Assert.Equal(8_750 + 4_200, 1_000_000 - mob.Hp);
    });

    // ===== helpers =======================================================================================

    private void With(int hp, Action<Mob, Session, Character> body)
    {
        var (owner, _, oc) = Player("Owner");
        var mob = new Mob(_fx.World.AllocateMobId(), 1, X, Y, $"Trapped {Interlocked.Increment(ref _serial)}", hp) { MaxHp = 1_000_000, Exp = 777 };
        _fx.World.AddMob(_map, mob);
        try { body(mob, owner, oc); }
        finally
        {
            if (mob.Alive) _fx.World.DespawnMob(_map, mob);
            ClearTraps(_fx.World, _map);
            _fx.World.LeaveMap(owner, _map);
        }
    }

    /// <summary>A trap on the creature's own tile, its real step onto it from the tile east, and that beat's flush.</summary>
    private void Spring(Mob mob, string kind, uint owner = Owner)
    {
        _fx.World.PlaceTrap(_map, X, Y, kind, owner);
        _fx.World.UnderWorldLockForTest(() => mob.X = X + 1);
        _fx.World.FlushTickForTest(Step(_fx.World, _map, mob, X, Y, 3));
        Assert.Equal(0, TrapsAt(_fx.World, _map, X, Y));
    }

    private (Session, RecordingOutbound, Character) Player(string name) =>
        _fx.PlayerWith($"TrapDmg{name}{Interlocked.Increment(ref _serial)}",
                       c => { c.Level = 50; c.MaxHp = 100_000; c.Hp = 100_000; Size(c, _map); }, _map, X, Y + 3);
}
