using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// Baekho's cunning ends the climbing fury it takes the rage slot from, and that fury pays its own price then, or none
/// (#463; the project owner, 2026-12-24: "Fix it, as RTK").
///
/// <para>The slot keeps one name, and a climbing fury's price is found by it. Cunning used to write its own name over the
/// fury's and leave the tier, so at Cunning's end the player was charged by Chung Ryong's table whatever fury the tier came
/// from: a Skill up, which costs nothing (RTK <c>Spells/Subpaths/Spy/skill_up.lua:111-113</c>), took 20% to all of the
/// vita. Cunning's own end costs nothing either (<c>Spells/Subpaths/Baekho/baekhos_cunning.lua:152-161</c>). Nothing
/// throws: the player is only hurt by the wrong spell's line.</para>
///
/// <para>Every fury is cast through the 0x0F frame. Content-free maps no other class uses.</para>
/// </summary>
[Collection("world")]
public sealed class CunningTakeoverTests
{
    private const ushort SkillMap = 63840, PriceMap = 63841, ClimbMap = 63842, BeatMap = 63843, RefusedMap = 63844,
                         OrderMap = 63845;
    private const uint Mana = 900_000, Hp = 10_000;
    private const string Cunning = "baekhos_cunning", Drained = "Chung Ryong's rage leaves you drained.",
                         First = "[Cunning 1] You feel your fighting skills improve.";

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static FieldInfo Field(string name) => typeof(Session).GetField(name, Private)!;
    private static readonly FieldInfo RageUntil = Field("_rageUntil"), NextActionTick = Field("_nextActionTick"),
                                      ActionCount = Field("_actionCount");
    private static readonly MethodInfo Capture = typeof(Session).GetMethod("CaptureTimedEffects", Private)!;
    private static readonly MethodInfo Restore = typeof(Session).GetMethod("RestoreTimedEffects", Private)!;

    private readonly SessionFixture _fx;
    private static int _serial;

    public CunningTakeoverTests(SessionFixture fx) => _fx = fx;

    /// <summary>What happens between Cunning's first cast and its end.</summary>
    public enum Between { Nothing, Relog, EndsWhileLoggedOff, Dispell, Climb }

    public static TheoryData<string, int, Between> SkillUps
    {
        get
        {
            var data = new TheoryData<string, int, Between>();
            foreach (var between in Enum.GetValues<Between>())
                foreach (int tier in new[] { 1, 3, 6 }) data.Add("skill_up_spy", tier, between);
            data.Add("skill_up_merchant", 6, Between.Nothing);
            data.Add("skill_up_ranger", 6, Between.Nothing);
            return data;
        }
    }

    /// <summary>Skill up at any tier, then Cunning: Cunning runs as cast, and neither its cast nor its end takes vita or
    /// mana or says a word more, also with a relog, a won Dispell or a climb of Cunning's own tiers between. Red without the
    /// settling in <c>LuaSetRage</c>: "Chung Ryong's rage leaves you drained." at the end, with 8,000 of 10,000 vita left at
    /// tiers 1 and 3, and 1 at tier 6.</summary>
    [Theory]
    [MemberData(nameof(SkillUps))]
    public void ASkillUpThatCunningTakesOverCostsNothing(string key, int tier, Between between)
    {
        var (v, vOut, vc) = Player(SkillMap, key);
        try
        {
            Climb(v, key, tier, slot: 1);
            Assert.Equal(tier, v.LuaCrRageTier);
            vOut.Clear();
            Climb(v, Cunning, 1);
            Assert.Equal(new[] { First }, SpellCastSupport.MiniTexts(vOut));
            Assert.Equal((4, Hp), (SpellCastSupport.Rage(v).Amount, vc.Hp));

            RunOut(v, vOut, vc, SkillMap, between, Hp);
        }
        finally { _fx.World.LeaveMap(v, SkillMap); }
    }

    /// <summary>Each priced fury at tiers 1, 3 and 6, with the vita of 10,000 its own ladder leaves.</summary>
    public static TheoryData<string, int, uint, Between> PricedFuries
    {
        get
        {
            var data = new TheoryData<string, int, uint, Between>();
            foreach (var between in Enum.GetValues<Between>())
            {
                foreach (var (tier, left) in new[] { (1, 8_000u), (3, 8_000u), (6, 1u) })
                    data.Add("chung_ryongs_rage", tier, left, between);
                foreach (var key in new[] { "crossing_swords", "sonhi_rage", "spirit_of_war" })
                    foreach (var (tier, left) in new[] { (1, 8_000u), (3, 8_000u), (6, 1_000u) })
                        data.Add(key, tier, left, between);
            }
            return data;
        }
    }

    /// <summary>A priced fury, then Cunning: the fury's own price and its own words (only Chung Ryong's rage has any) as
    /// Cunning takes over, its armour part gone with it, and nothing more at Cunning's end by any route, so the price is
    /// paid once and cannot be dodged. RTK's prices: <c>crossing_swords.lua</c>, <c>sonhi_rage.lua</c> and
    /// <c>spirit_of_war.lua</c>'s uncast; there it falls when the fury's own 938 s end. Red without the settling: nothing
    /// is paid at the cast, and the armour part stays.</summary>
    [Theory]
    [MemberData(nameof(PricedFuries))]
    public void APricedFuryPaysItsOwnPriceOnceWhenCunningTakesOver(string key, int tier, uint left, Between between)
    {
        var (v, vOut, vc) = Player(PriceMap, key);
        try
        {
            int bare = v.ItemArmor;
            bool chungRyong = key == "chung_ryongs_rage";
            Climb(v, key, tier, slot: 1);
            Assert.Equal(tier, v.LuaCrRageTier);
            uint mana = vc.Mp;
            vOut.Clear();
            Climb(v, Cunning, 1);
            Assert.Equal(chungRyong ? new[] { Drained, First } : new[] { First }, SpellCastSupport.MiniTexts(vOut));
            Assert.Equal((4, 0, bare), (SpellCastSupport.Rage(v).Amount, v.LuaCrRageTier, v.ItemArmor));
            Assert.Equal((left, chungRyong && tier == 6 ? 1u : mana - 3_000), (vc.Hp, vc.Mp));

            RunOut(v, vOut, vc, PriceMap, between, left);
            Assert.Equal(bare, v.ItemArmor);
        }
        finally { _fx.World.LeaveMap(v, PriceMap); }
    }

    /// <summary>A fury cast over a running Cunning holds the slot until Cunning's next climb, which takes over from it as a
    /// first cast does: Skill up just ends, Crossing swords pays its own price, once. Red without the settling: nothing is
    /// paid at the climb and Chung Ryong's price falls at the end.</summary>
    [Theory]
    [InlineData("skill_up_spy", 10_000u)]
    [InlineData("crossing_swords", 8_000u)]
    public void CunningsClimbEndsAFuryCastOverIt(string key, uint left)
    {
        var (v, vOut, vc) = Player(ClimbMap, key);
        try
        {
            Climb(v, Cunning, 2);
            Climb(v, key, 3, slot: 1);
            Assert.Equal((3, Hp), (v.LuaCrRageTier, vc.Hp));
            Climb(v, Cunning, 1);
            Assert.Equal((6, 0, left), (SpellCastSupport.Rage(v).Amount, v.LuaCrRageTier, vc.Hp));

            RunOut(v, vOut, vc, ClimbMap, Between.Nothing, left);
        }
        finally { _fx.World.LeaveMap(v, ClimbMap); }
    }

    /// <summary>A fury whose run is over but which no beat has settled yet, and Cunning cast in that same beat: the same
    /// answer as a running one. Red with only a running fury settled.</summary>
    [Theory]
    [InlineData("skill_up_spy", 10_000u)]
    [InlineData("spirit_of_war", 8_000u)]
    public void AFuryThatLapsedInTheSameBeatIsSettledToo(string key, uint left)
    {
        var (v, vOut, vc) = Player(BeatMap, key);
        try
        {
            Climb(v, key, 3, slot: 1);
            Lapse(v);
            Climb(v, Cunning, 1);
            Assert.Equal((4, 0, left), (SpellCastSupport.Rage(v).Amount, v.LuaCrRageTier, vc.Hp));

            RunOut(v, vOut, vc, BeatMap, Between.Nothing, left);
        }
        finally { _fx.World.LeaveMap(v, BeatMap); }
    }

    /// <summary>A Cunning that is refused, for its wait or for want of mana, takes nothing over: the fury runs on at its
    /// tier with its armour part, and no price is paid. Green before and after; red with the price taken ahead of the
    /// verb's own checks.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARefusedCunningLeavesTheFuryRunning(bool wait)
    {
        var (v, _, vc) = Player(RefusedMap, "crossing_swords");
        try
        {
            int bare = v.ItemArmor;
            Climb(v, "crossing_swords", 3, slot: 1);
            if (wait) v.WithState(() => v.LuaSetCooldown(Cunning, 60_000)); else vc.Mp = 100;
            FreeSlot(v);
            v.Receive(SpellCastSupport.CastFrame(0));
            Assert.Equal((12, 3, bare + 10, Hp), (SpellCastSupport.Rage(v).Amount, v.LuaCrRageTier, v.ItemArmor, vc.Hp));
        }
        finally { _fx.World.LeaveMap(v, RefusedMap); }
    }

    /// <summary>The other order is as it was: a climbing fury cast over a Cunning takes no vita at its cast and pays its own
    /// price when its own run ends. Green before and after.</summary>
    [Theory]
    [InlineData("skill_up_spy", 10_000u)]
    [InlineData("crossing_swords", 1_000u)]
    [InlineData("chung_ryongs_rage", 1u)]
    public void AFuryCastOverACunningStillPaysAtItsOwnEnd(string key, uint left)
    {
        var (v, vOut, vc) = Player(OrderMap, key);
        try
        {
            Climb(v, Cunning, 1);
            Climb(v, key, 6, slot: 1);
            Assert.Equal((6, Hp), (v.LuaCrRageTier, vc.Hp));
            vOut.Clear();
            Lapse(v);
            for (int beat = 0; beat < 3; beat++) v.RegenTick(0, regenDue: false);
            Assert.Equal((0, left), (v.LuaCrRageTier, vc.Hp));
            Assert.Equal(key == "chung_ryongs_rage" ? new[] { Drained } : Array.Empty<string>(), SpellCastSupport.MiniTexts(vOut));
        }
        finally { _fx.World.LeaveMap(v, OrderMap); }
    }

    // ===== helpers ==============================================================================================

    /// <summary>Do what comes between, then let the Cunning in the slot run out: the vita stays at
    /// <paramref name="left"/>, the mana where it is, and nothing is said.</summary>
    private void RunOut(Session v, RecordingOutbound vOut, Character vc, ushort map, Between between, uint left)
    {
        switch (between)
        {
            case Between.Relog: Relog(v); break;
            case Between.Dispell: Dispell(v, map); break;
            case Between.Climb: vc.Mp = Mana; Climb(v, Cunning, 2); break;
        }
        if (between == Between.Climb) Assert.Equal(6, SpellCastSupport.Rage(v).Amount);
        Assert.True(SpellCastSupport.Rage(v).Amount > 1, "the Cunning is not running");
        Assert.Equal(left, vc.Hp);

        uint mana = vc.Mp;
        vOut.Clear();
        Lapse(v);
        if (between == Between.EndsWhileLoggedOff) Relog(v);
        for (int beat = 0; beat < 3; beat++) v.RegenTick(0, regenDue: false);
        Assert.Empty(SpellCastSupport.MiniTexts(vOut));
        Assert.Equal((left, mana, 1), (vc.Hp, vc.Mp, SpellCastSupport.Rage(v).Amount));
    }

    /// <summary>Put the rage slot's deadline just behind the clock, as the end of its run does.</summary>
    private static void Lapse(Session s) => s.WithState(() => RageUntil.SetValue(s, Environment.TickCount64 - 1));

    /// <summary>What the save would write, loaded back over the live timers, as an arrival does.</summary>
    private static void Relog(Session s) => s.WithState(() => { Capture.Invoke(s, null); Restore.Invoke(s, null); });

    private static void FreeSlot(Session s) =>
        s.WithState(() => { NextActionTick.SetValue(s, 0L); ActionCount.SetValue(s, 0); });

    /// <summary>Cast the spell in <paramref name="slot"/> <paramref name="tiers"/> times, its wait and the action budget
    /// cleared between.</summary>
    private static void Climb(Session s, string key, int tiers, int slot = 0)
    {
        for (int i = 0; i < tiers; i++)
        {
            SpellCastSupport.ClearAether(s, key);
            FreeSlot(s);
            s.Receive(SpellCastSupport.CastFrame(slot));
        }
    }

    /// <summary>A poet's won Dispell on <paramref name="v"/>. The roll loses about three in ten, so a lost one is cast again
    /// by a fresh poet.</summary>
    private void Dispell(Session v, ushort map)
    {
        for (int i = 0; i < 40; i++)
        {
            var (poet, o, _) = Player(map, null, "dispell_poet", will: 255);
            try
            {
                poet.Receive(SpellCastSupport.CastFrame(0, v.PlayerId));
                if (SpellCastSupport.MiniTexts(o).Contains("You cast Dispell.")) return;
            }
            finally { _fx.World.LeaveMap(poet, map); }
        }
        throw new InvalidOperationException("no Dispell won in forty casts");
    }

    /// <summary>A level-99 player holding <paramref name="spell"/> in slot 0 and <paramref name="fury"/>, when one is named,
    /// in slot 1.</summary>
    private (Session session, RecordingOutbound outbound, Character c) Player(ushort map, string? fury, string spell = Cunning,
                                                                              byte will = 3)
    {
        int n = Interlocked.Increment(ref _serial);
        return _fx.PlayerWith($"CunTake{n}", ch =>
        {
            ch.Level = 99;
            ch.MaxHp = Hp; ch.Hp = Hp;
            ch.MaxMp = Mana; ch.Mp = Mana;
            ch.Will = will;
            ch.Ac = 0;
            ch.MapXs = 100; ch.MapYs = 100;
            ch.Spells.Add(Content.SpellByKey(spell)!.Id);
            if (fury is not null) ch.Spells.Add(Content.SpellByKey(fury)!.Id);
        }, map, (ushort)(5 + n % 90), 30);
    }
}
