// tests/Ecr.Infrastructure.Tests/Persistence/InputClosedMarksPriceTests.cs
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The marks "recalculated after the closing" are asked each time a document is opened: the text of an entry is looked up only for a sheet and month
/// that may carry the mark.
/// </summary>
/// <remarks>
/// The whole year was asked at once, and the text of every entry of the document was looked up before the state of its sheet: 2,400 pages for 300 entries of ten sheets,
/// also when the year was approved and the answer empty. Everything the test adds to the journal is rolled back: entries can't be deleted.
/// </remarks>
[Collection(SqlServerLargeCollection.Name)]
public sealed class InputClosedMarksPriceTests(SqlServerFixture sql) : IClassFixture<SqlServerFixture>
{
    private const int ClosedMonths = 10;

    /// <summary>One question about a document beside 60,000 entries of others.</summary>
    /// <remarks>Not fewer: among 30,000 the server reads the whole journal as cheaply as the entries asked for. Not 90,000: the log of the database passed its limit.</remarks>
    /// <param name="ofMonth">Entries of each closed month.</param>
    /// <param name="approved">How many of the closed months are approved.</param>
    /// <param name="allowed">Pages of the steps of the plan. Not those of the session: they hold what the server reads to compile, and it compiles again when it had to drop the plan.</param>
    [Theory]
    [InlineData(30, 8, 1_000)]
    [InlineData(300, 8, 3_200)]
    [InlineData(300, 10, 800)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "recalc-window")]
    public async Task The_marks_of_a_document_do_not_look_up_the_entries_of_settled_months(int ofMonth, int approved, int allowed)
    {
        var chain = new TestDocumentBuilder(sql.ConnectionString);
        var document = await chain.BuildAsync();
        var first = document.PeriodKey.Value;
        var recorder = new PlanRecorder();
        await using var db = sql.CreateContext(recorder);
        db.Database.SetCommandTimeout(300);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await AddJournalAsync(db, document, first, ofMonth, approved);

        recorder.IsOn = true;
        var marks = await RecalculatedAfterSubmissionMark.InputClosedMarksAsync(db, document.DocumentId, first / 100, CancellationToken.None);
        recorder.IsOn = false;
        var steps = await PlanStep.ReplayAsync((SqlConnection)db.Database.GetDbConnection(), (SqlTransaction)transaction.GetDbTransaction(), recorder);

        Assert.Equal(
            Enumerable.Range(first + approved, ClosedMonths - approved).Select(m => (m, (string?)"yearTotal", (int?)first)),
            marks.Select(m => (m.PeriodKey, m.Kind, m.CausePeriodKey)));
        // The text of an entry stands in the table itself only: a row read there is an entry looked up. One more for each mark, its newest entry.
        var texts = steps.Where(s => s.Index == "PK_StructureChange").Sum(s => s.Rows);
        var pages = steps.Sum(s => s.Pages);
        var told = $"{texts} texts, {pages} pages for {ofMonth} entries a month, {approved} of {ClosedMonths} months approved:\n" + string.Join('\n', steps);
        Assert.Contains(steps, s => s.Index == "IX_StructureChange_Recalc");
        Assert.True(texts <= (ClosedMonths - approved) * (ofMonth + 1), told);
        Assert.True(pages <= allowed, told);
    }

    /// <summary>
    /// A document moved to a new template version: the state names the sheet of the new version, older entries of the journal that of the old one. The
    /// page knows the sheet by its code, so both together are one mark.
    /// </summary>
    /// <param name="olderKind">What the entry written before the move says.</param>
    /// <param name="kind">What the one mark has to say.</param>
    [Theory]
    [InlineData("month", "month")]
    [InlineData("yearTotal", "yearTotal")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "recalc-window")]
    public async Task A_month_recalculated_before_and_after_a_move_to_another_version_has_one_mark(string olderKind, string kind)
    {
        var chain = new TestDocumentBuilder(sql.ConnectionString);
        var document = await chain.BuildAsync();
        var month = document.PeriodKey.Value;
        await using var db = chain.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var older = $$"""{"kind":"{{olderKind}}","causePeriodKey":{{month + 1}}}""";
        var newer = $$"""{"kind":"yearTotal","causePeriodKey":{{month + 2}}}""";
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @version int, @sheet int;
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId) VALUES ({document.TemplateId}, N'0.0.1-before', 0, '20260101', 1);
            SET @version = SCOPE_IDENTITY();
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) SELECT @version, s.Code, s.NameL10n, s.Ordinal FROM cfg.SheetDef AS s WHERE s.Id = {document.SheetDefId};
            SET @sheet = SCOPE_IDENTITY();

            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status) VALUES ({document.DocumentId}, {document.SheetDefId}, {month}, 0);
            INSERT INTO aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, NewJson, ChangedByUserId, CorrelationId)
            SELECT e.At, e.VersionId, N'SheetRecalc', e.SheetId, 0, N'RecalculatedAfterInputClosed', e.Json, 0,
                   CONCAT(N'sheet-recalc:', {document.DocumentId}, N':', e.SheetId, N':', {month})
              FROM (VALUES (CAST('20261105' AS datetime2(3)), @version, @sheet, {older}),
                           (CAST('20261106' AS datetime2(3)), {document.TemplateVersionId}, {document.SheetDefId}, {newer})) AS e (At, VersionId, SheetId, Json);
            """);

        var marks = await RecalculatedAfterSubmissionMark.InputClosedMarksAsync(db, document.DocumentId, month / 100, CancellationToken.None);

        var mark = Assert.Single(marks);
        Assert.Equal((document.SheetCode, month, (string?)kind, (int?)null), (mark.Code, mark.PeriodKey, mark.Kind, mark.CausePeriodKey));
    }

    /// <summary>Entries that change only a total of the year, the dearest case: all of them have to agree about the cause.</summary>
    private static Task<int> AddJournalAsync(EcrDbContext db, TestDocument document, int first, int ofMonth, int approved)
        => db.Database.ExecuteSqlAsync($"""
            DECLARE @n TABLE (N int NOT NULL PRIMARY KEY);
            INSERT INTO @n (N) SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) FROM sys.all_columns;
            DECLARE @json nvarchar(400) = CONCAT(N'[["kind":"yearTotal","state":"Draft","source":"cascade","causePeriodKey":', {first}, N']]');
            SET @json = REPLACE(REPLACE(@json, N'[[', NCHAR(123)), N']]', NCHAR(125));

            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, SubmittedAt)
            SELECT {document.DocumentId}, {document.SheetDefId}, {first} + n.N - 1, 2, '20261001' FROM @n AS n WHERE n.N <= {approved};

            INSERT INTO aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, NewJson, ChangedByUserId, CorrelationId)
            SELECT DATEADD(minute, n.N * 17 + m.N, '20261105'), {document.TemplateVersionId}, N'SheetRecalc', {document.SheetDefId}, 0, N'RecalculatedAfterInputClosed', @json, 0,
                   CONCAT(N'sheet-recalc:', {document.DocumentId}, N':', {document.SheetDefId}, N':', {first} + m.N - 1)
              FROM @n AS n CROSS JOIN @n AS m WHERE n.N <= {ofMonth} AND m.N <= {ClosedMonths};
            INSERT INTO aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, NewJson, ChangedByUserId, CorrelationId)
            SELECT DATEADD(second, n.N * 60 + d.N, '20261105'), {document.TemplateVersionId}, N'SheetRecalc', {document.SheetDefId}, 0, N'RecalculatedAfterInputClosed', @json, 0,
                   CONCAT(N'sheet-recalc:', {document.DocumentId} + 1000000 + d.N, N':', {document.SheetDefId}, N':', {first} + n.N % 10)
              FROM @n AS n CROSS JOIN @n AS d WHERE n.N <= 300 AND d.N <= 200;

            UPDATE STATISTICS aud.StructureChange;
            """);
}
