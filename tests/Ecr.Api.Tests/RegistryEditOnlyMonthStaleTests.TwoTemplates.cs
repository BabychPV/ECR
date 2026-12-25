// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.TwoTemplates.cs
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// B74: a project has several templates. A document without a template of its own belongs to the main one (<c>Project.TemplateVersionId</c>),
/// a document of another template names it. A change of a registry finds both, each by the formulas of its own template.
/// </summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    [Trait("Decision", "B74")]
    public async Task Two_templates_in_one_project_each_document_is_marked_by_the_registry_of_its_own()
    {
        var main = await ArrangeAsync().ConfigureAwait(true);
        var second = await ArrangeAsync().ConfigureAwait(true);
        using (var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance })
        {
            foreach (var s in new[] { main, second })
            {
                using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
                await PublishFormulasAsync(app, client, s).ConfigureAwait(true);
                await PatchAsync(app, client, s, 0, s.InputCode, 21m).ConfigureAwait(true);
                await ExpectFormulaAsync(app, client, s, 0, s.FormulaCode, 42m).ConfigureAwait(true);
                await ExpectNoRunAsync(s).ConfigureAwait(true);
            }
        }

        // The second document moves into the project of the first one and names its template; the first one names none.
        await using var db = main.Builder.CreateContext();
        _ = await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE doc.Document SET TemplateId = NULL WHERE Id = {main.Document.DocumentId};
             UPDATE doc.Document SET ProjectId = {main.Document.ProjectId}, TemplateId = {second.Document.TemplateId} WHERE Id = {second.Document.DocumentId};
             INSERT doc.ProjectTemplate (ProjectId, TemplateId, CurrentTemplateVersionId)
             SELECT {main.Document.ProjectId}, v.TemplateId, v.Id
               FROM cfg.TemplateVersion AS v
              WHERE v.Id IN ({main.Document.TemplateVersionId}, {second.Document.TemplateVersionId})
                AND NOT EXISTS (SELECT 1 FROM doc.ProjectTemplate AS t WHERE t.ProjectId = {main.Document.ProjectId} AND t.TemplateId = v.TemplateId);
             """).ConfigureAwait(true);
        try
        {
            await ExpectStaleAsync(mainStale: false, secondStale: false, "precondition: nothing changed yet").ConfigureAwait(true);

            await ChangeRegistryAsync(second).ConfigureAwait(true);
            await ExpectStaleAsync(mainStale: false, secondStale: true, "the registry of the second template changed").ConfigureAwait(true);

            await ChangeRegistryAsync(main).ConfigureAwait(true);
            await ExpectStaleAsync(mainStale: true, secondStale: true, "the registry of the main template changed").ConfigureAwait(true);
        }
        finally
        {
            _ = await db.Database.ExecuteSqlAsync(
                $"""
                 UPDATE doc.Document SET ProjectId = {second.Document.ProjectId} WHERE Id = {second.Document.DocumentId};
                 DELETE FROM doc.ProjectTemplate WHERE ProjectId = {main.Document.ProjectId} AND TemplateId = {second.Document.TemplateId};
                 """).ConfigureAwait(true);
        }

        async Task ExpectStaleAsync(bool mainStale, bool secondStale, string when)
        {
            var ofMain = await FreshnessAsync(main).ConfigureAwait(true);
            var ofSecond = await FreshnessAsync(second).ConfigureAwait(true);
            Assert.True(
                ofMain.Stale == mainStale && ofSecond.Stale == secondStale,
                $"{when}: the document of the main template stale={ofMain.Stale} [{ofMain.Registries}], expected {mainStale}; "
                + $"the document of the second one stale={ofSecond.Stale} [{ofSecond.Registries}], expected {secondStale}");
        }
    }
}
