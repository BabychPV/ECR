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
    /// <summary>Documents of the other project, each with a table in every month of a year.</summary>
    private const int OtherDocuments = 300;

    /// <summary>One document of one table has a few months: a seek for each, and one for its table, sheet and version.</summary>
    private const long MostPages = 80;

    /// <summary>
    /// Another project comes with twenty years and hundreds of documents: the tables of the first document cost what they did, by the plan
    /// made before.
    /// </summary>
    [Fact]
    public async Task The_tables_of_a_document_cost_no_more_with_another_project()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        await builder.AddPeriodInstanceAsync(document, new Ecr.Domain.ValueObjects.PeriodKey(document.PeriodKey.Value + 1));

        var before = await PagesAsync(document);
        await AddOtherProjectAsync(builder);

        var after = await PagesAsync(document);
        var numbers = $"Pages of one document: its tables with their versions {before.Versions}, its tables {before.Tables}; "
                      + $"with another project of twenty years and {OtherDocuments} documents {after.Versions} and {after.Tables}.";

        Assert.True(after.Versions <= before.Versions + 4 && after.Tables <= before.Tables + 4, numbers);
        Assert.True(after.Versions <= MostPages && after.Tables <= MostPages, numbers);
    }

    private static async Task AddOtherProjectAsync(TestDocumentBuilder builder)
    {
        var other = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            DECLARE @n TABLE (n int PRIMARY KEY);
            INSERT INTO @n (n) SELECT TOP ({OtherDocuments}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_columns;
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

        var start = await SessionPagesAsync(db);
        await RecalculationJob.DocumentTablesAsync(db, document.DocumentId, CancellationToken.None);
        var versions = await SessionPagesAsync(db);
        await TablesAsync(db, document.DocumentId);
        return (versions - start, await SessionPagesAsync(db) - versions);
    }

    private static Task<List<int>> TablesAsync(EcrDbContext db, long documentId)
        => RecalculationJob.DocumentInstancesQuery(db, documentId).Select(i => i.TableDefId).Distinct().ToListAsync();

    private static Task<long> SessionPagesAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
}
