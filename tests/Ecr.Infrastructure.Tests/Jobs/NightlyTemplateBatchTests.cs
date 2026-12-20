// tests/Ecr.Infrastructure.Tests/Jobs/NightlyTemplateBatchTests.cs
using System.Collections.Concurrent;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Nightly schedule over template batches (integ-recalc-template-batch): documents with the same template versions in the
/// year go to the queue as ONE <see cref="ITemplateBatchRecalculationJob"/> per template; a document alone in its group keeps
/// its own per-document nightly job.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class NightlyTemplateBatchTests(SqlServerFixture sql)
{
    private const int Year = 2026;

    private static readonly PeriodKey January = new(202601);

    private static readonly PeriodKey February = new(202602);

    [Fact]
    public async Task Documents_of_one_template_go_as_one_batch_per_template_and_a_lone_document_as_its_own_job()
    {
        // Template A: three documents; template B (AC-U, another template): two; template C: one.
        var a = await BuildAsync();
        var a2 = await SiblingAsync(a, a.ProjectId);
        var a3 = await SiblingAsync(a, a.ProjectId);
        var b = await MovedAsync(a.ProjectId);
        var b2 = await SiblingAsync(b, a.ProjectId);
        var c = await MovedAsync(a.ProjectId);

        var batches = new ConcurrentQueue<(string Target, TemplateBatchRecalculationRequest Request, int? CreatedBy)>();
        var singles = new ConcurrentQueue<(string Target, RecalculationRequest Request, int? CreatedBy)>();
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        scheduler.EnqueueCoalescedAsync<ITemplateBatchRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(ci =>
            {
                batches.Enqueue((ci.ArgAt<string>(0), Assert.IsType<TemplateBatchRecalculationRequest>(ci.ArgAt<object?>(1)), ci.ArgAt<int?>(3)));
                return Task.FromResult("batch");
            });
        scheduler.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(ci =>
            {
                singles.Enqueue((ci.ArgAt<string>(0), Assert.IsType<RecalculationRequest>(ci.ArgAt<object?>(1)), ci.ArgAt<int?>(3)));
                return Task.FromResult("doc");
            });

        var parent = $"IRecalculationJob-nightly-test-{Guid.NewGuid():N}";
        await using (var db = sql.CreateContext())
        {
            var job = NightlyJobParts.Job(db, Substitute.For<ICalculationRunner>(), scheduler, new DateTime(2026, 3, 10, 0, 30, 0, DateTimeKind.Utc));
            await job.ExecuteAsync(
                new RecalculationRequest(a.ProjectId, 0, PeriodKey: null, TriggeredByUserId: null, Year: Year, Nightly: true),
                new IdentifiedProgress(parent),
                CancellationToken.None);
        }

        Assert.Equal(
            [(a.TemplateVersionId, new[] { a.DocumentId, a2, a3 }), (b.TemplateVersionId, new[] { b.DocumentId, b2 })],
            batches.Select(x => (x.Request.TemplateVersionId, x.Request.DocumentIds.ToArray())).OrderBy(x => x.Item2[0]));
        Assert.All(batches, x =>
        {
            Assert.Equal(TemplateBatchPlan.TargetOf(x.Request), x.Target);
            Assert.Null(x.CreatedBy);
            Assert.True(x.Request.Split);
            Assert.Equal(Year, x.Request.Year);
            Assert.Equal(a.ProjectId, x.Request.ProjectId);
            Assert.Equal(TemplateBatchModes.Nightly, x.Request.Mode);
            Assert.Equal(parent, x.Request.FanOutParentJobId);
            Assert.Equal(parent, x.Request.Template.FanOutParentJobId);
            Assert.Equal(0, x.Request.Template.DocumentId);
            Assert.True(x.Request.Template.Nightly);
            Assert.Null(x.Request.Template.TriggeredByUserId);
        });

        var single = Assert.Single(singles);
        Assert.Equal(c.DocumentId, single.Request.DocumentId);
        Assert.Equal(RecalculationJob.NightlyTargetOf(c.DocumentId, Year), single.Target);
        Assert.Equal(parent, single.Request.FanOutParentJobId);
        Assert.Null(single.CreatedBy);
    }

    private async Task<TestDocument> BuildAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: January.Value);
        await builder.AddPeriodInstanceAsync(document, February);
        return document;
    }

    private async Task<TestDocument> MovedAsync(int projectId)
    {
        var document = await BuildAsync();
        await SourceDependencyWorld.MoveAsync(sql, document.DocumentId, projectId);
        return document with { ProjectId = projectId };
    }

    /// <summary>Another document of the same template version: its own instances of the same table in both months.</summary>
    private async Task<long> SiblingAsync(TestDocument of, int projectId)
    {
        await using var db = sql.CreateContext();
        var sibling = new Document(projectId, $"SIB{Guid.NewGuid():N}"[..16], 1, DateTime.UtcNow);
        db.Documents.Add(sibling);
        await db.SaveChangesAsync();
        foreach (var period in new[] { January.Value, February.Value })
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                VALUES ({period}, NEXT VALUE FOR doc.TableInstanceSeq, {sibling.Id}, {of.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME())
                """);
        }

        return sibling.Id;
    }

    private sealed class IdentifiedProgress(string jobId) : IJobProgress, IJobIdentity
    {
        public string JobId => jobId;

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}
