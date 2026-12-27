using System.Reflection;
using System.Text;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// #459, the second part: <b>an exchange hands over everything both players offered, or nothing.</b> An offer is not
/// taken out of the bag, so by the second confirm a side may no longer hold it, and the other may have no room for
/// it. The finalizer used to move what it could: one player paid in full for part of the goods, or none.
///
/// <para>RTK holds the goods from the offer on and refuses an item the other side has no room for
/// (<c>clif_exchange_additem</c>, <c>rtk/src/map/clif.c:14912</c>), and cancels a confirm the gold is short for
/// (<c>:14738</c>).</para>
/// </summary>
[Collection("world")]
public sealed class ExchangeInFullTests
{
    private const byte ExchangeIn = 0x4a, ExchangeOut = 0x42;
    private const byte ExcOpen = 0, ExcAmount = 2, ExcGold = 3, ExcConfirm = 5;
    private const string DoneText = "You exchanged, and gave away ownership of the items.";
    private const string CancelText = "Exchange cancelled.";
    private const int Slots = 27;

    /// <summary>Content-free map ids; no other class stands here. Every fact takes its players off again.</summary>
    private const ushort HeldMap = 62380, RoomMap = 62381, RandomMap = 62382;

    private static readonly FieldInfo TradeField =
        typeof(Session).GetField("_trade", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo SaveChar =
        typeof(Session).GetMethod("SaveChar", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static MethodInfo Private(string name, BindingFlags kind = BindingFlags.Instance) =>
        typeof(Session).GetMethod(name, BindingFlags.NonPublic | kind)!;
    private static readonly MethodInfo GivePlaced = Private("GivePlaced"), SendAddItem = Private("SendAddItem"),
        SendDelItem = Private("SendDelItem"), WithRows = Private("WithRows", BindingFlags.Static),
        TakeGoods = Private("TakeGoods", BindingFlags.Static), PlaceGoods = Private("PlaceGoods", BindingFlags.Static);

    private static int _serial;

    private readonly SessionFixture _fx;

    public ExchangeInFullTests(SessionFixture fx) => _fx = fx;

    private sealed record Trader(Session S, RecordingOutbound Out, Character C);

    private static ItemDef Item(string key) => Content.ItemByKey(key) ?? throw new InvalidOperationException(key);
    private static ItemDef Acorn => Item("acorn");           // one stack of at most 201 in the whole bag
    private static ItemDef Ginseng => Item("ginseng");       // of at most 20
    private static ItemDef Sword => Item("wooden_sword");    // one to a slot
    private static ItemDef Wine => Item("wine");             // one to a slot, with sips left

    private static InvItem Held(int slot, ItemDef def, int amount = 1) => new((byte)slot, def.Id, amount, def.Durability);

    private Trader At(ushort map, int x, uint coins, params InvItem[] bag)
    {
        var (s, o, c) = _fx.PlayerWith($"InFull{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.MapXs = ch.MapYs = 100;
            ch.Coins = coins;
            ch.Hp = ch.MaxHp = 100;
            ch.Inventory.AddRange(bag);
        }, map, (ushort)x, 50);
        return new Trader(s, o, c);
    }

    private static byte[] Be32(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

    private static void Send(Trader from, byte sub, Trader to, params byte[] tail) =>
        from.S.Receive(SessionFixture.Frame(ExchangeIn,
            new byte[] { sub }.Concat(Be32(to.S.PlayerId)).Concat(tail.Length > 0 ? tail : new byte[] { 0 }).ToArray()));

    private static void Offer(Trader from, Trader to, int slot, int amount) =>
        Send(from, ExcAmount, to, (byte)(slot + 1), (byte)amount, 0);

    private static byte[] Finish(byte extra) =>
        new byte[] { 5, extra, (byte)DoneText.Length }.Concat(Encoding.ASCII.GetBytes(DoneText)).ToArray();
    private static byte[] CancelBox =>
        new byte[] { 4, 0, (byte)CancelText.Length }.Concat(Encoding.ASCII.GetBytes(CancelText)).ToArray();

    private static string Goods(Character c) => $"{c.Coins} coins; " + string.Join(", ", c.Inventory.OrderBy(i => i.Slot)
        .Select(i => $"{i.Slot}:{Content.ItemById(i.ItemId)!.Key}x{i.Amount}/{i.Dura}{i.CustomName}{i.Owner}"));

    private string Row(Trader t)
    {
        var load = _fx.Store.Load(t.C.Name);
        Assert.Equal(CharacterLoadStatus.Ok, load.Status);
        return Goods(Assert.IsType<Character>(load.Character));
    }

    private static bool Trading(Trader t) => TradeField.GetValue(t.S) is not null;

    /// <summary>The second confirm, and what it must do when either side falls short: no goods and no coin move in either
    /// bag or either saved row, no bag or status packet goes out, both windows close with the cancel box, and the
    /// log says once, with both names, <paramref name="why"/>.</summary>
    private void SecondConfirmCancels(Trader last, Trader first, string why)
    {
        foreach (var t in new[] { last, first }) t.S.WithState(() => SaveChar.Invoke(t.S, null));
        string lastHas = Goods(last.C), firstHas = Goods(first.C);
        Assert.True(Trading(last) && Trading(first), "the exchange ended before the confirm");
        last.Out.Clear(); first.Out.Clear();

        string[] lines;
        using (var log = LogLineSink.Acquire())
        {
            Send(last, ExcConfirm, first);
            lines = log.Lines.Select(e => e.Line).Where(l => l.Contains("cancelled at the confirm")
                && l.Contains($"'{last.C.Name}'") && l.Contains($"'{first.C.Name}'")).ToArray();
        }

        Assert.Equal((lastHas, firstHas), (Goods(last.C), Goods(first.C)));
        Assert.Equal((lastHas, firstHas), (Row(last), Row(first)));
        Assert.Equal(CancelBox, Assert.Single(last.Out.BodiesOf(ExchangeOut)));
        Assert.Equal(CancelBox, Assert.Single(first.Out.BodiesOf(ExchangeOut)));
        Assert.Single(last.Out.Frames);
        Assert.Single(first.Out.Frames);
        Assert.False(Trading(last) || Trading(first), "a side still holds the exchange");
        Assert.Contains("cancelled at the confirm: " + why, Assert.Single(lines));
    }

    private void SecondConfirmCompletes(Trader last, Trader first, string lastGets, string firstGets)
    {
        last.Out.Clear(); first.Out.Clear();
        Send(last, ExcConfirm, first);
        Assert.Equal((lastGets, firstGets), (Goods(last.C), Goods(first.C)));
        Assert.Equal((lastGets, firstGets), (Row(last), Row(first)));
        Assert.Equal(Finish(0), Assert.Single(last.Out.BodiesOf(ExchangeOut)));
        Assert.Equal(Finish(0), Assert.Single(first.Out.BodiesOf(ExchangeOut)));
        Assert.False(Trading(last) || Trading(first), "a side still holds the exchange");
    }

    public enum Loss { DroppedAll, DroppedOne, AteOne, Sipped, MovedSlot, HandedOn, SplitOff, Refilled, Renamed, NewOwner, CoinShort }

    public static IEnumerable<object[]> Losses() =>
        from loss in Enum.GetValues<Loss>()
        from giverOpens in new[] { true, false }
        from giverLast in new[] { true, false }
        select new object[] { loss, giverOpens, giverLast };

    /// <summary>The giver offers ten acorns, a wine and 50 coins for 100 coins, one side confirms, and then the giver no
    /// longer holds one of the three as offered. The other confirm cancels: the payer keeps the 100 coins and the giver
    /// what is left. Whichever side opened, and whichever confirms last. The dropped, eaten, sipped, moved and coin cases
    /// go through the giver's real packets; the others set the bag, as that handler would leave it.</summary>
    [Theory]
    [MemberData(nameof(Losses))]
    public void GoodsNoLongerHeldAsOfferedCancelTheExchange(Loss loss, bool giverOpens, bool giverLast)
    {
        var giver = At(HeldMap, 50, 50, Held(0, Acorn, 10), Held(1, Wine), Held(2, Sword));
        var payer = At(HeldMap, 51, 500);
        try
        {
            if (giverOpens) Send(giver, ExcOpen, payer); else Send(payer, ExcOpen, giver);
            Offer(giver, payer, 0, 10);
            Offer(giver, payer, 1, 1);
            Send(giver, ExcGold, payer, Be32(50));
            Send(payer, ExcGold, giver, Be32(100));
            var (last, first) = giverLast ? (giver, payer) : (payer, giver);
            Send(first, ExcConfirm, last);
            string offered = Goods(giver.C);

            void Packet(byte op, params byte[] body) => giver.S.Receive(SessionFixture.Frame(op, body));
            void Bag(Action<List<InvItem>> edit) => giver.S.WithState(() => edit(giver.C.Inventory));
            switch (loss)
            {
                case Loss.DroppedAll: Packet(ClientOp.DropItem, 1, 1, 0); break;
                case Loss.DroppedOne: Packet(ClientOp.DropItem, 1, 0, 0); break;
                case Loss.AteOne:     Packet(ClientOp.Eat, 1, 0); break;
                case Loss.Sipped:     Packet(ClientOp.UseItem, 2, 0); break;
                case Loss.MovedSlot:  Packet(ClientOp.ChangePos, 0, 1, 9); break;
                case Loss.CoinShort:  Packet(ClientOp.DropGold, Be32(1)); break;
                case Loss.HandedOn:   Bag(b => b.RemoveAll(i => i.Slot == 1)); break;
                case Loss.SplitOff:   Bag(b => { b[0].Amount = 9; b.Add(Held(5, Acorn, 1)); }); break;
                case Loss.Refilled:   Bag(b => { b.RemoveAll(i => i.Slot == 0); b.Add(Held(0, Ginseng, 10)); }); break;
                case Loss.Renamed:    Bag(b => b[1].CustomName = "Another"); break;
                case Loss.NewOwner:   Bag(b => b[1].Owner = "Someone"); break;
            }
            Assert.NotEqual(offered, Goods(giver.C));

            SecondConfirmCancels(last, first, $"'{giver.C.Name}' no longer holds " + (loss == Loss.CoinShort ? "the gold offered"
                : $"item {(loss is Loss.Sipped or Loss.HandedOn or Loss.Renamed or Loss.NewOwner ? Wine : Acorn).Id} as offered"));
        }
        finally { Leave(HeldMap, giver, payer); }
    }

    /// <summary>What a side is given does not count as what it offered. Both offer the same thing, one side loses its own,
    /// and the other's would land in that very slot, or top the stack up again: the exchange still cancels, whichever
    /// side opened and so moves first.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void GoodsReceivedDoNotStandInForGoodsNoLongerHeld(bool stack, bool loserOpens)
    {
        InvItem It(int n) => stack ? Held(0, Acorn, n) : Held(0, Wine);
        var loser = At(HeldMap, 50, 500, It(10));
        var other = At(HeldMap, 51, 500, It(5));
        try
        {
            if (loserOpens) Send(loser, ExcOpen, other); else Send(other, ExcOpen, loser);
            Offer(loser, other, 0, stack ? 10 : 1);
            Offer(other, loser, 0, stack ? 5 : 1);
            Send(loser, ExcConfirm, other);
            loser.S.WithState(() => { if (stack) loser.C.Inventory[0].Amount = 5; else loser.C.Inventory.Clear(); });
            SecondConfirmCancels(other, loser, $"'{loser.C.Name}' no longer holds item");
        }
        finally { Leave(HeldMap, loser, other); }
    }

    /// <summary>A stack that grew since the offer still holds what was offered, and so does a slot whose neighbours
    /// changed: the exchange completes, and the rest stays.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStackThatGrewStillCompletes(bool giverLast)
    {
        var giver = At(HeldMap, 50, 50, Held(0, Acorn, 10), Held(1, Sword));
        var payer = At(HeldMap, 51, 500);
        try
        {
            Send(giver, ExcOpen, payer);
            Offer(giver, payer, 0, 10);
            Send(payer, ExcGold, giver, Be32(100));
            var (last, first) = giverLast ? (giver, payer) : (payer, giver);
            Send(first, ExcConfirm, last);
            giver.S.WithState(() => { giver.C.Inventory[0].Amount += 5; giver.C.Inventory.RemoveAt(1); });

            string giverGets = $"150 coins; 0:acornx5/{Acorn.Durability}", payerGets = $"400 coins; 0:acornx10/{Acorn.Durability}";
            SecondConfirmCompletes(last, first, giverLast ? giverGets : payerGets, giverLast ? payerGets : giverGets);
        }
        finally { Leave(HeldMap, giver, payer); }
    }

    private static InvItem[] Swords(int from, int to) =>
        Enumerable.Range(from, to - from).Select(i => Held(i, Sword)).ToArray();

    public enum Room { FullBag, OneSlotForTwo, CarryCap, Purse }

    public static IEnumerable<object[]> Rooms() =>
        from room in Enum.GetValues<Room>()
        from opens in new[] { true, false }
        from last in new[] { true, false }
        select new object[] { room, opens, last };

    /// <summary>The receiver has no room for all of it: no free slot, one free slot for two items, one acorn over the
    /// carry cap, one coin over the purse. Nothing moves, whichever side opened and whichever confirms last.</summary>
    [Theory]
    [MemberData(nameof(Rooms))]
    public void GoodsTheOtherHasNoRoomForCancelTheExchange(Room room, bool giverOpens, bool giverLast)
    {
        var giver = At(RoomMap, 50, 500, Held(0, Acorn, 10), Held(1, Wine), Held(2, Wine));
        var receiver = room switch
        {
            Room.FullBag       => At(RoomMap, 51, 500, Swords(0, Slots)),
            Room.OneSlotForTwo => At(RoomMap, 51, 500, Swords(0, Slots - 1)),
            Room.CarryCap      => At(RoomMap, 51, 500, Held(0, Acorn, 192)),
            _                  => At(RoomMap, 51, uint.MaxValue - 199),
        };
        try
        {
            if (giverOpens) Send(giver, ExcOpen, receiver); else Send(receiver, ExcOpen, giver);
            if (room is Room.FullBag or Room.OneSlotForTwo) Offer(giver, receiver, 1, 1);
            if (room is Room.OneSlotForTwo) Offer(giver, receiver, 2, 1);
            if (room is Room.CarryCap) Offer(giver, receiver, 0, 10);
            if (room is Room.Purse) Send(giver, ExcGold, receiver, Be32(300));
            Send(receiver, ExcGold, giver, Be32(100));
            var (last, first) = giverLast ? (giver, receiver) : (receiver, giver);
            Send(first, ExcConfirm, last);
            SecondConfirmCancels(last, first, $"'{receiver.C.Name}' has no room for the {(room == Room.Purse ? "gold" : "goods")}");
        }
        finally { Leave(RoomMap, giver, receiver); }
    }

    /// <summary>Exactly enough room completes: the last slot, the last acorn under the cap in a bag with no free slot, and
    /// the last coin a purse can hold.</summary>
    [Theory]
    [InlineData(Room.FullBag)]
    [InlineData(Room.CarryCap)]
    [InlineData(Room.Purse)]
    public void ExactlyEnoughRoomCompletes(Room room)
    {
        var giver = At(RoomMap, 50, 500, Held(0, Acorn, 10), Held(1, Wine));
        var receiver = room switch
        {
            Room.FullBag  => At(RoomMap, 51, 500, Swords(0, Slots - 1)),
            Room.CarryCap => At(RoomMap, 51, 500, Swords(1, Slots).Append(Held(0, Acorn, 191)).ToArray()),
            _             => At(RoomMap, 51, uint.MaxValue - 200),
        };
        try
        {
            Send(giver, ExcOpen, receiver);
            if (room == Room.FullBag) Offer(giver, receiver, 1, 1);
            if (room == Room.CarryCap) Offer(giver, receiver, 0, 10);
            if (room == Room.Purse) Send(giver, ExcGold, receiver, Be32(300));
            Send(receiver, ExcGold, giver, Be32(100));
            Send(giver, ExcConfirm, receiver);
            Send(receiver, ExcConfirm, giver);
            Assert.False(Trading(giver));
            Assert.Equal(Finish(0), giver.Out.BodiesOf(ExchangeOut)[^1]);
            Assert.Equal(room == Room.Purse ? 300u : 600u, giver.C.Coins);
            Assert.Equal(room == Room.Purse ? uint.MaxValue : 400u, receiver.C.Coins);
            if (room == Room.FullBag) Assert.Equal(Wine.Id, receiver.C.Inventory.Single(i => i.Slot == Slots - 1).ItemId);
            if (room == Room.CarryCap) Assert.Equal(201, receiver.C.Inventory.Single(i => i.Slot == 0).Amount);
        }
        finally { Leave(RoomMap, giver, receiver); }
    }

    /// <summary>One for one. With a full bag on one side only, both items have a place once both have left, whichever of
    /// the two opened. With both bags full neither could be the first into the window (RTK clif.c:14933) and the
    /// exchange cancels; it used to keep both items where they were and still move the coins.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void AFullBagCanSwapWithAFreeSlotButNotWithAnotherFullBag(bool bothFull, bool fullSideOpens)
    {
        var full = At(RoomMap, 50, 500, Swords(1, Slots).Append(Held(0, Wine)).ToArray());
        var other = At(RoomMap, 51, 500, Swords(1, bothFull ? Slots : Slots - 1).Append(Held(0, Item("moon_wine"))).ToArray());
        try
        {
            if (fullSideOpens) Send(full, ExcOpen, other); else Send(other, ExcOpen, full);
            Offer(full, other, 0, 1);
            Offer(other, full, 0, 1);
            Send(other, ExcGold, full, Be32(100));
            Send(full, ExcConfirm, other);
            if (bothFull) { SecondConfirmCancels(other, full, "both bags are full"); return; }

            Send(other, ExcConfirm, full);
            Assert.Equal((600u, 400u), (full.C.Coins, other.C.Coins));
            Assert.Equal(Item("moon_wine").Id, full.C.Inventory.Single(i => i.Slot == 0).ItemId);
            Assert.Equal(Wine.Id, other.C.Inventory.Single(i => i.Slot == (fullSideOpens ? Slots - 1 : 0)).ItemId);
            Assert.Equal((Slots, Slots - 1), (full.C.Inventory.Count, other.C.Inventory.Count));
            Assert.Equal(Finish(0), full.Out.BodiesOf(ExchangeOut)[^1]);
        }
        finally { Leave(RoomMap, full, other); }
    }

    /// <summary>Room is judged with both offers out of the bags, as in RTK: a full bag swaps two for two with a bag that has
    /// one free slot, though neither side's two would fit before the other's had left. Whichever side opened, and
    /// whichever confirms last.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void AFullBagSwapsTwoForTwoWithOneFreeSlot(bool fullSideOpens, bool fullSideLast)
    {
        var moon = Item("moon_wine");
        var full = At(RoomMap, 50, 500, Swords(2, Slots).Append(Held(0, Wine)).Append(Held(1, Wine)).ToArray());
        var other = At(RoomMap, 51, 500, Swords(2, Slots - 1).Append(Held(0, moon)).Append(Held(1, moon)).ToArray());
        try
        {
            if (fullSideOpens) Send(full, ExcOpen, other); else Send(other, ExcOpen, full);
            foreach (int slot in new[] { 0, 1 }) { Offer(full, other, slot, 1); Offer(other, full, slot, 1); }
            string fullGets = Goods(full.C).Replace("wine", "moon_wine"), otherGets = Goods(other.C).Replace("moon_wine", "wine");
            var (last, first) = fullSideLast ? (full, other) : (other, full);
            Send(first, ExcConfirm, last);
            SecondConfirmCompletes(last, first, fullSideLast ? fullGets : otherGets, fullSideLast ? otherGets : fullGets);
        }
        finally { Leave(RoomMap, full, other); }
    }

    /// <summary>The carry cap is judged the same way: 201 and 150 acorns swap 100 for 100, and two players who both carry
    /// all they may, with slots to spare, can swap too. (RTK refuses that last one: pc_isinvenspace, pc.c:1224.)</summary>
    [Theory]
    [InlineData(150, true)]
    [InlineData(150, false)]
    [InlineData(201, true)]
    [InlineData(201, false)]
    public void AStackAtTheCarryCapSwapsForMoreOfTheSame(int othersAcorns, bool cappedOpens)
    {
        var capped = At(RoomMap, 50, 500, Held(0, Acorn, 201));
        var other = At(RoomMap, 51, 500, Held(0, Acorn, othersAcorns));
        try
        {
            if (cappedOpens) Send(capped, ExcOpen, other); else Send(other, ExcOpen, capped);
            Offer(capped, other, 0, 100);
            Offer(other, capped, 0, 100);
            Send(capped, ExcConfirm, other);
            SecondConfirmCompletes(other, capped, Goods(other.C), Goods(capped.C));
        }
        finally { Leave(RoomMap, capped, other); }
    }

    /// <summary>What "two completely full bags" means. Both have every slot in use. The first item into the window must
    /// find a place in a full bag, so it can only top up a stack there. If that takes a whole stack out of its owner's
    /// bag, the other side can offer into the freed slot and all goes through; if it takes a part of one, no slot
    /// is freed, nothing more can be offered, and the exchange cancels though the end would have fitted.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void TwoFullBagsSwapOnlyWhereAToppedUpStackFreesASlot(bool wholeStack, bool topperOpens)
    {
        var topper = At(RoomMap, 50, 500, Swords(2, Slots).Append(Held(0, Acorn, 10)).Append(Held(1, Wine)).ToArray());
        var other = At(RoomMap, 51, 500, Swords(2, Slots).Append(Held(0, Acorn, 20)).Append(Held(1, Item("moon_wine"))).ToArray());
        try
        {
            if (topperOpens) Send(topper, ExcOpen, other); else Send(other, ExcOpen, topper);
            Offer(topper, other, 0, wholeStack ? 10 : 5);
            Offer(topper, other, 1, 1);
            Offer(other, topper, 1, 1);
            Send(topper, ExcConfirm, other);
            if (!wholeStack) { SecondConfirmCancels(other, topper, "both bags are full"); return; }

            string otherGets = Goods(other.C).Replace("acornx20", "acornx30").Replace("moon_wine", "wine");
            string swords = string.Join(", ", Enumerable.Range(2, Slots - 2).Select(i => $"{i}:wooden_swordx1/{Sword.Durability}"));
            SecondConfirmCompletes(other, topper, otherGets, $"500 coins; 0:moon_winex1/{Item("moon_wine").Durability}, {swords}");
        }
        finally { Leave(RoomMap, topper, other); }
    }

    /// <summary>Between two full bags the carry cap counts as RTK counts it: a slot is freed, but neither side can offer
    /// acorns to a player who already carries all they may (pc_isinvenspace, pc.c:1224).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TwoFullBagsAtTheCarryCapCannotSwapThatItem(bool topperOpens)
    {
        InvItem[] Bag() => Swords(2, Slots).Append(Held(0, Item("pebble"), 5)).Append(Held(1, Acorn, 201)).ToArray();
        var topper = At(RoomMap, 50, 500, Bag());
        var other = At(RoomMap, 51, 500, Bag());
        try
        {
            if (topperOpens) Send(topper, ExcOpen, other); else Send(other, ExcOpen, topper);
            Offer(topper, other, 0, 5);
            Offer(topper, other, 1, 100);
            Offer(other, topper, 1, 100);
            Send(topper, ExcConfirm, other);
            SecondConfirmCancels(other, topper, "both bags are full");
        }
        finally { Leave(RoomMap, topper, other); }
    }

    /// <summary>Should the bag refuse goods the question had room for (a rule added to one and not the other), what it
    /// did not take goes back to its owner, whatever the owner's bag looks like by then, and the log says so. The move
    /// is called alone here: 10 acorns for a bag with room for 6.</summary>
    [Theory]
    [InlineData(10, false)]
    [InlineData(15, false)]
    [InlineData(10, true)]
    public void GoodsTheBagDoesNotTakeGoBackToTheirOwner(int held, bool slotTaken)
    {
        var giver = At(RoomMap, 50, 500, Held(0, Acorn, held), Held(1, Sword));
        var receiver = At(RoomMap, 51, 500, Held(0, Acorn, 195));
        var offer = new TradeOffer();
        offer.Items.Add(Held(0, Acorn, 10));
        try
        {
            string[] lines;
            using (var log = LogLineSink.Acquire())
            {
                Session.WithStatePair(giver.S, receiver.S, () =>
                {
                    object goods = WithRows.Invoke(null, new object[] { offer })!;
                    TakeGoods.Invoke(null, new[] { goods, giver.S });
                    if (slotTaken) giver.C.Inventory.Add(Held(0, Wine));
                    giver.Out.Clear();
                    PlaceGoods.Invoke(null, new[] { goods, giver.S, receiver.S });
                });
                lines = log.Lines.Where(e => e.Line.Contains("fell short")).Select(e => e.Line).ToArray();
            }
            var back = giver.C.Inventory.Single(i => i.ItemId == Acorn.Id);
            Assert.Equal((held - 6, slotTaken ? 2 : 0), (back.Amount, (int)back.Slot));
            Assert.Equal(giver.C.Inventory.Count, giver.C.Inventory.Select(i => i.Slot).Distinct().Count());
            Assert.Single(giver.Out.BodiesOf(ServerOp.AddItem));
            Assert.Equal(201, receiver.C.Inventory.Single().Amount);
            Assert.Contains($"'{receiver.C.Name}' did not take 4 of 10 of item {Acorn.Id}; back to '{giver.C.Name}'", Assert.Single(lines));
        }
        finally { Leave(RoomMap, giver, receiver); }
    }

    /// <summary>The question and the move agree, and nothing that completed in full before is refused. Random small bags
    /// and offers go through the real exchange beside two twins whose goods are moved with no question asked, each
    /// receiver's own <c>GivePlaced</c> deciding: one as the finalizer always did (the opener's goods first, each stack
    /// leaving once it has arrived), one with both offers taken out before either is placed. Where the first twin
    /// moves everything, the exchange ends with its bags and its bag packets, in its order. Else, where the second does,
    /// with that one's bags, unless both bags were full and RTK would have refused an item in every order. Else
    /// nothing changes.
    /// <para>The bags hold stacks above their cap, named and owned goods, and in a quarter of the rounds more than the bag's
    /// size.</para></summary>
    [Theory]
    [InlineData(459)]
    [InlineData(468468)]
    public void RandomExchangesCompleteInFullOrChangeNothing(int seed)
    {
        var rng = new Random(seed);
        var kinds = new[] { Acorn, Ginseng, Sword, Wine, Item("pebble") };      // pebbles stack to 20, with no carry cap
        int asBefore = 0, bothLeft = 0, bothFull = 0, cancelled = 0;
        for (int round = 0; round < 1500; round++)
        {
            int slots = rng.Next(2, 6), size = Math.Max(1, slots - (rng.Next(4) == 0 ? 1 : 0));
            int fill = rng.Next(3) == 0 ? 100 : 75;
            InvItem[] Bag() => Enumerable.Range(0, slots).Where(_ => rng.Next(100) < fill).Select(i =>
            {
                var d = kinds[rng.Next(kinds.Length)];
                int cap = d.StackCap, over = d.Stackable && rng.Next(6) == 0 ? rng.Next(1, 4) : 0;
                return new InvItem((byte)i, d.Id, over > 0 || rng.Next(3) == 0 ? cap + over : rng.Next(1, cap + 1), d.Durability)
                { CustomName = rng.Next(5) == 0 ? "Named" : "", Owner = !d.Stackable && rng.Next(4) == 0 ? "Someone" : "" };
            }).ToArray();
            var bagA = Bag(); var bagB = Bag();
            Trader[] Pair(int x) => new[] { At(RandomMap, x, 500, bagA.Select(Copy).ToArray()), At(RandomMap, x + 1, 500, bagB.Select(Copy).ToArray()) };
            var (pair, before, after) = (Pair(50), Pair(52), Pair(54));
            var all = pair.Concat(before).Concat(after).ToArray();
            try
            {
                foreach (var t in all) t.C.MaxInv = (byte)size;
                var (a, b) = (pair[0], pair[1]);
                Send(a, ExcOpen, b);
                var offers = new[] { new List<InvItem>(), new List<InvItem>() };
                for (int side = 0; side < 2; side++)
                    foreach (var it in pair[side].C.Inventory.Where(_ => rng.Next(2) == 0).ToList())
                    {
                        var part = Copy(it);
                        part.Amount = rng.Next(2) == 0 ? it.Amount : rng.Next(1, it.Amount + 1);
                        Offer(pair[side], pair[1 - side], it.Slot, part.Amount);
                        offers[side].Add(part);
                    }

                foreach (var t in all) t.Out.Clear();
                bool fitsBefore = true, fitsAfter = true;
                for (int side = 0; side < 2; side++)
                    foreach (var part in offers[side])
                    {
                        int placed = Place(before[1 - side], part);
                        fitsBefore &= placed == part.Amount;
                        if (placed > 0) Take(before[side], part, placed);
                    }
                for (int side = 0; side < 2; side++) foreach (var part in offers[side]) Take(after[side], part, part.Amount);
                for (int side = 0; side < 2; side++)
                    foreach (var part in offers[side]) fitsAfter &= Place(after[1 - side], part) == part.Amount;
                bool full = !HasFreeSlot(bagA, size) && !HasFreeSlot(bagB, size);
                bool refused = full && !RtkTakesAllInSomeOrder(new[] { bagA, bagB }, offers, size);

                string was = Goods(a.C) + " | " + Goods(b.C);
                Send(a, ExcConfirm, b);
                a.Out.Clear(); b.Out.Clear();
                Send(b, ExcConfirm, a);
                string now = Goods(a.C) + " | " + Goods(b.C), why = $"round {round}: {was} -> {now}";

                bool done = Assert.Single(a.Out.BodiesOf(ExchangeOut))[0] == 5;
                if (fitsBefore)
                {
                    asBefore++;
                    Assert.True(done, why);
                    Assert.Equal(Goods(before[0].C) + " | " + Goods(before[1].C), now);
                    Assert.Equal(BagFrames(before[0]), BagFrames(a));
                    Assert.Equal(BagFrames(before[1]), BagFrames(b));
                }
                else if (fitsAfter && !refused)
                {
                    bothLeft++;
                    Assert.True(done, why);
                    Assert.Equal(Goods(after[0].C) + " | " + Goods(after[1].C), now);
                }
                else
                {
                    if (fitsAfter) bothFull++; else cancelled++;
                    Assert.False(done, why);
                    Assert.Equal(was, now);
                }
            }
            finally { Leave(RandomMap, all); }
        }
        Assert.True(asBefore > 100 && bothLeft > 50 && bothFull > 20 && cancelled > 100,
                    $"{asBefore} / {bothLeft} / {bothFull} / {cancelled}");
    }

    private static InvItem Copy(InvItem i) => new(i.Slot, i.ItemId, i.Amount, i.Dura) { CustomName = i.CustomName, Owner = i.Owner };

    private static int Place(Trader to, InvItem part) => to.S.WithState(() => (int)GivePlaced.Invoke(to.S,
        new object[] { Content.ItemById(part.ItemId)!, part.Amount, part.Dura, part.CustomName, false, part.Owner })!);

    private static void Take(Trader from, InvItem part, int amount) => from.S.WithState(() =>
    {
        var have = from.C.Inventory.Single(i => i.Slot == part.Slot);
        have.Amount -= amount;
        if (have.Amount > 0) { SendAddItem.Invoke(from.S, new object[] { have }); return; }
        from.C.Inventory.Remove(have);
        SendDelItem.Invoke(from.S, new object[] { have.Slot, DelReason.Gave });
    });

    private static bool HasFreeSlot(IEnumerable<InvItem> bag, int size) => bag.Count(i => i.Slot < size) < size;

    /// <summary>RTK's window, tried in every order: an item goes in only if <c>pc_isinvenspace</c> (pc.c:1199) finds a place
    /// for it in the other bag, less what that side has put in already (<c>clif_exchange_additem</c>,
    /// clif.c:14933).</summary>
    private static bool RtkTakesAllInSomeOrder(InvItem[][] bags, List<InvItem>[] offers, int size)
    {
        var items = offers.SelectMany((o, side) => o.Select(i => (Side: side, Item: i))).ToArray();
        var seen = new HashSet<int>();
        return Try(0);

        bool Try(int offered)
        {
            if (offered == (1 << items.Length) - 1) return true;
            if (!seen.Add(offered)) return false;
            for (int n = 0; n < items.Length; n++)
                if ((offered & 1 << n) == 0 && IsInvenSpace(offered, 1 - items[n].Side, items[n].Item) && Try(offered | 1 << n)) return true;
            return false;
        }

        bool IsInvenSpace(int offered, int to, InvItem item)
        {
            var bag = bags[to].Select(Copy).ToList();
            for (int n = 0; n < items.Length; n++)
                if ((offered & 1 << n) != 0 && items[n].Side == to) bag.Single(i => i.Slot == items[n].Item.Slot).Amount -= items[n].Item.Amount;
            bag.RemoveAll(i => i.Amount == 0);
            var d = Content.ItemById(item.ItemId)!;
            var same = bag.Where(i => i.ItemId == item.ItemId && i.CustomName == item.CustomName).ToList();
            if (d.MaxAmount > 0 && same.Sum(i => i.Amount) >= d.MaxAmount) return false;
            return same.Any(i => i.Amount < d.StackAmount) || HasFreeSlot(bag, size);
        }
    }

    /// <summary>The bag packets, in the order they were sent.</summary>
    private static List<string> BagFrames(Trader t)
    {
        var sent = new List<string>();
        foreach (var frame in t.Out.Frames)
            if (TkPacket.TryParse(frame, out var pkt, out _) && pkt.Opcode is ServerOp.AddItem or ServerOp.DeleteItem)
                sent.Add($"{pkt.Opcode:x2} {Convert.ToHexString(TkCrypt.Crypt(pkt.Body, pkt.Increment, TkCrypt.LoginKey))}");
        return sent;
    }

    private void Leave(ushort map, params Trader[] all) { foreach (var t in all) _fx.World.LeaveMap(t.S, map); }
}
