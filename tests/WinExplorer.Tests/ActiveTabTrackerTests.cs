using WinExplorer.Shell;
using Xunit;

namespace WinExplorer.Tests;

public class ActiveTabTrackerTests
{
    [Fact]
    public void First_sighting_is_only_a_baseline()
    {
        var tracker = new ActiveTabTracker();

        Assert.False(tracker.Observe(10, 20));
        Assert.False(tracker.Observe(10, 20));
    }

    [Fact]
    public void A_switch_away_from_the_previous_tab_is_reported()
    {
        var tracker = new ActiveTabTracker();
        tracker.Observe(10, 20);

        Assert.True(tracker.Observe(10, 30));
        Assert.False(tracker.Observe(10, 30));
    }

    [Fact]
    public void Windows_are_tracked_independently()
    {
        var tracker = new ActiveTabTracker();
        tracker.Observe(10, 20);

        Assert.False(tracker.Observe(10, 20));
        Assert.False(tracker.Observe(11, 40)); // first sighting of the other window
        Assert.True(tracker.Observe(11, 50));
    }

    [Fact]
    public void Zero_handles_never_change_the_baseline()
    {
        var tracker = new ActiveTabTracker();
        tracker.Observe(10, 20);

        Assert.False(tracker.Observe(10, 0));
        Assert.False(tracker.Observe(0, 30));
        Assert.True(tracker.Observe(10, 30));
    }

    [Fact]
    public void A_refreshed_tab_is_left_alone_for_the_cooldown()
    {
        var tracker = new ActiveTabTracker();
        var now = 10_000;

        Assert.True(tracker.ShouldRefresh(20, now));
        tracker.MarkRefreshed(20, now);

        Assert.False(tracker.ShouldRefresh(20, now + 100));
        Assert.False(tracker.ShouldRefresh(20, now + ActiveTabTracker.RefreshCooldownMs - 1));
        Assert.True(tracker.ShouldRefresh(20, now + ActiveTabTracker.RefreshCooldownMs));

        // Another tab is unaffected by the cooldown.
        Assert.True(tracker.ShouldRefresh(30, now + 100));
    }

    [Fact]
    public void Pruning_a_dead_window_makes_its_next_sighting_a_baseline_again()
    {
        var tracker = new ActiveTabTracker();
        tracker.Observe(10, 20);
        Assert.True(tracker.Observe(10, 30));
        tracker.Observe(11, 40); // baseline for the second window

        tracker.Prune(new[] { (nint)11 }); // window 10 is gone, 11 lives on

        // The forgotten window counts as a first sighting, not as a switch; the live
        // window keeps its baseline.
        Assert.False(tracker.Observe(10, 70));
        Assert.False(tracker.Observe(11, 40));
        Assert.True(tracker.Observe(11, 50));
    }
}
