using Server;
using Shared;
using Xunit;

namespace Tests.Support;

/// <summary>What the facts about Set Trap's traps share: a PvP map no other class's facts use, an open run of its tiles,
/// a real walk frame onto the trap, a creature's committed step, and reading what was sent.</summary>
internal static class TrapSupport
{
    /// <summary>Panjai Arena (Maps.csv MapPvP 1).</summary>
    public const ushort Arena = 3046;
    public const byte East = 1;
    public const uint Owner = 4_000_077;   // nobody's id: a trap whose owner is not online

    public static string Lines(RecordingOutbound o) => string.Join(" | ", SpellCastSupport.MiniTexts(o));

    private static uint U32(byte[] b, int at) => (uint)((b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3]);

    /// <summary>The spell graphics (0x29) sent over <paramref name="id"/>, as effect ids.</summary>
    public static List<int> Effects(RecordingOutbound o, uint id) =>
        o.BodiesOf(ServerOp.Effect).Where(b => U32(b, 0) == id).Select(b => b[4] - ServerConfig.Current.EfxWireOffset).ToList();

    /// <summary>A step on the walk frame (0x06), from where the player stands.</summary>
    public static void Walk(Session s, byte dir)
    {
        ushort x = s.PlayerX, y = s.PlayerY;
        s.Receive(SessionFixture.Frame(ClientOp.Walk, new byte[] { dir, 0, (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y }));
    }

    /// <summary>A map's size as Maps.csv has it, or a wide 100 x 100 for a content-free map.</summary>
    public static void Size(Character c, ushort map)
    {
        if (Content.Maps.TryGetValue(map, out var m)) { c.MapXs = m.Xs; c.MapYs = m.Ys; }
        else { c.MapXs = 100; c.MapYs = 100; }
    }

    /// <summary>The <paramref name="skip"/>'th east-west run of five open tiles on <paramref name="map"/> (no wall, no warp),
    /// the runs at least three rows apart, so each player of a fact walks their own.</summary>
    public static (int X, int Y) OpenRun(ushort map, int skip)
    {
        ushort xs = 100, ys = 100;
        if (Content.Maps.TryGetValue(map, out var info)) { xs = info.Xs; ys = info.Ys; }
        var terrain = MapData.For(map, xs, ys);
        int found = 0, lastY = -100;
        for (int y = 2; y < ys - 2; y++)
        {
            if (y - lastY < 3) continue;
            for (int x = 2; x + 5 < xs - 2; x++)
            {
                if (!Enumerable.Range(0, 5).All(i => (terrain is null || !terrain.Solid(x + i, y))
                                                     && !Content.TryWarp(map, (ushort)(x + i), (ushort)y, out _))) continue;
                if (found++ == skip) return (x, y);
                lastY = y;
                break;
            }
        }
        throw new InvalidOperationException($"map {map} has no open run #{skip}");
    }

    public static int TrapsAt(World w, ushort map, int x, int y) => w.TrapsNear(map, x, y, 0).Length;

    /// <summary>A creature's committed step onto (<paramref name="nx"/>, <paramref name="ny"/>), as the mob tick commits it;
    /// what it queued is returned unflushed.</summary>
    public static World.TickQueues Step(World w, ushort map, Mob mob, int nx, int ny, byte dir = East)
    {
        var q = new World.TickQueues();
        w.UnderWorldLockForTest(() =>
            Assert.True(World.MobMovement.StepToForTest(w.MobTickContextForTest(map, q), mob, nx, ny, dir)));
        return q;
    }

    /// <summary>Every trap left on <paramref name="map"/> lapses and the world tick's sweep takes it.</summary>
    public static void ClearTraps(World w, ushort map)
    {
        w.UnderWorldLockForTest(() => { foreach (var t in w.TrapsNear(map, 0, 0, 10_000)) t.ExpiresAt = 1; });
        w.TickOnceForTest();
    }
}
