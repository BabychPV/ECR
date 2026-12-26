// tests/Ecr.Infrastructure.Tests/Persistence/SourceDocumentSecondTemplateTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Migrations;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// integ-source-doc-reader-generic (AC-2, AC-U, AC-D, Q3): a second source template, created in the test with synthetic codes and
/// a shape the code knows nothing about, feeds a consumer through the DOCVALUE port (<see cref="SourceDocumentReader"/>) and the
/// composition read (<see cref="SourceDocumentCompositionReader"/>) with no code change. Its behaviour comes from template data:
/// <see cref="TableDef.ZeroInputMonthGivesZeroResults"/> decides whether an all-zero input month gives zero calculated results.
/// </summary>
/// <remarks>
/// AC-D: a template of the former shape (calculated rows <c>F_X</c>), with the columns as migration SD01 adds them (flag off, no
/// target), gives after the SD01 backfill exactly what the former code rules gave: 0 in the all-zero month (not #N/A), nothing
/// in a month with a real input and no result, and the same short formula targets. The backfill runs in a transaction that is
/// rolled back, so the shared test database keeps its state.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "integ-source-doc-reader-generic")]
public sealed partial class SourceDocumentSecondTemplateTests(SqlServerFixture sql)
{
    private const int Year = 2095;
    private const int Period = (Year * 100) + 1;
    private const decimal Input = 5m;
    private const decimal Result = 10m;

    [Fact]
    public async Task Second_template_without_the_zero_month_rule_gives_no_value_for_an_all_zero_month()
    {
        var s = await ArrangeAsync("Calc.Total", zeroMonthRule: false);

        var composition = await CompositionAsync(s);
        var docValue = await DocValueAsync(s);

        Assert.Equal(
            [Row(s, 1, "In.Gas", Input), Row(s, 1, "Total", Result), Row(s, 2, "In.Gas", 0m)],
            composition.Rows);
        Assert.Empty(composition.EmptyMonths);
        Assert.Equal(
            [(1, "In.Gas", Input), (1, "Total", Result), (2, "In.Gas", 0m)],
            docValue.Values.Select(v => (v.Month, v.Row, v.Value)));
    }

    [Fact]
    public async Task Second_template_with_the_zero_month_rule_gives_zero_and_reports_the_empty_month()
    {
        var s = await ArrangeAsync("Calc.Total", zeroMonthRule: true);

        var composition = await CompositionAsync(s);

        Assert.Equal(
            [Row(s, 1, "In.Gas", Input), Row(s, 1, "Total", Result), Row(s, 2, "In.Gas", 0m), Row(s, 2, "Total", 0m)],
            composition.Rows);
        Assert.Equal([new SourceDocumentEmptyMonth(Year, 2, s.Stream)], composition.EmptyMonths);
    }

    [Fact]
    public async Task Source_template_lists_its_table_without_month_columns_for_the_clear_error()
    {
        var s = await ArrangeAsync("Calc.Total", zeroMonthRule: false);

        await using var db = sql.CreateContext();
        var shapes = await new SourceDocumentReader(db, Results(s)).ListSourceTemplatesAsync(CancellationToken.None);

        var shape = Assert.Single(shapes, t => t.Code == s.TemplateCode);
        Assert.Equal(s.Stream, Assert.Single(shape.Tables).Code);
        Assert.True(shape.HasTableWithoutMonthColumns(s.PlainTable));
        Assert.False(shape.HasTableWithoutMonthColumns(s.Stream));
    }

    /// <summary>A template with no month table at all: the composition read is empty, and the log says why (Q3).</summary>
    [Fact]
    public async Task Composition_read_of_a_template_without_month_columns_says_so_in_the_log()
    {
        var s = await ArrangeAsync("Calc.Total", zeroMonthRule: false);
        var logger = new ListLogger();
        await using var db = sql.CreateContext();

        await new SourceDocumentCompositionReader(db, Results(s), s.TemplateCode, logger: logger)
            .ReadCompositionAsync(approvedOnly: false, CancellationToken.None, s.ProjectId);
        Assert.Empty(logger.Warnings);

        // A template like this is made in a draft: the columns of a published version are closed.
        var version = await db.TableDefs.Where(t => t.Id == s.TableDefId)
            .Join(db.SheetDefs, t => t.SheetDefId, sheet => sheet.Id, (_, sheet) => sheet.TemplateVersionId).SingleAsync();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE cfg.TemplateVersion SET Status = {(byte)TemplateVersionStatus.Draft} WHERE Id = {version};
            UPDATE cfg.ColumnDef SET IsDeleted = 1 WHERE TableDefId = {s.TableDefId} AND IsMonthColumn = 1;
            UPDATE cfg.TemplateVersion SET Status = {(byte)TemplateVersionStatus.Published} WHERE Id = {version};
            """);
        var composition = await new SourceDocumentCompositionReader(db, Results(s), s.TemplateCode, logger: logger)
            .ReadCompositionAsync(approvedOnly: false, CancellationToken.None, s.ProjectId);

        Assert.Empty(composition.Rows);
        Assert.Contains(s.TemplateCode, Assert.Single(logger.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Former_shape_after_the_backfill_gives_the_same_numbers_and_targets_as_the_former_rules()
    {
        var s = await ArrangeAsync("F_Total", zeroMonthRule: false, configure: false);
        string[] keys = ["F_X", "G_X", "F_Y", "NoSeparator", "_Lead", "Trail_", "F_Total"];
        await AddCalculatedRowsAsync(s, keys[..^1]);

        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(SD01_SourceReaderConfig.BackfillSql);

        var rows = await db.RowDefs.AsNoTracking().Where(r => r.TableDefId == s.TableDefId).ToListAsync();
        var flag = await db.TableDefs.AsNoTracking().Where(t => t.Id == s.TableDefId)
            .Select(t => t.ZeroInputMonthGivesZeroResults).SingleAsync();
        var plainFlag = await db.TableDefs.AsNoTracking().Where(t => t.Id == s.PlainTableDefId)
            .Select(t => t.ZeroInputMonthGivesZeroResults).SingleAsync();
        var composition = await new SourceDocumentCompositionReader(db, Results(s), s.TemplateCode)
            .ReadCompositionAsync(approvedOnly: false, CancellationToken.None, s.ProjectId);
        await transaction.RollbackAsync();

        // The zero-month rule: on for the table with month columns, off for the table without.
        Assert.True(flag);
        Assert.False(plainFlag);

        // The same numbers as before SD01: 0 in the all-zero month (not #N/A) for every calculated row, nothing in January
        // for the rows without a result.
        Assert.Equal(
            [Row(s, 1, "In.Gas", Input), Row(s, 1, "F_Total", Result), Row(s, 2, "In.Gas", 0m), Row(s, 2, "F_Total", 0m)],
            composition.Rows.Where(r => r.Indicator is "In.Gas" or "F_Total"));
        Assert.Equal(keys.Length + 1, composition.Rows.Count(r => r.Month == 2));
        Assert.DoesNotContain(composition.Rows, r => r.Month == 1 && r.Indicator != "In.Gas" && r.Indicator != "F_Total");
        Assert.Equal([new SourceDocumentEmptyMonth(Year, 2, s.Stream)], composition.EmptyMonths);

        // The same short formula target as the former key rule (the key after its first inner "_"), for every key shape.
        Assert.Equal(
            keys.Select(k => (k, FormerTarget(k))),
            keys.Select(k => (k, rows.Single(r => r.RowKeyValue == k).CalculationTarget)));
        Assert.Null(rows.Single(r => r.RowKeyValue == "In.Gas").CalculationTarget);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private sealed record Scene(
        TestDocumentBuilder Builder, string TemplateCode, string Stream, int TableDefId, int ProjectId, long DocumentId,
        long InstanceId, IReadOnlyList<string> MonthCodes, string PlainTable, int PlainTableDefId, string CalculatedKey);

    private static SourceDocumentCompositionRow Row(Scene s, int month, string indicator, decimal value)
        => new(Year, month, s.Stream, indicator, value);

    /// <summary>The former code rule, kept here only as the oracle: the key after its first inner <c>_</c>, otherwise none.</summary>
    private static string? FormerTarget(string key)
    {
        var cut = key.IndexOf('_', StringComparison.Ordinal);
        return cut > 0 && cut < key.Length - 1 ? key[(cut + 1)..] : null;
    }

    /// <summary>
    /// A source template with synthetic codes: one table with three month columns, an input row <c>In.Gas</c> (January 5,
    /// February 0) and a calculated row <paramref name="calculatedKey"/> whose January result comes from the current run; a second
    /// table without month columns. One document per project, published.
    /// </summary>
    private async Task<Scene> ArrangeAsync(string calculatedKey, bool zeroMonthRule, bool configure = true)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Period, columnCount: 1, rowCount: 0, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 3);
        var plain = await builder.AddTableAsync(doc, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 1, rowCount: 1);
        var now = DateTime.UtcNow;

        await using var db = builder.CreateContext();
        var input = new RowDef(doc.TableDefId, RowKey.Create("In.Gas"), 1, Name("Gas"), RowKind.Item);
        var calculated = new RowDef(doc.TableDefId, RowKey.Create(calculatedKey), 2, Name("Total"), RowKind.Item);
        calculated.SetCalculationRole(RowCalculationRole.Calculated);
        if (configure)
        {
            calculated.SetCalculationTarget("Total");
            calculated.SetExportName("Total");
        }

        db.RowDefs.AddRange(input, calculated);
        await db.SaveChangesAsync();
        await db.TableDefs.Where(t => t.Id == doc.TableDefId)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.ZeroInputMonthGivesZeroResults, zeroMonthRule));
        await db.Templates.Where(t => t.Id == doc.TemplateId)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, true));
        if (configure)
        {
            // Published (the current version DOCVALUE checks against); the former-shape test still adds rows, so it stays a draft.
            await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId)
                .ExecuteUpdateAsync(x => x
                    .SetProperty(v => v.Status, TemplateVersionStatus.Published)
                    .SetProperty(v => v.PublishedAt, now)
                    .SetProperty(v => v.PublishedByUserId, 1));
        }

        var key = new PeriodKey(Period);
        var ids = new BulkCellLoader(sql.ConnectionString, 1000);
        var firstRow = await ids.ReserveIdsAsync("doc.TableRowSeq", 2, CancellationToken.None);
        db.TableRows.Add(new TableRow(key, firstRow, doc.TableInstanceId, RowKey.Create("In.Gas"), 1, now));
        db.TableRows.Add(new TableRow(key, firstRow + 1, doc.TableInstanceId, RowKey.Create(calculatedKey), 2, now));
        await db.SaveChangesAsync();
        db.CellValues.Add(new CellValue(
            new CellAddress(key, firstRow, doc.MonthColumnDefIds[0]), doc.TableDefId, new CellValueData { ValueNumeric = Input }));
        db.CellValues.Add(new CellValue(
            new CellAddress(key, firstRow, doc.MonthColumnDefIds[1]), doc.TableDefId, new CellValueData { ValueNumeric = 0m }));
        await db.SaveChangesAsync();

        var code = await db.Templates.Where(t => t.Id == doc.TemplateId).Select(t => t.Code).SingleAsync();
        var stream = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();
        var plainCode = await db.TableDefs.Where(t => t.Id == plain.TableDefId).Select(t => t.Code).SingleAsync();
        var months = await db.ColumnDefs.Where(c => doc.MonthColumnDefIds.Contains(c.Id))
            .OrderBy(c => c.MonthNumber).Select(c => c.Code).ToListAsync();
        return new Scene(
            builder, code, stream, doc.TableDefId, doc.ProjectId, doc.DocumentId, doc.TableInstanceId, months, plainCode,
            plain.TableDefId, calculatedKey);
    }

    /// <summary>More calculated rows of the former shape (no target, as SD01 adds the column); no cells, no results.</summary>
    private async Task AddCalculatedRowsAsync(Scene s, IEnumerable<string> keys)
    {
        await using var db = s.Builder.CreateContext();
        var ordinal = 10;
        foreach (var key in keys)
        {
            var row = new RowDef(s.TableDefId, RowKey.Create(key), ++ordinal, Name(key), RowKind.Item);
            row.SetCalculationRole(RowCalculationRole.Calculated);
            db.RowDefs.Add(row);
        }

        await db.SaveChangesAsync();
    }

    private async Task<SourceDocumentComposition> CompositionAsync(Scene s)
    {
        await using var db = sql.CreateContext();
        return await new SourceDocumentCompositionReader(db, Results(s), s.TemplateCode)
            .ReadCompositionAsync(approvedOnly: false, CancellationToken.None, s.ProjectId);
    }

    private async Task<SourceDocumentData> DocValueAsync(Scene s)
    {
        await using var db = sql.CreateContext();
        var data = await new SourceDocumentReader(db, Results(s)).GetAsync(s.ProjectId, s.TemplateCode, Year, CancellationToken.None);
        Assert.NotNull(data);
        return data;
    }

    /// <summary>The current run of the source document: the calculated row has a January result only (February divides by 0).</summary>
    private static ICalculationResultStore Results(Scene s)
    {
        var results = Substitute.For<ICalculationResultStore>();
        results.ReadCurrentAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyList<CalculationResultRow>>(call.ArgAt<long>(0) == s.DocumentId
                ? [new CalculationResultRow(1, s.CalculatedKey, s.MonthCodes[0], Result, 1, null, s.InstanceId)]
                : []));
        return results;
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<SourceDocumentCompositionReader>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
