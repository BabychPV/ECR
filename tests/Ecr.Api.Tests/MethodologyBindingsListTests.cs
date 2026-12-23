// tests/Ecr.Api.Tests/MethodologyBindingsListTests.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Common;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// perf-methodology-bindings-list: opening the bindings of a methodology costs the same number of SQL commands whatever the
/// number of bindings, and the list has the same rows, values and order as before. Real store, real SQL Server.
/// </summary>
/// <remarks>
/// Every template version keeps its own copies of the bindings, so one methodology collects thousands of them. The handler
/// used to read the code of each bound column with a command of its own. ms-bindings-summary: the screen reads pages and a
/// summary that is short whatever the number of bindings; the whole list stays for the scripts in tools.
/// </remarks>
[Collection("SqlServer")]
public sealed class MethodologyBindingsListTests(SqlServerFixture sql)
{
    private static int _tag;

    /// <summary>AC-P: 10 and 1 000 bindings, the same number of commands.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-methodology-bindings-list AC-P")]
    public async Task Page_runs_the_same_number_of_commands_for_10_and_1000_bindings()
    {
        var small = await MeasureAsync(await SeedAsync(10).ConfigureAwait(true)).ConfigureAwait(true);
        var large = await MeasureAsync(await SeedAsync(1_000).ConfigureAwait(true)).ConfigureAwait(true);

        // An empty answer would be cheap too.
        Assert.Equal(10, small.Rows);
        Assert.Equal(CursorRequest.MaxLimit, large.Rows);
        Assert.True(
            small.Commands == large.Commands,
            $"10 bindings: {small.Commands} commands, 1000 bindings: {large.Commands} commands.\n10 bindings:\n{small.Detail}");
    }

    /// <summary>
    /// The summary: the same number of commands for 10 and 1 000 bindings, every binding counted, and an answer that does not grow.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ms-bindings-summary AC-P")]
    public async Task Summary_costs_and_weighs_the_same_for_10_and_1000_bindings()
    {
        var small = await MeasureSummaryAsync(10).ConfigureAwait(true);
        var large = await MeasureSummaryAsync(1_000).ConfigureAwait(true);

        Assert.Equal((10, 1_000), (small.Summary.Total, large.Summary.Total));
        foreach (var summary in new[] { small.Summary, large.Summary })
        {
            // The removed column stands on the draft version, the rest is spread over both.
            Assert.Equal([true, false], summary.TemplateVersions.Select(v => v.IsCurrent));
            Assert.Equal(
                summary.Total,
                summary.TemplateVersions.Sum(v => v.Automatic.Columns + v.Issues.Sum(i => i.Counts.Columns)));
            Assert.Equal(1, summary.TemplateVersions[0].Automatic.Columns);
            Assert.Contains(summary.TemplateVersions[1].Issues, i => i is { State: BindingState.ColumnDeleted, Counts.Columns: 1 });
        }

        Assert.True(
            small.Commands == large.Commands,
            $"10 bindings: {small.Commands} commands, 1000 bindings: {large.Commands} commands.\n10 bindings:\n{small.Detail}");
        Assert.InRange(JsonSerializer.Serialize(large.Summary).Length, 1, JsonSerializer.Serialize(small.Summary).Length + 200);
    }

    /// <summary>
    /// AC-1, AC-U: the rows of two template versions, one of them published, switched-off bindings, two outputs of one column and
    /// a removed column — the current version first, inside a version in the order "column, output". The expected list is built here from the
    /// stored rows, one lookup per binding, and not with the store that the handler uses.
    /// </summary>
    /// <param name="count">Number of bindings.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(6_000)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-methodology-bindings-list AC-1")]
    public async Task Pages_keep_the_content_and_put_the_current_version_first(int count)
    {
        var methodologyId = await SeedAsync(count).ConfigureAwait(true);

        await using var db = Context(counter: null);
        var stored = await db.CalculationBindings.AsNoTracking()
            .Where(b => b.MethodologyId == methodologyId)
            .ToListAsync().ConfigureAwait(true);
        var tableIds = stored.Select(b => b.TableDefId).Distinct().ToList();
        var tables = await db.TableDefs.AsNoTracking()
            .Where(t => tableIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id).ConfigureAwait(true);
        var columns = await db.ColumnDefs.AsNoTracking()
            .Where(c => tableIds.Contains(c.TableDefId))
            .ToDictionaryAsync(c => c.Id).ConfigureAwait(true);
        var published = await (
                from t in db.TableDefs
                join s in db.SheetDefs on t.SheetDefId equals s.Id
                join v in db.TemplateVersions on s.TemplateVersionId equals v.Id
                where tableIds.Contains(t.Id) && v.Status == TemplateVersionStatus.Published
                select t.Id)
            .ToListAsync().ConfigureAwait(true);
        var expected = stored
            .OrderByDescending(b => published.Contains(b.TableDefId))
            .ThenBy(b => b.ColumnDefId).ThenBy(b => b.OutputCode, StringComparer.Ordinal)
            .Select(b => (
                b.Id, b.TableDefId, b.ColumnDefId, b.OutputCode, b.MatchJson, b.IsActive,
                (string?)tables[b.TableDefId].Code,
                tables[b.TableDefId].NameL10n.Get("en"),
                (string?)columns[b.ColumnDefId].Code))
            .ToList();

        var handler = Handler(db);
        var rows = new List<BindingRowDto>();
        string? cursor = null;
        do
        {
            var page = await handler
                .HandleAsync(methodologyId, new BindingListFilter(), new CursorRequest(CursorRequest.MaxLimit, cursor), CancellationToken.None)
                .ConfigureAwait(true);
            Assert.Equal(count, page.TotalCount);
            rows.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        var list = rows.Select(r => r.Binding).ToList();

        Assert.Equal(count, list.Count);
        Assert.Equal(
            expected,
            list.Select(b => (
                b.Id, b.TableDefId, b.ColumnDefId, b.OutputCode, b.MatchJson, b.IsActive,
                b.TableCode, b.TableNameL10n?.Get("en"), b.ColumnCode)));
        if (count > 1)
        {
            Assert.Equal(2, list.Select(b => b.TableCode).Distinct().Count());
            Assert.Contains(list, b => !b.IsActive);
            Assert.Single(rows, r => r.State == BindingState.ColumnDeleted);
        }
    }

    /// <summary>
    /// The whole list, for the scripts that compare every binding: the same rows, values and order as before, in one answer.
    /// </summary>
    /// <param name="count">Number of bindings.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(6_000)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-methodology-bindings-list AC-1")]
    public async Task List_keeps_its_content_and_order(int count)
    {
        var methodologyId = await SeedAsync(count).ConfigureAwait(true);

        await using var db = Context(counter: null);
        var stored = await db.CalculationBindings.AsNoTracking()
            .Where(b => b.MethodologyId == methodologyId)
            .ToListAsync().ConfigureAwait(true);
        var tableIds = stored.Select(b => b.TableDefId).Distinct().ToList();
        var tables = await db.TableDefs.AsNoTracking()
            .Where(t => tableIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id).ConfigureAwait(true);
        var columns = await db.ColumnDefs.AsNoTracking()
            .Where(c => tableIds.Contains(c.TableDefId))
            .ToDictionaryAsync(c => c.Id).ConfigureAwait(true);
        var expected = stored
            .OrderBy(b => b.ColumnDefId).ThenBy(b => b.OutputCode, StringComparer.Ordinal)
            .Select(b => (
                b.Id, b.TableDefId, b.ColumnDefId, b.OutputCode, b.MatchJson, b.IsActive,
                (string?)tables[b.TableDefId].Code,
                tables[b.TableDefId].NameL10n.Get("en"),
                columns[b.ColumnDefId].IsDeleted ? null : (string?)columns[b.ColumnDefId].Code))
            .ToList();

        var list = await WholeList(db).HandleAsync(methodologyId, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(count, list.Count);
        Assert.Equal(
            expected,
            list.Select(b => (
                b.Id, b.TableDefId, b.ColumnDefId, b.OutputCode, b.MatchJson, b.IsActive,
                b.TableCode, b.TableNameL10n?.Get("en"), b.ColumnCode)));
        if (count > 1)
        {
            Assert.Equal(2, list.Select(b => b.TableCode).Distinct().Count());
            Assert.Contains(list, b => !b.IsActive);
            Assert.Single(list, b => b.ColumnCode is null);
        }
    }

    /// <summary>The whole list costs the same number of commands for 10 and 1 000 bindings.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-methodology-bindings-list AC-P")]
    public async Task List_runs_the_same_number_of_commands_for_10_and_1000_bindings()
    {
        var commands = new List<int>();
        foreach (var count in new[] { 10, 1_000 })
        {
            var methodologyId = await SeedAsync(count).ConfigureAwait(true);
            var counter = new DbCommandCounter();
            await using var db = Context(counter);
            var handler = WholeList(db);
            await handler.HandleAsync(methodologyId, CancellationToken.None).ConfigureAwait(true);
            counter.Tally.Reset();
            Assert.Equal(count, (await handler.HandleAsync(methodologyId, CancellationToken.None).ConfigureAwait(true)).Count);
            commands.Add(counter.Tally.Snapshot().Total);
        }

        Assert.Equal(commands[0], commands[1]);
    }

    /// <summary>
    /// The old address answers with a plain array of ALL bindings, more than the largest page. The scripts in tools/land and
    /// tools/hse400 read it so: a page would look like the whole list to them and they would bind the rest again.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ms-bindings-summary AC-R")]
    public async Task The_old_address_answers_with_the_whole_array_and_the_page_has_its_own()
    {
        const int count = CursorRequest.MaxLimit + 100;
        var methodologyId = await SeedAsync(count).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SystemHealthControllerTests
            .SignedInAsync(sql, app, ListCalculationBindingsHandler.Permission).ConfigureAwait(true);

        var whole = await JsonAsync(client, app, $"/api/v1/methodologies/{methodologyId}/bindings").ConfigureAwait(true);
        Assert.Equal(JsonValueKind.Array, whole.ValueKind);
        Assert.Equal(count, whole.GetArrayLength());
        Assert.Equal(
            ["columnCode", "columnDefId", "id", "isActive", "matchJson", "methodologyId", "outputCode", "tableCode", "tableDefId", "tableNameL10n"],
            whole[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

        var page = await JsonAsync(client, app, $"/api/v1/methodologies/{methodologyId}/bindings/page").ConfigureAwait(true);
        Assert.Equal(100, page.GetProperty("items").GetArrayLength());
        Assert.Equal(count, page.GetProperty("totalCount").GetInt32());
    }

    private static async Task<JsonElement> JsonAsync(HttpClient client, EcrApiFactory app, string url)
    {
        using var response = await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{url}: {response.StatusCode} {app.ErrorsText}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<(int Commands, int Rows, string Detail)> MeasureAsync(int methodologyId)
    {
        var counter = new DbCommandCounter();
        await using var db = Context(counter);
        var handler = Handler(db);

        // The first command of a connection brings the service commands of EF with it.
        var page = new CursorRequest(CursorRequest.MaxLimit);
        await handler.HandleAsync(methodologyId, new BindingListFilter(), page, CancellationToken.None).ConfigureAwait(false);
        counter.Tally.Reset();
        var list = await handler.HandleAsync(methodologyId, new BindingListFilter(), page, CancellationToken.None).ConfigureAwait(false);
        var seen = counter.Tally.Snapshot();
        return (seen.Total, list.Items.Count, seen.Format());
    }

    private async Task<(int Commands, BindingSummaryDto Summary, string Detail)> MeasureSummaryAsync(int count)
    {
        var methodologyId = await SeedAsync(count).ConfigureAwait(false);
        var counter = new DbCommandCounter();
        await using var db = Context(counter);
        var handler = SummaryHandler(db);

        await handler.HandleAsync(methodologyId, CancellationToken.None).ConfigureAwait(false);
        counter.Tally.Reset();
        var summary = await handler.HandleAsync(methodologyId, CancellationToken.None).ConfigureAwait(false);
        var seen = counter.Tally.Snapshot();

        // The page only reads.
        Assert.False(db.ChangeTracker.HasChanges());
        return (seen.Total, summary, seen.Format());
    }

    /// <summary>
    /// A methodology with <paramref name="count"/> bindings: the first half on a draft template version, the rest on a published
    /// one. From two bindings on: the first column takes two outputs, every seventh binding is switched off and the second
    /// column is removed (it is on the draft version: a published one is immutable). The script names the published table; its output
    /// OUT_B has one column there by the rule.
    /// </summary>
    private async Task<int> SeedAsync(int count)
    {
        var tag = Interlocked.Increment(ref _tag).ToString(CultureInfo.InvariantCulture);
        await using var db = Context(counter: null);
        var code = $"BLIST{tag}_{Guid.NewGuid():N}"[..24];
        var methodology = new Methodology(EcrCode.Create(code), Name(code));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        if (count == 0)
        {
            return methodology.Id;
        }

        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var columns = new List<ColumnDef>();
        var columnCount = count == 1 ? 1 : count - 1;
        int[] parts = count == 1 ? [1] : [columnCount / 2, columnCount - (columnCount / 2)];
        for (var part = 0; part < parts.Length; part++)
        {
            var document = await builder.BuildAsync(rowCount: 1).ConfigureAwait(false);
            ColumnDef[] added =
            [
                .. Enumerable.Range(1, parts[part]).Select(i =>
                {
                    var column = part == 1 && i == 1 ? "OUT_B" : $"OUT_{i.ToString("00000", CultureInfo.InvariantCulture)}";
                    return new ColumnDef(document.TableDefId, EcrCode.Create(column), Name(column), 100 + i, CellDataType.Calculated);
                }),
            ];
            db.ColumnDefs.AddRange(added);
            await db.SaveChangesAsync().ConfigureAwait(false);
            columns.AddRange(added);
            if (part == 1)
            {
                var version = await db.TemplateVersions.SingleAsync(v => v.Id == document.TemplateVersionId).ConfigureAwait(false);
                version.Publish(1, DateTime.UtcNow);
                await db.SaveChangesAsync().ConfigureAwait(false);

                var table = await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == document.TableDefId).ConfigureAwait(false);
                var text = $"rows from {table.Code};\noutput OUT_A : t = 1;\noutput OUT_B : t = 1;";
                var script = new MethodologyVersion(
                    methodology.Id, "1.0", CalculationLevel.Configuration, 1, DateTime.UtcNow, MethodologyEngine.Script);
                script.SetScript(text, ScriptCompiler.Hash(text));
                db.MethodologyVersions.Add(script);
                await db.SaveChangesAsync().ConfigureAwait(false);
            }
        }

        var bindings = columns
            .Select(c => new CalculationBinding(c.TableDefId, c.Id, methodology.Id, "OUT_B", "{}"))
            .ToList();
        if (count > 1)
        {
            // Written last, but listed first: the order is by output, not by id.
            bindings.Add(new CalculationBinding(columns[0].TableDefId, columns[0].Id, methodology.Id, "OUT_A", """{"KIND":"x"}"""));
        }

        for (var i = 6; i < bindings.Count; i += 7)
        {
            bindings[i].Update(bindings[i].MatchJson, isActive: false);
        }

        db.CalculationBindings.AddRange(bindings);
        await db.SaveChangesAsync().ConfigureAwait(false);
        if (count > 1)
        {
            var removed = columns[1].Id;
            await db.ColumnDefs.Where(c => c.Id == removed)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.IsDeleted, true)).ConfigureAwait(false);
        }

        return methodology.Id;
    }

    private static GetBindingPageHandler Handler(EcrDbContext db)
    {
        var (access, user) = Reader();
        return new GetBindingPageHandler(
            new CalculationBindingStore(db), new MethodologyDraftStore(db), new MethodologyStore(db), MonthColumnCodes.Default, access, user, Clock);
    }

    private static ListCalculationBindingsHandler WholeList(EcrDbContext db)
    {
        var (access, user) = Reader();
        return new ListCalculationBindingsHandler(new CalculationBindingStore(db), new MethodologyDraftStore(db), access, user);
    }

    private static GetBindingSummaryHandler SummaryHandler(EcrDbContext db)
    {
        var (access, user) = Reader();
        return new GetBindingSummaryHandler(
            new CalculationBindingStore(db), new MethodologyDraftStore(db), new MethodologyStore(db), MonthColumnCodes.Default, access, user, Clock);
    }

    private static readonly TestClock Clock = new(new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc));

    private static (IAccessDecisionService Access, ICurrentUser User) Reader()
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(ListCalculationBindingsHandler.Permission).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        return (access, user);
    }

    private EcrDbContext Context(DbCommandCounter? counter)
    {
        var options = new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"));
        if (counter is not null)
        {
            options.AddInterceptors(counter);
        }

        return new EcrDbContext(options.Options);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
