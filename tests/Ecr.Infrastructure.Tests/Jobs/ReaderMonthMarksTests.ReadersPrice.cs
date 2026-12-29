// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.ReadersPrice.cs
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>What it costs to ask which methodologies read the tables of one document: every edit of a cell asks.</summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// The sheets of the catalogue and the months of the document cost nothing: a table is looked up once, by the keys of its document and its sheet. A copy
    /// of a sheet is known by the code of the sheet; sought by that code alone, every sheet of every template version was read. Neither do the sheets of another
    /// document cost anything: the template has 500 more sheets here, and another document has all of them.
    /// </summary>
    /// <param name="documents">
    /// Documents of others; a hundred of them have 200 tables, as real ones do (F351). From that the server expects many tables of the asked document as well, and
    /// then reading every document, and every project, looked cheaper than looking one up. Their keys come before that of the asked one: a scan in order of the key ends there.
    /// </param>
    /// <param name="withSheets">Each has a sheet, as documents have. Without: many documents beside few sheets.</param>
    [Theory]
    [InlineData(0, false)]
    [InlineData(2_000, true)]
    [InlineData(2_000, false)]
    [InlineData(20_000, false)]
    [Trait("Requirement", "fx-month-column-by-code")]
    public async Task The_readers_of_a_document_are_found_without_reading_the_catalogue(int documents, bool withSheets)
    {
        const int MoreSheets = 500;
        const string Name = "{\"en\":\"m\"}";
        var s = await ArrangeAsync();
        await AddCopyAsync(s);
        var recorder = new PlanRecorder();
        await using var db = sql.CreateContext(recorder);
        await using var transaction = await db.Database.BeginTransactionAsync(); // Rolled back: the database is shared.
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal)
             SELECT TOP ({MoreSheets}) {s.Doc.TemplateVersionId}, CONCAT('MORE', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), {Name}, 100
               FROM sys.all_columns
             """);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
             SELECT ProjectId, N'MORE' + CAST(Id AS nvarchar(20)), CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId
               FROM doc.Document WHERE Id = {s.Doc.DocumentId};
             DECLARE @other bigint = SCOPE_IDENTITY();
             INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOrdinal)
             SELECT @other, Id, 1, 1 FROM cfg.SheetDef WHERE TemplateVersionId = {s.Doc.TemplateVersionId};
             """);
        await db.Database.ExecuteSqlAsync(
            $"""
             SET IDENTITY_INSERT doc.Project ON;
             INSERT INTO doc.Project (Id, Code, NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId, Status)
             SELECT -n.N, CONCAT(N'FP', p.Id, N'-', n.N), p.NameL10n, p.PeriodStart, p.PeriodEnd, p.TemplateVersionId, p.PeriodKind, p.PeriodPolicyId, p.TimeZoneId, p.Status
               FROM doc.Project AS p JOIN doc.Document AS d ON d.ProjectId = p.Id AND d.Id = {s.Doc.DocumentId}
              CROSS JOIN (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns) AS n;
             SET IDENTITY_INSERT doc.Project OFF;
             SET IDENTITY_INSERT doc.Document ON;
             INSERT INTO doc.Document (Id, ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
             SELECT -n.N, d.ProjectId, CONCAT(N'FOREIGN', d.Id, N'-', n.N), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
               FROM doc.Document AS d
              CROSS JOIN (SELECT TOP ({documents}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N
                            FROM sys.all_columns AS a CROSS JOIN (VALUES (1), (2), (3)) AS b (N)) AS n
              WHERE d.Id = {s.Doc.DocumentId};
             SET IDENTITY_INSERT doc.Document OFF;
             INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
             SELECT TOP (200) more.Id, t.Code, t.NameL10n, t.Ordinal, t.LayoutKind, t.RowMode
               FROM cfg.SheetDef AS more JOIN cfg.TableDef AS t ON t.Id = {s.Doc.TableDefId}
              WHERE more.TemplateVersionId = {s.Doc.TemplateVersionId} AND more.Code LIKE 'MORE%';
             INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
             SELECT {Jan}, -ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), d.Id, t.Id, d.CreatedAt, d.CreatedAt
               FROM (SELECT TOP (100) Id, CreatedAt FROM doc.Document WHERE Id < 0 ORDER BY Id) AS d
              CROSS JOIN (SELECT td.Id FROM cfg.TableDef AS td JOIN cfg.SheetDef AS more ON more.Id = td.SheetDefId
                           WHERE more.TemplateVersionId = {s.Doc.TemplateVersionId} AND more.Code LIKE 'MORE%') AS t;
             IF {withSheets} = 1
                 INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOrdinal)
                 SELECT d.Id, o.SheetDefId, 1, 1
                   FROM doc.Document AS d JOIN doc.DocumentSheet AS o ON o.DocumentId = {s.Doc.DocumentId} AND o.CopyOfId IS NULL
                  WHERE d.Id < 0;
             """);
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE STATISTICS cfg.SheetDef; UPDATE STATISTICS doc.DocumentSheet; UPDATE STATISTICS doc.Document; UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.Project;");

        recorder.IsOn = true;
        var readers = await MethodologyReaders.LoadAsync(db, s.Doc.DocumentId, Jan / 100, CancellationToken.None);
        recorder.IsOn = false;
        Assert.False(readers.IsEmpty);
        var steps = await PlanStep.ReplayAsync((SqlConnection)db.Database.GetDbConnection(), (SqlTransaction)transaction.GetDbTransaction(), recorder);

        var shown = string.Join('\n', steps);
        output.WriteLine(shown);
        // DocumentSheet: the original and its copy, each by a seek in its index and at most one lookup of the row. Whether the lookup is needed is up to the
        // plan; what a scan reads is above 500.
        foreach (var (table, most) in new[] { ("SheetDef", 2), ("TableDef", 1), ("DocumentSheet", 4), ("Document", 1), ("Project", 1) })
        {
            var rows = steps.Where(p => p.Table == table).Sum(p => p.Rows);
            Assert.True(rows >= 1 && rows <= most, $"{table}: {rows} rows read, expected 1 to {most}.\n{shown}");
        }
    }
}
