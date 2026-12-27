// tests/Ecr.Api.Tests/RemovedFormulaMoveTests.Fillers.cs
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Point 61: what else fills the column in the new version, and the moves that are not a single step from one version to the next.</summary>
public sealed partial class RemovedFormulaMoveTests
{
    public enum Filler
    {
        /// <summary>Nothing but the formula.</summary>
        None,

        /// <summary>A rollup of another table writes into the column.</summary>
        Rollup,

        /// <summary>A result of a methodology is shown in it.</summary>
        Methodology,
    }

    /// <summary>
    /// The number of a methodology is shown in place of the typed one, so the preview says that it is replaced, the mark goes with an entry in the journal,
    /// and the number is taken out of the cell.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_typed_number_is_named_as_replaced_when_a_methodology_fills_the_column()
    {
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await FillAsync(db, s, Filler.Methodology).ConfigureAwait(true);
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false).ConfigureAwait(true);
        await TypeOverFormulaAsync(db, s).ConfigureAwait(true);

        Assert.Equal((null, null, 0), await MoveAsync(s, replaced: 1).ConfigureAwait(true));

        var column = s.TargetColumns["C2"];
        Assert.False(await db.CellFormulaOverrides.AsNoTracking().AnyAsync(o => o.ColumnDefId == column).ConfigureAwait(true));
        Assert.Equal(1, await db.Database.SqlQuery<int>(
            $"""
             SELECT COUNT(*) AS Value FROM aud.CellChange
              WHERE DocumentId = {s.Doc.DocumentId} AND ColumnDefId = {column} AND Origin = {CellChangeOrigins.FormulaRestored} AND OldValue LIKE N'20%'
             """).SingleAsync().ConfigureAwait(true));
    }

    /// <summary>
    /// A rollup never writes over a typed number (<c>RelationRollupRecalculationTests</c>), so the number and its mark stay, with the formula in the new
    /// version or without it. A move that only changes labels is not refused for an approved month because of them.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_typed_number_stays_beside_a_rollup(bool formulaStays, bool approved)
    {
        var s = await _moves.ArrangeAsync(
            DocumentVersionMigrationTests.Target.OnlyLabels, submitted: approved, publishTarget: false, approved: approved).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await FillAsync(db, s, Filler.Rollup).ConfigureAwait(true);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO cfg.TableRelationDef (Code, SourceTableDefId, TargetTableDefId, RelationKind, MatchJson, MapJson, OnSourceChange, IsActive)
             SELECT {"P61B_" + s.Tag}, {s.TargetTableDefId}, {s.Doc.TableDefId}, RelationKind, MatchJson, MapJson, OnSourceChange, IsActive
               FROM cfg.TableRelationDef WHERE Code = {"P61_" + s.Tag};
             """).ConfigureAwait(true);
        if (formulaStays)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO cfg.FormulaDef (TableDefId, ColumnDefId, RowDefId, Scope, Dialect, Expression, AllowManualOverride)
                 VALUES ({s.TargetTableDefId}, {s.TargetColumns["C2"]}, NULL, {(byte)FormulaScope.Column}, 0, N'6 * 7', 1)
                 """).ConfigureAwait(true);
        }

        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false, CellDataType.Formula).ConfigureAwait(true);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.FormulaDef SET AllowManualOverride = 1 WHERE TableDefId = {s.Doc.TableDefId}").ConfigureAwait(true);
        await TypeOverFormulaAsync(db, s).ConfigureAwait(true);

        Assert.Equal((null, 20m, 0), await MoveAsync(s).ConfigureAwait(true));

        var column = s.TargetColumns["C2"];
        Assert.Equal("measured", await db.CellFormulaOverrides.AsNoTracking()
            .Where(o => o.TableRowId == s.Doc.RowIds[0] && o.ColumnDefId == column).Select(o => o.Reason).SingleOrDefaultAsync().ConfigureAwait(true));
    }

    /// <summary>A calculated number stays for the rollup to write over it. A methodology leaves the cell alone, so the old number would come back with its binding taken off.</summary>
    [Theory]
    [InlineData(Filler.Rollup, null, 42, 0)]
    [InlineData(Filler.Methodology, "1 01.2026", null, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_calculated_number_makes_way_for_what_fills_the_column_now(Filler filler, string? named, int? left, int journal)
    {
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await FillAsync(db, s, filler).ConfigureAwait(true);
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false).ConfigureAwait(true);

        Assert.Equal((named, left, journal), await MoveAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// A copy per month becomes a year sheet, which shows the column from January only. A number typed over the formula in February stays unseen, so the
    /// preview names it with its month; one that January shows as well is not named.
    /// </summary>
    [Theory]
    [InlineData(false, "1 02.2026")]
    [InlineData(true, null)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_number_typed_in_a_later_month_is_named_when_the_year_sheet_does_not_show_it(bool inJanuaryToo, string? named)
    {
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var next = await new TestDocumentBuilder(sql.ConnectionString)
            .AddPeriodInstanceAsync(s.Doc, new PeriodKey(s.Doc.PeriodKey.Value + 1)).ConfigureAwait(true);
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: true).ConfigureAwait(true);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Layout = {(byte)TemplateLayout.PerMonthCopies} WHERE Id = {s.Doc.TemplateVersionId}").ConfigureAwait(true);
        if (inJanuaryToo)
        {
            await TypeOverFormulaAsync(db, s).ConfigureAwait(true);
        }

        var source = s.Doc.ColumnDefIds[1];
        db.CellValues.Add(new CellValue(
            new CellAddress(next.PeriodKey, next.RowIds[0], source), s.Doc.TableDefId, new CellValueData { ValueNumeric = 20m }));
        db.CellFormulaOverrides.Add(new CellFormulaOverride(
            new CellAddress(next.PeriodKey, next.RowIds[0], source), next.TableInstanceId, "measured", s.UserId, DateTime.UtcNow));
        await db.SaveChangesAsync().ConfigureAwait(true);

        Assert.Equal(named, (await MoveAsync(s, kind: "TypedNotOnYearSheet").ConfigureAwait(true)).Named);
    }

    /// <summary>An empty cell of the formula goes too, but nobody has lost a number: nothing is named and the journal stays empty.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task An_empty_cell_of_a_removed_formula_leaves_no_entry()
    {
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false).ConfigureAwait(true);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = NULL, IsEmpty = 1 WHERE PeriodKey = {s.Doc.PeriodKey.Value} AND ColumnDefId = {s.Doc.ColumnDefIds[1]}")
            .ConfigureAwait(true);

        Assert.Equal((null, null, 0), await MoveAsync(s).ConfigureAwait(true));

        var column = s.TargetColumns["C2"];
        Assert.False(await db.CellValues.AsNoTracking().AnyAsync(c => c.ColumnDefId == column).ConfigureAwait(true));
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.CellChange WHERE ColumnDefId = {column}")
            .SingleAsync().ConfigureAwait(true));
    }

    /// <summary>
    /// A move was stopped after a part of the numbers had been brought to the new columns: the next preview counts them with the rest, and the move
    /// takes all of them. The approved copy of the sheet keeps its number, the original loses its own.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_resumed_move_counts_and_takes_all_the_numbers_and_an_approved_copy_keeps_its_own()
    {
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (period, source, target) = (s.Doc.PeriodKey.Value, s.Doc.ColumnDefIds[1], s.TargetColumns["C2"]);
        var original = await db.DocumentSheets.SingleAsync(x => x.DocumentId == s.Doc.DocumentId && x.SheetDefId == s.Doc.SheetDefId).ConfigureAwait(true);
        var (open, approved) = (original.CreateCopy(2), original.CreateCopy(3));
        db.DocumentSheets.AddRange(open, approved);
        await db.SaveChangesAsync().ConfigureAwait(true);
        foreach (var copy in new[] { open.Id, approved.Id })
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 DECLARE @i bigint = NEXT VALUE FOR doc.TableInstanceSeq, @r bigint = NEXT VALUE FOR doc.TableRowSeq;
                 INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, SheetCopyId, CreatedAt, ModifiedAt)
                 SELECT PeriodKey, @i, DocumentId, TableDefId, {copy}, CreatedAt, ModifiedAt
                   FROM doc.TableInstance WHERE PeriodKey = {period} AND Id = {s.Doc.TableInstanceId};
                 INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
                 SELECT PeriodKey, @r, @i, RowKey, RowDefId, Ordinal, ModifiedAt FROM doc.TableRow WHERE PeriodKey = {period} AND Id = {s.Doc.RowIds[0]};
                 INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsEmpty)
                 SELECT PeriodKey, @r, ColumnDefId, TableDefId, ValueNumeric, IsEmpty
                   FROM doc.CellValue WHERE PeriodKey = {period} AND TableRowId = {s.Doc.RowIds[0]} AND ColumnDefId = {source};
                 """).ConfigureAwait(true);
        }

        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, SheetCopyId, Status) VALUES ({s.Doc.DocumentId}, {s.Doc.SheetDefId}, {period}, {approved.Id}, 2)
             """).ConfigureAwait(true);
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false).ConfigureAwait(true);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE doc.CellValue SET ColumnDefId = {target}, TableDefId = {s.TargetTableDefId}
              WHERE PeriodKey = {period} AND TableRowId = {s.Doc.RowIds[0]} AND ColumnDefId = {source}
             """).ConfigureAwait(true));

        Assert.Equal(("2 01.2026", null, 2), await MoveAsync(s).ConfigureAwait(true));

        var left = await (from v in db.CellValues.AsNoTracking()
                          where v.ColumnDefId == target
                          join r in db.TableRows.AsNoTracking() on v.TableRowId equals r.Id
                          join i in db.TableInstances.AsNoTracking() on r.TableInstanceId equals i.Id
                          select new { i.SheetCopyId, v.ValueNumeric }).ToListAsync().ConfigureAwait(true);
        var kept = Assert.Single(left);
        Assert.Equal((approved.Id, 42m), (kept.SheetCopyId, kept.ValueNumeric));
    }

    /// <summary>
    /// There and back: the number has gone, and the formula of the first version works it out again. A typed number has stayed with its mark, and that
    /// formula allows none, so on the way back the preview names it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_move_back_brings_the_formula_and_not_the_old_number(bool typed)
    {
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false).ConfigureAwait(true);
        if (typed)
        {
            await TypeOverFormulaAsync(db, s).ConfigureAwait(true);
        }

        await MoveAsync(s).ConfigureAwait(true);
        var back = s with { TargetVersionId = s.Doc.TemplateVersionId, TargetColumns = new Dictionary<string, int> { ["C2"] = s.Doc.ColumnDefIds[1] } };

        var (named, left, _) = await MoveAsync(back, replaced: typed ? 1 : 0).ConfigureAwait(true);
        Assert.Null(named);
        Assert.Equal(typed ? 20m : null, left);
        Assert.False(await db.CellFormulaOverrides.AsNoTracking().AnyAsync(o => o.ColumnDefId == s.Doc.ColumnDefIds[1]).ConfigureAwait(true));
    }

    /// <summary>More numbers than one portion holds: every one goes, with its entry.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task More_numbers_than_one_portion_all_go()
    {
        const int Rows = 10_005;
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.KeepsMixedMode, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             SELECT TOP ({Rows}) IDENTITY(int, 1, 1) AS n INTO #n FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
             DECLARE @first sql_variant;
             EXEC sys.sp_sequence_get_range @sequence_name = N'doc.TableRowSeq', @range_size = {Rows}, @range_first_value = @first OUTPUT;
             INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
             SELECT {s.Doc.PeriodKey.Value}, CAST(@first AS bigint) + n - 1, {s.Doc.TableInstanceId}, CONCAT(N'D', n), 10 + n, SYSUTCDATETIME() FROM #n;
             INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsEmpty)
             SELECT {s.Doc.PeriodKey.Value}, CAST(@first AS bigint) + n - 1, {s.Doc.ColumnDefIds[1]}, {s.Doc.TableDefId}, 42, 0 FROM #n;
             """).ConfigureAwait(true);
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false).ConfigureAwait(true);

        Assert.Equal(($"{Rows + 1} 01.2026", null, Rows + 1), await MoveAsync(s).ConfigureAwait(true));

        var column = s.TargetColumns["C2"];
        Assert.False(await db.CellValues.AsNoTracking().AnyAsync(c => c.ColumnDefId == column).ConfigureAwait(true));
    }

    /// <summary>The project keeps the month open, the rule of the template has closed it: the number stays, as in a month the project has closed.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_month_closed_only_by_the_rule_of_the_template_keeps_its_number()
    {
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false).ConfigureAwait(true);
        var policy = new PeriodPolicy(EcrCode.Create($"P61{s.Doc.TemplateId}"), 0, 1, 2, 45);
        var open = new PeriodPolicy(EcrCode.Create($"P61O{s.Doc.TemplateId}"), 0, PeriodPolicy.MaxOffsetDays, PeriodPolicy.MaxOffsetDays, 45);
        db.PeriodPolicies.AddRange(policy, open);
        await db.SaveChangesAsync().ConfigureAwait(true);

        // The rule of a template holds in an active project, and the start of the application sets the states of its months: the project keeps them open.
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE doc.Project
                SET Status = {(byte)ProjectStatus.Active}, PeriodPolicyId = {open.Id}, PeriodEnd = '2035-12-31', [Year] = NULL
              WHERE Id = {s.Doc.ProjectId};
             UPDATE doc.Period SET ComputedGraceAt = '2035-12-31', ComputedCloseAt = '2035-12-31' WHERE ProjectId = {s.Doc.ProjectId};
             """).ConfigureAwait(true);
        var own = await db.ProjectTemplates.SingleOrDefaultAsync(t => t.ProjectId == s.Doc.ProjectId && t.TemplateId == s.Doc.TemplateId).ConfigureAwait(true)
                  ?? db.ProjectTemplates.Add(new ProjectTemplate(s.Doc.ProjectId, s.Doc.TemplateId, s.Doc.TemplateVersionId)).Entity;
        own.SetRule(ProjectTemplateRuleKind.Monthly, policy.Id, null, yearEndAutoReopen: false, Project.MaxWindowOffsetDays);
        await db.SaveChangesAsync().ConfigureAwait(true);

        Assert.Equal((null, 42m, 0), await MoveAsync(s).ConfigureAwait(true));
        Assert.Equal(0, await db.Periods.CountAsync(p => p.ProjectId == s.Doc.ProjectId && p.State == PeriodState.Closed).ConfigureAwait(true));
    }

    /// <summary>What fills C2 of the new version instead of the formula.</summary>
    private static async Task FillAsync(EcrDbContext db, DocumentVersionMigrationTests.Scenario s, Filler filler)
    {
        if (filler == Filler.Rollup)
        {
            // A relation joins two tables; which one it reads does not matter here, no recalculation runs.
            var map = System.Text.Json.JsonSerializer.Serialize(new { sourceColumn = $"C3_{s.Tag}", targetColumn = $"C2_{s.Tag}", aggregate = "sum" });
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO cfg.TableRelationDef (Code, SourceTableDefId, TargetTableDefId, RelationKind, MatchJson, MapJson, OnSourceChange, IsActive)
                 VALUES ({"P61_" + s.Tag}, {s.Doc.TableDefId}, {s.TargetTableDefId}, {(byte)TableRelationKind.Rollup}, {"{}"}, {map}, 0, 1)
                 """).ConfigureAwait(false);
        }
        else if (filler == Filler.Methodology)
        {
            var methodology = new Methodology(
                EcrCode.Create($"P61_{s.Tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Fills C2" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.CalculationBindings.Add(new CalculationBinding(s.TargetTableDefId, s.TargetColumns["C2"], methodology.Id, "OUT", "{}"));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
    }
}
