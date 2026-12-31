using System.Collections;
using System.Reflection;
using Server;
using Shared;
using Xunit;

namespace Tests.Support;

/// <summary>
/// A logout and a login for the facts about what a poison and a sleep leave in the row (<c>PoisonRelogTests</c>,
/// <c>DozeRelogTests</c>): the real teardown with its save, the store, a fresh session and the arrival's own restore, and the
/// time away moved on both sides of it instead of waited for.
/// </summary>
internal static class RelogSupport
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly MethodInfo TearDown = typeof(Session).GetMethod("TearDownWorldState", Private)!,
        Restore = typeof(Session).GetMethod("RestoreTimedEffects", Private)!;
    private static readonly FieldInfo Buffs = Field("_buffs");

    public static FieldInfo Field(string name) => typeof(Session).GetField(name, Private)!;

    public static T Read<T>(Session s, FieldInfo field) => s.WithState(() => (T)field.GetValue(s)!);

    /// <summary>The logout: the real teardown, on a thread of its own as the read loop's exit runs it.</summary>
    public static void LogOut(Session s)
    {
        Exception? fault = null;
        var t = new Thread(() => fault = Record.Exception(() => s.WithState(() => TearDown.Invoke(s, null)))) { IsBackground = true };
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(30)), "the teardown never finished");
        Assert.Null(fault);
    }

    /// <summary>The login up to the map: the row from the store, a fresh session, and the arrival's restore. The two readings of the
    /// clock are from either side of it.</summary>
    public static (Session S, RecordingOutbound Out, Character C, long From, long To) Load(SessionFixture fx, string name)
    {
        var load = fx.Store.Load(name);
        Assert.Equal(CharacterLoadStatus.Ok, load.Status);
        var o = new RecordingOutbound($"recorder:{name}:back");
        var s = new Session(o, 2005, fx.Store, fx.World, load.Character!);
        long from = Environment.TickCount64;
        s.WithState(() => Restore.Invoke(s, null));
        return (s, o, load.Character!, from, Environment.TickCount64);
    }

    /// <summary>The whole login: <see cref="Load"/>, then onto <paramref name="map"/>.</summary>
    public static (Session S, RecordingOutbound Out, Character C, long From, long To) LogIn(SessionFixture fx, string name, ushort map)
    {
        var back = Load(fx, name);
        fx.World.EnterMap(back.S, map);
        back.Out.Clear();
        return back;
    }

    public static TimedEffects Row(SessionFixture fx, string name)
    {
        var load = fx.Store.Load(name);
        Assert.Equal(CharacterLoadStatus.Ok, load.Status);
        return load.Character!.Effects;
    }

    /// <summary>Change the saved effects of <paramref name="name"/> in the store.</summary>
    public static void EditRow(SessionFixture fx, string name, Action<TimedEffects> edit)
    {
        var c = fx.Store.Load(name).Character!;
        edit(c.Effects);
        Assert.True(fx.Store.Save(c));
    }

    /// <summary>The time away, on the row: every absolute time in it is <paramref name="ms"/> earlier, which is what the clock
    /// makes of them while nobody is on.</summary>
    public static void Away(SessionFixture fx, string name, long ms) => EditRow(fx, name, e =>
    {
        foreach (var b in e.Buffs) b.Until -= ms;
        foreach (string key in e.StatusFlags.Keys.Where(k => !k.StartsWith("held.", StringComparison.Ordinal)).ToList())
            e.StatusFlags[key] -= ms;
    });

    /// <summary>The same on the session itself: every deadline here, and the moment it ended if it has, is
    /// <paramref name="ms"/> earlier.</summary>
    public static void Pass(Session s, long ms) => s.WithState(() =>
    {
        foreach (string name in new[] { "_waitsFrozenAt", "_waitsCapturedAt", "_poisonUntil", "_poisonNextTick", "_sleepUntil",
                                        "_sleepFxNext", "_dmgAmpUntil" })
            if ((long)Field(name).GetValue(s)! is not 0 and var at) Field(name).SetValue(s, at - ms);
        foreach (object line in (IEnumerable)Buffs.GetValue(s)!)
        {
            var expires = line.GetType().GetField("Expires")!;
            expires.SetValue(line, (long)expires.GetValue(line)! - ms);
        }
    });

    /// <summary>The key and the end of the entry in <paramref name="category"/>'s slot, or ("", 0).</summary>
    public static (string Key, long End) Slot(Session s, string category) => s.WithState(() =>
    {
        foreach (object line in (IEnumerable)Buffs.GetValue(s)!)
            if ((string)line.GetType().GetField("Category")!.GetValue(line)! == category)
                return ((string)line.GetType().GetField("Key")!.GetValue(line)!, (long)line.GetType().GetField("Expires")!.GetValue(line)!);
        return ("", 0L);
    });
}
