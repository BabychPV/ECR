// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.CellBindingCarry.cs
using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F342: a cell bound to PI keeps its source when the move renames its column, and where it cannot, the preview names the cell and the source.
/// </summary>
/// <remarks>Real moves over HTTP. The person who moves may not bind anything.</remarks>
public sealed partial class DocumentVersionMigrationTests
{
    private static readonly CellWindowSpec OwnWindow = CellWindowSpec.Custom(-1, 5, 6, 0, 5, 6);

    /// <summary>The binding goes along as it is, the former one stays, and moving back and forth makes no second one.</summary>
    /// <remarks>Known red: the renamed column had no binding, and nothing said so.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F342")]
    public async Task A_cell_binding_follows_the_renamed_column_and_stays_single()
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishFirstAsync(db, s).ConfigureAwait(true);
        var map = await BindAsync(db, s, s.Doc.TableDefId, s.Doc.ColumnDefIds[1], "R1").ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var back = s with { TargetVersionId = s.Doc.TemplateVersionId };

        AssertNoLostSource(await ReportAsync(client, s, dryRun: true, ColumnOnlyRenames(s)).ConfigureAwait(true));
        Assert.Empty(await BindingsAsync(db, s.TargetColumns["C2"]).ConfigureAwait(true));

        AssertNoLostSource(await ReportAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true));
        var carried = Assert.Single(await BindingsAsync(db, s.TargetColumns["C2"]).ConfigureAwait(true));
        Assert.Equal(
            (map, s.TargetTableDefId, $"R1_{s.Tag}", AggregationKind.Max, true, false, true),
            (carried.EntityFieldMapId, carried.TableDefId, carried.RowKey, carried.Aggregation, carried.IsStep, carried.AllowManualOverride, carried.IsActive));
        Assert.Equal(OwnWindow, carried.Window);
        Assert.True(Assert.Single(await BindingsAsync(db, s.Doc.ColumnDefIds[1]).ConfigureAwait(true)).IsActive);
        Assert.Equal(1, await JournalLinesAsync(db, carried.Id).ConfigureAwait(true));

        await ReportAsync(client, back, dryRun: false, RenameOf(s, $"C2X_{s.Tag}", $"C2_{s.Tag}")).ConfigureAwait(true);
        AssertNoLostSource(await ReportAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true));
        Assert.Equal(carried.Id, Assert.Single(await BindingsAsync(db, s.TargetColumns["C2"]).ConfigureAwait(true)).Id);
        Assert.Single(await BindingsAsync(db, s.Doc.ColumnDefIds[1]).ConfigureAwait(true));
    }

    /// <summary>An approved month: its number, its approval and its marks stay as they are when the binding goes along.</summary>
    /// <remarks>A rename is refused while a month of the sheet is approved; here the new version only adds a column, and the bound one keeps its code.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F342")]
    public async Task An_approved_month_does_not_change_when_the_binding_goes_along()
    {
        var s = await ArrangeAsync(Target.AddsC4Only, submitted: true, approved: true, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await BindAsync(db, s, s.Doc.TableDefId, s.Doc.ColumnDefIds[1], "R1").ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ReportAsync(client, s, dryRun: false, null).ConfigureAwait(true);

        Assert.Single(await BindingsAsync(db, s.TargetColumns["C2"]).ConfigureAwait(true));
        var row = s.Doc.RowIds[0];
        var cell = await db.CellValues.AsNoTracking()
            .SingleAsync(c => c.PeriodKeyValue == 209909 && c.TableRowId == row && c.ColumnDefId == s.TargetColumns["C2"]).ConfigureAwait(true);
        Assert.Equal(42m, cell.ValueNumeric);
        Assert.Equal(
            DocumentStatus.Approved,
            await db.ApprovalStates.AsNoTracking().Where(a => a.DocumentId == s.Doc.DocumentId).Select(a => a.Status).SingleAsync().ConfigureAwait(true));
        Assert.False(await db.CellFormulaOverrides.AnyAsync(o => o.PeriodKeyValue == 209909 && o.TableRowId == row).ConfigureAwait(true));
    }

    /// <summary>
    /// Where the binding cannot go along the preview names the cell and its source, and the move makes no binding. The source is named only to a person
    /// who may see the sources.
    /// </summary>
    /// <param name="why">What stands in the way on the new version.</param>
    /// <param name="kind">The kind of the item.</param>
    /// <param name="seesSources">The person may see the sources.</param>
    /// <remarks>
    /// Known red: no item at all. "Earlier months of another project": its year stands on two versions, the first months on the target and the present ones on
    /// the source. A binding there would fill those first months. Mutation: ask only for the version of today.
    /// </remarks>
    [Theory]
    [InlineData("another source", "PiSourceTaken")]
    [InlineData("a mapping", "PiSourceTaken")]
    [InlineData("its binding was removed", "PiSourceNotFitting")]
    [InlineData("another unit", "PiSourceNotFitting")]
    [InlineData("text", "PiSourceNotFitting")]
    [InlineData("no such column", "PiSourceRemoved")]
    [InlineData("no such column", "PiSourceRemoved", false)]
    [InlineData("another project", "PiSourceSharedVersion")]
    [InlineData("earlier months of another project", "PiSourceSharedVersion")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F342")]
    public async Task The_preview_names_a_cell_that_loses_its_source(string why, string kind, bool seesSources = true)
    {
        var target = why switch
        {
            "text" => Target.C2BecomesText,
            "no such column" => Target.DropsC3AddsC4AndRow,
            _ => Target.ColumnRenamed,
        };
        var s = await ArrangeAsync(
            target, publishTarget: why != "another unit", extraPermission: seesSources ? "Integration.View" : null, periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (source, cells) = why == "no such column" ? (s.Doc.ColumnDefIds[2], 2) : (s.Doc.ColumnDefIds[1], 1);
        var map = await BindAsync(db, s, s.Doc.TableDefId, source, "R1").ConfigureAwait(true);
        if (cells == 2)
        {
            await BindAsync(db, s, s.Doc.TableDefId, source, "R2", map).ConfigureAwait(true);
        }

        var there = target == Target.ColumnRenamed ? s.TargetColumns["C2"] : 0;
        var other = 0;
        switch (why)
        {
            case "another source":
                other = await BindAsync(db, s, s.TargetTableDefId, there, "R1").ConfigureAwait(true);
                break;
            case "a mapping":
                await AddMappingAsync(there, rowKey: $"R1_{s.Tag}").ConfigureAwait(true);
                break;
            case "its binding was removed":
                await BindAsync(db, s, s.TargetTableDefId, there, "R1").ConfigureAwait(true);
                await db.CellSourceBindings.Where(b => b.ColumnDefId == there).ExecuteUpdateAsync(b => b.SetProperty(x => x.IsActive, false)).ConfigureAwait(true);
                break;
            case "another unit":
                var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(true);
                await db.ColumnDefs.Where(c => c.Id == there).ExecuteUpdateAsync(c => c.SetProperty(x => x.UnitId, unit)).ConfigureAwait(true);
                (await db.TemplateVersions.SingleAsync(v => v.Id == s.TargetVersionId).ConfigureAwait(true)).Publish(1, new DateTime(2026, 1, 17, 9, 0, 0, DateTimeKind.Utc));
                await db.SaveChangesAsync().ConfigureAwait(true);
                break;
            case "another project":
                await SecondProjectAsync(db, s, s.TargetVersionId).ConfigureAwait(true);
                break;
            case "earlier months of another project":
                var year = (await SecondProjectAsync(db, s, s.Doc.TemplateVersionId).ConfigureAwait(true)).Doc.ProjectId;
                var template = s.Doc.TemplateId;
                db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(year, template, 200001, s.TargetVersionId));
                db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(year, template, 209905, s.Doc.TemplateVersionId));
                await db.SaveChangesAsync().ConfigureAwait(true);
                var stands = await db.Projects.Where(p => p.Id == year)
                    .Select(p => new
                    {
                        First = EcrDbContext.TemplateVersionOf(p.Id, template, 209901),
                        Present = EcrDbContext.TemplateVersionOf(p.Id, template, 209909),
                    })
                    .SingleAsync().ConfigureAwait(true);
                Assert.Equal((s.TargetVersionId, s.Doc.TemplateVersionId), (stands.First, stands.Present));
                break;
        }

        var before = there == 0 ? 0 : (await BindingsAsync(db, there).ConfigureAwait(true)).Count;
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var renames = target == Target.ColumnRenamed ? ColumnOnlyRenames(s) : null;
        var report = await ReportAsync(client, s, dryRun: true, renames).ConfigureAwait(true);

        var item = Assert.Single(LostSources(report));
        Assert.Equal(kind, item.GetProperty("kind").GetString());
        Assert.Equal(cells, item.GetProperty("values").GetInt64());
        var path = item.GetProperty("path").GetString()!;
        Assert.StartsWith($"{s.Doc.SheetCode}.{s.SourceTableCode}.C{(cells == 2 ? 3 : 2)}_{s.Tag}", path, StringComparison.Ordinal);
        Assert.Equal(cells == 1, path.Contains($"[R1_{s.Tag}]", StringComparison.Ordinal));
        Assert.Equal(seesSources, path.Contains(await AddressAsync(db, map).ConfigureAwait(true), StringComparison.Ordinal));
        if (other != 0)
        {
            Assert.EndsWith(await AddressAsync(db, other).ConfigureAwait(true), path, StringComparison.Ordinal);
        }

        Assert.Contains(report.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "piSourcesLost");
        if (report.GetProperty("canApply").GetBoolean())
        {
            Assert.Equal(kind, Assert.Single(LostSources(await ReportAsync(client, s, dryRun: false, renames).ConfigureAwait(true))).GetProperty("kind").GetString());
        }

        if (there != 0)
        {
            Assert.Equal(before, (await BindingsAsync(db, there).ConfigureAwait(true)).Count);
        }
    }

    /// <summary>
    /// Two projects of one version make the same rename, one after the other or at once: one binding, no error, and nobody is told of a loss.
    /// </summary>
    /// <param name="atOnce">Both at once.</param>
    /// <remarks>
    /// This test does not notice a missing lock of the tables: the second move does not come to the bindings while the first is there (seen in 20 of 20 runs).
    /// <see cref="A_source_connected_by_a_person_during_the_move_stays_and_the_loss_is_named"/> does. Mutation: copy without asking what is there already.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F342")]
    public async Task Two_projects_with_the_same_rename_share_one_binding(bool atOnce)
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await BindAsync(db, s, s.Doc.TableDefId, s.Doc.ColumnDefIds[1], "R1").ConfigureAwait(true);
        var second = await SecondProjectAsync(db, s, s.Doc.TemplateVersionId).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var one = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using var two = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var renames = ColumnOnlyRenames(s);
        JsonElement[] reports;
        if (atOnce)
        {
            reports = await Task.WhenAll(ReportAsync(one, s, dryRun: false, renames), ReportAsync(two, second, dryRun: false, renames)).ConfigureAwait(true);
        }
        else
        {
            reports =
            [
                await ReportAsync(one, s, dryRun: false, renames).ConfigureAwait(true),
                await ReportAsync(two, second, dryRun: true, renames).ConfigureAwait(true),
                await ReportAsync(two, second, dryRun: false, renames).ConfigureAwait(true),
            ];
        }

        Assert.All(reports, AssertNoLostSource);
        Assert.True(Assert.Single(await BindingsAsync(db, s.TargetColumns["C2"]).ConfigureAwait(true)).IsActive);
    }

    /// <summary>
    /// While the move runs a person connects its cell of the new version to another source, and saves only when the move has come to the bindings. The move
    /// waits for the save, leaves that source alone and names the one that is lost, although the preview had nothing to tell.
    /// </summary>
    /// <param name="writesMapping">
    /// The person also writes to a mapping that the move takes along, after the lock, as every save of a cell source does. Two seconds are enough for that:
    /// the move must not hold the mapping while it waits for the lock.
    /// </param>
    /// <remarks>
    /// Mutations: do not hold the tables - the move plans without the open save, and then its insert breaks the unique index or copies nothing and says nothing;
    /// hold them only after the mappings are written - the person and the move wait for each other.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F342")]
    public async Task A_source_connected_by_a_person_during_the_move_stays_and_the_loss_is_named(bool writesMapping)
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var mapping = await BindAsync(db, s, s.Doc.TableDefId, s.Doc.ColumnDefIds[1], "R1").ConfigureAwait(true);
        var there = s.TargetColumns["C2"];

        var watch = new CarryWatch();
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(watch)),
        };
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var renames = ColumnOnlyRenames(s);
        AssertNoLostSource(await ReportAsync(client, s, dryRun: true, renames).ConfigureAwait(true));
        Assert.False(watch.Reached.IsCompleted);

        // As a person saves it: the same lock, in one transaction with the binding.
        await using var person = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await using var save = await person.Database.BeginTransactionAsync().ConfigureAwait(true);
        await new CellFillers(person).HoldAsync([there], CancellationToken.None).ConfigureAwait(true);
        var other = await BindAsync(person, s, s.TargetTableDefId, there, "R1").ConfigureAwait(true);

        var move = ReportAsync(client, s, dryRun: false, renames);
        await Task.WhenAny(watch.Reached, move).WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(true);
        if (writesMapping)
        {
            Assert.Equal(1, await person.Database
                .ExecuteSqlAsync($"SET LOCK_TIMEOUT 2000; UPDATE ext.EntityFieldMap SET SourceField = SourceField WHERE Id = {mapping};").ConfigureAwait(true));
        }

        await save.CommitAsync().ConfigureAwait(true);
        var report = await move.ConfigureAwait(true);

        Assert.True(watch.Reached.IsCompleted);
        Assert.Equal(
            s.TargetColumns["C1"],
            await db.EntityFieldMaps.AsNoTracking().Where(m => m.Id == mapping).Select(m => m.TargetColumnDefId).SingleAsync().ConfigureAwait(true));
        Assert.Equal("PiSourceTaken", Assert.Single(LostSources(report)).GetProperty("kind").GetString());
        Assert.Contains(report.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "piSourcesLost");
        Assert.Equal(other, Assert.Single(await BindingsAsync(db, there).ConfigureAwait(true)).EntityFieldMapId);
    }

    /// <summary>The bindings are read and copied by set: four cells take as many commands as one.</summary>
    /// <remarks>Mutation: ask what fills the cells, or copy the bindings, one by one.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F342")]
    public async Task The_number_of_commands_does_not_depend_on_the_number_of_bound_cells()
    {
        var one = await CommandsAsync([(1, "R1")]).ConfigureAwait(true);
        var four = await CommandsAsync([(1, "R1"), (1, "R2"), (2, "R1"), (2, "R2")]).ConfigureAwait(true);

        Assert.True(one.Preview > 0 && one.Move > one.Preview, one.ToString());
        Assert.Equal(one, four);

        async Task<(int Preview, int Move)> CommandsAsync((int Column, string Row)[] cells)
        {
            var s = await ArrangeAsync(Target.TableRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(false);
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            foreach (var (column, row) in cells)
            {
                await BindAsync(db, s, s.Doc.TableDefId, s.Doc.ColumnDefIds[column], row).ConfigureAwait(false);
            }

            var watch = new BindingCommandWatch();
            using var app = new EcrApiFactory(sql)
            {
                ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(watch)),
            };
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(false);
            AssertNoLostSource(await ReportAsync(client, s, dryRun: true, Renames(s)).ConfigureAwait(false));
            var preview = watch.Commands.Count;
            watch.Commands.Clear();
            await ReportAsync(client, s, dryRun: false, Renames(s)).ConfigureAwait(false);
            Assert.Equal(
                cells.Length,
                await db.CellSourceBindings.CountAsync(b => b.TableDefId == s.TargetTableDefId && b.IsActive).ConfigureAwait(false));
            return (preview, watch.Commands.Count);
        }
    }

    /// <summary>Tells when a move is about to take the lock of the tables or, without it, to insert the bindings.</summary>
    private sealed class CarryWatch : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO ext.CellSourceBinding", StringComparison.Ordinal)
                || command.Parameters.Cast<DbParameter>().Any(p => p.Value is string name && name.StartsWith("ecr.cell-fillers:", StringComparison.Ordinal)))
            {
                _reached.TrySetResult();
            }

            return new ValueTask<InterceptionResult<int>>(result);
        }
    }

    private sealed class BindingCommandWatch : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Commands { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Note(command);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Note(command);
            return new ValueTask<InterceptionResult<int>>(result);
        }

        private void Note(DbCommand command)
        {
            if (command.CommandText.Contains("CellSourceBinding", StringComparison.Ordinal))
            {
                Commands.Enqueue(command.CommandText);
            }
        }
    }

    private async Task<int> BindAsync(EcrDbContext db, Scenario s, int table, int column, string row, int? map = null)
    {
        // The mapping only collects: its own target is a column the move keeps, and it has no row.
        var mapId = map ?? await AddMappingAsync(table == s.Doc.TableDefId ? s.Doc.ColumnDefIds[0] : s.TargetColumns["C1"]).ConfigureAwait(false);
        db.CellSourceBindings.Add(CellSourceBinding.Create(
            mapId, table, column, $"{row}_{s.Tag}", AggregationKind.Max, isStep: true, OwnWindow, allowManualOverride: false, s.UserId,
            new DateTime(2026, 1, 16, 9, 0, 0, DateTimeKind.Utc)));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return mapId;
    }

    private static Task<List<CellSourceBinding>> BindingsAsync(EcrDbContext db, int column)
        => db.CellSourceBindings.AsNoTracking().Where(b => b.ColumnDefId == column).OrderBy(b => b.Id).ToListAsync();

    private static Task<int> JournalLinesAsync(EcrDbContext db, int bindingId)
        => db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.StructureChange WHERE EntityType = N'ext.CellSourceBinding' AND EntityId = {bindingId}")
            .SingleAsync();

    private static Task<string> AddressAsync(EcrDbContext db, int map)
        => (from m in db.EntityFieldMaps where m.Id == map join e in db.SourceEntities on m.SourceEntityId equals e.Id select e.Code + " / " + m.SourceField)
            .SingleAsync();

    private static List<JsonElement> LostSources(JsonElement report)
        => [.. report.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("kind").GetString()!.StartsWith("PiSource", StringComparison.Ordinal))];

    private static void AssertNoLostSource(JsonElement report)
    {
        Assert.Empty(LostSources(report));
        Assert.True(
            report.GetProperty("warnings").ValueKind == JsonValueKind.Null
            || report.GetProperty("warnings").EnumerateArray().All(w => w.GetProperty("code").GetString() != "piSourcesLost"), report.GetRawText());
    }

    /// <summary>Another project of the template with a document, on this version; the same person may move it.</summary>
    private async Task<Scenario> SecondProjectAsync(EcrDbContext db, Scenario s, int versionId)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var first = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == s.Doc.ProjectId).ConfigureAwait(false);
        var project = new Project(
            EcrCode.Create($"PRJ2{tag}"), Name($"Second {tag}"), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), versionId, PeriodKind.Monthly,
            first.PeriodPolicyId, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var key = s.Doc.PeriodKey;
        db.Periods.Add(new Period(
            project.Id, key, (byte)key.Sequence, new DateOnly(key.Year, key.Sequence, 1),
            new DateOnly(key.Year, key.Sequence, DateTime.DaysInMonth(key.Year, key.Sequence))));
        var document = new Document(project.Id, $"DOC2{tag}", 1, new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc));
        db.Documents.Add(document);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await new TestDocumentBuilder(sql.ConnectionString).GrantProjectAsync(s.UserId, project.Id, GrantLevel.Manage).ConfigureAwait(false);
        return s with { Doc = s.Doc with { ProjectId = project.Id, DocumentId = document.Id } };
    }
}
