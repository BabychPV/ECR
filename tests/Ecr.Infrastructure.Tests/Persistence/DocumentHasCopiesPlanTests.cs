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

    private async Task<bool> AskAsync(DbContext db, long document, int most)
    {
        var recorder = new PlanRecorder();
        var text = "IF " + ApprovedReadsMark.HasCopiesSql + " SELECT 1 AS Yes ELSE SELECT 0 AS Yes;";
        SqlParameter Document() => new("@document", System.Data.SqlDbType.BigInt) { Value = document };
        recorder.Commands.Add((text, [Document()]));
        var connection = (SqlConnection)db.Database.GetDbConnection();
        var steps = (await PlanStep.ReplayAsync(connection, transaction: null, recorder)).Where(s => s.Table == "DocumentSheet").ToList();
        var shown = string.Join('\n', steps);
        output.WriteLine(shown);
        var rows = steps.Sum(s => s.Rows);
        Assert.True(rows >= 1 && rows <= most, $"{rows} rows read, expected 1 to {most}.\n{shown}");

        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.Parameters.Add(Document());
        return (int)(await command.ExecuteScalarAsync())! == 1;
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
