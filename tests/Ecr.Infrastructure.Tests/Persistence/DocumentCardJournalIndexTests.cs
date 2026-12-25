// tests/Ecr.Infrastructure.Tests/Persistence/DocumentCardJournalIndexTests.cs
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-card-journal-index: the card of a document finds its late edits by <c>IX_CellChange_LateEdit</c>. The journal holds the edits of every
/// document, and without that index the card of a document that has none read it to the end.
/// </summary>
/// <remarks>
/// Mutation: take the index out of <c>11-audit-tables.sql</c>, or give it another key or filter: red with its name. In a database of its own,
/// because the index is dropped here to show what the journal costs without it.
/// </remarks>
public sealed partial class DocumentCardJournalIndexTests(ITestOutputHelper output)
{
    private const int Month = 209305;
    private const int LinesOfOthers = 60_000;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-card-journal-index")]
    public async Task The_card_does_not_read_the_journal_of_other_documents()
    {
        var own = SqlServerFixture.WithOwnDatabase("_cardjournal");
        await own.InitializeAsync();
        try
        {
            var document = await new TestDocumentBuilder(own.ConnectionString).BuildAsync(periodKey: Month);
            await using (var db = own.CreateContext())
            {
                // Edits of other documents, late ones among them, over the three months the journal is kept by.
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO aud.CellChange
                        (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
                    SELECT DATEADD(DAY, n.N % 90, '20260301'), {Month}, {document.DocumentId} + 1 + n.N % 300, 1, N'R1', {document.ColumnDefIds[0]},
                           N'1', N'2', 1, N'UserEdit', CASE WHEN n.N % 50 = 0 THEN 1 ELSE 0 END
                      FROM (SELECT TOP ({LinesOfOthers}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N
                              FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
                    UPDATE STATISTICS aud.CellChange WITH FULLSCAN;
                    """);

                var index = await IndexAsync(db);
                Assert.True(
                    index is "DocumentId,PeriodKey|([IsLateEdit]=(1))|0",
                    $"The index of the late edits (aud.CellChange, IX_CellChange_LateEdit) is missing or another one: {index ?? "none"}");
            }

            var (card, statement) = await CardAsync(own, document.DocumentId);
            var with = await PagesAsync(own, statement);

            // The card as it was: no index to seek in and none named.
            await using (var db = own.CreateContext())
            {
                await db.Database.ExecuteSqlRawAsync("DROP INDEX IX_CellChange_LateEdit ON aud.CellChange;");
            }

            var without = await PagesAsync(own, statement with { Text = HintPattern().Replace(statement.Text, string.Empty) });
            var numbers = $"journal of {LinesOfOthers} lines: card {card} pages of it, the mark {with}, without the index {without}";
            output.WriteLine(numbers);

            // A few pages for each month the journal is divided into; the journal itself has to be large enough to be noticed.
            Assert.True(card <= 100 && with <= 60, numbers);
            Assert.True(without > 10 * with, numbers);
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    /// <summary>Key columns, filter and "disabled" of the index; <c>null</c> - there is none.</summary>
    private static async Task<string?> IndexAsync(EcrDbContext db)
        => (await db.Database.SqlQueryRaw<string>("""
            SELECT STUFF((SELECT N',' + c.name
                            FROM sys.index_columns AS ic
                            JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                           WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
                           ORDER BY ic.key_ordinal
                             FOR XML PATH(N'')), 1, 1, N'')
                   + N'|' + ISNULL(i.filter_definition, N'') + N'|' + CAST(i.is_disabled AS nchar(1)) AS Value
              FROM sys.indexes AS i
             WHERE i.object_id = OBJECT_ID(N'aud.CellChange') AND i.name = N'IX_CellChange_LateEdit'
            """).ToListAsync()).SingleOrDefault();

    /// <summary>Opens the card twice, the second time with its pages of the journal counted; and the command that asks for the mark.</summary>
    private static async Task<(int Pages, Statement Mark)> CardAsync(SqlServerFixture own, long documentId)
    {
        var recorder = new JournalCommands();
        await using var db = own.CreateContext(recorder);
        var store = new DocumentStore(db);
        _ = await store.FindAsync(documentId, new PeriodKeyFilter(Month), CancellationToken.None);
        await db.Database.OpenConnectionAsync();
        var messages = new List<string>();
        ((SqlConnection)db.Database.GetDbConnection()).InfoMessage += (_, e) => messages.Add(e.Message);
        await db.Database.ExecuteSqlRawAsync("SET STATISTICS IO ON;");
        recorder.Seen.Clear();
        var card = await store.FindAsync(documentId, new PeriodKeyFilter(Month), CancellationToken.None);
        Assert.False(card!.HasLateEdits);
        return (JournalPages(messages), Assert.Single(recorder.Seen, s => s.Text.Contains("IsLateEdit", StringComparison.Ordinal)));
    }

    /// <summary>The second of two runs of the command, on a connection of its own.</summary>
    private static async Task<int> PagesAsync(SqlServerFixture own, Statement statement)
    {
        await using var connection = new SqlConnection(own.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        for (var run = 0; run < 2; run++)
        {
            messages.Clear();
            await using var command = connection.CreateCommand();
            command.CommandText = "SET STATISTICS IO ON; " + statement.Text;
            command.Parameters.AddRange([.. statement.Parameters.Select(p => (SqlParameter)((ICloneable)p).Clone())]);
            await command.ExecuteNonQueryAsync();
        }

        return JournalPages(messages);
    }

    private static int JournalPages(List<string> messages)
        => messages.SelectMany(m => PagesPattern().Matches(m)).Sum(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));

    [GeneratedRegex(@"'CellChange'\.\s+Scan count \d+, logical reads (\d+)")]
    private static partial Regex PagesPattern();

    [GeneratedRegex(@"WITH \(INDEX\(IX_CellChange_LateEdit\)[^)]*\)")]
    private static partial Regex HintPattern();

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
