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
[Collection("SqlServer")]
public sealed class MonthRowsCheckTests(SqlServerFixture sql)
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

    /// <summary>The documents of others cost nothing: the question about one table reads the same pages with one of them and with three thousand.</summary>
    /// <remarks>Read by the table alone, their copies, manual numbers and errors would all be read. Rolled back: the database is shared.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task Other_documents_do_not_make_the_question_about_a_table_longer()
    {
        const int others = 3000;
        const int allowed = 20;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601, columnCount: 2, rowCount: 12);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202603));
        var foreign = await builder.BuildAsync(periodKey: 202603, columnCount: 2, rowCount: 1);
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await PagesAsync(db, doc.TableDefId);   // compiles the commands
        var one = await PagesAsync(db, doc.TableDefId);

        await db.Database.ExecuteSqlAsync(
            $"""
             DECLARE @more TABLE (Id bigint PRIMARY KEY);
             INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
             OUTPUT inserted.Id INTO @more
             SELECT d.ProjectId, CONCAT(N'M', n.Number), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, {foreign.TemplateId}
               FROM doc.Document AS d
              CROSS JOIN (SELECT TOP ({others}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS Number FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
              WHERE d.Id = {foreign.DocumentId};
             INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
             SELECT 202603, NEXT VALUE FOR doc.TableInstanceSeq, m.Id, {foreign.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME() FROM @more AS m;
             INSERT INTO doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt)
             SELECT 202603, -m.Id, {foreign.ColumnDefIds[1]}, i.Id, N'measured', 1, SYSUTCDATETIME()
               FROM @more AS m JOIN doc.TableInstance AS i ON i.PeriodKey = 202603 AND i.DocumentId = m.Id;
             INSERT INTO calc.FormulaError (DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, ColumnDefId, FormulaDefId, Kind, ErrorCode, Since)
             SELECT m.Id, 202603, i.Id, {foreign.TableDefId}, -m.Id, N'R', {foreign.ColumnDefIds[1]}, 1, N'Error', N'E', SYSUTCDATETIME()
               FROM @more AS m JOIN doc.TableInstance AS i ON i.PeriodKey = 202603 AND i.DocumentId = m.Id;
             """);
        Assert.Equal(others + 1, await db.TableInstances.CountAsync(i => i.TableDefId == foreign.TableDefId));

        await PagesAsync(db, doc.TableDefId);   // new statistics, compiled again
        Assert.InRange(await PagesAsync(db, doc.TableDefId), 0, one + allowed);
    }

    private static async Task<long> PagesAsync(EcrDbContext db, int tableDefId)
    {
        var before = await SessionPagesAsync(db);
        Assert.Null(await RowMonthFillDoubts.FindAsync(db, tableDefId, RowMonthFillDoubts.DefaultCompareSeconds, CancellationToken.None));
        return await SessionPagesAsync(db) - before;
    }

    private static async Task<long> SessionPagesAsync(EcrDbContext db)
        => await db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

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
