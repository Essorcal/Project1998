using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// #439: what the shutdown flush (<c>World.AutoSaveLoop.SaveAll</c>, <c>TkListener.Shutdown</c>'s only save) counts
/// as saved. The process exits right after it, so "saved" has to mean the row holds the character as it stood at the
/// flush, or later, and everything else has to be counted as lost and named.
///
/// <para>A flush clears the dirty flag at its capture and writes afterwards, so a clean flag does not mean the row is
/// current: the write can still be in flight, or can have failed with the flag not yet put back. The shutdown flush
/// used to trust the flag, and used to ignore a write that failed without throwing.</para>
///
/// <para>Every fact has a <c>World</c> and a database of its own, so each tally is exact. A write is parked by
/// holding the session's write gate from the test thread, and refused by a trigger keyed on the character and its
/// coins, so nothing here waits out the database's busy timeout and no outcome depends on which of two threads runs
/// first.</para>
/// </summary>
[Collection("world")]
public sealed class ShutdownSaveTests : IDisposable
{
    private const ushort Map = 60290;   // no Maps.csv row: nothing spawns here

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static readonly FieldInfo WriteGateField =
        typeof(Session).GetField("_writeGate", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly FieldInfo DirtyField =
        typeof(Session).GetField("_dirty", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private readonly IsolatedDatabase _db = new();
    private readonly World _world;

    public ShutdownSaveTests()
    {
        TestProcessState.LoadContent();   // World's constructor reads the spawn roster out of Content
        _world = new World();             // constructed, never started: no sweep but the ones a fact runs
        Execute("CREATE TABLE refused(username TEXT, coins INTEGER);" +
                "CREATE TRIGGER refuse_row BEFORE UPDATE ON characters WHEN EXISTS (SELECT 1 FROM refused r " +
                "WHERE r.username = NEW.username AND r.coins = json_extract(NEW.json, '$.Coins')) " +
                "BEGIN SELECT RAISE(ABORT, 'test database refuses the write'); END;");
    }

    public void Dispose() => _db.Dispose();

    /// <summary>
    /// The autosave has captured the player's change (which clears the flag) and its write is parked at the gate when
    /// the shutdown flush runs. The flush must not come back before that change is on the row.
    ///
    /// <para>Falsified by <c>FlushAtShutdown</c> as it was, the dirty-gated <c>FlushNow</c>: it returned with the
    /// write still parked, counted one saved, and the row read 1.</para>
    /// </summary>
    [Fact]
    public void AWriteInFlightThatLandsIsWaitedFor()
    {
        var (s, character) = Player("SdParked");
        s.WithState(() => { character.Coins = 2; s.MarkDirty(); });

        var (tally, rowAtReturn, returnedWhileParked) = ShutdownWithASweepParked(s, whileParked: () => { });

        Assert.Equal(2u, rowAtReturn);
        Assert.False(returnedWhileParked, "the shutdown flush returned while the only write was still parked");
        Assert.Equal((1, 0), tally);
    }

    /// <summary>
    /// The same, and the parked write then fails. The shutdown's own write must still go out.
    ///
    /// <para>The database refuses the row the autosave captured (2 coins). The coins move to 3 after that capture,
    /// without <c>MarkDirty</c>, only so the database can tell the two writes apart; the session stays clean, as it
    /// is whenever the shutdown meets a write in flight. The row is 3 whichever of the two waiting threads gets the
    /// gate first: behind the shutdown's newer write, the autosave's is dropped as stale.</para>
    ///
    /// <para>Falsified by the dirty-gated flush: counted one saved, and the row read 1.</para>
    /// </summary>
    [Fact]
    public void AWriteInFlightThatFailsIsReplacedByTheShutdownsOwn()
    {
        var (s, character) = Player("SdParkedFails");
        Refuse(s, coins: 2);
        s.WithState(() => { character.Coins = 2; s.MarkDirty(); });

        var (tally, rowAtReturn, _) = ShutdownWithASweepParked(s, whileParked: () =>
        {
            s.WithState(() => character.Coins = 3);
            Assert.Contains("dirty False", s.DiagState());
        });

        Assert.Equal(3u, rowAtReturn);
        Assert.Equal((1, 0), tally);
    }

    /// <summary>
    /// A write that failed puts the dirty flag back only after it has left the gate, so for a moment the gate is free,
    /// the flag is down and the row is old. Waiting at the gate and then reading the flag would call that saved. The
    /// moment is set up rather than raced for: the autosave's write is refused, and the flag it put back is taken
    /// down again.
    ///
    /// <para>Falsified by the dirty-gated flush, and by one that takes the gate first and then flushes dirty-gated:
    /// each counted one saved, and the row read 1.</para>
    /// </summary>
    [Fact]
    public void AFailedWriteWhoseFlagIsNotBackUpYetIsStillWritten()
    {
        var (s, character) = Player("SdFlagLate");
        Refuse(s, coins: 2);
        s.WithState(() => { character.Coins = 2; s.MarkDirty(); });
        _world.AutoSave.Tick();
        Assert.Contains("dirty True", s.DiagState());   // refused, and marked for retry
        Assert.Equal(1u, Row(s));
        AllowAll();
        DirtyField.SetValue(s, false);

        Assert.Equal((1, 0), _world.AutoSave.SaveAll());
        Assert.Equal(2u, Row(s));
    }

    /// <summary>
    /// A clean session. The shutdown flush writes it and counts it saved. The autosave sweep leaves it alone as it
    /// always has: no write, and no wait at the gate, which this fact holds for the whole sweep. The change is made
    /// without <c>MarkDirty</c>, so the row shows which of the two wrote.
    ///
    /// <para>Falsified by the dirty-gated flush (the row stayed 1 after the shutdown), and by making
    /// <c>FlushNow</c> unconditional (the sweep never finished).</para>
    /// </summary>
    [Fact]
    public void ACleanSessionIsWrittenAtShutdownAndSkippedByTheSweep()
    {
        var (s, character) = Player("SdClean");
        s.WithState(() => character.Coins = 5);
        Assert.Contains("dirty False", s.DiagState());

        bool swept;
        lock (WriteGateField.GetValue(s)!)
        {
            var sweep = Start(() => _world.AutoSave.Tick());
            swept = sweep.Join(Bound);
        }
        Assert.True(swept, "the sweep waited at a clean session's write gate");
        Assert.Equal(1u, Row(s));

        Assert.Equal((1, 0), _world.AutoSave.SaveAll());
        Assert.Equal(5u, Row(s));
    }

    /// <summary>
    /// A write the database refuses reports failure without throwing. At shutdown that is a lost save: counted as
    /// failed, with one Error line naming the character. In the autosave sweep it stays what it was: no line beyond
    /// the store's own, and the session left dirty for the next sweep.
    ///
    /// <para>Falsified by dropping the write's result in <c>FlushIsolated</c>: the tally read one saved, none
    /// failed.</para>
    /// </summary>
    [Fact]
    public void ARefusedWriteIsLostAtShutdownAndRetriedByTheSweep()
    {
        var (s, character) = Player("SdRefused");
        Refuse(s, coins: 2);
        s.WithState(() => { character.Coins = 2; s.MarkDirty(); });

        using var sink = LogLineSink.Acquire();
        _world.AutoSave.Tick();
        Assert.Empty(FlushLines(sink, s));
        Assert.Contains("dirty True", s.DiagState());

        Assert.Equal((0, 1), _world.AutoSave.SaveAll());
        Assert.Equal(1u, Row(s));
        var line = Assert.Single(FlushLines(sink, s));
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Contains("failed at the database — save LOST", line.Line);
    }

    /// <summary>
    /// A capture that throws (NaN karma, which the serializer rejects) on a session nothing has marked dirty. It is
    /// counted as failed, with one Error line carrying the exception, and the row keeps its last good save.
    ///
    /// <para>Falsified by the dirty-gated flush, which never tried and counted one saved.</para>
    /// </summary>
    [Fact]
    public void AThrowingCaptureIsLostEvenOnACleanSession()
    {
        var (s, character) = Player("SdThrows");
        s.WithState(() => { character.Coins = 2; character.Karma = double.NaN; });
        Assert.Contains("dirty False", s.DiagState());

        using var sink = LogLineSink.Acquire();
        Assert.Equal((0, 1), _world.AutoSave.SaveAll());
        Assert.Equal(1u, Row(s));
        var line = Assert.Single(FlushLines(sink, s));
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Contains("threw — save LOST", line.Line);
        Assert.Contains(nameof(ArgumentException), line.Line);
    }

    /// <summary>
    /// A session a newer login replaced, still on its map. Its kick wrote the row, so it counts as saved, and the
    /// shutdown flush, unconditional or not, writes nothing over that row.
    ///
    /// <para>Falsified by deleting the <c>_replaced</c> check from <c>CaptureAndWrite</c>: the row read 9.</para>
    /// </summary>
    [Fact]
    public void AReplacedSessionCountsAsSavedAndWritesNothing()
    {
        var (s, character) = Player("SdReplaced");
        s.WithState(() => character.Coins = 2);
        Assert.True(s.KickForReplacement());
        s.WithState(() => { character.Coins = 9; s.MarkDirty(); });

        Assert.Equal((1, 0), _world.AutoSave.SaveAll());
        Assert.Equal(2u, Row(s));
    }

    /// <summary>
    /// A session that holds its account's slot but has not entered the world has no character to save. It is on no
    /// map, so it is in neither count, and its flush writes nothing.
    ///
    /// <para>Falsified by taking the <c>_enteredWorld</c> check out of <c>FlushAtShutdown</c>: a row of defaults
    /// was written.</para>
    /// </summary>
    [Fact]
    public void ASessionThatNeverEnteredTheWorldIsInNeitherCount()
    {
        var arriving = new Session(new RecordingOutbound("recorder:SdArriving"), 2005, _db.Store, _world);
        _world.Online.Register(CharacterStore.Key("SdArriving"), arriving, out _);

        Assert.Equal((0, 0), _world.AutoSave.SaveAll());
        Assert.True(arriving.FlushAtShutdown());
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM characters;"));
    }

    /// <summary>
    /// The final tally for a mix, with the two losses first in the walk so the others are counted after them: refused
    /// and throwing are failed; dirty, clean and replaced are saved; still arriving is neither. One line for each loss
    /// and none for the rest.
    ///
    /// <para>Falsified by the flush as it was, which counted four saved and one failed.</para>
    /// </summary>
    [Fact]
    public void TheTallyOfAMixIsRight()
    {
        var (refused, refusedChar) = Player("SdMixRefused");
        var (throws, throwsChar) = Player("SdMixThrows");
        var (dirty, dirtyChar) = Player("SdMixDirty");
        var (clean, cleanChar) = Player("SdMixClean");
        var (replaced, replacedChar) = Player("SdMixReplaced");
        var arriving = new Session(new RecordingOutbound("recorder:SdMixArriving"), 2005, _db.Store, _world);
        _world.Online.Register(CharacterStore.Key("SdMixArriving"), arriving, out _);

        Refuse(refused, coins: 2);
        refused.WithState(() => { refusedChar.Coins = 2; refused.MarkDirty(); });
        throws.WithState(() => { throwsChar.Coins = 2; throwsChar.Karma = double.NaN; throws.MarkDirty(); });
        dirty.WithState(() => { dirtyChar.Coins = 2; dirty.MarkDirty(); });
        clean.WithState(() => cleanChar.Coins = 2);
        replaced.WithState(() => replacedChar.Coins = 2);
        Assert.True(replaced.KickForReplacement());

        using var sink = LogLineSink.Acquire();
        Assert.Equal((3, 2), _world.AutoSave.SaveAll());

        Assert.Equal(new[] { 1u, 1u, 2u, 2u, 2u },
                     new[] { refused, throws, dirty, clean, replaced }.Select(Row).ToArray());
        Assert.Equal(new[] { 1, 1, 0, 0, 0 },
                     new[] { refused, throws, dirty, clean, replaced }.Select(s => FlushLines(sink, s).Count).ToArray());
    }

    // ---- the harness ------------------------------------------------------------------------------------

    /// <summary>A player on this fact's map whose row holds one coin, with nothing pending.</summary>
    private (Session Session, Character Character) Player(string name)
    {
        var character = new Character
        {
            SchemaVersion = Character.CurrentSchemaVersion,
            Id = _world.AllocatePlayerId(),
            Name = name, Map = Map, X = 5, Y = 5, Coins = 1,
        };
        Assert.True(_db.Store.Save(character));
        var session = new Session(new RecordingOutbound($"recorder:{name}"), 2005, _db.Store, _world, character);
        _world.EnterMap(session, Map);
        Assert.Contains("dirty False", session.DiagState());
        return (session, character);
    }

    /// <summary>Run the shutdown flush while the autosave's write of <paramref name="s"/> has been captured and waits
    /// at the write gate, which this thread holds. The gate is let go once the flush has either finished or blocked.
    /// Returns the tally, the coins on the row the moment the flush returned, and whether that was before the gate
    /// was let go.</summary>
    private ((int, int) Tally, uint RowAtReturn, bool ReturnedWhileParked) ShutdownWithASweepParked(
        Session s, Action whileParked)
    {
        (int, int) tally = default;
        uint row = 0;
        bool returned;
        Thread sweep, shutdown;
        lock (WriteGateField.GetValue(s)!)
        {
            sweep = Start(() => _world.AutoSave.Tick());
            Assert.True(SpinWait.SpinUntil(() => !sweep.IsAlive || (Blocked(sweep) && s.DiagState().Contains("dirty False")),
                                           Bound), "the sweep never captured the session");
            Assert.True(sweep.IsAlive, "the sweep finished instead of waiting at the gate");
            whileParked();

            shutdown = Start(() => { tally = _world.AutoSave.SaveAll(); row = Row(s); });
            Assert.True(SpinWait.SpinUntil(() => !shutdown.IsAlive || Blocked(shutdown), Bound),
                        "the shutdown flush neither finished nor blocked");
            returned = !shutdown.IsAlive;
        }
        Assert.True(sweep.Join(Bound), "the sweep never finished");
        Assert.True(shutdown.Join(Bound), "the shutdown flush never finished");
        return (tally, row, returned);
    }

    private static Thread Start(Action body)
    {
        var thread = new Thread(() => body()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    private static bool Blocked(Thread t) => (t.ThreadState & ThreadState.WaitSleepJoin) != 0;

    /// <summary>The flush fence's own lines about one player.</summary>
    private static List<LogLineSink.Entry> FlushLines(LogLineSink sink, Session s) =>
        sink.Lines.Where(l => l.Line.Contains($"flush of '{s.UserKey}'", StringComparison.Ordinal)).ToList();

    /// <summary>The coins on the stored row, read from the database.</summary>
    private uint Row(Session s)
    {
        var load = _db.Store.Load(s.UserKey);
        Assert.Equal(CharacterLoadStatus.Ok, load.Status);
        return Assert.IsType<Character>(load.Character).Coins;
    }

    /// <summary>From here on the database refuses this character's row whenever it carries that many coins.</summary>
    private void Refuse(Session s, uint coins) =>
        Execute($"INSERT INTO refused(username, coins) VALUES('{s.UserKey}', {coins});");

    private void AllowAll() => Execute("DELETE FROM refused;");

    private void Execute(string sql)
    {
        using var cn = _db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Scalar(string sql)
    {
        using var cn = _db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }
}
