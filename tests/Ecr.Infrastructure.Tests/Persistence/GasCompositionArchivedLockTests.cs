using System.Data.Common;
using Ecr.Application.Errors;
using Ecr.Application.GasComposition;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F226: a closed or approved month goes on locking the gas composition after its year was moved to the archive, and the question reads the
/// months, not every result.
/// </summary>
/// <remarks>
/// Mutations in <c>GasCompositionStore</c>: take <c>arc.CalculationResult</c> out of <c>OtherLocksAsync</c> - the cases of a methodology are red; take
/// <c>arc.TableInstance</c> out - the cases of a formula are red; put every version into <c>@used</c> without the look at the results - the two
/// lists nobody used are over the ceiling; look for the approval document by document - the used lists are over it because of the other project.
/// <para>A database of its own: 480 000 results are too many for the log of the shared one.</para>
/// </remarks>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "D-476")]
public sealed class GasCompositionArchivedLockTests(SqlServerFixture sql, ITestOutputHelper output)
    : IClassFixture<SqlServerFixture>
{
    private const int SetUpSeconds = 300;

    /// <summary>
    /// A question takes a few thousand pages; a look at every document of every month for each version, or at the approvals of every document of
    /// the other projects, takes tens of thousands.
    /// </summary>
    private const int MostPages = 10_000;

    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>The same months are locked before the move, after it and after the return; an open month nobody approved is not.</summary>
    [Theory]
    [InlineData(204301, false, PeriodState.Closed, false, GasLockedPeriod.Closed)]
    [InlineData(204302, false, PeriodState.Open, true, GasLockedPeriod.Approved)]
    [InlineData(204303, false, PeriodState.Open, false, null)]
    [InlineData(204304, true, PeriodState.Closed, false, GasLockedPeriod.Closed)]
    [InlineData(204305, true, PeriodState.Open, true, GasLockedPeriod.Approved)]
    [InlineData(204306, true, PeriodState.Open, false, null)]
    public async Task A_month_in_the_archive_locks_as_before(int period, bool byFormula, PeriodState state, bool approve, string? reason)
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: period, rowCount: 1, ct: CancellationToken.None);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(SetUpSeconds);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({period}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 10.5, 0, 0);
            """);
        var registry = byFormula ? await ReadByFormulaAsync(db, doc) : await ReadByMethodologyAsync(db, doc);
        await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, state));
        if (approve)
        {
            var approval = new ApprovalState(doc.DocumentId, doc.SheetDefId, period);
            approval.Submit(1, Now);
            approval.Approve(1, Now);
            db.ApprovalStates.Add(approval);
            await db.SaveChangesAsync();
        }

        (int, string)[] expected = reason is null ? [] : [(period, reason)];
        Assert.Equal(expected, await LockedAsync(registry));

        await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id = {doc.ProjectId};");
        await db.Database.ExecuteSqlAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");
        try
        {
            Assert.False(await db.TableInstances.AnyAsync(i => i.DocumentId == doc.DocumentId), "The tables are still live.");
            Assert.False(await db.CalculationResults.AnyAsync(r => r.DocumentId == doc.DocumentId && r.PeriodKey == period
                && db.CalculationRuns.Any(run => run.Id == r.CalculationRunId && run.Status == "Current")), "The results are still live.");

            await using var read = sql.CreateContext();
            var locked = await new GasCompositionStore(read).ListLockedPeriodsAsync([registry], CancellationToken.None);

            Assert.Equal(expected, locked.Select(p => (p.PeriodKey, p.Reason)));
            var edit = new GasDateRange(DateOnly.MinValue, null);
            if (reason is null)
            {
                GasCompositionRules.RequireUnlocked(edit, locked);
            }
            else
            {
                // The refusal names the month with its year; its text says that a closed or approved calculation used it and what to do next.
                var refusal = Assert.Throws<BusinessRuleException>(() => GasCompositionRules.RequireUnlocked(edit, locked));
                Assert.Contains(Assert.Single(locked).Label, refusal.Message, StringComparison.Ordinal);
                Assert.Contains("2043", refusal.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");
        }

        Assert.Equal(expected, await LockedAsync(registry));
    }

    /// <summary>
    /// H07: an open month in the archive with the table of a sheet copy, whose formula reads the list. The copy has its own approval: with it the
    /// month is locked before the move, in the archive and after the return; with the approval of the original sheet it is not.
    /// </summary>
    /// <remarks>
    /// Mutation in <c>OtherLocksAsync</c>: compare the approval by <c>SheetDefId</c> alone - the case of the original is red; ask for
    /// <c>SheetCopyId IS NULL</c> alone - the case of the copy is red.
    /// </remarks>
    [Theory]
    [InlineData(204308, true)]
    [InlineData(204309, false)]
    public async Task A_month_in_the_archive_is_locked_by_the_approval_of_the_copy_that_reads_the_list(int period, bool approveCopy)
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: period, rowCount: 1, ct: CancellationToken.None);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(SetUpSeconds);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({period}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 10.5, 0, 0);
            """);
        var original = await db.DocumentSheets.SingleOrDefaultAsync(s => s.DocumentId == doc.DocumentId && s.CopyOfId == null);
        if (original is null)
        {
            original = new DocumentSheet(doc.DocumentId, doc.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
        }

        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.TableInstances.Where(i => i.DocumentId == doc.DocumentId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.SheetCopyId, copy.Id)));

        var registry = await ReadByFormulaAsync(db, doc);
        await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        var approval = new ApprovalState(doc.DocumentId, doc.SheetDefId, period, approveCopy ? copy.Id : null);
        approval.Submit(1, Now);
        approval.Approve(1, Now);
        db.ApprovalStates.Add(approval);
        await db.SaveChangesAsync();

        (int, string)[] expected = approveCopy ? [(period, GasLockedPeriod.Approved)] : [];
        Assert.Equal(expected, await LockedAsync(registry));

        await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id = {doc.ProjectId};");
        await db.Database.ExecuteSqlAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");
        try
        {
            Assert.False(await db.TableInstances.AnyAsync(i => i.DocumentId == doc.DocumentId), "The tables are still live.");
            Assert.Equal(expected, await LockedAsync(registry));
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");
        }

        Assert.Equal(expected, await LockedAsync(registry));
    }

    /// <summary>
    /// H05: an approved month with a formula that reads the list comes back from the archive while the question runs: its tables were not among
    /// the live ones when those were asked, and are no longer in the archive when that is asked. The month is locked all the same, so the
    /// composition its number was approved with is not changed.
    /// </summary>
    [Fact]
    public async Task A_month_that_comes_back_while_the_question_runs_is_still_locked()
    {
        const int period = 204307;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: period, rowCount: 1, ct: CancellationToken.None);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(SetUpSeconds);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({period}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 10.5, 0, 0);
            """);
        var registry = await ReadByFormulaAsync(db, doc);
        await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        var approval = new ApprovalState(doc.DocumentId, doc.SheetDefId, period);
        approval.Submit(1, Now);
        approval.Approve(1, Now);
        db.ApprovalStates.Add(approval);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id = {doc.ProjectId};");
        await db.Database.ExecuteSqlAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");

        var comesBack = new BeforeTheArchiveIsAsked(async () =>
        {
            await using var other = sql.CreateContext();
            other.Database.SetCommandTimeout(SetUpSeconds);
            await other.Database.ExecuteSqlAsync(
                $"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");
        });
        try
        {
            await using var read = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(comesBack).Options);

            var locked = await new GasCompositionStore(read).ListLockedPeriodsAsync([registry], CancellationToken.None);

            Assert.True(comesBack.Done, "The year did not come back between the two questions.");
            Assert.True(await db.TableInstances.AnyAsync(i => i.DocumentId == doc.DocumentId), "The tables did not come back.");
            Assert.Equal([(period, GasLockedPeriod.Approved)], locked.Select(p => (p.PeriodKey, p.Reason)));
        }
        finally
        {
            if (!comesBack.Done)
            {
                await db.Database.ExecuteSqlAsync(
                    $"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");
            }
        }
    }

    /// <summary>
    /// 200 documents with twelve months of 200 results each, six months approved. The documents that read the list come last, so a look for the
    /// first one passes all the others. Another project has 1 000 documents approved in the same six months and no result: it adds next to nothing.
    /// </summary>
    [Fact]
    public async Task The_question_reads_the_months_and_not_every_result()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(ct: CancellationToken.None);
        for (var month = 2; month <= 12; month++)
        {
            await builder.AddPeriodAsync(doc, new PeriodKey((doc.PeriodKey.Value / 100 * 100) + month));
        }

        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(SetUpSeconds);
        var registry = await RegistryAsync(db);
        var reads = await MethodologyAsync(db);
        var other = await MethodologyAsync(db);
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(reads, "F1", registry, "X"));
        await db.SaveChangesAsync();
        var unused = await ReadByVersionsAsync(db, 10);
        var amongTen = await ReadByVersionsAsync(db, 9);
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(reads, "F1", amongTen, "X"));
        await db.SaveChangesAsync();
        var foreign = await builder.BuildAsync(ct: CancellationToken.None);
        for (var month = 2; month <= 12; month++)
        {
            await builder.AddPeriodAsync(foreign, new PeriodKey((foreign.PeriodKey.Value / 100 * 100) + month));
        }

        await db.Periods.Where(p => p.ProjectId == doc.ProjectId || p.ProjectId == foreign.ProjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        try
        {
            // In portions: the log of a test database has a ceiling (TestDatabaseSizeTests).
            for (var portion = 0; portion < 20; portion++)
            {
                await DocumentsAsync(db, doc, portion < 8 ? other : reads);
            }

            await ApprovedDocumentsAsync(db, foreign, 1_000);

            Assert.Equal(480_000, await db.CalculationResults.CountAsync(r => r.MethodologyVersionId == reads || r.MethodologyVersionId == other));
            await db.Database.ExecuteSqlAsync($"UPDATE STATISTICS calc.CalculationResult; UPDATE STATISTICS wf.ApprovalState; UPDATE STATISTICS calc.CalculationRun;");

            var approved = Enumerable.Range(1, 6).Select(m => ((doc.PeriodKey.Value / 100 * 100) + m, GasLockedPeriod.Approved)).ToList();
            await AskAsync("one version", registry, approved);
            await AskAsync("ten versions, one of them used", amongTen, approved);
            await AskAsync("ten versions, none of them used", unused, []);
        }
        finally
        {
            await RemoveDocumentsAsync(db, foreign);
            await RemoveDocumentsAsync(db, doc);
        }
    }

    /// <summary>
    /// 200 documents with twelve closed months in the archive. A list with ten versions that nobody used has nothing to look for in them, neither
    /// in the archive nor document by document among the live results, where these months have none.
    /// </summary>
    [Fact]
    public async Task Archived_months_are_not_searched_again_for_each_version_and_document()
    {
        const int first = 204401;
        const int last = 204412;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, first, last);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: first, rowCount: 1, ct: CancellationToken.None);
        for (var period = first + 1; period <= last; period++)
        {
            await builder.AddPeriodInstanceAsync(doc, new PeriodKey(period));
        }

        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(SetUpSeconds);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT w.PeriodKey, w.Id, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 10.5, 0, 0
              FROM doc.TableRow AS w
              JOIN doc.TableInstance AS i ON i.PeriodKey = w.PeriodKey AND i.Id = w.TableInstanceId
             WHERE i.DocumentId = {doc.DocumentId};
            """);
        var unused = await ReadByVersionsAsync(db, 10);
        var amongTen = await ReadByVersionsAsync(db, 9);
        var reads = await MethodologyAsync(db);
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(reads, "F1", amongTen, "X"));
        await db.SaveChangesAsync();
        try
        {
            for (var portion = 0; portion < 20; portion++)
            {
                await DocumentsAsync(db, doc, reads, results: 1);
            }

            await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Closed));
            await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id = {doc.ProjectId};");
            await db.Database.ExecuteSqlAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {first}, @ToPeriodKey = {last};");
            try
            {
                Assert.False(
                    await db.CalculationResults.AnyAsync(r => r.MethodologyVersionId == reads && r.PeriodKey >= first && r.PeriodKey <= last),
                    "The results are still live.");
                await AskAsync("ten versions, one of them used, archived months", amongTen, [.. Enumerable.Range(first, 12).Select(p => (p, GasLockedPeriod.Closed))]);
                await AskAsync("ten versions, none of them used, archived months", unused, []);
            }
            finally
            {
                await db.Database.ExecuteSqlAsync($"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {first}, @ToPeriodKey = {last};");
            }
        }
        finally
        {
            await RemoveDocumentsAsync(db, doc);
        }
    }

    /// <summary>The second question is measured: the first one also compiles the statements.</summary>
    private async Task AskAsync(string what, int registry, IReadOnlyCollection<(int, string)> expected)
    {
        var cost = new StatementCost();
        await using var read = cost.Context(sql.ConnectionString);
        var store = new GasCompositionStore(read);
        await store.ListLockedPeriodsAsync([registry], CancellationToken.None);
        var (warm, commands) = (cost.Reads, cost.Commands);
        var locked = await store.ListLockedPeriodsAsync([registry], CancellationToken.None);
        var pages = cost.Reads - warm;

        output.WriteLine($"{what}: {cost.Commands - commands} commands, {pages} pages");
        Assert.Equal(expected, locked.Select(p => (p.PeriodKey, p.Reason)));
        Assert.InRange(cost.Commands - commands, 1, 4);
        Assert.InRange(pages, 1, MostPages);
    }

    /// <summary>A list that so many methodology versions read, none of them with a result.</summary>
    private static async Task<int> ReadByVersionsAsync(EcrDbContext db, int versions)
    {
        var registry = await RegistryAsync(db);
        for (var i = 0; i < versions; i++)
        {
            db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(await MethodologyAsync(db), "F1", registry, "X"));
        }

        await db.SaveChangesAsync();
        return registry;
    }

    private async Task<List<(int, string)>> LockedAsync(int registry)
    {
        await using var db = sql.CreateContext();
        return [.. (await new GasCompositionStore(db).ListLockedPeriodsAsync([registry], CancellationToken.None)).Select(p => (p.PeriodKey, p.Reason))];
    }

    private static async Task<int> ReadByMethodologyAsync(EcrDbContext db, TestDocument doc)
    {
        var registry = await RegistryAsync(db);
        var version = await MethodologyAsync(db);
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version, "F1", registry, "X"));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES ({doc.ProjectId}, {doc.PeriodKey.Value}, {doc.DocumentId}, N'Current', {Now}, {Now});
            INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId, Kind)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, {doc.PeriodKey.Value}, SCOPE_IDENTITY(), {version}, {doc.DocumentId}, N'R1', N'OUT', 1.5, MIN(u.Id), 0
              FROM uom.Unit AS u;
            """);
        return registry;
    }

    private static async Task<int> ReadByFormulaAsync(EcrDbContext db, TestDocument doc)
    {
        var registry = await RegistryAsync(db);
        var formula = new FormulaDef(doc.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(doc.ColumnDefIds[1]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry, "X"));
        await db.SaveChangesAsync();
        return registry;
    }

    private static async Task<int> RegistryAsync(EcrDbContext db)
    {
        var registry = new RegistryDef(EcrCode.Create($"GA{Tag()}"), Text("list"), false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        return registry.Id;
    }

    private static async Task<int> MethodologyAsync(EcrDbContext db)
    {
        var methodology = new Methodology(EcrCode.Create($"GA_{Tag()}"), Text("method"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        return version.Id;
    }

    private static string Tag() => Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Ten documents: a current run with so many results in every month, the sheet approved in the first six.</summary>
    private static async Task DocumentsAsync(EcrDbContext db, TestDocument doc, int version, int results = 200)
    {
        var prefix = $"GA{Tag()}";
        var like = prefix + "%";
        var half = (doc.PeriodKey.Value / 100 * 100) + 6;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT({prefix}, N'_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP (10) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects) AS n
             WHERE d.Id = {doc.DocumentId};

            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            SELECT d.Id, {doc.SheetDefId}, p.PeriodKey, 2, {Now}
              FROM doc.Document AS d
              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
             WHERE d.ProjectId = {doc.ProjectId} AND d.BusinessKey LIKE {like} AND p.PeriodKey <= {half};

            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT d.ProjectId, p.PeriodKey, d.Id, N'Current', {Now}, {Now}
              FROM doc.Document AS d
              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
             WHERE d.ProjectId = {doc.ProjectId} AND d.BusinessKey LIKE {like};

            INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId, Kind)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.PeriodKey, r.Id, {version}, r.DocumentId, CONCAT(N'R', n.i), N'OUT', 1, u.Id, 0
              FROM calc.CalculationRun AS r
              JOIN doc.Document AS d ON d.Id = r.DocumentId
             CROSS JOIN (SELECT TOP ({results}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects) AS n
             CROSS JOIN (SELECT MIN(Id) AS Id FROM uom.Unit) AS u
             WHERE d.ProjectId = {doc.ProjectId} AND d.BusinessKey LIKE {like};
            CHECKPOINT;
            """);
    }

    /// <summary>So many documents without a run, the sheet approved in the first six months.</summary>
    private static Task<int> ApprovedDocumentsAsync(EcrDbContext db, TestDocument doc, int documents)
    {
        var half = (doc.PeriodKey.Value / 100 * 100) + 6;
        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT(N'GF_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP ({documents}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns) AS n
             WHERE d.Id = {doc.DocumentId};

            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            SELECT d.Id, {doc.SheetDefId}, p.PeriodKey, 2, {Now}
              FROM doc.Document AS d
              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
             WHERE d.ProjectId = {doc.ProjectId} AND d.Id <> {doc.DocumentId} AND p.PeriodKey <= {half};
            """);
    }

    /// <summary>Does something once, right before the command that asks the archive.</summary>
    private sealed class BeforeTheArchiveIsAsked(Func<Task> act) : DbCommandInterceptor
    {
        public bool Done { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Done && command.CommandText.Contains("arc.CalculationResult", StringComparison.Ordinal))
            {
                await act();
                Done = true;
            }

            return result;
        }
    }

    /// <summary>So many results would change what the tests after this one measure.</summary>
    private static Task<int> RemoveDocumentsAsync(EcrDbContext db, TestDocument doc)
        => db.Database.ExecuteSqlAsync($"""
            DECLARE @ids TABLE (Id bigint NOT NULL PRIMARY KEY);
            WHILE 1 = 1
            BEGIN
                DELETE FROM @ids;
                INSERT INTO @ids (Id) SELECT TOP (5) Id FROM doc.Document WHERE ProjectId = {doc.ProjectId} AND Id <> {doc.DocumentId};
                IF @@ROWCOUNT = 0 BREAK;
                DELETE x FROM calc.CalculationResult AS x JOIN @ids AS i ON i.Id = x.DocumentId;
                DELETE x FROM calc.CalculationRun AS x JOIN @ids AS i ON i.Id = x.DocumentId;
                DELETE x FROM wf.ApprovalState AS x JOIN @ids AS i ON i.Id = x.DocumentId;
                DELETE x FROM doc.Document AS x JOIN @ids AS i ON i.Id = x.Id;
                CHECKPOINT;
            END;
            """);
}
