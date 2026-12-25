// tests/Ecr.Infrastructure.Tests/Persistence/PermitUsageAfterMoveTests.Cost.cs
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>What the questions about a permit read, by documents and by template versions.</summary>
public sealed partial class PermitUsageAfterMoveTests
{
    /// <summary>
    /// Measured with three older versions: up to 1 000 pages for one document and 170 more for each further one, 180 before the older
    /// months were found. With the codes compared inside the questions it was up to 1 080 for each document, or 12 000 for the first.
    /// </summary>
    private const int PagesOfOne = 3_000;
    private const int PagesOfEach = 300;

    private static readonly int[] Months = [202601, 202602, 202603, 202604, 202605, 202606];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_months_before_the_move_cost_as_many_pages_for_a_document_as_the_others()
    {
        const int many = 40;
        var one = await MeasureAsync(1);
        var all = await MeasureAsync(many);

        var tooMuch = one.Zip(all, (o, a) => (o.Name, One: o, Many: a))
            .Where(q => q.One.Commands != q.Many.Commands || q.One.Pages > PagesOfOne || q.Many.Pages > PagesOfOne + (many * PagesOfEach))
            .ToList();
        Assert.True(tooMuch.Count == 0, string.Join("\n", tooMuch));
    }

    private async Task<List<(string Name, int Commands, long Pages)>> MeasureAsync(int documents)
    {
        var world = await CostWorldAsync(documents, oldVersions: 3);
        try
        {
            var measured = new List<(string Name, int Commands, long Pages)>();
            foreach (var (name, ask) in Questions(world))
            {
                await using (var clear = sql.CreateContext())
                {
                    await clear.Database.ExecuteSqlRawAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE");
                }

                // The first answer compiles the plans; the pages of the second are those of the plans alone.
                await using var first = new CommandCosts(sql.ConnectionString);
                await first.RunAsync(ask);
                await using var second = new CommandCosts(sql.ConnectionString);
                await second.RunAsync(ask);
                measured.Add((name, second.All.Count, second.All.Sum(c => c.Reads)));
                output.WriteLine($"{documents} documents, {name}: commands {second.All.Count}, pages {second.All.Sum(c => c.Reads)}, cpu {second.All.Sum(c => c.Cpu)} ms");
            }

            return measured;
        }
        finally
        {
            await using var db = sql.CreateContext();
            await db.Database.ExecuteSqlAsync($"""
                DELETE r FROM arc.TableRow AS r JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                  JOIN doc.Document AS d ON d.Id = i.DocumentId AND d.ProjectId = {world.ProjectId};
                DELETE i FROM arc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId AND d.ProjectId = {world.ProjectId};
                """);
        }
    }

    private static IEnumerable<(string Name, Func<EcrDbContext, Task> Ask)> Questions(CostWorld w)
    {
        var none = CancellationToken.None;
        int[] projects = [w.ProjectId];
        var documents = w.Documents.Count;
        yield return ("where used, all months", async db =>
            Assert.Equal(documents, (await new PermitStore(db).FindUsagesAsync(w.Before, projects, null, 50, none)).Usage.DocumentCount));
        yield return ("where used, a month before the move", async db =>
            Assert.Equal(documents, (await new PermitStore(db).FindUsagesAsync(w.Before, projects, Months[2], 50, none)).Usage.DocumentCount));
        yield return ("documents of permits", async db =>
            Assert.Equal(documents, (await new PermitStore(db).CountUsedInDocumentsAsync([w.Before, w.After], projects, none))[w.Before]));
        yield return ("documents of a type", async db =>
            Assert.Equal(documents, (await new PermitStore(db).CountTypeUsedInDocumentsAsync([w.RegistryId], projects, none))[w.RegistryId]));
        yield return ("documents of an entry", async db =>
            Assert.Equal(documents, (await new RegistryStore(db).FindEntryDocumentsAsync(w.Before, projects, 50, none)).Total));
        yield return ("parts of a row", async db =>
            Assert.True(await new PermitHistoryStore(db).RowHasPartsOfAsync(w.Documents[0], w.NewTableId, null, "R1", w.Before, none)));
    }

    /// <summary>
    /// Documents of one project and one template: five tables of thirty columns, six months, the last one on the newest version. The codes
    /// are those of forty other templates too, as in a real catalog: a statement that starts from a code reads them all. Two months are in
    /// the archive as well, so that the questions to it have something to read.
    /// </summary>
    private async Task<CostWorld> CostWorldAsync(int documentCount, int oldVersions)
    {
        var permits = await PermitsAsync(2);
        var now = new DateTime(2026, 1, 15, 9, 0, 0, DateTimeKind.Utc);
        var seed = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Months[0], columnCount: 1, rowCount: 1);
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var templates = Enumerable.Range(0, 41).Select(i => new Template(EcrCode.Create($"PC{tag}_{i}"), Text("Cost"), 1, now)).ToList();
        db.Templates.AddRange(templates);
        await db.SaveChangesAsync();
        var versions = templates
            .SelectMany((t, i) => Enumerable.Range(1, i == 0 ? oldVersions + 1 : 2).Select(v => new TemplateVersion(t.Id, $"{v}.0.0", 1, now))).ToList();
        db.TemplateVersions.AddRange(versions);
        await db.SaveChangesAsync();
        var sheets = versions.Select(v => new SheetDef(v.Id, EcrCode.Create("MAIN"), Text("Sheet"), 1)).ToList();
        db.SheetDefs.AddRange(sheets);
        await db.SaveChangesAsync();
        var tables = sheets.SelectMany((s, i) => Enumerable.Range(1, i <= oldVersions ? 5 : 1).Select(t => new TableDef(
            s.Id, EcrCode.Create($"T{t}"), Text("Table"), t, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed))).ToList();
        db.TableDefs.AddRange(tables);
        await db.SaveChangesAsync();
        var columns = tables.SelectMany(t => Enumerable.Range(1, 30)
            .Select(c => new ColumnDef(t.Id, EcrCode.Create($"C{c}"), Text("Column"), c, CellDataType.Decimal))).ToList();
        db.ColumnDefs.AddRange(columns);
        var documents = Enumerable.Range(1, documentCount).Select(i => new Document(seed.ProjectId, $"PC{tag}_{i}", 1, now)).ToList();
        db.Documents.AddRange(documents);
        await db.SaveChangesAsync();
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        foreach (var month in Months)
        {
            await builder.AddPeriodAsync(seed, new PeriodKey(month));
        }

        // The older months are shared among the old versions in their order; the last month is on the newest one.
        var ofMonths = Months.SelectMany((m, i) => tables.GetRange((i == Months.Length - 1 ? oldVersions : i * oldVersions / (Months.Length - 1)) * 5, 5)
            .Select(t => new { m, t = t.Id }));
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT o.m, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, o.t, {now}, {now}
              FROM doc.Document AS d
             CROSS JOIN OPENJSON({JsonSerializer.Serialize(ofMonths)}) WITH (m int, t int) AS o
             WHERE d.ProjectId = {seed.ProjectId} AND d.Id <> {seed.DocumentId};
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            SELECT i.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, i.Id, CONCAT('R', n.n), n.n, {now}
              FROM doc.TableInstance AS i
              JOIN doc.Document AS d ON d.Id = i.DocumentId AND d.ProjectId = {seed.ProjectId} AND d.Id <> {seed.DocumentId}
             CROSS JOIN (VALUES (1), (2), (3), (4), (5)) AS n(n);
            """);

        var newTable = tables[oldVersions * 5].Id;
        var column = columns.Where(c => c.TableDefId == newTable).Select(c => c.Id).ElementAt(1);
        var user = await db.Users.Select(u => u.Id).FirstAsync();
        foreach (var document in documents)
        {
            db.PermitSegments.Add(PermitSegment.ForRow(document.Id, newTable, null, "R1", column, new(2026, 1, 1), permits.Ids[0], user, now));
            db.PermitSegments.Add(PermitSegment.ForRow(document.Id, newTable, null, "R1", column, FirstOfJune, permits.Ids[1], user, now));
            db.CellPermitParts.Add(new CellPermitPart(
                Months[1], document.Id, newTable, null, "R1", column, 1, permits.Ids[0], new(2026, 2, 1), new(2026, 2, 12), 3m));
        }

        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT i.PeriodKey, i.Id, i.DocumentId, i.TableDefId, i.CreatedAt, i.ModifiedAt, i.SheetCopyId
              FROM doc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId
             WHERE d.ProjectId = {seed.ProjectId} AND i.PeriodKey <= {Months[1]};
            INSERT arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, r.IsDeleted, r.IsOrphaned, r.ModifiedAt
              FROM doc.TableRow AS r JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
              JOIN doc.Document AS d ON d.Id = i.DocumentId AND d.ProjectId = {seed.ProjectId};
            """);
        return new CostWorld(seed.ProjectId, [.. documents.Select(d => d.Id)], newTable, permits.RegistryId, permits.Ids[0], permits.Ids[1]);
    }

    private sealed record CostWorld(int ProjectId, IReadOnlyList<long> Documents, int NewTableId, int RegistryId, long Before, long After);

    /// <summary>Pages and processor time of every command, read from the counters of its session on a second connection.</summary>
    private sealed class CommandCosts(string connectionString) : DbCommandInterceptor, IAsyncDisposable
    {
        private readonly SqlConnection _asked = new(connectionString);
        private readonly SqlConnection _asking = new(connectionString);
        private short _session;
        private (long Reads, long Cpu) _before;

        public List<(string Text, long Reads, long Cpu)> All { get; } = [];

        private string? _text;

        public async Task RunAsync(Func<EcrDbContext, Task> ask)
        {
            await _asked.OpenAsync();
            await _asking.OpenAsync();
            _session = Convert.ToInt16(_asked.ServerProcessId, CultureInfo.InvariantCulture);
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(_asked).AddInterceptors(this).Options);
            await ask(db);
            Close();
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Close();
            _text = command.CommandText;
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }

        /// <summary>The previous command has ended: its session is idle and its counters are complete.</summary>
        private void Close()
        {
            using var counters = _asking.CreateCommand();
            counters.CommandText = "SELECT logical_reads, CAST(cpu_time AS bigint) FROM sys.dm_exec_sessions WHERE session_id = @id";
            counters.Parameters.AddWithValue("@id", _session);
            using var reader = counters.ExecuteReader();
            Assert.True(reader.Read());
            var now = (Reads: reader.GetInt64(0), Cpu: reader.GetInt64(1));
            if (_text is { } text)
            {
                All.Add((text, now.Reads - _before.Reads, now.Cpu - _before.Cpu));
            }

            _before = now;
        }

        public async ValueTask DisposeAsync()
        {
            await _asked.DisposeAsync();
            await _asking.DisposeAsync();
        }
    }
}
