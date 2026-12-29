// tests/Ecr.Infrastructure.Tests/Jobs/SourceImpactCascadeParityTests.Gate.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// A22: the approved March of the source is changed on its open page of January. Until the source's own recalculation has passed the number on, the reader
/// holds the old one, and its March must not be submitted or approved.
/// </summary>
public sealed partial class SourceImpactCascadeParityTests
{
    /// <remarks>The source read in any state is the control: the same page, the same edit and the same waiting job.</remarks>
    [Theory]
    [InlineData(DocumentSourceState.Any)]
    [InlineData(DocumentSourceState.ApprovedOnly)]
    [Trait("Requirement", "A22")]
    public async Task The_reader_waits_for_the_approved_March_changed_on_the_page_of_January(DocumentSourceState state)
    {
        var (source, consumer, _, _) = await JanuaryPageWithMarchAsync(state);
        await new SourceDependencyWorld(Sql).SetSheetAsync(source, 3, DocumentStatus.Approved);
        Assert.Equal(CascadePendingReason.None, await HeldAsync(consumer));

        await using (var host = NewHost())
        {
            var jobs = Scheduler(host);
            await new SourceDocumentChangeHook(host.Db, jobs, Trigger(host.Db, jobs)).OnCellsEditedAsync(
                new ChangedPeriodsDictionary
                {
                    [source.DocumentId] = [YearKey],
                    ChangedColumns = new Dictionary<int, IReadOnlySet<int>> { [YearKey] = new HashSet<int> { source.MonthColumnDefIds[2] } },
                },
                CancellationToken.None);
        }

        Assert.Single(await RowsAsync($"{nameof(IRecalculationJob)}~doc{source.DocumentId}-"));
        Assert.Equal(CascadePendingReason.SourceCascade, await HeldAsync(consumer));

        // The same waiting job, but the only approved month is the one of its own page: no number of another approved month can change.
        await using (var db = Sql.CreateContext())
        {
            await db.ApprovalStates.Where(s => s.DocumentId == source.DocumentId).ExecuteDeleteAsync();
        }

        await new SourceDependencyWorld(Sql).SetSheetAsync(source, 1, DocumentStatus.Approved);
        Assert.Equal(state == DocumentSourceState.Any ? CascadePendingReason.SourceCascade : CascadePendingReason.None, await HeldAsync(consumer));
    }

    private async Task<CascadePendingReason> HeldAsync(TestDocument reader)
    {
        await using var db = Sql.CreateContext();
        return await new SourceCascadePendingGate(db, new SourceBindingGateCache(), SourceDependencyWorld.Graph(db))
            .GetPendingReasonAsync(reader.DocumentId, SourceDependencyWorld.Period(3), CancellationToken.None);
    }
}
