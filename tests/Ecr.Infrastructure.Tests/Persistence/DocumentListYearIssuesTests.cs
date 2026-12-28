// tests/Ecr.Infrastructure.Tests/Persistence/DocumentListYearIssuesTests.cs
using System.Data.Common;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-doc-list-year-issue-counts: the number of issues in a document list row is the number the Issues panel shows for the whole
/// document, the number of a year is the sum of its months, and the counter «With issues» counts the documents whose row shows more
/// than zero. The rules are the rules of the panel (<c>documentIssuesModel.ts</c>).
/// </summary>
/// <remarks>
/// Before the change the year list had no number at all (<c>null</c>), and a month had only the errors of the saved check, among them a
/// gate that had passed long ago. Each document, template and period is made in the test, in both layouts.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "fx-doc-list-year-issue-counts")]
public sealed partial class DocumentListYearIssuesTests(SqlServerFixture sql, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Cap = "CAP";
    private const string EmptyRequiredCell = "ECR-CELL-0422";
    private const string FormulaErrorFinding = "FORMULA-ERROR";

    /// <summary>A row key with everything that JSON writes differently.</summary>
    private const string OddRow = "R 3/a\\b \"c\" <d> \u0416\u04D9";

    private static readonly DateTime T0 = new(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(202603, false)]
    [InlineData(202711, true)]
    public async Task Year_is_the_sum_of_its_months_and_counts_what_the_panel_counts(int first, bool yearLayout)
    {
        var f = await ArrangeAsync(first, yearLayout);
        var second = first + 1;
        await f.Builder.AddPeriodAsync(f.Document, new PeriodKey(second));
        await using var db = f.Builder.CreateContext();

        // First month: an older check does not count; of the latest one 2 errors and 1 warning do. The formula error is counted
        // from its own table, the passed gate and the note «the check is out of date» are not issues.
        Check(db, f, first, T0.AddHours(-1), [.. Enumerable.Range(1, 5).Select(i => Finding(f, Cap, $"OLD{i}"))]);
        Check(db, f, first, T0,
        [
            Finding(f, Cap, "R1"), Finding(f, Cap, "R2"), Finding(f, Cap, "R3", ValidationSeverity.Warning),
            Finding(f, FormulaErrorFinding, "F1"),
            Gate(SourceCascadePendingCheck.OwnRecalculationMessageKey),
            new(ValidationSeverity.Info, "ISSUES-OUTDATED", "out of date", 0, null, null, false, MessageKey: "issues.validationOutdated"),
        ]);
        var root = Error(f, first, "F1", 11);
        db.FormulaErrors.AddRange(
            root,
            Waiting(f, first, "F1", 12, (first, "F1", 11)),
            Waiting(f, first, "F1", 13, (first - 1, "F9", 11)),
            Waiting(f, first, "F1", 14, (first - 1, "F9", 11)));

        // Second month: checked and clean, but the methodologies did not calculate some rows.
        Check(db, f, second, T0, []);
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        db.CalculationIssues.AddRange(
            Issue(f, second, run, "R1", CalculationIssue.MissingInputsKind),
            Issue(f, second, run, "R1", CalculationIssue.MissingInputsKind, methodology: false),
            Issue(f, second, run, "R2", CalculationIssue.MissingInputsKind),
            Issue(f, second, run, "R3", CalculationIssue.CategoryRuleRejectedKind),
            Issue(f, second, run, "R4", CalculationIssue.StepErrorKind),
            Issue(f, second, run, "R5", CalculationIssue.RowInactiveKind),
            Issue(f, first, run, "F1", CalculationIssue.StepErrorKind));
        await db.SaveChangesAsync();

        Assert.Equal((4, 1), await RowAsync(f, new PeriodKeyFilter(first)));
        Assert.Equal((1, 3), await RowAsync(f, new PeriodKeyFilter(second)));
        Assert.Equal((5, 4), await RowAsync(f, year: first / 100));
        Assert.Equal((1, 1, 1), (await SummaryAsync(f, first), await SummaryAsync(f, second), await YearSummaryAsync(f, first / 100)));
    }

    [Fact]
    public async Task Not_checked_is_not_known_clean_is_zero_and_a_passed_gate_is_not_an_issue()
    {
        var f = await ArrangeAsync(202605, yearLayout: false);
        await using var db = f.Builder.CreateContext();
        var clean = await AddDocumentAsync(db, f, "CLEAN");
        var gate = await AddDocumentAsync(db, f, "GATE");
        Check(db, f, f.Period, T0, [], clean);

        // A check saved while a recalculation was running, with the gate in its stored count.
        Check(db, f, f.Period, T0, [Gate(SourceCascadePendingCheck.OwnRecalculationMessageKey)], gate);
        await db.SaveChangesAsync();

        Assert.Null(await RowAsync(f, year: 2026));
        Assert.Equal((0, 0), await RowAsync(f, year: 2026, document: clean));
        Assert.Equal((0, 0), await RowAsync(f, year: 2026, document: gate));
        Assert.Equal((0, 0), await RowAsync(f, new PeriodKeyFilter(f.Period), document: gate));
        Assert.Equal((0, 0), (await SummaryAsync(f, f.Period), await YearSummaryAsync(f, 2026)));

        // Neither month nor year is asked for: not known.
        Assert.Null(await RowAsync(f, document: clean));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Submitting_a_sheet_takes_its_missing_inputs_off_and_returning_it_brings_them_back(bool yearLayout)
    {
        var f = await ArrangeAsync(202609, yearLayout);
        await using var db = f.Builder.CreateContext();
        Check(db, f, f.Period, T0, [Finding(f, Cap, "R9", ValidationSeverity.Warning)]);
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        db.CalculationIssues.Add(Issue(f, f.Period, run, "R1", CalculationIssue.MissingInputsKind));
        await db.SaveChangesAsync();
        Assert.Equal((0, 2), await RowAsync(f, year: 2026));

        var state = new ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, f.Period);
        state.Submit(1, T0);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();

        // The yearly layout also leaves out the findings of the submitted month; the monthly one shows them.
        Assert.Equal((0, yearLayout ? 0 : 1), await RowAsync(f, year: 2026));
        Assert.Equal(yearLayout ? 0 : 1, await YearSummaryAsync(f, 2026));

        state.Reject(1, "synthetic", T0);
        await db.SaveChangesAsync();
        Assert.Equal((0, 2), await RowAsync(f, year: 2026));
    }

    /// <summary>A value of the whole year that an approved month holds is one warning per column, also in a row with another problem.</summary>
    [Fact]
    public async Task Held_result_of_the_year_is_one_warning_per_column()
    {
        var f = await ArrangeAsync(202801, yearLayout: true);
        await using var db = f.Builder.CreateContext();
        Check(db, f, f.Period, T0, [Finding(f, EmptyRequiredCell, "R1")]);
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        db.CalculationIssues.AddRange(Held("R1", "Z1"), Held("R2", "Z1"), Held("R1", "Z2"));
        await db.SaveChangesAsync();

        Assert.Equal((1, 2), await RowAsync(f, year: 2028));

        CalculationIssue Held(string row, string column)
            => new(f.Document.DocumentId, f.Period, f.Document.TableDefId, null, row, 0, f.MethodologyId, run, T0,
                CalculationIssue.YearResultHeldKind, column, "001000000000", 1);
    }

    /// <summary>
    /// A wrong gas composition read by a month is one warning, as in the list of issues, whatever the number of the tables that read it, also in
    /// a row with another problem; the ones that are not named are one warning together.
    /// </summary>
    [Fact]
    public async Task Wrong_composition_is_one_warning_of_a_month_in_all_its_tables()
    {
        const string kind = "CompositionSum";
        var f = await ArrangeAsync(203005, yearLayout: false);
        await using var db = f.Builder.CreateContext();
        var second = new TableDef(
            f.Document.SheetDefId, EcrCode.Create("T_SECOND"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Second" }), 2,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(second);
        await db.SaveChangesAsync();
        Check(db, f, f.Period, T0, [Finding(f, EmptyRequiredCell, "R1")]);
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        db.CalculationIssues.AddRange(
            Read(f.Document.TableDefId, "R1", "11", "95"), Read(f.Document.TableDefId, "R2", "12", "0"), Read(f.Document.TableDefId, "R3", "*", null),
            Read(second.Id, "R1", "11", "95"), Read(second.Id, "R4", "*", null));
        await db.SaveChangesAsync();

        Assert.Equal((1, 3), await RowAsync(f, new PeriodKeyFilter(f.Period)));

        CalculationIssue Read(int table, string row, string composition, string? sum)
            => new(f.Document.DocumentId, f.Period, table, null, row, 1, f.MethodologyId, run, T0, kind, composition, sum, 1);
    }

    /// <summary>
    /// A row added after the approval of the first month has no result of the year: one warning per column, the same in the list of issues,
    /// the row of the document and the summary. A row older than the approval, another month and a returned month give none.
    /// </summary>
    [Fact]
    public async Task Row_added_after_the_approval_of_the_first_month_is_one_warning_per_column()
    {
        var f = await ArrangeAsync(202901, yearLayout: true);
        await using var db = f.Builder.CreateContext();
        Check(db, f, f.Period, T0, []);
        string[] codes = ["Z1", "Z2"];
        var columns = codes
            .Select(code => new ColumnDef(f.Document.TableDefId, EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), 90, CellDataType.Calculated))
            .ToArray();
        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        db.CalculationBindings.AddRange(columns.Select(c => new CalculationBinding(f.Document.TableDefId, c.Id, f.MethodologyId, c.Code, "{}")));
        // Without a version in effect in that month a reopening gives no number either, and nobody is asked.
        (await db.MethodologyVersions.SingleAsync(v => v.MethodologyId == f.MethodologyId))
            .Publish(publishedByUserId: 1, "synthetic", new DateOnly(2028, 1, 1), testsPassed: true, T0);
        var state = new ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, f.Period);
        state.Submit(1, T0);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        var (first, last) = (f.Document.RowIds.Min(), f.Document.RowIds.Max());
        await db.Database.ExecuteSqlAsync($"UPDATE doc.TableRow SET RowDefId = NULL WHERE PeriodKey = {f.Period} AND Id >= {first} AND Id <= {last}");

        await SetAsync(DocumentStatus.Approved, last);
        Assert.Empty(await ListedAsync());
        Assert.Equal((0, 0), await RowAsync(f, year: 2029));

        await SetAsync(DocumentStatus.Approved, last - 1);
        Assert.Equal([("Z1", "100000000000", 1), ("Z2", "100000000000", 1)], await ListedAsync());
        Assert.Equal((0, 2), await RowAsync(f, year: 2029));
        Assert.Equal((0, 2), await RowAsync(f, new PeriodKeyFilter(f.Period)));
        Assert.Equal(1, await YearSummaryAsync(f, 2029));

        await SetAsync(DocumentStatus.Submitted, null);
        Assert.Empty(await ListedAsync());
        Assert.Equal((0, 0), await RowAsync(f, year: 2029));

        async Task SetAsync(DocumentStatus status, long? mark)
            => Assert.Equal(1, await db.ApprovalStates.Where(a => a.Id == state.Id).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.Status, status).SetProperty(a => a.ApprovedRowMark, mark)));

        async Task<List<(string?, string?, int?)>> ListedAsync()
        {
            var store = new CalculationIssueStore(db, new TestClock(T0));
            var rows = await store.ListAsync(f.Document.DocumentId, f.Period, null, CancellationToken.None);
            var ofYear = await store.ListForPeriodsAsync(f.Document.DocumentId, [f.Period, f.Period + 1], null, CancellationToken.None);
            Assert.Equal(rows.Select(r => (r.Kind, r.RowKey, r.StepCode)), ofYear[f.Period].Select(r => (r.Kind, r.RowKey, r.StepCode)));
            Assert.Empty(ofYear[f.Period + 1]);
            return [.. rows.Select(r => (r.StepCode, r.ErrorCode, r.AffectedCount))];
        }
    }

    /// <summary>A rule of a table relation is saved as <c>REL-</c> and the code of the relation, which may be long.</summary>
    [Fact]
    public async Task Finding_with_a_long_rule_code_is_counted()
    {
        var f = await ArrangeAsync(202602, yearLayout: false);
        await using var db = f.Builder.CreateContext();
        Check(db, f, f.Period, T0, [Finding(f, "REL-" + new string('X', 100), "R1")]);
        await db.SaveChangesAsync();

        Assert.Equal((1, 0), await RowAsync(f, year: 2026));
        Assert.Equal(1, await YearSummaryAsync(f, 2026));
    }

    [Fact]
    public async Task Row_with_an_empty_required_cell_is_one_issue()
    {
        var f = await ArrangeAsync(202604, yearLayout: true);
        await using var db = f.Builder.CreateContext();
        Check(db, f, f.Period, T0, [Finding(f, EmptyRequiredCell, "R1")]);
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        db.CalculationIssues.AddRange(
            Issue(f, f.Period, run, "R1", CalculationIssue.NoMatchingRuleKind),
            Issue(f, f.Period, run, "R2", CalculationIssue.NoMatchingRuleKind));
        await db.SaveChangesAsync();

        Assert.Equal((1, 1), await RowAsync(f, year: 2026));
    }

    /// <summary>
    /// A check saved by the store carries its counts: the number is the same as from the findings, and the findings are not read — here
    /// their text is broken after the check is saved, so reading them would fail.
    /// </summary>
    [Theory]
    [InlineData(202601, false)]
    [InlineData(202712, true)]
    public async Task Number_of_a_saved_check_comes_from_its_counts_not_from_its_findings(int period, bool yearLayout)
    {
        var f = await ArrangeAsync(period, yearLayout);
        await using var db = f.Builder.CreateContext();
        List<ValidationMessage> findings =
        [
            Finding(f, Cap, "R1"), Finding(f, Cap, "R2", ValidationSeverity.Warning), Finding(f, FormulaErrorFinding, "F1"),
            Finding(f, EmptyRequiredCell, OddRow), Finding(f, "ECR-CALC-0437", "R4", ValidationSeverity.Warning),
            Gate(SourceCascadePendingCheck.OwnRecalculationMessageKey),
        ];
        var json = JsonSerializer.Serialize(findings);
        var store = new ValidationResultStore(db);
        await store.SaveAsync(
            new ValidationSummary(f.Document.DocumentId, period, T0, 4, 2, 0, json)
            {
                IssueCounts = CheckIssueCounts.Of(findings, new Dictionary<int, int> { [f.Document.TableDefId] = f.Document.SheetDefId }),
            },
            CancellationToken.None);
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        db.CalculationIssues.AddRange(
            Issue(f, period, run, OddRow, CalculationIssue.NoMatchingRuleKind),
            Issue(f, period, run, "R4", CalculationIssue.MissingInputsKind),
            Issue(f, period, run, "R5", CalculationIssue.MissingInputsKind));
        await db.SaveChangesAsync();

        // Readers of the check see its findings only.
        Assert.Equal(json, (await store.GetLatestAsync(f.Document.DocumentId, period, CancellationToken.None))!.MessagesJson);

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE wf.ValidationResult SET MessagesJson = LEFT(MessagesJson, LEN(MessagesJson) - 1) + N'!' WHERE DocumentId = {f.Document.DocumentId}");
        Assert.Equal((2, 3), await RowAsync(f, year: period / 100));

        // Submitted: missing inputs are gone in both layouts, in the yearly one every finding of the sheet. The odd row is then a problem of its
        // own there, because the finding that explained it is not shown.
        var state = new ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, period);
        state.Submit(1, T0);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        Assert.Equal(yearLayout ? (0, 1) : (2, 1), await RowAsync(f, year: period / 100));
    }

    /// <summary>
    /// F82: a number shared by the year is found by the check of each month, and it is one number: a month counts it, the year counts it once, also
    /// when a month is submitted. The same from the saved counts and from the findings.
    /// Mutations: add the shared ones of the months up - 6 errors; take them off and don't add them once - 2.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Number_shared_by_the_year_is_counted_once_in_the_year(bool withCounts)
    {
        const int first = 202601;
        const int second = 202602;
        var f = await ArrangeAsync(first, yearLayout: true);
        await f.Builder.AddPeriodAsync(f.Document, new PeriodKey(second));
        await using var db = f.Builder.CreateContext();
        var mark = new Dictionary<string, string> { ["sharedByYear"] = "1" };
        var store = new ValidationResultStore(db);
        foreach (var month in new[] { first, second })
        {
            List<ValidationMessage> findings =
            [
                Finding(f, Cap, $"OWN{month}"), Finding(f, UnitLimitIssues.RuleCode, "ALWAYS1") with { Params = mark },
                Finding(f, UnitLimitIssues.RuleCode, "ALWAYS2") with { Params = mark },
                Finding(f, UnitLimitIssues.RuleCode, "ALWAYS3", ValidationSeverity.Warning) with { Params = mark },
            ];
            var counts = CheckIssueCounts.Of(findings, new Dictionary<int, int> { [f.Document.TableDefId] = f.Document.SheetDefId });
            await store.SaveAsync(
                new ValidationSummary(f.Document.DocumentId, month, T0, 3, 1, 0, JsonSerializer.Serialize(findings)) { IssueCounts = withCounts ? counts : null },
                CancellationToken.None);
        }

        await db.SaveChangesAsync();
        Assert.Equal((3, 1), await RowAsync(f, new PeriodKeyFilter(first)));
        Assert.Equal((4, 1), await RowAsync(f, year: 2026));

        var state = new ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, first);
        state.Submit(1, T0);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        Assert.Equal((3, 1), await RowAsync(f, year: 2026));
    }

    /// <summary>
    /// The months of a year stand on two versions of the template after a move in the middle of it: the sheet has another id there, and the shared
    /// number is still one number. The first version calls it a warning and the second an error: the last check decides which one it is.
    /// The same from the saved counts and from the findings.
    /// </summary>
    /// <remarks>Mutations: add the numbers of a sheet up by its id - 2; take the most errors and the most warnings, each of its own month - 2.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "F03")]
    public async Task Number_shared_by_the_year_is_counted_once_when_the_months_have_two_versions(bool withCounts)
    {
        const int first = 202601;
        const int second = 202602;
        var f = await ArrangeAsync(first, yearLayout: true);
        await f.Builder.AddPeriodAsync(f.Document, new PeriodKey(second));
        await using var db = f.Builder.CreateContext();
        var next = await new TemplateVersionStore(db).CloneAsync(
            f.Document.TemplateVersionId, $"8.{Guid.NewGuid().GetHashCode() & 0xFFF}.0.1", 1, T0, CancellationToken.None);
        var nextTable = await (
            from t in db.TableDefs
            join s in db.SheetDefs on t.SheetDefId equals s.Id
            where s.TemplateVersionId == next && db.TableDefs.Any(o => o.Id == f.Document.TableDefId && o.Code == t.Code)
            select new { t.Id, t.SheetDefId }).SingleAsync();
        Assert.NotEqual(f.Document.SheetDefId, nextTable.SheetDefId);

        var store = new ValidationResultStore(db);
        foreach (var (month, table, sheet, severity, at, expected) in new[]
                 {
                     (first, f.Document.TableDefId, f.Document.SheetDefId, ValidationSeverity.Warning, T0, (0, 1)),
                     (second, nextTable.Id, nextTable.SheetDefId, ValidationSeverity.Error, T0.AddHours(1), (1, 0)),
                     (first, f.Document.TableDefId, f.Document.SheetDefId, ValidationSeverity.Warning, T0.AddHours(2), (0, 1)),
                 })
        {
            List<ValidationMessage> findings =
            [
                Finding(f, UnitLimitIssues.RuleCode, "ALWAYS", severity) with
                {
                    TableDefId = table,
                    Params = new Dictionary<string, string>
                    {
                        [UnitLimitIssues.SharedParameter] = sheet.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    },
                },
            ];
            var counts = CheckIssueCounts.Of(findings, new Dictionary<int, int> { [table] = sheet });
            await store.SaveAsync(
                new ValidationSummary(f.Document.DocumentId, month, at, 1, 0, 0, JsonSerializer.Serialize(findings)) { IssueCounts = withCounts ? counts : null },
                CancellationToken.None);
            await db.SaveChangesAsync();
            Assert.Equal(expected, await RowAsync(f, new PeriodKeyFilter(month)));
            Assert.Equal(expected, await RowAsync(f, year: 2026));
        }
    }

    /// <summary>
    /// F12: the line "and 37 more numbers are not listed" is 37 issues of the list, from the saved counts and from the findings alike.
    /// Another finding with a word in its "count" is one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Numbers_that_the_check_does_not_list_are_counted(bool withCounts)
    {
        const int period = 202601;
        var f = await ArrangeAsync(period, yearLayout: false);
        await using var db = f.Builder.CreateContext();
        List<ValidationMessage> findings =
        [
            Finding(f, UnitLimitIssues.RuleCode, "R1"),
            Finding(f, Cap, "R2", ValidationSeverity.Warning) with { Params = new Dictionary<string, string> { ["count"] = "many" } },
            Finding(f, UnitLimitIssues.RuleCode, "R3") with
            {
                RowKey = null, ColumnCode = null, MessageKey = ValidationMessageTemplates.UnitMore,
                Params = new Dictionary<string, string> { ["count"] = "37" },
            },
        ];
        var counts = CheckIssueCounts.Of(findings, new Dictionary<int, int> { [f.Document.TableDefId] = f.Document.SheetDefId });
        await new ValidationResultStore(db).SaveAsync(
            new ValidationSummary(f.Document.DocumentId, period, T0, 2, 1, 0, JsonSerializer.Serialize(findings)) { IssueCounts = withCounts ? counts : null },
            CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.Equal((38, 1), await RowAsync(f, new PeriodKeyFilter(period)));
        Assert.Equal((38, 1), await RowAsync(f, year: 2026));
    }

    [Fact]
    public async Task Excluded_sheet_brings_no_issues()
    {
        var f = await ArrangeAsync(202608, yearLayout: false);
        await using var db = f.Builder.CreateContext();
        Check(db, f, f.Period, T0, [Finding(f, Cap, "R1")]);
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        db.CalculationIssues.Add(Issue(f, f.Period, run, "R2", CalculationIssue.NoMatchingRuleKind));
        db.FormulaErrors.Add(Error(f, f.Period, "F1", 11));
        await db.SaveChangesAsync();
        Assert.Equal((2, 1), await RowAsync(f, year: 2026));

        await db.DocumentSheets.Where(s => s.DocumentId == f.Document.DocumentId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsIncluded, false));

        Assert.Equal((0, 0), await RowAsync(f, year: 2026));
        Assert.Equal(0, await YearSummaryAsync(f, 2026));
    }

    /// <summary>fx-approved-month-mark: a warning for each cell - also next to a cell that waits for the same source, and to an error in that source.</summary>
    [Theory]
    [InlineData(FormulaError.ApprovedCode)]
    [InlineData(FormulaError.NotCalculatedCode)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task Marks_of_an_approved_month_are_warnings_one_for_each_cell(string code)
    {
        var f = await ArrangeAsync(202603, yearLayout: false);
        await using var db = f.Builder.CreateContext();
        db.FormulaErrors.AddRange(
            Mark(f, code, 21, (f.Period, "F1", 11)), Mark(f, code, 22, (f.Period - 1, "F9", 11)), Mark(f, code, 23, (f.Period - 1, "F9", 11)),
            Error(f, f.Period, "F1", 11), Waiting(f, f.Period, "F1", 24, (f.Period - 1, "F9", 11)));
        await db.SaveChangesAsync();

        Assert.Equal((2, 3), await RowAsync(f, year: 2026));
        Assert.Equal(1, await YearSummaryAsync(f, 2026));
    }

    [Fact]
    public async Task Number_follows_the_next_check_and_the_next_recalculation()
    {
        var f = await ArrangeAsync(202610, yearLayout: true);
        await using var db = f.Builder.CreateContext();
        Check(db, f, f.Period, T0, [Finding(f, Cap, "R1"), Finding(f, Cap, "R2")]);
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var table = f.Document.TableInstanceId;
        var issues = new CalculationIssueStore(db, new TestClock(T0));
        await issues.ReplaceAsync(
            run, [table], [new CalculationIssueInput(table, 3, "R3", f.MethodologyId, ICalculationIssueStore.MissingInputs)],
            CancellationToken.None);
        await db.SaveChangesAsync();
        Assert.Equal((2, 1), await RowAsync(f, year: 2026));

        // The quiet check after an edit saves a new result; the recalculation replaces the problems of the table.
        Check(db, f, f.Period, T0.AddMinutes(1), [Finding(f, Cap, "R2")]);
        await db.SaveChangesAsync();
        Assert.Equal((1, 1), await RowAsync(f, year: 2026));

        await issues.ReplaceAsync(run, [table], [], CancellationToken.None);
        await db.SaveChangesAsync();
        Assert.Equal((1, 0), await RowAsync(f, year: 2026));
    }

    /// <summary>AC-P: 100 documents with issues cost as many commands as one, for the page and for the counters, month and year.</summary>
    [Fact]
    public async Task Commands_do_not_depend_on_the_number_of_documents()
    {
        var f = await ArrangeAsync(202606, yearLayout: false);
        await using var db = f.Builder.CreateContext();
        Check(db, f, f.Period, T0, [Finding(f, Cap, "R1")]);
        await db.SaveChangesAsync();
        var one = await CommandsAsync(f, documents: 1);

        var documents = Enumerable.Range(0, 99)
            .Select(i => new Document(f.Document.ProjectId, $"MANY{i:D2}{f.Document.DocumentId}", 1, T0)).ToList();
        db.Documents.AddRange(documents);
        await db.SaveChangesAsync();
        foreach (var document in documents)
        {
            Check(db, f, f.Period, T0, [Finding(f, Cap, "R1")], document.Id);
            db.FormulaErrors.Add(Error(f, f.Period, "F1", 1000 + (int)(document.Id % 1_000_000), document.Id));
        }

        await db.SaveChangesAsync();
        var hundred = await CommandsAsync(f, documents: 100);

        Assert.True(one == hundred, $"1 document: {one}; 100 documents: {hundred}");
    }

    /// <summary>
    /// Late rows: a page of 200 documents costs as many commands as one of 10, and no more pages of the database for each document; a row
    /// the methodology leaves out is not counted.
    /// </summary>
    [Fact]
    public async Task Price_of_the_late_rows_grows_with_the_documents_only()
    {
        const int PerDocument = 5;
        var f = await ArrangeAsync(203001, yearLayout: true);
        await using var db = f.Builder.CreateContext();
        var columns = Enumerable.Range(1, 3)
            .Select(i => new ColumnDef(
                f.Document.TableDefId, EcrCode.Create($"Z{i}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Z" }), 90 + i, CellDataType.Calculated))
            .ToArray();
        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        db.CalculationBindings.AddRange(columns.Select(c => new CalculationBinding(f.Document.TableDefId, c.Id, f.MethodologyId, c.Code, "{}")));
        var documents = Enumerable.Range(0, 200).Select(i => new Document(f.Document.ProjectId, $"LATE{i:D3}{f.Document.DocumentId}", 1, T0)).ToList();
        db.Documents.AddRange(documents);
        await db.SaveChangesAsync();
        foreach (var id in documents.Select(d => d.Id))
        {
            var month = new PeriodKey(f.Period);
            db.TableInstances.Add(new TableInstance(month, id * 1000, id, f.Document.TableDefId, T0));
            db.TableRows.AddRange(Enumerable.Range(1, PerDocument).Select(r => new TableRow(month, (id * 1000) + r, id * 1000, RowKey.Create($"R{r}"), r, T0)));
            var state = new ApprovalState(id, f.Document.SheetDefId, f.Period);
            state.Submit(1, T0);
            db.ApprovalStates.Add(state);
        }

        await db.SaveChangesAsync();
        await SetApprovedAsync(long.MaxValue);
        var without = await MeasureAsync(200);
        await SetApprovedAsync(0L);

        // The rule of a methodology is that of its version in force at the end of the month.
        (await db.MethodologyVersions.SingleAsync(v => v.MethodologyId == f.MethodologyId))
            .Publish(publishedByUserId: 1, "synthetic", new DateOnly(2029, 1, 1), testsPassed: true, T0);
        await db.SaveChangesAsync();

        var few = await MeasureAsync(10);
        var many = await MeasureAsync(200);

        var withoutRule = await MeasureAsync(200, new NoRule());
        var report = $"10 documents: {few}; 200 documents: {many}, approved without late rows {without}, with late rows and no rule {withoutRule}";
        output.WriteLine(report);
        Assert.True(few.Commands == many.Commands && many.Pages / 200.0 <= few.Pages / 10.0, report);

        // Everybody opens the list. Measured on two servers with 3 columns and 5 late rows in every document: 59,138 and 70,981 pages with
        // a rule, 33,299 and 39,015 without one. When the late rows were looked for twice it was 79,711 and 54,370 on the first of them.
        // Approved documents without late rows cost one command. To ask whether an input of their year results changed since costs about
        // 10 pages for each of them (F21): 10,218 without the question and 12,184 with it.
        Assert.True(many.Pages <= 80_000 && withoutRule.Pages <= 45_000 && without is { Commands: 1, Pages: <= 15_000 }, report);

        Task SetApprovedAsync(long mark)
            => db.ApprovalStates.Where(a => a.PeriodKey == f.Period && a.SheetDefId == f.Document.SheetDefId).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.Status, DocumentStatus.Approved).SetProperty(a => a.ApprovedRowMark, mark));

        async Task<(int Commands, long Pages)> MeasureAsync(int count, IRowExclusion? other = null)
        {
            var counter = new CommandCounter();
            await using var read = sql.CreateContext(counter);
            await read.Database.OpenConnectionAsync();
            var ids = documents.Take(count).Select(d => d.Id).ToList();
            var months = IssueMonths.Year(f.Period / 100);
            _ = await DocumentIssueCounts.OfDocumentsAsync(read, other ?? new NoRows(columns[0].Id), null, ids, months, CancellationToken.None);
            var before = await PagesAsync(read);
            counter.Count = 0;
            var counts = await DocumentIssueCounts.OfDocumentsAsync(read, other ?? new NoRows(columns[0].Id), null, ids, months, CancellationToken.None);
            var commands = counter.Count;
            Assert.All(ids, id => Assert.Equal(other is null ? 0 : 3, counts.GetValueOrDefault(id).Warnings));
            return (commands, await PagesAsync(read) - before);
        }
    }

    /// <summary>
    /// F50: a change before the approval is named by what the approval recorded. Runs have no index by document: asking them cost up to
    /// 882,268 pages here, depending on the plan. The price doesn't follow how many runs the other documents of the project had.
    /// </summary>
    [Fact]
    public async Task Price_of_an_old_year_result_does_not_grow_with_the_runs_of_other_documents()
    {
        const int Count = 200;
        const int Runs = 2000;
        var f = await ArrangeAsync(203001, yearLayout: true);
        await f.Builder.AddPeriodAsync(f.Document, new PeriodKey(f.Period + 1));
        await using var db = f.Builder.CreateContext();
        var column = new ColumnDef(
            f.Document.TableDefId, EcrCode.Create("Z1"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Z" }), 91, CellDataType.Calculated);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        db.CalculationBindings.Add(new CalculationBinding(f.Document.TableDefId, column.Id, f.MethodologyId, column.Code, "{}"));
        var documents = Enumerable.Range(0, Count + 1).Select(i => new Document(f.Document.ProjectId, $"OLD{i:D3}{f.Document.DocumentId}", 1, T0)).ToList();
        db.Documents.AddRange(documents);
        await db.SaveChangesAsync();
        var other = documents[Count].Id;
        foreach (var id in documents.Take(Count).Select(d => d.Id))
        {
            var month = new PeriodKey(f.Period);
            db.TableInstances.Add(new TableInstance(month, id * 1000, id, f.Document.TableDefId, T0));
            db.TableRows.Add(new TableRow(month, (id * 1000) + 1, id * 1000, RowKey.Create("R1"), 1, T0));
            var state = new ApprovalState(id, f.Document.SheetDefId, f.Period);
            state.Submit(1, T0);
            db.ApprovalStates.Add(state);
        }

        await db.SaveChangesAsync();
        await db.ApprovalStates.Where(a => a.PeriodKey == f.Period && a.SheetDefId == f.Document.SheetDefId).ExecuteUpdateAsync(u => u
            .SetProperty(a => a.Status, DocumentStatus.Approved).SetProperty(a => a.ApprovedAt, T0.AddHours(6)).SetProperty(a => a.ApprovedRowMark, long.MaxValue));

        var record = OutOfDateRecord.Write(new OutOfDateFacts("hash", OutOfDateFacts.NotCalculatedAgain, T0, [], [], [], 0));

        // Calculated at T0, changed an hour later, approved at T0 + 6 hours, and the run after that took the number over.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, StartedAt, FinishedAt, Status, InputsAsOfUtc, RegistryAsOfUtc)
            SELECT ProjectId, {f.Period}, Id, {T0.AddHours(7)}, {T0.AddHours(8)}, N'Current', {T0}, {T0} FROM doc.Document
             WHERE ProjectId = {f.Document.ProjectId} AND Id >= {documents[0].Id} AND Id < {other};
            INSERT INTO wf.ApprovalEvent (DocumentId, SheetDefId, PeriodKey, FromStatus, ToStatus, Action, ByUserId, At, Reason)
            SELECT Id, {f.Document.SheetDefId}, {f.Period}, {(byte)DocumentStatus.Submitted}, {(byte)DocumentStatus.Approved}, {(byte)ApprovalAction.Approve}, 1,
                   {T0.AddHours(6)}, {record} FROM doc.Document
             WHERE ProjectId = {f.Document.ProjectId} AND Id >= {documents[0].Id} AND Id < {other};
            INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
            SELECT {T0.AddHours(1)}, d.Id, m.PeriodKey, d.Id * 1000, {f.Document.TableDefId}, 1, N'R1', m.Action, 1, m.Origin
              FROM doc.Document d
             CROSS JOIN (VALUES ({f.Period}, 1, {CellChangeOrigins.ReadByOtherMonth}), ({f.Period + 1}, 2, N'UserEdit')) m (PeriodKey, Action, Origin)
             WHERE d.ProjectId = {f.Document.ProjectId} AND d.Id >= {documents[0].Id} AND d.Id < {other};
            """);
        var alone = await MeasureAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, StartedAt, FinishedAt, Status, RegistryAsOfUtc)
            SELECT TOP ({Runs}) {f.Document.ProjectId}, {f.Period}, {other}, DATEADD(second, ROW_NUMBER() OVER (ORDER BY (SELECT 1)), {T0.AddHours(1)}),
                   DATEADD(second, 1 + ROW_NUMBER() OVER (ORDER BY (SELECT 1)), {T0.AddHours(1)}), N'Superseded', {T0}
              FROM sys.all_objects a CROSS JOIN sys.all_objects b;
            """);
        var busy = await MeasureAsync();

        // The other sheets of the month were approved later, 20 sheets five times each: their events lie in the same range of the index.
        var otherSheet = new SheetDef(f.Document.TemplateVersionId, EcrCode.Create("OTHERS"), new LocalizedText(new Dictionary<string, string> { ["en"] = "O" }), 90);
        db.SheetDefs.Add(otherSheet);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO wf.ApprovalEvent (DocumentId, SheetDefId, PeriodKey, FromStatus, ToStatus, Action, ByUserId, At)
            SELECT d.Id, {otherSheet.Id}, {f.Period}, {(byte)DocumentStatus.Submitted}, {(byte)DocumentStatus.Approved}, {(byte)ApprovalAction.Approve}, 1,
                   DATEADD(minute, n.i, {T0.AddHours(6)})
              FROM doc.Document d CROSS JOIN (SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i FROM sys.all_objects) n
             WHERE d.ProjectId = {f.Document.ProjectId} AND d.Id >= {documents[0].Id} AND d.Id < {other};
            """);
        var (approvals, few) = (await MeasureAsync(), await MeasureAsync(10));

        var report = $"{Count} documents: {alone} pages, with {Runs} runs of another document {busy}, with 100 later approvals of other sheets {approvals}; 10 documents {few}";
        output.WriteLine(report);
        Assert.True(busy <= alone * 2 && approvals <= alone * 1.2 && approvals / (double)Count <= few / 10.0, report);

        async Task<long> MeasureAsync(int count = Count)
        {
            await using var read = sql.CreateContext();
            await read.Database.OpenConnectionAsync();
            var ids = documents.Take(count).Select(d => d.Id).ToList();
            var counts = await DocumentIssueCounts.OfDocumentsAsync(read, new NoRule(), null, ids, IssueMonths.Year(f.Period / 100), CancellationToken.None);
            Assert.All(ids, id => Assert.Equal(1, counts.GetValueOrDefault(id).Warnings));
            var before = await PagesAsync(read);
            _ = await DocumentIssueCounts.OfDocumentsAsync(read, new NoRule(), null, ids, IssueMonths.Year(f.Period / 100), CancellationToken.None);
            return await PagesAsync(read) - before;
        }
    }

    private static Task<long> PagesAsync(EcrDbContext read)
        => read.Database.SqlQueryRaw<long>("SELECT logical_reads AS [Value] FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

    private sealed class NoRule : IRowExclusion
    {
        public Task<IReadOnlyDictionary<int, RowExclusionRule>> ForVersionsAsync(
            int templateVersionId, int tableDefId, IReadOnlyCollection<RowExclusionVersion> versions, CancellationToken ct)
            => Task.FromResult<IReadOnlyDictionary<int, RowExclusionRule>>(versions.ToDictionary(v => v.MethodologyVersionId, _ => RowExclusionRule.None));
    }

    /// <summary>A methodology that leaves out every row, whatever the column says.</summary>
    private sealed class NoRows(int statusColumnId) : IRowExclusion
    {
        public Task<IReadOnlyDictionary<int, RowExclusionRule>> ForVersionsAsync(
            int templateVersionId, int tableDefId, IReadOnlyCollection<RowExclusionVersion> versions, CancellationToken ct)
            => Task.FromResult<IReadOnlyDictionary<int, RowExclusionRule>>(
                versions.ToDictionary(v => v.MethodologyVersionId, _ => (RowExclusionRule)new Rule(statusColumnId)));

        private sealed class Rule(int column) : RowExclusionRule
        {
            public override bool HasActivity => true;

            public override IReadOnlyList<int> ColumnIds => [column];

            public override RowExclusionOutcome Classify(Func<int, string?> valueOf) => RowExclusionOutcome.ExcludedEmpty;
        }
    }

    private async Task<string> CommandsAsync(PurgeStand f, int documents)
    {
        var counter = new CommandCounter();
        await using var db = sql.CreateContext(counter);
        var store = new DocumentStore(db);
        var summary = new DocumentListSummaryStore(db);
        int[] projects = [f.Document.ProjectId];
        var costs = new List<int>();

        async Task MeasureAsync(Func<Task> read)
        {
            counter.Count = 0;
            await read();
            costs.Add(counter.Count);
        }

        async Task PageAsync(int? period, int? year)
        {
            var page = await store.ListAsync(
                null, new PeriodKeyFilter(period), new DocumentListFilter(null, null, Year: year), new CursorRequest(200), projects,
                CancellationToken.None);
            Assert.Equal(documents, page.Items.Count(i => i.ErrorCount > 0));
        }

        await MeasureAsync(() => PageAsync(f.Period, null));
        await MeasureAsync(() => PageAsync(null, f.Period / 100));
        await MeasureAsync(async () => Assert.Equal(documents, await SummaryAsync(f, f.Period, summary)));
        await MeasureAsync(async () => Assert.Equal(documents, await YearSummaryAsync(f, f.Period / 100, summary)));
        return string.Join(", ", costs);
    }

    private async Task<PurgeStand> ArrangeAsync(int period, bool yearLayout)
    {
        var f = await PurgeKit.ArrangeAsync(sql, period);
        await using var db = f.Builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(f.Document.DocumentId, f.Document.SheetDefId));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.TemplateVersion SET Layout = {(yearLayout ? 1 : 0)} WHERE Id = {f.Document.TemplateVersionId}");
        return f;
    }

    private static async Task<long> AddDocumentAsync(EcrDbContext db, PurgeStand f, string key)
    {
        var document = new Document(f.Document.ProjectId, key + f.Document.DocumentId, 1, T0);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        return document.Id;
    }

    /// <summary>A saved check whose counts are the number of its findings, as the oldest saved checks have them.</summary>
    private static void Check(
        EcrDbContext db, PurgeStand f, int period, DateTime at, IReadOnlyList<ValidationMessage> findings, long? document = null)
        => db.ValidationResults.Add(new ValidationResult(
            document ?? f.Document.DocumentId, period, at,
            findings.Count(m => m.Severity == ValidationSeverity.Error),
            findings.Count(m => m.Severity == ValidationSeverity.Warning),
            findings.Count(m => m.Severity == ValidationSeverity.Info),
            JsonSerializer.Serialize(findings)));

    private static ValidationMessage Finding(
        PurgeStand f, string rule, string row, ValidationSeverity severity = ValidationSeverity.Error)
        => new(severity, rule, "synthetic", f.Document.TableDefId, row, "C1", false);

    private static ValidationMessage Gate(string key)
        => new(ValidationSeverity.Error, "ECR-SUB-4221", "synthetic", 0, null, null, false, MessageKey: key);

    private static CalculationIssue Issue(PurgeStand f, int period, long run, string row, string kind, bool methodology = true)
        => new(f.Document.DocumentId, period, f.Document.TableDefId, null, row, 1, methodology ? f.MethodologyId : null, run, T0, kind);

    private static FormulaError Error(PurgeStand f, int period, string row, int column, long? document = null)
        => new(document ?? f.Document.DocumentId, period, f.Document.TableInstanceId, f.Document.TableDefId, null, f.Document.RowIds[0], row,
            column, 1, FormulaError.ErrorKind, "#DIV/0", null, null, null, null, null, T0);

    private static FormulaError Waiting(PurgeStand f, int period, string row, int column, (int Period, string Row, int Column) source)
        => new(f.Document.DocumentId, period, f.Document.TableInstanceId, f.Document.TableDefId, null, f.Document.RowIds[0], row,
            column, 1, FormulaError.BlockedKind, "#DIV/0", null, source.Period, f.Document.TableDefId, source.Row, source.Column, T0);

    private static FormulaError Mark(PurgeStand f, string code, int column, (int Period, string Row, int Column) source)
        => new(f.Document.DocumentId, f.Period, f.Document.TableInstanceId, f.Document.TableDefId, null, f.Document.RowIds[0], "F1",
            column, 1, FormulaError.BlockedKind, code, null, source.Period, f.Document.TableDefId, source.Row, source.Column, T0);

    private async Task<(int Errors, int Warnings)?> RowAsync(
        PurgeStand f, PeriodKeyFilter period = default, int? year = null, long? document = null)
    {
        await using var db = sql.CreateContext();
        var page = await new DocumentStore(db).ListAsync(
            f.Document.ProjectId, period, new DocumentListFilter(null, null, Year: year), new CursorRequest(200),
            [f.Document.ProjectId], CancellationToken.None);
        var row = page.Items.Single(i => i.Id == (document ?? f.Document.DocumentId));
        Assert.Equal(row.ErrorCount is null, row.WarningCount is null);
        return row.ErrorCount is { } errors ? (errors, row.WarningCount!.Value) : null;
    }

    private async Task<int> SummaryAsync(PurgeStand f, int period, DocumentListSummaryStore? store = null)
    {
        await using var db = sql.CreateContext();
        return (await (store ?? new DocumentListSummaryStore(db)).SummarizeAsync(
            f.Document.ProjectId, period, [f.Document.ProjectId], restrictions: null, currentUserId: null, CancellationToken.None)).WithIssues;
    }

    private async Task<int> YearSummaryAsync(PurgeStand f, int year, DocumentListSummaryStore? store = null)
    {
        await using var db = sql.CreateContext();
        return (await (store ?? new DocumentListSummaryStore(db)).SummarizeYearAsync(
            f.Document.ProjectId, year, [f.Document.ProjectId], restrictions: null, currentUserId: null, CancellationToken.None)).WithIssues;
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
