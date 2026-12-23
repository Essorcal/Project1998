using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// What a won Dispell ends and what it leaves (#443; the project owner, 2026-12-18: "As RTK, with one exception:
/// Propose's wait is not removed.").
///
/// <para>RTK's <c>flushDuration()</c> with no argument ends every duration whose spell has dispel level 0 or less and runs
/// its uncast (<c>rtk/src/map/sl.c:6441-6496</c>, the test at <c>:6457</c>). The level is the Spells table's SplDispel
/// (<c>rtk/src/map/magic.c:94-98</c>), our <c>game-data/Spells.csv</c>'s column of the same name. Before, the flush here
/// never touched the status flags or the Sanctuary line's reduction, and ended every fury and stance, Chung Ryong's and
/// Cunning's too. Nothing about either mistake is loud: a player stays immune, or loses a fury.</para>
///
/// <para>Every fact runs a real flush: a poet's cast through the 0x0F frame (<see cref="Dispell"/>), or Reveal fate's dispel
/// outcome (<c>Session.LuaDispelTarget</c>, as its verb calls it). Content-free maps no other class uses.</para>
/// </summary>
[Collection("world")]
public sealed class DispellFlagTests
{
    private const ushort FlagMap = 63780, WardMap = 63781, SancMap = 63782, RageMap = 63783, SwordsMap = 63784,
                         CunningMap = 63785, StanceMap = 63786, KeepMap = 63787, LineMap = 63788, FullMap = 63789,
                         SkillUpMap = 63790;
    private const int TenMinutes = 600_000;
    private const uint Mana = 400_000, Hp = 10_000;

    /// <summary>What a deadline read right after it was set may have lost to a busy machine.</summary>
    private const long SlackMs = 60_000;

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static FieldInfo Field(string name) => typeof(Session).GetField(name, Private)!;
    private static readonly FieldInfo StatusFlagsField = Field("_statusFlags"), DirtyField = Field("_dirty"),
        RageUntilField = Field("_rageUntil"), BackstabField = Field("_backstabUntil"), FlankField = Field("_flankUntil"),
        FourWayField = Field("_fourWayUntil"), NextActionTick = Field("_nextActionTick"), ActionCount = Field("_actionCount");
    private static readonly MethodInfo Capture = typeof(Session).GetMethod("CaptureTimedEffects", Private)!;
    private static readonly MethodInfo Restore = typeof(Session).GetMethod("RestoreTimedEffects", Private)!;
    private static readonly MethodInfo BuffBox = typeof(Session).GetMethod("BuffBoxText", Private)!;

    private readonly SessionFixture _fx;
    private static int _serial;

    public DispellFlagTests(SessionFixture fx) => _fx = fx;

    // ===== the level column =====================================================================================

    /// <summary>The loader keeps SplDispel: exactly RTK's six rows are above 0 (the Spells table of RTK's database dump),
    /// and every key a script or an item can put in the status-flag store is a spell row, at the level listed. A row lost
    /// or renamed would read as level 0 and end. Red with the column left unread.</summary>
    [Fact]
    public void TheDispelLevelsAreRtks()
    {
        var above = Content.Spells.Where(s => s.Dispel != 0).OrderBy(s => s.Key, StringComparer.Ordinal)
                                  .Select(s => $"{s.Key} {s.Dispel}");
        Assert.Equal(new[] { "baekhos_cunning 1", "beach_war_respawn 99", "chung_ryongs_rage 1", "crafting_bonus 99",
                             "death_save 99", "love_ring_delay 99" }, above);
        foreach (var key in EndingFlags.Append("propose")) Assert.Equal(0, Content.SpellByKey(key)?.Dispel);
    }

    // ===== the status flags =====================================================================================

    /// <summary>Every status flag of dispel level 0: Harden body and its three reskins, the Scroll of Immortality's, the two
    /// swing-only wards, the black and purple potions, Reveal fate's "creative", and Wilderness guise's one-second
    /// lock.</summary>
    private static readonly string[] EndingFlags =
    {
        "harden_body_poet", "deaths_guard_poet", "lifes_protection_poet", "body_of_alignment_poet", "harden_body",
        "invincibility", "tree_bark", "chin_baek_ho_ryung", "purple_potion", "creative", "wilderness_guise",
    };

    public static TheoryData<string, bool> FlagsByRoute
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var key in EndingFlags) { data.Add(key, false); data.Add(key, true); }
            return data;
        }
    }

    /// <summary>Each ends on a won flush, by a poet's Dispell and by Reveal fate's outcome; the character is marked to be
    /// saved, and the flag is not in what the save writes, so a relog does not bring it back. Red without the flag pass in
    /// <c>FlushDurations</c> (every key on both routes: Reveal fate's outcome no longer names <c>creative</c>).</summary>
    [Theory]
    [MemberData(nameof(FlagsByRoute))]
    public void AWonFlushEndsEveryLevelZeroFlag(string key, bool fate)
    {
        var (v, _, vc) = Target(FlagMap);
        try
        {
            v.ItemSetStatus(key, TenMinutes);
            Assert.True(FlagLeft(v, key) > 0);
            v.WithState(() => DirtyField.SetValue(v, false));

            Flush(v, FlagMap, fate);

            Assert.Equal(0, FlagLeft(v, key));
            bool dirty = false;
            v.WithState(() => dirty = (bool)DirtyField.GetValue(v)!);
            Assert.True(dirty, "the flush did not mark the character to be saved");
            Relog(v);
            Assert.Empty(vc.Effects.StatusFlags);
            Assert.Equal(0, FlagLeft(v, key));
        }
        finally { _fx.World.LeaveMap(v, FlagMap); }
    }

    /// <summary>The immunity is gone at once: a spell that dealt nothing under Harden body lands on the first blow after the
    /// Dispell, with no beat between. Red without the flag pass.</summary>
    [Fact]
    public void HardenBodyStopsNothingRightAfterADispell()
    {
        var (v, _, vc) = Target(WardMap);
        var (peer, _, _) = Target(WardMap);
        try
        {
            v.ItemSetStatus("harden_body_poet", TenMinutes);
            v.ReceiveSpellDamage(500, peer, "Spark");
            Assert.Equal(Hp, vc.Hp);

            Dispell(v, WardMap);
            Assert.False(v.HardBodyWarded);
            v.ReceiveSpellDamage(500, peer, "Spark");
            Assert.True(vc.Hp < Hp, "a spell still deals nothing after the Dispell");
        }
        finally { foreach (var s in new[] { v, peer }) _fx.World.LeaveMap(s, WardMap); }
    }

    /// <summary>A ward with an end line says it at the flush, once, ahead of the caster's line, as RTK's flush runs the
    /// uncast before dispell.lua's own (<c>Spells/Subpaths/Chongun/invincibility.lua:53-55</c>, <c>poet/dispell.lua:46-55</c>);
    /// the heartbeat has nothing left to say. Red without the call in <c>FlushDurations</c> (no line at the
    /// flush).</summary>
    [Fact]
    public void AWardsEndLineIsSaidOnceAtTheFlush()
    {
        const string end = "Your skin turns back to flesh.";
        var (v, vOut, _) = Target(LineMap);
        try
        {
            v.WithState(() => v.LuaSetDuration("invincibility", TenMinutes, end));
            vOut.Clear();
            string poet = Dispell(v, LineMap);
            Assert.Equal(new[] { end, $"{poet} casts Dispell on you." }, SpellCastSupport.MiniTexts(vOut));
            vOut.Clear();
            v.RegenTick(0, regenDue: true);
            Assert.Empty(SpellCastSupport.MiniTexts(vOut));
        }
        finally { _fx.World.LeaveMap(v, LineMap); }
    }

    // ===== Sanctuary ============================================================================================

    /// <summary>Sanctuary's reduction ends (level 0: RTK's uncast gives the deduction back, <c>poet/sanctuary.lua:51-54</c>)
    /// and its line leaves the buff box; a Cunning it was covering applies again. Neither the Sanctuary comes back at a
    /// relog nor is the Cunning lost. Red without the reduction's reset.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SanctuaryEndsAndACunningUnderItApplies(bool cunning)
    {
        var (v, _, _) = Player(SancMap, "baekhos_cunning");
        try
        {
            if (cunning) Climb(v, "baekhos_cunning", 2);
            v.ApplySanctuaryDeduction(0.5, TenMinutes, "Sanctuary");
            Assert.Equal(0.5, v.EffDeduction);

            Dispell(v, SancMap);
            for (int relog = 0; relog < 2; relog++)
            {
                Assert.Equal(cunning ? 0.85 : 1.0, v.EffDeduction);
                Assert.DoesNotContain("Sanctuary", Box(v));
                Relog(v);
            }
        }
        finally { _fx.World.LeaveMap(v, SancMap); }
    }

    // ===== the climbing furies ==================================================================================

    /// <summary>Chung Ryong's rage (dispel level 1) stays whole: multiplier, tier, armour part and deadline, one line in the
    /// buff box, through a relog too; and it still charges its wear-out price, once, when it lapses by itself. Tier 3: rage
    /// x12, armour -5, a fifth of the vita. An ordinary buff goes with the same flush. Red with the fury ended by the flush,
    /// or with its armour part cleared with the buff list.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChungRyongsRageOutlastsAWonFlush(bool fate)
    {
        var (v, vOut, vc) = Player(RageMap, "chung_ryongs_rage");
        try
        {
            int bare = v.ItemArmor;
            Climb(v, "chung_ryongs_rage", 3);
            long until = Tick(v, RageUntilField);
            v.ReceiveCurse("might", 5, TenMinutes, "flush_probe", "Probe", "");

            Flush(v, RageMap, fate);

            Assert.Null(SpellCastSupport.BuffEntry(v, "flush_probe"));
            Assert.Equal(until, Tick(v, RageUntilField));
            for (int relog = 0; relog < 2; relog++)
            {
                Assert.Equal((12, 3, bare - 5), (SpellCastSupport.Rage(v).Amount, v.LuaCrRageTier, v.ItemArmor));
                Assert.Single(Box(v).Split('\t'), l => l.StartsWith("Chung ryong's rage ", StringComparison.Ordinal));
                Relog(v);
            }

            vOut.Clear();
            v.WithState(() => RageUntilField.SetValue(v, Environment.TickCount64 - 1));
            for (int beat = 0; beat < 3; beat++) v.RegenTick(0, regenDue: false);
            Assert.Equal(Hp * 8 / 10, vc.Hp);
            Assert.Equal((0, bare), (v.LuaCrRageTier, v.ItemArmor));
            Assert.Equal(new[] { "Chung Ryong's rage leaves you drained." }, SpellCastSupport.MiniTexts(vOut));
        }
        finally { _fx.World.LeaveMap(v, RageMap); }
    }

    /// <summary>Crossing swords runs on the same tier field but is level 0: a won Dispell strips it, armour part and all, and
    /// stripped it owes no price. Red with every climbing fury kept, or with the tier left set.</summary>
    [Fact]
    public void CrossingSwordsIsStrippedAndOwesNothing()
    {
        var (v, _, vc) = Player(SwordsMap, "crossing_swords");
        try
        {
            int bare = v.ItemArmor;
            Climb(v, "crossing_swords", 3);
            Assert.Equal((12, 3, bare + 10), (SpellCastSupport.Rage(v).Amount, v.LuaCrRageTier, v.ItemArmor));

            Dispell(v, SwordsMap);

            Assert.Equal((1, 0, bare), (SpellCastSupport.Rage(v).Amount, v.LuaCrRageTier, v.ItemArmor));
            Relog(v);
            for (int beat = 0; beat < 3; beat++) v.RegenTick(0, regenDue: false);
            Assert.Equal((Hp, 0), (vc.Hp, v.LuaCrRageTier));
            Assert.Equal("", Box(v));
        }
        finally { _fx.World.LeaveMap(v, SwordsMap); }
    }

    // ===== Baekho's cunning =====================================================================================

    /// <summary>Baekho's cunning (level 1) stays whole at every tier: its duration, multiplier, reduction and the stances
    /// that tier grants, and no other, through a relog too. The tiers are cast, so this also holds
    /// <c>FlushDurations</c>' copy of when each stance begins to spell_verbs.lua's CUNNING table. Red with the rage slot or
    /// the stances ended by the flush, or with either copy moved by a tier.</summary>
    [Theory]
    [InlineData(1, 4, 1.00, "")]
    [InlineData(2, 5, 0.85, "back")]
    [InlineData(3, 6, 0.70, "back flank")]
    [InlineData(4, 7, 0.45, "back flank four")]
    [InlineData(5, 8, 0.15, "back flank four")]
    public void BaekhosCunningOutlastsAWonDispellAtEveryTier(int tier, int rage, double deduction, string stances)
    {
        var (v, _, _) = Player(CunningMap, "baekhos_cunning");
        try
        {
            Climb(v, "baekhos_cunning", tier);
            Assert.Equal(stances, Stances(v));   // what the cast itself grants

            Dispell(v, CunningMap);
            for (int relog = 0; relog < 2; relog++)
            {
                Assert.True(FlagLeft(v, "baekhos_cunning") > 0, "the run itself ended");
                Assert.Equal((rage, deduction, stances), (SpellCastSupport.Rage(v).Amount, v.EffDeduction, Stances(v)));
                Relog(v);
            }
        }
        finally { _fx.World.LeaveMap(v, CunningMap); }
    }

    /// <summary>An ordinary Backstab and Flank (level 0) end. Beside a tier 2 Cunning, whose own stance is Backstab alone,
    /// Flank ends and Backstab runs on to Cunning's deadline, not the ordinary cast's: RTK's uncast clears the one flag both
    /// share and the next recalculation runs Cunning's recast, which sets it (<c>warrior/backstab.lua</c>'s uncast,
    /// <c>rtk/src/map/pc.c:803</c>, <c>Subpaths/Baekho/baekhos_cunning.lua:110-151</c>). Red with every stance kept, or every
    /// stance ended, while a Cunning runs.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinaryStancesEndAndCunningsOwnStands(bool cunning)
    {
        var (v, _, _) = Player(StanceMap, "baekhos_cunning");
        try
        {
            if (cunning) Climb(v, "baekhos_cunning", 2);
            v.WithState(() => { v.LuaStance("backstab", true, 5_000_000); v.LuaStance("flank", true, 5_000_000); });
            Assert.Equal("back flank", Stances(v));

            Dispell(v, StanceMap);

            Assert.Equal(cunning ? "back" : "", Stances(v));
            if (cunning) Assert.Equal(FlagUntil(v, "baekhos_cunning"), Tick(v, BackstabField));
        }
        finally { _fx.World.LeaveMap(v, StanceMap); }
    }

    /// <summary>Skill up and Cunning share the rage slot, and a player can hold both: a Baekho whose Cunning still runs is
    /// cleansed by the Dog, admitted to Merchant, Ranger or Spy, and casts Skill up, which asks for no free slot; or the
    /// other way about. RTK keeps the two durations apart (<c>Subpaths/Spy/skill_up.lua:15</c> ends the lesser furies only,
    /// and Cunning is not one): its flush ends Skill up (level 0) and Cunning's recast sets the multiplier again. So at every
    /// tier, in either order, a won Dispell leaves Cunning's own multiplier on Cunning's deadline, and nothing of Skill up:
    /// no line in the box, and no tier left to charge a price when Cunning lapses. Red without the multiplier given back
    /// (Skill up last), or with Skill up's tier left behind (Cunning last).</summary>
    [Theory]
    [InlineData(1, 4, true)] [InlineData(1, 4, false)]
    [InlineData(2, 5, true)] [InlineData(2, 5, false)]
    [InlineData(3, 6, true)] [InlineData(3, 6, false)]
    [InlineData(4, 7, true)] [InlineData(4, 7, false)]
    [InlineData(5, 8, true)] [InlineData(5, 8, false)]
    public void ASkillUpOverACunningGivesTheMultiplierBack(int tier, int rage, bool skillUpLast)
    {
        var (v, _, vc) = Player(SkillUpMap, "baekhos_cunning");
        vc.Spells.Add(Content.SpellByKey("skill_up_spy")!.Id);
        try
        {
            if (!skillUpLast) Climb(v, "skill_up_spy", 2, slot: 1);
            Climb(v, "baekhos_cunning", tier);
            if (skillUpLast) Climb(v, "skill_up_spy", 2, slot: 1);
            Assert.Equal(skillUpLast ? 7 : rage, SpellCastSupport.Rage(v).Amount);   // Skill up 2 is x7

            Dispell(v, SkillUpMap);

            Assert.Equal(FlagUntil(v, "baekhos_cunning"), Tick(v, RageUntilField));
            for (int relog = 0; relog < 2; relog++)
            {
                Assert.Equal((rage, 0), (SpellCastSupport.Rage(v).Amount, v.LuaCrRageTier));
                Assert.Single(Box(v).Split('\t'), l => l.StartsWith("Baekho's cunning ", StringComparison.Ordinal));
                Assert.DoesNotContain("Skill up", Box(v));
                Relog(v);
            }
            v.WithState(() => RageUntilField.SetValue(v, Environment.TickCount64 - 1));
            v.RegenTick(0, regenDue: false);
            Assert.Equal(Hp, vc.Hp);
        }
        finally { _fx.World.LeaveMap(v, SkillUpMap); }
    }

    // ===== what else stays ======================================================================================

    /// <summary>Propose's wait stays, both halves (the owner's one exception: RTK's level for it is 0), and so do a spell
    /// wait, the weapon enchant (no duration in RTK: <c>Subpaths/Chongun/harden_weapon.lua:22</c>) and any other duration
    /// whose level is above 0; stealth goes. Red without Propose's exception, or without the level read for the buff
    /// list.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProposesWaitTheEnchantAndTheWaitsStay(bool fate)
    {
        var (v, _, _) = Target(KeepMap);
        try
        {
            v.WithState(() =>
            {
                v.LuaSetDuration("propose", TenMinutes);
                v.LuaSetCooldown("propose", TenMinutes);
                v.LuaSetCooldown("spark_mage", TenMinutes);
                v.LuaSetEnchant(3);
                v.LuaSetStealth(TenMinutes);
            });
            v.ReceiveCurse("", 0, TenMinutes, "love_ring_delay", "love ring delay", "");

            Flush(v, KeepMap, fate);

            Assert.Equal(3, SpellCastSupport.Enchant(v));
            Assert.False((bool)typeof(Session).GetProperty("Stealthed", Private)!.GetValue(v)!);
            for (int relog = 0; relog < 2; relog++)
            {
                Assert.True(FlagLeft(v, "propose") > TenMinutes - SlackMs);
                Assert.True(SpellCastSupport.AetherLeft(v, "propose") > TenMinutes - SlackMs);
                Assert.True(SpellCastSupport.AetherLeft(v, "spark_mage") > TenMinutes - SlackMs);
                Assert.NotNull(SpellCastSupport.BuffEntry(v, "love_ring_delay"));
                Relog(v);
            }
        }
        finally { _fx.World.LeaveMap(v, KeepMap); }
    }

    /// <summary><c>@dispel</c> and death (<c>ClearAllTimedEffects</c>) read no level: they still end what a Dispell leaves.
    /// Green before and after.</summary>
    [Theory]
    [InlineData("chung_ryongs_rage")]
    [InlineData("baekhos_cunning")]
    public void TheFullClearStillEndsWhatADispellLeaves(string key)
    {
        var (v, _, _) = Player(FullMap, key);
        try
        {
            Climb(v, key, 3);
            v.WithState(() => { v.LuaSetDuration("propose", TenMinutes); v.LuaSetEnchant(3); });
            v.WithState(v.DispelSelf);
            Assert.Equal((1, 0, 1.0, "", 1.0), (SpellCastSupport.Rage(v).Amount, v.LuaCrRageTier, v.EffDeduction, Stances(v),
                                                SpellCastSupport.Enchant(v)));
            Assert.Equal((0, 0), (FlagLeft(v, "baekhos_cunning"), FlagLeft(v, "propose")));
            Assert.Equal("", Box(v));
        }
        finally { _fx.World.LeaveMap(v, FullMap); }
    }

    // ===== helpers ==============================================================================================

    private void Flush(Session v, ushort map, bool fate)
    {
        if (!fate) { Dispell(v, map); return; }
        var (geo, _, _) = Target(map);
        try
        {
            geo.WithState(() =>
            {
                Assert.True(geo.LuaResolveNamedPcTarget(Content.SpellByKey("reveal_fate")!, v.CharName));
                Assert.True(geo.LuaDispelTarget(10, 34));
            });
        }
        finally { _fx.World.LeaveMap(geo, map); }
    }

    /// <summary>A poet's won Dispell on <paramref name="v"/> through the real 0x0F frame, and the poet's name. The roll wins
    /// about seven in ten here, so a lost one ("Something went wrong.", free, nothing changed) is cast again by a fresh
    /// poet.</summary>
    private string Dispell(Session v, ushort map)
    {
        var sp = Content.SpellByKey("dispell_poet")!;
        for (int i = 0; i < 40; i++)
        {
            var (poet, o, _) = Player(map, sp.Key, will: 255);
            try
            {
                poet.Receive(SpellCastSupport.CastFrame(0, v.PlayerId));
                if (SpellCastSupport.MiniTexts(o).Contains("You cast Dispell.")) return poet.CharName;
            }
            finally { _fx.World.LeaveMap(poet, map); }
        }
        throw new InvalidOperationException("no Dispell won in forty casts");
    }

    /// <summary>Cast the spell in <paramref name="slot"/> <paramref name="tiers"/> times, its wait and the action budget cleared between.</summary>
    private static void Climb(Session s, string key, int tiers, int slot = 0)
    {
        for (int i = 0; i < tiers; i++)
        {
            SpellCastSupport.ClearAether(s, key);
            s.WithState(() => { NextActionTick.SetValue(s, 0L); ActionCount.SetValue(s, 0); });
            s.Receive(SpellCastSupport.CastFrame(slot));
        }
    }

    /// <summary>What the save would write, loaded back over the live timers, as an arrival does.</summary>
    private static void Relog(Session s) => s.WithState(() => { Capture.Invoke(s, null); Restore.Invoke(s, null); });

    private static string Box(Session s)
    {
        string text = "";
        s.WithState(() => text = (string)BuffBox.Invoke(s, null)!);
        return text;
    }

    private static long Tick(Session s, FieldInfo field)
    {
        long value = 0;
        s.WithState(() => value = (long)field.GetValue(s)!);
        return value;
    }

    private static long FlagUntil(Session s, string key)
    {
        long until = 0;
        s.WithState(() => ((Dictionary<string, long>)StatusFlagsField.GetValue(s)!).TryGetValue(key, out until));
        return until;
    }

    private static int FlagLeft(Session s, string key)
    {
        int left = 0;
        s.WithState(() => left = s.LuaDurationLeft(key));
        return left;
    }

    private static string Stances(Session s)
    {
        long now = Environment.TickCount64;
        return string.Join(" ", new[] { (BackstabField, "back"), (FlankField, "flank"), (FourWayField, "four") }
            .Where(f => Tick(s, f.Item1) > now).Select(f => f.Item2));
    }

    private (Session session, RecordingOutbound outbound, Character c) Target(ushort map) => Player(map, null);

    /// <summary>A level-99 player, holding <paramref name="key"/> in slot 0 when one is named.</summary>
    private (Session session, RecordingOutbound outbound, Character c) Player(ushort map, string? key, byte will = 3)
    {
        int n = Interlocked.Increment(ref _serial);
        return _fx.PlayerWith($"DispellFlag{n}", ch =>
        {
            ch.Level = 99;
            ch.MaxHp = Hp; ch.Hp = Hp;
            ch.MaxMp = Mana; ch.Mp = Mana;
            ch.Will = will;
            ch.Ac = 0;
            ch.MapXs = 100; ch.MapYs = 100;
            if (key is not null) ch.Spells.Add(Content.SpellByKey(key)!.Id);
        }, map, (ushort)(5 + n % 90), 30);
    }
}
