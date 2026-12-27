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

    /// <summary>Calculated columns of an OLDER table: one binding of the same output each, as template clones leave them.</summary>
    private static readonly string[] OldColumns =
        [.. Enumerable.Range(1, ManyBindings).Select(i => "OLD_" + i.ToString("00000", System.Globalization.CultureInfo.InvariantCulture))];

    /// <remarks>
    /// Cause: every template version keeps its own copies of the bindings, and the binding list was cut at 5 000 rows ordered by
    /// column id — the columns of the LIVE template version (the largest ids) were the ones cut off. The auto-binding took them
    /// for unbound and inserted them again: 500, duplicate key <c>UQ_CalculationBinding</c>. The outputs, the document and the
    /// template of the two cases differ (AC-U).
    /// </remarks>
    [Theory]
    [InlineData(209806, 209906, new[] { "OUT_A" })]
    [InlineData(209807, 209907, new[] { "OUT_B", "OUT_C" })]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-duplicate-binding AC-1")]
    public async Task Unchanged_clone_is_published_when_older_template_versions_left_thousands_of_bindings(
        int olderPeriodKey, int periodKey, string[] outputs)
    {
        var older = await ArrangeAsync(olderPeriodKey, OldColumns, [("gas", 10m)]).ConfigureAwait(true);
        var s = await ArrangeAsync(periodKey, outputs, [("gas", 10m), ("gas", 5m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);

        var v1 = await PublishedAsync(u, s, "M", outputs).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await SeedOldBindingsAsync(older, v1.MethodologyId, outputs[0]).ConfigureAwait(true);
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

    /// <summary>
    /// Point 41: a year layout keeps a column without a month once, so the result of a month has no place there. Publishing the template and saving a
    /// binding refuse such a pair; publishing the methodology must not make it either: with one approved month it holds back the number of the year.
    /// With no other column to fill the publication is refused, as for a methodology that writes nothing.
    /// </summary>
    [Theory]
    [InlineData(209701, true)]
    [InlineData(209702, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P41")]
    public async Task Publishing_a_methodology_binds_no_column_kept_once_for_the_year(int periodKey, bool yearLayout)
    {
        var s = await ArrangeAsync(periodKey, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            await db.TemplateVersions.Where(v => v.Id == s.Document.TemplateVersionId)
                .ExecuteUpdateAsync(v => v.SetProperty(
                    x => x.Layout,
                    yearLayout ? Ecr.Domain.Enums.TemplateLayout.YearWithMonthColumns : Ecr.Domain.Enums.TemplateLayout.PerMonthCopies))
                .ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var m = await CreateScriptVersionAsync(u.Author, "Y").ConfigureAwait(true);
        await SaveOutputsAsync(u.Author, m, s, ["OUT_A"]).ConfigureAwait(true);

        using var response = await PublishRawAsync(u.Publisher, m, "2099-01-01").ConfigureAwait(true);

        var answer = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == (yearLayout ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK), answer);
        Assert.Equal(yearLayout, answer.Contains("noBoundOutput", StringComparison.Ordinal));
        // The refusal names the column: "nothing is bound" alone would puzzle.
        Assert.True(yearLayout == answer.Contains(Ecr.Application.Calculations.ColumnLeftForYear.TextKey, StringComparison.Ordinal), answer);
        Assert.Equal(yearLayout ? 0 : 1, (await ActiveBindingsAsync(s, m.MethodologyId).ConfigureAwait(true)).Count);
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
        var s = await ArrangeAsync(209902, ["OUT_A", .. OldColumns], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var v1 = await PublishedAsync(u, s, "T", ["OUT_A"]).ConfigureAwait(true);
        await SeedOldBindingsAsync(s, v1.MethodologyId, "OUT_A").ConfigureAwait(true);

        await using var db = s.Builder.CreateContext();
        var active = await new Ecr.Infrastructure.Persistence.CalculationBindingStore(db)
            .ListActiveBindingsAsync(s.Document.TemplateVersionId, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(ManyBindings + 1, active.Count);
        Assert.Equal(ManyBindings + 1, active.Select(b => b.ColumnDefId).Distinct().Count());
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
        var older = await ArrangeAsync(209903, OldColumns, [("gas", 10m)]).ConfigureAwait(true);
        var s = await ArrangeAsync(209904, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var v1 = await PublishedAsync(u, s, "L", ["OUT_A"]).ConfigureAwait(true);
        Assert.True(s.Calculated.Single().Id > older.Calculated.Max(c => c.Id));
        await SeedOldBindingsAsync(older, v1.MethodologyId, "OUT_A").ConfigureAwait(true);

        await using var db = s.Builder.CreateContext();
        var all = await new Ecr.Infrastructure.Persistence.CalculationBindingStore(db)
            .ListAsync(v1.MethodologyId, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(ManyBindings + 1, all.Count);
        Assert.Contains(s.Document.TableDefId, all.Select(b => b.TableDefId));
    }

    /// <summary>
    /// Two outputs of one methodology into one cell: the larger binding id used to win silently. A publish that would ADD
    /// such a binding is refused with a readable message and writes nothing (AC-D); a methodology that already has both
    /// bindings stays publishable.
    /// </summary>
    [Theory]
    [InlineData(209808, false)]
    [InlineData(209809, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-duplicate-binding AC-1")]
    public async Task Publish_does_not_add_a_second_output_to_a_bound_column(int periodKey, bool bothBoundAlready)
    {
        var s = await ArrangeAsync(periodKey, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var m = await CreateScriptVersionAsync(u.Author, bothBoundAlready ? "D" : "C").ConfigureAwait(true);
        await SaveOutputsAsync(u.Author, m, s, ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        var column = s.Calculated.Single().Id;
        await using (var db = s.Builder.CreateContext())
        {
            // A person bound the other output to the column whose code is the first output's.
            string[] manual = bothBoundAlready ? ["OUT_B", "OUT_A"] : ["OUT_B"];
            db.CalculationBindings.AddRange(manual.Select(o => new Ecr.Domain.Entities.Configuration.CalculationBinding(
                s.Document.TableDefId, column, m.MethodologyId, o, "{}")));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var response = await PublishRawAsync(u.Publisher, m, "2099-01-01").ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        await using var after = s.Builder.CreateContext();
        var outputs = await after.CalculationBindings.AsNoTracking()
            .Where(b => b.MethodologyId == m.MethodologyId).OrderBy(b => b.OutputCode).Select(b => b.OutputCode)
            .ToListAsync().ConfigureAwait(true);
        var status = await after.MethodologyVersions.AsNoTracking()
            .Where(v => v.Id == m.VersionId).Select(v => v.Status).SingleAsync().ConfigureAwait(true);
        if (bothBoundAlready)
        {
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}\n{app.ErrorsText}");
            Assert.Equal(["OUT_A", "OUT_B"], outputs);
            return;
        }

        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{(int)response.StatusCode}: {body}");
        Assert.Contains("err.ECR-CALC-0422.twoOutputsOneColumn", body, StringComparison.Ordinal);
        Assert.Equal(["OUT_B"], outputs);
        Assert.NotEqual(Ecr.Domain.Enums.TemplateVersionStatus.Published, status);
    }

    /// <summary>
    /// A result in tonnes and a column in cubic metres: no number of the one is a number of the other. The publish that would connect them is
    /// refused with both units named and writes nothing; a column in kg takes the result, and its number is converted.
    /// </summary>
    [Theory]
    [InlineData(209811, "m3", false)]
    [InlineData(209812, "kg", true)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Publish_does_not_bind_a_result_to_a_column_in_a_unit_of_another_dimension(int periodKey, string columnUnit, bool isBound)
    {
        var s = await ArrangeAsync(periodKey, ["OUT_A"], [("gas", 10m)], columnUnit).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var m = await CreateScriptVersionAsync(u.Author, isBound ? "K" : "W").ConfigureAwait(true);
        await SaveOutputsAsync(u.Author, m, s, ["OUT_A"]).ConfigureAwait(true);

        using var response = await PublishRawAsync(u.Publisher, m, "2099-01-01").ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        var bound = await ActiveBindingsAsync(s, m.MethodologyId).ConfigureAwait(true);
        if (isBound)
        {
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}\n{app.ErrorsText}");
            Assert.Equal(["OUT_A"], bound.Select(b => b.Output));
            return;
        }

        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{(int)response.StatusCode}: {body}");
        Assert.Contains("err.ECR-CALC-0422.outputUnitOfOtherDimension", body, StringComparison.Ordinal);
        Assert.Contains("m3", body, StringComparison.Ordinal);
        Assert.Empty(bound);
    }

    /// <summary>
    /// The column is bound to an output that the new script no longer has: it is not a second output of this version, so the
    /// publish binds the output of the script and leaves the old binding as it is.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-duplicate-binding AC-1")]
    public async Task Publish_ignores_the_binding_of_an_output_the_script_no_longer_has()
    {
        var s = await ArrangeAsync(209810, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var m = await CreateScriptVersionAsync(u.Author, "G").ConfigureAwait(true);
        await SaveOutputsAsync(u.Author, m, s, ["OUT_A"]).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(
                s.Document.TableDefId, s.Calculated.Single().Id, m.MethodologyId, "OUT_GONE", "{}"));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var response = await PublishRawAsync(u.Publisher, m, "2099-01-01").ConfigureAwait(true);

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal(
            ["OUT_A", "OUT_GONE"],
            (await ActiveBindingsAsync(s, m.MethodologyId).ConfigureAwait(true)).Select(b => b.Output));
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

    /// <summary>Binds <paramref name="output"/> of the methodology to every <c>OLD_*</c> column of the stand's table (set-based).</summary>
    private static async Task SeedOldBindingsAsync(Stand columns, int methodologyId, string output)
    {
        await using var db = columns.Builder.CreateContext();
        var inserted = await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
             SELECT c.TableDefId, c.Id, {methodologyId}, {output}, N'{"{}"}', 1
             FROM cfg.ColumnDef c
             WHERE c.TableDefId = {columns.Document.TableDefId} AND c.Code LIKE N'OLD[_]%'
             """).ConfigureAwait(false);
        Assert.Equal(ManyBindings, inserted);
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
