using System.Data;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F352: whether one document has a copy of a sheet is asked at every comparison of an approved month. It reads the sheets of that document, however many
/// copies the documents of others have.
/// </summary>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F352")]
public sealed class DocumentHasCopiesPlanTests(SqlServerFixture sql, ITestOutputHelper output) : IClassFixture<SqlServerFixture>
{
    private const int Sheets = 6;

    /// <summary>
    /// Ten copies when the statistics were made, 4,000 more since: too few changes of the table to renew them. The join of the originals with their copies
    /// began with all 4,010 copies and looked up the original of each (8,000 pages for the 3 of a seek).
    /// </summary>
    [Fact]
    public async Task The_copies_of_other_documents_are_not_read()
    {
        var (without, with) = await ArrangeAsync();
        await using var db = sql.CreateContext();
        await db.Database.OpenConnectionAsync();

        // The plan is made for a document without copies, the usual one, and kept for the other.
        Assert.False(await AskAsync(db, without, Sheets));
        Assert.True(await AskAsync(db, with, 2 * Sheets));
    }

    /// <summary>The statement of the mark itself, as the product sends it. Whether the document has copies is seen by what it does then: it looks for their rows.</summary>
    private async Task<bool> AskAsync(DbContext db, long document, int most)
    {
        var since = new DateTime(2026, 2, 2, 8, 0, 0, DateTimeKind.Utc);
        var recorder = new PlanRecorder();
        recorder.Commands.Add((ApprovedReadsMark.DiffersSql,
        [
            new("@document", document),
            new("@targets", JsonSerializer.Serialize(new[]
            {
                new
                {
                    N = 0, PeriodKey = 202601, Since = since, CalculationsSince = since, Month = CalculationMark.MonthOf(202601),
                    RunFrom = CalculationMark.StartOf(since, -1), RunTo = CalculationMark.StartOf(since, 1),
                },
            })),
            new("@since", SqlDbType.DateTime2) { Value = since },
            new("@calculationsSince", SqlDbType.DateTime2) { Value = since },
            new("@rows", ApprovedReadsMark.WindowRows),
            new("@later", true),
            new("@typed", SqlDbType.Int) { Value = 0 },
            new("@common", "[]"),
            new("@columns", "[]"),
            new("@rowMonths", "[]"),
        ]));
        var steps = await PlanStep.ReplayAsync((SqlConnection)db.Database.GetDbConnection(), transaction: null, recorder);
        var sheets = steps.Where(s => s.Table == "DocumentSheet").ToList();
        var shown = string.Join('\n', sheets);
        output.WriteLine(shown);
        var rows = sheets.Sum(s => s.Rows);
        Assert.True(rows >= 1 && rows <= most, $"{rows} rows read, expected 1 to {most}.\n{shown}");
        return steps.Exists(s => s.Statement.StartsWith("INSERT INTO @z", StringComparison.Ordinal));
    }

    /// <summary>4,000 documents of others with six sheets each; the first hundred have no copy, the next 666 have one of each sheet.</summary>
    private async Task<(long Without, long With)> ArrangeAsync()
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 202601);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        const string Name = "{\"en\":\"synthetic\"}";
        await db.Database.ExecuteSqlAsync(
            $"""
             SET XACT_ABORT ON;
             INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal)
             SELECT TOP ({Sheets}) {document.TemplateVersionId}, CONCAT(N'MORE', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), {Name}, 100 FROM sys.all_columns;
             SET IDENTITY_INSERT doc.Document ON;
             INSERT INTO doc.Document (Id, ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
             SELECT -n.N, d.ProjectId, CONCAT(N'OTHER', n.N), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
               FROM (SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns AS a CROSS JOIN (VALUES (1), (2)) AS b (N)) AS n
              CROSS JOIN doc.Document AS d
              WHERE d.Id = {document.DocumentId};
             SET IDENTITY_INSERT doc.Document OFF;
             INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOrdinal)
             SELECT d.Id, s.Id, 1, 1 FROM doc.Document AS d
              CROSS JOIN (SELECT Id FROM cfg.SheetDef WHERE TemplateVersionId = {document.TemplateVersionId} AND Code LIKE N'MORE%') AS s
              WHERE d.Id < 0;
             INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOfId, CopyOrdinal)
             SELECT TOP (10) DocumentId, SheetDefId, 1, Id, 2 FROM doc.DocumentSheet WHERE CopyOfId IS NULL AND DocumentId < -100 ORDER BY DocumentId DESC, Id;
             EXEC sys.sp_updatestats;
             INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOfId, CopyOrdinal)
             SELECT TOP (4000) DocumentId, SheetDefId, 1, Id, 3 FROM doc.DocumentSheet WHERE CopyOfId IS NULL AND DocumentId < -100 ORDER BY DocumentId DESC, Id;
             """);
        return (-1, -200);
    }
}
