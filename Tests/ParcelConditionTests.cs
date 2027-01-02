using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// What the messenger's "Send Parcel" (<c>Session.ParcelSendFlow</c>) asks of an item's condition. Only gear and
/// charged goods (wine, pipes) carry one in the bag: those must be untouched, and the refusal names it. Every other
/// kind goes as it is, whatever its table row says, and arrives with the condition it had.
///
/// <para>The goods come into the bag as an NPC's gift does (<c>GiveRewardItem</c>), and the send is driven through the
/// real dialog replies (<c>0x3A</c>).</para>
/// </summary>
[Collection("world")]
public sealed class ParcelConditionTests
{
    private const string Refusal = "Item must be in perfect condition to send. Go and repair it first!";
    private const string Sent = "Your parcel has been sent.";

    private readonly SessionFixture _fx;
    public ParcelConditionTests(SessionFixture fx) => _fx = fx;

    /// <summary>One of each kind that wears nothing down but has a durability in its row: a quiver (type 2, as wine
    /// is, but with no charges), a potion (18) and arrows (23).</summary>
    [Theory]
    [InlineData("spring_quiver")]
    [InlineData("yellow_potion")]
    [InlineData("ranger_arrows")]
    public void GoodsWithNoConditionGoThroughAsTheyAre(string key)
    {
        using var from = Join("PcnFrom");
        using var to = Join("PcnTo");
        var def = Content.ItemByKey(key)!;
        Assert.False(def.IsEquip || def.IsCharged);
        Assert.True(def.Durability > 0);
        from.Given(key);
        ushort held = Assert.Single(from.Character.Inventory).Dura;
        Assert.NotEqual(def.Durability, held);

        from.SendFirstItem(to.Name);

        Assert.Equal(1, from.Shown(Sent));
        Assert.Empty(from.Character.Inventory);
        var parcel = Assert.Single(Parcel.ListFor(to.Name));
        Assert.Equal((def.Id, 1, (int)held), (parcel.ItemId, parcel.Amount, parcel.Dura));

        to.Collect();
        var got = Assert.Single(to.Character.Inventory);
        Assert.Equal((def.Id, 1, held), (got.ItemId, got.Amount, got.Dura));
    }

    /// <summary>Part of a stack: the number asked for leaves, the rest stays, and what arrives joins the stack the
    /// recipient already holds.</summary>
    [Fact]
    public void PartOfAStackArrivesOnTheSameGoods()
    {
        using var from = Join("PcnFrom");
        using var to = Join("PcnTo");
        from.Given("yellow_potion", 7);
        to.Given("yellow_potion", 2);

        from.SendFirstItem(to.Name, amount: 3);
        to.Collect();

        Assert.Equal(1, from.Shown(Sent));
        Assert.Equal(4, Assert.Single(from.Character.Inventory).Amount);
        Assert.Equal(5, Assert.Single(to.Character.Inventory).Amount);
    }

    /// <summary>Gear and charged goods: one point below full is refused with the line it always had, and nothing
    /// leaves the bag or the purse. Untouched, they go.</summary>
    [Theory]
    [InlineData("novice_sword")]
    [InlineData("wine")]
    [InlineData("herb_pipe")]
    public void WornGearAndPartUsedChargedGoodsAreStillRefused(string key)
    {
        using var from = Join("PcnFrom");
        using var to = Join("PcnTo");
        var def = Content.ItemByKey(key)!;
        Assert.True(def.IsEquip || def.IsCharged);
        from.Given(key);
        var held = Assert.Single(from.Character.Inventory);
        uint coins = from.Character.Coins;

        held.Dura = (ushort)(def.Durability - 1);
        from.SendFirstItem(to.Name);
        Assert.Equal((1, 0), (from.Shown(Refusal), from.Shown(Sent)));
        Assert.Same(held, Assert.Single(from.Character.Inventory));
        Assert.Equal(coins, from.Character.Coins);
        Assert.Empty(Parcel.ListFor(to.Name));

        held.Dura = def.Durability;
        from.SendFirstItem(to.Name);
        Assert.Equal((1, 1), (from.Shown(Refusal), from.Shown(Sent)));
        Assert.Equal((int)def.Durability, Assert.Single(Parcel.ListFor(to.Name)).Dura);
    }

    // ===== players and the dialog ====================================================================

    private Player Join(string name)
    {
        var (s, rec, c) = _fx.PlayerWith(name + Guid.NewGuid().ToString("N")[..6], c => c.Coins = 100_000);
        return new Player(_fx, s, rec, c);
    }

    private sealed record Player(SessionFixture Fx, Session Session, RecordingOutbound Outbound, Character Character)
        : IDisposable
    {
        private readonly Mob _npc = new(Fx.World.AllocateMobId(), 1, 5, 5, "ConditionMessenger", 1);
        public string Name => Character.Name;

        /// <summary>An item as an NPC gives it.</summary>
        public void Given(string key, int amount = 1) =>
            Session.WithState(() => Assert.True(Session.GiveRewardItem(key, amount)));

        /// <summary>Send Parcel, "Item", the first item listed, the amount where it is asked for, then the
        /// recipient's name unless the messenger has refused the item, and the last box clicked away.</summary>
        public void SendFirstItem(string to, int? amount = null)
        {
            int refused = Shown(Refusal);
            Run(() => Session.ParcelSendFlow(_npc), () =>
            {
                Session.Receive(Menu(2));
                Session.Receive(Menu(1));
                if (amount is { } n) Session.Receive(Input(n.ToString()));
                if (Shown(Refusal) == refused) Session.Receive(Input(to));
                Session.Receive(Next());
            });
        }

        /// <summary>Receive Parcel, with one waiting.</summary>
        public void Collect() => Run(() => Session.ParcelReceiveFlow(_npc), () => Session.Receive(Next()));

        /// <summary>Start a flow as the messenger's menu does, answer it, and see it end.</summary>
        private void Run(Func<Task> start, Action answer)
        {
            Task? flow = null;
            Session.WithState(() => { flow = start(); });
            answer();
            Assert.True(flow!.IsCompletedSuccessfully, flow.Exception?.ToString() ?? "the flow is still waiting");
        }

        /// <summary>How many text boxes this player was shown that say exactly <paramref name="text"/>: a box
        /// (0x30) ends with its message, after the message's u16BE length.</summary>
        public int Shown(string text)
        {
            byte[] want = Encoding.ASCII.GetBytes(text);
            return Outbound.BodiesOf(ServerOp.NpcDialog).Count(body =>
            {
                int at = body.Length - want.Length;
                return at >= 2 && (body[at - 2] << 8 | body[at - 1]) == want.Length && body.AsSpan(at).SequenceEqual(want);
            });
        }

        public void Dispose() => Fx.World.LeaveMap(Session, SessionFixture.HomeMap);
    }

    /// <summary>The client's "next" on a text box (<c>0x3A</c> kind 1).</summary>
    private static byte[] Next()
    {
        var body = new byte[11];
        body[0] = 0x01;
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }

    /// <summary>A menu pick (<c>0x3A</c> kind 2, the 1-based index at [10]).</summary>
    private static byte[] Menu(byte index)
    {
        var body = new byte[11];
        body[0] = 0x02;
        body[10] = index;
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }

    /// <summary>An input box's answer (<c>0x3A</c> kind 4, a submit).</summary>
    private static byte[] Input(string text)
    {
        byte[] t = Encoding.ASCII.GetBytes(text);
        var body = new byte[11 + t.Length];
        body[0] = 0x04;
        body[8] = 0x02;
        body[10] = (byte)t.Length;
        t.CopyTo(body, 11);
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }
}
