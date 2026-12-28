using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// How often the Doze and Sleep families (<c>verbs.arch_debuff</c> in <c>game-data/spell_verbs.lua</c>) redraw their
/// graphic: every 1.5 s over a creature (the project owner, 2026-12-23, "1.5 s, as RTK"). Over a player the setting is
/// 1 s, as before, and the graphic comes about every 1.33 s: <c>Session.TickSleep</c> times each redraw from the 333 ms
/// heartbeat that drew the last one. RTK redraws it from the scripts' <c>while_cast</c> (<c>rtklua/Accepted/Spells/mage/sleep.lua:42-48</c>,
/// <c>doze.lua:53-59</c> and their reskins), which a creature's timer runs every 1.5 s
/// (<c>rtk/src/map/mob.c:653-655</c>, <c>:685-686</c>) and a player's every second (<c>rtk/src/map/pc.c:192</c>). One figure
/// used to serve both.
///
/// <para>Every cast is the real 0x0F frame, aimed by id. The hold rolls to land, so fresh casters at fresh targets until one
/// does, at most 40. The arena is a real PvP map no other class uses.</para>
/// </summary>
[Collection("world")]
public sealed class SleepBeatTests
{
    private const ushort FieldMap = 63965, Arena = 3014;   // content-free; Elixir Arena (Maps.csv MapPvP 1, MapSpells 1)
    private const int SleepAnim = 2, Tries = 40;

    private static readonly FieldInfo PlayerEvery =
        typeof(Session).GetField("_sleepFxEvery", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly SessionFixture _fx;
    private static int _serial;
    public SleepBeatTests(SessionFixture fx) => _fx = fx;

    /// <summary>Red with the creature's figure taken out of the verb's table: 1,000.</summary>
    [Theory]
    [InlineData("doze_mage")]
    [InlineData("voids_touch_mage")]
    [InlineData("still_ethers_mage")]
    [InlineData("still_waters_mage")]
    [InlineData("sleep_mage")]
    [InlineData("sweet_musings_mage")]
    [InlineData("essence_of_poppies_mage")]
    [InlineData("stillness_mage")]
    public void ASleepOnACreatureRedrawsEvery1500Ms(string key)
    {
        for (int i = 0; i < Tries; i++)
        {
            var mob = new Mob(_fx.World.AllocateMobId(), 1, 11, 10, $"Sleep beat {Interlocked.Increment(ref _serial)}", 50_000);
            _fx.World.AddMob(FieldMap, mob);
            var caster = Caster(key, FieldMap);
            try
            {
                caster.Receive(SpellCastSupport.CastFrame(0, mob.Id));
                if (_fx.World.MobStatusKey(mob, Mob.SleepSlot) != key) continue;
                Assert.True(mob.FxRepeatOf(key) is { Anim: SleepAnim, EveryMs: 1_500 },
                            $"{mob.FxRepeatOf(key)?.Anim}/{mob.FxRepeatOf(key)?.EveryMs}");
                return;
            }
            finally { _fx.World.DespawnMob(FieldMap, mob); _fx.World.LeaveMap(caster, FieldMap); }
        }
        Assert.Fail($"{key} held no creature in {Tries} casts");
    }

    /// <summary>The Doze family, the ones that can hold a player, keep the 1,000 ms setting. This reads the setting, not the
    /// rate it gives, which is about 1.33 s (the class note). Red with the creature's figure given to both: 1,500.</summary>
    [Theory]
    [InlineData("doze_mage")]
    [InlineData("voids_touch_mage")]
    [InlineData("still_ethers_mage")]
    [InlineData("still_waters_mage")]
    public void ADozeOnAPlayerStillRedrawsEverySecond(string key)
    {
        for (int i = 0; i < Tries; i++)
        {
            var target = Placed($"SleepBeatT{Interlocked.Increment(ref _serial)}", Arena, 11, _ => { });
            var caster = Caster(key, Arena);
            try
            {
                caster.Receive(SpellCastSupport.CastFrame(0, target.PlayerId));
                if (!target.Asleep) continue;
                Assert.Equal(1_000, PlayerEvery.GetValue(target));
                return;
            }
            finally { _fx.World.LeaveMap(target, Arena); _fx.World.LeaveMap(caster, Arena); }
        }
        Assert.Fail($"{key} held no player in {Tries} casts");
    }

    private Session Caster(string key, ushort map) =>
        Placed($"SleepBeatC{Interlocked.Increment(ref _serial)}", map, 10, c =>
        {
            c.ClassName = "Mage"; c.Level = 99; c.Will = 255; c.Dir = 1;
            c.MaxMp = 50_000; c.Mp = 50_000;
            c.Spells.Add(Content.SpellByKey(key)!.Id);
        });

    private Session Placed(string name, ushort map, ushort x, Action<Character> more) =>
        _fx.PlayerWith(name, c =>
        {
            c.MaxHp = 10_000; c.Hp = 5_000;
            if (Content.Maps.TryGetValue(map, out var m)) { c.MapXs = m.Xs; c.MapYs = m.Ys; }
            else { c.MapXs = 100; c.MapYs = 100; }
            more(c);
        }, map, x, 10).session;
}
