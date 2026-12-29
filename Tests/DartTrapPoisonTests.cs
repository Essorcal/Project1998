using System.Buffers.Binary;
using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// The poison dart trap on a creature, as RTK (the project owner, 2026-12-29). RTK's click takes the trap away and then
/// returns if the creature carries any of the <c>venoms</c>
/// (<c>rtklua/Accepted/NPCs/trap/rogue_traps/poison_dart_trap.lua:17-25</c>, <c>Spells/spellTables.lua:129-142</c>, the
/// trap's own key among them); else <c>cast</c> sets the duration and sends animation 11 (<c>:49</c>). The trap used to
/// write its own poison over a running one, which could cut it short, and drew nothing, and nothing complained.
/// <para>No fact waits: each poison is laid by its real verb or its real trap, and the ends are read back, not waited for.</para>
/// </summary>
[Collection("world")]
public sealed class DartTrapPoisonTests
{
    private const ushort Map = 64738;   // content-free: no registry row, no terrain, no spawns
    private const uint TrapOwner = 77;
    private const long TenMinutes = 600_000;
    private const string DartKey = "poison_dart_trap";
    private static readonly FieldInfo Markers =
        typeof(Session).GetField("_trapMarkers", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public DartTrapPoisonTests(SessionFixture fx) => _fx = fx;

    /// <summary>A creature under any poison that steps on a dart trap keeps that poison whole: its end, next tick, damage,
    /// owner, slot and flash. The trap is gone, and its marker with it from a client that had spotted it, and no graphic is
    /// drawn. Red with the trap writing its poison whatever runs: the end, the owner and the graphics; red with the refusal
    /// put before the trap is used up: the trap and its marker.</summary>
    [Theory]
    [InlineData("venom_mage")]
    [InlineData("spirits_leech_mage")]
    [InlineData("venom")]
    [InlineData("burn")]
    [InlineData(World.ToxicSprayTrap)]
    [InlineData(DartKey)]
    public void ARunningPoisonIsLeftWhole(string poison) => Scene((mob, caster, seen, _) =>
    {
        switch (poison)
        {
            case World.ToxicSprayTrap: Step(mob, World.ToxicSprayTrap, 5); break;
            case DartKey: Step(mob, "poison", 5); Move(mob, TenMinutes); break;
            default: Assert.True(Cast(caster, poison, mob)); break;
        }
        _fx.World.FlushTickForTest(new World.TickQueues());   // the laying's own graphic is out
        var before = State(mob);
        Assert.Equal(poison, _fx.World.MobStatusKey(mob, "venoms"));

        uint trap = Place(mob, "poison", TrapOwner);
        caster.WithState(() => caster.LuaRevealTraps());
        Assert.True(Marked(caster, trap));
        seen.Clear();
        StepOn(mob);
        _fx.World.FlushTickForTest(new World.TickQueues());

        Assert.Equal(before, State(mob));
        Assert.Empty(_fx.World.TrapsNear(Map, mob.X, mob.Y, 3));
        Assert.False(Marked(caster, trap));
        Assert.NotEmpty(seen.BodiesOf(ServerOp.Despawn));     // the marker rubbed out
        Assert.Empty(Over(seen, mob.Id));
    });

    /// <summary>A dart trap that poisons a creature draws graphic 11 over it once, with no sound, to whoever is near with Magic
    /// Effect on, a player well past the sound's reach included (the route of the other traps' graphics). Red without the
    /// graphic: nothing; red with <c>Session.EffectOver</c> not asking the option: the viewer with it off sees it.</summary>
    [Fact]
    public void ItsGraphicIsDrawnOnceWhereItPoisons() => Scene((mob, _, seen, unseen) =>
    {
        var (far, farOut, _) = Placed(25, _ => { });   // 14 tiles off: outside the sound's 9, inside the graphic's 19
        try
        {
            seen.Clear(); unseen.Clear(); farOut.Clear();
            Step(mob, "poison", TrapOwner);
            Assert.Empty(Over(seen, mob.Id));                 // queued under the lock, sent by the flush
            for (int i = 0; i < 3; i++) _fx.World.FlushTickForTest(new World.TickQueues());
            Assert.Equal(new[] { 11 }, Over(seen, mob.Id));
            Assert.Equal(new[] { 11 }, Over(farOut, mob.Id));
            Assert.Empty(Over(unseen, mob.Id));
            Assert.Empty(seen.BodiesOf(ServerOp.Audio));
            Assert.Equal((TrapOwner, 1_000, 1), (mob.PoisonOwnerId, mob.PoisonTickDam, mob.FxRepeats!.Single().Anim));
        }
        finally { _fx.World.LeaveMap(far, Map); }
    });

    /// <summary>A venom cast on a creature under a dart trap's poison is refused with the line it always had, and the slot is the
    /// dart's, to the end of its poison. Once that is over the venom lands and the slot, the poison and the one flash are the
    /// venom's; a dart trap then leaves that alone. Red with the trap leaving the slot free: no key in it.</summary>
    [Fact]
    public void AVenomLandsOnceTheDartsPoisonIsOver() => Scene((mob, caster, _, _) =>
    {
        Step(mob, "poison", TrapOwner);
        Assert.Equal(new Mob.MobStatus(mob.PoisonUntil, DartKey), mob.Statuses!["venoms"]);
        Move(mob, TenMinutes);
        var before = State(mob);
        Assert.False(Cast(caster, "venom_mage", mob, out string line));
        Assert.Equal("Another spell of this type is in effect.", line);
        Assert.Equal(before, State(mob));

        Move(mob, Environment.TickCount64 - mob.PoisonUntil);   // its time runs out
        Assert.True(Cast(caster, "venom_mage", mob, out _));
        Assert.Equal(caster.PlayerId, mob.PoisonOwnerId);
        Assert.True(mob.PoisonUntil > Environment.TickCount64);
        Assert.Equal(new Mob.MobStatus(mob.PoisonUntil, "venom_mage"), mob.Statuses["venoms"]);
        var flash = Assert.Single(mob.FxRepeats!, f => f.Until > Environment.TickCount64);
        Assert.Equal(("venom_mage", 1, mob.PoisonUntil), (flash.Key, flash.Anim, flash.Until));

        before = State(mob);
        Step(mob, "poison", TrapOwner);
        Assert.Equal(before, State(mob));
    });

    // ===== helpers =======================================================================================

    /// <summary>Everything a creature's poison is made of.</summary>
    private static (long, long, int, uint, Mob.MobStatus, string) State(Mob mob) =>
        (mob.PoisonUntil, mob.PoisonNextTick, mob.PoisonTickDam, mob.PoisonOwnerId, mob.Statuses!["venoms"],
         string.Join(" ", mob.FxRepeats!.Where(f => f.Until != 0).Select(f => $"{f.Key}/{f.Anim}/{f.EveryMs}/{f.Next}/{f.Until}")));

    /// <summary>Move every time of the creature's poison by <paramref name="ms"/>, as a clock standing elsewhere would: a trap's
    /// can be as short as 3 s, which a slow machine could outlast.</summary>
    private void Move(Mob mob, long ms) => _fx.World.UnderWorldLockForTest(() =>
    {
        mob.PoisonUntil += ms; mob.PoisonNextTick += ms;
        var slot = mob.Statuses!["venoms"];
        mob.SetStatus("venoms", slot.Until + ms, slot.Key);
        foreach (var fx in mob.FxRepeats!) { fx.Until += ms; fx.Next += ms; }
    });

    private static bool Marked(Session s, uint trap)
    {
        bool marked = false;
        s.WithState(() => marked = ((System.Collections.IDictionary)Markers.GetValue(s)!).Contains(trap));
        return marked;
    }

    private static int[] Over(RecordingOutbound to, uint id) =>
        to.BodiesOf(ServerOp.Effect)
          .Where(b => b.Length >= 5 && BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0)) == id)
          .Select(b => b[4] - ServerConfig.Current.EfxWireOffset).ToArray();

    /// <summary>Put a trap on the tile east of the creature; its id.</summary>
    private uint Place(Mob mob, string kind, uint owner)
    {
        _fx.World.PlaceTrap(Map, (ushort)(mob.X + 1), mob.Y, kind, owner, Environment.TickCount64 + 600_000);
        return Assert.Single(_fx.World.TrapsNear(Map, mob.X + 1, mob.Y, 0)).Id;
    }

    private void StepOn(Mob mob) => _fx.World.UnderWorldLockForTest(() =>
        Assert.True(World.MobMovement.StepToForTest(_fx.World.MobTickContextForTest(Map), mob, mob.X + 1, mob.Y, 1)));

    private void Step(Mob mob, string kind, uint owner) { Place(mob, kind, owner); StepOn(mob); }

    private static bool Cast(Session caster, string key, Mob mob) => Cast(caster, key, mob, out _);

    /// <summary>The verb as a cast runs it, with the spell's real row; the last line it said. The roll is put at its longest, so
    /// that no poison can run out under a slow machine.</summary>
    private static bool Cast(Session caster, string key, Mob mob, out string line)
    {
        var row = new Dictionary<string, string>(Content.SpellParams[key]) { ["base"] = "600000", ["duration"] = "600000" };
        var sent = Outbounds[caster];
        sent.Clear();
        bool ok = caster.WithState(() =>
            SpellScript.Run("venom", new SpellContext(caster, Content.SpellByKey(key)!, mob.Id, null), row)) == true;
        line = SpellCastSupport.MiniTexts(sent).LastOrDefault() ?? "";
        return ok;
    }

    private static readonly Dictionary<Session, RecordingOutbound> Outbounds = new();

    /// <summary>A creature of 1,000,000 vita, a caster beside it, and two watchers: Magic Effect on (the caster's own client)
    /// and off.</summary>
    private void Scene(Action<Mob, Session, RecordingOutbound, RecordingOutbound> body)
    {
        var (caster, seen, _) = Placed(9, _ => { });
        var (off, unseen, _) = Placed(8, c => c.SettingFlags &= ~Character.SettingBit(5));
        var mob = new Mob(_fx.World.AllocateMobId(), 1, 11, 10, "Darted", 1_000_000);
        _fx.World.AddMob(Map, mob);
        Outbounds[caster] = seen;
        try { body(mob, caster, seen, unseen); }
        finally
        {
            Outbounds.Remove(caster);
            _fx.World.DespawnMob(Map, mob);
            _fx.World.LeaveMap(caster, Map);
            _fx.World.LeaveMap(off, Map);
        }
    }

    private (Session, RecordingOutbound, Character) Placed(ushort x, Action<Character> more) =>
        _fx.PlayerWith($"DartTrap{Interlocked.Increment(ref _serial)}", c =>
        {
            c.MaxHp = 10_000; c.Hp = 10_000; c.MaxMp = 50_000; c.Mp = 50_000; c.Level = 99; c.Dir = 1;
            c.MapXs = 100; c.MapYs = 100;
            more(c);
        }, Map, x, 10);
}
