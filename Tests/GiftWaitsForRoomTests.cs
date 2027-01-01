using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// An NPC that gives one item looks for room before it takes, charges or moves anything on. With no room it says so and
/// nothing has changed, so the player can come back. (RTK drops such a gift at the player's feet, <c>pc_additem</c>;
/// asking for room first is ours.)
///
/// <para>Each conversation is driven by the client's own replies (<c>0x3A</c>) on a thread of its own, as the read loop
/// does, so it resumes inline on that thread. Every menu is answered with its first row, except the guard's quiz.</para>
/// </summary>
[Collection("world")]
public sealed class GiftWaitsForRoomTests
{
    private const string Filler = "frost_sabre";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions WithFields = new() { IncludeFields = true };
    private static int _serial;

    private readonly SessionFixture _fx;

    public GiftWaitsForRoomTests(SessionFixture fx) => _fx = fx;

    public enum Gift
    {
        EngagementRing, Saber, Garb, TutorSword, Potion, SacredWater, PoetWhip, Talisman, ReturnedAcorn, Minnow,
        AreaSaber, AreaGarb, GuardSword,
    }

    /// <summary>
    /// <b>With a full bag nothing changes; with one free slot the gift comes.</b> The same conversation is held twice. The
    /// first time the bag is full: the NPC's last line asks for an emptier pack, and the character (bag, coins,
    /// experience, legends, spells, quests and waits) is what it was. Then one slot is freed, and the gift is in the bag.
    /// </summary>
    [Theory]
    [InlineData(Gift.EngagementRing, "engagement_ring")]
    [InlineData(Gift.Saber, "wooden_saber")]
    [InlineData(Gift.Garb, "spring_garb")]
    [InlineData(Gift.TutorSword, "novice_sword")]
    [InlineData(Gift.Potion, "blue_potion")]
    [InlineData(Gift.SacredWater, PoetWhipQuest.Water)]
    [InlineData(Gift.PoetWhip, PoetWhipQuest.Whip)]
    [InlineData(Gift.Talisman, LeviathanQuest.Talisman)]
    [InlineData(Gift.ReturnedAcorn, DaggerUniformQuest.ReturnedAcorn)]
    [InlineData(Gift.Minnow, "minnow")]
    [InlineData(Gift.AreaSaber, "wooden_saber")]
    [InlineData(Gift.AreaGarb, "spring_garb")]
    [InlineData(Gift.GuardSword, "novice_sword")]
    public void AGiftThatDoesNotFitChangesNothingAndWaits(Gift gift, string key)
    {
        var (s, o, c) = Player(gift);
        try
        {
            FillBag(c);
            OnOwnThread(() =>
            {
                string before = JsonSerializer.Serialize(c, WithFields);
                Hold(gift, s, o);
                Assert.EndsWith("Come back with an emptier pack.", LastText(o).TrimEnd('"'));
                Assert.Equal(before, JsonSerializer.Serialize(c, WithFields));

                c.Inventory.Remove(c.Inventory.Last(i => i.ItemId == Item(Filler).Id));
                // Only one cast in four catches a fish.
                for (int i = 0; i < (gift == Gift.Minnow ? 300 : 1) && Count(c, key) == 0; i++) Hold(gift, s, o);
                Assert.Equal(1, Count(c, key));
                Assert.NotEqual(before, JsonSerializer.Serialize(c, WithFields));
            });
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary><b>At an item's limit the NPC names that, not the bag.</b> There are free slots, but no more of the item may
    /// be carried. Nothing changes, and with one fewer the gift comes.</summary>
    [Theory]
    [InlineData(Gift.Potion, "blue_potion", 50)]
    [InlineData(Gift.Minnow, "minnow", 10)]
    public void AtTheItemsLimitTheNpcSaysSo(Gift gift, string key, int limit)
    {
        var (s, o, c) = Player(gift);
        try
        {
            var held = new InvItem(5, Item(key).Id, limit);
            c.Inventory.Add(held);
            OnOwnThread(() =>
            {
                string before = JsonSerializer.Serialize(c, WithFields);
                Hold(gift, s, o);
                Assert.EndsWith("Come back when you have fewer.", LastText(o));
                Assert.Equal(before, JsonSerializer.Serialize(c, WithFields));

                held.Amount--;
                for (int i = 0; i < (gift == Gift.Minnow ? 300 : 1) && Count(c, key) < limit; i++) Hold(gift, s, o);
                Assert.Equal(limit, Count(c, key));
            });
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    public enum OldArmor { WornAndAScuffedOneCarried, Worn, Carried }

    /// <summary><b>An armor chain's last step asks for a slot unless the old armor it takes leaves one.</b> The bag is full.
    /// The whole armor that is worn is the one taken, and a scuffed one in the bag stays where it is, so neither makes
    /// room: nothing is taken and the chain stays open. A whole one in the bag does make room.</summary>
    [Theory]
    [InlineData(OldArmor.WornAndAScuffedOneCarried, false)]
    [InlineData(OldArmor.Worn, false)]
    [InlineData(OldArmor.Carried, true)]
    public void TheNewArmorNeedsTheSlotOfTheOldOne(OldArmor old, bool fits)
    {
        var (s, o, c) = LastMoonStep(old);
        try
        {
            FillBag(c);
            OnOwnThread(() =>
            {
                string before = Progress(c);
                TalkOfTheMoon(s);
                AnswerToTheEnd(s, o);
                if (fits) return;
                Assert.StartsWith("Make room in your pack first.", LastText(o));
                Assert.Equal(before, Progress(c));

                c.Inventory.Remove(c.Inventory.Last(i => i.ItemId == Item(Filler).Id));
                TalkOfTheMoon(s);
                AnswerToTheEnd(s, o);
            });
            Assert.Equal("It is yours.", LastText(o));
            Assert.Equal(1, Count(c, "moon_waistcoat"));
            Assert.Contains(c.Legends, l => l.Name == ArmorQuest.MoonLegend);
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary><b>Room is looked for again after the last question.</b> The one free slot is filled while it is open:
    /// nothing is taken, and the chain stays open.</summary>
    [Fact]
    public void ABagFilledDuringTheLastQuestionKeepsTheChainOpen()
    {
        var (s, o, c) = LastMoonStep(OldArmor.Worn);
        try
        {
            FillBag(c, free: 1);
            OnOwnThread(() =>
            {
                TalkOfTheMoon(s);
                while (!LastText(o).StartsWith("You want to wear this armor?", StringComparison.Ordinal)) s.Receive(Next());
                FillBag(c);
                string before = Progress(c);
                s.Receive(MenuPick(1));
                Assert.StartsWith("Make room in your pack first.", LastText(o));
                Assert.Equal(before, Progress(c));
                AnswerToTheEnd(s, o);
            });
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary><b>A hand-in whose last one leaves its slot makes the room itself.</b> The bag is full, and the one mica
    /// or Stardrop that is handed in frees the slot the gift takes.</summary>
    [Theory]
    [InlineData(Gift.Potion, "mica", "blue_potion")]
    [InlineData(Gift.ReturnedAcorn, DaggerUniformQuest.Stardrop, DaggerUniformQuest.ReturnedAcorn)]
    public void TheLastOfAHandInFreesTheSlot(Gift gift, string handedIn, string key)
    {
        var (s, o, c) = Player(gift);
        try
        {
            c.Inventory.Single(i => i.ItemId == Item(handedIn).Id).Amount = 1;
            FillBag(c);
            OnOwnThread(() => Hold(gift, s, o));
            Assert.Equal((0, 1), (Count(c, handedIn), Count(c, key)));
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary><b>Closing the box while Staff still speaks of the water starts no wait.</b> The day's wait begins when
    /// the water is handed over.</summary>
    [Fact]
    public void TheWaitForTheWaterStartsWithTheWater()
    {
        var (s, o, c) = Player(Gift.SacredWater);
        try
        {
            OnOwnThread(() =>
            {
                Start(Gift.SacredWater, s);
                while (!LastText(o).StartsWith("You need to take this sacred water", StringComparison.Ordinal)) s.Receive(Next());
                Assert.Equal(0, QuestState.Over(c, PoetWhipQuest.Key).Get(PoetWhipQuest.WaterTimer));
                s.Receive(Next());
                Assert.Equal(1, Count(c, PoetWhipQuest.Water));
                Assert.True(QuestState.Over(c, PoetWhipQuest.Key).Get(PoetWhipQuest.WaterTimer) > 0);
            });
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary><b>A path's first gear needs three slots.</b> With two free the trainer asks for room: no path, no gold,
    /// no gear. With three the weapon, the armor and the helm are in the bag, and what does not fit of the food lies at
    /// the player's feet.</summary>
    [Theory]
    [InlineData(36, "Warrior", "sword_of_power", "jade_scale_mail", "bears_liver", 25)]
    [InlineData(37, "Rogue", "swift_dagger", "merchant_waistcoat", "bears_liver", 26)]
    [InlineData(35, "Mage", "staff_of_power", "summer_garb", "herb_pipe", 4)]
    [InlineData(38, "Poet", "staff_of_defense", "summer_robes", "herb_pipe", 4)]
    public void AStartingKitWaitsForThreeFreeSlots(int trainer, string path, string weapon, string armor, string food, int meals)
    {
        ushort map = SessionFixture.FreshMap();
        var (s, o, c) = _fx.PlayerWith($"Kit{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.MapXs = ch.MapYs = 30;
            ch.Sex = 0;
            ch.ClassName = "Peasant";
            ch.Level = 5;
        }, map);
        try
        {
            FillBag(c, free: 2);
            OnOwnThread(() =>
            {
                string before = JsonSerializer.Serialize(c, WithFields);
                Become();
                Assert.EndsWith("Come back with room for three things in your pack.", LastText(o));
                Assert.Equal(before, JsonSerializer.Serialize(c, WithFields));

                c.Inventory.RemoveAt(c.Inventory.Count - 1);
                Become();
            });
            Assert.Equal((path, 500u), (c.ClassName, c.Coins));
            Assert.Equal((1, 1, 1), (Count(c, weapon), Count(c, armor), Count(c, "merchant_helm")));
            var rest = Assert.Single(_fx.World.ItemsOn(map));
            Assert.Equal((Item(food).Id, meals), (rest.ItemId, rest.Amount));
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }

        void Become()
        {
            var npc = Talk(s, trainer);
            var ability = new[] { ClassTrainerAbility.Warrior, ClassTrainerAbility.Rogue, ClassTrainerAbility.Mage, ClassTrainerAbility.Poet }
                .SelectMany(a => a.Entries(npc)).Single(e => e.Item1 == $"Become a {path}");
            s.WithState(() => _ = ability.Item2(npc));
            AnswerToTheEnd(s, o);
        }
    }

    /// <summary><b>The question answers as the gift does.</b> Whatever the bag holds, <c>HasRoomFor</c> is true exactly
    /// when the gift then lands in it.</summary>
    [Theory]
    [InlineData("blue_potion", 0, 1, true)]       // a free slot
    [InlineData("blue_potion", 0, 0, false)]      // none
    [InlineData("blue_potion", 49, 0, true)]      // none, but a stack with room
    [InlineData("blue_potion", 50, 5, false)]     // slots, but the limit is reached
    [InlineData("pebble", 20, 0, false)]          // none, and the stack is full
    [InlineData("pebble", 20, 1, true)]           // the stack is full, and a second may start
    [InlineData("engagement_ring", 1, 0, false)]  // does not stack
    [InlineData("engagement_ring", 1, 1, true)]
    public void TheQuestionAnswersAsTheGiftDoes(string key, int held, int free, bool fits)
    {
        var (s, _, c) = _fx.PlayerWith($"Room{Interlocked.Increment(ref _serial)}", ch =>
        {
            if (held > 0) ch.Inventory.Add(new InvItem(0, Item(key).Id, held));
        }, SessionFixture.FreshMap());
        try
        {
            FillBag(c, free);
            s.WithState(() =>
            {
                Assert.Equal(fits, s.HasRoomFor(key));
                Assert.Equal(fits, s.GiveRewardItem(key, 1));
            });
            Assert.Equal(held + (fits ? 1 : 0), Count(c, key));
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary><b>A fox with no room to fill asks no riddle.</b> With a full bag he says so: no riddle, so no wrong answer
    /// either, and no charm. If the bag fills while the riddle is up, a right answer brings a line of its own and not
    /// "Craftily done!". With a free slot the right answer brings the charm.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    public void AFoxPlaysOnlyForACharmThatFits(int free, bool fills)
    {
        var (s, o, c) = _fx.PlayerWith($"Fox{Interlocked.Increment(ref _serial)}", ch => ch.MapXs = ch.MapYs = 30, SessionFixture.FreshMap());
        try
        {
            FillBag(c, free);
            bool riddle = free > 0, charm = free > 0 && !fills;
            OnOwnThread(() =>
            {
                s.WithState(s.MeetFoxSpirit);
                if (riddle)
                {
                    string answer = FoxSpirit.Riddles.Single(r => r.Question == LastText(o)).Answer;
                    if (fills) FillBag(c);
                    s.Receive(Typed(answer));
                }
                if (!charm) Assert.Equal(riddle ? FoxSpirit.NoRoomAfterAll : FoxSpirit.NoRoom, LastText(o));
                AnswerToTheEnd(s, o);
            });
            Assert.Equal(charm ? 1 : 0, Count(c, FoxSpirit.Charm));
            Assert.Equal(charm, o.BodiesOf(ServerOp.MiniText).Any(b => Encoding.ASCII.GetString(b).Contains(FoxSpirit.Success)));
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary><b>One charm a player.</b> One that comes into the bag while the riddle is up is the only one, as in
    /// RTK.</summary>
    [Fact]
    public void ACharmThatCameDuringTheRiddleIsTheOnlyOne()
    {
        var (s, o, c) = _fx.PlayerWith($"Fox{Interlocked.Increment(ref _serial)}", ch => ch.MapXs = ch.MapYs = 30, SessionFixture.FreshMap());
        try
        {
            OnOwnThread(() =>
            {
                s.WithState(s.MeetFoxSpirit);
                string answer = FoxSpirit.Riddles.Single(r => r.Question == LastText(o)).Answer;
                c.Inventory.Add(new InvItem(0, Item(FoxSpirit.Charm).Id, 1));
                s.Receive(Typed(answer));
                AnswerToTheEnd(s, o);
            });
            Assert.Equal(1, Count(c, FoxSpirit.Charm));
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary><b>A wedding waits for no bag.</b> Both are married, and the keepsake of the one whose bag is full lies at
    /// that player's feet.</summary>
    [Fact]
    public void AKeepsakeThatDoesNotFitLiesAtTheirFeet()
    {
        ushort map = SessionFixture.FreshMap();
        int n = Interlocked.Increment(ref _serial);
        var (fiance, _, f) = _fx.PlayerWith($"Groom{n}", ch => ch.MapXs = ch.MapYs = 30, map, 10, 10);
        var (bride, _, b) = _fx.PlayerWith($"Bride{n}", ch => ch.MapXs = ch.MapYs = 30, map, 14, 12);
        try
        {
            foreach (var (self, other, proposee) in new[] { (bride, fiance, true), (fiance, bride, false) })
                self.WithState(() =>
                {
                    self.AddLegend($"Engaged to {other.CharName}", "engaged", 6, 1);
                    self.SetEngaged(other.CharName, proposee, 0);
                });
            FillBag(b);
            OnOwnThread(() =>
            {
                bride.WithState(() => _ = bride.RunMarriageCeremony());
                fiance.Receive(MenuPick(1));
            });
            Assert.Equal((f.Name, b.Name), (b.Spouse, f.Spouse));
            Assert.Equal((0, 1), (Count(b, "love"), Count(f, "love")));
            var keepsake = Assert.Single(_fx.World.ItemsOn(map));
            Assert.Equal((Item("love").Id, 1, b.X, b.Y), (keepsake.ItemId, keepsake.Amount, keepsake.X, keepsake.Y));
        }
        finally
        {
            _fx.World.LeaveMap(bride, bride.CharMap);
            _fx.World.LeaveMap(fiance, fiance.CharMap);
        }
    }

    /// <summary><b>The Woodland area's first gear comes once.</b> The player takes it, closes the next box and clicks
    /// again: the quest has moved on, and there is no second one.</summary>
    [Theory]
    [InlineData(Gift.AreaSaber, "wooden_saber", 1)]
    [InlineData(Gift.AreaGarb, "spring_garb", 3)]
    public void TheFirstGearComesOnce(Gift gift, string key, int stage)
    {
        var (s, o, c) = Player(gift);
        try
        {
            OnOwnThread(() =>
            {
                Start(gift, s);
                for (int i = 0; i < 20 && Count(c, key) == 0; i++) s.Receive(Next());
                Assert.True(s.DialogBusy);          // the gift's own page is up, and the player closes it
                Hold(gift, s, o);
            });
            Assert.Equal((1, stage), (Count(c, key), QuestState.Over(c, QuestState.Registry).Get("newbie_area_quest")));
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    // ---- harness ----------------------------------------------------------------------------------------------------

    /// <summary>A player for whom <paramref name="gift"/> is due, with what is handed in for it and nothing else.</summary>
    private (Session S, RecordingOutbound O, Character C) Player(Gift gift) =>
        _fx.PlayerWith($"Gift{Interlocked.Increment(ref _serial)}", c =>
        {
            c.MapXs = c.MapYs = 30;
            c.Sex = 0;
            c.Level = (byte)(gift is Gift.TutorSword or Gift.Potion ? 4 : 60);   // from 5 the tutor speaks of paths first
            c.ClassName = gift switch { Gift.SacredWater or Gift.PoetWhip => "Poet", Gift.ReturnedAcorn => "Rogue", _ => "Peasant" };
            QuestState Of(string quest) => QuestState.Over(c, quest);
            switch (gift)
            {
                case Gift.EngagementRing: c.Coins = 10_000; break;
                case Gift.Garb: Of(NoviceQuest.Key).SetStage(2); break;
                case Gift.TutorSword: Of(NoviceQuest.Key).SetStage(NoviceQuest.Done); Of(TutorialQuest.Key).SetStage(8); break;
                case Gift.Potion:
                    Of(NoviceQuest.Key).SetStage(NoviceQuest.Done);
                    Of(TutorialQuest.Key).SetStage(9);
                    c.Inventory.Add(new InvItem(0, Item("mica").Id, 2));
                    break;
                case Gift.SacredWater: Of(PoetWhipQuest.Key).SetStage(PoetWhipQuest.StageWater); break;
                case Gift.PoetWhip:
                    Of(PoetWhipQuest.Key).SetStage(PoetWhipQuest.StageWater);
                    Of(PoetWhipQuest.Key).Set(PoetWhipQuest.Infected, 1);
                    break;
                case Gift.ReturnedAcorn:
                    Of(DaggerUniformQuest.Key).SetStage(DaggerUniformQuest.Stage.CrowSpoke);
                    c.Inventory.Add(new InvItem(0, Item(DaggerUniformQuest.Stardrop).Id, 2));
                    break;
                case Gift.AreaGarb: Of(QuestState.Registry).Set("newbie_area_quest", 2); break;
                case Gift.GuardSword: Of(QuestState.Registry).Set("newbie_area_quest", 8); break;
            }
        }, SessionFixture.FreshMap());

    /// <summary>A Rogue for whom only the last step of the Moon armor is left.</summary>
    private (Session S, RecordingOutbound O, Character C) LastMoonStep(OldArmor old) =>
        _fx.PlayerWith($"Moon{Interlocked.Increment(ref _serial)}", c =>
        {
            c.MapXs = c.MapYs = 30;
            c.Sex = 0;
            c.ClassName = "Rogue";
            c.Level = 99;
            c.Karma = 90;
            c.Grace = 90;
            c.Legends.Add(new Legend(0, 0, "Mastered the stars", ArmorQuest.StarLegend));
            var chain = Moon;
            QuestState.Over(c, chain.StageKey).SetStage(chain.Steps.Length - 1);
            var def = Item("star_waistcoat");
            if (old == OldArmor.Carried) c.Inventory.Add(new InvItem(0, def.Id, 1, def.Durability));
            else c.Equipment.Add(new InvItem((byte)def.EquipSlot, def.Id, 1, def.Durability));
            if (old == OldArmor.WornAndAScuffedOneCarried) c.Inventory.Add(new InvItem(0, def.Id, 1, (ushort)(def.Durability - 1)));
        }, SessionFixture.FreshMap());

    private static ArmorChain Moon => ArmorQuest.Chains[(2, "moon")];

    /// <summary>What the last step takes, gives and closes.</summary>
    private static string Progress(Character c) => JsonSerializer.Serialize(
        new { c.Inventory, c.Equipment, c.Coins, c.Might, c.Grace, c.Will, c.Karma, c.Legends, Stage = QuestState.Over(c, Moon.StageKey).Stage }, WithFields);

    private void TalkOfTheMoon(Session s) => s.WithState(() => _ = ArmorQuestAbility.Instance.OnSay(Talk(s, 37), "moon"));

    /// <summary>The whole conversation, from the click to its last box.</summary>
    private void Hold(Gift gift, Session s, RecordingOutbound o)
    {
        // The tutor's sword belongs to the time before the newbie area opened. This thread alone reads that calendar.
        var era = gift == Gift.TutorSword
            ? EraCalendar.PrepareReload(20000901, Csv.Open("EraFeatures.csv", Path.Combine(RepoPaths.GameDataDir(), "EraFeatures.csv")))
            : null;
        try
        {
            Start(gift, s);
            AnswerToTheEnd(s, o);
        }
        finally { if (era is not null) EraCalendar.EndReload(era); }
    }

    private void Start(Gift gift, Session s)
    {
        var (npcId, talk) = gift switch
        {
            Gift.EngagementRing => (75, Entry(ChapelAbility.Instance, "Buy Engagement Ring")),
            Gift.Saber or Gift.Garb => (20, NoviceQuest.Run),
            Gift.TutorSword or Gift.Potion => (20, c => TutorialQuest.Def.Talk(c)),
            Gift.SacredWater or Gift.PoetWhip => (137, Entry(PoetWhipQuestAbility.Instance, "Welcome Stranger")),
            Gift.Talisman => (84, Entry(AncientLeviathanAbility.Instance, "Speak")),
            Gift.ReturnedAcorn => (DaggerUniformQuest.CrowNpcId, Entry(DaggerUniformAbility.Instance, "Approach the crow")),
            Gift.Minnow => (23, c => FishAbility.Instance.OnSay(c, "fish")),
            Gift.AreaSaber => (393, c => NpcScript.RunAsync(c, "WoodlandSmithNpc")),
            Gift.AreaGarb => (394, c => NpcScript.RunAsync(c, "WoodlandArmorerNpc")),
            Gift.GuardSword => (7, (Func<NpcContext, Task>)(c => NpcScript.RunAsync(c, "WoodlandGuardNpc"))),
            _ => throw new ArgumentOutOfRangeException(nameof(gift)),
        };
        s.WithState(() => _ = talk(Talk(s, npcId)));

        static Func<NpcContext, Task> Entry(INpcAbility ability, string label) =>
            c => ability.Entries(c).Single(e => e.Item1 == label).Item2(c);
    }

    private static void AnswerToTheEnd(Session s, RecordingOutbound o)
    {
        for (int i = 0; i < 60 && s.DialogBusy; i++)
        {
            bool menu = o.BodiesOf(ServerOp.NpcDialog).Last()[0] == 0x02;
            // The quiz: "Is there a justice system within Nexus?" is its one Yes.
            string text = LastText(o);
            bool no = text.StartsWith("Are you allowed to", StringComparison.Ordinal) || text.StartsWith("Can you use new", StringComparison.Ordinal);
            s.Receive(menu ? MenuPick((byte)(no ? 2 : 1)) : Next());
        }
        Assert.False(s.DialogBusy, $"the dialog is still open: {LastText(o)}");
    }

    /// <summary>Every slot but <paramref name="free"/> holds something; what is there already stays.</summary>
    private static void FillBag(Character c, int free = 0)
    {
        for (int i = 0; i < c.MaxInv && c.Inventory.Count < c.MaxInv - free; i++)
            if (c.Inventory.All(it => it.Slot != i)) c.Inventory.Add(new InvItem((byte)i, Item(Filler).Id, 1));
    }

    private NpcContext Talk(Session s, int npcId)
    {
        var def = Content.NpcById(npcId) ?? throw new InvalidOperationException($"no NPC {npcId}");
        var mob = _fx.World.NpcsNear(def.Map, def.X, def.Y, 0).FirstOrDefault(m => m.NpcDefId == npcId);
        Assert.True(mob is not null, $"NPC {npcId} ({def.Name}) is not placed in the world");
        return new NpcContext(s, mob!, def);
    }

    private static ItemDef Item(string key) => Content.ItemByKey(key) ?? throw new InvalidOperationException($"no item '{key}'");
    private static int Count(Character c, string key) => c.Inventory.Where(i => i.ItemId == Item(key).Id).Sum(i => i.Amount);

    private static void OnOwnThread(Action body)
    {
        Exception? fault = null;
        var t = new Thread(() => fault = Record.Exception(body)) { IsBackground = true };
        t.Start();
        Assert.True(t.Join(Bound), "the fact's thread never finished");
        if (fault is not null) ExceptionDispatchInfo.Capture(fault).Throw();
    }

    /// <summary>The message or prompt of the last NPC box (<c>0x30</c>): u16BE length at [21], ASCII from [23].</summary>
    private static string LastText(RecordingOutbound o)
    {
        var b = o.BodiesOf(ServerOp.NpcDialog).Last();
        return Encoding.ASCII.GetString(b, 23, Math.Min((b[21] << 8) | b[22], b.Length - 23));
    }

    /// <summary>The text box's next arrow (<c>0x3A</c>): kind 1, step 2 at [8].</summary>
    private static byte[] Next()
    {
        var body = new byte[10];
        body[0] = 0x01;
        body[8] = 0x02;
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }

    /// <summary>A submitted input box (<c>0x3A</c>): kind 4, step 2 at [8], the length at [10], the text from [11].</summary>
    private static byte[] Typed(string text)
    {
        var body = new byte[11 + text.Length];
        body[0] = 0x04;
        body[8] = 0x02;
        body[10] = (byte)text.Length;
        Encoding.ASCII.GetBytes(text, 0, text.Length, body, 11);
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }

    /// <summary>A menu pick (<c>0x3A</c>): kind 2, step 2, then 01 and the 1-based row at [10].</summary>
    private static byte[] MenuPick(byte row)
    {
        var body = new byte[12];
        body[0] = 0x02;
        body[8] = 0x02;
        body[9] = 0x01;
        body[10] = row;
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }
}
