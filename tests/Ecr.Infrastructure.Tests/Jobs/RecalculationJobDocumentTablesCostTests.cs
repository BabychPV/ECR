// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationJobDocumentTablesCostTests.cs
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F150: a press asks which tables and template versions a document has. The months of other projects are none of its business, and a plan the
/// server made while the database was nearly empty is kept when it is full.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage4)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class RecalculationJobDocumentTablesCostTests(SqlServerFixture sql)
{
    /// <summary>
    /// The pages of one seek, from the root of an index to its leaf. A small index has two levels, one of millions of rows four; the size of the
    /// database adds nothing else, so the bound is a number of seeks times this. Measured with 300, 3,000 and 30,000 documents of others: 2 to 4.
    /// </summary>
    private const int PagesOfASeek = 4;

    /// <summary>
    /// A plan made for many rows asks for the next keys ahead (prefetch) and so makes each seek twice: the same statement, 14 pages with the statistics
    /// of small tables and 26 with those of large ones. Which one the server takes depends on the tests before this one; neither reads what
    /// is not of the document.
    /// </summary>
    private const int TimesOfASeek = 2;

    /// <summary>
    /// Other projects come with twenty years and hundreds, then thousands of documents: the tables of the first document cost a seek for the
    /// document, for the months of its project, for each of these months, and for the table, its sheet and its version. Read by a scan, 300
    /// documents of others cost more than 100 pages, and 3,000 ten times that.
    /// </summary>
    [Fact]
    public async Task The_tables_of_a_document_cost_no_more_with_another_project()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        await builder.AddPeriodInstanceAsync(document, new Ecr.Domain.ValueObjects.PeriodKey(document.PeriodKey.Value + 1));

        int months;
        await using (var db = builder.CreateContext())
        {
            months = await db.Periods.CountAsync(p => p.ProjectId == document.ProjectId);
        }

        var alone = await PagesAsync(document);
        await AddOtherProjectAsync(builder, documents: 300);
        var hundreds = await PagesAsync(document);
        await AddOtherProjectAsync(builder, documents: 2_700);
        var thousands = await PagesAsync(document);

        var mostTables = (2 + months) * PagesOfASeek * TimesOfASeek;
        var mostVersions = (2 + months + 3) * PagesOfASeek * TimesOfASeek;
        (long Versions, long Tables)[] all = [alone, hundreds, thousands];
        Assert.True(
            all.All(p => p.Versions <= mostVersions && p.Tables <= mostTables),
            $"Pages of one document with {months} months, its tables with their versions (at most {mostVersions}) and its tables (at most {mostTables}): "
            + $"alone {alone.Versions} and {alone.Tables}, next to a project of twenty years and 300 documents {hundreds.Versions} and {hundreds.Tables}, "
            + $"next to 2,700 more {thousands.Versions} and {thousands.Tables}.");
    }

    private static async Task AddOtherProjectAsync(TestDocumentBuilder builder, int documents)
    {
        var other = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            DECLARE @n TABLE (n int PRIMARY KEY);
            INSERT INTO @n (n) SELECT TOP ({documents}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_columns;
            INSERT INTO doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
            SELECT p.ProjectId, y.n * 100 + m.n, m.n, DATEFROMPARTS(y.n, m.n, 1), EOMONTH(DATEFROMPARTS(y.n, m.n, 1)), p.State, p.ComputedOpenAt,
                   p.ComputedGraceAt, p.ComputedCloseAt, p.StateChangedAt
              FROM doc.Period AS p
              CROSS JOIN (SELECT n + 2025 AS n FROM @n WHERE n <= 20) AS y
              CROSS JOIN (SELECT n FROM @n WHERE n <= 12) AS m
             WHERE p.ProjectId = {other.ProjectId} AND p.PeriodKey = {other.PeriodKey.Value} AND y.n * 100 + m.n <> p.PeriodKey;
            CREATE TABLE #doc (Id bigint PRIMARY KEY);
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO #doc (Id)
            SELECT d.ProjectId, CONCAT(N'OTHER_', d.Id, N'_', n.n), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d CROSS JOIN @n AS n
             WHERE d.Id = {other.DocumentId};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT 202600 + m.n, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, i.TableDefId, i.CreatedAt, i.ModifiedAt
              FROM #doc AS d CROSS JOIN (SELECT n FROM @n WHERE n <= 12) AS m CROSS JOIN doc.TableInstance AS i
             WHERE i.DocumentId = {other.DocumentId};
            """);
    }

    private async Task<(long Versions, long Tables)> PagesAsync(TestDocument document)
    {
        await using var db = sql.CreateContext();
        await db.Database.OpenConnectionAsync();

        // The first run of a statement also pays for its plan.
        var tables = await RecalculationJob.DocumentTablesAsync(db, document.DocumentId, CancellationToken.None);
        Assert.Equal([document.TableDefId], tables.Select(t => t.TableDefId));
        Assert.Equal([document.TemplateVersionId], tables.Select(t => t.TemplateVersionId));
        Assert.Equal([document.TableDefId], await TablesAsync(db, document.DocumentId));

        // A later run pays for a plan again when the statistics have changed since, and the session counts these pages too: 116 and not 26. The
        // cheapest of three is the price; a statement that reads the months of others reads them in each run.
        var least = (Versions: long.MaxValue, Tables: long.MaxValue);
        for (var run = 0; run < 3; run++)
        {
            var start = await SessionPagesAsync(db);
            await RecalculationJob.DocumentTablesAsync(db, document.DocumentId, CancellationToken.None);
            var versions = await SessionPagesAsync(db);
            await TablesAsync(db, document.DocumentId);
            var end = await SessionPagesAsync(db);
            least = (Math.Min(least.Versions, versions - start), Math.Min(least.Tables, end - versions));
        }

        return least;
    }

    private static Task<List<int>> TablesAsync(EcrDbContext db, long documentId)
        => RecalculationJob.DocumentInstancesQuery(db, documentId).Select(i => i.TableDefId).Distinct().ToListAsync();

    private static Task<long> SessionPagesAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
}
