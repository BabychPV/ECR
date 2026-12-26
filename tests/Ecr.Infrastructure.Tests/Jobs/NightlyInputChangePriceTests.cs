// tests/Ecr.Infrastructure.Tests/Jobs/NightlyInputChangePriceTests.cs
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// The question "what changed for this document" reads the document and the documents it reads from, however many others stand beside them.
/// Without a fixed way in, the server began with every document of the database and read all current runs of its project for each: 30 s of
/// the processor, and the press on "Recalculate" ended in a timeout.
/// </summary>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class NightlyInputChangePriceTests(SqlServerFixture sql, ITestOutputHelper output)
    : IClassFixture<SqlServerFixture>
{
    private const int Few = 100;

    private const int Many = 3000;

    /// <summary>Pages of one question; what the document itself and one source need is below a hundred.</summary>
    private const long Allowed = 300;

    /// <summary>What the pages may grow by when the others are thirty times more: a level of an index per seek.</summary>
    private const long AllowedGrowth = 100;

    private static readonly DateTime Before = new(2071, 2, 10, 8, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime Since = new(2072, 2, 10, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>The others have runs, a journal, approvals and tables of twelve months; nothing of it is an input of the asked document.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task The_pages_do_not_grow_with_the_other_documents(bool night, bool reads)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var consumer = await builder.BuildAsync();
        var source = await builder.BuildAsync();
        for (var month = 1; month <= 12; month++)
        {
            await builder.AddPeriodAsync(source, new(((source.PeriodKey.Value / 100) * 100) + month));
        }

        var probe = new NightlyInputProbe(
            consumer.ProjectId, consumer.DocumentId, Since, [consumer.TemplateVersionId], reads ? [source.DocumentId] : []);
        await AddOthersAsync(source, 1, Few);
        var few = await PagesAsync(probe, night);
        await AddOthersAsync(source, Few + 1, Many);
        var many = await PagesAsync(probe, night);

        output.WriteLine($"others {Few}: {few} pages; others {Many}: {many} pages");
        Assert.True(
            many <= Allowed && many - few <= AllowedGrowth,
            $"pages beside {Few} other documents {few}, beside {Many} {many}");
    }

    private async Task AddOthersAsync(TestDocument source, int from, int to)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        await db.Database.ExecuteSqlAsync(
            $"""
            DECLARE @others TABLE (Id bigint NOT NULL PRIMARY KEY);
            INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO @others
            SELECT d.ProjectId, CONCAT(N'OTHER', n.i, N'_', d.Id), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP ({to}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
             WHERE d.Id = {source.DocumentId} AND n.i >= {from};

            INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT p.ProjectId, p.PeriodKey, o.Id, N'Current', {Before}, {Before}
              FROM @others AS o CROSS JOIN doc.Period AS p
             WHERE p.ProjectId = {source.ProjectId};

            INSERT aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
            SELECT DATEADD(DAY, 1, {Since}), p.PeriodKey, o.Id, 1, N'R1', 1, N'1', N'2', 1, N'UserEdit'
              FROM @others AS o CROSS JOIN doc.Period AS p
             WHERE p.ProjectId = {source.ProjectId};

            INSERT wf.ApprovalEvent (DocumentId, SheetDefId, PeriodKey, FromStatus, ToStatus, Action, At)
            SELECT o.Id, {source.SheetDefId}, p.PeriodKey, 3, 1, 3, DATEADD(DAY, 1, {Since})
              FROM @others AS o CROSS JOIN doc.Period AS p
             WHERE p.ProjectId = {source.ProjectId};

            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT p.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, o.Id, t.TableDefId, {Before}, {Before}
              FROM @others AS o CROSS JOIN doc.Period AS p
             CROSS JOIN (SELECT MIN(TableDefId) AS TableDefId FROM doc.TableInstance WHERE DocumentId = {source.DocumentId}) AS t
             WHERE p.ProjectId = {source.ProjectId};

            UPDATE STATISTICS doc.Document; UPDATE STATISTICS calc.CalculationRun; UPDATE STATISTICS aud.CellChange;
            UPDATE STATISTICS wf.ApprovalEvent; UPDATE STATISTICS doc.TableInstance;
            """);
    }

    /// <summary>Nothing concerns the document, so every branch is asked.</summary>
    private async Task<long> PagesAsync(NightlyInputProbe probe, bool night)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        await db.Database.OpenConnectionAsync();
        Assert.Null(await AskAsync(db, probe, night));

        // The session also counts what the server reads for itself when it makes a plan: the lowest of three is the question.
        var pages = long.MaxValue;
        for (var time = 0; time < 3; time++)
        {
            var before = await SoFarAsync(db);
            Assert.Null(await AskAsync(db, probe, night));
            pages = Math.Min(pages, await SoFarAsync(db) - before);
        }

        return pages;
    }

    private static async Task<long> SoFarAsync(EcrDbContext db)
        => (await db.Database
            .SqlQuery<long>($"SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID")
            .ToListAsync()).Single();

    private static async Task<NightlyReason?> AskAsync(EcrDbContext db, NightlyInputProbe probe, bool night)
        => night
            ? Assert.Single(await NightlyPassChanges.FirstChangesAsync(db, [probe], CancellationToken.None))
            : await NightlyInputChangeQuery.FirstChangeAsync(db, probe, CancellationToken.None);
}
