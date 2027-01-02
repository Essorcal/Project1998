using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// Three things a player gets, or is told, in full: Gan, Lan and Saeroun trade (each had stock and no shop), a broken
/// node pays its whole roll whatever the bag has room for, and a spoken withdrawal that comes out in part says why.
/// None of the three would fail loudly: a keeper without a shop just stands there, and lost ore is not missed.
/// </summary>
[Collection("world")]
public sealed class ShopsAndGatheringTests
{
    private const int Gan = 106, Lan = 233, Saeroun = 320, Quentor = 337, Baegi = 24, Pitch = 69;
    private const int Walsuk = 52;          // an inn keeper (InnNpc: shop and bank), map 2
    private const ushort CX = 10, CY = 10;
    private const string BagFull = "You can't have more.";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static int _serial;

    private readonly SessionFixture _fx;

    public ShopsAndGatheringTests(SessionFixture fx) => _fx = fx;

    // ---- the keepers ------------------------------------------------------------------------------------------------

    /// <summary>What each sells, and for how much: RTK's <c>buyItems</c> lists (<c>NPCs/kaming/gan.lua</c>,
    /// <c>NPCs/Common/ring_shop.lua</c>, <c>NPCs/nagnang/saeroun.lua</c>). Saeroun's script also holds a list of 21 that it
    /// never returns; the seven bandannas only that list has are not for sale.</summary>
    private static (string Name, int Price)[] GoodsOf(int keeper) => keeper switch
    {
        Gan => new[] { ("Long spear", 400), ("Short bow", 4_000) },
        Lan => new[] { ("Black ring", 2_200), ("Blue ring", 100), ("Exorcist ring", 5_000), ("Purple ring", 2_000), ("Red ring", 1_200) },
        Saeroun => new[]
        {
            "Black bandanna", "Black headband", "Blue headband", "Blue necklace", "Brown bandanna", "Green bandanna", "Green headband",
            "Little red mantle", "Pink bandanna", "Pink headband", "Purple bandanna", "Red headband", "White bandanna", "White headband",
        }.Select(n => (n, 5_000)).ToArray(),
        _ => throw new ArgumentOutOfRangeException(nameof(keeper)),
    };

    /// <summary>A click opens Buy and Sell. Buy shows the keeper's goods at their prices and takes the coins for one; Sell
    /// shows what of the player's the keeper takes, and nothing else, and pays half.</summary>
    [Theory]
    [InlineData(Gan)]
    [InlineData(Lan)]
    [InlineData(Saeroun)]
    public void AClickOnAKeeperBuysAndSells(int keeper)
    {
        var (name, price) = GoodsOf(keeper)[0];
        var (s, o, c, npc) = At(keeper, coins: 10_000);
        try
        {
            OnOwnThread(() =>
            {
                s.Receive(Click(npc));
                Assert.Equal(new[] { "Buy", "Sell" }, LastMenu(o));
                s.Receive(MenuPick(1));
                Assert.Equal(GoodsOf(keeper), BuyRows(o).OrderBy(r => r.Name, StringComparer.Ordinal));
                s.Receive(BuyPick(name));
                Assert.Equal((10_000u - (uint)price, 1), (c.Coins, Count(c, name)));

                // No keeper of the three takes an acorn, which a butcher does. It lies in the slot after the goods.
                c.Inventory.Add(new InvItem(1, ItemOf("acorn").Id, 1));
                s.Receive(Click(npc));
                s.Receive(MenuPick(2));
                Assert.Equal(new byte[] { 1 }, SellSlots(o));          // the one just bought, in the first slot
                s.Receive(SellPick(0));
                s.Receive(MenuPick(1));                                 // Yes
                Assert.Equal((10_000u - (uint)(price / 2), 0), (c.Coins, Count(c, name)));
            });
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary>The spoken shop commands do the same.</summary>
    [Theory]
    [InlineData(Gan)]
    [InlineData(Lan)]
    [InlineData(Saeroun)]
    public void AKeeperBuysAndSellsBySpeech(int keeper)
    {
        var (name, price) = GoodsOf(keeper)[0];
        string called = Content.NpcById(keeper)!.Name;
        var (s, o, c, _) = At(keeper, coins: 10_000);
        try
        {
            OnOwnThread(() =>
            {
                s.Receive(Say($"i buy {name.ToLowerInvariant()}"));
                AssertSaid(o, $"{called}: I sold {name} for {price} coins.");
                Assert.Equal((10_000u - (uint)price, 1), (c.Coins, Count(c, name)));
                s.Receive(Say($"buy my {name.ToLowerInvariant()}"));
                AssertSaid(o, $"{called}: I bought {name} for {price / 2} coins.");
                Assert.Equal((10_000u - (uint)(price / 2), 0), (c.Coins, Count(c, name)));
            });
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary>Saeroun does not sell the seven bandannas of the list RTK never returns.</summary>
    [Theory]
    [InlineData("Teal bandanna")]
    [InlineData("Navy bandanna")]
    [InlineData("Dark purple bandanna")]
    [InlineData("Orange bandanna")]
    [InlineData("Baby blue bandanna")]
    [InlineData("Lava bandanna")]
    [InlineData("Star bandanna")]
    public void SaerounDoesNotSellTheOtherSeven(string name)
    {
        var (s, o, c, _) = At(Saeroun, coins: 10_000);
        try
        {
            OnOwnThread(() => s.Receive(Say($"i buy {name.ToLowerInvariant()}")));
            AssertSaid(o, $"Saeroun: I do not sell {name} here, please check elsewhere.");
            Assert.Equal((10_000u, 0), (c.Coins, c.Inventory.Count));
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary>The three ring shops buy the worked ambers, as RTK's do (<c>NPCs/Common/ring_shop.lua</c>, which joins
    /// their keys from parts), each for half its price.</summary>
    [Theory]
    [InlineData(Lan)]
    [InlineData(Baegi)]
    [InlineData(Pitch)]
    public void ARingShopBuysTheWorkedAmbers(int keeper)
    {
        (string Name, int Pays)[] ambers =
        {
            ("Tarnished amber", 120), ("Tarnished dk amber", 200), ("Tarnished yw amber", 500), ("Tarnished wt amber", 400),
            ("Crafted amber", 400), ("Crafted dk amber", 800), ("Crafted yw amber", 1_750), ("Crafted wt amber", 1_200),
            ("Well cftd amber", 800), ("Well cftd dk amber", 2_000), ("Well cftd yw amber", 5_000), ("Well cftd wt amber", 5_000),
        };
        string called = Content.NpcById(keeper)!.Name;
        var (s, o, c, _) = At(keeper, configure: ch =>
        {
            foreach (var (name, _) in ambers)
                ch.Inventory.Add(new InvItem((byte)ch.Inventory.Count, Content.Items.Single(i => i.Name == name).Id, 1));
        });
        try
        {
            OnOwnThread(() =>
            {
                uint coins = 0;
                foreach (var (name, pays) in ambers)
                {
                    Assert.Equal(1, Count(c, name));
                    o.Clear();
                    s.Receive(Say($"buy my {name.ToLowerInvariant()}"));
                    AssertSaid(o, $"{called}: I bought {name} for {pays} coins.");
                    Assert.Equal((coins += (uint)pays, 0), (c.Coins, Count(c, name)));
                }
            });
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary>Quentor shares Gan's identifier and stock, and was not opened with him: he has no Buy and no Sell.</summary>
    [Fact]
    public void QuentorStillDoesNotTrade()
    {
        var def = Content.NpcById(Quentor)!;
        Assert.Equal("GanNpc", def.Key);
        Assert.DoesNotContain(NpcScripts.For(def), a => a is ShopAbility);
    }

    /// <summary>No keeper sells a thing for less than any keeper pays for it. A price belongs to the item, not to the
    /// keeper, so one look at each good that is for sale anywhere answers for every pair of keepers.</summary>
    [Fact]
    public void NothingIsBoughtLowAndSoldHigh()
    {
        var goods = Content.ShopStock.Values.SelectMany(k => k)
            .Concat(Content.ShopCatalogues.Values.SelectMany(cats => cats.SelectMany(c => c.Keys)))
            .Distinct().Select(Content.ItemByKey).OfType<ItemDef>().ToList();
        Assert.True(goods.Count > 200, $"only {goods.Count} goods are for sale anywhere, so this would prove little");
        Assert.Empty(goods.Where(d => d.SellPrice > d.BuyPrice).Select(d => $"{d.Key}: sold for {d.BuyPrice}, bought for {d.SellPrice}"));
    }

    // ---- a broken node ----------------------------------------------------------------------------------------------

    /// <summary>How much of a yield the bag can take.</summary>
    public enum Bag
    {
        /// <summary>All of it.</summary>
        Room,

        /// <summary>One more of each thing the node gives, whose limits are one stack; the other slots are free.</summary>
        OneMoreToTheLimit,

        /// <summary>As <see cref="OneMoreToTheLimit"/>, and no other slot is free.</summary>
        OneMoreInAFullBag,

        /// <summary>None: every slot holds something else.</summary>
        Full,
    }

    /// <summary>
    /// <b>A broken node pays its whole roll.</b> The same rolls are paid to an empty bag and to the bag under test, and
    /// what reaches the second player, in the bag and at their feet together, is what reached the first. Each item lies
    /// in one pile. The player reads the bag's own line once for each item that did not fit, and then the node's line,
    /// as in RTK; with room, only the node's line.
    /// </summary>
    [Theory]
    [InlineData("ore", Bag.Room)]
    [InlineData("ore", Bag.OneMoreInAFullBag)]
    [InlineData("ore", Bag.OneMoreToTheLimit)]
    [InlineData("ore", Bag.Full)]
    [InlineData("very_tall_wheat", Bag.Room)]
    [InlineData("very_tall_wheat", Bag.OneMoreInAFullBag)]
    [InlineData("very_tall_wheat", Bag.OneMoreToTheLimit)]
    [InlineData("very_tall_wheat", Bag.Full)]
    [InlineData("ginko_tree", Bag.Room)]
    [InlineData("ginko_tree", Bag.Full)]
    public void ABrokenNodePaysItsWholeRoll(string node, Bag bag)
    {
        var def = Content.HarvestNodes[node];
        int dropped = 0, most = 0;
        for (int seed = 1; seed <= 20; seed++)
        {
            var paid = Harvest(def, Bag.Room, seed);
            Assert.Empty(paid.Ground);
            Assert.InRange(paid.Gained.Values.Sum(), 1, 2 + def.Rolls);

            var got = Harvest(def, bag, seed);
            var all = got.Gained.ToDictionary(g => g.Key, g => g.Value);
            foreach (var g in got.Ground)
            {
                Assert.Equal((CX, CY), (g.X, g.Y));
                all[g.ItemId] = all.GetValueOrDefault(g.ItemId) + g.Amount;
            }
            Assert.Equal(paid.Gained.OrderBy(g => g.Key), all.OrderBy(g => g.Key));
            Assert.Equal(got.Ground.Length, got.Ground.Select(g => g.ItemId).Distinct().Count());

            var fits = paid.Gained.ToDictionary(g => g.Key, g => bag switch { Bag.Room => g.Value, Bag.Full => 0, _ => 1 });
            Assert.Equal(fits.Where(f => f.Value > 0).OrderBy(f => f.Key), got.Gained.OrderBy(g => g.Key));

            string Why(GroundItem g) => bag == Bag.Full ? BagFull
                : $"{Content.ItemById(g.ItemId)!.Name}, You can't have more than {Content.ItemById(g.ItemId)!.CarryCap}.";
            Assert.Equal(got.Ground.Select(Why).Append(def.Message), got.Lines);

            dropped += got.Ground.Sum(g => g.Amount);
            most = Math.Max(most, got.Ground.Sum(g => g.Amount));
        }
        if (bag == Bag.Room) Assert.Equal(0, dropped);
        else Assert.True(most > 1, "no seed left more than one over, so losing the rest would not have shown");
    }

    /// <summary>
    /// <b>The swing that breaks a node, with a full bag, on both clients.</b> The player drops the sickle beside the
    /// wheat, as the client sends it. The sickle stays in the bag, the yield lies at their feet, and each pile is drawn
    /// for them once.
    /// </summary>
    [Theory]
    [InlineData(2005)]
    [InlineData(2006)]
    public void ASwingWithAFullBagLeavesTheYieldAtYourFeet(int port)
    {
        ushort map = SessionFixture.FreshMap();
        var (s, o, c) = _fx.PlayerWith($"Reaper{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.MapXs = ch.MapYs = 30;
            ch.Inventory.Add(new InvItem(0, ItemOf("basic_sickle").Id, 1));
            FillFrom(ch, 1);
        }, map, CX, CY, port);
        try
        {
            _fx.World.AddMob(map, new Mob(_fx.World.AllocateMobId(), 1, CX, CY - 1, "Wheat", 1) { Key = "very_tall_wheat" });
            o.Clear();
            s.Receive(SessionFixture.Frame(ClientOp.DropItem, new byte[] { 1, 0, 0 }));

            Assert.Equal((c.MaxInv, 1), (c.Inventory.Count, Count(c, "Basic sickle")));
            var ground = _fx.World.ItemsOn(map);
            Assert.Contains(ground, g => g.ItemId == ItemOf("wheat").Id);
            Assert.All(ground, g => Assert.Equal((CX, CY), (g.X, g.Y)));
            Assert.All(ground, g => Assert.Single(Drawn(o), id => id == g.Id));
            Assert.Equal("You have gathered some Wheat.", SpellCastSupport.MiniTexts(o)[^1]);
        }
        finally { _fx.World.LeaveMap(s, map); }
    }

    /// <summary>What is in the bag when the axe is dropped at a tree.</summary>
    public enum Axe
    {
        /// <summary>The most Ginko wood allowed, and free slots.</summary>
        WoodAtItsLimit,

        /// <summary>The most Ginko wood allowed, and no free slot.</summary>
        WoodAtItsLimitInAFullBag,

        /// <summary>No Ginko wood and no free slot.</summary>
        FullBag,

        /// <summary>No free slot, and one more Ginko wood fits with what is there.</summary>
        OneMoreInAFullBag,

        /// <summary>A free slot.</summary>
        Room,
    }

    /// <summary>
    /// <b>A tree is not swung at with no room for its wood, and the refusal costs nothing.</b> The player drops the axe
    /// beside the tree, as the client sends it. They read one line, the limit's first as in RTK, even at a tree somebody
    /// else is cutting. The axe stays in the bag, the tree is not hit and not claimed, and there is no swing to see. With
    /// room for one the swing lands.
    /// </summary>
    [Theory]
    [InlineData(Axe.WoodAtItsLimit, "axe", 2005, "Ginko wood, You can't have more than 100.")]
    [InlineData(Axe.WoodAtItsLimit, "hunangs_axe", 2006, "Ginko wood, You can't have more than 100.")]
    [InlineData(Axe.WoodAtItsLimitInAFullBag, "axe", 2005, "Ginko wood, You can't have more than 100.")]
    [InlineData(Axe.FullBag, "axe", 2005, "Your bags are full.")]
    [InlineData(Axe.FullBag, "hunangs_axe", 2006, "Your bags are full.")]
    [InlineData(Axe.OneMoreInAFullBag, "axe", 2005, null)]
    [InlineData(Axe.Room, "axe", 2006, null)]
    public void ATreeIsNotSwungAtWithNoRoomForItsWood(Axe bag, string axe, int port, string? refusal)
    {
        ushort map = SessionFixture.FreshMap();
        var wood = ItemOf("ginko_wood");
        var (s, o, c) = _fx.PlayerWith($"Cutter{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.MapXs = ch.MapYs = 30;
            ch.Inventory.Add(new InvItem(0, ItemOf(axe).Id, 1));
            int held = bag switch { Axe.WoodAtItsLimit or Axe.WoodAtItsLimitInAFullBag => wood.CarryCap, Axe.OneMoreInAFullBag => wood.CarryCap - 1, _ => 0 };
            if (held > 0) ch.Inventory.Add(new InvItem(1, wood.Id, held));
            if (bag is not (Axe.WoodAtItsLimit or Axe.Room)) FillFrom(ch, ch.Inventory.Count);
        }, map, CX, CY, port);
        try
        {
            var tree = new Mob(_fx.World.AllocateMobId(), 1, CX, CY - 1, "Ginko tree", 10_000) { Key = "ginko_tree" };
            _fx.World.AddMob(map, tree);
            var before = c.Inventory.Select(i => (i.Slot, i.ItemId, i.Amount)).ToList();
            void Drop()
            {
                o.Clear();
                s.Receive(SessionFixture.Frame(ClientOp.DropItem, new byte[] { 1, 0, 0 }));
            }

            Drop();
            Assert.Empty(_fx.World.ItemsOn(map));
            if (refusal is null)
            {
                Assert.True(tree.Hp < tree.MaxHp, "the tree was not hit");
                Assert.Equal(c.Id, tree.HarvestClaimBy);
                Assert.Single(o.BodiesOf(ServerOp.Action));
                Assert.DoesNotContain("Your bags are full.", SpellCastSupport.MiniTexts(o));
                return;
            }
            Assert.Equal(new[] { refusal }, SpellCastSupport.MiniTexts(o));
            Assert.Equal((tree.MaxHp, 0u, 0L), (tree.Hp, tree.HarvestClaimBy, tree.HarvestClaimUntil));
            Assert.Empty(o.BodiesOf(ServerOp.Action));
            Assert.Equal(before, c.Inventory.Select(i => (i.Slot, i.ItemId, i.Amount)));

            Assert.True(_fx.World.TryClaimHarvestNode(tree, c.Id + 1, 120_000));
            Drop();
            Assert.Equal(new[] { refusal }, SpellCastSupport.MiniTexts(o));
            Assert.Equal(c.Id + 1, tree.HarvestClaimBy);
        }
        finally { _fx.World.LeaveMap(s, map); }
    }

    /// <summary>Only the tree asks for room: RTK's wheat and ore scripts do not. The sickle's swing with a full bag is
    /// <see cref="ASwingWithAFullBagLeavesTheYieldAtYourFeet"/>; this is every other node by its row.</summary>
    [Fact]
    public void OnlyATreeAsksForRoom() =>
        Assert.Equal(new[] { ("ginko_tree", "ginko_wood") },
            Content.HarvestNodes.Values.Where(n => n.NeedsRoomFor.Length > 0).Select(n => (n.NodeMob, n.NeedsRoomFor)));

    // ---- the bank ---------------------------------------------------------------------------------------------------

    /// <summary>A withdrawal asked for by voice, and what the vault and the bag hold.</summary>
    public enum Asked
    {
        /// <summary>Ten of one stack of ten, and five fit under the item's limit.</summary>
        PartOfOneStack,

        /// <summary>Everything, from two stacks of five, and the first alone reaches the limit.</summary>
        OneStackOfTwo,

        /// <summary>Both of two swords, and there is one free slot.</summary>
        OneSwordOfTwo,

        /// <summary>Ten, and all ten fit.</summary>
        AllOfIt,

        /// <summary>Ten, and the vault holds five, which fit: nothing kept the rest back.</summary>
        MoreThanStored,

        /// <summary>Ten, and the limit is already reached.</summary>
        NoneByTheLimit,

        /// <summary>Ten, and no slot is free.</summary>
        NoneByTheBag,
    }

    /// <summary>
    /// <b>A spoken withdrawal that comes out in part says why, once.</b> The line is the one the bag says everywhere
    /// else: the item's limit, or that it is full. One that comes out whole says nothing of the kind, nor does one
    /// that emptied the vault; one that is refused outright is as it was.
    /// </summary>
    [Theory]
    [InlineData(Asked.PartOfOneStack, 5, "Here's your Ginseng (5).", "Ginseng, You can't have more than 20.")]
    [InlineData(Asked.OneStackOfTwo, 5, "Here's your Ginseng (5).", "Ginseng, You can't have more than 20.")]
    [InlineData(Asked.OneSwordOfTwo, 1, "Here's your Frost sabre.", BagFull)]
    [InlineData(Asked.AllOfIt, 10, "Here's your Ginseng (10).", null)]
    [InlineData(Asked.MoreThanStored, 5, "Here's your Ginseng (5).", null)]
    [InlineData(Asked.NoneByTheLimit, 0, null, "Ginseng, You can't have more than 20.")]
    [InlineData(Asked.NoneByTheBag, 0, "I can't return that to you.", BagFull)]
    public void ASpokenWithdrawalInPartSaysWhy(Asked asked, int comes, string? spoken, string? line)
    {
        bool swords = asked == Asked.OneSwordOfTwo;
        var item = ItemOf(swords ? "frost_sabre" : "ginseng");
        int held = asked switch { Asked.NoneByTheLimit => 20, Asked.PartOfOneStack or Asked.OneStackOfTwo => 15, _ => 0 };
        int[] vault = asked switch { Asked.OneStackOfTwo => new[] { 5, 5 }, Asked.OneSwordOfTwo => new[] { 1, 1 }, Asked.MoreThanStored => new[] { 5 }, _ => new[] { 10 } };
        var (s, o, c, _) = At(Walsuk, configure: ch =>
        {
            if (held > 0) ch.Inventory.Add(new InvItem(0, item.Id, held));
            if (swords) FillFrom(ch, 1, "basic_sickle");
            if (asked == Asked.NoneByTheBag) FillFrom(ch, 0, "basic_sickle");
            foreach (int n in vault) ch.BankItems.Add(new InvItem(0, item.Id, n));
        });
        try
        {
            string name = item.Name.ToLowerInvariant();
            OnOwnThread(() => s.Receive(Say(asked is Asked.OneStackOfTwo or Asked.OneSwordOfTwo ? $"give my all {name} back" : $"give my {name} number 10 back")));

            Assert.Equal((held + comes, vault.Sum() - comes), (Count(c, item.Name), c.BankItems.Sum(i => i.Amount)));
            if (spoken is not null) AssertSaid(o, $"Walsuk: {spoken}");
            Assert.Equal(line is null ? Array.Empty<string>() : new[] { line }, SpellCastSupport.MiniTexts(o));
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    // ---- harness ----------------------------------------------------------------------------------------------------

    private static readonly MethodInfo GiveHarvestYield =
        typeof(Session).GetMethod("GiveHarvestYield", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(nameof(Session), "GiveHarvestYield");

    /// <summary>One broken node's payment to a new player on a map of their own, with the rolls <paramref name="seed"/>
    /// gives: what the bag gained by item id, what lies on the ground, and what the player read.</summary>
    private (Dictionary<int, int> Gained, GroundItem[] Ground, List<string> Lines) Harvest(Content.HarvestNodeDef def, Bag bag, int seed)
    {
        ushort map = SessionFixture.FreshMap();
        var before = new Dictionary<int, int>();
        var (s, o, c) = _fx.PlayerWith($"Miner{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.MapXs = ch.MapYs = 30;
            byte slot = 0;
            if (bag is Bag.OneMoreInAFullBag or Bag.OneMoreToTheLimit)
                foreach (string key in def.Yield.Select(y => y.Item).Concat(def.Bonus.Select(b => b.Item)).Distinct())
                {
                    var item = ItemOf(key);
                    Assert.True(item.StackCap > 1 && item.CarryCap == item.StackCap, $"{key} has no limit to reach");
                    before[item.Id] = item.CarryCap - 1;
                    ch.Inventory.Add(new InvItem(slot++, item.Id, item.CarryCap - 1));
                }
            if (bag is Bag.OneMoreInAFullBag or Bag.Full) FillFrom(ch, slot);
        }, map, CX, CY);
        try
        {
            s.WithState(() => GiveHarvestYield.Invoke(s, new object?[] { def, new Random(seed) }));
            var gained = c.Inventory.Where(i => i.ItemId != ItemOf("frost_sabre").Id).GroupBy(i => i.ItemId)
                .Select(g => (g.Key, N: g.Sum(i => i.Amount) - before.GetValueOrDefault(g.Key)))
                .Where(g => g.N != 0).ToDictionary(g => g.Key, g => g.N);
            return (gained, _fx.World.ItemsOn(map), SpellCastSupport.MiniTexts(o));
        }
        finally { _fx.World.LeaveMap(s, map); }
    }

    /// <summary>Something that does not stack in every slot from <paramref name="slot"/> on.</summary>
    private static void FillFrom(Character c, int slot, string with = "frost_sabre")
    {
        for (; slot < c.MaxInv; slot++) c.Inventory.Add(new InvItem((byte)slot, ItemOf(with).Id, 1));
    }

    /// <summary>A player beside an NPC the world has placed.</summary>
    private (Session S, RecordingOutbound O, Character C, Mob Npc) At(int npcId, uint coins = 0, Action<Character>? configure = null)
    {
        var def = Content.NpcById(npcId) ?? throw new InvalidOperationException($"no NPC {npcId}");
        var npc = _fx.World.NpcsNear(def.Map, def.X, def.Y, 0).FirstOrDefault(m => m.NpcDefId == npcId);
        Assert.True(npc is not null, $"NPC {npcId} ({def.Name}) is not placed in the world");
        var info = Content.Maps[def.Map];
        var (s, o, c) = _fx.PlayerWith($"Buyer{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.MapXs = info.Xs;
            ch.MapYs = info.Ys;
            ch.Coins = coins;
            configure?.Invoke(ch);
        }, def.Map, def.X, (ushort)(def.Y + 1));
        return (s, o, c, npc!);
    }

    private static ItemDef ItemOf(string key) => Content.ItemByKey(key) ?? throw new InvalidOperationException($"no item '{key}'");
    private static int Count(Character c, string name) =>
        c.Inventory.Where(i => Content.ItemById(i.ItemId)!.Name == name).Sum(i => i.Amount);

    private static void OnOwnThread(Action body)
    {
        Exception? fault = null;
        var t = new Thread(() => fault = Record.Exception(body)) { IsBackground = true };
        t.Start();
        Assert.True(t.Join(Bound), "the fact's thread never finished");
        if (fault is not null) ExceptionDispatchInfo.Capture(fault).Throw();
    }

    /// <summary>One over-head line (<c>0x0D</c>) ends with <paramref name="text"/>.</summary>
    private static void AssertSaid(RecordingOutbound o, string text)
    {
        var said = o.BodiesOf(ServerOp.Speech).Select(b => Encoding.ASCII.GetString(b).TrimEnd('\0')).ToList();
        Assert.True(said.Count(t => t.EndsWith(text, StringComparison.Ordinal)) == 1, $"not said once: {text} | said: {string.Join(" | ", said)}");
    }

    /// <summary>The ids in every creature-list frame (<c>0x07</c>): a u16 count, then 12 bytes each, the id at +4.</summary>
    private static List<uint> Drawn(RecordingOutbound o) =>
        o.BodiesOf(ServerOp.CreatureList)
         .SelectMany(b => Enumerable.Range(0, (b[0] << 8) | b[1]).Select(i => U32(b, 2 + 12 * i + 4)))
         .ToList();

    /// <summary>The rows of the last NPC menu (<c>0x30</c>): the prompt's u16 length at [21], then a count and each row
    /// length-prefixed (<c>Session.SendNpcMenuP</c>).</summary>
    private static List<string> LastMenu(RecordingOutbound o)
    {
        var b = o.BodiesOf(ServerOp.NpcDialog)[^1];
        Assert.Equal(2, b[0]);
        int at = 23 + ((b[21] << 8) | b[22]);
        var rows = new List<string>();
        for (int n = b[at++]; n > 0; n--) rows.Add(Text8(b, ref at));
        return rows;
    }

    /// <summary>The last buy grid's rows (<c>0x2F</c> sub-kind 4, the 4.95 row: icon u16, price u32, name, blurb).</summary>
    private static List<(string Name, int Price)> BuyRows(RecordingOutbound o)
    {
        var b = o.BodiesOf(ServerOp.Shop)[^1];
        Assert.Equal(4, b[0]);
        int at = 15 + 2 + ((b[15] << 8) | b[16]) + 2;
        int count = (b[at] << 8) | b[at + 1];
        at += 2;
        var rows = new List<(string, int)>();
        for (; count > 0; count--)
        {
            int price = (int)U32(b, at + 2);
            at += 6;
            string name = Text8(b, ref at);
            Text8(b, ref at);
            rows.Add((name, price));
        }
        return rows;
    }

    /// <summary>The last sell grid's wire slots (<c>0x2F</c> sub-kind 5): a count, then the one-based slots.</summary>
    private static byte[] SellSlots(RecordingOutbound o)
    {
        var b = o.BodiesOf(ServerOp.Shop)[^1];
        Assert.Equal(5, b[0]);
        int at = 15 + 2 + ((b[15] << 8) | b[16]) + 2;
        return b.Skip(at + 1).Take(b[at]).ToArray();
    }

    private static string Text8(byte[] b, ref int at)
    {
        int n = b[at++];
        at += n;
        return Encoding.ASCII.GetString(b, at - n, n);
    }

    private static uint U32(byte[] b, int at) => (uint)((b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3]);

    private static byte[] Click(Mob npc)
    {
        uint id = npc.Id;
        return SessionFixture.Frame(ClientOp.ClickInfo,
            new byte[] { 0x01, (byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id, 0x00 });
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

    /// <summary>A pick in the buy grid (<c>0x39</c>): the buy tag at [0], the item's name length-prefixed at [7].</summary>
    private static byte[] BuyPick(string name)
    {
        var n = Encoding.ASCII.GetBytes(name);
        var body = new byte[8 + n.Length];
        body[0] = 2;
        body[7] = (byte)n.Length;
        n.CopyTo(body, 8);
        return SessionFixture.Frame(ClientOp.ShopReply, body);
    }

    /// <summary>A pick in the sell grid (<c>0x39</c>): the sell tag at [0], the 1-based slot at [7].</summary>
    private static byte[] SellPick(byte slot)
    {
        var body = new byte[9];
        body[0] = 4;
        body[7] = (byte)(slot + 1);
        return SessionFixture.Frame(ClientOp.ShopReply, body);
    }

    /// <summary>Plain speech (<c>0x0E</c>): type 0, the length, the text.</summary>
    private static byte[] Say(string text)
    {
        var t = Encoding.ASCII.GetBytes(text);
        var body = new byte[2 + t.Length];
        body[1] = (byte)t.Length;
        t.CopyTo(body, 2);
        return SessionFixture.Frame(ClientOp.Chat, body);
    }
}
