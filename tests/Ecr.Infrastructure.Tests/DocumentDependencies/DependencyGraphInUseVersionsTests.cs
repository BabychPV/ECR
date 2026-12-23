// tests/Ecr.Infrastructure.Tests/DocumentDependencies/DependencyGraphInUseVersionsTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.DocumentDependencies;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.DocumentDependencies;

/// <summary>
/// ✎ hse400-direct-ref P2 (перф): версії, що діють за незакритими періодами, — множинами, без функції на пару «документ ×
/// період»: набір рівний правилу <c>doc.fn_VersionOf</c>/<c>fn_TemplateVersionOf</c>, а джерела гарячих шляхів — один запит.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class DependencyGraphInUseVersionsTests(SqlServerFixture sql)
{
    /// <summary>Шкала з двох кроків (перший — і для періодів до нього), шаблон документа поза проєктом, закритий період.</summary>
    [Fact]
    public async Task Набір_рівний_функціям_бази_і_без_функції_на_період()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var a = await builder.BuildAsync(209403);
        var b = await builder.BuildAsync(209403);
        var closed = await builder.BuildAsync(209403);
        var later = new TemplateVersion(a.TemplateId, $"9.{Random.Shared.Next(100_000, 999_999)}.0", 1, DateTime.UtcNow);
        await using (var db = sql.CreateContext())
        {
            db.TemplateVersions.Add(later);
            await db.SaveChangesAsync();
            await db.Documents.Where(d => d.Id == b.DocumentId).ExecuteUpdateAsync(x => x.SetProperty(d => d.TemplateId, b.TemplateId));
            await db.Database.ExecuteSqlAsync($"DELETE FROM doc.ProjectTemplateVersion WHERE ProjectId = {a.ProjectId}");
            db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(a.ProjectId, a.TemplateId, 209405, a.TemplateVersionId));
            db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(a.ProjectId, a.TemplateId, 209408, later.Id));
            db.Periods.Add(new Period(a.ProjectId, PeriodKey.Parse(209409), 9, new DateOnly(2094, 9, 1), new DateOnly(2094, 9, 30)));
            await db.SaveChangesAsync();
            await db.Periods.Where(p => p.ProjectId == a.ProjectId && p.PeriodKeyValue == 209409)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.State, PeriodState.Closed)); // другий крок — лише за закритим періодом
            await db.Periods.Where(p => p.ProjectId == closed.ProjectId).ExecuteUpdateAsync(x => x.SetProperty(p => p.State, PeriodState.Closed));
        }

        var texts = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            texts.Enqueue(command.CommandText ?? string.Empty);
            return true;
        });
        await using var read = sql.CreateContext();
        var actual = await DependencyGraphProvider.InUseVersionsAsync(read, CancellationToken.None);
        Assert.Equal(5, texts.Count);
        Assert.DoesNotContain(texts, t => t.Contains("VersionOf", StringComparison.Ordinal) && t.Contains("[Period]", StringComparison.Ordinal)); // функція — не на період

        var ids = new[] { a.ProjectId, b.ProjectId, closed.ProjectId };
        var expected = await (
                from d in read.Documents.AsNoTracking()
                where ids.Contains(d.ProjectId)
                join p in read.Periods.AsNoTracking() on d.ProjectId equals p.ProjectId
                where p.State != PeriodState.Closed
                select (int?)(d.TemplateId == null
                    ? EcrDbContext.VersionOf(d.ProjectId, p.PeriodKeyValue)
                    : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, p.PeriodKeyValue)))
            .Distinct().ToListAsync();
        var own = new[] { a.TemplateVersionId, b.TemplateVersionId, closed.TemplateVersionId, later.Id };
        Assert.Equal(expected.OfType<int>().Order(), actual.Intersect(own).Order());
        Assert.Contains(a.TemplateVersionId, actual);
        Assert.DoesNotContain(later.Id, actual);
        Assert.DoesNotContain(closed.TemplateVersionId, actual);
    }

    /// <summary>
    /// fx-cascade-skips-closed-months: a closed month of an active project is still recalculated, so its version stays in the graph
    /// (after the end of the year every month is closed, and the edges would be gone while the project window is open).
    /// </summary>
    [Fact]
    [Trait("Requirement", "fx-cascade-skips-closed-months")]
    public async Task The_version_of_a_closed_month_of_an_active_project_stays_in_the_graph()
    {
        var closed = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(209403);
        await using var db = sql.CreateContext();
        await db.Periods.Where(p => p.ProjectId == closed.ProjectId).ExecuteUpdateAsync(x => x.SetProperty(p => p.State, PeriodState.Closed));
        Assert.DoesNotContain(closed.TemplateVersionId, await DependencyGraphProvider.InUseVersionsAsync(db, CancellationToken.None));

        await db.Projects.Where(p => p.Id == closed.ProjectId).ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, ProjectStatus.Active));
        Assert.Contains(closed.TemplateVersionId, await DependencyGraphProvider.InUseVersionsAsync(db, CancellationToken.None));
    }

    /// <summary>Мутація: джерела через граф (як у першій редакції P2) — звернень більше за одне, червоний.</summary>
    [Fact]
    public async Task Джерела_гарячих_шляхів_один_запит()
    {
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        counter.Tally.Reset();
        await SourceLinks.LoadAsync(db, CancellationToken.None);
        Assert.Equal(1, counter.Tally.Snapshot().Total);
    }
}
