// tests/Ecr.Api.Tests/ApprovedMarkForecastTests.cs
using System.Net;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ecr.Api.Tests.DocumentVersionMigrationTests;
using SharedCell = Ecr.Api.Tests.DocumentVersionMigrationTests.SharedCell;

namespace Ecr.Api.Tests;

/// <summary>
/// F268: the check of a move names the approved months that will be marked. Every case asks for the list, makes the same move, calculates and compares the
/// list with the marks there are then: the two are one rule.
/// </summary>
[Collection("SqlServer")]
public sealed partial class ApprovedMarkForecastTests(SqlServerFixture sql)
{
    private const int March = 209903;
    private const int April = 209904;

    private readonly DocumentVersionMigrationTests _move = new(sql);

    /// <summary>
    /// C2 of the main sheet is calculated in both versions. The second sheet reads C2 of the month before. The move is from March on, and the main sheet and
    /// the reader are approved in the months of the case.
    /// </summary>
    [Theory]

    // The reader of April sees another number of March.
    [InlineData(true, 0, April, "SHR|209904")]

    // March is approved itself: its number stays and would be another one today; so April reads the same as before.
    [InlineData(true, March, April, "MAIN|209903")]

    // The reader of March reads February, which does not move.
    [InlineData(true, 0, March, "")]

    // The formula is the same.
    [InlineData(false, 0, April, "")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F268")]
    public async Task The_check_names_the_months_that_are_marked_after_the_move(bool otherFormula, int mainApproved, int readerApproved, string expected)
    {
        using var w = await _move.ArrangeFromMonthAsync(new FromMonthOptions
        {
            Migrate = false,
            OpenPeriods = [March, April],
            BeforeMigrateAsync = world => AddCalculationAsync(world, otherFormula, mainApproved, readerApproved),
        }).ConfigureAwait(true);
        Assert.Empty(await MarkedAsync(w).ConfigureAwait(true));

        var named = await NamedAsync(w).ConfigureAwait(true);
        await MigrateFromMonthAsync(w).ConfigureAwait(true);
        await CalculateAsync(w, new[] { March, April }).ConfigureAwait(true);

        Assert.Equal(expected, string.Join(';', named.Select(m => $"{m.Sheet}|{m.PeriodKey}")));
        var marked = await MarkedAsync(w).ConfigureAwait(true);
        Assert.True(named.Select(m => m.PeriodKey).Distinct().Order().SequenceEqual(marked), await WhyAsync(w).ConfigureAwait(true));
    }

    /// <summary>A person who does not see the sheet reads only that there are months, not which.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F268")]
    public async Task The_check_names_only_the_sheets_the_person_sees()
    {
        using var w = await _move.ArrangeFromMonthAsync(new FromMonthOptions
        {
            Migrate = false,
            ExtraPermission = null,
            OpenPeriods = [March, April],
            BeforeMigrateAsync = async world =>
            {
                await AddCalculationAsync(world, otherFormula: true, mainApproved: 0, readerApproved: April).ConfigureAwait(false);
                await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                var role = await db.RoleAssignments.Where(a => a.UserId == world.S.UserId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
                var sheet = await db.SheetDefs.Where(s => s.TemplateVersionId == world.SourceVersionId && s.Id != world.S.Doc.SheetDefId)
                    .Select(s => s.Id).SingleAsync().ConfigureAwait(false);
                db.ResourceGrants.Add(new ResourceGrant(role, ResourceKind.Sheet, sheet, GrantLevel.Read, isDeny: true));
                await db.SaveChangesAsync().ConfigureAwait(false);
            },
        }).ConfigureAwait(true);

        // The right was taken away after the world signed in: a server that has not read it yet asks.
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, w.S.UserName).ConfigureAwait(true);
        var report = await CheckAsync(w, client).ConfigureAwait(true);

        Assert.Equal(1, report.GetProperty("approvedMarkMonths").GetInt32());
        Assert.Empty(report.GetProperty("approvedMarks").EnumerateArray());
    }

    private static async Task<JsonElement> CheckAsync(FromMonthWorld w, HttpClient? client = null)
    {
        using var response = await PostRangeAsync(client ?? w.Client, w.S, dryRun: true, "FromMonth", w.FromPeriodKey).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{body} {w.App.ErrorsText}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static async Task<List<(string Sheet, int PeriodKey)>> NamedAsync(FromMonthWorld w)
    {
        var report = await CheckAsync(w).ConfigureAwait(false);
        Assert.True(report.GetProperty("canApply").GetBoolean(), report.ToString());
        if (!report.TryGetProperty("approvedMarks", out var marks) || marks.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var named = marks.EnumerateArray().SelectMany(m => m.GetProperty("periodKeys").EnumerateArray()
            .Select(p => (Sheet: m.GetProperty("sheetCode").GetString()!, PeriodKey: p.GetInt32()))).ToList();
        Assert.Equal(named.Count, report.GetProperty("approvedMarkMonths").GetInt32());
        return [.. named.Select(m => (m.Sheet == w.S.Doc.SheetCode ? "MAIN" : m.Sheet, m.PeriodKey))];
    }

    /// <summary>Calculates the months. The move has queued a calculation of its own: with the lock of the document the two do not write at once.</summary>
    private static async Task CalculateAsync(FromMonthWorld w, IEnumerable<int> months)
    {
        await using var scope = w.App.Services.CreateAsyncScope();
        var held = await RecalculationDocumentLock
            .AcquireAsync(scope.ServiceProvider.GetRequiredService<EcrDbContext>(), w.DocumentId, TimeSpan.FromMinutes(1), CancellationToken.None).ConfigureAwait(false);
        Assert.NotNull(held);
        await using (held.ConfigureAwait(false))
        {
            var service = scope.ServiceProvider.GetRequiredService<RecalculationService>();
            foreach (var month in months)
            {
                await service.RecalculateAllAsync(w.DocumentId, new PeriodKey(month), CancellationToken.None, writeSubmitted: true).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The approved months that are out of date: what they read has changed, or a number of theirs would be another one today.</summary>
    private async Task<IEnumerable<int>> MarkedAsync(FromMonthWorld w)
    {
        await using var scope = w.App.Services.CreateAsyncScope();
        var reads = await scope.ServiceProvider.GetRequiredService<IDocumentCalcStatusStore>()
            .ApprovedReadsChangedAsync(w.DocumentId, CancellationToken.None).ConfigureAwait(false);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var own = await db.FormulaErrors.AsNoTracking()
            .Where(e => e.DocumentId == w.DocumentId && e.ErrorCode == FormulaError.ApprovedCode).Select(e => e.PeriodKey).ToListAsync().ConfigureAwait(false);
        return reads.Select(m => m.PeriodKey).Union(own).Order();
    }

    /// <summary>What the marks are of, and what the journal holds: the text of a failure.</summary>
    private async Task<string> WhyAsync(FromMonthWorld w)
    {
        await using var scope = w.App.Services.CreateAsyncScope();
        var reads = await scope.ServiceProvider.GetRequiredService<IDocumentCalcStatusStore>()
            .ApprovedReadsChangedAsync(w.DocumentId, CancellationToken.None).ConfigureAwait(false);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var own = await db.Database.SqlQuery<string>(
            $"""
             SELECT CONCAT(e.PeriodKey, N' ', c.Code, N' ', e.RowKey, N' ', e.ErrorCode) AS Value
               FROM calc.FormulaError AS e LEFT JOIN cfg.ColumnDef AS c ON c.Id = e.ColumnDefId WHERE e.DocumentId = {w.DocumentId}
             """).ToListAsync().ConfigureAwait(false);
        var journal = await db.Database.SqlQuery<string>(
            $"""
             SELECT CONCAT(j.PeriodKey, N' ', c.Code, N' ', j.RowKey, N' ', j.OldValue, N'->', j.NewValue, N' ', j.Origin) AS Value
               FROM aud.CellChange AS j LEFT JOIN cfg.ColumnDef AS c ON c.Id = j.ColumnDefId WHERE j.DocumentId = {w.DocumentId}
             """).ToListAsync().ConfigureAwait(false);
        return $"reads: {string.Join("; ", reads)}\nown: {string.Join("; ", own)}\njournal: {string.Join("; ", journal)}";
    }

    private Task AddCalculationAsync(FromMonthWorld w, bool otherFormula, int mainApproved, int readerApproved)
        => AddCalculationAsync(w, otherFormula, mainApproved == 0 ? [] : [mainApproved], [readerApproved], [March, April]);

    private async Task AddCalculationAsync(FromMonthWorld w, bool otherFormula, int[] mainApproved, int[] readerApproved, int[] readerMonths)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var source = await AddToVersionAsync(db, w.SourceVersionId, w.S.Doc.SheetDefId, w.S.Doc.TableDefId, w.S.Doc.ColumnDefIds[1], "6 * 7")
            .ConfigureAwait(false);
        await AddToVersionAsync(
            db, w.TargetVersionId, w.S.TargetSheetDefId, w.S.TargetTableDefId, w.S.TargetColumns["C2"], otherFormula ? "6 * 8" : "6 * 7").ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE doc.CellValue SET IsCalculated = 1, ValueNumeric = 42
              WHERE ColumnDefId = {w.S.Doc.ColumnDefIds[1]} AND PeriodKey BETWEEN 209901 AND {April}
             """).ConfigureAwait(false);

        // The world fills the first row only. In the others the first calculation, whatever the formula and also of February, would write a number that was
        // still missing, and the readers would be marked for that and not for the move.
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
             SELECT r.PeriodKey, r.Id, {w.S.Doc.ColumnDefIds[1]}, i.TableDefId, 42, 1, 0
               FROM doc.TableInstance AS i JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              WHERE i.DocumentId = {w.DocumentId} AND i.TableDefId = {w.S.Doc.TableDefId}
                AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS v
                                 WHERE v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = {w.S.Doc.ColumnDefIds[1]})
             """).ConfigureAwait(false);

        var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == w.DocumentId).ConfigureAwait(false);
        document.IncludeSheet(source.Sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);
        foreach (var month in readerMonths)
        {
            await PutSharedAsync(db, w.DocumentId, source, month, [new SharedCell(month, ReaderRow, null, Calculated: 3m)]).ConfigureAwait(false);
        }

        foreach (var month in readerApproved)
        {
            Approve(db, w, source.Sheet, month);
        }

        foreach (var month in mainApproved)
        {
            Approve(db, w, w.S.Doc.SheetDefId, month);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>C2 gets its formula, and the second sheet a formula that reads C2 of the month before.</summary>
    private static async Task<SharedStructure> AddToVersionAsync(
        EcrDbContext db, int versionId, int sheetDefId, int tableDefId, int columnDefId, string expression)
    {
        var status = (byte)await db.TemplateVersions.Where(v => v.Id == versionId).Select(v => v.Status).SingleAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE cfg.TemplateVersion SET Status = 0 WHERE Id = {versionId};
             UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Calculated} WHERE Id = {columnDefId};
             """).ConfigureAwait(false);
        var formula = new FormulaDef(tableDefId, FormulaScope.Column, expression, ExpressionDialect.Template);
        formula.AssignColumn(columnDefId);
        db.FormulaDefs.Add(formula);
        var reader = AddReaderSheet(db, sheetDefId);
        var reading = await db.FormulaDefs.Where(f => f.TableDefId == reader.Table).Select(f => f.Id).SingleAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            reading, dependsOnKind: 3, tableDefId, rowKey: null, columnDefId, filterJson: null, periodOffset: -1, sortOrder: 1));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = {status} WHERE Id = {versionId}").ConfigureAwait(false);
        return reader;
    }

    private static void Approve(EcrDbContext db, FromMonthWorld w, int sheetDefId, int month)
    {
        var at = DateTime.UtcNow.AddHours(-1);
        var state = new ApprovalState(w.DocumentId, sheetDefId, month);
        state.Submit(w.S.UserId, at);
        state.Approve(w.S.UserId, at.AddMinutes(5));
        db.ApprovalStates.Add(state);
    }
}
