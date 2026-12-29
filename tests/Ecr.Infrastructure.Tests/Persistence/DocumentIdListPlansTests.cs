using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F352: statements that look up a few documents by their ids read those documents, not every document there is. Forty projects of others have the documents
/// here, twenty of these have 200 tables. Rows are counted, not pages: a deeper index costs pages for the same rows.
/// </summary>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F352")]
public sealed class DocumentIdListPlansTests(SqlServerFixture sql, ITestOutputHelper output) : IClassFixture<SqlServerFixture>
{
    private const int Month = 202601;
    private const int Due = 31;

    /// <summary>
    /// The permits that end soon, for somebody who sees all projects: 31 histories and one cell name them. The history went through every document of
    /// the projects, the cell through every document and every sheet of a document there is.
    /// </summary>
    [Theory]
    [InlineData(2_000)]
    [InlineData(20_000)]
    public async Task The_documents_of_a_few_permits_are_looked_up(int documents)
    {
        var (document, registry) = await ArrangeAsync(documents);
        var recorder = new PlanRecorder { IsOn = true };
        await using var db = sql.CreateContext(recorder);
        await db.Database.OpenConnectionAsync();
        var projects = await db.Projects.Select(p => p.Id).ToListAsync();
        recorder.Commands.Clear();

        var places = await new PermitTaskStore(db).ListAsync(
            [registry], projects, new DateOnly(2026, 1, 10), new DateOnly(2026, 2, 9), eachDocument: true, CancellationToken.None);

        Assert.Equal(Due - 1, places.Count(p => p.DocumentId < 0));
        Assert.Single(places, p => p.DocumentId == document.DocumentId && p.PeriodKey == Month);

        var steps = await ReplayAsync(db, recorder);
        AssertRead(steps, "INSERT @history", "Document", Due);
        AssertRead(steps, "INSERT @cell", "Document", 1);
        AssertRead(steps, "INSERT @cell", "DocumentSheet", 1);

        // The documents of the headers, and at the end the document of each place: the header, the history or the cell of it.
        AssertRead(steps, "INSERT @place", "Document", Due - 1);
        AssertRead(steps, "SELECT CAST(u.Id", "Document", 2 * Due);
    }

    /// <summary>
    /// The number of issues of one document, after somebody asked for a thousand. The plan of the procedure is kept, and for a thousand a scan of all sheets
    /// is the cheaper one: from then on each single document paid for it. So the thousand pay a look-up each, and nobody pays for documents they did not ask for.
    /// </summary>
    [Theory]
    [InlineData(2_000)]
    [InlineData(20_000)]
    public async Task The_excluded_sheets_of_one_document_are_looked_up_also_after_a_thousand(int documents)
    {
        var (document, _) = await ArrangeAsync(documents);
        var many = Enumerable.Range(1, 1_000).Select(i => -(long)i).ToList();
        await using (var forget = sql.CreateContext())
        {
            await forget.Database.ExecuteSqlRawAsync($"EXEC sys.sp_recompile N'{DocumentIssueCounts.Procedure}'");
        }

        var recorder = new PlanRecorder { IsOn = true };
        await using var db = sql.CreateContext(recorder);
        await db.Database.OpenConnectionAsync();
        _ = await DocumentIssueCounts.OfDocumentsAsync(db, null, null, many, IssueMonths.Month(Month), CancellationToken.None);
        AssertRead(await ReplayAsync(db, recorder), "INSERT INTO @excluded", "DocumentSheet", many.Count);

        recorder.Commands.Clear();
        _ = await DocumentIssueCounts.OfDocumentsAsync(db, null, null, [document.DocumentId], IssueMonths.Month(Month), CancellationToken.None);
        AssertRead(await ReplayAsync(db, recorder), "INSERT INTO @excluded", "DocumentSheet", 1);
    }

    private static async Task<List<PlanStep>> ReplayAsync(DbContext db, PlanRecorder recorder)
    {
        recorder.IsOn = false;
        var steps = await PlanStep.ReplayAsync((SqlConnection)db.Database.GetDbConnection(), transaction: null, recorder);
        recorder.IsOn = true;
        return steps;
    }

    private void AssertRead(List<PlanStep> steps, string statement, string table, int most)
    {
        var of = steps.Where(p => p.Table == table && p.Statement.StartsWith(statement, StringComparison.Ordinal)).ToList();
        var shown = string.Join('\n', of);
        output.WriteLine(shown);
        var rows = of.Sum(p => p.Rows);
        Assert.True(rows >= 1 && rows <= most, $"{statement}, {table}: {rows} rows read, expected 1 to {most}.\n{shown}");
    }

    /// <summary>
    /// One document with a permit in a cell that ends soon, and the documents of others. Each of them has a permit in its header and its history; 30 the
    /// same one as the cell. Ten permits end soon in all.
    /// </summary>
    private async Task<(TestDocument Document, int Registry)> ArrangeAsync(int documents)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Month);
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        var code = $"PERMIT{document.DocumentId}";
        const string Name = "{\"en\":\"synthetic\"}";
        await db.Database.ExecuteSqlAsync(
            $"""
             SET XACT_ABORT ON;
             DECLARE @project int = {document.ProjectId}, @version int = {document.TemplateVersionId}, @document bigint = {document.DocumentId},
                     @columns nvarchar(max), @copy nvarchar(max);

             -- What an earlier case left is taken away, so that each case has the same few permits and its own number of documents.
             DELETE FROM doc.CellValue WHERE ValueRegistryEntryId IS NOT NULL;
             DELETE FROM doc.TableRow WHERE Id < 0;
             DELETE FROM doc.TableInstance WHERE Id < 0;
             DELETE FROM doc.PermitSegment;
             DELETE FROM doc.DocumentHeaderValue;
             DELETE FROM doc.DocumentSheet WHERE DocumentId < 0;
             DELETE FROM doc.Document WHERE Id < 0;
             CHECKPOINT;

             SELECT @columns = STRING_AGG(CAST(QUOTENAME(name) AS nvarchar(max)), N',') FROM sys.columns
              WHERE object_id = OBJECT_ID(N'doc.Project') AND name NOT IN (N'Id', N'Code') AND is_computed = 0;
             SET @copy = N'INSERT INTO doc.Project (Code, ' + @columns + N') SELECT CONCAT(N''OTHER'', p.Id, N''-'', n.N), ' + @columns
                       + N' FROM doc.Project AS p CROSS JOIN (SELECT TOP (40) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns) AS n WHERE p.Id = @project;';
             EXEC sys.sp_executesql @copy, N'@project int', @project;
             DECLARE @prefix nvarchar(50) = CONCAT(N'OTHER', @project, N'-%');
             SELECT @columns = STRING_AGG(CAST(QUOTENAME(name) AS nvarchar(max)), N',') FROM sys.columns
              WHERE object_id = OBJECT_ID(N'doc.Period') AND name NOT IN (N'Id', N'ProjectId') AND is_computed = 0;
             SET @copy = N'INSERT INTO doc.Period (ProjectId, ' + @columns + N') SELECT o.Other, ' + @columns
                       + N' FROM doc.Period AS p CROSS JOIN (SELECT Id AS Other FROM doc.Project WHERE Code LIKE @prefix) AS o WHERE p.ProjectId = @project;';
             EXEC sys.sp_executesql @copy, N'@project int, @prefix nvarchar(50)', @project, @prefix;

             INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal)
             SELECT TOP (200) @version, CONCAT(N'MORE', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), {Name}, 100 FROM sys.all_columns;
             INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
             SELECT more.Id, t.Code, t.NameL10n, t.Ordinal, t.LayoutKind, t.RowMode
               FROM cfg.SheetDef AS more JOIN cfg.TableDef AS t ON t.Id = {document.TableDefId}
              WHERE more.TemplateVersionId = @version AND more.Code LIKE N'MORE%';
             INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType)
             SELECT t.Id, N'PERMIT', {Name}, 1, 0 FROM cfg.TableDef AS t JOIN cfg.SheetDef AS more ON more.Id = t.SheetDefId
              WHERE more.TemplateVersionId = @version AND more.Code LIKE N'MORE%';

             INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES ({code}, {Name});
             DECLARE @registry int = SCOPE_IDENTITY();
             INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, ValidTo, CreatedAt, CreatedByUserId)
             SELECT TOP (300) @registry, CONCAT(N'P', n.N), {Name}, CASE WHEN n.N <= 10 THEN '2026-01-20' ELSE '2050-01-01' END, '2026-01-01', 1
               FROM (SELECT TOP (300) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns) AS n;
             DECLARE @due int = (SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @registry AND Code = N'P1'),
                     @other int = (SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @registry AND Code = N'P20');
             INSERT INTO cfg.HeaderFieldDef (TemplateVersionId, Code, LabelL10n, Ordinal, DataType) VALUES (@version, N'PERMIT', {Name}, 1, 0);
             DECLARE @field int = SCOPE_IDENTITY();

             IF NOT EXISTS (SELECT 1 FROM doc.DocumentSheet WHERE DocumentId = @document)
                 INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOrdinal) VALUES (@document, {document.SheetDefId}, 1, 1);
             SET IDENTITY_INSERT doc.Document ON;
             INSERT INTO doc.Document (Id, ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
             SELECT -n.N, p.Id, CONCAT(N'OTHER', n.N), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
               FROM (SELECT TOP ({documents}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N
                       FROM sys.all_columns AS a CROSS JOIN (VALUES (1), (2), (3)) AS b (N)) AS n
               JOIN (SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) AS K FROM doc.Project WHERE Code LIKE @prefix) AS p ON p.K = n.N % 40 + 1
              CROSS JOIN doc.Document AS d
              WHERE d.Id = @document;
             SET IDENTITY_INSERT doc.Document OFF;
             INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOrdinal)
             SELECT d.Id, s.SheetDefId, 1, 1 FROM doc.Document AS d JOIN doc.DocumentSheet AS s ON s.DocumentId = @document WHERE d.Id < 0;
             INSERT INTO doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueRegistryEntryId)
             SELECT Id, @field, CASE WHEN Id >= -{Due - 1} THEN @due ELSE @other + (-Id) % 270 END FROM doc.Document WHERE Id < 0;
             INSERT INTO doc.PermitSegment (DocumentId, HeaderFieldDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt)
             SELECT DocumentId, HeaderFieldDefId, '2026-01-01', ValueRegistryEntryId, 1, '2026-01-01' FROM doc.DocumentHeaderValue WHERE DocumentId < 0;

             INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
             SELECT {Month}, -ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), d.Id, t.Id, '2026-01-01', '2026-01-01'
               FROM (SELECT TOP (20) Id FROM doc.Document WHERE Id < 0 ORDER BY Id DESC) AS d
              CROSS JOIN (SELECT td.Id FROM cfg.TableDef AS td JOIN cfg.SheetDef AS more ON more.Id = td.SheetDefId
                           WHERE more.TemplateVersionId = @version AND more.Code LIKE N'MORE%') AS t;
             INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
             SELECT PeriodKey, Id, Id, CONCAT(N'R', -Id), 1, '2026-01-01' FROM doc.TableInstance WHERE Id < 0;
             INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId)
             SELECT i.PeriodKey, i.Id, c.Id, i.TableDefId, @other + (-i.Id) % 270
               FROM doc.TableInstance AS i JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId AND c.Code = N'PERMIT' WHERE i.Id < 0;

             DELETE FROM doc.CellValue WHERE PeriodKey = {Month} AND TableRowId = {document.RowIds[0]} AND ColumnDefId = {document.ColumnDefIds[0]};
             INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId)
             VALUES ({Month}, {document.RowIds[0]}, {document.ColumnDefIds[0]}, {document.TableDefId}, @due);
             INSERT INTO doc.PermitSegment (DocumentId, TableDefId, RowKey, ColumnDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt)
             SELECT @document, {document.TableDefId}, RowKey, {document.ColumnDefIds[0]}, '2026-01-01', @due, 1, '2026-01-01'
               FROM doc.TableRow WHERE PeriodKey = {Month} AND Id = {document.RowIds[0]};
             CHECKPOINT;
             EXEC sys.sp_updatestats;
             DBCC UPDATEUSAGE (0) WITH COUNT_ROWS, NO_INFOMSGS;
             """);
        var registry = await db.Database.SqlQuery<int>($"SELECT Id AS Value FROM cfg.RegistryDef WHERE Code = {code}").SingleAsync();
        return (document, registry);
    }
}
