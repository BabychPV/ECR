using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// UAT 08.11 (c): видалення порожньої чернетки на справжній базі — факти для рішення і саме видалення разом із
/// періодами (зовнішні ключі <c>NO ACTION</c>, тож порядок у <c>ProjectStore.DeleteAsync</c> — частина контракту).
/// </summary>
/// <remarks>
/// Мутація: прибрати <c>DELETE FROM doc.Period</c> у <c>DeleteAsync</c> — червоніє (FK <c>Period → Project</c>);
/// прибрати <c>UPDATE … CurrentPeriodId = NULL</c> — червоніє (FK <c>Project → Period</c>).
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectDeletionStoreTests(SqlServerFixture sql)
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Порожня_чернетка_з_періодами_і_поточним_періодом_видаляється_повністю()
    {
        await using var db = Context();

        var template = new Template(EcrCode.Create($"TPLDEL_{_tag}"), Text("Template"), 1, DateTime.UtcNow);
        db.Templates.Add(template);
        await db.SaveChangesAsync();

        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, DateTime.UtcNow);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();

        var project = new Project(
            EcrCode.Create($"DELPRJ_{_tag}"), Text("Delete me"),
            new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            version.Id, PeriodKind.Monthly, periodPolicyId: 1, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();

        var period = new Period(project.Id, new PeriodKey(202601), 1, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31));
        db.Periods.Add(period);
        await db.SaveChangesAsync();

        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Project SET CurrentPeriodId = {period.Id} WHERE Id = {project.Id}");

        // Журнал змін вікна (FK ProjectWindowChange → Project, NO ACTION): без його видалення DeleteAsync падає.
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT doc.ProjectWindowChange (ProjectId, OldOffsetDays, NewOffsetDays, Reason, ChangedByUserId, ChangedAtUtc)
             SELECT {project.Id}, NULL, 60, N'test', (SELECT MIN(Id) FROM sec.[User]), SYSUTCDATETIME();
             """);

        var store = new ProjectStore(db);

        var facts = await store.GetDeletionFactsAsync(project.Id, CancellationToken.None);

        Assert.NotNull(facts);
        Assert.Equal(ProjectStatus.Draft, facts.Status);
        Assert.Equal(0, facts.DocumentCount);
        Assert.Equal(0, facts.HistoryCount);
        Assert.Equal($"DELPRJ_{_tag}", facts.Code);

        await store.DeleteAsync(project.Id, CancellationToken.None);

        await using var check = Context();
        Assert.False(await check.Projects.AnyAsync(p => p.Id == project.Id));
        Assert.False(await check.Periods.AnyAsync(p => p.ProjectId == project.Id));
        Assert.Null(await new ProjectStore(check).GetDeletionFactsAsync(project.Id, CancellationToken.None));
    }

    /// <summary>
    /// A month that a document has tables in stays: the deletion of its project - the only thing that removes a month - fails at the document, and
    /// with it the removal of the month is undone. The list of outdated results finds the documents of a month through <c>doc.Period</c>, and the
    /// card of a document does not ask for it: they can disagree only if this does not hold.
    /// </summary>
    /// <remarks>Mutation: let <c>DeleteAsync</c> delete the documents of the project too, or drop <c>FK_Document_Project</c>.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_month_that_a_document_has_tables_in_cannot_be_removed()
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 202601);
        await using (var db = Context())
        {
            Assert.True(await db.TableInstances.AnyAsync(i => i.DocumentId == document.DocumentId && i.PeriodKeyValue == 202601));
            await using var transaction = await db.Database.BeginTransactionAsync();
            var refused = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(
                () => new ProjectStore(db).DeleteAsync(document.ProjectId, CancellationToken.None));
            Assert.Contains("FK_Document_Project", refused.Message, StringComparison.Ordinal);
        }

        await using var check = Context();
        Assert.True(await check.Periods.AnyAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == 202601));
    }

    /// <summary>
    /// ✎ project-window (етап 5, §8.3): чернетка наступного року видаляється разом зі своїми прив'язками потоків і записом
    /// «проєкт-джерело на рік»; рядок переходу попередника стає <c>DeletedByUser</c> (завдання її не відновить); проєкт,
    /// що сам має наступника й рядок переходу, теж видаляється — наступник лишається без попередника.
    /// </summary>
    /// <remarks>Мутація: прибрати з <c>DeleteAsync</c> рядки про <c>doc.ProjectRollover</c> — FK і червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Чернетка_наступного_року_видаляється_з_привʼязками_а_рядок_переходу_памʼятає_видалення()
    {
        await using var db = Context();

        var template = new Template(EcrCode.Create($"TPLRO_{_tag}"), Text("Template"), 1, DateTime.UtcNow);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, DateTime.UtcNow);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();

        Project New(string code, int year) => new(
            EcrCode.Create($"{code}_{_tag}"), Text(code), new DateOnly(year, 1, 1), new DateOnly(year, 12, 31),
            version.Id, PeriodKind.Monthly, periodPolicyId: 1, "Asia/Atyrau");

        var first = New("RO26", 2026);
        db.Projects.Add(first);
        await db.SaveChangesAsync();
        var second = New("RO27", 2027);
        second.SetPredecessor(first.Id);
        db.Projects.Add(second);
        await db.SaveChangesAsync();
        var third = New("RO28", 2028);
        third.SetPredecessor(second.Id);
        db.Projects.Add(third);
        await db.SaveChangesAsync();

        var firstRow = new ProjectRollover(first.Id, 2027, DateTime.UtcNow);
        firstRow.MarkCreated(second.Id, null, DateTime.UtcNow, "note");
        var secondRow = new ProjectRollover(second.Id, 2028, DateTime.UtcNow);
        secondRow.MarkCreated(third.Id, null, DateTime.UtcNow, null);
        db.ProjectRollovers.AddRange(firstRow, secondRow);
        await db.SaveChangesAsync();

        // Прив'язка потоку (з фільтром) і проєкт-джерело на рік — на проєкті, що видаляється.
        var methodology = new Ecr.Domain.Entities.Calculations.Methodology(EcrCode.Create($"ROM_{_tag}"), Text("m"));
        var source = new Ecr.Domain.Entities.External.DataSource(
            EcrCode.Create($"ROS_{_tag}"), Text("s"), ExternalTransport.Sql, "sql://test", "secret-" + _tag);
        db.Methodologies.Add(methodology);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var subject = new Ecr.Domain.Entities.Calculations.CalcSubject(
            $"ROSUB_{_tag}", "S", source.Id, "SELECT 1", "EFID", null, methodology.Id, Ecr.Domain.Entities.Calculations.CalcSubjectGrain.Event);
        db.CalcSubjects.Add(subject);
        await db.SaveChangesAsync();
        db.CalcSubjectProjects.Add(new Ecr.Domain.Entities.Calculations.CalcSubjectProject(subject.Id, second.Id, 0, 0));
        db.CalcSubjectSourceProjects.Add(new Ecr.Domain.Entities.Calculations.CalcSubjectSourceProject(subject.Id, 2027, second.Id));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"INSERT calc.CalcSubjectProjectFilter (CalcSubjectId, ProjectId, Ordinal, [Column], Op, Value) VALUES ({subject.Id}, {second.Id}, 0, N'Unit', 1, N'U1')");

        await new ProjectStore(db).DeleteAsync(second.Id, CancellationToken.None);

        await using var check = Context();
        Assert.False(await check.Projects.AnyAsync(p => p.Id == second.Id));
        Assert.False(await check.CalcSubjectProjects.AnyAsync(l => l.ProjectId == second.Id));
        Assert.False(await check.CalcSubjectSourceProjects.AnyAsync(l => l.ProjectId == second.Id));

        var kept = await check.ProjectRollovers.SingleAsync(r => r.PredecessorProjectId == first.Id);
        Assert.Equal(ProjectRolloverStatus.DeletedByUser, kept.Status);
        Assert.Null(kept.SuccessorProjectId);
        Assert.Null(kept.Message);
        Assert.False(await check.ProjectRollovers.AnyAsync(r => r.PredecessorProjectId == second.Id));
        Assert.Null((await check.Projects.SingleAsync(p => p.Id == third.Id)).PredecessorProjectId);
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
