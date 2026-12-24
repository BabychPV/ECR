using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-month-rows-two-numbers: the nightly check names a year table whose rows are the months of the year while every month keeps a copy of it,
/// and a typed value that lies in a copy nobody reads. A table with the months recorded and no such value is not named.
/// </summary>
[Collection("SqlServer")]
public sealed class MonthRowsCheckTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task Nightly_check_names_a_table_without_its_months_and_a_value_nobody_sees()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601, columnCount: 1, rowCount: 12);
        var march = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202603));
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Layout = {(byte)TemplateLayout.YearWithMonthColumns} WHERE Id = {doc.TemplateVersionId}");
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET LayoutKind = {(byte)TableLayoutKind.Static} WHERE Id = {doc.TableDefId}");
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET MonthNumber = NULL WHERE TableDefId = {doc.TableDefId}");
        for (var month = 1; month <= 12; month++)
        {
            var label = JsonSerializer.Serialize(new { en = CultureInfo.GetCultureInfo("en-US").DateTimeFormat.GetMonthName(month) });
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET LabelL10n = {label} WHERE Id = {doc.RowDefIds[month - 1]}");
        }

        db.CellValues.Add(new CellValue(
            new CellAddress(new PeriodKey(202603), march.RowIds[0], doc.ColumnDefIds[0]), doc.TableDefId, new CellValueData { ValueNumeric = 4m }));
        await db.SaveChangesAsync();

        // Every month reads its own copy: the table is named, the value in March is seen.
        await RunJobAsync(day: 18);
        Assert.Equal(["MONTHS_IN_ROWS_NOT_RECORDED"], await FindingsAsync(doc, march));

        // One table of the year: the copy of March is not read any more.
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TableDef SET LayoutKind = {(byte)TableLayoutKind.PerPeriodInstance} WHERE Id = {doc.TableDefId}");
        for (var month = 1; month <= 12; month++)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET MonthNumber = {month} WHERE Id = {doc.RowDefIds[month - 1]}");
        }

        await RunJobAsync(day: 19);
        Assert.Equal(["MONTHS_IN_ROWS_NOT_SHOWN"], await FindingsAsync(doc, march));

        await db.Database.ExecuteSqlAsync($"DELETE FROM doc.CellValue WHERE PeriodKey = 202603 AND TableRowId = {march.RowIds[0]}");
        await RunJobAsync(day: 20);
        Assert.Empty(await FindingsAsync(doc, march));
    }

    private async Task RunJobAsync(int day)
    {
        await using var db = sql.CreateContext();
        var job = new ConsistencyCheckJob(
            db, Substitute.For<IOrphanScanner>(), new TestClock(new DateTime(2026, 11, day, 3, 0, 0, DateTimeKind.Utc)),
            Substitute.For<IConsistencyMetrics>());
        await job.ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    private async Task<List<string>> FindingsAsync(TestDocument doc, TestPeriodInstance march)
    {
        await using var db = sql.CreateContext();
        var found = await db.Database.SqlQuery<string>(
            $"""
             SELECT Message AS Value FROM aud.ConsistencyIssue
              WHERE RuleCode = {MonthRowsCheck.Rule}
                AND ((EntityType = N'cfg.TableDef' AND EntityId = {doc.TableDefId}) OR (EntityType = N'doc.TableInstance' AND EntityId = {march.TableInstanceId}))
             """).ToListAsync();
        return [.. found.Select(m => JobProgressMessageCodec.TryDecode(m, out var text) ? text.Key["consistency.finding.".Length..] : m).Order()];
    }
}
