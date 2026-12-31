using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// The third spawn system: a creature that lives "somewhere in these caves" (<c>MobSpawnRules.csv</c>'s
/// <c>Regions</c>, <c>World.SpawnDirector</c>'s <c>SpawnRegion</c>), which is the Nine-tailed fox and nothing
/// else. RTK's <c>Mobs/boss_spawn.lua</c>: at most two over five Kugnae cave maps and three over seven Buya ones,
/// never two placed on one map, on a random map and tile each time, filled up at every tenth minute of the clock.
/// Without it nothing places <c>nine_tailed_fox</c>, and the Poet's Star armour stops at its first step without
/// anything failing.
///
/// <para>Every fact builds a <see cref="World"/> of its own and drives the real entry, beat, kill and reload. No
/// fact waits for the clock: a region's next mark is moved with <c>SetRegionClocksForTest</c>, into the past for "a
/// mark has gone by" and an hour ahead for "none has". Where the draw is random, a fact asserts what holds for
/// every draw, or fills the caves with standing creatures (<see cref="Stuff"/>) until one answer is left.</para>
///
/// <para>The Buya maps are this class's alone: <see cref="AnEntryWarmsAndFillsTheWholeBuyaRegion"/> drops their
/// terrain from the cache to start cold.</para>
/// </summary>
[Collection("world")]
public class SpawnRegionTests
{
    private const string Fox = "nine_tailed_fox";
    private static readonly ushort[] Kugnae = { 73, 75, 76, 77, 78 };
    private static readonly ushort[] Buya = { 393, 394, 395, 396, 397, 398, 399 };
    private const int KugnaeCap = 2, BuyaCap = 3, TenMinutes = 600;
    private const int JinsunId = 38;            // Kugnae's Poet guildmaster, who runs the armour chains and the minor quest
    private const ushort Elsewhere = 60_230;    // no Maps.csv row and in no region: where a player waits outside the caves

    private static readonly MethodInfo ResolveSwing =
        typeof(Session).GetMethod("ResolveSwing", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static int _serial;
    private readonly SessionFixture _fx;
    public SpawnRegionTests(SessionFixture fx) => _fx = fx;

    // ---- the data --------------------------------------------------------------------------------------------

    /// <summary>The two regions as the project owner decided them (2026-12-31): RTK's maps and numbers, and ten
    /// minutes for both, where RTK's Kugnae half refills within seconds. The three foxes on map 4 are other
    /// creatures and keep their points.</summary>
    [Fact]
    public void TheFoxHasTheTwoRegionsAndNoOtherSpawnRow()
    {
        var def = Content.MobByKey(Fox)!;
        var regions = Content.MobSpawnRules[Fox].Regions!;
        Assert.Equal(2, regions.Length);
        Assert.Equal(Kugnae, regions[0].Maps);
        Assert.Equal((KugnaeCap, TenMinutes), (regions[0].Count, regions[0].EverySec));
        Assert.Equal(Buya, regions[1].Maps);
        Assert.Equal((BuyaCap, TenMinutes), (regions[1].Count, regions[1].EverySec));
        Assert.All(regions.SelectMany(r => r.Maps), m => Assert.True(Content.Maps.ContainsKey(m), $"map {m} does not render"));

        Assert.DoesNotContain(Content.Spawns, s => s.MobId == def.Id);
        Assert.DoesNotContain(Content.AreaSpawns, a => a.MobId == def.Id);
        Assert.Equal(new[] { "nine_tailed_fox_buya", "nine_tailed_fox_buya2", "nine_tailed_fox_buya3" },
                     Content.SpawnsFor(4).Select(s => Content.MobById(s.MobId)?.Key).Where(k => k?.StartsWith(Fox) == true).OrderBy(k => k));
    }

    /// <summary>A region that does not read is left out, whole, and the good one beside it stays: a mistyped map
    /// must not become a region of the maps that did read.</summary>
    [Theory]
    [InlineData("73+75:2:600", 1)]
    [InlineData("73+75:2:600|76:1:60", 2)]
    [InlineData("73+x:2:600|76:1:60", 1)]
    [InlineData("73+75:2", 0)]
    [InlineData("73+75:0:600", 0)]
    [InlineData("73+75:2:0", 0)]
    [InlineData("", 0)]
    public void ARegionThatDoesNotReadIsLeftOut(string cell, int want) =>
        Assert.Equal(want, Content.ParseSpawnRegions("test_region", cell).Length);

    /// <summary>The marks are the clock's own tenth minutes, not ten minutes after anything that happened.</summary>
    [Theory]
    [InlineData(1_798_750_800, 1_798_751_400)]   // on a mark: the next one
    [InlineData(1_798_750_801, 1_798_751_400)]
    [InlineData(1_798_751_399, 1_798_751_400)]
    public void TheNextMarkIsTheNextTenthMinuteOfTheClock(long now, long mark)
    {
        Assert.Equal(mark, World.SpawnDirector.NextMark(now, TenMinutes));
        Assert.Equal(0, DateTimeOffset.FromUnixTimeSeconds(mark).Minute % 10);
        Assert.Equal(0, DateTimeOffset.FromUnixTimeSeconds(mark).Second);
    }

    // ---- where they are ----------------------------------------------------------------------------------------

    /// <summary>The first entry to one Buya map after a start: the three foxes are there at once, on three of the
    /// seven maps, each on open ground; nothing is built in Kugnae's region, where nobody is; and every other
    /// creature of the entered map is at the number its own rows give it.
    ///
    /// <para>And no terrain is read under the world lock. The fact holds the lock and starts the entry on another
    /// thread, as <c>SpawnDirectorRoomTests</c> does for the bosses: with the lock held, only the warm can bring the
    /// other six maps into the cache. Red after five seconds with the region half of
    /// <c>SpawnDirector.PrewarmRoomMaps</c> removed.</para></summary>
    [Fact]
    public void AnEntryWarmsAndFillsTheWholeBuyaRegion()
    {
        var world = new World();
        var cold = Buya.Where(m => m != 393).ToArray();
        foreach (var m in cold) MapData.ForgetForTest(m);
        Assert.All(cold, m => Assert.False(MapData.IsLoadedForTest(m), $"map {m} should be cold to start with; something else loaded it"));

        var s = Seat(world, 393, (1, 27));
        var entering = new Thread(() => world.EnterMap(s, 393)) { IsBackground = true, Name = "region-entrant" };
        bool warmWhileHeld = false;
        world.UnderWorldLockForTest(() =>
        {
            entering.Start();
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!cold.All(MapData.IsLoadedForTest) && waited.ElapsedMilliseconds < 5000) Thread.Sleep(5);
            warmWhileHeld = cold.All(MapData.IsLoadedForTest);
        });
        Assert.True(entering.Join(TimeSpan.FromSeconds(30)), "the entry did not finish once the lock was released");
        Assert.True(warmWhileHeld, "the region's other maps were not warmed before the entry took the world lock");

        AssertPlacedWell(world, s, Buya, BuyaCap);
        Assert.Empty(Foxes(world, s, Kugnae));
        AssertTheOthersAreAsTheirRowsSay(world, s, 393);
    }

    /// <summary>Kugnae the same, from each of its five maps, and what the group rows place there is untouched.</summary>
    [Fact]
    public void TheFirstEntryToAnyKugnaeMapFindsTheRegionFull()
    {
        foreach (var map in Kugnae)
        {
            var world = new World();
            var s = Seat(world, map, OpenTile(map));
            world.EnterMap(s, map);
            AssertPlacedWell(world, s, Kugnae, KugnaeCap);
            Assert.Empty(Foxes(world, s, Buya));
            AssertTheOthersAreAsTheirRowsSay(world, s, map);
        }
    }

    /// <summary>With room on one map only, one fox is placed and the second is not put beside it.
    /// <para>Red with the map kept among the free ones after a fox is put on it (<c>FillRegion</c>'s
    /// <c>RemoveAt</c>).</para></summary>
    [Fact]
    public void NeverTwoOnOneMapEvenWithRoomNowhereElse()
    {
        var world = new World();
        foreach (var map in Kugnae) if (map != 76) Stuff(world, map);
        var s = Seat(world, 73, OpenTile(73));
        world.EnterMap(s, 73);
        Assert.Equal(76, Assert.Single(Foxes(world, s, Kugnae)).Map);

        // Nor beside one that lived through the mark, on a map with all its room.
        AMarkGoesBy(world);
        Sweep(world);
        Assert.Single(Foxes(world, s, Kugnae));
    }

    /// <summary>The whole region stuffed but for one tile. A player arriving on that tile gets no fox under them;
    /// once they have left it, the next fill puts the one fox there. So a taken tile is refused, a player's own
    /// included, and an open one is found however few there are.
    /// <para>Red with the arrival tile not handed to <c>OccupiedTiles</c>: a fox on the entering player.</para></summary>
    [Fact]
    public void TheOneOpenTileIsFoundAndAnArrivingPlayersTileIsNot()
    {
        var world = new World();
        var tile = OpenTile(77);
        foreach (var map in Kugnae) Stuff(world, map, map == 77 ? tile : null);
        var s = Seat(world, 77, tile);
        world.EnterMap(s, 77);
        Assert.Empty(Foxes(world, s, Kugnae));

        world.LeaveMap(s, 77);
        AMarkGoesBy(world);
        var other = Seat(world, 75, OpenTile(75));
        world.EnterMap(other, 75);
        var fox = Assert.Single(Foxes(world, other, Kugnae));
        Assert.Equal((77, tile.X, tile.Y), (fox.Map, fox.Mob.X, fox.Mob.Y));
    }

    /// <summary>Open ground shut in on all four sides, on the maps that have any, as (x, y): by walls, and 396's
    /// (24,26) by three walls and the warp to 398 on its south side.</summary>
    private static readonly Dictionary<ushort, (ushort X, ushort Y)[]> WalledOff = new()
    {
        [73]  = new (ushort, ushort)[] { (8, 0), (16, 0), (11, 17) },
        [76]  = new (ushort, ushort)[] { (3, 16), (7, 16), (10, 29), (11, 29), (12, 29) },
        [78]  = new (ushort, ushort)[] { (21, 24) },
        [393] = new (ushort, ushort)[] { (8, 0), (16, 0), (11, 17) },
        [394] = new (ushort, ushort)[] { (11, 2), (28, 3) },
        [395] = new (ushort, ushort)[] { (28, 3), (2, 19) },
        [396] = new (ushort, ushort)[] { (3, 16), (7, 16), (24, 26), (10, 29), (11, 29), (12, 29) },
    };

    /// <summary>What a fill chooses among, on each of the twelve maps: every open tile but the walled-off ones, and
    /// nothing else is lost. Then the reason for the rule, asked without it: walking from the tiles the warps set a
    /// player down on, by the player's own step test, a player can stand on or beside every tile that is left. A warp
    /// tile is no place to stand: it takes the player away.
    /// <para>Red with <c>RegionTiles</c> answering <c>OpenTiles</c>, and on 396 with <c>StepLeaves</c> counting a
    /// step onto a warp as a way out.</para></summary>
    [Fact]
    public void NoRegionTileIsOutOfAPlayersReach()
    {
        foreach (var map in Kugnae.Concat(Buya))
        {
            var open = World.SpawnDirector.OpenTiles(map, Nobody, 0, 0, 0, 0);
            var chosenFrom = World.SpawnDirector.RegionTiles(map, Nobody);
            Assert.Equal(WalledOff.GetValueOrDefault(map, Array.Empty<(ushort, ushort)>()), open.Except(chosenFrom));
            Assert.Empty(chosenFrom.Except(open));

            var walked = WalkedFromTheWarps(map);
            Assert.All(chosenFrom, t => Assert.True(
                walked.Contains((t.X, t.Y)) || Around(t.X, t.Y).Any(n => walked.Contains((n.X, n.Y))),
                $"no player can get to {map}:{t.X}:{t.Y}"));
        }
    }

    /// <summary>The fill itself: with a walled-off tile the only one free in the whole region, no fox is placed. An
    /// ordinary last tile is used (<see cref="TheOneOpenTileIsFoundAndAnArrivingPlayersTileIsNot"/>).
    /// <para>Red with <c>FillRegion</c> choosing among <c>OpenTiles</c>.</para></summary>
    [Fact]
    public void AFillLeavesAWalledOffTileEmptyThoughItIsTheOnlyOne()
    {
        var world = new World();
        foreach (var map in Kugnae) Stuff(world, map, map == 73 ? (11, 17) : null);
        var s = Seat(world, 75, OpenTile(75));
        world.EnterMap(s, 75);
        Assert.Empty(Foxes(world, s, Kugnae));
    }

    /// <summary>A map with no <c>.map</c> file has no walls, so no tile of it is refused for them. Every map has its
    /// file today (<c>ContentSmokeTests</c>), so the question is asked without a map.</summary>
    [Fact]
    public void AMapWithoutTerrainRefusesNoTile() => Assert.True(World.SpawnDirector.StepLeaves(73, null, 0, 0));

    // ---- when they come back ------------------------------------------------------------------------------------

    /// <summary>A killed fox stays away until the next mark, whoever walks in or out meanwhile, and the first sweep
    /// after it fills the region up: the survivor where it was, a new one beside it on another map. The clock a fill
    /// sets is the next tenth minute.
    /// <para>Red with the <c>NextFillUnix</c> test removed from the sweep or from the entry (back before the mark),
    /// with the region loop removed from <c>RefillDueGroups</c> (never back while someone hunts there), and with the
    /// clock set to ten minutes from now.</para></summary>
    [Fact]
    public void AKilledFoxIsBackAtTheNextMarkAndNotBefore()
    {
        var world = new World();
        var s = Seat(world, 75, OpenTile(75));
        long before = Now();
        world.EnterMap(s, 75);
        long after = Now();
        long clock = Clocks(world)[0];
        Assert.True(clock % TenMinutes == 0 && clock > before && clock <= after + TenMinutes, $"the fill at {before}..{after} set the clock to {clock}");

        NoMarkComes(world);
        var first = Foxes(world, s, Kugnae);
        Assert.Equal(KugnaeCap, first.Count);
        Assert.True(world.DespawnMob(first[0].Map, first[0].Mob));
        Sweep(world);
        Assert.Equal(first[1].Mob.Id, Assert.Single(Foxes(world, s, Kugnae)).Mob.Id);
        world.LeaveMap(s, 75);
        world.EnterMap(s, 73);
        Assert.Equal(first[1].Mob.Id, Assert.Single(Foxes(world, s, Kugnae)).Mob.Id);

        AMarkGoesBy(world);
        before = Now();
        Sweep(world);
        after = Now();
        var back = Foxes(world, s, Kugnae);
        Assert.Equal(KugnaeCap, back.Count);
        Assert.Contains(back, f => f.Mob.Id == first[1].Mob.Id);
        Assert.Equal(KugnaeCap, back.Select(f => f.Map).Distinct().Count());
        clock = Clocks(world)[0];
        Assert.True(clock % TenMinutes == 0 && clock > before && clock <= after + TenMinutes, $"the sweep at {before}..{after} set the clock to {clock}");
    }

    /// <summary>With nobody in the region a mark builds nothing, and is not lost: the next player to enter, by
    /// another map than the last one left, finds it full.</summary>
    [Fact]
    public void AMarkThatPassesWithNobodyThereIsFoundOnTheNextEntry()
    {
        var world = new World();
        var s = Seat(world, 78, OpenTile(78));
        world.EnterMap(s, 78);
        foreach (var f in Foxes(world, s, Kugnae)) Assert.True(world.DespawnMob(f.Map, f.Mob));
        world.LeaveMap(s, 78);
        world.EnterMap(s, Elsewhere);

        AMarkGoesBy(world);
        Sweep(world);
        Assert.Empty(Foxes(world, s, Kugnae));

        world.LeaveMap(s, Elsewhere);
        world.EnterMap(s, 73);
        AssertPlacedWell(world, s, Kugnae, KugnaeCap);
    }

    /// <summary>The pick is made again at every return: over forty refills the foxes stand on every map of the
    /// region and never keep to a tile. All forty missing one of the five maps has a chance below one in ten
    /// million (two maps of five each time: 0.6 to the 40th, times five).</summary>
    [Fact]
    public void EveryReturnPicksAFreshMapAndTile()
    {
        var world = new World();
        var s = Seat(world, 75, OpenTile(75));
        world.EnterMap(s, 75);
        var maps = new HashSet<ushort>();
        var tiles = new HashSet<(ushort, ushort, ushort)>();
        for (int i = 0; i < 40; i++)
        {
            var now = Foxes(world, s, Kugnae);
            AssertPlacedWell(world, s, Kugnae, KugnaeCap);
            foreach (var f in now)
            {
                maps.Add(f.Map);
                tiles.Add((f.Map, f.Mob.X, f.Mob.Y));
                Assert.True(world.DespawnMob(f.Map, f.Mob));
            }
            AMarkGoesBy(world);
            world.LeaveMap(s, 75);
            world.EnterMap(s, 75);
        }
        Assert.Equal(Kugnae, maps.OrderBy(m => m));
        Assert.True(tiles.Count > 40, $"80 foxes stood on {tiles.Count} tiles");
    }

    /// <summary><c>@reload</c> tears every creature down and fills a region someone is in again: two, not four and
    /// not none, and the rebuilt region still counts and still comes back at a mark. A second reload the same.
    /// <para>Red with <c>_regions.Clear()</c> removed from <c>SpawnDirector.Clear</c>: four regions.</para></summary>
    [Fact]
    public void AReloadKeepsTheCapsAndEveryFoxIsStillCounted()
    {
        var world = new World();
        var s = Seat(world, 76, OpenTile(76));
        world.EnterMap(s, 76);
        for (int reload = 0; reload < 2; reload++)
        {
            var old = Foxes(world, s, Kugnae).Select(f => f.Mob.Id).ToHashSet();
            NoMarkComes(world);
            world.RebuildPopulation();
            var foxes = Foxes(world, s, Kugnae);
            Assert.Equal(KugnaeCap, foxes.Count);
            Assert.DoesNotContain(foxes, f => old.Contains(f.Mob.Id));
            Assert.Equal(2, Clocks(world).Length);

            AMarkGoesBy(world);
            Sweep(world);
            Assert.Equal(foxes.Select(f => f.Mob.Id).Order(), Foxes(world, s, Kugnae).Select(f => f.Mob.Id).Order());   // full: nothing added

            Assert.True(world.DespawnMob(foxes[0].Map, foxes[0].Mob));
            AMarkGoesBy(world);
            Sweep(world);
            Assert.Equal(KugnaeCap, Foxes(world, s, Kugnae).Count);
        }
    }

    // ---- a region whose fill throws -------------------------------------------------------------------------------

    /// <summary>A region that throws on a map entry costs only itself: the player is in, the map's own creatures and
    /// the fox's region, which is filled after it, are all there, and the region stays due. Each entry writes it once,
    /// after the lock, as a region and with where it is written: the first with its stack, the next without.
    /// <para>The creature is one <c>BuildMob</c> refuses, a negative move time, as in <c>SpawnRowGuardTests</c>. Red
    /// with the catch in <c>EnterRegions</c> gone (the entry throws), and with the log calling it a group
    /// member.</para></summary>
    [Fact]
    public void ARegionThatThrowsOnAnEntryCostsOnlyItself()
    {
        var world = new World();
        var broken = Broken(990_301);
        world.UnderWorldLockForTest(() => world.SpawnsForTest.AddRegionForTest(broken, 1, TenMinutes, Kugnae));
        var s = Seat(world, 75, OpenTile(75));
        var later = Seat(world, 75, World.SpawnDirector.OpenTiles(75, Nobody, 0, 0, 0, 0)[0]);

        IReadOnlyList<LogLineSink.Entry> lines;
        using (var sink = LogLineSink.Acquire(probe: () => world.HoldsWorldLock))
        {
            world.EnterMap(s, 75);
            AssertPlacedWell(world, s, Kugnae, KugnaeCap);
            AssertTheOthersAreAsTheirRowsSay(world, s, 75);
            Assert.Equal(75, s.OnMap);
            world.EnterMap(later, 75);
            lines = sink.Lines;
        }

        Assert.Equal(0, Assert.Single(ClocksOf(world, broken.Key)));
        var ours = Ours(lines, broken);
        Assert.Equal(2, ours.Count);
        AssertSays(ours[0], $"map entry: {RegionKind} threw — '{broken.Key}' (creature id {broken.Id}) on map 75 is skipped");
        Assert.Contains("\n      ", ours[0]);        // the stack is on it
        AssertSays(ours[1], $"{RegionKind} '{broken.Key}' (creature id {broken.Id}) on map 75 {nameof(ArgumentOutOfRangeException)} x1");
        Assert.DoesNotContain("\n", ours[1]);        // named, with no stack
    }

    /// <summary>And on the beat: the fox's region, swept after it, is filled in the same sweep, the bad one stays due
    /// and is tried again on the next, and the log writes one stack and then a count.
    /// <para>Red with the catch in <c>RefillDueGroups</c> gone: the phase ends at the throw and the foxes wait. Red
    /// with the log calling it a group member.</para></summary>
    [Fact]
    public void ARegionThatThrowsOnTheBeatCostsOnlyItself()
    {
        var world = new World();
        var broken = Broken(990_302);
        var s = Seat(world, 75, OpenTile(75));
        world.EnterMap(s, 75);
        foreach (var f in Foxes(world, s, Kugnae)) Assert.True(world.DespawnMob(f.Map, f.Mob));
        AMarkGoesBy(world);
        world.UnderWorldLockForTest(() => world.SpawnsForTest.AddRegionForTest(broken, 1, TenMinutes, Kugnae));

        IReadOnlyList<LogLineSink.Entry> lines;
        using (var sink = LogLineSink.Acquire(probe: () => world.HoldsWorldLock))
        {
            Sweep(world);
            Assert.Equal(KugnaeCap, Foxes(world, s, Kugnae).Count);
            Sweep(world);
            lines = sink.Lines;
        }

        Assert.Equal(0, Assert.Single(ClocksOf(world, broken.Key)));
        var ours = Ours(lines, broken);
        Assert.Equal(2, ours.Count);
        AssertSays(ours[0], $"world tick phase (1.1) refills: {RegionKind} threw — '{broken.Key}' (creature id {broken.Id}) on map 75 is skipped this beat");
        Assert.Contains("\n      ", ours[0]);
        AssertSays(ours[1], $"(1.1) refills '{broken.Key}' (creature id {broken.Id}) on map 75 {nameof(ArgumentOutOfRangeException)} x1");
        Assert.DoesNotContain("\n", ours[1]);
    }

    private const string RegionKind = "a spawn region (MobSpawnRules.csv, Regions)";

    private static MobDef Broken(int id) =>
        new() { Id = id, Key = $"test_region_{id}", Name = $"Test {id}", Look = 1, Color = 0, Hp = 100, Exp = 0, Level = 1, MoveTime = -1 };

    /// <summary>The lines about one creature, each written at Error with the world lock released.</summary>
    private static List<string> Ours(IReadOnlyList<LogLineSink.Entry> lines, MobDef def)
    {
        var ours = lines.Where(e => e.Line.Contains($"(creature id {def.Id})")).ToList();
        Assert.All(ours, e => Assert.Equal(LogLevel.Error, e.Level));
        Assert.All(ours, e => Assert.False(e.Probe, $"written with World._lock held: {e.Line}"));
        return ours.Select(e => e.Line).ToList();
    }

    /// <summary>With both lines in the message in full: xUnit's own Contains failure cuts them short.</summary>
    private static void AssertSays(string line, string want) =>
        Assert.True(line.Contains(want), $"the line should carry \"{want}\"; it reads: {line.Split('\n')[0]}");

    // ---- what a kill is worth -------------------------------------------------------------------------------------

    /// <summary>The Poet's Star armour, step 1, with foxes the caves themselves put out: the guildmaster asks, eight
    /// kills are not enough, the ninth is, and he moves on to the gloves and the lance. Each kill goes through the
    /// real path (<c>ResolveSwing</c>, <c>TryDamage</c>, <c>AwardKillExp</c>), pays the 20,000 experience the data
    /// gives it, and leaves what the data says it drops.</summary>
    [Fact]
    public void NineFoxesFromTheCavesFinishThePoetsFirstStarStep()
    {
        var world = new World();
        var (s, c) = Hunter(world, 66, ch => ch.Legends.Add(new Legend(3, 128, "Blessed by the Stars", ArmorQuest.BlessedLegend)));
        SayToJinsun<ArmorQuestAbility>(world, s, "star");          // the ask: the count starts here
        Assert.Equal(0, Stage());

        for (int kill = 1; kill <= 9; kill++)
        {
            uint exp = c.Exp;
            KillOne(world, s, c);
            Assert.Equal(20_000u, c.Exp - exp);
            Assert.Equal(kill, s.KillCount(Fox));
            SayToJinsun<ArmorQuestAbility>(world, s, "star");
            Assert.Equal(kill < 9 ? 0 : 1, Stage());
        }

        // What they leave is what MobDrops.csv gives them, a tail or a blade. Each kill leaves one four times in
        // five, so a few more are killed if none has yet: forty with nothing is past any luck.
        for (int more = 0; more < 40 && Dropped().Count == 0; more++) KillOne(world, s, c);
        Assert.NotEmpty(Dropped());
        Assert.All(Dropped(), key => Assert.Contains(key, new[] { "fox_tail", "fox_blade" }));

        List<string> Dropped() => Kugnae.SelectMany(world.ItemsOn).Select(i => Content.ItemById(i.ItemId)!.Key).ToList();
        int Stage() => s.WithState(() => s.Quest("star_armor").Stage);
    }

    /// <summary>A Fox blade sells for 2,500 and is listed at 5,000: RTK's later weapon prices
    /// (<c>2020-09-27-20-03_RebalanceWeapons.sql</c>), taken for this one item on the project owner's word
    /// (2026-12-31), since the caves put the foxes that drop it out every ten minutes. Asked of the two shopkeepers
    /// who take one today, Rotah and Laptev, by the words a player says to them; and of Gan's own list, which has it.
    /// Gan himself has no shop here yet (<c>NPCs.csv</c>'s flag is off and he has no <c>NpcAbilities.csv</c> row), so
    /// the sale itself is asked for in his name.</summary>
    [Theory]
    [InlineData("RotahNpc")]
    [InlineData("LaptevNpc")]
    [InlineData("GanNpc")]
    public async Task AFoxBladeSellsForTwoThousandFiveHundred(string keeper)
    {
        var blade = Content.ItemByKey("fox_blade")!;
        Assert.Equal((5_000, 2_500), (blade.BuyPrice, blade.SellPrice));

        var world = new World();
        var (s, c) = SeatWith(world, Elsewhere, (5, 5), ch =>
            ch.Inventory.Add(new InvItem { Slot = 0, ItemId = blade.Id, Amount = 1, Dura = blade.Durability }));
        var def = Content.Npcs.First(n => n.Key == keeper);
        var ctx = new NpcContext(s, new Mob(world.AllocateMobId(), 1, 5, 4, def.Name, 100), def);
        uint before = c.Coins;
        Assert.True(await s.WithState(() => keeper == "GanNpc"
            ? ctx.SellByName("fox blade", 1)
            : NpcScripts.For(def).OfType<ShopAbility>().Single().OnSay(ctx, "buy my fox blade")));
        Assert.Equal(2_500u, c.Coins - before);
        Assert.Empty(c.Inventory);
    }

    /// <summary>The minor quest for one Nine-tailed fox is turned in on a kill. The quest is put on the character
    /// directly: its row is an Epic one, and <c>ServerTuning.csv</c>'s <c>MinorQuestTiers</c> of 1 means no
    /// guildmaster hands it out today.</summary>
    [Fact]
    public void OneFoxFromTheCavesFinishesItsMinorQuest()
    {
        var row = Assert.Single(Content.MinorQuests, q => q.Mobs.Contains(Fox));
        Assert.Equal(("Epic", Fox), (row.Tier, row.Key));
        var world = new World();
        var (s, c) = Hunter(world, 20);
        s.WithState(() =>
        {
            s.Quest("minor_quest").SetText("text.target", Fox);
            s.Quest("minor_quest").Set("tier", 3);
        });

        SayToJinsun<MinorQuestAbility>(world, s, "complete");
        Assert.Equal(0, Done());
        KillOne(world, s, c);
        SayToJinsun<MinorQuestAbility>(world, s, "complete");
        Assert.Equal(1, Done());

        int Done() => s.WithState(() => s.Quest("minor_quest").Get("count.completed"));
    }

    // ---- fixture --------------------------------------------------------------------------------------------------

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>A mark of every region's clock has gone by since it was last filled.</summary>
    private static void AMarkGoesBy(World world) =>
        world.UnderWorldLockForTest(() => world.SpawnsForTest.SetRegionClocksForTest(Fox, 1));

    /// <summary>No mark comes while the fact runs, whatever the clock on the wall says.</summary>
    private static void NoMarkComes(World world) =>
        world.UnderWorldLockForTest(() => world.SpawnsForTest.SetRegionClocksForTest(Fox, Now() + 3600));

    private static long[] Clocks(World world) => ClocksOf(world, Fox);

    private static long[] ClocksOf(World world, string key)
    {
        long[] clocks = Array.Empty<long>();
        world.UnderWorldLockForTest(() => clocks = world.SpawnsForTest.RegionClocksForTest(key));
        return clocks;
    }

    /// <summary>Beats until phase (1.1) has sampled once.</summary>
    private static void Sweep(World world)
    {
        for (int i = 0; i < World.BatchSweepTicksForTest; i++) world.TickOnceForTest();
    }

    private static List<(ushort Map, Mob Mob)> Foxes(World world, Session viewer, ushort[] region)
    {
        int id = Content.MobByKey(Fox)!.Id;
        return region.SelectMany(m => world.View(viewer, m).mobs.Where(x => x.DefId == id && x.Alive).Select(x => (m, x))).ToList();
    }

    /// <summary>The region is full, no two foxes share a map, and each stands on walkable ground that is no warp,
    /// with no creature or player on its tile. Read straight after an entry, before any beat moves anyone.</summary>
    private static void AssertPlacedWell(World world, Session entered, ushort[] region, int cap)
    {
        var foxes = Foxes(world, entered, region);
        Assert.Equal(cap, foxes.Count);
        Assert.Equal(cap, foxes.Select(f => f.Map).Distinct().Count());
        foreach (var (map, fox) in foxes)
        {
            var taken = world.View(entered, map).mobs.Where(m => m.Id != fox.Id).Select(m => ((int)m.X, (int)m.Y)).ToHashSet();
            if (entered.OnMap == map) taken.Add((entered.PlayerX, entered.PlayerY));
            Assert.True(World.SpawnDirector.Placeable(map, taken, fox.X, fox.Y), $"a fox stands on {map}:{fox.X}:{fox.Y}, which is not open");
            Assert.True(fox.WorldSpawned);   // so it drops what MobDrops.csv gives it
        }
    }

    /// <summary>Every other creature on a map just entered for the first time is there in the number its
    /// <c>AreaSpawns.csv</c> rows cap it at, and there is no other kind.</summary>
    private static void AssertTheOthersAreAsTheirRowsSay(World world, Session viewer, ushort map)
    {
        Assert.Empty(Content.SpawnsFor(map));
        int fox = Content.MobByKey(Fox)!.Id;
        var want = Content.AreaSpawns.Where(a => a.Map == map && a.Timer > 0).GroupBy(a => a.MobId)
                          .OrderBy(g => g.Key).Select(g => (g.Key, g.Max(a => a.Count)));
        var have = world.View(viewer, map).mobs.Where(m => !m.IsNpc && m.DefId != fox).GroupBy(m => m.DefId)
                        .OrderBy(g => g.Key).Select(g => (g.Key, g.Count()));
        Assert.Equal(want, have);
    }

    private static readonly HashSet<(int, int)> Nobody = new();

    private static (ushort X, ushort Y) OpenTile(ushort map)
    {
        var open = World.SpawnDirector.OpenTiles(map, Nobody, 0, 0, 0, 0);
        return open[open.Count / 2];
    }

    /// <summary>The four tiles beside one, each with the heading that steps onto it.</summary>
    private static (int X, int Y, int Dir)[] Around(int x, int y) =>
        new[] { (x, y - 1, 0), (x + 1, y, 1), (x, y + 1, 2), (x - 1, y, 3) };

    /// <summary>Every tile a player can walk to and stand on, from where the warps onto a map set them down. A warp
    /// tile is not one: it takes the player away.</summary>
    private static HashSet<(int, int)> WalkedFromTheWarps(ushort map)
    {
        var terrain = MapData.For(map)!;
        var walked = Content.Warps.Values.Where(w => w.m == map).Select(w => ((int)w.x, (int)w.y)).ToHashSet();
        Assert.NotEmpty(walked);
        var next = new Queue<(int, int)>(walked);
        while (next.TryDequeue(out var at))
            foreach (var (x, y, dir) in Around(at.Item1, at.Item2))
                if (!terrain.BlockedMove(x, y, dir) && !Content.TryWarp(map, (ushort)x, (ushort)y, out _) && walked.Add((x, y)))
                    next.Enqueue((x, y));
        return walked;
    }

    /// <summary>Stand a creature on every open tile of a map, but for <paramref name="keep"/>.</summary>
    private static void Stuff(World world, ushort map, (ushort X, ushort Y)? keep = null)
    {
        foreach (var t in World.SpawnDirector.OpenTiles(map, Nobody, 0, 0, 0, 0))
            if (t != keep)
                world.AddMob(map, new Mob(world.AllocateMobId(), 1, t.X, t.Y, "Filler", 100));
    }

    private Session Seat(World world, ushort map, (ushort X, ushort Y) tile, Action<Character>? configure = null) =>
        SeatWith(world, map, tile, configure).S;

    /// <summary>A player of <paramref name="world"/> on <paramref name="tile"/>, not yet on any map's list.</summary>
    private (Session S, Character C) SeatWith(World world, ushort map, (ushort X, ushort Y) tile, Action<Character>? configure)
    {
        string name = $"FoxHunter{Interlocked.Increment(ref _serial)}";
        var character = new Character
        {
            SchemaVersion = Character.CurrentSchemaVersion,
            Id = world.AllocatePlayerId(),
            Name = name,
            Map = map,
            X = tile.X,
            Y = tile.Y,
        };
        character.MaxHp = character.Hp = 1_000_000;   // the caves bite; no fact here is about that
        configure?.Invoke(character);
        return (new Session(new RecordingOutbound($"recorder:{name}"), 2005, _fx.Store, world, character), character);
    }

    /// <summary>A Poet with no totem (so no window adds 5%) and an arm that can kill, standing in Greener Pastures.</summary>
    private (Session S, Character C) Hunter(World world, byte level, Action<Character>? configure = null)
    {
        var seat = SeatWith(world, 75, OpenTile(75), c =>
        {
            c.ClassName = "Poet";
            c.Level = level;
            c.Karma = 5;
            c.Totem = 4;
            c.Might = c.Grace = 200;
            configure?.Invoke(c);
        });
        world.EnterMap(seat.S, 75);
        return seat;
    }

    /// <summary>Go to a fox and swing at it until it is dead; a mark goes by first if there is none. A swing can
    /// miss, so it is thrown until one lands, as <c>SharedTileExpTests</c> does. No beat is driven, so neither
    /// moves.</summary>
    private static void KillOne(World world, Session s, Character c)
    {
        if (Foxes(world, s, Kugnae).Count == 0)
        {
            AMarkGoesBy(world);
            ushort here = c.Map;
            world.LeaveMap(s, here);
            world.EnterMap(s, here);
        }
        var (map, fox) = Foxes(world, s, Kugnae)[0];
        world.LeaveMap(s, c.Map);
        c.Map = map;
        world.EnterMap(s, map);
        s.WithState(() =>
        {
            for (int i = 0; i < 10_000 && fox.Alive; i++) ResolveSwing.Invoke(s, new object[] { (int)fox.X, (int)fox.Y, 1.0 });
        });
        Assert.False(fox.Alive, "ten thousand swings did not kill the fox");
    }

    /// <summary>Say a word to Jinsun and press Next until he has finished.</summary>
    private static void SayToJinsun<T>(World world, Session s, string word) where T : INpcSayHandler
    {
        var def = Content.NpcById(JinsunId)!;
        var mob = world.NpcsNear(def.Map, def.X, def.Y, 0).First(m => m.NpcDefId == def.Id);
        var next = new byte[11];
        next[0] = 0x01;
        Task<bool>? flow = null;
        s.WithState(() => { flow = NpcScripts.For(def).OfType<T>().Single().OnSay(new NpcContext(s, mob, def), word); });
        for (int i = 0; i < 20 && !flow!.IsCompleted; i++) s.Receive(SessionFixture.Frame(ClientOp.NpcDialog, next));
        Assert.True(flow!.IsCompletedSuccessfully && flow.Result, $"\"{word}\" was not answered to the end");
    }
}
