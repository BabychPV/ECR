using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-self-heal: the pages the gate reads while a large publish waits. It runs on every submit and approve, so it must find
/// the parts of its documents by their key and never read the parts of all the others.
/// </summary>
public sealed partial class SourceCascadePendingGateUpstreamTests
{
    private const int Parts = 3_000;

    /// <param name="enlists">Whether the queue commits with the caller: if not, the claimed intents are read too.</param>
    /// <param name="ceiling">Most pages the parts of other documents may add for one question.</param>
    [Theory]
    [InlineData(true, 40)]
    [InlineData(false, 120)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-P")]
    public async Task Parts_of_other_documents_cost_a_few_pages(bool enlists, int ceiling)
    {
        var w = await ArrangeAsync();
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connection).Options);
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnlistsInCallerTransaction.Returns(enlists);
        var own = RecalcIntents.ForMethodologyDocument(new PublishRecalculationPart(w.Source.DocumentId, w.Year, [w.Source.PeriodKey.Value]));
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
                VALUES ({own.Kind}, {own.DedupKey}, {own.PayloadJson}, SYSUTCDATETIME(), '2099-01-01', 1)
                """);
            var few = await PagesAsync();
            await db.Database.ExecuteSqlAsync($$"""
                INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
                SELECT TOP ({{Parts}}) {{own.Kind}}, CONCAT(N'doc', 900000000 + n.i, N':fill'),
                       CONCAT(N'{"documentId":', 900000000 + n.i, N',"year":', CAST({{w.Year}} AS int), N',"periodKeys":[]}'), SYSUTCDATETIME(), '2099-01-01', 1
                  FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                          FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                 ORDER BY n.i;
                UPDATE STATISTICS itg.RecalcOutbox WITH FULLSCAN;
                """);
            var many = await PagesAsync();

            Assert.True(
                many.Source - few.Source <= ceiling && many.Consumer - few.Consumer <= ceiling,
                $"Pages with {Parts} more parts: source {few.Source} -> {many.Source}, consumer {few.Consumer} -> {many.Consumer}.");
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM itg.RecalcOutbox WHERE Kind = {own.Kind} AND (DedupKey LIKE N'%:fill' OR DedupKey = {own.DedupKey});
                UPDATE STATISTICS itg.RecalcOutbox WITH FULLSCAN;
                """);
        }

        async Task<(long Source, long Consumer)> PagesAsync()
        {
            await AskAsync(w.Source);
            await AskAsync(w.Consumer);
            var start = await ReadAsync();
            await AskAsync(w.Source);
            var source = await ReadAsync();
            await AskAsync(w.Consumer);
            return (source - start, await ReadAsync() - source);
        }

        async Task AskAsync(TestDocument document)
        {
            var graph = Substitute.For<IDependencyGraphProvider>();
            graph.GetAsync(Arg.Any<CancellationToken>()).Returns(new DependencyGraphSnapshot(
                "pages", [], [],
                [new TemplateDependency(w.SourceTemplateId, w.ConsumerTemplateId, new PeriodScope(PeriodScopeKind.Year, 0), true, false)],
                [], [], []));
            var gate = new SourceCascadePendingGate(db, gateCache: null, graph, jobs: jobs)
            {
                AutoBindingsProbe = _ => Task.FromResult<IReadOnlyCollection<int>>([w.EdgeKey]),
                ChosenSourcesProbe = (_, _) => Task.FromResult<IReadOnlyDictionary<(int Binding, int Year), long>>(
                    new Dictionary<(int Binding, int Year), long> { [(w.EdgeKey, w.Year)] = w.Source.DocumentId }),
            };
            Assert.Equal(
                CascadePendingReason.NotQueued,
                await gate.GetPendingReasonAsync(document.DocumentId, document.PeriodKey.Value, CancellationToken.None));
        }

        async Task<long> ReadAsync()
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
            return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }
    }
}
