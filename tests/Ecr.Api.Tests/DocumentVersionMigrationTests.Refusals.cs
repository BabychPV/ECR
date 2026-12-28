// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.Refusals.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Відмови переносу документа на іншу версію шаблону, які гайд тестувальника
/// (TESTER-SCENARIOS Н-Ж3) називає, а HTTP-тест досі не перевіряв: невідома
/// ціль, ціль = поточна версія, опублікована версія ЧУЖОГО шаблону й
/// архівований проєкт. Кожна — з ключем повідомлення і без змін у даних.
/// </summary>
/// <remarks>
/// Мутаційні докази (усі — у <c>src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs</c>):
/// <list type="bullet">
/// <item><see cref="Невідома_цільова_версія_404_з_ключем"/>: у <c>RequireTargetAsync</c>
/// <c>"err.ECR-TMPL-0404.templateVersion"</c> → <c>"err.ECR-TMPL-0404.document"</c> — ключ не той.</item>
/// <item><see cref="Ціль_дорівнює_поточній_версії_422_migrateSameVersion"/>: у <c>SameVersion</c>
/// <c>"err.ECR-TMPL-0422.migrateSameVersion"</c> → <c>"err.ECR-TMPL-0422.migrateOtherTemplate"</c>.
/// (Поведінкова мутація однієї з двох перевірок «та сама версія» не червоніє:
/// друга, під блоком у транзакції, дублює її навмисно.)</item>
/// <item><see cref="Опублікована_версія_іншого_шаблону_422_migrateOtherTemplate"/>:
/// <c>if (sourceTemplate is null || sourceTemplate.Id != target.TemplateId)</c> →
/// <c>if (sourceTemplate is null)</c> — перенос іде далі й відмовляє (або проходить) з
/// іншої причини, ключа <c>migrateOtherTemplate</c> немає.</item>
/// <item><see cref="Архівований_проєкт_409_migrateProjectArchived_і_нічого_не_змінює"/>:
/// <c>project.Status == ProjectStatus.Archived || project.IsArchiving</c> →
/// <c>project.IsArchiving</c> — перенос «лише підписів» проходить, 200 замість 409.</item>
/// </list>
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    [Trait("Scenario", "Н-Ж3")]
    public async Task Невідома_цільова_версія_404_з_ключем()
    {
        var s = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);
        var before = await SnapshotAsync(s).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var response = await PostToAsync(client, s, int.MaxValue).ConfigureAwait(true);

        await AssertProblemAsync(response, HttpStatusCode.NotFound, "ECR-TMPL-0404", "err.ECR-TMPL-0404.templateVersion").ConfigureAwait(true);
        Assert.Equal(before, await SnapshotAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    [Trait("Scenario", "Н-Ж3")]
    public async Task Ціль_дорівнює_поточній_версії_422_migrateSameVersion()
    {
        var s = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);
        var before = await SnapshotAsync(s).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var response = await PostToAsync(client, s, s.Doc.TemplateVersionId).ConfigureAwait(true);

        await AssertProblemAsync(response, HttpStatusCode.UnprocessableEntity, "ECR-TMPL-0422", "err.ECR-TMPL-0422.migrateSameVersion").ConfigureAwait(true);
        Assert.Equal(before, await SnapshotAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    [Trait("Scenario", "Н-Ж3")]
    public async Task Опублікована_версія_іншого_шаблону_422_migrateOtherTemplate()
    {
        var s = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);

        // Окремий будівник — окремий шаблон; його цільова версія опублікована,
        // тож відмова може бути лише через «чужий шаблон», не через статус.
        var foreign = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);
        Assert.NotEqual(s.Doc.TemplateId, foreign.Doc.TemplateId);
        var before = await SnapshotAsync(s).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var response = await PostToAsync(client, s, foreign.TargetVersionId).ConfigureAwait(true);

        await AssertProblemAsync(response, HttpStatusCode.UnprocessableEntity, "ECR-TMPL-0422", "err.ECR-TMPL-0422.migrateOtherTemplate").ConfigureAwait(true);
        Assert.Equal(before, await SnapshotAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    [Trait("Scenario", "Н-Ж3")]
    public async Task Архівований_проєкт_409_migrateProjectArchived_і_нічого_не_змінює()
    {
        // OnlyLabels: без архівації перенос пройшов би (лише підписи) — тож 409
        // може дати тільки стан проєкту.
        var s = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);

        // Архівація — у підготовці, прямо в базі (як ArchivedProjectRulesTests):
        // PeriodStateJob старту застосунку архівованих проєктів не чіпає.
        var now = new DateTime(2026, 1, 16, 9, 0, 0, DateTimeKind.Utc);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var project = await db.Projects.Include(p => p.Periods)
                .FirstAsync(p => p.Id == s.Doc.ProjectId).ConfigureAwait(true);
            project.Activate(now);
            foreach (var period in project.Periods)
            {
                period.AdvanceTo(PeriodState.Closed, now);
            }

            project.Archive(now);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var before = await SnapshotAsync(s).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var response = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);

        await AssertProblemAsync(response, HttpStatusCode.Conflict, "ECR-DOC-0409", "err.ECR-DOC-0409.migrateProjectArchived").ConfigureAwait(true);
        Assert.Equal(before, await SnapshotAsync(s).ConfigureAwait(true));
    }

    /// <summary>F325: the project is archived while the move waits for its row; the move sees it after the wait and changes nothing.</summary>
    /// <remarks>Mutation: drop the question <c>IsProjectArchivedOrArchivingAsync</c> after <c>LockProjectVersionAsync</c> in <c>MigrateDocumentVersionHandler</c> - 200.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_project_archived_while_the_move_waits_is_not_moved()
    {
        var s = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        await using var archive = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await using var transaction = await archive.Database.BeginTransactionAsync().ConfigureAwait(true);
        await archive.Database.ExecuteSqlAsync(
            $"UPDATE doc.Project SET Status = {(int)ProjectStatus.Archived} WHERE Id = {s.Doc.ProjectId}").ConfigureAwait(true);
        var session = await archive.Database.SqlQuery<int>($"SELECT CAST(@@SPID AS int) AS Value").SingleAsync().ConfigureAwait(true);

        var moving = PostAsync(client, s, "Safe", dryRun: false);
        var until = DateTime.UtcNow.AddSeconds(30);
        await using (var watch = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            while (await watch.Database
                       .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE blocking_session_id = {session}")
                       .SingleAsync().ConfigureAwait(true) == 0)
            {
                Assert.False(moving.IsCompleted, "The move did not wait for the row of the project.");
                Assert.True(DateTime.UtcNow < until, "Nobody waits for the row of the project.");
                await Task.Delay(50).ConfigureAwait(true);
            }
        }

        await transaction.CommitAsync().ConfigureAwait(true);
        var before = await SnapshotAsync(s).ConfigureAwait(true);
        using var response = await moving.ConfigureAwait(true);
        await AssertProblemAsync(response, HttpStatusCode.Conflict, "ECR-DOC-0409", "err.ECR-DOC-0409.migrateProjectArchived").ConfigureAwait(true);
        Assert.Equal(before, await SnapshotAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-474")]
    public async Task Річний_проєкт_не_переїжджає_на_версію_з_місячними_копіями_422_і_нічого_не_змінює()
    {
        // D-474 (4). OnlyLabels: без правила перенос пройшов би — тож 422 дає лише поєднання «річний + копія на місяць».
        // Мутаційний доказ: прибрати перевірку в MigrateDocumentVersionHandler.ResolveAsync — 200 замість 422;
        // друга половина (ціль з річною розкладкою) тримає правило від «відмовляти всім річним».
        var s = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var project = await db.Projects.FirstAsync(p => p.Id == s.Doc.ProjectId).ConfigureAwait(true);
            db.Entry(project).Property(p => p.PeriodKind).CurrentValue = PeriodKind.Yearly;
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var before = await SnapshotAsync(s).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var refused = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);

        await AssertProblemAsync(refused, HttpStatusCode.UnprocessableEntity, "ECR-TMPL-0422", "err.ECR-TMPL-0422.yearlyProjectNeedsYearLayout").ConfigureAwait(true);
        Assert.Equal(before, await SnapshotAsync(s).ConfigureAwait(true));

        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var target = await db.TemplateVersions.FirstAsync(v => v.Id == s.TargetVersionId).ConfigureAwait(true);
            db.Entry(target).Property(v => v.Layout).CurrentValue = TemplateLayout.YearWithMonthColumns;
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var accepted = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    private static Task<HttpResponseMessage> PostToAsync(HttpClient client, Scenario s, int targetVersionId)
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/migrate-version", UriKind.Relative),
            new { targetVersionId, mode = "Safe", dryRun = false });
}
