using Server;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// The ability ladders' wait check runs on every real content load (#115). A rebuilt book keeps one rung of each ladder
/// (<see cref="Content.RespecSpellSet"/>), so a spell with a wait must be on none, or it takes the place of the spell a
/// player casts between waits. <c>Content.BuildSpellLadders</c> drops such a rung with a warning.
///
/// <para>The silent failure. The check read the effect table before the load had filled it, saw no row, and passed every
/// rung without a word, so Fortify's 65 s wait cost a rebuilt Poet Lay hands. Every fact here goes through
/// <see cref="Content.Load"/> or <see cref="Content.Reload"/>, never the builder alone, because the builder was right and
/// the load was wrong.</para>
/// </summary>
[Collection("tile-translation")]
public sealed class SpellLadderWaitTests
{
    private const string Rung = "flare_poet";    // the top of the Poet's zap ladder, no wait in the real table
    private const string Below = "earthquake_poet";
    private const int Poet = 4, WaitMs = 30_000;

    /// <summary>A rung whose spell_effects.csv row gains a wait leaves its ladder, at a startup load and at a reload:
    /// the load says so, and the rebuilt book holds it beside the rung below, which the ladder now tops. Red with the
    /// ladders built before the effect table is loaded, and with the check taken out.</summary>
    [Fact]
    public void ARungWithAWaitLeavesItsLadderOnEveryLoad()
    {
        lock (TestProcessState.Gate)
        {
            string table = Path.Combine(TestProcessState.ScratchDirectory, $"p1998-ladder-wait-{Guid.NewGuid():N}.csv");
            var original = Content.Spec(Content.TableId.SpellEffects);
            try
            {
                TestProcessState.LoadContent();
                Assert.Equal((true, false), Holds());   // the ladder at work: its top rung and not the one below

                WriteEffectsWithAWait(Shared.RepoPaths.GameData(original.File), table);
                Content.ReplaceSpecForTests(Content.TableId.SpellEffects, original with { PathOverride = table });
                foreach (var (what, load) in new (string, Action)[]
                         { ("startup", TestProcessState.LoadContent), ("reload", () => Content.Reload()) })
                {
                    using var log = LogLineSink.Acquire();
                    load();
                    Assert.Equal(WaitMs, Content.SpellFx[Rung].Aether);
                    Assert.True(Holds() == (true, true), $"{what}: the rebuilt book holds ({Rung}, {Below}) = {Holds()}");
                    Assert.True(log.Has($"spell ladder {Poet}/zap: '{Rung}' has a {WaitMs}ms aether"),
                                $"{what}: the dropped rung is not logged");
                }
            }
            finally
            {
                Content.ReplaceSpecForTests(Content.TableId.SpellEffects, original);
                TestProcessState.LoadContent();
                try { File.Delete(table); } catch { /* best-effort cleanup of a test fixture */ }
            }
        }
    }

    /// <summary>The real content's ladders are clean: a load logs no line about any rung, neither one with a wait nor one
    /// whose key Spells.csv does not have. Red with <c>fortify_poet</c> back on the Poet's heal_self ladder (its wait is
    /// 65,000 ms, as RTK <c>rtklua/Accepted/Spells/poet/fortify.lua:15</c>).</summary>
    [Fact]
    public void TheRealContentsLaddersLogNothing()
    {
        lock (TestProcessState.Gate)
        {
            using var log = LogLineSink.Acquire();
            TestProcessState.LoadContent();
            Assert.True(log.Has("spell_effects.csv"), "the capture saw no load report, so its silence proves nothing");
            Assert.DoesNotContain(log.Lines, l => l.Line.Contains("spell ladder", StringComparison.Ordinal));
        }
    }

    private static (bool Rung, bool Below) Holds()
    {
        var book = Content.RespecSpellSet(Poet, 99, alignment: 0, mark: 0).Select(s => s.Key).ToHashSet();
        return (book.Contains(Rung), book.Contains(Below));
    }

    /// <summary>The real table with one cell changed: <see cref="Rung"/>'s wait, the last column.</summary>
    private static void WriteEffectsWithAWait(string from, string to)
    {
        var lines = File.ReadAllLines(from);
        Assert.EndsWith(",aether", lines[0]);
        int row = Assert.Single(Enumerable.Range(0, lines.Length), i => lines[i].StartsWith(Rung + ",", StringComparison.Ordinal));
        Assert.EndsWith(",", lines[row]);   // blank today: no wait
        lines[row] += WaitMs;
        File.WriteAllLines(to, lines);
    }
}

/// <summary>
/// A rebuilt Poet keeps Lay hands beside Fortify, in every alignment (#115, the project owner: "As RTK: both are kept").
/// RTK has no rebuild: its alignment swap exchanges each of the two for its own version, position for position, and
/// removes neither (<c>rtklua/Accepted/Scripts/swapAlignment.lua</c>, Lay hands at lines 88, 205, 322 and 439, Fortify at
/// 126, 243, 360 and 477). Fortify waits 65 s (<c>rtklua/Accepted/Spells/poet/fortify.lua:15</c>, <c>:52</c>,
/// <c>:89</c>, <c>:126</c>); Lay hands has no wait (<c>poet/lay_hands.lua:7</c>).
/// </summary>
[Collection("world")]
public sealed class RebuiltPoetSelfHealTests
{
    private static int _serial;
    private readonly SessionFixture _fx;

    public RebuiltPoetSelfHealTests(SessionFixture fx) => _fx = fx;

    /// <summary>By alignment: that alignment's Lay hands and its Fortify.</summary>
    private static readonly (string LayHands, string Fortify)[] Versions =
    {
        ("lay_hands_poet", "fortify_poet"),
        ("spirits_smile_poet", "ancestors_kiss_poet"),
        ("lifes_water_poet", "fertile_soil_poet"),
        ("quicken_poet", "waters_of_purity_poet"),
    };

    /// <summary>The Poet and each subpath of it, at every alignment and rank, from Fortify's own level to 99: the rebuilt
    /// book holds that alignment's Lay hands and Fortify and no other alignment's. One level below Fortify's it holds
    /// Lay hands alone. Red with <c>fortify_poet</c> on the ladder and the ladders built before the effect table.</summary>
    [Fact]
    public void ARebuiltPoetHoldsBothInEveryAlignment()
    {
        var poets = Content.PlayablePaths.Where(p => Content.PathBaseOf(p) == 4).OrderBy(p => p).ToList();
        Assert.Equal(new[] { 4, 9, 13, 17, 21 }, poets);   // Poet, Hyun moo, Druid, Monk, Muse (Paths.csv)
        var all = Versions.SelectMany(v => new[] { v.LayHands, v.Fortify }).ToHashSet();
        var problems = new List<string>();
        foreach (int path in poets)
            for (int alignment = 0; alignment <= 3; alignment++)
            {
                var (layHands, fortify) = Versions[alignment];
                int learned = Content.SpellsForClass(path, 99, alignment).Single(s => s.Key == fortify).Level;
                for (int mark = 0; mark <= Content.MaxMark; mark++)
                    for (int level = learned - 1; level <= 99; level++)
                    {
                        var got = Content.RespecSpellSet(path, level, alignment, mark).Select(s => s.Key).Where(all.Contains);
                        var want = level < learned ? new[] { layHands } : new[] { layHands, fortify };
                        if (!got.Order().SequenceEqual(want.Order()))
                            problems.Add($"path {path} alignment {alignment} rank {mark} level {level}: [{string.Join(", ", got)}]");
                    }
            }
        Assert.True(problems.Count == 0, $"{problems.Count} books, first: {string.Join("; ", problems.Take(5))}");
    }

    /// <summary>What a player does: a Poet who learned both devotes to an alignment and then renounces
    /// (<c>Session.SwapAlignment</c>, the one path the shrines and the summit share), and holds both, in the version of
    /// the alignment they are in, after each. Red as the fact above.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void APoetWhoDevotesOrRenouncesKeepsLayHandsBesideFortify(int to)
    {
        var (session, _, c) = _fx.PlayerWith($"ladderpoet{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.ClassName = "Poet"; ch.Level = 99;
            ch.MaxHp = 1_000; ch.Hp = 1_000;
            ch.Spells.Add(Content.SpellByKey("lay_hands_poet")!.Id);
            ch.Spells.Add(Content.SpellByKey("fortify_poet")!.Id);
        });
        try
        {
            foreach (int alignment in new[] { to, 0 })
            {
                session.WithState(() => session.SwapAlignment(alignment));
                Assert.Equal(alignment, c.Alignment);
                var keys = c.Spells.Select(id => Content.SpellById(id)!.Key).ToList();
                Assert.Contains(Versions[alignment].LayHands, keys);
                Assert.Contains(Versions[alignment].Fortify, keys);
            }
        }
        finally { _fx.World.LeaveMap(session, c.Map); }
    }
}
