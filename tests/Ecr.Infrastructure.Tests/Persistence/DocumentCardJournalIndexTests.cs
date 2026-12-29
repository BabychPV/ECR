// tests/Ecr.Infrastructure.Tests/Persistence/DocumentCardJournalIndexTests.cs
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-card-journal-index: the mark "late edits" of a card and of a page of the list costs what its own documents hold. The journal has the
/// edits of every document, and a plan made for a document with most of them is kept for all the others.
/// </summary>
/// <remarks>
/// Mutation: let <c>LateEditColumns</c> leave out the documents or the hint: the page for a reader with limits reads the late edits of all
/// documents. In a database of its own: the share of one document in the journal decides about the plan.
/// </remarks>
public sealed partial class DocumentCardJournalIndexTests
{
    private const int Month = 209305;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-card-journal-index")]
    public async Task The_late_edits_of_other_documents_are_not_read_by_a_plan_made_for_the_document_that_has_them()
    {
        var own = SqlServerFixture.WithOwnDatabase("_cardjournal");
        await own.InitializeAsync();
        try
        {
            var full = await ProjectAsync(own);
            var empty = await ProjectAsync(own);
            await using (var db = own.CreateContext())
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO aud.CellChange
                        (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
                    SELECT DATEADD(DAY, n.N % 90, '20260301'), {Month}, {full.DocumentId}, 1, N'R1', {full.ColumnDefIds[0]}, N'1', N'2', 1, N'UserEdit', 1
                      FROM (SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N
                              FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
                    UPDATE STATISTICS aud.CellChange WITH FULLSCAN;
                    """);
            }

            var pages = new List<(string Name, int Own, int Pages)>();
            foreach (var (page, limited) in new[] { (false, false), (false, true), (true, false), (true, true) })
            {
                var first = await CommandAsync(own, full, page, limited, expected: true);
                var then = await CommandAsync(own, empty, page, limited, expected: false);
                Assert.Equal(first.Text, then.Text);
                pages.Add(await PagesAsync(own, $"{(page ? "page" : "card")}{(limited ? ", limits" : string.Empty)}", first, then));
            }

            // A few pages for each document and month of the journal; its 60 000 late edits take more than 200.
            var numbers = string.Join("; ", pages.Select(p => $"{p.Name}: {p.Pages} pages (the document with the edits {p.Own})"));
            Assert.True(pages.TrueForAll(p => p.Pages <= 100), numbers);
            Assert.True(pages.Exists(p => p.Own > 200), numbers);
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    /// <summary>A project with a page of five documents.</summary>
    private static async Task<TestDocument> ProjectAsync(SqlServerFixture own)
    {
        var document = await new TestDocumentBuilder(own.ConnectionString).BuildAsync(periodKey: Month);
        await using var db = own.CreateContext();
        db.Documents.AddRange(Enumerable.Range(1, 4).Select(
            n => new Document(document.ProjectId, $"JOURNAL{n}", 1, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc))));
        await db.SaveChangesAsync();
        return document;
    }

    /// <summary>The command that asks for the mark; from a reader with limits the column without edits is hidden.</summary>
    private static async Task<Statement> CommandAsync(SqlServerFixture own, TestDocument document, bool page, bool limited, bool expected)
    {
        var recorder = new JournalCommands();
        await using var db = own.CreateContext(recorder);
        var store = new DocumentStore(db);
        var filter = limited
            ? new DocumentListFilter(null, null, HiddenColumnDefIds: [(document.ProjectId, document.ColumnDefIds[1])])
            : default;
        if (page)
        {
            var list = await store.ListAsync(
                document.ProjectId, new PeriodKeyFilter(Month), filter, new CursorRequest(10), null, CancellationToken.None);
            Assert.Equal(5, list.Items.Count);
            Assert.Equal(expected ? 1 : 0, list.Items.Count(d => d.HasLateEdits));
        }
        else
        {
            Assert.Equal(expected, await store.HasVisibleLateEditsAsync(
                document.DocumentId, new PeriodKeyFilter(Month), filter, CancellationToken.None));
        }

        return Assert.Single(recorder.Seen, s => s.Text.Contains("IsLateEdit", StringComparison.Ordinal));
    }

    /// <summary>The pages of both commands, by one plan made for the first of them.</summary>
    private static async Task<(string Name, int Own, int Pages)> PagesAsync(SqlServerFixture own, string name, Statement first, Statement then)
    {
        // A text of its own: no plan is there yet.
        var text = $"/* {Guid.NewGuid():N} */ {first.Text}";
        await using var connection = new SqlConnection(own.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET STATISTICS IO ON;";
            await on.ExecuteNonQueryAsync();
        }

        var pages = new List<int>();
        foreach (var statement in new[] { first, then })
        {
            messages.Clear();
            await using var command = connection.CreateCommand();
            command.CommandText = text;
            command.Parameters.AddRange([.. statement.Parameters.Select(p => (SqlParameter)((ICloneable)p).Clone())]);
            await command.ExecuteNonQueryAsync();
            var read = messages.SelectMany(m => PagesPattern().Matches(m)).ToList();
            Assert.NotEmpty(read);
            pages.Add(read.Sum(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)));
        }

        return (name, pages[0], pages[1]);
    }

    [GeneratedRegex(@"'CellChange'\.\s+Scan count \d+, logical reads (\d+)")]
    private static partial Regex PagesPattern();

    private sealed record Statement(string Text, IReadOnlyList<SqlParameter> Parameters);

    /// <summary>The commands that read the journal of the cells.</summary>
    private sealed class JournalCommands : DbCommandInterceptor
    {
        public List<Statement> Seen { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (command.CommandText.Contains("aud.CellChange", StringComparison.Ordinal))
            {
                Seen.Add(new Statement(
                    command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
