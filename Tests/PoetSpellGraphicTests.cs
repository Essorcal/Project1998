using System.Buffers.Binary;
using System.Reflection;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// The poet's Dispell, Resurrect, Inspire and Inspiration families (sixteen spells) each draw their own graphic over the player
/// they are cast on, with their own sound from the caster. All sixteen used to draw graphic 6 over the caster, which in RTK's
/// scripts is the cast pose, <c>player:sendAction(6, 20)</c>, and the Resurrect family played sound 20, which RTK does not.
/// <para>The graphics are the ones <c>game-data/spell_effects.csv</c> has from the 2002-03 captures of the original client
/// (<c>docs/4.x/Protocol.md</c>, "Animations identified against nexusatlas"; the project owner, 2026-12-29, "Original client's").
/// The sounds are RTK's <c>player:playSound</c> under <c>rtklua/Accepted/Spells/poet/</c>: <c>dispell.lua:50, :117, :184, :251</c>,
/// <c>inspire.lua:41, :96, :151, :206</c>, <c>inspiration.lua:29, :71, :113, :155</c>; <c>resurrect.lua</c> has none.</para>
/// <para>Every cast is the real 0x0F frame. Nothing waits; a Dispell here rolls against 108 or more to land, or is cast until it
/// fails.</para>
/// </summary>
[Collection("world")]
public sealed class PoetSpellGraphicTests
{
    private const ushort CastMap = 64700, SelfMap = 64701, RefusedMap = 64702;   // content-free: no terrain, no spawns
    private const uint Mana = 10_000;
    private const int Pose = 6;

    private static readonly FieldInfo NextActionTick =
        typeof(Session).GetField("_nextActionTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo ActionCount =
        typeof(Session).GetField("_actionCount", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public PoetSpellGraphicTests(SessionFixture fx) => _fx = fx;

    /// <summary>On another player eight tiles off. The graphic goes to everyone around the target and the sound to everyone
    /// around the caster, so each of three viewers further out has one, both or neither; a viewer beside them with Magic Effect
    /// off has neither. Red with <c>ctx:fx(6, n)</c> back in the spell's verb.</summary>
    [Theory]
    [InlineData("dispell_poet", 10, 34)]
    [InlineData("remove_magic_poet", 71, 37)]
    [InlineData("return_natural_poet", 107, 34)]
    [InlineData("restore_balance_poet", 58, 95)]
    [InlineData("resurrect_poet", 11, 0)]
    [InlineData("return_spirit_poet", 96, 0)]
    [InlineData("mingken_blessing_poet", 116, 0)]
    [InlineData("death_undone_poet", 92, 0)]
    [InlineData("inspire_poet", 11, 22)]
    [InlineData("share_energy_poet", 12, 22)]
    [InlineData("bestow_power_poet", 70, 22)]
    [InlineData("release_focus_poet", 49, 22)]
    [InlineData("inspiration_poet", 11, 22)]
    [InlineData("draw_energy_poet", 16, 22)]
    [InlineData("harness_power_poet", 76, 22)]
    [InlineData("combine_focus_poet", 22, 22)]
    public void OnAnotherPlayer(string key, int graphic, int sound)
    {
        var caster = Player(CastMap, 40, c => Poet(c, key));
        var target = Player(CastMap, 48, c => { c.Mp = 100; c.Grouped = true; });
        var both = Player(CastMap, 33);              // 7 from the caster, 15 from the target
        var graphicOnly = Player(CastMap, 66);       // 26 from the caster, 18 from the target
        var neither = Player(CastMap, 28);           // 12 from the caster, 20 from the target
        var off = Player(CastMap, 41, c => c.SettingFlags &= ~Character.SettingBit(5));
        var all = new[] { caster, target, both, graphicOnly, neither, off };
        try
        {
            SessionFixture.FormParty(caster.S, target.S);
            if (Content.IsReviveSpell(Content.SpellByKey(key)!)) target.S.ReceiveEnvironmentDamage(1_000_000, "A test.");
            foreach (var p in all) p.Out.Clear();

            caster.S.Receive(SpellCastSupport.CastFrame(0, target.S.PlayerId));

            Assert.Contains($"You cast {Content.SpellByKey(key)!.Name}.", SpellCastSupport.MiniTexts(caster.Out));
            var drawn = new[] { (target.S.PlayerId, graphic) };
            var heard = sound == 0 ? Array.Empty<int>() : new[] { sound };
            Assert.Equal((Show(drawn), Show(heard)), Got(caster));
            Assert.Equal((Show(drawn), Show(heard)), Got(target));
            Assert.Equal((Show(drawn), Show(heard)), Got(both));
            Assert.Equal((Show(drawn), ""), Got(graphicOnly));
            Assert.Equal(("", ""), Got(neither));
            Assert.Equal(("", ""), Got(off));
            Assert.Equal(new[] { (caster.S.PlayerId, Pose) }, Poses(both.Out));
        }
        finally { foreach (var p in all) _fx.World.LeaveMap(p.S, CastMap); }
    }

    /// <summary>On yourself, which of the sixteen only the Dispell family allows: the same over you.</summary>
    [Theory]
    [InlineData("dispell_poet", 10, 34)]
    [InlineData("remove_magic_poet", 71, 37)]
    [InlineData("return_natural_poet", 107, 34)]
    [InlineData("restore_balance_poet", 58, 95)]
    public void OnYourself(string key, int graphic, int sound)
    {
        var caster = Player(SelfMap, 40, c => Poet(c, key));
        var seen = Player(SelfMap, 42);
        try
        {
            // The caster's Will is the target's too, so the roll is not certain (95 % at the default armour): until it lands.
            for (int i = 0; i < 40; i++)
            {
                Ready(caster.S);
                caster.Out.Clear(); seen.Out.Clear();
                caster.S.Receive(SpellCastSupport.CastFrame(0, caster.S.PlayerId));
                if (!SpellCastSupport.MiniTexts(caster.Out).Contains("Something went wrong.")) break;
            }
            var want = (Show(new[] { (caster.S.PlayerId, graphic) }), Show(new[] { sound }));
            Assert.Equal(want, Got(caster));
            Assert.Equal(want, Got(seen));
        }
        finally { foreach (var p in new[] { caster, seen }) _fx.World.LeaveMap(p.S, SelfMap); }
    }

    /// <summary>A cast that is refused or fails draws nothing and plays nothing: a Dispell whose roll is lost, a Resurrect on the
    /// living, an Inspire on yourself, an Inspiration outside the group.</summary>
    [Theory]
    [InlineData("dispell_poet", "Something went wrong.")]
    [InlineData("resurrect_poet", "Resurrect has no effect on the living.")]
    [InlineData("inspire_poet", "It doesn't work.")]
    [InlineData("inspiration_poet", "They must be in your group.")]
    public void ARefusedOrFailedCast(string key, string line)
    {
        // Will 0 against Will 255 and armour -60 leaves a Dispell 18 in 100, so a lost roll is soon found.
        var caster = Player(RefusedMap, 40, c => { Poet(c, key); c.Will = 0; });
        var target = Player(RefusedMap, 42, c => { c.Will = 255; c.Ac = -60; });
        try
        {
            uint aim = key == "inspire_poet" ? caster.S.PlayerId : target.S.PlayerId;
            for (int i = 0; ; i++)
            {
                Ready(caster.S);
                caster.Out.Clear(); target.Out.Clear();
                caster.S.Receive(SpellCastSupport.CastFrame(0, aim));
                if (SpellCastSupport.MiniTexts(caster.Out).Contains(line)) break;
                Assert.True(key == "dispell_poet" && i < 60, string.Join(" | ", SpellCastSupport.MiniTexts(caster.Out)));
            }
            Assert.Equal(("", ""), Got(caster));
            Assert.Equal(("", ""), Got(target));
        }
        finally { foreach (var p in new[] { caster, target }) _fx.World.LeaveMap(p.S, RefusedMap); }
    }

    // ===== helpers =======================================================================================

    private static void Poet(Character c, string key)
    {
        c.ClassName = "Poet"; c.Level = 99; c.Will = 255; c.MaxMp = Mana; c.Mp = Mana / 2; c.Grouped = true;
        c.Spells.Add(Content.SpellByKey(key)!.Id);
    }

    /// <summary>Free the shared cast slot and the budget of three casts a second, so that no cast waits out the one before.</summary>
    private static void Ready(Session s) =>
        s.WithState(() => { NextActionTick.SetValue(s, 0L); ActionCount.SetValue(s, 0); });

    private (Session S, RecordingOutbound Out) Player(ushort map, int x, Action<Character>? shape = null)
    {
        var (s, to, _) = _fx.PlayerWith($"PoetGraphic{Interlocked.Increment(ref _serial)}", c =>
        {
            c.Level = 50; c.Hp = 1_000; c.MaxHp = 1_000; c.MaxMp = Mana; c.Mp = Mana; c.MapXs = 100; c.MapYs = 100;
            shape?.Invoke(c);
        }, map, (ushort)x, 20);
        return (s, to);
    }

    private static string Show<T>(IEnumerable<T> items) => string.Join(" ", items);

    /// <summary>Every graphic this client was sent, over whom, and every sound.</summary>
    private static (string Graphics, string Sounds) Got((Session S, RecordingOutbound Out) p) =>
        (Show(p.Out.BodiesOf(ServerOp.Effect).Select(b =>
            (BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0)), b[4] - ServerConfig.Current.EfxWireOffset))),
         Show(p.Out.BodiesOf(ServerOp.Audio).Where(b => b[0] == 0).Select(b => (b[2] << 8) | b[3])));

    private static List<(uint, int)> Poses(RecordingOutbound to) =>
        to.BodiesOf(ServerOp.Action).Select(b => (BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0)), (int)b[4])).ToList();
}
