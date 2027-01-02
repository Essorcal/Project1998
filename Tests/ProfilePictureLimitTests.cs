using System.Text;
using Protocol.Tk495;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A profile picture has the 4.95 client's own size as its limit: 2,844 bytes (<c>docs/4.x/Protocol.md</c> §9.5a).
/// A larger one is ignored: the character keeps the picture they have, and the profile text is saved. A larger one
/// already stored is not shown to whoever clicks the character, and the character keeps it.
///
/// <para>Everything goes through the real frames: <c>0x4F</c> saves the profile, <c>0x43</c> is another player's
/// click, <c>0x34</c> is the card it gets, read here to its last byte. Ports 2005 and 2006 are the 4.95 and the 5.33
/// client.</para>
/// </summary>
[Collection("world")]
public sealed class ProfilePictureLimitTests
{
    private const int Limit = 2844;
    private const string Saved = "Your profile has been saved.";

    private readonly SessionFixture _fx;
    public ProfilePictureLimitTests(SessionFixture fx) => _fx = fx;

    /// <summary>A picture at the limit, and a smaller one, is stored and shown whole.</summary>
    [Theory]
    [InlineData(2005, Limit)]
    [InlineData(2006, Limit)]
    [InlineData(2005, 1)]
    public void APictureUpToTheLimitIsSavedAndShown(int port, int length)
    {
        using var owner = Join("PplOwner", port);
        using var viewer = Join("PplViewer", port);
        byte[] picture = Picture(length, 1);

        Assert.Equal(Saved, owner.SaveProfile(picture, "My words"));

        Assert.Equal(picture, owner.Character.ProfilePic);
        Assert.Equal("My words", owner.Character.ProfileText);
        AssertCard(viewer.Click(owner), picture, "My words");
    }

    /// <summary>A larger picture is ignored. The text that follows it is read and saved, the reply is the usual one,
    /// and the card shows the picture from before with the new text.</summary>
    [Theory]
    [InlineData(2005, Limit + 1)]
    [InlineData(2006, Limit + 1)]
    [InlineData(2005, 6000)]
    public void ALargerPictureIsIgnoredAndTheTextIsSaved(int port, int length)
    {
        using var owner = Join("PplOwner", port);
        using var viewer = Join("PplViewer", port);
        byte[] before = Picture(Limit, 1);
        owner.SaveProfile(before, "Old words");

        Assert.Equal(Saved, owner.SaveProfile(Picture(length, 2), "New words"));

        Assert.Equal(before, owner.Character.ProfilePic);
        Assert.Equal("New words", owner.Character.ProfileText);
        AssertCard(viewer.Click(owner), before, "New words");
    }

    /// <summary>A character with no picture still has none after a larger one.</summary>
    [Fact]
    public void ALargerPictureIsNotSavedWhereThereWasNone()
    {
        using var owner = Join("PplOwner", 2005);
        Assert.Equal(Saved, owner.SaveProfile(Picture(Limit + 1, 2), "New words"));
        Assert.Null(owner.Character.ProfilePic);
        Assert.Equal("New words", owner.Character.ProfileText);
    }

    /// <summary>A save with no picture clears the stored one, as it always did.</summary>
    [Fact]
    public void ASaveWithNoPictureClearsTheStoredOne()
    {
        using var owner = Join("PplOwner", 2005);
        using var viewer = Join("PplViewer", 2005);
        owner.SaveProfile(Picture(Limit, 1), "Old words");

        Assert.Equal(Saved, owner.SaveProfile(Array.Empty<byte>(), "New words"));

        Assert.Null(owner.Character.ProfilePic);
        AssertCard(viewer.Click(owner), Array.Empty<byte>(), "New words");
    }

    /// <summary>A larger picture already stored: the card has no picture and is otherwise whole, for another player
    /// and for the owner. The character keeps it.</summary>
    [Theory]
    [InlineData(2005, Limit + 1)]
    [InlineData(2006, Limit + 1)]
    [InlineData(2005, 6000)]
    public void AStoredPictureOverTheLimitIsNotShownAndIsKept(int port, int length)
    {
        using var owner = Join("PplOwner", port);
        using var viewer = Join("PplViewer", port);
        byte[] stored = Picture(length, 3);
        owner.Session.WithState(() =>
        {
            owner.Character.ProfilePic = stored;
            owner.Character.ProfileText = "My words";
        });

        AssertCard(viewer.Click(owner), Array.Empty<byte>(), "My words");
        AssertCard(owner.Click(owner), Array.Empty<byte>(), "My words");
        Assert.Equal(Picture(length, 3), owner.Character.ProfilePic);
    }

    // ===== players, frames and the card ==============================================================

    private sealed record Player(SessionFixture Fx, Server.Session Session, RecordingOutbound Outbound,
        Character Character, int Port) : IDisposable
    {
        /// <summary>Save a profile as the editor does and return the line the player reads.</summary>
        public string SaveProfile(byte[] picture, string text)
        {
            byte[] t = Encoding.ASCII.GetBytes(text);
            Outbound.Clear();
            Session.Receive(SessionFixture.Frame(ClientOp.ChangeProfile, new PacketWriter()
                .U16BE((ushort)picture.Length).Bytes(picture).U8((byte)t.Length).Bytes(t).U8(0).ToArray()));
            byte[] line = Assert.Single(Outbound.BodiesOf(0x02));
            return Encoding.ASCII.GetString(line, 2, line[1]);
        }

        /// <summary>Click a player and read the one card that answers.</summary>
        public Card Click(Player who)
        {
            Outbound.Clear();
            Session.Receive(SessionFixture.Frame(ClientOp.ClickInfo,
                new PacketWriter().U8(1).U32BE(who.Character.Id).ToArray()));
            return ReadCard(Assert.Single(Outbound.BodiesOf(ServerOp.PeerProfile)), Port == 2006);
        }

        public void Dispose() => Fx.World.LeaveMap(Session, SessionFixture.HomeMap);
    }

    private sealed record Card(byte[] Picture, string Text, string[] Legends);

    private Player Join(string name, int port)
    {
        var (s, rec, c) = _fx.PlayerWith(name + Guid.NewGuid().ToString("N")[..6], ch =>
        {
            ch.Legends.Clear();
            ch.Legends.Add(new Legend(1, 2, "A mark"));
        }, port: port);
        return new Player(_fx, s, rec, c, port);
    }

    private static void AssertCard(Card card, byte[] picture, string text)
    {
        Assert.Equal(picture, card.Picture);
        Assert.Equal(text, card.Text);
        Assert.Equal(new[] { "A mark" }, card.Legends);
    }

    /// <summary>The <c>0x34</c> card as each client reads it, to its last byte.</summary>
    private static Card ReadCard(byte[] body, bool v533)
    {
        var r = new PacketReader(body);
        for (int i = 0; i < 5; i++) r.Str8();   // title, clan, clan title, class, name
        r.Bytes(1 + (v533 ? 11 : 7));           // the look
        r.Bytes(v533 ? 5 * 3 : 3 * 2);          // the cells beside it
        r.Str8();                               // what they wear
        r.Bytes(4 + 3);                         // id; group, exchange, nation
        byte[] picture = r.Bytes(r.U16BE()).ToArray();
        string text = Encoding.ASCII.GetString(r.Str8());
        var legends = new string[r.U8()];
        for (int i = 0; i < legends.Length; i++)
        {
            r.Bytes(2);                         // icon and colour
            legends[i] = Encoding.ASCII.GetString(r.Str8());
        }
        if (v533) r.Bytes(1);                   // the backdrop
        Assert.Equal(0, r.Remaining);
        return new Card(picture, text, legends);
    }

    /// <summary><paramref name="length"/> bytes that differ with <paramref name="seed"/> and do not repeat within
    /// 251, so a wrong cut or the wrong picture shows.</summary>
    private static byte[] Picture(int length, int seed) =>
        Enumerable.Range(0, length).Select(i => (byte)((i * 7 + seed) % 251)).ToArray();
}
