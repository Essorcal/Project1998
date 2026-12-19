namespace Shared;

/// <summary>
/// When something that repeats at a fixed interval is due again: the one rule for a creature's poison tick, its repeating
/// graphic and a player's fixed-rate venom (#446).
///
/// <para>These run on the world heartbeat (333 ms), which almost never lands on the moment they are due. Timing the next
/// one from the beat that fired this one adds the wait to every interval: 1,500 ms became five beats, 1,665 ms, 10% fewer
/// ticks than the figures say. Timing it from when this one was DUE keeps the average at the interval, whatever the
/// heartbeat is, as long as the heartbeat is no longer than the interval.</para>
///
/// <para>RTK does the same: its creature and player timers re-arm by adding their interval to the time they were due,
/// and from now once they are more than a second late (<c>rtk/src/common/timer.c:332-336</c>, <c>timer_do</c>'s
/// TIMER_INTERVAL case).</para>
/// </summary>
public static class Cadence
{
    /// <summary>The next due time after the one at <paramref name="due"/> fired at <paramref name="now"/>: one
    /// <paramref name="everyMs"/> after it was due. When that has passed too (the server stalled, or the map stood empty
    /// and did not tick), one <paramref name="everyMs"/> from now: the missed ones are dropped, never made up. The result
    /// is always after <paramref name="now"/>, so a caller that fires once per beat never fires twice for one beat.</summary>
    public static long NextDue(long due, int everyMs, long now)
    {
        long next = due + everyMs;
        return next > now ? next : now + everyMs;
    }
}
