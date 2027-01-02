using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// Every kill is paid by one rule, <c>Session.AwardKill</c>. A conjured creature (<c>Mob.Summoned</c>) is worth nothing
/// however it dies: no experience and no quest credit, to the killer or to their group. So is a creature made by Exhume
/// (<c>Mob.WorthNothing</c>), which is otherwise an ordinary creature. Every other creature, an endeared one included, is
/// worth its experience, or its vita when it has none, paid and counted once.
///
/// <para>Each row of <see cref="Paths"/> is one way a world creature can die at a player's hand, killed here through the
/// method the game kills it through: the swing and the shot gun's proc, each spell verb, a trap's and a pet's blow as the
/// world tick lands them, and a Bladestorm trap that a player's own step springs. A poison has no row because its tick
/// never takes the last vita (<c>World.ApplyPoisonTick</c>, pinned in <see cref="SleptCreaturePoisonTickTests"/>).</para>
///
/// <para>Each case runs on maps of its own (<see cref="SessionFixture.FreshMap"/>), once for a lone killer and once for a
/// killer with one group member in range. The Bladestorm step needs a PvP map, so it runs in the arena
/// (<see cref="TrapSupport.Arena"/>), and its players leave it again.</para>
/// </summary>
[Collection("world")]
public sealed class KillRewardTests : IDisposable
{
    private const ushort X = 20, Y = 20;   // the killer, facing east at the creature on (X + 1, Y)
    private const int Vita = 500, Experience = 1_000;

    private static readonly MethodInfo ResolveSwing = Private("ResolveSwing");
    private static readonly MethodInfo ProcShotgun = Private("ProcShotgun");
    private static readonly MethodInfo ApplyOverflow = Private("ApplyOverflow");
    private static int _serial;

    private readonly SessionFixture _fx;

    /// <summary>Who still stands in the arena, which other classes use too.</summary>
    private readonly List<Session> _inArena = new();

    public KillRewardTests(SessionFixture fx) => _fx = fx;

    public void Dispose()
    {
        foreach (var s in _inArena) _fx.World.LeaveMap(s, TrapSupport.Arena);
        if (_inArena.Count > 0) TrapSupport.ClearTraps(_fx.World, TrapSupport.Arena);
    }

    private static readonly string[] Paths =
    {
        "swing", "shot gun", "damage", "drain", "magic damage", "four sides", "five tiles", "sweep", "beat", "faced", "around",
        "sacrifice", "overflow", "ambush", "trap", "bladestorm step", "pet",
    };

    public static TheoryData<string, string> Conjured => Rows("pet", "ambush");
    public static TheoryData<string, string> Exhumed => Rows("exhumed", "exhumed, then endeared");
    public static TheoryData<string, string> Real => Rows("experience", "vita", "endeared experience", "endeared vita");

    private static TheoryData<string, string> Rows(params string[] kinds)
    {
        var rows = new TheoryData<string, string>();
        foreach (string path in Paths)
            foreach (string kind in kinds)
                rows.Add(path, kind);
        return rows;
    }

    /// <summary>A conjured creature, a pet with an owner or a scripted ambush with none, is worth nothing on every path:
    /// no experience and no line of it, no kill credit under its own name, in the total or on the kill track, for the
    /// killer and for the group member. A swing and the shot gun still name it, with no amount.
    /// <para>Red without <c>AwardKill</c>'s test of <c>Mob.Summoned</c>, in every row.</para></summary>
    [Theory]
    [MemberData(nameof(Conjured))]
    public void AConjuredCreatureIsWorthNothingHoweverItDies(string path, string kind)
    {
        foreach (bool grouped in new[] { false, true })
        {
            var (killer, member, mob) = Scene(path, grouped, kind == "pet" ? 0 : Experience);
            if (kind == "pet") _fx.World.OwnSummonedMob(mob, killer.s.PlayerId, 300_000);
            else _fx.World.ExpireUnowned(mob, 300_000);

            Kill(path, killer.s, mob);

            NobodyIsPaid(path, killer, member, mob);
        }
    }

    /// <summary>A creature made by Exhume, by the real cast and the real drop, is worth nothing on every path, to anyone,
    /// in the same words: as it stands, and once it has been endeared.
    /// <para>Red without <c>AwardKill</c>'s test of <c>Mob.WorthNothing</c>, and without <c>Session.LuaSpawnHere</c> asking
    /// for it, in every row.</para></summary>
    [Theory]
    [MemberData(nameof(Exhumed))]
    public void ACreatureMadeByExhumeIsWorthNothingHoweverItDies(string path, string kind)
    {
        foreach (bool grouped in new[] { false, true })
        {
            var (killer, member, mob) = Scene(path, grouped, 0, exhumed: true);
            if (kind == "exhumed, then endeared") Assert.True(_fx.World.CharmMob(mob, killer.s.PlayerId, 300_000));
            Assert.False(mob.Summoned);

            Kill(path, killer.s, mob);

            NobodyIsPaid(path, killer, member, mob);
        }
    }

    /// <summary>The worth of Exhume's creature is settled as it is made: <c>Mob.WorthNothing</c> can be given only to a
    /// creature being built, so one that is on a map already has it, and it cannot change after.</summary>
    [Fact]
    public void WorthNothingIsSettledBeforeACreatureIsOnAnyMap() =>
        Assert.Contains(typeof(System.Runtime.CompilerServices.IsExternalInit),
                        typeof(Mob).GetProperty(nameof(Mob.WorthNothing))!.SetMethod!.ReturnParameter.GetRequiredCustomModifiers());

    /// <summary>Exhume's creatures are the only ones so marked. The horse Mount sets down, Steed's stag, and a creature a GM
    /// makes are ordinary creatures, worth what any other of their kind is.
    /// <para>Red with the mark given to everything <c>Session.SummonWorldMob</c> makes.</para></summary>
    [Theory]
    [InlineData("mount")]
    [InlineData("steed")]
    [InlineData("@summon")]
    [InlineData("@mob")]
    public void AnyOtherCreatureSetDownIsAnOrdinaryOne(string maker)
    {
        lock (TestProcessState.Gate)
        {
            Directory.CreateDirectory(TestProcessState.StateDirectory);
            File.WriteAllText(Path.Combine(TestProcessState.StateDirectory, "gm_accounts.txt"), "krmaker\n");
            StaffAccounts.Load();
        }
        ushort map = SessionFixture.FreshMap();
        var killer = Player("krmaker", map, X, Y);
        switch (maker)
        {
            case "mount": killer.s.WithState(() => Assert.True(killer.s.LuaSpawnFaced(Spell("mount"), "horse"))); break;
            case "steed": killer.s.WithState(() => Assert.True(killer.s.LuaSpawnFaced(Spell("steed"), "arawns_stag"))); break;
            default:
                string command = maker == "@summon" ? "@summon 8" : "@mob 1 500";   // mobs.csv id 8: Horse
                killer.s.Receive(SessionFixture.Frame(0x0E, new[] { (byte)0, (byte)command.Length }.Concat(Encoding.ASCII.GetBytes(command)).ToArray()));
                break;
        }
        var mob = Assert.Single(_fx.World.MobsAt(map, X + 1, Y));
        Assert.Equal((false, false, 0u), (mob.WorthNothing, mob.Summoned, mob.OwnerId));
        int worth = mob.Exp > 0 ? mob.Exp : mob.MaxHp;
        int counted = mob.Key == "" ? 0 : 1;   // @mob's has no mobs.csv name to be counted under
        mob.Hp = 1;

        Kill("swing", killer.s, mob);

        Assert.Equal(((uint)worth, counted), (killer.c.Exp, killer.s.TotalKills));
    }

    /// <summary>Every other creature pays on every path, once: its experience, or its vita when it has none, whether or
    /// not it is endeared to the killer. Alone, the killer takes the whole of it; with one member in range each takes
    /// RTK's two-member share (<c>ceil(worth x 0.70339)</c>), and each is credited with the one kill. A swing's line and
    /// the shot gun's name the whole worth, before the split.
    /// <para>Red with the vita fallback taken out of <c>AwardKill</c> (the vita rows), with an owned creature treated as a
    /// conjured one (the endeared rows), and with a second call at any one path (that path's rows).</para></summary>
    [Theory]
    [MemberData(nameof(Real))]
    public void EveryOtherCreaturePaysItsWorthOnceHoweverItDies(string path, string kind)
    {
        bool vita = kind.EndsWith("vita", StringComparison.Ordinal);
        foreach (bool grouped in new[] { false, true })
        {
            var (killer, member, mob) = Scene(path, grouped, vita ? 0 : Experience);
            if (kind.StartsWith("endeared", StringComparison.Ordinal))
                Assert.True(_fx.World.CharmMob(mob, killer.s.PlayerId, 300_000));

            Kill(path, killer.s, mob);

            int worth = vita ? Vita : Experience;
            uint paid = !grouped ? (uint)worth : vita ? 352u : 704u;
            foreach (var p in member is { } m ? new[] { killer, m } : new[] { killer })
            {
                Assert.Equal((paid, 1, 1, 1), (p.c.Exp, p.s.KillCount(mob.Key), p.s.TotalKills, p.s.TrackedKills(mob.Key)));
                Assert.Equal(new[] { $"{paid:N0} experience!" }, ExperienceLines(p.o));
            }
            Assert.Equal(NamesTheKill(path) ? new[] { $"You defeated {mob.Name}. (+{worth} exp)" } : Array.Empty<string>(),
                         Messages(killer.o));
        }
    }

    /// <summary>What a kill is worth is written once, and nothing pays a kill past <c>Session.AwardKill</c>. These are all
    /// the places the server's code may read a creature's experience as a reward, call the payout beneath the rule, or ask
    /// <c>AwardExp</c> for kill experience; a new way to kill a creature calls <c>AwardKill</c> and adds no line here.
    /// <para>The two lines outside <c>Session.CharacterApi.cs</c> are staff tools with no world creature behind them:
    /// <c>@exp &lt;n&gt; kill</c>, and the practice dummy only its spawner sees.</para>
    /// <para>A tripwire on the text of each line, comments left out, not a proof: a worth worked out in other words is
    /// not seen. Red with any one call changed to a worth of its own and <c>AwardKillExp</c>.</para></summary>
    [Fact]
    public void TheWorthOfAKillIsWrittenOnceAndNothingPaysPastIt()
    {
        var reward = new Regex(@"\.Exp\s*(?:>|<=|==|!=)\s*0\b|\bAwardKillExp\s*\(|\bkillExp:\s*true\b");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Project1998.sln"))) root = root.Parent;
        Assert.NotNull(root);

        var found = new List<string>();
        foreach (string file in Directory.EnumerateFiles(Path.Combine(root!.FullName, "Server"), "*.cs"))
            foreach (string line in File.ReadLines(file))
            {
                int comment = line.IndexOf("//", StringComparison.Ordinal);
                string code = (comment < 0 ? line : line[..comment]).Trim();
                if (reward.IsMatch(code)) found.Add($"{Path.GetFileName(file)}: {code}");
            }

        Assert.Equal(new[]
        {
            "Session.CharacterApi.cs: AwardExp(reward, killExp: true, tileRule: tileRule);",
            "Session.CharacterApi.cs: AwardKillExp(worth, map, mob.X, mob.Y, mob.Key);",
            "Session.CharacterApi.cs: internal void AwardKillExp(uint reward, ushort mobMap, int mobX, int mobY, string? mobKey = null, bool tileRule = true)",
            "Session.CharacterApi.cs: m.AwardExp(share, killExp: true, totemTime: anyTotem, tileRule: tileRule);",
            "Session.CharacterApi.cs: uint worth = (uint)(mob.Exp > 0 ? mob.Exp : mob.MaxHp);",
            "Session.Combat.cs: AwardExp((uint)mob.MaxHp, killExp: true);",
            "Session.GmCommands.cs: if (a.Is(1, \"kill\")) AwardKillExp(n, _char.Map, _char.X, _char.Y, tileRule: false);",
        }, found.Order(StringComparer.Ordinal));
    }

    // ===== helpers =======================================================================================

    /// <summary>No experience and no line of it, and no kill credit, for the killer or the member; a weapon still names
    /// what fell, with no amount.</summary>
    private static void NobodyIsPaid(string path, (Session s, RecordingOutbound o, Character c) killer,
                                     (Session s, RecordingOutbound o, Character c)? member, Mob mob)
    {
        foreach (var p in member is { } m ? new[] { killer, m } : new[] { killer })
        {
            Assert.Equal((0u, 0, 0, 0), (p.c.Exp, p.s.KillCount(mob.Key), p.s.TotalKills, p.s.TrackedKills(mob.Key)));
            Assert.Empty(ExperienceLines(p.o));
        }
        Assert.Equal(NamesTheKill(path) ? new[] { $"You defeated {mob.Name}." } : Array.Empty<string>(), Messages(killer.o));
    }

    /// <summary>Kill <paramref name="mob"/>, which has 1 vita left, along <paramref name="path"/>. A spell verb runs inside
    /// the killer's monitor, as a cast's does; a trap's and a pet's blow run on a bare thread, as the tick's do. The
    /// Bladestorm step is a walk frame onto the trap: the fan it throws holds the creature one tile further on.</summary>
    private void Kill(string path, Session s, Mob mob)
    {
        ushort map = (ushort)mob.OnMap;
        switch (path)
        {
            case "trap":
            {
                var q = new World.TickQueues();
                q.TrapDamage.Add((map, mob, 5, s.PlayerId));
                _fx.World.FlushTickForTest(q);
                break;
            }
            case "bladestorm step":
                _fx.World.PlaceTrap(map, (ushort)(s.PlayerX + 1), s.PlayerY, World.Bladestorm, TrapSupport.Owner,
                                    Environment.TickCount64 + 600_000);
                TrapSupport.Walk(s, TrapSupport.East);
                break;
            case "pet":
            {
                var pet = new Mob(_fx.World.AllocateMobId(), 1, X + 2, Y, "Kr pet", Vita) { MinDam = 5, MaxDam = 5 };
                _fx.World.AddMob(map, pet);
                _fx.World.OwnSummonedMob(pet, s.PlayerId, 300_000);
                var q = new World.TickQueues();
                q.MobHits.Add((map, pet, mob));
                _fx.World.FlushTickForTest(q);
                break;
            }
            default:
                s.WithState(() => Strike(path, s, mob, map));
                break;
        }
        Assert.False(mob.Alive, $"{path}: the creature is still standing");
    }

    private static void Strike(string path, Session s, Mob mob, ushort map)
    {
        switch (path)
        {
            // A swing and the Ambush strike can miss: thrown until one lands.
            case "swing":
                for (int i = 0; i < 1_000 && mob.Alive; i++) ResolveSwing.Invoke(s, new object[] { X + 1, (int)Y, 1.0 });
                break;
            case "ambush":
                for (int i = 0; i < 1_000 && mob.Alive; i++)
                {
                    Assert.True(s.LuaAmbushMob());
                    s.LuaAmbushStrike(Spell("ambush_rogue"));
                }
                break;
            case "shot gun": ProcShotgun.Invoke(s, new object[] { new InvItem { Slot = 1 } }); break;
            case "damage": s.LuaDamageTarget(50, Spell("bolt_mage"), (mob, null)); break;
            case "drain": Assert.True(s.LuaDrain(1_000, 60, Spell("drain_rogue"), (mob, null))); break;
            case "magic damage": s.LuaMagicDamage(50, 0, Spell("spark_mage"), (mob, null)); break;
            case "four sides": s.LuaAreaZap(50, Spell("erupt_mage")); break;
            case "five tiles": s.LuaTargetAreaZap(50, Spell("fissure"), mob.Id); break;
            case "sweep": s.LuaRangeZap(50, 10, 100, Spell("lightning_storm")); break;
            case "beat": s.LuaStrikeVictim(Spell("shamans_torment"), mob, map, 50, 1); break;
            case "faced": s.LuaStrikeFaced(Spell("rend"), 50, "first"); break;
            case "around": s.LuaStrikeAround(Spell("control_flames"), 50); break;
            case "sacrifice":
                Assert.True(s.LuaSacFrontMob());
                s.LuaSacApply(Spell("berserk_warrior"), 50);
                break;
            // The struck tile is south of the creature, so the splash reaches the creature and nobody else.
            case "overflow": ApplyOverflow.Invoke(s, new object[] { 50, X + 1, Y + 1, Spell("berserk_warrior") }); break;
            default: Assert.Fail($"unknown path {path}"); break;
        }
    }

    /// <summary>The two weapon paths tell their wielder what fell; the others show only the experience line.</summary>
    private static bool NamesTheKill(string path) => path is "swing" or "shot gun";

    /// <summary>A killer, a group member in range of the corpse when <paramref name="grouped"/>, and a creature with 1
    /// vita left: one of <see cref="Vita"/> worth <paramref name="exp"/>, or, <paramref name="exhumed"/>, one a
    /// Geomancer makes with Exhume and walks away from. On a map of their own, or in the arena for the Bladestorm step, where
    /// the creature stands one tile further off, past the trap.</summary>
    private ((Session s, RecordingOutbound o, Character c) killer, (Session s, RecordingOutbound o, Character c)? member, Mob mob)
        Scene(string path, bool grouped, int exp, bool exhumed = false)
    {
        bool arena = path == "bladestorm step";
        ushort map = arena ? TrapSupport.Arena : SessionFixture.FreshMap();
        var (x, y) = arena ? TrapSupport.OpenRun(map, grouped ? 1 : 0) : (X, Y);
        int mobX = x + (arena ? 2 : 1);
        int n = Interlocked.Increment(ref _serial);
        var killer = Player($"KrKiller{n}", map, x, y);
        if (arena) _inArena.Add(killer.s);
        (Session s, RecordingOutbound o, Character c)? member = null;
        if (grouped)
        {
            var m = Player($"KrMember{n}", map, arena ? x : x - 5, y + 5);
            if (arena) _inArena.Add(m.s);
            SessionFixture.FormParty(killer.s, m.s);
            m.o.Clear();
            member = m;
        }
        Mob mob;
        if (exhumed)
        {
            ushort made = arena ? SessionFixture.FreshMap() : map;   // nobody casts in the arena (Maps.csv MapSpells 0)
            mob = Exhume($"KrGeomancer{n}", made, mobX, y);
            if (arena)
            {
                _fx.World.DespawnMob(made, mob);
                _fx.World.AddMob(map, mob);
            }
        }
        else
        {
            mob = new Mob(_fx.World.AllocateMobId(), 1, (ushort)mobX, (ushort)y, $"Kr creature {n}", Vita)
            { Key = $"kill_reward_{n}", Dir = 3, Exp = exp };
            _fx.World.AddMob(map, mob);
        }
        mob.Hp = 1;
        killer.o.Clear();
        return (killer, member, mob);
    }

    /// <summary>The creature a Geomancer on (<paramref name="x"/>, <paramref name="y"/>) makes: Exhume cast, then an antler
    /// dropped, both by their own frames. The Geomancer is gone from the map after it.</summary>
    private Mob Exhume(string name, ushort map, int x, int y)
    {
        var (s, _, _) = _fx.PlayerWith(name, c =>
        {
            c.ClassName = "Geomancer"; c.Level = 99; c.Dir = 1;
            c.MaxHp = c.Hp = 100_000; c.MaxMp = c.Mp = 50_000;
            TrapSupport.Size(c, map);
            c.Spells.Add(Spell("exhume").Id);
            c.Inventory.Add(new InvItem(0, Content.ItemByKey("antler")!.Id, 1));
        }, map, (ushort)x, (ushort)y);
        try
        {
            s.Receive(SpellCastSupport.CastFrame(0));
            s.Receive(SessionFixture.Frame(ClientOp.DropItem, new byte[] { 1, 0, 0 }));
        }
        finally { _fx.World.LeaveMap(s, map); }
        var mob = Assert.Single(_fx.World.MobsAt(map, x, y));
        Assert.Equal("dummy_deer", mob.Key);
        return mob;
    }

    /// <summary>A level-99 Warrior (no level-up, no Peasant wall) with no totem (no window adds 5%), facing east.</summary>
    private (Session s, RecordingOutbound o, Character c) Player(string name, ushort map, int x, int y) =>
        _fx.PlayerWith(name, c =>
        {
            c.ClassName = "Warrior"; c.Level = 99; c.Totem = 4; c.Dir = 1; c.Grouped = true;
            c.Might = 40; c.Grace = 100;
            c.MaxHp = c.Hp = 100_000; c.MaxMp = c.Mp = 50_000;
            TrapSupport.Size(c, map);
        }, map, (ushort)x, (ushort)y);

    private static List<string> ExperienceLines(RecordingOutbound o) =>
        SpellCastSupport.MiniTexts(o).Where(t => t.Contains("experience", StringComparison.Ordinal)).ToList();

    /// <summary>The message lines (0x02: code, length, text) the kill sent.</summary>
    private static List<string> Messages(RecordingOutbound o) =>
        o.BodiesOf(ServerOp.Message).Select(b => Encoding.ASCII.GetString(b, 2, b[1]))
         .Where(t => t.StartsWith("You defeated", StringComparison.Ordinal)).ToList();

    private static SpellDef Spell(string key)
    {
        var sp = Content.SpellByKey(key);
        Assert.NotNull(sp);
        return sp!;
    }

    private static MethodInfo Private(string name) =>
        typeof(Session).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
}
