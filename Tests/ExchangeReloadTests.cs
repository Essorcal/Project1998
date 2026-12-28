using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// #459: the item table is not under the two monitors an exchange completes under, so an <c>@reload</c> on another
/// thread can land between the question whether everything fits and the move. The exchange is judged and moved by the
/// rows it read once: nothing is cut short and nothing is lost.
/// <para>In the content swappers' collection, because it reloads the real table with two rows changed.</para>
/// </summary>
[Collection("tile-translation")]
public sealed class ExchangeReloadTests : IClassFixture<SessionFixture>
{
    private const byte ExchangeIn = 0x4a, ExchangeOut = 0x42;
    private const ushort Map = 62383;

    private readonly SessionFixture _fx;

    public ExchangeReloadTests(SessionFixture fx) => _fx = fx;

    private static byte[] Be32(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

    private static void Send(Session from, Session to, byte sub, params byte[] tail) =>
        from.Receive(SessionFixture.Frame(ExchangeIn, new[] { sub }.Concat(Be32(to.PlayerId)).Concat(tail).ToArray()));

    /// <summary>Between the question and the move, acorns drop from 201 to a bag to 5 and wine leaves the table. The goods
    /// cross in full all the same: with room for the opener's goods from the start, and with both offers taken out
    /// first (100 of 201 acorns for 60 of 150). The amounts differ, so goods handed back would show.</summary>
    [Theory]
    [InlineData(20, 30, 10, 4)]
    [InlineData(201, 150, 100, 60)]
    public void AReloadBetweenTheQuestionAndTheMoveLosesNothing(int acornsA, int acornsB, int gives, int gets) =>
        WithAnotherTable((acorn, wine, reload) =>
        {
            var (a, outA, charA) = Player(50, new InvItem(0, acorn, acornsA), new InvItem(1, wine, 1, 7));
            var (b, outB, charB) = Player(51, new InvItem(0, acorn, acornsB));
            try
            {
                Send(a, b, 0, 0);
                Send(a, b, 2, 1, (byte)gives, 0);
                Send(a, b, 2, 2, 1, 0);
                Send(b, a, 2, 1, (byte)gets, 0);
                Send(a, b, 5, 0);
                outA.Clear(); outB.Clear();
                bool reloaded = false;
                Session.ExchangeMoveProbeForTest = () => { reload(); reloaded = true; };
                Send(b, a, 5, 0);

                Assert.True(reloaded);
                Assert.Equal(5, Assert.Single(outA.BodiesOf(ExchangeOut))[0]);
                Assert.Equal(5, Assert.Single(outB.BodiesOf(ExchangeOut))[0]);
                var left = Assert.Single(charA.Inventory);
                Assert.Equal((acorn, acornsA - gives + gets), (left.ItemId, left.Amount));
                Assert.Equal(acornsB - gets + gives, charB.Inventory.Single(i => i.ItemId == acorn).Amount);
                var got = charB.Inventory.Single(i => i.ItemId == wine);
                Assert.Equal((1, (ushort)7), (got.Amount, got.Dura));
                Assert.Equal(2, charB.Inventory.Count);
            }
            finally
            {
                Session.ExchangeMoveProbeForTest = null;
                _fx.World.LeaveMap(a, Map);
                _fx.World.LeaveMap(b, Map);
            }
        });

    /// <summary>An offered item whose row is gone by the second confirm cannot be judged or moved: the exchange cancels.</summary>
    [Fact]
    public void AnOfferedItemThatLeftTheTableCancelsTheExchange() => WithAnotherTable((_, wine, reload) =>
    {
        var (a, outA, charA) = Player(50, new InvItem(0, wine, 1, 7));
        var (b, outB, charB) = Player(51);
        try
        {
            Send(a, b, 0, 0);
            Send(a, b, 2, 1, 1, 0);
            Send(a, b, 5, 0);
            reload();
            outA.Clear(); outB.Clear();
            using (var log = LogLineSink.Acquire())
            {
                Send(b, a, 5, 0);
                Assert.Contains("cancelled at the confirm: an offered item is no longer in the item table",
                                log.LineContaining($"'{charA.Name}'"));
            }
            Assert.Equal(4, Assert.Single(outA.BodiesOf(ExchangeOut))[0]);
            Assert.Equal(4, Assert.Single(outB.BodiesOf(ExchangeOut))[0]);
            Assert.Equal((wine, 0), (Assert.Single(charA.Inventory).ItemId, charB.Inventory.Count));
        }
        finally { _fx.World.LeaveMap(a, Map); _fx.World.LeaveMap(b, Map); }
    });

    /// <summary>Runs a fact with the ids of acorn and wine and a reload that caps acorns at 5 and drops the wine row, then
    /// puts the real table back.</summary>
    private static void WithAnotherTable(Action<int, int, Action> fact)
    {
        lock (TestProcessState.Gate)
        {
            TestProcessState.LoadContent();
            int acorn = Content.ItemByKey("acorn")!.Id, wine = Content.ItemByKey("wine")!.Id;
            string dir = Path.Combine(TestProcessState.ScratchDirectory, "exchange-reload-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string stub = Path.Combine(dir, "Items.csv");
            File.WriteAllLines(stub, File.ReadAllLines(Path.Combine(RepoPaths.Root(), "game-data", "Items.csv"))
                .Where(l => !l.StartsWith($"{wine},"))
                .Select(l => l.StartsWith($"{acorn},") ? l.Replace(",201,201,", ",5,5,") : l));
            var previous = Content.Spec(Content.TableId.Items);
            try
            {
                fact(acorn, wine, () =>
                {
                    Content.OverridePathForTests(Content.TableId.Items, stub);
                    Content.Reload();
                    Assert.True(Content.ItemById(acorn)!.CarryCap == 5 && Content.ItemById(wine) is null, "the table did not change");
                });
            }
            finally
            {
                Content.ReplaceSpecForTests(Content.TableId.Items, previous);
                TestProcessState.LoadContent();
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private (Session, RecordingOutbound, Character) Player(int x, params InvItem[] bag) =>
        _fx.PlayerWith($"Reload{Guid.NewGuid():N}"[..12], ch =>
        {
            ch.MapXs = ch.MapYs = 100;
            ch.Hp = ch.MaxHp = 100;
            ch.Inventory.AddRange(bag);
        }, Map, (ushort)x, 50);
}
