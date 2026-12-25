// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.ResultsByMonth.cs
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class ArchivedYearOwnerMonthApiTests
{
    private static readonly string[] OldAndNewResult = ["1111.25", "2222.25"];

    /// <summary>
    /// A calculated row with a column for each month: the run of October left an old result for November, November has one of its own. Whoever
    /// opens October sees the result of November in the column of November - in the grid, in the export and in the results by month - before
    /// the year goes to the archive and after.
    /// </summary>
    [Fact]
    [Trait("Finding", "H05")]
    public async Task The_results_by_month_of_an_archived_year_are_those_of_the_month_that_owns_the_column()
    {
        const int Opened = 205610;
        const int Owner = 205611;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, January, Last).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Opened, columnCount: 2, rowCount: 2, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(true);
        var owner = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Owner)).ConfigureAwait(true);
        var userName = await UserAsync(builder, doc).ConfigureAwait(true);
        await ExecuteAsync($"""
            UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {doc.TemplateVersionId};
            UPDATE cfg.RowDef SET CalculationRole = 1 WHERE Id = {doc.RowDefIds[1]};
            """).ConfigureAwait(true);
        var archived = false;
        try
        {
            await AddResultsAsync().ConfigureAwait(true);
            var live = await EverywhereAsync().ConfigureAwait(true);
            await ArchiveAsync(doc).ConfigureAwait(true);
            archived = true;
            var fromArchive = await EverywhereAsync().ConfigureAwait(true);

            Assert.Equal(["grid 1111.25", "export 1111.25"], live.Shown);
            Assert.Equal(live.Shown, fromArchive.Shown);
            Assert.Contains("1111.25", live.Year, StringComparison.Ordinal);
            Assert.Equal(live.Year, fromArchive.Year);
        }
        finally
        {
            if (archived)
            {
                await RestoreAsync(doc).ConfigureAwait(true);
            }

            await ExecuteAsync($"UPDATE calc.CalculationRun SET Status = 'Superseded' WHERE DocumentId = {doc.DocumentId}").ConfigureAwait(true);
            await using var db = sql.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [doc.TemplateVersionId]).ConfigureAwait(true);
        }

        async Task<(List<string> Shown, string Year)> EverywhereAsync()
        {
            var shown = await ShownAsync(doc, userName, Opened).ConfigureAwait(false);
            return ([$"grid {Seen(shown.Page)}", $"export {Seen(shown.Export)}"], await YearAsync().ConfigureAwait(false));
        }

        static string Seen(string text)
            => string.Join(" and ", OldAndNewResult.Where(n => text.Contains(n, StringComparison.Ordinal)));

        async Task<string> YearAsync()
        {
            using var app = new EcrApiFactory(sql);
            using var client = app.CreateClient();
            using var login = await client.PostAsJsonAsync(
                new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
            Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
            var root = $"/api/v1/documents/{doc.DocumentId}/calculation-results/year";
            var summary = await client.GetFromJsonAsync<JsonElement>(new Uri($"{root}/summary?year={Opened / 100}", UriKind.Relative)).ConfigureAwait(false);
            var rows = new List<string>();
            foreach (var table in summary.GetProperty("tables").EnumerateArray())
            {
                var key = Uri.EscapeDataString(table.GetProperty("key").GetString()!);
                rows.Add(await client.GetStringAsync(new Uri($"{root}/rows?year={Opened / 100}&table={key}", UriKind.Relative)).ConfigureAwait(false));
            }

            return string.Join('\n', rows);
        }

        async Task AddResultsAsync()
        {
            await using var db = sql.CreateContext();
            var role = await db.RoleAssignments.Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == userName))
                .Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
            db.RolePermissions.Add(new RolePermission(role, "Calculation.View"));
            var methodologyId = await ApprovedMonths.MethodologyIdAsync(db).ConfigureAwait(false);
            var version = new MethodologyVersion(methodologyId, "1.0", CalculationLevel.Configuration, createdByUserId: 1, ReportsAt);
            db.MethodologyVersions.Add(version);
            db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.MonthColumnDefIds[10], methodologyId, "OUT", "{}"));
            var runs = new[] { Opened, Owner }.Select(period =>
            {
                var run = new CalculationRun(doc.ProjectId, period, triggeredByUserId: null, ReportsAt, doc.DocumentId);
                run.Complete("Succeeded", ReportsAt.AddMinutes(1), "{}", errorMessage: null);
                run.MakeCurrent();
                return run;
            }).ToList();
            db.CalculationRuns.AddRange(runs);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var code = await db.ColumnDefs.Where(c => c.Id == doc.MonthColumnDefIds[10]).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
            var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
            var row = owner.RowKeys[1];
            await ExecuteAsync($"""
                INSERT INTO calc.CalculationResult
                    (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId, Kind)
                VALUES ({Opened}, NEXT VALUE FOR calc.CalculationResultSeq, {runs[0].Id}, {version.Id}, {doc.DocumentId}, {doc.TableInstanceId}, N'{row}', N'{code}', 2222.25, {unit}, 0),
                       ({Owner}, NEXT VALUE FOR calc.CalculationResultSeq, {runs[1].Id}, {version.Id}, {doc.DocumentId}, {owner.TableInstanceId}, N'{row}', N'{code}', 1111.25, {unit}, 0);
                """).ConfigureAwait(false);
        }
    }
}
