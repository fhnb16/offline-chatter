using System;
using OfflineChatter.Core.Chat;
using Xunit;

namespace OfflineChatter.Core.Tests;

public class HistoryGroupsTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 10, 0, 0, DateTimeKind.Local);

    private static DateTime LocalDaysAgo(int days, int hour = 12) =>
        new DateTime(Now.Year, Now.Month, Now.Day, hour, 0, 0, DateTimeKind.Local).AddDays(-days).ToUniversalTime();

    [Theory]
    [InlineData(0, HistoryGroup.Today)]
    [InlineData(1, HistoryGroup.Yesterday)]
    [InlineData(2, HistoryGroup.Week)]
    [InlineData(6, HistoryGroup.Week)]
    [InlineData(7, HistoryGroup.Month)]
    [InlineData(29, HistoryGroup.Month)]
    [InlineData(30, HistoryGroup.Earlier)]
    [InlineData(400, HistoryGroup.Earlier)]
    public void Groups_By_Local_Day(int daysAgo, HistoryGroup expected) =>
        Assert.Equal(expected, HistoryGroups.For(false, LocalDaysAgo(daysAgo), Now));

    [Fact]
    public void Pinned_Wins_Over_Date() => Assert.Equal(HistoryGroup.Pinned, HistoryGroups.For(true, LocalDaysAgo(100), Now));

    [Fact]
    public void Late_Yesterday_Is_Yesterday_Not_Today()
    {
        // 23:30 вчера по местному времени — даже если в UTC это уже сегодня
        Assert.Equal(HistoryGroup.Yesterday, HistoryGroups.For(false, LocalDaysAgo(1, 23).AddMinutes(30), Now));
    }

    [Fact]
    public void Future_Date_Counts_As_Today() => Assert.Equal(HistoryGroup.Today, HistoryGroups.For(false, LocalDaysAgo(-3), Now));
}
