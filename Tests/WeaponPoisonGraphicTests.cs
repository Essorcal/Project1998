using System.Buffers.Binary;
using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// Burn (Flamefang's proc) and the weapon Venom (the Blood weapons') draw graphic 1 and play sound 24 when they land, and
/// draw graphic 1 again with every tick, with no sound (the project owner, 2026-12-29, "As RTK"). RTK's scripts send
/// <c>sendAnimation(1)</c> and <c>playSound(24)</c> at the cast and <c>sendAnimation(1)</c> in <c>while_cast</c>
/// (<c>rtklua/Accepted/Spells/NPCs/burn.lua:18,26,30,48,56</c>, <c>Spells/NPCs/venom.lua:22,30,34,58,71</c>). Both had no
/// <c>spell_effects.csv</c> row, so they landed and ticked with nothing to see or hear, and nothing complained.
/// <para>Each fact casts from the book: a weapon's proc is the same <c>ApplyCast</c> (<c>NpcDamageVerbTests</c> swings the
/// real weapons). No fact waits: the beats run at times the fact chooses.</para>
/// </summary>
[Collection("world")]
public sealed class WeaponPoisonGraphicTests
{
    private const ushort MobMap = 64737;   // content-free: no registry row, no terrain, no spawns
    private const ushort Arena = 3301;     // Tutor's Domain (Maps.csv MapPvP 1, MapSpells 1); no other class uses it
    private const int Flash = 1, Sfx = 24, Gap = World.PoisonTickMs;
    private const uint Vita = 1_000_000, Mana = 50_000;
    private static readonly FieldInfo NextTick =
        typeof(Session).GetField("_poisonNextTick", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public WeaponPoisonGraphicTests(SessionFixture fx) => _fx = fx;

    /// <summary>On a creature: a watcher beside it is sent the graphic over it and the sound once as it lands, and the graphic
    /// alone with every tick to the poison's end; one with Magic Effect off is sent none of it. The tick's damage and the
    /// cast's cost are as they were. Red without the two rows: nothing is sent.</summary>
    [Theory]
    [InlineData("venom", 60)]
    [InlineData("burn", 200)]
    public void OnACreature(string key, int cost)
    {
        var (caster, _, cc) = Placed(MobMap, 10, c => c.Spells.Add(Content.SpellByKey(key)!.Id));
        var (on, seen, _) = Placed(MobMap, 12);
        var (off, unseen, _) = Placed(MobMap, 13, c => c.SettingFlags &= ~Character.SettingBit(5));
        var mob = new Mob(_fx.World.AllocateMobId(), 1, 11, 10, "Burned", 50_000);
        _fx.World.AddMob(MobMap, mob);
        try
        {
            seen.Clear(); unseen.Clear();
            caster.Receive(SpellCastSupport.CastFrame(0, mob.Id));
            Assert.Equal(new[] { Flash }, Over(seen, mob.Id));
            Assert.Equal(new[] { Sfx }, Sounds(seen));
            Assert.Empty(Over(unseen, mob.Id));
            Assert.Empty(Sounds(unseen));
            Assert.Equal(Mana - (uint)cost, cc.Mp);
            Assert.Equal(key == "burn" ? 1_000 : 500, mob.PoisonTickDam);

            _fx.World.UnderWorldLockForTest(() =>
            {
                var ctx = _fx.World.MobTickContextForTest(MobMap);
                long start = mob.PoisonNextTick - Gap, length = mob.PoisonUntil - start;
                for (long t = 101; t <= length + 3 * Gap; t += 333)
                {
                    World.MobAiTick.StepStatusBeats(ctx, mob, start + t);
                    Assert.Equal(ctx.TrapDamage.Count, ctx.FxRepeats.Count);   // on the beat of the tick, and on no other
                }
                Assert.Equal(length / Gap - 1, ctx.FxRepeats.Count);
                Assert.All(ctx.FxRepeats, f => Assert.Equal((mob.Id, Flash, 0), (f.id, f.anim, f.sound)));
            });
        }
        finally
        {
            _fx.World.DespawnMob(MobMap, mob);
            Leave(MobMap, caster, on, off);
        }
    }

    /// <summary>On a player where they may land (a PvP map): the same over the player, on their own client and a watcher's,
    /// for their 160 s, with the vita each tick takes as it was. Red without the two rows: nothing is sent.</summary>
    [Theory]
    [InlineData("venom")]
    [InlineData("burn")]
    public void OnAPlayer(string key)
    {
        var (caster, _, _) = Placed(Arena, 10, c => c.Spells.Add(Content.SpellByKey(key)!.Id));
        var (target, own, tc) = Placed(Arena, 11);
        var (on, seen, _) = Placed(Arena, 12);
        var (off, unseen, _) = Placed(Arena, 13, c => c.SettingFlags &= ~Character.SettingBit(5));
        try
        {
            own.Clear(); seen.Clear(); unseen.Clear();
            caster.Receive(SpellCastSupport.CastFrame(0, target.PlayerId));
            Assert.True(target.Poisoned);
            foreach (var to in new[] { own, seen })
            {
                Assert.Equal(new[] { Flash }, Over(to, target.PlayerId));
                Assert.Equal(new[] { Sfx }, Sounds(to));
            }

            for (int tick = 1; tick <= 20; tick++)
            {
                own.Clear(); seen.Clear();
                long due = 0;
                target.WithState(() => due = (long)NextTick.GetValue(target)!);
                target.TickPoison(due - 1);
                Assert.Empty(Over(own, target.PlayerId));
                target.TickPoison(due);
                Assert.Equal(Vita - 1_500u * (uint)tick, tc.Hp);
                foreach (var to in new[] { own, seen })
                {
                    Assert.Equal(new[] { Flash }, Over(to, target.PlayerId));
                    Assert.Empty(Sounds(to));
                }
            }
            Assert.Empty(Over(unseen, target.PlayerId));
            Assert.Empty(Sounds(unseen));
        }
        finally { Leave(Arena, caster, target, on, off); }
    }

    /// <summary>The rows bring the graphic and the sound and nothing else: a row's archetype gives a Damage spell the shared
    /// cast delay, its action cell the pose and its aether a wait. Red with the rows written as Damage rows, as Bolt's is.</summary>
    [Theory]
    [InlineData("venom")]
    [InlineData("burn")]
    public void TheRowChangesNothingElse(string key)
    {
        var sp = Content.SpellByKey(key)!;
        var fx = Content.FxFor(sp);
        Assert.NotNull(fx);
        Assert.Equal(new SpellFx(key, "Utility", 0, "", "", "", 0, "", "", "", Flash, Sfx, 0, Content.NoPcAlign), fx);
        Assert.Equal((0, (byte)ActionType.Magic), (Content.CastDelayMs(sp), Content.CastActionType(sp)));
        Assert.True(SpellScript.HasVerb(Content.SpellParams[key]["verb"]));   // the verb runs, so the archetype is never read
    }

    // ===== helpers =======================================================================================

    private static int[] Over(RecordingOutbound to, uint id) =>
        to.BodiesOf(ServerOp.Effect)
          .Where(b => b.Length >= 5 && BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0)) == id)
          .Select(b => b[4] - ServerConfig.Current.EfxWireOffset).ToArray();

    /// <summary>The sound ids a client was told to play: a 0x19 of type 0 carries the id at bytes 2 and 3.</summary>
    private static int[] Sounds(RecordingOutbound to) =>
        to.BodiesOf(ServerOp.Audio).Where(b => b[0] == 0).Select(b => (b[2] << 8) | b[3]).ToArray();

    private (Session, RecordingOutbound, Character) Placed(ushort map, ushort x, Action<Character>? more = null) =>
        _fx.PlayerWith($"WeaponPoison{Interlocked.Increment(ref _serial)}", c =>
        {
            c.MaxHp = Vita; c.Hp = Vita; c.MaxMp = Mana; c.Mp = Mana; c.Level = 99; c.Dir = 1;
            if (Content.Maps.TryGetValue(map, out var m)) { c.MapXs = m.Xs; c.MapYs = m.Ys; }
            else { c.MapXs = 100; c.MapYs = 100; }
            more?.Invoke(c);
        }, map, x, 10);

    private void Leave(ushort map, params Session[] who) { foreach (var s in who) _fx.World.LeaveMap(s, map); }
}
