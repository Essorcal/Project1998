using System.Runtime.ExceptionServices;
using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// Gan, Lan and Saeroun trade: each had stock and no shop, and a keeper without a shop just stands there.
/// </summary>
[Collection("world")]
public sealed class ShopsAndGatheringTests
{
    private const int Gan = 106, Lan = 233, Saeroun = 320, Quentor = 337;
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

    // ---- harness ----------------------------------------------------------------------------------------------------

    /// <summary>A player beside an NPC the world has placed.</summary>
    private (Session S, RecordingOutbound O, Character C, Mob Npc) At(int npcId, uint coins = 0)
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
