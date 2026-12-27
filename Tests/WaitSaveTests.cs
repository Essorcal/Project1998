using System.Diagnostics;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// #440: a character with a spell wait running is written at least about once a minute while online, dirty or not. A
/// wait is saved as time left, so a row is right only when it is written, and a hard kill gives back every second
/// since. The writes were dirty-gated, so a player who cast and then stood still got the whole of it back. RTK saves
/// every online character every 60 s (<c>rtk/src/map/pc.c:188</c>: <c>pc_starttimer</c> arms <c>pc_savetimer</c> at
/// 60000), and the project owner chose "As RTK, save each 60 s".
///
/// <para>Every fact calls the sweep itself with the clock reading it wants and counts the rows that land, so none of
/// them sleeps and none depends on how fast the machine is. The sweep interval is whatever the test process runs with
/// (<c>Session.AutoSaveMs</c>, 15 s unless configured).</para>
/// </summary>
[Collection("world")]
public sealed class WaitSaveTests : IDisposable
{
    private const string Key = "wait_save_probe";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    /// <summary>The oldest the row's waits may be at a sweep that still leaves them for the next one.</summary>
    private static readonly long LastSkippedAge = Session.WaitSaveMs - Session.AutoSaveMs;

    private readonly SaveScene _scene = new();

    public void Dispose() => _scene.Dispose();

    /// <summary>
    /// The rule on its own, for intervals this process does not run with. A sweep every interval, forever: the row a
    /// sweep finds is never older than 60 s, or than one interval where the interval is longer. And no sweep writes
    /// that could have left it to the next one.
    /// <para>Red with the rule asking only whether the row is 60 s old already: 75 s at the default interval.</para>
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7_000)]
    [InlineData(15_000)]
    [InlineData(25_000)]
    [InlineData(45_000)]
    [InlineData(60_000)]
    [InlineData(90_000)]
    [InlineData(int.MaxValue)]
    public void NoSweepFindsARowOlderThanAMinuteOrOneInterval(int interval)
    {
        long age = 0, oldest = 0;
        for (int sweep = 0; sweep < 200_000; sweep++)
        {
            age += interval;
            oldest = Math.Max(oldest, age);
            bool due = Session.WaitsDue(age, interval);
            Assert.Equal(age + interval > 60_000, due);
            if (due) age = 0;
        }
        Assert.True(oldest <= Math.Max(60_000, interval), $"a sweep found a row {oldest} ms old");
        Assert.True(Session.WaitsDue(50_000, 15_000));   // the 50 s row that the next sweep would find at 65 s
    }

    /// <summary>
    /// A clean player with a wait running. The sweep that finds the row's waits as old as they may get leaves them;
    /// one millisecond older and it writes the row, once, with the time that is left now, and the player stays clean.
    /// <para>Red with a dirty-gated sweep: nothing is written and the row keeps the first write's time.</para>
    /// </summary>
    [Fact]
    public void ACleanPlayersRunningWaitIsWrittenBeforeItIsAMinuteOld()
    {
        var (s, _) = Waiting("WsClean", 600_000);
        long first = _scene.RowWait(s, Key)!.Value, writes = _scene.Writes(s);
        SaveScene.Age(s, LastSkippedAge + 1);
        long captured = SaveScene.CapturedAt(s);

        _scene.World.AutoSave.Tick(captured + LastSkippedAge);
        Assert.Equal(writes, _scene.Writes(s));

        _scene.World.AutoSave.Tick(captured + LastSkippedAge + 1);
        Assert.Equal(writes + 1, _scene.Writes(s));
        Assert.InRange(_scene.RowWait(s, Key)!.Value, SpellCastSupport.AetherLeft(s, Key), first - LastSkippedAge - 1);
        Assert.False(SaveScene.Dirty(s));

        _scene.World.AutoSave.Tick(captured + LastSkippedAge + 1);   // the write starts the count again
        Assert.Equal(writes + 1, _scene.Writes(s));
    }

    /// <summary>
    /// Ten minutes idle, one sweep an interval. Whenever the process is killed, the row gives back no more of the wait
    /// than 60 s (or one interval, if longer): checked just before each sweep, which is when the row is oldest. The
    /// allowance is the real time this fact itself has taken.
    /// <para>Red with a dirty-gated sweep: the row falls behind by the whole ten minutes.</para>
    /// </summary>
    [Fact]
    public void AKillAtAnyMomentGivesBackAtMostAMinute()
    {
        var real = Stopwatch.StartNew();
        var (s, _) = Waiting("WsIdle", 3_600_000);
        for (long idle = 0; idle < 600_000; idle += Session.AutoSaveMs)
        {
            SaveScene.Age(s, Session.AutoSaveMs);
            long behind = _scene.RowWait(s, Key)!.Value - SpellCastSupport.AetherLeft(s, Key);
            Assert.True(behind <= Math.Max(60_000, Session.AutoSaveMs) + real.ElapsedMilliseconds + 50,
                        $"{idle + Session.AutoSaveMs} ms idle: the row is {behind} ms behind");
            _scene.World.AutoSave.Tick();
        }
    }

    /// <summary>
    /// Nobody else is written more often. With no wait, or with one that has run out, an idle clean player's row is left
    /// alone however old it is. The run-out wait stays in the row with what it had left at the last write, which is what a
    /// crash gives back from then on: never more than the row's age when it ran out, so within the same 60 s.
    /// <para>Red without the running test in the sweep's rule.</para>
    /// </summary>
    [Theory]
    [InlineData("no wait")]
    [InlineData("a wait that has run out")]
    public void APlayerWithNoWaitRunningIsNotWritten(string who)
    {
        var (s, _) = who == "no wait" ? _scene.Player("WsNone") : Waiting("WsOut", 100_000);
        long writes = _scene.Writes(s);
        if (who != "no wait")
        {
            SaveScene.Age(s, 50_000);
            _scene.World.AutoSave.Tick(SaveScene.CapturedAt(s) + 50_000);
            Assert.Equal(++writes, _scene.Writes(s));   // still running: written, 50 s left
            SaveScene.Age(s, 50_000);
            Assert.Equal(0, SpellCastSupport.AetherLeft(s, Key));
        }

        _scene.World.AutoSave.Tick(SaveScene.CapturedAt(s) + 60_000);
        _scene.World.AutoSave.Tick(SaveScene.CapturedAt(s) + 86_400_000);

        Assert.Equal(writes, _scene.Writes(s));
        if (who != "no wait") Assert.InRange(_scene.RowWait(s, Key)!.Value, 1, 50_000);
    }

    /// <summary>
    /// A player who is written anyway gets no write on top: dirty and due at once is one write, and each of the other
    /// writers (the player's own flush, a trade's pair save, a claim) starts the count again, so the sweep after it
    /// has nothing to do.
    /// <para>Red, one case each, with that writer not setting <c>_waitsCapturedAt</c>.</para>
    /// </summary>
    [Theory]
    [InlineData("the sweep, dirty")]
    [InlineData("their own flush")]
    [InlineData("a pair save")]
    [InlineData("a pair save, other side")]
    [InlineData("a claim")]
    public void APlayerWrittenAnywayGetsNoExtraWrite(string writer)
    {
        var (s, _) = Waiting("WsActive", 600_000);
        var (peer, _) = _scene.Player("WsPeer");
        SaveScene.Age(s, 50_000);
        long sweepAt = SaveScene.CapturedAt(s) + 50_000, writes = _scene.Writes(s);
        s.WithState(s.MarkDirty);

        switch (writer)
        {
            case "the sweep, dirty": _scene.World.AutoSave.Tick(sweepAt); break;
            case "their own flush": s.FlushNow(); break;
            case "a pair save": Assert.True(Session.FlushPair(s, peer)); break;
            case "a pair save, other side": Assert.True(Session.FlushPair(peer, s)); break;
            case "a claim":
                s.FlushNow();                      // clean again, so that only the claim's own write is asked about
                SaveScene.Age(s, 50_000);
                sweepAt = SaveScene.CapturedAt(s) + 50_000;
                writes++;
                Func<SqliteConnection, SqliteTransaction, bool> work = (_, _) => true;
                Assert.True(s.WithState(() => (bool)typeof(Session)
                    .GetMethod("CaptureAndWriteWith", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(s, new object[] { work })!));
                break;
        }
        Assert.Equal(writes + 1, _scene.Writes(s));

        _scene.World.AutoSave.Tick(sweepAt);
        Assert.Equal(writes + 1, _scene.Writes(s));
    }

    /// <summary>
    /// A write already on its way counts. The player's own flush has captured the row and waits at the write gate,
    /// which this thread holds; the sweep passes them by, neither writing again nor waiting at the gate.
    /// <para>Red with the count started when the write lands: the sweep captured the player again and waited.</para>
    /// </summary>
    [Fact]
    public void AWriteInFlightIsNotWrittenBehind()
    {
        var (s, _) = Waiting("WsFlight", 600_000);
        SaveScene.Age(s, 50_000);
        long sweepAt = SaveScene.CapturedAt(s) + 50_000, writes = _scene.Writes(s);
        s.WithState(s.MarkDirty);

        Thread flush, sweep;
        bool swept;
        lock (SaveScene.SessionField("_writeGate").GetValue(s)!)
        {
            flush = Start(s.FlushNow);
            Assert.True(SpinWait.SpinUntil(() => !SaveScene.Dirty(s) && Blocked(flush), Bound), "the flush never reached the gate");
            sweep = Start(() => _scene.World.AutoSave.Tick(sweepAt));
            swept = sweep.Join(Bound);
        }
        Assert.True(flush.Join(Bound) && sweep.Join(Bound), "a thread never finished");

        Assert.True(swept, "the sweep waited at the write gate");
        Assert.Equal(writes + 1, _scene.Writes(s));
    }

    /// <summary>
    /// A write that fails leaves the row as it was and the player dirty, so the very next sweep writes them, whatever
    /// the age of the last attempt: one failure costs one interval.
    /// <para>Red with the failed write's dirty flag left down.</para>
    /// </summary>
    [Theory]
    [InlineData("the database refuses the row")]
    [InlineData("the serializer throws")]
    public void AFailedWriteIsRetriedByTheNextSweep(string failure)
    {
        var (s, character) = Waiting("WsFails", 600_000);
        SaveScene.Age(s, 50_000);
        string before = _scene.RowJson(s);
        if (failure == "the serializer throws") s.WithState(() => character.Karma = double.NaN);
        else _scene.Refuse(s);

        _scene.World.AutoSave.Tick(SaveScene.CapturedAt(s) + 50_000);
        Assert.Equal(before, _scene.RowJson(s));
        Assert.True(SaveScene.Dirty(s));

        s.WithState(() => character.Karma = 0);
        _scene.AllowAll();
        _scene.World.AutoSave.Tick(SaveScene.CapturedAt(s));
        Assert.True(_scene.RowWait(s, Key) <= 550_000);
        Assert.False(SaveScene.Dirty(s));
    }

    /// <summary>
    /// A session that has logged out, was replaced by a newer login or never entered the world is not written for its
    /// waits. The sweep walks a list it took a moment earlier, so it can still meet the first two; the flush is called
    /// here as the sweep calls it.
    /// <para>Red, for the logged-out one, without the frozen test in <c>WaitRunning</c>; for the replaced one without
    /// the <c>_replaced</c> check in <c>CaptureAndWrite</c>; for the third without the <c>_enteredWorld</c> check in
    /// <c>FlushFromSweep</c>.</para>
    /// </summary>
    [Theory]
    [InlineData("logged out")]
    [InlineData("replaced")]
    [InlineData("never entered")]
    public void ASessionThatIsNotPlayingIsNotWritten(string state)
    {
        Session s;
        if (state == "never entered")
        {
            s = new Session(new RecordingOutbound("recorder:WsArriving"), 2005, _scene.Store, _scene.World);
            s.WithState(() => s.LuaSetCooldown(Key, 600_000));
        }
        else
        {
            (s, _) = Waiting("WsGone", 600_000);
            if (state == "replaced") Assert.True(s.KickForReplacement());
            else LogOut(s);
        }
        long rows = (long)_scene.Scalar("SELECT COUNT(*) FROM characters;")!, landed = Landed();

        Assert.True(World.AutoSaveLoop.FlushIsolated(s, "autosave", sweptAtMs: SaveScene.CapturedAt(s) + 60_000));

        Assert.Equal(landed, Landed());
        Assert.Equal(rows, (long)_scene.Scalar("SELECT COUNT(*) FROM characters;")!);

        long Landed() => (long)_scene.Scalar("SELECT COUNT(*) FROM landed;")!;
    }

    /// <summary>
    /// A login starts the count: the wait in the row it loaded ran down for nobody until then. The first sweeps after
    /// it write nothing, and the player is written when the row's wait is due like anyone's.
    /// <para>Red without <c>RestoreTimedEffects</c> setting <c>_waitsCapturedAt</c>: the first sweep wrote.</para>
    /// </summary>
    [Fact]
    public void ALoginStartsTheCount()
    {
        var (old, _) = Waiting("WsLogin", 600_000);
        _scene.World.Online.Register(old.UserKey, old, out _);
        LogOut(old);
        long loginFrom = Environment.TickCount64;
        var s = new Session(new RecordingOutbound("recorder:WsLogin:new"), 2005, _scene.Store, _scene.World);
        s.Receive(Handoff.ArrivalFrame("WsLogin", System.Net.IPAddress.None.ToString()));
        Assert.True(s.EnteredWorld && !SaveScene.Dirty(s));
        Assert.InRange(SaveScene.CapturedAt(s), loginFrom, Environment.TickCount64);
        long writes = _scene.Writes(s);

        _scene.World.AutoSave.Tick(SaveScene.CapturedAt(s) + LastSkippedAge);
        Assert.Equal(writes, _scene.Writes(s));
        _scene.World.AutoSave.Tick(SaveScene.CapturedAt(s) + LastSkippedAge + 1);
        Assert.Equal(writes + 1, _scene.Writes(s));
    }

    // ---- the harness ------------------------------------------------------------------------------------

    /// <summary>A clean player whose row holds a wait of <paramref name="ms"/> that is running.</summary>
    private (Session Session, Character Character) Waiting(string name, int ms)
    {
        var (s, character) = _scene.Player(name);
        s.WithState(() => { s.LuaSetCooldown(Key, ms); s.FlushNow(); });
        Assert.False(SaveScene.Dirty(s));
        Assert.NotNull(_scene.RowWait(s, Key));
        return (s, character);
    }

    /// <summary>The read loop's exit: the real teardown.</summary>
    private static void LogOut(Session s) => s.EndReadLoopAsync(Task.CompletedTask).GetAwaiter().GetResult();

    private static Thread Start(Action body)
    {
        var thread = new Thread(() => body()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    private static bool Blocked(Thread t) => (t.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0;
}
