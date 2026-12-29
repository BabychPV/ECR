// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.YearNumberTriggers.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// The number of the year is kept in January. While another month is open it follows, whatever asks for the calculation: an edit
/// (<c>LateRowYearNumber</c>), a button, the night. January being approved must not leave the old number there. Only when something else than a
/// month changed since the approval, a registry here, the approved number stays with a mark (D-508, F61).
/// </summary>
[Collection("SqlServer")]
public sealed partial class MonthMirrorYearNumberTests(SqlServerFixture sql, ITestOutputHelper output) : MonthMirrorTestsBase(sql, output)
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    [InlineData("button in October", false, false)]
    [InlineData("button in October", true, false)]
    [InlineData("button in October", false, true)]
    [InlineData("button in January", false, false)]
    [InlineData("button in January", true, false)]
    [InlineData("button in January", false, true)]
    [InlineData("button of the project", false, false)]
    [InlineData("button of the project", true, false)]
    [InlineData("button of the project", false, true)]
    [InlineData("registry", false, false)]
    [InlineData("registry", true, false)]
    [InlineData("registry", false, true)]
    [InlineData("night", false, false)]
    [InlineData("night", true, false)]
    [InlineData("night", false, true)]
    public Task Every_calculation_renews_the_number_of_the_year_while_january_is_approved(string trigger, bool monthFormula, bool ofRow)
        => OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                var before = await OwnCellsAsync(s, "M1").ConfigureAwait(true);
                Assert.Contains(ofRow ? "\"ValueNumeric\":8" : "\"ValueNumeric\":12", before, StringComparison.Ordinal);
                await using var scope = app.Services.CreateAsyncScope();
                var jobs = scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>();
                switch (trigger)
                {
                    case "button in October":
                    case "button in January":
                        await ExpectAsync(
                            app, HttpStatusCode.Accepted,
                            WorkflowStepAsync(
                                client, s, "recalculate",
                                new { periodKey = trigger.EndsWith("October", StringComparison.Ordinal) ? Oct : Jan, sheetDefId = (int?)null, full = true }))
                            .ConfigureAwait(true);
                        break;
                    case "button of the project":
                        await ExpectAsync(
                            app, HttpStatusCode.Accepted,
                            client.PostAsJsonAsync(
                                new Uri($"/api/v1/projects/{s.Doc.ProjectId}/recalculate", UriKind.Relative), new { periodKey = (int?)null }))
                            .ConfigureAwait(true);
                        break;
                    case "registry":
                        await using (var db = s.Builder.CreateContext())
                        {
                            var registry = await db.RegistryUses.AsNoTracking()
                                .Where(u => u.SourceKind == RegistryUse.TemplateFormulaSource
                                            && db.FormulaDefs.Any(f => f.Id == u.SourceId && f.TableDefId == s.Doc.TableDefId))
                                .Select(u => u.RegistryDefId).SingleAsync().ConfigureAwait(true);
                            var now = DateTime.UtcNow;
                            await db.RegistryDefs.Where(r => r.Id == registry)
                                .ExecuteUpdateAsync(u => u.SetProperty(r => r.DataChangedAt, now)).ConfigureAwait(true);
                            await jobs.EnqueueAsync<IRegistryImpactRecalculationJob>(
                                new { RegistryDefId = registry, DocumentIds = new[] { s.Doc.DocumentId }, Reason = "changed" },
                                CancellationToken.None).ConfigureAwait(true);
                        }

                        break;
                    default:
                        await jobs.EnqueueAsync<IRecalculationJob>(
                            NightlyRecalculationStart.PayloadOf(s.Doc.ProjectId, skipUnchanged: true), CancellationToken.None).ConfigureAwait(true);
                        break;
                }

                var keeps = trigger == "registry";
                if (keeps)
                {
                    await UntilAsync(async () => (await MarksAsync().ConfigureAwait(false)).Count > 0).ConfigureAwait(true);
                    await QuietAsync(s).ConfigureAwait(true);
                }

                await ExpectNumberAsync(
                    s, app, client, page, ofRow ? s.ColumnCodes["PLAIN"] : "YF", ofRow ? TotalRow : s.RowKey, keeps ? 8m : 10m, trigger).ConfigureAwait(true);
                await QuietAsync(s).ConfigureAwait(true);
                Assert.Equal(
                    keeps ? [(ofRow ? TotalRow : s.RowKey, FormulaError.YearApprovedCode)] : new List<(string?, string?)>(),
                    await MarksAsync().ConfigureAwait(true));

                // January's own number is the same row of the table, byte for byte, though it would be 15 today; and January is not marked.
                Assert.Equal(before, await OwnCellsAsync(s, "M1").ConfigureAwait(true));
                if (!ofRow)
                {
                    // A formula of a row makes January's own number too, and that one would be another today.
                    Assert.False(await MarkedAsync(client, s).ConfigureAwait(true));
                }

                Task<List<(string? Row, string? Code)>> MarksAsync() => EntriesAsync(client, s, ofRow ? "PLAIN" : "YF");
            },
            beforeStart: s => ofRow
                ? OldNumbersOfTotalRowAsync(s, readsRegistry: trigger == "registry")
                : OldNumberOfOctoberAsync(s, monthFormula, readsRegistry: trigger == "registry"));

    /// <summary>Every month was approved with the old number of the year. October comes back to work, so the number may change again: at once.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task The_return_of_october_renews_the_number_of_the_year_when_every_month_was_approved(bool monthFormula, bool ofRow)
        => OnYearlyPageAsync(
            [.. Enumerable.Range(1, 12)],
            async (s, app, client, page) =>
            {
                var answer = await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 10)).ConfigureAwait(true);
                await ExpectNumberAsync(
                    s, app, client, page, ofRow ? s.ColumnCodes["PLAIN"] : "YF", ofRow ? TotalRow : s.RowKey, 10m, answer).ConfigureAwait(true);
            },
            beforeStart: s => ofRow
                ? OldNumbersOfTotalRowAsync(s, readsRegistry: false)
                : OldNumberOfOctoberAsync(s, monthFormula, readsRegistry: false));
}

public abstract partial class MonthMirrorTestsBase
{
    private protected const string TotalRow = "TOTAL";

    /// <summary>No job of the document waits or runs, and no job is still to be ordered for it or its project.</summary>
    /// <remarks>
    /// The jobs are those of <see cref="DocumentJobs.OpenAsync"/> and of the project, in one statement with the orders: between two statements an
    /// order becomes a job. The job of a project (after a move to another version) names no document and ends only when the jobs of its documents
    /// are queued: without it there is a moment when it seems that nothing runs, and the number is still the old one.
    /// </remarks>
    private protected static async Task<bool> NothingRunsAsync(Scenario s)
    {
        var id = s.Doc.DocumentId;
        const string end = "[,}]%"; // The number ends there: 12 is not 123.
        await using var db = s.Builder.CreateContext();
        return (await db.Database.SqlQuery<int>($"""
            SELECT (SELECT COUNT(*) FROM itg.JobProgress
                     WHERE (DocumentId = {id} OR JobId LIKE CONCAT('%doc', {id}, '-%') OR TargetKey LIKE CONCAT('%doc', {id}, '-%')
                            OR JobId LIKE CONCAT('%~project', {s.Doc.ProjectId}, '-%') OR TargetKey LIKE CONCAT('%~project', {s.Doc.ProjectId}, '-%'))
                       AND State IN ('Queued', 'Running'))
                 + (SELECT COUNT(*) FROM itg.RecalcOutbox
                     WHERE DispatchedAt IS NULL AND (PayloadJson LIKE CONCAT('%"DocumentId":', {id}, {end})
                                                     OR PayloadJson LIKE CONCAT('%"ProjectId":', {s.Doc.ProjectId}, {end}))) AS [Value]
            """).ToListAsync().ConfigureAwait(false)).Single() == 0;
    }

    /// <summary>Waits until <see cref="NothingRunsAsync"/>. ⛔ Fails if that never comes: "the number is still the old one" would prove nothing.</summary>
    private protected static async Task QuietAsync(Scenario s)
    {
        await UntilAsync(() => NothingRunsAsync(s), state: () => StateAsync(s)).ConfigureAwait(false);
    }

    /// <summary>October's input is 5 and the number of the year still that of 4. January holds 12, with a month formula as its result for 4.</summary>
    private protected static async Task OldNumberOfOctoberAsync(Scenario s, bool monthFormula, bool readsRegistry)
    {
        await AddYearFormulaAsync(s, "YF", readsRegistry, monthFormula, source: "M10").ConfigureAwait(false);
        await OldNumberOfTheYearAsync(s, Oct, "M10").ConfigureAwait(false);
        await PutAsync(s, Jan, s.RowKey, "M1", 12m).ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        if (monthFormula)
        {
            await AddFormulaOfJanuaryAsync(s, "M10").ConfigureAwait(false);
            var column = s.ColumnIds["M1"];
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.CellValue SET IsCalculated = 1 WHERE PeriodKey = {Jan} AND ColumnDefId = {column}").ConfigureAwait(false));
        }

        await MayRecalculateAsync(s).ConfigureAwait(false);
    }

    /// <summary>
    /// A formula of a row, as the template screen makes it: without a column, so it writes into every column of the row, the shared one too. October's
    /// input is 5 and its number of the row 10; the number of the year is still that of 4.
    /// </summary>
    private protected static async Task OldNumbersOfTotalRowAsync(Scenario s, bool readsRegistry)
    {
        static LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });

        await PutAsync(s, Oct, s.RowKey, "M10", 5m).ConfigureAwait(false);
        await using (var db = s.Builder.CreateContext())
        {
            // A formula may name a row only in a table where nobody adds rows; otherwise it gives #REF and cannot be published.
            var table = s.Doc.TableDefId;
            Assert.Equal(1, await db.TableDefs.Where(t => t.Id == table)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.RowMode, TableRowMode.Fixed)).ConfigureAwait(false));
            var registry = new RegistryDef(EcrCode.Create($"LR{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("Registry"), isTemporal: false);
            db.RegistryDefs.Add(registry);
            var total = new RowDef(s.Doc.TableDefId, RowKey.Create(TotalRow), 90, Name("Total"), RowKind.Item);
            db.RowDefs.Add(total);
            await db.SaveChangesAsync().ConfigureAwait(false);

            var factor = readsRegistry ? $" * IFERROR(REGCOUNT('{registry.Code}', 1 = 1) * 0 + 1, 1)" : string.Empty;
            var formula = new FormulaDef(
                s.Doc.TableDefId, FormulaScope.Row, $"[{s.RowKey}].[{s.ColumnCodes["M10"]}] * 2{factor}", ExpressionDialect.Template);
            formula.AssignRow(total.Id);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: 0, s.Doc.TableDefId, s.RowKey, s.ColumnIds["M10"], filterJson: null, periodOffset: null, sortOrder: 0));
            if (readsRegistry)
            {
                db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            Assert.Equal(3, await db.Database.ExecuteSqlAsync($"""
                INSERT INTO doc.TableRow (Id, PeriodKey, TableInstanceId, RowDefId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                SELECT NEXT VALUE FOR doc.TableRowSeq, r.PeriodKey, r.TableInstanceId, {total.Id}, {TotalRow}, 90, 0, 0, r.ModifiedAt
                  FROM doc.TableRow AS r
                  JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                 WHERE i.DocumentId = {s.Doc.DocumentId} AND r.RowKey = {s.RowKey}
                """).ConfigureAwait(false));
            var (shared, january, october) = (s.ColumnIds["PLAIN"], s.ColumnIds["M1"], s.ColumnIds["M10"]);

            // October's own number of the row is right already: a change of it would bring January's calculation by another way and hide the fault.
            Assert.Equal(3, await db.Database.ExecuteSqlAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId, IIF(r.PeriodKey = {Oct}, 10, 8), 1
                  FROM doc.TableRow AS r
                  JOIN cfg.ColumnDef AS c ON (r.PeriodKey = {Jan} AND c.Id IN ({shared}, {january})) OR (r.PeriodKey = {Oct} AND c.Id = {october})
                 WHERE r.RowDefId = {total.Id}
                """).ConfigureAwait(false));
        }

        await MayRecalculateAsync(s).ConfigureAwait(false);
    }

    private protected static async Task MayRecalculateAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var roleId = await db.RoleAssignments
            .Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName))
            .Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(roleId, "Calculation.Recalculate"));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
