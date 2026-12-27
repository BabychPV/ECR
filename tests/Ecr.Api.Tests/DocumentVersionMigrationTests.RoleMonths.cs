using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What the move of a document says about submitted and approved months follows the months of the role.</summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>
    /// The approved November would change, so the move is refused for everybody. A second role that closes the sheet in November leaves the
    /// refusal and the number of sheets; the sheet is then not named with that month, and the answer says that the list is not complete.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pc2-role-months")]
    public Task A_refused_move_names_the_months_of_the_role(bool limited)
        => SharedMoveAsync(
            [new(YearAnchor, SharedRow, 7m), new(November, SharedRow, 55m)], [(November, true)],
            async (client, y, sheets) =>
            {
                if (limited)
                {
                    await CloseSheetAsync(y, sheets.Source.Sheet, November).ConfigureAwait(false);
                }

                // The grid is the measure: the anchor is open to both, November only to the one without limits.
                Assert.Equal(HttpStatusCode.OK, await GridAsync(client, y, sheets.Source.Table, YearAnchor).ConfigureAwait(false));
                Assert.Equal(!limited, await GridAsync(client, y, sheets.Source.Table, November).ConfigureAwait(false) == HttpStatusCode.OK);

                using var dry = await PostYearAsync(client, y, dryRun: true).ConfigureAwait(false);
                var preview = await dry.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.True(dry.StatusCode == HttpStatusCode.OK, $"{dry.StatusCode}: {preview}");
                var report = JsonDocument.Parse(preview).RootElement;
                Assert.Equal([LockedMonthsChange], report.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()));
                Assert.Equal(1, report.GetProperty("lockedSheetsAffected").GetInt32());

                using var applied = await PostYearAsync(client, y, dryRun: false).ConfigureAwait(false);
                var refusal = await applied.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.Equal(HttpStatusCode.Conflict, applied.StatusCode);

                Assert.Equal(
                    limited ? "preview: ; refusal: " : "preview: 209911; refusal: 209911 11.2099",
                    $"preview: {Named(preview)}; refusal: {Named(refusal)}");
                Assert.Equal(limited, SaysMoreSheets(report));
                Assert.Equal(
                    limited ? "err.ECR-DOC-0409.migrateLockedMonthsMore" : "err.ECR-DOC-0409.migrateLockedMonths",
                    JsonDocument.Parse(refusal).RootElement.GetProperty("messageKey").GetString());
            });

    /// <summary>
    /// The first month of the year is empty and three later ones differ in one cell, so the move is refused for everybody. The list of the differences
    /// has the months in which the reader sees the cell; a cell with one of them left is not a difference to him and is not listed. What is left
    /// out is said once, without a name.
    /// </summary>
    /// <param name="closed">Months the second role closes.</param>
    /// <param name="column">It closes the column, not the sheet.</param>
    /// <param name="told">The months and values of the list; empty - the cell is not listed.</param>
    /// <param name="more">The report says that there are more differences.</param>
    [Theory]
    [InlineData(new int[0], false, "209905=55 209908=57 209910=56", false)]
    [InlineData(new[] { 209903 }, false, "209905=55 209908=57 209910=56", false)]
    [InlineData(new[] { 209905 }, false, "209908=57 209910=56", true)]
    [InlineData(new[] { 209905, 209908 }, false, "", true)]
    [InlineData(new[] { 209905, 209908 }, true, "", true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pc2-role-months")]
    public async Task The_differences_of_the_months_follow_the_months_of_the_role(int[] closed, bool column, string told, bool more)
    {
        ArgumentNullException.ThrowIfNull(closed);
        ArgumentNullException.ThrowIfNull(told);

        var y = await ArrangeYearAsync(targetMonths: 12).ConfigureAwait(true);
        try
        {
            await RemoveAnchorC2Async(y).ConfigureAwait(true);
            await PutC2Async(y, 209908, rowIndex: 0, 57m).ConfigureAwait(true);
            await PutC2Async(y, 209910, rowIndex: 0, 56m).ConfigureAwait(true);
            foreach (var month in closed)
            {
                await CloseAsync(
                    y, column ? ResourceKind.Column : ResourceKind.Sheet, column ? y.Doc.ColumnDefIds[1] : y.Doc.SheetDefId, month).ConfigureAwait(true);
            }

            using var app = CreateYearApp();
            using var client = await SignedInAsync(app, y.UserName).ConfigureAwait(true);

            using var dry = await PostYearAsync(client, y, dryRun: true).ConfigureAwait(true);
            var preview = await dry.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(dry.StatusCode == HttpStatusCode.OK, $"{dry.StatusCode}: {preview} {app.ErrorsText}");
            var report = JsonDocument.Parse(preview).RootElement;

            // The decision is the same for every reader.
            Assert.False(report.GetProperty("canApply").GetBoolean());
            Assert.Equal(["nonMonthConflict"], report.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()));

            var listed = report.GetProperty("nonMonthConflicts");
            var cells = listed.ValueKind == JsonValueKind.Null ? [] : listed.EnumerateArray().ToList();
            Assert.Equal(told, string.Join(' ', cells.SelectMany(c => c.GetProperty("values").EnumerateArray())
                .Select(v => $"{v.GetProperty("periodKey").GetInt32()}={v.GetProperty("value").GetString()}")));
            Assert.Equal(told.Length > 0 ? 1 : 0, cells.Count);
            Assert.All(cells, c => Assert.Equal(y.Row1Key, c.GetProperty("rowKey").GetString()));
            var warnings = report.GetProperty("warnings");
            Assert.Equal(more, warnings.ValueKind == JsonValueKind.Array
                && warnings.EnumerateArray().Any(w => w.GetProperty("messageKey").GetString() == "documents.migrateWarnMoreDifferences"));

            using var applied = await PostYearAsync(client, y, dryRun: false).ConfigureAwait(true);
            var refusal = await AssertProblemAsync(
                applied, HttpStatusCode.UnprocessableEntity, "ECR-SCHM-0422",
                more ? "err.ECR-SCHM-0422.migrateNonMonthConflictMore" : "err.ECR-SCHM-0422.migrateNonMonthConflict").ConfigureAwait(true);
            Assert.Equal(told.Length > 0, refusal.Contains(y.Row1Key, StringComparison.Ordinal));
            Assert.Equal(y.SourceVersionId, await YearProjectVersionAsync(y).ConfigureAwait(true));
        }
        finally
        {
            await CleanupYearAsync(y).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The months differ in an entry of a registry. The reader gets the names of the entries; one who may not see the registry gets neither them nor the cell,
    /// only that there are more differences.
    /// </summary>
    [Theory]
    [InlineData(false, "Blue", "209905=Red 209910=Blue")]
    [InlineData(false, "Red", "209905=Red (R1) 209910=Red (B1)")]
    [InlineData(true, "Blue", "")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pc2-role-months")]
    public async Task The_differences_name_the_entries_of_a_registry_the_reader_sees(bool closed, string second, string told)
    {
        var y = await ArrangeYearAsync(targetMonths: 12).ConfigureAwait(true);
        try
        {
            await RemoveAnchorC2Async(y).ConfigureAwait(true);
            await PutC2Async(y, 209910, rowIndex: 0, 56m).ConfigureAwait(true);
            List<string> ids;
            await using (var db = y.Builder.CreateContext())
            {
                var registry = new Ecr.Domain.Entities.Configuration.RegistryDef(
                    EcrCode.Create($"DIF_{Guid.NewGuid():N}"[..20]), Name("Colours"), isTemporal: false);
                db.RegistryDefs.Add(registry);
                await db.SaveChangesAsync().ConfigureAwait(true);
                var red = new Ecr.Domain.Entities.Dictionaries.RegistryEntry(registry.Id, EcrCode.Create("R1"), Name("Red"));
                var blue = new Ecr.Domain.Entities.Dictionaries.RegistryEntry(registry.Id, EcrCode.Create("B1"), Name(second));
                db.RegistryEntries.AddRange(red, blue);
                await db.SaveChangesAsync().ConfigureAwait(true);
                ids = [$"\"#{red.Id}\"", $"\"#{blue.Id}\""];
                foreach (var (month, entry) in new[] { (209905, red.Id), (209910, blue.Id) })
                {
                    Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                        $"""
                         UPDATE doc.CellValue SET ValueNumeric = NULL, ValueRegistryEntryId = {entry}
                          WHERE PeriodKey = {month} AND TableRowId = {y.Row1ByPeriod[month]} AND ColumnDefId = {y.Doc.ColumnDefIds[1]}
                         """).ConfigureAwait(true));
                }

                if (closed)
                {
                    var role = new Role(EcrCode.Create($"RGD{Guid.NewGuid():N}"[..14]), Name("Registry closed"));
                    db.Roles.Add(role);
                    await db.SaveChangesAsync().ConfigureAwait(true);
                    db.RoleAssignments.Add(new RoleAssignment(role.Id, y.UserId, null));
                    db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Registry, registry.Id, GrantLevel.Read, isDeny: true));
                    await db.SaveChangesAsync().ConfigureAwait(true);
                }
            }

            using var app = CreateYearApp();
            using var client = await SignedInAsync(app, y.UserName).ConfigureAwait(true);
            using var dry = await PostYearAsync(client, y, dryRun: true).ConfigureAwait(true);
            var preview = await dry.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(dry.StatusCode == HttpStatusCode.OK, $"{dry.StatusCode}: {preview} {app.ErrorsText}");
            var report = JsonDocument.Parse(preview).RootElement;

            Assert.Equal(["nonMonthConflict"], report.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()));
            var listed = report.GetProperty("nonMonthConflicts");
            var cells = listed.ValueKind == JsonValueKind.Null ? [] : listed.EnumerateArray().ToList();
            Assert.Equal(told, string.Join(' ', cells.SelectMany(c => c.GetProperty("values").EnumerateArray())
                .Select(v => $"{v.GetProperty("periodKey").GetInt32()}={v.GetProperty("value").GetString()}")));
            Assert.Equal(closed ? 0 : 1, cells.Count);
            Assert.All(ids, id => Assert.DoesNotContain(id, preview, StringComparison.Ordinal));
            Assert.Equal(closed, preview.Contains("documents.migrateWarnMoreDifferences", StringComparison.Ordinal));
        }
        finally
        {
            await CleanupYearAsync(y).ConfigureAwait(true);
        }
    }

    private static bool SaysMoreSheets(JsonElement report)
        => report.GetProperty("warnings") is { ValueKind: JsonValueKind.Array } warnings
           && warnings.EnumerateArray().Any(w => w.GetProperty("messageKey").GetString() == "documents.migrateWarnMoreLockedSheets");

    private static readonly string[] MonthTexts = ["209911", "11.2099"];

    private static string Named(string answer)
        => string.Join(' ', MonthTexts.Where(month => answer.Contains(month, StringComparison.Ordinal)));

    private static async Task<HttpStatusCode> GridAsync(HttpClient client, YearScenario y, int tableDefId, int month)
    {
        long instance;
        await using (var db = y.Builder.CreateContext())
        {
            instance = await db.TableInstances.AsNoTracking()
                .Where(t => t.DocumentId == y.Doc.DocumentId && t.TableDefId == tableDefId && t.PeriodKeyValue == month)
                .Select(t => t.Id).SingleAsync().ConfigureAwait(false);
        }

        using var response = await client.GetAsync(new Uri(
            string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{y.Doc.DocumentId}/tables/{instance}"), UriKind.Relative)).ConfigureAwait(false);
        return response.StatusCode;
    }

    /// <summary>A second role of the user: the sheet is closed in one month, nothing is given.</summary>
    private static Task CloseSheetAsync(YearScenario y, int sheetDefId, int month)
        => CloseAsync(y, ResourceKind.Sheet, sheetDefId, month);

    private static async Task CloseAsync(YearScenario y, ResourceKind kind, int resourceId, int month)
    {
        await using var db = y.Builder.CreateContext();
        var role = new Role(EcrCode.Create($"RMN{Guid.NewGuid():N}"[..14]), Name("One month closed"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var assignment = new RoleAssignment(role.Id, y.UserId, null);
        assignment.SetScope(RoleAssignmentScope.Create([y.Doc.ProjectId], periodFrom: new PeriodKey(month), periodTo: new PeriodKey(month)));
        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, kind, resourceId, GrantLevel.None, isDeny: true));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
