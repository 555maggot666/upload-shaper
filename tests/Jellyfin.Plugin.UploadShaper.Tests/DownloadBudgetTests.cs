using Jellyfin.Plugin.UploadShaper.Core;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class DownloadBudgetTests
{
    private static readonly DownloadSettings Range = new(4 * T.M, 20 * T.M);

    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(1000 + seconds);

    private static long Update(DownloadBudget budget, long targetMbps, double second, DownloadSettings? settings = null) =>
        budget.Update(targetMbps * T.M, settings ?? Range, At(second), 0);

    [Fact]
    public void First_update_starts_at_the_target()
    {
        var budget = new DownloadBudget();

        Assert.Equal(0, budget.Bps);
        Assert.Equal(17 * T.M, Update(budget, 17, 0));
        Assert.Equal(17 * T.M, budget.Bps);
    }

    [Fact]
    public void Lower_target_applies_at_once()
    {
        var budget = new DownloadBudget();
        Update(budget, 20, 0);

        Assert.Equal(7 * T.M, Update(budget, 7, 0));
    }

    [Fact]
    public void Higher_target_is_reached_gradually_full_range_in_ten_seconds()
    {
        var budget = new DownloadBudget();
        Update(budget, 4, 0);

        Assert.Equal(5_600_000, Update(budget, 20, 1));
        Assert.Equal(12 * T.M, Update(budget, 20, 5));
        Assert.Equal(20 * T.M, Update(budget, 20, 10));
        Assert.Equal(20 * T.M, Update(budget, 20, 60));
    }

    [Fact]
    public void Rise_stops_at_the_target()
    {
        var budget = new DownloadBudget();
        Update(budget, 4, 0);

        Assert.Equal(5 * T.M, Update(budget, 5, 8));
    }

    [Fact]
    public void Raised_minimum_applies_at_once()
    {
        var budget = new DownloadBudget();
        Update(budget, 4, 0);

        Assert.Equal(10 * T.M, Update(budget, 10, 0, new DownloadSettings(10 * T.M, 10 * T.M)));
    }

    [Fact]
    public void Reset_starts_at_the_target_again()
    {
        var budget = new DownloadBudget();
        Update(budget, 4, 0);
        budget.Reset();

        Assert.True(budget.IsDue(At(0), 0));
        Assert.Equal(20 * T.M, Update(budget, 20, 0));
    }

    [Fact]
    public void Due_after_one_second_or_a_new_version()
    {
        var budget = new DownloadBudget();
        Assert.True(budget.IsDue(At(0), 0));
        Update(budget, 20, 0);

        Assert.False(budget.IsDue(At(0.999), 0));
        Assert.True(budget.IsDue(At(1), 0));
        Assert.True(budget.IsDue(At(0.1), 1));
    }
}
