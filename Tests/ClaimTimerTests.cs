using System.Collections;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// #441: the row a parcel or mail claim writes carries the character's timed effects and spell waits as of the claim.
/// <c>Session.CaptureAndWriteWith</c> was the one writer that did not capture them first, so its row held a freshly
/// serialized bag beside the timers of some earlier write, and only a crash before the next write would show it.
///
/// <para>These drive <c>CaptureAndWriteWith</c> with work of their own, which is how each way a claim can fail is
/// reached. The two real call sites, the parcel and the mail, have their fact in
/// <see cref="ReplacedSessionClaimTests"/>.</para>
/// </summary>
[Collection("world")]
public sealed class ClaimTimerTests : IDisposable
{
    private const string Old = "claim_wait_old", New = "claim_wait_new", Inside = "claim_wait_inside";

    private static readonly MethodInfo ClaimMethod =
        typeof(Session).GetMethod("CaptureAndWriteWith", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private readonly SaveScene _scene = new();

    public void Dispose() => _scene.Dispose();

    /// <summary>
    /// A wait that has run 90 s since the last write, a wait armed since it and a ward armed since it are all in the
    /// claim's row as they stand at the claim. The dirty flag is left as it was.
    /// <para>Red without the capture: the row keeps the first write's time and has neither of the others.</para>
    /// </summary>
    [Fact]
    public void ACommittedClaimsRowHoldsTheTimersAsOfTheClaim()
    {
        var (s, character) = _scene.Player("ClaimTimers");
        s.WithState(() => { s.LuaSetCooldown(Old, 600_000); s.FlushNow(); });
        long first = _scene.RowWait(s, Old)!.Value;
        SaveScene.Age(s, 90_000);
        s.WithState(() => { s.LuaSetCooldown(New, 300_000); s.LuaSetDuration("claim_ward", 300_000); });
        Assert.True(SaveScene.Dirty(s));

        long before = SpellCastSupport.AetherLeft(s, Old);
        Assert.True(Claim(s, () => { character.Coins = 77; return true; }));
        long after = SpellCastSupport.AetherLeft(s, Old);

        long row = _scene.RowWait(s, Old)!.Value;
        Assert.True(after <= row && row <= before && row <= first - 90_000,
                    $"row {row}; live {before} before and {after} after the claim; first write {first}");
        Assert.NotNull(_scene.RowWait(s, New));
        var load = _scene.Store.Load(s.UserKey);
        Assert.Equal(77u, load.Character!.Coins);
        Assert.Contains("claim_ward", load.Character.Effects.StatusFlags.Keys);
        Assert.True(SaveScene.Dirty(s));
    }

    /// <summary>
    /// A wait and a ward the work itself arms are in the row, because the capture runs after the work.
    /// <para>Red with the capture moved in front of the work.</para>
    /// </summary>
    [Fact]
    public void ATimerTheWorkChangesIsInTheRow()
    {
        var (s, _) = _scene.Player("ClaimInside");

        Assert.True(Claim(s, () =>
        {
            s.LuaSetCooldown(Inside, 300_000);
            s.LuaSetDuration("claim_ward_inside", 300_000);
            return true;
        }));

        Assert.NotNull(_scene.RowWait(s, Inside));
        Assert.Contains("claim_ward_inside", _scene.Store.Load(s.UserKey).Character!.Effects.StatusFlags.Keys);
    }

    /// <summary>
    /// A claim that does not commit returns false, throws nothing, and leaves the row, the saved timers in memory, the
    /// live wait and the dirty flag as they were, whichever way it failed. The next claim commits.
    /// <para>Red with <c>_waitsCapturedAt</c> set at the capture instead of after the commit: the two whose failure
    /// comes after the capture. Red without the snapshot put back: "the serializer throws" and "the database refuses the row", whose
    /// failure comes after the capture. Red with the capture outside the transaction: "the capture throws", which
    /// then leaves as an exception the claim's callers do not expect.</para>
    /// </summary>
    [Theory]
    [InlineData("the work declines")]
    [InlineData("the work throws")]
    [InlineData("the capture throws")]
    [InlineData("the serializer throws")]
    [InlineData("the database refuses the row")]
    [InlineData("the row is marked unreadable")]
    public void AClaimThatDoesNotCommitLeavesTheTimersAlone(string failure)
    {
        var (s, character) = _scene.Player("ClaimFails");
        s.WithState(() => { s.LuaSetCooldown(Old, 600_000); s.FlushNow(); });
        SaveScene.Age(s, 90_000);
        var (effects, waits, rowBefore) = (character.Effects, character.SpellWaits, _scene.RowJson(s));
        var buffs = (IList)SaveScene.SessionField("_buffs").GetValue(s)!;
        switch (failure)
        {
            case "the capture throws": s.WithState(() => buffs.Add(null)); break;   // no real entry is ever null
            case "the serializer throws": s.WithState(() => character.Karma = double.NaN); break;
            case "the database refuses the row": _scene.Refuse(s); break;
            case "the row is marked unreadable": _scene.Execute("UPDATE characters SET unreadable_since=1;"); break;
        }

        bool committed = true;
        var thrown = Record.Exception(() => committed = Claim(s, () => failure switch
        {
            "the work declines" => false,
            "the work throws" => throw new InvalidOperationException("the claim step threw"),
            _ => true,
        }));

        Assert.Null(thrown);
        Assert.False(committed);
        Assert.Equal(rowBefore, _scene.RowJson(s));
        Assert.Same(effects, character.Effects);
        Assert.Same(waits, character.SpellWaits);
        Assert.False(SaveScene.Dirty(s));
        Assert.True(SpellCastSupport.AetherLeft(s, Old) > 0);

        // Nor does it count as a write of the waits (#440): a sweep still finds them 90 s old.
        Assert.True(Environment.TickCount64 - SaveScene.CapturedAt(s) >= 90_000);

        s.WithState(() => { buffs.Clear(); character.Karma = 0; });
        _scene.AllowAll();
        _scene.Execute("UPDATE characters SET unreadable_since=NULL;");
        Assert.True(Claim(s, () => true));
        Assert.True(_scene.RowWait(s, Old) <= 510_000);
    }

    /// <summary>The claim itself, as its two callers make it: inside the session's monitor.</summary>
    private static bool Claim(Session s, Func<bool> work)
    {
        Func<SqliteConnection, SqliteTransaction, bool> step = (_, _) => work();
        return s.WithState(() => (bool)ClaimMethod.Invoke(s, BindingFlags.DoNotWrapExceptions, null, new object[] { step }, null)!);
    }
}
