using System.Reflection;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;
using static Tests.Support.RelogSupport;

namespace Tests;

/// <summary>
/// A player who logs out under a Doze is held at the next login for the time it had left (the project owner, 2026-12-29, as RTK).
/// Only its slot used to be saved, so a relog freed them while the profile still named the Doze and another could not land.
/// <para>RTK stops the player's timers at the disconnect (<c>rtk/src/map/clif.c:10946</c>), saves each duration as time left
/// (<c>rtk/src/char/char_db.c:640</c>, <c>:1380</c>), and its login runs the spell's <c>recast</c>, which sets <c>sleep = 1.3</c>
/// again (<c>rtklua/Accepted/Spells/mage/doze.lua</c>).</para>
/// <para>Each Doze is laid by another player's real 0x0F frame. The logout is the real teardown; the time away is moved, not
/// waited for.</para>
/// </summary>
[Collection("world")]
public sealed class DozeRelogTests
{
    private const ushort Arena = 3018;   // PvP on, no spawns
    private const uint Vita = 10_000;
    private const int Raw = 333, TenMinutes = 600_000;
    private const long Day = 86_400_000;

    private static readonly FieldInfo Until = Field("_sleepUntil"), Amp = Field("_dmgAmp"), AmpUntil = Field("_dmgAmpUntil"),
        FxNext = Field("_sleepFxNext"), Frozen = Field("_waitsFrozenAt"), NextAction = Field("_nextActionTick"),
        Actions = Field("_actionCount"), Dirty = Field("_dirty"), Leaving = Field("_leaving");

    private readonly SessionFixture _fx;
    private static int _serial;
    public DozeRelogTests(SessionFixture fx) => _fx = fx;

    public static TheoryData<string> Dozes => new() { "doze_mage", "voids_touch_mage", "still_ethers_mage", "still_waters_mage" };

    /// <summary>All four, a day away: asleep for what was left at the logout, the slot and the harder next hit ending with the hold,
    /// no cast while it lasts, the graphic on its beat, and the first real hit wakes them and lands 1.3 times, once. Red with
    /// <c>RestoreHeld</c>'s Doze half out (free, and the hit lands 333), and with the slot left to the clock.</summary>
    [Theory]
    [MemberData(nameof(Dozes))]
    public void ItHoldsForTheTimeLeftAtTheLogout(string key) => Dozed(key, v =>
    {
        LogOut(v.S);
        long left = Read<long>(v.S, Until) - Read<long>(v.S, Frozen);
        Away(_fx, v.C.Name, Day);
        var back = LogIn(_fx, v.C.Name, Arena);
        try
        {
            var s = back.S;
            long until = Read<long>(s, Until);
            Assert.InRange(until, back.From + left, back.To + left);
            Assert.Equal((true, (key, until), (1.3, until)),
                         (s.Asleep, Slot(s, Mob.SleepSlot), (Read<double>(s, Amp), Read<long>(s, AmpUntil))));

            s.Receive(SpellCastSupport.CastFrame(0));
            Assert.Equal(new[] { "You are asleep." }, SpellCastSupport.MiniTexts(back.Out));

            back.Out.Clear();
            s.WithState(() => FxNext.SetValue(s, 0L));
            s.TickSleep();
            Assert.Equal(2, Assert.Single(back.Out.BodiesOf(ServerOp.Effect))[4] - ServerConfig.Current.EfxWireOffset);

            foreach (int lands in new[] { 432, Raw })
            {
                back.C.Hp = Vita;
                s.ReceiveMobSpell(Raw, new Mob { Id = 9001, Name = "Cave bat", Key = "no_such_mob", Level = 1, X = 13, Y = 16 }, "Ice ray");
                Assert.Equal((lands, false, ""), ((int)(Vita - back.C.Hp), s.Asleep, Slot(s, Mob.SleepSlot).Key));
            }
        }
        finally { _fx.World.LeaveMap(back.S, Arena); }
    });

    /// <summary>The hold ends at its own time after the relog, and the slot and the bonus with it. One whose time was up at the
    /// logout, and one woken before it, are not in the row and hold nobody.</summary>
    [Fact]
    public void ItEndsAtItsTimeAndOneThatIsOverDoesNotComeBack()
    {
        Dozed("doze_mage", v =>
        {
            LogOut(v.S);
            var back = LogIn(_fx, v.C.Name, Arena);
            try
            {
                Pass(back.S, TenMinutes + 1_000);
                back.S.TickSleep();
                Assert.Equal((false, 0L, ("", 0L)), (back.S.Asleep, Read<long>(back.S, Until), Slot(back.S, Mob.SleepSlot)));
                Assert.True(Read<long>(back.S, AmpUntil) < Environment.TickCount64);
            }
            finally { _fx.World.LeaveMap(back.S, Arena); }
        });
        foreach (bool woken in new[] { false, true })
            Dozed("doze_mage", v =>
            {
                if (woken) v.S.WithState(() => v.S.WakeUp(byDamage: true));
                else Pass(v.S, TenMinutes);
                LogOut(v.S);
                Assert.DoesNotContain(Row(_fx, v.C.Name).StatusFlags.Keys, k => k.StartsWith("held.", StringComparison.Ordinal));
                var back = Load(_fx, v.C.Name);
                Assert.Equal((false, 0.0, ""), (back.S.Asleep, Read<double>(back.S, Amp), Slot(back.S, Mob.SleepSlot).Key));
            });
    }

    /// <summary>No relog makes it longer: the next login's kick of the parked session, ten minutes later, writes what the logout
    /// wrote, and a second login while the first is on carries what is left then. Red with the capture counting from now for a session that
    /// has ended.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AKickCarriesWhatIsLeft(bool afterALogout) => Dozed("doze_mage", v =>
    {
        long until = Read<long>(v.S, Until), before = Environment.TickCount64, first = 0;
        if (afterALogout)
        {
            LogOut(v.S);
            first = Row(_fx, v.C.Name).StatusFlags["held.doze.left"];
            Pass(v.S, TenMinutes);
        }
        Assert.True(v.S.KickForReplacement());
        long left = Row(_fx, v.C.Name).StatusFlags["held.doze.left"];
        if (afterALogout) Assert.Equal(first, left);
        Assert.InRange(left, until - Environment.TickCount64, until - before);
        var back = Load(_fx, v.C.Name);
        Assert.InRange(Read<long>(back.S, Until), back.From + left, back.To + left);
    });

    /// <summary>Nothing wakes, dozes or draws one who is leaving or whom a second login has replaced, though the heartbeat still holds
    /// them. Red with the test taken out of <c>Session.TickSleep</c> or <c>Session.ReceiveSleep</c>.</summary>
    [Theory]
    [InlineData("leaving")]
    [InlineData("replaced")]
    public void NothingHappensToOneWhoHasGone(string how) => Dozed("doze_mage", v =>
    {
        if (how == "replaced") Assert.True(v.S.KickForReplacement());
        else v.S.WithState(() => Leaving.SetValue(v.S, true));
        v.Out.Clear();
        v.S.WithState(() => FxNext.SetValue(v.S, 0L));
        v.S.TickSleep();
        Pass(v.S, TenMinutes);
        long until = Read<long>(v.S, Until);
        v.S.TickSleep();
        v.S.ReceiveSleep(Mob.SleepSlot, 1_000, "still_waters_mage", "Still waters", 2, 1_000);
        Assert.Equal((until, "doze_mage"), (Read<long>(v.S, Until), Slot(v.S, Mob.SleepSlot).Key));
        Assert.Empty(v.Out.Frames);
    });

    /// <summary>Not a Sleep trap's sleep: its slot comes back by the clock, as it did, and it holds nobody after a relog. RTK's does
    /// not either (its <c>recast</c> is looked up by the spell's name, <c>sleep_trap</c>, and its table has another). Red with
    /// <c>DozeSlot</c> taking any sleep.</summary>
    [Fact]
    public void ASleepTrapsSleepIsNotHeldOver()
    {
        var v = Player("Trapped", 12);
        try
        {
            v.S.SpringSetTrap("sleep", 77);
            Assert.True(v.S.Asleep);
            LogOut(v.S);
            Assert.DoesNotContain(Row(_fx, v.C.Name).StatusFlags.Keys, k => k.StartsWith("held.", StringComparison.Ordinal));
            var back = Load(_fx, v.C.Name);
            Assert.Equal((false, World.SleepTrapKey), (back.S.Asleep, Slot(back.S, Mob.SleepSlot).Key));
        }
        finally { _fx.World.LeaveMap(v.S, Arena); }
    }

    /// <summary>A Doze is written by the next autosave, and a woken player's row without it by the next one, so a crash does not put
    /// them back to sleep. A row with the slot alone, as the server before this one saved it, holds nobody. Red with
    /// <c>MarkDirty</c> out of <c>ReceiveSleep</c> or <c>WakeUp</c>.</summary>
    [Fact]
    public void TheNextAutosaveKnows() => Dozed("doze_mage", v =>
    {
        Assert.True(Read<bool>(v.S, Dirty));
        v.S.WithState(() => v.S.FlushNow());
        Assert.InRange(Row(_fx, v.C.Name).StatusFlags["held.doze.left"], 1, TenMinutes);

        EditRow(_fx, v.C.Name, e =>
        {
            foreach (string k in e.StatusFlags.Keys.Where(k => k.StartsWith("held.", StringComparison.Ordinal)).ToList())
                e.StatusFlags.Remove(k);
        });
        var old = Load(_fx, v.C.Name);
        Assert.Equal((false, "doze_mage"), (old.S.Asleep, Slot(old.S, Mob.SleepSlot).Key));

        v.S.WithState(() => { v.S.FlushNow(); Dirty.SetValue(v.S, false); v.S.WakeUp(byDamage: true); });
        Assert.True(Read<bool>(v.S, Dirty));
        v.S.WithState(() => v.S.FlushNow());
        Assert.False(Row(_fx, v.C.Name).StatusFlags.ContainsKey("held.doze.left"));
    });

    // ===== helpers =======================================================================================

    private sealed record Who(Session S, RecordingOutbound Out, Character C);

    /// <summary>A player on the Savage Arena put to sleep by another player's real cast, then given ten minutes of it, so that no
    /// fact depends on the 10 s.</summary>
    private void Dozed(string key, Action<Who> body)
    {
        var v = Player("Dozed", 12);
        var by = Player("Caster", 14, key);
        try
        {
            for (int i = 0; Read<long>(v.S, Until) == 0; i++)
            {
                Assert.True(i < 60, $"{key} did not take hold in 60 casts");
                by.S.WithState(() => { NextAction.SetValue(by.S, 0L); Actions.SetValue(by.S, 0); });
                SpellCastSupport.ClearAether(by.S, key);
                by.S.Receive(SpellCastSupport.CastFrame(0, v.S.PlayerId));
            }
            Pass(v.S, -(TenMinutes - 10_000));
            Assert.True(v.S.Asleep);
            body(v);
        }
        finally { _fx.World.LeaveMap(v.S, Arena); _fx.World.LeaveMap(by.S, Arena); }
    }

    private Who Player(string stem, int x, params string[] book)
    {
        var (s, o, ch) = _fx.PlayerWith($"DozeRelog{stem}{Interlocked.Increment(ref _serial)}", c =>
        {
            c.ClassName = "Mage"; c.Level = 99; c.Will = 3; c.Ac = 0;
            c.MaxHp = Vita; c.Hp = Vita; c.MaxMp = 50_000; c.Mp = 50_000; c.Map = Arena;
            c.MapXs = 100; c.MapYs = 100;
            foreach (string key in book) c.Spells.Add(Content.SpellByKey(key)!.Id);
        }, Arena, (ushort)x, 16);
        return new Who(s, o, ch);
    }
}
