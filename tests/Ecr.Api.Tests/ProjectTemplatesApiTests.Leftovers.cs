// tests/Ecr.Api.Tests/ProjectTemplatesApiTests.Leftovers.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ fx-live-leftovers-2 (live 07.12): адитивні поля для людських назв — <c>ProjectTemplateDto.isArchived</c> (AC-1) і
/// <c>ApprovalQueueItemDto.documentNameL10n</c> / <c>sheetNameL10n</c> (AC-3) — наскрізно через HTTP.
/// </summary>
public sealed partial class ProjectTemplatesApiTests
{
    /// <summary>AC-1: архівний шаблон проєкту позначено <c>isArchived = true</c>, чинний — <c>false</c>.</summary>
    /// <remarks>⛔ Мутація: у <c>ProjectTemplateStore.Rows</c> <c>IsArchived = false</c> замість <c>!t.IsActive</c> — червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B74")]
    public async Task AC1_архівний_шаблон_проєкту_позначено_isArchived()
    {
        var s = await ArrangeAsync(ManagerPermissions, GrantLevel.Write).ConfigureAwait(true);
        await using (var db = Context())
        {
            db.ProjectTemplates.Add(new ProjectTemplate(s.A.ProjectId, s.B.TemplateId, s.B.TemplateVersionId));
            var template = await db.Templates.SingleAsync(t => t.Id == s.B.TemplateId).ConfigureAwait(true);
            template.Archive(DateTime.UtcNow);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);

        var rows = await TemplatesAsync(app, client, s.A.ProjectId).ConfigureAwait(true);
        var archived = Assert.Single(rows, r => r.GetProperty("templateId").GetInt32() == s.B.TemplateId);
        var active = Assert.Single(rows, r => r.GetProperty("templateId").GetInt32() == s.A.TemplateId);
        Assert.True(archived.GetProperty("isArchived").GetBoolean());
        Assert.False(active.GetProperty("isArchived").GetBoolean());
    }

    /// <summary>AC-3: рядок черги «До погодження» несе назву документа й аркуша (а не лише ключ і код).</summary>
    /// <remarks>
    /// ⛔ Мутації: (1) у <c>ApprovalQueueStore</c> не читати <c>NameL10n</c> документа — червоне (<c>documentNameL10n</c> null);
    /// (2) у <c>ListMyApprovalQueueHandler</c> не передати <c>sheet.NameL10n</c> — червоне.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B74")]
    public async Task AC3_черга_погодження_несе_назви_документа_й_аркуша()
    {
        var s = await ArrangeAsync(ManagerPermissions, GrantLevel.Approve).ConfigureAwait(true);
        await new TestDocumentBuilder(sql.ConnectionString).OpenPeriodAsync(s.A).ConfigureAwait(true);

        var name = $"Land {Guid.NewGuid():N}"[..14];
        string sheetName;
        await using (var db = Context())
        {
            var document = await db.Documents.SingleAsync(d => d.Id == s.A.DocumentId).ConfigureAwait(true);
            document.SetName(new LocalizedText(new Dictionary<string, string> { ["en"] = name }));
            if (!await db.DocumentSheets.AnyAsync(x => x.DocumentId == s.A.DocumentId && x.SheetDefId == s.A.SheetDefId).ConfigureAwait(true))
            {
                db.DocumentSheets.Add(new DocumentSheet(s.A.DocumentId, s.A.SheetDefId));
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
            sheetName = (await db.SheetDefs.AsNoTracking().SingleAsync(d => d.Id == s.A.SheetDefId).ConfigureAwait(true))
                .NameL10n.Get("en")!;
        }

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);

        var submit = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.A.DocumentId}/submit", UriKind.Relative),
            new { sheetDefId = s.A.SheetDefId, periodKey = s.A.PeriodKey.Value }).ConfigureAwait(true);
        Assert.True(submit.StatusCode == HttpStatusCode.NoContent, $"{submit.StatusCode}: {await submit.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");

        var queue = await GetJsonAsync(app, client, "/api/v1/me/approval-queue").ConfigureAwait(true);
        var item = Assert.Single(queue.GetProperty("items").EnumerateArray(), x => x.GetProperty("documentId").GetInt64() == s.A.DocumentId);
        Assert.Equal(name, item.GetProperty("documentNameL10n").GetProperty("values").GetProperty("en").GetString());
        Assert.Equal(sheetName, item.GetProperty("sheetNameL10n").GetProperty("values").GetProperty("en").GetString());
    }
}
