// tests/Ecr.Infrastructure.Tests/Persistence/SharedReadChangesReaderTests.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>What the shared numbers of a year read that changed since the approval (F61).</summary>
/// <remarks>
/// Mutations: compare the newest record only, drop the filter of a calculation problem, the sheet copy, the deleted rows, the archive or the
/// ids of an earlier version from <see cref="SharedReadChangesReader"/> - red.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-shared-read-changes")]
public sealed partial class SharedReadChangesReaderTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Period = 202601;
    private const string CellRecord =
        " (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin) "
        + "VALUES (@at, @period, @document, @row, @key, @column, @was, @now, 1, @origin)";

    // Between two milliseconds, as a clock gives it: the journal keeps the millisecond before it.
    private static readonly DateTime Approved = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc).AddTicks(4_567);
    private readonly TestDocumentBuilder _builder = new(sql.ConnectionString);

    [Fact]
    public async Task Without_a_change_nothing_is_named()
    {
        var doc = await _builder.BuildAsync(Period);
        await CellAsync(doc, 0, 1, "1", "2", minutes: -5);

        var found = await FindAsync(doc);

        Assert.False(found.Unknown);
        Assert.Empty(found.Cells);
        Assert.Empty(found.Formulas);
    }

    /// <summary>The first record after the approval has the approved value, the last one the present value.</summary>
    [Theory]
    [InlineData("5", "7", "9", true)]
    [InlineData("5", "7", "5", false)]
    [InlineData("0.5", "7", "0.50", false)]
    [InlineData(null, "7", null, false)]
    [InlineData(null, "7", "8", true)]
    [InlineData("8", "7", null, true)]
    public async Task A_number_counts_when_it_is_not_the_approved_one(string? approved, string between, string? now, bool changed)
    {
        var doc = await _builder.BuildAsync(Period);
        await CellAsync(doc, 0, 1, "1", approved, minutes: -5);
        await CellAsync(doc, 0, 1, approved, between, minutes: 1);
        await CellAsync(doc, 0, 1, between, now, minutes: 2);

        var found = await FindAsync(doc);

        Assert.False(found.Unknown);
        Assert.Equal(changed ? [(RowKeyOf(doc, 0), doc.ColumnDefIds[1])] : [], found.Cells);
    }

    [Fact]
    public async Task A_text_is_compared_letter_by_letter()
    {
        var doc = await _builder.BuildAsync(Period);
        await CellAsync(doc, 0, 0, "0.5", "0.50", minutes: 1);
        await CellAsync(doc, 1, 0, "north", "North", minutes: 1);

        var found = await FindAsync(doc);

        Assert.Equal(
            [(RowKeyOf(doc, 0), doc.ColumnDefIds[0]), (RowKeyOf(doc, 1), doc.ColumnDefIds[0])],
            found.Cells.OrderBy(c => c.RowKey, StringComparer.Ordinal));
    }

    /// <summary>A calculated value is read like a typed one; a calculation problem is not a value.</summary>
    [Fact]
    public async Task A_calculated_number_counts_and_a_calculation_problem_does_not()
    {
        var doc = await _builder.BuildAsync(Period);
        await CellAsync(doc, 0, 1, "5", "6", minutes: 1, CellChangeOrigins.Recalculation);
        await CellAsync(doc, 1, 1, null, "division by zero", minutes: 1, CellChangeOrigins.CalcError);
        await CellAsync(doc, 1, 1, "division by zero", "x", minutes: 2, CellChangeOrigins.CalcErrorResolved);

        Assert.Equal([(RowKeyOf(doc, 0), doc.ColumnDefIds[1])], (await FindAsync(doc, columns: [], calculated: [doc.ColumnDefIds[1]])).Cells);
    }

    /// <summary>A person typed over a total: the total the calculation writes there itself says nothing.</summary>
    [Fact]
    public async Task In_a_typed_column_only_what_was_entered_counts()
    {
        var doc = await _builder.BuildAsync(Period);
        await CellAsync(doc, 0, 1, "5", "6", minutes: 1, CellChangeOrigins.Recalculation);
        await CellAsync(doc, 1, 1, "5", "6", minutes: 1);
        await CellAsync(doc, 2, 2, "5", "6", minutes: 1, CellChangeOrigins.Recalculation);

        var found = await FindAsync(doc, columns: [doc.ColumnDefIds[1]], calculated: [doc.ColumnDefIds[2]]);

        Assert.Equal(
            [(RowKeyOf(doc, 1), doc.ColumnDefIds[1]), (RowKeyOf(doc, 2), doc.ColumnDefIds[2])], found.Cells.OrderBy(c => c.ColumnDefId));
    }

    [Fact]
    public async Task Another_column_month_or_document_is_not_named()
    {
        var doc = await _builder.BuildAsync(Period);
        var other = await _builder.BuildAsync(Period);
        await CellAsync(doc, 0, 2, "5", "6", minutes: 1);
        await CellAsync(doc, 0, 1, "5", "6", minutes: 1, period: Period + 1);
        await CellAsync(other, 0, 1, "5", "6", minutes: 1);

        var found = await FindAsync(doc, columns: [doc.ColumnDefIds[1]]);

        Assert.False(found.Unknown);
        Assert.Empty(found.Cells);
    }

    /// <summary>A copy of the sheet has its own approval; its rows can have the same keys.</summary>
    [Fact]
    public async Task A_change_in_a_copy_of_the_sheet_is_not_named()
    {
        var doc = await _builder.BuildAsync(Period);
        await CellAsync(doc, 0, 1, "5", "6", minutes: 1);
        await RowAsync(doc, 1, RowChangeAction.Deleted, minutes: 1);
        await using (var db = _builder.CreateContext())
        {
            var original = new DocumentSheet(doc.DocumentId, doc.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync();
            await db.TableInstances.Where(i => i.PeriodKeyValue == Period && i.Id == doc.TableInstanceId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.SheetCopyId, (long?)copy.Id));
        }

        var found = await FindAsync(doc);

        Assert.False(found.Unknown);
        Assert.Empty(found.Cells);
    }

    /// <summary>A sum over the rows is another one without the row, and the journal of values has no record of it.</summary>
    [Fact]
    public async Task A_deleted_row_changes_every_asked_column_of_its_table()
    {
        var doc = await _builder.BuildAsync(Period);
        var other = await _builder.AddTableAsync(doc, TableLayoutKind.Static, monthColumns: 0);
        await RowAsync(doc, 2, RowChangeAction.Deleted, minutes: 1);

        var found = await FindAsync(doc, columns: [doc.ColumnDefIds[1], doc.ColumnDefIds[2], .. other.ColumnDefIds]);

        Assert.False(found.Unknown);
        Assert.Equal(
            [(RowKeyOf(doc, 2), doc.ColumnDefIds[1]), (RowKeyOf(doc, 2), doc.ColumnDefIds[2])], found.Cells.OrderBy(c => c.ColumnDefId));
    }

    /// <summary>Defaults of a new row and a count of rows leave no record of a cell.</summary>
    [Fact]
    public async Task An_added_row_counts_also_without_a_typed_value()
    {
        var doc = await _builder.BuildAsync(Period);
        await RowAsync(doc, 2, RowChangeAction.Added, minutes: 1);

        Assert.Equal([(RowKeyOf(doc, 2), doc.ColumnDefIds[1])], (await FindAsync(doc, columns: [doc.ColumnDefIds[1]])).Cells);
    }

    [Fact]
    public async Task A_row_added_and_deleted_again_changes_nothing()
    {
        var doc = await _builder.BuildAsync(Period);
        await RowAsync(doc, 2, RowChangeAction.Added, minutes: 1);
        await CellAsync(doc, 2, 1, null, "5", minutes: 2);
        await RowAsync(doc, 2, RowChangeAction.Deleted, minutes: 3);

        var found = await FindAsync(doc);

        Assert.False(found.Unknown);
        Assert.Empty(found.Cells);
    }

    /// <summary>"Out of date" marks are kept in the journal of rows without a row.</summary>
    [Fact]
    public async Task A_mark_without_a_row_is_not_a_change()
    {
        var doc = await _builder.BuildAsync(Period);
        await using (var db = _builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
                VALUES ({Approved.AddMinutes(1)}, {doc.DocumentId}, {Period}, {doc.TableInstanceId}, {doc.TableDefId}, 0, N'', 3, 0, {CellChangeOrigins.ReadByOtherMonth})
                """);
        }

        var found = await FindAsync(doc);

        Assert.False(found.Unknown);
        Assert.Empty(found.Cells);
    }

    [Fact]
    public async Task Only_formulas_with_a_registry_changed_later_are_named()
    {
        var doc = await _builder.BuildAsync(Period);
        var formulas = new[] { 900_000_000 + doc.TableDefId, 950_000_000 + doc.TableDefId };
        await RegistryAsync(formulas[0], Approved.AddMinutes(-20));
        await RegistryAsync(formulas[1], Approved.AddMinutes(1));

        var found = await FindAsync(doc, formulas: formulas);

        Assert.False(found.Unknown);
        Assert.Empty(found.Cells);
        Assert.Equal([formulas[1]], found.Formulas);
    }

    /// <summary>What happened first within one millisecond can't be told: it counts as changed.</summary>
    [Fact]
    public async Task A_value_changed_in_the_millisecond_of_the_approval_counts()
    {
        var doc = await _builder.BuildAsync(Period);
        await CellAsync(doc, 0, 1, "5", "6", minutes: 0);

        Assert.Equal([(RowKeyOf(doc, 0), doc.ColumnDefIds[1])], (await FindAsync(doc)).Cells);
    }

    [Fact]
    public async Task A_row_deleted_in_the_millisecond_of_the_approval_counts()
    {
        var doc = await _builder.BuildAsync(Period);
        await RowAsync(doc, 2, RowChangeAction.Deleted, minutes: 0);

        Assert.Equal([(RowKeyOf(doc, 2), doc.ColumnDefIds[1])], (await FindAsync(doc, columns: [doc.ColumnDefIds[1]])).Cells);
    }

    [Fact]
    public async Task A_registry_changed_in_the_millisecond_of_the_calculation_counts()
    {
        var doc = await _builder.BuildAsync(Period);
        var formula = 1_050_000_000 + doc.TableDefId;
        var at = Approved.AddMinutes(-30);
        await RegistryAsync(formula, at.AddMinutes(-5));

        Assert.Equal([formula], (await FindAsync(doc, formulas: [formula], sheets: [new(doc.SheetDefId, at)])).Formulas);
    }

    /// <summary>The records of values and of rows count together.</summary>
    [Theory]
    [InlineData(SharedReadChangesReader.MaxRecords - 1, false)]
    [InlineData(SharedReadChangesReader.MaxRecords, true)]
    public async Task More_records_than_the_limit_are_unknown(int cells, bool unknown)
    {
        var doc = await _builder.BuildAsync(Period);
        await ManyCellsAsync([doc.DocumentId], doc.RowIds[0], doc.ColumnDefIds[1], cells);
        await RowAsync(doc, 2, RowChangeAction.Deleted, minutes: 1);

        var found = await FindAsync(doc);

        Assert.Equal(unknown, found.Unknown);
        Assert.Equal(unknown ? 0 : 200 + doc.ColumnDefIds.Count, found.Cells.Count);
    }

    /// <summary>The numbers the calculation writes each time are no reason to give up: nobody asks for such a column.</summary>
    [Fact]
    public async Task The_records_of_the_calculation_do_not_count_against_the_limit()
    {
        var doc = await _builder.BuildAsync(Period);
        await ManyCellsAsync([doc.DocumentId], doc.RowIds[0], doc.ColumnDefIds[2], SharedReadChangesReader.MaxRecords + 1, CellChangeOrigins.Recalculation);
        await CellAsync(doc, 0, 1, "5", "6", minutes: 1);

        var found = await FindAsync(doc, columns: [doc.ColumnDefIds[1]]);

        Assert.False(found.Unknown);
        Assert.Equal([(RowKeyOf(doc, 0), doc.ColumnDefIds[1])], found.Cells);
    }

    /// <summary>
    /// A registry is unchanged if the first month was calculated after its change and before the approval: by its submission, by a calculation of the
    /// whole document or of this sheet. A calculation of another sheet says nothing. The moment of a calculation is not exact: a submission writes
    /// it at its end, and the clock of the worker may be ahead. The registry changed an hour before the approval.
    /// </summary>
    /// <param name="submitted">Minutes from the change to the submission.</param>
    /// <param name="started">Minutes from the change to the start of the calculation.</param>
    /// <param name="scope">What was calculated.</param>
    /// <param name="changed">Whether the formula is named.</param>
    [Theory]
    [InlineData(null, 0, null, true)]
    [InlineData(-10.0, 0, null, true)]
    [InlineData(1.0, 0, null, true)]
    [InlineData(10.0, 0, null, false)]
    [InlineData(70.0, 0, null, true)]
    [InlineData(null, 10, "doc", false)]
    [InlineData(null, -10, "doc", true)]
    [InlineData(null, 0.5 / 60, "doc", true)]
    [InlineData(null, 70, "doc", true)]
    [InlineData(null, 57, "doc", true)]
    [InlineData(-10.0, 10, "doc", false)]
    [InlineData(10.0, 70, "doc", false)]
    [InlineData(null, 10, "sheet:{0}", false)]
    [InlineData(null, 10, "sheet:0", true)]
    public async Task A_registry_counts_until_the_month_is_calculated_after_it(double? submitted, double started, string? scope, bool changed)
    {
        var doc = await _builder.BuildAsync(Period);
        var formula = 1_200_000_000 + doc.TableDefId;
        var change = Approved.AddHours(-1);
        await RegistryAsync(formula, change);
        if (scope is not null)
        {
            await RunAsync(doc, change.AddMinutes(started), string.Format(CultureInfo.InvariantCulture, scope, doc.SheetDefId));
        }

        var found = await FindAsync(doc, columns: [], formulas: [formula], sheets: [new(doc.SheetDefId, submitted is { } at ? change.AddMinutes(at) : null)]);

        Assert.Equal(changed ? [formula] : [], found.Formulas);
    }

    /// <summary>The number may come through any of the sheets, so the one that was calculated first decides.</summary>
    [Fact]
    public async Task The_sheet_that_was_calculated_first_decides()
    {
        var doc = await _builder.BuildAsync(Period);
        var formula = 1_250_000_000 + doc.TableDefId;
        await RegistryAsync(formula, Approved.AddMinutes(-60));

        var found = await FindAsync(
            doc, columns: [], formulas: [formula], sheets: [new(doc.SheetDefId, Approved.AddMinutes(-10)), new(doc.SheetDefId + 1, Approved.AddMinutes(-70))]);

        Assert.Equal([formula], found.Formulas);
    }

    /// <summary>
    /// The number stands on one sheet and reads a number of another one, which reads the registry. A submission calculates its own sheet only, so
    /// the other sheet has to be submitted first; a calculation of the whole document calculates them in their order. When the other sheet reads
    /// the first one again, or a third one, only that calculation counts. The registry changed an hour before the approval.
    /// </summary>
    /// <param name="own">Minutes from the approval to the submission of the sheet with the number.</param>
    /// <param name="other">The same for the other sheet.</param>
    /// <param name="all">Minutes from the approval to a calculation of the whole document.</param>
    /// <param name="far">The other sheet reads another one too.</param>
    /// <param name="changed">Whether the formula is named.</param>
    [Theory]
    [InlineData(-30, -10, null, false, true)]
    [InlineData(-10, -30, null, false, false)]
    [InlineData(-10, -12, null, false, true)]
    [InlineData(-10, -30, null, true, true)]
    [InlineData(-10, null, -40, false, false)]
    [InlineData(-30, -10, -40, false, false)]
    [InlineData(-10, -30, -40, true, false)]
    [InlineData(-50, null, -40, true, false)]
    public async Task Another_sheet_counts_only_if_it_was_calculated_before_the_number(int own, int? other, int? all, bool far, bool changed)
    {
        var doc = await _builder.BuildAsync(Period);
        var formula = 1_350_000_000 + doc.TableDefId;
        await RegistryAsync(formula, Approved.AddMinutes(-60));
        if (all is { } minutes)
        {
            await RunAsync(doc, Approved.AddMinutes(minutes), "doc");
        }

        var found = await FindAsync(
            doc, columns: [], formulas: [formula],
            sheets: [new(doc.SheetDefId, Approved.AddMinutes(own)), new(doc.SheetDefId + 1, other is { } at ? Approved.AddMinutes(at) : null)], far: far);

        Assert.Equal(changed ? [formula] : [], found.Formulas);
    }

    /// <summary>
    /// The number reads a calculated number without a month. On another sheet that one is calculated by the submission of its sheet, and the number
    /// that reads it is not: then it changed for the number, though the approval is later. On the same sheet both are calculated together.
    /// </summary>
    /// <param name="otherSheet">The calculated number stands on another sheet.</param>
    /// <param name="calculated">Minutes from the approval to the new calculated number.</param>
    /// <param name="changed">Whether it is named.</param>
    [Theory]
    [InlineData(true, -10, true)]
    [InlineData(true, -40, false)]
    [InlineData(false, -10, false)]
    public async Task A_calculated_number_of_another_sheet_is_compared_since_the_number_was_calculated(bool otherSheet, int calculated, bool changed)
    {
        var doc = await _builder.BuildAsync(Period);
        await CellAsync(doc, 0, 1, "1", "2", calculated, CellChangeOrigins.Recalculation);

        var found = await FindAsync(
            doc, columns: [], calculated: [doc.ColumnDefIds[1]], sheets: [new(otherSheet ? doc.SheetDefId + 1 : doc.SheetDefId, Approved.AddMinutes(-30))]);

        Assert.False(found.Unknown);
        Assert.Equal(changed ? [(RowKeyOf(doc, 0), doc.ColumnDefIds[1])] : [], found.Cells);
    }

    /// <summary>
    /// The number was calculated 30 minutes before the approval. Then the calculated number of the other sheet changes, and back: which of the two the
    /// approved number was made of isn't recorded, as an edit of the other sheet calculates both, and its submission only one. So it counts as changed.
    /// </summary>
    /// <param name="first">Minutes from the approval to the change.</param>
    /// <param name="back">Minutes from the approval to the change back.</param>
    [Theory]
    [InlineData(-10, 10)]
    [InlineData(-10, -5)]
    public async Task A_calculated_number_of_another_sheet_that_changed_and_changed_back_counts(int first, int back)
    {
        var doc = await _builder.BuildAsync(Period);
        await CellAsync(doc, 0, 1, "5", "6", first, CellChangeOrigins.Recalculation);
        await CellAsync(doc, 0, 1, "6", "5", back, CellChangeOrigins.Recalculation);

        var found = await FindAsync(
            doc, columns: [], calculated: [doc.ColumnDefIds[1]], sheets: [new(doc.SheetDefId + 1, Approved.AddMinutes(-30))]);

        Assert.False(found.Unknown);
        Assert.Equal([(RowKeyOf(doc, 0), doc.ColumnDefIds[1])], found.Cells);
    }

    /// <summary>A document that did not exist yet has no number with the older data.</summary>
    [Fact]
    public async Task A_registry_older_than_the_document_does_not_count()
    {
        var doc = await _builder.BuildAsync(Period);
        var formula = 1_300_000_000 + doc.TableDefId;
        await RegistryAsync(formula, Approved.AddDays(-40));

        Assert.Empty((await FindAsync(doc, columns: [], formulas: [formula], sheets: [new(doc.SheetDefId, null)])).Formulas);
    }

    /// <summary>
    /// The whole document is calculated while the first month of the sheet is approved, so the sheet is left out; then the month is returned and
    /// approved again. That calculation doesn't count for the sheet, though it says it was one of the whole document.
    /// </summary>
    /// <param name="approvedThen">The sheet was approved when it was calculated.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_calculation_does_not_count_for_a_sheet_that_was_approved_then(bool approvedThen)
    {
        var doc = await _builder.BuildAsync(Period);
        var formula = 1_270_000_000 + doc.TableDefId;
        await RegistryAsync(formula, Approved.AddMinutes(-60));
        await RunAsync(doc, Approved.AddMinutes(-30), "doc");
        await using (var db = _builder.CreateContext())
        {
            var first = Approved.AddMinutes(approvedThen ? -90 : -25);
            var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, Period);
            state.Submit(1, first);
            state.Approve(1, first);
            state.Reopen(1, "again", Approved.AddMinutes(-20));
            state.Submit(1, Approved);
            state.Approve(1, Approved);
            db.ApprovalStates.Add(state);
            db.ApprovalEvents.Add(new ApprovalEvent(
                doc.DocumentId, doc.SheetDefId, Period, DocumentStatus.Submitted, DocumentStatus.Approved, ApprovalAction.Approve, byUserId: null, first));
            db.ApprovalEvents.Add(new ApprovalEvent(
                doc.DocumentId, doc.SheetDefId, Period, DocumentStatus.Approved, DocumentStatus.Draft, ApprovalAction.Reopen, byUserId: null,
                Approved.AddMinutes(-20), "again"));
            await db.SaveChangesAsync();
        }

        var found = await FindAsync(doc, columns: [], formulas: [formula], sheets: [new(doc.SheetDefId, null)]);

        Assert.Equal(approvedThen ? [formula] : [], found.Formulas);
    }

    /// <summary>
    /// A number of months reads a calculated column, so the records of the calculation are asked for. Those of other columns are none of its
    /// business, however many there are.
    /// </summary>
    /// <param name="others">Records of another calculated column.</param>
    /// <param name="own">Records of the asked one.</param>
    /// <param name="unknown">Whether there are too many to compare.</param>
    [Theory]
    [InlineData(SharedReadChangesReader.MaxRecords + 1, 1, false)]
    [InlineData(1, SharedReadChangesReader.MaxRecords + 1, true)]
    public async Task Only_the_records_of_an_asked_calculated_column_count_against_the_limit(int others, int own, bool unknown)
    {
        var doc = await _builder.BuildAsync(Period);
        await ManyCellsAsync([doc.DocumentId], doc.RowIds[0], doc.ColumnDefIds[2], others, CellChangeOrigins.Recalculation, atOnce: 100);
        await ManyCellsAsync([doc.DocumentId], doc.RowIds[0], doc.ColumnDefIds[1], own, CellChangeOrigins.Recalculation, atOnce: 100);

        var found = await FindAsync(doc, columns: [], calculated: [doc.ColumnDefIds[1]]);

        Assert.Equal((unknown, unknown ? 0 : 1), (found.Unknown, found.Cells.Count));
        Assert.All(found.Cells, c => Assert.Equal(doc.ColumnDefIds[1], c.ColumnDefId));
    }

    /// <summary>
    /// The version before had another calculated column in the same table. The next one has its code in another table only, so nobody knows what became
    /// of the column: it is no "other column" just because its code is still somewhere.
    /// </summary>
    /// <param name="elsewhere">Another table of the next version has a column with that code.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_calculated_column_that_left_its_table_is_unknown(bool elsewhere)
    {
        var doc = await _builder.BuildAsync(Period);
        var next = await SameStructureAsync(doc, without: 2);
        if (elsewhere)
        {
            await using var db = _builder.CreateContext();
            var asked = next[1];
            var sheet = await db.TableDefs.Where(t => db.ColumnDefs.Any(c => c.Id == asked && c.TableDefId == t.Id)).Select(t => t.SheetDefId).SingleAsync();
            var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Elsewhere" });
            var table = new TableDef(sheet, EcrCode.Create("ELSEWHERE"), name, 2, TableLayoutKind.Static, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            var column = doc.ColumnDefIds[2];
            var code = await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.Code).SingleAsync();
            db.ColumnDefs.Add(new ColumnDef(table.Id, EcrCode.Create(code), name, 1, CellDataType.Decimal));
            await db.SaveChangesAsync();
        }

        await CellAsync(doc, 0, 2, "5", "7", minutes: 1, CellChangeOrigins.Recalculation);

        Assert.True((await FindAsync(doc, columns: [], calculated: [next[1]])).Unknown);
    }

    /// <summary>
    /// A calculation after the approval says nothing about the approved number, but it knows since when a sheet it left out was calculated.
    /// </summary>
    [Fact]
    public async Task The_moment_a_later_calculation_recorded_for_the_sheet_counts()
    {
        var doc = await _builder.BuildAsync(Period);
        var formula = 1_250_000_000 + doc.TableDefId;
        await RegistryAsync(formula, Approved.AddHours(-1));
        await RunAsync(doc, Approved.AddHours(1), "sheet:0", (doc.SheetDefId, Approved.AddMinutes(-50)));

        Assert.Empty((await FindAsync(doc, columns: [], formulas: [formula], sheets: [new(doc.SheetDefId, null)])).Formulas);
    }

    /// <summary>
    /// What a calculation recorded of the numbers from before the approval is read in parts: a part that is no object tells nothing, the others count, as
    /// they do when the record is read in the program. The approver must not get an error instead of the changes.
    /// </summary>
    /// <remarks>
    /// Mutation: in <c>FullCalculation.RecordedBeforeApproval</c> read <c>bg.[value]</c> without looking at its type - red, SQL Server ends the question
    /// with error 13609.
    /// </remarks>
    /// <param name="damaged">The part before the good one, <c>{0}</c> - the sheet.</param>
    [Theory]
    [InlineData("1")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    [InlineData("[{0}]")]
    [InlineData("{{\"sheets\":{0},\"numbers\":7}}")]
    [Trait("Finding", "B23-16")]
    public async Task A_damaged_part_of_the_record_before_the_approval_is_left_out(string damaged)
    {
        var doc = await _builder.BuildAsync(Period);
        var formula = 1_270_000_000 + doc.TableDefId;
        await RegistryAsync(formula, Approved.AddHours(-1));
        var sheet = doc.SheetDefId.ToString(CultureInfo.InvariantCulture);
        var part = string.Format(CultureInfo.InvariantCulture, damaged, sheet);
        var good = string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"{NumbersBeforeApproval.SheetsKey}\":[{sheet}],\"{NumbersBeforeApproval.NumbersKey}\":{{\"{sheet}\":\"{Approved.AddMinutes(-50):yyyy-MM-ddTHH:mm:ss.fff}\"}}}}");
        await RunAsync(doc, Approved.AddHours(1), "sheet:0", more: $",\"{NumbersBeforeApproval.ProfileKey}\":[{part},{good}]");

        Assert.Empty((await FindAsync(doc, columns: [], formulas: [formula], sheets: [new(doc.SheetDefId, null)])).Formulas);
    }

    /// <summary>
    /// A job of formulas that was lost leaves values whose number was never calculated. Until a calculation before the approval nobody knows what
    /// the approved number was made of; a calculation after the approval is too late. A submission writes its moment at its end, so one shortly
    /// after the lost job may have begun before it.
    /// </summary>
    /// <param name="lost">Minutes from the approval to the lost job.</param>
    /// <param name="submitted">Minutes from the approval to the submission of the first month.</param>
    /// <param name="started">Minutes from the approval to a calculation of the document.</param>
    /// <param name="unknown">Whether nobody can tell.</param>
    [Theory]
    [InlineData(-20, null, null, true)]
    [InlineData(-20, -30, null, true)]
    [InlineData(-20, -19, null, true)]
    [InlineData(-20, -10, null, false)]
    [InlineData(-20, null, -19, false)]
    [InlineData(-20, null, 1, true)]
    [InlineData(-20, null, -4, true)]
    [InlineData(20, null, null, false)]
    public async Task Formulas_that_were_never_calculated_are_unknown(int lost, int? submitted, int? started, bool unknown)
    {
        var doc = await _builder.BuildAsync(Period);
        await using (var db = _builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
                VALUES ({Approved.AddMinutes(lost)}, {doc.DocumentId}, {Period}, {doc.TableInstanceId}, {doc.TableDefId}, 0, N'', 3, 0, {CellChangeOrigins.FormulasNotWorkedOut})
                """);
        }

        if (started is { } minutes)
        {
            await RunAsync(doc, Approved.AddMinutes(minutes), "doc");
        }

        var found = await FindAsync(doc, sheets: [new(doc.SheetDefId, submitted is { } at ? Approved.AddMinutes(at) : null)]);

        Assert.Equal((unknown, 0), (found.Unknown, found.Cells.Count));
    }

    /// <summary>The text of a formula names a registry, and nothing is recorded about which one: nobody knows whether it changed.</summary>
    [Fact]
    public async Task A_formula_whose_registry_is_not_recorded_counts()
    {
        var doc = await _builder.BuildAsync(Period);
        var formula = 1_150_000_000 + doc.TableDefId;

        Assert.Equal([formula], (await FindAsync(doc, formulas: [formula])).Formulas);
    }

    /// <summary>Whole months of the journal go to the archive; a change there would be missed.</summary>
    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task A_record_in_the_archive_since_the_approval_is_unknown(int minutes, bool unknown)
    {
        var doc = await _builder.BuildAsync(Period);
        await CellAsync(doc, 0, 1, "5", "6", minutes, archived: true);

        Assert.Equal(unknown, (await FindAsync(doc)).Unknown);
    }

    /// <summary>
    /// The month was calculated again after the approval. That calculation says nothing about the approved number, but it hands on when the sheets were
    /// calculated before the approval of a month of the sheet of the number. The registry changed an hour before the approval.
    /// </summary>
    /// <param name="calculated">Minutes from the approval to the calculation that is handed on.</param>
    /// <param name="ofOther">What is handed on belongs to the approval of another sheet.</param>
    /// <param name="other">A second sheet takes part: minutes to its own calculation, <c>0</c> - not known.</param>
    /// <param name="changed">Whether the formula is named.</param>
    [Theory]
    [Trait("Requirement", "F130")]
    [InlineData(-30, false, null, false)]
    [InlineData(-70, false, null, true)]
    [InlineData(-2, false, null, true)]
    [InlineData(-30, true, null, true)]
    [InlineData(-30, false, -40, false)]
    [InlineData(-30, false, -70, true)]
    [InlineData(-30, false, 0, true)]
    public async Task The_calculation_before_the_approval_counts_after_later_calculations(int calculated, bool ofOther, int? other, bool changed)
    {
        var doc = await _builder.BuildAsync(Period);
        var formula = 1_260_000_000 + doc.TableDefId;
        await RegistryAsync(formula, Approved.AddMinutes(-60));
        var second = doc.SheetDefId + 1;
        var ofSecond = other switch
        {
            null => string.Empty,
            0 => $",\"{second}\":false",
            { } minutes => $",\"{second}\":\"{Text(minutes)}\"",
        };
        await RunAsync(
            doc, Approved.AddMinutes(30), "doc",
            more: $",\"numbersBeforeApproval\":[{{\"sheets\":[{(ofOther ? second : doc.SheetDefId)}],"
                  + $"\"numbers\":{{\"document\":\"{Text(calculated)}\",\"whole\":\"{Text(calculated)}\"{ofSecond}}}}}]");

        SharedReadSheet[] sheets = other is null ? [new(doc.SheetDefId, null)] : [new(doc.SheetDefId, null), new(second, null)];
        var found = await FindAsync(doc, columns: [], formulas: [formula], sheets: sheets);

        Assert.False(found.Unknown);
        Assert.Equal(changed ? [formula] : [], found.Formulas);

        static string Text(int minutes) => Approved.AddMinutes(minutes).ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);
    }

    /// <summary>After a move to another version the older records have the column ids of the earlier one.</summary>
    [Fact]
    public async Task A_record_under_the_ids_of_an_earlier_version_is_the_same_cell()
    {
        var doc = await _builder.BuildAsync(Period);
        var next = await SameStructureAsync(doc);
        await CellAsync(doc, 0, 1, "5", "7", minutes: 1);
        await CellAsync(doc, 0, 1, "7", "5", minutes: 2, column: next[1]);
        await CellAsync(doc, 1, 1, "5", "7", minutes: 1);
        await RowAsync(doc, 2, RowChangeAction.Deleted, minutes: 1);

        var found = await FindAsync(doc, columns: [next[1]]);

        Assert.False(found.Unknown);
        Assert.Equal([(RowKeyOf(doc, 1), next[1]), (RowKeyOf(doc, 2), next[1])], found.Cells.OrderBy(c => c.RowKey, StringComparer.Ordinal));
    }

    /// <summary>A column was renamed or removed with the move: what the record is today can't be told.</summary>
    [Fact]
    public async Task A_record_of_an_earlier_version_without_a_namesake_is_unknown()
    {
        var doc = await _builder.BuildAsync(Period);
        var next = await SameStructureAsync(doc, without: 2);
        await CellAsync(doc, 0, 2, "5", "7", minutes: 1);

        Assert.True((await FindAsync(doc, columns: [next[1]])).Unknown);
    }

    private static string RowKeyOf(TestDocument doc, int row) => $"R{row + 1}_{doc.RowIds[row]}";

    private async Task<SharedReadChanges> FindAsync(
        TestDocument doc, IReadOnlyCollection<int>? columns = null, IReadOnlyCollection<int>? formulas = null,
        IReadOnlyCollection<int>? calculated = null, IReadOnlyList<SharedReadSheet>? sheets = null, bool far = false)
    {
        await using var db = _builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Document SET CreatedAt = {Approved.AddDays(-30)} WHERE Id = {doc.DocumentId}");
        sheets ??= [new SharedReadSheet(doc.SheetDefId, Approved.AddMinutes(-1))];
        return await new SharedReadChangesReader(db).FindAsync(
            Question(doc.DocumentId, columns ?? doc.ColumnDefIds, calculated ?? [], formulas ?? [], sheets, far), CancellationToken.None);
    }

    /// <summary>The number stands on the first of the sheets.</summary>
    private static SharedReadQuestion Question(
        long documentId, IReadOnlyCollection<int> entered, IReadOnlyCollection<int> calculated, IReadOnlyCollection<int> formulas,
        IReadOnlyList<SharedReadSheet> sheets, bool far)
        => new(documentId, Period, Approved, entered, calculated, formulas, sheets[0].SheetDefId, sheets, far);

    private async Task RunAsync(TestDocument doc, DateTime startedAt, string scope, (int SheetDefId, DateTime At)? recorded = null, string more = "")
    {
        await using var db = _builder.CreateContext();
        var sheets = recorded is { } moment
            ? string.Create(CultureInfo.InvariantCulture, $",\"sheets\":{{\"{moment.SheetDefId}\":\"{moment.At:yyyy-MM-ddTHH:mm:ss.fff}\"}}")
            : string.Empty;
        var profile = "{\"inputsScope\":\"" + scope + "\"" + sheets + more + "}";
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt, ModulesProfileJson)
            SELECT d.ProjectId, {Period}, d.Id, N'Current', {startedAt}, {startedAt}, {profile} FROM doc.Document AS d WHERE d.Id = {doc.DocumentId}
            """);
    }

    private async Task CellAsync(
        TestDocument doc, int row, int cell, string? was, string? now, int minutes, string origin = CellChangeOrigins.UserEdit, int period = Period,
        int? column = null, bool archived = false)
    {
        await using var db = _builder.CreateContext();
        await db.Database.ExecuteSqlRawAsync(
            archived ? "INSERT INTO arc.AuditCellChange" + CellRecord : "INSERT INTO aud.CellChange" + CellRecord,
            new SqlParameter("@at", Approved.AddMinutes(minutes)), new SqlParameter("@period", period), new SqlParameter("@document", doc.DocumentId),
            new SqlParameter("@row", doc.RowIds[row]), new SqlParameter("@key", RowKeyOf(doc, row)),
            new SqlParameter("@column", column ?? doc.ColumnDefIds[cell]), new SqlParameter("@was", (object?)was ?? DBNull.Value),
            new SqlParameter("@now", (object?)now ?? DBNull.Value), new SqlParameter("@origin", origin));
    }

    private async Task RowAsync(TestDocument doc, int row, RowChangeAction action, int minutes)
    {
        await using var db = _builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
            VALUES ({Approved.AddMinutes(minutes)}, {doc.DocumentId}, {Period}, {doc.TableInstanceId}, {doc.TableDefId}, {doc.RowIds[row]},
                    {RowKeyOf(doc, row)}, {(byte)action}, 1, {CellChangeOrigins.UserEdit})
            """);
    }

    /// <summary>
    /// Records of a column for each document, <paramref name="atOnce"/> of them in one second after the approval and the next in another, each with
    /// another value.
    /// </summary>
    private async Task ManyCellsAsync(
        IReadOnlyCollection<long> documents, long rowId, int column, int count, string origin = CellChangeOrigins.UserEdit, int atOnce = 1)
    {
        await using var db = _builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
            SELECT DATEADD(SECOND, (n.N + {atOnce} - 1) / {atOnce}, {Approved}), {Period}, d.Id, {rowId} + n.N % 200, CONCAT(N'M', n.N % 200), {column}, CONCAT(n.N, N'.5'), CONCAT(n.N + 1, N'.5'), 1, {origin}
              FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
             CROSS JOIN (SELECT CAST(j.[value] AS bigint) AS Id FROM OPENJSON({System.Text.Json.JsonSerializer.Serialize(documents)}) AS j) AS d
            """);
    }

    private async Task RegistryAsync(int formulaDefId, DateTime changedAt)
    {
        await using var db = _builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create($"R{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Densities" }), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE cfg.RegistryDef SET DataChangedAt = {changedAt} WHERE Id = {registry.Id};
            INSERT INTO cfg.RegistryUse (SourceKind, SourceId, RegistryDefId) VALUES (0, {formulaDefId}, {registry.Id});
            """);
    }

    /// <summary>The next version of the template with the same codes of sheet, table and columns.</summary>
    /// <returns>The ids of its columns, in the order of the document's.</returns>
    private async Task<IReadOnlyList<int>> SameStructureAsync(TestDocument doc, int? without = null, string version = "2.0.0")
    {
        await using var db = _builder.CreateContext();
        var created = new TemplateVersion(doc.TemplateId, version, 1, Approved);
        db.TemplateVersions.Add(created);
        await db.SaveChangesAsync();
        var sheet = await db.SheetDefs.AsNoTracking().SingleAsync(s => s.Id == doc.SheetDefId);
        var nextSheet = new SheetDef(created.Id, EcrCode.Create(sheet.Code), sheet.NameL10n, 1);
        db.SheetDefs.Add(nextSheet);
        await db.SaveChangesAsync();
        var table = await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == doc.TableDefId);
        var nextTable = new TableDef(nextSheet.Id, EcrCode.Create(table.Code), table.NameL10n, 1, table.LayoutKind, table.RowMode);
        db.TableDefs.Add(nextTable);
        await db.SaveChangesAsync();
        var columns = new List<ColumnDef>();
        for (var i = 0; i < doc.ColumnDefIds.Count; i++)
        {
            if (i != without)
            {
                var id = doc.ColumnDefIds[i];
                var old = await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == id);
                columns.Add(new ColumnDef(nextTable.Id, EcrCode.Create(old.Code), old.HeaderL10n, i + 1, old.DataType));
            }
        }

        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        return [.. columns.Select(c => c.Id)];
    }
}
