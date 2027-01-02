using System.Reflection;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// What lies on the ground when a stack does not fit, site by site and field by field: the id, the item, the tile, the
/// amount, the condition, the graphic, the engraved name, the owner, the map and the looter lock. And what the bag, the
/// saved row, the log and the player's screen got. The sites differ on purpose, and each row here is one site's own rule:
/// goods taken off the ground go back as they were, the lock of the player's own death pile too, whoever holds the session; goods made for the player are not laid down
/// by a session that is going away.
///
/// <para><see cref="OnlyWhatDidNotFitTests"/> asks how much went where; this class asks what it is.</para>
/// </summary>
[Collection("world")]
public sealed class RestOnTheGroundTests
{
    private const ushort CX = 10, CY = 10;
    private const int Coming = 10;
    private const ushort LaidIcon = 777;      // not the item's own, so a put-back that takes the table's graphic shows
    private static readonly ushort Map = SessionFixture.FreshMap();   // one for the class, swept after each fact
    private static int _serial;

    private static readonly FieldInfo Leaving = Field("_leaving"), Replaced = Field("_replaced");
    private static FieldInfo Field(string name) =>
        typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    public RestOnTheGroundTests(SessionFixture fx) => _fx = fx;

    /// <summary>Every place that fills the bag and lays down the rest, but for a parcel, a letter and F1's recovery
    /// (<see cref="OnlyWhatDidNotFitTests"/>), which do it in their own way.</summary>
    public enum Site { Pickup, PickupAll, Filch, Pilfer, SpellGift, NpcGift }

    /// <summary>Who has the session as the goods come: its player, one who is logging out, one a second login replaced.</summary>
    public enum Who { Here, Leaving, Replaced }

    /// <summary>How many of the ten fit: five up to the item's limit, five into the one stack with room, or none.</summary>
    public enum Fit { UpToTheLimit, IntoOneStack, None }

    private sealed record Rest(uint Id, int ItemId, int X, int Y, int Amount, int Dura, int Graphic, string Name, string Owner,
                               int Map, string Looter, long LockedUntil);

    public static TheoryData<Site, Fit, Who> Rows
    {
        get
        {
            var rows = new TheoryData<Site, Fit, Who>();
            foreach (var site in Enum.GetValues<Site>())
                foreach (var fit in Enum.GetValues<Fit>())
                    foreach (var who in Enum.GetValues<Who>()) rows.Add(site, fit, who);
            return rows;
        }
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public void EachSiteLaysTheRestDownItsOwnWay(Site site, Fit fit, Who who)
    {
        var item = ItemOf(fit == Fit.UpToTheLimit ? "ginseng" : "pebble");      // both twenty to a stack; only ginseng has a limit
        bool offTheGround = site is Site.Pickup or Site.PickupAll or Site.Filch or Site.Pilfer;
        string engraved = offTheGround ? "Kept" : "";
        int held = fit == Fit.None ? 20 : 15, fits = fit == Fit.None ? 0 : 5;
        string name = $"Rog{Interlocked.Increment(ref _serial)}";
        ushort map = Map;
        var (s, o, c) = _fx.PlayerWith(name, c =>
        {
            c.MapXs = c.MapYs = 30;                                             // facing north
            c.Inventory.Add(new InvItem(0, item.Id, held, 3) { CustomName = engraved });
            if (fit != Fit.UpToTheLimit) Fill(c, from: 1);
        }, map, CX, CY);
        try
        {
            Assert.True(_fx.Store.SaveMany(new[] { c }));
            // The stack lies where each site reaches for it. It is the player's own death pile, still locked to them.
            int ahead = site is Site.Filch or Site.Pilfer ? CY - 1 : CY;
            if (offTheGround)
                _fx.World.DropItem(map, new GroundItem
                {
                    Id = _fx.World.AllocateItemId(), ItemId = item.Id, X = CX, Y = (ushort)ahead, Amount = Coming, Dura = 7,
                    Graphic = LaidIcon, CustomName = engraved, Owner = "Somebody", Looter = s.PileKey, LockedUntil = long.MaxValue,
                });
            o.Clear();
            uint last = _fx.World.AllocateItemId();
            using var log = LogLineSink.Acquire();

            s.WithState(() =>
            {
                if (who == Who.Leaving) Leaving.SetValue(s, true);
                if (who == Who.Replaced) Replaced.SetValue(s, 1);
                try { Bring(s, site, item); }
                finally { Leaving.SetValue(s, false); Replaced.SetValue(s, 0); }
            });

            // A spell's gift and Pilfer refuse a session that is going away before they touch anything.
            bool refused = who != Who.Here && site is Site.Pilfer or Site.SpellGift;
            int got = refused ? 0 : fits;
            var bag = c.Inventory.Where(i => i.ItemId == item.Id).Select(i => (i.Slot, i.Amount, i.Dura, i.CustomName, i.Owner));
            Assert.Equal(new[] { ((byte)0, held + got, (ushort)3, engraved, "") }, bag);

            // A gift is saved at once, unless a second login's row stands; what was taken off the ground waits for the autosave.
            bool saved = !offTheGround && !refused && who != Who.Replaced;
            Assert.Equal(saved ? held + got : held,
                         _fx.Store.Load(name).Character!.Inventory.Where(i => i.ItemId == item.Id).Sum(i => i.Amount));

            bool laid = who == Who.Here || site is Site.Pickup or Site.PickupAll or Site.Filch;
            int tile = site == Site.Filch ? ahead : CY;                         // Filch puts it back where it lay
            var want = new List<Rest>();
            if (refused && offTheGround)                                        // never picked up
                want.Add(new Rest(last - 1, item.Id, CX, ahead, Coming, 7, LaidIcon, engraved, "Somebody", map, s.PileKey, long.MaxValue));
            else if (laid && offTheGround)                                      // as it was, its lock too
                want.Add(new Rest(last + 1, item.Id, CX, tile, Coming - fits, 7, LaidIcon, engraved, "Somebody", map, s.PileKey, long.MaxValue));
            else if (laid)                                                      // new goods, at the table's condition
                want.Add(new Rest(last + 1, item.Id, CX, CY, Coming - fits, item.Durability, item.Icon, "", "", map, "", 0));
            Assert.Equal(want, _fx.World.ItemsOn(map).Select(Read));
            Assert.Equal(last + 1 + (laid ? 1u : 0u), _fx.World.AllocateItemId());   // one id spent for one pile

            if (who != Who.Here) return;
            // On the screen: the stack's new count, why no more fitted, then the pile.
            var ops = o.Frames.Select(f => TkPacket.TryParse(f, out var p, out _) ? p.Opcode : (byte)0)
                       .Where(op => op is ServerOp.AddItem or ServerOp.MiniText or ServerOp.CreatureList).ToList();
            var wantOps = new List<byte>();
            if (fits > 0) wantOps.Add(ServerOp.AddItem);
            wantOps.Add(ServerOp.MiniText);
            wantOps.Add(ServerOp.CreatureList);
            Assert.Equal(wantOps, ops);
            Assert.Equal(fit == Fit.UpToTheLimit ? "Ginseng, You can't have more than 20." : "You can't have more.",
                         Assert.Single(SpellCastSupport.MiniTexts(o)));
            if (site == Site.SpellGift)
                Assert.True(log.Has($"      (lua) gave {fits} {item.Key} to '{name}', {Coming - fits} dropped at their feet"));
            if (site == Site.Filch) Assert.True(log.Has($"      Filch(lua) -> grabbed item {item.Id} from ({CX},{ahead})"));
            if (site == Site.Pilfer) Assert.True(log.Has($"      (lua) Pilfer -> took 1 from up to 2 tile(s) ahead of ({CX},{CY})"));
        }
        finally { Clear(s, map); }
    }

    /// <summary>Owner-bound gear. Two come and one slot is free, so one is in the bag and one on the ground. New gear is the
    /// player's own in both places. Gear found on the ground with no owner becomes theirs in the bag only: the one that did
    /// not fit is still nobody's.</summary>
    [Theory]
    [InlineData(Site.Pickup, "")]
    [InlineData(Site.Filch, "")]
    [InlineData(Site.Pilfer, "")]
    [InlineData(Site.SpellGift, null)]
    [InlineData(Site.NpcGift, null)]
    public void BoundGearKeepsItsOwnerRule(Site site, string? groundOwner)
    {
        var item = ItemOf("frost_sabre");
        Assert.True(item.Bonded && !item.Stackable);
        string name = $"Rog{Interlocked.Increment(ref _serial)}";
        ushort map = Map;
        var (s, _, c) = _fx.PlayerWith(name, c => { c.MapXs = c.MapYs = 30; Fill(c, from: 1); }, map, CX, CY);
        try
        {
            if (groundOwner is not null)
                _fx.World.DropItem(map, new GroundItem
                {
                    Id = _fx.World.AllocateItemId(), ItemId = item.Id, X = CX, Y = (ushort)(site == Site.Pickup ? CY : CY - 1),
                    Amount = 2, Dura = 7, Graphic = item.Icon,
                });
            s.WithState(() => Bring(s, site, item, 2));
            ushort dura = groundOwner is null ? item.Durability : (ushort)7;
            var bag = c.Inventory.Single(i => i.ItemId == item.Id);
            Assert.Equal((1, dura, name), (bag.Amount, bag.Dura, bag.Owner));
            var rest = Assert.Single(_fx.World.ItemsOn(map));
            Assert.Equal((1, dura, groundOwner ?? name), (rest.Amount, rest.Dura, rest.Owner));
        }
        finally { Clear(s, map); }
    }

    /// <summary>Goods that carry no condition: a potion an NPC gives has none in the bag and the table's figure on the
    /// ground, where a spell's gift has the table's in both. The two gifts differ, and that stays.</summary>
    [Theory]
    [InlineData(Site.NpcGift, 0)]
    [InlineData(Site.SpellGift, 10)]
    public void TheTwoGiftsDifferInTheBagsCondition(Site site, int inTheBag)
    {
        var item = ItemOf("yellow_potion");
        Assert.Equal((10, 50), (item.Durability, item.CarryCap));
        ushort map = Map;
        var (s, _, c) = _fx.PlayerWith($"Rog{Interlocked.Increment(ref _serial)}", c => c.MapXs = c.MapYs = 30, map, CX, CY);
        try
        {
            s.WithState(() => Bring(s, site, item, 60));
            var bag = Assert.Single(c.Inventory);
            var rest = Assert.Single(_fx.World.ItemsOn(map));
            Assert.Equal((50, inTheBag, 10, 10), (bag.Amount, (int)bag.Dura, rest.Amount, (int)rest.Dura));
        }
        finally { Clear(s, map); }
    }

    /// <summary>What does not fit of a player's own death pile stays reserved for them, until the moment the whole pile was (the
    /// project owner, 2027-01-02; RTK's <c>pc_dropitemfull</c> clears it). Until then another player standing on it reads
    /// "That item does not belong to you." and a Filch comes up empty; the owner takes it the same way again, or with F1's
    /// "Recover Death Pile". Once the time is up anyone may take it. Red with the rest laid down without the lock.</summary>
    [Theory]
    [MemberData(nameof(OwnPiles))]
    public void TheRestOfYourOwnDeathPileStaysYours(Site site, Then then)
    {
        var item = ItemOf("pebble");
        long end = Environment.TickCount64 + 200_000;                           // the time left, not a new five minutes
        var (s, _, c) = Digger(c => { c.Inventory.Add(new InvItem(0, item.Id, 15, 7)); Fill(c, from: 1); }, CY);
        Session? other = null;
        try
        {
            int ahead = site is Site.Filch or Site.Pilfer ? CY - 1 : CY;
            Lay(item, ahead, s.PileKey, end);
            s.WithState(() => Bring(s, site, item));

            var rest = Assert.Single(_fx.World.ItemsOn(Map));
            Assert.Equal((5, s.PileKey, end), (rest.Amount, rest.Looter, rest.LockedUntil));

            var (o2, out2, c2) = Digger(_ => { }, rest.Y);
            other = o2;
            out2.Clear();
            Bring(o2, Site.Pickup, item);
            Assert.Equal("That item does not belong to you.", Assert.Single(SpellCastSupport.MiniTexts(out2)));
            c2.Y = (ushort)(rest.Y + 1);
            o2.WithState(() => Bring(o2, Site.Filch, item));
            Assert.Empty(c2.Inventory);
            Assert.Same(rest, Assert.Single(_fx.World.ItemsOn(Map)));
            c2.Y = rest.Y;

            if (then == Then.AnotherTakesItLater)
            {
                rest.LockedUntil = Environment.TickCount64 - 1;                 // its time is up
                Bring(o2, Site.Pickup, item);
                Assert.Equal((item.Id, 5), (Assert.Single(c2.Inventory).ItemId, c2.Inventory[0].Amount));
            }
            else
            {
                _fx.World.LeaveMap(o2, Map);
                c.Inventory.RemoveAll(i => i.Slot == 1);                        // room for the five
                if (then == Then.TheOwnerRecoversIt) Assert.Equal((true, 1), s.WithState(() => (s.DeathPileInReach(), s.RecoverDeathPile())));
                else if (site == Site.Pilfer) Bring(s, Site.Pickup, item);      // Pilfer laid it at their feet
                else s.WithState(() => Bring(s, site, item));
                Assert.Equal(25, c.Inventory.Where(i => i.ItemId == item.Id).Sum(i => i.Amount));
            }
            Assert.Empty(_fx.World.ItemsOn(Map));
        }
        finally
        {
            if (other is not null) Clear(other, Map);
            Clear(s, Map);
        }
    }

    /// <summary>What becomes of the reserved rest.</summary>
    public enum Then { TheOwnerTakesIt, TheOwnerRecoversIt, AnotherTakesItLater }

    public static TheoryData<Site, Then> OwnPiles
    {
        get
        {
            var rows = new TheoryData<Site, Then>();
            foreach (var site in new[] { Site.Pickup, Site.PickupAll, Site.Filch, Site.Pilfer })
                foreach (var then in Enum.GetValues<Then>()) rows.Add(site, then);
            return rows;
        }
    }

    /// <summary>Goods that are nobody's, or whose reservation has run out, the player's own or another's, go back with none.
    /// Red with the lock copied whatever it says.</summary>
    [Theory]
    [InlineData(Site.Pickup)]
    [InlineData(Site.PickupAll)]
    [InlineData(Site.Filch)]
    [InlineData(Site.Pilfer)]
    public void NothingElseIsReserved(Site site)
    {
        var item = ItemOf("pebble");
        foreach (string whose in new[] { "nobody's", "own", "another's" })
        {
            var (s, _, c) = Digger(c => { c.Inventory.Add(new InvItem(0, item.Id, 15, 7)); Fill(c, from: 1); }, CY);
            try
            {
                string looter = whose switch { "own" => s.PileKey, "another's" => "another@1", _ => "" };
                Lay(item, site is Site.Filch or Site.Pilfer ? CY - 1 : CY, looter, looter.Length == 0 ? 0 : Environment.TickCount64 - 1);
                s.WithState(() => Bring(s, site, item));
                var rest = Assert.Single(_fx.World.ItemsOn(Map));
                Assert.Equal((whose, 5, "", 0L), (whose, rest.Amount, rest.Looter, rest.LockedUntil));
            }
            finally { Clear(s, Map); }
        }
    }

    // ---- harness ----------------------------------------------------------------------------------------------------

    private static void Bring(Session s, Site site, ItemDef item, int amount = Coming)
    {
        switch (site)
        {
            case Site.Pickup:    s.Receive(SessionFixture.Frame(ClientOp.Pickup, new byte[] { 0 })); break;
            case Site.PickupAll: s.Receive(SessionFixture.Frame(ClientOp.Pickup, new byte[] { 1 })); break;
            case Site.Filch:     s.LuaFilch(); break;
            case Site.Pilfer:    s.LuaPilfer(Content.SpellByKey("pilfer")!, 2, "But that would be stealing."); break;
            case Site.SpellGift: s.LuaGiveItem(item.Key, amount); break;
            case Site.NpcGift:   Assert.True(s.GiveRewardItem(item.Key, amount)); break;
        }
    }

    private (Session S, RecordingOutbound Out, Character C) Digger(Action<Character> bag, int y) =>
        _fx.PlayerWith($"Rog{Interlocked.Increment(ref _serial)}", c => { c.MapXs = c.MapYs = 30; bag(c); }, Map, CX, (ushort)y);

    private void Lay(ItemDef item, int y, string looter, long until) =>
        _fx.World.DropItem(Map, new GroundItem
        {
            Id = _fx.World.AllocateItemId(), ItemId = item.Id, X = CX, Y = (ushort)y, Amount = Coming, Dura = 7,
            Graphic = LaidIcon, Looter = looter, LockedUntil = until,
        });

    private static Rest Read(GroundItem g) => new(g.Id, g.ItemId, g.X, g.Y, g.Amount, g.Dura, g.Graphic, g.CustomName, g.Owner,
                                                  g.OnMap, g.Looter, g.LockedUntil);

    /// <summary>Every slot from <paramref name="from"/> on holds something else.</summary>
    private static void Fill(Character c, int from)
    {
        for (int i = from; i < c.MaxInv; i++) c.Inventory.Add(new InvItem((byte)i, ItemOf("wine").Id, 1, 50));
    }

    private void Clear(Session s, ushort map)
    {
        _fx.World.LeaveMap(s, map);
        foreach (var g in _fx.World.ItemsOn(map)) _fx.World.PickUp(map, g.X, g.Y);
        Assert.Empty(_fx.World.ItemsOn(map));
        using var cn = Db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "DELETE FROM characters WHERE username=$n COLLATE NOCASE;";
        cmd.Parameters.AddWithValue("$n", s.CharName);
        cmd.ExecuteNonQuery();
    }

    private static ItemDef ItemOf(string key) => Content.ItemByKey(key) ?? throw new InvalidOperationException($"no item '{key}'");
}
