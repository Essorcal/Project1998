using System.Text;
using Protocol.Tk495;
using Server;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A board post and a letter have RTK's limits (<c>rtk/src/map/map.c</c>, <c>boards_post</c> and
/// <c>nmail_write</c>): 52 bytes for the subject and 4,000 for the text, counted as the client sent them. A longer
/// one is refused with "That letter didn't go through." under the failure ack that leaves the compose window open,
/// and nothing is stored. A longer text already stored is shown as its first 4,000 bytes.
///
/// <para>Everything goes through the real <c>0x3B</c> frames (sub-4 post, sub-6 letter, sub-3 read).</para>
/// </summary>
[Collection("world")]
public sealed class PostLimitTests
{
    private const string Refusal = "That letter didn't go through.";

    /// <summary>Boards of this class's own: no other fact posts on them, and each fact takes a fresh one.</summary>
    private static int _board = 0x7C00;
    private static int FreshBoard() => Interlocked.Increment(ref _board);

    private readonly SessionFixture _fx;
    public PostLimitTests(SessionFixture fx) => _fx = fx;

    [Fact]
    public void APostAtTheLimitsIsPostedAndShownWhole()
    {
        using var p = Join("PlmPost");
        int board = FreshBoard();
        string subject = Pattern(52), text = Pattern(4000);

        Assert.Equal(Ack(true, "Your message has been posted."), p.Ask(PostBody(board, subject, text)));

        var stored = Assert.Single(Boards.PostsFor(board));
        Assert.Equal((subject, text), (stored.Topic, stored.Body));
        Assert.Equal((subject, text), Read(p, board, stored.Id));
    }

    /// <summary>One byte over either limit. The empty text and the empty subject show which line comes first: the
    /// limits', as in RTK.</summary>
    [Theory]
    [InlineData(53, 1)]
    [InlineData(255, 1)]
    [InlineData(1, 4001)]
    [InlineData(53, 0)]
    [InlineData(0, 4001)]
    public void APostOverALimitIsRefusedAndNotStored(int subjectLength, int textLength)
    {
        using var p = Join("PlmPost");
        int board = FreshBoard();
        Assert.Equal(Ack(false, Refusal), p.Ask(PostBody(board, Pattern(subjectLength), Pattern(textLength))));
        Assert.Empty(Boards.PostsFor(board));
    }

    /// <summary>A letter at the limits goes to the recipient whole, and so does the sender's kept copy: its
    /// "[To &lt;name&gt;]" takes the subject past 52, and that is not the player's doing.</summary>
    [Fact]
    public void ALetterAtTheLimitsIsSentAndItsKeptCopyIsWhole()
    {
        using var from = Join("PlmFrom");
        using var to = Join("PlmTo");
        string subject = Pattern(52), text = Pattern(4000);

        Assert.Equal(Ack(true, "Your message has been sent."),
            from.Ask(LetterBody(to.Name, subject, text, keepCopy: true)));

        Assert.Equal((subject, text), Read(to, 0, Assert.Single(Mail.InboxFor(to.Name)).Position));
        string copySubject = $"[To {to.Name}] {subject}";
        Assert.True(copySubject.Length > 52);
        Assert.Equal((copySubject, text), Read(from, 0, Assert.Single(Mail.InboxFor(from.Name)).Position));
    }

    /// <summary>One byte over either limit: no letter, and no copy though one was asked for.</summary>
    [Theory]
    [InlineData(53, 1)]
    [InlineData(255, 1)]
    [InlineData(1, 4001)]
    [InlineData(53, 0)]
    [InlineData(0, 4001)]
    public void ALetterOverALimitIsRefusedAndNoCopyIsKept(int subjectLength, int textLength)
    {
        using var from = Join("PlmFrom");
        using var to = Join("PlmTo");
        Assert.Equal(Ack(false, Refusal),
            from.Ask(LetterBody(to.Name, Pattern(subjectLength), Pattern(textLength), keepCopy: true)));
        Assert.Empty(Mail.InboxFor(to.Name));
        Assert.Empty(Mail.InboxFor(from.Name));
    }

    /// <summary>The limits count the bytes sent, spaces at the end included.</summary>
    [Fact]
    public void APostsSpacesCount()
    {
        using var p = Join("PlmPost");
        int board = FreshBoard();
        Assert.Equal(Ack(false, Refusal), p.Ask(PostBody(board, "a" + new string(' ', 52), "Hello")));
        Assert.Equal(Ack(false, Refusal), p.Ask(PostBody(board, "Hello", "a" + new string(' ', 4000))));
        Assert.Empty(Boards.PostsFor(board));
    }

    /// <summary>The same for a letter, whose subject and text the server trims, and the limits' line comes ahead of
    /// the one for a name nobody has.</summary>
    [Fact]
    public void ALettersSpacesCountAndTheLimitComesBeforeTheName()
    {
        using var from = Join("PlmFrom");
        using var to = Join("PlmTo");
        Assert.Equal(Ack(false, Refusal), from.Ask(LetterBody(to.Name, "a" + new string(' ', 52), "Hello", keepCopy: true)));
        Assert.Equal(Ack(false, Refusal), from.Ask(LetterBody(to.Name, "Hello", "a" + new string(' ', 4000), keepCopy: true)));
        Assert.Equal(Ack(false, Refusal), from.Ask(LetterBody("PlmNobodyAtAll", "Hello", Pattern(4001), keepCopy: true)));
        Assert.Equal(Ack(false, "User does not exist."),
            from.Ask(LetterBody("PlmNobodyAtAll", "Hello", Pattern(4000), keepCopy: true)));
        Assert.Empty(Mail.InboxFor(to.Name));
        Assert.Empty(Mail.InboxFor(from.Name));
    }

    [Theory]
    [InlineData(4001)]
    [InlineData(6000)]
    public void AStoredPostOver4000BytesIsShownAsItsFirst4000(int length)
    {
        using var p = Join("PlmPost");
        int board = FreshBoard();
        string text = Pattern(length);
        int id = Boards.Post(board, "Older", "An older post", text, 1, 2).Id;

        Assert.Equal(("An older post", text[..4000]), Read(p, board, id));
        Assert.Equal(text, Boards.Get(board, id)!.Body);   // the stored post is as it was
    }

    /// <summary>A stored letter's text is shown the same way. The row keeps all of it, and opening the letter still
    /// marks it read and hands over what it carries.</summary>
    [Theory]
    [InlineData(4001)]
    [InlineData(6000)]
    public void AStoredLetterOver4000BytesIsShownAsItsFirst4000AndHandsOverItsParcel(int length)
    {
        using var p = Join("PlmTo");
        string text = Pattern(length);
        var fur = Content.ItemByKey("fox_fur")!;
        int position = Mail.Send(p.Name, "Older", "An older letter", text, 1, 2, fur.Id, 3, 0).Position;

        Assert.Equal(("An older letter", text[..4000]), Read(p, 0, position));

        var stored = Mail.Get(p.Name, position)!;
        Assert.Equal(text, stored.Body);
        Assert.True(stored.IsRead);
        Assert.True(stored.Claimed);
        Assert.Equal(3, p.Character.Inventory.Where(i => i.ItemId == fur.Id).Sum(i => i.Amount));
    }

    // ===== players, frames and replies ===============================================================

    private sealed record Player(SessionFixture Fx, Session Session, RecordingOutbound Outbound,
        Shared.Character Character) : IDisposable
    {
        public string Name => Character.Name;

        /// <summary>Send one <c>0x3B</c> body and return the one <c>0x31</c> that answers it.</summary>
        public byte[] Ask(byte[] body)
        {
            Outbound.Clear();
            Session.Receive(SessionFixture.Frame(0x3B, body));
            return Assert.Single(Outbound.BodiesOf(0x31));
        }

        public void Dispose() => Fx.World.LeaveMap(Session, SessionFixture.HomeMap);
    }

    private Player Join(string name)
    {
        var (s, rec, c) = _fx.PlayerWith(name + Guid.NewGuid().ToString("N")[..6], c => c.Level = 99);
        return new Player(_fx, s, rec, c);
    }

    private static byte[] PostBody(int board, string subject, string text)
    {
        byte[] s = Encoding.ASCII.GetBytes(subject), t = Encoding.ASCII.GetBytes(text);
        return new PacketWriter().U8(4).U16BE((ushort)board).U8((byte)s.Length).Bytes(s)
            .U16BE((ushort)t.Length).Bytes(t).ToArray();
    }

    private static byte[] LetterBody(string to, string subject, string text, bool keepCopy)
    {
        byte[] n = Encoding.ASCII.GetBytes(to), s = Encoding.ASCII.GetBytes(subject), t = Encoding.ASCII.GetBytes(text);
        return new PacketWriter().U8(6).U16BE(0).U8((byte)n.Length).Bytes(n).U8((byte)s.Length).Bytes(s)
            .U16BE((ushort)t.Length).Bytes(t).U8((byte)(keepCopy ? 1 : 0)).ToArray();
    }

    private static byte[] Ack(bool ok, string line)
    {
        byte[] m = Encoding.ASCII.GetBytes(line);
        return new PacketWriter().U8(6).U8((byte)(ok ? 1 : 0)).U8((byte)m.Length).Bytes(m).U8(7).ToArray();
    }

    /// <summary>Open a post, or a letter on board 0, and read the reply to its last byte.</summary>
    private static (string Subject, string Text) Read(Player p, int board, int id)
    {
        byte[] b = p.Ask(new PacketWriter().U8(3).U16BE((ushort)board).U16BE((ushort)id).ToArray());
        var r = new PacketReader(b);
        Assert.Equal(board == 0 ? new byte[] { 5, 3, 1 } : new byte[] { 3, 3, 0 }, r.Bytes(3).ToArray());
        Assert.Equal(id, r.U16BE());
        r.Str8();     // the author
        r.Bytes(2);   // month and day
        string subject = Encoding.ASCII.GetString(r.Str8());
        string text = Encoding.ASCII.GetString(r.Bytes(r.U16BE()));
        Assert.Equal(0, r.Remaining);
        return (subject, text);
    }

    /// <summary>A text of <paramref name="length"/> letters that does not repeat within 26, so a cut in the wrong
    /// place shows.</summary>
    private static string Pattern(int length) =>
        string.Concat(Enumerable.Range(0, length).Select(i => (char)('a' + i % 26)));
}
