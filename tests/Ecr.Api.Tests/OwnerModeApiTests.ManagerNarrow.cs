using System.Net;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>P-1201-LIMITS (manager-narrow): керівник проєкту режиму власника без <c>Document.ViewAll</c> — справжнім HTTP.</summary>
/// <remarks>
/// ⛔ Мутації: прибрати <c>SeesDocumentsOf</c> в <c>ArchiveProjectHandler</c> — архівація 204 замість 403;
/// <c>DeleteProjectHandler</c> з <c>seesDocuments: true</c> — у відмові є кількість.
/// </remarks>
public sealed partial class OwnerModeApiTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "P-1201-LIMITS")]
    public async Task Керівник_без_повного_перегляду_не_архівує_і_не_дізнається_кількості_документів()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var manager = await SignedInAsync(app, s.Manager).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            (await db.Projects.FirstAsync(p => p.Id == s.ProjectId).ConfigureAwait(true)).Activate(DateTime.UtcNow);
            await db.SaveChangesAsync().ConfigureAwait(true);

            // While the window after its year is open, a project cannot be archived (D-204): the year of this one is not over.
            await db.Projects.Where(p => p.Id == s.ProjectId)
                .ExecuteUpdateAsync(p => p.SetProperty(x => x.PeriodEnd, new DateOnly(2099, 12, 31))).ConfigureAwait(true);
        }

        await SetPeriodAsync(s, PeriodState.Closed).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        var delete = await JsonAsync(
            await manager.DeleteAsync(new Uri($"/api/v1/projects/{Num(s.ProjectId)}", UriKind.Relative)).ConfigureAwait(true),
            HttpStatusCode.Conflict, app).ConfigureAwait(true);
        Assert.Equal("err.ECR-PRD-0409.deleteNotDraftHidden", delete.GetProperty("messageKey").GetString());
        Assert.False(delete.TryGetProperty("documentCount", out _));
        Assert.DoesNotContain("{", delete.GetProperty("detail").GetString(), StringComparison.Ordinal);

        var denied = await JsonAsync(
            await manager.PostAsync(Project(s, "archive"), null).ConfigureAwait(true), HttpStatusCode.Forbidden, app).ConfigureAwait(true);
        Assert.Equal("err.ECR-AUTH-0403.archiveNeedsViewAll", denied.GetProperty("messageKey").GetString());

        // Контроль: адміністратор проєкту з ViewAll архівує.
        var archived = await admin.PostAsync(Project(s, "archive"), null).ConfigureAwait(true);
        Assert.True(archived.IsSuccessStatusCode, $"{archived.StatusCode}: {await archived.Content.ReadAsStringAsync().ConfigureAwait(true)}");
    }
}