using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F187: what the kept path of a project costs a load, and what a person sees of it on the Audit page.</summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>
    /// A load that has begun goes on after the project has moved: the number a person typed is held by the path of today, not by the one the load began with.
    /// </summary>
    /// <remarks>Each write of a load is a transaction of its own, so no lock keeps a move out between two of them. Mutation: keep the path for the whole load.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F187")]
    public Task A_load_that_spans_a_move_holds_the_typed_number()
        => ReturnedAsync(typedOnReturn: true, Person, isOldServer: _ => false, async r =>
        {
            await using var scope = r.App.Services.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None).ConfigureAwait(false);
            await LoadAsync(scope.ServiceProvider, r, r.Before).ConfigureAwait(false);
            await r.LastMoveAsync(false).ConfigureAwait(false);
            await LoadAsync(scope.ServiceProvider, r, r.Column).ConfigureAwait(false);

            await using var after = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            Assert.Equal(42m, await SingleNumberAsync(after, ReturnMonth, r.S.Doc.RowIds[0], r.Column).ConfigureAwait(false));
        });

    /// <summary>
    /// The kept renames say that a column of the other version is another one. The project goes there, a person types into that very column, and it comes back by
    /// the codes, all between two writes of one load: the number stands in the column of the same code now, and is held.
    /// </summary>
    /// <remarks>Mutation: look for new moves only after the entries were found with the lines from before them - they leave the only entry out.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F187")]
    public async Task A_load_that_spans_a_move_there_and_back_holds_what_was_typed_there()
    {
        const int otherMonth = ReturnMonth + 1;
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: ReturnMonth).ConfigureAwait(true);
        var other = Assert.Single(await AddMonthsAsync(s, otherMonth).ConfigureAwait(true));
        await OpenPeriodsAsync(s, [ReturnMonth, otherMonth]).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishFirstAsync(db, s).ConfigureAwait(true);
        var third = await ThirdVersionAsync(db, s, renamedAgain: false).ConfigureAwait(true);
        var column = s.Doc.ColumnDefIds[1];

        // As a server of the version before leaves it: a rename without a record of the move.
        db.ColumnRenames.Add(new ColumnRename(column, third.Column));
        db.ColumnRenameProjects.Add(new ColumnRenameProject(column, third.Column, s.Doc.ProjectId));
        await db.SaveChangesAsync().ConfigureAwait(true);
        await JournalAsync(otherMonth, other.RowIds[0], third.Column).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await using var scope = app.Services.CreateAsyncScope();
        using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None).ConfigureAwait(true);
        await LoadIntoAsync(scope.ServiceProvider, s.Doc.DocumentId, otherMonth, other.RowIds[0], column).ConfigureAwait(true);

        await ReportAsync(client, s with { TargetVersionId = third.Version }, dryRun: false, null).ConfigureAwait(true);
        await JournalAsync(ReturnMonth, s.Doc.RowIds[0], third.New).ConfigureAwait(true);
        await ReportAsync(client, s with { TargetVersionId = s.Doc.TemplateVersionId }, dryRun: false, null).ConfigureAwait(true);
        await LoadIntoAsync(scope.ServiceProvider, s.Doc.DocumentId, ReturnMonth, s.Doc.RowIds[0], column).ConfigureAwait(true);

        Assert.Equal(42m, await SingleNumberAsync(db, ReturnMonth, s.Doc.RowIds[0], column).ConfigureAwait(true));

        Task<int> JournalAsync(int period, long row, int typedInto)
            => db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                SELECT {DateTime.UtcNow}, PeriodKey, {s.Doc.DocumentId}, Id, RowKey, {typedInto}, N'41', N'42', {s.UserId}, {Person}, 0, 0
                  FROM doc.TableRow WHERE PeriodKey = {period} AND Id = {row}
                """);
    }

    /// <summary>
    /// Moves that ended before the first entry of the document say nothing about it. A project with twenty of them, each with the most pairs a record keeps, costs
    /// a load and "where this value comes from" what a project without them costs, but for the look at the beginning of each record.
    /// </summary>
    /// <remarks>Such a record costs some 500 pages, its beginning about 5. Mutations: read the pairs of every joined move; read the whole text to know its beginning.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F187")]
    public async Task Moves_before_the_first_entry_cost_a_load_nothing()
    {
        var none = await CostAsync(0).ConfigureAwait(true);
        var many = await CostAsync(20).ConfigureAwait(true);

        Assert.True(many.Load - none.Load < 500, $"load: {none.Load} / {many.Load} pages");
        Assert.True(many.Origin - none.Origin < 500, $"origin: {none.Origin} / {many.Origin} pages");
    }

    /// <summary>
    /// The record of the path is made for the system: a move of a large template keeps thousands of pairs of ids. A person reads one line about it, on the page and in
    /// the file.
    /// </summary>
    /// <remarks>Mutations: give the text of the record out in the list; write no line.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F187")]
    public async Task The_path_of_a_project_is_one_line_for_a_person()
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Security.ViewAudit").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var moved = await ReportAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await RecordAsync(db, s, DateTime.UtcNow, null, s.TargetVersionId, s.Doc.TemplateVersionId, 5_000).ConfigureAwait(true);
        var window = $"?from={Moment(DateTime.UtcNow.AddHours(-1))}&to={Moment(DateTime.UtcNow.AddMinutes(1))}&entityType={VersionPathRecord.EntityType}";

        var list = await TextAsync($"/api/v1/audit/structure{window}&limit=500").ConfigureAwait(true);
        var items = JsonSerializer.Deserialize<JsonElement>(list).GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("entityId").GetInt32() == s.Doc.ProjectId).ToList();
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.True(i.GetRawText().Length < 2_000, $"{i.GetRawText().Length} characters for one line of the page"));
        var line = JsonSerializer.Deserialize<JsonElement>(items[1].GetProperty("changeReason").GetString() ?? """{"p":{}}""");
        var parameters = line.GetProperty("p");
        Assert.Equal(moved.GetProperty("fromVersion").GetString(), parameters.GetProperty("from").GetString());
        Assert.Equal(moved.GetProperty("toVersion").GetString(), parameters.GetProperty("to").GetString());
        Assert.Equal("1", parameters.GetProperty("columns").GetString());

        var file = (await TextAsync($"/api/v1/audit/structure/export.csv{window}").ConfigureAwait(true)).Split("\r\n")
            .Where(l => l.Contains($",{VersionPathRecord.EntityType},{s.Doc.ProjectId.ToString(CultureInfo.InvariantCulture)},", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, file.Count);
        Assert.All(file, l => Assert.True(l.Length < 2_000, $"{l.Length} characters for one line of the file"));
        Assert.Contains(moved.GetProperty("toVersion").GetString()!, file[1], StringComparison.Ordinal);
        Assert.DoesNotContain("\"\"k\"\"", file[1], StringComparison.Ordinal);

        async Task<string> TextAsync(string url)
        {
            var response = await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(false);
            var text = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text} {app.ErrorsText}");
            return text;
        }

        static string Moment(DateTime at) => Uri.EscapeDataString(at.ToString("O", CultureInfo.InvariantCulture));
    }

    /// <summary>Pages a load and the question about the origin read in a project with some old moves.</summary>
    private async Task<(long Load, long Origin)> CostAsync(int oldMoves)
    {
        var cost = (Load: 0L, Origin: 0L);
        await ReturnedAsync(typedOnReturn: false, Person, isOldServer: _ => false, async r =>
        {
            await r.LastMoveAsync(false).ConfigureAwait(false);
            for (var time = 0; time < 4; time++)
            {
                // Each load has a scope of its own, for one remembers the records it read. A plan the server had to drop costs one of them some 1,400 pages; the
                // records would cost all of them, so the smallest number counts.
                await using var scope = r.App.Services.CreateAsyncScope();
                using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None).ConfigureAwait(false);
                var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
                await db.Database.OpenConnectionAsync().ConfigureAwait(false);
                var table = await db.ColumnDefs.Where(c => c.Id == r.Column).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
                var start = await PagesAsync(db).ConfigureAwait(false);
                await LoadAsync(scope.ServiceProvider, r, r.Column).ConfigureAwait(false);
                var loaded = await PagesAsync(db).ConfigureAwait(false);
                var (origin, last) = await PagesOf.SmallestAsync(db, () => new CellSourceStore(db, Substitute.For<IUnitCatalog>())
                    .LastWriteAsync(r.S.Doc.DocumentId, table, r.RowKey, r.Column, [ReturnMonth], CancellationToken.None)).ConfigureAwait(false);
                cost = (time == 0 ? loaded - start : Math.Min(cost.Load, loaded - start), origin);
                Assert.Equal(Person, last?.Origin);
            }

            await using var after = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            Assert.Equal(42m, await SingleNumberAsync(after, ReturnMonth, r.S.Doc.RowIds[0], r.Column).ConfigureAwait(false));
        }, OldMovesAsync).ConfigureAwait(false);
        return cost;

        async Task OldMovesAsync(EcrDbContext db, Scenario s)
        {
            var start = DateTime.UtcNow.Date.AddDays(-20);
            for (var move = 0; move < oldMoves; move++)
            {
                var (from, to) = move % 2 == 0 ? (s.Doc.TemplateVersionId, s.TargetVersionId) : (s.TargetVersionId, s.Doc.TemplateVersionId);
                await RecordAsync(db, s, start.AddHours(move), move == 0 ? DateTime.MinValue : start.AddHours(move - 1), from, to, VersionPathRecord.MaxPairs)
                    .ConfigureAwait(false);
            }
        }

        static Task<long> PagesAsync(EcrDbContext db)
            => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS [Value] FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
    }

    /// <summary>The source brings 12 into the cell a person has typed 42 into.</summary>
    private Task LoadAsync(IServiceProvider services, Returning r, int column)
        => LoadIntoAsync(services, r.S.Doc.DocumentId, ReturnMonth, r.S.Doc.RowIds[0], column);

    /// <summary>The source brings 12 into a cell.</summary>
    private async Task LoadIntoAsync(IServiceProvider services, long documentId, int period, long rowId, int column)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var row = await db.TableRows.AsNoTracking().Where(x => x.PeriodKeyValue == period && x.Id == rowId)
            .Select(x => new { x.TableInstanceId, x.RowKeyValue }).SingleAsync().ConfigureAwait(false);
        var outcome = Assert.Single(await services.GetRequiredService<ICellPatcher>()
            .ApplyIntegrationBatchAsync(
                [new IntegrationInstanceWrite(documentId, row.TableInstanceId, new PeriodKey(period), [new IntegrationCellValue(row.RowKeyValue, column, 12m)])],
                CancellationToken.None)
            .ConfigureAwait(false));
        Assert.Null(outcome.Refusal);
    }

    /// <summary>The record of a move with this many pairs, of columns nobody has.</summary>
    private static async Task RecordAsync(EcrDbContext db, Scenario s, DateTime at, DateTime? since, int from, int to, int pairs)
    {
        var record = new VersionPathRecord(
            s.Doc.TemplateId, from, to, 0, since, 0, IsCut: false, [.. Enumerable.Range(0, pairs).Select(i => new[] { 1_900_000_000 + i, 1_950_000_000 + i })], [], []);
        var json = JsonSerializer.Serialize(record, JsonSerializerOptions.Web);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, NewJson, ChangedByUserId)
            VALUES ({at}, 0, {VersionPathRecord.EntityType}, {s.Doc.ProjectId}, 0, {VersionPathRecord.Operation}, {json}, {s.UserId})
            """).ConfigureAwait(false);
    }
}
