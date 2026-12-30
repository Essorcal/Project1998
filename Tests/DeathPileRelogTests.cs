using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A death pile stays its owner's for its 300 seconds, over a logout and a login (the project owner, 2026-12-29, "Fix it, as
/// RTK": "The pile stays yours for its 5 minutes, relog or not.").
///
/// <para>RTK locks each stack to <c>player.ID</c> (<c>rtklua/Accepted/player.lua:4195</c>), the character's own id from its
/// row (<c>rtk/src/map/intif.c:180</c>), and <c>canLoot</c> (<c>:5077</c>) and <c>isYours</c> (<c>:5114</c>) compare that. Here
/// the pile was locked to the entity id, which every login makes anew, so after a relog F1 found nothing, the owner's own
/// pickup was refused as somebody else's, and once the lock ran out anyone could take it. Nothing said so.</para>
///
/// <para>Everybody here logs in with the real 0x10 arrival and out with the real end of the read loop. The death is a
/// creature's blow. What falls out of the bag is a coin flip a stack, so the bag holds 24 stacks and the facts count what
/// fell. A content-free map outside the instance band, where a death drops things.</para>
/// </summary>
[Collection("world")]
public sealed class DeathPileRelogTests
{
    private const ushort PileMap = 58920;
    private const ushort CX = 10, CY = 10;
    private const uint Purse = 1_000;
    private const int Stacks = 24;

    private static readonly FieldInfo CharField =
        typeof(Session).GetField("_char", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private readonly List<Session> _in = new();

    public DeathPileRelogTests(SessionFixture fx) => _fx = fx;

    /// <summary>The owner takes their whole pile back, coins too, by F1's recovery or an ordinary pickup, whether they
    /// stayed in, logged out and in, or were taken over by a second login of their own. Until then another player gets
    /// nothing of it: a pickup is refused aloud, F1 finds nothing, a Filch comes up empty. The rows with a new login are
    /// red with the pile locked to the entity id; "stayed" is green either way.</summary>
    [Theory]
    [InlineData("stayed", "F1")]
    [InlineData("stayed", "pickup")]
    [InlineData("relog", "F1")]
    [InlineData("relog", "pickup")]
    [InlineData("second login", "F1")]
    [InlineData("second login", "pickup")]
    public void TheOwnerTakesTheirPileBack(string how, string by)
    {
        string name = Name("Own"), thief = Name("Thief");
        Create(name); Create(thief);
        try
        {
            var (owner, _) = LogIn(name);
            var (other, otherOut) = LogIn(thief, CY + 1);
            string key = owner.PileKey;
            DieHere(owner);
            var pile = Lying();
            Assert.All(pile, g => Assert.True(g.Looter == key && g.LockedUntil > Environment.TickCount64));

            if (how != "stayed")
            {
                uint before = owner.PlayerId;
                if (how == "relog") LogOut(owner);
                (owner, _) = LogIn(name);   // a second login kicks the one still in, on its own
                Assert.NotEqual(before, owner.PlayerId);
            }
            Assert.True(owner.IsDead);
            owner.WithState(() => { Assert.True(owner.ReviveInPlace("")); });

            // Another player, from the pile's own tile and from the one beside it.
            Move(owner, CX + 5, CY);
            other.WithState(() => { CharacterOf(other).Dir = 0; other.LuaFilch(); });
            Move(other, CX, CY);
            otherOut.Clear();
            other.Receive(PickUpAll());
            Assert.Contains("That item does not belong to you.", SpellCastSupport.MiniTexts(otherOut));
            other.WithState(() => { Assert.False(other.DeathPileInReach()); Assert.Equal(0, other.RecoverDeathPile()); });
            Assert.Equal(pile.Select(g => g.Id), Lying().Select(g => g.Id));
            Assert.Equal((0u, 0), (CharacterOf(other).Coins, Held(other)));

            Move(other, CX + 5, CY);
            Move(owner, CX, CY);
            if (by == "F1") owner.WithState(() => { Assert.True(owner.DeathPileInReach()); Assert.Equal(pile.Length, owner.RecoverDeathPile()); });
            else owner.Receive(PickUpAll());

            Assert.Empty(Lying());
            Assert.Equal((Purse, Stacks), (CharacterOf(owner).Coins, Held(owner)));
        }
        finally { CleanUp(name, thief); }
    }

    /// <summary>After the 300 seconds the pile is anybody's, and no longer the owner's own: F1 finds nothing, in this login
    /// or the next, and another player's pickup takes all of it. Green before and after.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterTheLockAnyoneMayTakeIt(bool relog)
    {
        string name = Name("Late"), thief = Name("Taker");
        Create(name); Create(thief);
        try
        {
            var (owner, _) = LogIn(name);
            DieHere(owner);
            long now = Environment.TickCount64;
            Assert.All(Lying(), g => Assert.InRange(g.LockedUntil, now + 240_000, now + 300_000));
            int coins = Lying().Single(g => g.ItemId < 0).Amount, items = Lying().Count(g => g.ItemId >= 0);
            if (relog) { LogOut(owner); (owner, _) = LogIn(name); }
            foreach (var g in Lying()) g.LockedUntil = now - 1;

            owner.WithState(() => { Assert.False(owner.DeathPileInReach()); Assert.Equal(0, owner.RecoverDeathPile()); });
            var (other, _) = LogIn(thief);
            other.Receive(PickUpAll());

            Assert.Empty(Lying());
            Assert.Equal(((uint)coins, items), (CharacterOf(other).Coins, Held(other)));
        }
        finally { CleanUp(name, thief); }
    }

    /// <summary>A character deleted within the 300 seconds and another made under the name, however it is spelled, is
    /// somebody else: refused like anyone. Red with the pile locked to the name alone. The first account is dated an hour
    /// back, since the two are otherwise made within one second here, which a character who has logged in and died never
    /// is.</summary>
    [Fact]
    public void ANewCharacterOfTheSameNameDoesNotOwnIt()
    {
        string name = Name("Twice");
        Create(name);
        try
        {
            Sql("UPDATE accounts SET created_utc = created_utc - 3600 WHERE username=$u;", name);
            var (owner, _) = LogIn(name);
            DieHere(owner);
            var pile = Lying();
            LogOut(owner);
            Assert.True(owner.KickForReplacement());   // nothing of the first writes the row again
            Sql("DELETE FROM characters WHERE username=$u;", name);   // as LoginServer/Admin.cs deletes one
            Sql("DELETE FROM accounts WHERE username=$u;", name);

            string again = name.ToUpperInvariant();
            Create(again);
            var (second, secondOut) = LogIn(again);
            Assert.False(second.IsDead);
            secondOut.Clear();
            second.Receive(PickUpAll());

            Assert.Contains("That item does not belong to you.", SpellCastSupport.MiniTexts(secondOut));
            second.WithState(() => { Assert.False(second.DeathPileInReach()); Assert.Equal(0, second.RecoverDeathPile()); });
            Assert.Equal(pile.Select(g => g.Id), Lying().Select(g => g.Id));
        }
        finally { CleanUp(name); }
    }

    /// <summary>What the key rests on: a new password leaves the account's own time alone, so the owner's pile is still
    /// theirs after one.</summary>
    [Fact]
    public void ANewPasswordKeepsTheKey()
    {
        string name = Name("Word");
        Create(name);
        try
        {
            Sql("UPDATE accounts SET created_utc = created_utc - 3600 WHERE username=$u;", name);
            var (first, _) = LogIn(name);
            string key = first.PileKey;
            LogOut(first);
            Accounts.SetPassword(name, Auth.Hash("another"));
            var (next, _) = LogIn(name);
            Assert.NotEqual(0, Accounts.CreatedUtc(name));
            Assert.Equal(key, next.PileKey);
        }
        finally { CleanUp(name); }
    }

    // ===== helpers ==============================================================================================

    private static int _serial;
    private static string Name(string tag) => $"Pile{tag}{Interlocked.Increment(ref _serial)}";

    /// <summary>An item a death can drop, that stacks no higher than its slot here needs.</summary>
    private static ItemDef Bagged => Content.ItemByKey("acorn")!;

    /// <summary>A character's row and account, as the login server makes them.</summary>
    private void Create(string name)
    {
        var c = new Character
        {
            SchemaVersion = Character.CurrentSchemaVersion, Name = name, Map = PileMap, X = CX, Y = CY, MapXs = 30, MapYs = 30,
            Totem = 0, MaxHp = 1_000, Hp = 1_000,
        };
        c.SettingFlags &= ~Character.SettingBit(4);
        Assert.True(_fx.Store.Save(c));
        Accounts.SetPassword(name, Auth.Hash("pile"));
        Assert.True(Accounts.Exists(name));
    }

    /// <summary>A real login, then stood on (<see cref="CX"/>, <paramref name="y"/>).</summary>
    private (Session Session, RecordingOutbound Out) LogIn(string name, int y = CY)
    {
        var o = new RecordingOutbound($"recorder:{name}");
        var s = new Session(o, 2005, _fx.Store, _fx.World);
        s.Receive(Handoff.ArrivalFrame(name, System.Net.IPAddress.None.ToString()));
        Assert.True(s.EnteredWorld, $"the arrival for '{name}' did not enter the world");
        _in.Add(s);
        if (y != CY) Move(s, CX, y);
        return (s, o);
    }

    private static void LogOut(Session s) => s.EndReadLoopAsync(Task.CompletedTask).GetAwaiter().GetResult();

    /// <summary>Fill the purse and the bag, then die to a creature's blow on this tile.</summary>
    private void DieHere(Session s)
    {
        var c = CharacterOf(s);
        s.WithState(() =>
        {
            c.Coins = Purse;
            c.Inventory.Clear();
            for (int i = 0; i < Stacks; i++) c.Inventory.Add(new InvItem { Slot = (byte)i, ItemId = Bagged.Id, Amount = 1 });
        });
        s.ApplyMobHit(new Mob(_fx.World.AllocateMobId(), 1, CX, CY + 1, "Pile maker", 10), 1_000_000);
        Assert.True(s.IsDead);
        Assert.Contains(Lying(), g => g.ItemId < 0);
        Assert.Contains(Lying(), g => g.ItemId == Bagged.Id);
        Assert.Equal((Purse, Stacks), ((uint)(c.Coins + Lying().Where(g => g.ItemId < 0).Sum(g => g.Amount)),
                                       Held(s) + Lying().Count(g => g.ItemId >= 0)));
    }

    private void Move(Session s, int x, int y) => s.WithState(() => { var c = CharacterOf(s); c.X = (ushort)x; c.Y = (ushort)y; });

    private GroundItem[] Lying() => _fx.World.ItemsOn(PileMap);

    private static int Held(Session s) => CharacterOf(s).Inventory.Where(i => i.ItemId == Bagged.Id).Sum(i => i.Amount);

    private static Character CharacterOf(Session s) => (Character)CharField.GetValue(s)!;

    /// <summary>The Shift+, pickup: everything on the tile.</summary>
    private static byte[] PickUpAll() => SessionFixture.Frame(ClientOp.Pickup, new byte[] { 1 });

    private static void Sql(string sql, string name)
    {
        using var cn = Db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$u", Auth.Key(name));
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    /// <summary>Everybody off the map and out of the registry (taking the slot and giving it straight back drops a parked
    /// entry), and the floor cleared.</summary>
    private void CleanUp(params string[] names)
    {
        foreach (var s in _in) _fx.World.LeaveMap(s, PileMap);
        foreach (var name in names)
        {
            _fx.World.Online.Register(CharacterStore.Key(name), _in[0], out _);
            _fx.World.Online.Unregister(CharacterStore.Key(name), _in[0]);
        }
        foreach (var g in Lying())
            while (_fx.World.PickUp(PileMap, g.X, g.Y) is not null) { }
    }
}
