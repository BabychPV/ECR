// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.ArchivedYear.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A year in the archive keeps the tables of the version it was archived with. <see cref="BindingMonthStore"/> looks up the affected months by
/// document through the versions the project names, so a year that came back with tables of a version the project no longer names would be missed.
/// </summary>
/// <remarks>
/// It does not happen, because an archived project does not move to another version: the year always comes back to the version the project has.
/// Mutation proof (not committed): in <c>MigrateDocumentVersionHandler.ResolveAsync</c> set <c>archived = false</c> - the project moves while its
/// year is in the archive, and the first question after the return finds the month by the index of all instances only.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>A year of this test only: the archive takes a year with all its projects.</summary>
    private const int ArchivedYear = 2040;

    private const string ArchivedYearOutput = "E_CH4";

    /// <summary>
    /// The whole way with the real procedures: the year is archived, a move of the project is tried, the year is given back as the nightly job
    /// does it, then the project moves and a binding of the new version changes. The calculated month is found before and after the move.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Month_of_a_year_given_back_from_the_archive_is_found_when_the_project_wanted_to_move_meanwhile()
    {
        var (first, last) = ProjectUnarchiving.RangeOf(ArchivedYear);
        await PartitionBounds.EnsureAsync(sql.ConnectionString, first, last).ConfigureAwait(true);
        var s = await ArrangeAsync(
            Target.OnlyLabels, publishTarget: false, extraPermission: SaveCalculationBindingHandler.Permission, periodKey: first + 2).ConfigureAwait(true);
        var methodologyId = await CalculatedArchivableYearAsync(s).ConfigureAwait(true);
        using var app = QueueHost(database: true);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        try
        {
            await ArchiveYearOfAsync(app, s).ConfigureAwait(true);

            using var tried = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);

            await GiveYearBackAsync(app, s).ConfigureAwait(true);

            // Before the answer to the move is looked at: this is the question of the test.
            await AssertMonthFoundAsync(s, s.Doc.TableDefId).ConfigureAwait(true);
            await AssertProblemAsync(
                tried, HttpStatusCode.Conflict, "ECR-DOC-0409", "err.ECR-DOC-0409.migrateProjectArchived").ConfigureAwait(true);

            using var moved = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
            Assert.True(
                moved.StatusCode == HttpStatusCode.OK,
                $"{moved.StatusCode}: {await moved.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
            Assert.Equal(s.TargetTableDefId, await TableOfInstanceAsync(s).ConfigureAwait(true));
            await AssertMonthFoundAsync(s, s.TargetTableDefId).ConfigureAwait(true);

            Assert.Equal(1, await MonthsReachedByBindingAsync(app, client, s, methodologyId).ConfigureAwait(true));
        }
        finally
        {
            await CleanArchivedYearAsync(s, first, last).ConfigureAwait(true);
            await EndMonthsJobsAsync(s).ConfigureAwait(true);
            await EndDocumentJobsAsync([s.Doc.DocumentId]).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The month has a current calculation; the third column of both versions takes results of a methodology, and the new version is published.
    /// </summary>
    /// <returns>A published methodology that is bound to nothing yet.</returns>
    private async Task<int> CalculatedArchivableYearAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Calculated} WHERE Id IN ({s.Doc.ColumnDefIds[2]}, {s.TargetColumns["C3"]});
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {s.TargetVersionId};
            UPDATE doc.Project SET PeriodStart = {new DateOnly(ArchivedYear, 1, 1)}, PeriodEnd = {new DateOnly(ArchivedYear, 12, 31)}
             WHERE Id = {s.Doc.ProjectId};
            """).ConfigureAwait(false);

        var at = new DateTime(2026, 1, 16, 10, 0, 0, DateTimeKind.Utc);
        var run = new CalculationRun(s.Doc.ProjectId, s.Doc.PeriodKey.Value, triggeredByUserId: null, at, s.Doc.DocumentId);
        run.Complete("Succeeded", at.AddMinutes(1), """{"inputsScope":"doc"}""", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);

        var methodology = new Methodology(EcrCode.Create($"AYB{Guid.NewGuid():N}"[..16].ToUpperInvariant()), Name("Archived year"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, at);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        db.MethodologyFormulas.Add(version.AddFormula(EcrCode.Create("F1"), "1", FormulaResultType.Number, null));
        db.MethodologyOutputs.Add(new MethodologyOutput(version.Id, EcrCode.Create(ArchivedYearOutput), unitId));
        version.Publish(1, "test", new DateOnly(2025, 1, 1), testsPassed: true, at);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return methodology.Id;
    }

    /// <summary>The project is archived and its year goes to the archive.</summary>
    private static async Task ArchiveYearOfAsync(EcrApiFactory app, Scenario s)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
        var (first, last) = ProjectUnarchiving.RangeOf(ArchivedYear);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived}, ClosedAt = '2020-01-01' WHERE Id = {s.Doc.ProjectId}").ConfigureAwait(false);

        var run = await new ArchiveYearExecutor(db, scope.ServiceProvider.GetRequiredService<ISqlCapabilities>())
            .ExecuteAsync(s.Doc.ProjectId, first, last, CancellationToken.None).ConfigureAwait(false);

        Assert.Equal("Completed", run?.Status);
        Assert.False(
            await db.TableInstances.AsNoTracking().AnyAsync(i => i.DocumentId == s.Doc.DocumentId).ConfigureAwait(false),
            "The month is still outside the archive.");
        scope.ServiceProvider.GetRequiredService<IArchivedCalculationSnapshot>().InvalidatePeriodMarkers();
    }

    /// <summary>What the nightly job does with a request: the year comes back, then the project is active again.</summary>
    private async Task GiveYearBackAsync(EcrApiFactory app, Scenario s)
    {
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var queue = services.GetRequiredService<IArchiveRestoreQueue>();
            await queue.EnqueueAsync(
                new ArchiveRestoreRequest(0, ArchivedYear, s.Doc.ProjectId, s.UserId, "test", WindowOffsetDays: null, DateTime.UtcNow),
                CancellationToken.None).ConfigureAwait(false);
            var request = await queue.FindPendingAsync(s.Doc.ProjectId, CancellationToken.None).ConfigureAwait(false);
            Assert.NotNull(request);

            var (first, last) = ProjectUnarchiving.RangeOf(request.Year);
            var db = services.GetRequiredService<EcrDbContext>();
            var run = await new ArchiveRestoreExecutor(db, services.GetRequiredService<ISqlCapabilities>())
                .ExecuteAsync(s.Doc.ProjectId, first, last, CancellationToken.None).ConfigureAwait(false);
            Assert.Equal("Completed", run?.Status);
            db.ChangeTracker.Clear();
            services.GetRequiredService<IArchivedCalculationSnapshot>().InvalidatePeriodMarkers();
            Assert.True(
                await services.GetRequiredService<ProjectUnarchiving>()
                    .CompleteRestoreAsync(request, DateTime.UtcNow, CancellationToken.None).ConfigureAwait(false),
                "The project is not active again.");
        }

        Assert.Equal(s.Doc.TableDefId, await TableOfInstanceAsync(s).ConfigureAwait(false));
    }

    private async Task<int> TableOfInstanceAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == s.Doc.DocumentId).Select(i => i.TableDefId).SingleAsync().ConfigureAwait(false);
    }

    /// <summary>The month of the document, and no other, is the answer in all three ways: by the index, by document, and as the product chooses.</summary>
    private async Task AssertMonthFoundAsync(Scenario s, int tableDefId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var store = new BindingMonthStore(db);
        int[] asked = [tableDefId];
        var byIndex = await store.ListCalculatedAsync(asked, byDocument: false, CancellationToken.None).ConfigureAwait(false);
        var byDocument = await store.ListCalculatedAsync(asked, byDocument: true, CancellationToken.None).ConfigureAwait(false);
        var chosen = await store.ListCalculatedAsync(asked, CancellationToken.None).ConfigureAwait(false);

        static string Text(IEnumerable<CalculatedTableMonth> months)
            => string.Join(", ", months.Select(m => string.Create(CultureInfo.InvariantCulture, $"{m.DocumentId}/{m.PeriodKey}")));

        var month = string.Create(CultureInfo.InvariantCulture, $"{s.Doc.DocumentId}/{s.Doc.PeriodKey.Value}");
        Assert.Equal(
            $"index: {month}; document: {month}; chosen: {month}",
            $"index: {Text(byIndex)}; document: {Text(byDocument)}; chosen: {Text(chosen)}");
    }

    /// <summary>A binding is added to the column of the new version on its page.</summary>
    /// <returns>How many calculated months the change reached, as the record of the change says.</returns>
    private async Task<int> MonthsReachedByBindingAsync(EcrApiFactory app, HttpClient client, Scenario s, int methodologyId)
    {
        var column = s.TargetColumns["C3"];
        using var response = await client.PutAsJsonAsync(
            new Uri(
                string.Create(CultureInfo.InvariantCulture, $"/api/v1/methodologies/{methodologyId}/bindings/{column}/{ArchivedYearOutput}"),
                UriKind.Relative),
            new { matchJson = "{}", isActive = true }).ConfigureAwait(false);
        Assert.True(
            response.IsSuccessStatusCode,
            $"{response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var bindingId = await db.CalculationBindings.AsNoTracking()
            .Where(b => b.ColumnDefId == column && b.MethodologyId == methodologyId).Select(b => b.Id).SingleAsync().ConfigureAwait(false);
        var record = await db.Database.SqlQuery<string>($"""
            SELECT NewJson AS Value FROM aud.StructureChange
             WHERE EntityType = {CalculationBindingChange.BindingEntityType} AND EntityId = {bindingId}
            """).SingleAsync().ConfigureAwait(false);
        using var json = JsonDocument.Parse(record);
        return json.RootElement.GetProperty("calculatedMonths").GetInt32();
    }

    /// <summary>Whatever failed, the year does not stay in the archive: other tests read the archive as a whole.</summary>
    private async Task CleanArchivedYearAsync(Scenario s, int first, int last)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        db.Database.SetCommandTimeout(300);
        await db.Database.ExecuteSqlAsync($"""
            IF EXISTS (SELECT 1 FROM arc.TableInstance WHERE PeriodKey BETWEEN {first} AND {last})
                EXEC arc.usp_RestoreYear @ProjectId = {s.Doc.ProjectId}, @FromPeriodKey = {first}, @ToPeriodKey = {last};
            DELETE FROM itg.ArchiveTransferRequest WHERE ProjectId = {s.Doc.ProjectId};
            UPDATE itg.JobProgress SET [State] = N'Succeeded' WHERE CreatedByUserId = {s.UserId} AND [State] = N'Queued';
            """).ConfigureAwait(false);
        await SupersedeRunsAsync(db, s).ConfigureAwait(false);
    }
}
