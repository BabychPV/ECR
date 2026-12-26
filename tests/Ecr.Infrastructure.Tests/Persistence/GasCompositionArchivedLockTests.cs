using Ecr.Application.Errors;
using Ecr.Application.GasComposition;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F226: a closed or approved month goes on locking the gas composition after its year was moved to the archive, and the question reads the
/// months, not every result.
/// </summary>
/// <remarks>
/// Mutations in <c>GasCompositionStore</c>: take <c>arc.CalculationResult</c> out of <c>OtherLocksAsync</c> - the cases of a methodology are red; take
/// <c>arc.TableInstance</c> out - the cases of a formula are red.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "D-476")]
public sealed class GasCompositionArchivedLockTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int SetUpSeconds = 300;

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
        await db.Database.ExecuteSqlAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {doc.ProjectId}, @FromPeriodKey = {period}, @ToPeriodKey = {period};");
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
            await db.Database.ExecuteSqlAsync($"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @FromPeriodKey = {period}, @ToPeriodKey = {period};");
        }

        Assert.Equal(expected, await LockedAsync(registry));
    }

    /// <summary>
    /// 200 documents with twelve months of 200 results each, six months approved. The documents that read the list come last, so a look for the
    /// first one passes all the others.
    /// </summary>
    [Fact]
    public async Task The_question_reads_the_months_and_not_every_result()
    {
        const int most = 20_000;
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
        await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        try
        {
            // In portions: the log of the shared test database has a ceiling (TestDatabaseSizeTests).
            for (var portion = 0; portion < 20; portion++)
            {
                await DocumentsAsync(db, doc, portion < 8 ? other : reads);
            }

            Assert.Equal(480_000, await db.CalculationResults.CountAsync(r => r.MethodologyVersionId == reads || r.MethodologyVersionId == other));
            await db.Database.ExecuteSqlAsync($"UPDATE STATISTICS calc.CalculationResult; UPDATE STATISTICS wf.ApprovalState; UPDATE STATISTICS calc.CalculationRun;");

            var cost = new StatementCost();
            await using var read = cost.Context(sql.ConnectionString);
            var store = new GasCompositionStore(read);
            await store.ListLockedPeriodsAsync([registry], CancellationToken.None);
            var (warm, commands) = (cost.Reads, cost.Commands);
            var locked = await store.ListLockedPeriodsAsync([registry], CancellationToken.None);
            var pages = cost.Reads - warm;

            output.WriteLine($"480,000 results, 200 documents: {cost.Commands - commands} commands, {pages} pages");
            Assert.Equal(
                Enumerable.Range(1, 6).Select(m => ((doc.PeriodKey.Value / 100 * 100) + m, GasLockedPeriod.Approved)),
                locked.Select(p => (p.PeriodKey, p.Reason)));
            Assert.InRange(cost.Commands - commands, 1, 4);
            Assert.InRange(pages, 1, most);
        }
        finally
        {
            await RemoveDocumentsAsync(db, doc);
        }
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

    /// <summary>Ten documents: a current run with 200 results in every month, the sheet approved in the first six.</summary>
    private static async Task DocumentsAsync(EcrDbContext db, TestDocument doc, int version)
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
             CROSS JOIN (SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects) AS n
             CROSS JOIN (SELECT MIN(Id) AS Id FROM uom.Unit) AS u
             WHERE d.ProjectId = {doc.ProjectId} AND d.BusinessKey LIKE {like};
            CHECKPOINT;
            """);
    }

    /// <summary>The database is shared: so many results would change what the tests after this one measure.</summary>
    private static Task RemoveDocumentsAsync(EcrDbContext db, TestDocument doc)
        => db.Database.ExecuteSqlAsync($"""
            DECLARE @ids TABLE (Id bigint NOT NULL PRIMARY KEY);
            WHILE 1 = 1
            BEGIN
                DELETE FROM @ids;
                INSERT INTO @ids (Id) SELECT TOP (10) Id FROM doc.Document WHERE ProjectId = {doc.ProjectId} AND Id <> {doc.DocumentId};
                IF @@ROWCOUNT = 0 BREAK;
                DELETE x FROM calc.CalculationResult AS x JOIN @ids AS i ON i.Id = x.DocumentId;
                DELETE x FROM calc.CalculationRun AS x JOIN @ids AS i ON i.Id = x.DocumentId;
                DELETE x FROM wf.ApprovalState AS x JOIN @ids AS i ON i.Id = x.DocumentId;
                DELETE x FROM doc.Document AS x JOIN @ids AS i ON i.Id = x.Id;
                CHECKPOINT;
            END;
            """);
}
