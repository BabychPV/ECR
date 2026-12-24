// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.FailedEdit.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-common-column-freshness: every attempt of the job of an edit fails.</summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// The edited month has the edit in its own journal. The later months read the month column itself, or a common column whose formula was not
    /// worked out: they are out of date too, and nobody comes back to them after the last attempt.
    /// </summary>
    [Theory]
    [InlineData(Reads.MonthColumn, false, true)]
    [InlineData(Reads.Column, true, true)]
    [InlineData(Reads.Column, false, false)]
    [InlineData(Reads.OtherColumn, true, false)]
    public async Task A_job_that_never_succeeds_marks_the_months_that_read_the_edit(Reads reads, bool formula, bool marked)
    {
        var s = await ArrangeAsync(reads: reads);
        if (formula)
        {
            await AddFormulaAsync(s, s.MonthColumn, s.Common, kind: 0, offset: null);
        }

        var request = new FormulaRecalculationRequest(s.Doc.TableInstanceId, Jan, [new DirtyCell(s.Doc.RowIds[0], s.MonthColumn)]);
        for (var attempt = 0; attempt <= JobRetryPolicy.MaxRetryAttempts; attempt++)
        {
            await using var db = s.Builder.CreateContext();
            var broken = Substitute.For<IRecalculationCompletionHook>();
            broken.OnCellsEditedAsync(default!, default).ThrowsAsyncForAnyArgs(new TimeoutException("The job fails."));
            var job = new FormulaRecalculationJob(
                FormulaRecalculationDocumentLockTests.Formulas(db, s.Doc, beforeWrite: null), db, completionHook: broken,
                readerMonths: Marks(db, s, metadata: await MetadataAsync(s)));
            await Assert.ThrowsAsync<TimeoutException>(
                () => job.ExecuteAsync(request, Substitute.For<IJobProgress>(), CancellationToken.None));
        }

        Assert.Equal(marked ? LaterMonths : None, await MarkedAsync(s)); // One mark, not one per attempt.
        Assert.Equal(marked, await StaleAsync(s, Mar));
    }

    /// <summary>A page per month: a formula that reads the month before spoils the months after the edited one, a fixed month spoils any.</summary>
    [Theory]
    [InlineData(0, null, new int[0])]
    [InlineData(3, -1, new[] { Mar })]
    [InlineData(3, 1, new[] { Jan, Mar })]
    [InlineData(5, 2, new[] { Jan, Mar })]
    public async Task A_formula_of_another_month_marks_the_months_it_would_have_written(int kind, int? offset, int[] expected)
    {
        var s = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies);
        await AddFormulaAsync(s, s.Doc.ColumnDefIds[0], s.Common, (byte)kind, (short?)offset);

        await using var db = s.Builder.CreateContext();
        await Marks(db, s, metadata: await MetadataAsync(s))
            .OnEditFailedAsync(s.Doc.DocumentId, [(Feb, s.Doc.ColumnDefIds[0])], CancellationToken.None);

        Assert.Equal(expected, await MarkedAsync(s));
    }

    /// <summary>
    /// The process remembers the tables with methodologies for a minute. The first methodology is bound and calculated within that minute, then
    /// a formula of an edit writes the common column it reads: the later months are marked all the same.
    /// </summary>
    [Fact]
    public async Task A_methodology_bound_a_moment_ago_counts()
    {
        var s = await ArrangeAsync();
        await using var db = s.Builder.CreateContext();
        var bound = new BoundTablesCache();
        var binding = db.CalculationBindings.Where(b => b.TableDefId == s.Doc.TableDefId);
        await binding.ExecuteUpdateAsync(x => x.SetProperty(b => b.IsActive, false));
        Assert.DoesNotContain(s.Doc.TableDefId, await bound.GetAsync(db, CancellationToken.None));
        await binding.ExecuteUpdateAsync(x => x.SetProperty(b => b.IsActive, true));

        using var memory = new MemoryCache(new MemoryCacheOptions());
        await using var services = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton<IClock>(new TestClock(EditAt))
            .AddSingleton(Layouts(s))
            .AddSingleton<IScriptRuntimeStore>(new ScriptRuntimeStore(db))
            .AddSingleton<IMetadataCache>(new MetadataCache(memory, db))
            .AddSingleton(bound)
            .BuildServiceProvider();
        var marks = ActivatorUtilities.CreateInstance<ReaderMonthMarks>(services);
        using (marks.FollowFormulas([Jan], () => new HashSet<int> { s.Doc.TemplateVersionId }))
        {
            await marks.OnFormulasWrittenAsync([(s.Doc.DocumentId, Jan, s.Common)], CancellationToken.None);
        }

        Assert.Equal(LaterMonths, await MarkedAsync(s));
    }

    /// <summary>The document says that the job of the edit failed, as it does for a recalculation.</summary>
    [Fact]
    public async Task The_document_shows_the_failure_of_the_job()
    {
        var s = await ArrangeAsync();
        await using var db = s.Builder.CreateContext();
        var status = new DocumentCalcStatusStore(db);
        Assert.Null(await status.LastFailureAsync(s.Doc.DocumentId, DateTime.UtcNow.AddHours(-1), CancellationToken.None));

        var id = $"rm-failed-{s.Doc.DocumentId}";
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO itg.JobProgress (JobId, JobCode, State, [Percent], Lane, DocumentId, StartedAt, UpdatedAt, AvailableAt)
            VALUES ({id}, {typeof(IFormulaRecalculationJob).FullName}, N'Failed', 0, N'Interactive', {s.Doc.DocumentId},
                    SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME())
            """);
        var failure = await status.LastFailureAsync(s.Doc.DocumentId, DateTime.UtcNow.AddHours(-1), CancellationToken.None);
        Assert.Equal(id, failure?.JobId);
    }

    /// <summary>The column <paramref name="to"/> is calculated from <paramref name="from"/>; the edge is in the graph of the version.</summary>
    private static async Task AddFormulaAsync(Scenario s, int from, int to, byte kind, short? offset)
    {
        await using var db = s.Builder.CreateContext();
        await db.TemplateVersions.Where(v => v.Id == s.Doc.TemplateVersionId)
            .ExecuteUpdateAsync(x => x.SetProperty(v => v.Status, TemplateVersionStatus.Draft));
        var formula = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(to);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, kind, s.Doc.TableDefId, rowKey: null, from, filterJson: null, offset, sortOrder: 0));
        await db.SaveChangesAsync();
    }
}
