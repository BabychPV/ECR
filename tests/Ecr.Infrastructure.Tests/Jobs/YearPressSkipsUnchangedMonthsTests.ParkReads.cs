// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.ParkReads.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// PR5 park fix, AC-P (review L 21.12): the re-read of the source states after a park costs a fixed amount, whatever the number of
/// sources: exactly ONE more source-state read per park (one <c>DocumentSourceIssues.SourceStatesJsonAsync</c> call), and that
/// read issues the same number of SQL commands for 1 and for 10 source documents.
/// </summary>
/// <remarks>
/// MUTATION (21.12, card): the re-read after <c>ParkCoveredAsync</c> taken out — this test stays green (the next step re-reads
/// anyway: the park bumped the foreign generation, so the count is 2 either way); the behaviour is pinned by
/// <c>Місяць_що_запаркував_авто_задачу_записує_новий_стан_джерела(600000)</c>, red (next press recalculates [202601, 202603]).
/// This test pins the COST: 2 reads per press with one park, 22 SQL commands per read, for 1 and for 10 sources.
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    private static readonly AsyncLocal<bool> CountingSourceStates = new();

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public async Task Паркування_додає_рівно_одне_читання_стану_джерел_зі_сталою_кількістю_SQL(int sourceCount)
    {
        var (builder, document, sources) = await SeenSourceAsync(sourceCount);
        var source = sources[0];
        var pressAt = SeenSource.AddMinutes(5);
        string? autoJob = null;
        _runnerFactory = at => new AfterRunRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            async period =>
            {
                if (period != 202602 || autoJob is not null)
                {
                    return;
                }

                await TouchRowAsync(source);
                await CellChangeAsync(source, 202603, source.MonthColumnDefIds[2], CellChangeOrigins.UserEdit, pressAt);
                await using var host = NewHost();
                autoJob = await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                    CalculationTrigger.AutoTargetOf(document.DocumentId, new PeriodKey(202603)),
                    new { document.DocumentId, PeriodKey = 202603 },
                    CancellationToken.None);
            });
        _stepBudget = 600_000;

        var press = await PressAsync(builder, document, screen: 202601, pressAt, full: true);
        _runnerFactory = null;

        Assert.NotNull(autoJob);
        Assert.Equal(Months, press.Steps);

        // One read for the press (shared by its in-place steps) + one after the park.
        Assert.Equal(2, _lastJob!.SourceStateReads);
        Assert.Equal(SourceStateReadCommands, await SourceStateReadCommandsAsync(document.DocumentId));
    }

    /// <summary>SQL commands of one source-state re-read (measured 21.12: 22 for 1 and for 10 sources; test graph without a revision window, i.e. the upper bound).</summary>
    private const int SourceStateReadCommands = 22;

    /// <summary>SQL commands of a repeated <c>SourceStatesJsonAsync</c> call (the park re-read) of the document for 2026.</summary>
    private async Task<int> SourceStateReadCommandsAsync(long documentId)
    {
        var commands = 0;
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ =>
        {
            if (!CountingSourceStates.Value)
            {
                return false;
            }

            Interlocked.Increment(ref commands);
            return true;
        });

        // The re-read after a park is the job's SECOND read: same context, same dependency-graph provider (already built).
        await using var db = Sql.CreateContext();
        var issues = new DocumentSourceIssues(db, SourceDependencyWorld.Graph(db, _graphMemory));
        await issues.SourceStatesJsonAsync(documentId, [2026], CancellationToken.None);
        CountingSourceStates.Value = true;
        try
        {
            await issues.SourceStatesJsonAsync(documentId, [2026], CancellationToken.None);
        }
        finally
        {
            CountingSourceStates.Value = false;
        }

        counter.AssertObserved();
        return commands;
    }
}
