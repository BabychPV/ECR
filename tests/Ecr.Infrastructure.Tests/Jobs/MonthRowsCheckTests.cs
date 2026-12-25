using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-month-rows-two-numbers: the nightly check names a year table whose rows are the months of the year while every month keeps a copy of it,
/// with what stands against one table of the year, and a typed value that lies in a copy nobody reads. A table with the months recorded and no
/// such value is not named.
/// </summary>
[Collection(SqlServerLargeCollection.Name)]
public sealed partial class MonthRowsCheckTests(SqlServerFixture sql)
    : IClassFixture<SqlServerFixture>
{
    /// <param name="named">The document names its template; otherwise it has the template of its project.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nightly_check_names_a_table_without_its_months_and_a_value_nobody_sees(bool named)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601, columnCount: 1, rowCount: 12);
        var march = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202603));
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Layout = {(byte)TemplateLayout.YearWithMonthColumns} WHERE Id = {doc.TemplateVersionId}");
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET LayoutKind = {(byte)TableLayoutKind.Static} WHERE Id = {doc.TableDefId}");
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET MonthNumber = NULL WHERE TableDefId = {doc.TableDefId}");
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Document SET TemplateId = {(named ? doc.TemplateId : (int?)null)} WHERE Id = {doc.DocumentId}");
        for (var month = 1; month <= 12; month++)
        {
            var label = JsonSerializer.Serialize(new { en = CultureInfo.GetCultureInfo("en-US").DateTimeFormat.GetMonthName(month) });
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET LabelL10n = {label} WHERE Id = {doc.RowDefIds[month - 1]}");
        }

        db.CellValues.Add(new CellValue(
            new CellAddress(new PeriodKey(202603), march.RowIds[0], doc.ColumnDefIds[0]), doc.TableDefId, new CellValueData { ValueNumeric = 4m }));
        await db.SaveChangesAsync();

        // Every month reads its own copy and the value in March is seen: the finding names March, for the value must be saved first.
        await RunJobAsync(day: 11);
        Assert.Equal(["MONTHS_IN_ROWS_TYPED 202603"], await FindingsAsync(doc, march));

        // A calculated number that January does not show.
        await db.Database.ExecuteSqlAsync($"UPDATE doc.CellValue SET IsCalculated = 1 WHERE PeriodKey = 202603 AND TableRowId = {march.RowIds[0]}");
        await RunJobAsync(day: 12);
        Assert.Equal(["MONTHS_IN_ROWS_DIFFERS 202603"], await FindingsAsync(doc, march));

        // A row that names no month: the months are not proven, whatever the values are. Most rows still name one.
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET LabelL10n = {"{\"en\":\"Total\"}"} WHERE Id = {doc.RowDefIds[11]}");
        await RunJobAsync(day: 13);
        Assert.Equal(["MONTHS_IN_ROWS_NOT_PROVEN 12/11"], await FindingsAsync(doc, march));

        // Nothing stands against it.
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET LabelL10n = {"{\"en\":\"December\"}"} WHERE Id = {doc.RowDefIds[11]}");
        await db.Database.ExecuteSqlAsync($"DELETE FROM doc.CellValue WHERE PeriodKey = 202603 AND TableRowId = {march.RowIds[0]}");
        await RunJobAsync(day: 18);
        Assert.Equal(["MONTHS_IN_ROWS_NOT_RECORDED"], await FindingsAsync(doc, march));
        db.ChangeTracker.Clear();
        db.CellValues.Add(new CellValue(
            new CellAddress(new PeriodKey(202603), march.RowIds[0], doc.ColumnDefIds[0]), doc.TableDefId, new CellValueData { ValueNumeric = 4m }));
        await db.SaveChangesAsync();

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
        return [.. found.Select(Short).Order()];
    }

    private static string Short(string message)
    {
        if (!JobProgressMessageCodec.TryDecode(message, out var text))
        {
            return message;
        }

        var values = text.Params ?? new Dictionary<string, string>();
        var about = values.TryGetValue("periods", out var periods) ? $" {periods}"
            : values.TryGetValue("rows", out var rows) ? $" {rows}/{values["months"]}" : string.Empty;
        return text.Key["consistency.finding.".Length..] + about;
    }
}
