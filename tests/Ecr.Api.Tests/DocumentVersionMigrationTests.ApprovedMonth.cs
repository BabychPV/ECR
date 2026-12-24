// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.ApprovedMonth.cs
using System.Net;
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-migration-changes-approved-month: moving a document from "a copy per month" to "a year" never changes what a submitted or
/// approved month shows. In a year template a shared (non-month) value belongs to the first month and every month shows it, so a
/// later approved month could get a value it did not have, or lose its own, although nothing was written into it.
/// </summary>
/// <remarks>
/// The scenario is <c>ArrangeYearAsync</c> (year 2099, the first month is 209901) with a sheet of its own, SHM: the main sheet
/// moves columns to month columns, so any approval on it refuses the move for another reason. All values are made up.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    private const string LockedMonthsChange = "lockedMonthsChange";
    private const string SharedSheetCode = "SHM";
    private const string SharedRow = "RSM1";
    private const int October = 209910;
    private const int November = 209911;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task An_approved_or_submitted_month_does_not_get_a_shared_value_of_another_month(bool approved)
        => SharedMoveAsync(
            [new(October, SharedRow, 55m)], [(November, approved)],
            (client, y, _) => AssertRefusedAsync(client, y, $"{SharedSheetCode}|{November}|{(approved ? "Approved" : "Submitted")}"));

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task The_value_of_an_approved_month_is_not_replaced_by_the_one_of_the_first_month()
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 7m), new(November, SharedRow, 55m)], [(November, true)],
            (client, y, _) => AssertRefusedAsync(client, y, $"{SharedSheetCode}|{November}|Approved"));

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task An_approved_month_with_the_value_of_the_first_month_moves_and_stays_as_it_was()
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 55m), new(November, SharedRow, 55m)], [(November, true)],
            async (client, y, sheets) =>
            {
                await AssertAppliedAsync(client, y).ConfigureAwait(false);

                await using var db = y.Builder.CreateContext();
                var cells = await db.CellValues.AsNoTracking().Where(c => c.ColumnDefId == sheets.Target.Value)
                    .OrderBy(c => c.PeriodKeyValue).Select(c => new { c.PeriodKeyValue, c.ValueNumeric }).ToListAsync().ConfigureAwait(false);
                Assert.Equal([(YearAnchor, (decimal?)55m), (November, 55m)], cells.Select(c => (c.PeriodKeyValue, c.ValueNumeric)).ToList());
                Assert.Equal(DocumentStatus.Approved, await db.ApprovalStates.AsNoTracking()
                    .Where(a => a.DocumentId == y.Doc.DocumentId && a.SheetDefId == sheets.Target.Sheet && a.PeriodKey == November)
                    .Select(a => a.Status).SingleAsync().ConfigureAwait(false));
            });

    /// <summary>The source version has no approval: an old «Approved» holds nothing, and nobody could return the month to work.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task An_old_approval_of_a_version_without_approval_does_not_refuse_the_move()
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 7m), new(November, SharedRow, 55m)], [(November, true)],
            async (client, y, _) =>
            {
                await using (var db = y.Builder.CreateContext())
                {
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE cfg.TemplateVersion SET WorkflowMode = {(byte)WorkflowMode.None} WHERE Id = {y.SourceVersionId}").ConfigureAwait(false);
                }

                await AssertAppliedAsync(client, y).ConfigureAwait(false);
            });

    /// <summary>A text that differs only in case or in a space at its end is another text, whatever the collation of the database.</summary>
    [Theory]
    [InlineData("Unit a", "Unit A")]
    [InlineData("Unit a", "Unit a ")]
    [InlineData("Unit a", "Unit a")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task A_text_of_an_approved_month_is_compared_exactly(string first, string november)
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 7m), new(November, SharedRow, 7m)], [(November, true)],
            async (client, y, sheets) =>
            {
                await using (var db = y.Builder.CreateContext())
                {
                    foreach (var (period, text) in new[] { (YearAnchor, first), (November, november) })
                    {
                        await db.CellValues.Where(c => c.PeriodKeyValue == period && c.ColumnDefId == sheets.Source.Value)
                            .ExecuteUpdateAsync(c => c.SetProperty(x => x.ValueString, text).SetProperty(x => x.ValueNumeric, (decimal?)null))
                            .ConfigureAwait(false);
                    }
                }

                await (first == november
                    ? AssertAppliedAsync(client, y)
                    : AssertRefusedAsync(client, y, $"{SharedSheetCode}|{November}|Approved")).ConfigureAwait(false);
            });

    /// <summary>A copy of the sheet is approved on its own: the values of the original are not what it shows.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task An_approved_copy_of_the_sheet_is_not_judged_by_the_values_of_the_original()
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 7m), new(November, SharedRow, 55m)], [(November, true)],
            (client, y, _) => AssertAppliedAsync(client, y), approveCopy: true);

    /// <summary>
    /// Only a copy of the sheet is submitted or approved, in the first month. The move would fill its empty first month with the value
    /// of October, as it does for the original, so it is refused as for the original.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task An_approved_first_month_of_a_copy_is_not_filled_by_the_move(bool approved)
        => SharedMoveAsync(
            [new(October, SharedRow, 55m)], [(YearAnchor, approved)],
            (client, y, _) => AssertRefusedAsync(
                client, y, $"{SharedSheetCode} (2)|{YearAnchor}|{(approved ? "Approved" : "Submitted")}", "sheetsLocked",
                "err.ECR-DOC-0409.migrateSheetsLocked"),
            approveCopy: true, valuesOnCopy: true);

    /// <summary>A copy keeps the values of each month: the approved November stays 55 beside the 7 of the first month.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task An_approved_later_month_of_a_copy_keeps_its_own_value()
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 7m), new(November, SharedRow, 55m)], [(November, true)],
            async (client, y, sheets) =>
            {
                await AssertAppliedAsync(client, y).ConfigureAwait(false);

                await using var db = y.Builder.CreateContext();
                var instances = await db.TableInstances.AsNoTracking()
                    .Where(i => i.DocumentId == y.Doc.DocumentId && i.TableDefId == sheets.Target.Table && i.SheetCopyId != null)
                    .OrderBy(i => i.PeriodKeyValue).Select(i => new { i.Id, i.PeriodKeyValue }).ToListAsync().ConfigureAwait(false);
                Assert.Equal([YearAnchor, November], instances.Select(i => i.PeriodKeyValue).ToList());

                // Month routing is what shows a shared value of the first month in every month; the application of the move has it off.
                using var routed = new EcrApiFactory(sql) { Settings = new Dictionary<string, string> { ["Collection:MonthColumnRouting"] = "true" } };
                using var reader = await SignedInAsync(routed, y.UserName).ConfigureAwait(false);
                foreach (var (instance, expected) in instances.Zip([7m, 55m]))
                {
                    using var page = await reader.GetAsync(new Uri(
                        $"/api/v1/documents/{y.Doc.DocumentId}/tables/{instance.Id}", UriKind.Relative)).ConfigureAwait(false);
                    var text = await page.Content.ReadAsStringAsync().ConfigureAwait(false);
                    Assert.True(page.StatusCode == HttpStatusCode.OK, $"{page.StatusCode}: {text}");
                    var stored = await db.CellValues.AsNoTracking()
                        .Where(c => c.PeriodKeyValue == instance.PeriodKeyValue && c.ColumnDefId == sheets.Target.Value)
                        .Select(c => c.ValueNumeric).SingleAsync().ConfigureAwait(false);
                    Assert.Equal(expected, stored);
                    Assert.True(ShowsNumber(JsonDocument.Parse(text).RootElement, expected), $"{instance.PeriodKeyValue} does not show {expected}: {text}");
                }
            },
            approveCopy: true, valuesOnCopy: true);

    /// <summary>A number anywhere in the page: the values of this test are found nowhere else in it.</summary>
    private static bool ShowsNumber(JsonElement e, decimal value) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().Any(p => p.Name != "ordinal" && ShowsNumber(p.Value, value)),
        JsonValueKind.Array => e.EnumerateArray().Any(i => ShowsNumber(i, value)),
        JsonValueKind.Number => e.TryGetDecimal(out var number) && number == value,
        _ => false,
    };

    /// <summary>
    /// The value is on SHM, the approval on the sheet whose formula reads it (rule of B79): in the same month (kind 0), in the month
    /// before (3), in a fixed month (5). A predicate of a read of another month reads the whole table, whatever column it names.
    /// </summary>
    [Theory]
    [InlineData((byte)0, null, true, false, true)]
    [InlineData((byte)3, (short)-1, true, false, true)]
    [InlineData((byte)5, (short)1, true, false, true)]
    [InlineData((byte)3, (short)-1, false, true, true)]
    [InlineData((byte)3, (short)-1, false, false, false)]
    [InlineData((byte)0, null, false, false, false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task An_approved_month_of_a_sheet_that_reads_the_value_refuses_too(
        byte kind, short? periodOffset, bool sameColumn, bool predicate, bool reads)
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 7m), new(November, SharedRow, 55m)], [],
            async (client, y, sheets) =>
            {
                await using (var db = y.Builder.CreateContext())
                {
                    // The shared values of the main sheet itself would be compared too.
                    var ownShared = y.Doc.ColumnDefIds[1];
                    await db.CellValues.Where(c => c.ColumnDefId == ownShared).ExecuteDeleteAsync().ConfigureAwait(false);
                    // The other column is one of the main sheet: any that is not the shared value of SHM.
                    var formula = await db.FormulaDefs.Where(f => f.TableDefId == y.TargetTableDefId).Select(f => f.Id).FirstAsync()
                        .ConfigureAwait(false);
                    db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                        formula, kind, sheets.Target.Table, predicate ? null : SharedRow, sameColumn ? sheets.Target.Value : y.TargetC2,
                        predicate ? "{}" : null, periodOffset, sortOrder: 1));
                    db.ApprovalStates.Add(StateOf(y, y.Doc.SheetDefId, November, approved: true));
                    await db.SaveChangesAsync().ConfigureAwait(false);
                }

                using var dry = await PostYearAsync(client, y, dryRun: true).ConfigureAwait(false);
                var refusals = JsonDocument.Parse(await dry.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement
                    .GetProperty("refusals").EnumerateArray().Select(r => r.GetString()).ToList();
                Assert.Contains("sheetsLocked", refusals);   // the main sheet itself: see the remark of the class
                Assert.Equal(reads, refusals.Contains(LockedMonthsChange));
            });

    /// <summary>
    /// The recalculation after the move writes a shared calculated column into the first month, and every month shows it. With the
    /// first month approved too nothing writes it.
    /// </summary>
    [Theory]
    [InlineData("1", "2", false, true)]
    [InlineData("1", "2", true, false)]
    [InlineData("1", "1", false, false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task A_changed_formula_of_a_shared_column_refuses_while_a_later_month_is_approved(
        string before, string after, bool firstMonthApproved, bool refused)
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 55m, Calculated: 1m), new(November, SharedRow, 55m, Calculated: 1m)],
            firstMonthApproved ? [(YearAnchor, true), (November, true)] : [(November, true)],
            (client, y, _) => refused
                ? AssertRefusedAsync(client, y, $"{SharedSheetCode}|{November}|Approved")
                : AssertAppliedAsync(client, y),
            formulas: (before, after));

    /// <summary>The year shows the rows of the first month only: a value of the approved month on another row would not be shown.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task A_row_only_the_approved_month_has_refuses()
        => SharedMoveAsync(
            [new(YearAnchor, "D1", null, Month: 1m), new(November, "D1", null, Month: 2m), new(November, "D2", null, Month: 5m)],
            [(November, true)],
            (client, y, _) => AssertRefusedAsync(client, y, $"{SharedSheetCode}|{November}|Approved"),
            dynamicRows: true);

    /// <summary>Control of the test above: the same rows in both months.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task Own_values_of_an_approved_month_on_rows_of_the_first_month_move()
        => SharedMoveAsync(
            [new(YearAnchor, "D1", null, Month: 1m), new(November, "D1", null, Month: 2m)],
            [(November, true)],
            (client, y, _) => AssertAppliedAsync(client, y),
            dynamicRows: true);

    /// <summary>
    /// Results of a methodology are kept per month and the year shows those of the first month: a result of an approved month in a
    /// table with a shared calculated column refuses.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task A_result_of_an_approved_month_in_a_shared_calculated_column_refuses(bool hasResult)
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 55m), new(November, SharedRow, 55m)], [(November, true)],
            async (client, y, sheets) =>
            {
                if (!hasResult)
                {
                    await AssertAppliedAsync(client, y).ConfigureAwait(false);
                    return;
                }

                await AddResultAsync(y, sheets.Source.Table).ConfigureAwait(false);
                await AssertRefusedAsync(client, y, $"{SharedSheetCode}|{November}|Approved").ConfigureAwait(false);
            },
            methodologyColumn: true);

    /// <summary>A result E_CO2 of the document in November, in the current run.</summary>
    private static async Task AddResultAsync(YearScenario y, int sourceTable)
    {
        await using var db = y.Builder.CreateContext();
        var instance = await db.TableInstances.Where(t => t.PeriodKeyValue == November && t.TableDefId == sourceTable)
            .Select(t => t.Id).SingleAsync().ConfigureAwait(false);
        var version = await ResultVersionAsync(db).ConfigureAwait(false);
        var startedAt = new DateTime(2026, 11, 17, 1, 0, 0, DateTimeKind.Utc);
        var run = new CalculationRun(y.Doc.ProjectId, November, triggeredByUserId: null, startedAt, y.Doc.DocumentId);
        run.Complete("Succeeded", startedAt.AddSeconds(1), "{}", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {version}, {November}, {y.Doc.DocumentId}, {instance},
                    {SharedRow}, N'E_CO2', CAST(1 AS decimal(34,16)), {unit})
            """).ConfigureAwait(false);
    }

    /// <summary>AC-P: the check is part of the statement that plans the first month, whatever the number of approved months.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public async Task One_and_ten_approved_months_take_one_round_trip()
    {
        Assert.Equal((1, 1L), await PlanAsync([November]).ConfigureAwait(true));
        Assert.Equal((10, 1L), await PlanAsync([.. Enumerable.Range(209902, 10)]).ConfigureAwait(true));

        async Task<(int Months, long RoundTrips)> PlanAsync(int[] approved)
        {
            var result = (0, 0L);
            await SharedMoveAsync(
                [new(YearAnchor, SharedRow, 7m), .. approved.Select(p => new SharedCell(p, SharedRow, 55m))],
                [.. approved.Select(p => (p, true))],
                async (_, y, sheets) =>
                {
                    await using var db = y.Builder.CreateContext();
                    var shared = await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == sheets.Target.Value).ConfigureAwait(false);
                    var plan = new VersionMigrationPlan(
                        new Dictionary<int, int> { [sheets.Source.Sheet] = sheets.Target.Sheet },
                        new Dictionary<int, int> { [sheets.Source.Table] = sheets.Target.Table },
                        [new VersionMigrationColumn(sheets.Source.Value, sheets.Target.Value, sheets.Target.Table)],
                        new Dictionary<int, int> { [sheets.Source.Row!.Value] = sheets.Target.Row!.Value },
                        new Dictionary<int, int>(), [], [], 0, 0, 0)
                    {
                        AnchorColumns = [shared.Id],
                        SharedColumns = [shared],
                    };

                    await db.Database.OpenConnectionAsync().ConfigureAwait(false);
                    var connection = (Microsoft.Data.SqlClient.SqlConnection)db.Database.GetDbConnection();
                    connection.StatisticsEnabled = true;
                    var fill = await new DocumentVersionMigrationStore(db).ReadAnchorFillAsync(y.Doc.ProjectId, plan, 10, CancellationToken.None)
                        .ConfigureAwait(false);
                    result = (fill.LockedChanges.Count, (long)connection.RetrieveStatistics()["ServerRoundtrips"]!);
                }).ConfigureAwait(false);
            return result;
        }
    }

    /// <summary>One row of SHM in one month: the shared value, the shared calculated value and the value of its own month.</summary>
    private sealed record SharedCell(int Period, string RowKey, decimal? Value, decimal? Calculated = null, decimal? Month = null);

    private sealed record SharedStructure(int Sheet, int Table, int Value, int? Calculated, int? Month, int? Row);

    private sealed record SharedSheets(SharedStructure Source, SharedStructure Target);

    private async Task SharedMoveAsync(
        SharedCell[] cells, (int Period, bool Approved)[] states, Func<HttpClient, YearScenario, SharedSheets, Task> act,
        (string Before, string After)? formulas = null, bool dynamicRows = false, bool approveCopy = false, bool methodologyColumn = false,
        bool valuesOnCopy = false, Action<EcrDbContext, SharedStructure, bool>? extend = null)
    {
        SharedStructure? target = null;
        var y = await ArrangeYearAsync(
            targetMonths: 12,
            (db, versionId) =>
            {
                target = AddSharedStructure(db, versionId, formulas?.After, dynamicRows, methodologyColumn);
                extend?.Invoke(db, target, true);
            }).ConfigureAwait(false);
        try
        {
            SharedStructure source;
            await using (var db = y.Builder.CreateContext())
            {
                source = AddSharedStructure(db, y.SourceVersionId, formulas?.Before, dynamicRows, methodologyColumn);
                extend?.Invoke(db, source, false);
                var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == y.Doc.DocumentId).ConfigureAwait(false);
                document.IncludeSheet(source.Sheet);
                await db.SaveChangesAsync().ConfigureAwait(false);

                long? copyId = null;
                if (approveCopy)
                {
                    var original = await db.DocumentSheets
                        .SingleAsync(s => s.DocumentId == y.Doc.DocumentId && s.SheetDefId == source.Sheet).ConfigureAwait(false);
                    var copy = original.CreateCopy(2);
                    db.DocumentSheets.Add(copy);
                    await db.SaveChangesAsync().ConfigureAwait(false);
                    copyId = copy.Id;
                }

                foreach (var month in cells.GroupBy(c => c.Period))
                {
                    await PutSharedAsync(db, y.Doc.DocumentId, source, month.Key, [.. month], valuesOnCopy ? copyId : null).ConfigureAwait(false);
                }

                db.ApprovalStates.AddRange(states.Select(s => StateOf(y, source.Sheet, s.Period, s.Approved, copyId)));
                await db.SaveChangesAsync().ConfigureAwait(false);
            }

            using var app = CreateYearApp();
            using var client = await SignedInAsync(app, y.UserName).ConfigureAwait(false);
            await act(client, y, new SharedSheets(source, target!)).ConfigureAwait(false);
        }
        finally
        {
            await CleanupYearAsync(y).ConfigureAwait(false);
        }
    }

    private static ApprovalState StateOf(YearScenario y, int sheetDefId, int period, bool approved, long? copyId = null)
    {
        var at = new DateTime(2026, 11, 18, 1, 0, 0, DateTimeKind.Utc);
        var state = new ApprovalState(y.Doc.DocumentId, sheetDefId, period, copyId);
        state.Submit(y.UserId, at);
        if (approved)
        {
            state.Approve(y.UserId, at.AddMinutes(5));
        }

        return state;
    }

    private static SharedStructure AddSharedStructure(EcrDbContext db, int versionId, string? formula, bool dynamicRows, bool methodologyColumn)
    {
        var sheet = new SheetDef(versionId, EcrCode.Create(SharedSheetCode), Name("Shared"), 9);
        db.SheetDefs.Add(sheet);
        db.SaveChanges();

        var table = new TableDef(
            sheet.Id, EcrCode.Create("TSM"), Name("Shared values"), 1,
            dynamicRows ? TableLayoutKind.MonthsInColumns : TableLayoutKind.Static, dynamicRows ? TableRowMode.Dynamic : TableRowMode.Fixed);
        db.TableDefs.Add(table);
        db.SaveChanges();

        var value = new ColumnDef(table.Id, EcrCode.Create("VSM"), Name("Shared value"), 1, CellDataType.Decimal);
        db.ColumnDefs.Add(value);
        ColumnDef? calculated = null;
        ColumnDef? month = null;
        RowDef? row = null;
        if (formula is not null)
        {
            calculated = new ColumnDef(table.Id, EcrCode.Create("FSM"), Name("Shared calculated value"), 2, CellDataType.Formula);
            db.ColumnDefs.Add(calculated);
        }

        if (methodologyColumn)
        {
            db.ColumnDefs.Add(new ColumnDef(table.Id, EcrCode.Create("KSM"), Name("Result of a methodology"), 4, CellDataType.Calculated));
        }

        if (dynamicRows)
        {
            // Only the column of November: the first month needs no value of its own for this test, its row does.
            month = new ColumnDef(table.Id, EcrCode.Create("MSM"), Name("November"), 3, CellDataType.Decimal);
            month.SetMonth(true, 11);
            db.ColumnDefs.Add(month);
        }
        else
        {
            row = new RowDef(table.Id, RowKey.Create(SharedRow), 1, Name("Row"), RowKind.Item);
            db.RowDefs.Add(row);
        }

        db.SaveChanges();

        if (calculated is not null)
        {
            var definition = new FormulaDef(table.Id, FormulaScope.Column, formula!, ExpressionDialect.Template);
            definition.AssignColumn(calculated.Id);
            db.FormulaDefs.Add(definition);
            db.SaveChanges();
        }

        return new SharedStructure(sheet.Id, table.Id, value.Id, calculated?.Id, month?.Id, row?.Id);
    }

    private static async Task PutSharedAsync(EcrDbContext db, long documentId, SharedStructure s, int period, SharedCell[] rows, long? copyId = null)
    {
        var instance = (await db.Database.SqlQuery<long>($"SELECT NEXT VALUE FOR doc.TableInstanceSeq AS Value").ToListAsync().ConfigureAwait(false))[0];
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            VALUES ({period}, {instance}, {documentId}, {s.Table}, SYSUTCDATETIME(), SYSUTCDATETIME(), {copyId})
            """).ConfigureAwait(false);

        var ordinal = 0;
        foreach (var cell in rows)
        {
            var row = (await db.Database.SqlQuery<long>($"SELECT NEXT VALUE FOR doc.TableRowSeq AS Value").ToListAsync().ConfigureAwait(false))[0];
            await db.Database.ExecuteSqlAsync($"""
                INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                VALUES ({period}, {row}, {instance}, {cell.RowKey}, {s.Row}, {++ordinal}, 0, 0, SYSUTCDATETIME())
                """).ConfigureAwait(false);
            foreach (var (column, value, calculated) in new[] { (s.Value, cell.Value, false), (s.Calculated ?? 0, cell.Calculated, true), (s.Month ?? 0, cell.Month, false) })
            {
                if (value is { } number)
                {
                    await db.Database.ExecuteSqlAsync($"""
                        INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                        VALUES ({period}, {row}, {column}, {s.Table}, {number}, {calculated}, 0)
                        """).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>The preview names the month and the reason, the move answers 409 and changes nothing.</summary>
    private async Task AssertRefusedAsync(
        HttpClient client, YearScenario y, string expected, string reason = LockedMonthsChange,
        string messageKey = "err.ECR-DOC-0409.migrateLockedMonths")
    {
        using var dry = await PostYearAsync(client, y, dryRun: true).ConfigureAwait(false);
        var text = await dry.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(dry.StatusCode == HttpStatusCode.OK, $"{dry.StatusCode}: {text}");
        var report = JsonDocument.Parse(text).RootElement;
        Assert.False(report.GetProperty("canApply").GetBoolean(), text);
        Assert.Equal([reason], report.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()).ToList());
        Assert.Equal(1, report.GetProperty("lockedSheetsAffected").GetInt32());
        var affected = report.GetProperty("lockedSheetItems").EnumerateArray().Where(i => i.GetProperty("affected").GetBoolean())
            .Select(i => $"{i.GetProperty("sheetCode").GetString()}|{i.GetProperty("periodKey").GetInt32()}|{i.GetProperty("status").GetString()}").ToList();
        Assert.Equal([expected], affected);

        var refused = await PostYearAsync(client, y, dryRun: false).ConfigureAwait(false);
        var problem = await AssertProblemAsync(
            refused, HttpStatusCode.Conflict, "ECR-DOC-0409", messageKey).ConfigureAwait(false);
        Assert.Contains(expected, problem, StringComparison.Ordinal);
        if (messageKey.EndsWith("migrateLockedMonths", StringComparison.Ordinal))
        {
            // The sentence calls the sheets by name, a copy with its number; the data keep the codes.
            var sheet = expected.Split('|')[0].Replace(SharedSheetCode, "Shared", StringComparison.Ordinal)
                .Replace(ReaderSheetCode, "Reader", StringComparison.Ordinal);
            Assert.Contains($" {sheet}: ", JsonDocument.Parse(problem).RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }
        Assert.Equal(y.SourceVersionId, await YearProjectVersionAsync(y).ConfigureAwait(false));
    }

    private async Task AssertAppliedAsync(HttpClient client, YearScenario y)
    {
        using var applied = await PostYearAsync(client, y, dryRun: false).ConfigureAwait(false);
        var text = await applied.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(applied.StatusCode == HttpStatusCode.OK, $"{applied.StatusCode}: {text}");
        Assert.Equal(y.TargetVersionId, await YearProjectVersionAsync(y).ConfigureAwait(false));
    }
}
