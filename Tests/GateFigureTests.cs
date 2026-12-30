using System.Reflection;
using System.Text;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A player who has left for another map is not drawn for those left behind, and is drawn when they come back (the project
/// owner, 2026-12-30, "Fix it").
///
/// <para>The heartbeat reads every map's roster once, then sweeps each viewer. A player who changed maps in between was
/// taken off the viewer's screen (<c>World.LeaveMap</c>) and then drawn again by the sweep, which still had them on its
/// roster. Nothing took that back: the viewer's drawn list held them, so on their return the server took them for drawn and
/// sent nothing, and nobody left behind could see them.</para>
///
/// <para>The map change is run inside the beat, on its thread, after the roster is read and before the first viewer is
/// swept (<c>Session.PeerSweepProbeForTest</c>), so nothing here depends on timing. "Gate" is a real step through a
/// door. That row and the death's trip home need maps the content knows; the others use content-free ones. No other class
/// uses any of them.</para>
/// </summary>
[Collection("world")]
public sealed class GateFigureTests
{
    // Heaven's Servant and Heaven's Hall, whose door (7,14) leads to (9,1) in Warps.csv. No creature or NPC lives on
    // either, so the beats here move nobody that another class looks for.
    private const ushort Servant = 3913, Hall = 3911;
    private const ushort From = 58935, To = 58936;
    private const ushort X = 7, Y = 13;
    private const byte South = 2;
    private const string GmName = "cmdgm";   // the staff name every class that runs a GM command writes

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly MethodInfo EnterMapMethod = typeof(Session).GetMethod("EnterMap", Private)!;
    private static readonly FieldInfo DrawnPeers = typeof(Session).GetField("_drawnPeers", Private)!,
        SummonTarget = typeof(Session).GetField("_pcSpellTarget", Private)!, Out = typeof(Session).GetField("_out", Private)!;

    private readonly SessionFixture _fx;
    private readonly List<(Session Session, Character Character)> _in = new();
    private static int _serial;

    public GateFigureTests(SessionFixture fx)
    {
        _fx = fx;
        lock (TestProcessState.Gate)
        {
            Directory.CreateDirectory(TestProcessState.StateDirectory);
            File.WriteAllText(Path.Combine(TestProcessState.StateDirectory, "gm_accounts.txt"), GmName + "\n");
            StaffAccounts.Load();
        }
    }

    /// <summary>The player leaves inside the beat, by each way there is off a map. Two viewers are left behind. When the
    /// player comes back both are sent them; until then neither has a figure nor an entry in the drawn list. Whoever stands
    /// where the player went sees them there. Red without <c>ShowPlayer</c>'s test of the maps, every row, on the return:
    /// the viewers are sent nothing.</summary>
    [Theory]
    [InlineData("gate")]
    [InlineData("spell or NPC")]
    [InlineData("Summon")]
    [InlineData("GM")]
    [InlineData("death's trip home")]
    public void APlayerWhoLeftInsideTheBeatIsSeenWhenTheyComeBack(string how)
    {
        var (from, to, x, y) = Ends(how);
        var (near, nearSees, _) = Player(from, X - 2, Y);
        var (far, farSees, _) = Player(from, X + 2, Y);
        var (v, _, _) = Player(from, X, Y);
        var (there, thereSees, tc) = Player(to, x - 1, y, how == "GM" ? GmName : null);
        try
        {
            _fx.World.TickOnceForTest();
            Assert.True(Drawn(near, v) && Drawn(far, v));
            Player(from, X, Y - 1);   // an arrival, so the beat sweeps
            nearSees.Clear(); farSees.Clear();

            InsideTheBeat(() => Leave(how, v, there, tc));
            for (int i = 0; i < 3; i++) _fx.World.TickOnceForTest();
            var figures = About(nearSees, v).Concat(About(farSees, v)).Where(s => s != "gone").ToArray();
            var listed = (Drawn(near, v), Drawn(far, v));
            Assert.Equal(new[] { "drawn" }, About(thereSees, v));

            nearSees.Clear(); farSees.Clear();
            Move(v, from, X, Y);
            Assert.Equal(new[] { "drawn" }, About(nearSees, v));
            Assert.Equal(new[] { "drawn" }, About(farSees, v));
            Assert.Empty(figures);
            Assert.Equal((false, false), listed);
        }
        finally { LeaveAll(); }
    }

    /// <summary>The one who leaves inside the beat is a viewer. On the new map they see who is there at once and are drawn
    /// nobody from the old one, and a friend from the old map who follows them is drawn when they arrive. Red without the
    /// test: the friend is drawn on the new map while still on the old one, and sent nothing when they come.</summary>
    [Fact]
    public void AViewerWhoLeftInsideTheBeatIsDrawnNobodyFromTheOldMap()
    {
        var (friend, _, _) = Player(From, X + 1, Y);
        var (v, sees, _) = Player(From, X, Y);
        var (there, _, _) = Player(To, X - 1, Y);
        try
        {
            InsideTheBeat(() => { sees.Clear(); Move(v, To, X, Y); });
            Assert.Equal(new[] { "drawn" }, About(sees, there));
            _fx.World.TickOnceForTest();
            var early = About(sees, friend).Where(s => s != "gone").ToArray();
            bool listed = Drawn(v, friend);

            sees.Clear();
            Move(friend, To, X + 1, Y);
            Assert.Equal(new[] { "drawn" }, About(sees, friend));
            Assert.Empty(early);
            Assert.False(listed);
        }
        finally { LeaveAll(); }
    }

    /// <summary>A refusal made while the viewer was still elsewhere, overtaken by their arrival beside the subject: the
    /// figure is back on the next beat, and nothing is sent on the one after. The viewer's old map is put back for the length
    /// of the draw, since the subject's held monitor lets no arrival finish inside it. Red with a refusal that sends the
    /// removal and leaves the drawn list alone: unseen for good.</summary>
    [Fact]
    public void ARefusalThatWasOvertakenHealsOnTheNextBeat()
    {
        var (viewer, sees, vc) = Player(From, X - 2, Y);
        var (v, _, _) = Player(From, X, Y);
        try
        {
            for (int i = 0; i < 2; i++) _fx.World.TickOnceForTest();
            sees.Clear();
            vc.Map = To;
            viewer.ShowPlayer(v);
            vc.Map = From;
            Assert.Equal(new[] { "gone" }, About(sees, v));
            for (int i = 0; i < 2; i++) _fx.World.TickOnceForTest();
            Assert.Equal(new[] { "gone", "drawn" }, About(sees, v));
        }
        finally { LeaveAll(); }
    }

    /// <summary>Two friends in a group leave one after the other, between beats, with two viewers behind and two ahead. What
    /// each of the six is sent about the travellers is what it always was. "Within the map" goes out of the first two's sight
    /// and back into it. Green before this change and after it.</summary>
    [Theory]
    [InlineData("gate")]
    [InlineData("spell or NPC")]
    [InlineData("Summon")]
    [InlineData("GM")]
    [InlineData("death's trip home")]
    [InlineData("within the map")]
    public void OutsideTheBeatEveryoneSeesWhatTheyDid(string how)
    {
        // A removal goes to everyone on the map that is left, so within one map those at the far end get it too.
        var arrives = how == "within the map" ? new[] { "gone", "drawn" } : new[] { "drawn" };
        var (from, to, x, y) = Ends(how);
        var (_, near, _) = Player(from, X - 2, Y);
        var (_, far, _) = Player(from, X + 2, Y);
        var (a, aSees, _) = Player(from, X, Y);
        var (b, bSees, _) = Player(from, X, Y);
        SessionFixture.FormParty(a, b);
        var (ahead, first, ac) = Player(to, x - 1, y, how == "GM" ? GmName : null);
        var (_, second, _) = Player(to, x + 1, y);
        try
        {
            for (int i = 0; i < 2; i++) _fx.World.TickOnceForTest();
            foreach (var (s, _) in _in) ((RecordingOutbound)Out.GetValue(s)!).Clear();

            foreach (var who in new[] { a, b })
            {
                Leave(how, who, ahead, ac);
                _fx.World.TickOnceForTest();
            }
            foreach (var who in new[] { a, b })
            {
                Assert.Equal(new[] { "gone" }, About(near, who));
                Assert.Equal(new[] { "gone" }, About(far, who));
                Assert.Equal(arrives, About(first, who));
                Assert.Equal(arrives, About(second, who));
            }
            Assert.Equal(arrives, About(aSees, b));
            Assert.Equal(new[] { "gone", "drawn" }, About(bSees, a));

            near.Clear(); far.Clear();
            foreach (var who in new[] { a, b }) Move(who, from, X, Y);
            for (int i = 0; i < 2; i++) _fx.World.TickOnceForTest();
            foreach (var who in new[] { a, b })
            {
                Assert.Equal(arrives, About(near, who));
                Assert.Equal(arrives, About(far, who));
            }
        }
        finally { LeaveAll(); }
    }

    // ===== helpers ==============================================================================================

    private static (ushort From, ushort To, int X, int Y) Ends(string how) => how switch
    {
        "gate" or "death's trip home" => (Servant, Hall, 9, 1),
        "within the map" => (From, From, X + 60, Y),
        _ => (From, To, X, Y),
    };

    /// <summary>Off the map by <paramref name="how"/>, to <see cref="Ends"/>' tile or beside <paramref name="there"/>.</summary>
    private void Leave(string how, Session who, Session there, Character tc)
    {
        var (from, to, x, y) = Ends(how);
        switch (how)
        {
            case "gate": TrapSupport.Walk(who, South); break;
            case "Summon":
                SummonTarget.SetValue(there, who);
                Assert.True(there.LuaSummonTarget(Content.SpellByKey("summon_spell")!));
                break;
            case "GM": there.Receive(ChatFrame($"@bring {who.CharName}")); break;
            case "death's trip home": who.ReviveAt(to, (ushort)x, (ushort)y, "You live again."); break;
            default: Move(who, to, x, y); break;
        }
        Assert.Equal(to, _in.Single(p => p.Session == who).Character.Map);
        Assert.Equal(to, tc.Map);
        if (from != to) Assert.DoesNotContain(who, _fx.World.View(there, from).peers.Select(p => p.Session));
    }

    /// <summary>The move every way off a map ends in, as a door, a scroll, a Gateway or an NPC calls it.</summary>
    private static void Move(Session who, ushort map, int x, int y)
    {
        var size = Content.Maps.TryGetValue(map, out var m) ? (m.Xs, m.Ys) : ((ushort)100, (ushort)100);
        Assert.NotNull(EnterMapMethod.Invoke(who, new object[]
            { map, size.Item1, size.Item2, (ushort)x, (ushort)y, "Gate figure", ArrivalPolicy.Clamp }));
    }

    /// <summary>One beat, with <paramref name="change"/> run in it once: after it has read the rosters, before it has decided
    /// for any viewer.</summary>
    private void InsideTheBeat(Action change)
    {
        int thread = Environment.CurrentManagedThreadId, ran = 0;
        Exception? thrown = null;   // the beat isolates each viewer's sweep, so a throw in here would only be logged
        Session.PeerSweepProbeForTest = () =>
        {
            // The change sweeps too (an arrival does), so the count goes up before it runs.
            if (Environment.CurrentManagedThreadId != thread || ran++ > 0) return;
            try { change(); }
            catch (Exception e) { thrown = e; }
        };
        try { _fx.World.TickOnceForTest(); }
        finally { Session.PeerSweepProbeForTest = null; }
        Assert.True(ran > 0, "the beat swept nobody");
        Assert.True(thrown is null, $"the change threw: {thrown}");
    }

    private static List<string> About(RecordingOutbound sees, Session who) => LogoutFigureTests.About(sees, who);

    private static bool Drawn(Session viewer, Session who) =>
        ((Dictionary<uint, byte>)DrawnPeers.GetValue(viewer)!).ContainsKey(who.PlayerId);

    /// <summary>A command as the read loop runs one: a framed 0x0E chat line.</summary>
    private static byte[] ChatFrame(string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        var body = new byte[2 + bytes.Length];
        body[1] = (byte)bytes.Length;
        bytes.CopyTo(body, 2);
        return SessionFixture.Frame(ClientOp.Chat, body);
    }

    private (Session Session, RecordingOutbound Out, Character Character) Player(ushort map, int x, int y, string? name = null)
    {
        var p = _fx.PlayerWith(name ?? $"GateFig{Interlocked.Increment(ref _serial)}", c =>
        {
            TrapSupport.Size(c, map);
            c.MaxHp = 1_000; c.Hp = 1_000; c.Totem = 0;
        }, map, (ushort)x, (ushort)y);
        _in.Add((p.session, p.character));
        _fx.World.Online.Register(p.session.UserKey, p.session, out _);
        return p;
    }

    private void LeaveAll()
    {
        foreach (var (s, c) in _in)
        {
            _fx.World.LeaveMap(s, c.Map);
            _fx.World.Online.Unregister(s.UserKey, s);
        }
    }
}
