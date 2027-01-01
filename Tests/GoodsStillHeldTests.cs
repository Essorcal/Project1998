using System.Runtime.ExceptionServices;
using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// An NPC that asks the player something looks at the goods again once it is answered, and pays for, stores or trades
/// only what the player still carries. RTK's shop does the same: <c>Player.sellExtend</c> asks <c>hasItem</c> after the
/// amount and again after the "Yes", and says "You cannot do that." when the goods are not there.
///
/// <para>Each conversation is driven by the client's own replies (<c>0x39</c> for the merchant windows, <c>0x3A</c> for
/// the boxes) on a thread of its own, as the read loop does, so it resumes inline on that thread.</para>
/// </summary>
[Collection("world")]
public sealed class GoodsStillHeldTests
{
    private const int WalsukNpcId = 52;     // an inn keeper (InnNpc: shop and bank), map 2
    private const string Refusal = "You cannot do that.";
    private const int Held = 10;
    private const byte Slot = 3;            // zero-based; the wire's is one more
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static int _serial;

    private readonly SessionFixture _fx;

    public GoodsStillHeldTests(SessionFixture fx) => _fx = fx;

    // ---- the shop ---------------------------------------------------------------------------------------------------

    /// <summary>The question that is waiting when the goods change.</summary>
    public enum Waiting { List, Amount, Deal }

    /// <summary>
    /// <b>A shop pays only for goods that are still in the bag.</b> Ten acorns are on offer and leave the bag while the
    /// shop waits at each of its three questions. Once the question is answered the shop says "You cannot do that.",
    /// pays nothing, takes nothing, asks nothing more, and the sale is over.
    /// </summary>
    [Theory]
    [InlineData(Waiting.List)]
    [InlineData(Waiting.Amount)]
    [InlineData(Waiting.Deal)]
    public void AShopPaysNothingForGoodsNoLongerInTheBag(Waiting at)
    {
        var (s, o, c) = Seller();
        var goods = c.Inventory.Single();
        try
        {
            Task? sale = null;
            OnOwnThread(() =>
            {
                s.WithState(() => sale = s.DlgSell(NpcMob(WalsukNpcId)));
                if (at == Waiting.List) Leave(s, c, goods, Held);
                s.Receive(SellPick(Slot));
                if (at == Waiting.Amount) Leave(s, c, goods, Held);
                s.Receive(Amount(Held));                             // answers nothing if the sale is over by now
                if (at == Waiting.Deal)
                {
                    Assert.Equal($"I'll pay you {Held * Price} gold for that, is it a deal?", Dialogs(o)[^1]);
                    Leave(s, c, goods, Held);
                }
                s.Receive(MenuPick(1));                              // Yes
            });
            Assert.True(c.Coins == 0, $"the shop paid {c.Coins} for goods that were not there");
            Assert.Empty(c.Inventory);
            Assert.True(sale!.IsCompletedSuccessfully, "the sale is not over");
            Assert.Equal(Refusal, MiniTexts(o)[^1]);
            Assert.DoesNotContain(o.BodiesOf(ServerOp.DeleteItem), b => b[1] == (byte)DelReason.Sold);
            Assert.Equal(at == Waiting.List ? 1 : 2, o.BodiesOf(ServerOp.Shop).Count);   // the list, then the amount
            Assert.Equal(at == Waiting.Deal ? 1 : 0, Dialogs(o).Count);                  // the deal
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary>
    /// <b>A shop pays only for as many as are still there.</b> Ten are quoted and four are left when the player says Yes:
    /// nothing is paid and the four stay.
    /// </summary>
    [Fact]
    public void AShopPaysNothingWhenFewerAreLeftThanItQuoted()
    {
        var (s, o, c) = Seller();
        var goods = c.Inventory.Single();
        try
        {
            OnOwnThread(() =>
            {
                s.WithState(() => _ = s.DlgSell(NpcMob(WalsukNpcId)));
                s.Receive(SellPick(Slot));
                s.Receive(Amount(Held));
                Leave(s, c, goods, 6);
                s.Receive(MenuPick(1));
            });
            Assert.True(c.Coins == 0, $"the shop paid {c.Coins} for ten and four were there");
            Assert.Equal(4, Count(c, "acorn"));
            Assert.Equal(Refusal, MiniTexts(o)[^1]);
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary>
    /// <b>A sale is otherwise what it was.</b> Three of ten are sold, then the other seven, asking for more than there
    /// are (the count is brought down to what is held); the second lot is moved to another slot while the shop waits,
    /// which changes nothing. The coins are right, the list comes back after each, and only the last one says "You sold".
    /// </summary>
    [Fact]
    public void GoodsStillInTheBagSellAsBefore()
    {
        var (s, o, c) = Seller();
        try
        {
            Task? sale = null;
            OnOwnThread(() =>
            {
                s.WithState(() => sale = s.DlgSell(NpcMob(WalsukNpcId)));
                s.Receive(SellPick(Slot));
                s.Receive(Amount(3));
                s.Receive(MenuPick(1));
                Assert.Equal(((uint)(3 * Price), 7), (c.Coins, Count(c, "acorn")));
                Assert.DoesNotContain(o.BodiesOf(ServerOp.DeleteItem), b => b[1] == (byte)DelReason.Sold);
                Assert.Equal(3, o.BodiesOf(ServerOp.Shop).Count);    // the list, the amount, the list again
                Assert.False(sale!.IsCompleted);

                s.Receive(SellPick(Slot));
                s.Receive(Amount(200));
                Assert.Equal($"I'll pay you {7 * Price} gold for that, is it a deal?", Dialogs(o)[^1]);
                s.WithState(() => c.Inventory.Single().Slot = Slot + 2);
                s.Receive(MenuPick(1));
            });
            Assert.Equal((uint)(Held * Price), c.Coins);
            Assert.Empty(c.Inventory);
            var sold = Assert.Single(o.BodiesOf(ServerOp.DeleteItem), b => b[1] == (byte)DelReason.Sold);
            Assert.Equal(Slot + 2 + 1, sold[0]);
            Assert.DoesNotContain(Refusal, MiniTexts(o));
            Assert.Equal("You have nothing I'd buy.", Dialogs(o)[^1]);
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    // ---- the bank ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>The bank stores only goods that are still in the bag.</b> The ten acorns leave the bag while the banker waits
    /// at her list or at her amount. She says RTK's "You do not have what you asked me to hold for you." (<c>player.lua</c>,
    /// <c>showBankDeposit</c>), stores nothing and takes no fee.
    /// </summary>
    [Theory]
    [InlineData(Waiting.List)]
    [InlineData(Waiting.Amount)]
    public void TheBankStoresNothingThatIsNoLongerInTheBag(Waiting at)
    {
        var (s, o, c) = Seller();
        c.Coins = 100;
        var goods = c.Inventory.Single();
        try
        {
            Task? deposit = null;
            OnOwnThread(() =>
            {
                s.WithState(() => deposit = s.BankDepositItem(NpcMob(WalsukNpcId)));
                if (at == Waiting.List) Leave(s, c, goods, Held);
                s.Receive(SellPick(Slot));
                if (at == Waiting.Amount) Leave(s, c, goods, Held);
                s.Receive(Amount(Held));                             // answers nothing if she has refused by now
                s.Receive(Next());                                   // her refusal
            });
            Assert.True(c.BankItems.Count == 0, $"the bank stored {c.BankItems.Sum(b => b.Amount)} that were not there");
            Assert.Empty(c.Inventory);
            Assert.Equal(100u, c.Coins);
            Assert.Equal("You do not have what you asked me to hold for you.", Dialogs(o)[^1]);
            Assert.True(deposit!.IsCompletedSuccessfully, "the deposit is not over");
            Assert.Equal(at == Waiting.List ? 1 : 2, o.BodiesOf(ServerOp.Shop).Count);   // the list, then the amount
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary>
    /// <b>The same for a single item,</b> which the bank stores straight from the list, with no amount to ask.
    /// </summary>
    [Fact]
    public void TheBankStoresNoSingleItemThatIsNoLongerInTheBag()
    {
        var (s, o, c) = Seller(1);
        c.Coins = 100;
        try
        {
            Task? deposit = null;
            OnOwnThread(() =>
            {
                s.WithState(() => deposit = s.BankDepositItem(NpcMob(WalsukNpcId)));
                Leave(s, c, c.Inventory.Single(), 1);
                s.Receive(SellPick(Slot));
                s.Receive(Next());                                   // her refusal
            });
            Assert.True(c.BankItems.Count == 0, "the bank stored an acorn that was not there");
            Assert.Empty(c.Inventory);
            Assert.Equal(100u, c.Coins);
            Assert.Equal("You do not have what you asked me to hold for you.", Dialogs(o)[^1]);
            Assert.True(deposit!.IsCompletedSuccessfully, "the deposit is not over");
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary>
    /// <b>A deposit is otherwise what it was.</b> Three of ten, then all seven that are left: ten in the vault, a tenth
    /// of their price in fees for each lot, rounded up, and the list back after each.
    /// </summary>
    [Fact]
    public void GoodsStillInTheBagAreStoredAsBefore()
    {
        var (s, o, c) = Seller();
        c.Coins = 100;
        try
        {
            OnOwnThread(() =>
            {
                s.WithState(() => _ = s.BankDepositItem(NpcMob(WalsukNpcId)));
                s.Receive(SellPick(Slot));
                s.Receive(Amount(3));
                Assert.Equal((7, 3), (Count(c, "acorn"), c.BankItems.Sum(b => b.Amount)));
                s.Receive(SellPick(Slot));
                s.Receive(Amount(7));
            });
            Assert.Empty(c.Inventory);
            Assert.Equal(Held, c.BankItems.Sum(b => b.Amount));
            Assert.Equal(100 - Fee(3) - Fee(7), (int)c.Coins);
            Assert.Equal(5, o.BodiesOf(ServerOp.Shop).Count);        // list, amount, list, amount, list
            Assert.Empty(Dialogs(o));
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    // ---- hand-ins ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Chu Rua gives the Sea ring for a ginseng that is still there.</b> With it, the ginseng goes and the ring, the
    /// experience and the legend come, as before. With the ginseng gone when her last page is answered: "You cannot do
    /// that.", and none of them.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChuRuaTradesOnlyAGinsengThatIsStillThere(bool held)
    {
        var (s, o, c) = Carrier("young_ginseng");
        try
        {
            uint exp = c.Exp;
            OnOwnThread(() =>
            {
                s.WithState(() => _ = NpcScript.RunAsync(Talk(s, 27), "ChuRuaNpc"));
                Assert.Equal("Returned safe, I hope.", Dialogs(o)[^1]);
                if (!held) Leave(s, c, c.Inventory.Single(), 1);
                for (int i = 0; i < 3; i++) s.Receive(Next());
            });
            Assert.Equal((0, held ? 1 : 0), (Count(c, "young_ginseng"), Count(c, "sea_ring")));
            Assert.Equal(held, c.Exp > exp);
            Assert.Equal(held, c.Legends.Any(l => l.Name == "aided_chu_rua"));
            Assert.Equal(!held, MiniTexts(o).Contains(Refusal));
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary>
    /// <b>The Nameless Hermit gives his shoes for a wine that is still there.</b> With it, the wine goes and the
    /// Traveling shoes come, as before. With the wine gone when the player says "Of course!": "You cannot do that.", and
    /// no shoes.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheHermitTradesOnlyAWineThatIsStillThere(bool held)
    {
        var (s, o, c) = Carrier("aged_wine");
        try
        {
            OnOwnThread(() =>
            {
                s.WithState(() => _ = NpcScript.RunAsync(Talk(s, 44), "NamelessHermitNpc"));
                Assert.Equal("Are you willing to part with that Aged wine?", Dialogs(o)[^1]);
                if (!held) Leave(s, c, c.Inventory.Single(), 1);
                s.Receive(MenuPick(1));                              // Of course!
            });
            Assert.Equal((0, held ? 1 : 0), (Count(c, "aged_wine"), Count(c, "traveling_shoes")));
            Assert.Equal(!held, MiniTexts(o).Contains(Refusal));
            Assert.Equal(held, Dialogs(o)[^1].StartsWith("\"Why thank you!", StringComparison.Ordinal));
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary>
    /// <b>Blood forges the Frost sabre from an Ice heart that is still there.</b> With it, the heart goes and the sabre,
    /// the experience and the legend come, as before. With the heart gone when his pages are answered he asks for one
    /// again, as he does of anyone who has paid and has none, and the 100 gold already paid still counts.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BloodForgesOnlyFromAnIceHeartThatIsStillThere(bool held)
    {
        const string paid = "paid_gold_for_frost_sabre";
        var (s, o, c) = Carrier("ice_heart");
        try
        {
            QuestState.Over(c, QuestState.Registry).Set(paid, 1);
            uint exp = c.Exp;
            OnOwnThread(() =>
            {
                s.WithState(() => _ = NpcScript.RunSayAsync(Talk(s, 43), "BloodNpc", "ice beast"));
                Assert.StartsWith("The Sonhi looks surprised.", Dialogs(o)[^1]);
                if (!held) Leave(s, c, c.Inventory.Single(), 1);
                for (int i = 0; i < 2; i++) s.Receive(Next());
            });
            Assert.Equal((0, held ? 1 : 0), (Count(c, "ice_heart"), Count(c, "frost_sabre")));
            Assert.Equal(held, c.Exp > exp);
            Assert.Equal(held, c.Legends.Any(l => l.Name == "defeated_ice_beast"));
            Assert.Equal(held ? 0 : 1, QuestState.Over(c, QuestState.Registry).Get(paid));
            Assert.Equal(!held, Dialogs(o)[^1].StartsWith("The Sonhi seems to be suppressing laughter.", StringComparison.Ordinal));
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    // ---- harness ----------------------------------------------------------------------------------------------------

    private static int Price => Item("acorn").SellPrice;

    /// <summary>A player at Walsuk's with <paramref name="held"/> acorns in one slot and no coins.</summary>
    private (Session S, RecordingOutbound O, Character C) Seller(int held = Held)
    {
        Assert.True(Price > 0, "an acorn has no price, so these facts would prove nothing");
        return Player("Seller", 2, 18, 6, ch => ch.Inventory.Add(new InvItem(Slot, Item("acorn").Id, held)));
    }

    /// <summary>The bank's fee for <paramref name="n"/> acorns: a tenth of their price, rounded up.</summary>
    private static int Fee(int n) => (int)Math.Ceiling(Price * 0.10 * n);

    /// <summary>A level-99 Poet carrying one <paramref name="item"/> and nothing else. Where they stand does not
    /// matter to a scripted conversation.</summary>
    private (Session S, RecordingOutbound O, Character C) Carrier(string item) => Player("Carrier", 2, 18, 6, ch =>
    {
        ch.ClassName = "Poet";
        ch.Level = 99;
        ch.Inventory.Add(new InvItem(Slot, Item(item).Id, 1));
    });

    private NpcContext Talk(Session s, int npcId) => new(s, NpcMob(npcId), Content.NpcById(npcId)!);

    /// <summary><paramref name="n"/> of a stack are no longer the player's.</summary>
    private static void Leave(Session s, Character c, InvItem goods, int n) => s.WithState(() =>
    {
        if (n >= goods.Amount) c.Inventory.Remove(goods);
        else goods.Amount -= n;
    });

    private (Session S, RecordingOutbound O, Character C) Player(string stem, ushort map, ushort x, ushort y,
                                                                Action<Character> configure)
    {
        var info = Content.Maps[map];
        return _fx.PlayerWith($"{stem}{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.MapXs = info.Xs;
            ch.MapYs = info.Ys;
            configure(ch);
        }, map, x, y);
    }

    private static ItemDef Item(string key) => Content.ItemByKey(key) ?? throw new InvalidOperationException($"no item '{key}'");
    private static int Count(Character c, string key) => c.Inventory.Where(i => i.ItemId == Item(key).Id).Sum(i => i.Amount);

    private Mob NpcMob(int npcId)
    {
        var def = Content.NpcById(npcId) ?? throw new InvalidOperationException($"no NPC {npcId}");
        var mob = _fx.World.NpcsNear(def.Map, def.X, def.Y, 0).FirstOrDefault(m => m.NpcDefId == npcId);
        Assert.True(mob is not null, $"NPC {npcId} ({def.Name}) is not placed in the world");
        return mob!;
    }

    private static void OnOwnThread(Action body)
    {
        Exception? fault = null;
        var t = new Thread(() => fault = Record.Exception(body)) { IsBackground = true };
        t.Start();
        Assert.True(t.Join(Bound), "the fact's thread never finished");
        if (fault is not null) ExceptionDispatchInfo.Capture(fault).Throw();
    }

    private static List<string> MiniTexts(RecordingOutbound o) => SpellCastSupport.MiniTexts(o);

    /// <summary>The message or prompt of every NPC box the player was sent (<c>0x30</c>), in order: u16BE length at
    /// [21], ASCII from [23], for a box with a sprite or item head (<c>Session.WriteHead</c>).</summary>
    private static List<string> Dialogs(RecordingOutbound o) =>
        o.BodiesOf(ServerOp.NpcDialog)
         .Select(b => Encoding.ASCII.GetString(b, 23, Math.Min((b[21] << 8) | b[22], b.Length - 23)))
         .ToList();

    /// <summary>The text box's next arrow (<c>0x3A</c>): kind 1, step 2 at [8].</summary>
    private static byte[] Next()
    {
        var body = new byte[10];
        body[0] = 0x01;
        body[8] = 0x02;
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

    /// <summary>A pick in a list drawn from the player's own bag (<c>0x39</c>): the sell tag at [0], the 1-based slot at
    /// [7].</summary>
    private static byte[] SellPick(byte slot)
    {
        var body = new byte[9];
        body[0] = 4;
        body[7] = (byte)(slot + 1);
        return SessionFixture.Frame(ClientOp.ShopReply, body);
    }

    /// <summary>The amount window's answer (<c>0x39</c>): the amount tag at [0], then two length-prefixed strings from
    /// [7], the second the typed number.</summary>
    private static byte[] Amount(int n)
    {
        var typed = Encoding.ASCII.GetBytes(n.ToString());
        var body = new byte[9 + typed.Length];
        body[0] = 3;
        body[8] = (byte)typed.Length;
        typed.CopyTo(body, 9);
        return SessionFixture.Frame(ClientOp.ShopReply, body);
    }
}
