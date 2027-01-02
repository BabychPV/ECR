// tests/Ecr.Infrastructure.Tests/Persistence/PermitUsageAfterMoveTests.Cost.cs
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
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
    /// What one look through the history costs: the server goes either from the segments of the whole database, or from the documents of
    /// the project, and then reads for each document all segments and the document of every period. So the pages follow what other
    /// tests left here, and a plain number is no limit.
    /// </summary>
    /// <remarks>
    /// Measured on the code before the older months were found and on this one, in the same three rounds of a growing database, 40
    /// documents with three older versions: "all months" 13 646, 35 340, 52 742 pages before and 14 703, 39 278, 57 864 after; the most
    /// expensive statement 3 346, 8 793, 13 173 before and 3 031, 8 154, 12 449 after. One statement is about one look, a question of 17
    /// commands about five; the limits leave twice as much, because the server changes its plans with the statistics.
    /// For one document the server may still go from the segments or the entries of the whole database: one statement read up to 3 937
    /// pages before the change and up to 3 203 after it. That is the fixed part; it does not grow with the documents.
    /// "Where used" has 18 commands since F327: one more asks which column the months of the listed records have, and only if a table has versions.
    /// </remarks>
    private const int LooksOfStatement = 3;
    private const int LooksOfQuestion = 10;
    private const int RecordsOfPage = 80;
    private const int PagesOfDocument = 60;
    private const int FixedPages = 5_000;

    private static readonly int[] Months = [202601, 202602, 202603, 202604, 202605, 202606];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_months_before_the_move_cost_as_many_pages_for_a_document_as_the_others()
    {
        var one = await MeasureAsync(1);
        var all = await MeasureAsync(40);

        Assert.DoesNotContain(one.Concat(all), q => q.IsTooMuch);
        Assert.Equal(one.Select(q => q.Commands), all.Select(q => q.Commands));
    }

    /// <summary>
    /// A later permit of a row is told once for each month it is in force in, as the limits of a reader differ by month. Six more months cost the pages of
    /// those months and no command more.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_places_of_a_later_permit_cost_as_many_pages_for_a_month_as_the_others()
    {
        const int documents = 40;
        int[] more = [202607, 202608, 202609, 202610, 202611, 202612];
        var world = await CostWorldAsync(documents, oldVersions: 3);
        try
        {
            var one = await PlacesOfLaterPermitAsync(world, documents);
            await AddMonthsAsync(world, more);
            var seven = await PlacesOfLaterPermitAsync(world, documents * (1 + more.Length));

            output.WriteLine($"One month: {one.Pages} pages, seven months: {seven.Pages}; {one.Commands} commands");
            Assert.Equal(one.Commands, seven.Commands);
            Assert.True(
                seven.Pages <= one.Pages + FixedPages + (documents * more.Length * PagesOfDocument),
                $"{one.Pages} pages for one month, {seven.Pages} for seven");
        }
        finally
        {
            await RemoveArchivedAsync(world);
        }
    }

    /// <summary>
    /// The cells of a permit are asked for without <c>doc.Document</c>: with it the server may start from that small table and look for the cells of each
    /// document. The projects are asked once, afterwards.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_places_in_cells_are_asked_for_without_their_documents()
    {
        var world = await CostWorldAsync(1, oldVersions: 1);
        try
        {
            var recorder = new PlanRecorder { IsOn = true };
            await using var db = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options);
            var store = new PermitStore(db);
            Assert.NotEmpty((await store.FindPlacesAsync([world.InCell], [world.ProjectId], default)).Places);
            Assert.NotEmpty((await store.FindTypePlacesAsync([world.RegistryId], [world.ProjectId], default)).Places);
            Assert.NotEmpty((await store.FindUsagesAsync(world.InCell, [world.ProjectId], null, 0, default, withPlaces: true)).AllPlaces!.Places);

            // The numbers above the list are counted by other questions.
            var asked = recorder.Commands.Select(c => c.Text)
                .Where(t => (t.Contains("[doc].[CellValue]", StringComparison.Ordinal) || t.Contains("JOIN doc.CellValue AS c ON c.ValueRegistryEntryId = e.Id", StringComparison.Ordinal)) && !t.StartsWith("SELECT COUNT(", StringComparison.Ordinal)).ToList();
            Assert.Equal(3, asked.Count);
            Assert.DoesNotContain(asked, t => t.Contains("[doc].[Document]", StringComparison.Ordinal) || t.Contains(" doc.Document ", StringComparison.Ordinal));
        }
        finally
        {
            await RemoveArchivedAsync(world);
        }
    }

    private async Task<(int Commands, long Pages)> PlacesOfLaterPermitAsync(CostWorld world, int expected)
    {
        async Task Ask(EcrDbContext db)
            => Assert.Equal(expected, (await new PermitStore(db).FindPlacesAsync([world.After], [world.ProjectId], CancellationToken.None)).Places.Count);

        await using var first = new CommandCosts(sql.ConnectionString);
        await first.RunAsync(Ask);
        await using var second = new CommandCosts(sql.ConnectionString);
        await second.RunAsync(Ask);
        return (second.All.Count, second.All.Sum(c => c.Reads));
    }

    /// <summary>The tables of the last month, with their rows, in more months.</summary>
    private async Task AddMonthsAsync(CostWorld world, int[] months)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        foreach (var month in months)
        {
            await builder.AddPeriodAsync(world.Seed, new PeriodKey(month));
        }

        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT m.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, i.DocumentId, i.TableDefId, i.CreatedAt, i.ModifiedAt
              FROM doc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId
             CROSS JOIN (SELECT CAST(j.[value] AS int) AS PeriodKey FROM OPENJSON({JsonSerializer.Serialize(months)}) AS j) AS m
             WHERE d.ProjectId = {world.ProjectId} AND d.Id <> {world.Seed.DocumentId} AND i.PeriodKey = {Months[^1]};
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            SELECT i.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, i.Id, CONCAT('R', n.n), n.n, i.ModifiedAt
              FROM doc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId
             CROSS JOIN (VALUES (1), (2), (3), (4), (5)) AS n(n)
             WHERE d.ProjectId = {world.ProjectId} AND d.Id <> {world.Seed.DocumentId} AND i.PeriodKey > {Months[^1]};
            """);
    }

    /// <summary>
    /// The archive of parts is read a fixed number of times, not once for each live part of the permit: the permit is newer than the statistics, and the
    /// server took it for one part. 40 documents beside 20 000 archived parts of others read 800 000 of their rows.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_archived_parts_of_others_are_not_read_again_for_each_document()
    {
        const long firstId = 7_000_000_000;
        var world = await CostWorldAsync(40, oldVersions: 1);
        try
        {
            await using (var crowd = sql.CreateContext())
            {
                await crowd.Database.ExecuteSqlAsync($"""
                    INSERT arc.CellPermitPart (PeriodKey, Id, DocumentId, TableDefId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric)
                    SELECT {Months[0]}, {firstId} + n.value, -1 - n.value % 100, p.TableDefId, CONCAT(N'R', n.value), p.ColumnDefId, 1, {world.After}, '20260101', '20260110', 1
                      FROM (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY a.object_id) AS value FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                     CROSS JOIN (SELECT TOP (1) q.TableDefId, q.ColumnDefId FROM doc.CellPermitPart AS q WHERE q.DocumentId = {world.Documents[0]}) AS p;
                    """);
            }

            var recorder = new PlanRecorder { IsOn = true };
            await using (var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options))
            {
                Assert.Equal(40, (await new PermitStore(db).FindUsagesAsync(world.Before, [world.ProjectId], null, 50, default)).Usage.DocumentCount);
                Assert.Equal(40, (await new PermitStore(db).CountUsedInDocumentsAsync([world.Before], [world.ProjectId], default))[world.Before]);
            }

            await using var connection = new SqlConnection(sql.ConnectionString);
            await connection.OpenAsync();
            var archived = (await PlanStep.ReplayAsync(connection, null, recorder))
                .Where(s => s.Table == "CellPermitPart" && s.Index.StartsWith("CCI_arc", StringComparison.Ordinal)).ToList();
            output.WriteLine(string.Join(Environment.NewLine, archived));
            Assert.NotEmpty(archived);
            Assert.DoesNotContain(archived, s => s.Lookups >= 40);  // once for each thread at most, not for each document
        }
        finally
        {
            await using var db = sql.CreateContext();
            await db.Database.ExecuteSqlAsync($"DELETE arc.CellPermitPart WHERE PeriodKey = {Months[0]} AND Id > {firstId} AND Id <= {firstId + 20_000}");
            await RemoveArchivedAsync(world);
        }
    }

    /// <summary>
    /// Rows and permits of other projects cost a question about this one nothing: ten times as many of them, the same pages. The server used to copy all rows
    /// of the database into a temporary index first, and to ask of every permit in the history whether its row is alive. The history itself is read whole.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2_500)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Rows_of_other_projects_are_not_read(int unusedPermitsOfType)
    {
        var world = await CostWorldAsync(1, oldVersions: 3);
        await using (var more = sql.CreateContext())
        {
            var unused = Enumerable.Range(1, unusedPermitsOfType)
                .Select(i => new RegistryEntry(world.RegistryId, EcrCode.Create($"U{i}"), Text($"U-{i}"))).ToList();
            more.RegistryEntries.AddRange(unused);
            await more.SaveChangesAsync();
            world = world with { Unused = [.. unused.Select(e => e.Id)] };
        }

        var foreign = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Months[1], columnCount: 1, rowCount: 5);
        var permit = (await PermitsAsync(1)).Ids[0];
        var prefix = $"CR{Guid.NewGuid():N}"[..10];
        try
        {
            await CrowdAsync(foreign, permit, prefix + "a", 1_000);
            var few = await PagesOfQuestionsAsync(world);
            var history = await HistoryPagesAsync();
            for (var portion = 1; portion <= 3; portion++)
            {
                await CrowdAsync(foreign, permit, $"{prefix}b{portion}", 3_000);
            }

            var many = await PagesOfQuestionsAsync(world);

            // The new records may fill pages of deleted ones, and pages are given back meanwhile: then the history looks as if it had not grown.
            var grown = Math.Max(2 * 9_000 / RecordsOfPage, await HistoryPagesAsync() - history);

            output.WriteLine(string.Join(Environment.NewLine, few.Zip(many, (f, m) => $"{f.Name}: {f.Pages} pages, with ten times the foreign rows {m.Pages}")));
            output.WriteLine($"The history has {grown} pages more");

            // An index may get one more level, and each look through the history reads what was added to it.
            Assert.DoesNotContain(few.Zip(many), q => q.Second.Pages > (q.First.Pages * 3 / 2) + 100 + (LooksOfQuestion * grown));
        }
        finally
        {
            await using var db = sql.CreateContext();
            db.Database.SetCommandTimeout(300);
            await db.Database.ExecuteSqlAsync($"""
                DELETE doc.CellPermitPart WHERE RegistryEntryId = {permit};
                DELETE doc.PermitSegment WHERE RegistryEntryId = {permit};
                CHECKPOINT;
                DELETE r FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                  JOIN doc.Document AS d ON d.Id = i.DocumentId WHERE d.ProjectId = {foreign.ProjectId} AND d.BusinessKey LIKE {prefix + "%"};
                CHECKPOINT;
                DELETE i FROM doc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId
                 WHERE d.ProjectId = {foreign.ProjectId} AND d.BusinessKey LIKE {prefix + "%"};
                CHECKPOINT;
                DELETE doc.Document WHERE ProjectId = {foreign.ProjectId} AND BusinessKey LIKE {prefix + "%"};
                """);
            await RemoveArchivedAsync(world);
        }
    }

    private async Task<long> HistoryPagesAsync()
    {
        await using var db = sql.CreateContext();
        return await db.Database.SqlQuery<long>($"""
            SELECT SUM(p.used_page_count) AS Value FROM sys.dm_db_partition_stats AS p
             WHERE p.object_id IN (OBJECT_ID(N'doc.PermitSegment'), OBJECT_ID(N'doc.CellPermitPart')) AND p.index_id = 1
            """).SingleAsync();
    }

    /// <summary>Documents of another project, five rows each, a permit with a date and a part of a month in the first one, and statistics that know them.</summary>
    private async Task CrowdAsync(TestDocument like, long permit, string prefix, int count)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT({prefix}, n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
             WHERE d.Id = {like.DocumentId};
            CHECKPOINT;
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {like.PeriodKey.Value}, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, {like.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME()
              FROM doc.Document AS d WHERE d.ProjectId = {like.ProjectId} AND d.BusinessKey LIKE {prefix + "%"};
            CHECKPOINT;
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            SELECT i.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, i.Id, CONCAT(N'R', n.n), n.n, SYSUTCDATETIME()
              FROM doc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId AND d.ProjectId = {like.ProjectId} AND d.BusinessKey LIKE {prefix + "%"}
             CROSS JOIN (VALUES (1), (2), (3), (4), (5)) AS n(n)
             WHERE i.PeriodKey = {like.PeriodKey.Value};
            CHECKPOINT;
            INSERT INTO doc.PermitSegment (DocumentId, TableDefId, RowKey, ColumnDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt)
            SELECT d.Id, {like.TableDefId}, N'R1', {like.ColumnDefIds[0]}, '20260101', {permit}, (SELECT MIN(u.Id) FROM sec.[User] AS u), SYSUTCDATETIME()
              FROM doc.Document AS d WHERE d.ProjectId = {like.ProjectId} AND d.BusinessKey LIKE {prefix + "%"};
            CHECKPOINT;
            INSERT INTO doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric)
            SELECT {like.PeriodKey.Value}, d.Id, {like.TableDefId}, N'R1', {like.ColumnDefIds[0]}, 1, {permit}, '20260201', '20260212', 3
              FROM doc.Document AS d WHERE d.ProjectId = {like.ProjectId} AND d.BusinessKey LIKE {prefix + "%"};
            UPDATE STATISTICS doc.PermitSegment; UPDATE STATISTICS doc.CellPermitPart;
            UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.Document;
            """);
    }

    private async Task<List<(string Name, long Pages)>> PagesOfQuestionsAsync(CostWorld world)
    {
        var pages = new List<(string Name, long Pages)>();
        foreach (var (name, _, ask) in Questions(world))
        {
            await using var first = new CommandCosts(sql.ConnectionString);
            await first.RunAsync(ask);
            await using var second = new CommandCosts(sql.ConnectionString);
            await second.RunAsync(ask);
            pages.Add((name, second.All.Sum(c => c.Reads)));
        }

        return pages;
    }

    /// <summary>
    /// The text of the most expensive command and what its plan reads, the most pages first. It runs once more for this, so its plan is made anew.
    /// </summary>
    private async Task ExplainAsync(Measured measured, CommandCosts costs)
    {
        var (text, reads, _, parameters) = costs.All.MaxBy(c => c.Reads);
        var recorder = new PlanRecorder();
        recorder.Commands.Add((text, parameters));
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var steps = await PlanStep.ReplayAsync(connection, null, recorder);
        output.WriteLine($"Too much: {measured}. The worst command, {reads} pages:");
        output.WriteLine(string.Join(Environment.NewLine, parameters.Select(p => $"  {p.ParameterName} = {p.Value}")));
        output.WriteLine(text);
        output.WriteLine(string.Join(Environment.NewLine, steps.OrderByDescending(s => s.Pages).ThenByDescending(s => s.Rows)));
        output.WriteLine($"All commands: {string.Join(", ", costs.All.Select(c => c.Reads))}");
    }

    private async Task<long> LookAsync(int documents)
    {
        await using var db = sql.CreateContext();
        var segments = await db.PermitSegments.CountAsync();
        var periods = await db.Periods.CountAsync();
        var pages = await db.Database.SqlQuery<long>($"""
            SELECT SUM(p.used_page_count) AS Value FROM sys.dm_db_partition_stats AS p
             WHERE p.object_id = OBJECT_ID(N'doc.PermitSegment') AND p.index_id = 1
            """).SingleAsync();
        return segments + (documents * (pages + (2 * periods) + PagesOfDocument));
    }

    private async Task<List<Measured>> MeasureAsync(int documents)
    {
        var world = await CostWorldAsync(documents, oldVersions: 3);
        try
        {
            var look = await LookAsync(documents);
            var measured = new List<Measured>();
            foreach (var (name, maxCommands, ask) in Questions(world))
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
                measured.Add(new(name, documents, second.All.Count, maxCommands, second.All.Sum(c => c.Reads), second.All.Max(c => c.Reads), look));
                output.WriteLine($"{measured[^1]}, cpu {second.All.Sum(c => c.Cpu)} ms");
                if (measured[^1].IsTooMuch)
                {
                    await ExplainAsync(measured[^1], second);
                }
            }

            return measured;
        }
        finally
        {
            await RemoveArchivedAsync(world);
        }
    }

    private async Task RemoveArchivedAsync(CostWorld world)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            DELETE r FROM arc.TableRow AS r JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
              JOIN doc.Document AS d ON d.Id = i.DocumentId AND d.ProjectId = {world.ProjectId};
            DELETE i FROM arc.TableInstance AS i JOIN doc.Document AS d ON d.Id = i.DocumentId AND d.ProjectId = {world.ProjectId};
            """);
    }

    private static IEnumerable<(string Name, int MaxCommands, Func<EcrDbContext, Task> Ask)> Questions(CostWorld w)
    {
        var none = CancellationToken.None;
        int[] projects = [w.ProjectId];
        var documents = w.Documents.Count;
        yield return ("where used, all months", 18, async db =>
        {
            var usage = (await new PermitStore(db).FindUsagesAsync(w.Before, projects, null, 50, none)).Usage;

            // A segment and a part for each document. The month of the part is in both places, the part itself in the live table: it counts once (F308).
            Assert.Equal((documents, 2 * documents), (usage.DocumentCount, usage.HistoryLinkCount));
        });
        yield return ("where used, a month before the move", 18, async db =>
            Assert.Equal(documents, (await new PermitStore(db).FindUsagesAsync(w.Before, projects, Months[2], 50, none)).Usage.DocumentCount));
        yield return ("where used, all places of a cut list", 18, async db =>
        {
            var page = await new PermitStore(db).FindUsagesAsync(w.Before, projects, null, 1, none, withPlaces: true);
            Assert.Equal((0, documents), (page.Usage.Items.Count, DocumentsOf(page.AllPlaces!.Places, w.Before)));

            // One segment and one part for each document, as in the whole list.
            var history = page.AllPlaces.Places.Where(p => p.IsHistory).ToList();
            Assert.Equal(
                (documents, documents),
                (history.Select(p => p.SegmentId).OfType<int>().Distinct().Count(), history.Where(p => p.SegmentId is null).Sum(p => p.Uses)));
        });
        yield return ("where used, the first of the chosen places", 18, async db =>
        {
            // The segment of the first document and the parts of all: the segments of the others are left out.
            PermitPlace[] chosen =
            [
                .. w.Documents.Select(d => new PermitPlace(w.Before, d, Months[1], w.ColumnId, IsHistory: true)),
                new PermitPlace(w.Before, w.Documents[0], Months[0], w.ColumnId, IsHistory: true, SegmentId: w.FirstSegmentId),
            ];
            var items = (await new PermitStore(db).FindUsagesAsync(w.Before, projects, null, 50, none, only: chosen)).Usage.Items;
            Assert.Equal(documents + 1, items.Count);
            Assert.Equal(2, items.Count(i => i.DocumentId == w.Documents[0]));
        });
        yield return ("where used, live cells", 18, async db =>
        {
            var usage = (await new PermitStore(db).FindUsagesAsync(w.InCell, projects, null, 50, none)).Usage;
            Assert.Equal((documents, documents, documents, 0), (usage.DocumentCount, usage.LinkCount, usage.Items.Count, usage.HistoryLinkCount));
        });
        yield return ("where used, live cells of a month", 18, async db =>
            Assert.Equal(documents, (await new PermitStore(db).FindUsagesAsync(w.InCell, projects, Months[2], 50, none)).Usage.LinkCount));
        yield return ("where used, all places in live cells", 18, async db =>
        {
            var places = (await new PermitStore(db).FindUsagesAsync(w.InCell, projects, null, 0, none, withPlaces: true)).AllPlaces!.Places;
            Assert.Equal((documents, documents), (places.Count, DocumentsOf(places, w.InCell)));
        });
        yield return ("documents of a permit in live cells", 6, async db =>
            Assert.Equal(documents, (await new PermitStore(db).CountUsedInDocumentsAsync([w.InCell], projects, none))[w.InCell]));
        yield return ("places of a permit in live cells", 8, async db =>
            Assert.Equal(documents, DocumentsOf((await new PermitStore(db).FindPlacesAsync([w.InCell], projects, none)).Places, w.InCell)));
        yield return ("documents of permits", 6, async db =>
            Assert.Equal(documents, (await new PermitStore(db).CountUsedInDocumentsAsync([w.Before, w.After, .. w.Unused], projects, none))[w.Before]));
        yield return ("documents of a type", 7, async db =>
            Assert.Equal(documents, (await new PermitStore(db).CountTypeUsedInDocumentsAsync([w.RegistryId], projects, none))[w.RegistryId]));
        yield return ("places of permits", 8, async db =>
            Assert.Equal(documents, DocumentsOf((await new PermitStore(db).FindPlacesAsync([w.Before, w.After, .. w.Unused], projects, none)).Places, w.Before)));
        yield return ("places of a type", 9, async db =>
            Assert.Equal(documents, DocumentsOf((await new PermitStore(db).FindTypePlacesAsync([w.RegistryId], projects, none)).Places, w.RegistryId)));
        yield return ("references of permits", 10, async db =>
            Assert.NotEqual(0, (await new RegistryStore(db).CountReferencesByEntryAsync([w.Before, w.After, .. w.Unused], none))[w.Before].Cells));
        yield return ("documents of an entry", 4, async db =>
            Assert.Equal(documents, (await new RegistryStore(db).FindEntryDocumentsAsync(w.Before, projects, 50, none)).Total));
        yield return ("parts of a row", 1, async db =>
            Assert.True(await new PermitHistoryStore(db).RowHasPartsOfAsync(w.Documents[0], w.NewTableId, null, "R1", w.Before, none)));
    }

    private static int DocumentsOf(IEnumerable<PermitPlace> places, long owner)
        => places.Where(p => p.OwnerId == owner).Select(p => p.DocumentId).Distinct().Count();

    /// <summary>
    /// Documents of one project and one template: five tables of thirty columns, six months, the last one on the newest version. The codes
    /// are those of forty other templates too, as in a real catalog: a statement that starts from a code reads them all. Two months are in
    /// the archive as well, so that the questions to it have something to read.
    /// </summary>
    private async Task<CostWorld> CostWorldAsync(int documentCount, int oldVersions)
    {
        var permits = await PermitsAsync(3);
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

        // The third permit is the value of one live cell of each document.
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, (SELECT MIN(c.Id) FROM cfg.ColumnDef AS c WHERE c.TableDefId = i.TableDefId), i.TableDefId, {permits.Ids[2]}, 0, 0
              FROM doc.TableInstance AS i
              JOIN doc.Document AS d ON d.Id = i.DocumentId AND d.ProjectId = {seed.ProjectId} AND d.Id <> {seed.DocumentId}
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = N'R1'
             WHERE i.PeriodKey = {Months[2]}
               AND i.TableDefId = (SELECT MIN(x.TableDefId) FROM doc.TableInstance AS x WHERE x.PeriodKey = i.PeriodKey AND x.DocumentId = i.DocumentId);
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
        var first = await db.PermitSegments.Where(s => s.DocumentId == documents[0].Id && s.RegistryEntryId == permits.Ids[0]).Select(s => s.Id).SingleAsync();
        return new CostWorld(
            seed.ProjectId, [.. documents.Select(d => d.Id)], newTable, permits.RegistryId, permits.Ids[0], permits.Ids[1], column, first, seed)
        {
            InCell = permits.Ids[2],
        };
    }

    private sealed record Measured(string Name, int Documents, int Commands, int MaxCommands, long Sum, long Worst, long Look)
    {
        public bool IsTooMuch => Commands > MaxCommands || Worst > FixedPages + (LooksOfStatement * Look) || Sum > FixedPages + (LooksOfQuestion * Look);
    }

    private sealed record CostWorld(int ProjectId, IReadOnlyList<long> Documents, int NewTableId, int RegistryId, long Before, long After, int ColumnId, int FirstSegmentId, TestDocument Seed)
    {
        public IReadOnlyList<long> Unused { get; init; } = [];

        /// <summary>The permit in a live cell of each document.</summary>
        public long InCell { get; init; }
    }

    /// <summary>Pages and processor time of every command, read from the counters of its session on a second connection.</summary>
    private sealed class CommandCosts(string connectionString) : DbCommandInterceptor, IAsyncDisposable
    {
        private readonly SqlConnection _asked = new(connectionString);
        private readonly SqlConnection _asking = new(connectionString);
        private short _session;
        private (long Reads, long Cpu) _before;

        public List<(string Text, long Reads, long Cpu, SqlParameter[] Parameters)> All { get; } = [];

        private string? _text;
        private SqlParameter[] _parameters = [];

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
            _parameters = [.. command.Parameters.OfType<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())];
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
                All.Add((text, now.Reads - _before.Reads, now.Cpu - _before.Cpu, _parameters));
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
