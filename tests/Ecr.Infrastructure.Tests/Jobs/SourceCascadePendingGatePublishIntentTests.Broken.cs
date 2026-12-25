using System.Data.Common;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>One broken publish holds only its own documents, and the plan of a publish costs only the rows of the asked document.</summary>
public sealed partial class SourceCascadePendingGatePublishIntentTests
{
    /// <summary>
    /// The gate reads the publishes of all documents. One with an unreadable payload holds what its version recalculates; one whose key
    /// is broken too holds nobody, and the log has one line about it however often somebody asks.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Unreadable_publish_holds_only_its_own_documents()
    {
        var bound = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March);
        var other = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March);
        await AddRunAsync(bound);
        await AddRunAsync(other);
        await InsertAsync((await PublishedAsync(new DateOnly(Year, 1, 1), bound)) with { PayloadJson = "{ not json" }, Intent.Waiting);
        await InsertAsync(new RecalcIntent(RecalcIntents.MethodologyPublished, "broken", "null"), Intent.Waiting);
        var log = new CountingLogger();
        var problems = new PublishPlanProblems(log);

        for (var i = 0; i < 3; i++)
        {
            await using var db = Context(sql.ConnectionString);
            var gate = new SourceCascadePendingGate(db, problems: problems);
            Assert.Equal(CascadePendingReason.None, await gate.GetPendingReasonAsync(other.DocumentId, March, CancellationToken.None));
            Assert.Equal(CascadePendingReason.PublishedMethodology, await gate.GetPendingReasonAsync(bound.DocumentId, March, CancellationToken.None));
        }

        Assert.Equal(1, log.Lines);
    }

    /// <summary>The plan of a publish cannot be made: it holds the documents bound to its methodology and nobody else.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Publish_whose_plan_fails_holds_the_bound_documents_only()
    {
        var bound = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March);
        var other = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March);
        await AddRunAsync(bound);
        await AddRunAsync(other);
        await InsertAsync(await PublishedAsync(new DateOnly(Year, 1, 1), bound), Intent.Waiting);
        var log = new CountingLogger();
        var problems = new PublishPlanProblems(log);
        async Task<CascadePendingReason> ReasonAsync(TestDocument document, int period)
        {
            await using var db = Context(sql.ConnectionString, new PlanFails());
            return await new SourceCascadePendingGate(db, problems: problems).GetPendingReasonAsync(document.DocumentId, period, CancellationToken.None);
        }

        Assert.Equal(CascadePendingReason.PublishedMethodology, await ReasonAsync(bound, March));
        Assert.Equal(CascadePendingReason.None, await ReasonAsync(bound, 202703));
        Assert.Equal(CascadePendingReason.None, await ReasonAsync(other, March));
        Assert.Equal(1, log.Lines);
    }

    /// <summary>
    /// The plan which the gate makes for a publish that is not divided yet reads only the rows of the asked document, whatever is bound to
    /// the methodology and however many publishes wait.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-P")]
    public async Task Undivided_publish_does_not_read_the_documents_of_others()
    {
        var asked = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March);
        var unbound = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March);
        await AddRunAsync(asked);
        await InsertAsync(await PublishedAsync(new DateOnly(Year, 1, 1), asked), Intent.Waiting);
        async Task<(int Commands, int Pages, long Cpu)> CostAsync(TestDocument document, CascadePendingReason expected)
        {
            var recorder = new Recorder();
            await using (var db = Context(sql.ConnectionString, recorder))
            {
                Assert.Equal(expected, await new SourceCascadePendingGate(db).GetPendingReasonAsync(document.DocumentId, March, CancellationToken.None));
            }

            var (pages, cpu) = (0, 0L);
            foreach (var command in recorder.Commands)
            {
                _ = await AllReadsAsync(command);
                var (p, c) = await AllReadsAsync(command);
                (pages, cpu) = (pages + p, cpu + c);
            }

            return (recorder.Commands.Count, pages, cpu);
        }

        await AddOtherMonthsAsync(asked);
        var alone = await CostAsync(asked, CascadePendingReason.PublishedMethodology);
        await CrowdAsync(asked, documents: 1000);
        var crowded = await CostAsync(asked, CascadePendingReason.PublishedMethodology);
        for (var i = 0; i < 5; i++)
        {
            await InsertAsync(await PublishedAsync(new DateOnly(Year, 1, 1), asked), Intent.Waiting);
        }

        var six = await CostAsync(unbound, CascadePendingReason.None);
        var text = $"1 publish, alone {alone}; 1000 documents x 12 months more {crowded}; 6 publishes, a document of none of them {six}";
        output.WriteLine(text);
        Assert.True(crowded.Commands == alone.Commands, text);
        Assert.True(crowded.Pages <= alone.Pages + 40, text);
        Assert.True(six.Commands <= alone.Commands + 10 && six.Pages <= alone.Pages * 6, text);
    }

    private async Task AddOtherMonthsAsync(TestDocument document)
    {
        await using var db = Context(sql.ConnectionString);
        db.Periods.AddRange(Enumerable.Range(1, 12).Where(n => n != 3).Select(n => new Period(
            document.ProjectId, new PeriodKey((Year * 100) + n), (byte)n, new DateOnly(Year, n, 1),
            new DateOnly(Year, n, DateTime.DaysInMonth(Year, n)))));
        await db.SaveChangesAsync();
    }

    /// <summary>More documents in the project of the document, with instances of its table and results in every month.</summary>
    private async Task CrowdAsync(TestDocument like, int documents)
    {
        await using var db = Context(sql.ConnectionString);
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @new TABLE (Id bigint);
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO @new
            SELECT d.ProjectId, CONCAT(d.BusinessKey, N'_', n.N), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d CROSS JOIN (SELECT TOP ({documents}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_objects) AS n
             WHERE d.Id = {like.DocumentId};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT p.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, {like.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME()
              FROM @new AS d CROSS JOIN doc.Period AS p WHERE p.ProjectId = {like.ProjectId};
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, StartedAt, FinishedAt, Status)
            SELECT {like.ProjectId}, p.PeriodKey, d.Id, SYSUTCDATETIME(), SYSUTCDATETIME(), 'Current'
              FROM @new AS d CROSS JOIN doc.Period AS p WHERE p.ProjectId = {like.ProjectId};
            UPDATE STATISTICS doc.TableInstance;
            UPDATE STATISTICS calc.CalculationRun;
            """);
    }

    /// <summary>Sends a recorded command again and returns all pages it read and its CPU time.</summary>
    private async Task<(int Pages, long Cpu)> AllReadsAsync(Recorded recorded)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SET STATISTICS IO ON; SET STATISTICS TIME ON;\n{recorded.Text};\nSET STATISTICS TIME OFF; SET STATISTICS IO OFF;";
        foreach (var (name, type, size, value) in recorded.Parameters)
        {
            command.Parameters.Add(name, type, size).Value = value;
        }

        await command.ExecuteNonQueryAsync();
        var text = string.Join('\n', messages);
        return (
            LogicalReads().Matches(text).Sum(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)),
            CpuTime().Matches(text).Sum(m => long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@", logical reads (\d+)", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial System.Text.RegularExpressions.Regex LogicalReads();

    [System.Text.RegularExpressions.GeneratedRegex(@"CPU time = (\d+) ms", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial System.Text.RegularExpressions.Regex CpuTime();

    private sealed class CountingLogger : ILogger<PublishPlanProblems>
    {
        public int Lines { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines++;
    }

    /// <summary>The planner breaks on its own data: not a failure of the database. The statement of the gate itself reads the runs too.</summary>
    private sealed class PlanFails : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            => command.CommandText.Contains("CalculationRun", StringComparison.Ordinal)
               && !command.CommandText.Contains("itg.RecalcOutbox", StringComparison.Ordinal)
                ? throw new InvalidOperationException("synthetic: the plan cannot be made")
                : ValueTask.FromResult(result);
    }
}
