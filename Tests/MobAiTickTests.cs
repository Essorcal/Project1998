using System.Buffers.Binary;
using System.Text;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// The per-mob half of the tick (#36): <c>MobAiTick.Step</c> driven on one creature with no socket, and the
/// exception boundary <c>World.Tick</c> puts around it.
///
/// <para>Before the split, the only catch on the tick thread was <c>TickLoop</c>'s, and it abandoned the
/// whole beat: every packet the tick had queued for every map was dropped unsent, while the mobs that had
/// already stepped stayed stepped. The isolation test below is that failure, reproduced and then denied —
/// one rigged creature throws, and the healthy one next to it still reaches the wire.</para>
///
/// <para>The rigged creature is a real throw from a real line, not a seam: <c>Mob.Key</c> nulled with
/// <c>LastStandUntil</c> set, so the Last Stand check's <c>Content.MobBosses.TryGetValue(mob.Key, ...)</c>
/// hands a null key to a <c>Dictionary</c>, which refuses it with <c>ArgumentNullException</c>. Every branch
/// before that line either compares the key with <c>==</c> (null-safe) or never looks at it, and the mob
/// carries nothing else that would make an earlier branch fire — verified by reading <c>Step</c> top to
/// bottom, and pinned by <see cref="StepPropagatesAThrowToItsCaller"/>, which names the exception type.</para>
///
/// <para>Hygiene: the fixture's <c>World</c> is shared by every class in the <c>world</c> collection and has
/// no teardown, so each test that rigs a creature un-rigs it and each test that seats a player removes it
/// (<c>World.LeaveMap</c>) — in <c>finally</c>, so a red run cannot leave a creature that throws on every
/// beat for whatever drives the next one (the #108 review hit exactly that).</para>
/// </summary>
[Collection("world")]
public class MobAiTickTests
{
    private readonly SessionFixture _fx;

    public MobAiTickTests(SessionFixture fx) => _fx = fx;

    // Content-free maps (no registry row, no terrain, no warps, no spawns), one per test so nothing is shared.
    private const ushort StepMap = 60030, ThrowMap = 60031, TickMap = 60032, PoisonMap = 60033, BlindMap = 60034, AssertMap = 60035,
                         OrderMap = 60036, WiringMap = 60037, WanderMap = 60038, FaultMap = 60039, QuietMap = 60044,
                         SweepMap = 60045;

    /// <summary>Northeast Koguryo — the one map the Ice Beast melt is wired to (<c>World.IceBeastMap</c>), so
    /// the melt case below cannot use a content-free stand-in the way every other case here does. 36x22 by
    /// the registry, with (29,13) and (29,14) open in all four directions and no spawn on either: read off
    /// <c>Content.Maps</c>, <c>MapData</c> and the map's live mob list before the test was written.</summary>
    private const ushort KoguryoMap = 3040;

    private Mob Registered(ushort map, Mob mob)
    {
        _fx.World.AddMob(map, mob);
        return mob;
    }

    /// <summary>A creature that throws on a named line of <c>Step</c> — see the class doc. Rigged AFTER it is
    /// registered, so the spawn broadcast <c>AddMob</c> sends is an ordinary one. Undo with <see cref="Unrig"/>.</summary>
    private Mob Rigged(ushort map, ushort x, ushort y)
    {
        var mob = Registered(map, new Mob(_fx.World.AllocateMobId(), 1, x, y, "Faulty", 100));
        mob.Key = null!;
        mob.LastStandUntil = long.MaxValue;
        return mob;
    }

    private static void Unrig(Mob mob)
    {
        mob.Key = "";
        mob.LastStandUntil = 0;
    }

    // =====================================================================================================
    // Step on its own.
    // =====================================================================================================

    /// <summary>One creature, no player, no socket: standing three tiles south of its home with a two-tile
    /// leash, its beat is the walk home — one step north. The step lands in the context's move queue as
    /// the SOURCE tile (the 0x0C overshoot rule), the mob is on the new tile, and the collision index has
    /// vacated the old one and taken the new. No turn: it already faced north.
    ///
    /// <para>Deterministic on purpose. Wander rolls <c>Random.Shared</c>; the walk-home step toward a target
    /// on the same column has one candidate direction and takes it. What this pins is the walk-home block's
    /// hand-off to <c>StepMobToward</c>; the queue write it lands on is <c>StepMobTo</c>'s, in World.cs, a
    /// helper the extraction did not move — the two cases after this one pin writes inside <c>Step</c>.</para></summary>
    [Fact]
    public void StepQueuesTheMoveAndKeepsTheTileIndexCurrent()
    {
        var mob = new Mob(_fx.World.AllocateMobId(), 1, 5, 8, "Homesick", 100) { Wander = true };
        mob.HomeX = 5; mob.HomeY = 5;   // the constructor homes a mob where it stands; move home three tiles north
        Registered(StepMap, mob);

        World.MobTickContext ctx = null!;
        _fx.World.UnderWorldLockForTest(() =>
        {
            ctx = _fx.World.MobTickContextForTest(StepMap);
            Assert.Contains((5, 8), ctx.MobTiles);
            World.MobAiTick.Step(ctx, mob);
        });

        Assert.True(mob.Returning, "outside its leash, the creature should have started for home");
        var move = Assert.Single(ctx.Moves);
        Assert.Equal((StepMap, mob.Id, (ushort)5, (ushort)8, (byte)0), move);   // source tile, facing north
        Assert.Equal(((ushort)5, (ushort)7), (mob.X, mob.Y));
        Assert.Contains((5, 7), ctx.MobTiles);
        Assert.DoesNotContain((5, 8), ctx.MobTiles);
        Assert.Empty(ctx.Turns);
        Assert.Empty(ctx.Hits);
        Assert.Empty(ctx.TrapDamage);
    }

    /// <summary>The WANDER step's commit, pinned byte for byte, and the negative control for the melt case
    /// below: a creature that wanders one tile north broadcasts its SOURCE tile (the 0x0C forward-slide
    /// overshoot rule), vacates the tile it left and takes the one it arrived on, and springs the trap
    /// waiting on the destination exactly once, credited to the trap's owner. Nothing about that changed
    /// when #150 routed the commit through <c>MobMovement.StepMobTo</c>, which is the point of pinning it.
    ///
    /// <para><b>How it is made deterministic.</b> The wander block has no RNG seam — it rolls
    /// <c>Random.Shared</c> for whether to reconsider its facing and for which side to face — so the test
    /// removes the CHOICE instead of the roll. Home is the mob's own tile with <c>Leash = 1</c>, which
    /// leaves four candidate tiles; three of them are filled in the context's collision index, so the only
    /// tile the validation can ever pass is (5,4). The facing is forced north before each beat, which makes
    /// a step attempt land on roughly half of them (36% straight-ahead, plus a 1-in-4 side roll on the
    /// other 64%), and the loop stops the moment the mob moves. 200 beats is not a guess about timing: it
    /// is the bound at which the mob failing to step has probability ~0.48^200, and any real regression
    /// (the commit dropped, the leash test inverted, the candidate maths wrong) makes it fail every beat,
    /// so the assertions below fire rather than the loop hanging. <c>ctx.Turns</c> collects the re-facings
    /// of the beats that did not step and is deliberately not asserted on.</para>
    ///
    /// <para>Falsified by sending the DESTINATION tile instead of the source in <c>StepMobTo</c>: red,
    /// "Assert.Equal() Failure ... Expected: (60038, ..., 5, 5, 0) Actual: (60038, ..., 5, 4, 0)".</para></summary>
    [Fact]
    public void WanderStepBroadcastsItsSourceTileAndSpringsTheTrapOnItsDestination()
    {
        var mob = Registered(WanderMap, new Mob(_fx.World.AllocateMobId(), 1, 5, 5, "Roamer", 100)
        {
            Wander = true,
            Leash = 1,      // home is where it stands, so the leash box is the four neighbours
            MoveTime = 1,   // every beat is its turn, whatever TickMs is configured to
        });
        _fx.World.PlaceTrap(WanderMap, 5, 4, "dart", ownerId: 77);

        World.MobTickContext ctx = null!;
        _fx.World.UnderWorldLockForTest(() =>
        {
            ctx = _fx.World.MobTickContextForTest(WanderMap);
            ctx.MobTiles.Add((4, 5)); ctx.MobTiles.Add((6, 5)); ctx.MobTiles.Add((5, 6));   // only (5,4) is left
            for (int beat = 0; beat < 200 && mob.Y == 5; beat++)
            {
                mob.Dir = 0;
                World.MobAiTick.Step(ctx, mob);
            }
        });

        Assert.Equal(((ushort)5, (ushort)4), (mob.X, mob.Y));
        Assert.Equal((WanderMap, mob.Id, (ushort)5, (ushort)5, (byte)0), Assert.Single(ctx.Moves));
        Assert.Contains((5, 4), ctx.MobTiles);
        Assert.DoesNotContain((5, 5), ctx.MobTiles);
        var sprung = Assert.Single(ctx.TrapDamage);
        Assert.Same(mob, sprung.mob);
        Assert.Equal(WanderMap, sprung.map);
        Assert.Equal(77u, sprung.ownerId);
        Assert.True(sprung.dmg > 0);
        Assert.Empty(_fx.World.TrapsNear(WanderMap, 5, 4, 5));   // sprung once and gone
    }

    /// <summary>#150: an Ice Beast that WANDERS onto its lava melts, the same as one that chases, retreats,
    /// hops or darts onto it. Before this the tick's wander block committed its own step and the melt lived
    /// only in <c>MobMovement.StepMobTo</c>, so the one commit path that skipped <c>StepMobTo</c> was the
    /// one that skipped the melt.
    ///
    /// <para>Not hypothetical. <c>HomeX/HomeY</c> are written in two places — the retreat step and the
    /// charm-expiry branch's "Re-home it where it actually is" — and the beast is charmable
    /// (<c>mobs.csv</c> row 48, <c>MobIsBoss = 0</c>), so letting a charm lapse a tile short of the lava
    /// re-homes a wild, wandering beast with the lava inside its leash. Reproduced on a synthetic mob by
    /// the #151 review (<c>reviews/PR151-by-opus.md</c>, F1). This test starts from that end state — a
    /// wandering beast homed at (29,14) standing on (29,13) — rather than replaying the charm, because what
    /// is under test is the commit, not how the beast got there.</para>
    ///
    /// <para>Determinism, the collision fill and the 200-beat bound are the negative control's above. The
    /// lethal half of the melt is asserted on the context's own queue; the animation half is asserted on the
    /// wire, through a watcher on the same map and <c>FlushTickForTest</c>, because <c>_deferredFx</c> is
    /// private to <c>World</c> and gets no seam for one test.</para>
    ///
    /// <para>Red before the change with <c>Assert.Single() Failure: The collection was empty</c> on
    /// <c>ctx.TrapDamage</c> — the inline wander commit carried no melt.</para></summary>
    [Fact]
    public void AWanderingIceBeastMeltsOnItsLava()
    {
        // Inside the FX box the melt broadcasts over the lava tile (World.FxHalfW/FxHalfH, 19x17 either side
        // of (29,14)) and nowhere near the four tiles the wander step chooses between.
        var (watcher, outbound) = _fx.Player("MeltWatcher", KoguryoMap, x: 25, y: 12);
        // A viewer with Magic Effect off is sent all of it but the graphic (the project owner, 2026-12-29, "As RTK"): the
        // script's sendAnimation (ice_beast.lua:29) asks each viewer's option in clif_sendanimation (rtk/src/map/clif.c:8717).
        // MagicEffectOptionTests has the other graphics.
        var (noMagic, noMagicOut, _) = _fx.PlayerWith("MeltNoMagic", c => c.SettingFlags &= ~Character.SettingBit(5),
                                                      KoguryoMap, x: 25, y: 13);
        var beast = new Mob(_fx.World.AllocateMobId(), 1, 29, 13, "Ice Beast", 100)
        {
            Key = "ice_beast",   // World.IceBeastKey: the melt is keyed on this and on the map id
            Wander = true,
            Leash = 1,
            MoveTime = 1,
        };
        beast.HomeX = 29; beast.HomeY = 14;   // re-homed onto the lava row by a lapsed charm; see the doc
        try
        {
            Registered(KoguryoMap, beast);

            var q = new World.TickQueues();
            World.MobTickContext ctx = null!;
            _fx.World.UnderWorldLockForTest(() =>
            {
                ctx = _fx.World.MobTickContextForTest(KoguryoMap, q);
                ctx.MobTiles.Add((28, 13)); ctx.MobTiles.Add((30, 13));   // (29,12) is outside the leash
                for (int beat = 0; beat < 200 && beast.Y == 13; beat++)
                {
                    beast.Dir = 2;
                    World.MobAiTick.Step(ctx, beast);
                }
            });

            Assert.Equal(((ushort)29, (ushort)14), (beast.X, beast.Y));   // stepped onto the lava (x 29-30, y 14-16)
            Assert.Equal((KoguryoMap, beast.Id, (ushort)29, (ushort)13, (byte)2), Assert.Single(ctx.Moves));

            var melt = Assert.Single(ctx.TrapDamage);
            Assert.Same(beast, melt.mob);
            Assert.Equal((KoguryoMap, beast.MaxHp, 0u), (melt.map, melt.dmg, melt.ownerId));

            outbound.Clear(); noMagicOut.Clear();
            _fx.World.FlushTickForTest(q);
            // The melt's graphic and then the killing blow's empty bar; with the option off, the bar alone.
            // RTK: mob:sendAnimation(4, 5), graphic 4 (rtklua/Accepted/Mobs/ice_beast.lua:29).
            Assert.Equal(new[] { "29:04", "13:00" }, OverTheBeast(outbound));   // IceBeastMeltAnim (EfxWireOffset 0), 0%
            Assert.Equal(new[] { "13:00" }, OverTheBeast(noMagicOut));
            Assert.False(beast.Alive);

            string[] OverTheBeast(RecordingOutbound seen) => seen.Frames
                .Select(f => { TkPacket.TryParse(f, out var p, out _); return (p.Opcode, Body: TkCrypt.Crypt(p.Body, p.Increment, TkCrypt.LoginKey)); })
                .Where(f => f.Opcode is ServerOp.Effect or ServerOp.Damage && BinaryPrimitives.ReadUInt32BigEndian(f.Body) == beast.Id)
                .Select(f => $"{f.Opcode:x2}:{(f.Opcode == ServerOp.Effect ? f.Body[4] : f.Body[5]):x2}").ToArray();
        }
        finally
        {
            beast.Hp = 0;   // out of the map's live-mob set: this is a real content map the fixture shares
            _fx.World.LeaveMap(watcher, KoguryoMap);
            _fx.World.LeaveMap(noMagic, KoguryoMap);
        }
    }

    /// <summary>A venomed creature, held still: the poison tick is the first thing <c>Step</c> queues and the
    /// paralysis check is where it returns, so the beat is exactly two lines of the moved body and nothing
    /// rolls <c>Random.Shared</c>. Pins <c>Step</c>'s own <c>trapDamage.Add</c> (the poison block), the
    /// never-lethal clamp (7 off a creature on 100 is 7), the owner credited with the tick, and the 1500 ms
    /// cadence: a second beat inside the window queues nothing.
    ///
    /// <para>Falsified by deleting the <c>trapDamage.Add</c> line in <c>World.MobAiTick.cs</c>: red.</para></summary>
    [Fact]
    public void StepQueuesThePoisonTickFromItsOwnBody()
    {
        var mob = Registered(PoisonMap, new Mob(_fx.World.AllocateMobId(), 1, 5, 5, "Venomed", 100)
        {
            PoisonUntil = long.MaxValue, PoisonNextTick = 0, PoisonTickDam = 7, PoisonOwnerId = 42,
            FrozenUntil = long.MaxValue,   // held still: Step returns at the paralysis check, before any roll
        });

        World.MobTickContext ctx = null!;
        _fx.World.UnderWorldLockForTest(() =>
        {
            ctx = _fx.World.MobTickContextForTest(PoisonMap);
            World.MobAiTick.Step(ctx, mob);
            World.MobAiTick.Step(ctx, mob);   // inside the 1500 ms window: no second tick
        });

        var tick = Assert.Single(ctx.TrapDamage);
        Assert.Equal((PoisonMap, mob, 7, 42u), tick);
        Assert.True(mob.PoisonNextTick > Environment.TickCount64 + 1000, "the next tick should be ~1500 ms out");
        Assert.Equal(100, mob.Hp);        // the damage is applied by the flush, outside the lock — not here
        Assert.Empty(ctx.Moves);
        Assert.Empty(ctx.Turns);
        Assert.Empty(ctx.Hits);
    }

    /// <summary>A blinded creature with a player standing directly south of it: it cannot see, so it does not
    /// chase and does not wander, but it lashes out at whoever is in arm's reach — turning to face them first.
    /// The turn and the swing are both <c>Step</c>'s own writes (the blind block), and the path to them
    /// rolls nothing. Pins the face-then-swing order, the timer reset on the swing, and that the sighted
    /// target is dropped (<c>TargetId</c> cleared) even though someone is adjacent.
    ///
    /// <para>Falsified by deleting the blind block's <c>hits.Add</c> line in <c>World.MobAiTick.cs</c>: red.</para></summary>
    [Fact]
    public void StepQueuesTheBlindSwingFromItsOwnBody()
    {
        var (bystander, _) = _fx.Player("BlindBystander", BlindMap, x: 5, y: 6);
        try
        {
            var mob = Registered(BlindMap, new Mob(_fx.World.AllocateMobId(), 1, 5, 5, "Blinded", 100)
            {
                BlindUntil = long.MaxValue,
                AttackTime = 1,          // swings on its first beat, whatever TickMs is configured to
                TargetId = 999_999,      // a sighted target it must forget: blind creatures drop what they were fighting
            });

            World.MobTickContext ctx = null!;
            _fx.World.UnderWorldLockForTest(() =>
            {
                ctx = _fx.World.MobTickContextForTest(BlindMap);
                World.MobAiTick.Step(ctx, mob);
            });

            Assert.Equal(0u, mob.TargetId);
            var turn = Assert.Single(ctx.Turns);
            Assert.Equal((BlindMap, mob.Id, (byte)2), turn);   // faced south, toward the bystander
            Assert.Equal(2, mob.Dir);
            var hit = Assert.Single(ctx.Hits);
            Assert.Same(mob, hit.mob);
            Assert.Same(bystander, hit.target);
            Assert.Equal(0, mob.AttackTimer);                  // the swing spent the timer
            Assert.Empty(ctx.Moves);                           // blind: no chase, no wander
            Assert.Equal(((ushort)5, (ushort)5), (mob.X, mob.Y));
        }
        finally { _fx.World.LeaveMap(bystander, BlindMap); }
    }

    /// <summary>The guard is the tick's, not <c>Step</c>'s: driven directly, a throw comes out. This is the
    /// half the isolation test leans on — if <c>Step</c> ever swallowed its own exceptions, the tick test
    /// below would pass for the wrong reason.</summary>
    [Fact]
    public void StepPropagatesAThrowToItsCaller()
    {
        var mob = Rigged(ThrowMap, 5, 5);
        try
        {
            Assert.Throws<ArgumentNullException>(() =>
                _fx.World.UnderWorldLockForTest(() => World.MobAiTick.Step(_fx.World.MobTickContextForTest(ThrowMap), mob)));
        }
        finally { Unrig(mob); }
    }

#if DEBUG
    /// <summary>The contract at the top of <c>Step</c>, and the one at the top of the context constructor:
    /// both refuse to run without <c>World._lock</c>. Both directions, in the <c>SessionActorTests</c> shape —
    /// under the lock they are silent, off it they are loud. Debug-only by construction, like every lock
    /// assert in <c>docs/common/Locking.md</c>: the assert is compiled out of Release, so the test is too,
    /// and the Release suite proves nothing about it (the test host turns a failed <c>Debug.Assert</c> into
    /// a <c>DebugAssertException</c> carrying the message; a Debug server process would fail fast).
    ///
    /// <para>The creature is a plain one that would do nothing on its beat, so if the assert ever stopped
    /// firing the unlocked call would run to completion harmlessly — and this test would go red on
    /// <c>Assert.NotNull</c>, which is the point. Falsified by deleting the assert line: red.</para></summary>
    [Fact]
    public void StepOutsideTheWorldLockAsserts()
    {
        var mob = Registered(AssertMap, new Mob(_fx.World.AllocateMobId(), 1, 5, 5, "Unlocked", 100));

        World.MobTickContext ctx = null!;
        var rightWay = Record.Exception(() => _fx.World.UnderWorldLockForTest(() =>
        {
            ctx = _fx.World.MobTickContextForTest(AssertMap);
            World.MobAiTick.Step(ctx, mob);
        }));
        Assert.Null(rightWay);

        Assert.False(_fx.World.HoldsWorldLock);
        var wrongWay = Record.Exception(() => World.MobAiTick.Step(ctx, mob));
        Assert.NotNull(wrongWay);
        Assert.Contains("nowhere else", wrongWay!.Message);

        var wrongContext = Record.Exception(() => _fx.World.MobTickContextForTest(AssertMap));
        Assert.NotNull(wrongContext);
        Assert.Contains("build it under World._lock", wrongContext!.Message);
    }
#endif

    // =====================================================================================================
    // The whole beat.
    // =====================================================================================================

    /// <summary>Two creatures on one map with a player watching; the first is rigged to throw, the second is
    /// an aggressive chaser standing five tiles north of the player. One beat through the real <c>Tick</c>:
    /// the chaser's step reaches the watcher's outbound as a 0x0C (source tile, facing south), and the log
    /// names the creature that was skipped and carries its exception.
    ///
    /// <para>Falsified two ways, and they fail differently. With BOTH guards removed from <c>World.Tick</c>
    /// (today's shape) the <c>ArgumentNullException</c> escapes <c>TickOnceForTest</c> and the test is red
    /// before its first assertion: the abandoned beat, nothing flushed. With only the per-mob try removed,
    /// the per-map guard swallows the throw instead, the WHOLE map loses its beat — the chaser never steps —
    /// and the test is red on the chaser's target (the first assertion) after the log wait runs out its
    /// ceiling, because the per-map line does not name the creature.</para>
    ///
    /// <para>The chaser's beat is deterministic: the unprovoked-aggro scan locks onto the only player, the
    /// chase step toward a target on the same column has one candidate direction, and the tile is free.
    /// It is registered SECOND so the sweep reaches it after the throw.</para></summary>
    [Fact]
    public void OneMobThrowingDoesNotCostTheOthersTheirPackets()
    {
        var (watcher, outbound) = _fx.Player("TickWatcher", TickMap, x: 5, y: 10);
        var faulty = Rigged(TickMap, 8, 5);
        try
        {
            var chaser = Registered(TickMap, new Mob(_fx.World.AllocateMobId(), 1, 5, 5, "Chaser", 100)
            {
                Wander = true, Aggressive = true,
                MoveTime = 1,   // its move turn comes on its first beat, whatever TickMs is configured to
            });
            outbound.Clear();   // both spawns are drawn already; only the beat's own traffic from here

            string log;
            // Exclusive while held: this class is in the `world` collection and the log tests are in `log`,
            // so the two run at the same time, and an unguarded save/restore of Console.Out here is what
            // silently discarded THEIR redirect (see Tests/Support/ConsoleTap.cs).
            using (var tap = ConsoleTap.Acquire())
            {
                _fx.World.TickOnceForTest();
                // Log is a queue drained by its own writer thread; give the line a moment to reach the console.
                log = tap.WaitFor($"#{faulty.Id}", TimeSpan.FromSeconds(10));
            }

            Assert.Equal(watcher.PlayerId, chaser.TargetId);   // it locked onto the watcher
            Assert.Equal(((ushort)5, (ushort)6), (chaser.X, chaser.Y));
            var moves = outbound.BodiesOf(0x0C).Where(b => BinaryPrimitives.ReadUInt32BigEndian(b) == chaser.Id).ToList();
            var move = Assert.Single(moves);
            Assert.Equal(5, BinaryPrimitives.ReadUInt16BigEndian(move.AsSpan(4)));   // source x
            Assert.Equal(5, BinaryPrimitives.ReadUInt16BigEndian(move.AsSpan(6)));   // source y
            Assert.Equal(2, move[8]);                                                  // facing south, toward the watcher

            Assert.Contains($"#{faulty.Id} on map {TickMap}", log);
            Assert.Contains(nameof(ArgumentNullException), log);
            Assert.Equal(((ushort)8, (ushort)5), (faulty.X, faulty.Y));   // skipped where the throw found it
        }
        finally
        {
            Unrig(faulty);
            _fx.World.LeaveMap(watcher, TickMap);
        }
    }

    // =====================================================================================================
    // What a fault costs the log, and when (#109).
    // =====================================================================================================

    /// <summary>The shape of a content fault: <see cref="FaultCount"/> creatures of one bad row, all
    /// throwing, for <see cref="FaultBeats"/> beats, on a watched map with one healthy chaser among them.
    ///
    /// <para>Pins the three claims of #109 together. The stack is written ONCE for the fault, not once per
    /// throw. The repeats cost at most one line a beat, and that line counts the throws that went WITHOUT a
    /// stack, and says so — 19 on the first beat (the twentieth throw is the one whose stack was written,
    /// and is not in the count) and 20 on each beat after. And nothing
    /// about any of it is written while <c>World._lock</c> is held: the sink's probe reads
    /// <see cref="World.HoldsWorldLock"/> on the logging thread as each line is formatted. The chaser
    /// closing on the watcher is the other half of the isolation test above, over several beats instead of
    /// one: the faults cost the healthy creature nothing.</para>
    ///
    /// <para>Falsified by putting the old per-throw <c>Log.Error(..., e)</c> back in the per-mob catch in
    /// <c>World.Tick</c>, in place of the <c>faults.Add</c>: red on the lock probe — the first of the
    /// hundred stack lines was written with the lock held — and, with the probe assertion commented out, on
    /// <c>Assert.Single</c> over the stack lines (100 of them).</para></summary>
    [Fact]
    public void ThrowingCreaturesCostOneStackPerFaultAndOneCountLinePerBeat()
    {
        var (watcher, _) = _fx.Player("FaultWatcher", FaultMap, x: 5, y: 10);
        var faulty = new List<Mob>();
        try
        {
            for (int i = 0; i < FaultCount; i++) faulty.Add(Rigged(FaultMap, (ushort)(20 + i), 20));
            var chaser = Registered(FaultMap, new Mob(_fx.World.AllocateMobId(), 1, 5, 5, "FaultChaser", 100)
            {
                Wander = true, Aggressive = true, MoveTime = 1,
            });

            IReadOnlyList<LogLineSink.Entry> lines;
            using (var sink = LogLineSink.Acquire(probe: () => _fx.World.HoldsWorldLock))
            {
                for (int beat = 0; beat < FaultBeats; beat++) _fx.World.TickOnceForTest();
                lines = sink.Lines;
            }

            string stackNeedle = $"on map {FaultMap} is skipped this beat";
            var ours = lines.Where(e => e.Line.Contains(stackNeedle) || CountOn(e.Line, FaultMap) >= 0).ToList();
            Assert.All(ours, e => Assert.False(e.Probe, $"written with World._lock held: {e.Line}"));

            var stack = Assert.Single(ours, e => e.Line.Contains(stackNeedle));
            Assert.Equal(LogLevel.Error, stack.Level);
            Assert.Contains(nameof(ArgumentNullException), stack.Line);
            Assert.Contains("\n      ", stack.Line);   // Log.Detail's continuation: the stack is on it

            var counts = ours.Select(e => CountOn(e.Line, FaultMap)).Where(n => n >= 0).ToList();
            var firstCountLine = ours.First(e => CountOn(e.Line, FaultMap) >= 0).Line;
            Assert.Contains($"skipped this beat with no stack (each fault's stack is logged at its first throw): {FaultCount - 1} creature(s)",
                            firstCountLine);   // the wording names what the number counts
            Assert.Equal(FaultBeats, counts.Count);   // one count line a beat, every beat
            Assert.Equal(FaultCount - 1, counts[0]);
            Assert.All(counts.Skip(1), n => Assert.Equal(FaultCount, n));

            Assert.Equal(watcher.PlayerId, chaser.TargetId);
            Assert.True(chaser.Y > 5, $"the healthy chaser should have closed on the watcher, but stands at ({chaser.X},{chaser.Y})");
            for (int i = 0; i < FaultCount; i++)
                Assert.Equal(((ushort)(20 + i), (ushort)20), (faulty[i].X, faulty[i].Y));   // skipped, every beat
        }
        finally
        {
            foreach (var f in faulty) Unrig(f);
            _fx.World.LeaveMap(watcher, FaultMap);
        }
    }

    /// <summary>When a fault that stopped logs its stack again: after more than
    /// <see cref="World.MobFaultQuietBeatsForTest"/> beats without a throw. One creature throws for two beats
    /// (a stack, then a count line), is mended for the quiet window plus one, and is broken again for one
    /// beat — a second stack, because a fault coming back is news. Nothing is written for the mended beats.
    ///
    /// <para>Falsified by making <c>FaultThrottle.Admit</c> admit only a key it has never seen (dropping the
    /// quiet test): red on the stack count, one where two were expected.</para></summary>
    [Fact]
    public void AFaultThatWentQuietLogsItsStackAgainWhenItReturns()
    {
        var (watcher, _) = _fx.Player("QuietWatcher", QuietMap, x: 5, y: 10);
        var faulty = Rigged(QuietMap, 20, 20);   // not a wanderer: mended, it stands still
        try
        {
            IReadOnlyList<LogLineSink.Entry> lines;
            using (var sink = LogLineSink.Acquire(probe: () => _fx.World.HoldsWorldLock))
            {
                _fx.World.TickOnceForTest();   // stack
                _fx.World.TickOnceForTest();   // count x1
                Unrig(faulty);
                for (int beat = 0; beat <= World.MobFaultQuietBeatsForTest; beat++) _fx.World.TickOnceForTest();
                faulty.Key = null!;
                faulty.LastStandUntil = long.MaxValue;
                _fx.World.TickOnceForTest();   // back after the quiet window: stack again
                lines = sink.Lines;
            }

            string stackNeedle = $"#{faulty.Id} on map {QuietMap} is skipped this beat";
            Assert.Equal(2, lines.Count(e => e.Line.Contains(stackNeedle)));
            Assert.Equal(new[] { 1 }, lines.Select(e => CountOn(e.Line, QuietMap)).Where(n => n >= 0));
            Assert.All(lines.Where(e => e.Line.Contains(stackNeedle)), e => Assert.False(e.Probe));
        }
        finally
        {
            Unrig(faulty);
            _fx.World.LeaveMap(watcher, QuietMap);
        }
    }

    /// <summary>The PER-MAP guard gets the same treatment as the per-creature one: a map whose sweep throws
    /// on every beat writes one stack, then one count line a beat, all of it outside <c>World._lock</c>. The
    /// throw comes from <see cref="World.SweepProbeForTest"/>, inside that guard — see its doc for why a
    /// content-free map cannot produce one on its own.
    ///
    /// <para>Falsified by putting the old <c>Log.Error(..., e)</c> back in the per-map catch in
    /// <c>World.Tick</c>: red on the lock probe, and with that assertion commented out, on
    /// <c>Assert.Single</c> over the stack lines (five).</para></summary>
    [Fact]
    public void ASweepThatThrowsCostsOneStackAndOneCountLinePerBeat()
    {
        var (watcher, _) = _fx.Player("SweepWatcher", SweepMap, x: 5, y: 10);
        Registered(SweepMap, new Mob(_fx.World.AllocateMobId(), 1, 20, 20, "SweepBystander", 100));   // a sweep needs a creature to run
        _fx.World.SweepProbeForTest = id => { if (id == SweepMap) throw new InvalidOperationException("rigged sweep fault"); };
        try
        {
            IReadOnlyList<LogLineSink.Entry> lines;
            using (var sink = LogLineSink.Acquire(probe: () => _fx.World.HoldsWorldLock))
            {
                for (int beat = 0; beat < FaultBeats; beat++) _fx.World.TickOnceForTest();
                lines = sink.Lines;
            }

            string stackNeedle = $"map {SweepMap} is skipped this beat";
            string countNeedle = $"map {SweepMap} sweep {nameof(InvalidOperationException)} x1";
            var ours = lines.Where(e => e.Line.Contains(stackNeedle) || e.Line.Contains(countNeedle)).ToList();
            Assert.All(ours, e => Assert.False(e.Probe, $"written with World._lock held: {e.Line}"));

            var stack = Assert.Single(ours, e => e.Line.Contains(stackNeedle));
            Assert.Equal(LogLevel.Error, stack.Level);
            Assert.Contains("rigged sweep fault", stack.Line);
            Assert.Equal(FaultBeats - 1, ours.Count(e => e.Line.Contains(countNeedle)));   // the first beat's throw is the stack
        }
        finally
        {
            _fx.World.SweepProbeForTest = null;
            _fx.World.LeaveMap(watcher, SweepMap);
        }
    }

    private const int FaultCount = 20, FaultBeats = 5;

    /// <summary>The count a per-beat fault line gives the rigged (null-key) creatures on
    /// <paramref name="map"/>, or -1 when <paramref name="line"/> is not such a line.</summary>
    private static int CountOn(string line, ushort map)
    {
        var m = System.Text.RegularExpressions.Regex.Match(
            line, $@"'' on map {map} {nameof(ArgumentNullException)} x(\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value) : -1;
    }

    /// <summary>The drain ORDER of <c>World.FlushTick</c>, on the wire (#107). Phases (3), (4) and (4.5) are
    /// not three independent loops that happen to be written in that sequence — the sequence IS the
    /// behaviour, and moving the flush into its own method is only safe if it is pinned.
    ///
    /// <para><b>What this pins, exactly:</b> viewports before moves, moves before turns, turns before swings
    /// — the three boundaries below, and no more. The rest of the (3)-(6) sequence (the deferred visuals and
    /// Lua hooks, regen, the clock, the weather) is NOT covered here; it is preserved by the fact that the
    /// flush body was moved into <c>FlushTick</c> verbatim, which is a different kind of evidence. Do not
    /// read a green run here as a licence to reorder those.</para>
    ///
    /// <para>One beat, one watcher, two creatures. The STEPPER stands one row below the watcher's view rect
    /// and walks home into it: its new tile is what phase (3) reconciles, so the watcher gets its spawn
    /// (0x07) from <c>ReconcileViews</c> and then its move (0x0C) from phase (4) — and only in that order,
    /// because <c>Session.MoveMob</c> is a no-op for a mob the client has not been shown. Send the move
    /// first and the client never sees the step at all: that is the despawn/off-screen-0x0C desync the
    /// comment on phase (3) is about. The SWINGER stands adjacent to the watcher but facing away from it, so
    /// its beat queues a turn and no move: the turn (0x11) comes out of phase (4) after every move, and the
    /// swing (0x1A) out of phase (4.5) after that.</para>
    ///
    /// <para>Also the no-work-queue pin: this beat tops up no forage box (the map is content-free) and, all
    /// but always, rolls no weather period (the warm-up beat syncs it first), so nothing goes out for either
    /// — exactly one 0x07 reaches the watcher (the stepper's spawn; a forage placement would be a second one,
    /// since <c>ShowGroundItem</c> draws through the same packet) and no 0x1F. The weather half has a real
    /// window: the period turns over every ~15 real minutes, and the gap between the warm-up beat and the
    /// measured one, while milliseconds wide, is not zero. So <c>WeatherModel.PeriodNow()</c> is read either
    /// side of the measured beat and the 0x1F assertion is skipped if it moved, rather than the test being
    /// flaky a few times a year.</para>
    ///
    /// <para>What that pins is the WIRE: a beat with no forage and no weather change sends neither packet.
    /// It does not distinguish <c>null</c> from an empty list — an eager <c>new()</c> on either field would
    /// pass it just the same. The null-until-used laziness is an allocation property, visible by reading the
    /// two <c>?</c> declarations on <c>TickQueues</c>, and is not worth a production seam to test.</para>
    ///
    /// <para>Deterministic: the stepper is outside its two-tile leash on the same column as its home, so the
    /// walk-home step has one candidate direction and rolls nothing; the swinger is cardinally adjacent, so
    /// it turns to face the watcher and swings on its first beat (<c>AttackTime = 1</c>) rather than stepping.
    ///
    /// <para>Falsified three ways, each restored afterwards. Moving the <c>q.Hits</c> loop above
    /// <c>ReconcileViews()</c> in <c>FlushTick</c>: red with "the move must precede the swing (move at 6,
    /// swing at 0)". Moving the <c>q.Turns</c> loop above <c>q.Moves</c>: red with "the move must precede the
    /// turn (move at 2, turn at 1)". Moving the <c>q.Hits</c> loop above <c>q.Turns</c>: red with "the turn
    /// must precede the swing (turn at 7, swing at 2)".</para></summary>
    [Fact]
    public void FlushSendsViewportsThenMovesThenHits()
    {
        var (watcher, outbound) = _fx.Player("OrderWatcher", OrderMap, x: 5, y: 10);
        try
        {
            // Warm-up beat with the map still empty: it syncs World._lastWeatherPeriod, so the measured beat
            // below almost never rolls a weather period. Almost: the period turns over every ~15 real
            // minutes (WeatherModel.PeriodHours) and the window between the two beats, though milliseconds
            // wide, is not zero. So the period is read either side of the measured beat and the 0x1F
            // assertion is made only when it did not move — see the end of the test.
            _fx.World.TickOnceForTest();

            // One row below the watcher's 17x15 view rect (rows -1..13 for a 12x12 map), so it is not drawn
            // yet; three tiles from home with a two-tile leash, so its beat is one step north into view.
            var stepper = new Mob(_fx.World.AllocateMobId(), 1, 5, 14, "Stepper", 100) { Wander = true };
            stepper.HomeX = 5; stepper.HomeY = 11;
            Registered(OrderMap, stepper);

            var swinger = Registered(OrderMap, new Mob(_fx.World.AllocateMobId(), 1, 5, 9, "Swinger", 100)
            {
                Aggressive = true,
                AttackTime = 1,   // swings on its first beat, whatever TickMs is configured to
                Dir = 0,          // facing AWAY from the watcher, so the swing branch queues a turn first
            });
            outbound.Clear();   // the swinger's own spawn is drawn already; only the beat's traffic from here

            long periodBefore = WeatherModel.PeriodNow();
            _fx.World.TickOnceForTest();
            long periodAfter = WeatherModel.PeriodNow();

            Assert.Equal(((ushort)5, (ushort)13), (stepper.X, stepper.Y));   // stepped into view
            Assert.Equal(watcher.PlayerId, swinger.TargetId);                // locked onto the watcher
            Assert.Equal(((ushort)5, (ushort)9), (swinger.X, swinger.Y));    // adjacent: swung, did not step

            Assert.Equal(2, swinger.Dir);                                    // turned to face it before swinging

            int spawn = IndexOfFrame(outbound, 0x07, b => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(6)) == stepper.Id);
            int move  = IndexOfFrame(outbound, 0x0C, b => BinaryPrimitives.ReadUInt32BigEndian(b) == stepper.Id);
            int turn  = IndexOfFrame(outbound, 0x11, b => BinaryPrimitives.ReadUInt32BigEndian(b) == swinger.Id);
            int swing = IndexOfFrame(outbound, 0x1A, b => BinaryPrimitives.ReadUInt32BigEndian(b) == swinger.Id);

            Assert.True(spawn >= 0, "phase (3) should have spawned the stepper into the watcher's view");
            Assert.True(move  >= 0, "phase (4) should have streamed the stepper's move");
            Assert.True(turn  >= 0, "phase (4) should have streamed the swinger's turn");
            Assert.True(swing >= 0, "phase (4.5) should have sent the swinger's attack pose");
            Assert.True(spawn < move,  $"the viewport spawn must precede the move (spawn at {spawn}, move at {move})");
            Assert.True(move  < turn,  $"the move must precede the turn (move at {move}, turn at {turn})");
            Assert.True(turn  < swing, $"the turn must precede the swing (turn at {turn}, swing at {swing})");

            // The turn is the swinger's, facing south — one turn frame, so "after every move" is exact.
            var tn = Assert.Single(outbound.BodiesOf(0x11));
            Assert.Equal(swinger.Id, BinaryPrimitives.ReadUInt32BigEndian(tn));
            Assert.Equal(2, tn[4]);
            Assert.Single(outbound.BodiesOf(0x0C));

            // The move is the step's SOURCE tile, facing north — the 0x0C overshoot rule.
            var mv = outbound.BodiesOf(0x0C).Single(b => BinaryPrimitives.ReadUInt32BigEndian(b) == stepper.Id);
            Assert.Equal(5, BinaryPrimitives.ReadUInt16BigEndian(mv.AsSpan(4)));
            Assert.Equal(14, BinaryPrimitives.ReadUInt16BigEndian(mv.AsSpan(6)));
            Assert.Equal(0, mv[8]);

            // No forage placement: the map is content-free, so nothing tops up on it, and a placement would
            // show as a second 0x07 (ShowGroundItem draws through the same creature-list packet a spawn does).
            Assert.Single(outbound.BodiesOf(0x07));
            // No weather frame — asserted only if the period really did stand still across the beat.
            if (periodBefore == periodAfter) Assert.Empty(outbound.BodiesOf(0x1F));
        }
        finally { _fx.World.LeaveMap(watcher, OrderMap); }
    }

    /// <summary>The context's eleven queue fields are the TICK's queues, not copies and not each other (#107).
    ///
    /// <para>This PR rewrote a thirteen-argument constructor into a four-argument one, which is exactly the
    /// edit that ships a crossed pair. Ten of the eleven wirings are protected by the compiler — the tuple
    /// types differ — but <c>HealthShows</c> and <c>ExpiredPets</c> are both
    /// <c>List&lt;(ushort map, Mob mob)&gt;</c>, so swapping those two compiles and, before this test,
    /// left the whole suite green. Reference identity covers all eleven in one pass and costs nothing.</para>
    ///
    /// <para>Falsified by swapping <c>HealthShows</c> and <c>ExpiredPets</c> in the <c>MobTickContext</c>
    /// constructor: red with "Assert.Same() Failure: Values are not the same instance".</para></summary>
    [Fact]
    public void TheContextsQueuesAreTheTicksOwnQueues()
    {
        var q = new World.TickQueues();
        World.MobTickContext ctx = null!;
        _fx.World.UnderWorldLockForTest(() => ctx = _fx.World.MobTickContextForTest(WiringMap, q));

        Assert.Same(q.Moves, ctx.Moves);
        Assert.Same(q.Turns, ctx.Turns);
        Assert.Same(q.Hits, ctx.Hits);
        Assert.Same(q.MobCasts, ctx.MobCasts);
        Assert.Same(q.Chatter, ctx.Chatter);
        Assert.Same(q.MobHits, ctx.MobHits);
        Assert.Same(q.TrapDamage, ctx.TrapDamage);
        Assert.Same(q.PoisonTicks, ctx.PoisonTicks);
        Assert.Same(q.FxRepeats, ctx.FxRepeats);
        Assert.Same(q.HealthShows, ctx.HealthShows);
        Assert.Same(q.ExpiredPets, ctx.ExpiredPets);
    }

    /// <summary>The same two same-typed wirings again, this time end to end on the wire: an entry on
    /// <c>HealthShows</c> has to come out as an over-head HP bar (0x13) for that mob, and an entry on
    /// <c>ExpiredPets</c> as a despawn (0x0E) for that one. Swap the two in the constructor and each mob
    /// gets the other's packet — a bug the type system cannot see and the reference-identity test above
    /// states abstractly; this one states it as what the player would witness.
    ///
    /// <para>The pet half runs through a REAL producer: a conjured creature whose lifetime has lapsed is
    /// queued by <c>Step</c>'s ownership-expiry block, with no roll anywhere on the path. The heal half has
    /// no deterministic producer — <c>SuteAi.TryHeal</c> is the only writer of <c>HealthShows</c> in the
    /// tree and it is gated on a 1-in-12 <c>Random.Shared</c> roll, a 20 s cooldown and Sute reaching his
    /// red bar with a target in range — so that entry is placed through <c>ctx.HealthShows</c>, the context
    /// field the constructor wired, which is the thing under test. Driving <c>Step</c> and then
    /// <c>FlushTick</c> over one shared <c>TickQueues</c> is what <c>MobTickContextForTest(map, q)</c> and
    /// <c>FlushTickForTest</c> exist for.</para>
    ///
    /// <para>Falsified by swapping <c>HealthShows</c> and <c>ExpiredPets</c> in the <c>MobTickContext</c>
    /// constructor: red with "the HP bar must be drawn over the healed mob (expected #100001, got #100000)
    /// — HealthShows and ExpiredPets are crossed". The two producer assertions above it are deliberately
    /// written against the CONTEXT's fields, so they still pass under the swap and the failure lands where
    /// it belongs, on the wire.</para></summary>
    [Fact]
    public void HealthShowsAndExpiredPetsReachTheWireOnTheirOwnMobs()
    {
        var (watcher, outbound) = _fx.Player("WiringWatcher", WiringMap, x: 5, y: 10);
        try
        {
            var pet = Registered(WiringMap, new Mob(_fx.World.AllocateMobId(), 1, 5, 8, "Conjured", 100)
            {
                OwnerId = watcher.PlayerId,
                PetExpiresAt = 1,   // already lapsed: Environment.TickCount64 is never below 1
                Summoned = true,    // conjured, not mind-controlled: the despawn ending
            });
            var healed = Registered(WiringMap, new Mob(_fx.World.AllocateMobId(), 1, 5, 12, "Healed", 100));
            healed.Hp = 50;

            var q = new World.TickQueues();
            World.MobTickContext ctx = null!;
            _fx.World.UnderWorldLockForTest(() =>
            {
                ctx = _fx.World.MobTickContextForTest(WiringMap, q);
                World.MobAiTick.Step(ctx, pet);              // real producer for the ExpiredPets half
                ctx.HealthShows.Add((WiringMap, healed));    // see the doc comment for why this half is placed
            });
            // Both producers fired, asserted on the CONTEXT's fields so this holds whatever the wiring is —
            // what happens to the two entries after that is the flush's business, below.
            Assert.Same(pet, Assert.Single(ctx.ExpiredPets).mob);
            Assert.Same(healed, Assert.Single(ctx.HealthShows).mob);

            outbound.Clear();
            _fx.World.FlushTickForTest(q);

            uint barId = BinaryPrimitives.ReadUInt32BigEndian(Assert.Single(outbound.BodiesOf(0x13)));
            Assert.True(barId == healed.Id,
                $"the HP bar must be drawn over the healed mob (expected #{healed.Id}, got #{barId}) — " +
                "HealthShows and ExpiredPets are crossed");
            Assert.Equal(50, outbound.BodiesOf(0x13)[0][5]);   // 50/100 hp: a half-full bar, this mob's number

            var despawned = outbound.BodiesOf(0x0E).SelectMany(DespawnedIds).ToList();
            Assert.True(despawned.Contains(pet.Id) && !despawned.Contains(healed.Id),
                $"the despawn must be the expired pet's (#{pet.Id}) and not the healed mob's (#{healed.Id}); " +
                $"despawned: {string.Join(", ", despawned)}");
        }
        finally { _fx.World.LeaveMap(watcher, WiringMap); }
    }

    /// <summary>The ids inside one 4.95 despawn body: a count byte then that many u32BE ids.</summary>
    private static IEnumerable<uint> DespawnedIds(byte[] body)
    {
        for (int i = 0; i < body[0]; i++)
            yield return BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(1 + i * 4));
    }

    /// <summary>The position of the FIRST recorded frame carrying <paramref name="opcode"/> whose decrypted
    /// body satisfies <paramref name="body"/>, or -1. Indexes across every frame rather than within one
    /// opcode, which is the only way to compare the order of two different packets.</summary>
    private static int IndexOfFrame(RecordingOutbound outbound, byte opcode, Func<byte[], bool> body)
    {
        for (int i = 0; i < outbound.Frames.Count; i++)
        {
            if (!TkPacket.TryParse(outbound.Frames[i], out var pkt, out _)) continue;
            if (pkt.Opcode != opcode) continue;
            if (body(TkCrypt.Crypt(pkt.Body, pkt.Increment, TkCrypt.LoginKey))) return i;
        }
        return -1;
    }

}
