// tests/Ecr.Api.Tests/ProjectTemplatesApiTests.YearEditWindow.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ policy-calendar (12.12): адитивне поле <c>ProjectTemplateDto.yearEditWindow</c> — календар політики в діалозі
/// «Manage policies» малює для шаблону з прапорцем <c>cfg.Template.YearEditWindow</c> (D-579) смугу року замість місячного
/// правила. Наскрізно через HTTP.
/// </summary>
public sealed partial class ProjectTemplatesApiTests
{
    /// <summary>Шаблон з вікном року позначено <c>yearEditWindow = true</c>, звичайний — <c>false</c>.</summary>
    /// <remarks>⛔ Мутація: у <c>ProjectTemplateStore.Rows</c> <c>YearEditWindow = false</c> замість <c>t.YearEditWindow</c> — червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-579")]
    public async Task Шаблон_з_вікном_року_позначено_yearEditWindow()
    {
        var s = await ArrangeAsync(ManagerPermissions, GrantLevel.Write).ConfigureAwait(true);
        await using (var db = Context())
        {
            db.ProjectTemplates.Add(new ProjectTemplate(s.A.ProjectId, s.B.TemplateId, s.B.TemplateVersionId));
            var template = await db.Templates.SingleAsync(t => t.Id == s.B.TemplateId).ConfigureAwait(true);
            template.SetYearEditWindow(true);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);

        var rows = await TemplatesAsync(app, client, s.A.ProjectId).ConfigureAwait(true);
        var yearWindow = Assert.Single(rows, r => r.GetProperty("templateId").GetInt32() == s.B.TemplateId);
        var monthly = Assert.Single(rows, r => r.GetProperty("templateId").GetInt32() == s.A.TemplateId);
        Assert.True(yearWindow.GetProperty("yearEditWindow").GetBoolean());
        Assert.False(monthly.GetProperty("yearEditWindow").GetBoolean());
    }
}
