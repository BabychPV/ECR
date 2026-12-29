// tests/Ecr.Api.Tests/RemovedFormulaMoveTests.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Point 61: the project moves to a version in which nothing fills a calculated column any more, because its formula was taken away. Nobody can type there,
/// so a number that stays could never be corrected.
/// </summary>
[Collection("SqlServer")]
public sealed partial class RemovedFormulaMoveTests(SqlServerFixture sql)
{
    private const string Kind = "NumberWithoutFormula";

    private readonly DocumentVersionMigrationTests _moves = new(sql);

    public enum Month
    {
        /// <summary>Nothing holds the numbers.</summary>
        Open,

        /// <summary>The month is approved.</summary>
        Approved,

        /// <summary>The month was closed and never submitted.</summary>
        Closed,

        /// <summary>Another month of the year is approved.</summary>
        OtherApproved,

        /// <summary>Another month of the year is closed.</summary>
        OtherClosed,
    }

    /// <summary>
    /// The number goes in the transaction of the move, with an entry in the journal, and the preview has named it. A submitted, approved or closed month keeps
    /// its own; a year layout keeps the number of a column without a month once, so any such month of the year keeps it.
    /// </summary>
    [Theory]
    [InlineData(Month.Open, false, true)]
    [InlineData(Month.Approved, false, false)]
    [InlineData(Month.Closed, false, false)]
    [InlineData(Month.OtherApproved, false, true)]
    [InlineData(Month.OtherClosed, false, true)]
    [InlineData(Month.Open, true, true)]
    [InlineData(Month.OtherApproved, true, false)]
    [InlineData(Month.OtherClosed, true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_number_goes_with_its_formula_only_from_an_open_month(Month month, bool yearLayout, bool goes)
    {
        var approved = month is Month.Approved or Month.OtherApproved;
        var s = await _moves.ArrangeAsync(
            DocumentVersionMigrationTests.Target.OnlyLabels, submitted: approved, publishTarget: false, approved: approved).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await HoldAsync(db, s, month).ConfigureAwait(true);
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout).ConfigureAwait(true);

        var (named, left, journal) = await MoveAsync(s).ConfigureAwait(true);

        Assert.Equal(goes ? "1 01.2026" : null, named);
        Assert.Equal(goes ? null : 42m, left);
        Assert.Equal(goes ? 1 : 0, journal);
        if (month == Month.Open && !yearLayout)
        {
            var template = await db.Templates.Where(t => t.Id == s.Doc.TemplateId).Select(t => t.Code).SingleAsync().ConfigureAwait(true);
            await DocumentVersionMigrationTests.GenerateViewsAsync(new ReportViewGenerator(db), s.TargetVersionId).ConfigureAwait(true);
            Assert.Null(await _moves.StableValueAsync($"v_{template}_{s.Doc.SheetCode}_{s.SourceTableCode}", $"C2_{s.Tag}", s.Doc.ProjectId).ConfigureAwait(true));
        }
    }

    /// <summary>F308: in a project of quarters every quarter keeps its own number in a year layout too, so another one that is approved or closed holds nothing.</summary>
    [Theory]
    [InlineData(PeriodKind.Monthly, Month.OtherApproved, false)]
    [InlineData(PeriodKind.Quarterly, Month.OtherApproved, true)]
    [InlineData(PeriodKind.Quarterly, Month.OtherClosed, true)]
    [InlineData(PeriodKind.Quarterly, Month.Approved, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F308")]
    public async Task Another_quarter_does_not_hold_the_number_of_a_quarter(PeriodKind kind, Month month, bool goes)
    {
        var approved = month is Month.Approved or Month.OtherApproved;
        var s = await _moves.ArrangeAsync(
            DocumentVersionMigrationTests.Target.OnlyLabels, submitted: approved, publishTarget: false, approved: approved).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await HoldAsync(db, s, month).ConfigureAwait(true);
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET PeriodKind = {(byte)kind} WHERE Id = {s.Doc.ProjectId}").ConfigureAwait(true);
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: true).ConfigureAwait(true);

        var (named, left, journal) = await MoveAsync(s).ConfigureAwait(true);

        Assert.Equal((goes, goes ? null : 42m, goes ? 1 : 0), (named is not null, left, journal));
    }

    /// <summary>Puts the month that holds the numbers into its state; an approval of the scenario is of the month with the numbers.</summary>
    private async Task HoldAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, DocumentVersionMigrationTests.Scenario s, Month month)
    {
        var (project, period) = (s.Doc.ProjectId, s.Doc.PeriodKey.Value);
        if (month is Month.OtherApproved or Month.OtherClosed)
        {
            await new TestDocumentBuilder(sql.ConnectionString).AddPeriodInstanceAsync(s.Doc, new PeriodKey(period + 1)).ConfigureAwait(false);
        }

        if (month == Month.OtherApproved)
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE wf.ApprovalState SET PeriodKey = {period + 1} WHERE DocumentId = {s.Doc.DocumentId}").ConfigureAwait(false);
        }

        if (month is Month.Closed or Month.OtherClosed)
        {
            var closed = month == Month.Closed ? period : period + 1;
            await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.Period SET State = {(byte)PeriodState.Closed} WHERE ProjectId = {project} AND PeriodKey = {closed}").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A formula of a row that names no column fills the columns of the row that take a number, one of a cell only that cell; where the new version has it
    /// still, the number stays.
    /// </summary>
    [Theory]
    [InlineData(FormulaScope.Row, false)]
    [InlineData(FormulaScope.Row, true)]
    [InlineData(FormulaScope.Cell, false)]
    [InlineData(FormulaScope.Cell, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_number_of_a_formula_of_a_row_or_a_cell_goes_only_with_that_formula(FormulaScope scope, bool stays)
    {
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishAsync(db, s, scope, stays, yearLayout: false).ConfigureAwait(true);

        var (named, left, journal) = await MoveAsync(s).ConfigureAwait(true);

        Assert.Equal((stays ? null : "1 01.2026", stays ? 42m : null, stays ? 0 : 1), (named, left, journal));
    }

    /// <summary>A number a person typed over the formula stays with its reason, and the preview does not say that a formula replaces it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_number_a_person_typed_stays_when_its_formula_is_taken_away()
    {
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false).ConfigureAwait(true);
        await TypeOverFormulaAsync(db, s).ConfigureAwait(true);

        var (named, left, journal) = await MoveAsync(s).ConfigureAwait(true);

        Assert.Equal((null, 20m, 0), (named, left, journal));
        var target = s.TargetColumns["C2"];
        Assert.Equal("measured", await db.CellFormulaOverrides.AsNoTracking()
            .Where(o => o.TableRowId == s.Doc.RowIds[0] && o.ColumnDefId == target).Select(o => o.Reason).SingleOrDefaultAsync().ConfigureAwait(true));
    }

    /// <summary>A person has typed 20 over the formula of C2 in the first row.</summary>
    private static async Task TypeOverFormulaAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, DocumentVersionMigrationTests.Scenario s)
    {
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE doc.CellValue SET IsCalculated = 0, ValueNumeric = 20
              WHERE PeriodKey = {s.Doc.PeriodKey.Value} AND TableRowId = {s.Doc.RowIds[0]} AND ColumnDefId = {s.Doc.ColumnDefIds[1]}
             """).ConfigureAwait(false);
        db.CellFormulaOverrides.Add(new CellFormulaOverride(
            new CellAddress(s.Doc.PeriodKey, s.Doc.RowIds[0], s.Doc.ColumnDefIds[1]), s.Doc.TableInstanceId, "measured", s.UserId, DateTime.UtcNow));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>C2 is calculated in both versions and holds 42 in the first row; the old version has a formula for it, the new one only if it stays.</summary>
    private static async Task PublishAsync(
        Ecr.Infrastructure.Persistence.EcrDbContext db, DocumentVersionMigrationTests.Scenario s, FormulaScope scope, bool stays, bool yearLayout,
        CellDataType? dataType = null, bool toInput = false)
    {
        var (from, to) = (s.Doc.ColumnDefIds[1], s.TargetColumns["C2"]);
        int? column = scope == FormulaScope.Row ? null : from;
        int? row = scope == FormulaScope.Column ? null : s.Doc.RowDefIds[0];
        var type = dataType ?? (scope == FormulaScope.Column ? CellDataType.Calculated : CellDataType.Formula);
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE cfg.ColumnDef SET DataType = CASE WHEN Id = {to} THEN {(byte)(toInput ? CellDataType.Decimal : type)} ELSE {(byte)type} END
              WHERE Id IN ({from}, {to});
             INSERT INTO cfg.FormulaDef (TableDefId, ColumnDefId, RowDefId, Scope, Dialect, Expression)
             VALUES ({s.Doc.TableDefId}, {column}, {row}, {(byte)scope}, 0, N'6 * 7');
             UPDATE doc.CellValue SET IsCalculated = 1 WHERE PeriodKey = {s.Doc.PeriodKey.Value} AND ColumnDefId = {from};
             """).ConfigureAwait(false);
        if (stays)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO cfg.FormulaDef (TableDefId, ColumnDefId, RowDefId, Scope, Dialect, Expression)
                 SELECT r.TableDefId, CASE WHEN {(byte)scope} = {(byte)FormulaScope.Cell} THEN {to} END, r.Id, {(byte)scope}, 0, N'6 * 7'
                   FROM cfg.RowDef AS r JOIN cfg.RowDef AS o ON o.RowKey = r.RowKey
                  WHERE r.TableDefId = {s.TargetTableDefId} AND o.Id = {row};
                 """).ConfigureAwait(false);
        }

        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE cfg.TemplateVersion
                SET Layout = {(byte)(yearLayout ? TemplateLayout.YearWithMonthColumns : TemplateLayout.PerMonthCopies)},
                    Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1
              WHERE Id IN ({s.Doc.TemplateVersionId}, {s.TargetVersionId});
             """).ConfigureAwait(false);
    }

    /// <summary>Preview, then the move: what the preview names, the number of the first row and how many entries say that it is gone.</summary>
    /// <param name="s">Scenario.</param>
    /// <param name="replaced">How many typed numbers the preview says are replaced.</param>
    /// <param name="kind">The kind of the item to look for.</param>
    private async Task<(string? Named, decimal? Left, int Journal)> MoveAsync(
        DocumentVersionMigrationTests.Scenario s, long replaced = 0, string kind = Kind)
    {
        using var app = new EcrApiFactory(sql);
        using var client = await DocumentVersionMigrationTests.SignedInAsync(app, s.UserName).ConfigureAwait(false);
        using var dry = await DocumentVersionMigrationTests.PostAsync(client, s, "Safe", dryRun: true).ConfigureAwait(false);
        var preview = await dry.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(dry.StatusCode == HttpStatusCode.OK, preview);
        var items = JsonDocument.Parse(preview).RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(replaced, items.Where(i => i.GetProperty("kind").GetString() == "OverrideLost").Sum(i => i.GetProperty("values").GetInt64()));
        var named = items.Where(i => i.GetProperty("kind").GetString() == kind).ToList();
        Assert.All(named, i => Assert.EndsWith($".C2_{s.Tag}", i.GetProperty("path").GetString(), StringComparison.Ordinal));

        using var moved = await DocumentVersionMigrationTests.PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(false);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync().ConfigureAwait(false));

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (period, row, column) = (s.Doc.PeriodKey.Value, s.Doc.RowIds[0], s.TargetColumns["C2"]);
        var left = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == period && c.TableRowId == row && c.ColumnDefId == column)
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync().ConfigureAwait(false);
        var journal = await db.Database.SqlQuery<int>(
            $"""
             SELECT COUNT(*) AS Value FROM aud.CellChange
              WHERE DocumentId = {s.Doc.DocumentId} AND ColumnDefId = {column} AND OldValue LIKE N'42%' AND NewValue IS NULL
             """).SingleAsync().ConfigureAwait(false);
        return (named.Count == 0 ? null : string.Join("; ", named.Select(i => $"{i.GetProperty("values").GetInt64()} {i.GetProperty("newValue").GetString()}")),
            left, journal);
    }
}
