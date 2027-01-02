using System.Runtime.ExceptionServices;
using System.Text;
using Server;
using Shared;
using Xunit;

namespace Tests.Support;

/// <summary>
/// An NPC conversation as a test holds one: the frames the client sends (a click, a said line, the next arrow, a menu
/// pick, a typed answer), the boxes the player was sent, and a thread of its own to hold it on.
///
/// <para><b>The frames are the 4.95 client's own.</b> docs/4.x/Protocol.md §11e has the layout of the <c>0x3A</c>
/// reply: next is ten bytes and a pick twelve, both with step 2 at [8]. The entity id the client echoes at [1..4] is
/// left 0, since the server does not read it. Some older tests build a reply with no step byte. The server
/// reads the step only of a typed answer (<c>Session.HandleNpcDialog</c>), so those are answered alike.</para>
///
/// <para><b>Nothing here passes over what it does not understand.</b> A box it cannot decode, a menu that was not
/// sent, a label that was not offered, a conversation still waiting and a thread that does not end each fail the
/// test.</para>
/// </summary>
internal static class DialogSupport
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    // ---- what the client sends ----------------------------------------------------------------------------------------

    /// <summary>A click on an entity (<c>0x43</c>): <c>01 id(u32) 00</c>.</summary>
    public static byte[] Click(uint id) => SessionFixture.Frame(ClientOp.ClickInfo,
        new byte[] { 0x01, (byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id, 0x00 });

    public static byte[] Click(Mob npc) => Click(npc.Id);

    /// <summary>Plain speech, or a typed '@' command (<c>0x0E</c>): type 0, the length, the text.</summary>
    public static byte[] Say(string text)
    {
        var t = Encoding.ASCII.GetBytes(text);
        var body = new byte[2 + t.Length];
        body[1] = checked((byte)t.Length);
        t.CopyTo(body, 2);
        return SessionFixture.Frame(ClientOp.Chat, body);
    }

    /// <summary>The text box's next arrow (<c>0x3A</c>): kind 1, step 2 at [8].</summary>
    public static byte[] Next()
    {
        var body = new byte[10];
        body[0] = 0x01;
        body[8] = 0x02;
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }

    /// <summary>A menu pick (<c>0x3A</c>): kind 2, step 2, then 01 and the 1-based row at [10]. The client never sends
    /// row 0, which the server takes as no pick.</summary>
    public static byte[] MenuPick(int row)
    {
        var body = new byte[12];
        body[0] = 0x02;
        body[8] = 0x02;
        body[9] = 0x01;
        body[10] = checked((byte)row);
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }

    /// <summary>The pick of the row labelled <paramref name="label"/> in the newest menu that asks
    /// <paramref name="prompt"/>.</summary>
    public static byte[] MenuPick(RecordingOutbound o, string prompt, string label)
    {
        int row = LastMenu(o, prompt).IndexOf(label) + 1;
        Assert.True(row > 0, $"the menu \"{prompt}\" did not offer {label}");
        return MenuPick(row);
    }

    /// <summary>A submitted input box (<c>0x3A</c>): kind 4, step 2 at [8], the length at [10], the text from [11].</summary>
    public static byte[] Typed(string text)
    {
        var t = Encoding.ASCII.GetBytes(text);
        var body = new byte[11 + t.Length];
        body[0] = 0x04;
        body[8] = 0x02;
        body[10] = checked((byte)t.Length);
        t.CopyTo(body, 11);
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }

    // ---- what the player was sent -------------------------------------------------------------------------------------

    /// <summary>The kinds of box a <c>0x30</c> opens, by its first byte.</summary>
    public const byte TextBox = 0x00, MenuBox = 0x02, InputBox = 0x04;

    /// <summary>One box: its kind, its portrait (head kind, graphic, colour), its message or prompt, and a menu's
    /// labels in order (empty for the other two kinds).</summary>
    public sealed record Box(byte Kind, int Head, int Gfx, int Color, string Text, List<string> Options);

    /// <summary>Every NPC box the player was sent (<c>0x30</c>), in order.</summary>
    public static List<Box> Boxes(RecordingOutbound o) => o.BodiesOf(ServerOp.NpcDialog).Select(Decode).ToList();

    /// <summary>The plain text boxes among them: no menu and no input box.</summary>
    public static List<Box> TextBoxes(RecordingOutbound o) => Boxes(o).Where(b => b.Kind == TextBox).ToList();

    /// <summary>The message or prompt of the last box, whatever its kind.</summary>
    public static string LastText(RecordingOutbound o) => Boxes(o)[^1].Text;

    /// <summary>The labels of the newest menu whose prompt ends with <paramref name="prompt"/>.</summary>
    public static List<string> LastMenu(RecordingOutbound o, string prompt)
    {
        var menu = Boxes(o).LastOrDefault(b => b.Kind == MenuBox && b.Text.EndsWith(prompt, StringComparison.Ordinal));
        Assert.True(menu is not null, $"no menu \"{prompt}\" was sent");
        return menu!.Options;
    }

    /// <summary>The head as <c>Session.WriteHead</c> writes it for a sprite, an item or no portrait (tag 1 at [7]), then
    /// the text's u16BE length at [21] and its ASCII from [23]; a menu adds a count and each label behind its own
    /// length. A player's paperdoll (tag 0) moves everything after it, and no test reads one yet.</summary>
    private static Box Decode(byte[] b)
    {
        string hex = Convert.ToHexString(b);
        Assert.True(b.Length >= 23 && (b[0], b[1]) is (TextBox, 1) or (MenuBox, 2) or (InputBox, 4), $"not an NPC box: {hex}");
        Assert.True(b[7] == 1, $"an NPC box with a paperdoll head, which DialogSupport does not decode: {hex}");
        int at = 23 + ((b[21] << 8) | b[22]);
        string text = Encoding.ASCII.GetString(b, 23, at - 23);
        var options = new List<string>();
        if (b[0] == MenuBox)
            for (int left = b[at++]; left > 0; left--)
            {
                options.Add(Encoding.ASCII.GetString(b, at + 1, b[at]));
                at += 1 + b[at];
            }
        Assert.True(b[0] == InputBox || at == b.Length, $"an NPC box with {b.Length - at} bytes left over: {hex}");
        return new Box(b[0], b[6], (b[8] << 8) | b[9], b[10], text, options);
    }

    // ---- holding the conversation -------------------------------------------------------------------------------------

    /// <summary>Run <paramref name="body"/> on a thread of its own, as the read loop runs a packet. It has no
    /// synchronization context, so a conversation resumes inline on it with each reply, and not on the test runner's.
    /// What the body throws, the test throws; a body that has not ended after thirty seconds fails the test.</summary>
    public static void OnOwnThread(Action body) => OnOwnThread(body, Bound);

    internal static void OnOwnThread(Action body, TimeSpan bound)
    {
        Exception? fault = null;
        var t = new Thread(() => fault = Record.Exception(body)) { IsBackground = true };
        t.Start();
        Assert.True(t.Join(bound), "the conversation's thread never finished");
        if (fault is not null) ExceptionDispatchInfo.Capture(fault).Throw();
    }

    /// <summary>Hold one conversation to its end: start it inside the player's monitor, as the read loop does, give
    /// <paramref name="answers"/> in order, then up to <paramref name="nexts"/> next arrows. It stops as soon as the
    /// conversation is over, and one that failed or still waits fails the test. Call it inside
    /// <see cref="OnOwnThread(Action)"/>.</summary>
    public static void Converse(Session s, Func<Task> start, int nexts, params byte[][] answers)
    {
        Task? flow = null;
        s.WithState(() => { flow = start(); });
        foreach (var answer in answers.Concat(Enumerable.Range(0, nexts).Select(_ => Next())))
        {
            if (flow!.IsCompleted) break;
            s.Receive(answer);
        }
        Assert.True(flow!.IsCompletedSuccessfully,
                    flow.Exception?.ToString() ?? $"the conversation still waits after {answers.Length + nexts} answers");
    }
}
