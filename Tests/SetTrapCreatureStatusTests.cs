using Server;
using Shared;
using Tests.Support;
using Xunit;
using static Tests.Support.TrapSupport;

namespace Tests;

/// <summary>
/// What a Snare and a Flash trap do to a creature (the project owner, 2026-12-29, "Both as RTK": "A snared creature keeps moving
/// and takes more damage. A flashed creature stands still and loses its target, but still hits anyone next to it."). Both used
/// to freeze it, for 75 s and 10 s, and still last as long. RTK: <c>rtklua/Accepted/NPCs/trap/rogue_traps/snare_trap.lua</c>
/// (armour +20, :56), <c>flash_trap.lua</c> (<c>blind.cast</c>, Spells/NPCs/blind.lua).
///
/// <para>Every trap is sprung by the creature's own committed step. Nothing waits: a deadline is read, or a beat is made due.</para>
/// </summary>
[Collection("world")]
public sealed class SetTrapCreatureStatusTests
{
    private const int X = 20, Y = 20, BaseAc = 10;
    private const long SlackMs = 5_000;

    private readonly SessionFixture _fx;
    private readonly ushort _map = SessionFixture.FreshMap();
    private static int _serial;
    public SetTrapCreatureStatusTests(SessionFixture fx) => _fx = fx;

    /// <summary>75 s of armour 20 worse, graphic 1 once and no repeat of it (RTK never runs the script's graphic 34), no hold
    /// and no curse slot, and 100 raw lands 130 at armour 10. At its end the armour is back. Red with the old hold.</summary>
    [Fact]
    public void ASnareOnlyMakesArmourWorse() => With("", mob =>
    {
        var (viewer, seen, _) = Viewer(X, Y + 3);
        try
        {
            seen.Clear();
            Spring(mob, "snare");
            long left = mob.Statuses![World.SnareTrapSlot].Until - Environment.TickCount64;
            Assert.True(mob.Ac == BaseAc + 20 && left is > 75_000 - SlackMs and <= 75_000 && mob.FrozenUntil == 0 && mob.BlindUntil == 0
                        && Effects(seen, mob.Id).SequenceEqual(new[] { 1 }) && (mob.FxRepeats is null || mob.FxRepeats.All(f => f.Until == 0))
                        && !_fx.World.MobHasStatus(mob, "curses"),
                        $"AC {mob.Ac}, {left} ms, frozen {mob.FrozenUntil}, graphics [{string.Join(",", Effects(seen, mob.Id))}]");
            _fx.World.UnderWorldLockForTest(() =>
            {
                for (int i = 0; i < mob.Buffs!.Count; i++)
                    mob.Buffs[i] = new Mob.TimedBuff { Stat = mob.Buffs[i].Stat, Amount = mob.Buffs[i].Amount, Key = mob.Buffs[i].Key, ExpiresAt = 1 };
                World.MobAiTick.Step(_fx.World.MobTickContextForTest(_map), mob);
            });
            Assert.Equal(BaseAc, mob.Ac);
        }
        finally { _fx.World.LeaveMap(viewer, _map); }
    });

    /// <summary>Snared, it still chases the player it was fighting and hits them when it reaches them. Red with the old hold:
    /// it never moves.</summary>
    [Fact]
    public void ASnaredCreatureStillChasesAndHits() => With("", mob =>
    {
        var (prey, _, _) = Viewer(X + 5, Y);
        try
        {
            Spring(mob, "snare");
            mob.Wander = true; mob.MoveTime = 1; mob.AttackTime = 1; mob.TargetId = prey.PlayerId;
            bool hit = false;
            for (int beat = 0; beat < 200 && !hit; beat++)
            {
                var q = new World.TickQueues();
                _fx.World.UnderWorldLockForTest(() => World.MobAiTick.Step(_fx.World.MobTickContextForTest(_map, q), mob));
                hit = q.Hits.Any(h => ReferenceEquals(h.mob, mob) && ReferenceEquals(h.target, prey));
            }
            Assert.True(hit && mob.X == X + 4 && mob.TargetId == prey.PlayerId, $"hit {hit}, at ({mob.X},{mob.Y}), target {mob.TargetId}");
        }
        finally { _fx.World.LeaveMap(prey, _map); }
    });

    /// <summary>Nothing on a creature already cursed (a minor curse too) or snared (snare_trap.lua:21, :38): its armour and
    /// what it carries stay, no graphic, and the trap is used up. A Vex lands over a Snare, as in RTK. Red with the curse test
    /// taken out of <c>World.TriggerTrapLocked</c>.</summary>
    [Theory]
    [InlineData("curses")]
    [InlineData("minorcurses")]
    [InlineData("snare")]
    public void ASnareDoesNothingOverACurseOrASnare(string running) => With("", mob =>
    {
        var (viewer, seen, _) = Viewer(X, Y + 3);
        try
        {
            if (running == "snare") Spring(mob, "snare");
            else Assert.True(_fx.World.ApplyMobCurse(mob, running, "armor", 5, 60_000, "vex_mage"));
            var was = (mob.Ac, mob.Buffs!.Count, _fx.World.MobStatusKey(mob, running));
            long until = mob.Statuses!.Values.Max(s => s.Until);
            seen.Clear();
            Spring(mob, "snare");
            Assert.Equal((was, until), ((mob.Ac, mob.Buffs!.Count, _fx.World.MobStatusKey(mob, running)), mob.Statuses.Values.Max(s => s.Until)));
            Assert.Empty(Effects(seen, mob.Id));
            if (running != "snare") return;
            Assert.True(_fx.World.ApplyMobCurse(mob, "curses", "armor", 5, 60_000, "vex_mage"));
            Assert.Equal(BaseAc + 25, mob.Ac);
        }
        finally { _fx.World.LeaveMap(viewer, _map); }
    });

    /// <summary>A mythic boss is snared as any creature, and neither its curse shrug nor its Last Stand ends it: RTK's walk the
    /// <c>curses</c> table (AI/mob_ai_mythic.lua, Mobs/mob.lua), which has no Snare. Red with the Snare in the curses
    /// slot.</summary>
    [Fact]
    public void ABossDoesNotShrugASnareOff()
    {
        string boss = Content.MobBosses.Values.First(b => b.HealAmount > 0 && b.LastStandMs > 0).MobKey;
        With(boss, mob =>
        {
            Spring(mob, "snare");
            _fx.World.UnderWorldLockForTest(() => _fx.World.EndCursesLocked(mob));
            Assert.True(mob.Ac == BaseAc + 20 && _fx.World.MobHasStatus(mob, World.SnareTrapSlot), $"AC {mob.Ac}");
        });
    }

    /// <summary>A Flash is a Smoke screen's blind for 10 s, on a boss too: the blinds slot under RTK's key <c>blind</c>, the
    /// target forgotten, no hold, no graphic. It stands still however long its prey waits, and hits one who stands beside it.
    /// Red with the old hold.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFlashBlindsForTenSeconds(bool boss) =>
        With(boss ? Content.MobBosses.Values.First(b => b.HealAmount > 0).MobKey : "", mob =>
        {
            var (far, seen, _) = Viewer(X + 5, Y);
            try
            {
                mob.Wander = true; mob.TargetId = far.PlayerId; mob.MoveTime = 1; mob.AttackTime = 1;
                seen.Clear();
                Spring(mob, "flash");
                long left = mob.BlindUntil - Environment.TickCount64;
                Assert.True(left is > 10_000 - SlackMs and <= 10_000 && _fx.World.MobStatusKey(mob, "blinds") == "blind"
                            && mob.TargetId == 0 && mob.FrozenUntil == 0 && Effects(seen, mob.Id).Count == 0,
                            $"{left} ms, slot {_fx.World.MobStatusKey(mob, "blinds")}, target {mob.TargetId}, frozen {mob.FrozenUntil}");
                mob.BlindUntil += 600_000;   // so that a slow machine does not outlast it
                Assert.Empty(Beats(mob, 50));
                Assert.Equal((X, Y), ((int)mob.X, (int)mob.Y));
                var (near, _, _) = Viewer(X, Y + 1);
                try { Assert.Contains(near, Beats(mob, 5)); }
                finally { _fx.World.LeaveMap(near, _map); }
            }
            finally { _fx.World.LeaveMap(far, _map); }
        });

    /// <summary>A creature already blind keeps its own blind's time, and the trap is used up.</summary>
    [Fact]
    public void AFlashDoesNothingOverABlind() => With("", mob =>
    {
        Assert.True(_fx.World.ApplyMobStatus(mob, "blinds", 60_000, false, true, spellKey: "smoke_screen"));
        long until = mob.BlindUntil;
        Spring(mob, "flash");
        Assert.Equal((until, "smoke_screen"), (mob.BlindUntil, _fx.World.MobStatusKey(mob, "blinds")));
    });

    // ===== helpers =======================================================================================

    private void With(string key, Action<Mob> body)
    {
        var mob = new Mob(_fx.World.AllocateMobId(), 1, X, Y, $"Trapped {Interlocked.Increment(ref _serial)}", 1_000_000) { Key = key, Ac = BaseAc, HomeX = X, HomeY = Y };
        _fx.World.AddMob(_map, mob);
        try { body(mob); }
        finally { _fx.World.DespawnMob(_map, mob); }
    }

    /// <summary>A trap on the creature's own tile, its real step onto it from the tile east, and that beat's flush.</summary>
    private void Spring(Mob mob, string kind)
    {
        _fx.World.PlaceTrap(_map, X, Y, kind, Owner);
        _fx.World.UnderWorldLockForTest(() => mob.X = X + 1);
        _fx.World.FlushTickForTest(Step(_fx.World, _map, mob, X, Y, 3));
        Assert.Equal(0, TrapsAt(_fx.World, _map, X, Y));
    }

    /// <summary>The players it swung at in <paramref name="n"/> beats.</summary>
    private List<Session> Beats(Mob mob, int n)
    {
        var hit = new List<Session>();
        for (int i = 0; i < n; i++)
        {
            var q = new World.TickQueues();
            _fx.World.UnderWorldLockForTest(() => World.MobAiTick.Step(_fx.World.MobTickContextForTest(_map, q), mob));
            hit.AddRange(q.Hits.Select(h => h.target));
        }
        return hit;
    }

    private (Session, RecordingOutbound, Character) Viewer(int x, int y) =>
        _fx.PlayerWith($"SnareViewer{Interlocked.Increment(ref _serial)}",
                       c => { c.MaxHp = 100_000; c.Hp = 100_000; Size(c, _map); }, _map, (ushort)x, (ushort)y);
}
