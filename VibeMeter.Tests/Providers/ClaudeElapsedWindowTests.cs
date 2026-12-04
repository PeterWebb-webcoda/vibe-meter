using System;
using System.Linq;
using VibeMeter.Providers.Claude;
using Xunit;

namespace VibeMeter.Tests.Providers;

/// <summary>
/// A local reading whose windows have reset since it was written must not be painted as-is.
/// Found on a PC whose CLI cache dated from before a weekly reset: the card showed "82% left,
/// resets Dec 4, 6:59 AM" on Dec 4 afternoon while claude.ai showed 0% used.
/// </summary>
public class ClaudeElapsedWindowTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 9, 0, 0, DateTimeKind.Local);

    private static ClaudeUsageSnapshot Stale(DateTime fiveHourReset, DateTime weeklyReset) => new(
        ObservedAt: new DateTime(2026, 11, 27, 14, 0, 0, DateTimeKind.Local),
        SourceLabel: "Claude Code CLI cache",
        SourcePath: "usage_cache.json",
        FiveHourPercentUsed: 35,
        FiveHourResetAt: fiveHourReset,
        SevenDayPercentUsed: 18,
        SevenDayResetAt: weeklyReset,
        ScopedLimits: new[]
        {
            new ClaudeUsageLimit
            {
                Kind = "weekly_scoped",
                Percent = 18,
                ResetsAt = weeklyReset.ToUniversalTime().ToString("o"),
                Scope = new ClaudeLimitScope { Model = new ClaudeLimitScopeModel { DisplayName = "Fable" } },
            },
        },
        ResetTimesAreApproximate: false,
        Source: ClaudeUsageSource.CliCache);

    [Fact]
    public void Elapsed_windows_are_shown_as_unused_with_the_next_weekly_reset()
    {
        var weeklyReset = new DateTime(2026, 12, 4, 6, 59, 0, DateTimeKind.Local);
        var snapshot = Stale(new DateTime(2026, 11, 27, 18, 49, 0, DateTimeKind.Local), weeklyReset);

        Assert.True(snapshot.HasElapsedWindowAt(Now));
        var rolled = snapshot.RollElapsedWindows(Now);

        Assert.Equal(0, rolled.FiveHourPercentUsed);
        Assert.Null(rolled.FiveHourResetAt);
        Assert.Equal(0, rolled.SevenDayPercentUsed);
        Assert.Equal(weeklyReset.AddDays(7), rolled.SevenDayResetAt);

        var fable = Assert.Single(rolled.ScopedLimits);
        Assert.Equal(0, fable.Percent);
        Assert.Equal(weeklyReset.AddDays(7), fable.ResetAt);

        // Age is untouched, so the card still says the figures are old.
        Assert.Equal(snapshot.ObservedAt, rolled.ObservedAt);

        var gauges = ClaudeProvider.BuildGauges(rolled, null, "Claude Code");
        Assert.All(gauges, g => Assert.Equal(100, g.PercentRemaining));
    }

    [Fact]
    public void A_weekly_reset_several_weeks_back_rolls_to_the_next_one_after_now()
    {
        var weeklyReset = new DateTime(2026, 11, 13, 6, 59, 0, DateTimeKind.Local);
        var rolled = Stale(Now.AddHours(2), weeklyReset).RollElapsedWindows(Now);

        Assert.Equal(new DateTime(2026, 12, 11, 6, 59, 0, DateTimeKind.Local), rolled.SevenDayResetAt);
        Assert.Equal(35, rolled.FiveHourPercentUsed); // still open: untouched
    }

    [Fact]
    public void A_reading_with_every_window_still_open_is_returned_unchanged()
    {
        var snapshot = Stale(Now.AddHours(2), Now.AddDays(3));
        Assert.False(snapshot.HasElapsedWindowAt(Now));
        Assert.Same(snapshot, snapshot.RollElapsedWindows(Now));
    }
}
