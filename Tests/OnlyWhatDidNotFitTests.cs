using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// When only a part of a stack fits in the bag, that part goes in and the rest, no more, lies on the ground. RTK's rule:
/// <c>pc_additem</c> (<c>rtk/src/map/pc.c</c>) lowers the stack by what it placed and hands what is left to
/// <c>pc_dropitemfull</c>.
///
/// <para>Each place that hands a player a stack is asked four ways (<see cref="Fit"/>), and each time the bag and the
/// ground together must hold what they held before.</para>
/// </summary>
[Collection("world")]
public sealed class OnlyWhatDidNotFitTests
{
    private const ushort CX = 10, CY = 10;
    private const int Coming = 10;
    private const string Sender = "RestSender";
    private static int _serial;

    private readonly SessionFixture _fx;

    public OnlyWhatDidNotFitTests(SessionFixture fx) => _fx = fx;

    /// <summary>How much of the ten that come will fit.</summary>
    public enum Fit
    {
        /// <summary>Five: an item the bag may hold twenty of, and it holds fifteen. There are free slots.</summary>
        UpToTheLimit,

        /// <summary>Five: no free slot, and one stack that has room for five more.</summary>
        IntoOneStack,

        /// <summary>None: no free slot, and that stack is full.</summary>
        None,

        /// <summary>All ten.</summary>
        All,
    }

    /// <summary>The ordinary pickup, of one stack (<c>,</c>) and of everything on the tile (Shift+<c>,</c>). What is left
    /// keeps its name, durability and owner.</summary>
    [Theory]
    [InlineData(Fit.UpToTheLimit, false)]
    [InlineData(Fit.UpToTheLimit, true)]
    [InlineData(Fit.IntoOneStack, false)]
    [InlineData(Fit.IntoOneStack, true)]
    [InlineData(Fit.None, false)]
    [InlineData(Fit.None, true)]
    [InlineData(Fit.All, false)]
    [InlineData(Fit.All, true)]
    public void APickupLeavesOnlyWhatDidNotFit(Fit fit, bool everything)
    {
        using var p = new Scene(_fx, fit, name: "Kept");
        p.Lay(CX, CY);
        p.Session.Receive(SessionFixture.Frame(ClientOp.Pickup, new[] { (byte)(everything ? 1 : 0) }));
        p.AssertRest(CX, CY);
    }

    /// <summary>F1's recovery of a death pile. What is left is the same pile on the same tile, still its owner's for the
    /// rest of its time.</summary>
    [Theory]
    [InlineData(Fit.UpToTheLimit)]
    [InlineData(Fit.IntoOneStack)]
    [InlineData(Fit.None)]
    [InlineData(Fit.All)]
    public void ARecoveredPileLeavesOnlyWhatDidNotFit(Fit fit)
    {
        using var p = new Scene(_fx, fit, name: "Kept");
        long until = Environment.TickCount64 + 300_000;
        var pile = p.Lay(CX, CY - 1, g => { g.Looter = p.Session.PileKey; g.LockedUntil = until; });
        p.Session.WithState(() => Assert.Equal(fit == Fit.All ? 1 : 0, p.Session.RecoverDeathPile()));
        var rest = p.AssertRest(CX, CY - 1);
        if (rest is not null)
            Assert.Equal((pile.Id, p.Session.PileKey, until), (rest.Id, rest.Looter, rest.LockedUntil));
    }

    /// <summary>Filch, from the tile ahead. What is left stays on that tile.</summary>
    [Theory]
    [InlineData(Fit.UpToTheLimit)]
    [InlineData(Fit.IntoOneStack)]
    [InlineData(Fit.None)]
    [InlineData(Fit.All)]
    public void FilchLeavesOnlyWhatDidNotFit(Fit fit)
    {
        using var p = new Scene(_fx, fit, name: "Kept");
        p.Lay(CX, CY - 1);
        p.Session.WithState(() => p.Session.LuaFilch());
        p.AssertRest(CX, CY - 1);
    }

    /// <summary>A parcel from the messenger. What does not fit lies at the player's feet, and the messenger says how much
    /// that is when it is only a part.</summary>
    [Theory]
    [InlineData(Fit.UpToTheLimit)]
    [InlineData(Fit.IntoOneStack)]
    [InlineData(Fit.None)]
    [InlineData(Fit.All)]
    public void AParcelDropsOnlyWhatDidNotFit(Fit fit)
    {
        using var p = new Scene(_fx, fit);
        Parcel.Send(p.Name, Sender, p.Item.Id, Coming, 0, "", 1, 1);
        var npc = new Mob(_fx.World.AllocateMobId(), 1, 5, 5, "RestMessenger", 1);
        p.Session.WithState(() => _ = p.Session.ParcelReceiveFlow(npc));

        Assert.Empty(Parcel.ListFor(p.Name));
        p.AssertRest(CX, CY);
        p.AssertSaved();
        string what = $"{p.Item.Name} x{Coming}";
        p.AssertTold(ServerOp.NpcDialog, fit switch
        {
            Fit.All  => $"You receive a parcel from {Sender}: {what}.",
            Fit.None => $"A parcel from {Sender} held {what}, but your pack was full ? it's at your feet.",   // the dash, in ASCII
            _        => $"A parcel from {Sender} held {what}, but your pack was full ? x5 is at your feet.",
        });
    }

    /// <summary>A letter's attachment, taken by reading the letter. What does not fit lies at the player's feet, and the
    /// line under the letter says how much that is when it is only a part.</summary>
    [Theory]
    [InlineData(Fit.UpToTheLimit)]
    [InlineData(Fit.IntoOneStack)]
    [InlineData(Fit.None)]
    [InlineData(Fit.All)]
    public void AnAttachmentDropsOnlyWhatDidNotFit(Fit fit)
    {
        using var p = new Scene(_fx, fit);
        int post = Mail.Send(p.Name, Sender, "Goods", "For you", 1, 1, p.Item.Id, Coming, 0).Position;
        p.Session.Receive(SessionFixture.Frame(0x3B, new byte[] { 3, 0, 0, (byte)(post >> 8), (byte)post }));

        Assert.True(Mail.Get(p.Name, post)!.Claimed);
        p.AssertRest(CX, CY);
        p.AssertSaved();
        string what = $"[Parcel: {p.Item.Name} x{Coming}";
        p.AssertTold(ServerOp.Speech, fit switch
        {
            Fit.All  => $"{what} added to your bag]",
            Fit.None => $"{what} - your bag was full, dropped at your feet]",
            _        => $"{what} - your bag was full, x5 dropped at your feet]",
        });
    }

    /// <summary>An NPC that gives several of an item. What does not fit lies at the player's feet, as in RTK, whose
    /// scripts give with <c>pc_additem</c> too.</summary>
    [Theory]
    [InlineData(Fit.UpToTheLimit)]
    [InlineData(Fit.IntoOneStack)]
    [InlineData(Fit.None)]
    [InlineData(Fit.All)]
    public void AnNpcsGiftOfSeveralDropsWhatDidNotFit(Fit fit)
    {
        using var p = new Scene(_fx, fit);
        p.Session.WithState(() => Assert.True(p.Session.GiveRewardItem(p.Item.Key, Coming)));
        p.AssertRest(CX, CY);
        p.AssertSaved();
    }

    /// <summary>An NPC's gift of one that does not fit is still refused and nothing lies on the ground: the NPC that
    /// reads the answer keeps the item and offers it again (the Mage Stone, Maro's acorn).</summary>
    [Fact]
    public void AnNpcsGiftOfOneIsStillRefused()
    {
        using var p = new Scene(_fx, Fit.None);
        p.Session.WithState(() => Assert.False(p.Session.GiveRewardItem(p.Item.Key, 1)));
        p.AssertNothingCame();
    }

    /// <summary>An engraved parcel that does not fit keeps its engraved name, its durability and its owner on the
    /// ground.</summary>
    [Theory]
    [InlineData(Fit.UpToTheLimit)]
    [InlineData(Fit.IntoOneStack)]
    [InlineData(Fit.None)]
    public void AnEngravedParcelKeepsItsNameOnTheGround(Fit fit)
    {
        using var p = new Scene(_fx, fit, name: "Kept");
        Parcel.Send(p.Name, Sender, p.Item.Id, Coming, 7, "Kept", 1, 1, "Somebody");
        var npc = new Mob(_fx.World.AllocateMobId(), 1, 5, 5, "RestMessenger", 1);
        p.Session.WithState(() => _ = p.Session.ParcelReceiveFlow(npc));
        p.AssertRest(CX, CY);
    }

    /// <summary>The player is told once why something did not fit: the item's limit when that is the reason, the full
    /// bag when that is. RTK's <c>pc_additem</c> says its line after a part went in, too.</summary>
    [Theory]
    [InlineData(Fit.UpToTheLimit, "Ginseng, You can't have more than 20.")]
    [InlineData(Fit.IntoOneStack, "You can't have more.")]
    [InlineData(Fit.None, "You can't have more.")]
    [InlineData(Fit.All, null)]
    public void ThePlayerIsToldWhyItDidNotFit(Fit fit, string? line)
    {
        using var p = new Scene(_fx, fit, name: "Kept");
        p.Lay(CX, CY);
        p.Session.Receive(SessionFixture.Frame(ClientOp.Pickup, new byte[] { 0 }));
        Assert.Equal(line is null ? Array.Empty<string>() : new[] { line }, p.MiniTexts());

        if (fit != Fit.UpToTheLimit) return;
        p.Session.Receive(SessionFixture.Frame(ClientOp.Pickup, new byte[] { 0 }));   // the limit is reached: none fits
        Assert.Equal(new[] { line!, line! }, p.MiniTexts());
    }

    // ---- harness ----------------------------------------------------------------------------------------------------

    /// <summary>One player with a stored row on a content-free map of their own, facing north, with the bag
    /// <see cref="Fit"/> names. Disposing takes them off the map and removes their row, parcels and letters.</summary>
    private sealed class Scene : IDisposable
    {
        private readonly SessionFixture _fx;
        private readonly Fit _fit;
        private readonly ushort _map = SessionFixture.FreshMap();
        private readonly string _custom;
        private readonly RecordingOutbound _out;
        private readonly Character _c;
        private readonly int _held;

        public Scene(SessionFixture fx, Fit fit, string name = "")
        {
            (_fx, _fit, _custom) = (fx, fit, name);
            // A ginseng may be held twenty at a time in all. Pebbles stack to twenty and have no limit over the bag, so
            // with every other slot taken only the one stack's room counts.
            Item = ItemOf(fit == Fit.UpToTheLimit ? "ginseng" : "pebble");
            Assert.Equal((20, fit == Fit.UpToTheLimit ? 20 : 0), (Item.StackCap, Item.CarryCap));
            _held = fit switch { Fit.None => 20, Fit.All => 5, _ => 15 };
            Name = $"Rest{Interlocked.Increment(ref _serial)}";
            (Session, _out, _c) = fx.PlayerWith(Name, c =>
            {
                c.MapXs = c.MapYs = 30;
                c.Inventory.Add(new InvItem(0, Item.Id, _held) { CustomName = name });
                if (fit != Fit.UpToTheLimit)
                    for (int i = 1; i < c.MaxInv; i++) c.Inventory.Add(new InvItem((byte)i, ItemOf("frost_sabre").Id, 1));
            }, _map, CX, CY);
            Assert.True(fx.Store.SaveMany(new[] { _c }));
        }

        public string Name { get; }
        public ItemDef Item { get; }
        public Session Session { get; }

        /// <summary>Ten of the item on the ground, with a name, a durability and an owner of their own.</summary>
        public GroundItem Lay(int x, int y, Action<GroundItem>? shape = null)
        {
            var g = new GroundItem
            {
                Id = _fx.World.AllocateItemId(), ItemId = Item.Id, X = (ushort)x, Y = (ushort)y, Amount = Coming,
                Graphic = Item.Icon, Dura = 7, CustomName = _custom, Owner = "Somebody",
            };
            shape?.Invoke(g);
            _fx.World.DropItem(_map, g);
            return g;
        }

        /// <summary>The bag took what fits and the rest, if any, is one stack on (x,y). Returns that stack.</summary>
        public GroundItem? AssertRest(int x, int y)
        {
            int fits = _fit switch { Fit.None => 0, Fit.All => Coming, _ => 5 };
            var ground = _fx.World.ItemsOn(_map);
            Assert.Equal((_held + fits, Coming - fits), (Held(_c), ground.Sum(g => g.Amount)));
            if (fits == Coming) { Assert.Empty(ground); return null; }
            var rest = Assert.Single(ground);
            Assert.Equal((Item.Id, x, y, Item.Icon, _custom), (rest.ItemId, rest.X, rest.Y, rest.Graphic, rest.CustomName));
            if (_custom.Length > 0) Assert.Equal((7, "Somebody"), (rest.Dura, rest.Owner));
            return rest;
        }

        /// <summary>The bag is as it was and nothing lies on the ground.</summary>
        public void AssertNothingCame() => Assert.Equal((_held, 0), (Held(_c), _fx.World.ItemsOn(_map).Length));

        /// <summary>The stored row holds the same bag.</summary>
        public void AssertSaved() => Assert.Equal(Held(_c), Held(_fx.Store.Load(Name).Character!));

        /// <summary>One frame of <paramref name="op"/> ends with <paramref name="text"/>.</summary>
        public void AssertTold(byte op, string text)
        {
            var said = _out.BodiesOf(op).Select(b => Encoding.ASCII.GetString(b)).ToList();
            Assert.True(said.Count(t => t.TrimEnd('\0').EndsWith(text, StringComparison.Ordinal)) == 1,
                        $"not said once: {text} | said: {string.Join(" | ", said)}");
        }

        public string[] MiniTexts() => SpellCastSupport.MiniTexts(_out).ToArray();

        private int Held(Character c) => c.Inventory.Where(i => i.ItemId == Item.Id).Sum(i => i.Amount);

        public void Dispose()
        {
            _fx.World.LeaveMap(Session, _map);
            using var cn = Db.Open();
            foreach (string sql in new[] { "DELETE FROM parcels WHERE recipient=$n COLLATE NOCASE;",
                                           "DELETE FROM mail_posts WHERE recipient=$n COLLATE NOCASE;",
                                           "DELETE FROM characters WHERE username=$n COLLATE NOCASE;" })
            {
                using var cmd = cn.CreateCommand();
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$n", Name);
                cmd.ExecuteNonQuery();
            }
        }
    }

    private static ItemDef ItemOf(string key) => Content.ItemByKey(key) ?? throw new InvalidOperationException($"no item '{key}'");
}
