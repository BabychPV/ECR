// tests/Ecr.Api.Tests/UnitLimitsApiTests.Price.cs
using System.Diagnostics;
using System.Net;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F82: what the limits cost one check, alone and among 1,000 documents of the same template.</summary>
public sealed partial class UnitLimitsApiTests
{
    /// <summary>
    /// A template with units costs two commands more than the same one without them (the units and their dimensions, once for all tables);
    /// 999 documents more cost no command and no pages of other documents.
    /// </summary>
    [Fact]
    public async Task The_limits_cost_two_small_reads_and_not_more_with_a_thousand_documents()
    {
        var plain = await ArrangeAsync(42m, 870m, units: false, required: true).ConfigureAwait(true);
        var withUnits = await ArrangeAsync(1000m, 870m, required: true).ConfigureAwait(true);

        var before = await MeasureAsync("without units", plain).ConfigureAwait(true);
        var alone = await MeasureAsync("with units", withUnits).ConfigureAwait(true);
        await AddDocumentsAsync(withUnits.Doc, 999).ConfigureAwait(true);
        var among = await MeasureAsync("with units, 1,000 documents", withUnits).ConfigureAwait(true);

        Assert.True(alone.Commands == before.Commands + 2, $"{before.Commands} commands without units, {alone.Commands} with them");
        Assert.True(among.Commands == alone.Commands, $"{alone.Commands} commands for 1 document, {among.Commands} for 1,000");
        Assert.True(
            among.CellPages <= alone.CellPages + 10 && among.Pages <= alone.Pages * 1.5,
            $"pages: {alone.Pages} ({alone.CellPages} of cells) for 1 document, {among.Pages} ({among.CellPages}) for 1,000");
    }

    /// <summary>A template with no rule, no required column and no unit reads neither units nor cells, as before.</summary>
    [Fact]
    public async Task A_template_without_units_reads_no_units()
    {
        var plain = await ArrangeAsync(42m, 870m, units: false).ConfigureAwait(true);

        var measured = await MeasureAsync("no rule, no unit", plain).ConfigureAwait(true);

        Assert.Equal((0, 0), (measured.UnitPages, measured.CellPages));
    }

    /// <summary>The commands and pages of the check, or of <paramref name="path"/> after a check that filled the caches.</summary>
    private async Task<Price> MeasureAsync(string what, Scenario s, string path = "validate", HttpStatusCode expected = HttpStatusCode.OK)
    {
        await using var session = await OpenAsync(s).ConfigureAwait(false);
        (await session.PostAsync(HttpStatusCode.OK, "validate", new { periodKey = January }).ConfigureAwait(false)).Dispose();

        var trace = ActivityTraceId.CreateRandom();
        var commands = new List<SqlCommand>();
        using (new SqlClientCommandCounter(new CommandTally(), command =>
               {
                   var mine = Activity.Current?.TraceId == trace;
                   if (mine)
                   {
                       lock (commands)
                       {
                           commands.Add(((SqlCommand)command).Clone());
                       }
                   }

                   return mine;
               }))
        {
            using var request = session.Post(path, path == "submit" ? Sheet(s.Doc) : new { periodKey = January });
            request.Headers.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
            (await session.SendAsync(expected, request).ConfigureAwait(false)).Dispose();
        }

        Assert.NotEmpty(commands);
        if (path == "submit")
        {
            // The pages come from running the commands again, and a submission writes.
            output.WriteLine($"PRICE {what}: {commands.Count} commands");
            return new Price(commands.Count, 0, 0, 0);
        }

        var (reads, _, _) = await PagedOpenLoadKit.LogicalReadsAsync(sql.ConnectionString, commands).ConfigureAwait(false);
        output.WriteLine($"PRICE {what}: {commands.Count} commands, {reads.Values.Sum()} pages: {PagedOpenLoadKit.FormatReads(reads)}");
        return new Price(commands.Count, reads.Values.Sum(), reads.GetValueOrDefault("CellValue"), reads.GetValueOrDefault("Unit"));
    }

    /// <summary>More documents of the project with the same table, rows and numbers.</summary>
    private async Task AddDocumentsAsync(TestDocument doc, int count)
    {
        var rows = doc.RowIds.Count;
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var firstInstance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", count, CancellationToken.None).ConfigureAwait(false);
        var firstRow = await loader.ReserveIdsAsync("doc.TableRowSeq", count * rows, CancellationToken.None).ConfigureAwait(false);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        await db.Database.ExecuteSqlRawAsync(
            """
            DECLARE @new TABLE (Id bigint PRIMARY KEY);
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO @new
            SELECT d.ProjectId, CONCAT(d.BusinessKey, N'_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                           FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
             WHERE d.Id = @doc;

            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT @period, @firstInstance + ROW_NUMBER() OVER (ORDER BY Id) - 1, Id, @table, SYSUTCDATETIME(), SYSUTCDATETIME() FROM @new;

            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
            SELECT @period, @firstRow + ((t.Id - @firstInstance) * @rows) + r.Ordinal - 1, t.Id, r.RowKey, r.RowDefId, r.Ordinal, SYSUTCDATETIME()
              FROM doc.TableInstance AS t
             CROSS JOIN doc.TableRow AS r
             WHERE t.PeriodKey = @period AND t.Id BETWEEN @firstInstance AND @firstInstance + @count - 1
               AND r.PeriodKey = @period AND r.TableInstanceId = @instance;

            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString)
            SELECT @period, copy.Id, c.ColumnDefId, c.TableDefId, c.ValueNumeric, c.ValueString
              FROM doc.TableRow AS copy
              JOIN doc.TableRow AS r ON r.PeriodKey = @period AND r.TableInstanceId = @instance AND r.Ordinal = copy.Ordinal
              JOIN doc.CellValue AS c ON c.PeriodKey = @period AND c.TableRowId = r.Id
             WHERE copy.PeriodKey = @period AND copy.TableInstanceId BETWEEN @firstInstance AND @firstInstance + @count - 1;
            """,
            new SqlParameter("@count", count),
            new SqlParameter("@doc", doc.DocumentId),
            new SqlParameter("@period", January),
            new SqlParameter("@firstInstance", firstInstance),
            new SqlParameter("@firstRow", firstRow),
            new SqlParameter("@rows", rows),
            new SqlParameter("@table", doc.TableDefId),
            new SqlParameter("@instance", doc.TableInstanceId)).ConfigureAwait(false);
        Assert.Equal(count + 1, await db.TableInstances.CountAsync(i => i.TableDefId == doc.TableDefId).ConfigureAwait(false));
    }

    private sealed record Price(int Commands, long Pages, long CellPages, long UnitPages);
}
