// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.HiddenOwners.cs
using Ecr.Application.Calculations;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F400: a press after the switch of hidden owners was turned calculates every open month, although no input changed; the press after it has nothing
/// more to do than before.
/// </summary>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    [Fact]
    [Trait("Requirement", "F400-1")]
    public async Task A_press_after_the_switch_was_turned_calculates_every_open_month_once()
    {
        var (builder, document) = await ArrangeAsync();
        await SwitchHiddenAsync(builder, on: null);
        try
        {
            Assert.Equal([202603], (await PressAsync(builder, document, screen: 202603, Press)).Steps);

            foreach (var (on, minutes) in new[] { (true, 5), (false, 15) })
            {
                await SwitchHiddenAsync(builder, on);

                Assert.Equal([202601, 202602, 202603, 202604, 202605, 202606],
                    (await PressAsync(builder, document, screen: 202603, Press.AddMinutes(minutes))).Steps.Order());
                Assert.Equal([202603], (await PressAsync(builder, document, screen: 202603, Press.AddMinutes(minutes + 5))).Steps);
            }
        }
        finally
        {
            await SwitchHiddenAsync(builder, on: null);
        }
    }

    private static async Task SwitchHiddenAsync(Ecr.TestKit.TestDocumentBuilder builder, bool? on)
    {
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {HiddenOwnerRules.SettingKey}");
        if (on is not null)
        {
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO sys_ecr.SystemSetting ([Key], Value, ModifiedAt) VALUES ({HiddenOwnerRules.SettingKey}, {(on.Value ? "true" : "false")}, SYSUTCDATETIME())");
        }
    }
}
