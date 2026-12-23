using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// No experience from a kill or Reveal fate while sharing a tile with another living player (#442; RTK <c>rtklua/Accepted/player.lua:4310-4319</c>,
/// <c>Player.giveXP</c>):
/// <code>
/// local pc = player:getObjectsInCell(player.m, player.x, player.y, BL_PC)
/// if (pc ~= nil and #pc > 1) then
///     player:sendAnimation(246)
///     player:sendMinitext("You cannot gain exp while on top of other players!")
///     return
/// end
/// player:giveXPStacked(amount, bonus)
/// </code>
/// <para>Two stated departures here (project owner). Only LIVING players count (2026-12-18): RTK's
/// <c>getObjectsInCell</c> lists ghosts too (<c>rtk/src/map/sl.c:197-218</c>). Quest and NPC rewards always pay
/// (2026-12-23): RTK sends them through <c>giveXP</c> as well, and a stacked hand-in there loses its experience. So
/// <c>AwardExp</c> tests the tile only when its caller asks (<c>tileRule</c>).</para>
/// <para>Each fact stands its players on a map of its own (<see cref="SessionFixture.FreshMap"/>), so nobody an earlier
/// fact left behind is on the tile. "Red" below names the part of the change whose removal turns the fact red. Reveal
/// fate's half is in <see cref="GeomancerSpellTests"/>, beside its other experience facts.</para>
/// </summary>
[Collection("world")]
public sealed class SharedTileExpTests
{
    private const string Refusal = "You cannot gain exp while on top of other players!";
    private const string WallLine = "Upon attaining level five, choose a Hero's Path.  You will not progress until you choose a path.";
    private const string CapLine = "You cannot gain any more experience until you sell some.";
    private const int RefusalGraphic = 246;
    private const int X = 40, Y = 40;
    private static int _serial;

    private readonly SessionFixture _fx;

    public SharedTileExpTests(SessionFixture fx) => _fx = fx;

    /// <summary>The rule. A level-1 player given enough for level 2, with a living player on the same tile, gets nothing:
    /// no experience, no level, no amount line and no stats packet, only the graphic over them and the line. The other
    /// player gets the graphic and no line. RTK draws it for everyone in its AREA box around the receiver
    /// (<c>sl.c:399-407</c>, <c>map_foreachinarea</c>), 19 tiles across and 17 down, who has Magic Effect on
    /// (<c>clif.c:8717</c>): a player 19 tiles off sees it, one 20 off does not, nor one with the setting off.
    /// <para>Red without the test in <c>AwardExp</c>: 305 experience and level 2.</para></summary>
    [Fact]
    public void AnAwardOnATileSharedWithALivingPlayerIsRefusedWhole()
    {
        ushort map = SessionFixture.FreshMap();
        var (s, o, c) = Player(map, X, Y);
        var (other, oo, oc) = Player(map, X, Y);
        var (_, near, _) = Player(map, X + World.FxHalfW, Y);
        var (_, far, _) = Player(map, X + World.FxHalfW + 1, Y);
        var (_, off, _) = Player(map, X + 1, Y, ch => ch.SettingFlags &= ~Character.SettingBit(5));
        Clear(o, oo, near, far, off);
        uint award = Content.ExpToNext(1, 1) + 5;

        bool paid = true;
        s.WithState(() => { paid = s.AwardExp(award, tileRule: true); });

        Assert.False(paid);
        Assert.Equal((0u, (byte)1), (c.Exp, c.Level));
        Assert.Equal(new[] { Refusal }, SpellCastSupport.MiniTexts(o));
        Assert.Empty(o.BodiesOf(ServerOp.Stats));
        Assert.Equal(new[] { RefusalGraphic }, Graphics(o, s));
        Assert.Equal((0u, 0), (oc.Exp, SpellCastSupport.MiniTexts(oo).Count));
        Assert.Equal(new[] { RefusalGraphic }, Graphics(oo, s));
        Assert.Equal(new[] { RefusalGraphic }, Graphics(near, s));
        Assert.Empty(Graphics(far, s));
        Assert.Empty(Graphics(off, s));

        // The other player steps off: the same award pays, level and all.
        other.WithState(() => _fx.World.SetPlayerPosition(other, X + 1, Y));
        s.WithState(() => { paid = s.AwardExp(award, tileRule: true); });
        Assert.True(paid);
        Assert.Equal((award, (byte)2), (c.Exp, c.Level));
    }

    /// <summary>Alone on the tile, with a living player on the next one, an award pays as it always did. Red with the
    /// receiver left in the count (RTK's own list has them in it, hence its <c>&gt; 1</c>).</summary>
    [Fact]
    public void AloneOnTheTileAnAwardPays()
    {
        ushort map = SessionFixture.FreshMap();
        var (s, o, c) = Player(map, X, Y);
        Player(map, X + 1, Y);
        o.Clear();

        s.WithState(() => s.AwardExp(100, tileRule: true));

        Assert.Equal(100u, c.Exp);
        Assert.Equal(new[] { "100 experience!" }, SpellCastSupport.MiniTexts(o));
        Assert.Empty(Graphics(o, s));
    }

    /// <summary>An invisible living player counts, as in RTK: <c>getObjectsInCell</c> skips only a GM in
    /// <c>@stealth</c> (<c>optFlag_stealth</c>), and the invisibility spell is another state. Red with invisible players
    /// left out of the count.</summary>
    [Fact]
    public void AnInvisibleLivingPlayerOnTheTileCounts()
    {
        ushort map = SessionFixture.FreshMap();
        var (s, o, c) = Player(map, X, Y);
        var (hidden, _, _) = Player(map, X, Y);
        StealthUntil.SetValue(hidden, Environment.TickCount64 + 600_000);
        Assert.True(hidden.IsInvisible);
        o.Clear();

        s.WithState(() => s.AwardExp(100, tileRule: true));

        Assert.Equal(0u, c.Exp);
        Assert.Equal(new[] { Refusal }, SpellCastSupport.MiniTexts(o));
    }

    /// <summary>A ghost on the tile does not count: the departure from RTK. Nor does a session a second login has
    /// replaced, which stands on its map until its read loop ends (#168) and is no longer a player. Red with
    /// <c>!p.IsDead</c> taken out (the ghost), and with <c>World.PlayersAt</c>'s own <c>IsReplaced</c> test taken out (the
    /// replaced session).</summary>
    [Theory]
    [InlineData("ghost")]
    [InlineData("replaced")]
    public void AGhostOrAReplacedSessionOnTheTileDoesNotCount(string who)
    {
        ushort map = SessionFixture.FreshMap();
        var (s, o, c) = Player(map, X, Y);
        var (other, _, oc) = Player(map, X, Y);
        if (who == "ghost") oc.Hp = 0; else other.KickForReplacement();
        Assert.Equal((who == "ghost", who == "replaced"), (other.IsDead, other.IsReplaced));
        o.Clear();

        s.WithState(() => s.AwardExp(100, tileRule: true));

        Assert.Equal(100u, c.Exp);
        Assert.Equal(new[] { "100 experience!" }, SpellCastSupport.MiniTexts(o));
        Assert.Empty(Graphics(o, s));
    }

    /// <summary>A group kill tests each member's own tile (RTK <c>Scripts/exp.lua:38-125</c> calls <c>giveXP</c> once per
    /// member). Three level-1 members are in range and one shares a tile with a stranger: that one is refused, with the
    /// line, and still has the kill, which RTK tallies before it runs the experience script (<c>clif.c:2469-2474</c>). The
    /// other two are paid the THREE-member share, ceil(10 x 0.67339) = 7, not the two-member 8: the refused member still
    /// counts toward the group's size. The killer or another member may be the stacked one.
    /// <para>Red without the test in <c>AwardExp</c>, or with the group branch of <c>AwardKillExp</c> not asking for it (the
    /// stacked member takes 7), with a stacked member left out of
    /// the eligible list (8 each, and no kill credit), and with a refused member's tally skipped.</para></summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGroupKillRefusesOnlyTheMemberWhoSharesATile(bool killerStacked)
    {
        string mob = $"shared_tile_mob_{killerStacked}";
        ushort map = SessionFixture.FreshMap();
        var a = Player(map, X, Y);
        var b = Player(map, X + 2, Y, ch => ch.Grouped = true);
        var d = Player(map, X + 4, Y, ch => ch.Grouped = true);
        SessionFixture.FormParty(a.s, b.s);
        SessionFixture.FormParty(a.s, d.s);
        Player(map, killerStacked ? X : X + 2, Y);   // the stranger
        Clear(a.o, b.o, d.o);

        a.s.WithState(() => a.s.AwardKillExp(10, map, X, Y, mob));

        var stacked = killerStacked ? a : b;
        foreach (var m in new[] { a, b, d })
        {
            bool refused = ReferenceEquals(m.s, stacked.s);
            Assert.Equal((refused ? 0u : 7u, 1), (m.c.Exp, m.s.KillCount(mob)));
            Assert.Equal(new[] { refused ? Refusal : "7 experience!" }, SpellCastSupport.MiniTexts(m.o));
        }
    }

    /// <summary>A lone hunter's kill on a shared tile: no experience, and the kill still counts. Red without the test in
    /// <c>AwardExp</c>, and with the solo branch of <c>AwardKillExp</c> not asking for it.</summary>
    [Fact]
    public void ALoneKillOnASharedTileIsTalliedAndNotPaid()
    {
        ushort map = SessionFixture.FreshMap();
        var (s, o, c) = Player(map, X, Y);
        Player(map, X, Y);
        o.Clear();

        s.WithState(() => s.AwardKillExp(10, map, X, Y + 1, "shared_tile_lone_mob"));

        Assert.Equal((0u, 1), (c.Exp, s.KillCount("shared_tile_lone_mob")));
        Assert.Equal(new[] { Refusal }, SpellCastSupport.MiniTexts(o));
    }

    /// <summary>The tile is asked first, as <c>giveXP</c> asks it before it calls <c>giveXPStacked</c>, which holds the
    /// Peasant wall and the cap. Stacked, a walled Peasant and a player at the cap read only the refusal; alone, each
    /// reads its own line, and that is not a refusal by the tile (<c>AwardExp</c> answers true). An award of 0 is refused
    /// too in RTK, and alone says nothing; Reveal fate can send one.
    /// <para>Red with the tile test moved below each: the wall's line, the cap's line, and no line for 0.</para></summary>
    [Theory]
    [InlineData("wall")]
    [InlineData("cap")]
    [InlineData("zero")]
    public void TheTileIsAskedBeforeTheWallTheCapAndAnAwardOfNothing(string which)
    {
        foreach (bool stacked in new[] { true, false })
        {
            ushort map = SessionFixture.FreshMap();
            var (s, o, c) = Player(map, X, Y, ch =>
            {
                if (which == "wall") { ch.ClassName = "Peasant"; ch.Level = 5; ch.Exp = 1_000; }
                if (which == "cap") { ch.Level = 99; ch.Exp = uint.MaxValue - 10; }
            });
            if (stacked) Player(map, X, Y);
            o.Clear();
            uint before = c.Exp;

            bool paid = false;
            s.WithState(() => { paid = s.AwardExp(which == "zero" ? 0u : 100u, tileRule: true); });

            Assert.Equal(!stacked, paid);
            string[] want = stacked ? new[] { Refusal } : which switch
            {
                "wall" => new[] { WallLine },
                "cap" => new[] { CapLine },
                _ => Array.Empty<string>(),
            };
            Assert.Equal(want, SpellCastSupport.MiniTexts(o));
            Assert.Equal(!stacked && which == "cap" ? uint.MaxValue : before, c.Exp);
        }
    }

    // ---- quest and NPC rewards always pay ------------------------------------------------------------------------
    // RTK refuses these (each goes through giveXP); paying them is the project owner's decision (2026-12-23). All four
    // are red with AwardExp's tileRule on by default, and the three NPC ones with NpcContext.AwardExp asking for it.

    /// <summary>A quest hand-in on a shared tile pays in full. The tutor's third task (RTK
    /// <c>NPCs/tutorial/main_tutorial_npc.lua:377-381</c>) carries a level-1 player 100 short of level 2 over the line: 150
    /// experience, the amount line, the level, and no refusal or graphic. The items go and the chain moves on.</summary>
    [Fact]
    public void AQuestRewardPaysInFullOnASharedTile()
    {
        ushort map = SessionFixture.FreshMap();
        uint held = Content.ExpToNext(1, 1) - 100;
        var (s, o, c) = Player(map, X, Y, ch =>
        {
            ch.Exp = held;
            QuestState.Over(ch, NoviceQuest.Key).SetStage(NoviceQuest.Done);
            QuestState.Over(ch, TutorialQuest.Key).SetStage(3);
            ch.Inventory.Add(new InvItem(0, Content.ItemByKey("chestnut")!.Id, 5));
            ch.Inventory.Add(new InvItem(1, Content.ItemByKey("rose")!.Id, 1));
        });
        Player(map, X, Y);
        o.Clear();

        s.WithState(() => { _ = TutorialQuest.Def.Talk(At(s, 20)); });

        Assert.Equal((held + 150, (byte)2), (c.Exp, c.Level));
        AssertPaid(o, s, "150 experience!");
        Assert.Empty(c.Inventory);
        Assert.Equal(4, QuestState.Over(c, TutorialQuest.Key).Stage);
    }

    /// <summary>A C#-scripted reward: the Mythic Rat's lesser alliance (<c>MythicAlliance.cs</c>; RTK
    /// <c>NPCs/mythic/mythic_alliance_npc.lua:184</c>) pays its 10,000,000 on a shared tile. It is paid once.</summary>
    [Fact]
    public void ALesserAlliancePaysOnASharedTile()
    {
        ushort map = SessionFixture.FreshMap();
        var mine = MythicAlliance.ByNpc(125)!;
        var foe = MythicAlliance.ByName(mine.Enemy)!;
        var bosses = foe.BossPairs().First();
        var (s, o, c) = Player(map, X, Y, ch =>
        {
            ch.Level = 99;
            QuestState.Over(ch, mine.QuestKey).SetStage(1);
            for (int i = 0; i < MythicAlliance.Required; i++)
            {
                KillTrack.Push(ch.KillTrack, bosses.KeyBoss);
                KillTrack.Push(ch.KillTrack, bosses.ItemBoss);
            }
            ch.Inventory.Add(new InvItem(0, Content.ItemByKey(foe.ItemDrop)!.Id, foe.ItemTribute));
            ch.Inventory.Add(new InvItem(1, Content.ItemByKey(foe.KeyDrop)!.Id, foe.KeyTribute));
        });
        Player(map, X, Y);
        o.Clear();

        s.WithState(() => { _ = MythicAllianceAbility.Instance.OnSay(At(s, 125), foe.Animal); });

        Assert.Equal(10_000_000u, c.Exp);
        AssertPaid(o, s, "10,000,000 experience!");
        Assert.Contains(c.Legends, l => l.Name == mine.LegendKey);
    }

    /// <summary>A Lua-scripted reward, through <c>ctx:awardExp</c>: the Old dog's Restore (<c>npc_dialog.lua</c>
    /// <c>OldDogNpc</c>; RTK <c>NPCs/wilderness/old_dog.lua:47</c>) pays its 50,000,000 on a shared tile. It is the largest
    /// reward here, and paid once.</summary>
    [Fact]
    public void TheOldDogPaysOnASharedTile()
    {
        ushort map = SessionFixture.FreshMap();
        var (s, o, c) = Player(map, X, Y, ch =>
        {
            ch.ClassName = "Poet";
            ch.Level = 99;
            ch.Legends.Add(new Legend(3, 128, "Dog linguist", "dog_linguist"));
            QuestState.Over(ch, QuestState.Registry).Set("poet_restore", 1);
            ch.Kills["tiger_storm"] = 1;
        });
        Player(map, X, Y);
        o.Clear();

        s.WithState(() => { _ = NpcScript.RunAsync(At(s, 210), "OldDogNpc"); });

        Assert.Equal(50_000_000u, c.Exp);
        AssertPaid(o, s, "50,000,000 experience!");
        Assert.Contains(c.Legends, l => l.Name == "avenged_treachery_against_the_dogs");
    }

    /// <summary>The coordinate lesson, the one reward that calls <c>AwardExp</c> itself and not through an NPC
    /// (<c>Session.Navigation.cs</c>; no RTK counterpart): 50, once, on a shared tile.</summary>
    [Fact]
    public void TheCoordinateLessonPaysOnASharedTile()
    {
        ushort map = SessionFixture.FreshMap();
        var (s, o, c) = Player(map, X, Y, ch => QuestState.Over(ch, QuestState.Registry).Set("newbie_area_quest", 5));
        Player(map, X, Y);
        o.Clear();

        s.WithState(() => CoordinateLesson.Invoke(s, new object[] { (ushort)4714, (ushort)21, (ushort)20 }));

        Assert.Equal(50u, c.Exp);
        AssertPaid(o, s, "50 experience!");
    }

    // ---- staff tools ---------------------------------------------------------------------------------------------

    /// <summary>A GM's <c>@exp</c> pays on a shared tile in both forms: it is a staff tool, and RTK's own <c>/exp</c>
    /// writes <c>player.exp</c> without <c>giveXP</c> (<c>rtklua/Accepted/speech.lua:354-359</c>). The kill form pays a
    /// stacked member too. Red with <c>ExpCmd</c>'s bare call asking for the tile test, with <c>tileRule: false</c>
    /// taken off its kill call, and with either branch of <c>AwardKillExp</c> asking for the test regardless.</summary>
    [Theory]
    [InlineData("@exp 10", false, 10u, 0u)]
    [InlineData("@exp 10 kill", false, 10u, 0u)]
    [InlineData("@exp 10 kill", true, 8u, 8u)]
    public void AStaffGrantPaysOnASharedTile(string command, bool grouped, uint callerWant, uint otherWant)
    {
        ushort map = SessionFixture.FreshMap();
        EnsureGmRoster();
        var (gm, _, c) = _fx.PlayerWith(GmName, ch => { ch.Level = 1; ch.Mark = 0; ch.Totem = 4; }, map, X, Y);
        var (other, _, oc) = Player(map, X, Y, ch => ch.Grouped = grouped);
        if (grouped) SessionFixture.FormParty(gm, other);

        byte[] text = Encoding.ASCII.GetBytes(command);
        gm.Receive(SessionFixture.Frame(0x0E, new byte[] { 0, (byte)text.Length }.Concat(text).ToArray()));

        Assert.Equal((callerWant, otherWant), (c.Exp, oc.Exp));
    }

    /// <summary>A practice dummy (<c>@spawn</c>, <c>@cre</c>: a staff command's creature only its spawner sees) pays its
    /// vita in experience on a shared tile, as before, with its "(+N exp)" line true. RTK has no such creature. The swing
    /// can miss, so it is thrown until one lands. Red with <c>ResolveSwing</c>'s dummy award asking for
    /// the tile test.</summary>
    [Fact]
    public void AStaffDummyPaysOnASharedTile()
    {
        ushort map = SessionFixture.FreshMap();
        var (s, o, c) = Player(map, X, Y, ch => { ch.Might = 200; ch.Grace = 200; });
        Player(map, X, Y);
        o.Clear();

        s.WithState(() =>
        {
            SpawnMonster.Invoke(s, new object[] { (ushort)1, (ushort)X, (ushort)(Y - 1), "dummy", 1, (byte)2, (byte)0 });
            for (int i = 0; i < 1_000 && c.Exp == 0 && !SpellCastSupport.MiniTexts(o).Contains(Refusal); i++)
                ResolveSwing.Invoke(s, new object[] { X, Y - 1, 1.0 });
        });

        Assert.Equal(1u, c.Exp);
        Assert.DoesNotContain(Refusal, SpellCastSupport.MiniTexts(o));
    }

    // ---- fixture -------------------------------------------------------------------------------------------------

    private static readonly FieldInfo StealthUntil =
        typeof(Session).GetField("_stealthUntil", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly MethodInfo SpawnMonster =
        typeof(Session).GetMethod("SpawnMonster", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo ResolveSwing =
        typeof(Session).GetMethod("ResolveSwing", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly MethodInfo CoordinateLesson =
        typeof(Session).GetMethod("TryNewbieCoordinateLesson", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>The dialog context an NPC's script gets for this player, over the NPC the world spawned.</summary>
    private NpcContext At(Session s, int npcId)
    {
        var def = Content.NpcById(npcId)!;
        return new NpcContext(s, _fx.World.NpcsNear(def.Map, def.X, def.Y, 0).First(m => m.NpcDefId == def.Id), def);
    }

    private static void AssertPaid(RecordingOutbound o, Session s, string amountLine)
    {
        Assert.Contains(amountLine, SpellCastSupport.MiniTexts(o));
        Assert.DoesNotContain(Refusal, SpellCastSupport.MiniTexts(o));
        Assert.DoesNotContain(RefusalGraphic, Graphics(o, s));
    }

    private const string GmName = "cmdgm";   // the roster name every GM-command class writes (see GmExpCommandTests)

    private static void EnsureGmRoster()
    {
        lock (TestProcessState.Gate)
        {
            Directory.CreateDirectory(TestProcessState.StateDirectory);
            File.WriteAllText(Path.Combine(TestProcessState.StateDirectory, "gm_accounts.txt"), GmName + "\n");
            StaffAccounts.Load();
        }
    }

    /// <summary>A living level-1 Warrior with no totem (so no window adds 5%), on a map with no edges near.</summary>
    private (Session s, RecordingOutbound o, Character c) Player(ushort map, int x, int y, Action<Character>? configure = null) =>
        _fx.PlayerWith($"SharedTile{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.ClassName = "Warrior";
            ch.Level = 1;
            ch.Mark = 0;
            ch.Totem = 4;
            ch.MapXs = 100; ch.MapYs = 100;
            configure?.Invoke(ch);
        }, map, (ushort)x, (ushort)y);

    private static void Clear(params RecordingOutbound[] recorders) { foreach (var r in recorders) r.Clear(); }

    /// <summary>The effect graphics (0x29: id u32, effect u8) this client was sent over <paramref name="over"/>.</summary>
    private static int[] Graphics(RecordingOutbound o, Session over) =>
        o.BodiesOf(ServerOp.Effect)
         .Where(b => BinaryPrimitives.ReadUInt32BigEndian(b) == over.PlayerId)
         .Select(b => b[4] - ServerConfig.Current.EfxWireOffset)
         .ToArray();
}
