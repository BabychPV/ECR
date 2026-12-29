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
    [Fact]
    [Trait("Requirement", "fx-month-column-by-code")]
    public async Task The_readers_of_a_document_are_found_without_reading_the_catalogue()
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
        await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS cfg.SheetDef; UPDATE STATISTICS doc.DocumentSheet;");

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
