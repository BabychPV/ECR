// tests/Ecr.Api.Tests/ApprovedMarkForecastTests.Owed.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ecr.Api.Tests.DocumentVersionMigrationTests;

namespace Ecr.Api.Tests;

public sealed partial class ApprovedMarkForecastTests
{
    /// <summary>What a calculation that is still owed will write is not in the list, so the check says that there is one.</summary>
    [Theory]
    [InlineData("nothing", false)]
    [InlineData("job of the document", true)]
    [InlineData("job of the project", true)]
    [InlineData("formulas not worked out", true)]
    [InlineData("typed, never calculated", true)]
    [InlineData("typed, calculated", false)]
    [InlineData("typed, no methodology", false)]
    [InlineData("typed, month closed", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F268")]
    public async Task The_check_says_that_a_calculation_is_still_owed(string state, bool said)
    {
        using var w = await _move.ArrangeFromMonthAsync(new FromMonthOptions
        {
            Migrate = false,
            OpenPeriods = [March, April],
            BeforeMigrateAsync = async world =>
            {
                await AddCalculationAsync(world, otherFormula: true, mainApproved: 0, readerApproved: April).ConfigureAwait(false);
                await OweAsync(world, state).ConfigureAwait(false);
            },
        }).ConfigureAwait(true);

        try
        {
            var report = await CheckAsync(w).ConfigureAwait(true);

            var codes = report.TryGetProperty("warnings", out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array
                ? list.EnumerateArray().Select(x => x.GetProperty("code").GetString()).ToList()
                : [];
            Assert.True(said == codes.Contains("calculationOwed"), $"{state}: {string.Join(", ", codes)}");
        }
        finally
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.JobProgresses.Where(j => j.CorrelationId == JobMark(w)).ExecuteDeleteAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Every document has input that no run has covered, in a closed month: each comes back from the database and none is owed, so all months are asked for.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F268")]
    public async Task The_commands_for_an_owed_calculation_do_not_grow_with_the_documents()
    {
        using var w = await _move.ArrangeFromMonthAsync(new FromMonthOptions
        {
            Migrate = false,
            OpenPeriods = [March, April],
            BeforeMigrateAsync = async world =>
            {
                await AddCalculationAsync(world, otherFormula: true, mainApproved: 0, readerApproved: April).ConfigureAwait(false);
                await OweAsync(world, "typed, never calculated").ConfigureAwait(false);
            },
        }).ConfigureAwait(true);

        var one = await CommandsAsync(w, [w.DocumentId]).ConfigureAwait(true);

        List<long> documents = [w.DocumentId];
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var template = await db.Documents.Where(d => d.Id == w.DocumentId).Select(d => d.TemplateId).SingleAsync().ConfigureAwait(true);
            var more = Enumerable.Range(1, 9)
                .Select(n => new Document(w.S.Doc.ProjectId, $"OWED-{w.DocumentId}-{n}", w.S.UserId, DateTime.UtcNow, template)).ToList();
            db.Documents.AddRange(more);
            await db.SaveChangesAsync().ConfigureAwait(true);
            foreach (var document in more)
            {
                await AddInputAsync(db, w, document.Id, "UserEdit").ConfigureAwait(true);
                documents.Add(document.Id);
            }
        }

        var ten = await CommandsAsync(w, documents).ConfigureAwait(true);
        Assert.True(one.Total == ten.Total, $"1 document:\n{one.Format()}\n10 documents:\n{ten.Format()}");

        // The jobs with the months never calculated, and the months out of date, all four at once: nothing ended the search early.
        Assert.Equal(2, ten.Total);
    }

    private async Task<CommandTallySnapshot> CommandsAsync(FromMonthWorld w, IReadOnlyCollection<long> documents)
    {
        var counter = new DbCommandCounter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        await using var scope = w.App.Services.CreateAsyncScope();
        var forecast = new ApprovedMarkForecast(
            db, scope.ServiceProvider.GetRequiredService<IDependencyGraphProvider>(), scope.ServiceProvider.GetRequiredService<IMetadataCache>());
        var move = new ApprovedMarkQuestion(
            w.S.Doc.ProjectId, w.SourceVersionId, w.TargetVersionId, [209901, 209902, March, April], March,
            [.. documents.Select(d => new CalculationTarget(d, new PeriodKey(March)))], [], new Dictionary<int, int>(), new Dictionary<int, int>())
        {
            Documents = documents,
        };

        Assert.False(await forecast.CalculationOwedAsync(move, CancellationToken.None).ConfigureAwait(false));
        var seen = counter.Tally.Snapshot();

        // The same without the closed month: the input of each document is seen.
        Assert.True(await forecast.CalculationOwedAsync(move with { Closed = [] }, CancellationToken.None).ConfigureAwait(false));
        return seen;
    }

    private static string JobMark(FromMonthWorld w) => $"owed-{w.DocumentId}";

    private async Task OweAsync(FromMonthWorld w, string state)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var now = DateTime.UtcNow;
        if (state.StartsWith("job", StringComparison.Ordinal))
        {
            // Not before 2099: no worker of the test takes it.
            var target = $"IRecalculationJob~project{w.S.Doc.ProjectId}-owed";
            var ofProject = state.EndsWith("project", StringComparison.Ordinal);
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO itg.JobProgress
                     (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, DocumentId, Lane, AvailableAt, TargetKey, CorrelationId)
                 VALUES ({JobMark(w)}, {JobListKinds.RecalculationJobCode}, 'Queued', 0, {now}, {now}, {now}, {now},
                         {(ofProject ? null : (long?)w.DocumentId)}, 'default', '2099-01-01', {(ofProject ? target : null)}, {JobMark(w)})
                 """).ConfigureAwait(false);
            return;
        }

        if (state == "nothing")
        {
            return;
        }

        if (state.StartsWith("typed", StringComparison.Ordinal) && !state.EndsWith("no methodology", StringComparison.Ordinal))
        {
            var methodology = new Methodology(
                EcrCode.Create($"OWED_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Owed" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.CalculationBindings.Add(new CalculationBinding(w.S.Doc.TableDefId, w.S.Doc.ColumnDefIds[1], methodology.Id, "TONS", "{}"));

            // The months from the move on may have the target version already.
            db.CalculationBindings.Add(new CalculationBinding(w.S.TargetTableDefId, w.S.TargetColumns["C2"], methodology.Id, "TONS", "{}"));
        }

        if (state.EndsWith("closed", StringComparison.Ordinal))
        {
            var month = await db.Periods.SingleAsync(p => p.ProjectId == w.S.Doc.ProjectId && p.PeriodKeyValue == March).ConfigureAwait(false);
            month.AdvanceTo(PeriodState.Closed, now);
        }

        if (state.EndsWith(", calculated", StringComparison.Ordinal))
        {
            var run = new CalculationRun(w.S.Doc.ProjectId, March, triggeredByUserId: null, now.AddMinutes(1), w.DocumentId);
            run.Complete("Succeeded", now.AddMinutes(2), "{}", errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        var origin = state.StartsWith("typed", StringComparison.Ordinal) ? "UserEdit" : CellChangeOrigins.FormulasNotWorkedOut;
        await AddInputAsync(db, w, w.DocumentId, origin).ConfigureAwait(false);
    }

    private static Task<int> AddInputAsync(EcrDbContext db, FromMonthWorld w, long documentId, string origin)
        => db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.RowChange
                 (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
             VALUES ({DateTime.UtcNow}, {documentId}, {March}, 0, {w.S.Doc.TableDefId}, 0, N'', 1, {w.S.UserId}, {origin})
             """);
}
