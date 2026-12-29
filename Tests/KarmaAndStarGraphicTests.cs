using System.Buffers.Binary;
using System.Reflection;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A karma change's sparkle and the two graphics of the blessing of the stars are drawn over the player for everyone
/// nearby (the project owner, 2026-12-29, "As RTK would let others see when your karma changes"). RTK plays them with
/// <c>player:sendAnimation</c> (<c>rtklua/Accepted/player.lua:4556</c>, <c>:4569</c>;
/// <c>Items/Quest/white_amber.lua:15-16</c>), which goes to every player in the area (<c>rtk/src/map/sl.c:405</c>,
/// <c>map_foreachinarea(clif_sendanimation, ..., AREA, BL_PC, ...)</c>), each viewer's Magic Effect asked
/// (<c>rtk/src/map/clif.c:8717</c>). The range is a cast's (<see cref="World.BroadcastWideArea"/>).
/// <para>What the player's own client is sent, frame by frame, is <see cref="MagicEffectOptionTests"/>'s. No fact waits.</para>
/// </summary>
[Collection("world")]
public sealed class KarmaAndStarGraphicTests
{
    private const int X = 30, Y = 32;   // inside the Nexus's middle circle, and far enough from both edges for the range
    private const int TenMinutes = 600_000;

    private readonly SessionFixture _fx;
    public KarmaAndStarGraphicTests(SessionFixture fx) => _fx = fx;

    /// <summary>A karma gain and a loss: graphic 49 once to the player and to each viewer in range, the last tile of it
    /// included, and nothing else to any of them; nothing at all with Magic Effect off, one tile out of range either way, or on
    /// another map. Red with <c>EffectOver(_char.Id, ...)</c> back in <c>AddKarma</c> (the gains) or <c>RemoveKarma</c> (the
    /// losses).</summary>
    [Theory]
    [InlineData(1, "Your karma has risen.")]
    [InlineData(0.5, "Your karma rises slightly.")]
    [InlineData(-1, "Your karma has decreased.")]
    [InlineData(-0.5, "Your karma decreases.")]
    public void AKarmaChangeIsSeenByEveryoneNearby(double by, string line) =>
        Watched(SessionFixture.FreshMap(), c => c.Karma = 5, (s, own, who, check) =>
        {
            Change(s, by);
            check(new[] { Karma.Effect });
            Assert.Equal(line, Assert.Single(SpellCastSupport.MiniTexts(own)));
            Assert.Equal(5 + by, who.Karma);
        });

    /// <summary>The blessing, by a real drop in the Mythic Nexus: the cloud, then the swirl, to the same viewers, who are sent
    /// neither line. Red with <c>EffectOver(_char.Id, ...)</c> back for either.</summary>
    [Fact]
    public void TheBlessingOfTheStarsIsSeenByEveryoneNearby()
    {
        var amber = Content.ItemByKey(BlessedByTheStars.Offering)!;
        Watched(BlessedByTheStars.NexusMap, c =>
        {
            c.Level = BlessedByTheStars.MinLevel;
            c.Inventory.Add(new InvItem { Slot = 0, ItemId = amber.Id, Amount = 2 });
        }, (s, own, who, check) =>
        {
            s.Receive(SessionFixture.Frame(ClientOp.DropItem, new byte[] { 1, 0, 0 }));
            check(new[] { BlessedByTheStars.CloudEffect, BlessedByTheStars.SwirlEffect });
            Assert.Equal(new[] { "Energy from the stars fills your body.", "The white amber is absorbed in a flash of light." },
                         SpellCastSupport.MiniTexts(own).Take(2));
            Assert.Single(who.Legends, l => l.Name == ArmorQuest.BlessedLegend);
            Assert.Equal(1, Assert.Single(who.Inventory).Amount);
        });
    }

    /// <summary>Reveal fate's karma lands on the player it names, so the sparkle is over them, for those near THEM: the
    /// Geomancer, on another map, is sent nothing by it.</summary>
    [Fact]
    public void RevealFatesKarmaIsSeenAroundThePlayerItLandsOn()
    {
        ushort far = SessionFixture.FreshMap();
        var (geomancer, gOut, _) = _fx.PlayerWith("KarmaFxGeo", Alive, far, X, Y);
        try
        {
            Watched(SessionFixture.FreshMap(), _ => { }, (s, own, who, check) =>
            {
                typeof(Session).GetField("_pcSpellTarget", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(geomancer, s);
                gOut.Clear();
                Assert.True(geomancer.WithState(() => geomancer.LuaTargetKarma(-0.25)));
                check(new[] { Karma.Effect });
                Assert.Empty(gOut.Frames);
                Assert.Equal(-0.25, who.Karma);
            });
        }
        finally { _fx.World.LeaveMap(geomancer, far); }
    }

    /// <summary>Over a player who is invisible, dead or in a creature's form, a viewer outside their group is sent exactly what
    /// a cast's graphic over the same player already sends: the one <c>0x29</c>, which names the player's id and no tile, and
    /// no draw of them. An invisible player stays invisible.</summary>
    [Theory]
    [InlineData("invisible")]
    [InlineData("dead")]
    [InlineData("creature")]
    public void AHiddenOrChangedPlayersSparkleIsACastsGraphicAndNoMore(string state)
    {
        ushort map = SessionFixture.FreshMap();
        var (s, _, who) = _fx.PlayerWith("KarmaFxState", Alive, map, X, Y);
        var (viewer, seen, _) = _fx.PlayerWith("KarmaFxViewer", Alive, map, X + 2, Y);
        try
        {
            if (state == "invisible") s.WithState(() => s.LuaSetStealth(TenMinutes));
            else if (state == "dead") who.Hp = 0;
            else
            {
                foreach (var (field, value) in new (string, object)[] { ("_morphLook", (ushort)3), ("_morphUntil", Environment.TickCount64 + TenMinutes) })
                    typeof(Session).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(s, value);
                Assert.True(s.IsMorphed);
            }
            seen.Clear();
            s.WithState(() => s.LuaFx(Karma.Effect, -1));
            var cast = Bodies(seen);
            Assert.Equal(ServerOp.Effect, Assert.Single(cast).Op);

            seen.Clear();
            Change(s, 1);
            Assert.Equal(cast, Bodies(seen));
            Assert.Equal(state == "invisible", s.IsInvisible);
        }
        finally { foreach (var p in new[] { s, viewer }) _fx.World.LeaveMap(p, map); }
    }

    private static void Change(Session s, double by) =>
        s.WithState(() => { if (by > 0) s.AddKarma(by); else s.RemoveKarma(-by); });

    private static void Alive(Character c) { c.Hp = 100; c.MaxHp = 100; c.MapXs = 100; c.MapYs = 100; }

    /// <summary>The player at (<see cref="X"/>, <see cref="Y"/>) and the viewers around them. The check takes the graphics
    /// expected, in order: the player and the viewers in range with the option on are sent each once, those viewers no other
    /// frame, and the rest no frame at all.</summary>
    private void Watched(ushort map, Action<Character> shape,
                         Action<Session, RecordingOutbound, Character, Action<int[]>> body)
    {
        ushort elsewhere = SessionFixture.FreshMap();
        var there = new List<(Session S, RecordingOutbound Out, ushort Map, bool Sees, string Name)>();
        void Viewer(string name, bool sees, int dx, int dy, bool option = true, ushort? on = null)
        {
            var (v, o, _) = _fx.PlayerWith("KarmaFx" + name, c =>
            {
                Alive(c);
                if (!option) c.SettingFlags &= ~Character.SettingBit(5);
            }, on ?? map, (ushort)(X + dx), (ushort)(Y + dy));
            there.Add((v, o, on ?? map, sees, name));
        }
        var (s, own, who) = _fx.PlayerWith("KarmaFxSelf", c => { Alive(c); shape(c); }, map, X, Y);
        try
        {
            Viewer("Near", true, 1, 0);
            Viewer("Edge", true, World.FxHalfW, -World.FxHalfH);
            Viewer("OptionOff", false, 2, 0, option: false);
            Viewer("PastX", false, World.FxHalfW + 1, 0);
            Viewer("PastY", false, 0, -World.FxHalfH - 1);
            Viewer("Elsewhere", false, 0, 0, on: elsewhere);
            own.Clear();
            foreach (var v in there) v.Out.Clear();
            body(s, own, who, graphics =>
            {
                Assert.Equal(graphics, Over(own, s.PlayerId));
                foreach (var v in there)
                {
                    Assert.True(Over(v.Out, s.PlayerId).SequenceEqual(v.Sees ? graphics : Array.Empty<int>()),
                                $"{v.Name}: graphics [{string.Join(",", Over(v.Out, s.PlayerId))}]");
                    Assert.True(v.Out.Frames.Count == (v.Sees ? graphics.Length : 0), $"{v.Name}: {v.Out.Frames.Count} frames");
                }
            });
        }
        finally
        {
            foreach (var v in there) _fx.World.LeaveMap(v.S, v.Map);
            _fx.World.LeaveMap(s, map);
        }
    }

    private static List<(byte Op, string Body)> Bodies(RecordingOutbound to) => to.Frames.Select(f =>
    {
        Assert.True(TkPacket.TryParse(f, out var pkt, out _));
        return (pkt.Opcode, Convert.ToHexString(TkCrypt.Crypt(pkt.Body, pkt.Increment, TkCrypt.LoginKey)));
    }).ToList();

    private static List<int> Over(RecordingOutbound to, uint id) =>
        to.BodiesOf(ServerOp.Effect)
          .Where(b => b.Length >= 5 && BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0)) == id)
          .Select(b => b[4] - ServerConfig.Current.EfxWireOffset).ToList();
}
