using System.Reflection;
using System.Text.Json.Nodes;
using Server;
using Shared;
using Xunit;

namespace Tests.Support;

/// <summary>
/// A <c>World</c> and a database of one fact's own, for facts about when a character's row is written and what its
/// timers read. The database notes every row that lands and refuses the players it is told to refuse, so a fact counts
/// writes instead of timing them. No thread runs but the ones a fact starts: the sweep is
/// <c>World.AutoSave.Tick</c>, called with the clock reading the fact wants.
///
/// <para>Time is made to pass by <see cref="Age"/>, not slept: it moves the session's own wait deadlines (and
/// everything else it counts a wait from) back by the amount, which is what the clock would have done.</para>
/// </summary>
internal sealed class SaveScene : IDisposable
{
    public const ushort Map = 60292;   // no Maps.csv row: nothing spawns here

    private static readonly FieldInfo AetherField = SessionField("_aether");
    private static readonly FieldInfo CapturedField = SessionField("_waitsCapturedAt");

    private readonly IsolatedDatabase _db = new();

    public SaveScene()
    {
        TestProcessState.LoadContent();   // World's constructor reads the spawn roster out of Content
        World = new World();              // constructed, never started
        Execute("CREATE TABLE refused(username TEXT);" +
                "CREATE TRIGGER refuse_row BEFORE UPDATE ON characters WHEN EXISTS " +
                "(SELECT 1 FROM refused r WHERE r.username = NEW.username AND NEW.json <> OLD.json) " +
                "BEGIN SELECT RAISE(ABORT, 'test database refuses the write'); END;" +
                "CREATE TABLE landed(n INTEGER PRIMARY KEY AUTOINCREMENT, username TEXT);" +
                "CREATE TRIGGER note_row AFTER UPDATE OF json ON characters BEGIN INSERT INTO landed(username) VALUES(NEW.username); END;");
    }

    public World World { get; }
    public CharacterStore Store => _db.Store;

    public static FieldInfo SessionField(string name) =>
        typeof(Session).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException($"Session has no field '{name}'");

    /// <summary>A player on this scene's map whose row is written and who has nothing pending.</summary>
    public (Session Session, Character Character) Player(string name)
    {
        var character = new Character
        {
            SchemaVersion = Character.CurrentSchemaVersion,
            Id = World.AllocatePlayerId(),
            Name = name, Map = Map, X = 5, Y = 5, Coins = 1,
        };
        Assert.True(Store.Save(character));
        var session = new Session(new RecordingOutbound($"recorder:{name}"), 2005, Store, World, character);
        World.EnterMap(session, Map);
        Assert.False(Dirty(session));
        return (session, character);
    }

    public static bool Dirty(Session s) => s.DiagState().Contains("dirty True", StringComparison.Ordinal);

    /// <summary>Let <paramref name="ms"/> pass for this session's spell waits, and for the age of the ones in its
    /// row.</summary>
    public static void Age(Session s, long ms) => s.WithState(() =>
    {
        var aether = (Dictionary<string, long>)AetherField.GetValue(s)!;
        foreach (string key in aether.Keys.ToArray()) aether[key] -= ms;
        CapturedField.SetValue(s, CapturedAt(s) - ms);
    });

    /// <summary>The clock reading the waits in this session's row were counted from (<c>_waitsCapturedAt</c>). A sweep
    /// at this plus some milliseconds finds them exactly that old, however slow the machine is.</summary>
    public static long CapturedAt(Session s) => s.WithState(() => (long)CapturedField.GetValue(s)!);

    /// <summary>The time left the stored row holds for a wait, or null when it holds none.</summary>
    public long? RowWait(Session s, string key) =>
        (JsonNode.Parse(RowJson(s))!["SpellWaits"] as JsonObject)?[key]?.GetValue<long>();

    /// <summary>The stored bytes, read without <c>CharacterStore.Load</c>, which can write the row's marker.</summary>
    public string RowJson(Session s) =>
        (string)Scalar($"SELECT json FROM characters WHERE username='{s.UserKey}';")!;

    /// <summary>How many times this player's row has been written over since the scene was made.</summary>
    public long Writes(Session s) => (long)Scalar($"SELECT COUNT(*) FROM landed WHERE username='{s.UserKey}';")!;

    /// <summary>From here on the database refuses this player's row.</summary>
    public void Refuse(Session s) => Execute($"INSERT INTO refused(username) VALUES('{s.UserKey}');");

    public void AllowAll() => Execute("DELETE FROM refused;");

    public void Execute(string sql)
    {
        using var cn = _db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public object? Scalar(string sql)
    {
        using var cn = _db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    public void Dispose() => _db.Dispose();
}
