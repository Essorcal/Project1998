using System.Text;
using Protocol.Tk495;
using Server;
using Shared;
using Xunit;

namespace Tests.Support;

/// <summary>
/// One <see cref="World"/> and as many socket-free <see cref="Session"/>s as a test wants — the setup half of
/// the seam added for #27.
///
/// <para>The World is CONSTRUCTED and never started: no tick thread, no autosave sweep, no watchdog, no
/// restart ladder, no status writer (those are the host's, <c>TkListener.StartWorld</c>). Nothing in this
/// process moves unless a test moves it, so an assertion cannot race the world. It is shared across the
/// collection because building one walks the whole spawn roster, and it is a class fixture rather than a
/// static so xUnit — not a hand-rolled double-checked lock — owns when it is built.</para>
///
/// <para>The character store is the redirected test one (#23: <c>TestProcessState</c> points
/// <c>P1998_STATE</c> at a temp directory before anything loads), so a session that autosaves cannot reach
/// the live store.</para>
/// </summary>
public sealed class SessionFixture
{
    /// <summary>Kugnae, inside Ironheart's Home — the tile a brand new character starts on. Chosen for the
    /// obvious reason: it is a small indoor map with nothing spawning on it, so entering it does not drag a
    /// hunting map's worth of mobs into a trade test.</summary>
    public const ushort HomeMap = 36;

    public World World { get; }
    public CharacterStore Store { get; }

    public SessionFixture()
    {
        TestProcessState.LoadContent();   // World's constructor builds its spawn roster from Content
        World = new World();
        Store = new CharacterStore(Path.Combine(TestProcessState.StateDirectory, "chars"));
    }

    /// <summary>A map number no other fact has stood anyone on, with no Maps.csv row. For a fact that pays
    /// experience: a player this fixture made stays on their tile after their fact ends, and an award is refused
    /// while another living player shares the receiver's tile (#442), so the default tile pays only its first
    /// visitor.</summary>
    public static ushort FreshMap() => (ushort)Interlocked.Increment(ref _freshMap);
    private static int _freshMap = 64_199;

    /// <summary>A session with no socket, standing on <paramref name="map"/> and registered with the world so
    /// the id lookups handlers do (<c>World.Online.ById</c>) can find it. Returns its recorder with the
    /// world-entry chatter already cleared, so a test sees only what its own packet caused.</summary>
    public (Session session, RecordingOutbound outbound) Player(
        string name, ushort map = HomeMap, ushort x = 5, ushort y = 10)
    {
        var (session, outbound, _) = PlayerWith(name, _ => { }, map, x, y);
        return (session, outbound);
    }

    /// <summary>The same session, plus the <see cref="Character"/> behind it and a hook to shape that
    /// character BEFORE the session is built — stats, gear, position. A test that asserts on damage needs
    /// both halves: the hook to set up an HP pool and an AC worth netting, and the character itself to read
    /// the HP back (the session deliberately exposes no setter for it).
    /// <para><paramref name="port"/> picks which client the session speaks to: 2005 is 4.95 (V495) and 2006
    /// is 5.33 (V533). It defaults to the 4.95 port the existing wire tests pin; pass 2006 to assert that a
    /// layout is genuinely version-independent rather than merely untested on the other client.</para></summary>
    public (Session session, RecordingOutbound outbound, Character character) PlayerWith(
        string name, Action<Character> configure, ushort map = HomeMap, ushort x = 5, ushort y = 10,
        int port = 2005)
    {
        var character = new Character
        {
            SchemaVersion = Character.CurrentSchemaVersion,
            Id = World.AllocatePlayerId(),
            Name = name,
            Map = map,
            X = x,
            Y = y,
        };
        // "Listen to advice" (0x1b sub-4) OFF, where a real fresh character has it ON. World.FlushTick sends
        // every player with it on a 0x0A type-11 hint whenever the beat counter is a multiple of AdviceTicks
        // (2702 beats at 333 ms, ~15 minutes; FlushTickForTest at such a count sends it too, and 0 is one).
        // On a live server that counter is a clock. On the shared test World it is not: it counts every beat
        // every earlier fact drove, the race facts' free-running tick threads included, so which fact owns
        // the next multiple changes from run to run. A fact that compares a whole frame stream across beats
        // then gets one extra 0x0A in one arm and not the other — the TickSweepSkipTests sequence-fact
        // flake. A fact that wants the hint turns the bit back on in its configure.
        character.SettingFlags &= ~Character.SettingBit(4);
        configure(character);

        var outbound = new RecordingOutbound($"recorder:{name}");
        // The port is what tags the session's ClientVersion: 2005 -> V495, 2006 -> V533 (ChannelPorts).
        var session = new Session(outbound, port, Store, World, character);
        World.EnterMap(session, map);
        outbound.Clear();
        return (session, outbound, character);
    }

    /// <summary>Frame a client-&gt;server packet the way the client does: encrypt the body with the login-key
    /// cipher, then wrap it in <c>AA | len | op | inc</c>. Handed to <c>Session.Receive</c>, this is the same
    /// byte sequence the read loop would have pulled off a socket.</summary>
    public static byte[] Frame(byte opcode, byte[] body, byte inc = 0) =>
        TkPacket.Build(opcode, inc, TkCrypt.Crypt(body, inc, TkCrypt.LoginKey));

    /// <summary>The profile window's "Group" button aimed at <paramref name="name"/>: the real
    /// <c>0x2E</c> invite frame, body = <c>nameLen(u8) name[nameLen]</c>.</summary>
    public static byte[] PartyInviteFrame(string name)
    {
        byte[] n = Encoding.ASCII.GetBytes(name);
        byte[] body = new byte[n.Length + 1];
        body[0] = (byte)n.Length;
        n.CopyTo(body, 1);
        return Frame(ClientOp.PartyInvite, body);
    }

    /// <summary>Shift+G, the "Join a group" toggle (<c>0x1B</c> sub-<c>0x02</c>). In a party this is the
    /// native LEAVE gesture; out of one it flips the willingness flag an inviter's gate reads.</summary>
    public static byte[] GroupToggleFrame() => Frame(ClientOp.Setting, new byte[] { 0x02 });

    /// <summary><paramref name="inviter"/> invites <paramref name="member"/> through the real invite frame,
    /// on the calling thread — <c>Session.Receive</c> -&gt; <c>Handle</c> -&gt; <c>WithState(Dispatch)</c>
    /// -&gt; <c>HandlePartyInvite</c>, exactly the shape the read loop produces. Promoted out of
    /// <c>GroupKillExpMonitorTests</c> so the party-race facts drive the same path.</summary>
    public static void FormParty(Session inviter, Session member) =>
        inviter.Receive(PartyInviteFrame(member.CharName));
}

/// <summary>Everything sharing the one unstarted World runs in this collection, so tests never mutate the
/// same map from two threads.</summary>
[CollectionDefinition("world")]
public sealed class WorldCollection : ICollectionFixture<SessionFixture> { }
