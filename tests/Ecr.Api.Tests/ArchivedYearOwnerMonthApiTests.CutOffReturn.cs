// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.CutOffReturn.cs
using System.Text;
using Ecr.Application.Documents;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class ArchivedYearOwnerMonthApiTests
{
    /// <summary>
    /// A year is given back step by step: its tables, its rows, then its numbers, and the archive is emptied last. When that is going on, or
    /// was cut off, every reader answers from the archive, which is still whole, and not from the part that is live already.
    /// </summary>
    [Theory]
    [InlineData("page", Tables)]
    [InlineData("page", Rows)]
    [InlineData("export", Tables)]
    [InlineData("export", Rows)]
    [InlineData("required inputs", Tables)]
    [InlineData("required inputs", Rows)]
    [InlineData("fill", Tables)]
    [InlineData("fill", Rows)]
    [InlineData("comparison", Tables)]
    [InlineData("comparison", Rows)]
    [InlineData("comparison without month routing", Tables)]
    [InlineData("comparison without month routing", Rows)]
    [InlineData("page", Running)]
    [InlineData("export", Running)]
    [InlineData("required inputs", Running)]
    [InlineData("fill", Running)]
    [InlineData("comparison", Running)]
    [InlineData("comparison without month routing", Running)]
    [InlineData("page", Again)]
    [InlineData("export", Again)]
    [InlineData("required inputs", Again)]
    [InlineData("fill", Again)]
    [InlineData("comparison", Again)]
    [InlineData("comparison without month routing", Again)]
    public Task A_reader_answers_from_the_archive_until_the_year_is_given_back(string reader, string returned)
        => WithApprovedJanuaryAsync(RequireThirdColumnAsync, async january =>
        {
            await EnterMayAsync(january.Doc).ConfigureAwait(true);
            await january.AddLateRowAsync().ConfigureAwait(true);
            await ArchivedBeforeAsync(january, returned).ConfigureAwait(true);
            var read = ReaderOf(reader, january);
            await january.ArchiveAsync().ConfigureAwait(true);
            var archived = await read().ConfigureAwait(true);
            Assert.NotEqual(string.Empty, archived);

            await GiveBackPartlyAsync(january.Doc, returned).ConfigureAwait(true);
            Assert.Equal(archived, await read().ConfigureAwait(true));
        });

    /// <summary>
    /// A move into the archive that failed leaves its copy there, and people go on working with the live year: no reader takes the copy, which gets
    /// older with every change. Here the rows of the copy are deleted ones, so that an answer from it is another one.
    /// </summary>
    [Theory]
    [InlineData("page")]
    [InlineData("export")]
    [InlineData("required inputs")]
    [InlineData("fill")]
    [InlineData("comparison")]
    [InlineData("comparison without month routing")]
    public Task A_reader_never_answers_from_the_copy_of_a_move_that_failed(string reader)
        => WithApprovedJanuaryAsync(RequireThirdColumnAsync, async january =>
        {
            await EnterMayAsync(january.Doc).ConfigureAwait(true);
            var read = ReaderOf(reader, january);
            var live = await read().ConfigureAwait(true);
            Assert.NotEqual(string.Empty, live);
            await WithCopyOfAFailedMoveAsync(january.Doc, async () => Assert.Equal(live, await read().ConfigureAwait(true))).ConfigureAwait(true);
        });

    /// <summary>
    /// The year has a table the copy of the failed move doesn't know: it came with a later version of the template. The comparison has it, and the
    /// tables that are in the copy too.
    /// </summary>
    /// <param name="routing">Whether the values come from the months that own the columns.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task The_comparison_has_a_table_that_appeared_after_a_move_that_failed(bool routing)
    {
        TestDocument? later = null;
        return WithApprovedJanuaryAsync(
            async (builder, doc) =>
            {
                later = await builder.AddTableAsync(doc, TableLayoutKind.MonthsInColumns, monthColumns: 12, rowCount: 1).ConfigureAwait(false);
                await ExecuteAsync($"""
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                    VALUES ({January}, {later.RowIds[0]}, {later.ColumnDefIds[1]}, {later.TableDefId}, 4444.25, 0, 0);
                    """).ConfigureAwait(false);
            },
            january => WithCopyOfAFailedMoveAsync(
                january.Doc,
                async () =>
                {
                    var compared = await CurrentValuesAsync(january, routing).ConfigureAwait(true);
                    Assert.Contains("1111.25", compared, StringComparison.Ordinal);
                    Assert.Contains("4444.25", compared, StringComparison.Ordinal);
                },
                without: later!.TableDefId));
    }

    /// <summary>The copy of the year in the archive after a move that failed; all its rows are deleted ones. It is gone in the end.</summary>
    /// <param name="doc">Document.</param>
    /// <param name="act">What happens while the copy is there.</param>
    /// <param name="without">A table the copy doesn't have.</param>
    private async Task WithCopyOfAFailedMoveAsync(TestDocument doc, Func<Task> act, int without = 0)
    {
        await ExecuteAsync($"""
            INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueDate, ValueBool,
                                       ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
            SELECT c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId, c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
                   c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty
              FROM doc.CellValue AS c
              JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.PeriodKey BETWEEN {January} AND {Last} AND i.DocumentId = {doc.DocumentId} AND i.TableDefId <> {without};
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, 1, r.IsOrphaned, r.ModifiedAt
              FROM doc.TableRow AS r
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.PeriodKey BETWEEN {January} AND {Last} AND i.DocumentId = {doc.DocumentId} AND i.TableDefId <> {without};
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId
              FROM doc.TableInstance WHERE PeriodKey BETWEEN {January} AND {Last} AND DocumentId = {doc.DocumentId} AND TableDefId <> {without};
            """).ConfigureAwait(false);
        try
        {
            await act().ConfigureAwait(false);
        }
        finally
        {
            await ExecuteAsync($"""
                DELETE c FROM arc.CellValue AS c
                  JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                  JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                 WHERE i.DocumentId = {doc.DocumentId};
                DELETE r FROM arc.TableRow AS r
                  JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                 WHERE i.DocumentId = {doc.DocumentId};
                DELETE FROM arc.TableInstance WHERE DocumentId = {doc.DocumentId};
                """).ConfigureAwait(false);
        }
    }

    private Func<Task<string>> ReaderOf(string reader, ApprovedJanuary january)
        => reader switch
        {
            "page" => async () => (await ShownAsync(january.Doc, january.UserName, January, allVersions: true).ConfigureAwait(true)).Page,
            "export" => () => ExportAsync(january.Doc),
            "required inputs" => () => RequiredInputsAsync(january),
            "fill" => () => FillAsync(january),
            "comparison" => () => CurrentValuesAsync(january),
            _ => () => CurrentValuesAsync(january, allVersions: false),
        };

    private async Task<string> ExportAsync(TestDocument doc)
    {
        using var app = MonthRoutedApp();
        using var scope = app.Services.CreateScope();
        var export = await scope.ServiceProvider.GetRequiredService<DocumentDataExporter>()
            .ExportAsync(doc.DocumentId, January, "json", includeFormulas: false, hiddenTables: null, hiddenColumns: null, CancellationToken.None)
            .ConfigureAwait(false);
        return Encoding.UTF8.GetString(export);
    }
}
