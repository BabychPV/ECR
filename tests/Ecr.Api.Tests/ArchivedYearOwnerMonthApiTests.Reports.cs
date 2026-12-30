// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.Reports.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class ArchivedYearOwnerMonthApiTests
{
    private const string OfTable = "table";
    private const string AllCells = "all cells";
    private const string ByPermit = "cells by permit";

    private static readonly DateTime ReportsAt = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// An approved month does not change by itself, in a report either: with a table per month every view gives the numbers the page of the
    /// month shows, live and from the archive. A row added after the approval is in none of them.
    /// </summary>
    /// <remarks>
    /// One difference from the page is meant: while month routing is not on for all versions, the page still shows the later row; the report
    /// leaves it out there too, a view knows nothing of that setting.
    /// </remarks>
    [Theory]
    [InlineData(OfTable, false)]
    [InlineData(OfTable, true)]
    [InlineData(AllCells, false)]
    [InlineData(AllCells, true)]
    [InlineData(ByPermit, false)]
    [InlineData(ByPermit, true)]
    public async Task A_report_of_an_approved_first_month_does_not_give_a_later_row(string view, bool archived)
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
                if (archived)
                {
                    await january.AddLateRowAsync().ConfigureAwait(true);
                    await january.ArchiveAsync().ConfigureAwait(true);
                }
                else
                {
                    Assert.Equal([(Approved, 2)], await InReportAsync(january.Doc, view, name).ConfigureAwait(true));
                    await january.AddLateRowAsync().ConfigureAwait(true);
                }

                var page = (await ShownAsync(january.Doc, january.UserName, January, allVersions: true).ConfigureAwait(true)).Page;
                Assert.Contains("1111.25", page, StringComparison.Ordinal);
                Assert.DoesNotContain("3333.25", page, StringComparison.Ordinal);

                // The second number is the status the view gives with the row: 2 - approved.
                Assert.Equal([(Approved, 2)], await InReportAsync(january.Doc, view, name).ConfigureAwait(true));
            }).ConfigureAwait(true);
    }

    /// <summary>The page of a yearly document is one for the whole year and keeps the later row, so its reports keep it too.</summary>
    [Fact]
    public async Task A_report_of_a_yearly_document_keeps_a_later_row_as_its_page_does()
    {
        var name = string.Empty;
        var versionId = 0;
        try
        {
            await WithApprovedJanuaryAsync(
                async (_, doc) =>
                {
                    versionId = doc.TemplateVersionId;
                    await ExecuteAsync($"UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {versionId}").ConfigureAwait(true);
                    await UnderPermitAsync(doc).ConfigureAwait(true);
                    name = await PublishViewAsync(doc).ConfigureAwait(true);
                },
                async january =>
                {
                    await january.AddLateRowAsync().ConfigureAwait(true);
                    await BothRowsAsync().ConfigureAwait(true);
                    await january.ArchiveAsync().ConfigureAwait(true);
                    await BothRowsAsync().ConfigureAwait(true);

                    async Task BothRowsAsync()
                    {
                        var page = (await ShownAsync(january.Doc, january.UserName, January, allVersions: true).ConfigureAwait(true)).Page;
                        Assert.Contains("1111.25", page, StringComparison.Ordinal);
                        Assert.Contains("3333.25", page, StringComparison.Ordinal);
                        foreach (var view in new[] { OfTable, AllCells, ByPermit })
                        {
                            Assert.Equal([(Approved, 2), (3333.25m, 2)], await InReportAsync(january.Doc, view, name).ConfigureAwait(true));
                        }
                    }
                }).ConfigureAwait(true);
        }
        finally
        {
            await using var db = sql.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [versionId]).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A copy of a sheet has rows of its own in every month, so the rule of the first month is not for it: the page of an approved copy shows
    /// a later row, and its reports give it.
    /// </summary>
    [Fact]
    public async Task A_report_of_an_approved_sheet_copy_gives_the_rows_of_its_page()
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
                var copy = await ApprovedCopyWithLaterRowAsync(january.Doc).ConfigureAwait(true);

                var page = (await ShownAsync(copy, january.UserName, January, allVersions: true).ConfigureAwait(true)).Page;
                Assert.Contains("1111.25", page, StringComparison.Ordinal);
                Assert.Contains("3333.25", page, StringComparison.Ordinal);
                foreach (var view in new[] { OfTable, AllCells, ByPermit })
                {
                    Assert.Equal([(Approved, 2), (3333.25m, 2)], await InReportAsync(copy, view, name, copyOrdinal: 2).ConfigureAwait(true));
                }
            }).ConfigureAwait(true);
    }

    /// <summary>
    /// The index of the permits in headers is filtered: a procedure created with <c>QUOTED_IDENTIFIER OFF</c> could not write there (error 1934). There is none,
    /// and a document under a permit goes to the archive and comes back with its header.
    /// </summary>
    [Fact]
    public async Task A_document_under_a_permit_goes_to_the_archive_and_back_with_its_header()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, January, Last).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            January, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(true);
        await UnderPermitAsync(doc).ConfigureAwait(true);
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({January}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 1111.25, 0, 0);
            """).ConfigureAwait(true);
        var before = await StateAsync().ConfigureAwait(true);
        Assert.Equal((1, 1), (before.Permits.Count, before.Cells));

        await ArchiveAsync(doc).ConfigureAwait(true);
        var archived = await StateAsync().ConfigureAwait(true);
        await RestoreAsync(doc).ConfigureAwait(true);
        var after = await StateAsync().ConfigureAwait(true);

        Assert.Equal((0, 1), (archived.Cells, after.Cells));
        Assert.Equal(before.Permits, archived.Permits);
        Assert.Equal(before.Permits, after.Permits);
        await using var db = sql.CreateContext();
        Assert.Empty(await db.Database.SqlQueryRaw<string>(
            "SELECT OBJECT_NAME(m.object_id) AS Value FROM sys.sql_modules AS m WHERE m.uses_quoted_identifier = 0 OR m.uses_ansi_nulls = 0").ToListAsync().ConfigureAwait(true));

        async Task<(List<long?> Permits, int Cells)> StateAsync()
        {
            await using var read = sql.CreateContext();
            return (
                await read.DocumentHeaderValues.Where(v => v.DocumentId == doc.DocumentId).Select(v => v.ValueRegistryEntryId).ToListAsync().ConfigureAwait(false),
                await read.CellValues.CountAsync(c => c.TableRowId == doc.RowIds[0]).ConfigureAwait(false));
        }
    }

    /// <summary>Puts the document under a permit, in a field of its header: without one the view of the cells by permit is empty.</summary>
    private async Task UnderPermitAsync(TestDocument doc)
    {
        static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = sql.CreateContext();
        var registry = new RegistryDef(EcrCode.Create($"PRM_AY{tag}"), Text("Permits"), isTemporal: true);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var type = new PermitTypeDef(EcrCode.Create($"AY{tag}"), Text("Permit"), PermitCategory.Air, registry.Id);
        db.PermitTypeDefs.Add(type);
        await db.SaveChangesAsync().ConfigureAwait(false);
        type.Publish(1, ReportsAt);
        var permit = new RegistryEntry(registry.Id, EcrCode.Create($"A{tag}"), Text("A"), 1, ReportsAt);
        db.RegistryEntries.Add(permit);
        var field = new HeaderFieldDef(doc.TemplateVersionId, EcrCode.Create("PERMIT_H"), Text("Permit"), 1, CellDataType.Lookup);
        field.SetLookup(registry.Id);
        db.HeaderFieldDefs.Add(field);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.DocumentHeaderValues.Add(
            new DocumentHeaderValue(doc.DocumentId, field.Id, new DocumentHeaderValueData { ValueRegistryEntryId = permit.Id }));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>A copy of the sheet for January with one row, approved, and then a second row.</summary>
    private async Task<TestDocument> ApprovedCopyWithLaterRowAsync(TestDocument doc)
    {
        var month = new PeriodKey(January);
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        await using var db = sql.CreateContext();
        var original = await db.DocumentSheets
            .SingleAsync(s => s.DocumentId == doc.DocumentId && s.SheetDefId == doc.SheetDefId && s.CopyOfId == null).ConfigureAwait(false);
        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(month, instanceId, doc.DocumentId, doc.TableDefId, ReportsAt, copy.Id));
        db.TableRows.Add(new TableRow(month, rowId, instanceId, RowKey.Create("FIRST"), 1, ReportsAt));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await CellAsync(rowId, "1111.25").ConfigureAwait(false);

        await using (var approval = await db.Database.BeginTransactionAsync().ConfigureAwait(false))
        {
            var content = await new ApprovedContentStore(db).CaptureAsync(doc.SheetDefId, CancellationToken.None).ConfigureAwait(false);
            var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, January, copy.Id);
            state.Submit(1, ReportsAt);
            state.Approve(1, ReportsAt);
            state.HoldApprovedContent(content.BindingSetId, content.RowMark);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(false);
            await approval.CommitAsync().ConfigureAwait(false);
        }

        var laterId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        db.TableRows.Add(new TableRow(month, laterId, instanceId, RowKey.Create("LATER"), 2, ReportsAt));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await CellAsync(laterId, "3333.25").ConfigureAwait(false);
        return doc with { TableInstanceId = instanceId, RowIds = [rowId, laterId] };

        Task CellAsync(long row, string value)
            => ExecuteAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                VALUES ({January}, {row}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, {value}, 0, 0);
                """);
    }

    /// <summary>Publishes the version, makes its views and gives the name of the one of the table.</summary>
    private async Task<string> PublishViewAsync(TestDocument doc)
    {
        await using var db = sql.CreateContext();
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId).ConfigureAwait(false);
        version.Publish(publishedByUserId: 1, ReportsAt);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await new ReportViewGenerator(db).GenerateAsync(doc.TemplateVersionId, CancellationToken.None).ConfigureAwait(false);
        var template = await db.Templates.Where(t => t.Id == doc.TemplateId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        var table = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        return NotIdentifier().Replace($"v_{template}_{doc.SheetCode}_{table}", "_");
    }

    /// <summary>The numbers of January in the second column of the sheet or of its copy, each with the status given next to it, in order.</summary>
    private async Task<List<(decimal Value, int Status)>> InReportAsync(TestDocument doc, string view, string name, int copyOrdinal = 1)
    {
        await using var db = sql.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.Id == doc.ColumnDefIds[1]).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = view switch
        {
            OfTable => $"SELECT [{column}], _Status FROM rpt.[{name}] WHERE _DocumentId = @doc AND _PeriodKey = @period "
                + $"AND _SheetCopyOrdinal = @copy AND [{column}] IS NOT NULL ORDER BY 1",
            _ => $"SELECT ValueNumeric, Status FROM rpt.{(view == ByPermit ? "v_DocumentCellsByPermit" : "v_DocumentCells")} "
                + "WHERE DocumentId = @doc AND PeriodKey = @period AND SheetCopyOrdinal = @copy AND ColumnCode = @column ORDER BY 1",
        };
        command.Parameters.AddWithValue("@doc", doc.DocumentId);
        command.Parameters.AddWithValue("@period", January);
        command.Parameters.AddWithValue("@copy", copyOrdinal);
        command.Parameters.AddWithValue("@column", column);
        var rows = new List<(decimal, int)>();
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            rows.Add((reader.GetDecimal(0), Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture)));
        }

        return rows;
    }

    [GeneratedRegex("[^A-Za-z0-9_]")]
    private static partial Regex NotIdentifier();
}
