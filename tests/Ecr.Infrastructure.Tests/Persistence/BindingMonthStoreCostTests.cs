using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The months a changed binding reaches are listed while the person waits for the save: the price is the documents of the template, not
/// every document of the database.
/// </summary>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-binding-marks-cost")]
public sealed partial class BindingMonthStoreCostTests(SqlServerFixture sql, ITestOutputHelper output)
    : IClassFixture<SqlServerFixture>
{
    /// <summary>Pages that may come on top when the other documents become ten times as many: a deeper index, not a longer reading.</summary>
    private const int DeeperIndexes = 20;

    [Fact]
    public async Task Documents_of_other_templates_do_not_make_the_list_dearer()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        var other = await builder.BuildAsync(ct: CancellationToken.None);
        await CurrentRunAsync(builder, chain, chain.PeriodKey.Value);
        await NameTemplatesAsync();
        try
        {
            await OtherDocumentsAsync(other, 2_000);
            var few = await ListAsync(chain);
            await OtherDocumentsAsync(other, 18_000);
            var many = await ListAsync(chain);

            output.WriteLine($"2,000 other documents: {few.Commands} commands, {few.Pages} pages; 20,000: {many.Commands}, {many.Pages}");
            Assert.True(few.Pages > 0, "the pages were not seen");
            Assert.Equal(few.Commands, many.Commands);
            Assert.True(
                many.Pages <= few.Pages + DeeperIndexes,
                $"2,000 other documents: {few.Pages} pages, 20,000: {many.Pages} pages\n{few.Detail}\n{many.Detail}");
        }
        finally
        {
            await RemoveOthersAsync(other);
            await SupersedeAsync(chain);
        }
    }

    /// <summary>
    /// The save that reaches 1,000 documents of the template sends as many statements as the one that reaches 10: the months are listed and
    /// marked together, never one document at a time. (The marks go in portions of <see cref="OutOfDateMarks.PortionSize"/>: here one.)
    /// </summary>
    [Fact]
    public async Task Statements_of_the_list_and_the_marks_do_not_grow_with_the_documents()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await CurrentRunAsync(builder, chain, chain.PeriodKey.Value, ofAllDocuments: true);
        await NameTemplatesAsync();
        try
        {
            await OtherDocumentsAsync(chain, 9);
            var few = await ListAndMarkAsync(chain, 10);
            await OtherDocumentsAsync(chain, 990);
            var many = await ListAndMarkAsync(chain, 1_000);

            output.WriteLine($"10 documents: {few} statements, 1,000: {many}");
            Assert.True(few >= 3, $"The list and the marks are not all counted: {few}");
            Assert.Equal(few, many);
        }
        finally
        {
            await RemoveOthersAsync(chain);
        }
    }

    /// <summary>
    /// The usual shape of a real database: nearly every document is of the same template, in projects on other versions of it. None of them has
    /// the table of the changed binding. Each has twelve months of ten tables and a current run in every month.
    /// </summary>
    [Fact]
    public async Task Documents_on_another_version_of_the_template_do_not_make_the_list_dearer()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        var other = await builder.BuildAsync(ct: CancellationToken.None);
        await CurrentRunAsync(builder, chain, chain.PeriodKey.Value);
        await MakeVersionOfSameTemplateAsync(builder, other, chain);
        await NameTemplatesAsync();
        try
        {
            await OtherYearsAsync(other, 500);
            var few = await ListAsync(chain);
            await OtherYearsAsync(other, 1_500);
            var many = await ListAsync(chain);

            output.WriteLine($"500 other documents: {few.Commands} commands, {few.Pages} pages ({few.Detail})");
            output.WriteLine($"2,000 other documents: {many.Commands} commands, {many.Pages} pages ({many.Detail})");
            Assert.True(few.Pages > 0, "the pages were not seen");
            Assert.Equal(few.Commands, many.Commands);
            Assert.True(
                many.Pages <= few.Pages + DeeperIndexes,
                $"500 other documents: {few.Pages} pages, 2,000: {many.Pages} pages\n{few.Detail}\n{many.Detail}");
        }
        finally
        {
            await RemoveYearsAsync(other);
            await SupersedeAsync(chain);
        }
    }

    private async Task<int> ListAndMarkAsync(TestDocument chain, int documents)
    {
        var recorder = new Recorder();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options);
        var store = new BindingMonthStore(db);
        var months = await store.ListCalculatedAsync([chain.TableDefId], CancellationToken.None);
        Assert.Equal(documents, months.Count);
        await store.MarkAsync([chain.TableDefId], months, CancellationToken.None);
        var statements = recorder.Commands.Count;

        var asked = months.Select(m => m.DocumentId).ToList();
        Assert.Equal(
            documents,
            await db.Database.SqlQuery<long>($"SELECT DISTINCT DocumentId AS Value FROM aud.RowChange WHERE PeriodKey = {chain.PeriodKey.Value} AND TableDefId = {chain.TableDefId} AND TableRowId = 0")
                .CountAsync(id => asked.Contains(id)));
        return statements;
    }

    /// <summary>
    /// Few documents are looked up, many are read with the whole index: the answer is the same. A later month of a year whose table stands in
    /// the first month only, two templates at once, and a document that names no template yet. The month of the first document is approved; in
    /// two others the sheet has a copy, and only one of the two is approved: that month is still open. In the last one both are approved.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_ways_give_the_same_months(bool byDocument)
    {
        const int later = 202603;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var named = await builder.BuildAsync(periodKey: 202601, ct: CancellationToken.None);
        var openCopy = await builder.BuildAsync(periodKey: 202601, ct: CancellationToken.None);
        await NameTemplatesAsync();
        var unnamed = await builder.BuildAsync(periodKey: 202601, ct: CancellationToken.None);
        var bothApproved = await builder.BuildAsync(periodKey: 202601, ct: CancellationToken.None);
        TestDocument[] all = [named, openCopy, unnamed, bothApproved];
        foreach (var chain in all)
        {
            await builder.AddPeriodAsync(chain, new PeriodKey(later));
            await CurrentRunAsync(builder, chain, later);
        }

        try
        {
            await using var db = builder.CreateContext();
            Assert.Null(await db.Documents.Where(d => d.Id == unnamed.DocumentId).Select(d => d.TemplateId).SingleAsync());
            var ids = all.Select(d => d.DocumentId).ToList();
            await db.TableInstances.Where(i => i.PeriodKeyValue == later && ids.Contains(i.DocumentId)).ExecuteDeleteAsync();
            _ = await CopySheetAsync(db, openCopy);
            db.ApprovalStates.AddRange(
                Approved(named, later), Approved(openCopy, later), Approved(unnamed, later, await CopySheetAsync(db, unnamed)),
                Approved(bothApproved, later), Approved(bothApproved, later, await CopySheetAsync(db, bothApproved)));
            await db.SaveChangesAsync();

            var months = await new BindingMonthStore(db)
                .ListCalculatedAsync([.. all.Select(d => d.TableDefId)], byDocument, CancellationToken.None);

            Assert.Equal(
                new[]
                {
                    (named.DocumentId, later, true), (openCopy.DocumentId, later, false), (unnamed.DocumentId, later, false),
                    (bothApproved.DocumentId, later, true),
                }.Order(),
                months.Select(m => (m.DocumentId, m.PeriodKey, m.Approved)));
        }
        finally
        {
            foreach (var chain in all)
            {
                await SupersedeAsync(chain);
            }
        }
    }

    /// <summary>
    /// The project itself names another version than the one of the table: it moved on from a later month (the version of the earlier months stands
    /// in its timeline), or the template of the document is attached to it next to the main one.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_version_the_project_names_only_in_its_timeline_or_its_templates_is_found(bool inTimeline, bool byDocument)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        var newer = await builder.BuildAsync(ct: CancellationToken.None);
        await CurrentRunAsync(builder, chain, chain.PeriodKey.Value);
        await NameTemplatesAsync();
        try
        {
            await using var db = builder.CreateContext();
            var named = inTimeline
                ? db.Database.ExecuteSqlAsync($"""
                    INSERT INTO doc.ProjectTemplateVersion (ProjectId, TemplateId, FromPeriodKey, TemplateVersionId)
                    SELECT p.Id, v.TemplateId, {chain.PeriodKey.Value}, v.Id
                      FROM doc.Project AS p JOIN cfg.TemplateVersion AS v ON v.Id = p.TemplateVersionId WHERE p.Id = {chain.ProjectId};
                    """)
                : db.Database.ExecuteSqlAsync($"""
                    INSERT INTO doc.ProjectTemplate (ProjectId, TemplateId, CurrentTemplateVersionId)
                    SELECT p.Id, v.TemplateId, v.Id
                      FROM doc.Project AS p JOIN cfg.TemplateVersion AS v ON v.Id = p.TemplateVersionId WHERE p.Id = {chain.ProjectId};
                    """);
            Assert.Equal(1, await named);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE doc.Project SET TemplateVersionId = (SELECT n.TemplateVersionId FROM doc.Project AS n WHERE n.Id = {newer.ProjectId})
                 WHERE Id = {chain.ProjectId};
                """);

            var month = Assert.Single(
                await new BindingMonthStore(db).ListCalculatedAsync([chain.TableDefId], byDocument, CancellationToken.None));

            Assert.Equal((chain.DocumentId, chain.PeriodKey.Value), (month.DocumentId, month.PeriodKey));
        }
        finally
        {
            await SupersedeAsync(chain);
        }
    }

    /// <summary>A copy of the sheet with its own table in the first month.</summary>
    private static async Task<long> CopySheetAsync(EcrDbContext db, TestDocument chain)
    {
        if (!await db.DocumentSheets.AnyAsync(s => s.DocumentId == chain.DocumentId))
        {
            db.DocumentSheets.Add(new DocumentSheet(chain.DocumentId, chain.SheetDefId));
            await db.SaveChangesAsync();
        }

        var copy = (await new DocumentSheetCopyStore(db).AddCopyAsync(chain.DocumentId, chain.SheetDefId, CancellationToken.None)).SheetCopyId;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            VALUES (202601, NEXT VALUE FOR doc.TableInstanceSeq, {chain.DocumentId}, {chain.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME(), {copy});
            """);
        return copy;
    }

    private static ApprovalState Approved(TestDocument chain, int period, long? sheetCopyId = null)
    {
        var at = new DateTime(2026, 1, 11, 8, 0, 0, DateTimeKind.Utc);
        var state = new ApprovalState(chain.DocumentId, chain.SheetDefId, period, sheetCopyId);
        state.Submit(1, at);
        state.Approve(1, at);
        return state;
    }

    /// <summary>Asks for the months, checks the answer and sends the recorded commands again to see their pages.</summary>
    private Task<(int Commands, long Pages, string Detail)> ListAsync(TestDocument chain)
        => PagesAsync(async db =>
        {
            var month = Assert.Single(await new BindingMonthStore(db).ListCalculatedAsync([chain.TableDefId], CancellationToken.None));
            Assert.Equal((chain.DocumentId, chain.PeriodKey.Value), (month.DocumentId, month.PeriodKey));
        });

    /// <summary>The commands of <paramref name="read"/>, sent again to see their pages.</summary>
    private async Task<(int Commands, long Pages, string Detail)> PagesAsync(Func<EcrDbContext, Task> read)
    {
        var (commands, reads) = await TablesAsync(read);
        return (commands, reads.Sum(r => r.Pages), string.Join(", ", reads.Select(r => $"{r.Table} {r.Pages}")));
    }

    /// <summary>The same by table, the most read first. What the server reads to make a plan or its statistics is not in it.</summary>
    private async Task<(int Commands, List<(string Table, long Pages)> Reads)> TablesAsync(Func<EcrDbContext, Task> read)
    {
        var recorder = new Recorder();
        await using (var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options))
        {
            await read(db);
        }

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);
        foreach (var (text, parameters) in recorder.Commands)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SET LANGUAGE us_english; SET STATISTICS IO ON;\n{text};\nSET STATISTICS IO OFF;";
            command.Parameters.AddRange([.. parameters]);

            // ExecuteNonQuery: the messages of STATISTICS IO do not reach an asynchronous reader.
            await command.ExecuteNonQueryAsync();
        }

        foreach (var (text, parameters) in recorder.Commands)
        {
            output.WriteLine(await IndexesAsync(connection, text, parameters));
        }

        var reads = messages.SelectMany(m => Reads().Matches(m))
            .GroupBy(m => m.Groups[1].Value)
            .Select(g => (Table: g.Key, Pages: g.Sum(m => long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))))
            .OrderByDescending(r => r.Pages).ToList();
        return (recorder.Commands.Count, reads);
    }

    /// <summary>The tables of the plan that was really used, with the way each is read.</summary>
    private static async Task<string> IndexesAsync(SqlConnection connection, string text, List<SqlParameter> parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SET STATISTICS XML ON;\n{text};\nSET STATISTICS XML OFF;";
        command.Parameters.AddRange([.. parameters.Select(p => (SqlParameter)((ICloneable)p).Clone())]);
        await using var reader = await command.ExecuteReaderAsync();
        var reads = new List<string>();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount == 1 && reader.GetValue(0) is string plan && plan.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    reads.AddRange(XDocument.Parse(plan).Descendants()
                        .Where(e => e.Name.LocalName == "Object" && e.Parent?.Parent?.Name.LocalName == "RelOp" && e.Attribute("Index") is not null)
                        .Select(e => $"{e.Parent!.Parent!.Attribute("PhysicalOp")?.Value} {e.Attribute("Table")?.Value}.{e.Attribute("Index")?.Value}"));
                }
            }
        }
        while (await reader.NextResultAsync());
        return string.Join("; ", reads);
    }

    /// <summary>Thousands of rows next to another test run: once more than the usual 30 seconds. What is measured are pages, not time.</summary>
    private const int SetUpSeconds = 300;

    /// <summary>Documents of another template, each with one table in the month.</summary>
    private async Task OtherDocumentsAsync(TestDocument other, int count)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(SetUpSeconds);
        var prefix = $"BC{Guid.NewGuid():N}"[..12];
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT({prefix}, N'_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                           FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
             WHERE d.Id = {other.DocumentId};

            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {other.PeriodKey.Value}, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, {other.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME()
              FROM doc.Document AS d
             WHERE d.ProjectId = {other.ProjectId} AND d.BusinessKey LIKE {prefix + "%"};
            """);
    }

    /// <summary>The database is shared: so many documents would change what the tests after this one measure.</summary>
    private async Task RemoveOthersAsync(TestDocument other)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(SetUpSeconds);
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM doc.TableInstance
             WHERE PeriodKey = {other.PeriodKey.Value} AND TableDefId = {other.TableDefId} AND DocumentId <> {other.DocumentId};
            DELETE FROM doc.Document WHERE ProjectId = {other.ProjectId} AND Id <> {other.DocumentId};
            """);
    }

    /// <summary>The project of <paramref name="other"/> stands on another version of the template of <paramref name="chain"/>, with ten tables and twelve months.</summary>
    private static async Task MakeVersionOfSameTemplateAsync(TestDocumentBuilder builder, TestDocument other, TestDocument chain)
    {
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE v SET TemplateId = (SELECT cv.TemplateId FROM doc.Project AS cp JOIN cfg.TemplateVersion AS cv ON cv.Id = cp.TemplateVersionId
                                        WHERE cp.Id = {chain.ProjectId})
              FROM cfg.TemplateVersion AS v JOIN doc.Project AS p ON p.TemplateVersionId = v.Id
             WHERE p.Id = {other.ProjectId};
            """);
        for (var i = 2; i <= 10; i++)
        {
            db.TableDefs.Add(new TableDef(
                other.SheetDefId, EcrCode.Create($"MORE{i}_{other.TableDefId}"), LocalizedText.FromJson($$"""{"en":"Table {{i}}"}"""), i,
                TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed));
        }

        await db.SaveChangesAsync();
        for (var month = 1; month <= 12; month++)
        {
            await builder.AddPeriodAsync(other, new PeriodKey((other.PeriodKey.Value / 100 * 100) + month));
        }
    }

    /// <summary>Documents of the project, each with every table of its sheet and a current run in every month of the project.</summary>
    private async Task OtherYearsAsync(TestDocument other, int count)
    {
        // In portions: the log of the shared test database has a ceiling (TestDatabaseSizeTests).
        const int portion = 100;
        for (var done = 0; done < count; done += portion)
        {
            await OtherYearsPortionAsync(other, portion);
        }
    }

    private async Task OtherYearsPortionAsync(TestDocument other, int count)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(SetUpSeconds);
        var prefix = $"BY{Guid.NewGuid():N}"[..12];
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT({prefix}, N'_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                           FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
             WHERE d.Id = {other.DocumentId};

            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT p.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, t.Id, SYSUTCDATETIME(), SYSUTCDATETIME()
              FROM doc.Document AS d
              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
             CROSS JOIN cfg.TableDef AS t
             WHERE d.ProjectId = {other.ProjectId} AND d.BusinessKey LIKE {prefix + "%"} AND t.SheetDefId = {other.SheetDefId};

            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT d.ProjectId, p.PeriodKey, d.Id, N'Current', '2026-01-10T08:00:00', '2026-01-10T08:01:00'
              FROM doc.Document AS d
              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
             WHERE d.ProjectId = {other.ProjectId} AND d.BusinessKey LIKE {prefix + "%"};
            CHECKPOINT;
            """);
    }

    private async Task RemoveYearsAsync(TestDocument other)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(SetUpSeconds);
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM calc.CalculationRun WHERE ProjectId = {other.ProjectId};
            CHECKPOINT;
            WHILE EXISTS (SELECT 1 FROM doc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId
                           WHERE d.ProjectId = {other.ProjectId} AND d.Id <> {other.DocumentId})
            BEGIN
                DELETE TOP (20000) i FROM doc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId
                 WHERE d.ProjectId = {other.ProjectId} AND d.Id <> {other.DocumentId};
                CHECKPOINT;
            END;
            DELETE FROM doc.Document WHERE ProjectId = {other.ProjectId} AND Id <> {other.DocumentId};
            """);
    }

    private static async Task CurrentRunAsync(TestDocumentBuilder builder, TestDocument chain, int period, bool ofAllDocuments = false)
    {
        var now = new DateTime(2026, 1, 10, 8, 0, 0, DateTimeKind.Utc);
        var run = new CalculationRun(chain.ProjectId, period, triggeredByUserId: null, now, ofAllDocuments ? null : chain.DocumentId);
        run.Complete("Succeeded", now.AddMinutes(1), "{}", errorMessage: null);
        run.MakeCurrent();
        await using var db = builder.CreateContext();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
    }

    /// <summary>As the start of the application does (<c>99-epilogue.sql</c>): the documents of a test name no template.</summary>
    private async Task NameTemplatesAsync()
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE d SET TemplateId = v.TemplateId
              FROM doc.Document AS d
              JOIN doc.Project AS p ON p.Id = d.ProjectId
              JOIN cfg.TemplateVersion AS v ON v.Id = p.TemplateVersionId
             WHERE d.TemplateId IS NULL;
            """);
    }

    private async Task SupersedeAsync(TestDocument chain)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {chain.ProjectId} AND Status = N'Current';");
    }

    [GeneratedRegex(@"Table '(\w+)[^']*'\. Scan count \d+, logical reads (\d+)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Reads();

    /// <summary>Records what the store sends.</summary>
    private sealed class Recorder : DbCommandInterceptor
    {
        public List<(string Text, List<SqlParameter> Parameters)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            return ValueTask.FromResult(result);
        }
    }
}
