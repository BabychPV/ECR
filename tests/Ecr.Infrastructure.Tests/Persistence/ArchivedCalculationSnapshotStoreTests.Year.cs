// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedCalculationSnapshotStoreTests.Year.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <content>F182: the year of the calculation results beside a snapshot and beside other documents.</content>
public sealed partial class ArchivedCalculationSnapshotStoreTests
{
    /// <summary>The first month is archived, the next one stays live.</summary>
    private const int MixedYear = 2048;

    private const int OtherDocuments = 1000;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F182")]
    public async Task A_month_with_a_snapshot_and_a_live_month_give_their_own_numbers_in_the_order_of_the_months()
    {
        const int archived = (MixedYear * 100) + 1;
        const int open = (MixedYear * 100) + 2;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, archived, open);
        var s = await ArrangeAsync(archived);
        var instance = await AddLiveMonthAsync(s, open, 8.5m);
        await ArchiveAsync(s.Doc.ProjectId, archived);
        try
        {
            // The live numbers of the archived month are others now; they must not be seen.
            await DriftLiveAsync(s);
            foreach (var slice in new[] { true, false })
            {
                var values = await YearOfAsync(s.Doc.DocumentId, MixedYear, [s.Doc.TableInstanceId, instance], aggregate: false, slice);
                Assert.Equal([(archived, 7.5m), (open, 8.5m)], values.Results.Select(r => (r.PeriodKey, r.Value)));
                Assert.Equal([archived, open], values.Runs.Select(r => r.PeriodKey));
                Assert.Equal([s.Doc.TableInstanceId, instance], values.Results.Select(r => r.TableInstanceId!.Value));
            }

            var summary = await YearOfAsync(s.Doc.DocumentId, MixedYear, [s.Doc.TableInstanceId, instance], aggregate: true, slice: false);
            Assert.Equal([(1, s.Doc.TableInstanceId), (2, instance)], summary.ResultMonths.Select(r => (r.Months, r.TableInstanceId)));
        }
        finally
        {
            await RestoreAsync(s.Doc.ProjectId, archived);
        }
    }

    /// <summary>The summary looks for the tables of its document, not for those of every document of the month.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F182")]
    public async Task The_summary_of_the_year_reads_as_much_beside_a_thousand_other_documents()
    {
        const int period = (MixedYear * 100) + 3;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var s = await ArrangeAsync(period);
        var alone = await TablesReadAsync();
        var first = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", OtherDocuments, CancellationToken.None);
        await ExecuteAsync($"""
            DECLARE @new TABLE (N int IDENTITY(0, 1), Id bigint NOT NULL);
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO @new (Id)
            SELECT d.ProjectId, CONCAT(d.BusinessKey, N'-', n.N), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP ({OtherDocuments}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns) AS n
             WHERE d.Id = {s.Doc.DocumentId};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {period}, {first} + N, Id, {s.Doc.TableDefId}, '2026-01-01', '2026-01-01' FROM @new;
            """);

        var beside = await TablesReadAsync();

        Assert.True(alone > 0, "no page of doc.TableInstance was counted");
        Assert.True(beside <= alone + 4, $"doc.TableInstance: {alone} pages alone, {beside} beside {OtherDocuments} documents");

        async Task<long> TablesReadAsync()
        {
            var recorder = new YearCommands();
            var facts = await YearOfAsync(s.Doc.DocumentId, MixedYear, [s.Doc.TableInstanceId], aggregate: true, slice: false, recorder);
            Assert.Single(facts.ResultMonths);
            var read = Assert.Single(await recorder.ReplayAsync(sql.ConnectionString, "AS i "));
            return InstancePages().Matches(read.Messages).Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        }
    }

    /// <summary>A live month of the document of <paramref name="s"/>: a table, a current run and one number of the same output.</summary>
    private async Task<long> AddLiveMonthAsync(Scenario s, int period, decimal value)
    {
        var instance = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        await ExecuteAsync($"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            VALUES ({period}, {instance}, {s.Doc.DocumentId}, {s.Doc.TableDefId}, '2026-01-01', '2026-01-01');
            """);
        await using var db = sql.CreateContext();
        var run = new CalculationRun(s.Doc.ProjectId, period, triggeredByUserId: null, Now, s.Doc.DocumentId);
        run.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {s.VersionId}, {period}, {s.Doc.DocumentId},
                    {s.RowKey}, {"OUT_A"}, CAST({value} AS decimal(34,16)), {s.UnitId}, {instance})
            """);
        return instance;
    }

    private Task<CalculationYearFacts> YearOfAsync(
        long documentId, int year, IReadOnlyList<long> instances, bool aggregate, bool slice, YearCommands? recorder = null)
        => YearCommands.ReadAsync(sql.ConnectionString, documentId, year, instances, aggregate, slice, recorder);

    [GeneratedRegex(@"Table 'TableInstance'\. Scan count \d+, logical reads (\d+)")]
    private static partial Regex InstancePages();
}
