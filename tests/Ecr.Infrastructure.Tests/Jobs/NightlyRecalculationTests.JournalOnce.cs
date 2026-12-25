using System.Data.Common;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Documents;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F27: the nightly pass asks what changed once for all documents of the project.</summary>
public sealed partial class NightlyRecalculationTests
{
    /// <summary>Two documents and six: the same number of questions about changes, and all are skipped.</summary>
    [Fact]
    public async Task Night_asks_what_changed_once_for_all_documents()
    {
        var arranged = await ArrangeAsync();
        var baseline = QuietSlot.AddDays(300);
        await CurrentRunsAsync(arranged, baseline);
        await AddDocumentsAsync(arranged, 1);
        var two = new CommandRecorder();
        Assert.Empty(await NightWithAsync(arranged, baseline.AddDays(1), two));

        await AddDocumentsAsync(arranged, 4);
        var six = new CommandRecorder();
        Assert.Empty(await NightWithAsync(arranged, baseline.AddDays(1), six));

        Assert.NotEmpty(two.Matching("ecr:nightly-"));
        Assert.Equal(two.Matching("ecr:nightly-").Count, six.Matching("ecr:nightly-").Count);
    }

    /// <summary>
    /// A cell is changed right after the pass has read the changes. This night does not see it; the document keeps its moment, so the next
    /// night does.
    /// </summary>
    [Fact]
    public async Task Change_written_while_the_pass_runs_is_found_the_next_night()
    {
        var arranged = await ArrangeAsync();
        var baseline = QuietSlot.AddDays(320);
        await CurrentRunsAsync(arranged, baseline);
        var night = baseline.AddDays(1);
        var written = 0;
        var during = new AfterTheAnswer(async () =>
        {
            await using var db = arranged.Builder.CreateContext();
            written += await CellChangeAsync(db, arranged.Document, January, CellChangeOrigins.UserEdit, night);
        });

        Assert.Empty(await NightWithAsync(arranged, night, during));
        Assert.Equal(1, written);

        var next = await NightlyAsync(arranged, night.AddDays(1));

        Assert.Equal(arranged.Document.DocumentId, Assert.Single(next.Children).DocumentId);
        Assert.Equal("cellEdits", Assert.Single(Reasons(next.Details)).Key);
    }

    /// <summary>
    /// The question for all documents fails: each is asked alone, so one deadlock does not recalculate the project. A document whose own
    /// question fails too is recalculated.
    /// </summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(int.MaxValue, 3)]
    public async Task Failed_question_is_asked_for_each_document_alone(int failures, int queued)
    {
        var arranged = await ArrangeAsync();
        var baseline = QuietSlot.AddDays(340);
        await CurrentRunsAsync(arranged, baseline);
        await AddDocumentsAsync(arranged, 2);
        var failing = new FailingQuestion(failures);

        var children = await NightWithAsync(arranged, baseline.AddDays(1), failing);

        Assert.Equal(4, failing.Asked);
        Assert.Equal(queued, children.Count);
    }

    /// <summary>
    /// The statement that is the same for all documents fails: it is not asked again for each of them (after a timeout every one would wait
    /// for the next timeout). Nothing is known, so all are recalculated.
    /// </summary>
    [Fact]
    public async Task Failed_shared_changes_are_not_asked_again_for_each_document()
    {
        var arranged = await ArrangeAsync();
        var baseline = QuietSlot.AddDays(360);
        await CurrentRunsAsync(arranged, baseline);
        await AddDocumentsAsync(arranged, 2);
        var failing = new FailingQuestion(int.MaxValue, SharedQuestion);

        var children = await NightWithAsync(arranged, baseline.AddDays(1), failing);

        Assert.Equal(1, failing.Asked);
        Assert.Equal(3, children.Count);
    }

    /// <summary>The question about the documents fails once: each is asked alone, with the shared changes that have been read already.</summary>
    [Fact]
    public async Task Documents_asked_alone_share_the_changes_that_were_read()
    {
        var arranged = await ArrangeAsync();
        var baseline = QuietSlot.AddDays(380);
        await CurrentRunsAsync(arranged, baseline);
        await AddDocumentsAsync(arranged, 2);
        var failing = new FailingQuestion(1);

        Assert.Empty(await NightWithAsync(arranged, baseline.AddDays(1), failing));

        Assert.Equal(4, failing.Asked);
        Assert.Equal(1, failing.SharedAsked);
    }

    private const string SharedQuestion = "ecr:nightly-changed-globals";

    /// <summary>Current runs of the whole project for both months: every document of it has something to compare with.</summary>
    private static async Task CurrentRunsAsync(Arranged arranged, DateTime at)
    {
        await using var db = arranged.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES ({arranged.Document.ProjectId}, {January.Value}, NULL, N'Current', {at}, {at}),
                   ({arranged.Document.ProjectId}, {February.Value}, NULL, N'Current', {at}, {at});
            """);
    }

    /// <summary>More documents of the project, each with the table of the first one in January.</summary>
    private async Task AddDocumentsAsync(Arranged arranged, int count)
    {
        var at = QuietSlot.AddYears(-40);
        await using var db = arranged.Builder.CreateContext();
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        for (var i = 0; i < count; i++)
        {
            var extra = new Document(arranged.Document.ProjectId, $"N27-{Guid.NewGuid():N}"[..20], 1, at);
            db.Documents.Add(extra);
            await db.SaveChangesAsync();
            var id = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(January, id, extra.Id, arranged.Document.TableDefId, at));
            await db.SaveChangesAsync();
        }
    }

    /// <summary>One night with an interceptor; the documents it queues.</summary>
    private async Task<IReadOnlyList<RecalculationRequest>> NightWithAsync(Arranged arranged, DateTime at, IInterceptor interceptor)
    {
        var scheduler = new RecordingScheduler();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(interceptor).Options);
        await Job(db, new RecordingRunner(), scheduler.Substitute, at).ExecuteAsync(
            new RecalculationRequest(
                arranged.Document.ProjectId, 0, PeriodKey: null, TriggeredByUserId: null, Year: Year, Nightly: true, NightlySkipUnchanged: true),
            new RecordingProgress($"IRecalculationJob-nightly-test-{Guid.NewGuid():N}"),
            CancellationToken.None);
        return [.. scheduler.Calls.Select(c => c.Request)];
    }

    /// <summary>Runs an action once, when the changes of the documents have been read.</summary>
    private sealed class AfterTheAnswer(Func<Task> action) : DbCommandInterceptor
    {
        private bool _done;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            var asks = command.CommandText.Contains("ecr:nightly-input-change", StringComparison.Ordinal)
                       || command.CommandText.Contains("ecr:nightly-changed-documents", StringComparison.Ordinal);
            if (asks && !_done)
            {
                _done = true;
                await action();
            }

            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>A question, normally the one about the documents, fails the first times.</summary>
    private sealed class FailingQuestion(int failures, string question = "ecr:nightly-changed-documents") : DbCommandInterceptor
    {
        public int Asked { get; private set; }

        public int SharedAsked { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(SharedQuestion, StringComparison.Ordinal))
            {
                SharedAsked++;
            }

            if (command.CommandText.Contains(question, StringComparison.Ordinal) && ++Asked <= failures)
            {
                throw new InvalidOperationException("The question fails.");
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
