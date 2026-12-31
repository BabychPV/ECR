using System.Globalization;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// The first run of a month looks once whether it has left a number of an approved sheet as it was (<see cref="PartialRunInheritance"/>). It reads the rows
/// and cells of its own document, however many other documents have the month and whatever the server estimates.
/// </summary>
/// <remarks>The pages are those of the plan: what the server reads to make the plan depends on its memory and on what else it runs.
/// All is undone with the transaction. 20 000 rows in one transaction let the log of a shared database grow by more than one test may.</remarks>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class FirstRunOfMonthPriceTests(SqlServerFixture sql, ITestOutputHelper output) : IClassFixture<SqlServerFixture>
{
    private const int OwnRows = 50;

    private static readonly string[] Tables = ["doc.TableInstance", "doc.TableRow", "doc.CellValue", "wf.ApprovalState"];

    /// <summary>Where the numbers of the formula are. All but the first: the run is one of May, and May itself holds nothing.</summary>
    public enum Kept
    {
        /// <summary>In the month of the run.</summary>
        InTheMonth,

        /// <summary>In January, in a common column of a year template: May shows them.</summary>
        OnceAYear,

        /// <summary>In January of a template of single months: they are not of May and are not read.</summary>
        InJanuaryAlone,

        /// <summary>In the column of January of a year template: they are not of May and are not read.</summary>
        InTheColumnOfJanuary,
    }

    /// <summary>Many small documents, and a few with tables far larger than the own one.</summary>
    /// <param name="documents">Other documents with the same month, table and approval.</param>
    /// <param name="rows">Rows of each.</param>
    /// <param name="calculated">The own sheet has numbers of the formula: the look finds one. Without them it goes through all rows.</param>
    /// <param name="kept">Where the numbers are.</param>
    /// <param name="everyVersion">The switch of the installation: tables with months in columns keep the common columns once a year in every template.</param>
    /// <remarks>Mutation: take the seeks of the rows and the cells away - all cases but 20 documents without a match are red.</remarks>
    [Theory]
    [InlineData(2_000, 10, true)]
    [InlineData(2_000, 10, false)]
    [InlineData(20, 1_000, true)]
    [InlineData(20, 1_000, false)]
    [InlineData(2_000, 10, true, Kept.InTheMonth, true)]
    [InlineData(2_000, 10, false, Kept.InTheMonth, true)]
    [InlineData(2_000, 10, true, Kept.OnceAYear)]
    [InlineData(2_000, 10, false, Kept.OnceAYear)]
    [InlineData(2_000, 10, true, Kept.OnceAYear, true)]
    [InlineData(2_000, 10, false, Kept.OnceAYear, true)]
    [InlineData(2_000, 10, true, Kept.InJanuaryAlone)]
    [InlineData(2_000, 10, true, Kept.InJanuaryAlone, true)]
    [InlineData(2_000, 10, true, Kept.InTheColumnOfJanuary)]
    [InlineData(2_000, 10, true, Kept.InTheColumnOfJanuary, true)]
    [Trait("Requirement", "F398")]
    public async Task Other_documents_of_the_month_add_nothing(int documents, int rows, bool calculated, Kept kept = Kept.InTheMonth, bool everyVersion = false)
    {
        var approved = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(rowCount: OwnRows);
        await builder.AddPeriodAsync(document, new PeriodKey(document.PeriodKey.Value + 4));
        var recorder = new PlanRecorder();
        await using var db = sql.CreateContext(recorder);
        db.Database.SetCommandTimeout(300);
        var seen = new List<string>();
        try
        {
            await using var undone = await db.Database.BeginTransactionAsync();
            var run = await SeedAsync(db, document, approved, calculated, kept);
            await StatisticsAsync(db, "UPDATE STATISTICS {0} WITH FULLSCAN, NORECOMPUTE;");
            var alone = await PriceAsync("alone");
            await AddOthersAsync(db, document, documents, rows);
            var old = await PriceAsync("others, old statistics");
            await StatisticsAsync(db, "UPDATE STATISTICS {0} WITH FULLSCAN;");
            var fresh = await PriceAsync("others, fresh statistics");
            await StatisticsAsync(db, "UPDATE STATISTICS {0} WITH ROWCOUNT = 1, PAGECOUNT = 1;");
            var wrong = await PriceAsync("others, estimate of one row");

            // One more level of an index is one page for each seek: the instance, and three for a row and its cells.
            const long Allowed = 20 + (3 * OwnRows);
            Assert.True(
                Math.Max(old, Math.Max(fresh, wrong)) <= alone + Allowed,
                $"alone {alone}, others: old {old}, fresh {fresh}, estimate of one row {wrong}; allowed {alone + Allowed}\n{string.Join('\n', seen)}");

            // The statement without the rows of January; with them it is at least three pages more for each row.
            const long WithoutRows = 100;
            var ofMay = kept is Kept.InTheMonth or Kept.OnceAYear;
            Assert.True(ofMay || Math.Max(alone, Math.Max(old, fresh)) <= WithoutRows, $"alone {alone}, others: old {old}, fresh {fresh}; allowed {WithoutRows}\n{string.Join('\n', seen)}");

            async Task<long> PriceAsync(string when)
            {
                recorder.Commands.Clear();
                recorder.IsOn = true;
                await PartialRunInheritance.ApplyAsync(db, run, null, partial: true, null, null, CancellationToken.None, everyVersion);
                recorder.IsOn = false;
                Assert.Single(recorder.Commands);
                var steps = await PlanStep.ReplayAsync((SqlConnection)db.Database.GetDbConnection(), (SqlTransaction)undone.GetDbTransaction(), recorder);
                var pages = steps.Sum(s => s.Pages);
                Assert.Contains(steps, s => s.Table == "ApprovalState" && s.Pages > 0);
                seen.Add(string.Create(CultureInfo.InvariantCulture, $"{documents} x {rows}, {kept}, switch {everyVersion}, match {calculated}, {when}: {pages} pages"));
                output.WriteLine(seen[^1]);
                seen.AddRange(steps.Where(s => s.Pages > 0).Select(s => s.ToString()));
                var since = await db.CalculationRuns.Where(r => r.Id == run).Select(r => r.FullAsOfUtc).SingleAsync();
                Assert.Equal(calculated && (kept is Kept.InTheMonth or Kept.OnceAYear) ? approved : null, since);
                return pages;
            }
        }
        finally
        {
            await StatisticsAsync(db, "DBCC UPDATEUSAGE (0, '{0}') WITH COUNT_ROWS, NO_INFOMSGS;");
        }
    }

    /// <summary>
    /// F419: a run that kept a number vouches for the month since the approval, and that alone is no reason to calculate it again: the next run would keep the
    /// number too, so the night would never end. A run that took a sheet over from an older one is another matter.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [Trait("Requirement", "F419")]
    public void A_run_that_kept_a_number_has_calculated_the_month_by_itself(bool kept, bool byItself)
    {
        var startedAt = new DateTime(2026, 2, 1, 13, 0, 0, DateTimeKind.Utc);
        var profile = new Application.Calculations.ModuleProfile();
        profile.RecordInputsScope(Application.Calculations.ModuleProfile.DocumentInputsScope);
        profile.RecordKeptNumbers(kept ? startedAt : null);

        Assert.Equal(byItself, FullCalculation.ByItself(startedAt, startedAt.AddHours(-3), profile.ToJson()));
        Assert.True(FullCalculation.ByItself(startedAt, startedAt, profile.ToJson()));
    }

    /// <summary>
    /// F419: January is calculated while May is approved, and the number they share is kept: the run vouches for the month since that approval, and the month is
    /// named with the registry. Both cost the same few pages whatever the other documents of the month have.
    /// </summary>
    /// <param name="documents">Documents of the month with a kept number.</param>
    /// <remarks>Mutation: without the kept numbers in <see cref="StaleFormulaRegistries"/>, or without moving the moment, no document is named.</remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [Trait("Requirement", "F419")]
    public async Task A_kept_number_is_looked_for_only_in_its_document(int documents)
    {
        const long Allowed = 350;
        var approved = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(rowCount: OwnRows);
        await builder.AddPeriodAsync(document, new PeriodKey(document.PeriodKey.Value + 4));
        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(300);
        await using var undone = await db.Database.BeginTransactionAsync();
        await SeedAsync(db, document, approved, calculated: true, Kept.OnceAYear);
        if (documents > 1)
        {
            await AddOthersAsync(db, document, documents - 1, rows: 10);
        }

        var (month, startedAt) = (document.PeriodKey.Value, approved.AddHours(3));
        var profile = new Application.Calculations.ModuleProfile();
        profile.RecordInputsScope(Application.Calculations.ModuleProfile.DocumentInputsScope);
        profile.RecordKeptNumbers(startedAt);
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, StartedAt, FinishedAt, Status, DocumentId, FullAsOfUtc, ModulesProfileJson)
            SELECT DISTINCT d.ProjectId, i.PeriodKey, {startedAt}, {startedAt}, N'Current', d.Id, {startedAt}, {profile.ToJson()}
              FROM doc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId
             WHERE i.PeriodKey = {month} AND i.TableDefId = {document.TableDefId};
            INSERT INTO calc.FormulaError (DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, ColumnDefId, FormulaDefId, Kind, ErrorCode, Since)
            SELECT i.DocumentId, i.PeriodKey, i.Id, i.TableDefId, r.Id, r.RowKey, f.ColumnDefId, f.Id, {FormulaError.BlockedKind}, {FormulaError.YearApprovedCode}, {startedAt}
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              JOIN cfg.FormulaDef AS f ON f.TableDefId = i.TableDefId
             WHERE i.PeriodKey = {month} AND i.TableDefId = {document.TableDefId};
            """);
        var runs = await db.CalculationRuns.Where(r => r.PeriodKey == month && r.ProjectId == document.ProjectId).Select(r => new { r.Id, r.DocumentId }).ToListAsync();
        Assert.Equal(documents, runs.Count);
        var ids = runs.Select(r => r.DocumentId!.Value).ToList();
        var (listBefore, namedBefore) = await PagesOf.SmallestAsync(db, NamedAsync);
        Assert.Equal(0, namedBefore);

        var own = runs.Single(r => r.DocumentId == document.DocumentId).Id;
        var (held, isHeld) = await PagesOf.SmallestAsync(db, () => KeptYearNumbers.HoldBackAsync(db, own, CancellationToken.None));
        Assert.NotNull(isHeld);
        foreach (var run in runs)
        {
            await KeptYearNumbers.HoldBackAsync(db, run.Id, CancellationToken.None);
        }

        Assert.All(await db.CalculationRuns.Where(r => r.PeriodKey == month && r.ProjectId == document.ProjectId).Select(r => r.FullAsOfUtc).ToListAsync(), at => Assert.Equal(approved, at));
        var (panel, freshness) = await PagesOf.SmallestAsync(
            db, () => new MethodologyStore(db).GetCalculationFreshnessAsync(document.DocumentId, month, null, CancellationToken.None));
        Assert.True(Assert.Single(freshness.FormulaRegistries).IsKept);
        var (list, named) = await PagesOf.SmallestAsync(db, NamedAsync);
        var seen = $"{documents} documents: moment of a run {held} pages, panel {panel}, list of the month {listBefore} without and {list} with kept numbers";
        output.WriteLine(seen);
        Assert.Equal(documents, named);

        // The list goes over the month of the whole database, so only what the kept numbers add is measured there.
        Assert.True(held <= Allowed && panel <= Allowed && list - listBefore <= Allowed, $"{seen}; allowed {Allowed}");

        Task<int> NamedAsync()
            => StaleResultsQuery.Documents(db, month).Where(r => ids.Contains(r.DocumentId)).Select(r => r.DocumentId).Distinct().CountAsync();
    }

    /// <summary>
    /// F419: the number of the open sheet is kept for May. The copy of the sheet was approved in January after the change and after a calculation with it, so it
    /// is not behind: only the open sheet is named, and after May has come back and the number is written, none.
    /// </summary>
    /// <param name="handedOn">The run before this one had kept the number too, so its moment was moved already.</param>
    /// <remarks>Mutation: without <c>FullCalculation.OnlyForKept</c> in the mark the copy is named, for good.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "F419")]
    public async Task A_kept_number_does_not_name_an_approved_copy_that_is_not_behind(bool handedOn)
    {
        var approved = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);
        var (before, startedAt) = (approved.AddHours(2), approved.AddHours(3));
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(rowCount: 1);
        await builder.AddPeriodAsync(document, new PeriodKey(document.PeriodKey.Value + 4));
        await using var db = builder.CreateContext();
        await using var undone = await db.Database.BeginTransactionAsync();
        await SeedAsync(db, document, approved, calculated: true, Kept.OnceAYear);

        var month = document.PeriodKey.Value;
        var original = await db.DocumentSheets.FirstOrDefaultAsync(s => s.DocumentId == document.DocumentId && s.SheetDefId == document.SheetDefId && s.CopyOfId == null);
        if (original is null)
        {
            original = new DocumentSheet(document.DocumentId, document.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
        }

        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();
        var state = new ApprovalState(document.DocumentId, document.SheetDefId, month, copy.Id);
        state.Submit(1, before.AddMinutes(30));
        state.Approve(1, before.AddMinutes(30));
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();

        var ofPrevious = new Application.Calculations.ModuleProfile();
        ofPrevious.RecordKeptNumbers(handedOn ? before : null);
        var profile = new Application.Calculations.ModuleProfile();
        profile.RecordNumbersSince(Application.Calculations.NumbersSince.AfterDocument(new(before, ofPrevious.ToJson(), Full: true), startedAt, []));
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, SheetCopyId, CreatedAt, ModifiedAt)
            SELECT i.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, i.DocumentId, i.TableDefId, {copy.Id}, i.CreatedAt, i.ModifiedAt
              FROM doc.TableInstance AS i WHERE i.PeriodKey = {month} AND i.Id = {document.TableInstanceId};
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, StartedAt, FinishedAt, Status, DocumentId, FullAsOfUtc)
            VALUES ({document.ProjectId}, {month}, {startedAt}, {startedAt}, N'Current', {document.DocumentId}, {(handedOn ? approved : before)});
            INSERT INTO calc.FormulaError (DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, ColumnDefId, FormulaDefId, Kind, ErrorCode, Since)
            SELECT i.DocumentId, i.PeriodKey, i.Id, i.TableDefId, r.Id, r.RowKey, f.ColumnDefId, f.Id, {FormulaError.BlockedKind}, {FormulaError.YearApprovedCode}, {startedAt}
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              JOIN cfg.FormulaDef AS f ON f.TableDefId = i.TableDefId
             WHERE i.PeriodKey = {month} AND i.Id = {document.TableInstanceId};
            """);
        var run = await db.CalculationRuns.Where(r => r.PeriodKey == month && r.DocumentId == document.DocumentId).Select(r => r.Id).SingleAsync();

        var moved = await KeptYearNumbers.HoldBackAsync(db, run, CancellationToken.None);
        Assert.Equal(handedOn ? approved : before, moved);
        Assert.Equal(approved, await db.CalculationRuns.Where(r => r.Id == run).Select(r => r.FullAsOfUtc).SingleAsync());
        profile.RecordKeptNumbers(startedAt, moved);
        Assert.Equal([true], await NamedAsync(profile, startedAt));

        // May has come back and the number is written. The next run, partial again, inherits the moved moment.
        await db.Database.ExecuteSqlAsync($"DELETE FROM calc.FormulaError WHERE DocumentId = {document.DocumentId} AND PeriodKey = {month}");
        var next = new Application.Calculations.ModuleProfile();
        next.RecordNumbersSince(Application.Calculations.NumbersSince.AfterDocument(new(startedAt, profile.ToJson()), startedAt.AddHours(1), []));
        Assert.Empty(await NamedAsync(next, startedAt.AddHours(1)));

        // Of each named sheet: whether only its number is kept.
        async Task<List<bool>> NamedAsync(Application.Calculations.ModuleProfile of, DateTime at)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET StartedAt = {at}, FinishedAt = {at}, ModulesProfileJson = {of.ToJson()} WHERE Id = {run}");
            var freshness = await new MethodologyStore(db).GetCalculationFreshnessAsync(document.DocumentId, month, null, CancellationToken.None);
            return [.. freshness.FormulaRegistries.Select(r => r.IsKept)];
        }
    }

    /// <summary>An approved sheet with a formula that reads a registry changed after the approval, and the first run of the month.</summary>
    private static async Task<long> SeedAsync(EcrDbContext db, TestDocument document, DateTime approved, bool calculated, Kept kept)
    {
        var registry = new RegistryDef(
            EcrCode.Create($"FRP{Guid.NewGuid():N}"[..12].ToUpperInvariant()), new LocalizedText(new Dictionary<string, string> { ["en"] = "price" }), isTemporal: false);
        registry.MarkDataChanged(approved.AddHours(1));
        db.RegistryDefs.Add(registry);
        var formula = new FormulaDef(document.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(document.ColumnDefIds[1]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, fieldPath: null));
        foreach (var row in document.RowIds)
        {
            foreach (var column in document.ColumnDefIds.Skip(1))
            {
                db.CellValues.Add(new CellValue(
                    new CellAddress(document.PeriodKey, row, column), document.TableDefId, new CellValueData { ValueNumeric = 1, IsCalculated = calculated }));
            }
        }

        var month = document.PeriodKey.Value + (kept == Kept.InTheMonth ? 0 : 4);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Layout = {kept is Kept.OnceAYear or Kept.InTheColumnOfJanuary} WHERE Id = {document.TemplateVersionId}");
        if (kept == Kept.InTheColumnOfJanuary)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET LayoutKind = {(byte)TableLayoutKind.MonthsInColumns} WHERE Id = {document.TableDefId}");
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET IsMonthColumn = 1, MonthNumber = 1 WHERE Id = {document.ColumnDefIds[1]}");
        }

        var state = new ApprovalState(document.DocumentId, document.SheetDefId, month);
        state.Submit(1, approved);
        state.Approve(1, approved);
        var content = await new ApprovedContentStore(db).CaptureAsync(document.SheetDefId, CancellationToken.None);
        state.HoldApprovedContent(content.BindingSetId, content.RowMark);
        db.ApprovalStates.Add(state);
        var run = new CalculationRun(document.ProjectId, month, null, approved.AddHours(2), document.DocumentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private static Task<int> AddOthersAsync(EcrDbContext db, TestDocument document, int documents, int rows)
        => db.Database.ExecuteSqlAsync(
            $"""
            SELECT TOP ({documents}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n INTO #d FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            SELECT TOP ({rows}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n INTO #r FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            CREATE TABLE #doc (Id bigint PRIMARY KEY);
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO #doc (Id)
            SELECT d.ProjectId, CONCAT(N'FRP_', d.Id, N'_', x.n), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d CROSS JOIN #d AS x WHERE d.Id = {document.DocumentId};
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, SubmittedAt, SubmittedByUserId, ApprovedAt, ApprovedByUserId)
            SELECT d.Id, s.SheetDefId, s.PeriodKey, s.Status, s.SubmittedAt, s.SubmittedByUserId, s.ApprovedAt, s.ApprovedByUserId
              FROM wf.ApprovalState AS s CROSS JOIN #doc AS d WHERE s.DocumentId = {document.DocumentId};
            CREATE TABLE #i (DocumentId bigint, Id bigint);
            INSERT INTO #i (DocumentId, Id) SELECT Id, NEXT VALUE FOR doc.TableInstanceSeq FROM #doc;
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT i.PeriodKey, m.Id, m.DocumentId, i.TableDefId, i.CreatedAt, i.ModifiedAt
              FROM #i AS m CROSS JOIN doc.TableInstance AS i WHERE i.PeriodKey = {document.PeriodKey.Value} AND i.Id = {document.TableInstanceId};
            CREATE TABLE #row (InstanceId bigint, n int, Id bigint);
            INSERT INTO #row (InstanceId, n, Id) SELECT i.Id, r.n, NEXT VALUE FOR doc.TableRowSeq FROM #i AS i CROSS JOIN #r AS r;
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            SELECT {document.PeriodKey.Value}, m.Id, m.InstanceId, CONCAT(N'F', m.n), m.n, SYSUTCDATETIME() FROM #row AS m;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT {document.PeriodKey.Value}, m.Id, c.Id, c.TableDefId, 1, 1, 0
              FROM #row AS m CROSS JOIN cfg.ColumnDef AS c WHERE c.TableDefId = {document.TableDefId} AND c.Id <> {document.ColumnDefIds[0]};
            DROP TABLE #d, #r, #doc, #i, #row;
            """);

    private static Task<int> StatisticsAsync(EcrDbContext db, string statement)
#pragma warning disable EF1002 // Constants of the test.
        => db.Database.ExecuteSqlRawAsync(string.Concat(Tables.Select(t => statement.Replace("{0}", t, StringComparison.Ordinal))));
#pragma warning restore EF1002
}
