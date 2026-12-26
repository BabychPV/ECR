// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.ApprovedMonthDepth.cs
using System.Net;
using System.Reflection;
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-migration-changes-approved-month, review of 23.12: the ways an approved month would change although nothing of its own sheet
/// changes. A formula or a copied value reaches it through other formulas (H1), the column gets its number from another binding (H2),
/// an empty cell shows another default value (H3). A total of the year may change (owner, 22.12).
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    private const string ReaderSheetCode = "SHR";
    private const string ReaderRow = "RSR1";

    /// <summary>FSM on SHM changes its formula, BSR on SHR reads FSM and keeps its own; only SHR is approved.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData("2", true)]
    [InlineData("1", false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task A_shared_column_that_reads_a_changed_formula_on_another_sheet_refuses(string after, bool refused)
        => ReaderMoveAsync(
            [new(YearAnchor, SharedRow, 55m, Calculated: 1m), new(November, SharedRow, 55m, Calculated: 1m)], ("1", after), refused);

    /// <summary>
    /// The first month gets the entered value of October. FSM reads it, BSR on the approved sheet reads FSM: the recalculation after
    /// the move writes both, although the stored numbers of the first month and of November are equal now.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task A_copied_value_reaches_an_approved_sheet_through_two_formulas()
        => ReaderMoveAsync(
            [
                new(YearAnchor, SharedRow, null, Calculated: 1m), new(October, SharedRow, 55m, Calculated: 1m),
                new(November, SharedRow, null, Calculated: 1m),
            ],
            ("1", "1"), refused: true);

    /// <summary>A total reads the columns of the months: it changes with every open month anyway, also in an approved one.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task A_changed_total_of_the_year_does_not_refuse()
        => SharedMoveAsync(
            [new(YearAnchor, "D1", 55m, Calculated: 1m, Month: 1m), new(November, "D1", 55m, Calculated: 9m, Month: 2m)], [(November, true)],
            (client, y, _) => AssertAppliedAsync(client, y),
            formulas: ("[MSM] + [MSD]", "[MSM] + [MSD] + [MSD]"), dynamicRows: true, extend: SumsTwoMonths);

    /// <summary>December stands beside November, and the formula reads both.</summary>
    private static void SumsTwoMonths(EcrDbContext db, SharedStructure s, bool target)
    {
        var december = new ColumnDef(s.Table, EcrCode.Create("MSD"), Name("December"), 4, CellDataType.Decimal);
        december.SetMonth(true, 12);
        db.ColumnDefs.Add(december);
        db.SaveChanges();
        AddDependency(db, s.Table, s.Table, s.Month!.Value);
        AddDependency(db, s.Table, s.Table, december.Id);
    }

    /// <summary>
    /// The number of a methodology column comes from the binding of the version, not from the cell: another condition or one more
    /// binding shows another number in every month at once, without any recalculation.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData("same", false, false)]
    [InlineData("condition", true, false)]
    [InlineData("condition", true, true)]
    [InlineData("added", true, false)]
    [InlineData("inactive", false, false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public async Task Another_set_of_bindings_refuses(string change, bool refused, bool approveCopy)
    {
        int methodology;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var version = await ResultVersionAsync(db).ConfigureAwait(true);
            methodology = await db.MethodologyVersions.Where(v => v.Id == version).Select(v => v.MethodologyId).SingleAsync().ConfigureAwait(true);
        }

        await SharedMoveAsync(
            [new(YearAnchor, SharedRow, 55m), new(November, SharedRow, 55m)], [(November, true)],
            (client, y, _) => refused
                ? AssertRefusedAsync(client, y, $"{SharedSheetCode}{(approveCopy ? " (2)" : string.Empty)}|{November}|Approved")
                : AssertAppliedAsync(client, y),
            methodologyColumn: true,
            approveCopy: approveCopy,
            extend: (db, s, target) =>
            {
                var column = db.ColumnDefs.Where(c => c.TableDefId == s.Table && c.DataType == CellDataType.Calculated).Select(c => c.Id).Single();

                // The key of a condition is a column of the version: the same condition has another key in the other version.
                var match = target && change == "condition" ? $$"""{"{{s.Value}}":"8"}""" : $$"""{"{{s.Value}}":"7"}""";
                db.CalculationBindings.Add(new CalculationBinding(s.Table, column, methodology, "E_CO2", match));
                db.SaveChanges();
                if (target && change is "added" or "inactive")
                {
                    var more = new CalculationBinding(s.Table, column, methodology, "E_CH4", "{}");
                    more.Update("{}", isActive: change == "added");
                    db.CalculationBindings.Add(more);
                    db.SaveChanges();
                }
            }).ConfigureAwait(true);
    }

    /// <summary>
    /// Another binding gives a shared column another number, and a formula with an unchanged text reads it: the calculation of the first
    /// month writes the formula anew. The bound column itself is hidden in both versions or stands on a sheet nobody approved.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public async Task A_formula_that_reads_a_column_with_another_binding_refuses(bool hidden, bool otherSheet)
    {
        int methodology;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var version = await ResultVersionAsync(db).ConfigureAwait(true);
            methodology = await db.MethodologyVersions.Where(v => v.Id == version).Select(v => v.MethodologyId).SingleAsync().ConfigureAwait(true);
        }

        SharedCell[] cells = [new(YearAnchor, SharedRow, 55m, Calculated: 1m), new(November, SharedRow, 55m, Calculated: 1m)];
        if (otherSheet)
        {
            await ReaderMoveAsync(cells, ("1", "1"), refused: true, Bind).ConfigureAwait(true);
            return;
        }

        await SharedMoveAsync(
            cells, [(November, true)],
            (client, y, _) => AssertRefusedAsync(client, y, $"{SharedSheetCode}|{November}|Approved"),
            formulas: ("1", "1"), methodologyColumn: true,
            extend: (db, s, target) =>
            {
                var column = Bind(db, s, target);
                if (target)
                {
                    AddDependency(db, s.Table, s.Table, column);
                }
            }).ConfigureAwait(true);

        int Bind(EcrDbContext db, SharedStructure s, bool target)
        {
            var column = db.ColumnDefs.Single(c => c.TableDefId == s.Table && c.DataType == CellDataType.Calculated);
            column.SetHidden(hidden);
            // Another condition: a binding to an output the source version doesn't bind is refused for its own reason.
            db.CalculationBindings.Add(new CalculationBinding(
                s.Table, column.Id, methodology, "E_CO2", target ? $$"""{"{{s.Value}}":"8"}""" : $$"""{"{{s.Value}}":"7"}"""));
            db.SaveChanges();
            return column.Id;
        }
    }

    /// <summary>An empty cell is not stored: the approved month shows the default value of the column or of the row.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData("5", "5", false, false)]
    [InlineData("5", "7", false, true)]
    [InlineData("5", null, false, true)]
    [InlineData("5", "5", true, false)]
    [InlineData("5", "7", true, true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task Another_default_value_refuses(string? before, string? after, bool ofTheRow, bool refused)
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, null), new(November, SharedRow, null)], [(November, true)],
            (client, y, _) => refused
                ? AssertRefusedAsync(
                    client, y, $"{SharedSheetCode}|{November}|Approved", "sheetsLocked", "err.ECR-DOC-0409.migrateSheetsLocked")
                : AssertAppliedAsync(client, y),
            extend: (db, s, target) =>
            {
                var value = target ? after : before;
                if (ofTheRow)
                {
                    var defaults = value is null ? null : new Dictionary<string, string> { ["VSM"] = value };
                    db.RowDefs.Single(r => r.Id == s.Row).SetCellDefaults(defaults);
                }
                else
                {
                    db.ColumnDefs.Single(c => c.Id == s.Value).SetPresentation(value, displayFormat: null, styleId: null);
                }

                db.SaveChanges();
            });

    /// <summary>
    /// Owner, 23.12: the target hides a column that holds numbers in an approved month - refused until the month is reopened. A hidden
    /// column without a value, or a month that is only submitted, doesn't refuse. A copy of the sheet counts by its own values.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(55, true, false, true)]
    [InlineData(null, true, false, false)]
    [InlineData(55, false, false, false)]
    [InlineData(55, true, true, false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task A_hidden_column_with_numbers_of_an_approved_month_refuses(int? value, bool approved, bool approveCopy, bool refused)
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, value), new(November, SharedRow, value)], [(November, approved)],
            (client, y, _) => refused
                ? AssertRefusedAsync(client, y, $"{SharedSheetCode}|{November}|Approved")
                : AssertAppliedAsync(client, y),
            approveCopy: approveCopy,
            extend: (db, s, target) =>
            {
                if (target)
                {
                    db.ColumnDefs.Single(c => c.Id == s.Value).SetHidden(true);
                    db.SaveChanges();
                }
            });

    /// <summary>
    /// A column only the target has. A column of a month bound to an output shows a result the month has already. A shared new column shows
    /// nothing there, typed, with a default value or calculated: the approval doesn't cover it. Neither does a column of a month bound to an
    /// output without results nor the column of another month.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData("empty", null)]
    [InlineData("default", null)]
    [InlineData("bound", LockedMonthsChange)]
    [InlineData("boundWithoutResult", null)]
    [InlineData("boundInOctober", null)]
    [InlineData("sharedFormula", null)]
    [InlineData("sharedBound", null)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public async Task An_added_column_refuses_only_when_it_shows_a_number(string added, string? refusal)
    {
        int methodology;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var version = await ResultVersionAsync(db).ConfigureAwait(true);
            methodology = await db.MethodologyVersions.Where(v => v.Id == version).Select(v => v.MethodologyId).SingleAsync().ConfigureAwait(true);
        }

        await SharedMoveAsync(
            [new(YearAnchor, SharedRow, 55m), new(November, SharedRow, 55m)], [(November, true)],
            async (client, y, sheets) =>
            {
                if (added is "bound" or "boundInOctober")
                {
                    await AddResultAsync(y, sheets.Source.Table).ConfigureAwait(false);
                }

                await (refusal is null
                    ? AssertAppliedAsync(client, y)
                    : AssertRefusedAsync(
                        client, y, $"{SharedSheetCode}|{November}|Approved", refusal,
                        "err.ECR-DOC-0409.migrateLockedNewCalculated"))
                    .ConfigureAwait(false);
            },
            extend: (db, s, target) =>
            {
                if (!target)
                {
                    return;
                }

                var bound = added.Contains("ound", StringComparison.Ordinal);
                var type = bound ? CellDataType.Calculated : added == "sharedFormula" ? CellDataType.Formula : CellDataType.Decimal;
                var column = new ColumnDef(s.Table, EcrCode.Create("NSM"), Name("New"), 9, type);
                if (bound && added != "sharedBound")
                {
                    // A column of a month: a shared one is judged by the results of the table anyway.
                    column.SetMonth(true, (byte)(added == "boundInOctober" ? 10 : 11));
                }

                if (added == "default")
                {
                    column.SetPresentation("5", displayFormat: null, styleId: null);
                }

                db.ColumnDefs.Add(column);
                db.SaveChanges();
                if (added == "sharedFormula")
                {
                    var definition = new FormulaDef(s.Table, FormulaScope.Column, "1", ExpressionDialect.Template);
                    definition.AssignColumn(column.Id);
                    db.FormulaDefs.Add(definition);
                    db.SaveChanges();
                }

                if (bound)
                {
                    db.CalculationBindings.Add(new CalculationBinding(s.Table, column.Id, methodology, "E_CO2", "{}"));
                    db.SaveChanges();
                }
            }).ConfigureAwait(true);
    }

    /// <summary>
    /// The year shows the rows of the first month. A row with a value that would appear in or disappear from the approved month refuses,
    /// also when the value is only the default of a column or a total; an empty row is reported with the month and moves.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(YearAnchor, null, null, false)]
    [InlineData(YearAnchor, "5", null, true)]
    [InlineData(YearAnchor, null, 3, true)]
    [InlineData(November, null, null, false)]
    [InlineData(November, "5", null, true)]
    [InlineData(November, null, 3, true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task A_row_only_one_of_the_months_has_refuses_only_with_a_value(int month, string? defaultValue, int? total, bool refused)
        => SharedMoveAsync(
            [new(YearAnchor, "D1", null, Month: 1m), new(November, "D1", null, Month: 2m), new(month, "D2", null, Calculated: total)],
            [(November, true)],
            async (client, y, _) =>
            {
                if (refused)
                {
                    await AssertRefusedAsync(client, y, $"{SharedSheetCode}|{November}|Approved").ConfigureAwait(false);
                    return;
                }

                using var dry = await PostYearAsync(client, y, dryRun: true).ConfigureAwait(false);
                var items = JsonDocument.Parse(await dry.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement.GetProperty("items");
                var notice = Assert.Single(items.EnumerateArray(), i => i.GetProperty("kind").GetString()!.StartsWith("LockedMonthRows", StringComparison.Ordinal));
                Assert.Equal(
                    (month == YearAnchor ? "LockedMonthRowsAppear" : "LockedMonthRowsDisappear", SharedSheetCode + ".TSM", 1, "11.2099"),
                    (notice.GetProperty("kind").GetString(), notice.GetProperty("path").GetString(), notice.GetProperty("values").GetInt32(),
                        notice.GetProperty("newValue").GetString()));
                await AssertAppliedAsync(client, y).ConfigureAwait(false);
            },
            formulas: ("1", "1"), dynamicRows: true,
            extend: (db, s, target) =>
            {
                if (defaultValue is not null)
                {
                    db.ColumnDefs.Single(c => c.Id == s.Month).SetPresentation(defaultValue, displayFormat: null, styleId: null);
                    db.SaveChanges();
                }

                if (target)
                {
                    AddDependency(db, s.Table, s.Table, s.Month!.Value);
                }
            });

    /// <summary>
    /// A column hidden in both versions is seen by nobody: another value in it, or a row with only such a value, changes nothing. A
    /// formula that reads it does.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task A_column_hidden_in_both_versions_refuses_only_through_its_readers(bool read, bool ownRow, bool refused)
        => SharedMoveAsync(
            [new(YearAnchor, "D1", 7m, Month: 1m), new(November, "D1", ownRow ? 7m : 55m, Month: 2m), .. ownRow ? [new SharedCell(November, "D2", 55m)] : Array.Empty<SharedCell>()],
            [(November, true)],
            (client, y, _) => refused
                ? AssertRefusedAsync(client, y, $"{SharedSheetCode}|{November}|Approved")
                : AssertAppliedAsync(client, y),
            formulas: ("1", "1"), dynamicRows: true,
            extend: (db, s, target) =>
            {
                db.ColumnDefs.Single(c => c.Id == s.Value).SetHidden(true);
                db.SaveChanges();
                if (target && read)
                {
                    AddDependency(db, s.Table, s.Table, s.Value);
                }
            });

    /// <summary>A total of the year may change (owner, 22.12); the plan says so before the move.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task The_plan_names_a_total_of_the_year_with_another_formula()
        => SharedMoveAsync(
            [new(YearAnchor, "D1", 55m, Calculated: 1m, Month: 1m), new(November, "D1", 55m, Calculated: 1m, Month: 2m)], [(November, true)],
            async (client, y, _) =>
            {
                using var dry = await PostYearAsync(client, y, dryRun: true).ConfigureAwait(false);
                var report = JsonDocument.Parse(await dry.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement;
                Assert.True(report.GetProperty("canApply").GetBoolean());
                var notice = Assert.Single(
                    report.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == "YearTotalFormula");
                Assert.Equal((SharedSheetCode + ".TSM.FSM", "11.2099"), (notice.GetProperty("path").GetString(), notice.GetProperty("newValue").GetString()));
            },
            formulas: ("[MSM] + [MSD]", "[MSM] + [MSD] + [MSD]"), dynamicRows: true, extend: SumsTwoMonths);

    /// <summary>The preview and the refusal name the columns: sheet, table, column.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task The_refusal_names_the_columns()
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 7m), new(November, SharedRow, 55m)], [(November, true)],
            async (client, y, _) =>
            {
                using var dry = await PostYearAsync(client, y, dryRun: true).ConfigureAwait(false);
                var items = JsonDocument.Parse(await dry.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement.GetProperty("items");
                var item = Assert.Single(items.EnumerateArray(), i => i.GetProperty("kind").GetString() == "LockedMonthValue");
                Assert.Equal((SharedSheetCode + ".TSM.VSM", 1), (item.GetProperty("path").GetString(), item.GetProperty("values").GetInt32()));

                using var refused = await PostYearAsync(client, y, dryRun: false).ConfigureAwait(false);
                var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement;
                Assert.Equal(SharedSheetCode + ".TSM.VSM", problem.GetProperty("columns").GetString());
                Assert.Equal(SharedSheetCode + ": 11.2099", problem.GetProperty("months").GetString());
            });

    /// <summary>
    /// The months are compared before the documents are locked. Nothing changed since: not read again. Somebody saved the first month in
    /// between: read once more before the lock, and under it only after another save.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task The_comparison_runs_before_the_lock_and_again_only_after_a_change(int saves, int expectedReads)
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 55m), new(November, SharedRow, 55m)], [(November, true)],
            async (_, y, sheets) =>
            {
                var reads = 0;
                using var baseApp = CreateYearApp();
                using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
                    services.AddScoped<IDocumentVersionMigrationStore>(sp => ForwardingStore.Create(
                        new DocumentVersionMigrationStore(sp.GetRequiredService<EcrDbContext>()),
                        async () =>
                        {
                            if (++reads > saves)
                            {
                                return;
                            }

                            await using var db = y.Builder.CreateContext();
                            await db.Database.ExecuteSqlAsync($"""
                                UPDATE cv SET cv.ValueNumeric = 7 FROM doc.CellValue cv WHERE cv.PeriodKey = {YearAnchor} AND cv.ColumnDefId = {sheets.Source.Value};
                                UPDATE r SET r.ModifiedAt = SYSUTCDATETIME() FROM doc.TableRow r
                                JOIN   doc.TableInstance ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
                                WHERE  ti.PeriodKey = {YearAnchor} AND ti.TableDefId = {sheets.Source.Table};
                                """).ConfigureAwait(false);
                        }))));
                using var client = await SignedInAsync(app, y.UserName, baseApp).ConfigureAwait(false);

                using var response = await PostYearAsync(client, y, dryRun: false).ConfigureAwait(false);

                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.True(response.StatusCode == (saves > 0 ? HttpStatusCode.Conflict : HttpStatusCode.OK), $"{response.StatusCode}: {text}");
                Assert.Equal(expectedReads, reads);
            });

    /// <summary>What the mark of the content must see: every write of a cell touches its row, an approval and a manual value have their own.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task The_mark_of_the_content_sees_every_change()
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 55m), new(November, SharedRow, 55m)], [],
            async (_, y, sheets) =>
            {
                await using var db = y.Builder.CreateContext();
                var store = new DocumentVersionMigrationStore(db);
                var states = new List<string?> { await StateAsync().ConfigureAwait(false) };
                Assert.Equal(states[0], await StateAsync().ConfigureAwait(false));

                await db.TableRows.Where(r => r.PeriodKeyValue == November && r.RowKeyValue == SharedRow)
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.ModifiedAt, DateTime.UtcNow)).ConfigureAwait(false);
                states.Add(await StateAsync().ConfigureAwait(false));
                db.ApprovalStates.Add(StateOf(y, sheets.Source.Sheet, November, approved: false));
                await db.SaveChangesAsync().ConfigureAwait(false);
                states.Add(await StateAsync().ConfigureAwait(false));
                await db.ApprovalStates.Where(a => a.DocumentId == y.Doc.DocumentId && a.PeriodKey == November)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.RejectedReason, "changed")).ConfigureAwait(false);
                states.Add(await StateAsync().ConfigureAwait(false));
                await db.CellFormulaOverrides.Where(o => o.PeriodKeyValue == 209909).ExecuteDeleteAsync().ConfigureAwait(false);
                states.Add(await StateAsync().ConfigureAwait(false));


                // The recalculation of formulas writes cells and raises the version of the table, not of the rows.
                await db.TableInstances.Where(t => t.PeriodKeyValue == November && t.TableDefId == sheets.Source.Table)
                    .ExecuteUpdateAsync(u => u.SetProperty(t => t.ModifiedAt, DateTime.UtcNow)).ConfigureAwait(false);
                states.Add(await StateAsync().ConfigureAwait(false));

                // A run is counted when it starts; its results are there only when it ends.
                var startedAt = new DateTime(2026, 11, 17, 1, 0, 0, DateTimeKind.Utc);
                var run = new CalculationRun(y.Doc.ProjectId, November, triggeredByUserId: null, startedAt, y.Doc.DocumentId);
                db.CalculationRuns.Add(run);
                await db.SaveChangesAsync().ConfigureAwait(false);
                states.Add(await StateAsync().ConfigureAwait(false));
                run.Complete("Succeeded", startedAt.AddSeconds(1), "{}", errorMessage: null);
                run.MakeCurrent();
                await db.SaveChangesAsync().ConfigureAwait(false);
                states.Add(await StateAsync().ConfigureAwait(false));

                Assert.DoesNotContain(null, states);
                Assert.Equal(states.Count, states.Distinct(StringComparer.Ordinal).Count());

                Task<string?> StateAsync() => store.ReadContentStateAsync(y.Doc.ProjectId, CancellationToken.None);
            });

    /// <summary>The real store; the test acts after each reading of the first month.</summary>
    public class ForwardingStore : DispatchProxy
    {
        private IDocumentVersionMigrationStore _inner = null!;
        private Func<Task> _afterFill = null!;

        internal static IDocumentVersionMigrationStore Create(IDocumentVersionMigrationStore inner, Func<Task> afterFill)
        {
            var proxy = Create<IDocumentVersionMigrationStore, ForwardingStore>();
            var store = (ForwardingStore)(object)proxy;
            (store._inner, store._afterFill) = (inner, afterFill);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            object? result;
            try
            {
                result = targetMethod!.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
                throw;
            }

            return result is Task<VersionMigrationAnchorFill> fill ? AfterAsync(fill) : result;
        }

        private async Task<VersionMigrationAnchorFill> AfterAsync(Task<VersionMigrationAnchorFill> fill)
        {
            var answer = await fill.ConfigureAwait(false);
            await _afterFill().ConfigureAwait(false);
            return answer;
        }
    }

    /// <summary>SHM with FSM, SHR with BSR that reads FSM; the numbers of SHR are equal in both months; only SHR is approved.</summary>
    /// <param name="cells">Values of SHM.</param>
    /// <param name="formulas">The formula of FSM in both versions.</param>
    /// <param name="refused">What is expected.</param>
    /// <param name="bind">Binds the column of a methodology on SHM, and BSR reads that one instead of FSM.</param>
    private Task ReaderMoveAsync(
        SharedCell[] cells, (string Before, string After) formulas, bool refused, Func<EcrDbContext, SharedStructure, bool, int>? bind = null)
    {
        SharedStructure? reader = null;
        return SharedMoveAsync(
            cells, [],
            async (client, y, _) =>
            {
                await using (var db = y.Builder.CreateContext())
                {
                    var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == y.Doc.DocumentId).ConfigureAwait(false);
                    document.IncludeSheet(reader!.Sheet);
                    await db.SaveChangesAsync().ConfigureAwait(false);
                    foreach (var period in new[] { YearAnchor, November })
                    {
                        await PutSharedAsync(db, y.Doc.DocumentId, reader, period, [new(period, ReaderRow, null, Calculated: 3m)]).ConfigureAwait(false);
                    }

                    db.ApprovalStates.Add(StateOf(y, reader.Sheet, November, approved: true));
                    await db.SaveChangesAsync().ConfigureAwait(false);
                }

                await (refused ? AssertRefusedAsync(client, y, $"{ReaderSheetCode}|{November}|Approved") : AssertAppliedAsync(client, y))
                    .ConfigureAwait(false);
            },
            formulas,
            methodologyColumn: bind is not null,
            extend: (db, s, target) =>
            {
                var read = bind?.Invoke(db, s, target) ?? s.Calculated!.Value;
                var added = AddReaderSheet(db, s.Sheet);
                if (target)
                {
                    AddDependency(db, s.Table, s.Table, s.Value);
                    AddDependency(db, added.Table, s.Table, read);
                }
                else
                {
                    reader = added;
                }
            });
    }

    private static SharedStructure AddReaderSheet(EcrDbContext db, int sameVersionAsSheet)
    {
        var versionId = db.SheetDefs.Where(s => s.Id == sameVersionAsSheet).Select(s => s.TemplateVersionId).Single();
        var sheet = new SheetDef(versionId, EcrCode.Create(ReaderSheetCode), Name("Reader"), 10);
        db.SheetDefs.Add(sheet);
        db.SaveChanges();
        var table = new TableDef(sheet.Id, EcrCode.Create("TSR"), Name("Reader"), 1, TableLayoutKind.Static, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        db.SaveChanges();
        var column = new ColumnDef(table.Id, EcrCode.Create("BSR"), Name("Reads another sheet"), 1, CellDataType.Formula);
        var row = new RowDef(table.Id, RowKey.Create(ReaderRow), 1, Name("Row"), RowKind.Item);
        db.ColumnDefs.Add(column);
        db.RowDefs.Add(row);
        db.SaveChanges();
        var formula = new FormulaDef(table.Id, FormulaScope.Column, "3", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        db.SaveChanges();
        return new SharedStructure(sheet.Id, table.Id, column.Id, column.Id, Month: null, row.Id);
    }

    /// <summary>The formula of <paramref name="tableDefId"/> reads the column in the same month.</summary>
    private static void AddDependency(EcrDbContext db, int tableDefId, int readTableDefId, int readColumnDefId)
    {
        var formula = db.FormulaDefs.Where(f => f.TableDefId == tableDefId).Select(f => f.Id).Single();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula, dependsOnKind: 0, readTableDefId, rowKey: null, readColumnDefId, filterJson: null, periodOffset: null, sortOrder: 1));
        SaveAsDraft(db, tableDefId);
    }

    /// <summary>Saves while the version of the table is a draft: what the formulas of a published version read is closed.</summary>
    private static void SaveAsDraft(EcrDbContext db, int tableDefId)
    {
        var version = db.TableDefs.Where(t => t.Id == tableDefId)
            .Join(db.SheetDefs, t => t.SheetDefId, s => s.Id, (_, s) => s.TemplateVersionId).Single();
        var status = (byte)db.TemplateVersions.Where(v => v.Id == version).Select(v => v.Status).Single();
        db.Database.ExecuteSql($"UPDATE cfg.TemplateVersion SET Status = 0 WHERE Id = {version}");
        db.SaveChanges();
        db.Database.ExecuteSql($"UPDATE cfg.TemplateVersion SET Status = {status} WHERE Id = {version}");
    }
}
