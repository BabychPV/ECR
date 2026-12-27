// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.MoveInAJob.cs
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F201: a job asks once on which versions the year of the document stands, and a move is made while it works.</summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>
    /// The job has January and February to pass on and holds the lock of the document. Between them March moves to a version where a formula reads
    /// February. The job takes the year for one version still and finds no reader; the recalculation that the move asks for waits for the lock, and
    /// then March has the number of today.
    /// </summary>
    /// <remarks>Mutation: a move that asks for no recalculation - March stays empty.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F201")]
    public async Task A_move_between_two_months_of_a_job_leaves_no_reader_without_its_number()
    {
        const int january = 209901;
        const int february = 209902;
        const int march = 209903;
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            Target = Target.AddsFormulaColumn,
            OpenPeriods = [january, february, march, 209904],
            Migrate = false,
            BeforeMigrateAsync = ReadFebruaryInMarchAsync,
        }).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var changed = new[] { (w.S.Doc.TableDefId, w.S.Doc.ColumnDefIds[1]) };

        await using (var scope = w.App.Services.CreateAsyncScope())
        {
            var fanOut = scope.ServiceProvider.GetRequiredService<CrossPeriodFanOut>();
            using var ofJob = scope.ServiceProvider.GetRequiredService<RecalculationService>().NewSharedLoad();
            var held = await RecalculationDocumentLock
                .AcquireAsync(db, w.DocumentId, TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(true);
            Assert.NotNull(held);
            await using (held.ConfigureAwait(true))
            {
                Assert.Empty(await ReadersAsync(january, ofJob).ConfigureAwait(true));

                await MigrateFromMonthAsync(w).ConfigureAwait(true);

                Assert.Empty(await ReadersAsync(february, ofJob).ConfigureAwait(true));
                Assert.Null(await MarchAsync().ConfigureAwait(true));
            }

            // The next job sees the move.
            using var ofNextJob = scope.ServiceProvider.GetRequiredService<RecalculationService>().NewSharedLoad();
            Assert.Equal([march], await ReadersAsync(february, ofNextJob).ConfigureAwait(true));

            async Task<List<int>> ReadersAsync(int month, RecalculationSharedLoad shared)
                =>
                [
                    .. (await fanOut.FindReadersAsync(
                            w.DocumentId, new PeriodKey(month), changed, onlyEarlierReaders: false, hops: 1, CancellationToken.None, shared: shared)
                        .ConfigureAwait(false)).Select(r => r.Reader.Value),
                ];
        }

        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (await MarchAsync().ConfigureAwait(true) is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(250).ConfigureAwait(true);
        }

        Assert.True(
            await MarchAsync().ConfigureAwait(true) == february % 1000,
            $"March: {await MarchAsync().ConfigureAwait(true)}\n{await DumpJobsAsync().ConfigureAwait(true)}{w.App.ErrorsText}");

        async Task<decimal?> MarchAsync()
        {
            var (row, column) = (w.Instances[march].RowIds[0], w.S.TargetColumns["C4"]);
            return await db.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == march && c.TableRowId == row && c.ColumnDefId == column)
                .Select(c => c.ValueNumeric)
                .SingleOrDefaultAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The formula of the target version takes the number of the month before.</summary>
    private async Task ReadFebruaryInMarchAsync(FromMonthWorld w)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await SetStatusAsync(TemplateVersionStatus.Draft).ConfigureAwait(false);
        var (table, number, result) = (w.S.TargetTableDefId, w.S.TargetColumns["C2"], w.S.TargetColumns["C4"]);
        await db.FormulaDefs.Where(f => f.TableDefId == table).ExecuteDeleteAsync().ConfigureAwait(false);
        var formula = new FormulaDef(table, FormulaScope.Column, $"[Period:-1].[C2_{w.S.Tag}]", ExpressionDialect.Template);
        formula.AssignColumn(result);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 3, table, rowKey: null, number, filterJson: null, periodOffset: -1, sortOrder: 0));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await SetStatusAsync(TemplateVersionStatus.Published).ConfigureAwait(false);

        Task<int> SetStatusAsync(TemplateVersionStatus status)
            => db.TemplateVersions.Where(v => v.Id == w.TargetVersionId).ExecuteUpdateAsync(u => u.SetProperty(v => v.Status, status));
    }
}
