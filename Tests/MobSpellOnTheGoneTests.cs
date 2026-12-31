using System.Reflection;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A creature's spell on a player who is leaving, or whose session a second login has replaced, shows no graphic and plays no
/// sound where they stood. The world picks its targets under its own lock and lands the spells after it, so a logout or a kick
/// can come in between. What the spell does is as it was: the blow lands on one who is leaving, by the project owner's decision
/// (2026-12-30), and not on one replaced, whom no blow hurts (<c>Session.TakeDamage</c>). The creature still shouts.
/// <c>Session.ApplyMobSpell</c>.
/// </summary>
[Collection("world")]
public sealed class MobSpellOnTheGoneTests
{
    private const int Graphic = 10, Sound = 12, Blow = 40;

    private readonly SessionFixture _fx;
    private static int _serial;
    public MobSpellOnTheGoneTests(SessionFixture fx) => _fx = fx;

    private static FieldInfo Private(string name) =>
        typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>One who is there is drawn on and heard, by themselves and by a watcher; one who has gone is not, by either. The
    /// shout reaches the watcher all three times, and the vita taken is what it was. Red for the two who have gone with
    /// <c>LeavingOrReplaced</c> out of <c>ApplyMobSpell</c>, and in the leaving one's vita with the whole spell refused.</summary>
    [Theory]
    [InlineData("", Blow)]
    [InlineData("_leaving", Blow)]
    [InlineData("_replaced", 0)]
    public void OneWhoHasGoneIsNotDrawnOn(string gone, int taken)
    {
        ushort map = SessionFixture.FreshMap();
        var (s, own, c) = Player(map, 10);
        var (w, watcher, _) = Player(map, 11);
        try
        {
            var mob = new Mob(_fx.World.AllocateMobId(), 1, 10, 9, "Scourge caster", 10);
            var spell = new Content.MobSpellDef(MobKey: "test_caster", Name: "Scourge", Effect: "damage", Chance: 1, EveryMs: 0,
                Range: 1, Amount: Blow, Stat: "", Category: "", DurationMs: 0, Anim: Graphic, Sound: Sound, Say: "** scourge **");
            uint before = c.Hp;
            own.Clear(); watcher.Clear();
            s.WithState(() =>
            {
                if (gone.Length > 0) Private(gone).SetValue(s, gone == "_leaving" ? true : 1);
                try { s.ApplyMobSpell(mob, spell); }
                finally { if (gone.Length > 0) Private(gone).SetValue(s, gone == "_leaving" ? false : 0); }
            });
            int drawn = gone.Length > 0 ? 0 : 1;
            foreach (var o in new[] { own, watcher })
                Assert.Equal((drawn, drawn), (o.BodiesOf(ServerOp.Effect).Count, o.BodiesOf(ServerOp.Audio).Count));
            Assert.Single(watcher.BodiesOf(ServerOp.Speech));
            Assert.Equal(before - (uint)taken, c.Hp);
        }
        finally { _fx.World.LeaveMap(w, map); _fx.World.LeaveMap(s, map); }
    }

    private (Session S, RecordingOutbound Out, Character C) Player(ushort map, ushort x) =>
        _fx.PlayerWith($"MobSpellGone{Interlocked.Increment(ref _serial)}", c =>
        {
            c.Level = 50; c.Ac = 0; c.MaxHp = 1_000; c.Hp = 1_000; c.MapXs = 100; c.MapYs = 100;
        }, map, x, 10);
}
