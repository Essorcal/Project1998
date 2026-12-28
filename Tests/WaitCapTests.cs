using System.Reflection;
using System.Text.Json.Nodes;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// #438: a saved spell wait longer than any spell can set is cut to the longest one a spell can. The server never
/// writes more than <c>int.MaxValue</c> ms, because <c>Session.SetCooldown</c> takes an <c>int</c>; a longer one is a
/// row edited by hand. It used to be armed as it stood: 1e15 ms refused the spell for good with a negative number of
/// seconds, and <c>long.MaxValue</c> overflowed to a time in the past.
///
/// <para>Each fact edits the stored row and logs the character in through the real arrival.</para>
/// </summary>
[Collection("world")]
public sealed class WaitCapTests : IDisposable
{
    private const string Key = "wait_cap_probe";

    private static readonly MethodInfo OnCooldownMethod =
        typeof(Session).GetMethod("OnCooldown", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private readonly SaveScene _scene = new();

    public void Dispose() => _scene.Dispose();

    /// <summary>
    /// The wait is armed at exactly <c>int.MaxValue</c> ms from the login, the seconds the refusal shows are what is
    /// left of it, one Warn line names the character, the spell and the value found, and the next write of the row
    /// holds the cut value.
    /// <para>Red without the cut: 2,147,483,648 is armed as it stands, 1e15 shows negative seconds, and
    /// <c>long.MaxValue</c> is no wait at all.</para>
    /// </summary>
    [Theory]
    [InlineData(int.MaxValue + 1L)]
    [InlineData(1_000_000_000_000_000L)]
    [InlineData(long.MaxValue)]
    public void AnImpossibleWaitIsCutToTheLongestASpellSets(long saved)
    {
        var (s, lines) = LogIn("WcLong", new JsonObject { [Key] = saved });

        long armed = Deadline(s) - SaveScene.CapturedAt(s);   // the login's own clock reading
        Assert.Equal(int.MaxValue, armed);
        var (on, seconds) = Cooldown(s);
        Assert.True(on);
        Assert.InRange(seconds, int.MaxValue / 1000 - 3_600, int.MaxValue / 1000);
        var line = Assert.Single(lines);
        Assert.Equal(LogLevel.Warn, line.Level);
        Assert.Contains("'WcLong'", line.Line);
        Assert.Contains($" {saved} ms", line.Line);

        s.WithState(() => { s.MarkDirty(); s.FlushNow(); });
        Assert.InRange(_scene.RowWait(s, Key)!.Value, 1, int.MaxValue);
    }

    /// <summary>
    /// Everything the server can write is armed as it stands, and logs nothing new: an ordinary wait and the longest
    /// possible one. Zero, a negative value, a null set of waits and a row without one are no wait, as before.
    /// <para>Red with the cut one lower or with the line logged for every wait.</para>
    /// </summary>
    [Theory]
    [InlineData("600000", 600_000L)]
    [InlineData("2147483647", 2_147_483_647L)]
    [InlineData("0", null)]
    [InlineData("-5", null)]
    [InlineData("-9223372036854775808", null)]
    [InlineData("null set", null)]
    [InlineData("absent", null)]
    public void AnOrdinaryRowIsArmedAsItStands(string saved, long? expected)
    {
        var (s, lines) = LogIn("WcPlain", saved switch
        {
            "null set" => null,
            "absent" => new JsonObject(),
            _ => new JsonObject { [Key] = long.Parse(saved) },
        }, removeMember: saved == "absent");

        if (expected is { } ms) Assert.Equal(ms, Deadline(s) - SaveScene.CapturedAt(s));
        Assert.Equal(expected is not null, Cooldown(s).On);
        Assert.Empty(lines);
    }

    /// <summary>One bad wait does not touch the others in the same row, and is the only one named.</summary>
    [Fact]
    public void OnlyTheImpossibleWaitIsCut()
    {
        var (s, lines) = LogIn("WcMixed", new JsonObject { ["fine"] = 600_000, [Key] = long.MaxValue, ["gone"] = -1 });

        Assert.Equal(int.MaxValue, Deadline(s) - SaveScene.CapturedAt(s));
        Assert.Equal(600_000, Deadline(s, "fine") - SaveScene.CapturedAt(s));
        Assert.Equal(0, SpellCastSupport.AetherLeft(s, "gone"));
        Assert.Contains($"'{Key}'", Assert.Single(lines).Line);
    }

    /// <summary>A stored row whose <c>SpellWaits</c> is edited to <paramref name="waits"/>, and a real login on it.
    /// Returns the lines the login logged about a saved wait.</summary>
    private (Session Session, List<LogLineSink.Entry> Lines) LogIn(string name, JsonObject? waits, bool removeMember = false)
    {
        var row = JsonNode.Parse(CharacterStore.Serialize(new Character
        {
            SchemaVersion = Character.CurrentSchemaVersion, Name = name, Map = SaveScene.Map, X = 5, Y = 5,
        }))!.AsObject();
        if (removeMember) row.Remove("SpellWaits"); else row["SpellWaits"] = waits;
        Assert.True(_scene.Store.SaveJson(CharacterStore.Key(name), row.ToJsonString()));

        using var sink = LogLineSink.Acquire();
        var s = new Session(new RecordingOutbound($"recorder:{name}"), 2005, _scene.Store, _scene.World);
        s.Receive(Handoff.ArrivalFrame(name, System.Net.IPAddress.None.ToString()));
        Assert.True(s.EnteredWorld, "the login was refused");
        return (s, sink.Lines.Where(l => l.Line.Contains(name, StringComparison.Ordinal)
                                         && l.Line.Contains("saved wait", StringComparison.Ordinal)).ToList());
    }

    private static long Deadline(Session s, string key = Key) => s.WithState(() =>
        ((Dictionary<string, long>)SaveScene.SessionField("_aether").GetValue(s)!)[key]);

    private static (bool On, int Seconds) Cooldown(Session s) => s.WithState(() =>
    {
        var args = new object[] { Key, 0 };
        bool on = (bool)OnCooldownMethod.Invoke(s, args)!;
        return (on, (int)args[1]);
    });
}
