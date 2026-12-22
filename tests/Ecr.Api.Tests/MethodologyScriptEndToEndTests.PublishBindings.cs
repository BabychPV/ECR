// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.PublishBindings.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-publish-duplicate-binding: publishing a script version over existing <c>cfg.CalculationBinding</c> rows — through HTTP
/// and SQL Server. A version with unchanged outputs is always published, whatever bindings the methodology has collected.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>More than the 5 000 rows <c>CalculationBindingStore.ListAsync</c> used to read.</summary>
    private const int ManyBindings = 5_100;

    /// <remarks>
    /// Cause: every template version keeps its own copies of the bindings, and the binding list was cut at 5 000 rows ordered by
    /// column id — the columns of the LIVE template version (the largest ids) were the ones cut off. The auto-binding took them
    /// for unbound and inserted them again: 500, duplicate key <c>UQ_CalculationBinding</c>. The outputs, the document and the
    /// template of the two cases differ (AC-U).
    /// </remarks>
    [Theory]
    [InlineData(209906, new[] { "OUT_A" })]
    [InlineData(209907, new[] { "OUT_B", "OUT_C" })]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-duplicate-binding AC-1")]
    public async Task Unchanged_clone_is_published_when_older_template_versions_left_thousands_of_bindings(int periodKey, string[] outputs)
    {
        var s = await ArrangeAsync(periodKey, outputs, [("gas", 10m), ("gas", 5m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);

        var v1 = await PublishedAsync(u, s, "M", outputs).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await SeedOldBindingsAsync(s, v1.MethodologyId, ManyBindings).ConfigureAwait(true);
        var before = await ActiveBindingsAsync(s, v1.MethodologyId).ConfigureAwait(true);

        var v2 = await NewVersionAsync(u.Author, v1).ConfigureAwait(true);
        using var response = await PublishRawAsync(u.Publisher, v2, "2099-02-01").ConfigureAwait(true);
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");

        // AC-D: exactly one active binding per output, the very same rows as before, and the calculated month is out of date.
        Assert.Equal(before, await ActiveBindingsAsync(s, v1.MethodologyId).ConfigureAwait(true));
        Assert.Equal([.. outputs.Order(StringComparer.Ordinal)], before.Select(b => b.Output));
        Assert.True(await CascadePendingAsync(app, s, s.PeriodKey).ConfigureAwait(true), "the calculated month must be queued for the new version");
    }

    /// <summary>A binding a person switched off keeps its key: the publish neither collides with it nor switches it on.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-duplicate-binding AC-1")]
    public async Task Inactive_binding_with_the_same_key_does_not_collide_and_stays_inactive()
    {
        var s = await ArrangeAsync(209908, ["OUT_A", "OUT_B"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var v1 = await PublishedAsync(u, s, "I", ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var off = await db.CalculationBindings
                .SingleAsync(b => b.MethodologyId == v1.MethodologyId && b.OutputCode == "OUT_B").ConfigureAwait(true);
            off.Update(off.MatchJson, isActive: false);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var v2 = await NewVersionAsync(u.Author, v1).ConfigureAwait(true);
        using var response = await PublishRawAsync(u.Publisher, v2, "2099-02-01").ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {app.ErrorsText}");
        Assert.Equal(["OUT_A"], (await ActiveBindingsAsync(s, v1.MethodologyId).ConfigureAwait(true)).Select(b => b.Output));
    }

    /// <summary>
    /// The publish checks of a TEMPLATE version read its active bindings: all of them, not the first 5 000 by id
    /// (<c>PublishTemplateVersionHandler</c> looked at about half of a live version).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-duplicate-binding AC-1")]
    public async Task Active_bindings_of_a_template_version_are_read_completely()
    {
        var s = await ArrangeAsync(209902, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var v1 = await PublishedAsync(u, s, "T", ["OUT_A"]).ConfigureAwait(true);
        await SeedOldBindingsAsync(s, v1.MethodologyId, ManyBindings).ConfigureAwait(true);

        await using var db = s.Builder.CreateContext();
        var active = await new Ecr.Infrastructure.Persistence.CalculationBindingStore(db)
            .ListActiveBindingsAsync(s.Document.TemplateVersionId, CancellationToken.None).ConfigureAwait(true);

        // The binding made by the publish has the largest id: it was the one cut off.
        Assert.Equal(ManyBindings + 1, active.Count);
        Assert.Contains(active, b => b.OutputCode == "OUT_A");
    }

    /// <summary>
    /// The publish of a methodology takes its tables from the binding list (lookup registries of the arguments, registry uses,
    /// column checks): a table whose columns have the largest ids — the live one — must be in it above 5 000 bindings too.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-duplicate-binding AC-1")]
    public async Task Binding_list_of_a_methodology_keeps_the_table_with_the_largest_column_ids()
    {
        var s = await ArrangeAsync(209903, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var newer = await ArrangeAsync(209904, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var v1 = await PublishedAsync(u, s, "L", ["OUT_A"]).ConfigureAwait(true);
        var newerColumn = newer.Calculated.Single().Id;
        Assert.True(newerColumn > s.Calculated.Single().Id);

        await using var db = s.Builder.CreateContext();
        db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(
            newer.Document.TableDefId, newerColumn, v1.MethodologyId, "OUT_A", "{}"));
        await db.SaveChangesAsync().ConfigureAwait(true);
        await SeedOldBindingsAsync(s, v1.MethodologyId, ManyBindings).ConfigureAwait(true);

        var all = await new Ecr.Infrastructure.Persistence.CalculationBindingStore(db)
            .ListAsync(v1.MethodologyId, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(ManyBindings + 2, all.Count);
        Assert.Contains(newer.Document.TableDefId, all.Select(b => b.TableDefId));
    }

    private async Task<Created> PublishedAsync(Users u, Stand s, string key, string[] outputs)
    {
        var m = await CreateScriptVersionAsync(u.Author, key).ConfigureAwait(false);
        await SaveOutputsAsync(u.Author, m, s, outputs).ConfigureAwait(false);
        await PublishAsync(u.Publisher, m).ConfigureAwait(false);
        return m;
    }

    /// <summary>Script text with the given outputs (row value × 2, × 3, …) and the golden case that matches it.</summary>
    private static async Task SaveOutputsAsync(HttpClient author, Created m, Stand s, string[] outputs)
    {
        var lines = outputs.Select((o, i) => $"output {o} : t = row.{s.ValueColumn} * {i + 2};");
        await SaveTextAsync(author, m, $"rows from {s.TableCode};\n{string.Join('\n', lines)}").ConfigureAwait(false);
        var expected = JsonSerializer.Serialize(
            outputs.Select((o, i) => (Output: o, Value: 10m * (i + 2))).ToDictionary(x => x.Output, x => x.Value));
        await AddGoldenAsync(author, m, s, rowIndex: 0, value: 10m, extra: [], expected).ConfigureAwait(false);
    }

    private static Task<HttpResponseMessage> PublishRawAsync(HttpClient client, Created m, string effectiveFrom)
        => client.PostAsJsonAsync(
            new Uri(Root(m) + "/publish", UriKind.Relative), new { changeReason = "unchanged clone", effectiveFrom });

    /// <summary>
    /// Bindings left by older template versions: whole-table bindings on a column with a smaller id than the live output columns.
    /// </summary>
    private static async Task SeedOldBindingsAsync(Stand s, int methodologyId, int count)
    {
        var oldColumn = s.Document.ColumnDefIds.Min();
        Assert.All(s.Calculated, c => Assert.True(c.Id > oldColumn));
        await using var db = s.Builder.CreateContext();
        var inserted = await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
             SELECT TOP ({count}) {s.Document.TableDefId}, {oldColumn}, {methodologyId},
                    CONCAT(N'OLD_', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), N'{"{}"}', 1
             FROM sys.all_columns a CROSS JOIN sys.all_columns b
             """).ConfigureAwait(false);
        Assert.Equal(count, inserted);
    }

    /// <summary>Active bindings of the methodology on the output columns of the live table.</summary>
    private static async Task<List<(int Id, int Column, string Output)>> ActiveBindingsAsync(Stand s, int methodologyId)
    {
        var columns = s.Calculated.Select(c => c.Id).ToList();
        await using var db = s.Builder.CreateContext();
        return [.. (await db.CalculationBindings.AsNoTracking()
                .Where(b => b.MethodologyId == methodologyId && b.IsActive && columns.Contains(b.ColumnDefId))
                .OrderBy(b => b.OutputCode)
                .ToListAsync().ConfigureAwait(false))
            .Select(b => (b.Id, b.ColumnDefId, b.OutputCode))];
    }
}
