// tests/Ecr.Infrastructure.Tests/Jobs/NightlyRecalculationTests.HiddenOwners.cs
using Ecr.Application.Calculations;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F400: months calculated with the other position of the switch are calculated by the next night, once, whichever way it was turned. Nothing else says
/// that they are out of date: the switch is a row of the settings, and no journal tells of it.
/// </summary>
public sealed partial class NightlyRecalculationTests
{
    [Fact]
    [Trait("Requirement", "F400-1")]
    public async Task A_night_after_the_switch_was_turned_calculates_once()
    {
        var arranged = await ArrangeAsync();
        var night = QuietSlot.AddDays(170);
        await SwitchHiddenAsync(arranged, on: false);
        try
        {
            await RunMonthAsync(arranged, January, night);
            await RunMonthAsync(arranged, February, night.AddSeconds(1));
            Assert.Empty((await NightlyAsync(arranged, night.AddDays(1))).Children);

            foreach (var (on, day) in new[] { (true, 2), (false, 4) })
            {
                await SwitchHiddenAsync(arranged, on);
                var next = await NightlyAsync(arranged, night.AddDays(day));

                Assert.Equal(arranged.Document.DocumentId, Assert.Single(next.Children).DocumentId);
                Assert.Equal("configuration", Assert.Single(Reasons(next.Details)).Key);

                await RunChildrenAsync(arranged, next.Children, night.AddDays(day));
                Assert.Empty((await NightlyAsync(arranged, night.AddDays(day + 1))).Children);
            }
        }
        finally
        {
            await SwitchHiddenAsync(arranged, on: false);
        }
    }

    private static async Task SwitchHiddenAsync(Arranged arranged, bool on)
    {
        await using var db = arranged.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {HiddenOwnerRules.SettingKey}");
        if (on)
        {
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO sys_ecr.SystemSetting ([Key], Value, ModifiedAt) VALUES ({HiddenOwnerRules.SettingKey}, N'true', SYSUTCDATETIME())");
        }
    }
}
