// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.CutOffReturn.cs
using System.Text;
using Ecr.Application.Documents;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class ArchivedYearOwnerMonthApiTests
{
    private const string Tables = "tables";
    private const string Rows = "tables and rows";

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
    public Task A_reader_answers_from_the_archive_until_the_year_is_given_back(string reader, string returned)
        => WithApprovedJanuaryAsync(RequireThirdColumnAsync, async january =>
        {
            await EnterMayAsync(january.Doc).ConfigureAwait(true);
            await january.AddLateRowAsync().ConfigureAwait(true);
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
            await ExecuteAsync($"""
                INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueDate, ValueBool,
                                           ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
                SELECT c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId, c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
                       c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty
                  FROM doc.CellValue AS c
                  JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                  JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                 WHERE i.PeriodKey BETWEEN {January} AND {Last} AND i.DocumentId = {january.Doc.DocumentId};
                INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, 1, r.IsOrphaned, r.ModifiedAt
                  FROM doc.TableRow AS r
                  JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                 WHERE i.PeriodKey BETWEEN {January} AND {Last} AND i.DocumentId = {january.Doc.DocumentId};
                INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
                SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId
                  FROM doc.TableInstance WHERE PeriodKey BETWEEN {January} AND {Last} AND DocumentId = {january.Doc.DocumentId};
                """).ConfigureAwait(true);
            try
            {
                Assert.Equal(live, await read().ConfigureAwait(true));
            }
            finally
            {
                await ExecuteAsync($"""
                    DELETE c FROM arc.CellValue AS c
                      JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                      JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                     WHERE i.DocumentId = {january.Doc.DocumentId};
                    DELETE r FROM arc.TableRow AS r
                      JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                     WHERE i.DocumentId = {january.Doc.DocumentId};
                    DELETE FROM arc.TableInstance WHERE DocumentId = {january.Doc.DocumentId};
                    """).ConfigureAwait(true);
            }
        });

    /// <summary>The same for the reports: they give the numbers of the page.</summary>
    [Theory]
    [InlineData(OfTable, Tables)]
    [InlineData(OfTable, Rows)]
    [InlineData(AllCells, Tables)]
    [InlineData(AllCells, Rows)]
    [InlineData(ByPermit, Tables)]
    [InlineData(ByPermit, Rows)]
    public async Task A_report_answers_from_the_archive_until_the_year_is_given_back(string view, string returned)
    {
        var name = string.Empty;
        await WithApprovedJanuaryAsync(
            async (_, doc) =>
            {
                await UnderPermitAsync(doc).ConfigureAwait(true);
                name = await PublishViewAsync(doc).ConfigureAwait(true);
            },
            async january =>
            {
                await january.ArchiveAsync().ConfigureAwait(true);
                Assert.Equal([(Approved, 2)], await InReportAsync(january.Doc, view, name).ConfigureAwait(true));

                await GiveBackPartlyAsync(january.Doc, returned).ConfigureAwait(true);
                Assert.Equal([(Approved, 2)], await InReportAsync(january.Doc, view, name).ConfigureAwait(true));
            }).ConfigureAwait(true);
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

    /// <summary>The first steps of <c>arc.usp_RestoreYear</c>, each committed by itself there: what is left when it stops after them.</summary>
    private Task GiveBackPartlyAsync(TestDocument doc, string returned)
        => ExecuteAsync($"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId
              FROM arc.TableInstance WHERE PeriodKey BETWEEN {January} AND {Last} AND DocumentId = {doc.DocumentId};
            IF {(returned == Rows ? 1 : 0)} = 1
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt)
            SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, r.IsDeleted, r.ModifiedAt
              FROM arc.TableRow AS r
              JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.PeriodKey BETWEEN {January} AND {Last} AND i.DocumentId = {doc.DocumentId};
            """);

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
