using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A spell's wait (RTK's "aether", the session's <c>_aether</c>) is saved with the character as the time it had left and
/// runs down only while the character is logged in, as RTK's does: RTK saves each aether as time left
/// (<c>char_db.c</c>, <c>memaethers_todb</c>) and takes 1,000 off it a second in the player's own timer
/// (<c>pc.c</c>, <c>bl_duratimer</c>), which starts at login and stops at logout. The project owner chose "as RTK"
/// (2026-11-30). Before, a wait lived only in the session, so a relog made any spell castable at once.
///
/// <para>Every fact here is silent when it fails: a player who relogs simply casts again, and nothing logs. So each
/// one goes through the real save and arrival halves: <c>Session.CaptureTimedEffects</c> (which every character write
/// runs) and <c>Session.RestoreTimedEffects</c> (which the arrival runs right after the load), through the logout's
/// own teardown save or the duplicate-login kick where the fact is about that path. The saved form is read from the
/// row's JSON, so the facts build against a tree without the change and go red there.</para>
///
/// <para>Collection "world", on content-free maps 63900-63905 and 63907 (63906 is PeerSweepLockTests' Propose fact),
/// which no other class uses and
/// <c>game-data/Maps.csv</c> has no row for.</para>
/// </summary>
[Collection("world")]
public sealed class SpellWaitRelogTests
{
    private const ushort EngineMap = 63900, ScoutMap = 63901, LuaMap = 63902, OfflineMap = 63903, KickMap = 63904,
                         OldRowMap = 63905, ShutdownMap = 63907;

    /// <summary>Slack on a wait read straight after a cast or a restore: microseconds apart, but a loaded runner can
    /// stall a thread for a while.</summary>
    private const long SlackMs = 5_000;

    private static readonly MethodInfo TearDown =
        typeof(Session).GetMethod("TearDownWorldState", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo CaptureMi =
        typeof(Session).GetMethod("CaptureTimedEffects", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo RestoreMi =
        typeof(Session).GetMethod("RestoreTimedEffects", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;

    public SpellWaitRelogTests(SessionFixture fx) => _fx = fx;

    /// <summary>
    /// <b>An engine row's wait survives a relog with the time it had left, and the refusal line is the same.</b>
    /// Serpent's Fury (its row's 25 s aether, armed at the end of <c>Session.ApplyCast</c>'s fury branch) is cast, the
    /// player logs out (the real teardown, whose save captures the row), and a fresh session is built from the saved
    /// row and restored as the arrival restores it. The wait has what it had at the logout, less only the moments
    /// since, and a recast is refused with the engine's own line, "Serpent's Fury isn't ready yet (Ns).", at no cost.
    /// <para>Red without the change: the new session has no wait and the recast casts.</para>
    /// </summary>
    [Fact]
    public void AnEngineWaitSurvivesARelogWithTheTimeItHadLeft()
    {
        var sp = Content.SpellByKey("serpents_fury")!;
        var (s, _, c) = _fx.PlayerWith("WaitRelogEngine", ch => Shape(ch, EngineMap, sp), EngineMap, x: 5, y: 5);
        Session? back = null;
        try
        {
            s.Receive(SpellCastSupport.CastFrame(0));
            long before = SpellCastSupport.AetherLeft(s, sp.Key);
            Assert.InRange(before, 25_000 - SlackMs, 25_000);
            LogOut(s);

            RecordingOutbound backOut;
            Character row;
            (back, backOut, row) = LogIn(c.Name, EngineMap);
            long after = SpellCastSupport.AetherLeft(back, sp.Key);
            uint mana = row.Mp;

            back.Receive(SpellCastSupport.CastFrame(0));

            var lines = SpellCastSupport.MiniTexts(backOut);
            Assert.True(lines.Count == 1 && lines[0].StartsWith($"{sp.Name} isn't ready yet (", StringComparison.Ordinal)
                        && after > before - SlackMs && after <= before && row.Mp == mana,
                        $"after the relog: [{string.Join(" | ", lines)}], wait {after} ms (was {before}), mana {mana} -> {row.Mp}");
            int seconds = int.Parse(lines[0][(sp.Name.Length + " isn't ready yet (".Length)..^"s).".Length]);
            Assert.InRange(seconds, (int)((after - SlackMs) / 1000), (int)(after / 1000));
        }
        finally
        {
            if (back is not null) _fx.World.LeaveMap(back, EngineMap);
            _fx.World.LeaveMap(s, EngineMap);
        }
    }

    /// <summary>
    /// <b>A long wait from the data, set by a Lua verb, refuses after a relog.</b> Scouting trip (SpellParams.csv
    /// duration 25,000,000 ms, armed by <c>verbs.scouting_trip</c>'s <c>ctx:setCooldown</c> before its menu) is cast,
    /// the player logs out with the menu still open, and after the relog a cast says "Scouting trip isn't ready yet.",
    /// opens no menu and spends nothing.
    /// <para>Red without the change: the cast after the relog takes the 2,000 and opens the menu.</para>
    /// </summary>
    [Fact]
    public void ALongLuaWaitFromTheDataRefusesAfterARelog()
    {
        var sp = Content.SpellByKey("scouting_trip")!;
        var (s, _, c) = _fx.PlayerWith("WaitRelogScout", ch => Ranger(ch, ScoutMap, sp), ScoutMap, x: 30, y: 30);
        Session? back = null;
        try
        {
            OnOwnThread(() => s.Receive(SpellCastSupport.CastFrame(0)));
            long before = SpellCastSupport.AetherLeft(s, sp.Key);
            Assert.InRange(before, 25_000_000 - SlackMs, 25_000_000);
            LogOut(s);

            RecordingOutbound backOut;
            Character row;
            (back, backOut, row) = LogIn(c.Name, ScoutMap);
            uint mana = row.Mp;
            OnOwnThread(() => back.Receive(SpellCastSupport.CastFrame(0)));

            long after = SpellCastSupport.AetherLeft(back, sp.Key);
            Assert.True(SpellCastSupport.MiniTexts(backOut).SequenceEqual(new[] { "Scouting trip isn't ready yet." })
                        && !back.DialogBusy && row.Mp == mana && after > before - SlackMs && after <= before,
                        $"after the relog: [{string.Join(" | ", SpellCastSupport.MiniTexts(backOut))}], dialog " +
                        $"{back.DialogBusy}, mana {mana} -> {row.Mp}, wait {after} ms (was {before})");
        }
        finally
        {
            if (back is not null) _fx.World.LeaveMap(back, ScoutMap);
            _fx.World.LeaveMap(s, ScoutMap);
        }
    }

    /// <summary>
    /// <b>A wait set straight through the Lua binding survives a relog, and a run-out one is neither written nor
    /// restored.</b> Two waits under keys of the test's own, through <c>ctx:setCooldown</c>'s C# half
    /// (<c>Session.LuaSetCooldown</c>): one of ten minutes and one of 1 ms, let run out. At the logout the row's
    /// <c>SpellWaits</c> holds the long one, as milliseconds left, and not the run-out one; after the relog
    /// <c>ctx:onCooldown</c> answers true for the long one and false for the other.
    /// <para>Red without the change: the row has no <c>SpellWaits</c> and the long wait is gone. Red with the capture
    /// writing every entry (the <c>until &gt; now</c> test taken out): the run-out key is in the row.</para>
    /// </summary>
    [Fact]
    public void ALuaSetWaitSurvivesARelogAndARunOutOneIsNotWritten()
    {
        const string LongKey = "spell_wait_probe_long", ShortKey = "spell_wait_probe_short";
        var (s, _, c) = _fx.PlayerWith("WaitRelogLua", ch => Size(ch, LuaMap), LuaMap, x: 5, y: 5);
        Session? back = null;
        try
        {
            s.WithState(() => { s.LuaSetCooldown(LongKey, 600_000); s.LuaSetCooldown(ShortKey, 1); });
            Assert.True(SpinWait.SpinUntil(() => SpellCastSupport.AetherLeft(s, ShortKey) == 0, 5_000), "the 1 ms wait never ran out");
            LogOut(s);

            var waits = SavedWaits(c.Name);
            Assert.True(waits is not null && waits.ContainsKey(LongKey) && !waits.ContainsKey(ShortKey),
                        $"the row's waits: {waits?.ToJsonString() ?? "none"}");
            long saved = waits![LongKey]!.GetValue<long>();
            Assert.InRange(saved, 600_000 - SlackMs, 600_000);

            (back, _, _) = LogIn(c.Name, LuaMap);
            bool longOn = back.WithState(() => back.LuaOnCooldown(LongKey));
            bool shortOn = back.WithState(() => back.LuaOnCooldown(ShortKey));
            Assert.True(longOn && !shortOn, $"after the relog: long {longOn}, short {shortOn}");
        }
        finally
        {
            if (back is not null) _fx.World.LeaveMap(back, LuaMap);
            _fx.World.LeaveMap(s, LuaMap);
        }
    }

    /// <summary>
    /// <b>Time logged off takes nothing from a wait.</b> A ten-minute wait is read and captured into the row; the row
    /// then sits unread for at least a second; the restore arms the wait from what the row says. So what the new session
    /// reads is what was read before the capture, less only the time spent capturing and the time between the restore
    /// and the read, never less the second the row sat. Both of those are measured, not assumed (a stopwatch around
    /// each), so a stalled thread widens the bound rather than failing the fact.
    /// <para>Red without the change: nothing is restored. Red with the waits on clock time (captured as an absolute
    /// unix deadline and restored from it, as the running effects are): the wait comes back at least a second
    /// short.</para>
    /// </summary>
    [Fact]
    public void TimeLoggedOffTakesNothingFromAWait()
    {
        const string Key = "spell_wait_probe_offline";
        var (s, _, c) = _fx.PlayerWith("WaitRelogOffline", ch => Size(ch, OfflineMap), OfflineMap, x: 5, y: 5);
        Session? back = null;
        try
        {
            s.WithState(() => s.LuaSetCooldown(Key, 600_000));
            var capturing = Stopwatch.StartNew();
            long before = SpellCastSupport.AetherLeft(s, Key);
            s.WithState(() => CaptureMi.Invoke(s, null));
            capturing.Stop();
            string json = CharacterStore.Serialize(c);
            Assert.True(JsonNode.Parse(json)?["SpellWaits"]?[Key] is not null, "the capture wrote no wait");
            Assert.InRange(before, 600_000 - SlackMs, 600_000);
            _fx.World.LeaveMap(s, OfflineMap);

            var offline = Stopwatch.StartNew();
            Thread.Sleep(1_000);
            Assert.True(offline.ElapsedMilliseconds >= 1_000);

            var row = CharacterStore.Deserialize(json);
            var o = new RecordingOutbound($"recorder:{row.Name}:back");
            back = new Session(o, 2005, _fx.Store, _fx.World, row);
            var sinceRestore = Stopwatch.StartNew();
            back.WithState(() => RestoreMi.Invoke(back, null));
            long left = SpellCastSupport.AetherLeft(back, Key);
            sinceRestore.Stop();
            _fx.World.EnterMap(back, OfflineMap);

            // TickCount64 moves in steps of up to about 16 ms on Windows, so each read can lag a stopwatch by a step.
            long spent = capturing.ElapsedMilliseconds + sinceRestore.ElapsedMilliseconds;
            Assert.True(left <= before && left >= before - spent - 50,
                        $"{before} ms left before the capture; restored {left} ms; {spent} ms spent capturing and reading " +
                        $"back; {offline.ElapsedMilliseconds} ms logged off");
        }
        finally
        {
            if (back is not null) _fx.World.LeaveMap(back, OfflineMap);
            _fx.World.LeaveMap(s, OfflineMap);
        }
    }

    /// <summary>
    /// <b>The duplicate-login kick carries the wait.</b> A player with a running wait is kicked by a second login
    /// (<c>Session.KickForReplacement</c>, whose unconditional write is what the new login then loads); the row holds
    /// the wait, and the session built from it is still waiting.
    /// <para>Red without the change: the kick's row has no wait.</para>
    /// </summary>
    [Fact]
    public void TheDuplicateLoginKickCarriesTheWait()
    {
        const string Key = "spell_wait_probe_kick";
        var (s, _, c) = _fx.PlayerWith("WaitRelogKick", ch => Size(ch, KickMap), KickMap, x: 5, y: 5);
        Session? back = null;
        try
        {
            s.WithState(() => s.LuaSetCooldown(Key, 600_000));
            Assert.True(s.KickForReplacement(), "the kick's write failed");

            var waits = SavedWaits(c.Name);
            Assert.True(waits?[Key] is not null, $"the kick's row: {waits?.ToJsonString() ?? "no waits"}");
            (back, _, _) = LogIn(c.Name, KickMap);
            Assert.InRange(SpellCastSupport.AetherLeft(back, Key), 600_000 - SlackMs, 600_000);
        }
        finally
        {
            if (back is not null) _fx.World.LeaveMap(back, KickMap);
            _fx.World.LeaveMap(s, KickMap);
        }
    }

    /// <summary>
    /// <b>A wait marks the character dirty, so the dirty-gated writes carry it.</b> The autosave (<c>FlushIfDue</c>)
    /// and the shutdown flush (<c>World.SaveAll</c> through <c>FlushNow</c>) write only a dirty character. A clean
    /// character arms a wait and nothing else; the next <c>FlushNow</c> writes the row, with the wait in it.
    /// <para>Red with the <c>MarkDirty</c> taken out of <c>Session.SetCooldown</c>: the flush writes nothing and the row
    /// has no wait. Red without the change for the same reason.</para>
    /// </summary>
    [Fact]
    public void ArmingAWaitIsWrittenByTheNextDirtyGatedFlush()
    {
        const string Key = "spell_wait_probe_dirty";
        var (s, _, c) = _fx.PlayerWith("WaitRelogDirty", ch => Size(ch, KickMap), KickMap, x: 7, y: 5);
        try
        {
            s.WithState(() => { s.MarkDirty(); s.FlushNow(); });   // clean, and the row written once
            Assert.Null(SavedWaits(c.Name)?[Key]);

            s.WithState(() => s.LuaSetCooldown(Key, 600_000));
            s.WithState(() => s.FlushNow());

            var waits = SavedWaits(c.Name);
            Assert.True(waits?[Key] is not null, $"the row after the flush: {waits?.ToJsonString() ?? "no waits"}");
        }
        finally
        {
            _fx.World.LeaveMap(s, KickMap);
        }
    }

    /// <summary>
    /// <b>The shutdown flush writes a clean session's wait as it stands.</b> A scheduled or deploy restart ends in
    /// <c>Environment.Exit(0)</c>, whose ProcessExit hook (<c>TkListener.Shutdown</c>) runs
    /// <c>World.AutoSave.SaveAll</c> and then the process ends with no session teardown. A wait is armed and written by
    /// an ordinary dirty-gated flush, which leaves the session clean; the player then stays online with nothing marking
    /// them dirty; the shutdown flush runs. The row's time left is now shorter than the first write's by at least the
    /// measured time online, and the session built from it after the restart waits no longer than that.
    /// <para>Red without <c>Session.FlushAtShutdown</c> (the shutdown flush calling the plain dirty-gated
    /// <c>FlushNow</c>): the clean session is skipped, the row keeps the first write's time left, and the time spent
    /// online comes back as wait after the restart.</para>
    /// </summary>
    [Fact]
    public void TheShutdownFlushWritesACleanSessionsWaitAsItStands()
    {
        const string Key = "spell_wait_probe_shutdown";
        var (s, _, c) = _fx.PlayerWith("WaitRelogShutdown", ch => Size(ch, ShutdownMap), ShutdownMap, x: 5, y: 5);
        Session? back = null;
        try
        {
            s.WithState(() => s.LuaSetCooldown(Key, 600_000));
            s.WithState(() => s.FlushNow());   // the autosave's write: the wait saved, the session clean again
            var online = Stopwatch.StartNew();
            long first = SavedWaits(c.Name)?[Key]?.GetValue<long>() ?? 0;
            Assert.InRange(first, 600_000 - SlackMs, 600_000);
            Thread.Sleep(1_500);               // online, and nothing marks the character dirty
            online.Stop();

            _fx.World.AutoSave.SaveAll();      // the restart's flush: TkListener.Shutdown's only save
            long second = SavedWaits(c.Name)?[Key]?.GetValue<long>() ?? 0;
            // TickCount64 moves in steps of up to about 16 ms on Windows, so the two captures can sit a step closer
            // together than the stopwatch says.
            Assert.True(second > 0 && first - second >= online.ElapsedMilliseconds - 50,
                        $"first write {first} ms left; shutdown write {second} ms left; {online.ElapsedMilliseconds} ms online between");

            _fx.World.LeaveMap(s, ShutdownMap);
            (back, _, _) = LogIn(c.Name, ShutdownMap);
            long left = SpellCastSupport.AetherLeft(back, Key);
            Assert.True(left > 0 && left <= second, $"after the restart {left} ms left; the shutdown write said {second}");
        }
        finally
        {
            if (back is not null) _fx.World.LeaveMap(back, ShutdownMap);
            _fx.World.LeaveMap(s, ShutdownMap);
        }
    }

    /// <summary>
    /// <b>The other graceful ends already write a clean session's wait as it stands.</b> The same shape as the
    /// shutdown fact, ended instead by the logout teardown (<c>Session.TearDownWorldState</c>, whose final save sets
    /// the dirty flag before its flush; a dropped connection, and a GM's <c>@kick</c> or <c>@ban</c> once the closed
    /// connection unwinds the read loop, end in the same teardown) or by the duplicate-login kick
    /// (<c>Session.KickForReplacement</c>, an unconditional write). A guard: both pass without this PR's shutdown
    /// change, and would go red if either write became dirty-gated.
    /// </summary>
    [Theory]
    [InlineData("logout")]
    [InlineData("duplicate login")]
    public void TheOtherGracefulEndsWriteACleanSessionsWaitAsItStands(string end)
    {
        string key = "spell_wait_probe_end";
        var (s, _, c) = _fx.PlayerWith(end == "logout" ? "WaitRelogEndLogout" : "WaitRelogEndKick",
                                       ch => Size(ch, ShutdownMap), ShutdownMap, x: (ushort)(end == "logout" ? 7 : 9), y: 5);
        try
        {
            s.WithState(() => s.LuaSetCooldown(key, 600_000));
            s.WithState(() => s.FlushNow());
            var online = Stopwatch.StartNew();
            long first = SavedWaits(c.Name)?[key]?.GetValue<long>() ?? 0;
            Assert.InRange(first, 600_000 - SlackMs, 600_000);
            Thread.Sleep(1_500);
            online.Stop();

            if (end == "logout") LogOut(s);
            else Assert.True(s.KickForReplacement(), "the kick's write failed");
            long second = SavedWaits(c.Name)?[key]?.GetValue<long>() ?? 0;
            Assert.True(second > 0 && first - second >= online.ElapsedMilliseconds - 50,
                        $"{end}: first write {first} ms left; final write {second} ms left; {online.ElapsedMilliseconds} ms online between");
        }
        finally
        {
            _fx.World.LeaveMap(s, ShutdownMap);
        }
    }

    /// <summary>
    /// <b>A row saved before waits were kept arrives with none and no error.</b> The checked-in character blob
    /// (<c>Tests/Fixtures/character-v1.json</c>) without its <c>SpellWaits</c> member, which is what every row written
    /// before this change looks like, deserializes through the store's upgrader and restores: no wait, nothing thrown,
    /// and an empty set of waits to capture from.
    /// <para>Mostly a guard: without the change the load and the restore pass too (that row is the only kind there was),
    /// and only the last line is red, because nothing captures a <c>SpellWaits</c> at all. Red with the member made
    /// required (<c>[JsonRequired]</c> on <c>Character.SpellWaits</c>): the old row is refused at the load.</para>
    /// </summary>
    [Fact]
    public void AnOldRowArrivesWithNoWaits()
    {
        var root = Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(
            Path.Combine(RepoPaths.Root(), "Tests", "Fixtures", "character-v1.json"))));
        root.Remove("SpellWaits");
        root["Name"] = "WaitRelogOldRow";
        root["Map"] = OldRowMap;

        var row = CharacterStore.Deserialize(root.ToJsonString());
        var o = new RecordingOutbound("recorder:WaitRelogOldRow");
        var s = new Session(o, 2005, _fx.Store, _fx.World, row);
        try
        {
            s.WithState(() => RestoreMi.Invoke(s, null));
            _fx.World.EnterMap(s, OldRowMap);
            Assert.Equal(0, SpellCastSupport.AetherLeft(s, "fixture_wait"));
            s.WithState(() => CaptureMi.Invoke(s, null));
            var waits = JsonNode.Parse(CharacterStore.Serialize(row))?["SpellWaits"];
            Assert.True(waits is JsonObject { Count: 0 }, $"captured from the old row: {waits?.ToJsonString() ?? "nothing"}");
        }
        finally
        {
            _fx.World.LeaveMap(s, OldRowMap);
        }
    }

    // ===== helpers ==============================================================================================

    /// <summary>The logout: the real teardown, which leaves the map and writes the row, on a thread of its own as the
    /// read loop's exit runs it.</summary>
    private static void LogOut(Session s) => OnOwnThread(() => s.WithState(() => TearDown.Invoke(s, null)));

    /// <summary>A login: the saved row loaded from the store, a fresh session built from it, its timed effects and
    /// waits restored as the arrival restores them right after the load, and the session on <paramref name="map"/>.
    /// The recorder is cleared, so it holds only what the fact's own packets caused.</summary>
    private (Session session, RecordingOutbound outbound, Character row) LogIn(string name, ushort map)
    {
        var load = _fx.Store.Load(name);
        Assert.Equal(CharacterLoadStatus.Ok, load.Status);
        var row = load.Character!;
        var o = new RecordingOutbound($"recorder:{name}:back");
        var s = new Session(o, 2005, _fx.Store, _fx.World, row);
        s.WithState(() => RestoreMi.Invoke(s, null));
        _fx.World.EnterMap(s, map);
        o.Clear();
        return (s, o, row);
    }

    /// <summary>The <c>SpellWaits</c> object of <paramref name="name"/>'s saved row, or null when there is no row or
    /// the row has none.</summary>
    private JsonObject? SavedWaits(string name)
    {
        var load = _fx.Store.Load(name);
        if (load.Status != CharacterLoadStatus.Ok) return null;
        return JsonNode.Parse(CharacterStore.Serialize(load.Character!))?["SpellWaits"] as JsonObject;
    }

    private static void Shape(Character c, ushort map, params SpellDef[] book)
    {
        c.Level = 99;
        c.MaxHp = 1_000; c.Hp = 1_000;
        c.MaxMp = 10_000; c.Mp = 10_000;
        Size(c, map);
        foreach (var sp in book) c.Spells.Add(sp.Id);
    }

    /// <summary>A level-99 Ranger facing east with <paramref name="sp"/> in slot 0, as <c>RangerSpellTests</c> makes
    /// one: Scouting trip's verb asks for nothing more.</summary>
    private static void Ranger(Character c, ushort map, SpellDef sp)
    {
        c.ClassName = "Ranger";
        c.Level = 99;
        c.Will = 41;
        c.MaxHp = 10_000; c.Hp = 10_000;
        c.MaxMp = 400_000; c.Mp = 400_000;
        c.Dir = 1;
        Size(c, map);
        c.Spells.Add(sp.Id);
    }

    private static void Size(Character c, ushort map)
    {
        if (Content.Maps.TryGetValue(map, out var m)) { c.MapXs = m.Xs; c.MapYs = m.Ys; }
        else { c.MapXs = 100; c.MapYs = 100; }
    }

    /// <summary>Run <paramref name="body"/> on a thread of its own with no synchronisation context, as a read loop runs
    /// a packet: an await inside it (a menu's) then resumes inline on the thread that answers it.</summary>
    private static void OnOwnThread(Action body)
    {
        Exception? fault = null;
        var t = new Thread(() => fault = Record.Exception(body)) { IsBackground = true };
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(30)), "the packet thread never finished");
        Assert.Null(fault);
    }
}
