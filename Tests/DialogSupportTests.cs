using Server;
using Shared;
using Tests.Support;
using Xunit;
using static Tests.Support.DialogSupport;

namespace Tests;

/// <summary>
/// <see cref="DialogSupport"/> itself. The NPC facts trust it to send what the client sends and to fail when a
/// conversation goes wrong, and a helper that swallowed a failure would leave every one of them green.
/// </summary>
[Collection("world")]
public sealed class DialogSupportTests
{
    private readonly SessionFixture _fx;

    public DialogSupportTests(SessionFixture fx) => _fx = fx;

    /// <summary>Each frame's body, byte for byte (docs/4.x/Protocol.md §11e has the reply's layout).</summary>
    [Fact]
    public void TheFramesAreTheClientsOwn()
    {
        Assert.Equal("010102030400", Body(ClientOp.ClickInfo, Click(0x01020304)));
        Assert.Equal("00026869", Body(ClientOp.Chat, Say("hi")));
        Assert.Equal("01000000000000000200", Body(ClientOp.NpcDialog, Next()));
        Assert.Equal("020000000000000002010300", Body(ClientOp.NpcDialog, MenuPick(3)));
        Assert.Equal("04000000000000000200026869", Body(ClientOp.NpcDialog, Typed("hi")));
    }

    /// <summary>What the body throws reaches the test, and a body that never ends fails it.</summary>
    [Fact]
    public void AFailureOnTheOtherThreadFailsTheTest()
    {
        var broke = new InvalidOperationException("the body broke");
        Assert.Same(broke, Record.Exception(() => OnOwnThread(() => throw broke)));

        var never = new ManualResetEventSlim();
        try
        {
            var late = Record.Exception(() => OnOwnThread(never.Wait, TimeSpan.FromMilliseconds(1)));
            Assert.Contains("never finished", Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(late).Message);
        }
        finally { never.Set(); }
    }

    /// <summary>A conversation that still waits after its last answer fails the test, and so does one that threw.</summary>
    [Fact]
    public void AConversationThatDoesNotEndWellFailsTheTest()
    {
        var (s, _) = _fx.Player("DialogDriver");
        try
        {
            var waiting = Record.Exception(() => Converse(s, () => new TaskCompletionSource().Task, 2, MenuPick(1)));
            Assert.Contains("still waits after 3 answers", Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(waiting).Message);

            var threw = Record.Exception(() => Converse(s, () => Task.FromException(new InvalidOperationException("the script broke")), 2));
            Assert.Contains("the script broke", Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(threw).Message);
        }
        finally { _fx.World.LeaveMap(s, s.CharMap); }
    }

    /// <summary>A menu is read to its last byte, and a box laid out in a way the decoder does not know fails the test
    /// rather than being left out or misread.</summary>
    [Fact]
    public void ABoxItCannotReadFailsTheTest()
    {
        var box = new byte[] { 2, 2, 0, 0, 0, 9, 1, 1, 0x80, 7, 3, 1, 0x80, 7, 3, 0, 0, 0, 1, 0, 0, 0, 2, (byte)'H', (byte)'i',
                               2, 1, (byte)'A', 2, (byte)'B', (byte)'C' };
        var menu = Assert.Single(Boxes(Sent(box)));
        Assert.Equal((MenuBox, 1, 0x8007, 3, "Hi"), (menu.Kind, menu.Head, menu.Gfx, menu.Color, menu.Text));
        Assert.Equal(new[] { "A", "BC" }, menu.Options);

        var paperdoll = (byte[])box.Clone();
        paperdoll[7] = 0;
        foreach (var unread in new[] { paperdoll, box.Append((byte)0).ToArray(), box[..10] })
            Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(Record.Exception(() => Boxes(Sent(unread))));

        static RecordingOutbound Sent(byte[] body)
        {
            var o = new RecordingOutbound();
            o.Send(SessionFixture.Frame(ServerOp.NpcDialog, body));
            return o;
        }
    }

    private static string Body(byte opcode, byte[] frame)
    {
        var o = new RecordingOutbound();
        o.Send(frame);
        return Convert.ToHexString(Assert.Single(o.BodiesOf(opcode)));
    }
}
